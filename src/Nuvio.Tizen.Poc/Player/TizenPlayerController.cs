using System.Collections.Concurrent;
using System.Diagnostics;
using Nuvio.Tizen.Core.Diagnostics;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Core.Proxy;
using Nuvio.Tizen.Core.Streams;
using Nuvio.Tizen.Core.Subtitles;
using Nuvio.Tizen.Core.Utils;
using Nuvio.Tizen.Poc.Theme;
using Nuvio.Tizen.Poc.UI;
using Tizen.Multimedia;
using Tizen.NUI;

namespace Nuvio.Tizen.Poc.Player;

/// <summary>
/// Optimized native Tizen hardware player controller:
/// - Prefers direct Hardware decoding + CDN streaming with automatic LocalStreamProxy fallback
/// - Separates 250ms zero-allocation subtitle updates from 1 Hz UI telemetry snapshots
/// - Exposes PlaybackStartupFailed for automatic multi-source failover
/// </summary>
public sealed class TizenPlayerController : IDisposable
{
    public sealed record AspectModeDefinition(string Label, PlayerDisplayMode NativeMode, double? RoiInset);

    public static readonly AspectModeDefinition[] AspectModeDefs =
    {
        new("Ajustar (Original)", PlayerDisplayMode.LetterBox, null),
        new("Recortar (Crop)", PlayerDisplayMode.CroppedFull, null),
        new("Esticar (Stretch)", PlayerDisplayMode.FullScreen, null),
        new("Zoom Suave (1.15x)", PlayerDisplayMode.Roi, 0.065),
        new("Zoom Cinema (1.33x)", PlayerDisplayMode.Roi, 0.125),
        new("Ajustar Altura", PlayerDisplayMode.LetterBox, null),
        new("Ajustar Largura", PlayerDisplayMode.LetterBox, null)
    };

    public static readonly float[] PlaybackSpeeds = { 0.25f, 0.5f, 0.75f, 1.0f, 1.25f, 1.5f, 1.75f, 2.0f };

    private readonly Window _window;
    private readonly LocalStreamProxy _proxy;
    private readonly HttpClient _subtitleHttp = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly SubtitleParser _externalSubtitles = new();
    private readonly LibassNativeRenderer _libass = new();
    private readonly ConcurrentDictionary<string, List<SubtitleCue>> _parsedSubtitleCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _rawExternalSubtitleCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (DateTimeOffset WarmedAt, DirectUrlProbeResult Probe)> _prewarmCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task<DirectUrlProbeResult>> _inFlightProbes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PortugueseProbeResult> _ptProbeCache = new(StringComparer.Ordinal);
    private bool _loggedRawEmbeddedSample;
    private CancellationTokenSource? _subtitleProbeCts;
    private readonly List<string> _embeddedProbeSamples = new();
    private bool _embeddedProbeActive;
    private int _embeddedProbeTrackIndex = -1;
    private string? _activeAudioLanguageForFallback;
    private readonly SemaphoreSlim _opLock = new(1, 1);

    private global::Tizen.Multimedia.Player? _player;
    private global::Tizen.NUI.Timer? _telemetryTimer;
    private global::Tizen.NUI.Timer? _libassTimer;
    private CancellationTokenSource? _activePlayCts;
    private StreamPlaybackRequest? _activeRequest;

    private int _aspectModeIndex;
    private bool _effectiveNeedsLetterboxMask = true;
    private (float X, float Y, float W, float H)? _postPlayPipLogicalRect;
    private bool _isInPostPlayRoiMode;
    private float _playbackSpeed = 1.0f;
    private int _bufferingPercent;
    private long _bufferedPositionMs;
    private long _durationMs;
    private long _lastPositionMs;
    private long _lastPositionSampleTicks;
    private bool _isSeekInFlight;
    private bool _isRemotePartySeekInFlight;
    private bool _resumeAfterSeek;
    private volatile bool _shuttlePauseHold;
    private long? _queuedSeekTargetMs;
    private bool _queuedSeekIsRemoteParty;
    private long _seekLockUntilTicks;
    private long _seekLockTargetMs;
    private int _seekSessionId;
    private long _lastCheckpointMs;
    private long _lastTelemetryEmitTicks;
    private long _lastVideoPropsCheckTicks;
    private long _playbackStartedTicks;
    private bool _isLoadingVideo;
    private bool _hasVideoStarted;
    private bool _finishedFired;
    private bool _usingProxy;
    private bool _replayGainEnabled;
    private bool _isMuted;
    private float _volume = 1.0f;
    private string _videoCodec = "-";
    private string _audioCodec = "-";
    private string _resolution = "-";
    private double _fps;
    private int _videoBitrateKbps;
    private int _audioBitrateKbps;
    private int _audioSampleRateHz;
    private int _audioChannels;
    private int _audioTrackCount;
    private int _selectedAudioTrack = -1;
    private string _audioTrackLabel = "-";
    private List<PlayerTrackOption> _audioTracks = new();
    private int _subtitleTrackCount;
    private int _selectedSubtitleTrack = -1;
    private string _subtitleTrackLabel = "Off";
    private string _subtitleFormat = "-";
    private string _subtitleSource = "-";
    private List<PlayerTrackOption> _embeddedSubtitleTracks = new();
    private List<ExternalSubtitleItem> _availableExternalSubtitles = new();
    private int _selectedExternalSubtitleIndex = -1;
    private int _lastActiveExternalSubIndex = -1;
    private int _lastActiveEmbeddedSubTrack = -1;
    private bool _hasExternalSubtitles;
    private bool _useExternalSubtitles;
    private bool _filterSdhSubtitles;
    private int _subtitleDelayMs;
    private string _embeddedSubtitleText = string.Empty;
    private long _embeddedSubtitleExpireTicks;
    private string _currentSubtitleText = string.Empty;
    private SubtitleRenderFrame _currentSubtitleFrame = SubtitleRenderFrame.Empty;
    private string _lastEmittedSubtitle = string.Empty;
    private string _lastEmittedSubtitleFrameKey = string.Empty;
    private MkvContainerMetadata? _mkvMetadata;
    private MkvLiveAssDemuxer? _mkvAssDemuxer;
    private volatile bool _mkvAssDemuxerArmed;
    private bool _assTracksHiddenFromPlayer;
    private readonly record struct EmbeddedSubtitleBinding(int UiIndex, int NativeTizenIndex, MkvTrackInfo? MkvTrack);
    private readonly List<EmbeddedSubtitleBinding> _embeddedSubtitleBindings = new();
    private readonly object _mkvAssBufferLock = new();
    private readonly List<MkvAssBlock> _demuxedMkvAssBlocks = new();
    private readonly HashSet<long> _seenMkvAssTrackReadOrders = new();
    private long _demuxedMkvAssTotalBytes;
    private int _activeLibassMkvTrackNumber = -1;
    private volatile bool _libassHasRealMkvDemuxChunks;
    private int _libassGeneration;
    private readonly Thread?[] _libassWorkerThreads = new Thread?[LibassNativeRenderer.MaxWorkers];
    private readonly AutoResetEvent[] _libassWorkSignals =
    {
        new AutoResetEvent(false),
        new AutoResetEvent(false)
    };
    private readonly object _libassWorkLock = new();
    private readonly List<LibassFrameResult> _libassFrameQueue = new(10);
    private long _libassQueuedBytes;
    private readonly bool[] _libassWorkerBusy = new bool[LibassNativeRenderer.MaxWorkers];
    private readonly long[] _libassWorkerTargetPts = { -1, -1 };
    private long _libassScheduledThroughMs = -1;
    private long _libassForceImmediatePts = -1;
    private int _libassForceImmediateGen;
    private bool _libassHasForceImmediate;
    private long _libassLastWorker0RunTicks;
    private long _libassLastChangedRenderTicks;
    private LibassTimingWindow _libassLastKnownTiming = new(-1, -1, -1, 0);
    private long _libassLastTimingRefreshTicks;
    private long _libassLatestLivePtsMs;
    private long _libassLatestLiveTicks;
    private bool _libassDisplayedHasImage;
    private long _libassDisplayedTargetPtsMs = -1;
    private long _libassDisplayedMaxEndMs = -1;
    private long _libassStatsWindowStartTicks = Environment.TickCount64;
    private int _libassStatsRendered;
    private int _libassStatsDrops;
    private double _libassStatsSumMs;
    private double _libassStatsAssSumMs;
    private double _libassStatsBlendSumMs;
    private double _libassStatsMaxMs;
    private string _libassStatsLastDesc = "-";
    private int _libassConsecutiveHeavyFrames;
    private int _libassConsecutiveChangedFrames;
    private int _libassTargetCanvasWidth = LibassNativeRenderer.DefaultCanvasWidth;
    private long _libassCalmSinceTicks;
    private readonly List<(long StartMs, long EndMs)> _libassHeavyWindows = new(16);
    private readonly List<(long StartMs, long EndMs)> _libassExtremeWindows = new(16);
    private long _libassBurstBucketMs = -1;
    private int _libassBurstBucketCount;
    private long _demuxedInactiveAssBytes;
    private readonly SubtitleSmoothClock _libassClock = new();
    private double _libassEmaRenderMs;
    private long _libassLastPolledPosTicks;
    private long _libassLastPolledRawPosMs = -1;
    private bool _libassBufferingFrozen;
    private long _libassLastPositionAdvanceTicks;
    private readonly SubtitleFileCache _subtitleFileCache = new();
    private readonly List<SubtitleAutoSync.ObservedCue> _observedEmbeddedCues = new();
    private string? _openSubtitlesHash;
    private long _lastProgressPosMs;
    private long _lastProgressTicks;
    private int _stallRecoveryAttempts;
    private bool _firstFrameNudged;
    private bool _linkRefreshInFlight;
    private string? _lastError;
    private string? _activeUrl;
    private string _activeTitle = string.Empty;
    private List<string> _compatWarnings = new();
    private bool _isInPlaybackMode;
    private bool _isEmulatorPreview;
    private volatile bool _isInlineTrailerPlaying;
    private CancellationTokenSource? _inlineTrailerCts;
    private bool _previewPaused;
    private bool _hudVisibleHint;
    private bool _wasPlayingBeforePause;
    private bool _disposed;

    public bool IsInPlaybackMode => _isInPlaybackMode;
    public bool IsEmulatorPreview => _isEmulatorPreview;
    public bool IsInlineTrailerPlaying => _isInlineTrailerPlaying;
    public bool IsPlaying => _isEmulatorPreview ? !_previewPaused : SafeGetPlayerState(_player) == PlayerState.Playing;
    public bool IsPaused => _isEmulatorPreview ? _previewPaused : SafeGetPlayerState(_player) == PlayerState.Paused;
    public long LastPositionMs => _lastPositionMs;
    public long DurationMs => _durationMs;
    public float PlaybackSpeed => _playbackSpeed;
    public int AspectModeIndex => _aspectModeIndex;
    public string AspectModeLabel => AspectModeDefs[_aspectModeIndex].Label;
    public bool HasExternalSubtitleCues => _useExternalSubtitles && _externalSubtitles.Cues.Count > 0;
    public IReadOnlyList<ExternalSubtitleItem> AvailableExternalSubtitles => _availableExternalSubtitles;
    public StreamPlaybackRequest? ActiveRequest => _activeRequest;
    public string? OpenSubtitlesHash => _openSubtitlesHash;
    public bool FilterSdhSubtitles
    {
        get => _filterSdhSubtitles;
        set
        {
            if (_filterSdhSubtitles == value) return;
            _filterSdhSubtitles = value;
            _lastEmittedSubtitleFrameKey = "__dirty__";
            EmitSubtitleIfChanged();
        }
    }

    public void SetHudVisibleHint(bool visible) => _hudVisibleHint = visible;

    public bool IsLibassActive => _libass.IsActiveTrackLoaded;

    public event Action<PlayerTelemetrySnapshot>? TelemetryUpdated;
    public event Action<string>? SubtitleTextChanged;
    public event Action<SubtitleRenderFrame>? SubtitleFrameChanged;
    public event Action<LibassFrameResult>? LibassFrameRendered;
    public event Action<string>? SmartSubtitleStatusChanged;
    public event Action<bool, string>? PlaybackModeChanged;
    public event Action? PlaybackStarted;
    public event Action<bool>? InlineTrailerStateChanged;
    /// <summary>
    /// Fired synchronously on the UI thread immediately BEFORE native Player.Stop()/Unprepare()
    /// tears down the hardware video plane, so the shell can restore an opaque window first
    /// and prevent Tizen background leakage while exiting playback.
    /// </summary>
    public event Action? PlaybackExiting;
    public event Action<StreamPlaybackRequest, long, long>? ProgressCheckpoint;
    public event Action<StreamPlaybackRequest>? PlaybackFinished;
    public event Action<StreamPlaybackRequest, string>? PlaybackStartupFailed;
    public event Action<string>? AspectModeChanged;
    public event Action<bool>? ManualPauseChanged;
    public event Action<long>? UserSeekPerformed;
    public Func<long, long?>? PartySeekInterceptor { get; set; }
    public event Action<bool>? SeekLoadingStateChanged;
    public event Action<string>? AudioLanguagePreferenceChanged;
    public event Action<string>? SubtitleLanguagePreferenceChanged;

    public bool IsSeekInFlight => _isSeekInFlight;
    public bool IsRemotePartySeekInFlight => _isRemotePartySeekInFlight;
    public bool IsInitialLoading => _isInPlaybackMode && !_hasVideoStarted;
    public bool IsBufferingOnly => _hasVideoStarted && _bufferingPercent > 0 && _bufferingPercent < 100;
    public bool IsSeekingOrBuffering => _isSeekInFlight || IsBufferingOnly;

    public TizenPlayerController(Window window, LocalStreamProxy proxy)
    {
        _window = window;
        _proxy = proxy;
        // Timer stays stopped until PlayAsync enters playback mode (0 idle CPU wakeups on Home/Detail!)
    }

    public async Task PlayAsync(StreamPlaybackRequest request)
    {
        // Stop any active inline Hero trailer before entering full-screen playback
        var prevInlineCts = Interlocked.Exchange(ref _inlineTrailerCts, null);
        try { prevInlineCts?.Cancel(); } catch { }
        _isInlineTrailerPlaying = false;

        // Cancel any in-flight PrepareAsync BEFORE waiting on _opLock so switching/stopping never deadlocks!
        var nextCts = new CancellationTokenSource();
        var prevCts = Interlocked.Exchange(ref _activePlayCts, nextCts);
        try { prevCts?.Cancel(); } catch { }

        await _opLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var ct = nextCts.Token;
            if (ct.IsCancellationRequested) return;

            ResetPlaybackMetadata(request);
            _isLoadingVideo = true;
            _hasVideoStarted = false;

            var compat = TizenStreamCompatibility.Analyze($"{request.Title} {request.Url}");
            _compatWarnings = compat.Warnings;

            bool needsHeaders = request.Headers is { Count: > 0 };
            bool useProxy = request.UseProxy || needsHeaders;
            NuvioDiagnosticsLog.Write("PLAYER", $"PlayAsync iniciado: {request.Title} (useProxy={useProxy}, headers={request.Headers?.Count ?? 0})");
            // Roda o reset do player nativo em paralelo com o probe HTTP para ganhar tempo no startup
            var resetTask = ResetNativePlayerOnUiThreadAsync();
            DirectUrlProbeResult probe;
            if (_prewarmCache.TryRemove(request.Url, out var warmed) && (DateTimeOffset.UtcNow - warmed.WarmedAt).TotalMinutes < 5)
            {
                probe = warmed.Probe;
                NuvioDiagnosticsLog.Write("PLAYER", $"Prewarm HIT (0ms): {probe.FinalUrl} (head={(probe.HeadBootstrapBytes?.Length ?? 0) / 1024}KB, tail={(probe.TailBootstrapBytes?.Length ?? 0) / 1024}KB)");
            }
            else if (_inFlightProbes.TryGetValue(request.Url, out var inFlightProbe))
            {
                var joinSw = Stopwatch.StartNew();
                try
                {
                    probe = await inFlightProbe.WaitAsync(ct).ConfigureAwait(false);
                    _prewarmCache.TryRemove(request.Url, out _);
                    NuvioDiagnosticsLog.Write("PLAYER", $"Prewarm IN-FLIGHT HIT ({joinSw.ElapsedMilliseconds}ms): {probe.FinalUrl} (head={(probe.HeadBootstrapBytes?.Length ?? 0) / 1024}KB)");
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    probe = await ResolveFinalDirectUrlAsync(request.Url, request.Headers, ct).ConfigureAwait(false);
                }
            }
            else
            {
                probe = await ResolveFinalDirectUrlAsync(request.Url, request.Headers, ct).ConfigureAwait(false);
            }
            if (ct.IsCancellationRequested) return;
            _mkvMetadata = probe.MkvMetadata;
            if (probe.ContentLength >= 131_072)
            {
                var hashUrl = probe.FinalUrl;
                var hashLen = probe.ContentLength;
                var hashHead = probe.HeadChunk64Kb;
                var hashHeaders = request.Headers;
                _ = Task.Run(async () =>
                {
                    var h = await OpenSubtitlesHasher.ComputeAsync(_proxy.UpstreamHttpClient, hashUrl, hashLen, hashHeaders, hashHead, ct).ConfigureAwait(false);
                    if (h is not null)
                    {
                        _openSubtitlesHash = h.Hash;
                        NuvioDiagnosticsLog.Write("PLAYER", $"OpenSubtitles hash calculado: {h.Hash} ({h.FileSize} bytes)");
                    }
                }, ct);
            }
            if (!useProxy && probe.IsOctetStream && !string.IsNullOrEmpty(probe.SniffedMimeType))
            {
                // Samsung mm-player bloqueia Seek/Resume (InvalidState) em HTTPS com Content-Type: application/octet-stream.
                // Roteando via Proxy 127.0.0.1 com Content-Type real (video/x-matroska ou video/mp4) + DLNA_OP=01 libera seek.
                useProxy = true;
                NuvioDiagnosticsLog.Write("PLAYER", $"Octet-stream detectado ({probe.SniffedMimeType}/.{probe.SniffedExtension}) — usando Proxy local para liberar Seek/Resume");
            }

            Action<long, byte[], int, int>? mkvDemuxTap = null;
            Func<Action<long, byte[], int, int>>? mkvDemuxTapFactory = null;
            Dictionary<long, byte>? mkvAssHeaderPatches = null;
            if (_libass.IsAvailable && probe.MkvMetadata is { HasAssSubtitleTrack: true } mkvAssMeta)
            {
                if (!useProxy)
                {
                    useProxy = true;
                    NuvioDiagnosticsLog.Write("SUB", "MKV com faixa ASS detectado — roteando via Proxy local para demux libass Fase 2");
                }
                var assTrackNums = mkvAssMeta.SubtitleTracks
                    .Where(t => t.IsAssOrSsa && t.TrackNumber > 0 && !string.IsNullOrWhiteSpace(t.CodecPrivate))
                    .Select(t => t.TrackNumber)
                    .ToList();
                var patchOffsets = mkvAssMeta.GetAssTrackTypePatchOffsets();
                bool hideInHeader = patchOffsets.Count > 0;
                if (hideInHeader)
                {
                    mkvAssHeaderPatches = new Dictionary<long, byte>(patchOffsets.Count);
                    foreach (var off in patchOffsets)
                    {
                        mkvAssHeaderPatches[off] = 0x20; // Matroska TrackType Control: oculta faixa ASS do mmplayer sem alterar offsets
                    }
                    _assTracksHiddenFromPlayer = true;
                }

                if (assTrackNums.Count > 0)
                {
                    Dictionary<int, IReadOnlyList<MkvContentCompression>>? trackCompressions = null;
                    foreach (var st in mkvAssMeta.SubtitleTracks)
                    {
                        if (st.IsAssOrSsa && st.ContentCompressions is { Count: > 0 })
                        {
                            trackCompressions ??= new Dictionary<int, IReadOnlyList<MkvContentCompression>>();
                            trackCompressions[st.TrackNumber] = st.ContentCompressions;
                        }
                    }

                    // Quando o cabeçalho Tracks ocultou as faixas ASS via 0x11 -> 0x20, o mmplayer da Samsung nem
                    // instancia decodificador de legenda para elas (zero risco de travar em \p1 gigantes ou karaokês),
                    // dispensando mutação de blocos em tempo real; se Tracks não veio no probe, usa EBML Void como fallback.
                    // Cria um demuxer independente por conexão HTTP Range para evitar ResetState() no meio de um Cluster.
                    bool maskBlocks = !hideInHeader;
                    long tsScaleNs = mkvAssMeta.TimestampScaleNs;
                    _mkvAssDemuxerArmed = true;
                    mkvDemuxTapFactory = () =>
                    {
                        var perConnDemuxer = new MkvLiveAssDemuxer(
                            assTrackNums,
                            tsScaleNs,
                            OnMkvAssBlockDemuxed,
                            maskAssBlocksForPlayer: maskBlocks,
                            trackCompressions: trackCompressions);
                        _mkvAssDemuxer = perConnDemuxer;
                        return (offset, buf, idx, len) => perConnDemuxer.Feed(offset, buf, idx, len);
                    };
                    string mode = hideInHeader
                        ? $"TrackType 0x11->0x20 ({patchOffsets.Count} faixa(s) oculta(s) do mmplayer)"
                        : "fallback EBML Void nos clusters";
                    string compNote = trackCompressions is { Count: > 0 } ? $", comprimidas={trackCompressions.Count}" : string.Empty;
                    NuvioDiagnosticsLog.Write("SUB", $"Demuxer MKV ASS armado [{mode}] (faixas={string.Join(",", assTrackNums)}{compNote}, attachmentsOffset={mkvAssMeta.AttachmentsOffset})");
                }
                if (mkvAssMeta.AttachmentsOffset > 0 && probe.ContentLength > mkvAssMeta.AttachmentsOffset)
                {
                    var attachUrl = probe.FinalUrl;
                    var attachOffset = mkvAssMeta.AttachmentsOffset;
                    var attachLen = probe.ContentLength;
                    var attachHeaders = request.Headers;
                    var headBytes = probe.HeadBootstrapBytes;
                    _ = Task.Run(() => FetchAndLoadMkvAttachmentsAsync(attachUrl, attachOffset, attachLen, attachHeaders, headBytes, ct), ct);
                }
            }

            _usingProxy = useProxy;
            string playbackUrl = useProxy
                ? _proxy.RegisterStream(
                    request.Url,
                    request.Headers,
                    probe.SniffedMimeType,
                    probe.SniffedExtension,
                    pinnedResolvedUrl: probe.FinalUrl,
                    headCache: probe.HeadBootstrapBytes,
                    totalContentLength: probe.ContentLength,
                    onStreamBytes: mkvDemuxTap,
                    tailCache: probe.TailBootstrapBytes,
                    tailCacheStartOffset: probe.TailBootstrapStartOffset,
                    bytePatches: mkvAssHeaderPatches,
                    createStreamTap: mkvDemuxTapFactory)
                : probe.FinalUrl;
            _activeUrl = playbackUrl;

            // Em aberturas a frio (sem prewarm), dispara prefetch paralelo dos últimos 128 KB (MKV Cues / MP4 moov) sem bloquear o PrepareAsync
            if (useProxy &&
                probe.TailBootstrapBytes is null &&
                probe.ContentLength > 524_288 &&
                (string.Equals(probe.SniffedExtension, "mkv", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(probe.SniffedExtension, "mp4", StringComparison.OrdinalIgnoreCase)))
            {
                var tailUrl = probe.FinalUrl;
                var tailLen = probe.ContentLength;
                var tailHeaders = request.Headers;
                var registeredProxyUrl = playbackUrl;
                _ = Task.Run(async () =>
                {
                    var tail = await FetchTailChunkAsync(tailUrl, tailLen, tailHeaders, ct).ConfigureAwait(false);
                    if (tail is not null)
                    {
                        _proxy.TryAttachTailCache(registeredProxyUrl, tail.Value.StartOffset, tail.Value.Bytes);
                    }
                }, ct);
            }

            // Prepare available external subtitles and load preferred track without blocking playback start
            _availableExternalSubtitles = request.AvailableSubtitles.ToList();
            if (!string.IsNullOrWhiteSpace(request.SubtitleUrl) &&
                !_availableExternalSubtitles.Any(s => string.Equals(s.Url, request.SubtitleUrl, StringComparison.OrdinalIgnoreCase)))
            {
                _availableExternalSubtitles.Insert(0, new ExternalSubtitleItem
                {
                    Id = "explicit",
                    Url = request.SubtitleUrl,
                    Lang = request.PreferredSubtitleLanguage,
                    Label = "Legenda Selecionada"
                });
            }

            await resetTask.ConfigureAwait(false);

            await RunOnUiAsync(() =>
            {
                _isInPlaybackMode = true;
                StartTelemetryTimer();
                PlaybackModeChanged?.Invoke(true, _activeTitle);
                EmitTelemetryNow();
            }).ConfigureAwait(false);

            int prepareTimeoutSec = probe.ProbeTimedOut ? 7 : 12;
            try
            {
                await SetSourceAndPrepareAsync(playbackUrl, useProxy, request.Headers, ct, prepareTimeoutSec).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception directEx) when (!useProxy && request.AllowProxyFallback && !(probe.ProbeTimedOut && directEx is TimeoutException))
            {
                // Transparently retry via LocalStreamProxy if CDN rejected direct AVPlay connection/redirects
                if (ct.IsCancellationRequested) return;
                _usingProxy = true;
                playbackUrl = _proxy.RegisterStream(request.Url, request.Headers);
                _activeUrl = playbackUrl;
                _lastError = $"Direct falhou ({directEx.Message}); tentando via Proxy 127.0.0.1...";
                UiThreadDispatcher.Post(EmitTelemetryNow);

                await ResetNativePlayerOnUiThreadAsync().ConfigureAwait(false);
                await SetSourceAndPrepareAsync(playbackUrl, viaProxy: true, request.Headers, ct, timeoutSeconds: 10).ConfigureAwait(false);
            }

            if (ct.IsCancellationRequested) return;

            await RunOnUiAsync(() =>
            {
                if (_player is null) return;
                InspectStreamInfo(includeEmbeddedSubtitles: false);
                ApplyCurrentAspectMode();
                if (Math.Abs(_playbackSpeed - 1.0f) > 0.01f)
                {
                    try { _player.SetPlaybackRate(_playbackSpeed); } catch { _playbackSpeed = 1.0f; }
                }
            }).ConfigureAwait(false);

            NuvioDiagnosticsLog.Write("PLAYER", $"Stream pronto: dur={_durationMs}ms, codec={_videoCodec}/{_audioCodec}, buf={_bufferingPercent}%, resume={request.ResumePositionMs}ms");

            bool shouldResume = request.ResumePositionMs > 10_000 && _durationMs > request.ResumePositionMs + 15_000;
            bool resumedBeforeStart = false;
            if (shouldResume)
            {
                try
                {
                    // Keyframe seek (accurate=false) evita decodificação quadro-a-quadro no startup (~1s -> ~200ms)
                    await InvokeSetPlayPositionOnUiAsync((int)request.ResumePositionMs, accurate: false).ConfigureAwait(false);
                    _lastPositionMs = request.ResumePositionMs;
                    _lastCheckpointMs = request.ResumePositionMs;
                    ResetLibassClock(request.ResumePositionMs);
                    resumedBeforeStart = true;
                    NuvioDiagnosticsLog.Write("PLAYER", $"Resume(Ready, keyframe) aplicado -> {request.ResumePositionMs}ms");
                }
                catch (Exception resumeEx)
                {
                    NuvioDiagnosticsLog.Write("PLAYER", $"Resume(Ready) falhou ({resumeEx.Message}) — tentando após Start()");
                }
            }

            await RunOnUiAsync(() =>
            {
                if (_player is null || ct.IsCancellationRequested) return;
                try { _player.DisplaySettings.IsVisible = true; } catch { /* ignore */ }
                _playbackStartedTicks = Environment.TickCount64;
                _lastError = null;
                _player.Start();
                _cachedPlayerState = PlayerState.Playing;
                _playerStateBackoffUntilTicks = 0;
                PlaybackStarted?.Invoke();
                EmitTelemetryNow();
                // Adia enumeração de legendas embutidas (ex.: 36 faixas em animes) para o tick seguinte ao Start()
                UiThreadDispatcher.Post(() =>
                {
                    if (_player is null || ct.IsCancellationRequested || !_isInPlaybackMode) return;
                    InspectEmbeddedSubtitleTracks();
                    EmitTelemetryNow();
                });
            }).ConfigureAwait(false);

            // Samsung Tizen 9/10 compositor refresh: toggling DisplaySettings.IsVisible right after Start()
            // ensures the hardware video plane re-attaches visibly on episode-to-episode transitions without needing Pause().
            if (!ct.IsCancellationRequested)
            {
                await Task.Delay(100, ct).ConfigureAwait(false);
                await RunOnUiAsync(() =>
                {
                    if (_player is null || ct.IsCancellationRequested || _player.State != PlayerState.Playing) return;
                    try
                    {
                        _player.DisplaySettings.IsVisible = false;
                        _player.DisplaySettings.IsVisible = true;
                        ApplyCurrentAspectMode();
                    }
                    catch { /* ignore */ }
                }).ConfigureAwait(false);
            }

            if (shouldResume && !resumedBeforeStart && !ct.IsCancellationRequested)
            {
                await Task.Delay(400, ct).ConfigureAwait(false);
                if (!ct.IsCancellationRequested && _isInPlaybackMode)
                {
                    NuvioDiagnosticsLog.Write("PLAYER", $"Resume(Playing) tentando -> {request.ResumePositionMs}ms");
                    SeekToMs(request.ResumePositionMs, isRemotePartySync: true);
                }
            }
        }
        catch (OperationCanceledException) when (nextCts.IsCancellationRequested)
        {
            // Superseded by a newer play/stop request.
        }
        catch (Exception ex)
        {
            if (nextCts.IsCancellationRequested || !_isInPlaybackMode)
            {
                return;
            }
            _lastError = $"Falha ao iniciar stream: {ex.Message}";
            UiThreadDispatcher.Post(() =>
            {
                EmitTelemetryNow();
                if (_isInPlaybackMode && !_hasVideoStarted && !nextCts.IsCancellationRequested)
                {
                    PlaybackStartupFailed?.Invoke(request, ex.Message);
                }
            });
        }
        finally
        {
            _opLock.Release();
        }
    }

    private async Task SetSourceAndPrepareAsync(
        string playbackUrl,
        bool viaProxy,
        IReadOnlyDictionary<string, string>? headers,
        CancellationToken ct,
        int timeoutSeconds = 12)
    {
        await RunOnUiAsync(() =>
        {
            ct.ThrowIfCancellationRequested();
            EnsureNativePlayerCreated();
            if (!viaProxy && headers is not null)
            {
                if (headers.TryGetValue("User-Agent", out var ua) && !string.IsNullOrWhiteSpace(ua))
                {
                    _player!.UserAgent = ua;
                }
                if (headers.TryGetValue("Cookie", out var cookie) && !string.IsNullOrWhiteSpace(cookie))
                {
                    _player!.Cookie = cookie;
                }
            }
            _player!.SetSource(new MediaUriSource(playbackUrl));
        }).ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();

        // Race PrepareAsync against ct + timeout so dead streams fail over quickly and pressing Back aborts immediately.
        // Note: if _player.PrepareAsync(timeoutCts.Token) cancels first when timeoutCts expires, it throws
        // OperationCanceledException/TaskCanceledException while ct is NOT cancelled — we MUST convert that to
        // TimeoutException (never let PlayAsync swallow it as a user cancel!).
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        var cancelTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reg = timeoutCts.Token.Register(() => cancelTcs.TrySetResult());

        var swPrep = Stopwatch.StartNew();
        NuvioDiagnosticsLog.Write("PLAYER", $"PrepareAsync iniciando ({(viaProxy ? "proxy" : "direct")}, timeout={timeoutSeconds}s)");
        Task? prepareTask = null;
        await RunOnUiAsync(() =>
        {
            ct.ThrowIfCancellationRequested();
            prepareTask = _player!.PrepareAsync(timeoutCts.Token);
        }).ConfigureAwait(false);
        if (prepareTask is null) return;
        var winner = await Task.WhenAny(prepareTask, cancelTcs.Task).ConfigureAwait(false);
        if (winner == cancelTcs.Task || (prepareTask.IsCanceled && !ct.IsCancellationRequested))
        {
            NuvioDiagnosticsLog.Write("PLAYER", $"PrepareAsync abortado/timeout após {swPrep.ElapsedMilliseconds}ms");
            // Force-abort native preparing player on UI thread
            await ForceAbortNativePlayerOnUiThreadAsync().ConfigureAwait(false);
            if (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }
            throw new TimeoutException($"Tempo esgotado ao conectar no stream ({timeoutSeconds}s).");
        }

        try
        {
            await prepareTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            NuvioDiagnosticsLog.Write("PLAYER", $"PrepareAsync timeout interno após {swPrep.ElapsedMilliseconds}ms");
            await ForceAbortNativePlayerOnUiThreadAsync().ConfigureAwait(false);
            throw new TimeoutException($"Tempo esgotado ao conectar no stream ({timeoutSeconds}s).");
        }
        NuvioDiagnosticsLog.Write("PLAYER", $"PrepareAsync pronto em {swPrep.ElapsedMilliseconds}ms");
    }

    /// <summary>
    /// Pré-aquece o redirect, a conexão TCP+TLS, os 256 KB iniciais (HeadCache) e os 128 KB finais (TailCache/Cues) de uma URL em background.
    /// </summary>
    public async Task PrewarmStreamUrlAsync(string rawUrl, IReadOnlyDictionary<string, string>? headers, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return;
        if (_prewarmCache.TryGetValue(rawUrl, out var existing) && (DateTimeOffset.UtcNow - existing.WarmedAt).TotalMinutes < 5)
        {
            return;
        }
        try
        {
            // Single-flight: compartilha o probe em voo com PlayAsync (com timeout interno de 5s) para evitar conexões duplicadas
            var probeTask = _inFlightProbes.GetOrAdd(rawUrl, key => RunAndCleanupProbeAsync(key, headers));
            var probe = await probeTask.WaitAsync(ct).ConfigureAwait(false);
            if (probe.ContentLength > 0 || probe.HeadBootstrapBytes is { Length: > 0 })
            {
                if (_prewarmCache.Count >= 4)
                {
                    _prewarmCache.Clear();
                }
                _prewarmCache[rawUrl] = (DateTimeOffset.UtcNow, probe);

                if (!ct.IsCancellationRequested &&
                    probe.ContentLength > 524_288 &&
                    (string.Equals(probe.SniffedExtension, "mkv", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(probe.SniffedExtension, "mp4", StringComparison.OrdinalIgnoreCase)))
                {
                    var tail = await FetchTailChunkAsync(probe.FinalUrl, probe.ContentLength, headers, ct).ConfigureAwait(false);
                    if (tail is not null && !ct.IsCancellationRequested)
                    {
                        var enriched = probe with
                        {
                            TailBootstrapBytes = tail.Value.Bytes,
                            TailBootstrapStartOffset = tail.Value.StartOffset
                        };
                        _prewarmCache[rawUrl] = (DateTimeOffset.UtcNow, enriched);
                    }
                }
            }
        }
        catch
        {
            // Otimização silenciosa
        }
    }

    private async Task<DirectUrlProbeResult> RunAndCleanupProbeAsync(string rawUrl, IReadOnlyDictionary<string, string>? headers)
    {
        try
        {
            return await ResolveFinalDirectUrlAsync(rawUrl, headers, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _inFlightProbes.TryRemove(rawUrl, out _);
        }
    }

    private async Task<(long StartOffset, byte[] Bytes)?> FetchTailChunkAsync(
        string finalUrl,
        long contentLength,
        IReadOnlyDictionary<string, string>? headers,
        CancellationToken ct)
    {
        if (contentLength <= 524_288 || !Uri.TryCreate(finalUrl, UriKind.Absolute, out var uri))
        {
            return null;
        }
        const int tailSize = 131_072; // 128 KB finais (MKV Cues / MP4 moov)
        long startOffset = contentLength - tailSize;
        long endOffset = contentLength - 1;
        try
        {
            using var tailCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            tailCts.CancelAfter(TimeSpan.FromSeconds(3));
            var rangeHeader = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Range"] = $"bytes={startOffset}-{endOffset}"
            };
            var (resp, _) = await _proxy.SendWithRedirectsAsync(
                HttpMethod.Get,
                uri,
                headers,
                rangeHeader,
                tailCts.Token).ConfigureAwait(false);
            using var _ = resp;
            if ((int)resp.StatusCode != 206)
            {
                return null;
            }
            var buf = new byte[tailSize];
            int read = 0;
            await using var body = await resp.Content.ReadAsStreamAsync(tailCts.Token).ConfigureAwait(false);
            while (read < buf.Length)
            {
                int n = await body.ReadAsync(buf.AsMemory(read, buf.Length - read), tailCts.Token).ConfigureAwait(false);
                if (n <= 0) break;
                read += n;
            }
            if (read <= 0) return null;
            var finalBytes = read == buf.Length ? buf : buf[..read];
            return (startOffset, finalBytes);
        }
        catch
        {
            return null;
        }
    }

    private readonly record struct DirectUrlProbeResult(
        string FinalUrl,
        string? SniffedMimeType,
        string? SniffedExtension,
        bool IsOctetStream,
        MkvContainerMetadata? MkvMetadata = null,
        long ContentLength = -1,
        byte[]? HeadChunk64Kb = null,
        byte[]? HeadBootstrapBytes = null,
        byte[]? TailBootstrapBytes = null,
        long TailBootstrapStartOffset = -1,
        bool ProbeTimedOut = false);

    private async Task<DirectUrlProbeResult> ResolveFinalDirectUrlAsync(
        string rawUrl,
        IReadOnlyDictionary<string, string>? headers,
        CancellationToken ct)
    {
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var origUri) ||
            (origUri.Scheme != Uri.UriSchemeHttp && origUri.Scheme != Uri.UriSchemeHttps) ||
            origUri.IsLoopback)
        {
            return new DirectUrlProbeResult(rawUrl, null, null, false);
        }

        var sw = Stopwatch.StartNew();
        try
        {
            using var resolveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            resolveCts.CancelAfter(TimeSpan.FromSeconds(5));
            // Lê até 256 KB usando o mesmo pool TCP+TLS aquecido do LocalStreamProxy (evita segundo handshake e alimenta o HeadCache em 0ms)
            var rangeHeader = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Range"] = "bytes=0-262143"
            };
            var (resp, finalUri) = await _proxy.SendWithRedirectsAsync(
                HttpMethod.Get,
                origUri,
                headers,
                rangeHeader,
                resolveCts.Token).ConfigureAwait(false);
            using var _ = resp;

            var headerBuf = new byte[262144];
            int headerRead = 0;
            try
            {
                await using var bodyStream = await resp.Content.ReadAsStreamAsync(resolveCts.Token).ConfigureAwait(false);
                while (headerRead < headerBuf.Length)
                {
                    int n = await bodyStream.ReadAsync(headerBuf.AsMemory(headerRead, headerBuf.Length - headerRead), resolveCts.Token).ConfigureAwait(false);
                    if (n <= 0) break;
                    headerRead += n;
                }
            }
            catch { /* ignore partial header read */ }

            var (sniffedMime, sniffedExt) = SniffContainerFromMagic(headerBuf, headerRead, origUri.AbsolutePath);
            var contentLen = resp.Content.Headers.ContentRange?.Length
                ?? resp.Content.Headers.ContentLength
                ?? -1;
            MkvContainerMetadata? mkvMeta = null;
            if (string.Equals(sniffedExt, "mkv", StringComparison.OrdinalIgnoreCase) && headerRead >= 64)
            {
                mkvMeta = MkvTrackMetadataParser.TryParse(headerBuf, headerRead);
                if (mkvMeta is { IsTracksIncomplete: true, TracksOffset: >= 0 } && contentLen > mkvMeta.TracksOffset)
                {
                    using var tracksCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    tracksCts.CancelAfter(TimeSpan.FromSeconds(6));
                    var completeMeta = await FetchCompleteMkvTracksAsync(finalUri, headers, mkvMeta, contentLen, tracksCts.Token).ConfigureAwait(false);
                    if (completeMeta is not null)
                    {
                        mkvMeta = completeMeta;
                    }
                }
            }
            byte[]? fullHead64 = null;
            if (headerRead >= 65536)
            {
                fullHead64 = new byte[65536];
                Buffer.BlockCopy(headerBuf, 0, fullHead64, 0, 65536);
            }
            byte[]? bootstrapHead = null;
            if (headerRead > 0 && (int)resp.StatusCode is 200 or 206)
            {
                bootstrapHead = headerRead == headerBuf.Length ? headerBuf : headerBuf[..headerRead];
            }

            sw.Stop();
            var acceptRanges = resp.Headers.AcceptRanges.Count > 0
                ? string.Join(",", resp.Headers.AcceptRanges)
                : "none";
            var contentType = resp.Content.Headers.ContentType?.MediaType ?? "unknown";
            bool isOctet = contentType.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase) ||
                           contentType.Equals("binary/octet-stream", StringComparison.OrdinalIgnoreCase) ||
                           contentType.Equals("unknown", StringComparison.OrdinalIgnoreCase);
            string mkvInfo = mkvMeta is not null
                ? $", mkvTracks={mkvMeta.AudioTracks.Count}a/{mkvMeta.SubtitleTracks.Count}s"
                : string.Empty;

            if (finalUri is not null &&
                (finalUri.Scheme == Uri.UriSchemeHttp || finalUri.Scheme == Uri.UriSchemeHttps) &&
                !string.Equals(finalUri.AbsoluteUri, rawUrl, StringComparison.Ordinal))
            {
                NuvioDiagnosticsLog.Write("PLAYER", $"Redirect resolvido ({sw.ElapsedMilliseconds}ms): {origUri.Host} -> {finalUri.Host} (HTTP {(int)resp.StatusCode}, ranges={acceptRanges}, type={contentType}, sniff={sniffedExt ?? "?"}, len={contentLen}, head={headerRead / 1024}KB{mkvInfo})");
                return new DirectUrlProbeResult(finalUri.AbsoluteUri, sniffedMime, sniffedExt, isOctet, mkvMeta, contentLen, fullHead64, bootstrapHead);
            }

            NuvioDiagnosticsLog.Write("PLAYER", $"URL direta ({sw.ElapsedMilliseconds}ms): {origUri.Host} (HTTP {(int)resp.StatusCode}, ranges={acceptRanges}, type={contentType}, sniff={sniffedExt ?? "?"}, len={contentLen}, head={headerRead / 1024}KB{mkvInfo})");
            return new DirectUrlProbeResult(rawUrl, sniffedMime, sniffedExt, isOctet, mkvMeta, contentLen, fullHead64, bootstrapHead);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            sw.Stop();
            bool timedOut = ex is OperationCanceledException or TimeoutException;
            NuvioDiagnosticsLog.Write("PLAYER", $"Redirect probe ignorado ({sw.ElapsedMilliseconds}ms): {ex.GetType().Name}");
            return new DirectUrlProbeResult(rawUrl, null, null, false, ProbeTimedOut: timedOut);
        }
    }

    private static (string? Mime, string? Ext) SniffContainerFromMagic(byte[] data, int len, string urlPath)
    {
        if (len >= 4)
        {
            // MKV / WebM (EBML header: 1A 45 DF A3)
            if (data[0] == 0x1A && data[1] == 0x45 && data[2] == 0xDF && data[3] == 0xA3)
            {
                return ("video/x-matroska", "mkv");
            }
            // MP4 / MOV (bytes 4..7 == 'ftyp')
            if (len >= 8 && data[4] == (byte)'f' && data[5] == (byte)'t' && data[6] == (byte)'y' && data[7] == (byte)'p')
            {
                return ("video/mp4", "mp4");
            }
            // AVI (RIFF)
            if (data[0] == (byte)'R' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'F')
            {
                return ("video/x-msvideo", "avi");
            }
            // MPEG-TS
            if (data[0] == 0x47)
            {
                return ("video/mp2t", "ts");
            }
        }

        var lower = (urlPath ?? string.Empty).ToLowerInvariant();
        if (lower.EndsWith(".mkv", StringComparison.Ordinal)) return ("video/x-matroska", "mkv");
        if (lower.EndsWith(".mp4", StringComparison.Ordinal)) return ("video/mp4", "mp4");
        if (lower.EndsWith(".webm", StringComparison.Ordinal)) return ("video/webm", "webm");
        return (null, null);
    }

    private Task ForceAbortNativePlayerOnUiThreadAsync() =>
        RunOnUiAsync(() =>
        {
            if (_player is null) return;
            try
            {
                if (_player.State is PlayerState.Playing or PlayerState.Paused) _player.Stop();
            }
            catch { }
            try
            {
                if (_player.State != PlayerState.Idle) _player.Unprepare();
            }
            catch
            {
                try { _player.Dispose(); } catch { }
                _player = null;
            }
        });

    /// <summary>
    /// Reproduz um trailer inline diretamente no plano de fundo do Hero da Home (sem abrir PlayerOverlayView).
    /// Mantém a janela opaca até o primeiro frame ficar pronto e só então notifica InlineTrailerStateChanged(true).
    /// </summary>
    public async Task<bool> PlayInlineTrailerAsync(
        string url,
        IReadOnlyDictionary<string, string>? headers,
        string title,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url) || _isInPlaybackMode) return false;

        var nextCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var prevCts = Interlocked.Exchange(ref _inlineTrailerCts, nextCts);
        try { prevCts?.Cancel(); } catch { }

        await _opLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var token = nextCts.Token;
            if (token.IsCancellationRequested || _isInPlaybackMode) return false;

            await ResetNativePlayerOnUiThreadAsync().ConfigureAwait(false);
            if (token.IsCancellationRequested || _isInPlaybackMode) return false;

            bool useProxy = headers is { Count: > 0 };
            var probe = await ResolveFinalDirectUrlAsync(url, headers, token).ConfigureAwait(false);
            if (token.IsCancellationRequested || _isInPlaybackMode) return false;

            if (!useProxy && probe.IsOctetStream && !string.IsNullOrEmpty(probe.SniffedMimeType))
            {
                useProxy = true;
            }

            string playbackUrl = useProxy
                ? _proxy.RegisterStream(
                    url,
                    headers,
                    probe.SniffedMimeType,
                    probe.SniffedExtension,
                    pinnedResolvedUrl: probe.FinalUrl,
                    headCache: probe.HeadBootstrapBytes,
                    totalContentLength: probe.ContentLength,
                    tailCache: probe.TailBootstrapBytes,
                    tailCacheStartOffset: probe.TailBootstrapStartOffset)
                : probe.FinalUrl;

            _isInlineTrailerPlaying = true;
            NuvioDiagnosticsLog.Write("PLAYER", $"Trailer inline no Hero iniciando: {title} (proxy={useProxy})");

            await SetSourceAndPrepareAsync(playbackUrl, useProxy, headers, token).ConfigureAwait(false);
            if (token.IsCancellationRequested || _isInPlaybackMode || !_isInlineTrailerPlaying)
            {
                _isInlineTrailerPlaying = false;
                await ForceAbortNativePlayerOnUiThreadAsync().ConfigureAwait(false);
                return false;
            }

            await RunOnUiAsync(() =>
            {
                if (_player is null || token.IsCancellationRequested || _isInPlaybackMode || !_isInlineTrailerPlaying) return;
                try
                {
                    _player.DisplaySettings.Mode = PlayerDisplayMode.CroppedFull;
                    _player.DisplaySettings.IsVisible = true;
                }
                catch { /* ignore */ }
                _player.Start();
                InlineTrailerStateChanged?.Invoke(true);
            }).ConfigureAwait(false);

            if (!token.IsCancellationRequested && _isInlineTrailerPlaying && !_isInPlaybackMode)
            {
                await Task.Delay(100, token).ConfigureAwait(false);
                await RunOnUiAsync(() =>
                {
                    if (_player is null || token.IsCancellationRequested || !_isInlineTrailerPlaying || _player.State != PlayerState.Playing) return;
                    try
                    {
                        _player.DisplaySettings.IsVisible = false;
                        _player.DisplaySettings.IsVisible = true;
                        _player.DisplaySettings.Mode = PlayerDisplayMode.CroppedFull;
                    }
                    catch { /* ignore */ }
                }).ConfigureAwait(false);
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            NuvioDiagnosticsLog.Write("PLAYER", $"Trailer inline falhou: {ex.Message}");
            bool wasActive = _isInlineTrailerPlaying;
            _isInlineTrailerPlaying = false;
            await ForceAbortNativePlayerOnUiThreadAsync().ConfigureAwait(false);
            if (wasActive)
            {
                UiThreadDispatcher.Post(() => InlineTrailerStateChanged?.Invoke(false));
            }
            return false;
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async Task StopInlineTrailerAsync()
    {
        var prevCts = Interlocked.Exchange(ref _inlineTrailerCts, null);
        try { prevCts?.Cancel(); } catch { }

        bool wasActive = _isInlineTrailerPlaying;
        _isInlineTrailerPlaying = false;
        if (_isInPlaybackMode) return;

        await RunOnUiAsync(() =>
        {
            if (_isInPlaybackMode || _player is null) return;
            try
            {
                if (_player.State is PlayerState.Playing or PlayerState.Paused) _player.Stop();
                if (_player.State != PlayerState.Idle) _player.Unprepare();
            }
            catch
            {
                try { _player.Dispose(); } catch { }
                _player = null;
            }
        }).ConfigureAwait(false);

        if (wasActive)
        {
            NuvioDiagnosticsLog.Write("PLAYER", "Trailer inline no Hero encerrado");
        }
    }

    public async Task StopAsync()
    {
        // 1. IMMEDIATELY cancel any in-flight PlayAsync/PrepareAsync BEFORE touching _opLock (fixes Back freeze!)
        var prevCts = Interlocked.Exchange(ref _activePlayCts, null);
        try { prevCts?.Cancel(); } catch { }

        var reqSnapshot = _activeRequest;
        long posSnapshot = _lastPositionMs;
        long durSnapshot = _durationMs;
        bool wasInPlayback = _isInPlaybackMode;
        bool wasEmulatorPreview = _isEmulatorPreview;

        // 2. IMMEDIATELY exit playback mode on the UI thread & abort any stuck native PrepareAsync (0ms response!)
        await RunOnUiAsync(() =>
        {
            if (!wasEmulatorPreview && reqSnapshot is not null && posSnapshot >= 5_000)
            {
                ProgressCheckpoint?.Invoke(reqSnapshot, posSnapshot, durSnapshot);
            }

            _seekSessionId++;
            _isSeekInFlight = false;
            _isRemotePartySeekInFlight = false;
            _shuttlePauseHold = false;
            _queuedSeekTargetMs = null;
            _queuedSeekIsRemoteParty = false;
            _seekLockUntilTicks = 0;
            _seekLockTargetMs = 0;

            _isInPlaybackMode = false;
            _cachedPlayerState = PlayerState.Idle;
            _playerStateBackoffUntilTicks = 0;
            _isEmulatorPreview = false;
            _previewPaused = false;
            _hudVisibleHint = false;
            StopTelemetryTimer();
            _isLoadingVideo = false;
            _hasVideoStarted = false;
            _currentSubtitleText = string.Empty;
            _embeddedSubtitleText = string.Empty;
            EmitSubtitleIfChanged();

            if (wasInPlayback)
            {
                // Restore opaque window / shield BEFORE destroying the native hardware video plane!
                try { PlaybackExiting?.Invoke(); } catch { /* ignore */ }
            }

            if (!wasEmulatorPreview && _player is not null)
            {
                try
                {
                    if (_player.State is PlayerState.Playing or PlayerState.Paused) _player.Stop();
                    if (_player.State != PlayerState.Idle) _player.Unprepare();
                }
                catch
                {
                    try { _player.Dispose(); } catch { }
                    _player = null;
                }
            }

            if (wasInPlayback)
            {
                PlaybackModeChanged?.Invoke(false, string.Empty);
            }
            EmitTelemetryNow();
        }).ConfigureAwait(false);

        if (wasEmulatorPreview)
        {
            return;
        }

        // 3. Best-effort short lock sync to guarantee ResetNativePlayer completes if PlayAsync was winding down
        if (await _opLock.WaitAsync(1500).ConfigureAwait(false))
        {
            try
            {
                if (!_isInPlaybackMode)
                {
                    await ResetNativePlayerOnUiThreadAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                _opLock.Release();
            }
        }
    }

    public void EnterEmulatorPreview(
        StreamPlaybackRequest request,
        List<PlayerTrackOption> audioTracks,
        int selectedAudioIdx,
        List<PlayerTrackOption> embeddedSubtitles,
        List<ExternalSubtitleItem> externalSubtitles,
        long initialPositionMs = 18_000,
        long durationMs = 2_940_000)
    {
        _isEmulatorPreview = true;
        _previewPaused = false;
        ResetPlaybackMetadata(request);
        _isInPlaybackMode = true;
        _isLoadingVideo = false;
        _hasVideoStarted = true;
        _durationMs = durationMs;
        _lastPositionMs = initialPositionMs;
        _bufferedPositionMs = Math.Min(durationMs, initialPositionMs + 900_000);
        _bufferingPercent = 100;
        _videoCodec = "hevc";
        _audioCodec = "eac3";
        _resolution = "3840x2160";
        _fps = 23.98;
        _audioChannels = 6;
        _audioSampleRateHz = 48_000;
        _audioBitrateKbps = 768;

        _audioTracks = audioTracks;
        _audioTrackCount = audioTracks.Count;
        _selectedAudioTrack = Math.Clamp(selectedAudioIdx, 0, Math.Max(0, audioTracks.Count - 1));
        _audioTrackLabel = _audioTracks.Count > 0
            ? (_audioTracks[_selectedAudioTrack].DisplayName ?? _audioTracks[_selectedAudioTrack].Label)
            : "-";

        _embeddedSubtitleTracks = embeddedSubtitles;
        _subtitleTrackCount = embeddedSubtitles.Count;
        _availableExternalSubtitles = externalSubtitles;

        var activeLang = _audioTracks.Count > 0 ? _audioTracks[_selectedAudioTrack].Language : "por";
        ApplySmartSubtitleForAudio(activeLang, resetSync: true, notifyUser: false);

        StartTelemetryTimer();
        EmitTelemetryNow();
    }

    /// <summary>
    /// Holds the video frozen/paused immediately during 1x..5x shuttle scrubbing so the video
    /// never keeps playing or auto-resumes from an in-flight seek while the user is scrubbing.
    /// </summary>
    public void SetShuttlePauseHold(bool active)
    {
        _shuttlePauseHold = active;
        if (!active) return;

        _resumeAfterSeek = false;
        if (_isEmulatorPreview)
        {
            _previewPaused = true;
            return;
        }
        if (_player is null) return;
        try
        {
            if (SafeGetPlayerState(_player) == PlayerState.Playing)
            {
                _player.Pause();
                OnPlaybackPauseStateChangedOnUi(isPaused: true);
            }
        }
        catch { }
    }

    public void Pause()
    {
        UiThreadDispatcher.Post(() =>
        {
            if (_isEmulatorPreview)
            {
                if (_previewPaused) return;
                _previewPaused = true;
                ManualPauseChanged?.Invoke(true);
                EmitTelemetryNow();
                return;
            }
            if (_player is null || SafeGetPlayerState(_player) != PlayerState.Playing) return;
            try
            {
                _player.Pause();
                OnPlaybackPauseStateChangedOnUi(isPaused: true);
                ManualPauseChanged?.Invoke(true);
                EmitTelemetryNow();
                EmitProgressCheckpointAsync();
            }
            catch (Exception ex)
            {
                _lastError = $"Pause erro: {ex.Message}";
                EmitTelemetryNow();
            }
        });
    }

    public void Resume()
    {
        UiThreadDispatcher.Post(() =>
        {
            if (_isEmulatorPreview)
            {
                if (!_previewPaused) return;
                _previewPaused = false;
                ManualPauseChanged?.Invoke(false);
                EmitTelemetryNow();
                return;
            }
            if (_player is null || SafeGetPlayerState(_player) is not (PlayerState.Paused or PlayerState.Ready)) return;
            try
            {
                _player.Start();
                OnPlaybackPauseStateChangedOnUi(isPaused: false);
                ManualPauseChanged?.Invoke(false);
                EmitTelemetryNow();
            }
            catch (Exception ex)
            {
                _lastError = $"Resume erro: {ex.Message}";
                EmitTelemetryNow();
            }
        });
    }

    public void TogglePlayPause()
    {
        UiThreadDispatcher.Post(() =>
        {
            if (_isEmulatorPreview)
            {
                _previewPaused = !_previewPaused;
                ManualPauseChanged?.Invoke(_previewPaused);
                EmitTelemetryNow();
                return;
            }
            if (_player is null) return;
            try
            {
                if (_player.State == PlayerState.Playing)
                {
                    _player.Pause();
                    OnPlaybackPauseStateChangedOnUi(isPaused: true);
                    ManualPauseChanged?.Invoke(true);
                    EmitTelemetryNow();
                    EmitProgressCheckpointAsync();
                    return;
                }
                else if (_player.State is PlayerState.Paused or PlayerState.Ready)
                {
                    _player.Start();
                    OnPlaybackPauseStateChangedOnUi(isPaused: false);
                    ManualPauseChanged?.Invoke(false);
                }
                EmitTelemetryNow();
            }
            catch (Exception ex)
            {
                _lastError = $"Play/Pause erro: {ex.Message}";
                EmitTelemetryNow();
            }
        });
    }

    public void SetPlaybackSpeed(float rate)
    {
        float clamped = Math.Clamp(rate, 0.25f, 2.0f);
        UiThreadDispatcher.Post(() =>
        {
            _playbackSpeed = clamped;
            if (_player is not null && SafeGetPlayerState(_player) is PlayerState.Ready or PlayerState.Playing or PlayerState.Paused)
            {
                try
                {
                    _player.SetPlaybackRate(clamped);
                    _lastError = null;
                }
                catch (Exception ex)
                {
                    _playbackSpeed = 1.0f;
                    _lastError = $"Velocidade não suportada neste stream: {ex.Message}";
                }
            }
            EmitTelemetryNow();
        });
    }

    public void SetReplayGain(bool enabled)
    {
        UiThreadDispatcher.Post(() =>
        {
            _replayGainEnabled = enabled;
            if (_player is not null)
            {
                try { _player.ReplayGain = enabled; } catch { /* unsupported on model */ }
            }
            EmitTelemetryNow();
        });
    }

    public void AdjustVolume(float delta)
    {
        float nextVol = Math.Clamp(_volume + delta, 0f, 1.0f);
        _volume = nextVol;
        if (_volume > 0f && _isMuted)
        {
            _isMuted = false;
        }

        UiThreadDispatcher.Post(() =>
        {
            if (_player is not null)
            {
                try
                {
                    _player.Volume = _volume;
                    if (_volume > 0f && _player.Muted)
                    {
                        _player.Muted = false;
                    }
                }
                catch (Exception ex)
                {
                    NuvioDiagnosticsLog.Write("PLAYER", $"Player.Volume falhou: {ex.Message}");
                }
            }

            NuvioDiagnosticsLog.Write("PLAYER", $"Volume interno do player -> {Math.Round(_volume * 100)}%");
            EmitTelemetryNow();
        });
    }

    public void ToggleMute()
    {
        _isMuted = !_isMuted;
        UiThreadDispatcher.Post(() =>
        {
            if (_player is not null)
            {
                try { _player.Muted = _isMuted; } catch { /* ignore */ }
            }
            EmitTelemetryNow();
        });
    }

    public List<SubtitleCue> GetNearbySubtitleCues(long positionMs, int windowMs = 180_000) =>
        _externalSubtitles.GetCuesNearPosition(positionMs, windowMs);

    public void ToggleSubtitlesEnabled()
    {
        UiThreadDispatcher.Post(() =>
        {
            if (_useExternalSubtitles || _selectedSubtitleTrack >= 0)
            {
                if (_useExternalSubtitles) _lastActiveExternalSubIndex = _selectedExternalSubtitleIndex;
                if (_selectedSubtitleTrack >= 0) _lastActiveEmbeddedSubTrack = _selectedSubtitleTrack;
                _selectedExternalSubtitleIndex = -1;
                DisableSubtitles();
                EmitSubtitleIfChanged();
                EmitTelemetryNow();
                return;
            }

            if (_lastActiveExternalSubIndex >= 0 && _lastActiveExternalSubIndex < _availableExternalSubtitles.Count)
            {
                SelectExternalSubtitle(_lastActiveExternalSubIndex);
            }
            else if (_lastActiveEmbeddedSubTrack >= 0 && _lastActiveEmbeddedSubTrack < _subtitleTrackCount)
            {
                SelectEmbeddedSubtitle(_lastActiveEmbeddedSubTrack, _subtitleTrackCount);
            }
            else if (_availableExternalSubtitles.Count > 0)
            {
                SelectExternalSubtitle(0);
            }
            else if (_subtitleTrackCount > 0)
            {
                SelectEmbeddedSubtitle(0, _subtitleTrackCount);
            }
        });
    }

    public void SeekByMs(int deltaMs)
    {
        UiThreadDispatcher.Post(() =>
        {
            long basePos = _queuedSeekTargetMs ?? _lastPositionMs;
            ExecuteCoalescedSeekOnUi(basePos + deltaMs);
        });
    }

    public void SeekToMs(long positionMs, bool resumeAfterSeek = false, bool isRemotePartySync = false)
    {
        UiThreadDispatcher.Post(() =>
        {
            if (resumeAfterSeek)
            {
                _resumeAfterSeek = true;
            }
            ExecuteCoalescedSeekOnUi(positionMs, isRemotePartySync);
        });
    }

    private void ExecuteCoalescedSeekOnUi(long positionMs, bool isRemotePartySync = false)
    {
        long maxPos = _durationMs > 1000
            ? _durationMs - 1000
            : (_durationMs > 0 ? _durationMs : int.MaxValue);
        long target = Math.Clamp(positionMs, 0L, maxPos);

        if (!isRemotePartySync && PartySeekInterceptor is not null)
        {
            var filtered = PartySeekInterceptor(target);
            if (!filtered.HasValue)
            {
                _resumeAfterSeek = false;
                return;
            }
            target = Math.Clamp(filtered.Value, 0L, maxPos);
        }

        // Atualiza posição e legenda imediatamente para feedback instantâneo sem efeito elástico
        _lastPositionMs = target;
        if (!isRemotePartySync)
        {
            UserSeekPerformed?.Invoke(target);
        }
        _seekLockTargetMs = target;
        _seekLockUntilTicks = Environment.TickCount64 + 1800;
        ResetLibassClock(target);

        Interlocked.Increment(ref _libassGeneration);
        FlushLibassQueueAndDisplayState();
        _libass.FlushLiveEvents();
        if (_libassHasRealMkvDemuxChunks && _activeLibassMkvTrackNumber > 0)
        {
            ReplayBufferedMkvAssBlocks(_activeLibassMkvTrackNumber, target);
        }
        if (_useExternalSubtitles)
        {
            _currentSubtitleText = _externalSubtitles.FindActiveText(_lastPositionMs, _subtitleDelayMs);
        }
        else if (_selectedSubtitleTrack >= 0)
        {
            _embeddedSubtitleText = string.Empty;
            _currentSubtitleText = string.Empty;
        }
        RenderLibassIfActive(useInterpolatedTime: false, forceImmediate: true);
        EmitSubtitleIfChanged();
        EmitTelemetryNow();

        if (_isEmulatorPreview || _player is null)
        {
            if (_isEmulatorPreview && _resumeAfterSeek)
            {
                _resumeAfterSeek = false;
                if (_previewPaused)
                {
                    _previewPaused = false;
                    if (!isRemotePartySync)
                    {
                        ManualPauseChanged?.Invoke(false);
                    }
                    EmitTelemetryNow();
                }
            }
            return;
        }
        if (SafeGetPlayerState(_player) is not (PlayerState.Playing or PlayerState.Paused or PlayerState.Ready))
        {
            _resumeAfterSeek = false;
            return;
        }

        if (_isSeekInFlight)
        {
            _queuedSeekTargetMs = target;
            _queuedSeekIsRemoteParty = isRemotePartySync;
            return;
        }

        _isSeekInFlight = true;
        _isRemotePartySeekInFlight = isRemotePartySync;
        int sessionId = _seekSessionId;
        UiThreadDispatcher.Post(() =>
        {
            if (sessionId == _seekSessionId && _isSeekInFlight)
            {
                SeekLoadingStateChanged?.Invoke(true);
            }
        });
        _ = RunNativeSeekLoopAsync(target, sessionId, isRemotePartySync);
    }

    private async Task InvokeSetPlayPositionOnUiAsync(int positionMs, bool accurate)
    {
        Task? seekTask = null;
        await RunOnUiAsync(() =>
        {
            if (_player is not null)
            {
                seekTask = _player.SetPlayPositionAsync(positionMs, accurate);
            }
        }).ConfigureAwait(false);
        if (seekTask is not null)
        {
            await seekTask.ConfigureAwait(false);
        }
    }

    private async Task RunNativeSeekLoopAsync(long initialTarget, int sessionId, bool initialIsRemotePartySync)
    {
        long target = initialTarget;
        bool isRemotePartySync = initialIsRemotePartySync;
        try
        {
            while (sessionId == _seekSessionId &&
                   _isInPlaybackMode &&
                   _player is not null &&
                   _player.State is PlayerState.Playing or PlayerState.Paused or PlayerState.Ready)
            {
                _isRemotePartySeekInFlight = isRemotePartySync;
                int nativeTarget = (int)Math.Clamp(target, 0L, int.MaxValue);
                long beforePos = 0;
                try { beforePos = _player.GetPlayPosition(); } catch { }
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var initialState = _player.State;
                bool preferAccurate = isRemotePartySync;
                NuvioDiagnosticsLog.Write("PLAYER", $"Seek -> {nativeTarget}ms (atual={beforePos}ms, dur={_durationMs}ms, state={initialState}, buf={_bufferingPercent}%, accurate={preferAccurate})");

                try
                {
                    // Watch Party usa seek preciso (accurate=true) para evitar salto de keyframe (±2s) e loop de correção;
                    // seeks manuais usam keyframe (accurate=false) para scrubbing rápido.
                    await InvokeSetPlayPositionOnUiAsync(nativeTarget, preferAccurate);
                }
                catch (Exception primaryEx)
                {
                    if (initialState == PlayerState.Playing && _player is not null && sessionId == _seekSessionId)
                    {
                        NuvioDiagnosticsLog.Write("PLAYER", $"Seek(Playing, accurate={preferAccurate}) falhou ({primaryEx.Message}) — tentando Pause -> Seek -> Start");
                        bool didPause = false;
                        try
                        {
                            await RunOnUiAsync(() =>
                            {
                                if (_player is not null && _player.State == PlayerState.Playing)
                                {
                                    _player.Pause();
                                    didPause = true;
                                }
                            });
                            await Task.Delay(60);
                            try
                            {
                                await InvokeSetPlayPositionOnUiAsync(nativeTarget, preferAccurate);
                            }
                            catch
                            {
                                await InvokeSetPlayPositionOnUiAsync(nativeTarget, !preferAccurate);
                            }
                        }
                        finally
                        {
                            if (didPause && !_shuttlePauseHold && sessionId == _seekSessionId && _isInPlaybackMode)
                            {
                                await RunOnUiAsync(() =>
                                {
                                    try
                                    {
                                        if (!_shuttlePauseHold && _player is not null && _player.State == PlayerState.Paused) _player.Start();
                                    }
                                    catch { }
                                });
                            }
                        }
                    }
                    else
                    {
                        NuvioDiagnosticsLog.Write("PLAYER", $"Seek(accurate={preferAccurate}) falhou ({primaryEx.Message}), tentando accurate={!preferAccurate}");
                        await InvokeSetPlayPositionOnUiAsync(nativeTarget, !preferAccurate);
                    }
                }

                sw.Stop();
                long afterPos = 0;
                try { afterPos = _player?.GetPlayPosition() ?? 0; } catch { }

                // Se um retrocesso curto (-10s/-20s) com accurate=false caiu no mesmo keyframe à frente,
                // refaz com accurate=true para garantir que o vídeo realmente volte no tempo!
                if (nativeTarget < beforePos &&
                    (beforePos - nativeTarget) >= 3_000 &&
                    afterPos >= beforePos - 2_500 &&
                    sessionId == _seekSessionId &&
                    _isInPlaybackMode &&
                    _player is not null)
                {
                    NuvioDiagnosticsLog.Write("PLAYER", $"Seek(-back) caiu no mesmo keyframe (alvo={nativeTarget}ms, real={afterPos}ms, antes={beforePos}ms) — tentando accurate=true");
                    try
                    {
                        await InvokeSetPlayPositionOnUiAsync(nativeTarget, true);
                        try { afterPos = _player?.GetPlayPosition() ?? afterPos; } catch { }
                    }
                    catch { /* keep keyframe seek result */ }
                }

                NuvioDiagnosticsLog.Write("PLAYER", $"Seek pronto em {sw.ElapsedMilliseconds}ms: alvo={nativeTarget}ms, real={afterPos}ms");

                if (sessionId != _seekSessionId)
                {
                    return;
                }

                if (_queuedSeekTargetMs is { } nextTarget)
                {
                    _queuedSeekTargetMs = null;
                    isRemotePartySync = _queuedSeekIsRemoteParty;
                    _queuedSeekIsRemoteParty = false;
                    target = nextTarget;
                    continue;
                }
                break;
            }
        }
        catch (Exception ex)
        {
            if (sessionId == _seekSessionId)
            {
                _lastError = $"Seek erro: {ex.Message}";
                NuvioDiagnosticsLog.Write("PLAYER", $"Seek ERRO: {ex.GetType().Name}: {ex.Message}");
            }
        }
        finally
        {
            if (sessionId == _seekSessionId)
            {
                bool completedRemotePartySync = _isRemotePartySeekInFlight;
                _isSeekInFlight = false;
                _isRemotePartySeekInFlight = false;
                _queuedSeekTargetMs = null;
                _queuedSeekIsRemoteParty = false;
                _seekLockUntilTicks = Environment.TickCount64 + 1500;
                bool shouldResume = _resumeAfterSeek && !_shuttlePauseHold;
                _resumeAfterSeek = false;
                if (shouldResume && _isInPlaybackMode)
                {
                    UiThreadDispatcher.Post(() =>
                    {
                        try
                        {
                            if (!_shuttlePauseHold && _player is not null && _player.State is PlayerState.Paused or PlayerState.Ready)
                            {
                                _player.Start();
                                if (!completedRemotePartySync)
                                {
                                    ManualPauseChanged?.Invoke(false);
                                }
                            }
                        }
                        catch { }
                        SeekLoadingStateChanged?.Invoke(false);
                        EmitTelemetryNow();
                    });
                }
                else
                {
                    UiThreadDispatcher.Post(() =>
                    {
                        SeekLoadingStateChanged?.Invoke(false);
                        EmitTelemetryNow();
                    });
                }
            }
        }
    }

    public void CycleAudioTrack()
    {
        UiThreadDispatcher.Post(() =>
        {
            if (_player is null) return;
            if (_audioTrackCount <= 1)
            {
                _lastError = _audioTrackCount == 1 ? "Stream possui apenas 1 faixa de áudio." : "Nenhuma faixa de áudio detectada.";
                EmitTelemetryNow();
                return;
            }
            int current = Math.Max(0, _selectedAudioTrack);
            SelectAudioTrackInternal((current + 1) % _audioTrackCount);
        });
    }

    public void SelectAudioTrack(int trackIndex) =>
        UiThreadDispatcher.Post(() => SelectAudioTrackInternal(trackIndex));

    private void SelectAudioTrackInternal(int trackIndex)
    {
        if (trackIndex < 0 || trackIndex >= _audioTrackCount) return;
        if (_isEmulatorPreview)
        {
            _selectedAudioTrack = trackIndex;
            var pTrack = _audioTracks[trackIndex];
            _audioTrackLabel = pTrack.DisplayName ?? pTrack.Label;
            _audioChannels = pTrack.ChannelBadge == "2.0" ? 2 : 6;
            if (!string.IsNullOrWhiteSpace(pTrack.Language)) AudioLanguagePreferenceChanged?.Invoke(pTrack.Language.Trim());
            ApplySmartSubtitleForAudio(pTrack.Language, resetSync: true, notifyUser: true);
            EmitTelemetryNow();
            return;
        }
        if (_player is null) return;
        try
        {
            _player.AudioTrackInfo.Selected = trackIndex;
            _selectedAudioTrack = trackIndex;
            TryRefreshAudioProperties();

            var track = trackIndex < _audioTracks.Count ? _audioTracks[trackIndex] : null;
            var lang = track?.Language ?? SafeTrackLanguage(_player.AudioTrackInfo, trackIndex);
            _audioTrackLabel = track?.DisplayName ?? TrackLanguageHelper.FormatLanguageName(lang, trackIndex + 1);
            _lastError = null;
            if (!string.IsNullOrWhiteSpace(lang)) AudioLanguagePreferenceChanged?.Invoke(lang.Trim());

            // Smart automatic subtitle matching:
            // - Foreign audio (e.g. Japanese/English) -> auto-enable & sync PT-BR full subtitle
            // - Native Portuguese audio -> auto-enable PT-BR Forced subtitle (or turn full subtitles Off)
            ApplySmartSubtitleForAudio(lang, resetSync: true, notifyUser: true);
            EmitTelemetryNow();
        }
        catch (Exception ex)
        {
            _lastError = $"Erro ao trocar áudio: {ex.Message}";
            EmitTelemetryNow();
        }
    }

    private void TryRefreshAudioProperties()
    {
        if (_player is null) return;
        try
        {
            _audioCodec = _player.StreamInfo.GetAudioCodec() ?? _audioCodec;
            var ap = _player.StreamInfo.GetAudioProperties();
            if (ap.Channels > 0) _audioChannels = ap.Channels;
            if (ap.SampleRate > 0) _audioSampleRateHz = ap.SampleRate;
            if (ap.BitRate > 0) _audioBitrateKbps = ap.BitRate / 1000;
        }
        catch { /* ignore */ }
    }

    private void CancelSubtitleProbe()
    {
        var prev = Interlocked.Exchange(ref _subtitleProbeCts, null);
        try { prev?.Cancel(); prev?.Dispose(); } catch { }
        _embeddedProbeActive = false;
        _embeddedProbeTrackIndex = -1;
        _embeddedProbeSamples.Clear();
    }

    private CancellationToken ResetSubtitleProbeToken()
    {
        CancelSubtitleProbe();
        var linked = _activePlayCts is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(_activePlayCts.Token)
            : new CancellationTokenSource();
        _subtitleProbeCts = linked;
        return linked.Token;
    }

    private void ApplySmartSubtitleForAudio(string? activeAudioLang, bool resetSync, bool notifyUser)
    {
        _activeAudioLanguageForFallback = activeAudioLang;
        CancelSubtitleProbe();

        var rawPrefLang = _activeRequest?.PreferredSubtitleLanguage ?? "pt-br";
        var prefLang = string.Equals(rawPrefLang, MediaLanguageCatalog.SubtitleDevice, StringComparison.OrdinalIgnoreCase)
            ? System.Globalization.CultureInfo.CurrentUICulture.Name.ToLowerInvariant()
            : rawPrefLang;
        if (prefLang.Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            DisableSubtitles();
            EmitSubtitleIfChanged();
            return;
        }

        if (resetSync)
        {
            _subtitleDelayMs = 0;
        }

        bool prefersPortuguese = TrackLanguageHelper.IsSameLanguageFamily(prefLang, "pt");
        bool audioIsNative = TrackLanguageHelper.IsSameLanguageFamily(activeAudioLang, prefLang);

        // 1. Fluxo inteligente com validação de conteúdo para Português (inclui por, po e tags não rastreáveis)
        if (prefersPortuguese && !_isEmulatorPreview)
        {
            if (audioIsNative)
            {
                var forcedEmb = _embeddedSubtitleTracks.FirstOrDefault(t =>
                    TrackLanguageHelper.IsSameLanguageFamily($"{t.Language} {t.Label}", prefLang) &&
                    (t.IsForced || TrackLanguageHelper.IsForcedIndicator(t.Label)));
                if (forcedEmb is not null && forcedEmb.Index < _subtitleTrackCount)
                {
                    SelectEmbeddedSubtitle(forcedEmb.Index, _subtitleTrackCount);
                    if (notifyUser) SmartSubtitleStatusChanged?.Invoke("Legenda Forced automática (áudio em Português)");
                    return;
                }

                bool hasForcedExternalCandidate = _availableExternalSubtitles.Any(s =>
                    !string.IsNullOrWhiteSpace(s.Url) &&
                    TrackLanguageHelper.IsPortugueseProbeCandidate(s.Lang, s.Label, s.Url) &&
                    TrackLanguageHelper.IsForcedIndicator($"{s.Lang} {s.Label} {s.Url}"));

                if (hasForcedExternalCandidate)
                {
                    var probeCt = ResetSubtitleProbeToken();
                    _ = ResolveAndApplyVerifiedPortugueseExternalSubtitleAsync(
                        forcedOnly: true,
                        allowAmbiguousEmbeddedFallback: false,
                        activeAudioLang: activeAudioLang,
                        ct: probeCt);
                    return;
                }

                _selectedExternalSubtitleIndex = -1;
                DisableSubtitles();
                EmitSubtitleIfChanged();
                if (notifyUser) SmartSubtitleStatusChanged?.Invoke("Áudio em Português sem legenda Forced");
                return;
            }

            // Áudio estrangeiro:
            // Prioridade 1: legenda embutida PT explícita (zero latência e sync exato)
            var explicitPtEmb = TrackLanguageHelper.FindBestFullEmbeddedSubtitle(_embeddedSubtitleTracks, prefLang);
            if (explicitPtEmb is not null && explicitPtEmb.Index < _subtitleTrackCount)
            {
                SelectEmbeddedSubtitle(explicitPtEmb.Index, _subtitleTrackCount);
                if (notifyUser) SmartSubtitleStatusChanged?.Invoke("Legenda embutida Português aplicada automaticamente");
                return;
            }

            // Prioridade 2: testar legendas externas candidatas (pt-br -> por/pt -> po -> não rastreáveis)
            bool hasExternalPtCandidates = _availableExternalSubtitles.Any(s =>
                !string.IsNullOrWhiteSpace(s.Url) &&
                TrackLanguageHelper.IsPortugueseProbeCandidate(s.Lang, s.Label, s.Url));

            if (hasExternalPtCandidates)
            {
                var probeCt = ResetSubtitleProbeToken();
                _ = ResolveAndApplyVerifiedPortugueseExternalSubtitleAsync(
                    forcedOnly: false,
                    allowAmbiguousEmbeddedFallback: true,
                    activeAudioLang: activeAudioLang,
                    ct: probeCt);
                return;
            }

            // Prioridade 3: se só houver legenda embutida ambígua ("po", "und", etc.), ativa com sonda em tempo real
            var ambiguousEmb = TrackLanguageHelper.FindAmbiguousEmbeddedSubtitle(_embeddedSubtitleTracks, preferForced: false);
            if (ambiguousEmb is not null && ambiguousEmb.Index < _subtitleTrackCount)
            {
                StartEmbeddedSubtitleWithLiveProbe(ambiguousEmb.Index);
                if (notifyUser) SmartSubtitleStatusChanged?.Invoke("Verificando idioma da legenda embutida...");
                return;
            }
        }

        // Fluxo padrão (outros idiomas ou fallback)
        var decision = TrackLanguageHelper.DecideAutomaticSubtitle(
            activeAudioLang,
            prefLang,
            _embeddedSubtitleTracks,
            _availableExternalSubtitles);

        switch (decision.Kind)
        {
            case TrackLanguageHelper.AutoSubtitleActionKind.SelectEmbedded
                when decision.TrackIndex >= 0 && decision.TrackIndex < _subtitleTrackCount:
                SelectEmbeddedSubtitle(decision.TrackIndex, _subtitleTrackCount);
                if (notifyUser) SmartSubtitleStatusChanged?.Invoke(decision.Reason);
                break;

            case TrackLanguageHelper.AutoSubtitleActionKind.SelectExternal
                when decision.TrackIndex >= 0 && decision.TrackIndex < _availableExternalSubtitles.Count:
                SelectExternalSubtitle(decision.TrackIndex);
                if (notifyUser) SmartSubtitleStatusChanged?.Invoke(decision.Reason);
                break;

            default:
                _selectedExternalSubtitleIndex = -1;
                DisableSubtitles();
                EmitSubtitleIfChanged();
                if (notifyUser) SmartSubtitleStatusChanged?.Invoke(decision.Reason);
                break;
        }
    }

    public void SelectExternalSubtitle(int index)
    {
        if (index < 0 || index >= _availableExternalSubtitles.Count) return;
        var item = _availableExternalSubtitles[index];
        if (!string.IsNullOrWhiteSpace(item.Lang)) SubtitleLanguagePreferenceChanged?.Invoke(item.Lang.Trim());
        if (_isEmulatorPreview)
        {
            UiThreadDispatcher.Post(() =>
            {
                _hasExternalSubtitles = true;
                _useExternalSubtitles = true;
                _selectedExternalSubtitleIndex = index;
                _lastActiveExternalSubIndex = index;
                _selectedSubtitleTrack = -1;
                _subtitleFormat = "VTT";
                _subtitleSource = "Preview";
                _subtitleTrackLabel = item.Label;
                _currentSubtitleText = BuildPreviewSubtitleSample(item.Lang, TrackLanguageHelper.IsForcedIndicator(item.Label));
                EmitSubtitleIfChanged();
                EmitTelemetryNow();
            });
            return;
        }
        var ct = _activePlayCts?.Token ?? CancellationToken.None;
        _ = LoadExternalSubtitleAsync(item.Url, index, ct);
    }

    public void SelectEmbeddedSubtitleTrack(int trackIndex)
    {
        UiThreadDispatcher.Post(() =>
        {
            if (trackIndex < 0 || trackIndex >= _subtitleTrackCount) return;
            var subOpt = trackIndex < _embeddedSubtitleTracks.Count ? _embeddedSubtitleTracks[trackIndex] : null;
            if (!string.IsNullOrWhiteSpace(subOpt?.Language)) SubtitleLanguagePreferenceChanged?.Invoke(subOpt!.Language.Trim());
            if (_isEmulatorPreview)
            {
                SelectEmbeddedSubtitle(trackIndex, _subtitleTrackCount);
                return;
            }
            if (_player is null) return;
            try
            {
                SelectEmbeddedSubtitle(trackIndex, _subtitleTrackCount);
            }
            catch (Exception ex)
            {
                _lastError = $"Erro ao selecionar legenda embutida: {ex.Message}";
                EmitTelemetryNow();
            }
        });
    }

    public void DisableAllSubtitles()
    {
        UiThreadDispatcher.Post(() =>
        {
            _selectedExternalSubtitleIndex = -1;
            DisableSubtitles();
            SubtitleLanguagePreferenceChanged?.Invoke("off");
            EmitSubtitleIfChanged();
            EmitTelemetryNow();
        });
    }

    public void CycleSubtitleTrack()
    {
        UiThreadDispatcher.Post(() =>
        {
            if (_player is null) return;
            try
            {
                int embeddedCount = _assTracksHiddenFromPlayer
                    ? _embeddedSubtitleBindings.Count
                    : _player.SubtitleTrackInfo.GetCount();
                _subtitleTrackCount = embeddedCount;

                if (!_useExternalSubtitles && _selectedSubtitleTrack < 0)
                {
                    if (_hasExternalSubtitles)
                    {
                        _useExternalSubtitles = true;
                        _subtitleTrackLabel = $"Externa ({(_selectedExternalSubtitleIndex >= 0 && _selectedExternalSubtitleIndex < _availableExternalSubtitles.Count ? _availableExternalSubtitles[_selectedExternalSubtitleIndex].Lang : "SRT")})";
                        EmitTelemetryNow();
                        return;
                    }
                    if (_availableExternalSubtitles.Count > 0)
                    {
                        SelectExternalSubtitle(0);
                        return;
                    }
                    if (embeddedCount > 0)
                    {
                        SelectEmbeddedSubtitle(0, embeddedCount);
                        return;
                    }
                }
                else if (_useExternalSubtitles)
                {
                    _useExternalSubtitles = false;
                    if (embeddedCount > 0)
                    {
                        SelectEmbeddedSubtitle(0, embeddedCount);
                        return;
                    }
                }
                else if (_selectedSubtitleTrack >= 0)
                {
                    int next = _selectedSubtitleTrack + 1;
                    if (next < embeddedCount)
                    {
                        SelectEmbeddedSubtitle(next, embeddedCount);
                        return;
                    }
                }

                _selectedExternalSubtitleIndex = -1;
                DisableSubtitles();
                EmitSubtitleIfChanged();
                EmitTelemetryNow();
            }
            catch (Exception ex)
            {
                _lastError = $"Erro ao trocar legenda: {ex.Message}";
                EmitTelemetryNow();
            }
        });
    }

    public void SetAspectMode(int index)
    {
        UiThreadDispatcher.Post(() =>
        {
            _aspectModeIndex = Math.Clamp(index, 0, AspectModeDefs.Length - 1);
            ApplyCurrentAspectMode(logApplied: true);
            AspectModeChanged?.Invoke(AspectModeDefs[_aspectModeIndex].Label);
            EmitTelemetryNow();
        });
    }

    public void CycleDisplayMode()
    {
        UiThreadDispatcher.Post(() =>
        {
            _aspectModeIndex = (_aspectModeIndex + 1) % AspectModeDefs.Length;
            ApplyCurrentAspectMode(logApplied: true);
            AspectModeChanged?.Invoke(AspectModeDefs[_aspectModeIndex].Label);
            EmitTelemetryNow();
        });
    }

    private (int Width, int Height) GetDisplayWindowSize()
    {
        try
        {
            var sz = _window.WindowSize;
            if (sz is not null && sz.Width > 0 && sz.Height > 0)
            {
                return (sz.Width, sz.Height);
            }
        }
        catch { /* ignore */ }
        return (NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight);
    }

    private void TryResetVideoRoi()
    {
        if (_player is null) return;
        try
        {
            if (_player.State is PlayerState.Ready or PlayerState.Playing or PlayerState.Paused)
            {
                _player.SetVideoRoi(new ScaleRectangle(0.0, 0.0, 1.0, 1.0));
            }
        }
        catch { /* ignore if platform/codec does not support SetVideoRoi */ }
    }

    private bool TryApplySourceRoiFullScreen(NormalizedVideoRoi roi, int winW, int winH)
    {
        if (_player is null) return false;
        var scaleRect = new ScaleRectangle(roi.X, roi.Y, roi.Width, roi.Height);

        // Caminho 1: FullScreen + SetVideoRoi (crop na origem preenchido na tela inteira)
        try
        {
            _player.DisplaySettings.Mode = PlayerDisplayMode.FullScreen;
            _player.SetVideoRoi(scaleRect);
            return true;
        }
        catch { /* tentar modo Roi com retângulo de destino explícito */ }

        // Caminho 2: PlayerDisplayMode.Roi COM DisplaySettings.SetRoi(0, 0, winW, winH) explícito + SetVideoRoi
        try
        {
            _player.DisplaySettings.Mode = PlayerDisplayMode.Roi;
            _player.DisplaySettings.SetRoi(new global::Tizen.Multimedia.Rectangle(0, 0, winW, winH));
            _player.SetVideoRoi(scaleRect);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Encaixa o plano de vídeo HW dentro do retângulo PiP da tela de "Próximo episódio"
    /// (coordenadas lógicas 1920x1080 escaladas para a resolução real da janela da TV, preservando o aspect ratio).
    /// </summary>
    public void SetPostPlayPipRect(float logicalX, float logicalY, float logicalW, float logicalH, bool logApplied = true)
    {
        _postPlayPipLogicalRect = (logicalX, logicalY, logicalW, logicalH);
        ApplyPostPlayPipRect(logApplied);
    }

    public void ClearPostPlayPipRect()
    {
        if (_postPlayPipLogicalRect is null && !_isInPostPlayRoiMode) return;
        _postPlayPipLogicalRect = null;
        _isInPostPlayRoiMode = false;
        ApplyCurrentAspectMode();
    }

    private void ApplyPostPlayPipRect(bool logApplied = true)
    {
        if (_player is null || _postPlayPipLogicalRect is not { } pip) return;
        var (winW, winH) = GetDisplayWindowSize();
        if (winW <= 0 || winH <= 0) return;

        double sx = winW / 1920.0;
        double sy = winH / 1080.0;
        double boxX = pip.X * sx;
        double boxY = pip.Y * sy;
        double boxW = pip.W * sx;
        double boxH = pip.H * sy;

        double dstX = boxX;
        double dstY = boxY;
        double dstW = boxW;
        double dstH = boxH;
        if (TryParseResolution(_resolution, out int vw, out int vh) && vw > 0 && vh > 0)
        {
            double videoAspect = (double)vw / vh;
            double boxAspect = boxW / boxH;
            if (Math.Abs(videoAspect - boxAspect) > 0.02)
            {
                if (videoAspect > boxAspect)
                {
                    dstH = boxW / videoAspect;
                    dstY = boxY + (boxH - dstH) * 0.5;
                }
                else
                {
                    dstW = boxH * videoAspect;
                    dstX = boxX + (boxW - dstW) * 0.5;
                }
            }
        }

        int rx = Math.Clamp(((int)Math.Round(dstX)) & ~1, 0, Math.Max(0, winW - 2));
        int ry = Math.Clamp(((int)Math.Round(dstY)) & ~1, 0, Math.Max(0, winH - 2));
        int rw = Math.Clamp(((int)Math.Round(dstW)) & ~1, 2, winW - rx);
        int rh = Math.Clamp(((int)Math.Round(dstH)) & ~1, 2, winH - ry);

        try
        {
            if (!_isInPostPlayRoiMode)
            {
                TryResetVideoRoi();
                _player.DisplaySettings.Mode = PlayerDisplayMode.Roi;
                _isInPostPlayRoiMode = true;
            }
            _player.DisplaySettings.SetRoi(new global::Tizen.Multimedia.Rectangle(rx, ry, rw, rh));
            if (logApplied)
            {
                NuvioDiagnosticsLog.Write("PLAYER", $"PostPlay PiP ROI aplicado: ({rx},{ry},{rw}x{rh}) em janela {winW}x{winH}");
            }
        }
        catch (Exception ex)
        {
            _isInPostPlayRoiMode = false;
            NuvioDiagnosticsLog.Write("PLAYER", $"PostPlay PiP ROI falhou: {ex.Message}");
        }
    }

    private void ApplyCurrentAspectMode(bool logApplied = false)
    {
        if (_postPlayPipLogicalRect is not null)
        {
            ApplyPostPlayPipRect();
            return;
        }

        var (winW, winH) = GetDisplayWindowSize();
        TryParseResolution(_resolution, out int vw, out int vh);
        var strategy = PlayerAspectPlanner.ResolveStrategy(_aspectModeIndex, vw, vh, winW, winH);
        _libass.SetVideoFit(strategy.Kind switch
        {
            AspectStrategyKind.Stretch => 0,
            AspectStrategyKind.Crop => 2,
            _ => 1
        });

        if (_player is null)
        {
            _effectiveNeedsLetterboxMask = strategy.Kind == AspectStrategyKind.LetterBox;
            return;
        }

        string appliedDesc = "LetterBox";
        try
        {
            switch (strategy.Kind)
            {
                case AspectStrategyKind.LetterBox:
                    TryResetVideoRoi();
                    _player.DisplaySettings.Mode = PlayerDisplayMode.LetterBox;
                    _effectiveNeedsLetterboxMask = true;
                    appliedDesc = "LetterBox";
                    break;

                case AspectStrategyKind.Stretch:
                    TryResetVideoRoi();
                    _player.DisplaySettings.Mode = PlayerDisplayMode.FullScreen;
                    _effectiveNeedsLetterboxMask = _player.DisplaySettings.Mode != PlayerDisplayMode.FullScreen;
                    appliedDesc = _player.DisplaySettings.Mode.ToString();
                    break;

                case AspectStrategyKind.Crop:
                {
                    TryResetVideoRoi();
                    bool cropped = false;
                    try
                    {
                        _player.DisplaySettings.Mode = PlayerDisplayMode.CroppedFull;
                        cropped = _player.DisplaySettings.Mode == PlayerDisplayMode.CroppedFull;
                        if (cropped) appliedDesc = "CroppedFull";
                    }
                    catch { /* fallback para SetVideoRoi */ }

                    if (!cropped && vw > 0 && vh > 0)
                    {
                        var cropRoi = PlayerAspectPlanner.ComputeScreenAlignedSourceRoi(vw, vh, winW, winH, 0.0);
                        if (TryApplySourceRoiFullScreen(cropRoi, winW, winH))
                        {
                            cropped = true;
                            appliedDesc = $"VideoRoi({cropRoi.X:0.###},{cropRoi.Y:0.###},{cropRoi.Width:0.###}x{cropRoi.Height:0.###})";
                        }
                    }

                    if (!cropped)
                    {
                        try { _player.DisplaySettings.Mode = PlayerDisplayMode.LetterBox; } catch { /* ignore */ }
                        _effectiveNeedsLetterboxMask = true;
                        appliedDesc = "Fallback:LetterBox";
                    }
                    else
                    {
                        _effectiveNeedsLetterboxMask = false;
                    }
                    break;
                }

                case AspectStrategyKind.Zoom:
                {
                    var zoomRoi = PlayerAspectPlanner.ComputeScreenAlignedSourceRoi(vw, vh, winW, winH, strategy.ZoomInset);
                    if (TryApplySourceRoiFullScreen(zoomRoi, winW, winH))
                    {
                        _effectiveNeedsLetterboxMask = false;
                        appliedDesc = $"ZoomRoi({zoomRoi.X:0.###},{zoomRoi.Y:0.###},{zoomRoi.Width:0.###}x{zoomRoi.Height:0.###})";
                    }
                    else
                    {
                        // Se o decoder HW não aceitar SetVideoRoi, tenta CroppedFull; se também falhar, mantém tarjas pretas!
                        bool cropped = false;
                        try
                        {
                            _player.DisplaySettings.Mode = PlayerDisplayMode.CroppedFull;
                            cropped = _player.DisplaySettings.Mode == PlayerDisplayMode.CroppedFull;
                        }
                        catch { /* ignore */ }

                        if (cropped)
                        {
                            _effectiveNeedsLetterboxMask = false;
                            appliedDesc = "Fallback:CroppedFull";
                        }
                        else
                        {
                            try { _player.DisplaySettings.Mode = PlayerDisplayMode.LetterBox; } catch { /* ignore */ }
                            _effectiveNeedsLetterboxMask = true;
                            appliedDesc = "Fallback:LetterBox";
                        }
                    }
                    break;
                }
            }
        }
        catch
        {
            try { _player.DisplaySettings.Mode = PlayerDisplayMode.LetterBox; } catch { /* ignore */ }
            _effectiveNeedsLetterboxMask = true;
            appliedDesc = "ErrorFallback:LetterBox";
        }

        if (logApplied)
        {
            NuvioDiagnosticsLog.Write(
                "PLAYER",
                $"Ajustar tela -> {AspectModeDefs[_aspectModeIndex].Label} (res={_resolution}, win={winW}x{winH}, hw={appliedDesc}, maskBlack={_effectiveNeedsLetterboxMask})");
        }
    }

    private static bool TryParseResolution(string resolution, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (string.IsNullOrWhiteSpace(resolution)) return false;
        int sep = resolution.IndexOf('x');
        if (sep <= 0) sep = resolution.IndexOf('X');
        if (sep <= 0 || sep >= resolution.Length - 1) return false;
        return int.TryParse(resolution[..sep], out width) &&
               int.TryParse(resolution[(sep + 1)..], out height) &&
               width > 0 && height > 0;
    }

    public void AdjustSubtitleDelay(int deltaMs) => SetSubtitleDelayMs(_subtitleDelayMs + deltaMs);

    public void SetSubtitleDelayMs(int delayMs)
    {
        _subtitleDelayMs = Math.Clamp(delayMs, -180_000, 180_000);
        UiThreadDispatcher.Post(() =>
        {
            if (_player is not null && !_useExternalSubtitles && _selectedSubtitleTrack >= 0)
            {
                try { _player.SetSubtitleOffset(_subtitleDelayMs); } catch { /* ignore */ }
            }
            // Sem isto, quadros com PTS menor após ajustar o atraso seriam rejeitados como "fora de ordem"
            Interlocked.Increment(ref _libassGeneration);
            RenderLibassIfActive(useInterpolatedTime: false, forceImmediate: true);
            EmitTelemetryNow();
        });
    }

    public void ResetSubtitleDelay() => SetSubtitleDelayMs(0);

    public SubtitleAutoSyncResult AutoSyncExternalSubtitle()
    {
        if (!_useExternalSubtitles || _externalSubtitles.Cues.Count == 0)
        {
            return new SubtitleAutoSyncResult(false, _subtitleDelayMs, 0, "Ative uma legenda externa primeiro para auto-sincronizar.");
        }

        var res = _observedEmbeddedCues.Count >= 2
            ? SubtitleAutoSync.EstimateDelay(_observedEmbeddedCues, _externalSubtitles.Cues)
            : SubtitleAutoSync.SnapNearestCue(_lastPositionMs, _externalSubtitles.Cues);

        if (!res.Success && _observedEmbeddedCues.Count >= 2)
        {
            res = SubtitleAutoSync.SnapNearestCue(_lastPositionMs, _externalSubtitles.Cues);
        }

        if (res.Success)
        {
            SetSubtitleDelayMs(res.SuggestedDelayMs);
            SmartSubtitleStatusChanged?.Invoke(res.Reason);
        }
        return res;
    }

    private async Task TryRefreshExpiredLinkAndResumeAsync(string reason)
    {
        if (_linkRefreshInFlight || _activeRequest is null || !_isInPlaybackMode) return;
        _linkRefreshInFlight = true;
        _stallRecoveryAttempts++;
        long resumePos = Math.Max(0, _lastPositionMs);
        var req = _activeRequest with { ResumePositionMs = resumePos };
        NuvioDiagnosticsLog.Write("PLAYER", $"Renovando conexão do stream ({reason}) a partir de {resumePos}ms...");
        UiThreadDispatcher.Post(() => SmartSubtitleStatusChanged?.Invoke("Reconectando stream..."));
        try
        {
            await PlayAsync(req).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            NuvioDiagnosticsLog.Write("PLAYER", $"Falha ao renovar stream: {ex.Message}");
            UiThreadDispatcher.Post(() => PlaybackStartupFailed?.Invoke(req, ex.Message));
        }
        finally
        {
            _linkRefreshInFlight = false;
        }
    }

    public void OnAppPaused()
    {
        if (_player is null) return;
        try
        {
            _wasPlayingBeforePause = _player.State == PlayerState.Playing;
            if (_wasPlayingBeforePause)
            {
                _player.Pause();
                EmitProgressCheckpointNow();
            }
        }
        catch { /* ignore */ }
    }

    public void OnAppResumed()
    {
        if (_player is null || !_isInPlaybackMode) return;
        try
        {
            if (_wasPlayingBeforePause && _player.State == PlayerState.Paused)
            {
                _player.Start();
            }
        }
        catch { /* ignore */ }
        finally
        {
            _wasPlayingBeforePause = false;
        }
    }

    public PlayerTelemetrySnapshot BuildTelemetrySnapshot()
    {
        var proxyMetrics = _proxy.GetMetrics();
        string state = _isEmulatorPreview
            ? (_previewPaused ? "Paused" : "Playing")
            : SafeGetPlayerState(_player).ToString();

        return new PlayerTelemetrySnapshot
        {
            State = state,
            IsLoadingVideo = _isLoadingVideo && _isInPlaybackMode,
            HasVideoStarted = _hasVideoStarted,
            PositionMs = _lastPositionMs,
            DurationMs = _durationMs,
            BufferedPositionMs = _bufferedPositionMs,
            BufferingPercent = _bufferingPercent,
            PlaybackSpeed = _playbackSpeed,
            VideoCodec = _videoCodec,
            AudioCodec = _audioCodec,
            Resolution = _resolution,
            Fps = Math.Round(_fps, 2),
            VideoBitrateKbps = _videoBitrateKbps,
            AudioBitrateKbps = _audioBitrateKbps,
            AudioSampleRateHz = _audioSampleRateHz,
            AudioChannels = _audioChannels,
            AudioTrackCount = _audioTrackCount,
            SelectedAudioTrack = _selectedAudioTrack,
            AudioTrackLabel = _audioTrackLabel,
            AudioTracks = _audioTracks.ToList(),
            SubtitleTrackCount = _subtitleTrackCount,
            SelectedSubtitleTrack = _selectedSubtitleTrack,
            SubtitleTrackLabel = _subtitleTrackLabel,
            SelectedExternalSubtitleIndex = _selectedExternalSubtitleIndex,
            SubtitleFormat = _subtitleFormat,
            SubtitleSource = _subtitleSource,
            EmbeddedSubtitleTracks = _embeddedSubtitleTracks.ToList(),
            SubtitleDelayMs = _subtitleDelayMs,
            AspectModeIndex = _aspectModeIndex,
            DisplayMode = AspectModeDefs[_aspectModeIndex].Label,
            EffectiveNeedsLetterboxMask = _effectiveNeedsLetterboxMask,
            IsMuted = _isMuted,
            Volume = _volume,
            ReplayGainEnabled = _replayGainEnabled,
            EngineName = "Tizen AVPlay (Hardware)",
            RouteLabel = _usingProxy ? "LocalStreamProxy 127.0.0.1" : "Direto Hardware",
            StreamAddonName = _activeRequest?.StreamAddonName,
            StreamName = _activeRequest?.StreamName,
            StreamDescription = _activeRequest?.StreamDescription,
            FileSizeBytes = _activeRequest?.FileSizeBytes,
            PlaybackUptimeSec = _playbackStartedTicks > 0 ? Math.Max(0, (Environment.TickCount64 - _playbackStartedTicks) / 1000) : 0,
            LastError = _lastError ?? proxyMetrics.LastError,
            ActiveUrl = _activeUrl,
            ResolvedUrl = proxyMetrics.LastResolvedUrl,
            ProxyMbps = proxyMetrics.CurrentMbps,
            ProxyBytesTransferred = proxyMetrics.BytesTransferred,
            CurrentSubtitleText = _currentSubtitleText,
            CompatibilityWarnings = _compatWarnings
        };
    }

    private void EnsureNativePlayerCreated()
    {
        if (_player is not null)
        {
            return;
        }

        _player = new global::Tizen.Multimedia.Player();
        _player.Display = new Display(_window);
        try { _player.DisplaySettings.IsVisible = true; } catch { /* ignore */ }
        ApplyCurrentAspectMode();

        try { _player.VideoCodecType = CodecType.Hardware; } catch { /* fallback to default */ }
        try { _player.AudioCodecType = CodecType.Hardware; } catch { /* fallback to default */ }

        _player.BufferingProgressChanged += (_, e) =>
        {
            UiThreadDispatcher.Post(() =>
            {
                _bufferingPercent = e.Percent;
                if (_hasVideoStarted)
                {
                    if (e.Percent < 100)
                    {
                        _libassBufferingFrozen = true;
                        _libassClock.AddSample(_lastPositionMs, GetMonotonicClockMs(), 0.0, isPlaying: false);
                    }
                    else if (_libassBufferingFrozen)
                    {
                        _libassBufferingFrozen = false;
                        _libassLastPositionAdvanceTicks = Environment.TickCount64;
                    }
                }
                EmitTelemetryNow();
            });
        };

        _player.ErrorOccurred += (_, e) =>
        {
            UiThreadDispatcher.Post(() =>
            {
                if (_isInlineTrailerPlaying && !_isInPlaybackMode)
                {
                    NuvioDiagnosticsLog.Write("PLAYER", $"Trailer inline ErrorOccurred: {e.Error}");
                    _isInlineTrailerPlaying = false;
                    InlineTrailerStateChanged?.Invoke(false);
                    return;
                }
                _lastError = $"PlayerError: {e.Error}";
                NuvioDiagnosticsLog.Write("PLAYER", $"ErrorOccurred: {e.Error} (started={_hasVideoStarted}, pos={_lastPositionMs}ms)");
                EmitTelemetryNow();
                if (_isInPlaybackMode && _activeRequest is not null)
                {
                    if (!_hasVideoStarted)
                    {
                        var failedReq = _activeRequest;
                        // Cancela imediatamente o PlayAsync atual para não continuar rodando Resume/Start enquanto o failover assume
                        try { _activePlayCts?.Cancel(); } catch { }
                        PlaybackStartupFailed?.Invoke(failedReq, _lastError);
                    }
                    else if (_stallRecoveryAttempts < 1 && !_linkRefreshInFlight)
                    {
                        _ = TryRefreshExpiredLinkAndResumeAsync($"Erro do player ({e.Error})");
                    }
                    else
                    {
                        PlaybackStartupFailed?.Invoke(_activeRequest, _lastError);
                    }
                }
            });
        };

        _player.PlaybackInterrupted += (_, e) =>
        {
            UiThreadDispatcher.Post(() =>
            {
                _lastError = $"PlaybackInterrupted: {e.Reason}";
                EmitTelemetryNow();
            });
        };

        _player.PlaybackCompleted += (_, _) =>
        {
            UiThreadDispatcher.Post(() =>
            {
                if (_isInlineTrailerPlaying && !_isInPlaybackMode)
                {
                    NuvioDiagnosticsLog.Write("PLAYER", "Trailer inline concluído");
                    _isInlineTrailerPlaying = false;
                    InlineTrailerStateChanged?.Invoke(false);
                    return;
                }
                _lastPositionMs = _durationMs;
                EmitProgressCheckpointNow(force: true);
                if (!_finishedFired && _activeRequest is not null)
                {
                    _finishedFired = true;
                    PlaybackFinished?.Invoke(_activeRequest);
                }
                EmitTelemetryNow();
            });
        };

        _player.SubtitleUpdated += (_, e) =>
        {
            // Quando Fase 2 (demux MKV ASS nativo no libass) já está ativa e não estamos sondando idioma,
            // descarta aqui ANTES do UiThreadDispatcher.Post — evita enxurrada de 100+ eventos/s por letra de karaokê!
            if (_libassHasRealMkvDemuxChunks && _libass.IsActiveTrackLoaded && _libass.IsLiveEmbeddedMode && !_embeddedProbeActive)
            {
                return;
            }

            UiThreadDispatcher.Post(() =>
            {
                if (_useExternalSubtitles || _selectedSubtitleTrack < 0)
                {
                    return;
                }
                _embeddedSubtitleText = (e.Text ?? string.Empty).Trim();
                long durMs = e.Duration > 0 ? e.Duration : 4000;
                _embeddedSubtitleExpireTicks = Environment.TickCount64 + durMs;
                if (!_loggedRawEmbeddedSample && !string.IsNullOrWhiteSpace(_embeddedSubtitleText))
                {
                    _loggedRawEmbeddedSample = true;
                    var sample = _embeddedSubtitleText.Length > 180 ? _embeddedSubtitleText[..180] : _embeddedSubtitleText;
                    NuvioDiagnosticsLog.Write("SUB", $"Amostra crua SubtitleUpdated (dur={durMs}ms): {sample.Replace("\n", "\\n")}");
                }
                var parsedFrame = SubtitleParser.ParseLiveEmbeddedFrame(_embeddedSubtitleText, _filterSdhSubtitles);
                _currentSubtitleText = parsedFrame.CombinedPlainText;
                if (_libass.IsActiveTrackLoaded && _libass.IsLiveEmbeddedMode)
                {
                    // Na Fase 2 (demux MKV real ativo), ignoramos o texto cru sem tags do SubtitleUpdated
                    // para não duplicar linhas sem estilo por cima dos blocos ASS reais do MKV.
                    if (!_libassHasRealMkvDemuxChunks)
                    {
                        _libass.ProcessLiveSubtitleChunk(_embeddedSubtitleText, _lastPositionMs, durMs);
                    }
                    _currentSubtitleFrame = SubtitleRenderFrame.Empty;
                    RenderLibassIfActive();
                }
                else
                {
                    _currentSubtitleFrame = parsedFrame;
                }
                EmitSubtitleIfChanged();

                if (!string.IsNullOrWhiteSpace(_currentSubtitleText) && _lastPositionMs > 0)
                {
                    _observedEmbeddedCues.Add(new SubtitleAutoSync.ObservedCue(_lastPositionMs, _currentSubtitleText));
                    if (_observedEmbeddedCues.Count > 40) _observedEmbeddedCues.RemoveAt(0);
                }

                if (_embeddedProbeActive &&
                    _selectedSubtitleTrack == _embeddedProbeTrackIndex &&
                    !string.IsNullOrWhiteSpace(_currentSubtitleText))
                {
                    EvaluateLiveEmbeddedSubtitleSample(_currentSubtitleText);
                }
            });
        };
    }

    private Task RunOnUiAsync(Action action)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        UiThreadDispatcher.Post(() =>
        {
            try
            {
                action();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return tcs.Task;
    }

    private async Task ResetNativePlayerOnUiThreadAsync()
    {
        await RunOnUiAsync(() =>
        {
            if (_player is null) return;

            try
            {
                if (_player.State is PlayerState.Playing or PlayerState.Paused)
                {
                    _player.Stop();
                }
                if (_player.State != PlayerState.Idle)
                {
                    _player.Unprepare();
                }
            }
            catch { /* ignore */ }

            // Dispose and recreate the native Tizen Player between episodes/streams so Samsung TV
            // hardware video plane always re-binds visibly instead of playing audio-only invisibly.
            try { _player.Dispose(); } catch { /* ignore */ }
            _player = null;
        }).ConfigureAwait(false);
    }

    private bool RefreshVideoResolutionIfChanged()
    {
        if (_player is null) return false;
        try
        {
            var vp = _player.StreamInfo.GetVideoProperties();
            var sz = vp.Size;
            if (sz.Width <= 0 || sz.Height <= 0) return false;

            var nextRes = $"{sz.Width}x{sz.Height}";
            bool changed = !string.Equals(nextRes, _resolution, StringComparison.Ordinal);
            if (changed)
            {
                _resolution = nextRes;
                if (vp.Fps > 0) _fps = vp.Fps;
                if (vp.BitRate > 0) _videoBitrateKbps = vp.BitRate / 1000;
                ApplyCurrentAspectMode();
            }
            return changed;
        }
        catch
        {
            return false;
        }
    }

    private void InspectStreamInfo(bool includeEmbeddedSubtitles = true)
    {
        if (_player is null) return;

        try { _durationMs = _player.StreamInfo.GetDuration(); } catch { _durationMs = 0; }
        try { _videoCodec = _player.StreamInfo.GetVideoCodec() ?? "-"; } catch { _videoCodec = "-"; }
        try { _audioCodec = _player.StreamInfo.GetAudioCodec() ?? "-"; } catch { _audioCodec = "-"; }

        try
        {
            var vp = _player.StreamInfo.GetVideoProperties();
            var sz = vp.Size;
            _resolution = sz.Width > 0 && sz.Height > 0 ? $"{sz.Width}x{sz.Height}" : "-";
            if (sz.Width > 0 && sz.Height > 0)
            {
                _libass.SetVideoStorageSize(sz.Width, sz.Height);
            }
            _fps = vp.Fps;
            _videoBitrateKbps = vp.BitRate > 0 ? vp.BitRate / 1000 : 0;
        }
        catch
        {
            _resolution = "-";
            _fps = 0;
            _videoBitrateKbps = 0;
        }

        try
        {
            var ap = _player.StreamInfo.GetAudioProperties();
            _audioChannels = ap.Channels;
            _audioSampleRateHz = ap.SampleRate;
            _audioBitrateKbps = ap.BitRate > 0 ? ap.BitRate / 1000 : 0;
        }
        catch
        {
            _audioChannels = 0;
            _audioSampleRateHz = 0;
            _audioBitrateKbps = 0;
        }

        _audioTracks.Clear();
        try
        {
            _audioTrackCount = _player.AudioTrackInfo.GetCount();
            var streamHint = $"{_audioCodec} {_activeRequest?.StreamName} {_activeRequest?.StreamDescription}";
            var detectedChannelBadge = TrackLanguageHelper.DetectAudioChannelBadge(_audioChannels, streamHint);
            var mkvAudio = _mkvMetadata?.AudioTracks;

            var streamTitleHint = $"{_activeRequest?.StreamName} {_activeRequest?.StreamDescription}";
            for (int i = 0; i < _audioTrackCount; i++)
            {
                var rawLang = SafeTrackLanguage(_player.AudioTrackInfo, i);
                var mkvTrack = mkvAudio is not null && mkvAudio.Count == _audioTrackCount ? mkvAudio[i] : null;
                var effectiveLang = mkvTrack is not null ? mkvTrack.BestLanguageTag : rawLang;
                var normLang = TrackLanguageHelper.NormalizePlayerTrackLanguage(
                    rawPlatformCode: rawLang,
                    containerLanguageTag: mkvTrack?.BestLanguageTag,
                    trackName: mkvTrack?.Name,
                    streamHint: streamTitleHint);
                var pretty = TrackLanguageHelper.FormatLanguageName(normLang, i + 1);
                bool isOrig = i == 0 && !TrackLanguageHelper.IsSameLanguageFamily(normLang, _activeRequest?.PreferredAudioLanguage ?? "pt");
                bool isAd = TrackLanguageHelper.IsAudioDescriptionIndicator($"{effectiveLang} {mkvTrack?.Name}");
                var display = isOrig ? $"Original: {pretty}" : pretty;
                _audioTracks.Add(new PlayerTrackOption
                {
                    Index = i,
                    Language = normLang == "und" ? rawLang : normLang,
                    Label = display,
                    DisplayName = display,
                    ChannelBadge = detectedChannelBadge,
                    IsAudioDescription = isAd,
                    IsOriginal = isOrig
                });
            }

            if (_audioTracks.Count > 0)
            {
                var audioDbg = string.Join(", ", _audioTracks.Select(t => $"{t.Index}:{SafeTrackLanguage(_player.AudioTrackInfo, t.Index)}->{t.Language}({t.DisplayName})"));
                NuvioDiagnosticsLog.Write("PLAYER", $"Faixas áudio ({_audioTracks.Count}): {audioDbg}");
            }

            _selectedAudioTrack = _audioTrackCount > 0 ? _player.AudioTrackInfo.Selected : -1;

            var rawPrefAudio = _activeRequest?.PreferredAudioLanguage;
            var prefAudio = string.Equals(rawPrefAudio, MediaLanguageCatalog.AudioDevice, StringComparison.OrdinalIgnoreCase)
                ? System.Globalization.CultureInfo.CurrentUICulture.Name.ToLowerInvariant()
                : rawPrefAudio;
            if (_audioTrackCount > 1 && !string.IsNullOrWhiteSpace(prefAudio) &&
                !string.Equals(prefAudio, MediaLanguageCatalog.AudioOriginal, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(prefAudio, MediaLanguageCatalog.AudioDefault, StringComparison.OrdinalIgnoreCase))
            {
                var match = _audioTracks.FirstOrDefault(t => TrackLanguageHelper.IsSameLanguageFamily(t.Language, prefAudio));
                if (match is not null && match.Index != _selectedAudioTrack)
                {
                    _player.AudioTrackInfo.Selected = match.Index;
                    _selectedAudioTrack = match.Index;
                    TryRefreshAudioProperties();
                }
            }

            _audioTrackLabel = _selectedAudioTrack >= 0 && _selectedAudioTrack < _audioTracks.Count
                ? (_audioTracks[_selectedAudioTrack].DisplayName ?? _audioTracks[_selectedAudioTrack].Label)
                : "-";
        }
        catch
        {
            _audioTrackCount = 0;
            _selectedAudioTrack = -1;
        }

        if (includeEmbeddedSubtitles)
        {
            InspectEmbeddedSubtitleTracks();
        }
    }

    private void InspectEmbeddedSubtitleTracks()
    {
        if (_player is null) return;
        _embeddedSubtitleTracks.Clear();
        _embeddedSubtitleBindings.Clear();
        try
        {
            int nativeSubCount = 0;
            try { nativeSubCount = _player.SubtitleTrackInfo.GetCount(); } catch { nativeSubCount = 0; }
            var langCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var subStreamHint = $"{_activeRequest?.StreamName} {_activeRequest?.StreamDescription}";

            if (_assTracksHiddenFromPlayer && _mkvMetadata is { SubtitleTracks.Count: > 0 })
            {
                // Faixas ASS/SSA foram ocultadas do mmplayer via TrackType 0x11 -> 0x20:
                // montamos o menu diretamente a partir do cabeçalho MKV e vinculamos eventuais
                // faixas não-ASS restantes aos índices nativos da TV na ordem exata.
                var mkvTextSubs = _mkvMetadata.SubtitleTracks
                    .Where(t => string.IsNullOrWhiteSpace(t.CodecId) ||
                                t.CodecId.StartsWith("S_TEXT", StringComparison.OrdinalIgnoreCase) ||
                                t.CodecId.Contains("UTF8", StringComparison.OrdinalIgnoreCase) ||
                                t.CodecId.Contains("ASS", StringComparison.OrdinalIgnoreCase) ||
                                t.CodecId.Contains("SSA", StringComparison.OrdinalIgnoreCase) ||
                                t.CodecId.Contains("VTT", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                int nextNativeIdx = 0;
                for (int i = 0; i < mkvTextSubs.Count; i++)
                {
                    var mkvTrack = mkvTextSubs[i];
                    bool hiddenAss = mkvTrack.IsAssOrSsa && mkvTrack.TrackTypeValueOffset >= 0 && !string.IsNullOrWhiteSpace(mkvTrack.CodecPrivate);
                    int nativeIdx = (!hiddenAss && nextNativeIdx < nativeSubCount) ? nextNativeIdx++ : -1;
                    var rawLang = nativeIdx >= 0 ? SafeTrackLanguage(_player.SubtitleTrackInfo, nativeIdx) : mkvTrack.BestLanguageTag;
                    var effectiveLang = mkvTrack.BestLanguageTag;
                    var mkvName = mkvTrack.Name;
                    var norm = TrackLanguageHelper.NormalizePlayerTrackLanguage(
                        rawPlatformCode: rawLang,
                        containerLanguageTag: effectiveLang,
                        trackName: mkvName,
                        streamHint: subStreamHint);
                    langCounts[norm] = langCounts.TryGetValue(norm, out var c) ? c + 1 : 1;
                    var pretty = TrackLanguageHelper.FormatLanguageName(norm, i + 1);
                    bool isForced = mkvTrack.FlagForced || TrackLanguageHelper.IsForcedIndicator($"{effectiveLang} {mkvName}");
                    bool isSdh = TrackLanguageHelper.IsSdhIndicator($"{effectiveLang} {mkvName}");
                    var suffix = isForced ? " (Forced)" : (isSdh ? " (SDH)" : (langCounts[norm] > 1 ? $" #{langCounts[norm]}" : string.Empty));
                    var label = $"{pretty}{suffix}";
                    _embeddedSubtitleTracks.Add(new PlayerTrackOption
                    {
                        Index = i,
                        Language = norm == "und" ? rawLang : norm,
                        Label = label,
                        DisplayName = pretty,
                        IsForced = isForced
                    });
                    _embeddedSubtitleBindings.Add(new EmbeddedSubtitleBinding(i, nativeIdx, mkvTrack));
                }
                // Fallback de segurança: se Tracks ainda veio parcial (ex.: timeout de rede), preserva faixas extras expostas pela TV
                while (nextNativeIdx < nativeSubCount)
                {
                    int uiIdx = _embeddedSubtitleTracks.Count;
                    int nativeIdx = nextNativeIdx++;
                    var rawLang = SafeTrackLanguage(_player.SubtitleTrackInfo, nativeIdx);
                    var norm = TrackLanguageHelper.NormalizePlayerTrackLanguage(
                        rawPlatformCode: rawLang,
                        containerLanguageTag: null,
                        trackName: null,
                        streamHint: subStreamHint);
                    langCounts[norm] = langCounts.TryGetValue(norm, out var c) ? c + 1 : 1;
                    var pretty = TrackLanguageHelper.FormatLanguageName(norm, uiIdx + 1);
                    var suffix = langCounts[norm] > 1 ? $" #{langCounts[norm]}" : string.Empty;
                    _embeddedSubtitleTracks.Add(new PlayerTrackOption
                    {
                        Index = uiIdx,
                        Language = norm == "und" ? rawLang : norm,
                        Label = $"{pretty}{suffix}",
                        DisplayName = pretty,
                        IsForced = false
                    });
                    _embeddedSubtitleBindings.Add(new EmbeddedSubtitleBinding(uiIdx, nativeIdx, null));
                }
                _subtitleTrackCount = _embeddedSubtitleTracks.Count;
            }
            else
            {
                _subtitleTrackCount = nativeSubCount;
                var mkvSubs = MatchMkvSubtitleTracks(_mkvMetadata?.SubtitleTracks, _subtitleTrackCount);
                for (int i = 0; i < _subtitleTrackCount; i++)
                {
                    var rawLang = SafeTrackLanguage(_player.SubtitleTrackInfo, i);
                    var mkvTrack = mkvSubs is not null && i < mkvSubs.Count ? mkvSubs[i] : null;
                    var effectiveLang = mkvTrack is not null ? mkvTrack.BestLanguageTag : rawLang;
                    var mkvName = mkvTrack?.Name;
                    var norm = TrackLanguageHelper.NormalizePlayerTrackLanguage(
                        rawPlatformCode: rawLang,
                        containerLanguageTag: mkvTrack?.BestLanguageTag,
                        trackName: mkvName,
                        streamHint: subStreamHint);
                    langCounts[norm] = langCounts.TryGetValue(norm, out var c) ? c + 1 : 1;
                    var pretty = TrackLanguageHelper.FormatLanguageName(norm, i + 1);
                    bool isForced = (mkvTrack?.FlagForced ?? false) || TrackLanguageHelper.IsForcedIndicator($"{effectiveLang} {mkvName}");
                    bool isSdh = TrackLanguageHelper.IsSdhIndicator($"{effectiveLang} {mkvName}");
                    var suffix = isForced ? " (Forced)" : (isSdh ? " (SDH)" : (langCounts[norm] > 1 ? $" #{langCounts[norm]}" : string.Empty));
                    var label = $"{pretty}{suffix}";
                    _embeddedSubtitleTracks.Add(new PlayerTrackOption
                    {
                        Index = i,
                        Language = norm == "und" ? rawLang : norm,
                        Label = label,
                        DisplayName = pretty,
                        IsForced = isForced
                    });
                    _embeddedSubtitleBindings.Add(new EmbeddedSubtitleBinding(i, i, mkvTrack));
                }
            }

            if (_embeddedSubtitleTracks.Count > 0)
            {
                var subDbg = string.Join(", ", _embeddedSubtitleTracks.Select((t, idx) =>
                {
                    var b = idx < _embeddedSubtitleBindings.Count ? _embeddedSubtitleBindings[idx] : default;
                    string src = b.NativeTizenIndex < 0 ? $"mkv#{b.MkvTrack?.TrackNumber}" : $"tv#{b.NativeTizenIndex}";
                    return $"{t.Index}[{src}]->{t.Language}({t.Label})";
                }));
                NuvioDiagnosticsLog.Write("PLAYER", $"Faixas legenda embutida ({_embeddedSubtitleTracks.Count}, tv={nativeSubCount}): {subDbg}");
            }

            var activeAudioLang = _selectedAudioTrack >= 0 && _selectedAudioTrack < _audioTracks.Count
                ? _audioTracks[_selectedAudioTrack].Language
                : "und";
            if (string.Equals(activeAudioLang, "und", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(_activeRequest?.KnownAudioLanguage))
            {
                activeAudioLang = _activeRequest!.KnownAudioLanguage!;
            }
            else if (string.Equals(activeAudioLang, "und", StringComparison.OrdinalIgnoreCase) && _activeRequest?.IsTrailer == true)
            {
                activeAudioLang = "en";
            }

            // Apply smart audio-aware subtitle selection automatically on stream start!
            ApplySmartSubtitleForAudio(activeAudioLang, resetSync: false, notifyUser: false);
        }
        catch
        {
            _subtitleTrackCount = 0;
        }
    }

    private void SelectEmbeddedSubtitle(int index, int count)
    {
        if (_isEmulatorPreview)
        {
            _selectedSubtitleTrack = index;
            _lastActiveEmbeddedSubTrack = index;
            _selectedExternalSubtitleIndex = -1;
            _useExternalSubtitles = false;
            _subtitleFormat = "Embutida";
            _subtitleSource = "Arquivo";
            var opt = index >= 0 && index < _embeddedSubtitleTracks.Count ? _embeddedSubtitleTracks[index] : null;
            _subtitleTrackLabel = opt?.Label ?? $"Faixa {index + 1}";
            _currentSubtitleText = BuildPreviewSubtitleSample(opt?.Language, opt?.IsForced == true);
            EmitSubtitleIfChanged();
            EmitTelemetryNow();
            return;
        }
        if (_player is null) return;
        _selectedSubtitleTrack = index;
        _lastActiveEmbeddedSubTrack = index;
        _selectedExternalSubtitleIndex = -1;
        _useExternalSubtitles = false;
        _loggedRawEmbeddedSample = false;
        _activeLibassMkvTrackNumber = -1;
        _libassHasRealMkvDemuxChunks = false;
        _libass.ClearTrack();
        ResetLibassCanvasTarget();
        EmitLibassEmpty();
        _subtitleFormat = "Embutida";
        _subtitleSource = "Arquivo";

        bool isolatedMkvAss = false;
        int nativeTrackIndex = index;
        MkvTrackInfo? mkvTrack = null;
        if (index >= 0 && index < _embeddedSubtitleBindings.Count)
        {
            var binding = _embeddedSubtitleBindings[index];
            nativeTrackIndex = binding.NativeTizenIndex;
            mkvTrack = binding.MkvTrack;
        }
        else
        {
            var matchedMkv = MatchMkvSubtitleTracks(_mkvMetadata?.SubtitleTracks, _subtitleTrackCount);
            if (matchedMkv is not null && index >= 0 && index < matchedMkv.Count)
            {
                mkvTrack = matchedMkv[index];
            }
        }

        if (mkvTrack is { IsAssOrSsa: true } && !string.IsNullOrWhiteSpace(mkvTrack.CodecPrivate))
        {
            NuvioDiagnosticsLog.Write("SUB", $"MKV ASS CodecPrivate detectado ({mkvTrack.CodecPrivate!.Length} chars) na faixa {index} (track#{mkvTrack.TrackNumber})");
            if (_libass.LoadEmbeddedAssHeader(mkvTrack.CodecPrivate!))
            {
                ResetLibassCanvasTarget();
                _activeLibassMkvTrackNumber = mkvTrack.TrackNumber;
                _subtitleFormat = "ASS (libass)";
                ReplayBufferedMkvAssBlocks(mkvTrack.TrackNumber, _lastPositionMs);

                // Quando o demuxer passivo MKV (Fase 2) está armado no LocalStreamProxy, NÃO selecionamos
                // a faixa ASS no Tizen MediaPlayer nativo (evita que o media-server da Samsung trave/corrompa
                // Player.State com InvalidOperation ao receber 200+ eventos/s de karaokê letra-por-letra!).
                if (_mkvAssDemuxerArmed || _mkvAssDemuxer is not null || nativeTrackIndex < 0)
                {
                    isolatedMkvAss = true;
                    try { _player.ClearSubtitle(); } catch { /* ignore */ }
                    NuvioDiagnosticsLog.Write("SUB", $"MKV ASS Fase 2 isolado (hidden={_assTracksHiddenFromPlayer}) — track#{mkvTrack.TrackNumber}");
                }
            }
        }

        if (!isolatedMkvAss && nativeTrackIndex >= 0)
        {
            try { _player.SubtitleTrackInfo.Selected = nativeTrackIndex; } catch { /* ignore */ }
            if (_subtitleDelayMs != 0)
            {
                try { _player.SetSubtitleOffset(_subtitleDelayMs); } catch { /* ignore */ }
            }
        }

        var trackOpt = index >= 0 && index < _embeddedSubtitleTracks.Count ? _embeddedSubtitleTracks[index] : null;
        _subtitleTrackLabel = trackOpt?.Label ?? (nativeTrackIndex >= 0
            ? TrackLanguageHelper.FormatLanguageName(SafeTrackLanguage(_player.SubtitleTrackInfo, nativeTrackIndex), index + 1)
            : $"Faixa {index + 1}");
        EmitTelemetryNow();
    }

    private void DisableSubtitles()
    {
        _useExternalSubtitles = false;
        _selectedSubtitleTrack = -1;
        _loggedRawEmbeddedSample = false;
        _activeLibassMkvTrackNumber = -1;
        _libassHasRealMkvDemuxChunks = false;
        _libass.ClearTrack();
        ResetLibassCanvasTarget();
        EmitLibassEmpty();
        _embeddedSubtitleText = string.Empty;
        _currentSubtitleText = string.Empty;
        _currentSubtitleFrame = SubtitleRenderFrame.Empty;
        _subtitleTrackLabel = "Off";
        _subtitleFormat = "-";
        _subtitleSource = "-";
        if (_player is not null)
        {
            try { _player.ClearSubtitle(); } catch { /* ignore */ }
        }
    }

    private static IReadOnlyList<MkvTrackInfo>? MatchMkvSubtitleTracks(IReadOnlyList<MkvTrackInfo>? allMkvSubs, int tizenCount)
    {
        if (allMkvSubs is null || allMkvSubs.Count == 0 || tizenCount <= 0) return null;
        if (allMkvSubs.Count == tizenCount) return allMkvSubs;

        // Tizen frequentemente ignora legendas de imagem (PGS/VobSub) e expõe apenas faixas de texto
        var textOnly = allMkvSubs
            .Where(t => string.IsNullOrWhiteSpace(t.CodecId) ||
                        t.CodecId.StartsWith("S_TEXT", StringComparison.OrdinalIgnoreCase) ||
                        t.CodecId.Contains("UTF8", StringComparison.OrdinalIgnoreCase) ||
                        t.CodecId.Contains("ASS", StringComparison.OrdinalIgnoreCase) ||
                        t.CodecId.Contains("SSA", StringComparison.OrdinalIgnoreCase) ||
                        t.CodecId.Contains("VTT", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (textOnly.Count == tizenCount) return textOnly;

        return null;
    }

    private static string SafeTrackLanguage(PlayerTrackInfo trackInfo, int index)
    {
        try
        {
            var code = trackInfo.GetLanguageCode(index);
            return string.IsNullOrWhiteSpace(code) ? "und" : code;
        }
        catch
        {
            return "und";
        }
    }

    private void StartEmbeddedSubtitleWithLiveProbe(int trackIndex)
    {
        SelectEmbeddedSubtitle(trackIndex, _subtitleTrackCount);
        _embeddedProbeSamples.Clear();
        _embeddedProbeTrackIndex = trackIndex;
        _embeddedProbeActive = true;
    }

    private void EvaluateLiveEmbeddedSubtitleSample(string cueText)
    {
        _embeddedProbeSamples.Add(cueText);
        if (_embeddedProbeSamples.Count < 3) return;

        var probe = PortugueseSubtitleValidator.AnalyzeTexts(_embeddedProbeSamples, minWords: 18);
        if (probe.WordCount < 18 && _embeddedProbeSamples.Count < 10)
        {
            return; // aguarda acumular palavras suficientes
        }

        int trackIdx = _embeddedProbeTrackIndex;
        _embeddedProbeActive = false;
        _embeddedProbeTrackIndex = -1;
        _embeddedProbeSamples.Clear();

        if (probe.IsPortuguese)
        {
            string variantName = probe.Variant == PortugueseVariant.Portugal
                ? "Português (Portugal)"
                : "Português (Brasil)";

            if (trackIdx >= 0 && trackIdx < _embeddedSubtitleTracks.Count)
            {
                var old = _embeddedSubtitleTracks[trackIdx];
                _embeddedSubtitleTracks[trackIdx] = new PlayerTrackOption
                {
                    Index = old.Index,
                    Language = probe.Variant == PortugueseVariant.Portugal ? "pt-PT" : "pt-BR",
                    Label = $"{variantName} ✓",
                    DisplayName = variantName,
                    IsForced = old.IsForced,
                    ChannelBadge = old.ChannelBadge,
                    IsAudioDescription = old.IsAudioDescription,
                    IsOriginal = old.IsOriginal
                };
            }

            _subtitleTrackLabel = $"{variantName} ✓";
            SmartSubtitleStatusChanged?.Invoke($"Legenda embutida confirmada: {variantName}");
            EmitTelemetryNow();
            return;
        }

        // Falhou no teste (ex.: "po" embutida era polonês ou "und" era inglês) -> desativa e faz fallback
        DisableSubtitles();
        EmitSubtitleIfChanged();
        ApplyEnglishFallbackAfterFailedPortugueseProbe(_activeAudioLanguageForFallback);
        EmitTelemetryNow();
    }

    private async Task<List<SubtitleCue>> DownloadAndParseSubtitleAsync(string subtitleUrl, CancellationToken ct)
    {
        if (_parsedSubtitleCache.TryGetValue(subtitleUrl, out var cached))
        {
            return cached;
        }

        var bytes = await _subtitleFileCache.TryReadAsync(subtitleUrl, ct).ConfigureAwait(false);
        if (bytes is null || bytes.Length == 0)
        {
            bytes = await _subtitleHttp.GetByteArrayAsync(subtitleUrl, ct).ConfigureAwait(false);
            if (bytes.Length > 0)
            {
                _ = _subtitleFileCache.SaveAsync(subtitleUrl, bytes, CancellationToken.None);
            }
        }

        var decoded = SubtitleCharsetDetector.Decode(bytes);
        if (LibassNativeRenderer.LooksLikeAssOrSsaScript(decoded, subtitleUrl))
        {
            if (_rawExternalSubtitleCache.Count > 12) _rawExternalSubtitleCache.Clear();
            _rawExternalSubtitleCache[subtitleUrl] = decoded;
        }
        var cues = SubtitleParser.ParseToList(decoded);

        if (cues.Count > 0)
        {
            if (_parsedSubtitleCache.Count > 24) _parsedSubtitleCache.Clear();
            _parsedSubtitleCache[subtitleUrl] = cues;
        }

        return cues;
    }

    private async Task ResolveAndApplyVerifiedPortugueseExternalSubtitleAsync(
        bool forcedOnly,
        bool allowAmbiguousEmbeddedFallback,
        string? activeAudioLang,
        CancellationToken ct)
    {
        var candidates = _availableExternalSubtitles
            .Select((item, idx) => (
                Index: idx,
                Item: item,
                Tier: TrackLanguageHelper.ClassifyPortugueseCandidate(item.Lang, item.Label, item.Url),
                IsForced: TrackLanguageHelper.IsForcedIndicator($"{item.Lang} {item.Label} {item.Url}")
            ))
            .Where(x => !string.IsNullOrWhiteSpace(x.Item.Url) &&
                        x.Tier != TrackLanguageHelper.PortugueseCandidateTier.OtherKnownLanguage &&
                        (!forcedOnly || x.IsForced))
            .OrderBy(x => (int)x.Tier)
            .ThenBy(x => forcedOnly ? 0 : (x.IsForced ? 1 : 0))
            .ThenBy(x => string.Equals((x.Item.Lang ?? string.Empty).Trim(), "po", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .Take(8)
            .ToList();

        foreach (var cand in candidates)
        {
            if (ct.IsCancellationRequested) return;
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(6));

                var cues = await DownloadAndParseSubtitleAsync(cand.Item.Url, timeoutCts.Token).ConfigureAwait(false);
                if (cues.Count == 0) continue;

                var probe = _ptProbeCache.GetOrAdd(cand.Item.Url, _ => PortugueseSubtitleValidator.AnalyzeCues(cues));
                bool isExplicitPt = cand.Tier is TrackLanguageHelper.PortugueseCandidateTier.ExplicitPtBr
                    or TrackLanguageHelper.PortugueseCandidateTier.ExplicitPt;
                bool detectedForeign = probe.DetectedForeignHint is "es" or "en" or "pl" or "other";

                NuvioDiagnosticsLog.Write("PLAYER", $"Legenda PT [{cand.Item.Lang}/{cand.Tier}]: cues={cues.Count}, isPt={probe.IsPortuguese}, var={probe.Variant}, foreign={probe.DetectedForeignHint}, words={probe.WordCount}");

                // Se for ambígua ("po", "und", etc.) exige confirmação positiva; se já vier marcada como PT/PT-BR,
                // só descarta se o conteúdo for claramente outro idioma (espanhol, inglês, polonês, etc.).
                if (!probe.IsPortuguese && (!isExplicitPt || detectedForeign))
                {
                    continue;
                }

                if (!probe.IsPortuguese && isExplicitPt)
                {
                    var inferredVariant = cand.Tier == TrackLanguageHelper.PortugueseCandidateTier.ExplicitPtBr
                        ? PortugueseVariant.Brazil
                        : PortugueseVariant.Generic;
                    probe = new PortugueseProbeResult(true, inferredVariant, 0.75, probe.WordCount, string.Empty);
                }

                var reclassified = BuildVerifiedPortugueseItem(cand.Item, cand.Tier, probe);

                UiThreadDispatcher.Post(() =>
                {
                    if (ct.IsCancellationRequested || !_isInPlaybackMode) return;
                    ApplyParsedExternalSubtitleOnUi(cand.Index, cand.Item.Url, reclassified, cues);
                    SmartSubtitleStatusChanged?.Invoke($"Legenda {reclassified.Label} aplicada automaticamente");
                });
                return;
            }
            catch (OperationCanceledException)
            {
                if (ct.IsCancellationRequested) return;
            }
            catch
            {
                // Ignora erro individual e testa a próxima candidata
            }
        }

        if (ct.IsCancellationRequested || forcedOnly) return;

        // Nenhuma legenda externa passou no teste de português -> tenta embutida ambígua (com sonda ao vivo) ou fallback inglês
        UiThreadDispatcher.Post(() =>
        {
            if (ct.IsCancellationRequested || !_isInPlaybackMode) return;

            if (allowAmbiguousEmbeddedFallback)
            {
                var ambiguousEmb = TrackLanguageHelper.FindAmbiguousEmbeddedSubtitle(_embeddedSubtitleTracks, preferForced: false);
                if (ambiguousEmb is not null && ambiguousEmb.Index < _subtitleTrackCount)
                {
                    StartEmbeddedSubtitleWithLiveProbe(ambiguousEmb.Index);
                    SmartSubtitleStatusChanged?.Invoke("Testando legenda embutida sem idioma...");
                    return;
                }
            }

            ApplyEnglishFallbackAfterFailedPortugueseProbe(activeAudioLang);
        });
    }

    private void ApplyEnglishFallbackAfterFailedPortugueseProbe(string? activeAudioLang)
    {
        if (TrackLanguageHelper.IsSameLanguageFamily(activeAudioLang, "en"))
        {
            return;
        }

        var enEmb = TrackLanguageHelper.FindBestFullEmbeddedSubtitle(_embeddedSubtitleTracks, "en");
        if (enEmb is not null && enEmb.Index < _subtitleTrackCount)
        {
            SelectEmbeddedSubtitle(enEmb.Index, _subtitleTrackCount);
            SmartSubtitleStatusChanged?.Invoke("Legenda em Inglês aplicada (fallback)");
            return;
        }

        int enExt = TrackLanguageHelper.FindBestFullExternalSubtitle(_availableExternalSubtitles, "en");
        if (enExt >= 0 && enExt < _availableExternalSubtitles.Count)
        {
            SelectExternalSubtitle(enExt);
            SmartSubtitleStatusChanged?.Invoke("Legenda em Inglês aplicada (fallback)");
        }
    }

    private static ExternalSubtitleItem BuildVerifiedPortugueseItem(
        ExternalSubtitleItem original,
        TrackLanguageHelper.PortugueseCandidateTier tier,
        PortugueseProbeResult probe)
    {
        string verifiedLang = probe.Variant == PortugueseVariant.Portugal ? "pt-PT" : "pt-BR";
        string variantName = probe.Variant switch
        {
            PortugueseVariant.Brazil => "Português (Brasil)",
            PortugueseVariant.Portugal => "Português (Portugal)",
            _ => "Português"
        };

        string rawTag = (original.Lang ?? string.Empty).Trim();
        string suffix = tier == TrackLanguageHelper.PortugueseCandidateTier.AmbiguousOrUntraceable
            ? $" [{(string.IsNullOrEmpty(rawTag) ? "auto" : rawTag)} ✓]"
            : " ✓";

        return new ExternalSubtitleItem
        {
            Id = original.Id,
            Url = original.Url,
            Lang = verifiedLang,
            Label = $"{variantName}{suffix}"
        };
    }

    private void ApplyParsedExternalSubtitleOnUi(
        int index,
        string subtitleUrl,
        ExternalSubtitleItem? updatedItem,
        List<SubtitleCue> cues)
    {
        if (updatedItem is not null && index >= 0 && index < _availableExternalSubtitles.Count)
        {
            _availableExternalSubtitles[index] = updatedItem;
        }

        var item = updatedItem ?? (index >= 0 && index < _availableExternalSubtitles.Count
            ? _availableExternalSubtitles[index]
            : null);

        _externalSubtitles.ReplaceCues(cues);
        _hasExternalSubtitles = true;
        _useExternalSubtitles = true;
        _selectedExternalSubtitleIndex = index;
        _lastActiveExternalSubIndex = index;
        _selectedSubtitleTrack = -1;
        _libass.ClearTrack();
        ResetLibassCanvasTarget();
        EmitLibassEmpty();

        bool loadedLibass = false;
        if (_rawExternalSubtitleCache.TryGetValue(subtitleUrl, out var rawAss))
        {
            loadedLibass = _libass.LoadExternalAssScript(rawAss);
            if (loadedLibass)
            {
                ResetLibassCanvasTarget();
            }
        }

        _subtitleFormat = loadedLibass
            ? "ASS (libass)"
            : (subtitleUrl.Contains(".ass", StringComparison.OrdinalIgnoreCase) || subtitleUrl.Contains(".ssa", StringComparison.OrdinalIgnoreCase)
                ? "ASS"
                : (subtitleUrl.Contains(".vtt", StringComparison.OrdinalIgnoreCase) ? "VTT" : "SRT"));
        _subtitleSource = subtitleUrl.Contains("opensubtitles", StringComparison.OrdinalIgnoreCase) ? "OpenSubtitles" : "Addon";
        _subtitleTrackLabel = item is not null
            ? $"Externa ({item.Label})"
            : $"Externa ({cues.Count} cues)";
        if (loadedLibass)
        {
            _currentSubtitleFrame = SubtitleRenderFrame.Empty;
            EmitSubtitleIfChanged();
            RenderLibassIfActive(useInterpolatedTime: false, forceImmediate: true);
        }
        EmitTelemetryNow();
    }

    private async Task LoadExternalSubtitleAsync(string subtitleUrl, int index, CancellationToken ct)
    {
        try
        {
            var cues = await DownloadAndParseSubtitleAsync(subtitleUrl, ct).ConfigureAwait(false);
            if (cues.Count == 0 || ct.IsCancellationRequested) return;

            ExternalSubtitleItem? reclassified = null;
            if (index >= 0 && index < _availableExternalSubtitles.Count)
            {
                var orig = _availableExternalSubtitles[index];
                var tier = TrackLanguageHelper.ClassifyPortugueseCandidate(orig.Lang, orig.Label, orig.Url);
                if (tier == TrackLanguageHelper.PortugueseCandidateTier.AmbiguousOrUntraceable)
                {
                    var probe = _ptProbeCache.GetOrAdd(subtitleUrl, _ => PortugueseSubtitleValidator.AnalyzeCues(cues));
                    if (probe.IsPortuguese)
                    {
                        reclassified = BuildVerifiedPortugueseItem(orig, tier, probe);
                    }
                }
            }

            UiThreadDispatcher.Post(() =>
            {
                if (ct.IsCancellationRequested || !_isInPlaybackMode) return;
                ApplyParsedExternalSubtitleOnUi(index, subtitleUrl, reclassified, cues);
            });
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                UiThreadDispatcher.Post(() =>
                {
                    _lastError = $"Legenda externa falhou: {ex.Message}";
                    EmitTelemetryNow();
                });
            }
        }
    }

    private void ResetPlaybackMetadata(StreamPlaybackRequest request)
    {
        _activeRequest = request;
        _activeTitle = string.IsNullOrWhiteSpace(request.Title) ? "Stream" : request.Title;
        _subtitleDelayMs = request.SubtitleDelayMs;
        _playbackSpeed = Math.Clamp(request.PlaybackSpeed, 0.25f, 2.0f);
        _aspectModeIndex = Math.Clamp(request.AspectModeIndex, 0, AspectModeDefs.Length - 1);
        _postPlayPipLogicalRect = null;
        _isInPostPlayRoiMode = false;
        _externalSubtitles.Clear();
        _libass.ClearTrack();
        ResetLibassCanvasTarget();
        EmitLibassEmpty();
        _loggedRawEmbeddedSample = false;
        _hasExternalSubtitles = false;
        _useExternalSubtitles = false;
        _selectedExternalSubtitleIndex = -1;
        _lastActiveExternalSubIndex = -1;
        _lastActiveEmbeddedSubTrack = -1;
        _embeddedSubtitleText = string.Empty;
        _currentSubtitleText = string.Empty;
        _currentSubtitleFrame = SubtitleRenderFrame.Empty;
        _lastEmittedSubtitle = string.Empty;
        _lastEmittedSubtitleFrameKey = string.Empty;
        _mkvMetadata = null;
        _mkvAssDemuxer = null;
        _mkvAssDemuxerArmed = false;
        _assTracksHiddenFromPlayer = false;
        _embeddedSubtitleBindings.Clear();
        _activeLibassMkvTrackNumber = -1;
        _libassHasRealMkvDemuxChunks = false;
        lock (_mkvAssBufferLock)
        {
            _demuxedMkvAssBlocks.Clear();
            _seenMkvAssTrackReadOrders.Clear();
            _demuxedMkvAssTotalBytes = 0;
            _demuxedInactiveAssBytes = 0;
        }
        _observedEmbeddedCues.Clear();
        _openSubtitlesHash = null;
        _lastProgressPosMs = 0;
        _lastProgressTicks = Environment.TickCount64;
        _stallRecoveryAttempts = 0;
        _firstFrameNudged = false;
        _linkRefreshInFlight = false;
        _selectedSubtitleTrack = -1;
        _subtitleTrackLabel = "Off";
        _subtitleFormat = "-";
        _subtitleSource = "-";
        _bufferingPercent = 0;
        _bufferedPositionMs = 0;
        _lastPositionMs = 0;
        _libassClock.Reset(0, (long)Math.Round(GetMonotonicClockMs()));
        _libassClock.SetRate(_playbackSpeed);
        _libassEmaRenderMs = 0;
        FlushLibassQueueAndDisplayState();
        _seekSessionId++;
        _isSeekInFlight = false;
        _isRemotePartySeekInFlight = false;
        _queuedSeekTargetMs = null;
        _queuedSeekIsRemoteParty = false;
        _seekLockUntilTicks = 0;
        _seekLockTargetMs = 0;
        _durationMs = 0;
        _lastCheckpointMs = 0;
        _lastVideoPropsCheckTicks = 0;
        _playbackStartedTicks = 0;
        _finishedFired = false;
        _videoCodec = "-";
        _audioCodec = "-";
        _resolution = "-";
        _fps = 0;
        _videoBitrateKbps = 0;
        _audioBitrateKbps = 0;
        _audioSampleRateHz = 0;
        _audioChannels = 0;
        _audioTrackCount = 0;
        _selectedAudioTrack = -1;
        _audioTrackLabel = "-";
        _audioTracks.Clear();
        _subtitleTrackCount = 0;
        _embeddedSubtitleTracks.Clear();
        _lastError = null;
    }

    private long _lastPlayerStateErrLogTicks;
    private long _playerStateBackoffUntilTicks;
    private PlayerState _cachedPlayerState = PlayerState.Idle;

    private PlayerState SafeGetPlayerState(global::Tizen.Multimedia.Player? player, bool allowCachedDuringBackoff = true)
    {
        if (player is null)
        {
            _cachedPlayerState = PlayerState.Idle;
            return PlayerState.Idle;
        }
        long now = Environment.TickCount64;
        if (allowCachedDuringBackoff && now < _playerStateBackoffUntilTicks)
        {
            return _cachedPlayerState;
        }
        long t0 = Environment.TickCount64;
        try
        {
            var st = player.State;
            _cachedPlayerState = st;
            _playerStateBackoffUntilTicks = 0;
            return st;
        }
        catch (Exception ex)
        {
            long elapsed = Environment.TickCount64 - t0;
            // Se o IPC do mmplayer deu timeout (>=1000ms), faz backoff de 3s para NUNCA travar a UI thread em loop de 5s!
            if (elapsed >= 1000)
            {
                _playerStateBackoffUntilTicks = Environment.TickCount64 + 3000;
            }
            if (now - _lastPlayerStateErrLogTicks >= 5000)
            {
                _lastPlayerStateErrLogTicks = now;
                NuvioDiagnosticsLog.Write("PLAYER", $"Player.State indisponível após {elapsed}ms ({ex.GetType().Name}: {ex.Message}, maskedAss={_mkvAssDemuxer?.MaskedBlockCount ?? 0})");
            }
            return _cachedPlayerState == PlayerState.Playing && _isInPlaybackMode ? PlayerState.Playing : PlayerState.Idle;
        }
    }

    private void StartTelemetryTimer()
    {
        if (_telemetryTimer is not null)
        {
            try { _telemetryTimer.Start(); } catch { }
        }
        else
        {
            _telemetryTimer = new global::Tizen.NUI.Timer(250u);
            _telemetryTimer.Tick += (_, _) =>
            {
                if (_disposed || !_isInPlaybackMode) return false;
                try
                {
                    TickTelemetry();
                }
                catch { /* nunca derrubar app por estado transitório do Tizen MediaPlayer */ }
                return true;
            };
            _telemetryTimer.Start();
        }

        if (_libassTimer is not null)
        {
            try { _libassTimer.Start(); } catch { }
        }
        else
        {
            // 60 Hz VSync-aligned tick: apresenta frames na janela exata de PTS, descarta/oculta
            // imediatamente frames vencidos em cortes de cena (≤16ms) e alimenta 2 workers paralelos em lookahead.
            _libassTimer = new global::Tizen.NUI.Timer(16u);
            _libassTimer.Tick += (_, _) =>
            {
                if (_disposed || !_isInPlaybackMode) return false;
                try
                {
                    if (!_isEmulatorPreview && _libass.IsActiveTrackLoaded)
                    {
                        PresentDueLibassFramesOnUiThread();
                    }
                }
                catch { /* protege contra estado transitório */ }
                return true;
            };
            _libassTimer.Start();
        }
    }

    private void StopTelemetryTimer()
    {
        try { _telemetryTimer?.Stop(); } catch { }
        try { _libassTimer?.Stop(); } catch { }
    }

    private static string BuildPreviewSubtitleSample(string? lang, bool isForced)
    {
        if (isForced) return "[PLACA: LABORATÓRIO QUANTUM — CHICAGO]";
        var code = TrackLanguageHelper.NormalizeCode(lang);
        return code switch
        {
            "pt" or "pt-br" => "Você está feliz com a sua vida, Jason?",
            "en" => "Are you happy with your life, Jason?",
            "es" => "¿Estás feliz con tu vida, Jason?",
            "ja" => "ジェイソン、今の人生に満足しているか？",
            _ => "Você está feliz com a sua vida, Jason?"
        };
    }

    private void TickTelemetry()
    {
        if (!_isInPlaybackMode) return;
        if (_isEmulatorPreview)
        {
            if (!_previewPaused)
            {
                _lastPositionMs = (_lastPositionMs + 250) % Math.Max(60_000, _durationMs);
            }
            long nowPreview = Environment.TickCount64;
            if (nowPreview - _lastTelemetryEmitTicks >= 1000)
            {
                EmitTelemetryNow();
            }
            return;
        }
        if (_player is null) return;
        var playerState = SafeGetPlayerState(_player);

        bool forceEmit = false;
        long now = Environment.TickCount64;

        // Consulta resolução imediatamente no estado Ready e reduz IPC nativo durante playback normal (5s com HUD / 10s oculto)
        if (playerState is PlayerState.Ready or PlayerState.Playing or PlayerState.Paused)
        {
            long propsIntervalMs = _hudVisibleHint ? 5000 : 10000;
            if (_resolution == "-" || now - _lastVideoPropsCheckTicks >= propsIntervalMs)
            {
                _lastVideoPropsCheckTicks = now;
                try
                {
                    var vp = _player.StreamInfo.GetVideoProperties();
                    if (vp.Size.Width > 0 && vp.Size.Height > 0)
                    {
                        var detectedRes = $"{vp.Size.Width}x{vp.Size.Height}";
                        if (!string.Equals(detectedRes, _resolution, StringComparison.Ordinal))
                        {
                            _resolution = detectedRes;
                            _libass.SetVideoStorageSize(vp.Size.Width, vp.Size.Height);
                            forceEmit = true;
                            ApplyCurrentAspectMode();
                        }
                        if (vp.Fps > 0) _fps = vp.Fps;
                        if (vp.BitRate > 0) _videoBitrateKbps = vp.BitRate / 1000;
                    }
                }
                catch { /* ignore */ }
            }
        }

        if (playerState is PlayerState.Playing or PlayerState.Paused)
        {
            try
            {
                long qStart = Stopwatch.GetTimestamp();
                long reportedPos = _player.GetPlayPosition();
                long qEnd = Stopwatch.GetTimestamp();
                double halfQueryMs = (qEnd - qStart) * 500.0 / Stopwatch.Frequency;
                double sampleMidMonoMs = (qStart + qEnd) * 500.0 / Stopwatch.Frequency;
                bool locked = _isSeekInFlight || now < _seekLockUntilTicks;
                if (!locked || Math.Abs(reportedPos - _seekLockTargetMs) <= 2500)
                {
                    _lastPositionMs = reportedPos;
                    _lastPositionSampleTicks = now;
                    if (playerState == PlayerState.Playing)
                    {
                        if (reportedPos != _libassLastPolledRawPosMs)
                        {
                            _libassLastPolledRawPosMs = reportedPos;
                            _libassLastPolledPosTicks = now;
                            UpdateLibassClockFromPlayer(reportedPos, sampleMidMonoMs, halfQueryMs);
                        }
                    }
                    else
                    {
                        _libassLastPolledRawPosMs = reportedPos;
                        ResetLibassClock(reportedPos);
                    }
                    if (!_isSeekInFlight) _seekLockUntilTicks = 0;
                }

                if (_durationMs > 0)
                {
                    var dl = _player.GetDownloadProgress();
                    if (dl.Current > 0)
                    {
                        _bufferedPositionMs = (long)(_durationMs * Math.Clamp(dl.Current, 0, 100) / 100.0);
                    }
                }
            }
            catch { /* ignore transient position read */ }

            if (!_hasVideoStarted && playerState == PlayerState.Playing)
            {
                long sinceStart = _playbackStartedTicks > 0 ? now - _playbackStartedTicks : 0;
                if ((_lastPositionMs > 150 && sinceStart >= 250) || (_bufferingPercent >= 100 && sinceStart >= 350) || sinceStart >= 2000)
                {
                    _hasVideoStarted = true;
                    _isLoadingVideo = false;
                    _lastProgressTicks = now;
                    _lastProgressPosMs = _lastPositionMs;
                    RefreshVideoResolutionIfChanged();
                    forceEmit = true;
                }
            }
            else if (_hasVideoStarted && playerState == PlayerState.Playing &&
                     (_resolution == "-" || _activeRequest?.IsTrailer == true))
            {
                if (RefreshVideoResolutionIfChanged())
                {
                    forceEmit = true;
                }
            }

            // Watchdogs (First-Frame & Stall) portados de PlayerFirstFrameWatchdogPolicy e PlayerStallWatchdogPolicy
            if (playerState == PlayerState.Playing && !_isSeekInFlight && !_linkRefreshInFlight && _activeRequest is not null)
            {
                if (_lastPositionMs != _lastProgressPosMs)
                {
                    _lastProgressPosMs = _lastPositionMs;
                    _lastProgressTicks = now;
                }
                else if (_lastProgressTicks > 0)
                {
                    long stalledMs = now - _lastProgressTicks;
                    if (_lastPositionMs <= 100 && stalledMs >= 11_000 && !_firstFrameNudged)
                    {
                        _firstFrameNudged = true;
                        _lastProgressTicks = now;
                        NuvioDiagnosticsLog.Write("PLAYER", $"First-frame watchdog: travado em {_lastPositionMs}ms por {stalledMs}ms — aplicando Pause->Start");
                        try { _player.Pause(); _player.Start(); } catch { }
                    }
                    else if (_lastPositionMs <= 100 && stalledMs >= 6_000 && _firstFrameNudged)
                    {
                        _lastProgressTicks = now + 60_000;
                        NuvioDiagnosticsLog.Write("PLAYER", "First-frame watchdog esgotado — acionando failover de fonte");
                        PlaybackStartupFailed?.Invoke(_activeRequest, "Vídeo não iniciou (primeiro frame travado)");
                    }
                    else if (_lastPositionMs > 100 && stalledMs >= 14_000)
                    {
                        _lastProgressTicks = now;
                        if (_durationMs > 0 && _bufferedPositionMs > _lastPositionMs + 250 && _bufferedPositionMs + 250 < _durationMs)
                        {
                            long skipTarget = _bufferedPositionMs + 250;
                            NuvioDiagnosticsLog.Write("PLAYER", $"Stall watchdog ({stalledMs}ms): pulando borda do buffer -> {skipTarget}ms");
                            SeekToMs(skipTarget);
                        }
                        else if (_stallRecoveryAttempts < 1)
                        {
                            _ = TryRefreshExpiredLinkAndResumeAsync($"Travamento no buffering ({stalledMs / 1000}s)");
                        }
                        else
                        {
                            NuvioDiagnosticsLog.Write("PLAYER", "Stall watchdog esgotado — acionando failover de fonte");
                            PlaybackStartupFailed?.Invoke(_activeRequest, "Stream travado no buffering");
                        }
                    }
                }
            }
            else
            {
                _lastProgressTicks = now;
            }

            if (playerState == PlayerState.Playing && _activeRequest is not null &&
                Math.Abs(_lastPositionMs - _lastCheckpointMs) >= 15_000)
            {
                EmitProgressCheckpointAsync(force: true);
            }

            if (_libass.IsActiveTrackLoaded)
            {
                RenderLibassIfActive();
                _currentSubtitleFrame = SubtitleRenderFrame.Empty;
                if (_useExternalSubtitles)
                {
                    _currentSubtitleText = _externalSubtitles.FindActiveText(_lastPositionMs, _subtitleDelayMs);
                }
            }
            else if (_useExternalSubtitles)
            {
                _currentSubtitleFrame = _externalSubtitles.FindActiveFrame(_lastPositionMs, _subtitleDelayMs, _filterSdhSubtitles);
                _currentSubtitleText = _currentSubtitleFrame.CombinedPlainText;
            }
            else if (_selectedSubtitleTrack >= 0)
            {
                if (now > _embeddedSubtitleExpireTicks)
                {
                    _embeddedSubtitleText = string.Empty;
                    _currentSubtitleFrame = SubtitleRenderFrame.Empty;
                }
                else if (!string.IsNullOrWhiteSpace(_embeddedSubtitleText) && _currentSubtitleFrame.IsEmpty)
                {
                    _currentSubtitleFrame = SubtitleParser.ParseLiveEmbeddedFrame(_embeddedSubtitleText, _filterSdhSubtitles);
                }
                _currentSubtitleText = _currentSubtitleFrame.CombinedPlainText;
            }
            else
            {
                _currentSubtitleFrame = SubtitleRenderFrame.Empty;
                _currentSubtitleText = string.Empty;
            }

            EmitSubtitleIfChanged();
        }

        // Throttle TelemetrySnapshot allocation: 1 Hz when HUD is open, 2.5s when hidden (ultra-low CPU/GC during 4K!)
        long emitIntervalMs = _hudVisibleHint ? 1000 : 2500;
        if (forceEmit || !_hasVideoStarted || now - _lastTelemetryEmitTicks >= emitIntervalMs)
        {
            EmitTelemetryNow();
        }
    }

    private void ResetLibassCanvasTarget()
    {
        lock (_libassWorkLock)
        {
            _libassTargetCanvasWidth = LibassNativeRenderer.DefaultCanvasWidth;
            _libassConsecutiveHeavyFrames = 0;
            _libassCalmSinceTicks = 0;
            _libassHeavyWindows.Clear();
            _libassExtremeWindows.Clear();
            _libassBurstBucketMs = -1;
            _libassBurstBucketCount = 0;
        }
    }

    private static void MergeWindowLocked(List<(long StartMs, long EndMs)> windows, long winStart, long winEnd)
    {
        for (int i = 0; i < windows.Count; i++)
        {
            var w = windows[i];
            if (winStart <= w.EndMs + 1000 && winEnd >= w.StartMs - 1000)
            {
                windows[i] = (Math.Min(w.StartMs, winStart), Math.Max(w.EndMs, winEnd));
                return;
            }
        }
        if (windows.Count >= 64)
        {
            windows.RemoveAt(0);
        }
        windows.Add((winStart, winEnd));
    }

    private static bool IsInWindowLocked(List<(long StartMs, long EndMs)> windows, long ptsMs)
    {
        for (int i = windows.Count - 1; i >= 0; i--)
        {
            var w = windows[i];
            if (ptsMs >= w.StartMs && ptsMs <= w.EndMs)
            {
                return true;
            }
        }
        return false;
    }

    private void RecordHeavyAssWindowIfNeeded(string rawChunk, long startMs, long durationMs)
    {
        long endMs = startMs + (durationMs > 0 ? durationMs : 4000);
        bool isExtremeChunk = LibassLookaheadPolicy.IsExtremeAssChunk(rawChunk);
        bool isHeavyChunk = isExtremeChunk || LibassLookaheadPolicy.IsHeavyAssChunk(rawChunk);
        long bucketMs = startMs / 500;

        lock (_libassWorkLock)
        {
            if (bucketMs == _libassBurstBucketMs)
            {
                _libassBurstBucketCount++;
            }
            else
            {
                _libassBurstBucketMs = bucketMs;
                _libassBurstBucketCount = 1;
            }

            bool isDenseBurst = _libassBurstBucketCount >= LibassLookaheadPolicy.HeavyActiveEventDensityThreshold;
            if (!isHeavyChunk && !isDenseBurst) return;

            long winStart = Math.Max(0, startMs - 300);
            long winEnd = endMs + 300;
            MergeWindowLocked(_libassHeavyWindows, winStart, winEnd);
            if (isExtremeChunk)
            {
                MergeWindowLocked(_libassExtremeWindows, winStart, winEnd);
            }
        }
    }

    private bool IsInHeavyAssWindowLocked(long ptsMs) => IsInWindowLocked(_libassHeavyWindows, ptsMs);
    private bool IsInExtremeAssWindowLocked(long ptsMs) => IsInWindowLocked(_libassExtremeWindows, ptsMs);

    private void OnMkvAssBlockDemuxed(MkvAssBlock block)
    {
        bool hasRo = MkvAssBlock.TryExtractReadOrder(block.RawChunk, out int readOrder);
        long blockBytes = block.RawChunk.Length * 2L + 48L;
        int activeTrack = _activeLibassMkvTrackNumber;
        bool isInactiveTrack = activeTrack > 0 && block.TrackNumber != activeTrack;

        lock (_mkvAssBufferLock)
        {
            if (hasRo)
            {
                long key = ((long)block.TrackNumber << 32) | (uint)readOrder;
                if (!_seenMkvAssTrackReadOrders.Add(key))
                {
                    return; // Bloco duplicado de conexão HTTP Range sobreposta
                }
            }

            // Em MKVs multi-faixa (ex.: 5 faixas ASS de 380KB+ com máscaras vetoriais), limita faixas
            // inativas a 2 MB rolantes para evitar +15–20 MB de strings mortas pressionando o GC Gen2.
            const long MaxInactiveTrackBytes = 2L * 1024 * 1024;
            if (isInactiveTrack && _demuxedInactiveAssBytes + blockBytes > MaxInactiveTrackBytes)
            {
                long freed = 0;
                for (int i = 0; i < _demuxedMkvAssBlocks.Count && freed < 512 * 1024; )
                {
                    var old = _demuxedMkvAssBlocks[i];
                    if (old.TrackNumber != activeTrack)
                    {
                        long oldBytes = old.RawChunk.Length * 2L + 48L;
                        _demuxedMkvAssTotalBytes -= oldBytes;
                        _demuxedInactiveAssBytes -= oldBytes;
                        freed += oldBytes;
                        if (MkvAssBlock.TryExtractReadOrder(old.RawChunk, out int oldRo))
                        {
                            _seenMkvAssTrackReadOrders.Remove(((long)old.TrackNumber << 32) | (uint)oldRo);
                        }
                        _demuxedMkvAssBlocks.RemoveAt(i);
                    }
                    else
                    {
                        i++;
                    }
                }
                if (_demuxedMkvAssTotalBytes < 0) _demuxedMkvAssTotalBytes = 0;
                if (_demuxedInactiveAssBytes < 0) _demuxedInactiveAssBytes = 0;
            }

            _demuxedMkvAssBlocks.Add(block);
            _demuxedMkvAssTotalBytes += blockBytes;
            if (isInactiveTrack) _demuxedInactiveAssBytes += blockBytes;

            const int MaxBufferedBlocks = 28_000;
            const long MaxBufferedBytes = 10L * 1024 * 1024;
            if (_demuxedMkvAssBlocks.Count > MaxBufferedBlocks || _demuxedMkvAssTotalBytes > MaxBufferedBytes)
            {
                int evictCount = Math.Min(_demuxedMkvAssBlocks.Count, 4000);
                for (int i = 0; i < evictCount; i++)
                {
                    var old = _demuxedMkvAssBlocks[i];
                    long oldBytes = old.RawChunk.Length * 2L + 48L;
                    _demuxedMkvAssTotalBytes -= oldBytes;
                    if (activeTrack > 0 && old.TrackNumber != activeTrack) _demuxedInactiveAssBytes -= oldBytes;
                    if (MkvAssBlock.TryExtractReadOrder(old.RawChunk, out int oldRo))
                    {
                        _seenMkvAssTrackReadOrders.Remove(((long)old.TrackNumber << 32) | (uint)oldRo);
                    }
                }
                if (_demuxedMkvAssTotalBytes < 0) _demuxedMkvAssTotalBytes = 0;
                if (_demuxedInactiveAssBytes < 0) _demuxedInactiveAssBytes = 0;
                _demuxedMkvAssBlocks.RemoveRange(0, evictCount);
            }
        }

        if (block.TrackNumber != _activeLibassMkvTrackNumber || !_libass.IsActiveTrackLoaded || !_libass.IsLiveEmbeddedMode)
        {
            return;
        }

        RecordHeavyAssWindowIfNeeded(block.RawChunk, block.StartMs, block.DurationMs);

        if (!_libassHasRealMkvDemuxChunks)
        {
            _libassHasRealMkvDemuxChunks = true;
            _libass.FlushLiveEvents();
            var sample = block.RawChunk.Length > 140 ? block.RawChunk[..140] : block.RawChunk;
            NuvioDiagnosticsLog.Write("SUB", $"libass Fase 2 ativo (demux MKV track#{block.TrackNumber}, t={block.StartMs}ms, dur={block.DurationMs}ms): {sample.Replace("\n", "\\n")}");
        }

        _libass.ProcessRawMkvAssChunk(block.RawChunk, block.StartMs, block.DurationMs);

        // Se chegou um bloco MKV novo antes do nosso horizonte já agendado (ex.: logo após seek),
        // invalida apenas os frames futuros afetados para não perder o bloco recém-demuxado.
        InvalidateQueuedFramesFromPts(block.StartMs);
    }

    private void ReplayBufferedMkvAssBlocks(int trackNumber, long referencePosMs)
    {
        List<MkvAssBlock> snapshot;
        lock (_mkvAssBufferLock)
        {
            if (_demuxedMkvAssBlocks.Count == 0) return;
            snapshot = _demuxedMkvAssBlocks
                .Where(b => b.TrackNumber == trackNumber && b.StartMs + b.DurationMs >= Math.Max(0, referencePosMs - 15_000))
                .ToList();
        }

        if (snapshot.Count == 0) return;

        bool firstActivation = !_libassHasRealMkvDemuxChunks;
        _libassHasRealMkvDemuxChunks = true;
        if (firstActivation)
        {
            _libass.FlushLiveEvents();
            var first = snapshot[0];
            var sample = first.RawChunk.Length > 140 ? first.RawChunk[..140] : first.RawChunk;
            NuvioDiagnosticsLog.Write("SUB", $"libass Fase 2 ativo via buffer ({snapshot.Count} blocos track#{trackNumber}): {sample.Replace("\n", "\\n")}");
        }

        foreach (var b in snapshot)
        {
            RecordHeavyAssWindowIfNeeded(b.RawChunk, b.StartMs, b.DurationMs);
            _libass.ProcessRawMkvAssChunk(b.RawChunk, b.StartMs, b.DurationMs);
        }
    }

    /// <summary>
    /// Baixa o elemento Tracks (0x1654AE6B) completo quando ele ultrapassa os primeiros 256 KB
    /// (comum em animes BD/fansub como Kaguya-sama com múltiplos cabeçalhos ASS grandes).
    /// </summary>
    private async Task<MkvContainerMetadata?> FetchCompleteMkvTracksAsync(
        Uri finalUri,
        IReadOnlyDictionary<string, string>? headers,
        MkvContainerMetadata partialMeta,
        long totalContentLength,
        CancellationToken ct)
    {
        try
        {
            const long maxTracksBytes = 4L * 1024 * 1024; // 4 MB (mesmo teto do nuvio-native-legacy)
            long tracksOffset = partialMeta.TracksOffset;
            long tracksTotal = partialMeta.TracksTotalBytes;
            if (tracksOffset < 0 || tracksOffset >= totalContentLength) return null;

            if (tracksTotal <= 0)
            {
                long probeEnd = Math.Min(totalContentLength - 1, tracksOffset + 15);
                var probeRange = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Range"] = $"bytes={tracksOffset}-{probeEnd}"
                };
                var (probeResp, _) = await _proxy.SendWithRedirectsAsync(HttpMethod.Get, finalUri, headers, probeRange, ct).ConfigureAwait(false);
                using var _ = probeResp;
                if (!probeResp.IsSuccessStatusCode) return null;
                var hdrBytes = await probeResp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                if (!MkvTrackMetadataParser.TryReadTracksElementSize(hdrBytes, hdrBytes.Length, out int hLen, out long pLen))
                {
                    return null;
                }
                tracksTotal = hLen + pLen;
            }

            if (tracksTotal <= 0 || tracksTotal > maxTracksBytes) return null;
            long rangeEnd = Math.Min(totalContentLength - 1, tracksOffset + tracksTotal - 1);
            var fullRange = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Range"] = $"bytes={tracksOffset}-{rangeEnd}"
            };

            var (fullResp, _) = await _proxy.SendWithRedirectsAsync(HttpMethod.Get, finalUri, headers, fullRange, ct).ConfigureAwait(false);
            using var _2 = fullResp;
            if (!fullResp.IsSuccessStatusCode) return null;

            var tracksBytes = await fullResp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            var parsed = MkvTrackMetadataParser.TryParseCompleteTracksElement(tracksBytes, tracksBytes.Length, tracksOffset, partialMeta);
            if (parsed is not null)
            {
                int assCount = parsed.SubtitleTracks.Count(t => t.IsAssOrSsa && !string.IsNullOrWhiteSpace(t.CodecPrivate));
                NuvioDiagnosticsLog.Write("SUB", $"MKV Tracks completo baixado (offset={tracksOffset}, {tracksBytes.Length / 1024}KB): {parsed.AudioTracks.Count}a/{parsed.SubtitleTracks.Count}s ({assCount} ASS com CodecPrivate)");
            }
            return parsed;
        }
        catch (Exception ex)
        {
            NuvioDiagnosticsLog.Write("SUB", $"Aviso ao baixar MKV Tracks completo: {ex.Message}");
            return null;
        }
    }

    private async Task FetchAndLoadMkvAttachmentsAsync(
        string finalUrl,
        long attachmentsOffset,
        long totalContentLength,
        IReadOnlyDictionary<string, string>? headers,
        byte[]? headBootstrapBytes,
        CancellationToken ct)
    {
        try
        {
            if (attachmentsOffset <= 0 || attachmentsOffset >= totalContentLength) return;
            if (!Uri.TryCreate(finalUrl, UriKind.Absolute, out var uri)) return;

            const long maxAttachmentsDownloadBytes = 32L * 1024 * 1024;
            int elemHeaderBytes = 0;
            long payloadSize = 0;

            // 1. Descobre o tamanho exato do elemento Attachments (0x1941A469)
            if (headBootstrapBytes is not null && attachmentsOffset + 16 <= headBootstrapBytes.Length)
            {
                var hdrSlice = new byte[Math.Min(32, headBootstrapBytes.Length - (int)attachmentsOffset)];
                Buffer.BlockCopy(headBootstrapBytes, (int)attachmentsOffset, hdrSlice, 0, hdrSlice.Length);
                MkvTrackMetadataParser.TryReadAttachmentsElementSize(hdrSlice, hdrSlice.Length, out elemHeaderBytes, out payloadSize);
            }

            if (payloadSize <= 0)
            {
                long probeEnd = Math.Min(totalContentLength - 1, attachmentsOffset + 31);
                var probeHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Range"] = $"bytes={attachmentsOffset}-{probeEnd}"
                };
                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                probeCts.CancelAfter(TimeSpan.FromSeconds(5));
                var (probeResp, _) = await _proxy.SendWithRedirectsAsync(HttpMethod.Get, uri, headers, probeHeaders, probeCts.Token).ConfigureAwait(false);
                using var _ = probeResp;
                if (!probeResp.IsSuccessStatusCode) return;
                var probeBytes = await probeResp.Content.ReadAsByteArrayAsync(probeCts.Token).ConfigureAwait(false);
                if (!MkvTrackMetadataParser.TryReadAttachmentsElementSize(probeBytes, probeBytes.Length, out elemHeaderBytes, out payloadSize))
                {
                    return;
                }
            }

            long totalToRead = Math.Min(elemHeaderBytes + payloadSize, Math.Min(maxAttachmentsDownloadBytes, totalContentLength - attachmentsOffset));
            if (totalToRead <= elemHeaderBytes) return;

            byte[] attachData;
            if (headBootstrapBytes is not null && attachmentsOffset + totalToRead <= headBootstrapBytes.Length)
            {
                attachData = new byte[totalToRead];
                Buffer.BlockCopy(headBootstrapBytes, (int)attachmentsOffset, attachData, 0, (int)totalToRead);
            }
            else
            {
                long rangeEnd = attachmentsOffset + totalToRead - 1;
                var rangeHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Range"] = $"bytes={attachmentsOffset}-{rangeEnd}"
                };
                using var dlCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                dlCts.CancelAfter(TimeSpan.FromSeconds(12));
                var (dlResp, _) = await _proxy.SendWithRedirectsAsync(HttpMethod.Get, uri, headers, rangeHeaders, dlCts.Token).ConfigureAwait(false);
                using var _ = dlResp;
                if (!dlResp.IsSuccessStatusCode) return;
                attachData = await dlResp.Content.ReadAsByteArrayAsync(dlCts.Token).ConfigureAwait(false);
            }

            if (ct.IsCancellationRequested) return;
            var fonts = MkvTrackMetadataParser.ParseFontAttachments(attachData, attachData.Length);
            if (fonts.Count == 0) return;

            int loaded = 0;
            int cachedCount = 0;
            int newCount = 0;
            long totalKb = 0;
            List<string>? rejected = null;
            foreach (var font in fonts)
            {
                if (ct.IsCancellationRequested) return;
                if (_libass.AddEmbeddedFont(font.FileName, font.Data, out bool cached))
                {
                    loaded++;
                    if (cached) cachedCount++;
                    else newCount++;
                    totalKb += font.Data.Length / 1024;
                }
                else
                {
                    rejected ??= new List<string>(4);
                    rejected.Add(font.FileName);
                }
            }

            string rejectedNote = rejected is { Count: > 0 } ? $", rejeitadas=[{string.Join(", ", rejected)}]" : string.Empty;
            NuvioDiagnosticsLog.Write("SUB", $"MKV fontes embutidas no libass: {loaded}/{fonts.Count} fonte(s) ({totalKb}KB, cache={cachedCount}{rejectedNote})");

            if (newCount > 0)
            {
                _libass.CommitFonts();
                UiThreadDispatcher.Post(() => RenderLibassIfActive(useInterpolatedTime: false, forceImmediate: true));
            }
        }
        catch (OperationCanceledException)
        {
            // Esperado ao trocar/parar vídeo
        }
        catch (Exception ex)
        {
            NuvioDiagnosticsLog.Write("SUB", $"Aviso ao carregar fontes embutidas MKV: {ex.Message}");
        }
    }

    private void EnsureLibassWorkersStarted()
    {
        int count = Math.Clamp(_libass.WorkerCount, 1, LibassNativeRenderer.MaxWorkers);
        bool allStarted = true;
        for (int i = 0; i < count; i++)
        {
            if (_libassWorkerThreads[i] is null) { allStarted = false; break; }
        }
        if (allStarted) return;

        lock (_libassWorkLock)
        {
            if (_disposed) return;
            for (int i = 0; i < count; i++)
            {
                if (_libassWorkerThreads[i] is not null) continue;
                int wid = i;
                var t = new Thread(() => LibassWorkerLoop(workerId: wid), maxStackSize: 2 * 1024 * 1024)
                {
                    IsBackground = true,
                    Name = $"NuvioLibassWorker{wid}",
                    Priority = wid == 0 ? ThreadPriority.Normal : ThreadPriority.BelowNormal
                };
                _libassWorkerThreads[i] = t;
                t.Start();
            }
        }
    }

    private long GetMaxScheduledPtsLocked()
    {
        long maxScheduled = _libassScheduledThroughMs;
        for (int i = 0; i < LibassNativeRenderer.MaxWorkers; i++)
        {
            if (_libassWorkerBusy[i] && _libassWorkerTargetPts[i] > maxScheduled)
            {
                maxScheduled = _libassWorkerTargetPts[i];
            }
        }
        if (_libassFrameQueue.Count > 0)
        {
            long lastQ = _libassFrameQueue[^1].TargetPtsMs;
            if (lastQ > maxScheduled) maxScheduled = lastQ;
        }
        return maxScheduled;
    }

    private long EstimateLivePtsForWorkerLocked(long nowTicks)
    {
        long pts = _libassLatestLivePtsMs;
        if (_cachedPlayerState == PlayerState.Playing && _libassLatestLiveTicks > 0)
        {
            long dt = Math.Clamp(nowTicks - _libassLatestLiveTicks, 0L, 400L);
            pts += (long)Math.Round(dt * _playbackSpeed);
        }
        return Math.Max(0, pts);
    }

    private bool TryClaimLibassJob(int workerId, out long targetPtsMs, out int gen, out bool isForceImmediate)
    {
        targetPtsMs = -1;
        gen = Volatile.Read(ref _libassGeneration);
        isForceImmediate = false;

        if (_disposed || !_isInPlaybackMode || !_libass.IsActiveTrackLoaded)
        {
            return false;
        }

        long now = Environment.TickCount64;
        bool needTimingRefresh = false;
        long timingQueryPts = 0;

        lock (_libassWorkLock)
        {
            gen = Volatile.Read(ref _libassGeneration);

            // 1. Pedido imediato (seek/pause/troca de faixa/fontes carregadas) sempre tem prioridade no Worker 0
            if (workerId == 0 && _libassHasForceImmediate)
            {
                _libassHasForceImmediate = false;
                if (_libassForceImmediateGen == gen)
                {
                    targetPtsMs = _libassForceImmediatePts;
                    isForceImmediate = true;
                    _libassWorkerBusy[0] = true;
                    _libassWorkerTargetPts[0] = targetPtsMs;
                    _libassScheduledThroughMs = targetPtsMs;
                    _libassLastWorker0RunTicks = now;
                    return true;
                }
            }

            if (_isSeekInFlight || _cachedPlayerState != PlayerState.Playing)
            {
                return false;
            }

            if (_libassFrameQueue.Count >= LibassLookaheadPolicy.MaxQueuedFrames ||
                _libassQueuedBytes >= LibassLookaheadPolicy.MaxQueuedBytes)
            {
                return false;
            }

            long livePtsMs = EstimateLivePtsForWorkerLocked(now);
            long maxScheduled = GetMaxScheduledPtsLocked();

            // Evita adquirir lock e varrer events[] enquanto RenderFrame já atualiza o timing a cada frame ativo
            if (now - _libassLastTimingRefreshTicks >= 500 && now - _libassLastChangedRenderTicks >= 350)
            {
                needTimingRefresh = true;
                timingQueryPts = Math.Max(livePtsMs, maxScheduled);
                _libassLastTimingRefreshTicks = now;
            }
        }

        if (needTimingRefresh)
        {
            var refreshed = _libass.PeekTimingWindow(timingQueryPts);
            if (refreshed.ActiveCount > 0 || refreshed.NextStartMs >= 0)
            {
                lock (_libassWorkLock)
                {
                    _libassLastKnownTiming = refreshed;
                }
            }
        }

        lock (_libassWorkLock)
        {
            if (_disposed || !_isInPlaybackMode || _isSeekInFlight || _cachedPlayerState != PlayerState.Playing)
            {
                return false;
            }

            gen = Volatile.Read(ref _libassGeneration);
            if (_libassFrameQueue.Count >= LibassLookaheadPolicy.MaxQueuedFrames ||
                _libassQueuedBytes >= LibassLookaheadPolicy.MaxQueuedBytes)
            {
                return false;
            }

            long livePtsMs = EstimateLivePtsForWorkerLocked(now);
            // Alinha o agendador com o mesmo limiar de apresentação do compositor (+45ms) para evitar
            // defasagem entre o produtor (workers) e o consumidor (UI 60 Hz) após picos!
            long effectivePresentPts = LibassLookaheadPolicy.ComputePresentThresholdPts(livePtsMs, isPlaying: true);
            long maxScheduled = GetMaxScheduledPtsLocked();
            var timing = _libassLastKnownTiming;
            double ema = _libassEmaRenderMs;

            // Caso 1: Fila atrás do limiar de apresentação -> recuperação imediata sem renderizar frame vencido
            if (maxScheduled < effectivePresentPts - 20)
            {
                if (workerId > 0 && (!_libassWorkerBusy[0] || ema < 38.0))
                {
                    return false;
                }

                targetPtsMs = LibassLookaheadPolicy.ComputeCatchUpTargetPts(
                    effectivePresentPts, ema, timing.MaxActiveEndMs);
                MarkWorkerClaimedLocked(workerId, targetPtsMs, now);
                return true;
            }

            bool isAnimating = (now - _libassLastChangedRenderTicks) <= 500 &&
                               (_libassConsecutiveChangedFrames >= 2 || ema >= 20.0 || timing.ActiveCount > 1);

            long nextBoundaryMs = -1;
            if (timing.NextStartMs > maxScheduled) nextBoundaryMs = timing.NextStartMs;
            if (timing.MaxActiveEndMs > maxScheduled && (nextBoundaryMs < 0 || timing.MaxActiveEndMs < nextBoundaryMs))
            {
                nextBoundaryMs = timing.MaxActiveEndMs;
            }

            bool upcomingSceneCut = nextBoundaryMs > effectivePresentPts &&
                                    nextBoundaryMs <= effectivePresentPts + LibassLookaheadPolicy.ScenePreRenderWindowMs;

            // Política enxuta de 2 núcleos (sem contenção em TVs 4-core):
            // - Cenas leves/normais (<38ms): 100% no Worker 0 (máxima localidade de cache L2/libass, 0 corrida out-of-order)
            // - Cenas pesadas (>=38ms) ou pré-render de corte de cena com Worker 0 ocupado: Worker 1 ajuda em BelowNormal
            if (workerId == 1)
            {
                bool shouldAux1Help = (isAnimating && ema >= 38.0 && _libassWorkerBusy[0]) ||
                                      (upcomingSceneCut && _libassWorkerBusy[0]);
                if (!shouldAux1Help) return false;
            }

            // Caso 2: Animação / rolagem ativa -> lookahead contínuo em 1–2 núcleos até o horizonte adaptativo
            if (isAnimating)
            {
                int activeWorkers = (_libass.WorkerCount >= 2 && ema >= 38.0) ? 2 : 1;

                long stepMs = LibassLookaheadPolicy.ComputeAnimationStepMs(ema, activeWorkers);
                long horizonMs = LibassLookaheadPolicy.ComputeLookaheadHorizonMs(ema);
                long candidate = LibassLookaheadPolicy.SnapToSceneBoundary(
                    maxScheduled + stepMs,
                    maxScheduled,
                    timing.MaxActiveEndMs,
                    timing.NextStartMs);

                if (candidate <= effectivePresentPts + horizonMs &&
                    candidate <= effectivePresentPts + LibassLookaheadPolicy.ScenePreRenderWindowMs)
                {
                    targetPtsMs = candidate;
                    MarkWorkerClaimedLocked(workerId, targetPtsMs, now);
                    return true;
                }
            }

            // Caso 3: CPU ociosa com tela vazia antes de um corte de cena -> PRÉ-RENDERIZA o 1º frame com até 1,4s de antecedência
            // NUNCA dispara durante animação/karaokê ativo para não saltar _libassScheduledThroughMs +1s e congelar o FPS!
            if (!isAnimating && timing.ActiveCount == 0 && upcomingSceneCut && workerId < 2)
            {
                targetPtsMs = nextBoundaryMs + 10;
                MarkWorkerClaimedLocked(workerId, targetPtsMs, now);
                return true;
            }

            // Caso 4: Heartbeat leve (apenas Worker 0, ~25 Hz) para detectar novos chunks ASS em diálogo calmo
            if (workerId == 0 && maxScheduled < effectivePresentPts + 40 && (now - _libassLastWorker0RunTicks) >= 40)
            {
                targetPtsMs = effectivePresentPts + 16;
                MarkWorkerClaimedLocked(workerId, targetPtsMs, now);
                return true;
            }

            return false;
        }
    }

    private void MarkWorkerClaimedLocked(int workerId, long targetPtsMs, long nowTicks)
    {
        if (targetPtsMs > _libassScheduledThroughMs)
        {
            _libassScheduledThroughMs = targetPtsMs;
        }
        _libassWorkerBusy[workerId] = true;
        _libassWorkerTargetPts[workerId] = targetPtsMs;
        if (workerId == 0)
        {
            _libassLastWorker0RunTicks = nowTicks;
        }
    }

    private void LibassWorkerLoop(int workerId)
    {
        var signal = _libassWorkSignals[workerId];
        const int FallbackCanvasWidth = LibassNativeRenderer.LightCanvasWidth;     // 1280
        const int FallbackCanvasHeight = LibassNativeRenderer.LightCanvasHeight;   // 720
        const int ExtremeCanvasWidth = LibassNativeRenderer.ExtremeCanvasWidth;    // 960 (apenas picos extremos ass>=85ms em 720p)
        const int ExtremeCanvasHeight = LibassNativeRenderer.ExtremeCanvasHeight;  // 540

        while (!_disposed)
        {
            if (!TryClaimLibassJob(workerId, out long targetPtsMs, out int gen, out bool isForceImmediate))
            {
                try { signal.WaitOne(250); }
                catch
                {
                    if (_disposed) break;
                }
                continue;
            }

            try
            {
                if (gen != Volatile.Read(ref _libassGeneration) || _disposed || !_libass.IsActiveTrackLoaded)
                {
                    continue;
                }

                // Troca proativa ANTES de renderizar o 1º frame de uma cena pesada:
                // - Vetorial/3D extremo (\p1..\p9, perspectiva 3D, >=700 chars) -> 540p (960x540) direto antes do corte!
                // - Karaokê \clip bezier / alta densidade (>=8 eventos) -> 720p (1280x720) direto antes do corte!
                // NUNCA chama ass_set_frame_size (720p -> 540p) no meio de um movimento/scroll (evita wipe de cache de ~950ms).
                int proactiveTargetW = 0;
                int proactiveTargetH = 0;
                int prevTargetW = 0;
                lock (_libassWorkLock)
                {
                    bool inHeavyWindow = IsInHeavyAssWindowLocked(targetPtsMs);
                    bool inExtremeWindow = IsInExtremeAssWindowLocked(targetPtsMs);
                    int nextW = LibassLookaheadPolicy.SelectProactiveTargetWidth(
                        _libassTargetCanvasWidth,
                        FallbackCanvasWidth,
                        ExtremeCanvasWidth,
                        _libassLastKnownTiming.ActiveCount,
                        inHeavyWindow,
                        inExtremeWindow);
                    if (nextW < _libassTargetCanvasWidth)
                    {
                        prevTargetW = _libassTargetCanvasWidth;
                        _libassTargetCanvasWidth = nextW;
                        _libassConsecutiveHeavyFrames = 0;
                        _libassCalmSinceTicks = 0;
                        proactiveTargetW = nextW;
                        proactiveTargetH = nextW == ExtremeCanvasWidth ? ExtremeCanvasHeight : FallbackCanvasHeight;
                    }
                }
                if (proactiveTargetW > 0)
                {
                    if (_libass.SetActiveCanvasSize(proactiveTargetW, proactiveTargetH))
                    {
                        string tierLabel = proactiveTargetW == ExtremeCanvasWidth ? "540p proativo" : "720p proativo";
                        NuvioDiagnosticsLog.Write("SUB", $"libass {tierLabel} ativado ({proactiveTargetW}x{proactiveTargetH}) antes da cena pesada (t={targetPtsMs}ms)");
                    }
                    else
                    {
                        lock (_libassWorkLock) { _libassTargetCanvasWidth = prevTargetW; }
                    }
                }

                var frame = _libass.RenderFrame(targetPtsMs, workerId: workerId);
                double renderMs = frame.RenderMs;
                long frameEndTicks = Environment.TickCount64;

                if (gen != Volatile.Read(ref _libassGeneration) || _disposed)
                {
                    _libass.ReturnFrameBuffers(frame);
                    continue;
                }

                bool shouldSwitchToFallback = false;
                bool shouldRestoreLight720 = false;
                bool shouldRestoreFullHd = false;
                int heavyCountSnapshot = 0;
                bool wakeAux1 = false;

                lock (_libassWorkLock)
                {
                    if (gen != Volatile.Read(ref _libassGeneration))
                    {
                        _libass.ReturnFrameBuffers(frame);
                        continue;
                    }

                    if (targetPtsMs >= _libassLastKnownTiming.NextStartMs || _libassLastKnownTiming.NextStartMs < 0 ||
                        frame.MaxActiveEndMs >= 0 || frame.NextEventStartMs >= 0)
                    {
                        _libassLastKnownTiming = new LibassTimingWindow(
                            frame.MaxActiveEndMs,
                            frame.MinActiveEndMs,
                            frame.NextEventStartMs,
                            frame.HasImage ? 1 : 0);
                        _libassLastTimingRefreshTicks = frameEndTicks;
                    }

                    if (frame.Changed)
                    {
                        _libassConsecutiveChangedFrames++;
                        _libassLastChangedRenderTicks = frameEndTicks;
                        // Clampa picos isolados (ex.: stall de SO) em 220ms para não contaminar a cadência do lookahead
                        double emaSample = Math.Min(renderMs, 220.0);
                        _libassEmaRenderMs = _libassEmaRenderMs <= 0.1
                            ? emaSample
                            : (_libassEmaRenderMs * 0.65) + (emaSample * 0.35);

                        // Auto-escala limpa sem wipe mid-scroll:
                        // - 540p é ativado SOMENTE de forma proativa ANTES da cena vetorial/3D extrema começar;
                        // - 1080p -> 720p: proativo antes de cena pesada ou reativo (>=135ms em 1 frame / >=100ms em 2 frames);
                        // - 540p -> 720p: restaura após 2,5s calmos fora de janela extrema;
                        // - 720p -> 1080p: restaura após 6s calmos (<25ms ou vazio) fora de janela pesada.
                        if (renderMs >= 100.0 && _libassTargetCanvasWidth > FallbackCanvasWidth && frame.CanvasWidth > FallbackCanvasWidth)
                        {
                            _libassConsecutiveHeavyFrames++;
                            _libassCalmSinceTicks = 0;
                            if (renderMs >= 135.0 || _libassConsecutiveHeavyFrames >= 2)
                            {
                                _libassTargetCanvasWidth = FallbackCanvasWidth;
                                shouldSwitchToFallback = true;
                                heavyCountSnapshot = _libassConsecutiveHeavyFrames;
                                _libassConsecutiveHeavyFrames = 0;
                            }
                        }
                        else
                        {
                            _libassConsecutiveHeavyFrames = 0;
                            if (_libassTargetCanvasWidth == ExtremeCanvasWidth)
                            {
                                if ((!frame.HasImage || (renderMs < 35.0 && frame.AssMs < 28.0)) && !IsInExtremeAssWindowLocked(targetPtsMs))
                                {
                                    if (_libassCalmSinceTicks == 0) _libassCalmSinceTicks = frameEndTicks;
                                    else if (frameEndTicks - _libassCalmSinceTicks >= 2500)
                                    {
                                        _libassTargetCanvasWidth = FallbackCanvasWidth;
                                        shouldRestoreLight720 = true;
                                        _libassCalmSinceTicks = 0;
                                    }
                                }
                                else
                                {
                                    _libassCalmSinceTicks = 0;
                                }
                            }
                            else if (_libassTargetCanvasWidth < LibassNativeRenderer.DefaultCanvasWidth)
                            {
                                if ((!frame.HasImage || renderMs < 25.0) && !IsInHeavyAssWindowLocked(targetPtsMs))
                                {
                                    if (_libassCalmSinceTicks == 0) _libassCalmSinceTicks = frameEndTicks;
                                    else if (frameEndTicks - _libassCalmSinceTicks >= 6000)
                                    {
                                        _libassTargetCanvasWidth = LibassNativeRenderer.DefaultCanvasWidth;
                                        shouldRestoreFullHd = true;
                                        _libassCalmSinceTicks = 0;
                                    }
                                }
                                else
                                {
                                    _libassCalmSinceTicks = 0;
                                }
                            }
                        }

                        // Rejeita frame fora de ordem (mais antigo que o já exibido em tela após um pico)
                        // ou cujo bloco contíguo inteiro já terminou em lacuna vazia real!
                        long liveNowPts = EstimateLivePtsForWorkerLocked(frameEndTicks);
                        bool outOfOrder = !isForceImmediate &&
                                          LibassLookaheadPolicy.IsOutOfOrderFrame(frame.TargetPtsMs, _libassDisplayedTargetPtsMs);
                        bool blockEnded = !isForceImmediate &&
                                          LibassLookaheadPolicy.IsContiguousBlockEnded(liveNowPts, frame.HasImage, frame.MaxActiveEndMs);

                        if (outOfOrder || blockEnded)
                        {
                            _libassStatsDrops++;
                            _libass.ReturnFrameBuffers(frame);
                        }
                        else
                        {
                            InsertQueuedLibassFrameLocked(frame);
                        }

                        _libassStatsRendered++;
                        _libassStatsSumMs += renderMs;
                        _libassStatsAssSumMs += frame.AssMs;
                        _libassStatsBlendSumMs += frame.BlendMs;
                        if (renderMs > _libassStatsMaxMs) _libassStatsMaxMs = renderMs;
                        if (frame.Band0 is { } b0)
                        {
                            _libassStatsLastDesc = frame.Band1 is { } b1
                                ? $"{b0.Width}x{b0.Height}+{b1.Width}x{b1.Height}@{frame.CanvasWidth}x{frame.CanvasHeight}"
                                : $"{b0.Width}x{b0.Height}@{frame.CanvasWidth}x{frame.CanvasHeight}";
                        }
                        else
                        {
                            _libassStatsLastDesc = "empty";
                        }

                        if (frameEndTicks - _libassStatsWindowStartTicks >= 5000)
                        {
                            double avgMs = _libassStatsRendered > 0 ? _libassStatsSumMs / _libassStatsRendered : 0;
                            double avgAss = _libassStatsRendered > 0 ? _libassStatsAssSumMs / _libassStatsRendered : 0;
                            double avgBlend = _libassStatsRendered > 0 ? _libassStatsBlendSumMs / _libassStatsRendered : 0;
                            NuvioDiagnosticsLog.Write(
                                "SUB",
                                $"libass 5s: frames={_libassStatsRendered}, avg={avgMs:0.0}ms (ass={avgAss:0.0}ms, blend={avgBlend:0.0}ms), max={_libassStatsMaxMs:0.0}ms, q={_libassFrameQueue.Count}, drops={_libassStatsDrops}, last={_libassStatsLastDesc}, {NuvioDiagnosticsLog.GetProcessMemorySummary()}");
                            _libassStatsWindowStartTicks = frameEndTicks;
                            _libassStatsRendered = 0;
                            _libassStatsDrops = 0;
                            _libassStatsSumMs = 0;
                            _libassStatsAssSumMs = 0;
                            _libassStatsBlendSumMs = 0;
                            _libassStatsMaxMs = 0;
                        }

                        if (_libassFrameQueue.Count < LibassLookaheadPolicy.MaxQueuedFrames &&
                            _libass.WorkerCount >= 2 && _libassEmaRenderMs >= 38.0)
                        {
                            wakeAux1 = true;
                        }
                    }
                    else
                    {
                        _libassConsecutiveChangedFrames = 0;
                        if (_libassTargetCanvasWidth == ExtremeCanvasWidth && !IsInExtremeAssWindowLocked(targetPtsMs))
                        {
                            if (_libassCalmSinceTicks == 0) _libassCalmSinceTicks = frameEndTicks;
                            else if (frameEndTicks - _libassCalmSinceTicks >= 2500)
                            {
                                _libassTargetCanvasWidth = FallbackCanvasWidth;
                                shouldRestoreLight720 = true;
                                _libassCalmSinceTicks = 0;
                            }
                        }
                        else if (_libassTargetCanvasWidth < LibassNativeRenderer.DefaultCanvasWidth && !IsInHeavyAssWindowLocked(targetPtsMs))
                        {
                            if (_libassCalmSinceTicks == 0) _libassCalmSinceTicks = frameEndTicks;
                            else if (frameEndTicks - _libassCalmSinceTicks >= 5000)
                            {
                                _libassTargetCanvasWidth = LibassNativeRenderer.DefaultCanvasWidth;
                                shouldRestoreFullHd = true;
                                _libassCalmSinceTicks = 0;
                            }
                        }
                    }
                }

                if (shouldSwitchToFallback)
                {
                    if (_libass.SetActiveCanvasSize(FallbackCanvasWidth, FallbackCanvasHeight))
                    {
                        lock (_libassWorkLock)
                        {
                            _libassEmaRenderMs = Math.Min(_libassEmaRenderMs * 0.45, 90.0);
                        }
                        NuvioDiagnosticsLog.Write("SUB", $"libass 720p adaptativo ativado ({FallbackCanvasWidth}x{FallbackCanvasHeight}) após {heavyCountSnapshot} frame(s) ({renderMs:0.0}ms)");
                    }
                    else
                    {
                        lock (_libassWorkLock) { _libassTargetCanvasWidth = LibassNativeRenderer.DefaultCanvasWidth; }
                    }
                }
                else if (shouldRestoreLight720)
                {
                    if (_libass.SetActiveCanvasSize(FallbackCanvasWidth, FallbackCanvasHeight))
                    {
                        NuvioDiagnosticsLog.Write("SUB", $"libass restaurado para {FallbackCanvasWidth}x{FallbackCanvasHeight}");
                    }
                    else
                    {
                        lock (_libassWorkLock) { _libassTargetCanvasWidth = ExtremeCanvasWidth; }
                    }
                }
                else if (shouldRestoreFullHd)
                {
                    if (_libass.SetActiveCanvasSize(LibassNativeRenderer.DefaultCanvasWidth, LibassNativeRenderer.DefaultCanvasHeight))
                    {
                        NuvioDiagnosticsLog.Write("SUB", "libass restaurado para 1920x1080");
                    }
                    else
                    {
                        lock (_libassWorkLock) { _libassTargetCanvasWidth = FallbackCanvasWidth; }
                    }
                }

                if (wakeAux1 && workerId != 1) { try { _libassWorkSignals[1].Set(); } catch { } }
                if (workerId != 0 && wakeAux1) { try { _libassWorkSignals[0].Set(); } catch { } }
            }
            catch (Exception ex)
            {
                NuvioDiagnosticsLog.Write("SUB", $"libass worker#{workerId} erro: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                lock (_libassWorkLock)
                {
                    _libassWorkerBusy[workerId] = false;
                    _libassWorkerTargetPts[workerId] = -1;
                }
            }
        }
    }

    private void InsertQueuedLibassFrameLocked(LibassFrameResult frame)
    {
        int idx = _libassFrameQueue.Count;
        while (idx > 0 && _libassFrameQueue[idx - 1].TargetPtsMs > frame.TargetPtsMs)
        {
            idx--;
        }
        // Se já existe frame exatamente no mesmo PTS, substitui pelo novo e devolve buffers do antigo
        if (idx > 0 && _libassFrameQueue[idx - 1].TargetPtsMs == frame.TargetPtsMs)
        {
            var old = _libassFrameQueue[idx - 1];
            _libassQueuedBytes = Math.Max(0, _libassQueuedBytes - old.TotalByteCount);
            _libass.ReturnFrameBuffers(old);
            _libassFrameQueue[idx - 1] = frame;
            _libassQueuedBytes += frame.TotalByteCount;
            return;
        }

        _libassFrameQueue.Insert(idx, frame);
        _libassQueuedBytes += frame.TotalByteCount;

        // Mantém fila estritamente dentro do teto de profundidade/RAM (descarta o mais antigo já ultrapassado se necessário)
        while (_libassFrameQueue.Count > LibassLookaheadPolicy.MaxQueuedFrames + 2 ||
               (_libassFrameQueue.Count > 2 && _libassQueuedBytes > LibassLookaheadPolicy.MaxQueuedBytes + 6L * 1024 * 1024))
        {
            var dropped = _libassFrameQueue[0];
            _libassFrameQueue.RemoveAt(0);
            _libassQueuedBytes = Math.Max(0, _libassQueuedBytes - dropped.TotalByteCount);
            _libassStatsDrops++;
            _libass.ReturnFrameBuffers(dropped);
        }
    }

    private void InvalidateQueuedFramesFromPts(long startPtsMs)
    {
        List<LibassFrameResult>? toReturn = null;
        bool wakeWorkers = false;

        lock (_libassWorkLock)
        {
            if (_libassScheduledThroughMs < startPtsMs) return;
            long livePts = _libassLatestLivePtsMs;
            if (startPtsMs < livePts - 2000) return;

            for (int i = _libassFrameQueue.Count - 1; i >= 0; i--)
            {
                if (_libassFrameQueue[i].TargetPtsMs >= startPtsMs)
                {
                    var f = _libassFrameQueue[i];
                    _libassFrameQueue.RemoveAt(i);
                    _libassQueuedBytes = Math.Max(0, _libassQueuedBytes - f.TotalByteCount);
                    toReturn ??= new List<LibassFrameResult>(4);
                    toReturn.Add(f);
                }
            }

            long rewindTo = Math.Max(livePts - 30, startPtsMs - 1);
            if (rewindTo < _libassScheduledThroughMs)
            {
                _libassScheduledThroughMs = rewindTo;
                wakeWorkers = true;
            }
        }

        if (toReturn is not null)
        {
            foreach (var f in toReturn) _libass.ReturnFrameBuffers(f);
        }
        if (wakeWorkers)
        {
            try { _libassWorkSignals[0].Set(); } catch { }
        }
    }

    private void FlushLibassQueueAndDisplayState()
    {
        _libass.InvalidateOutput();
        List<LibassFrameResult>? toReturn = null;
        lock (_libassWorkLock)
        {
            if (_libassFrameQueue.Count > 0)
            {
                toReturn = new List<LibassFrameResult>(_libassFrameQueue);
                _libassFrameQueue.Clear();
            }
            _libassQueuedBytes = 0;
            _libassScheduledThroughMs = -1;
            _libassHasForceImmediate = false;
            _libassLastChangedRenderTicks = 0;
            _libassLastKnownTiming = new LibassTimingWindow(-1, -1, -1, 0);
            _libassLastTimingRefreshTicks = 0;
            _libassDisplayedHasImage = false;
            _libassDisplayedTargetPtsMs = -1;
            _libassDisplayedMaxEndMs = -1;
            _libassConsecutiveHeavyFrames = 0;
            _libassConsecutiveChangedFrames = 0;
            _libassCalmSinceTicks = 0;
        }
        if (toReturn is not null)
        {
            foreach (var f in toReturn) _libass.ReturnFrameBuffers(f);
        }
    }

    private static double GetMonotonicClockMs() =>
        Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;

    private long GetCurrentLibassVideoPtsMs(long nowTicks, bool useInterpolatedTime)
    {
        long basePosMs;
        if (useInterpolatedTime && _libassClock.IsInitialized && _cachedPlayerState == PlayerState.Playing)
        {
            _libassClock.SetRate(_playbackSpeed);
            basePosMs = (long)Math.Round(_libassClock.ReadMs(GetMonotonicClockMs(), isPlaying: true));
        }
        else
        {
            basePosMs = _lastPositionMs;
        }
        long delay = _libass.IsLiveEmbeddedMode
            ? (_libassHasRealMkvDemuxChunks ? _subtitleDelayMs : 0)
            : _subtitleDelayMs;
        return Math.Max(0, basePosMs - delay); // mesmo sinal do SubtitleParser (positivo = exibe mais tarde)
    }

    private void OnPlaybackPauseStateChangedOnUi(bool isPaused)
    {
        _cachedPlayerState = isPaused ? PlayerState.Paused : PlayerState.Playing;
        if (!_libass.IsActiveTrackLoaded) return;

        long pos = _lastPositionMs;
        if (_player is not null)
        {
            try { pos = _player.GetPlayPosition(); } catch { }
        }
        _lastPositionMs = pos;
        _libassLastPolledRawPosMs = -1;
        _libassLastPolledPosTicks = 0;
        ResetLibassClock(pos);
        Interlocked.Increment(ref _libassGeneration);
        FlushLibassQueueOnly();

        if (!isPaused)
        {
            RenderLibassIfActive(useInterpolatedTime: true);
        }
    }

    private void FlushLibassQueueOnly()
    {
        _libass.InvalidateOutput();
        List<LibassFrameResult>? toReturn = null;
        lock (_libassWorkLock)
        {
            if (_libassFrameQueue.Count > 0)
            {
                toReturn = new List<LibassFrameResult>(_libassFrameQueue);
                _libassFrameQueue.Clear();
            }
            _libassQueuedBytes = 0;
            _libassScheduledThroughMs = -1;
            _libassDisplayedTargetPtsMs = -1;
            _libassHasForceImmediate = false;
            _libassLastChangedRenderTicks = 0;
            _libassLastTimingRefreshTicks = 0;
        }
        if (toReturn is not null)
        {
            foreach (var f in toReturn) _libass.ReturnFrameBuffers(f);
        }
    }

    private void PresentDueLibassFramesOnUiThread()
    {
        long now = Environment.TickCount64;
        bool isPlaying = _cachedPlayerState == PlayerState.Playing && !_isSeekInFlight;

        // Detecção de borda de subida em GetPlayPosition() (~20 Hz enquanto ASS ativo) com medição de latência IPC:
        // carimba a leitura no ponto médio da consulta e descarta consultas lentas (>40ms) no SubtitleSmoothClock.
        if (isPlaying && _player is not null && now - _libassLastPolledPosTicks >= 48 &&
            now >= _seekLockUntilTicks)
        {
            _libassLastPolledPosTicks = now;
            try
            {
                long qStart = Stopwatch.GetTimestamp();
                long polledPos = _player.GetPlayPosition();
                long qEnd = Stopwatch.GetTimestamp();
                double halfQueryMs = (qEnd - qStart) * 500.0 / Stopwatch.Frequency;
                double sampleMidMonoMs = (qStart + qEnd) * 500.0 / Stopwatch.Frequency;
                if (polledPos >= 0 && polledPos != _libassLastPolledRawPosMs)
                {
                    _libassLastPolledRawPosMs = polledPos;
                    _lastPositionMs = polledPos;
                    _lastPositionSampleTicks = now;
                    _libassLastPositionAdvanceTicks = now;
                    if (_libassBufferingFrozen)
                    {
                        _libassBufferingFrozen = false;
                    }
                    UpdateLibassClockFromPlayer(polledPos, sampleMidMonoMs, halfQueryMs);
                }
            }
            catch { }
        }

        // Congela a interpolação do relógio durante buffering ou stall do decoder (>450ms sem avanço),
        // evitando que a legenda avance sozinha enquanto o vídeo está travado aguardando rede.
        bool isClockStalled = _libassBufferingFrozen ||
            (isPlaying && _hasVideoStarted && _libassLastPositionAdvanceTicks > 0 &&
             now >= _seekLockUntilTicks && (now - _libassLastPositionAdvanceTicks) >= 450);
        if (isClockStalled)
        {
            _libassClock.AddSample(_lastPositionMs, GetMonotonicClockMs(), 0.0, isPlaying: false);
        }

        long livePtsMs = GetCurrentLibassVideoPtsMs(now, useInterpolatedTime: isPlaying && !isClockStalled);
        long presentThresholdPts = LibassLookaheadPolicy.ComputePresentThresholdPts(livePtsMs, isPlaying && !isClockStalled);

        LibassFrameResult? toPresent = null;
        List<LibassFrameResult>? toReturn = null;
        bool shouldClearExpiredNow = false;
        bool wake0 = false;
        bool wake1 = false;

        lock (_libassWorkLock)
        {
            _libassLatestLivePtsMs = livePtsMs;
            _libassLatestLiveTicks = now;

            // Consome todos os frames cuja janela de apresentação (PTS compensado pelo compositor DALi) chegou
            int dueCount = 0;
            while (dueCount < _libassFrameQueue.Count &&
                   _libassFrameQueue[dueCount].TargetPtsMs <= presentThresholdPts)
            {
                dueCount++;
            }

            if (dueCount > 0)
            {
                // Mantém SEMPRE o frame mais recente devido e estritamente monotônico (> _libassDisplayedTargetPtsMs),
                // nunca regredindo no tempo quando um worker lento termina depois de um worker rápido!
                for (int i = 0; i < dueCount; i++)
                {
                    var f = _libassFrameQueue[i];
                    _libassQueuedBytes = Math.Max(0, _libassQueuedBytes - f.TotalByteCount);

                    bool isNewest = i == dueCount - 1;
                    bool outOfOrder = isPlaying && LibassLookaheadPolicy.IsOutOfOrderFrame(f.TargetPtsMs, _libassDisplayedTargetPtsMs);
                    bool endedInEmptyGap = isPlaying && LibassLookaheadPolicy.IsContiguousBlockEnded(
                        livePtsMs, f.HasImage, f.MaxActiveEndMs);

                    if (isNewest && !outOfOrder && !endedInEmptyGap)
                    {
                        toPresent = f;
                    }
                    else
                    {
                        if (!isNewest || outOfOrder || endedInEmptyGap) _libassStatsDrops++;
                        toReturn ??= new List<LibassFrameResult>(dueCount);
                        toReturn.Add(f);
                    }
                }
                _libassFrameQueue.RemoveRange(0, dueCount);
            }

            if (toPresent is { } pres)
            {
                _libassDisplayedHasImage = pres.HasImage;
                _libassDisplayedTargetPtsMs = pres.TargetPtsMs;
                _libassDisplayedMaxEndMs = pres.MaxActiveEndMs;
            }
            else if (isPlaying && _libassDisplayedHasImage &&
                     LibassLookaheadPolicy.IsContiguousBlockEnded(
                         livePtsMs,
                         hasImage: true,
                         _libassDisplayedMaxEndMs))
            {
                _libassDisplayedHasImage = false;
                _libassDisplayedMaxEndMs = -1;
                shouldClearExpiredNow = true;
            }

            if (isPlaying && _libassFrameQueue.Count < LibassLookaheadPolicy.MaxQueuedFrames &&
                _libassQueuedBytes < LibassLookaheadPolicy.MaxQueuedBytes)
            {
                if (!_libassWorkerBusy[0]) wake0 = true;
                if (_libass.WorkerCount >= 2 && !_libassWorkerBusy[1] &&
                    _libassEmaRenderMs >= 38.0 && _libassWorkerBusy[0])
                {
                    wake1 = true;
                }
            }
        }

        if (toReturn is not null)
        {
            foreach (var old in toReturn) _libass.ReturnFrameBuffers(old);
        }

        if (toPresent is { } presentFrame)
        {
            try
            {
                LibassFrameRendered?.Invoke(presentFrame);
            }
            finally
            {
                _libass.ReturnFrameBuffers(presentFrame);
            }
        }
        else if (shouldClearExpiredNow)
        {
            var empty = new LibassFrameResult(
                Changed: true,
                HasImage: false,
                CanvasWidth: _libass.CanvasWidth,
                CanvasHeight: _libass.CanvasHeight,
                Band0: null,
                Band1: null,
                RenderMs: 0,
                TargetPtsMs: livePtsMs);
            LibassFrameRendered?.Invoke(empty);
        }

        if (wake0 || wake1)
        {
            EnsureLibassWorkersStarted();
            if (wake0) { try { _libassWorkSignals[0].Set(); } catch { } }
            if (wake1) { try { _libassWorkSignals[1].Set(); } catch { } }
        }
    }

    private void ResetLibassClock(long positionMs)
    {
        long clamped = Math.Max(0, positionMs);
        long nowTicks = Environment.TickCount64;
        _libassClock.SetRate(_playbackSpeed);
        _libassClock.Reset(clamped, (long)Math.Round(GetMonotonicClockMs()));
        _libassEmaRenderMs = 0.0;
        _libassLastPolledRawPosMs = -1;
        _libassLastPolledPosTicks = 0;
        _libassBufferingFrozen = false;
        _libassLastPositionAdvanceTicks = nowTicks;
        lock (_libassWorkLock)
        {
            long delay = _libass.IsLiveEmbeddedMode
                ? (_libassHasRealMkvDemuxChunks ? _subtitleDelayMs : 0)
                : _subtitleDelayMs;
            _libassLatestLivePtsMs = Math.Max(0, clamped - delay);
            _libassLatestLiveTicks = nowTicks;
        }
    }

    /// <summary>
    /// Relógio anti-jitter baseado em mediana + deriva suave (4 ms/s) e filtro de consultas lentas
    /// (>40ms), inspirado em `relogio.c` (Namer03/NuvioLN-prebuilds `claude/subtitle-frame-lock`).
    /// </summary>
    private void UpdateLibassClockFromPlayer(long reportedPosMs, double sampleMidNowMs, double halfQueryMs)
    {
        if (!_libassClock.IsInitialized)
        {
            ResetLibassClock(reportedPosMs);
        }

        _libassClock.SetRate(_playbackSpeed);
        bool majorJump = _libassClock.AddSample(reportedPosMs, sampleMidNowMs, halfQueryMs, isPlaying: true);
        if (majorJump)
        {
            FlushLibassQueueAndDisplayState();
        }
    }

    private void RenderLibassIfActive(bool useInterpolatedTime = false, bool forceImmediate = false)
    {
        if (_disposed || !_isInPlaybackMode || !_libass.IsActiveTrackLoaded) return;

        long now = Environment.TickCount64;
        if (forceImmediate)
        {
            ResetLibassClock(_lastPositionMs);
            FlushLibassQueueAndDisplayState();
            long targetPts = GetCurrentLibassVideoPtsMs(now, useInterpolatedTime: false);
            EnsureLibassWorkersStarted();
            lock (_libassWorkLock)
            {
                _libassLatestLivePtsMs = targetPts;
                _libassLatestLiveTicks = now;
                _libassForceImmediatePts = targetPts;
                _libassForceImmediateGen = Volatile.Read(ref _libassGeneration);
                _libassHasForceImmediate = true;
            }
            try { _libassWorkSignals[0].Set(); } catch { }
            return;
        }

        long livePts = GetCurrentLibassVideoPtsMs(now, useInterpolatedTime);
        EnsureLibassWorkersStarted();
        lock (_libassWorkLock)
        {
            _libassLatestLivePtsMs = livePts;
            _libassLatestLiveTicks = now;
        }
        for (int i = 0; i < _libass.WorkerCount && i < LibassNativeRenderer.MaxWorkers; i++)
        {
            try { _libassWorkSignals[i].Set(); } catch { }
        }
    }

    private void EmitLibassEmpty()
    {
        Interlocked.Increment(ref _libassGeneration);
        FlushLibassQueueAndDisplayState();

        var empty = new LibassFrameResult(
            Changed: true,
            HasImage: false,
            CanvasWidth: _libass.CanvasWidth,
            CanvasHeight: _libass.CanvasHeight,
            Band0: null,
            Band1: null,
            RenderMs: 0);
        UiThreadDispatcher.Post(() => LibassFrameRendered?.Invoke(empty));
    }

    private void EmitSubtitleIfChanged()
    {
        var frameKey = _currentSubtitleFrame.CacheKey;
        if (!string.Equals(frameKey, _lastEmittedSubtitleFrameKey, StringComparison.Ordinal))
        {
            _lastEmittedSubtitleFrameKey = frameKey;
            SubtitleFrameChanged?.Invoke(_currentSubtitleFrame);
        }
        if (!string.Equals(_currentSubtitleText, _lastEmittedSubtitle, StringComparison.Ordinal))
        {
            _lastEmittedSubtitle = _currentSubtitleText;
            SubtitleTextChanged?.Invoke(_currentSubtitleText);
        }
    }

    private void EmitTelemetryNow()
    {
        _lastTelemetryEmitTicks = Environment.TickCount64;
        TelemetryUpdated?.Invoke(BuildTelemetrySnapshot());
    }

    private void EmitProgressCheckpointNow(bool force = false)
    {
        if (_activeRequest is null) return;
        if (!force && _lastPositionMs < 5_000) return;
        _lastCheckpointMs = _lastPositionMs;
        ProgressCheckpoint?.Invoke(_activeRequest, _lastPositionMs, _durationMs);
    }

    private void EmitProgressCheckpointAsync(bool force = false)
    {
        var req = _activeRequest;
        long pos = _lastPositionMs;
        long dur = _durationMs;
        if (req is null) return;
        if (!force && pos < 5_000) return;
        _lastCheckpointMs = pos;
        var handler = ProgressCheckpoint;
        if (handler is null) return;
        _ = Task.Run(() =>
        {
            try { handler.Invoke(req, pos, dur); } catch { /* ignore */ }
        });
    }

    private static int PickPreferredSubtitleIndex(
        IReadOnlyList<ExternalSubtitleItem> subs,
        string? explicitUrl,
        string preferredLang)
    {
        if (subs.Count == 0) return -1;
        if (!string.IsNullOrWhiteSpace(explicitUrl))
        {
            for (int i = 0; i < subs.Count; i++)
            {
                if (string.Equals(subs[i].Url, explicitUrl, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
        }

        for (int i = 0; i < subs.Count; i++)
        {
            if (MatchesLanguage(subs[i].Lang + " " + subs[i].Label, preferredLang))
                return i;
        }

        return 0;
    }

    private static bool MatchesLanguage(string rawLang, string preferred)
    {
        var l = (rawLang ?? string.Empty).Trim().ToLowerInvariant();
        var p = (preferred ?? "pt").Trim().ToLowerInvariant();
        if (p == "pt")
        {
            return l.Contains("pt", StringComparison.Ordinal) ||
                   l.Contains("por", StringComparison.Ordinal) ||
                   l.Contains("pob", StringComparison.Ordinal) ||
                   l.Contains("brazil", StringComparison.Ordinal) ||
                   l.Contains("portug", StringComparison.Ordinal);
        }
        if (p == "en")
        {
            return l.Contains("en", StringComparison.Ordinal) ||
                   l.Contains("eng", StringComparison.Ordinal) ||
                   l.Contains("english", StringComparison.Ordinal) ||
                   l.Contains("ingl", StringComparison.Ordinal);
        }
        return l.Contains(p, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _telemetryTimer?.Stop(); _telemetryTimer?.Dispose(); } catch { /* ignore */ }
        try { _libassTimer?.Stop(); _libassTimer?.Dispose(); } catch { /* ignore */ }
        for (int i = 0; i < LibassNativeRenderer.MaxWorkers; i++)
        {
            try { _libassWorkSignals[i].Set(); } catch { /* ignore */ }
        }
        for (int i = 0; i < LibassNativeRenderer.MaxWorkers; i++)
        {
            try { _libassWorkerThreads[i]?.Join(250); } catch { /* ignore */ }
            try { _libassWorkSignals[i].Dispose(); } catch { /* ignore */ }
        }
        FlushLibassQueueAndDisplayState();
        _activePlayCts?.Cancel();
        _activePlayCts?.Dispose();
        try
        {
            if (_player is not null)
            {
                if (_player.State is PlayerState.Playing or PlayerState.Paused) _player.Stop();
                if (_player.State != PlayerState.Idle) _player.Unprepare();
                _player.Dispose();
            }
        }
        catch { /* ignore */ }
        _libass.Dispose();
        _subtitleHttp.Dispose();
        _opLock.Dispose();
    }
}
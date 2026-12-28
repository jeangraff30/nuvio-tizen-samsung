using System.Diagnostics;
using Nuvio.Tizen.Core.Diagnostics;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Core.Party;
using Tizen.NUI;

namespace Nuvio.Tizen.Poc.UI;

public sealed partial class PocMainShell
{
    // Tolerâncias adaptadas ao Samsung AVPlay (sem micro-nudge ±5% e com busca precisa em sync).
    private const long PartySeekThresholdMs = 2_800L;
    private const long PartyPausedToleranceMs = 1_500L;
    private const long PartySeekSettleMs = 4_500L;
    private const long PartyCorrectionIntervalMs = 750L;
    private const long PartyBufferingReportDelayMs = 1_500L;

    private PartyApi? _partyApi;
    private PartyManager? _partyManager;
    private string _partyDeviceId = string.Empty;
    private CancellationTokenSource? _partySyncCts;

    private bool _partyBehind;
    private long? _partyBehindMs;
    private float? _partyRateNudge;
    private string? _partyPreviousKey;
    private long _lastAppliedPartySeq = -1;
    private string? _lastAppliedPartyMemberId;
    private long _lastPartySeekTicks;
    private long _lastPartyCorrectionTicks;
    private long _partyBufferingSinceTicks;
    private long _partyMismatchSinceTicks;
    private long _partySeekLeadMs;
    private bool _partyMeasureSeekLead;
    private bool _partyPublishedInitial;
    private bool _partyApplyingRemoteAction;

    private void InitializeWatchParty()
    {
        _partyDeviceId = LoadOrCreatePartyDeviceId();
        _partyApi = new PartyApi(
            _supabase,
            () =>
            {
                var st = _store.Current;
                return (st.ServerConfig, st.AuthSession);
            },
            refreshed =>
            {
                _store.Update(s => s with { AuthSession = refreshed });
            });

        _partyManager = new PartyManager(
            _partyApi,
            () =>
            {
                var st = _store.Current;
                return (st.ServerConfig, st.AuthSession);
            },
            BuildCurrentPartyIdentity);

        _partyManager.StateChanged += OnPartyStateChanged;
        _partyManager.EventReceived += OnPartyEventReceived;
        _partyManager.NoticeReceived += OnPartyNoticeReceived;
        _partyManager.AvailabilityChanged += _ => UiThreadDispatcher.Post(RefreshWatchPartyUi);

        // Wire full-screen WatchPartyView
        _watchPartyView.PreviewRequested += (code, ct) => _partyManager.PreviewAsync(code, ct);
        _watchPartyView.JoinRequested += code => _partyManager.JoinAsync(code);
        _watchPartyView.WatchWithPartyRequested += media => _ = WatchWithPartyMediaAsync(media);
        _watchPartyView.LeaveRequested += () => _ = _partyManager.LeaveAsync();
        _watchPartyView.EndRequested += () => _ = _partyManager.EndAsync();
        _watchPartyView.RemoveMemberRequested += id => _ = _partyManager.RemoveMemberAsync(id);
        _watchPartyView.HostOnlyToggled += enabled => _ = _partyManager.SetHostOnlyAsync(enabled);
        _watchPartyView.SharingToggled += enabled => _ = _partyManager.SetSharingAsync(enabled);

        // Wire in-player WatchPartyPlayerPanel
        _watchPartyPanel.StartSessionRequested += () => _ = StartWatchPartyFromPlayerAsync();
        _watchPartyPanel.CatchUpRequested += CatchUpPartyPlayback;
        _watchPartyPanel.SwitchPartyMediaRequested += SwitchPartyToCurrentPlayerMedia;
        _watchPartyPanel.WatchWithPartyRequested += () =>
        {
            var media = _partyManager.CurrentParty?.Media;
            if (media is not null)
            {
                _watchPartyPanel.Close();
                _ = WatchWithPartyMediaAsync(media);
            }
        };
        _watchPartyPanel.LeaveRequested += () => _ = _partyManager.LeaveAsync();
        _watchPartyPanel.EndRequested += () => _ = _partyManager.EndAsync();
        _watchPartyPanel.RemoveMemberRequested += id => _ = _partyManager.RemoveMemberAsync(id);
        _watchPartyPanel.HostOnlyToggled += enabled => _ = _partyManager.SetHostOnlyAsync(enabled);
        _watchPartyPanel.SharingToggled += enabled => _ = _partyManager.SetSharingAsync(enabled);
        _watchPartyPanel.CloseRequested += () =>
        {
            _playerOverlay.IsWatchPartyPopoverOpen = false;
            if (_player.IsInPlaybackMode)
            {
                _playerOverlay.RestoreFocusToPartyButton();
            }
        };

        // Wire player lifecycle hooks for Watch Party
        _player.PartySeekInterceptor = OnPartySeekIntercept;
        _player.UserSeekPerformed += OnPlayerUserSeekForParty;
        _player.ManualPauseChanged += OnPlayerManualPauseForParty;
        _player.PlaybackExiting += OnPlayerExitingForParty;
        _playerOverlay.PlaybackSpeedChanged += OnPlayerSpeedChangedForParty;
    }

    private void OpenWatchPartyView()
    {
        RefreshWatchPartyUi();
        if (_partyManager is not null)
        {
            _ = _partyManager.RefreshAvailabilityAsync();
        }
    }

    private void OpenWatchPartyPlayerPanel()
    {
        if (_partyManager is null) return;
        var req = _activePlaybackRequest;
        var media = BuildCurrentPlayerPartyMedia();
        bool isSupported = req is not null && !req.IsTrailer && !string.IsNullOrWhiteSpace(req.ContentId) && !string.IsNullOrWhiteSpace(req.ContentType);
        bool canStart = _partyManager.CanUse;
        bool canShare = req is not null && PartyCodeHelper.IsShareableStreamUrl(req.Url);

        _playerOverlay.IsWatchPartyPopoverOpen = true;
        _watchPartyPanel.Open(
            _partyManager.State,
            media,
            isSupported,
            canStart,
            canShare,
            _partyBehind ? _partyBehindMs : null,
            _playerOverlay.PartyButtonAnchorCenterX);
    }

    private async Task StartWatchPartyFromPlayerAsync()
    {
        if (_partyManager is null) return;
        var media = BuildCurrentPlayerPartyMedia();
        if (media is null)
        {
            UiThreadDispatcher.Post(() => _playerOverlay.ShowPartyBanner("Este conteúdo não suporta Assistir juntos."));
            return;
        }
        var err = await _partyManager.CreateAsync(media).ConfigureAwait(false);
        if (err.HasValue)
        {
            UiThreadDispatcher.Post(() => _playerOverlay.ShowPartyBanner(WatchPartyView.FormatPartyError(err.Value)));
        }
        else
        {
            UiThreadDispatcher.Post(() =>
            {
                var code = _partyManager.CurrentParty?.Code ?? string.Empty;
                _playerOverlay.ShowPartyBanner($"Sessão criada · Código {PartyCodeHelper.Format(code)}", 3600);
            });
        }
    }

    private void SwitchPartyToCurrentPlayerMedia()
    {
        if (_partyManager is null) return;
        var media = BuildCurrentPlayerPartyMedia();
        if (media is null) return;
        _ = _partyManager.PublishMediaAsync(media, Math.Max(0L, _player.LastPositionMs));
    }

    private void CatchUpPartyPlayback()
    {
        _partyBehind = false;
        _partyBehindMs = null;
        _lastAppliedPartySeq = -1;
        RefreshWatchPartyUi();
        _playerOverlay.ShowPartyBanner("Reprodução sincronizada com o grupo");
    }

    private async Task WatchWithPartyMediaAsync(PartyMedia media)
    {
        var shared = _partyManager?.SharedStream;
        if (shared is not null &&
            string.Equals(shared.MediaKey, media.Key, StringComparison.Ordinal) &&
            PartyCodeHelper.IsShareableStreamUrl(shared.Url))
        {
            var settings = _store.Current.Settings;
            var partyResumeMs = ResolvePartyResumePositionMs(media.Key) ?? 0L;
            var req = new StreamPlaybackRequest
            {
                Title = media.Title,
                EpisodeSubtitle = media.Season.HasValue && media.Episode.HasValue
                    ? $"T{media.Season}, E{media.Episode}" + (string.IsNullOrWhiteSpace(media.EpisodeTitle) ? string.Empty : $" · {media.EpisodeTitle}")
                    : "Assistir juntos",
                Overview = media.Description ?? string.Empty,
                BackdropUrl = !string.IsNullOrWhiteSpace(media.Background) ? media.Background : media.Poster,
                PosterUrl = media.Poster,
                LogoUrl = media.Logo,
                ContentId = media.MetaId,
                ContentType = media.MetaType,
                VideoId = !string.IsNullOrWhiteSpace(media.VideoId)
                    ? media.VideoId
                    : (media.Season.HasValue && media.Episode.HasValue ? $"{media.MetaId}:{media.Season}:{media.Episode}" : media.MetaId),
                Season = media.Season,
                Episode = media.Episode,
                Url = shared.Url,
                Headers = new Dictionary<string, string>(shared.Headers),
                StreamAddonName = string.IsNullOrWhiteSpace(shared.AddonName) ? "Fonte da sessão" : shared.AddonName,
                StreamName = shared.Name ?? "Fonte compartilhada",
                StreamDescription = shared.Description,
                ResumePositionMs = partyResumeMs,
                PreferredAudioLanguage = string.IsNullOrWhiteSpace(settings.PreferredAudioLanguage) ? "pt" : settings.PreferredAudioLanguage,
                PreferredSubtitleLanguage = string.IsNullOrWhiteSpace(settings.PreferredSubtitleLanguage) ? "pt" : settings.PreferredSubtitleLanguage,
                SubtitleFontSize = settings.SubtitleFontSize,
                SubtitleColorHex = settings.SubtitleColorHex,
                SubtitleBackgroundAlpha = settings.SubtitleBackgroundAlpha,
                SubtitleBold = settings.SubtitleBold,
                SubtitleOutlineEnabled = settings.SubtitleOutlineEnabled,
                SubtitleOutlineColorHex = settings.SubtitleOutlineColorHex,
                SubtitleTextOpacity = settings.SubtitleTextOpacity,
                SubtitleBottomOffset = settings.SubtitleBottomOffset
            };
            UiThreadDispatcher.Post(() => StartStream(req));
            return;
        }

        // Abre a tela de detalhes para o convidado escolher sua própria fonte (ou auto-play se configurado)
        var item = new CatalogItem
        {
            Id = media.MetaId,
            Type = string.IsNullOrWhiteSpace(media.MetaType) ? "movie" : media.MetaType,
            Name = media.Title,
            Poster = media.Poster,
            Background = media.Background,
            Logo = media.Logo,
            Description = media.Description
        };
        await OpenDetailAsync(item, media.Season, media.Episode).ConfigureAwait(false);
    }

    private long? ResolvePartyResumePositionMs(string mediaKey)
    {
        var party = _partyManager?.CurrentParty;
        var pb = _partyManager?.CurrentPlayback;
        if (party is null || pb is null) return null;
        if (!string.Equals(party.Media.Key, mediaKey, StringComparison.Ordinal)) return null;
        if (pb.MediaKey is not null && !string.Equals(pb.MediaKey, mediaKey, StringComparison.Ordinal)) return null;
        return PartySync.ExpectedPositionMs(pb, _partyManager!.NowMs());
    }

    private void OnPartyStateChanged(PartyUiState state)
    {
        if (state.Party is not null)
        {
            EnsurePartySyncLoopRunning();
        }
        else
        {
            StopPartySyncLoop();
        }

        UiThreadDispatcher.Post(() =>
        {
            _playerOverlay.SetWatchPartyActive(state.Party is not null);
            RefreshWatchPartyUi();
        });
    }

    private void OnPartyEventReceived(PartyEvent ev)
    {
        string? msg = ev switch
        {
            PartyEvent.MemberJoined joined => $"{joined.Name} entrou na sessão",
            PartyEvent.MemberLeft left => $"{left.Name} saiu da sessão",
            PartyEvent.Removed => "Você foi removido da sessão",
            PartyEvent.Ended => "A sessão foi encerrada",
            PartyEvent.MediaChanged mc => $"Agora o grupo está assistindo a {WatchPartyView.FormatMediaTitle(mc.Media)}",
            PartyEvent.ControlChanged cc => cc.HostOnly
                ? "Agora só o organizador pode controlar a reprodução"
                : "Agora todos podem controlar a reprodução",
            _ => null
        };

        if (!string.IsNullOrEmpty(msg))
        {
            UiThreadDispatcher.Post(() =>
            {
                if (_player.IsInPlaybackMode)
                {
                    _playerOverlay.ShowPartyBanner(msg, 3200);
                }
            });
        }
    }

    private void OnPartyNoticeReceived(PartyNotice notice)
    {
        string text = notice.Action switch
        {
            PartyAction.Paused => $"{notice.Name} pausou o vídeo",
            PartyAction.Resumed => $"{notice.Name} retomou o vídeo",
            PartyAction.Seeked => $"{notice.Name} mudou a reprodução para {FormatPartyTimestamp(notice.PositionMs)}",
            PartyAction.Speed => $"{notice.Name} mudou a velocidade para {notice.Rate:0.##}x",
            _ => string.Empty
        };

        if (!string.IsNullOrEmpty(text))
        {
            UiThreadDispatcher.Post(() =>
            {
                if (_player.IsInPlaybackMode)
                {
                    _playerOverlay.ShowPartyBanner(text, 2600);
                }
            });
        }
    }

    private long? OnPartySeekIntercept(long targetMs)
    {
        if (_partyApplyingRemoteAction || _partyManager is null) return targetMs;
        var party = _partyManager.CurrentParty;
        var media = BuildCurrentPlayerPartyMedia();
        if (party is null || media is null || !string.Equals(party.Media.Key, media.Key, StringComparison.Ordinal)) return targetMs;
        if (party.CanControl) return targetMs;

        var pb = _partyManager.CurrentPlayback;
        if (pb is null) return targetMs;
        long partyPosMs = PartySync.ExpectedPositionMs(pb, _partyManager.NowMs(), Math.Max(0L, _player.DurationMs));
        switch (PartySync.EvaluateOwnSeek(targetMs, partyPosMs, _partyBehind))
        {
            case OwnSeekResult.Behind behind:
                _partyBehind = true;
                RefreshWatchPartyUi();
                return behind.PositionMs;
            case OwnSeekResult.CatchUp:
                CatchUpPartyPlayback();
                return null;
            default:
                _playerOverlay.ShowPartyBanner("Só o organizador pode controlar a reprodução");
                return null;
        }
    }

    private void OnPlayerUserSeekForParty(long targetMs)
    {
        if (_partyApplyingRemoteAction || _partyManager is null) return;
        var party = _partyManager.CurrentParty;
        var media = BuildCurrentPlayerPartyMedia();
        if (party is null || media is null || !string.Equals(party.Media.Key, media.Key, StringComparison.Ordinal)) return;
        if (!party.CanControl) return;

        _lastPartySeekTicks = Stopwatch.GetTimestamp();
        _partyManager.PublishPlayback(_player.IsPaused, Math.Max(0L, targetMs), _partyManager.CurrentPlayback?.Rate ?? _player.PlaybackSpeed);
    }

    private void OnPlayerManualPauseForParty(bool paused)
    {
        if (_partyApplyingRemoteAction || _partyManager is null) return;
        var party = _partyManager.CurrentParty;
        var media = BuildCurrentPlayerPartyMedia();
        if (party is null || media is null || !string.Equals(party.Media.Key, media.Key, StringComparison.Ordinal)) return;

        if (party.CanControl)
        {
            _partyManager.PublishPlayback(paused, Math.Max(0L, _player.LastPositionMs), _partyManager.CurrentPlayback?.Rate ?? _player.PlaybackSpeed);
        }
        else if (paused)
        {
            _partyBehind = true;
            _playerOverlay.ShowPartyBanner("Pausado só para você");
            RefreshWatchPartyUi();
        }
        else if (!_partyBehind && _partyManager.CurrentPlayback?.Paused == true)
        {
            ApplyRemotePauseState(paused: true, force: true);
            _playerOverlay.ShowPartyBanner("Só o organizador pode controlar a reprodução");
        }
    }

    private void OnPlayerSpeedChangedForParty(float rate)
    {
        if (_partyApplyingRemoteAction || _partyManager is null) return;
        var party = _partyManager.CurrentParty;
        var media = BuildCurrentPlayerPartyMedia();
        if (party is null || media is null || !string.Equals(party.Media.Key, media.Key, StringComparison.Ordinal)) return;

        if (party.CanControl)
        {
            _partyManager.PublishPlayback(_player.IsPaused, Math.Max(0L, _player.LastPositionMs), rate);
        }
        else
        {
            ApplyRemoteSpeed(_partyManager.CurrentPlayback?.Rate ?? 1f);
            _playerOverlay.ShowPartyBanner("Só o organizador pode controlar a reprodução");
        }
    }

    private void OnPlayerExitingForParty()
    {
        UiThreadDispatcher.Post(() =>
        {
            _playerOverlay.IsWatchPartyPopoverOpen = false;
            if (_watchPartyPanel.IsOpen) _watchPartyPanel.Close(immediate: true);
        });

        if (_partyManager is null) return;
        var party = _partyManager.CurrentParty;
        if (party is null) return;

        var media = BuildCurrentPlayerPartyMedia();
        var pb = _partyManager.CurrentPlayback;
        bool othersWatching = party.Presence.Values.Any(p =>
            !string.Equals(p.MemberId, party.MemberId, StringComparison.Ordinal) &&
            string.Equals(p.MediaKey, party.Media.Key, StringComparison.Ordinal) &&
            p.Status != PartyMemberStatus.Browsing);

        if (media is not null &&
            string.Equals(party.Media.Key, media.Key, StringComparison.Ordinal) &&
            pb is not null && !pb.Paused && !othersWatching && party.CanControl)
        {
            _partyManager.PublishPlayback(paused: true, positionMs: Math.Max(0L, _player.LastPositionMs), rate: pb.Rate);
        }
        _partyManager.SetLocalStatus(PartyMemberStatus.Browsing, null);
    }

    private void EnsurePartySyncLoopRunning()
    {
        if (_partySyncCts is not null) return;
        var cts = new CancellationTokenSource();
        _partySyncCts = cts;
        _partyBehind = false;
        _partyBehindMs = null;
        _partyRateNudge = null;
        _lastAppliedPartySeq = -1;
        _lastAppliedPartyMemberId = null;
        _partyPublishedInitial = false;
        _partyPreviousKey = null;
        _partySeekLeadMs = 0L;
        _partyMeasureSeekLead = false;

        _ = Task.Run(() => RunPartySyncLoopAsync(cts.Token), cts.Token);
    }

    private void StopPartySyncLoop()
    {
        var cts = _partySyncCts;
        _partySyncCts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); cts.Dispose(); } catch { }
        }
        ClearPartyRateNudge();
        _partyBehind = false;
        _partyBehindMs = null;
    }

    private async Task RunPartySyncLoopAsync(CancellationToken ct)
    {
        bool wasBehind = false;
        PartyStream? lastShared = null;
        StreamPlaybackRequest? cachedReq = null;
        PartyMedia? cachedMedia = null;
        PartyStream? cachedStream = null;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(250, ct).ConfigureAwait(false);
                var manager = _partyManager;
                var party = manager?.CurrentParty;
                if (manager is null || party is null) break;

                if (!_player.IsInPlaybackMode)
                {
                    cachedReq = null;
                    cachedMedia = null;
                    cachedStream = null;
                    manager.SetLocalStatus(PartyMemberStatus.Browsing, null);
                    ClearPartyRateNudge();
                    continue;
                }

                var currentReq = _activePlaybackRequest;
                if (!ReferenceEquals(currentReq, cachedReq))
                {
                    cachedReq = currentReq;
                    cachedMedia = BuildCurrentPlayerPartyMedia();
                    cachedStream = cachedMedia is not null ? BuildCurrentPlayerPartyStream(cachedMedia.Key) : null;
                }
                var media = cachedMedia;
                if (media is null) continue;
                var key = media.Key;

                if (!string.Equals(_partyPreviousKey, key, StringComparison.Ordinal))
                {
                    var prevKey = _partyPreviousKey;
                    _partyPreviousKey = key;
                    _partyBehind = false;
                    _partyBehindMs = null;
                    _lastAppliedPartySeq = -1;
                    if (!string.IsNullOrEmpty(prevKey) && string.Equals(party.Media.Key, prevKey, StringComparison.Ordinal) && party.IsHost)
                    {
                        _ = manager.PublishMediaAsync(media, 0L);
                    }
                }

                // Stream sharing sync (host only)
                var currentShared = party.IsHost && party.Sharing ? cachedStream : null;
                if (!Equals(currentShared, lastShared))
                {
                    lastShared = currentShared;
                    if (party.IsHost && party.Sharing)
                    {
                        _ = manager.ShareStreamAsync(currentShared);
                    }
                }

                long posMs = Math.Max(0L, _player.LastPositionMs);
                long durMs = Math.Max(0L, _player.DurationMs);
                bool initialLoading = _player.IsInitialLoading;
                bool loading = initialLoading || _player.IsSeekingOrBuffering;
                bool networkBuffering = _player.IsBufferingOnly;
                var pb = manager.CurrentPlayback;

                long? behindGap = pb is not null && _partyBehind && string.Equals(party.Media.Key, key, StringComparison.Ordinal)
                    ? PartySync.ExpectedPositionMs(pb, manager.NowMs(), durMs) - posMs
                    : null;

                PartyMemberStatus status;
                if (behindGap.HasValue)
                {
                    status = PartyMemberStatus.Behind;
                }
                else if (initialLoading)
                {
                    _partyBufferingSinceTicks = 0;
                    status = PartyMemberStatus.Loading;
                }
                else if (networkBuffering && !_player.IsRemotePartySeekInFlight)
                {
                    if (_partyBufferingSinceTicks == 0) _partyBufferingSinceTicks = Stopwatch.GetTimestamp();
                    status = ElapsedMs(_partyBufferingSinceTicks) > PartyBufferingReportDelayMs
                        ? PartyMemberStatus.Buffering
                        : PartyMemberStatus.Ready;
                }
                else
                {
                    _partyBufferingSinceTicks = 0;
                    status = PartyMemberStatus.Ready;
                }

                long? reportedBehind = status == PartyMemberStatus.Behind && behindGap.HasValue
                    ? PartySync.ReportedGapMs(behindGap.Value)
                    : null;
                manager.SetLocalStatus(status, key, reportedBehind);

                if (!string.Equals(party.Media.Key, key, StringComparison.Ordinal))
                {
                    ClearPartyRateNudge();
                    continue;
                }

                if (pb is null)
                {
                    if (!_partyPublishedInitial && party.IsHost && !loading)
                    {
                        _partyPublishedInitial = true;
                        manager.PublishPlayback(_player.IsPaused, posMs, _player.PlaybackSpeed);
                    }
                    continue;
                }
                _partyPublishedInitial = true;

                if (_partyBehind && party.CanControl)
                {
                    _partyBehind = false;
                    _partyBehindMs = null;
                }

                if (_partyBehind)
                {
                    ClearPartyRateNudge(pb);
                    _partyMismatchSinceTicks = 0;
                    long gap = PartySync.ExpectedPositionMs(pb, manager.NowMs(), durMs) - posMs;
                    if (PartySync.ShouldRejoin(gap, playing: _player.IsPlaying && !loading))
                    {
                        _partyBehind = false;
                        _partyBehindMs = null;
                    }
                    else
                    {
                        long clampedGap = Math.Max(0L, gap);
                        if (!_partyBehindMs.HasValue || Math.Abs(clampedGap - _partyBehindMs.Value) >= 1000)
                        {
                            _partyBehindMs = clampedGap;
                            UiThreadDispatcher.Post(RefreshWatchPartyUi);
                        }
                        wasBehind = true;
                        continue;
                    }
                }

                if (wasBehind)
                {
                    wasBehind = false;
                    _lastAppliedPartySeq = -1;
                    if (!party.CanControl)
                    {
                        UiThreadDispatcher.Post(() => _playerOverlay.ShowPartyBanner("Reprodução sincronizada com o grupo"));
                    }
                }

                long expected = PartySync.ExpectedPositionMs(pb, manager.NowMs(), durMs);
                bool seqChanged = pb.Seq != _lastAppliedPartySeq || !string.Equals(pb.MemberId, _lastAppliedPartyMemberId, StringComparison.Ordinal);
                if (seqChanged)
                {
                    bool forced = _lastAppliedPartySeq < 0;
                    _lastAppliedPartySeq = pb.Seq;
                    _lastAppliedPartyMemberId = pb.MemberId;

                    ApplyRemotePauseState(pb.Paused, forced);
                    bool own = string.Equals(pb.MemberId, party.MemberId, StringComparison.Ordinal) && !forced;
                    long seqTolerance = pb.Paused || forced ? PartyPausedToleranceMs : PartySeekThresholdMs;
                    if ((!own || pb.Paused) && Math.Abs(posMs - expected) > seqTolerance)
                    {
                        long target = pb.Paused ? expected : expected + _partySeekLeadMs;
                        ApplyRemoteSeek(durMs > 0 ? Math.Min(target, durMs) : target, !pb.Paused);
                        _partyMeasureSeekLead = !pb.Paused;
                    }
                    _lastPartySeekTicks = Stopwatch.GetTimestamp();
                    if (!_partyRateNudge.HasValue && Math.Abs(_player.PlaybackSpeed - pb.Rate) > 0.01f)
                    {
                        ApplyRemoteSpeed(pb.Rate);
                    }
                    _partyMismatchSinceTicks = 0;
                    continue;
                }

                if (loading)
                {
                    _partyMismatchSinceTicks = 0;
                    continue;
                }

                bool playing = _player.IsPlaying;
                if (playing == pb.Paused)
                {
                    if (_partyMismatchSinceTicks == 0) _partyMismatchSinceTicks = Stopwatch.GetTimestamp();
                    if (ElapsedMs(_partyMismatchSinceTicks) > 1200)
                    {
                        _partyMismatchSinceTicks = 0;
                        if (party.CanControl)
                        {
                            manager.PublishPlayback(!playing, posMs, pb.Rate);
                        }
                        else if (playing)
                        {
                            ApplyRemotePauseState(pb.Paused, force: true);
                        }
                        else
                        {
                            _partyBehind = true;
                        }
                    }
                    continue;
                }
                _partyMismatchSinceTicks = 0;

                bool settled = _lastPartySeekTicks == 0 || ElapsedMs(_lastPartySeekTicks) > PartySeekSettleMs;
                bool due = _lastPartyCorrectionTicks == 0 || ElapsedMs(_lastPartyCorrectionTicks) >= PartyCorrectionIntervalMs;
                if (!settled || !due) continue;
                _lastPartyCorrectionTicks = Stopwatch.GetTimestamp();

                long drift = posMs - expected;
                if (_partyMeasureSeekLead && !pb.Paused)
                {
                    _partyMeasureSeekLead = false;
                    if (Math.Abs(drift) < 3000)
                    {
                        _partySeekLeadMs = Math.Clamp(_partySeekLeadMs - drift, 0L, 2_500L);
                    }
                }

                var correction = PartySync.GetCorrection(
                    posMs,
                    expected,
                    pb,
                    nudging: false,
                    allowNudge: false,
                    seekThresholdMs: PartySeekThresholdMs,
                    pausedToleranceMs: PartyPausedToleranceMs);
                switch (correction)
                {
                    case PartyCorrection.Seek seek:
                        ClearPartyRateNudge(pb);
                        long target = pb.Paused ? seek.PositionMs : seek.PositionMs + _partySeekLeadMs;
                        ApplyRemoteSeek(durMs > 0 ? Math.Min(target, durMs) : target, !pb.Paused);
                        _lastPartySeekTicks = Stopwatch.GetTimestamp();
                        _partyMeasureSeekLead = !pb.Paused;
                        break;

                    case PartyCorrection.Nudge nudge:
                        if (!_partyRateNudge.HasValue || Math.Abs(_partyRateNudge.Value - nudge.Rate) > 0.005f)
                        {
                            _partyRateNudge = nudge.Rate;
                            ApplyRemoteSpeed(nudge.Rate);
                        }
                        break;

                    case PartyCorrection.InSync:
                        ClearPartyRateNudge(pb);
                        break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            NuvioDiagnosticsLog.Write("PARTY_SYNC", $"Loop de sync encerrado: {ex.Message}");
        }
        finally
        {
            ClearPartyRateNudge();
        }
    }

    private void ApplyRemotePauseState(bool paused, bool force)
    {
        if (!force && _player.IsPaused == paused) return;
        UiThreadDispatcher.Post(() =>
        {
            _partyApplyingRemoteAction = true;
            try
            {
                if (paused) _player.Pause();
                else _player.Resume();
            }
            finally
            {
                _partyApplyingRemoteAction = false;
            }
        });
    }

    private void ApplyRemoteSeek(long positionMs, bool resumeAfterSeek)
    {
        UiThreadDispatcher.Post(() =>
        {
            _partyApplyingRemoteAction = true;
            try
            {
                _player.SeekToMs(Math.Max(0L, positionMs), resumeAfterSeek, isRemotePartySync: true);
            }
            finally
            {
                _partyApplyingRemoteAction = false;
            }
        });
    }

    private void ApplyRemoteSpeed(float rate)
    {
        UiThreadDispatcher.Post(() =>
        {
            _partyApplyingRemoteAction = true;
            try
            {
                _player.SetPlaybackSpeed(rate);
            }
            finally
            {
                _partyApplyingRemoteAction = false;
            }
        });
    }

    private void ClearPartyRateNudge(PartyPlayback? playback = null)
    {
        if (!_partyRateNudge.HasValue) return;
        _partyRateNudge = null;
        float baseRate = playback?.Rate ?? _partyManager?.CurrentPlayback?.Rate ?? 1f;
        ApplyRemoteSpeed(baseRate);
    }

    private void RefreshWatchPartyUi()
    {
        if (_partyManager is null) return;
        _watchPartyView.UpdateState(_partyManager.State, _partyManager.IsAvailable, _partyManager.CanUse);
        if (_watchPartyPanel.IsOpen)
        {
            var req = _activePlaybackRequest;
            bool isSupported = req is not null && !req.IsTrailer && !string.IsNullOrWhiteSpace(req.ContentId) && !string.IsNullOrWhiteSpace(req.ContentType);
            bool canShare = req is not null && PartyCodeHelper.IsShareableStreamUrl(req.Url);
            _watchPartyPanel.RefreshIfOpen(
                _partyManager.State,
                BuildCurrentPlayerPartyMedia(),
                isSupported,
                _partyManager.CanUse,
                canShare,
                _partyBehind ? _partyBehindMs : null);
        }
    }

    private PartyMedia? BuildCurrentPlayerPartyMedia()
    {
        var req = _activePlaybackRequest;
        if (req is null || req.IsTrailer || string.IsNullOrWhiteSpace(req.ContentId) || string.IsNullOrWhiteSpace(req.ContentType))
        {
            return null;
        }
        return new PartyMedia
        {
            Type = req.ContentType,
            MetaId = req.ContentId,
            MetaType = req.ContentType,
            VideoId = !string.IsNullOrWhiteSpace(req.VideoId)
                ? req.VideoId
                : (req.Season.HasValue && req.Episode.HasValue ? $"{req.ContentId}:{req.Season}:{req.Episode}" : req.ContentId),
            Season = req.Season,
            Episode = req.Episode,
            Title = req.Title,
            EpisodeTitle = _currentEpisode?.Title,
            Description = req.Overview?.Length > 600 ? req.Overview[..600] : req.Overview,
            Poster = req.PosterUrl ?? _currentMeta?.Poster,
            Background = req.BackdropUrl ?? _currentMeta?.Background,
            Logo = req.LogoUrl ?? _currentMeta?.Logo,
            Source = new PartySource
            {
                Name = req.StreamName,
                AddonId = req.StreamAddonName,
                VideoSize = req.FileSizeBytes
            }
        };
    }

    private PartyStream? BuildCurrentPlayerPartyStream(string mediaKey)
    {
        var req = _activePlaybackRequest;
        if (req is null || !PartyCodeHelper.IsShareableStreamUrl(req.Url)) return null;
        return new PartyStream
        {
            MediaKey = mediaKey,
            Url = req.Url,
            Headers = req.Headers is not null ? new Dictionary<string, string>(req.Headers) : new Dictionary<string, string>(),
            Name = req.StreamName,
            Description = req.StreamDescription,
            AddonName = req.StreamAddonName ?? string.Empty,
            VideoSize = req.FileSizeBytes
        };
    }

    private PartyIdentity BuildCurrentPartyIdentity()
    {
        var st = _store.Current;
        var profile = st.Profiles.FirstOrDefault(p => p.Id == st.ActiveProfileId) ?? st.Profiles.FirstOrDefault();
        return new PartyIdentity(
            DeviceId: _partyDeviceId,
            DisplayName: !string.IsNullOrWhiteSpace(profile?.Name) ? profile!.Name : "Nuvio",
            AvatarUrl: profile?.AvatarUrl,
            AvatarColor: profile?.AvatarColorHex,
            ProfileIndex: profile?.Id);
    }

    private static string LoadOrCreatePartyDeviceId()
    {
        try
        {
            var path = System.IO.Path.Combine(global::Tizen.Applications.Application.Current.DirectoryInfo.Data, "party_device_id.txt");
            if (File.Exists(path))
            {
                var existing = File.ReadAllText(path).Trim();
                if (!string.IsNullOrWhiteSpace(existing)) return existing;
            }
            var created = $"tizen-{Guid.NewGuid():N}";
            File.WriteAllText(path, created);
            return created;
        }
        catch
        {
            return $"tizen-{Guid.NewGuid():N}";
        }
    }

    private static long ElapsedMs(long startTicks) =>
        (long)((Stopwatch.GetTimestamp() - startTicks) * 1000.0 / Stopwatch.Frequency);

    private static string FormatPartyTimestamp(long ms)
    {
        var ts = TimeSpan.FromMilliseconds(Math.Max(0L, ms));
        return ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"m\:ss");
    }
}

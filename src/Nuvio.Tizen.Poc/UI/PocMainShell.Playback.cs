using Nuvio.Tizen.Core.Addons;
using Nuvio.Tizen.Core.Auth;
using Nuvio.Tizen.Core.Debrid;
using Nuvio.Tizen.Core.Localization;
using Nuvio.Tizen.Core.Diagnostics;
using Nuvio.Tizen.Core.Metadata;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Core.Party;
using Nuvio.Tizen.Core.Proxy;
using Nuvio.Tizen.Core.Storage;
using Nuvio.Tizen.Poc.Player;
using Nuvio.Tizen.Poc.Theme;
using Nuvio.Tizen.Poc.UI.Player;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;
using Nuvio.Tizen.Core.Subtitles;
using Nuvio.Tizen.Core.Tracking;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Nuvio TV (tvOS 18 Liquid Glass) inspired DALi coordinator for Nuvio TV (v1.2.0) on Samsung Tizen 9 & 10:
/// - Startup flow: "Quem está assistindo?" profile picker when signed in, or Login-by-Choice onboarding when signed out
/// - Floating frosted-glass left sidebar drawer + floating top-left navigation pill over full-bleed Hero
/// - Hardware-accelerated 4K playback + Chapters + Next Episode Preloading + Post-Play Movie Recommendations
/// </summary>
public sealed partial class PocMainShell
{

    private void LaunchEmulatorPreviewForSelection(
        MetaDetail meta,
        EpisodeItem? ep,
        AddonStreamItem? chosenStream = null,
        TrailerVideoItem? trailer = null)
    {
        _currentMeta = meta;
        _currentEpisode = ep;
        _nextEpisode = ep is not null ? FindNextEpisode(meta, ep) : null;

        bool isTrailer = trailer is not null;
        bool isSeries = ep is not null;

        var streams = isTrailer
            ? new List<AddonStreamItem>()
            : (_currentStreams.Count > 0
                ? _currentStreams.ToList()
                : BuildEmulatorPreviewStreams(meta, ep));
        if (chosenStream is not null && !streams.Contains(chosenStream))
        {
            streams.Insert(0, chosenStream);
        }
        _currentStreams = streams;

        var activeStream = chosenStream ?? streams.FirstOrDefault();
        var state = _store.Current;
        var settings = state.Settings;
        var contentId = !string.IsNullOrWhiteSpace(meta.ImdbId) ? meta.ImdbId! : meta.Id;

        string displayTitle = isTrailer
            ? (!string.IsNullOrWhiteSpace(trailer!.Name) ? trailer.Name : meta.Name)
            : meta.Name;
        string? epSubtitle = isTrailer
            ? "Trailer"
            : (isSeries
                ? $"T{ep!.Season}, E{ep.Episode} · {(string.IsNullOrWhiteSpace(ep.Title) ? $"Episódio {ep.Episode}" : ep.Title)}"
                : (!string.IsNullOrWhiteSpace(meta.ReleaseInfo) ? $"Filme · {meta.ReleaseInfo}" : "Filme"));

        var backdropUrl = !string.IsNullOrWhiteSpace(meta.Background)
            ? meta.Background
            : (ep is not null && !string.IsNullOrWhiteSpace(ep.Thumbnail)
                ? ep.Thumbnail
                : (trailer is not null && !string.IsNullOrWhiteSpace(trailer.ThumbnailUrl) ? trailer.ThumbnailUrl : meta.Poster));

        var req = new StreamPlaybackRequest
        {
            Title = displayTitle,
            EpisodeSubtitle = epSubtitle,
            Overview = isTrailer ? meta.Description : (ep?.Overview ?? meta.Description),
            ReleaseYear = meta.ReleaseInfo,
            Certification = meta.Certification,
            Genres = meta.Genres,
            Cast = meta.Cast,
            CastMembers = meta.CastMembers,
            BackdropUrl = backdropUrl,
            LogoUrl = meta.Logo,
            PosterUrl = meta.Poster,
            ContentId = contentId,
            ContentType = meta.Type,
            Season = ep?.Season,
            Episode = ep?.Episode,
            IsTrailer = isTrailer,
            Url = activeStream?.Url ?? "https://preview.local/emulator",
            StreamAddonName = isTrailer ? "YouTube InnerTube" : (activeStream?.AddonName ?? "Preview Emulador"),
            StreamName = isTrailer ? "HLS HD" : (activeStream?.Name ?? "4K UHD · HDR10"),
            StreamDescription = activeStream?.DisplayTitle,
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

        var audioTracks = new List<PlayerTrackOption>
        {
            new() { Index = 0, Language = "eng", Label = "Original: Inglês", DisplayName = "Original: Inglês", ChannelBadge = "5.1", IsOriginal = true },
            new() { Index = 1, Language = "eng", Label = "Inglês", DisplayName = "Inglês", ChannelBadge = "5.1", IsAudioDescription = true },
            new() { Index = 2, Language = "pt-br", Label = "Português (Brasil)", DisplayName = "Português (Brasil)", ChannelBadge = "5.1" },
            new() { Index = 3, Language = "pt-br", Label = "Português (Brasil)", DisplayName = "Português (Brasil)", ChannelBadge = "2.0", IsAudioDescription = true },
            new() { Index = 4, Language = "jpn", Label = "Japonês", DisplayName = "Japonês", ChannelBadge = "2.0" },
            new() { Index = 5, Language = "deu", Label = "Alemão", DisplayName = "Alemão", ChannelBadge = "5.1" }
        };

        var embeddedSubs = new List<PlayerTrackOption>
        {
            new() { Index = 0, Language = "pt-br", Label = "Português (Brasil) [Forced]", DisplayName = "Português (Brasil)", IsForced = true },
            new() { Index = 1, Language = "pt-br", Label = "Português (Brasil)", DisplayName = "Português (Brasil)" },
            new() { Index = 2, Language = "eng", Label = "Inglês [CC]", DisplayName = "Inglês" },
            new() { Index = 3, Language = "spa", Label = "Espanhol", DisplayName = "Espanhol" },
            new() { Index = 4, Language = "jpn", Label = "Japonês", DisplayName = "Japonês" }
        };

        var externalSubs = _cachedSubtitles.Count > 0
            ? _cachedSubtitles.ToList()
            : new List<ExternalSubtitleItem>
            {
                new() { Id = "ext-pt-forced", Lang = "pt-BR", Label = "Português (Brasil) Forced", Url = "https://opensubtitles.local/pt-forced.srt" },
                new() { Id = "ext-pt", Lang = "pt-BR", Label = "Português (Brasil)", Url = "https://opensubtitles.local/pt.srt" },
                new() { Id = "ext-en", Lang = "en", Label = "Inglês SDH", Url = "https://opensubtitles.local/en-sdh.srt" }
            };

        long durationMs = EstimatePreviewDurationMs(meta, ep, isTrailer);
        var progKey = WatchProgressEntry.BuildProgressKey(contentId, ep?.Season, ep?.Episode);
        var existingProg = state.WatchProgress.FirstOrDefault(w =>
            string.Equals(w.ProgressKey, progKey, StringComparison.OrdinalIgnoreCase));
        long initialPosMs = existingProg is { IsCompleted: false, PositionMs: > 5_000 }
            ? Math.Min(existingProg.PositionMs, Math.Max(0, durationMs - 30_000))
            : (isTrailer ? 7_000L : 18_000L);

        var epWatched = state.WatchedItems
            .Where(w => w.Season is > 0 && w.Episode is > 0 &&
                (w.ContentId.Equals(contentId, StringComparison.OrdinalIgnoreCase) || w.ContentId.Equals(meta.Id, StringComparison.OrdinalIgnoreCase)))
            .Select(w => $"{meta.Id}:{w.Season}:{w.Episode}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var continueWatching = state.WatchProgress.Count > 0
            ? (IReadOnlyList<WatchProgressEntry>)state.WatchProgress
            : new List<WatchProgressEntry>
            {
                new()
                {
                    ProgressKey = progKey,
                    ContentId = contentId,
                    ContentType = meta.Type,
                    Name = meta.Name,
                    Poster = meta.Poster,
                    Backdrop = backdropUrl,
                    Logo = meta.Logo,
                    Season = ep?.Season,
                    Episode = ep?.Episode,
                    EpisodeTitle = ep?.Title,
                    PositionMs = initialPosMs,
                    DurationMs = durationMs,
                    LastWatchedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                }
            };

        if (_streamPopup.IsOpen) _streamPopup.Close(notifyCaller: false);
        DismissSplashIfVisible();
        _activePlaybackRequest = req;
        _dashboardContainer.Hide();
        _player.EnterEmulatorPreview(req, audioTracks, selectedAudioIdx: 2, embeddedSubs, externalSubs, initialPositionMs: initialPosMs, durationMs: durationMs);
        _playerOverlay.EnterEmulatorPreviewUi(req, streams, meta, ep, _nextEpisode, epWatched, settings, continueWatching, state.WatchedItems);
    }

    private static List<AddonStreamItem> BuildEmulatorPreviewStreams(MetaDetail meta, EpisodeItem? ep)
    {
        var cleanTitle = meta.Name.Replace(' ', '.');
        var tag = ep is not null ? $".S{ep.Season:00}E{ep.Episode:00}" : (string.IsNullOrWhiteSpace(meta.ReleaseInfo) ? string.Empty : $".{meta.ReleaseInfo}");
        return new List<AddonStreamItem>
        {
            new() { AddonName = "Torrentio · RD+", Name = "4K UHD · HDR10", Title = $"{cleanTitle}{tag}.2160p.DDP5.1.Atmos · 18,4 GB", Url = "https://preview.local/4k-1" },
            new() { AddonName = "Comet · TorBox", Name = "4K UHD · DV", Title = $"{cleanTitle}{tag}.2160p.HEVC.5.1 · 14,2 GB", Url = "https://preview.local/4k-2" },
            new() { AddonName = "MediaFusion · RD+", Name = "1080p · Dual", Title = $"{cleanTitle}{tag}.1080p.WEB-DL.Dual.5.1 · 4,8 GB", Url = "https://preview.local/1080-1" },
            new() { AddonName = "Brazuca · Direct", Name = "1080p · Dublado", Title = $"{cleanTitle}{tag}.1080p.PT-BR · 3,1 GB", Url = "https://preview.local/1080-2" }
        };
    }

    private static long EstimatePreviewDurationMs(MetaDetail meta, EpisodeItem? ep, bool isTrailer)
    {
        if (isTrailer) return 138_000L;
        if (ep?.RuntimeMinutes is > 0) return ep.RuntimeMinutes.Value * 60_000L;
        if (!string.IsNullOrWhiteSpace(meta.Runtime))
        {
            var digits = new string(meta.Runtime.TakeWhile(c => char.IsDigit(c) || c == ' ').Where(char.IsDigit).ToArray());
            if (int.TryParse(digits, out int mins) && mins > 0) return mins * 60_000L;
        }
        return meta.Type.Equals("movie", StringComparison.OrdinalIgnoreCase) ? 118 * 60_000L : 48 * 60_000L;
    }

    public void HandleMediaPlayPause(string mode = "toggle")
    {
        if (!_player.IsInPlaybackMode) return;

        long now = Environment.TickCount64;
        if (now - _lastMediaToggleTicks < 350)
        {
            return;
        }
        _lastMediaToggleTicks = now;

        // Se estiver no modo contínuo 1x..5x, Play/PlayPause confirma e retoma; Pause confirma pausado
        if (_playerOverlay.IsShuttleScrubbing)
        {
            _playerOverlay.CommitScrub(resumePlayback: mode != "pause");
            return;
        }
        if (_playerOverlay.IsScrubbing)
        {
            _playerOverlay.CommitScrub(resumePlayback: false);
        }

        bool wasPlaying = _player.IsPlaying;
        bool wasPaused = _player.IsPaused;

        if (mode == "play" && wasPlaying)
        {
            _playerOverlay.TouchInteraction();
            return;
        }
        if (mode == "pause" && wasPaused)
        {
            _playerOverlay.TouchInteraction();
            return;
        }

        if (mode == "play") _player.Resume();
        else if (mode == "pause") _player.Pause();
        else _player.TogglePlayPause();

        _playerOverlay.TouchInteraction();
    }

    public void HandlePlaybackQuickSeek(int baseDeltaMs)
    {
        if (!_player.IsInPlaybackMode || baseDeltaMs == 0) return;
        int dir = baseDeltaMs > 0 ? 1 : -1;
        int tapStepMs = Math.Abs(baseDeltaMs) >= 15_000 ? Math.Abs(baseDeltaMs) : 10_000;
        _playerOverlay.HandleSeekKeyDown(dir, tapStepMs);
    }

    public void HandlePlaybackSeekKeyUp()
    {
        if (!_player.IsInPlaybackMode) return;
        _playerOverlay.HandleSeekKeyUp();
    }

    public void StartStream(StreamPlaybackRequest request)
    {
        DismissSplashIfVisible();
        var s = _store.Current.Settings;
        long effectiveResumeMs = request.ResumePositionMs;
        if (!request.IsTrailer &&
            effectiveResumeMs <= 0 &&
            !string.IsNullOrWhiteSpace(request.ContentId) &&
            !string.IsNullOrWhiteSpace(request.ContentType))
        {
            var mediaKey = PartyCodeHelper.BuildMediaKey(request.ContentType, request.ContentId, request.Season, request.Episode);
            if (ResolvePartyResumePositionMs(mediaKey) is { } partyResumeMs && partyResumeMs > 0)
            {
                effectiveResumeMs = partyResumeMs;
            }
        }

        var enrichedReq = request with
        {
            ResumePositionMs = effectiveResumeMs,
            UseProxy = request.UseProxy || s.ForceLocalProxy,
            PreferredAudioLanguage = string.IsNullOrWhiteSpace(request.PreferredAudioLanguage) ? s.PreferredAudioLanguage : request.PreferredAudioLanguage,
            PreferredSubtitleLanguage = string.IsNullOrWhiteSpace(request.PreferredSubtitleLanguage) ? s.PreferredSubtitleLanguage : request.PreferredSubtitleLanguage,
            SubtitleFontSize = s.SubtitleFontSize,
            SubtitleColorHex = s.SubtitleColorHex,
            SubtitleBackgroundAlpha = s.SubtitleBackgroundAlpha,
            SubtitleBold = s.SubtitleBold,
            SubtitleOutlineEnabled = s.SubtitleOutlineEnabled,
            SubtitleOutlineColorHex = s.SubtitleOutlineColorHex,
            SubtitleTextOpacity = s.SubtitleTextOpacity,
            SubtitleBottomOffset = s.SubtitleBottomOffset,
            PlaybackSpeed = s.DefaultPlaybackSpeed,
            AspectModeIndex = s.PreferredAspectModeIndex
        };

        long playGen = Interlocked.Increment(ref _playbackGeneration);
        _markedCompletedProgressKey = null;
        _activePlaybackRequest = enrichedReq;
        SetStatusMessage($"Abrindo stream: {enrichedReq.Title}...");
        _ = _player.PlayAsync(enrichedReq);

        // Em paridade com ParentalGuideRepository do Android: busca descritores reais do IMDb sem bloquear o player
        var imdbForGuide = !string.IsNullOrWhiteSpace(_currentMeta?.ImdbId) ? _currentMeta!.ImdbId : enrichedReq.ContentId;
        if (!enrichedReq.IsTrailer && !string.IsNullOrWhiteSpace(imdbForGuide) && imdbForGuide!.StartsWith("tt", StringComparison.OrdinalIgnoreCase))
        {
            _ = Task.Run(async () =>
            {
                var info = await _parentalGuide.GetParentalGuideAsync(imdbForGuide).ConfigureAwait(false);
                if (info is null || Interlocked.Read(ref _playbackGeneration) != playGen) return;
                var descriptors = info.ToLocalizedDescriptors(3);
                if (descriptors.Count > 0)
                {
                    UiThreadDispatcher.Post(() =>
                    {
                        if (Interlocked.Read(ref _playbackGeneration) == playGen && _player.IsInPlaybackMode)
                        {
                            _playerOverlay.SetParentalGuideDescriptors(descriptors);
                        }
                    });
                }
            });
        }
    }

    public void HandleLanCommand(LanCommandRequest cmd)
    {
        switch (cmd.Command.ToLowerInvariant())
        {
            case "play_pause":
                HandleMediaPlayPause();
                break;
            case "seek_forward":
                _player.SeekByMs(30_000);
                _playerOverlay.HandleQuickSeekFeedback(30_000);
                break;
            case "seek_backward":
                _player.SeekByMs(-30_000);
                _playerOverlay.HandleQuickSeekFeedback(-30_000);
                break;
            case "cycle_audio":
                _playerOverlay.ShowHud();
                _player.CycleAudioTrack();
                break;
            case "cycle_subtitle":
                _playerOverlay.ShowHud();
                _player.CycleSubtitleTrack();
                break;
            case "cycle_aspect":
                _playerOverlay.ShowHud();
                _player.CycleDisplayMode();
                break;
            case "replay_splash":
                ReplaySplash();
                break;
            case "stop":
                _ = _player.StopAsync();
                break;
        }
    }

    private async Task OpenDirectMovieStreamsAsync(CatalogItem item, bool forceManualPicker = false, EpisodeItem? episode = null)
    {
        StopInlineHeroTrailer();
        bool directAutoPlay = !forceManualPicker && _store.Current.Settings.AutoPlayBestSource && !_isEmulator;
        if (directAutoPlay)
        {
            FadeToBlackForPlayback($"Carregando {item.Name}...");
        }

        MetaDetail meta;
        try
        {
            string lookupId = item.Id;
            if (TmdbMetadataClient.TryParseTmdbNumericId(item.Id, out int tmdbId) && _tmdb.IsConfigured)
            {
                lookupId = await _tmdb.ResolveImdbIdAsync(item.Type, tmdbId).ConfigureAwait(false) ?? item.Id;
            }

            meta = new MetaDetail
            {
                Id = lookupId,
                ImdbId = lookupId.StartsWith("tt", StringComparison.OrdinalIgnoreCase) ? lookupId : null,
                Type = item.Type,
                Name = item.Name,
                Poster = item.Poster,
                Background = item.Background,
                Logo = item.Logo,
                Description = item.Description,
                ReleaseInfo = item.ReleaseInfo,
                ImdbRating = item.ImdbRating,
                Genres = item.Genres,
                AddonBaseUrl = item.AddonBaseUrl
            };

            if (_store.Current.Settings.EnrichMetadataWithTmdbPtBr && _tmdb.IsConfigured)
            {
                meta = await _tmdb.EnrichMetaAsync(meta, "pt-BR").ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            if (directAutoPlay) HidePlayTransitionCurtain();
            UiThreadDispatcher.Post(() => SetStatusMessage($"Erro ao abrir fontes: {ex.Message}"));
            return;
        }

        _currentMeta = meta;
        if (_activeScreen is ActiveScreen.Home or ActiveScreen.Series or ActiveScreen.Movies
            or ActiveScreen.Discover or ActiveScreen.Collections or ActiveScreen.Search
            or ActiveScreen.Library or ActiveScreen.SeeAll)
        {
            _originBeforeDetail = _activeScreen;
        }
        await OpenStreamPickerAsync(meta, episode, forceManualPicker).ConfigureAwait(false);
    }

    private void FadeToBlackForPlayback(string message)
    {
        _ = message;
        UiThreadDispatcher.Post(() =>
        {
            try
            {
                bool alreadyVisible = _playTransitionCurtain.Visibility && _playTransitionCurtain.Opacity > 0.9f;
                if (alreadyVisible)
                {
                    _playTransitionCurtain.RaiseToTop();
                    if (_playTransitionSpinnerAnim is null)
                    {
                        _playTransitionSpinnerAnim = PlayerLoadingOverlay.StartSpinnerRotation(_playTransitionSpinner);
                    }
                    return;
                }

                _playTransitionCurtain.Opacity = 0f;
                _playTransitionCurtain.Show();
                _playTransitionCurtain.RaiseToTop();

                var oldSpin = _playTransitionSpinnerAnim;
                _playTransitionSpinnerAnim = null;
                try { oldSpin?.Stop(); oldSpin?.Dispose(); } catch { }
                _playTransitionSpinnerAnim = PlayerLoadingOverlay.StartSpinnerRotation(_playTransitionSpinner);

                var oldFade = _playTransitionAnim;
                _playTransitionAnim = null;
                try { oldFade?.Stop(); oldFade?.Dispose(); } catch { }

                _playTransitionFadingIn = true;
                var anim = new Animation(280)
                {
                    DefaultAlphaFunction = UiAnimationHelper.SmoothDecelCurve()
                };
                anim.AnimateTo(_playTransitionCurtain, "Opacity", 1.0f);
                anim.Finished += (_, _) =>
                {
                    if (ReferenceEquals(_playTransitionAnim, anim))
                    {
                        _playTransitionAnim = null;
                        _playTransitionFadingIn = false;
                    }
                    try { anim.Dispose(); } catch { }
                };
                _playTransitionAnim = anim;
                anim.Play();
            }
            catch
            {
                _playTransitionFadingIn = false;
                _playTransitionCurtain.Opacity = 1.0f;
                _playTransitionCurtain.Show();
            }
        });
    }

    private void HidePlayTransitionCurtain() =>
        UiThreadDispatcher.Post(HidePlayTransitionCurtainImmediate);

    private void HidePlayTransitionCurtainImmediate()
    {
        _playTransitionFadingIn = false;
        var oldFade = _playTransitionAnim;
        _playTransitionAnim = null;
        try { oldFade?.Stop(); oldFade?.Dispose(); } catch { }

        var oldSpin = _playTransitionSpinnerAnim;
        _playTransitionSpinnerAnim = null;
        try { oldSpin?.Stop(); oldSpin?.Dispose(); } catch { }

        _playTransitionCurtain.Opacity = 0f;
        _playTransitionCurtain.Hide();
    }

    private static string ExtractQualityHint(AddonStreamItem stream)
    {
        var raw = $"{stream.Name} {stream.DisplayTitle}".ToUpperInvariant();
        if (raw.Contains("2160") || raw.Contains("4K") || raw.Contains("UHD")) return "4K";
        if (raw.Contains("1080")) return "1080p";
        if (raw.Contains("720")) return "720p";
        return string.Empty;
    }

    private RememberedStreamSource? LookupRememberedSeriesSource(string? contentId, string? videoId = null)
    {
        var map = _store.Current.RememberedSeriesSources;
        if (map.Count == 0) return null;

        var norm = WatchProgressEntry.NormalizeContentKey(contentId);
        if (!string.IsNullOrEmpty(norm) && map.TryGetValue(norm, out var hit))
        {
            return hit;
        }
        var normVideo = WatchProgressEntry.NormalizeContentKey(videoId);
        if (!string.IsNullOrEmpty(normVideo) && map.TryGetValue(normVideo, out var hitVideo))
        {
            return hitVideo;
        }
        if (_currentMeta is not null)
        {
            var metaImdb = WatchProgressEntry.NormalizeContentKey(_currentMeta.ImdbId);
            if (!string.IsNullOrEmpty(metaImdb) && map.TryGetValue(metaImdb, out var hitImdb))
            {
                return hitImdb;
            }
            var metaId = WatchProgressEntry.NormalizeContentKey(_currentMeta.Id);
            if (!string.IsNullOrEmpty(metaId) && map.TryGetValue(metaId, out var hitId))
            {
                return hitId;
            }
        }
        if (_currentEpisode is not null)
        {
            var epNorm = WatchProgressEntry.NormalizeContentKey(_currentEpisode.Id);
            if (!string.IsNullOrEmpty(epNorm) && map.TryGetValue(epNorm, out var hitEp))
            {
                return hitEp;
            }
        }
        return null;
    }

    private void SaveRememberedSeriesSource(
        string? contentId,
        AddonStreamItem stream,
        string? videoId = null,
        bool isUserExplicitSelection = true,
        bool isFailoverAttempt = false)
    {
        var chosenAddon = stream.AddonName?.Trim() ?? string.Empty;
        var chosenQuality = ExtractQualityHint(stream);
        var chosenBinge = stream.BingeGroup?.Trim() ?? string.Empty;

        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normPrimary = WatchProgressEntry.NormalizeContentKey(contentId);
        var normVideo = WatchProgressEntry.NormalizeContentKey(videoId);
        if (!string.IsNullOrEmpty(normPrimary)) keys.Add(normPrimary);
        if (!string.IsNullOrEmpty(normVideo)) keys.Add(normVideo);
        if (_currentMeta is not null)
        {
            var normImdb = WatchProgressEntry.NormalizeContentKey(_currentMeta.ImdbId);
            var normMeta = WatchProgressEntry.NormalizeContentKey(_currentMeta.Id);
            if (!string.IsNullOrEmpty(normImdb)) keys.Add(normImdb);
            if (!string.IsNullOrEmpty(normMeta)) keys.Add(normMeta);
        }
        if (_currentEpisode is not null)
        {
            var normEp = WatchProgressEntry.NormalizeContentKey(_currentEpisode.Id);
            if (!string.IsNullOrEmpty(normEp)) keys.Add(normEp);
        }

        // Proteção contra sobrescrita: failover automático ou auto-play genérico NUNCA apaga uma escolha
        // manual/forte anterior da série (ex.: grupo "WF" ou bingeGroup salvo). Somente uma escolha manual
        // do usuário (ou quando ainda não havia fonte salva) substitui o registro em disco.
        var existing = LookupRememberedSeriesSource(contentId, videoId);
        bool existingHasStrongIdentity = existing is not null &&
            (!string.IsNullOrWhiteSpace(existing.BingeGroup) ||
             !string.IsNullOrWhiteSpace(existing.ReleaseGroup) ||
             !string.IsNullOrWhiteSpace(existing.Filename));

        if (!isUserExplicitSelection && existingHasStrongIdentity)
        {
            if (isFailoverAttempt)
            {
                NuvioDiagnosticsLog.Write("PLAYER",
                    $"Fonte lembrada preservada ({existing!.SeriesKey}, grupo={existing.ReleaseGroup}) — failover automático não sobrescreveu");
                return;
            }
            var parsedNow = Nuvio.Tizen.Core.Streams.StreamMetadataParser.Parse(stream);
            var matchTier = Nuvio.Tizen.Core.Streams.StreamRankingEngine.EvaluateRememberedMatch(stream, parsedNow, existing);
            if (matchTier < Nuvio.Tizen.Core.Streams.StreamRankingEngine.RememberedMatchTier.FilenamePattern)
            {
                NuvioDiagnosticsLog.Write("PLAYER",
                    $"Fonte lembrada preservada ({existing!.SeriesKey}, grupo={existing.ReleaseGroup}) — auto-play diferente não sobrescreveu");
                return;
            }
        }

        if (!string.IsNullOrEmpty(chosenBinge) && !string.IsNullOrEmpty(normPrimary))
        {
            _lastBingeContentId = normPrimary;
        }

        RememberedStreamSource? captured = keys.Count > 0
            ? Nuvio.Tizen.Core.Streams.StreamRankingEngine.CaptureRememberedSource(keys.First(), stream)
            : null;

        if (captured is null && string.IsNullOrEmpty(chosenAddon) && string.IsNullOrEmpty(chosenBinge))
        {
            return;
        }

        _store.Update(s =>
        {
            var nextSettings = s.Settings with
            {
                LastStreamAddonName = !string.IsNullOrEmpty(chosenAddon) ? chosenAddon : s.Settings.LastStreamAddonName,
                LastStreamQualityHint = !string.IsNullOrEmpty(chosenQuality) ? chosenQuality : s.Settings.LastStreamQualityHint,
                LastStreamBingeGroup = !string.IsNullOrEmpty(chosenBinge) ? chosenBinge : s.Settings.LastStreamBingeGroup
            };

            if (captured is null)
            {
                return s with { Settings = nextSettings };
            }

            var nextMap = new Dictionary<string, RememberedStreamSource>(s.RememberedSeriesSources, StringComparer.OrdinalIgnoreCase);
            foreach (var k in keys)
            {
                nextMap[k] = captured with { SeriesKey = k };
            }

            // Mantém cache LRU enxuto (até 200 séries/títulos persistidos em disco, ~50 KB no máximo)
            if (nextMap.Count > 200)
            {
                var trimmed = nextMap
                    .OrderByDescending(kv => kv.Value.UpdatedAtMs)
                    .Take(200)
                    .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
                nextMap = trimmed;
            }

            return s with { Settings = nextSettings, RememberedSeriesSources = nextMap };
        });

        if (captured is not null)
        {
            NuvioDiagnosticsLog.Write("PLAYER",
                $"Fonte lembrada salva ({string.Join(",", keys)}): addon={captured.AddonName}, grupo={captured.ReleaseGroup}, binge={captured.BingeGroup}, res={captured.Resolution}, manual={isUserExplicitSelection}");
        }
    }

    private List<AddonStreamItem> OrderStreamsWithRememberedPreference(
        IEnumerable<AddonStreamItem> streams,
        EpisodeItem? episode,
        bool hasDebrid,
        AppUserSettings settings,
        string? expectedTitle = null,
        string? contentId = null,
        string? videoId = null)
    {
        var remembered = LookupRememberedSeriesSource(contentId, videoId ?? episode?.Id);
        if (remembered is null &&
            !string.IsNullOrWhiteSpace(contentId) &&
            string.Equals(_lastBingeContentId, WatchProgressEntry.NormalizeContentKey(contentId), StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(settings.LastStreamBingeGroup))
        {
            remembered = new RememberedStreamSource
            {
                SeriesKey = WatchProgressEntry.NormalizeContentKey(contentId),
                BingeGroup = settings.LastStreamBingeGroup.Trim(),
                AddonName = settings.LastStreamAddonName?.Trim() ?? string.Empty,
                Resolution = settings.LastStreamQualityHint?.Trim() ?? string.Empty
            };
        }

        var failedSnapshot = _failedStreamKeys.IsEmpty
            ? null
            : new HashSet<string>(_failedStreamKeys.Keys, StringComparer.OrdinalIgnoreCase);
        var installedAddonOrder = _loadedManifests.Count > 0
            ? _loadedManifests.Select(m => m.Name).Where(n => !string.IsNullOrWhiteSpace(n)).ToList()
            : null;

        return Nuvio.Tizen.Core.Streams.StreamRankingEngine.RankStreams(
            streams,
            episode,
            hasDebrid,
            settings,
            remembered,
            expectedTitle,
            failedSnapshot,
            NuvioStreamPopupOverlay.BuildStreamFailureKey,
            installedAddonOrder);
    }

    /// <summary>
    /// Filtra candidatos de Auto-Play e Failover para nunca pular para outra série, episódio errado ou dublagem estrangeira (ex.: Hindi/Russo)
    /// quando existem fontes válidas no lote.
    /// </summary>
    private static List<AddonStreamItem> BuildSafeFailoverCandidates(
        List<AddonStreamItem> ordered,
        EpisodeItem? episode,
        string? expectedTitle,
        string? preferredAudioLang,
        string? appLanguage = null,
        RememberedStreamSource? remembered = null)
    {
        if (ordered.Count <= 1) return ordered;
        var consensus = Nuvio.Tizen.Core.Streams.StreamEpisodeMatcher.BuildBatchTitleConsensusTokens(ordered, expectedTitle);
        var clean = ordered.Where(s =>
        {
            bool matchesRememberedGroup = remembered is not null &&
                Nuvio.Tizen.Core.Streams.StreamRankingEngine.EvaluateRememberedMatch(
                    s,
                    Nuvio.Tizen.Core.Streams.StreamMetadataParser.Parse(s, false, expectedTitle, preferredAudioLang, appLanguage),
                    remembered) >= Nuvio.Tizen.Core.Streams.StreamRankingEngine.RememberedMatchTier.ReleaseGroup;
            if (!matchesRememberedGroup && Nuvio.Tizen.Core.Streams.StreamEpisodeMatcher.IsLikelyWrongSeriesOrMovie(s, consensus)) return false;
            if (episode is not null &&
                Nuvio.Tizen.Core.Streams.StreamEpisodeMatcher.EvaluateStream(s, episode.Season, episode.Episode).Kind == Nuvio.Tizen.Core.Streams.EpisodeMatchKind.Mismatch)
            {
                return false;
            }
            if (!matchesRememberedGroup && Nuvio.Tizen.Core.Streams.StreamEpisodeMatcher.EvaluateLanguageTier(s, preferredAudioLang, appLanguage, expectedTitle) >= 3) return false;
            return true;
        }).ToList();

        return clean.Count > 0 ? clean : ordered;
    }

    /// <summary>
    /// Paridade Nuvio Android (flattenInSearchOrder + groupStreamsByProvider): mantém a ordem exata dos addons instalados
    /// e a ordem original das fontes retornadas por cada addon (ex.: ordenação configurada no AIOStreams) na lista manual.
    /// </summary>
    private static List<AddonStreamItem> OrderStreamsForManualPickerParity(
        IReadOnlyList<AddonStreamItem> streams,
        IReadOnlyList<AddonManifest> manifests)
    {
        if (streams.Count <= 1) return streams.ToList();
        var addonRank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < manifests.Count; i++)
        {
            var name = manifests[i].Name?.Trim();
            if (!string.IsNullOrWhiteSpace(name) && !addonRank.ContainsKey(name))
            {
                addonRank[name] = i;
            }
        }

        return streams
            .Select((s, idx) => (Stream: s, Index: idx, AddonOrder: !string.IsNullOrWhiteSpace(s.AddonName) && addonRank.TryGetValue(s.AddonName.Trim(), out var r) ? r : int.MaxValue))
            .OrderBy(x => x.AddonOrder)
            .ThenBy(x => x.Index)
            .Select(x => x.Stream)
            .ToList();
    }

    private async Task OpenStreamPickerAsync(MetaDetail meta, EpisodeItem? episode, bool forceManualPicker = false, bool forceRefresh = false)
    {
        var prev = Interlocked.Exchange(ref _streamCts, new CancellationTokenSource());
        prev?.Cancel();
        prev?.Dispose();
        var ct = _streamCts!.Token;

        _currentMeta = meta;
        _currentEpisode = episode;
        _nextEpisode = FindNextEpisode(meta, episode);
        ResetNextEpisodePreloadState();
        _cachedSubtitles = new List<ExternalSubtitleItem>();
        _currentStreams = Array.Empty<AddonStreamItem>();
        _failoverCandidates = new List<AddonStreamItem>();
        _failoverIndex = 0;
        _failoverAttempts = 0;
        _isFailoverBatchActive = false;

        var streamBaseId = !string.IsNullOrWhiteSpace(meta.ImdbId) ? meta.ImdbId! : meta.Id;
        var videoId = episode is not null
            ? (!string.IsNullOrWhiteSpace(episode.Id) ? episode.Id : $"{streamBaseId}:{episode.Season}:{episode.Episode}")
            : streamBaseId;

        var title = episode is not null
            ? $"{meta.Name} — S{episode.Season:00}E{episode.Episode:00}"
            : meta.Name;
        _activeStreamTitle = title;

        if (_isEmulator)
        {
            UiThreadDispatcher.Post(() => LaunchEmulatorPreviewForSelection(meta, episode));
            return;
        }

        var settings = _store.Current.Settings;
        bool autoPlay = !forceManualPicker && settings.AutoPlayBestSource;
        NuvioDiagnosticsLog.Write("PLAYER", $"Abrindo fontes: {title} ({videoId}, autoPlay={autoPlay})");
        if (autoPlay)
        {
            FadeToBlackForPlayback($"Carregando {title}...");
        }
        else
        {
            UiThreadDispatcher.Post(() => _streamPopup.OpenLoading(title));
        }

        try
        {
            var manifests = await EnsureManifestsLoadedAsync(ct).ConfigureAwait(false);

            var debridKeys = _store.Current.DebridKeys;
            bool hasDebrid = !string.IsNullOrWhiteSpace(debridKeys.RealDebridApiKey) ||
                             !string.IsNullOrWhiteSpace(debridKeys.TorboxApiKey) ||
                             !string.IsNullOrWhiteSpace(debridKeys.PremiumizeApiKey);

            // Busca de legendas (incluindo fallback OpenSubtitles) 100% fora do caminho crítico de abertura do stream
            _ = Task.Run(async () =>
            {
                try
                {
                    var subtitleAddons = manifests.ToList();
                    if (!subtitleAddons.Any(m => m.SupportsSubtitles(meta.Type)))
                    {
                        var openSub = await SafeFetchManifestAsync(OpenSubtitlesBaseUrl, ct).ConfigureAwait(false);
                        if (openSub is not null) subtitleAddons.Add(openSub);
                    }
                    var subs = await _addons.FetchSubtitlesAsync(subtitleAddons, meta.Type, videoId, ct).ConfigureAwait(false);
                    if (!ct.IsCancellationRequested)
                    {
                        _cachedSubtitles = subs;
                        UiThreadDispatcher.Post(() => _streamPopup.SetSubtitlesSummary(_cachedSubtitles.Count));
                    }
                }
                catch { }
            }, ct);

            // StreamSearchSessionCache (10 min) + reaproveitamento de prefetch em voo (in-flight)
            var cacheKey = StreamSearchSessionCache.BuildKey(meta.Type, videoId, manifests, debridKeys);
            IReadOnlyList<AddonStreamItem>? readyStreams = null;
            if (forceRefresh)
            {
                _streamSessionCache.Remove(cacheKey);
                CancelDetailStreamPrefetch();
            }
            else if (_streamSessionCache.TryGet(cacheKey, out var cachedStreams))
            {
                readyStreams = cachedStreams;
            }
            else
            {
                var inFlight = TryGetInFlightPrefetchTask(cacheKey);
                if (inFlight is not null)
                {
                    NuvioDiagnosticsLog.Write("PLAYER", $"Prefetch in-flight reaproveitado ({videoId})");
                    try
                    {
                        var fetched = await inFlight.WaitAsync(ct).ConfigureAwait(false);
                        if (fetched is { Count: > 0 })
                        {
                            _streamSessionCache.Set(cacheKey, fetched);
                            readyStreams = fetched;
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        // Fallback abaixo dispara busca normal
                    }
                }
                else
                {
                    CancelDetailStreamPrefetch(keepCacheKey: cacheKey);
                }
            }

            if (readyStreams is { Count: > 0 })
            {
                var cachedRemembered = LookupRememberedSeriesSource(streamBaseId, videoId);
                var cachedOrdered = OrderStreamsWithRememberedPreference(readyStreams, episode, hasDebrid, settings, meta.Name, streamBaseId, videoId);
                var cachedDisplayOrder = OrderStreamsForManualPickerParity(readyStreams, manifests);
                var cachedSafe = BuildSafeFailoverCandidates(cachedOrdered, episode, meta.Name, settings.PreferredAudioLanguage, settings.AppLanguage, cachedRemembered);
                _currentStreams = cachedDisplayOrder;
                _failoverCandidates = cachedSafe;
                _failoverIndex = 0;
                _failoverAttempts = 0;
                _isFailoverBatchActive = cachedSafe.Count > 1;
                if (autoPlay && cachedSafe.Count > 0)
                {
                    await ResolveAndPlayStreamAsync(cachedSafe[0], isUserExplicitSelection: false).ConfigureAwait(false);
                    return;
                }
                var failedSnapshot = new HashSet<string>(_failedStreamKeys.Keys, StringComparer.OrdinalIgnoreCase);
                var rememberedHint = LookupRememberedSeriesSource(streamBaseId, videoId);
                UiThreadDispatcher.Post(() =>
                {
                    if (!_streamPopup.IsOpen) _streamPopup.OpenLoading(title);
                    _streamPopup.SetRankingContext(settings.PreferredAudioLanguage, settings.AppLanguage, meta.Name);
                    _streamPopup.SetFailedStreamKeys(failedSnapshot);
                    _streamPopup.SetRememberedSource(rememberedHint);
                    _streamPopup.BindStreams(cachedDisplayOrder, episode?.Season, episode?.Episode);
                });
                return;
            }

            if (autoPlay)
            {
                // Paridade Nuvio Android: aguarda o grupo/fonte lembrado da série (ex.: WF / bingeGroup)
                // ou uma fonte limpa no idioma preferido antes de disparar o auto-play, dando tempo para addons mais lentos responderem!
                var progressiveBag = new System.Collections.Concurrent.ConcurrentBag<AddonStreamItem>();
                var firstPlayableTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var rememberedForSeries = LookupRememberedSeriesSource(streamBaseId, videoId);
                var preferredBinge = rememberedForSeries?.BingeGroup ?? string.Empty;
                var preferredGroup = rememberedForSeries?.ReleaseGroup ?? string.Empty;
                var prefCode = Nuvio.Tizen.Core.Streams.StreamEpisodeMatcher.NormalizePreferredLangPrefix(settings.PreferredAudioLanguage, settings.AppLanguage);
                bool wantsSpecificLang = prefCode is not ("orig" or "en");
                var rememberedHitTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var preferredLangHitTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

                var fullFetchTask = _addons.FetchStreamsProgressiveAsync(
                    manifests, meta.Type, videoId, debridKeys,
                    chunk =>
                    {
                        foreach (var s in chunk) progressiveBag.Add(s);
                        foreach (var s in chunk)
                        {
                            if (!(s.IsDirectHttp || (s.HasTorrentReference && hasDebrid))) continue;
                            var langTier = Nuvio.Tizen.Core.Streams.StreamEpisodeMatcher.EvaluateLanguageTier(s, settings.PreferredAudioLanguage, settings.AppLanguage, meta.Name);
                            if (langTier < 3)
                            {
                                firstPlayableTcs.TrySetResult(true);
                            }
                            var badges = Nuvio.Tizen.Core.Streams.StreamEpisodeMatcher.EvaluateDisplayBadges(s, false, settings.PreferredAudioLanguage, settings.AppLanguage, meta.Name);
                            if (!badges.IsExplicitlyUncached && langTier == 0)
                            {
                                preferredLangHitTcs.TrySetResult(true);
                            }
                            if (rememberedForSeries is not null && !badges.IsExplicitlyUncached &&
                                Nuvio.Tizen.Core.Streams.StreamRankingEngine.EvaluateRememberedMatch(
                                    s,
                                    Nuvio.Tizen.Core.Streams.StreamMetadataParser.Parse(s, false, meta.Name, settings.PreferredAudioLanguage, settings.AppLanguage),
                                    rememberedForSeries) >= Nuvio.Tizen.Core.Streams.StreamRankingEngine.RememberedMatchTier.ReleaseGroup)
                            {
                                rememberedHitTcs.TrySetResult(true);
                            }
                        }
                    }, ct);

                var winner = await Task.WhenAny(firstPlayableTcs.Task, fullFetchTask).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();

                if (winner == firstPlayableTcs.Task && !fullFetchTask.IsCompleted)
                {
                    bool hasRemembered = !string.IsNullOrEmpty(preferredBinge) || !string.IsNullOrEmpty(preferredGroup);
                    if (hasRemembered && !rememberedHitTcs.Task.IsCompleted)
                    {
                        await Task.WhenAny(rememberedHitTcs.Task, fullFetchTask, Task.Delay(1800, ct)).ConfigureAwait(false);
                    }
                    else if (wantsSpecificLang && !preferredLangHitTcs.Task.IsCompleted)
                    {
                        await Task.WhenAny(preferredLangHitTcs.Task, fullFetchTask, Task.Delay(2200, ct)).ConfigureAwait(false);
                    }
                    else
                    {
                        await Task.WhenAny(fullFetchTask, Task.Delay(450, ct)).ConfigureAwait(false);
                    }
                    ct.ThrowIfCancellationRequested();
                }

                var initialList = fullFetchTask.IsCompletedSuccessfully ? fullFetchTask.Result : progressiveBag.ToList();
                var orderedNow = OrderStreamsWithRememberedPreference(initialList, episode, hasDebrid, settings, meta.Name, streamBaseId, videoId);
                if (orderedNow.Count == 0 && !fullFetchTask.IsCompleted)
                {
                    var allStreams = await fullFetchTask.ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    orderedNow = OrderStreamsWithRememberedPreference(allStreams, episode, hasDebrid, settings, meta.Name, streamBaseId, videoId);
                }
                var safeNow = BuildSafeFailoverCandidates(orderedNow, episode, meta.Name, settings.PreferredAudioLanguage, settings.AppLanguage, rememberedForSeries);
                if (rememberedForSeries is not null && safeNow.Count > 0)
                {
                    var topParsed = Nuvio.Tizen.Core.Streams.StreamMetadataParser.Parse(safeNow[0], false, meta.Name, settings.PreferredAudioLanguage, settings.AppLanguage);
                    var topTier = Nuvio.Tizen.Core.Streams.StreamRankingEngine.EvaluateRememberedMatch(safeNow[0], topParsed, rememberedForSeries);
                    NuvioDiagnosticsLog.Write("PLAYER", $"Auto-play fonte lembrada ({rememberedForSeries.SeriesKey}, grupo={rememberedForSeries.ReleaseGroup}): match={topTier}, escolhidaGrupo={topParsed.ReleaseGroup ?? "-"}");
                }

                _currentStreams = orderedNow;
                _failoverCandidates = safeNow;
                _failoverIndex = 0;
                _failoverAttempts = 0;
                _isFailoverBatchActive = safeNow.Count > 1;

                // Continua coletando os addons restantes em background para o cache de sessão e menu de fontes do player
                _ = fullFetchTask.ContinueWith(t =>
                {
                    if (!t.IsCompletedSuccessfully || ct.IsCancellationRequested) return;
                    if (t.Result.Count > 0) _streamSessionCache.Set(cacheKey, t.Result);
                    var curSettings = _store.Current.Settings;
                    var fullOrdered = OrderStreamsWithRememberedPreference(t.Result, episode, hasDebrid, curSettings, meta.Name, streamBaseId, videoId);
                    if (fullOrdered.Count > _currentStreams.Count)
                    {
                        _currentStreams = fullOrdered;
                        _failoverCandidates = BuildSafeFailoverCandidates(fullOrdered, episode, meta.Name, curSettings.PreferredAudioLanguage, curSettings.AppLanguage, rememberedForSeries);
                        UiThreadDispatcher.Post(() => _playerOverlay.UpdateStreamsInPlace(fullOrdered));
                    }
                }, TaskScheduler.Default);

                if (safeNow.Count > 0)
                {
                    await ResolveAndPlayStreamAsync(safeNow[0], isUserExplicitSelection: false).ConfigureAwait(false);
                    return;
                }

                HidePlayTransitionCurtain();
                UiThreadDispatcher.Post(() =>
                {
                    _streamPopup.OpenLoading(title);
                    _streamPopup.SetRankingContext(settings.PreferredAudioLanguage, settings.AppLanguage, meta.Name);
                    _streamPopup.BindStreams(orderedNow, episode?.Season, episode?.Episode);
                });
                return;
            }

            // Modo manual com retorno progressivo por addon: mostra as fontes + status online/offline conforme cada addon responde!
            var manualBag = new System.Collections.Concurrent.ConcurrentBag<AddonStreamItem>();
            var statusBag = new System.Collections.Concurrent.ConcurrentBag<StremioAddonClient.AddonStreamFetchStatus>();
            var failedKeysSnapshot = new HashSet<string>(_failedStreamKeys.Keys, StringComparer.OrdinalIgnoreCase);
            var manualRememberedHint = LookupRememberedSeriesSource(streamBaseId, videoId);
            UiThreadDispatcher.Post(() =>
            {
                _streamPopup.SetRankingContext(settings.PreferredAudioLanguage, settings.AppLanguage, meta.Name);
                _streamPopup.SetFailedStreamKeys(failedKeysSnapshot);
                _streamPopup.SetRememberedSource(manualRememberedHint);
            });

            var streams = await _addons.FetchStreamsProgressiveAsync(
                manifests, meta.Type, videoId, debridKeys,
                chunk =>
                {
                    if (ct.IsCancellationRequested) return;
                    foreach (var s in chunk) manualBag.Add(s);
                    var rawPartial = manualBag.ToList();
                    var partialRanked = OrderStreamsWithRememberedPreference(rawPartial, episode, hasDebrid, settings, meta.Name, streamBaseId, videoId);
                    var partialDisplay = OrderStreamsForManualPickerParity(rawPartial, manifests);
                    _currentStreams = partialDisplay;
                    _failoverCandidates = BuildSafeFailoverCandidates(partialRanked, episode, meta.Name, settings.PreferredAudioLanguage, settings.AppLanguage, manualRememberedHint);
                    var snapStatuses = statusBag.ToList();
                    UiThreadDispatcher.Post(() =>
                    {
                        if (ct.IsCancellationRequested || !_streamPopup.IsOpen) return;
                        _streamPopup.SetAddonStatuses(snapStatuses);
                        _streamPopup.BindStreams(partialDisplay, episode?.Season, episode?.Episode);
                    });
                },
                ct,
                status =>
                {
                    if (ct.IsCancellationRequested) return;
                    statusBag.Add(status);
                    var snapStatuses = statusBag.ToList();
                    UiThreadDispatcher.Post(() =>
                    {
                        if (ct.IsCancellationRequested || !_streamPopup.IsOpen) return;
                        _streamPopup.SetAddonStatuses(snapStatuses);
                    });
                }).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (streams.Count > 0) _streamSessionCache.Set(cacheKey, streams);

            var ordered = OrderStreamsWithRememberedPreference(streams, episode, hasDebrid, settings, meta.Name, streamBaseId, videoId);
            var displayOrdered = OrderStreamsForManualPickerParity(streams, manifests);
            var safeOrdered = BuildSafeFailoverCandidates(ordered, episode, meta.Name, settings.PreferredAudioLanguage, settings.AppLanguage, manualRememberedHint);
            _currentStreams = displayOrdered;
            _failoverCandidates = safeOrdered;
            _failoverIndex = 0;
            _failoverAttempts = 0;
            _isFailoverBatchActive = safeOrdered.Count > 1;
            var finalStatuses = statusBag.ToList();
            var finalFailed = new HashSet<string>(_failedStreamKeys.Keys, StringComparer.OrdinalIgnoreCase);

            UiThreadDispatcher.Post(() =>
            {
                if (!_streamPopup.IsOpen) _streamPopup.OpenLoading(title);
                _streamPopup.SetRankingContext(settings.PreferredAudioLanguage, settings.AppLanguage, meta.Name);
                _streamPopup.SetFailedStreamKeys(finalFailed);
                _streamPopup.SetAddonStatuses(finalStatuses);
                _streamPopup.BindStreams(displayOrdered, episode?.Season, episode?.Episode);
            });

            if (settings.DebridEnabled && hasDebrid && displayOrdered.Count > 0)
            {
                _ = RunDebridCacheCheckAndPreResolveAsync(displayOrdered, episode, settings, meta.Name, streamBaseId, ct);
            }
        }
        catch (OperationCanceledException)
        {
            HidePlayTransitionCurtain();
        }
        catch (Exception ex)
        {
            HidePlayTransitionCurtain();
            UiThreadDispatcher.Post(() => _streamPopup.SetResolvingStatus($"Erro ao buscar fontes: {ex.Message}"));
        }
    }

    private async Task RunDebridCacheCheckAndPreResolveAsync(
        IReadOnlyList<AddonStreamItem> streams,
        EpisodeItem? episode,
        AppUserSettings settings,
        string? expectedTitle,
        string? contentId,
        CancellationToken ct)
    {
        try
        {
            var keys = _store.Current.DebridKeys;
            bool hasDebrid = !string.IsNullOrWhiteSpace(keys.RealDebridApiKey) ||
                             !string.IsNullOrWhiteSpace(keys.TorboxApiKey) ||
                             !string.IsNullOrWhiteSpace(keys.PremiumizeApiKey);
            var working = streams.ToList();

            // 1. Batch cache check (TorBox / Premiumize) for raw infoHash/magnet streams (Android LocalDebridAvailabilityService parity)
            if (DirectDebridClient.SupportsBatchCacheCheck(keys, settings.PreferredDebridProvider))
            {
                var hashes = working
                    .Where(s => !s.IsDirectHttp && s.HasTorrentReference && s.DebridCacheVerified is null)
                    .Select(DirectDebridClient.ExtractNormalizedInfoHash)
                    .Where(h => !string.IsNullOrWhiteSpace(h))
                    .Select(h => h!)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (hashes.Count > 0)
                {
                    var cachedMap = await _debrid.CheckCachedHashesAsync(hashes, keys, settings.PreferredDebridProvider, ct).ConfigureAwait(false);
                    if (cachedMap is not null && !ct.IsCancellationRequested)
                    {
                        bool changed = false;
                        for (int i = 0; i < working.Count; i++)
                        {
                            var st = working[i];
                            if (st.IsDirectHttp || !st.HasTorrentReference) continue;
                            var hash = DirectDebridClient.ExtractNormalizedInfoHash(st);
                            if (string.IsNullOrWhiteSpace(hash)) continue;

                            if (cachedMap.TryGetValue(hash!, out var hit))
                            {
                                working[i] = st with
                                {
                                    DebridCacheVerified = true,
                                    DebridCacheProvider = hit.ProviderName,
                                    VideoSize = st.VideoSize is > 0 ? st.VideoSize : hit.SizeBytes,
                                    Filename = !string.IsNullOrWhiteSpace(st.Filename) ? st.Filename : hit.Name
                                };
                                changed = true;
                            }
                            else
                            {
                                working[i] = st with { DebridCacheVerified = false };
                                changed = true;
                            }
                        }

                        if (changed)
                        {
                            var reordered = OrderStreamsWithRememberedPreference(working, episode, hasDebrid, settings, expectedTitle, contentId);
                            var displaySnapshot = OrderStreamsForManualPickerParity(working, _loadedManifests);
                            working = reordered;
                            _currentStreams = displaySnapshot;
                            _failoverCandidates = BuildSafeFailoverCandidates(reordered, episode, expectedTitle, settings.PreferredAudioLanguage, settings.AppLanguage);
                            UiThreadDispatcher.Post(() =>
                            {
                                if (!ct.IsCancellationRequested && _streamPopup.IsOpen)
                                {
                                    _streamPopup.BindStreams(displaySnapshot, episode?.Season, episode?.Episode, preserveFocus: true);
                                }
                            });
                        }
                    }
                }
            }

            // 2. Instant playback background pre-resolution (Android DirectDebridStreamPreparer parity)
            if (settings.DebridPreResolveLimit > 0 && !ct.IsCancellationRequested)
            {
                int prepared = await _debrid.PreResolveTopStreamsAsync(
                    working,
                    keys,
                    settings.PreferredDebridProvider,
                    settings.DebridPreResolveLimit,
                    episode?.Season,
                    episode?.Episode,
                    ct).ConfigureAwait(false);
                if (prepared > 0)
                {
                    NuvioDiagnosticsLog.Write("DEBRID", $"Pré-resolução instantânea pronta para {prepared} fonte(s)");
                }
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private async Task ResolveAndPlayStreamAsync(
        AddonStreamItem stream,
        bool isUserExplicitSelection = false,
        bool isFailoverAttempt = false)
    {
        if (_isEmulator && _currentMeta is not null)
        {
            UiThreadDispatcher.Post(() => LaunchEmulatorPreviewForSelection(_currentMeta, _currentEpisode, chosenStream: stream));
            return;
        }
        try
        {
            NuvioDiagnosticsLog.Write("PLAYER", $"Resolvendo fonte: {stream.AddonName} | {stream.Name} (direct={stream.IsDirectHttp}, torrent={stream.HasTorrentReference}, manual={isUserExplicitSelection}, failover={isFailoverAttempt})");
            // Esmaecer para preto estilo Nuvio TV ao iniciar reprodução
            if (!_player.IsInPlaybackMode)
            {
                FadeToBlackForPlayback($"Iniciando {_activeStreamTitle}...");
            }

            var activeContentId = _currentMeta is not null
                ? (!string.IsNullOrWhiteSpace(_currentMeta.ImdbId) ? _currentMeta.ImdbId! : _currentMeta.Id)
                : string.Empty;

            var allSubs = stream.Subtitles.Concat(_cachedSubtitles).Where(s => !string.IsNullOrWhiteSpace(s.Url)).ToList();
            var settings = _store.Current.Settings;
            var bestSub = SelectBestSubtitle(allSubs, settings.PreferredSubtitleLanguage);
            string finalUrl;

            if (stream.IsDirectHttp)
            {
                finalUrl = stream.Url!;
            }
            else if (stream.HasTorrentReference)
            {
                UiThreadDispatcher.Post(() =>
                {
                    _streamPopup.SetResolvingStatus($"Resolvendo link Debrid ({stream.ClientResolveService ?? "auto"})...");
                    if (_player.IsInPlaybackMode)
                    {
                        _playerOverlay.SetLoadingStatusMessage($"Resolvendo Debrid ({stream.ClientResolveService ?? "auto"})...");
                    }
                });

                var keys = _store.Current.DebridKeys;
                var outcome = await _debrid.ResolveStreamAsync(
                    stream,
                    keys,
                    _currentEpisode?.Season,
                    _currentEpisode?.Episode,
                    preferredProvider: settings.PreferredDebridProvider,
                    enabled: settings.DebridEnabled).ConfigureAwait(false);

                if (!outcome.Success || string.IsNullOrWhiteSpace(outcome.Url))
                {
                    _failedStreamKeys[NuvioStreamPopupOverlay.BuildStreamFailureKey(stream)] = 1;
                    var err = $"Debrid falhou: {outcome.ErrorMessage ?? "sem URL"}";
                    if (await TryNextFailoverCandidateAsync(err).ConfigureAwait(false))
                    {
                        return;
                    }
                    HidePlayTransitionCurtain();
                    UiThreadDispatcher.Post(() => _streamPopup.SetResolvingStatus(err));
                    return;
                }

                finalUrl = outcome.Url;
                UiThreadDispatcher.Post(() =>
                    _streamPopup.SetResolvingStatus($"Resolvido via {outcome.ProviderUsed ?? "Debrid"}. Iniciando player..."));
            }
            else
            {
                var err = "Este stream é P2P sem resolvedor Debrid configurado (ignorado nesta versão).";
                if (await TryNextFailoverCandidateAsync(err).ConfigureAwait(false))
                {
                    return;
                }
                HidePlayTransitionCurtain();
                UiThreadDispatcher.Post(() => _streamPopup.SetResolvingStatus(err));
                return;
            }

            var contentId = !string.IsNullOrWhiteSpace(_currentMeta?.ImdbId)
                ? _currentMeta!.ImdbId!
                : (_currentMeta?.Id ?? _activeStreamTitle);
            var progKey = WatchProgressEntry.BuildProgressKey(contentId, _currentEpisode?.Season, _currentEpisode?.Episode);
            var existingProg = _store.Current.WatchProgress.FirstOrDefault(w =>
                string.Equals(w.ProgressKey, progKey, StringComparison.OrdinalIgnoreCase));
            long resumeMs = existingProg is { IsCompleted: false, PositionMs: > 10_000 } ? existingProg.PositionMs : 0;

            var videoId = _currentEpisode is not null
                ? (!string.IsNullOrWhiteSpace(_currentEpisode.Id) ? _currentEpisode.Id : $"{contentId}:{_currentEpisode.Season}:{_currentEpisode.Episode}")
                : contentId;

            bool needsProxy = settings.ForceLocalProxy || (stream.ProxyRequestHeaders is { Count: > 0 });

            var req = new StreamPlaybackRequest
            {
                Title = _currentMeta?.Name ?? _activeStreamTitle,
                EpisodeSubtitle = _currentEpisode is not null
                    ? $"S{_currentEpisode.Season:00}E{_currentEpisode.Episode:00} • {_currentEpisode.Title}"
                    : stream.AddonName,
                Overview = _currentEpisode?.Overview ?? _currentMeta?.Description,
                ReleaseYear = _currentMeta?.ReleaseInfo,
                Cast = _currentMeta?.Cast ?? new List<string>(),
                Url = finalUrl,
                SubtitleUrl = settings.PreferredSubtitleLanguage == "off" ? null : bestSub?.Url,
                AvailableSubtitles = allSubs,
                Headers = stream.ProxyRequestHeaders ?? new Dictionary<string, string>(),
                UseProxy = needsProxy,
                AllowProxyFallback = true,
                BackdropUrl = _currentMeta?.Background ?? _currentMeta?.Poster,
                LogoUrl = _currentMeta?.Logo,
                PosterUrl = _currentMeta?.Poster,
                ContentId = contentId,
                ContentType = _currentMeta?.Type ?? "movie",
                VideoId = videoId,
                Season = _currentEpisode?.Season,
                Episode = _currentEpisode?.Episode,
                ResumePositionMs = resumeMs,
                PreferredAudioLanguage = settings.PreferredAudioLanguage,
                PreferredSubtitleLanguage = settings.PreferredSubtitleLanguage,
                SubtitleFontSize = settings.SubtitleFontSize,
                SubtitleColorHex = settings.SubtitleColorHex,
                SubtitleBackgroundAlpha = settings.SubtitleBackgroundAlpha,
                SubtitleBold = settings.SubtitleBold,
                SubtitleOutlineEnabled = settings.SubtitleOutlineEnabled,
                SubtitleOutlineColorHex = settings.SubtitleOutlineColorHex,
                SubtitleTextOpacity = settings.SubtitleTextOpacity,
                SubtitleBottomOffset = settings.SubtitleBottomOffset,
                PlaybackSpeed = settings.DefaultPlaybackSpeed,
                AspectModeIndex = settings.PreferredAspectModeIndex,
                StreamAddonName = stream.AddonName,
                StreamName = stream.Name,
                StreamDescription = stream.DisplayTitle,
                FileSizeBytes = stream.VideoSize,
                Certification = _currentMeta?.Certification,
                Genres = _currentMeta?.Genres ?? new List<string>(),
                CastMembers = _currentMeta?.CastMembers ?? new List<CastMemberItem>()
            };

            long gen = Interlocked.Increment(ref _playbackGeneration);
            // Só persiste a fonte lembrada em disco quando a reprodução realmente iniciar (OnPlayerPlaybackStarted),
            // evitando que uma fonte quebrada/timeout ou failover sobrescreva a escolha válida do usuário!
            _pendingRememberedPlayback = (activeContentId, videoId, stream, isUserExplicitSelection, isFailoverAttempt, gen);
            ResetNextEpisodePreloadState();
            UiThreadDispatcher.Post(() =>
            {
                DismissSplashIfVisible();
                var nextKey = WatchProgressEntry.BuildProgressKey(req.ContentId ?? string.Empty, req.Season, req.Episode);
                if (string.Equals(nextKey, _markedCompletedProgressKey, StringComparison.OrdinalIgnoreCase))
                {
                    _markedCompletedProgressKey = null;
                }
                _activePlaybackRequest = req;
                SetStatusMessage($"Abrindo stream: {req.Title}...");
                _ = _player.PlayAsync(req);
            });

            var skipImdbId = contentId.StartsWith("tt", StringComparison.OrdinalIgnoreCase)
                ? contentId
                : (_currentMeta?.ImdbId is { Length: > 2 } mid && mid.StartsWith("tt", StringComparison.OrdinalIgnoreCase) ? mid : null);
            if ((_currentEpisode?.Episode is > 0 && (!string.IsNullOrEmpty(skipImdbId) || !string.IsNullOrEmpty(contentId))) ||
                (_currentEpisode is null && !string.IsNullOrEmpty(skipImdbId)))
            {
                _ = FetchAndApplyIntroSegmentAsync(
                    contentId,
                    skipImdbId,
                    _currentEpisode?.Season,
                    _currentEpisode?.Episode,
                    settings.AnimeSkipEnabled,
                    ResolveAnimeSkipClientId(settings),
                    gen,
                    req);
            }
            if (_nextEpisode is null && _currentRecommendations.Count == 0 && _currentMeta is not null)
            {
                _ = EnsurePostPlayRecommendationsAsync(_currentMeta, gen);
            }
        }
        catch (Exception ex)
        {
            if (await TryNextFailoverCandidateAsync(ex.Message).ConfigureAwait(false))
            {
                return;
            }
            HidePlayTransitionCurtain();
            UiThreadDispatcher.Post(() => _streamPopup.SetResolvingStatus($"Erro ao preparar reprodução: {ex.Message}"));
        }
    }

    private async Task FetchAndApplyIntroSegmentAsync(
        string? contentId,
        string? imdbId,
        int? season,
        int? episode,
        bool animeSkipEnabled,
        string? animeSkipClientId,
        long gen,
        StreamPlaybackRequest? targetReq = null)
    {
        try
        {
            var segments = await _tmdb.FetchSkipSegmentsAsync(
                contentId,
                imdbId,
                season,
                episode,
                animeSkipEnabled,
                animeSkipClientId).ConfigureAwait(false);
            if (segments.Count > 0 && Interlocked.Read(ref _playbackGeneration) == gen)
            {
                var idTag = !string.IsNullOrWhiteSpace(imdbId) ? imdbId : (contentId ?? "?");
                var summary = string.Join(", ", segments.Select(s => $"{s.Type}:{s.StartMs / 1000}s-{s.EndMs / 1000}s[{s.Provider}]"));
                NuvioDiagnosticsLog.Write("PLAYER", $"Skip segmentos carregados ({idTag} T{season}E{episode}): {summary}");
                UiThreadDispatcher.Post(() =>
                {
                    if (Interlocked.Read(ref _playbackGeneration) != gen) return;
                    if (targetReq is not null)
                    {
                        targetReq.SkipIntervals.Clear();
                        targetReq.SkipIntervals.AddRange(segments);
                    }
                    if (_player.IsInPlaybackMode)
                    {
                        _playerOverlay.SetSkipIntervals(segments);
                    }
                });
            }
        }
        catch
        {
            // Non-blocking optional feature.
        }
    }

    private void OnPlayerStartupFailed(StreamPlaybackRequest failedReq, string reason)
    {
        if (!string.IsNullOrWhiteSpace(failedReq.Url))
        {
            _failedStreamKeys[failedReq.Url.Trim()] = 1;
        }
        if (!_player.IsInPlaybackMode)
        {
            return;
        }
        if (!ReferenceEquals(failedReq, _activePlaybackRequest) &&
            !string.Equals(failedReq.Url, _activePlaybackRequest?.Url, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            if (await TryNextFailoverCandidateAsync(reason).ConfigureAwait(false))
            {
                return;
            }

            await _player.StopAsync().ConfigureAwait(false);
            var failedSnapshot = new HashSet<string>(_failedStreamKeys.Keys, StringComparer.OrdinalIgnoreCase);
            UiThreadDispatcher.Post(() =>
            {
                var errMsg = $"Todas as fontes testadas falharam ({Truncate(reason, 60)}). Escolha outra fonte.";
                if (_currentStreams.Count > 0 && !_streamPopup.IsOpen)
                {
                    _streamPopup.OpenLoading(_activeStreamTitle);
                    _streamPopup.SetFailedStreamKeys(failedSnapshot);
                    _streamPopup.BindStreams(_currentStreams, _currentEpisode?.Season, _currentEpisode?.Episode);
                }
                _streamPopup.SetResolvingStatus(errMsg);
                SetStatusMessage(errMsg);
            });
        });
    }

    private async Task<bool> TryNextFailoverCandidateAsync(string reason)
    {
        if (!_isFailoverBatchActive || _failoverAttempts >= 4 || _failoverIndex + 1 >= _failoverCandidates.Count)
        {
            return false;
        }

        _failoverAttempts++;
        _failoverIndex++;
        var nextCandidate = _failoverCandidates[_failoverIndex];

        UiThreadDispatcher.Post(() =>
        {
            var msg = $"Fonte falhou ({Truncate(reason, 36)}). Testando fonte {_failoverAttempts + 1}/5: {nextCandidate.AddonName}...";
            _streamPopup.SetResolvingStatus(msg);
            if (_player.IsInPlaybackMode)
            {
                _playerOverlay.SetLoadingStatusMessage(msg);
            }
        });

        await ResolveAndPlayStreamAsync(nextCandidate, isUserExplicitSelection: false, isFailoverAttempt: true).ConfigureAwait(false);
        return true;
    }

    private void OnPlayerProgressCheckpoint(StreamPlaybackRequest req, long positionMs, long durationMs)
    {
        if (string.IsNullOrWhiteSpace(req.ContentId)) return;
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var key = WatchProgressEntry.BuildProgressKey(req.ContentId, req.Season, req.Episode);

        bool isCompletedSnapshot = durationMs > 0 && positionMs >= durationMs * 0.90;
        // Match Nuvio Android hasMarkedCurrentEpisodeCompleted guard: once an episode/movie is marked
        // completed during this playback session (e.g., via Next Episode button), never let a late
        // StopAsync / stale checkpoint overwrite the 100% completed entry with a lower in-progress value.
        if (!isCompletedSnapshot &&
            string.Equals(key, _markedCompletedProgressKey, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        NextEpisodeResolution nextEpRes = default;
        if (isCompletedSnapshot && req.Season is > 0 && req.Episode is > 0 && _currentMeta is not null && _currentMeta.Videos.Count > 0)
        {
            var reqSeriesKey = WatchProgressEntry.NormalizeContentKey(req.ContentId);
            var metaSeriesKey = WatchProgressEntry.NormalizeContentKey(!string.IsNullOrWhiteSpace(_currentMeta.ImdbId) ? _currentMeta.ImdbId : _currentMeta.Id);
            var metaAltKey = WatchProgressEntry.NormalizeContentKey(_currentMeta.Id);
            if (string.Equals(reqSeriesKey, metaSeriesKey, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(reqSeriesKey, metaAltKey, StringComparison.OrdinalIgnoreCase))
            {
                nextEpRes = _currentMeta.TryResolveNextAiredEpisode(req.Season.Value, req.Episode.Value, req.VideoId);
            }
        }

        var entry = new WatchProgressEntry
        {
            ProgressKey = key,
            ContentId = req.ContentId,
            ContentType = string.IsNullOrWhiteSpace(req.ContentType) ? "movie" : req.ContentType!,
            VideoId = string.IsNullOrWhiteSpace(req.VideoId) ? req.ContentId : req.VideoId!,
            Name = req.Title,
            Poster = req.PosterUrl ?? req.BackdropUrl,
            Backdrop = req.BackdropUrl,
            Logo = req.LogoUrl,
            Season = req.Season,
            Episode = req.Episode,
            EpisodeTitle = req.EpisodeSubtitle,
            PositionMs = positionMs,
            DurationMs = durationMs,
            LastWatchedMs = nowMs,
            NextUpVerifiedSeason = nextEpRes.HasKnownCatalog ? req.Season : null,
            NextUpVerifiedEpisode = nextEpRes.HasKnownCatalog ? req.Episode : null,
            HasNextAiredEpisode = nextEpRes.HasKnownCatalog ? nextEpRes.HasNextEpisode : null,
            NextAiredSeason = nextEpRes.HasKnownCatalog && nextEpRes.HasNextEpisode ? nextEpRes.NextSeason : null,
            NextAiredEpisode = nextEpRes.HasKnownCatalog && nextEpRes.HasNextEpisode ? nextEpRes.NextEpisode : null,
            NextAiredVideoId = nextEpRes.HasKnownCatalog && nextEpRes.HasNextEpisode ? nextEpRes.NextVideoId : null,
            NextAiredEpisodeTitle = nextEpRes.HasKnownCatalog && nextEpRes.HasNextEpisode ? nextEpRes.NextEpisodeTitle : null,
            NextAiredReleasedMs = nextEpRes.HasKnownCatalog && nextEpRes.HasNextEpisode ? nextEpRes.NextReleasedMs : null
        };

        WatchedItemEntry? completedItem = null;
        if (entry.IsCompleted)
        {
            _markedCompletedProgressKey = key;
            completedItem = new WatchedItemEntry
            {
                ContentId = entry.ContentId,
                ContentType = entry.ContentType,
                Title = entry.Name,
                Season = entry.Season,
                Episode = entry.Episode,
                WatchedAtMs = nowMs
            };
        }

        _store.UpdateDeferred(prev =>
        {
            var nextProg = prev.WatchProgress
                .Where(w => !string.Equals(w.ProgressKey, key, StringComparison.OrdinalIgnoreCase))
                .Prepend(entry)
                .Take(1000)
                .ToList();

            var nextWatched = prev.WatchedItems;
            if (completedItem is not null)
            {
                // Atualiza WatchedAtMs mesmo se o episódio já estava em WatchedItems (rewatch de série já assistida -> NextUp avança!)
                nextWatched = prev.WatchedItems
                    .Where(w => !(string.Equals(w.ContentId, completedItem.ContentId, StringComparison.OrdinalIgnoreCase) &&
                                  w.Season == completedItem.Season && w.Episode == completedItem.Episode))
                    .Prepend(completedItem)
                    .ToList();
            }

            return prev with { WatchProgress = nextProg, WatchedItems = nextWatched };
        });

        if (_player.IsInPlaybackMode)
        {
            _homeDataDirtyFromPlayback = true;
        }
        else
        {
            UiThreadDispatcher.Post(() => PushHomeDataToUi(_loadedManifests.Count));
        }

        // Async cloud sync push when signed in
        var state = _store.Current;
        if (state.AuthSession is { IsAuthenticated: true } session)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var s = await _supabase.PushWatchProgressAsync(state.ServerConfig, session, state.ActiveProfileId, entry).ConfigureAwait(false);
                    if (completedItem is not null)
                    {
                        s = await _supabase.PushWatchedItemAsync(state.ServerConfig, s, state.ActiveProfileId, completedItem).ConfigureAwait(false);
                    }
                    UpdateSessionIfRefreshed(s);
                }
                catch { /* keep local copy safely */ }
            });
        }
    }

    /// <summary>
    /// Marks the currently playing episode as 100% completed (PositionMs = DurationMs) and watched
    /// when advancing via the Next Episode screen, preventing late StopAsync checkpoints from
    /// reverting it back to in-progress (matching Nuvio Android markAsCompletedInternal).
    /// </summary>
    private void CompleteCurrentEpisodeProgress()
    {
        var req = _activePlaybackRequest;
        string? contentId = !string.IsNullOrWhiteSpace(req?.ContentId)
            ? req!.ContentId
            : (_currentMeta is not null ? (!string.IsNullOrWhiteSpace(_currentMeta.ImdbId) ? _currentMeta.ImdbId! : _currentMeta.Id) : null);
        if (string.IsNullOrWhiteSpace(contentId)) return;

        int? season = req?.Season ?? _currentEpisode?.Season;
        int? episode = req?.Episode ?? _currentEpisode?.Episode;
        var key = WatchProgressEntry.BuildProgressKey(contentId, season, episode);
        var altKey = _currentMeta is not null
            ? WatchProgressEntry.BuildProgressKey(_currentMeta.Id, season, episode)
            : key;

        var existingProg = _store.Current.WatchProgress.FirstOrDefault(w =>
            string.Equals(w.ProgressKey, key, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(w.ProgressKey, altKey, StringComparison.OrdinalIgnoreCase));

        long durationMs = _player.DurationMs > 1
            ? _player.DurationMs
            : (existingProg is { DurationMs: > 1 } ? existingProg.DurationMs : 1L);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        // Set guard BEFORE triggering playback switch/stop so stale checkpoints cannot downgrade it
        _markedCompletedProgressKey = key;

        var title = !string.IsNullOrWhiteSpace(req?.Title)
            ? req!.Title
            : (_currentMeta?.Name ?? contentId);
        NextEpisodeResolution nextEpRes = default;
        if (season is > 0 && episode is > 0 && _currentMeta is not null && _currentMeta.Videos.Count > 0)
        {
            nextEpRes = _currentMeta.TryResolveNextAiredEpisode(season.Value, episode.Value, req?.VideoId ?? _currentEpisode?.Id);
        }

        var entry = new WatchProgressEntry
        {
            ProgressKey = key,
            ContentId = contentId,
            ContentType = !string.IsNullOrWhiteSpace(req?.ContentType) ? req!.ContentType! : (_currentMeta?.Type ?? "series"),
            VideoId = !string.IsNullOrWhiteSpace(req?.VideoId)
                ? req!.VideoId!
                : (_currentEpisode is not null ? (!string.IsNullOrWhiteSpace(_currentEpisode.Id) ? _currentEpisode.Id : $"{contentId}:{season}:{episode}") : contentId),
            Name = title,
            Poster = req?.PosterUrl ?? existingProg?.Poster ?? _currentMeta?.Poster ?? _currentMeta?.Background,
            Backdrop = req?.BackdropUrl ?? existingProg?.Backdrop ?? _currentMeta?.Background,
            Logo = req?.LogoUrl ?? existingProg?.Logo ?? _currentMeta?.Logo,
            Season = season,
            Episode = episode,
            EpisodeTitle = req?.EpisodeSubtitle ?? _currentEpisode?.Title ?? existingProg?.EpisodeTitle,
            NextUpVerifiedSeason = nextEpRes.HasKnownCatalog ? season : null,
            NextUpVerifiedEpisode = nextEpRes.HasKnownCatalog ? episode : null,
            HasNextAiredEpisode = nextEpRes.HasKnownCatalog ? nextEpRes.HasNextEpisode : null,
            NextAiredSeason = nextEpRes.HasKnownCatalog && nextEpRes.HasNextEpisode ? nextEpRes.NextSeason : null,
            NextAiredEpisode = nextEpRes.HasKnownCatalog && nextEpRes.HasNextEpisode ? nextEpRes.NextEpisode : null,
            NextAiredVideoId = nextEpRes.HasKnownCatalog && nextEpRes.HasNextEpisode ? nextEpRes.NextVideoId : null,
            NextAiredEpisodeTitle = nextEpRes.HasKnownCatalog && nextEpRes.HasNextEpisode ? nextEpRes.NextEpisodeTitle : null,
            NextAiredReleasedMs = nextEpRes.HasKnownCatalog && nextEpRes.HasNextEpisode ? nextEpRes.NextReleasedMs : null,
            PositionMs = durationMs,
            DurationMs = durationMs,
            LastWatchedMs = nowMs
        };

        var completedItem = new WatchedItemEntry
        {
            ContentId = contentId,
            ContentType = entry.ContentType,
            Title = season is > 0 && episode is > 0 ? $"{title} — S{season:00}E{episode:00}" : title,
            Season = season,
            Episode = episode,
            WatchedAtMs = nowMs
        };

        _store.UpdateDeferred(prev =>
        {
            var nextProg = prev.WatchProgress
                .Where(w =>
                    !string.Equals(w.ProgressKey, key, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(w.ProgressKey, altKey, StringComparison.OrdinalIgnoreCase))
                .Prepend(entry)
                .Take(1000)
                .ToList();

            // Atualiza WatchedAtMs mesmo se o episódio já estava em WatchedItems (rewatch de série já assistida -> NextUp avança!)
            var nextWatched = prev.WatchedItems
                .Where(w => !(w.ContentId.Equals(contentId, StringComparison.OrdinalIgnoreCase) &&
                              w.Season == season && w.Episode == episode))
                .Prepend(completedItem)
                .ToList();

            return prev with { WatchProgress = nextProg, WatchedItems = nextWatched };
        });

        if (_player.IsInPlaybackMode)
        {
            _homeDataDirtyFromPlayback = true;
        }
        else
        {
            UiThreadDispatcher.Post(() => PushHomeDataToUi(_loadedManifests.Count));
        }

        var state = _store.Current;
        if (state.AuthSession is { IsAuthenticated: true } session)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var s = await _supabase.PushWatchProgressAsync(state.ServerConfig, session, state.ActiveProfileId, entry).ConfigureAwait(false);
                    s = await _supabase.PushWatchedItemAsync(state.ServerConfig, s, state.ActiveProfileId, completedItem).ConfigureAwait(false);
                    UpdateSessionIfRefreshed(s);
                }
                catch { /* keep local copy safely */ }
            });
        }
    }

    private void OnPlayerPlaybackFinished(StreamPlaybackRequest req)
    {
        if (!req.IsTrailer)
        {
            CompleteCurrentEpisodeProgress();
        }

        bool isSeries = _currentEpisode is not null ||
                        (_currentMeta?.Type.Equals("series", StringComparison.OrdinalIgnoreCase) == true) ||
                        (_currentMeta?.Videos.Count > 0);

        if (isSeries)
        {
            if (_nextEpisode is null && _currentMeta is not null && _currentEpisode is not null)
            {
                _nextEpisode = FindNextEpisode(_currentMeta, _currentEpisode);
            }
            if (_nextEpisode is not null && _nextEpisode.IsReleased)
            {
                _playerOverlay.ShowNextEpisodePrompt();
            }
            else if (_currentRecommendations.Count > 0)
            {
                // Último episódio lançado da temporada/série: exibe a tela de recomendados pós-reprodução
                // (com timer de inatividade de 60s retornando limpo para a tela de detalhes, sem reiniciar!)
                _playerOverlay.ShowPostPlayRecommendations(_currentRecommendations);
            }
            else
            {
                ExitPlaybackCleanlyToDetails();
            }
            return;
        }

        // Filme finalizado: exibe os recomendados pós-reprodução (ou volta para detalhes se não houver)
        if (_currentRecommendations.Count > 0)
        {
            _playerOverlay.ShowPostPlayRecommendations(_currentRecommendations);
        }
        else
        {
            ExitPlaybackCleanlyToDetails();
        }
    }

    private void ExitPlaybackCleanlyToDetails()
    {
        _isFailoverBatchActive = false;
        _streamCts?.Cancel();
        Interlocked.Increment(ref _playbackGeneration);
        _suppressDetailImmediateFocus = true;
        if (_currentMeta is not null)
        {
            _activeScreen = ActiveScreen.Detail;
        }
        _ = _player.StopAsync();
    }

    private async Task OpenRecommendationAfterPlaybackAsync(CatalogItem item, bool playDirectMovie)
    {
        await _player.StopAsync().ConfigureAwait(false);
        if (playDirectMovie && item.Type.Equals("movie", StringComparison.OrdinalIgnoreCase))
        {
            await OpenDirectMovieStreamsAsync(item).ConfigureAwait(false);
        }
        else
        {
            await OpenDetailAsync(item).ConfigureAwait(false);
        }
    }

    private async Task SwitchToContinueWatchingFromPlayerAsync(WatchProgressEntry wp)
    {
        await _player.StopAsync().ConfigureAwait(false);
        await OpenFromContinueWatchingAsync(wp).ConfigureAwait(false);
    }

    private void OnInlineTrailerStateChanged(bool playing)
    {
        if (playing)
        {
            bool canShowInline = _activeScreen is ActiveScreen.Home or ActiveScreen.Movies or ActiveScreen.Series &&
                                 !_homeView.IsHeroCollapsed &&
                                 !_player.IsInPlaybackMode &&
                                 !_nuvioSidebar.IsOpen &&
                                 !_exitDialog.IsOpen &&
                                 !_streamPopup.IsOpen;
            if (!canShowInline)
            {
                StopInlineHeroTrailer();
                return;
            }

            _dashboardContainer.BackgroundColor = Color.Transparent;
            _root.BackgroundColor = Color.Transparent;
            _window.SetTransparency(true);
            _window.BackgroundColor = Color.Transparent;
            _windowTransparent = true;
            _homeView.SetInlineTrailerState(playing: true, loading: false);
            return;
        }

        StopInlineHeroTrailer();
    }

    private void StopInlineHeroTrailer(bool smoothCrossfade = false)
    {
        var prevCts = Interlocked.Exchange(ref _heroInlineTrailerCts, null);
        try { prevCts?.Cancel(); } catch { }

        void FinalizeStop()
        {
            _dashboardContainer.BackgroundColor = NuvioThemeTokens.Background;
            if (!_player.IsInPlaybackMode && _windowTransparent)
            {
                RestoreWindowOpaqueImmediate();
            }
            if (_player.IsInlineTrailerPlaying)
            {
                _ = _player.StopInlineTrailerAsync();
            }
        }

        if (smoothCrossfade &&
            _homeView.IsInlineTrailerActiveOrLoading &&
            _player.IsInlineTrailerPlaying &&
            _activeScreen is ActiveScreen.Home or ActiveScreen.Movies or ActiveScreen.Series)
        {
            _homeView.SetInlineTrailerState(playing: false, loading: false, onCoverRestored: FinalizeStop);
            return;
        }

        _homeView.SetInlineTrailerState(playing: false, loading: false);
        FinalizeStop();
    }

    private async Task PlayHeroTrailerAsync(CatalogItem item)
    {
        // Clique no botão enquanto o trailer inline está tocando/carregando -> para e restaura a capa
        if (_homeView.IsInlineTrailerActiveOrLoading || _player.IsInlineTrailerPlaying)
        {
            StopInlineHeroTrailer();
            return;
        }

        if (!_tmdb.IsConfigured)
        {
            SetStatusMessage("Configure a chave TMDB para reproduzir trailers no destaque.");
            return;
        }

        var cts = new CancellationTokenSource();
        var prevCts = Interlocked.Exchange(ref _heroInlineTrailerCts, cts);
        try { prevCts?.Cancel(); } catch { }
        var ct = cts.Token;

        _homeView.SetInlineTrailerState(playing: false, loading: true);
        SetStatusMessage($"Carregando trailer no destaque: {item.Name}...");

        try
        {
            var stub = new MetaDetail
            {
                Id = item.Id,
                ImdbId = item.Id.StartsWith("tt", StringComparison.OrdinalIgnoreCase) ? item.Id : null,
                Type = item.Type,
                Name = item.Name,
                Poster = item.Poster,
                Background = item.Background,
                Logo = item.Logo,
                Description = item.Description,
                ReleaseInfo = item.ReleaseInfo,
                Certification = item.Certification,
                Genres = item.Genres
            };

            var enriched = await _tmdb.EnrichMetaAsync(stub, "pt-BR", ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;

            var candidates = new List<TrailerVideoItem>();
            if (enriched.Trailers.Count > 0)
            {
                candidates.AddRange(enriched.Trailers.Take(3));
            }
            else if (!string.IsNullOrWhiteSpace(enriched.TrailerKey))
            {
                candidates.Add(new TrailerVideoItem { Key = enriched.TrailerKey!, Name = enriched.TrailerName ?? "Trailer", Type = "Trailer", Language = "pt" });
            }

            if (candidates.Count == 0)
            {
                UiThreadDispatcher.Post(() =>
                {
                    if (!ct.IsCancellationRequested)
                    {
                        _homeView.SetInlineTrailerState(playing: false, loading: false);
                        SetStatusMessage($"Nenhum trailer encontrado para {item.Name}.");
                    }
                });
                return;
            }

            if (_isEmulator)
            {
                UiThreadDispatcher.Post(() =>
                {
                    if (!ct.IsCancellationRequested)
                    {
                        _homeView.SetInlineTrailerState(playing: false, loading: false);
                        SetStatusMessage($"Trailer inline pronto ({candidates[0].Name}) — reprodução de vídeo ativa apenas na TV Samsung.");
                    }
                });
                return;
            }

            var prefLang = _store.Current.Settings.PreferredAudioLanguage;
            if (string.IsNullOrWhiteSpace(prefLang) || prefLang == "orig") prefLang = "pt";

            YouTubeInnerTubeClient.ResolvedTrailerStream? resolved = null;
            TrailerVideoItem? chosen = null;
            foreach (var cand in candidates)
            {
                if (ct.IsCancellationRequested) return;
                try
                {
                    resolved = await _youtube.ResolveTrailerAsync(
                        cand.Key,
                        preferredLanguage: prefLang,
                        knownVideoLanguage: cand.Language,
                        ct: ct).ConfigureAwait(false);
                    if (resolved is not null)
                    {
                        chosen = cand;
                        break;
                    }
                }
                catch (OperationCanceledException) { return; }
                catch { /* try next candidate */ }
            }

            if (ct.IsCancellationRequested) return;

            if (resolved is null || chosen is null)
            {
                UiThreadDispatcher.Post(() =>
                {
                    if (!ct.IsCancellationRequested)
                    {
                        _homeView.SetInlineTrailerState(playing: false, loading: false);
                        SetStatusMessage("Não foi possível carregar o trailer no destaque agora.");
                    }
                });
                return;
            }

            string trailerPlaybackUrl = resolved.PlaybackUrl;
            if (!string.IsNullOrWhiteSpace(resolved.FilteredHlsManifest))
            {
                try
                {
                    trailerPlaybackUrl = _proxy.RegisterInlineContent(
                        resolved.FilteredHlsManifest,
                        "application/vnd.nuvio.mpegurl; charset=utf-8",
                        "hero-trailer.m3u8");
                }
                catch
                {
                    trailerPlaybackUrl = resolved.PlaybackUrl;
                }
            }

            bool started = await _player.PlayInlineTrailerAsync(
                trailerPlaybackUrl,
                resolved.Headers,
                $"{item.Name} · {chosen.Name}",
                ct).ConfigureAwait(false);

            if (!started && !ct.IsCancellationRequested)
            {
                UiThreadDispatcher.Post(() =>
                {
                    if (!ct.IsCancellationRequested)
                    {
                        _homeView.SetInlineTrailerState(playing: false, loading: false);
                    }
                });
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled cleanly
        }
        catch
        {
            UiThreadDispatcher.Post(() =>
            {
                if (!ct.IsCancellationRequested)
                {
                    _homeView.SetInlineTrailerState(playing: false, loading: false);
                }
            });
        }
    }

    private async Task PlayTrailerAsync(MetaDetail meta, TrailerVideoItem selectedTrailer)
    {
        if (_isEmulator)
        {
            UiThreadDispatcher.Post(() => LaunchEmulatorPreviewForSelection(meta, ep: null, chosenStream: null, trailer: selectedTrailer));
            return;
        }

        var prefLang = _store.Current.Settings.PreferredAudioLanguage;
        if (string.IsNullOrWhiteSpace(prefLang) || prefLang == "orig") prefLang = "pt";

        UiThreadDispatcher.Post(() => SetStatusMessage($"Carregando trailer: {selectedTrailer.Name}..."));

        // Try selected trailer first, then up to 2 fallback candidates from TMDB if YouTube blocks the first one
        var candidates = new List<TrailerVideoItem> { selectedTrailer };
        foreach (var t in meta.Trailers)
        {
            if (!string.Equals(t.Key, selectedTrailer.Key, StringComparison.OrdinalIgnoreCase))
            {
                candidates.Add(t);
                if (candidates.Count >= 3) break;
            }
        }

        YouTubeInnerTubeClient.ResolvedTrailerStream? resolved = null;
        TrailerVideoItem? chosen = null;
        foreach (var cand in candidates)
        {
            try
            {
                resolved = await _youtube.ResolveTrailerAsync(
                    cand.Key,
                    preferredLanguage: prefLang,
                    knownVideoLanguage: cand.Language).ConfigureAwait(false);
                if (resolved is not null)
                {
                    chosen = cand;
                    break;
                }
            }
            catch
            {
                // Try next trailer candidate
            }
        }

        if (resolved is null || chosen is null)
        {
            UiThreadDispatcher.Post(() => SetStatusMessage("Não foi possível carregar o trailer via YouTube InnerTube agora."));
            return;
        }

        string trailerPlaybackUrl = resolved.PlaybackUrl;
        if (!string.IsNullOrWhiteSpace(resolved.FilteredHlsManifest))
        {
            try
            {
                trailerPlaybackUrl = _proxy.RegisterInlineContent(
                    resolved.FilteredHlsManifest,
                    "application/vnd.nuvio.mpegurl; charset=utf-8",
                    "trailer.m3u8");
            }
            catch
            {
                trailerPlaybackUrl = resolved.PlaybackUrl;
            }
        }

        string trailerStreamLabel = resolved.ResolvedHeight is > 0
            ? (resolved.IsHls ? $"HLS {resolved.ResolvedHeight}p" : $"MP4 {resolved.ResolvedHeight}p")
            : (resolved.IsHls ? "HLS HD" : "MP4");

        var settings = _store.Current.Settings;
        var req = new StreamPlaybackRequest
        {
            Title = !string.IsNullOrWhiteSpace(chosen.Name) ? chosen.Name : meta.Name,
            EpisodeSubtitle = "Trailer",
            Overview = meta.Description,
            ReleaseYear = meta.ReleaseInfo,
            Cast = meta.Cast,
            CastMembers = meta.CastMembers,
            Genres = meta.Genres,
            Certification = meta.Certification,
            IsTrailer = true,
            KnownAudioLanguage = resolved.AudioLanguageHint,
            Url = trailerPlaybackUrl,
            UseProxy = false,
            AllowProxyFallback = string.Equals(trailerPlaybackUrl, resolved.PlaybackUrl, StringComparison.Ordinal),
            Headers = resolved.Headers,
            AvailableSubtitles = resolved.Captions,
            BackdropUrl = meta.Background ?? chosen.ThumbnailUrl,
            LogoUrl = meta.Logo,
            PosterUrl = meta.Poster,
            PreferredAudioLanguage = prefLang,
            PreferredSubtitleLanguage = settings.PreferredSubtitleLanguage,
            SubtitleFontSize = settings.SubtitleFontSize,
            SubtitleColorHex = settings.SubtitleColorHex,
            SubtitleBackgroundAlpha = settings.SubtitleBackgroundAlpha,
            SubtitleBold = settings.SubtitleBold,
            SubtitleOutlineEnabled = settings.SubtitleOutlineEnabled,
            SubtitleOutlineColorHex = settings.SubtitleOutlineColorHex,
            SubtitleTextOpacity = settings.SubtitleTextOpacity,
            SubtitleBottomOffset = settings.SubtitleBottomOffset,
            PlaybackSpeed = 1.0f,
            AspectModeIndex = settings.PreferredAspectModeIndex,
            StreamAddonName = "YouTube InnerTube",
            StreamName = trailerStreamLabel
        };

        _currentMeta = meta;
        _currentEpisode = null;
        _nextEpisode = null;
        _currentStreams = Array.Empty<AddonStreamItem>();
        _failoverCandidates = new List<AddonStreamItem>();
        _isFailoverBatchActive = false;
        ResetNextEpisodePreloadState();
        Interlocked.Increment(ref _playbackGeneration);

        UiThreadDispatcher.Post(() =>
        {
            DismissSplashIfVisible();
            _activePlaybackRequest = req;
            FadeToBlackForPlayback(string.Empty);
            SetStatusMessage($"Reproduzindo trailer ({trailerStreamLabel}): {req.Title}");
            _ = _player.PlayAsync(req);
        });
    }

    private async Task EnsurePostPlayRecommendationsAsync(MetaDetail meta, long gen)
    {
        if (!_tmdb.IsConfigured || _postPlayRecsFetchStarted) return;
        _postPlayRecsFetchStarted = true;
        try
        {
            var recs = await _tmdb.GetRecommendationsAsync(meta.Type, meta.Id, meta.ImdbId, "pt-BR").ConfigureAwait(false);
            if (recs.Count > 0 && Interlocked.Read(ref _playbackGeneration) == gen)
            {
                _currentRecommendations = recs;
            }
        }
        catch
        {
            // Optional feature.
        }
    }

    private static string BuildEpisodePreloadKey(MetaDetail meta, EpisodeItem ep) =>
        $"{(!string.IsNullOrWhiteSpace(meta.ImdbId) ? meta.ImdbId : meta.Id)}:S{ep.Season}:E{ep.Episode}";

    private void ResetNextEpisodePreloadState()
    {
        _preloadedNextEpKey = null;
        _preloadedNextReq = null;
        _preloadedNextStreams = Array.Empty<AddonStreamItem>();
        _preloadedNextSubs = new List<ExternalSubtitleItem>();
        _preloadNextEpStarted = false;
        _postPlayRecsFetchStarted = false;
    }

    private async Task PreloadNextEpisodeAsync(MetaDetail meta, EpisodeItem nextEp, long gen)
    {
        _preloadNextEpStarted = true;
        try
        {
            var manifests = await EnsureManifestsLoadedAsync(CancellationToken.None).ConfigureAwait(false);
            if (Interlocked.Read(ref _playbackGeneration) != gen) return;

            var contentId = !string.IsNullOrWhiteSpace(meta.ImdbId) ? meta.ImdbId! : meta.Id;
            var videoId = !string.IsNullOrWhiteSpace(nextEp.Id)
                ? nextEp.Id
                : $"{contentId}:{nextEp.Season}:{nextEp.Episode}";

            var subtitleAddons = manifests.ToList();
            if (!subtitleAddons.Any(m => m.SupportsSubtitles(meta.Type)))
            {
                var openSub = await SafeFetchManifestAsync(OpenSubtitlesBaseUrl, CancellationToken.None).ConfigureAwait(false);
                if (openSub is not null) subtitleAddons.Add(openSub);
            }

            var streamsTask = _addons.FetchStreamsAsync(manifests, meta.Type, videoId, _store.Current.DebridKeys, CancellationToken.None);
            var subsTask = _addons.FetchSubtitlesAsync(subtitleAddons, meta.Type, videoId, CancellationToken.None);
            await Task.WhenAll(streamsTask, subsTask).ConfigureAwait(false);
            if (Interlocked.Read(ref _playbackGeneration) != gen) return;

            var streams = streamsTask.Result;
            var subs = subsTask.Result;
            var settings = _store.Current.Settings;
            var dk = _store.Current.DebridKeys;
            if (streams.Count > 0)
            {
                var nextCacheKey = StreamSearchSessionCache.BuildKey(meta.Type, videoId, manifests, dk);
                _streamSessionCache.Set(nextCacheKey, streams);
            }
            bool hasDebrid = !string.IsNullOrWhiteSpace(dk.RealDebridApiKey) ||
                             !string.IsNullOrWhiteSpace(dk.TorboxApiKey) ||
                             !string.IsNullOrWhiteSpace(dk.PremiumizeApiKey);
            var preRemembered = LookupRememberedSeriesSource(contentId, videoId);
            var ordered = OrderStreamsWithRememberedPreference(streams, nextEp, hasDebrid, settings, meta.Name, contentId, videoId);
            var safeOrdered = BuildSafeFailoverCandidates(ordered, nextEp, meta.Name, settings.PreferredAudioLanguage, settings.AppLanguage, preRemembered);
            if (safeOrdered.Count == 0) return;

            AddonStreamItem? chosen = null;
            string? resolvedUrl = null;
            foreach (var cand in safeOrdered.Take(3))
            {
                if (Interlocked.Read(ref _playbackGeneration) != gen) return;
                if (cand.IsDirectHttp && !string.IsNullOrWhiteSpace(cand.Url))
                {
                    chosen = cand;
                    resolvedUrl = cand.Url;
                    break;
                }
                if (cand.HasTorrentReference)
                {
                    var outcome = await _debrid.ResolveStreamAsync(cand, _store.Current.DebridKeys, nextEp.Season, nextEp.Episode).ConfigureAwait(false);
                    if (outcome.Success && !string.IsNullOrWhiteSpace(outcome.Url))
                    {
                        chosen = cand;
                        resolvedUrl = outcome.Url;
                        break;
                    }
                }
            }

            if (chosen is null || string.IsNullOrWhiteSpace(resolvedUrl) || Interlocked.Read(ref _playbackGeneration) != gen)
            {
                return;
            }

            var allSubs = chosen.Subtitles.Concat(subs).Where(s => !string.IsNullOrWhiteSpace(s.Url)).ToList();
            var bestSub = SelectBestSubtitle(allSubs, settings.PreferredSubtitleLanguage);
            bool needsProxy = settings.ForceLocalProxy || (chosen.ProxyRequestHeaders is { Count: > 0 });

            var preReq = new StreamPlaybackRequest
            {
                Title = meta.Name,
                EpisodeSubtitle = $"S{nextEp.Season:00}E{nextEp.Episode:00} • {nextEp.Title}",
                Overview = nextEp.Overview ?? meta.Description,
                ReleaseYear = meta.ReleaseInfo,
                Cast = meta.Cast ?? new List<string>(),
                Url = resolvedUrl,
                SubtitleUrl = settings.PreferredSubtitleLanguage == "off" ? null : bestSub?.Url,
                AvailableSubtitles = allSubs,
                Headers = chosen.ProxyRequestHeaders ?? new Dictionary<string, string>(),
                UseProxy = needsProxy,
                AllowProxyFallback = true,
                BackdropUrl = meta.Background ?? meta.Poster,
                LogoUrl = meta.Logo,
                PosterUrl = meta.Poster,
                ContentId = contentId,
                ContentType = meta.Type,
                VideoId = videoId,
                Season = nextEp.Season,
                Episode = nextEp.Episode,
                ResumePositionMs = 0,
                PreferredAudioLanguage = settings.PreferredAudioLanguage,
                PreferredSubtitleLanguage = settings.PreferredSubtitleLanguage,
                SubtitleFontSize = settings.SubtitleFontSize,
                SubtitleColorHex = settings.SubtitleColorHex,
                SubtitleBackgroundAlpha = settings.SubtitleBackgroundAlpha,
                SubtitleBold = settings.SubtitleBold,
                SubtitleOutlineEnabled = settings.SubtitleOutlineEnabled,
                SubtitleOutlineColorHex = settings.SubtitleOutlineColorHex,
                SubtitleTextOpacity = settings.SubtitleTextOpacity,
                SubtitleBottomOffset = settings.SubtitleBottomOffset,
                PlaybackSpeed = settings.DefaultPlaybackSpeed,
                AspectModeIndex = settings.PreferredAspectModeIndex,
                StreamAddonName = chosen.AddonName,
                StreamName = chosen.Name,
                StreamDescription = chosen.DisplayTitle,
                FileSizeBytes = chosen.VideoSize,
                Certification = meta.Certification,
                Genres = meta.Genres,
                CastMembers = meta.CastMembers
            };

            _preloadedNextEpKey = BuildEpisodePreloadKey(meta, nextEp);
            _preloadedNextReq = preReq;
            _preloadedNextStreams = ordered;
            _preloadedNextSubs = subs;

            // Pré-aquece redirect + TLS + 256 KB iniciais da fonte escolhida do próximo episódio em background
            _ = _player.PrewarmStreamUrlAsync(resolvedUrl, chosen.ProxyRequestHeaders, CancellationToken.None);

            UiThreadDispatcher.Post(() =>
            {
                if (_player.IsInPlaybackMode && Interlocked.Read(ref _playbackGeneration) == gen)
                {
                    _playerOverlay.SetNextEpisodePreloaded(chosen.AddonName);
                }
            });
        }
        catch
        {
            // Non-blocking optimization; normal stream picker still works on click.
        }
    }

    private void LaunchPreloadedNextEpisode(EpisodeItem ep)
    {
        var req = _preloadedNextReq;
        var streams = _preloadedNextStreams;
        var subs = _preloadedNextSubs;
        if (req is null || _currentMeta is null) return;

        _currentEpisode = ep;
        _nextEpisode = FindNextEpisode(_currentMeta, ep);
        _currentStreams = streams;
        var curSettings = _store.Current.Settings;
        var preLaunchRemembered = LookupRememberedSeriesSource(_currentMeta.ImdbId ?? _currentMeta.Id, ep.Id);
        _failoverCandidates = BuildSafeFailoverCandidates(streams.ToList(), ep, _currentMeta.Name, curSettings.PreferredAudioLanguage, curSettings.AppLanguage, preLaunchRemembered);
        _failoverIndex = 0;
        _failoverAttempts = 0;
        _isFailoverBatchActive = _failoverCandidates.Count > 1;
        _cachedSubtitles = subs;
        _activeStreamTitle = $"{_currentMeta.Name} — S{ep.Season:00}E{ep.Episode:00}";
        ResetNextEpisodePreloadState();

        long gen = Interlocked.Increment(ref _playbackGeneration);
        _activePlaybackRequest = req;
        FadeToBlackForPlayback(string.Empty);
        SetStatusMessage($"Abrindo próximo episódio pré-carregado: {req.EpisodeSubtitle}...");
        _ = _player.PlayAsync(req);

        var skipContentId = _currentMeta.Id;
        var skipImdbId = !string.IsNullOrWhiteSpace(_currentMeta.ImdbId) && _currentMeta.ImdbId.StartsWith("tt", StringComparison.OrdinalIgnoreCase)
            ? _currentMeta.ImdbId
            : (skipContentId.StartsWith("tt", StringComparison.OrdinalIgnoreCase) ? skipContentId : null);
        var skipSettings = _store.Current.Settings;
        _ = FetchAndApplyIntroSegmentAsync(
            skipContentId,
            skipImdbId,
            ep.Season,
            ep.Episode,
            skipSettings.AnimeSkipEnabled,
            ResolveAnimeSkipClientId(skipSettings),
            gen,
            req);
        if (_nextEpisode is null && _currentRecommendations.Count == 0)
        {
            _ = EnsurePostPlayRecommendationsAsync(_currentMeta, gen);
        }
    }

    private void RestoreWindowOpaqueImmediate()
    {
        _root.BackgroundColor = NuvioThemeTokens.Background;
        _window.BackgroundColor = NuvioThemeTokens.Background;
        _window.SetTransparency(false);
        _window.BackgroundColor = NuvioThemeTokens.Background;
        _windowTransparent = false;
    }

    private void CancelExitShieldTimer()
    {
        try
        {
            _exitShieldTimer?.Stop();
            _exitShieldTimer?.Dispose();
        }
        catch { }
        _exitShieldTimer = null;
    }

    private void OnPlaybackExiting()
    {
        if (!_windowTransparent) return;

        CancelExitShieldTimer();
        // Reveal already-mounted Detail/Home underneath and restore opaque window BEFORE stopping HW video plane
        // so there is ZERO TV launcher leak and ZERO intermediate solid-black screen pause.
        _dashboardContainer.Opacity = 1f;
        _dashboardContainer.Show();
        RestoreWindowOpaqueImmediate();
        _exitShield.Opacity = 0.78f;
        _exitShield.Show();
        _exitShield.RaiseToTop();
    }

    private void OnPlayerPlaybackStarted()
    {
        if (!_player.IsInPlaybackMode) return;
        _root.BackgroundColor = Color.Transparent;
        _window.SetTransparency(true);
        _window.BackgroundColor = Color.Transparent;
        _windowTransparent = true;

        _lastScrobblePaused = false;
        var pendingRem = _pendingRememberedPlayback;
        _pendingRememberedPlayback = null;
        if (pendingRem is not null && pendingRem.Value.Generation == Interlocked.Read(ref _playbackGeneration))
        {
            SaveRememberedSeriesSource(
                pendingRem.Value.ContentId,
                pendingRem.Value.Stream,
                pendingRem.Value.VideoId,
                pendingRem.Value.IsExplicitSelection,
                pendingRem.Value.IsFailover);
        }
        var req = _activePlaybackRequest;
        if (req is not null && !req.IsTrailer)
        {
            _lastScrobblePlaybackKey = WatchProgressEntry.BuildProgressKey(req.ContentId ?? string.Empty, req.Season, req.Episode);
            double pct = _player.DurationMs > 0 ? (_player.LastPositionMs * 100.0 / _player.DurationMs) : 0.0;
            _ = SendTrackingScrobbleAsync("start", req, pct);
        }
    }

    private void OnPlaybackModeChanged(bool playing, string title)
    {
        if (playing)
        {
            DismissAmbientModeIfShowing();
            StopInlineHeroTrailer();
            CancelExitShieldTimer();
            _exitShield.Hide();

            var state = _store.Current;
            var contentId = !string.IsNullOrWhiteSpace(_currentMeta?.ImdbId) ? _currentMeta!.ImdbId! : (_currentMeta?.Id ?? string.Empty);
            var epWatched = _currentMeta is not null
                ? state.WatchedItems
                    .Where(w => w.Season is > 0 && w.Episode is > 0 &&
                        (w.ContentId.Equals(contentId, StringComparison.OrdinalIgnoreCase) || w.ContentId.Equals(_currentMeta.Id, StringComparison.OrdinalIgnoreCase)))
                    .Select(w => $"{_currentMeta.Id}:{w.Season}:{w.Episode}")
                    .ToHashSet(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var req = _activePlaybackRequest ?? new StreamPlaybackRequest { Title = title };
            if (_streamPopup.IsOpen) _streamPopup.Close(notifyCaller: false);

            // Preserve the smooth 280ms fade-to-black over DetailView even on instant 0ms prefetched/cached starts!
            bool curtainAlreadySolid = _playTransitionCurtain.Visibility && !_playTransitionFadingIn && _playTransitionCurtain.Opacity >= 0.96f;
            float handoffOpacity = _playTransitionCurtain.Visibility ? Math.Clamp(_playTransitionCurtain.Opacity, 0.01f, 1.0f) : 0.01f;
            bool shouldAnimateFadeToBlack = !curtainAlreadySolid && _dashboardContainer.Visibility;

            HidePlayTransitionCurtainImmediate();
            FocusManager.Instance.ClearFocus();
            if (_windowTransparent)
            {
                _window.SetTransparency(false);
                _windowTransparent = false;
            }

            if (shouldAnimateFadeToBlack)
            {
                // Keep _dashboardContainer visible behind _loadingOverlay while it smoothly fades 0 -> 1 over 280ms!
                _playerOverlay.EnterPlayback(
                    req, _currentStreams, _currentMeta, _currentEpisode, _nextEpisode,
                    epWatched, state.Settings, state.WatchProgress, state.WatchedItems,
                    animateFadeIn: true,
                    initialFadeOpacity: handoffOpacity,
                    onFadeToBlackCompleted: () =>
                    {
                        if (_player.IsInPlaybackMode)
                        {
                            _dashboardContainer.Hide();
                            if (!_windowTransparent)
                            {
                                _window.BackgroundColor = Color.Black;
                                _root.BackgroundColor = Color.Black;
                            }
                        }
                    });
            }
            else
            {
                _playerOverlay.EnterPlayback(
                    req, _currentStreams, _currentMeta, _currentEpisode, _nextEpisode,
                    epWatched, state.Settings, state.WatchProgress, state.WatchedItems);
                _dashboardContainer.Hide();
                _window.BackgroundColor = Color.Black;
                _root.BackgroundColor = Color.Black;
            }
        }
        else
        {
            HidePlayTransitionCurtainImmediate();
            var stoppedReq = _activePlaybackRequest;
            if (stoppedReq is not null && !stoppedReq.IsTrailer && !string.IsNullOrWhiteSpace(_lastScrobblePlaybackKey))
            {
                double pct = _player.DurationMs > 0 ? (_player.LastPositionMs * 100.0 / _player.DurationMs) : 0.0;
                _lastScrobblePlaybackKey = null;
                _ = SendTrackingScrobbleAsync("stop", stoppedReq, pct);
            }
            bool shouldDismissShield = _windowTransparent || _exitShield.Visibility;
            if (_windowTransparent)
            {
                CancelExitShieldTimer();
                _exitShield.Opacity = 0.78f;
                _exitShield.Show();
                _exitShield.RaiseToTop();
            }

            // Restore opaque window & already-mounted dashboard BEFORE hiding player overlay
            _dashboardContainer.Opacity = 1f;
            _dashboardContainer.Show();
            RestoreWindowOpaqueImmediate();
            _playerOverlay.ExitPlayback();
            UpdateTopBarVisibilityForScreen();

            if (_activeScreen == ActiveScreen.Detail)
            {
                SetOnlyVisible(_detailView);
                bool looksLikeMissingSeriesEpisodes = _currentMeta is not null &&
                    (_currentEpisode is not null || _currentMeta.Type.Equals("series", StringComparison.OrdinalIgnoreCase)) &&
                    _currentMeta.Videos.Count == 0;
                if (looksLikeMissingSeriesEpisodes)
                {
                    // Se os metadados da série perderam a lista de episódios (ex.: timeout/fallback), recarrega como série
                    var reloadItem = new CatalogItem
                    {
                        Id = _currentMeta!.Id,
                        Type = "series",
                        Name = _currentMeta.Name,
                        Poster = _currentMeta.Poster,
                        Background = _currentMeta.Background,
                        Logo = _currentMeta.Logo,
                        AddonBaseUrl = _currentMeta.AddonBaseUrl
                    };
                    _ = OpenDetailAsync(reloadItem);
                }
                else
                {
                    // Keep mounted DetailView alive in memory (0ms instant reveal, exact scroll & focused episode preserved!)
                    RefreshDetailProgressInPlaceOrRebind();
                    // Se o usuário avançou episódios durante a sessão (ex.: EP 5 -> 6 -> 7) e apertou Voltar,
                    // seleciona automaticamente o último episódio assistido (EP 7) na tela de detalhes!
                    if (_currentEpisode is { Season: > 0, Episode: > 0 })
                    {
                        _detailView.SyncFocusToEpisode(_currentEpisode.Season, _currentEpisode.Episode);
                    }
                }
            }
            else if (_activeScreen == ActiveScreen.PersonDetail)
            {
                SetOnlyVisible(_personDetailView);
            }
            else if (_activeScreen == ActiveScreen.Search)
            {
                SetOnlyVisible(_searchView);
            }
            else if (_activeScreen is ActiveScreen.Home or ActiveScreen.Series or ActiveScreen.Movies)
            {
                SetOnlyVisible(_homeView);
                if (_homeDataDirtyFromPlayback || _currentCatalogRows.Count > 0)
                {
                    PushHomeDataToUi(_loadedManifests.Count);
                }
            }

            var target = GetActiveResumeFocusView(_activeScreen) ?? _nuvioTopPill;
            if (_suppressDetailImmediateFocus)
            {
                // Adia 1 tick ao sair de um botão ativado por KeyDown (ex.: Fechar dos Recomendados)
                // para evitar que o mesmo OK/Return acione acidentalmente o botão "Reproduzir" e reinicie o filme!
                _suppressDetailImmediateFocus = false;
                FocusManager.Instance.ClearFocus();
                var deferredTarget = target;
                UiThreadDispatcher.Post(() =>
                {
                    if (!_player.IsInPlaybackMode && deferredTarget is not null)
                    {
                        FocusManager.Instance.SetCurrentFocusView(deferredTarget);
                    }
                });
            }
            else
            {
                FocusManager.Instance.SetCurrentFocusView(target);
            }
            SetStatusMessage("Playback encerrado.");

            if (shouldDismissShield)
            {
                // Immediate smooth 200ms crossfade revealing the mounted Detail/Home screen directly underneath
                // (16ms single-frame settle for Wayland opaque buffer commit, zero black intermediate pause!)
                CancelExitShieldTimer();
                var timer = new global::Tizen.NUI.Timer(16u);
                _exitShieldTimer = timer;
                timer.Tick += (_, _) =>
                {
                    if (ReferenceEquals(_exitShieldTimer, timer)) _exitShieldTimer = null;
                    timer.Stop();
                    UiThreadDispatcher.Post(() => { try { timer.Dispose(); } catch { } });
                    if (!_player.IsInPlaybackMode && _exitShield.Visibility)
                    {
                        UiAnimationHelper.FadeOutAndHide(_exitShield, 200);
                    }
                    return false;
                };
                timer.Start();
            }
        }
    }

    private void OnPlayerTelemetryUpdated(PlayerTelemetrySnapshot s)
    {
        _playerOverlay.UpdateTelemetry(s);
        _diagView.UpdateTelemetry(s);

        if (s.HasVideoStarted && _activePlaybackRequest is { IsTrailer: false } scrobbleReq && !string.IsNullOrWhiteSpace(_lastScrobblePlaybackKey))
        {
            bool nowPaused = string.Equals(s.State, "Paused", StringComparison.OrdinalIgnoreCase);
            bool nowPlaying = string.Equals(s.State, "Playing", StringComparison.OrdinalIgnoreCase);
            if (nowPaused && !_lastScrobblePaused)
            {
                _lastScrobblePaused = true;
                double pct = s.DurationMs > 0 ? (s.PositionMs * 100.0 / s.DurationMs) : 0.0;
                _ = SendTrackingScrobbleAsync("pause", scrobbleReq, pct);
            }
            else if (nowPlaying && _lastScrobblePaused)
            {
                _lastScrobblePaused = false;
                double pct = s.DurationMs > 0 ? (s.PositionMs * 100.0 / s.DurationMs) : 0.0;
                _ = SendTrackingScrobbleAsync("start", scrobbleReq, pct);
            }
        }

        // Pré-busca do próximo episódio nos últimos 3 minutos (cobre encerramentos/outros de anime + pre-warm do redirect/head/tail)
        if (_nextEpisode is not null &&
            _currentMeta is not null &&
            !_preloadNextEpStarted &&
            s.HasVideoStarted &&
            s.DurationMs > 240_000 &&
            (s.DurationMs - s.PositionMs) <= 180_000)
        {
            long gen = Interlocked.Read(ref _playbackGeneration);
            _ = PreloadNextEpisodeAsync(_currentMeta, _nextEpisode, gen);
        }
    }

    private static EpisodeItem? FindNextEpisode(MetaDetail meta, EpisodeItem? current)
    {
        if (current is null || meta.Videos.Count == 0) return null;
        var ordered = meta.Videos
            .Where(v => v.Season > 0)
            .OrderBy(v => v.Season)
            .ThenBy(v => v.Episode)
            .ToList();
        if (ordered.Count == 0)
        {
            ordered = meta.Videos
                .OrderBy(v => v.Season)
                .ThenBy(v => v.Episode)
                .ToList();
        }
        int idx = ordered.FindIndex(v => v.Season == current.Season && v.Episode == current.Episode);
        if (idx < 0 && !string.IsNullOrWhiteSpace(current.Id))
        {
            idx = ordered.FindIndex(v => string.Equals(v.Id, current.Id, StringComparison.OrdinalIgnoreCase));
        }
        if (idx < 0 || idx + 1 >= ordered.Count) return null;
        var candidate = ordered[idx + 1];
        // Só oferece próximo episódio se ele realmente já foi lançado
        return candidate.IsReleased ? candidate : null;
    }

    private static ExternalSubtitleItem? SelectBestSubtitle(IEnumerable<ExternalSubtitleItem> subs, string preferredLang)
    {
        if (string.Equals(preferredLang, "off", StringComparison.OrdinalIgnoreCase)) return null;
        var list = subs.Where(s => !string.IsNullOrWhiteSpace(s.Url)).ToList();
        if (list.Count == 0) return null;

        bool prefersEn = preferredLang.Equals("en", StringComparison.OrdinalIgnoreCase);

        int LangScore(ExternalSubtitleItem s)
        {
            var tier = TrackLanguageHelper.ClassifyPortugueseCandidate(s.Lang, s.Label, s.Url);
            var norm = TrackLanguageHelper.NormalizeCode($"{s.Lang} {s.Label}");

            if (prefersEn)
            {
                if (norm == "en") return 10;
                return tier switch
                {
                    TrackLanguageHelper.PortugueseCandidateTier.ExplicitPtBr => 5,
                    TrackLanguageHelper.PortugueseCandidateTier.ExplicitPt => 4,
                    _ => 0
                };
            }

            return tier switch
            {
                TrackLanguageHelper.PortugueseCandidateTier.ExplicitPtBr => 10,
                TrackLanguageHelper.PortugueseCandidateTier.ExplicitPt => 8,
                TrackLanguageHelper.PortugueseCandidateTier.AmbiguousOrUntraceable =>
                    string.Equals((s.Lang ?? string.Empty).Trim(), "po", StringComparison.OrdinalIgnoreCase) ? 6 : 5,
                _ => norm == "en" ? 2 : 0
            };
        }

        return list.OrderByDescending(LangScore).FirstOrDefault();
    }
}

using Nuvio.Tizen.Core.Addons;
using Nuvio.Tizen.Core.Auth;
using Nuvio.Tizen.Core.Debrid;
using Nuvio.Tizen.Core.Localization;
using Nuvio.Tizen.Core.Diagnostics;
using Nuvio.Tizen.Core.Metadata;
using Nuvio.Tizen.Core.Models;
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

    private static string ResolveAnimeSkipClientId(AppUserSettings settings) =>
        !string.IsNullOrWhiteSpace(settings.AnimeSkipClientId)
            ? settings.AnimeSkipClientId
            : NuvioBuildConfig.AnimeSkipClientId;

    private static string ResolveMdbListApiKey(AppUserSettings settings) =>
        !string.IsNullOrWhiteSpace(settings.MdbListApiKey)
            ? settings.MdbListApiKey
            : NuvioBuildConfig.MdbListApiKey;

    private void BindSettingsViewState(bool? preservePosition = null)
    {
        var st = _store.Current;
        var availableCatalogs = _currentCatalogRows
            .Where(r => r.Items.Count > 0 && !string.IsNullOrWhiteSpace(r.Key))
            .Select(r => (r.Key, r.Title, r.Type.Equals("series", StringComparison.OrdinalIgnoreCase) ? L.T("ambient.type_series") : L.T("ambient.type_movie")))
            .ToList();
        _settingsView.BindState(
            st.Settings,
            st.TraktSession,
            st.SimklSession,
            _trakt.IsConfigured,
            _simkl.IsConfigured,
            !string.IsNullOrWhiteSpace(NuvioBuildConfig.AnimeSkipClientId),
            availableCatalogs,
            keepFocusIndex: preservePosition ?? (_activeScreen == ActiveScreen.Settings),
            lanServerState: _lanServer.GetStateSnapshot(),
            debridKeys: st.DebridKeys,
            premiumizeAuthConfigured: !string.IsNullOrWhiteSpace(NuvioBuildConfig.PremiumizeClientId),
            mdbListSession: st.MdbListSession,
            mdbListConfigured: _mdbList.IsConfigured,
            mdbListEnvApiKeyConfigured: !string.IsNullOrWhiteSpace(NuvioBuildConfig.MdbListApiKey),
            mdbListLists: st.MdbListLists,
            traktStats: st.TraktStats);
    }

    private async Task StartDebridDeviceAuthFlowAsync(string providerId)
    {
        var norm = (providerId ?? string.Empty).Trim().ToLowerInvariant();
        string displayName = norm == "torbox" ? "TorBox" : norm == "premiumize" ? "Premiumize" : (string.IsNullOrWhiteSpace(norm) ? "Debrid" : norm);

        if (norm == "premiumize" && string.IsNullOrWhiteSpace(NuvioBuildConfig.PremiumizeClientId))
        {
            _settingsView.SetStatus("Configure NuvioPremiumizeClientId ou sincronize pela Conta Nuvio.");
            return;
        }

        CancelTrackingAuthFlow();
        var cts = new CancellationTokenSource();
        _trackingAuthCts = cts;
        var ct = cts.Token;

        UiThreadDispatcher.Post(() => _trackingAuthModal.OpenLoading(displayName));
        try
        {
            var session = await _debrid.StartDeviceAuthAsync(norm, NuvioBuildConfig.PremiumizeClientId, ct).ConfigureAwait(false);
            if (session is null)
            {
                UiThreadDispatcher.Post(() =>
                {
                    _trackingAuthModal.Close(notifyCancel: false);
                    _settingsView.SetStatus($"Falha ao iniciar pareamento com {displayName}.");
                    FocusManager.Instance.SetCurrentFocusView(_settingsView.GetResumeFocusView() ?? _nuvioTopPill);
                });
                return;
            }

            UiThreadDispatcher.Post(() =>
                _trackingAuthModal.ShowCode(displayName, session.FriendlyVerificationUrl, session.UserCode, session.VerificationUrl));

            int intervalSec = Math.Max(3, session.IntervalSeconds);
            var deadline = DateTimeOffset.UtcNow.AddMinutes(10);
            while (!ct.IsCancellationRequested && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromSeconds(intervalSec), ct).ConfigureAwait(false);
                var poll = await _debrid.PollDeviceAuthAsync(norm, session.DeviceCode, NuvioBuildConfig.PremiumizeClientId, ct).ConfigureAwait(false);
                if (poll.Status == DebridDeviceAuthPollStatus.Authorized && !string.IsNullOrWhiteSpace(poll.AccessToken))
                {
                    var token = poll.AccessToken!.Trim();
                    _store.Update(s => s with
                    {
                        DebridKeys = norm == "torbox"
                            ? s.DebridKeys with { TorboxApiKey = token }
                            : s.DebridKeys with { PremiumizeApiKey = token }
                    });
                    _debrid.ClearResolvedCache();
                    PushProviderCredentialsInBackground();
                    NuvioDiagnosticsLog.Write("DEBRID", $"{displayName} conectado via Device Code/QR.");
                    UiThreadDispatcher.Post(() =>
                    {
                        _trackingAuthModal.Close(notifyCancel: false);
                        RefreshAccountView();
                        BindSettingsViewState(preservePosition: true);
                        _settingsView.SetStatus($"{displayName} conectado e sincronizado!");
                        FocusManager.Instance.SetCurrentFocusView(_settingsView.GetResumeFocusView() ?? _nuvioTopPill);
                    });
                    return;
                }
                if (poll.Status is DebridDeviceAuthPollStatus.Expired or DebridDeviceAuthPollStatus.Failed)
                {
                    UiThreadDispatcher.Post(() =>
                    {
                        _trackingAuthModal.Close(notifyCancel: false);
                        _settingsView.SetStatus($"{displayName}: {poll.ErrorMessage ?? "autorização expirada."}");
                        FocusManager.Instance.SetCurrentFocusView(_settingsView.GetResumeFocusView() ?? _nuvioTopPill);
                    });
                    return;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            UiThreadDispatcher.Post(() =>
            {
                _trackingAuthModal.Close(notifyCancel: false);
                _settingsView.SetStatus($"Erro {displayName}: {ex.Message}");
                FocusManager.Instance.SetCurrentFocusView(_settingsView.GetResumeFocusView() ?? _nuvioTopPill);
            });
        }
    }

    private void DisconnectDebridProvider(string providerId)
    {
        var norm = (providerId ?? string.Empty).Trim().ToLowerInvariant();
        _store.UpdateDeferred(s => s with
        {
            DebridKeys = norm switch
            {
                "torbox" => s.DebridKeys with { TorboxApiKey = string.Empty },
                "premiumize" => s.DebridKeys with { PremiumizeApiKey = string.Empty },
                "realdebrid" => s.DebridKeys with { RealDebridApiKey = string.Empty },
                _ => s.DebridKeys
            }
        });
        _debrid.ClearResolvedCache();
        PushProviderCredentialsInBackground();
        RefreshAccountView();
        BindSettingsViewState(preservePosition: true);
        _settingsView.SetStatus($"Provedor {norm} desconectado.");
    }

    private async Task TestDebridProviderAsync(string providerId)
    {
        var norm = (providerId ?? string.Empty).Trim().ToLowerInvariant();
        var key = _store.Current.DebridKeys.ApiKeyFor(norm);
        if (string.IsNullOrWhiteSpace(key))
        {
            UiThreadDispatcher.Post(() => _settingsView.SetStatus($"Nenhuma chave configurada para {norm}."));
            return;
        }

        UiThreadDispatcher.Post(() => _settingsView.SetStatus($"Validando conta {norm}..."));
        var (valid, summary) = await _debrid.ValidateProviderKeyAsync(norm, key).ConfigureAwait(false);
        NuvioDiagnosticsLog.Write("DEBRID", $"Validação {norm}: ok={valid} · {summary}");
        UiThreadDispatcher.Post(() => _settingsView.SetStatus(valid ? $"OK: {summary}" : $"Falha: {summary}"));
    }

    public async Task<(bool Ok, string Message)> SaveDebridApiKeyFromLanAsync(string providerId, string apiKey)
    {
        var norm = (providerId ?? string.Empty).Trim().ToLowerInvariant();
        if (norm is not ("torbox" or "premiumize" or "realdebrid" or "real-debrid"))
        {
            return (false, "Provedor inválido. Use realdebrid, torbox ou premiumize.");
        }
        if (norm == "real-debrid") norm = "realdebrid";

        var trimmed = (apiKey ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            _store.UpdateDeferred(s => s with
            {
                DebridKeys = norm switch
                {
                    "torbox" => s.DebridKeys with { TorboxApiKey = string.Empty },
                    "premiumize" => s.DebridKeys with { PremiumizeApiKey = string.Empty },
                    _ => s.DebridKeys with { RealDebridApiKey = string.Empty }
                }
            });
            _debrid.ClearResolvedCache();
            PushProviderCredentialsInBackground();
            UiThreadDispatcher.Post(() =>
            {
                RefreshAccountView();
                BindSettingsViewState();
                _settingsView.SetStatus($"Chave {norm} removida via LAN.");
            });
            return (true, $"Chave {norm} removida e sincronizada.");
        }

        var (valid, summary) = await _debrid.ValidateProviderKeyAsync(norm, trimmed).ConfigureAwait(false);
        if (!valid)
        {
            return (false, summary);
        }

        _store.UpdateDeferred(s => s with
        {
            DebridKeys = norm switch
            {
                "torbox" => s.DebridKeys with { TorboxApiKey = trimmed },
                "premiumize" => s.DebridKeys with { PremiumizeApiKey = trimmed },
                _ => s.DebridKeys with { RealDebridApiKey = trimmed }
            },
            Settings = s.Settings with { DebridEnabled = true }
        });
        _debrid.ClearResolvedCache();
        PushProviderCredentialsInBackground();
        SchedulePushProfileSettingsBlob();
        NuvioDiagnosticsLog.Write("DEBRID", $"{summary} salvo via LAN.");
        UiThreadDispatcher.Post(() =>
        {
            RefreshAccountView();
            BindSettingsViewState();
            _settingsView.SetStatus($"{summary} conectado via LAN!");
        });
        return (true, $"{summary} conectado e sincronizado!");
    }

    private void CancelTrackingAuthFlow()
    {
        var prev = Interlocked.Exchange(ref _trackingAuthCts, null);
        try { prev?.Cancel(); prev?.Dispose(); } catch { }
    }

    private async Task StartTraktAuthFlowAsync()
    {
        if (!_trakt.IsConfigured)
        {
            _settingsView.SetStatus("Configure NuvioTraktClientId em local.tizen.props.");
            return;
        }

        CancelTrackingAuthFlow();
        var cts = new CancellationTokenSource();
        _trackingAuthCts = cts;
        var ct = cts.Token;

        UiThreadDispatcher.Post(() => _trackingAuthModal.OpenLoading("Trakt"));
        try
        {
            var codeInfo = await _trakt.RequestDeviceCodeAsync(ct).ConfigureAwait(false);
            if (codeInfo is null)
            {
                UiThreadDispatcher.Post(() =>
                {
                    _trackingAuthModal.Close(notifyCancel: false);
                    _settingsView.SetStatus("Falha ao iniciar pareamento com o Trakt.");
                    FocusManager.Instance.SetCurrentFocusView(_settingsView.GetPrimaryFocusView() ?? _nuvioTopPill);
                });
                return;
            }

            UiThreadDispatcher.Post(() =>
                _trackingAuthModal.ShowCode("Trakt", codeInfo.VerificationUrl, codeInfo.UserCode, codeInfo.VerificationUrl));

            int intervalSec = Math.Max(5, codeInfo.PollIntervalSeconds);
            var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, codeInfo.ExpiresInSeconds));
            while (!ct.IsCancellationRequested && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromSeconds(intervalSec), ct).ConfigureAwait(false);
                var poll = await _trakt.PollDeviceTokenAsync(codeInfo.DeviceCode, ct).ConfigureAwait(false);
                if (poll.Status == "approved" && poll.Session is not null)
                {
                    _store.Update(s => s with { TraktSession = poll.Session });
                    NuvioDiagnosticsLog.Write("SYNC", $"Trakt conectado como @{poll.Session.Username}");
                    UiThreadDispatcher.Post(() =>
                    {
                        _trackingAuthModal.Close(notifyCancel: false);
                        BindSettingsViewState();
                        _settingsView.SetStatus($"Trakt conectado (@{poll.Session.Username}). Sincronizando...");
                        FocusManager.Instance.SetCurrentFocusView(_settingsView.GetPrimaryFocusView() ?? _nuvioTopPill);
                    });
                    await SyncTraktNowAsync(showToast: true).ConfigureAwait(false);
                    return;
                }
                if (poll.Status == "slow_down")
                {
                    intervalSec = Math.Min(15, intervalSec + 2);
                }
                else if (poll.Status is "expired" or "denied" or "failed")
                {
                    UiThreadDispatcher.Post(() =>
                    {
                        _trackingAuthModal.Close(notifyCancel: false);
                        _settingsView.SetStatus($"Trakt não autorizado ({poll.Status}).");
                        FocusManager.Instance.SetCurrentFocusView(_settingsView.GetPrimaryFocusView() ?? _nuvioTopPill);
                    });
                    return;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            UiThreadDispatcher.Post(() =>
            {
                _trackingAuthModal.Close(notifyCancel: false);
                _settingsView.SetStatus($"Erro Trakt: {ex.Message}");
                FocusManager.Instance.SetCurrentFocusView(_settingsView.GetPrimaryFocusView() ?? _nuvioTopPill);
            });
        }
    }

    private async Task StartSimklAuthFlowAsync()
    {
        if (!_simkl.IsConfigured)
        {
            NuvioDiagnosticsLog.Write("SYNC", "Simkl Connect: NuvioSimklClientId não configurado no build (local.tizen.props).");
            _settingsView.SetStatus("Configure NuvioSimklClientId em local.tizen.props.");
            return;
        }

        CancelTrackingAuthFlow();
        var cts = new CancellationTokenSource();
        _trackingAuthCts = cts;
        var ct = cts.Token;

        NuvioDiagnosticsLog.Write("SYNC", "Simkl Connect: iniciando fluxo PIN...");
        UiThreadDispatcher.Post(() => _trackingAuthModal.OpenLoading("Simkl"));
        try
        {
            var pinInfo = await _simkl.StartPinAuthAsync(ct).ConfigureAwait(false);
            if (pinInfo is null)
            {
                NuvioDiagnosticsLog.Write("SYNC", "Simkl Connect: StartPinAuthAsync retornou null.");
                UiThreadDispatcher.Post(() =>
                {
                    _trackingAuthModal.Close(notifyCancel: false);
                    _settingsView.SetStatus("Falha ao gerar PIN do Simkl.");
                    FocusManager.Instance.SetCurrentFocusView(_settingsView.GetPrimaryFocusView() ?? _nuvioTopPill);
                });
                return;
            }

            string qrUrl = !string.IsNullOrWhiteSpace(pinInfo.VerificationUriComplete)
                ? pinInfo.VerificationUriComplete!
                : $"{pinInfo.VerificationUrl.TrimEnd('/')}?user_code={Uri.EscapeDataString(pinInfo.UserCode)}";
            UiThreadDispatcher.Post(() =>
                _trackingAuthModal.ShowCode("Simkl", pinInfo.VerificationUrl, pinInfo.UserCode, qrUrl));

            int intervalSec = Math.Max(5, pinInfo.PollIntervalSeconds);
            var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, pinInfo.ExpiresInSeconds));
            while (!ct.IsCancellationRequested && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromSeconds(intervalSec), ct).ConfigureAwait(false);
                var poll = await _simkl.PollPinAsync(pinInfo, ct).ConfigureAwait(false);
                if (poll.Status == "approved" && poll.Session is not null)
                {
                    _store.Update(s => s with { SimklSession = poll.Session });
                    NuvioDiagnosticsLog.Write("SYNC", $"Simkl conectado como @{poll.Session.Username}");
                    UiThreadDispatcher.Post(() =>
                    {
                        _trackingAuthModal.Close(notifyCancel: false);
                        BindSettingsViewState();
                        _settingsView.SetStatus($"Simkl conectado (@{poll.Session.Username}). Sincronizando...");
                        FocusManager.Instance.SetCurrentFocusView(_settingsView.GetPrimaryFocusView() ?? _nuvioTopPill);
                    });
                    await SyncSimklNowAsync(showToast: true).ConfigureAwait(false);
                    return;
                }
                if (poll.Status == "slow_down")
                {
                    intervalSec = Math.Min(15, intervalSec + 2);
                }
                else if (poll.Status is "expired" or "denied" or "failed")
                {
                    NuvioDiagnosticsLog.Write("SYNC", $"Simkl Connect encerrado: status={poll.Status} err={poll.ErrorMessage}");
                    UiThreadDispatcher.Post(() =>
                    {
                        _trackingAuthModal.Close(notifyCancel: false);
                        _settingsView.SetStatus($"Simkl não autorizado ({poll.ErrorMessage ?? poll.Status}).");
                        FocusManager.Instance.SetCurrentFocusView(_settingsView.GetPrimaryFocusView() ?? _nuvioTopPill);
                    });
                    return;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            NuvioDiagnosticsLog.Write("SYNC", $"Simkl Connect exceção: {ex.GetType().Name}: {ex.Message}");
            UiThreadDispatcher.Post(() =>
            {
                _trackingAuthModal.Close(notifyCancel: false);
                _settingsView.SetStatus($"Erro Simkl: {ex.Message}");
                FocusManager.Instance.SetCurrentFocusView(_settingsView.GetPrimaryFocusView() ?? _nuvioTopPill);
            });
        }
    }

    private async Task SyncTraktNowAsync(bool showToast)
    {
        var session = await _trakt.EnsureValidSessionAsync(_store.Current.TraktSession).ConfigureAwait(false);
        if (session is null || !session.IsAuthenticated) return;
        if (!ReferenceEquals(session, _store.Current.TraktSession))
        {
            _store.Update(s => s with { TraktSession = session });
        }

        var snapTask = _trakt.PullSyncSnapshotAsync(session);
        var listsTask = _trakt.PullUserListsAsync(session);
        var statsTask = _trakt.GetUserStatsAsync(session);
        await Task.WhenAll(snapTask, listsTask, statsTask).ConfigureAwait(false);
        var (addedWatched, addedLib, addedPb) = MergeTrackingSnapshot(snapTask.Result);
        var traktLists = listsTask.Result;
        var traktStats = statsTask.Result;
        _store.UpdateDeferred(s => s with
        {
            TraktLists = traktLists,
            TraktStats = traktStats ?? s.TraktStats
        });
        NuvioDiagnosticsLog.Write("SYNC", $"Trakt sync: +{addedWatched} assistidos, +{addedLib} biblioteca, +{addedPb} em andamento, {traktLists.Count} listas");
        if (addedPb > 0 || addedWatched > 0) _ = EnrichContinueWatchingMetadataAsync();
        if (showToast || addedPb > 0 || addedWatched > 0 || addedLib > 0 || traktLists.Count > 0)
        {
            UiThreadDispatcher.Post(() =>
            {
                PushHomeDataToUi(_loadedManifests.Count);
                RefreshLibraryView();
                if (showToast || _activeScreen == ActiveScreen.Settings) BindSettingsViewState();
                if (showToast)
                {
                    _settingsView.SetStatus($"Trakt sincronizado: +{addedWatched} assistidos, +{addedLib} biblioteca, +{addedPb} em andamento, {traktLists.Count} listas.");
                }
            });
        }
    }

    private async Task SyncSimklNowAsync(bool showToast)
    {
        var session = _store.Current.SimklSession;
        if (session is null || !session.IsAuthenticated) return;

        var snap = await _simkl.PullSyncSnapshotAsync(session).ConfigureAwait(false);
        var (addedWatched, addedLib, addedPb) = MergeTrackingSnapshot(snap);
        if (snap.ExternalLists.Count > 0 || _store.Current.SimklLists.Count > 0)
        {
            _store.UpdateDeferred(s => s with { SimklLists = snap.ExternalLists });
        }
        NuvioDiagnosticsLog.Write("SYNC", $"Simkl sync: +{addedWatched} assistidos, +{addedLib} biblioteca, +{addedPb} em andamento, {snap.ExternalLists.Count} listas");
        if (addedPb > 0 || addedWatched > 0) _ = EnrichContinueWatchingMetadataAsync();
        if (showToast || addedPb > 0 || addedWatched > 0 || addedLib > 0 || snap.ExternalLists.Count > 0)
        {
            UiThreadDispatcher.Post(() =>
            {
                PushHomeDataToUi(_loadedManifests.Count);
                RefreshLibraryView();
                if (showToast)
                {
                    _settingsView.SetStatus($"Simkl sincronizado: +{addedWatched} assistidos, +{addedLib} biblioteca, +{addedPb} em andamento, {snap.ExternalLists.Count} listas.");
                }
            });
        }
    }

    private async Task DisconnectTraktAsync()
    {
        var cur = _store.Current.TraktSession;
        _store.Update(s => s with { TraktSession = null, TraktLists = new List<MdbListLibraryList>(), TraktStats = null });
        await _trakt.RevokeAsync(cur).ConfigureAwait(false);
        UiThreadDispatcher.Post(() =>
        {
            BindSettingsViewState();
            RefreshLibraryView();
            _settingsView.SetStatus("Trakt desconectado.");
        });
    }

    private Task DisconnectSimklAsync()
    {
        _store.Update(s => s with { SimklSession = null, SimklLists = new List<MdbListLibraryList>() });
        UiThreadDispatcher.Post(() =>
        {
            BindSettingsViewState();
            RefreshLibraryView();
            _settingsView.SetStatus("Simkl desconectado.");
        });
        return Task.CompletedTask;
    }

    private async Task StartMdbListAuthFlowAsync()
    {
        if (!_mdbList.IsConfigured)
        {
            NuvioDiagnosticsLog.Write("MDBLIST", "MDBList Connect: NuvioMdbListClientId não configurado no build (local.tizen.props).");
            _settingsView.SetStatus("Configure NuvioMdbListClientId em local.tizen.props ou sincronize sua API Key pela Conta Nuvio.");
            return;
        }

        CancelTrackingAuthFlow();
        var cts = new CancellationTokenSource();
        _trackingAuthCts = cts;
        var ct = cts.Token;

        NuvioDiagnosticsLog.Write("MDBLIST", "MDBList Connect: iniciando fluxo OAuth Device Code...");
        UiThreadDispatcher.Post(() => _trackingAuthModal.OpenLoading("MDBList"));
        try
        {
            var codeInfo = await _mdbList.RequestDeviceCodeAsync(ct).ConfigureAwait(false);
            if (codeInfo is null)
            {
                UiThreadDispatcher.Post(() =>
                {
                    _trackingAuthModal.Close(notifyCancel: false);
                    _settingsView.SetStatus("Falha ao iniciar pareamento com o MDBList.");
                    FocusManager.Instance.SetCurrentFocusView(_settingsView.GetPrimaryFocusView() ?? _nuvioTopPill);
                });
                return;
            }

            string qrUrl = !string.IsNullOrWhiteSpace(codeInfo.VerificationUriComplete)
                ? codeInfo.VerificationUriComplete
                : codeInfo.VerificationUrl;
            UiThreadDispatcher.Post(() =>
                _trackingAuthModal.ShowCode("MDBList", codeInfo.VerificationUrl, codeInfo.UserCode, qrUrl));

            int intervalSec = Math.Max(5, codeInfo.PollIntervalSeconds);
            var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, codeInfo.ExpiresInSeconds));
            while (!ct.IsCancellationRequested && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromSeconds(intervalSec), ct).ConfigureAwait(false);
                var poll = await _mdbList.PollDeviceTokenAsync(codeInfo.DeviceCode, ct).ConfigureAwait(false);
                if (poll.Status == "approved" && poll.Session is not null)
                {
                    _store.Update(s => s with { MdbListSession = poll.Session });
                    NuvioDiagnosticsLog.Write("MDBLIST", $"MDBList conectado como @{poll.Session.Username}");
                    UiThreadDispatcher.Post(() =>
                    {
                        _trackingAuthModal.Close(notifyCancel: false);
                        BindSettingsViewState();
                        _settingsView.SetStatus($"MDBList conectado (@{poll.Session.Username}). Sincronizando...");
                        FocusManager.Instance.SetCurrentFocusView(_settingsView.GetPrimaryFocusView() ?? _nuvioTopPill);
                    });
                    await SyncMdbListNowAsync(showToast: true).ConfigureAwait(false);
                    return;
                }
                if (poll.Status == "slow_down")
                {
                    intervalSec = Math.Min(30, intervalSec + 5);
                }
                else if (poll.Status is "expired" or "denied" or "failed")
                {
                    UiThreadDispatcher.Post(() =>
                    {
                        _trackingAuthModal.Close(notifyCancel: false);
                        _settingsView.SetStatus($"MDBList não autorizado ({poll.ErrorMessage ?? poll.Status}).");
                        FocusManager.Instance.SetCurrentFocusView(_settingsView.GetPrimaryFocusView() ?? _nuvioTopPill);
                    });
                    return;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            NuvioDiagnosticsLog.Write("MDBLIST", $"MDBList Connect exceção: {ex.GetType().Name}: {ex.Message}");
            UiThreadDispatcher.Post(() =>
            {
                _trackingAuthModal.Close(notifyCancel: false);
                _settingsView.SetStatus($"Erro MDBList: {ex.Message}");
                FocusManager.Instance.SetCurrentFocusView(_settingsView.GetPrimaryFocusView() ?? _nuvioTopPill);
            });
        }
    }

    private async Task SyncMdbListNowAsync(bool showToast)
    {
        var session = await _mdbList.EnsureValidSessionAsync(_store.Current.MdbListSession).ConfigureAwait(false);
        if (session is null || !session.IsAuthenticated) return;
        if (!ReferenceEquals(session, _store.Current.MdbListSession))
        {
            _store.Update(s => s with { MdbListSession = session });
        }

        var snap = await _mdbList.PullSyncSnapshotAsync(session).ConfigureAwait(false);
        var (addedWatched, addedLib, addedPb) = MergeTrackingSnapshot(snap);
        var lists = await _mdbList.PullUserListsAsync(session).ConfigureAwait(false);
        if (lists.Count > 0 || _store.Current.MdbListLists.Count > 0)
        {
            _store.UpdateDeferred(s => s with { MdbListLists = lists });
        }
        NuvioDiagnosticsLog.Write("MDBLIST", $"MDBList sync: +{addedWatched} assistidos, +{addedLib} biblioteca, +{addedPb} em andamento, {lists.Count} listas");
        if (addedPb > 0 || addedWatched > 0) _ = EnrichContinueWatchingMetadataAsync();
        if (showToast || addedPb > 0 || addedWatched > 0 || addedLib > 0 || lists.Count > 0)
        {
            UiThreadDispatcher.Post(() =>
            {
                PushHomeDataToUi(_loadedManifests.Count);
                RefreshLibraryView();
                if (showToast || _activeScreen == ActiveScreen.Settings) BindSettingsViewState();
                if (showToast)
                {
                    _settingsView.SetStatus($"MDBList sincronizado: +{addedWatched} assistidos, +{addedLib} biblioteca, +{addedPb} em andamento, {lists.Count} listas.");
                }
            });
        }
    }

    private async Task DisconnectMdbListAsync()
    {
        var cur = _store.Current.MdbListSession;
        _store.Update(s => s with { MdbListSession = null, MdbListLists = new List<MdbListLibraryList>() });
        _mdbList.ClearRatingsCache();
        await _mdbList.RevokeAsync(cur).ConfigureAwait(false);
        UiThreadDispatcher.Post(() =>
        {
            BindSettingsViewState();
            RefreshLibraryView();
            _settingsView.SetStatus("MDBList desconectado.");
        });
    }

    private async Task ClearMdbListPlaybackAsync(string contentId, string contentType, int? season, int? episode)
    {
        var st = _store.Current;
        if (st.MdbListSession is { IsAuthenticated: true } mdbSess)
        {
            try
            {
                var valid = await _mdbList.EnsureValidSessionAsync(mdbSess).ConfigureAwait(false);
                if (valid is not null)
                {
                    if (!ReferenceEquals(valid, mdbSess)) _store.Update(s => s with { MdbListSession = valid });
                    bool ok = await _mdbList.ClearPlaybackAsync(valid, contentId, contentType, season, episode).ConfigureAwait(false);
                    NuvioDiagnosticsLog.Write("MDBLIST", $"ClearPlayback {contentId} (S{season}E{episode}) -> {(ok ? "OK" : "FAIL")}");
                }
            }
            catch (Exception ex)
            {
                NuvioDiagnosticsLog.Write("MDBLIST", $"ClearPlayback exceção: {ex.Message}");
            }
        }

        if (st.TraktSession is { IsAuthenticated: true } traktSess)
        {
            try
            {
                var valid = await _trakt.EnsureValidSessionAsync(traktSess).ConfigureAwait(false);
                if (valid is not null)
                {
                    if (!ReferenceEquals(valid, traktSess)) _store.Update(s => s with { TraktSession = valid });
                    bool ok = await _trakt.ClearPlaybackAsync(valid, contentId, contentType, season, episode).ConfigureAwait(false);
                    NuvioDiagnosticsLog.Write("SYNC", $"Trakt ClearPlayback {contentId} (S{season}E{episode}) -> {(ok ? "OK" : "FAIL")}");
                }
            }
            catch { /* ignore */ }
        }

        if (st.SimklSession is { IsAuthenticated: true } simklSess)
        {
            try
            {
                bool ok = await _simkl.ClearPlaybackAsync(simklSess, contentId, contentType, season, episode).ConfigureAwait(false);
                NuvioDiagnosticsLog.Write("SYNC", $"Simkl ClearPlayback {contentId} (S{season}E{episode}) -> {(ok ? "OK" : "FAIL")}");
            }
            catch { /* ignore */ }
        }
    }

    public async Task<(bool Ok, string Message)> SaveMdbListApiKeyFromLanAsync(string apiKey)
    {
        var trimmed = (apiKey ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            _store.UpdateDeferred(s => s with { Settings = s.Settings with { MdbListApiKey = string.Empty } });
            _mdbList.ClearRatingsCache();
            PushProviderCredentialsInBackground();
            UiThreadDispatcher.Post(() =>
            {
                BindSettingsViewState();
                _homeView.SetMdbListHeroRatings(null, _store.Current.Settings);
                _settingsView.SetStatus("MDBList API Key removida.");
            });
            return (true, "API Key do MDBList removida.");
        }

        var (valid, username, isSupporter) = await _mdbList.ValidateApiKeyAsync(trimmed).ConfigureAwait(false);
        if (!valid)
        {
            return (false, "API Key do MDBList inválida. Verifique a chave em mdblist.com/preferences.");
        }

        _store.UpdateDeferred(s => s with { Settings = s.Settings with { MdbListApiKey = trimmed, MdbListEnabled = true } });
        _mdbList.ClearRatingsCache();
        PushProviderCredentialsInBackground();
        SchedulePushProfileSettingsBlob();
        UiThreadDispatcher.Post(() =>
        {
            BindSettingsViewState();
            _ = PrefetchHomeHeroMdbListRatingsAsync();
            _settingsView.SetStatus($"MDBList API Key validada{(string.IsNullOrWhiteSpace(username) ? "" : $" (@{username})")}.");
        });
        string tier = isSupporter ? " (Supporter)" : string.Empty;
        return (true, $"MDBList conectado via API Key{(string.IsNullOrWhiteSpace(username) ? "" : $" (@{username})")}{tier}.");
    }

    private async Task PrefetchHomeHeroMdbListRatingsAsync()
    {
        try
        {
            var state = _store.Current;
            var settings = state.Settings;
            if (!settings.MdbListEnabled || !settings.MdbListShowOnHero)
            {
                UiThreadDispatcher.Post(() => _homeView.SetMdbListHeroRatings(null, settings));
                return;
            }

            var mdbSess = state.MdbListSession;
            var apiKey = ResolveMdbListApiKey(settings);
            if (mdbSess is not { IsAuthenticated: true } && string.IsNullOrWhiteSpace(apiKey)) return;

            if (mdbSess is { IsAuthenticated: true })
            {
                var valid = await _mdbList.EnsureValidSessionAsync(mdbSess).ConfigureAwait(false);
                if (valid is not null && !ReferenceEquals(valid, mdbSess))
                {
                    _store.Update(s => s with { MdbListSession = valid });
                }
                mdbSess = valid;
            }

            var heroTargets = _currentCatalogRows
                .SelectMany(r => r.Items.Take(5))
                .Where(i => !string.IsNullOrWhiteSpace(i.Id))
                .GroupBy(i => i.Id, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .Take(20)
                .Select(i => (Id: i.Id, Type: string.IsNullOrWhiteSpace(i.Type) ? "movie" : i.Type))
                .ToList();
            if (heroTargets.Count == 0) return;

            var batch = await _mdbList.GetRatingsBatchAsync(heroTargets, mdbSess, apiKey).ConfigureAwait(false);
            if (batch.Count == 0) return;

            UiThreadDispatcher.Post(() => _homeView.SetMdbListHeroRatings(batch, _store.Current.Settings));
        }
        catch (Exception ex)
        {
            NuvioDiagnosticsLog.Write("MDBLIST", $"PrefetchHomeHeroMdbListRatings exceção: {ex.Message}");
        }
    }

    private async Task SendTrackingScrobbleAsync(string action, StreamPlaybackRequest req, double progressPercent)
    {
        var state = _store.Current;
        var contentId = !string.IsNullOrWhiteSpace(req.ContentId) ? req.ContentId! : string.Empty;
        var contentType = !string.IsNullOrWhiteSpace(req.ContentType) ? req.ContentType! : (req.Season is > 0 ? "series" : "movie");
        if (string.IsNullOrWhiteSpace(contentId)) return;

        if (state.Settings.TraktScrobbleEnabled && state.TraktSession is { IsAuthenticated: true } traktSess)
        {
            var valid = await _trakt.EnsureValidSessionAsync(traktSess).ConfigureAwait(false);
            if (valid is not null)
            {
                if (!ReferenceEquals(valid, traktSess)) _store.Update(s => s with { TraktSession = valid });
                bool ok = await _trakt.ScrobbleAsync(valid, action, contentId, contentType, req.Season, req.Episode, progressPercent).ConfigureAwait(false);
                if (ok) NuvioDiagnosticsLog.Write("SYNC", $"Trakt scrobble/{action} ({contentId} {progressPercent:0.0}%)");
            }
        }

        if (state.Settings.SimklScrobbleEnabled && state.SimklSession is { IsAuthenticated: true } simklSess)
        {
            bool ok = await _simkl.ScrobbleAsync(simklSess, action, contentId, contentType, req.Season, req.Episode, progressPercent).ConfigureAwait(false);
            if (ok) NuvioDiagnosticsLog.Write("SYNC", $"Simkl scrobble/{action} ({contentId} {progressPercent:0.0}%)");
        }

        if (state.Settings.MdbListScrobbleEnabled && state.MdbListSession is { IsAuthenticated: true } mdbSess)
        {
            var valid = await _mdbList.EnsureValidSessionAsync(mdbSess).ConfigureAwait(false);
            if (valid is not null)
            {
                if (!ReferenceEquals(valid, mdbSess)) _store.Update(s => s with { MdbListSession = valid });
                bool ok = await _mdbList.ScrobbleAsync(valid, action, contentId, contentType, req.Season, req.Episode, progressPercent).ConfigureAwait(false);
                if (ok) NuvioDiagnosticsLog.Write("MDBLIST", $"MDBList scrobble/{action} ({contentId} {progressPercent:0.0}%)");
            }
        }
    }

    private async Task PushTrackingWatchedAsync(string contentId, string contentType, int? season, int? episode, bool watched)
    {
        var state = _store.Current;
        if (state.TraktSession is { IsAuthenticated: true } traktSess)
        {
            var valid = await _trakt.EnsureValidSessionAsync(traktSess).ConfigureAwait(false);
            if (valid is not null)
            {
                await _trakt.SetWatchedAsync(valid, watched, contentId, contentType, season, episode).ConfigureAwait(false);
            }
        }
        if (state.SimklSession is { IsAuthenticated: true } simklSess)
        {
            await _simkl.SetWatchedAsync(simklSess, watched, contentId, contentType, season, episode).ConfigureAwait(false);
        }
        if (state.MdbListSession is { IsAuthenticated: true } mdbSess)
        {
            var valid = await _mdbList.EnsureValidSessionAsync(mdbSess).ConfigureAwait(false);
            if (valid is not null)
            {
                if (!ReferenceEquals(valid, mdbSess)) _store.Update(s => s with { MdbListSession = valid });
                await _mdbList.SetWatchedAsync(valid, watched, contentId, contentType, season, episode).ConfigureAwait(false);
            }
        }
    }

    private async Task PushTrackingWatchlistAsync(string contentId, string contentType, bool add)
    {
        var state = _store.Current;
        if (state.TraktSession is { IsAuthenticated: true } traktSess)
        {
            var valid = await _trakt.EnsureValidSessionAsync(traktSess).ConfigureAwait(false);
            if (valid is not null)
            {
                await _trakt.SetWatchlistAsync(valid, add, contentId, contentType).ConfigureAwait(false);
            }
        }
        if (state.SimklSession is { IsAuthenticated: true } simklSess)
        {
            await _simkl.SetWatchlistAsync(simklSess, add, contentId, contentType).ConfigureAwait(false);
        }
        if (state.MdbListSession is { IsAuthenticated: true } mdbSess)
        {
            var valid = await _mdbList.EnsureValidSessionAsync(mdbSess).ConfigureAwait(false);
            if (valid is not null)
            {
                if (!ReferenceEquals(valid, mdbSess)) _store.Update(s => s with { MdbListSession = valid });
                await _mdbList.SetWatchlistAsync(valid, add, contentId, contentType).ConfigureAwait(false);
            }
        }
    }
}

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

    public void TriggerRemoteSearch(string query)
    {
        ShowSection(ActiveScreen.Search, moveFocusToContent: false);
        _searchView.SetQueryText(query);
        _ = ExecuteSearchAsync(query);
    }

    public bool HandleBackKey()
    {
        if (_trackingAuthModal.IsOpen)
        {
            _trackingAuthModal.Close(notifyCancel: true);
            return true;
        }

        if (_exitDialog.IsOpen)
        {
            _exitDialog.Close(notifyCancel: true);
            return true;
        }

        if (_actionMenu.IsOpen)
        {
            _actionMenu.Close(notifyCaller: true);
            return true;
        }

        if (_posterOptions.Visibility)
        {
            _posterOptions.Dismiss();
            return true;
        }

        if (_player.IsInPlaybackMode)
        {
            if (_watchPartyPanel.IsOpen)
            {
                _watchPartyPanel.Close();
                return true;
            }
            if (_playerOverlay.HandleBackKey())
            {
                return true;
            }
            // Cancel any pending Debrid resolution or failover batch BEFORE stopping so Back exits immediately!
            _isFailoverBatchActive = false;
            _streamCts?.Cancel();
            Interlocked.Increment(ref _playbackGeneration);
            _ = _player.StopAsync();
            return true;
        }

        if (_profilePicker.Visibility)
        {
            if (_profilePicker.IsLoadingSelection) return true;
            _profilePicker.Dismiss(() => RevealDashboardAndShowSection(ActiveScreen.Home));
            return true;
        }

        if (_welcomeLogin.Visibility)
        {
            _welcomeLogin.Dismiss(() => RevealDashboardAndShowSection(ActiveScreen.Home));
            return true;
        }

        if (_streamPopup.IsOpen)
        {
            _streamPopup.Close(notifyCaller: true);
            return true;
        }

        if (_nuvioSidebar.IsOpen)
        {
            _nuvioSidebar.Close();
            return true;
        }

        if (_activeScreen == ActiveScreen.PersonDetail)
        {
            if (_personDetailView.HandleBackKey())
            {
                return true;
            }
            NavigateBackFromPersonDetail();
            return true;
        }

        if (_activeScreen == ActiveScreen.Detail)
        {
            NavigateBackFromDetail();
            return true;
        }

        if (_activeScreen == ActiveScreen.SeeAll)
        {
            NavigateBackFromSeeAll();
            return true;
        }

        if (_activeScreen == ActiveScreen.Collections && _collectionsView.HandleBackKey())
        {
            return true;
        }

        if (_activeScreen == ActiveScreen.Settings && _settingsView.HandleBackKey())
        {
            return true;
        }

        if (_activeScreen is ActiveScreen.Diagnostics or ActiveScreen.Account or ActiveScreen.Addons)
        {
            ShowSection(ActiveScreen.Settings, moveFocusToContent: true, preserveScrollPosition: true);
            return true;
        }

        if (_activeScreen != ActiveScreen.Home)
        {
            ShowSection(ActiveScreen.Home, moveFocusToContent: true);
            return true;
        }

        // Na Home com trailer inline tocando/carregando no destaque: Voltar encerra o trailer e restaura a capa
        if (_homeView.IsInlineTrailerActiveOrLoading || _player.IsInlineTrailerPlaying)
        {
            StopInlineHeroTrailer();
            return true;
        }

        // Na Home rolada abaixo do destaque: Voltar retorna suavemente ao topo (Destaque)
        if (_homeView.ScrollBackToTopIfScrolled())
        {
            return true;
        }

        // On Home (with sidebar closed): open frosted-glass Nuvio TV exit dialog
        _focusBeforeExitDialog = FocusManager.Instance.GetCurrentFocusView();
        _homeView.SetAutoRotatePaused(true);
        _exitDialog.Open();
        return true;
    }

    public bool HandleAmbientKeyIntercept(int keyCode, bool isDown, bool isUp)
    {
        bool consumed = _ambientIdleGuard.ConsumeKeyEvent(keyCode, isDown, isUp, Environment.TickCount64, out bool dismissedNow);
        if (dismissedNow)
        {
            _ambientOverlay.Dismiss();
            _homeView.SetAutoRotatePaused(false);
        }
        return consumed;
    }

    private bool IsAmbientModeAllowed() =>
        !_player.IsInPlaybackMode &&
        !_player.IsInlineTrailerPlaying &&
        !_homeView.IsInlineTrailerActiveOrLoading &&
        !_splashOverlay.Visibility &&
        !_profilePicker.Visibility &&
        !_welcomeLogin.Visibility &&
        !_exitDialog.IsOpen &&
        !_trackingAuthModal.IsOpen;

    private void TryEnterAmbientMode(bool manualTrigger)
    {
        if (_ambientOverlay.IsShowing) return;
        if (!manualTrigger && !IsAmbientModeAllowed()) return;

        var slides = AmbientSlideBuilder.BuildSlides(
            _currentCatalogRows,
            _store.Current.Settings.AmbientModeCatalogKeys,
            _homeView.HeroSpotlights,
            _enrichedHomeItems,
            maxSlides: 30);

        if (slides.Count == 0)
        {
            if (manualTrigger)
            {
                _settingsView.SetStatus("Aguardando catálogos carregarem para iniciar o Modo Ambiente.");
            }
            return;
        }

        StopInlineHeroTrailer();
        _homeView.SetAutoRotatePaused(true);
        _ambientIdleGuard.Show();
        _ambientOverlay.Open(slides);
    }

    public void DismissAmbientModeIfShowing()
    {
        if (!_ambientOverlay.IsShowing && !_ambientIdleGuard.IsShowing) return;
        _ambientIdleGuard.Dismiss(Environment.TickCount64);
        _ambientOverlay.Dismiss();
        _homeView.SetAutoRotatePaused(false);
    }

    public void RecordRemoteKey(RemoteKeyRecord record)
    {
        _recentKeys.Insert(0, record);
        if (_recentKeys.Count > 12)
        {
            _recentKeys.RemoveAt(_recentKeys.Count - 1);
        }
        _diagView.UpdateKeys(_recentKeys);
    }

    public void ReplaySplash()
    {
        if (_player.IsInPlaybackMode)
        {
            _ = _player.StopAsync();
        }
        PlayInitialSplash();
    }

    public bool DismissSplashIfVisible()
    {
        if (_splashOverlay.Visibility)
        {
            DismissSplash();
            return true;
        }
        return false;
    }

    public void ShowHudIfPlaying()
    {
        if (_player.IsInPlaybackMode)
        {
            _playerOverlay.ShowHud();
        }
    }

    private void OpenSeeAll(CatalogRowData row)
    {
        StopInlineHeroTrailer();
        _originBeforeSeeAll = _activeScreen is ActiveScreen.Series or ActiveScreen.Movies ? _activeScreen : ActiveScreen.Home;
        _activeScreen = ActiveScreen.SeeAll;
        UpdateTopBarVisibilityForScreen();
        SetOnlyVisible(_seeAllView);
        var latestRow = _currentCatalogRows.FirstOrDefault(r => string.Equals(r.Key, row.Key, StringComparison.OrdinalIgnoreCase)) ?? row;
        _seeAllView.BindCatalog(latestRow);
        _ = EnrichSeeAllItemsAsync(latestRow.Items);
    }

    private void OpenDiagnosticsScreen()
    {
        _activeScreen = ActiveScreen.Diagnostics;
        UpdateTopBarVisibilityForScreen();
        SetOnlyVisible(_diagView);
        _diagView.UpdateLanState(_lanServer.GetStateSnapshot());
        FocusManager.Instance.SetCurrentFocusView(_diagView.GetPrimaryFocusView());
    }

    private void NavigateBackFromSeeAll() => ShowSection(_originBeforeSeeAll, moveFocusToContent: true, preserveScrollPosition: true);

    private void PushNavBackEntry(NavBackEntry entry)
    {
        // Evita duplicar exatamente a mesma tela/ID no topo da pilha e mantém profundidade máxima enxuta (16)
        if (_navBackStack.Count > 0)
        {
            var top = _navBackStack.Peek();
            if (top.Screen == entry.Screen &&
                top.Screen == ActiveScreen.Detail &&
                top.Meta is not null && entry.Meta is not null &&
                string.Equals(top.Meta.Id, entry.Meta.Id, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            if (top.Screen == entry.Screen &&
                top.Screen == ActiveScreen.PersonDetail &&
                top.PersonMember is not null && entry.PersonMember is not null &&
                string.Equals(top.PersonMember.Name, entry.PersonMember.Name, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }
        if (_navBackStack.Count >= 16)
        {
            var kept = _navBackStack.Take(15).Reverse().ToList();
            _navBackStack.Clear();
            foreach (var k in kept) _navBackStack.Push(k);
        }
        _navBackStack.Push(entry);
    }

    private void RestoreNavBackEntry(NavBackEntry entry, bool comingFromDetail)
    {
        if (entry.Screen == ActiveScreen.Detail && entry.Meta is not null)
        {
            _currentMeta = entry.Meta;
            _activeScreen = ActiveScreen.Detail;
            UpdateTopBarVisibilityForScreen();
            SetOnlyVisible(_detailView);
            BindDetailToCurrentMeta(preservePosition: false);
            var target = ResolveRestorableFocus(entry.FocusView) ?? _detailView.GetResumeFocusView() ?? _detailView.GetPrimaryFocusView();
            if (target is not null)
            {
                FocusManager.Instance.SetCurrentFocusView(target);
            }
            return;
        }

        if (entry.Screen == ActiveScreen.PersonDetail)
        {
            bool samePerson = _currentPersonMember is not null && entry.PersonMember is not null &&
                              string.Equals(_currentPersonMember.Name, entry.PersonMember.Name, StringComparison.OrdinalIgnoreCase);
            _currentPersonMember = entry.PersonMember;
            _currentPersonDetail = entry.Person;
            _activeScreen = ActiveScreen.PersonDetail;
            UpdateTopBarVisibilityForScreen();

            void FinalizePersonRestore()
            {
                if (_activeScreen != ActiveScreen.PersonDetail) return;
                SetOnlyVisible(_personDetailView);
                if (!samePerson && entry.Person is not null)
                {
                    _personDetailView.BindPerson(entry.Person);
                }
                var target = ResolveRestorableFocus(entry.FocusView) ?? _personDetailView.GetPrimaryFocusView();
                if (target is not null) FocusManager.Instance.SetCurrentFocusView(target);
            }

            if (comingFromDetail)
            {
                _personDetailView.Show();
                _detailView.RaiseToTop();
                _detailView.PlayExitCrossfadeAndHide(FinalizePersonRestore);
            }
            else
            {
                FinalizePersonRestore();
            }
            return;
        }

        // Retorno limpo para tela raiz/catálogo (Home, Series, Movies, Search, Library, SeeAll, etc.)
        var targetSection = entry.Screen;
        if (comingFromDetail)
        {
            var originView = ResolveSectionView(targetSection);
            originView?.Show();
            _detailView.RaiseToTop();
            _activeScreen = targetSection;
            UpdateTopBarVisibilityForScreen();
            _detailView.PlayExitCrossfadeAndHide(() =>
            {
                if (_activeScreen == targetSection)
                {
                    ShowSection(targetSection, moveFocusToContent: true, preserveScrollPosition: true);
                }
            });
        }
        else
        {
            ShowSection(targetSection, moveFocusToContent: true, preserveScrollPosition: true);
        }
    }

    private void NavigateBackFromPersonDetail()
    {
        _personCts?.Cancel();
        if (_navBackStack.Count > 0)
        {
            var prev = _navBackStack.Pop();
            RestoreNavBackEntry(prev, comingFromDetail: false);
            return;
        }

        if (_currentMeta is not null && _originBeforeDetail != ActiveScreen.PersonDetail)
        {
            _activeScreen = ActiveScreen.Detail;
            UpdateTopBarVisibilityForScreen();
            SetOnlyVisible(_detailView);
            var target = ResolveRestorableFocus(_focusBeforePerson) ?? _detailView.GetPrimaryFocusView();
            _focusBeforePerson = null;
            if (target is not null)
            {
                FocusManager.Instance.SetCurrentFocusView(target);
            }
        }
        else
        {
            var fallback = _originBeforeDetail == ActiveScreen.PersonDetail ? ActiveScreen.Home : _originBeforeDetail;
            ShowSection(fallback, moveFocusToContent: true, preserveScrollPosition: true);
        }
    }

    private void NavigateBackFromDetail()
    {
        _detailCts?.Cancel();
        if (_navBackStack.Count > 0)
        {
            var prev = _navBackStack.Pop();
            RestoreNavBackEntry(prev, comingFromDetail: true);
            return;
        }

        // Fallback seguro (pilha vazia): revela a tela de origem (nunca PersonDetail em loop!)
        var targetSection = _originBeforeDetail == ActiveScreen.PersonDetail ? ActiveScreen.Home : _originBeforeDetail;
        var originView = ResolveSectionView(targetSection);
        originView?.Show();
        _detailView.RaiseToTop();
        _activeScreen = targetSection;
        UpdateTopBarVisibilityForScreen();
        _detailView.PlayExitCrossfadeAndHide(() =>
        {
            if (_activeScreen == targetSection)
            {
                ShowSection(targetSection, moveFocusToContent: true, preserveScrollPosition: true);
            }
        });
    }

    private View? ResolveSectionView(ActiveScreen screen) => screen switch
    {
        ActiveScreen.Home or ActiveScreen.Series or ActiveScreen.Movies => _homeView,
        ActiveScreen.Discover => _discoverView,
        ActiveScreen.Collections => _collectionsView,
        ActiveScreen.Search => _searchView,
        ActiveScreen.Library => _libraryView,
        ActiveScreen.Calendar => _calendarView,
        ActiveScreen.WatchParty => _watchPartyView,
        ActiveScreen.SeeAll => _seeAllView,
        ActiveScreen.PersonDetail => _personDetailView,
        _ => _homeView
    };

    private void OnUserSettingsChanged(AppUserSettings next)
    {
        var prev = _store.Current.Settings;
        var prevLang = prev.AppLanguage;
        _store.UpdateDeferred(p => p with { Settings = next });
        SchedulePushProfileSettingsBlob();
        if (!string.Equals(prev.MdbListApiKey, next.MdbListApiKey, StringComparison.Ordinal) ||
            !string.Equals(prev.AnimeSkipClientId, next.AnimeSkipClientId, StringComparison.Ordinal))
        {
            PushProviderCredentialsInBackground();
        }
        NuvioThemeTokens.ApplyAccentTheme(next.AccentTheme);
        if (!string.Equals(prevLang, next.AppLanguage, StringComparison.OrdinalIgnoreCase))
        {
            L.SetLanguage(next.AppLanguage);
            _nuvioSidebar.RefreshLocalizedLabels();
            UpdateNuvioTopPillLabel();
        }
        bool mdbListVisualChanged =
            prev.MdbListEnabled != next.MdbListEnabled ||
            prev.MdbListShowOnHero != next.MdbListShowOnHero ||
            prev.MdbListShowImdb != next.MdbListShowImdb ||
            prev.MdbListShowTrakt != next.MdbListShowTrakt ||
            prev.MdbListShowTmdb != next.MdbListShowTmdb ||
            prev.MdbListShowTomatoes != next.MdbListShowTomatoes ||
            prev.MdbListShowAudience != next.MdbListShowAudience ||
            prev.MdbListShowLetterboxd != next.MdbListShowLetterboxd ||
            prev.MdbListShowMetacritic != next.MdbListShowMetacritic ||
            prev.MdbListShowMal != next.MdbListShowMal ||
            !prev.MdbListRatingOrder.SequenceEqual(next.MdbListRatingOrder, StringComparer.OrdinalIgnoreCase);
        if (mdbListVisualChanged)
        {
            _homeView.SetMdbListHeroRatings(null, next);
            if (next.MdbListEnabled && next.MdbListShowOnHero)
            {
                _ = PrefetchHomeHeroMdbListRatingsAsync();
            }
        }
        if (!prev.MdbListHiddenListKeys.SequenceEqual(next.MdbListHiddenListKeys, StringComparer.OrdinalIgnoreCase))
        {
            RefreshLibraryView();
        }
    }

    private void RevealDashboardAndShowSection(ActiveScreen section)
    {
        _dashboardContainer.Opacity = 1f;
        _dashboardContainer.Show();
        ShowSection(section, moveFocusToContent: true);

        // Next-tick focus assertion via rooted Timer so Tizen NUI ALWAYS moves focus onto the newly revealed dashboard
        try
        {
            _dashboardFocusTimer?.Stop();
            _dashboardFocusTimer?.Dispose();
        }
        catch { }

        var timer = new global::Tizen.NUI.Timer(80u);
        _dashboardFocusTimer = timer;
        timer.Tick += (_, _) =>
        {
            if (ReferenceEquals(_dashboardFocusTimer, timer)) _dashboardFocusTimer = null;
            try { timer.Stop(); timer.Dispose(); } catch { }

            if (!_dashboardContainer.Visibility || _player.IsInPlaybackMode ||
                _profilePicker.Visibility || _welcomeLogin.Visibility ||
                _nuvioSidebar.IsOpen || _exitDialog.IsOpen || _actionMenu.IsOpen || _streamPopup.IsOpen || _posterOptions.Visibility)
            {
                return false;
            }
            var target = GetActivePrimaryFocusView(_activeScreen) ?? _nuvioTopPill;
            if (target is not null)
            {
                FocusManager.Instance.SetCurrentFocusView(target);
            }
            return false;
        };
        timer.Start();
    }

    private void ShowSection(ActiveScreen section, bool moveFocusToContent, bool preserveScrollPosition = false)
    {
        StopInlineHeroTrailer();
        if (section is not (ActiveScreen.Detail or ActiveScreen.PersonDetail))
        {
            _navBackStack.Clear();
        }
        _activeScreen = section;
        UpdateTopBarVisibilityForScreen();
        UpdateNuvioTopPillLabel();

        switch (section)
        {
            case ActiveScreen.Home:
                _homeView.SetContentFilter("all");
                PushHomeDataToUi(_loadedManifests.Count);
                SetOnlyVisible(_homeView);
                break;
            case ActiveScreen.Series:
                _homeView.SetContentFilter("series");
                PushHomeDataToUi(_loadedManifests.Count);
                SetOnlyVisible(_homeView);
                break;
            case ActiveScreen.Movies:
                _homeView.SetContentFilter("movie");
                PushHomeDataToUi(_loadedManifests.Count);
                SetOnlyVisible(_homeView);
                break;
            case ActiveScreen.Search:
                SetOnlyVisible(_searchView);
                break;
            case ActiveScreen.Discover:
                SetOnlyVisible(_discoverView);
                _discoverView.EnsureInitialLoaded();
                break;
            case ActiveScreen.Collections:
                _collectionsView.BindCollections(_store.Current.Collections);
                SetOnlyVisible(_collectionsView);
                if (!_collectionsInitialLoaded && TmdbMetadataClient.CuratedCollectionPresets.Length > 0)
                {
                    _ = PreloadTmdbCollectionsAsync();
                }
                break;
            case ActiveScreen.Library:
                SetOnlyVisible(_libraryView);
                _libraryView.UpdateMdbListLists(GetCombinedExternalLibraryLists(_store.Current), _store.Current.Settings.MdbListHiddenListKeys, renderNow: false);
                _libraryView.UpdateItems(_store.Current.LibraryItems, renderNow: true);
                _libraryView.EnsureRendered();
                _ = RefreshLibraryInBackgroundAsync(force: false);
                break;
            case ActiveScreen.Calendar:
                SetOnlyVisible(_calendarView);
                OpenCalendarView(forceRefresh: false);
                break;
            case ActiveScreen.WatchParty:
                SetOnlyVisible(_watchPartyView);
                OpenWatchPartyView();
                break;
            case ActiveScreen.Addons:
                RefreshAddonsManagerView();
                SetOnlyVisible(_addonsManagerView);
                break;
            case ActiveScreen.Account:
                RefreshAccountView();
                SetOnlyVisible(_accountView);
                break;
            case ActiveScreen.Settings:
                BindSettingsViewState(preservePosition: preserveScrollPosition);
                SetOnlyVisible(_settingsView);
                break;
            case ActiveScreen.Diagnostics:
                SetOnlyVisible(_diagView);
                break;
        }

        // Re-sync top pill visibility AFTER _homeView filter/state is finalized
        UpdateTopBarVisibilityForScreen(animateIn: !_nuvioTopPillContainer.Visibility);
        SyncTopNavDownExit();

        if (moveFocusToContent &&
            _dashboardContainer.Visibility &&
            !_splashOverlay.Visibility &&
            !_player.IsInPlaybackMode &&
            !_posterOptions.Visibility &&
            !_actionMenu.IsOpen &&
            !_streamPopup.IsOpen &&
            !_profilePicker.Visibility &&
            !_welcomeLogin.Visibility &&
            !_nuvioSidebar.IsOpen &&
            !_exitDialog.IsOpen)
        {
            var focusTarget = preserveScrollPosition
                ? (GetActiveResumeFocusView(section) ?? _nuvioTopPill)
                : (GetActivePrimaryFocusView(section) ?? _nuvioTopPill);
            if (focusTarget is not null)
            {
                FocusManager.Instance.SetCurrentFocusView(focusTarget);
            }
        }
    }

    private View? GetActivePrimaryFocusView(ActiveScreen section) => section switch
    {
        ActiveScreen.Home or ActiveScreen.Series or ActiveScreen.Movies => _homeView.GetPrimaryFocusView(),
        ActiveScreen.Search => _searchView.GetPrimaryFocusView(),
        ActiveScreen.Discover => _discoverView.GetPrimaryFocusView(),
        ActiveScreen.Collections => _collectionsView.GetPrimaryFocusView(),
        ActiveScreen.Library => _libraryView.GetPrimaryFocusView(),
        ActiveScreen.Calendar => _calendarView.GetPrimaryFocusView(),
        ActiveScreen.WatchParty => _watchPartyView.GetPrimaryFocusView(),
        ActiveScreen.Addons => _addonsManagerView.GetPrimaryFocusView(),
        ActiveScreen.Account => _accountView.GetPrimaryFocusView(),
        ActiveScreen.Settings => _settingsView.GetPrimaryFocusView(),
        ActiveScreen.Diagnostics => _diagView.GetPrimaryFocusView(),
        ActiveScreen.SeeAll => _seeAllView.GetPrimaryFocusView(),
        ActiveScreen.Detail => _detailView.GetPrimaryFocusView(),
        ActiveScreen.PersonDetail => _personDetailView.GetPrimaryFocusView(),
        _ => null
    };

    private View? GetActiveResumeFocusView(ActiveScreen section)
    {
        if (section is ActiveScreen.Home or ActiveScreen.Series or ActiveScreen.Movies)
        {
            return _homeView.GetResumeFocusView();
        }
        if (section == ActiveScreen.Detail)
        {
            return _detailView.GetResumeFocusView();
        }
        if (section == ActiveScreen.Library)
        {
            return _libraryView.GetResumeFocusView();
        }
        if (section == ActiveScreen.Calendar)
        {
            return _calendarView.GetResumeFocusView();
        }
        if (section == ActiveScreen.WatchParty)
        {
            return _watchPartyView.GetResumeFocusView();
        }
        if (section == ActiveScreen.SeeAll)
        {
            return _seeAllView.GetResumeFocusView();
        }
        if (section == ActiveScreen.Settings)
        {
            return _settingsView.GetResumeFocusView();
        }
        var saved = ResolveRestorableFocus(_focusBeforeDetail);
        if (saved is not null && section == _originBeforeDetail)
        {
            return saved;
        }
        return GetActivePrimaryFocusView(section);
    }

    private static View? ResolveRestorableFocus(View? candidate)
    {
        if (candidate is null) return null;
        try
        {
            if (candidate.Focusable && candidate.GetParent() is not null)
            {
                return candidate;
            }
        }
        catch
        {
            // Disposed or detached view; fall back safely.
        }
        return null;
    }

    private void OpenNuvioSidebar()
    {
        StopInlineHeroTrailer();
        _focusBeforeSidebar = FocusManager.Instance.GetCurrentFocusView();
        _homeView.SetAutoRotatePaused(true);

        if (_nuvioTopPillContainer.Visibility && _nuvioTopPillContainer.Opacity > 0.1f)
        {
            // Esconde a pílula do topo enquanto o menu abre com a mesma animação suave de escala
            _nuvioTopPillContainer.Opacity = 0f;
            _nuvioTopPillContainer.Hide();
        }
        _nuvioSidebar.Open(_activeScreen.ToString());
    }

    private void OnHomeHeroCollapsedChanged(bool collapsed)
    {
        if (_activeScreen is not (ActiveScreen.Home or ActiveScreen.Series or ActiveScreen.Movies)) return;
        if (_nuvioSidebar.IsOpen) return;
        if (collapsed)
        {
            UiAnimationHelper.FadeOutAndHide(_nuvioTopPillContainer, 150);
        }
        else
        {
            UiAnimationHelper.FadeIn(_nuvioTopPillContainer, 180);
        }
    }

    private void UpdateNuvioTopPillLabel()
    {
        var (iconFile, text) = _activeScreen switch
        {
            ActiveScreen.Home => ("ic_nav_home.svg", L.T("nav.home")),
            ActiveScreen.Series => ("ic_nav_series.svg", L.T("nav.series")),
            ActiveScreen.Movies => ("ic_nav_movies.svg", L.T("nav.movies")),
            ActiveScreen.Search => ("ic_nav_search.svg", L.T("nav.search")),
            ActiveScreen.Discover => ("ic_nav_search.svg", L.T("nav.discover")),
            ActiveScreen.Collections => ("ic_nav_collections.svg", L.T("nav.collections")),
            ActiveScreen.Library => ("ic_nav_library.svg", L.T("nav.library")),
            ActiveScreen.Calendar => ("ic_nav_calendar.svg", L.T("nav.calendar")),
            ActiveScreen.WatchParty => ("ic_nav_party.svg", L.T("nav.party")),
            ActiveScreen.Addons => ("ic_nav_settings.svg", L.T("nav.addons")),
            ActiveScreen.Account => ("ic_nav_settings.svg", L.T("nav.account")),
            ActiveScreen.Settings or ActiveScreen.Diagnostics => ("ic_nav_settings.svg", L.T("nav.settings")),
            _ => ("ic_nav_home.svg", L.T("nav.home"))
        };
        _nuvioTopPillIcon.ResourceUrl = NuvioUiComponents.IconPath(iconFile);
        _nuvioTopPillLabel.Text = text;
        float textW = Math.Max(68f, NuvioUiComponents.EstimateBoldTextWidth(text, 22.5f) + 6f);
        float pillW = 58f + textW + 20f;
        _nuvioTopPillLabel.SizeWidth = textW;
        _nuvioTopPill.SizeWidth = pillW;
        _nuvioTopPillContainer.SizeWidth = Math.Max(240f, 20f + pillW + 12f);
    }

    private void SyncTopNavDownExit()
    {
        _homeView.BindTopPillTarget(_nuvioTopPill);
        _searchView.BindTopExitView(_nuvioTopPill);
        _discoverView.BindTopExitView(_nuvioTopPill);
        _collectionsView.BindTopExitView(_nuvioTopPill);
        _libraryView.BindTopExitView(_nuvioTopPill);
        _calendarView.BindTopExitView(_nuvioTopPill);
        _watchPartyView.BindTopExitView(_nuvioTopPill);
        _addonsManagerView.BindTopExitView(_nuvioTopPill);
        _accountView.BindTopExitView(_nuvioTopPill);
        _settingsView.BindTopExitView(_nuvioTopPill);

        _nuvioTopPill.RightFocusableView = _nuvioTopPill;
        var primaryContent = GetActivePrimaryFocusView(_activeScreen);
        if (primaryContent is not null)
        {
            _nuvioTopPill.DownFocusableView = primaryContent;
        }
    }

    private void UpdateTopBarVisibilityForScreen(bool animateIn = false)
    {
        bool isHomeLike = _activeScreen is ActiveScreen.Home or ActiveScreen.Series or ActiveScreen.Movies;
        bool showTop = !_nuvioSidebar.IsOpen
                       && _activeScreen is not (ActiveScreen.Detail or ActiveScreen.PersonDetail or ActiveScreen.SeeAll or ActiveScreen.Diagnostics)
                       && !(isHomeLike && _homeView.IsHeroCollapsed);
        if (showTop)
        {
            if (animateIn)
            {
                UiAnimationHelper.FadeIn(_nuvioTopPillContainer, 150);
            }
            else
            {
                _nuvioTopPillContainer.Opacity = 1f;
                _nuvioTopPillContainer.Show();
            }
        }
        else
        {
            _nuvioTopPillContainer.Hide();
        }
    }

    private void SetOnlyVisible(View visibleView)
    {
        View[] fullBleedViews =
        {
            _homeView, _detailView, _personDetailView, _searchView,
            _collectionsView, _libraryView, _calendarView, _watchPartyView, _settingsView, _addonsManagerView,
            _accountView, _diagView, _seeAllView
        };
        bool isFullBleed = false;
        foreach (var v in fullBleedViews)
        {
            if (ReferenceEquals(v, visibleView))
            {
                v.Opacity = 1f;
                v.Show();
                isFullBleed = true;
            }
            else
            {
                v.Hide();
            }
        }

        if (isFullBleed) _workspace.Hide();
        else _workspace.Show();

        View[] workspaceViews =
        {
            _discoverView
        };
        foreach (var v in workspaceViews)
        {
            if (ReferenceEquals(v, visibleView)) v.Show();
            else v.Hide();
        }
    }

    private void RefreshAllBoundViews()
    {
        RefreshAccountView();
        RefreshAddonsManagerView();
        RefreshLibraryView();
        _collectionsView.BindCollections(_store.Current.Collections);
        BindSettingsViewState();
        PushHomeDataToUi(_loadedManifests.Count);
    }

    private void PushHomeDataToUi(int activeManifests)
    {
        // Nunca reconstrói a Home/Search na UI thread enquanto o player está em tela cheia ou o usuário está em outra tela (ex.: DetailView/LibraryView)
        if (_player.IsInPlaybackMode ||
            (_activeScreen is not (ActiveScreen.Home or ActiveScreen.Series or ActiveScreen.Movies) &&
             !_profilePicker.Visibility &&
             !_welcomeLogin.Visibility))
        {
            _homeDataDirtyFromPlayback = true;
            return;
        }
        _homeDataDirtyFromPlayback = false;

        var state = _store.Current;
        bool tmdbArtEnabled = _tmdb.IsConfigured && state.Settings.EnrichMetadataWithTmdbPtBr;
        _homeView.TmdbArtworkEnabled = tmdbArtEnabled;
        _seeAllView.TmdbArtworkEnabled = tmdbArtEnabled;
        var watchedIds = state.WatchedItems
            .Where(w => w.Season is null or <= 0)
            .Select(w => w.ContentId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var libraryIds = state.LibraryItems
            .Select(l => l.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        _homeView.SetData(_currentCatalogRows, state.WatchProgress, watchedIds, libraryIds, state.WatchedItems);
        _ = PrefetchHomeHeroMdbListRatingsAsync();

        var exploreRecs = _currentCatalogRows
            .SelectMany(r => r.Items.Take(8))
            .Where(i => !string.IsNullOrWhiteSpace(i.Poster))
            .Take(30)
            .ToList();
        if (exploreRecs.Count > 0)
        {
            var recSig = string.Join("|", exploreRecs.Select(i => i.Id));
            if (!string.Equals(recSig, _lastSearchRecsSignature, StringComparison.Ordinal))
            {
                _lastSearchRecsSignature = recSig;
                _searchView.BindRecommendations(exploreRecs);
            }
        }
    }

    private void RefreshAccountView()
    {
        var state = _store.Current;
        _nuvioSidebar.UpdateProfileAndAddons(state);
        _accountView.UpdateState(state, _lanServer.GetStateSnapshot(), _pendingTvLogin, _tvLoginStatus);
        _welcomeLogin.UpdateLoginState(_pendingTvLogin, _tvLoginStatus);

        // If background SyncNowAsync updated profile list or resolved avatar URLs while picker is open (and not loading a chosen profile), refresh it cleanly
        if (_profilePicker.Visibility && !_profilePicker.IsLoadingSelection && state.Profiles.Count > 0 &&
            !string.Equals(ProfilePickerOverlay.BuildProfilesSignature(state.Profiles), _profilePicker.DisplayedSignature, StringComparison.Ordinal))
        {
            _profilePicker.Open(state);
        }

        // If user just completed sign-in from the Welcome Login Choice overlay, transition smoothly!
        if (_welcomeLogin.Visibility && state.AuthSession is { IsAuthenticated: true })
        {
            _welcomeLogin.Dismiss(() =>
            {
                if (_store.Current.Profiles.Count > 1)
                {
                    _profilePicker.Open(_store.Current);
                }
                else
                {
                    RevealDashboardAndShowSection(ActiveScreen.Home);
                }
            });
        }
    }

    private void RefreshAddonsManagerView() =>
        _addonsManagerView.BindAddons(_store.Current, _loadedManifests);

    private static List<MdbListLibraryList> GetCombinedExternalLibraryLists(AppPersistedState st)
    {
        var combined = new List<MdbListLibraryList>(st.MdbListLists.Count + st.TraktLists.Count + st.SimklLists.Count);
        combined.AddRange(st.MdbListLists);
        combined.AddRange(st.TraktLists);
        combined.AddRange(st.SimklLists);
        return combined;
    }

    private void RefreshLibraryView()
    {
        var st = _store.Current;
        _libraryView.UpdateMdbListLists(GetCombinedExternalLibraryLists(st), st.Settings.MdbListHiddenListKeys, renderNow: false);
        _libraryView.UpdateItems(st.LibraryItems);
    }

    /// <summary>
    /// Padrão Nuvio Android (Stale-While-Revalidate): exibe imediatamente os itens pré-carregados
    /// e dispara atualização silenciosa em segundo plano (Supabase + MDBList + Trakt + Simkl) com cooldown.
    /// </summary>
    private async Task RefreshLibraryInBackgroundAsync(bool force)
    {
        if (!force && (DateTimeOffset.UtcNow - _lastLibraryRefreshUtc) < LibraryRefreshCooldown)
        {
            return;
        }
        if (Interlocked.CompareExchange(ref _libraryRefreshInFlight, 1, 0) != 0)
        {
            return;
        }

        UiThreadDispatcher.Post(() => _libraryView.SetSyncStatus("Atualizando..."));
        try
        {
            var st = _store.Current;
            var tasks = new List<Task>(4);

            if (st.AuthSession is { IsAuthenticated: true } supaSession)
            {
                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        var (updatedSession, remoteItems) = await _supabase.PullLibraryItemsAsync(
                            st.ServerConfig, supaSession, st.ActiveProfileId).ConfigureAwait(false);
                        UpdateSessionIfRefreshed(updatedSession);
                        if (remoteItems.Count > 0)
                        {
                            _store.UpdateDeferred(prev => prev with
                            {
                                LibraryItems = MergeLibrary(prev.LibraryItems, remoteItems)
                            });
                        }
                    }
                    catch { /* mantém cache local */ }
                }));
            }

            if (st.MdbListSession is { IsAuthenticated: true })
            {
                tasks.Add(SyncMdbListNowAsync(showToast: false));
            }
            if (st.TraktSession is { IsAuthenticated: true })
            {
                tasks.Add(SyncTraktNowAsync(showToast: false));
            }
            if (st.SimklSession is { IsAuthenticated: true })
            {
                tasks.Add(SyncSimklNowAsync(showToast: false));
            }

            if (tasks.Count > 0)
            {
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            _lastLibraryRefreshUtc = DateTimeOffset.UtcNow;
        }
        catch
        {
            // Mantém o cache exibido sem interromper o usuário
        }
        finally
        {
            Interlocked.Exchange(ref _libraryRefreshInFlight, 0);
            UiThreadDispatcher.Post(() =>
            {
                _libraryView.SetSyncStatus(null);
                RefreshLibraryView();
            });
        }
    }

    private void StopSplashSpinner()
    {
        var anim = _splashSpinnerAnim;
        _splashSpinnerAnim = null;
        if (anim is null) return;
        try
        {
            anim.Stop();
            anim.Dispose();
        }
        catch { }
    }

    private void StopSplashTimers()
    {
        try
        {
            _splashMinTimer?.Stop();
            _splashMinTimer?.Dispose();
            _splashMinTimer = null;
        }
        catch { }
        try
        {
            _splashSafetyTimer?.Stop();
            _splashSafetyTimer?.Dispose();
            _splashSafetyTimer = null;
        }
        catch { }
    }

    private void PlayInitialSplash()
    {
        _splashDismissing = false;
        _splashMinTimeElapsed = false;
        _firstLoginWallPreloadStarted = 0;

        bool isUnauthenticated = _store.Current.AuthSession is not { IsAuthenticated: true };
        _waitingFirstLoginWall = isUnauthenticated && _imageCache.GetCachedPosterPaths(18).Count < 18;

        if (isUnauthenticated && _pendingTvLogin is null)
        {
            // Inicia geração do QR Code e código em paralelo com a splash para já abrir pronto!
            _ = StartTvLoginAsync();
        }

        _splashOverlay.Opacity = 1f;
        _splashOverlay.Show();
        StopSplashSpinner();
        _splashSpinnerAnim = PlayerLoadingOverlay.StartSpinnerRotation(_splashSpinner);

        StopSplashTimers();

        var minTimer = new global::Tizen.NUI.Timer(1200u);
        _splashMinTimer = minTimer;
        minTimer.Tick += (_, _) =>
        {
            if (ReferenceEquals(_splashMinTimer, minTimer)) _splashMinTimer = null;
            _splashMinTimeElapsed = true;
            try { minTimer.Stop(); minTimer.Dispose(); } catch { }
            if (!_waitingFirstLoginWall)
            {
                DismissSplash();
            }
            return false;
        };
        minTimer.Start();

        // No primeiro login sem cache, estende o teto de segurança da splash para aguardar as capas do mural.
        uint safetyMs = _waitingFirstLoginWall ? 7000u : 3000u;
        var safetyTimer = new global::Tizen.NUI.Timer(safetyMs);
        _splashSafetyTimer = safetyTimer;
        safetyTimer.Tick += (_, _) =>
        {
            if (ReferenceEquals(_splashSafetyTimer, safetyTimer)) _splashSafetyTimer = null;
            _waitingFirstLoginWall = false;
            DismissSplash();
            try { safetyTimer.Stop(); safetyTimer.Dispose(); } catch { }
            return false;
        };
        safetyTimer.Start();
    }

    private void DismissSplash()
    {
        if (!_splashOverlay.Visibility || _splashDismissing) return;
        _splashDismissing = true;
        StopSplashTimers();

        bool openingStartupGate = false;
        if (!_startupGateHandled && !_player.IsInPlaybackMode && !_posterOptions.Visibility)
        {
            _startupGateHandled = true;
            openingStartupGate = true;
            var state = _store.Current;
            // Open Profile Picker / Welcome Login BEFORE fading Splash so Home (Profile #1) NEVER flashes behind Splash!
            if (state.AuthSession is { IsAuthenticated: true })
            {
                _profilePicker.Open(state);
            }
            else
            {
                var initialWallUrls = CollectLoginWallPosterUrls(_currentCatalogRows, 36);
                _welcomeLogin.Open(initialWallUrls);
                if (_pendingTvLogin is null)
                {
                    _ = StartTvLoginAsync();
                }
                else
                {
                    _welcomeLogin.UpdateLoginState(_pendingTvLogin, _tvLoginStatus);
                }
            }
        }
        else if (!_dashboardContainer.Visibility && !_player.IsInPlaybackMode)
        {
            _dashboardContainer.Show();
        }

        UiAnimationHelper.FadeOutAndHide(_splashOverlay, 240, () =>
        {
            StopSplashSpinner();
            _splashDismissing = false;
            if (_player.IsInPlaybackMode || _posterOptions.Visibility) return;

            if (openingStartupGate || _profilePicker.Visibility || _welcomeLogin.Visibility)
            {
                if (_profilePicker.Visibility) _profilePicker.EnsureFocus();
                else if (_welcomeLogin.Visibility) _welcomeLogin.EnsureFocus();
                return;
            }

            if (_dashboardContainer.Visibility)
            {
                var focusTarget = GetActivePrimaryFocusView(_activeScreen) ?? _nuvioTopPill;
                FocusManager.Instance.SetCurrentFocusView(focusTarget);
            }
        });
    }

    private static List<string> CollectLoginWallPosterUrls(IReadOnlyList<CatalogRowData> rows, int maxCount)
    {
        var result = new List<string>(maxCount);
        if (rows is null || rows.Count == 0) return result;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            foreach (var item in row.Items)
            {
                if (string.IsNullOrWhiteSpace(item.Poster)) continue;
                if (seen.Add(item.Poster))
                {
                    result.Add(item.Poster);
                    if (result.Count >= maxCount) return result;
                }
            }
        }
        return result;
    }

    private void SetStatusMessage(string message)
    {
        _lastActionMessage = message;
        _diagView.SetStatus(message);
    }

    private (View Overlay, View Spinner) BuildSplashOverlay(string resDir)
    {
        var overlay = new View
        {
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            Position = new Position(0, 0),
            BackgroundColor = NuvioThemeTokens.Background
        };

        const float logoWidth = 196f;
        const float logoHeight = 216f;
        const float spinnerSize = 52f;
        const float gap = 44f;
        float groupTop = (NuvioThemeTokens.ViewportHeight - (logoHeight + gap + spinnerSize)) / 2f;

        var logoMarkPath = System.IO.Path.Combine(resDir, "images", "app_logo_mark.png");
        if (File.Exists(logoMarkPath))
        {
            overlay.Add(new ImageView
            {
                Size = new Size(logoWidth, logoHeight),
                Position = new Position((NuvioThemeTokens.ViewportWidth - logoWidth) / 2f, groupTop),
                ResourceUrl = logoMarkPath,
                FittingMode = FittingModeType.ShrinkToFit
            });
        }

        var spinner = PlayerLoadingOverlay.CreateNuvioActivitySpinner(spinnerSize);
        spinner.Position = new Position(
            (NuvioThemeTokens.ViewportWidth - spinnerSize) / 2f,
            groupTop + logoHeight + gap);
        overlay.Add(spinner);

        return (overlay, spinner);
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max] + "...";
}

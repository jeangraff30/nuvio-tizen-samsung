using Nuvio.Tizen.Core.Localization;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Core.Server;
using Nuvio.Tizen.Core.Subtitles;
using Nuvio.Tizen.Poc.Theme;
using Nuvio.Tizen.Poc.UI.Player;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Nuvio TV (tvOS 18) Settings ("Ajustes") screen organized into clean top-level categories
/// with dedicated sub-menus (Geral e Idioma, Reprodução e Player, Legendas, Modo Ambiente, Integrações)
/// and full hierarchical Back-key navigation (Picker -> Sub-menu -> Main -> App).
/// </summary>
public sealed class SettingsView : View
{
    private enum SettingsSubMenu
    {
        None,
        General,
        Playback,
        Subtitles,
        Ambient,
        Integrations
    }

    private sealed record PickerChoice(string Title, string Subtitle, string Value);

    private readonly View _mainContainer;
    private readonly ImageView _leftIcon;
    private readonly TextLabel _subMenuTitleLabel;
    private readonly TextLabel _subMenuHintLabel;
    private readonly TextLabel _statusToast;
    private readonly NuvioVerticalList _list;
    private readonly List<NuvioFocusableCard> _cards = new();
    private readonly List<string> _cardKeys = new();
    private readonly List<int> _cardListEntryIndices = new();
    private string _mainFocusedRowKey = string.Empty;
    private string _subMenuFocusedRowKey = string.Empty;
    private int _mainReturnRowIndex;
    private int _subMenuReturnRowIndex;
    private SettingsSubMenu _activeSubMenu = SettingsSubMenu.None;

    // Sub-picker screen ("Idioma" / "Trakt" / "MDBList" with large icon on left + white pill list with ✓)
    private readonly View _subPickerContainer;
    private readonly ImageView _subPickerIcon;
    private readonly TextLabel _subPickerTitle;
    private readonly NuvioVerticalList _subPickerList;
    private readonly List<NuvioFocusableCard> _subPickerCards = new();

    private View? _topReturnTarget;
    private AppUserSettings _settings = new();
    private TraktAuthSession? _traktSession;
    private SimklAuthSession? _simklSession;
    private MdbListAuthSession? _mdbListSession;
    private bool _traktConfigured;
    private bool _simklConfigured;
    private bool _mdbListConfigured;
    private bool _mdbListEnvApiKeyConfigured;
    private IReadOnlyList<MdbListLibraryList> _mdbListLists = Array.Empty<MdbListLibraryList>();
    private TraktUserStats? _traktStats;
    private bool _animeSkipEnvClientConfigured;
    private LanServerStateSnapshot? _lanServerState;
    private DebridKeys _debridKeys = new();
    private bool _premiumizeAuthConfigured;
    private IReadOnlyList<(string Key, string Title, string Source)> _availableCatalogs = Array.Empty<(string, string, string)>();
    private bool _inSubPicker;

    public event Action<AppUserSettings>? SettingsChanged;
    public event Action? ClearCacheRequested;
    public event Action? OpenAccountRequested;
    public event Action? OpenWatchPartyRequested;
    public event Action? OpenAddonsRequested;
    public event Action? OpenDiagnosticsRequested;
    public event Action? PreviewAmbientModeRequested;
    public event Action? TraktConnectRequested;
    public event Action? TraktSyncRequested;
    public event Action? TraktDisconnectRequested;
    public event Action? SimklConnectRequested;
    public event Action? SimklSyncRequested;
    public event Action? SimklDisconnectRequested;
    public event Action? MdbListConnectRequested;
    public event Action? MdbListSyncRequested;
    public event Action? MdbListDisconnectRequested;
    public event Action<string>? DebridConnectRequested;
    public event Action<string>? DebridTestRequested;
    public event Action<string>? DebridDisconnectRequested;

    public SettingsView()
    {
        Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight);
        Position = new Position(0, 0);
        NuvioUiComponents.ApplyAppPageBackground(this);
        ClippingMode = ClippingModeType.ClipToBoundingBox;

        // ── Main 2-column Settings / Sub-Menu View ──
        _mainContainer = new View
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            BackgroundColor = Color.Transparent
        };
        Add(_mainContainer);

        _subMenuTitleLabel = new TextLabel
        {
            Position = new Position(120, 62),
            Size = new Size(1680, 56),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 44f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(_subMenuTitleLabel, "extraBold");
        _subMenuTitleLabel.Hide();
        _mainContainer.Add(_subMenuTitleLabel);

        _leftIcon = new ImageView
        {
            Position = new Position(195, 250),
            Size = new Size(400, 400),
            FittingMode = FittingModeType.ShrinkToFit
        };
        _mainContainer.Add(_leftIcon);

        _subMenuHintLabel = new TextLabel
        {
            Position = new Position(115, 650),
            Size = new Size(560, 34),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 19f,
            TextColor = new Color(1f, 1f, 1f, 0.54f),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(_subMenuHintLabel, "semibold");
        _subMenuHintLabel.Hide();
        _mainContainer.Add(_subMenuHintLabel);

        _statusToast = new TextLabel
        {
            Position = new Position(115, 694),
            Size = new Size(560, 44),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 21f,
            TextColor = new Color(1f, 1f, 1f, 0.78f),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(_statusToast, "bold");
        _mainContainer.Add(_statusToast);

        _list = new NuvioVerticalList(940f, 996f, gap: 4f)
        {
            Position = new Position(836, 84),
            DefaultTopPadding = 14f,
            FirstRowTopPadding = 0f
        };
        _mainContainer.Add(_list);

        // ── Sub-Picker Screen (Seleção de Idioma / Opções / Ações de Integração) ──
        _subPickerContainer = new View
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            BackgroundColor = Color.Transparent
        };

        _subPickerTitle = new TextLabel
        {
            Position = new Position(120, 68),
            Size = new Size(1680, 58),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 46f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(_subPickerTitle, "extraBold");
        _subPickerContainer.Add(_subPickerTitle);

        _subPickerIcon = new ImageView
        {
            Position = new Position(195, 280),
            Size = new Size(400, 400),
            FittingMode = FittingModeType.ShrinkToFit
        };
        _subPickerContainer.Add(_subPickerIcon);

        _subPickerList = new NuvioVerticalList(940f, 920f, gap: 4f)
        {
            Position = new Position(836, 160),
            DefaultTopPadding = 14f,
            FirstRowTopPadding = 0f
        };
        _subPickerContainer.Add(_subPickerList);

        _subPickerContainer.Hide();
        Add(_subPickerContainer);

        SetLeftIcon("globe");
    }

    public bool IsSubPickerOpen => _inSubPicker || _activeSubMenu != SettingsSubMenu.None;

    public bool HandleBackKey()
    {
        if (_inSubPicker)
        {
            CloseSubPicker();
            return true;
        }
        if (_activeSubMenu != SettingsSubMenu.None)
        {
            CloseSubMenu();
            return true;
        }
        return false;
    }

    public View? GetPrimaryFocusView() =>
        _inSubPicker
            ? (_subPickerCards.Count > 0 ? _subPickerCards[0] : null)
            : (_cards.Count > 0 ? _cards[0] : null);

    public View? GetResumeFocusView()
    {
        if (_inSubPicker)
        {
            return _subPickerCards.Count > 0 ? _subPickerCards[0] : null;
        }
        int idx = ResolveSavedCardIndex();
        return idx >= 0 && idx < _cards.Count ? _cards[idx] : GetPrimaryFocusView();
    }

    private string CurrentFocusedKey
    {
        get => _activeSubMenu == SettingsSubMenu.None ? _mainFocusedRowKey : _subMenuFocusedRowKey;
        set
        {
            if (_activeSubMenu == SettingsSubMenu.None) _mainFocusedRowKey = value;
            else _subMenuFocusedRowKey = value;
        }
    }

    private int CurrentReturnRowIndex
    {
        get => _activeSubMenu == SettingsSubMenu.None ? _mainReturnRowIndex : _subMenuReturnRowIndex;
        set
        {
            if (_activeSubMenu == SettingsSubMenu.None) _mainReturnRowIndex = value;
            else _subMenuReturnRowIndex = value;
        }
    }

    private int ResolveSavedCardIndex()
    {
        var key = CurrentFocusedKey;
        if (!string.IsNullOrEmpty(key))
        {
            int byKey = _cardKeys.FindIndex(k => string.Equals(k, key, StringComparison.Ordinal));
            if (byKey >= 0) return byKey;
        }
        return _cards.Count > 0 ? Math.Clamp(CurrentReturnRowIndex, 0, _cards.Count - 1) : -1;
    }

    private void RestoreFocusToSavedRow()
    {
        int idx = ResolveSavedCardIndex();
        if (idx < 0 || idx >= _cards.Count) return;
        CurrentReturnRowIndex = idx;
        if (idx < _cardListEntryIndices.Count)
        {
            _list.ScrollToIndex(_cardListEntryIndices[idx], animate: false);
        }
        var target = _cards[idx];
        FocusManager.Instance.SetCurrentFocusView(target);
        UiThreadDispatcher.Post(() =>
        {
            if (!_inSubPicker && Visibility && idx < _cards.Count && ReferenceEquals(_cards[idx], target))
            {
                if (idx < _cardListEntryIndices.Count)
                {
                    _list.ScrollToIndex(_cardListEntryIndices[idx], animate: false);
                }
                FocusManager.Instance.SetCurrentFocusView(target);
            }
        });
    }

    public void BindTopExitView(View? topNav)
    {
        _topReturnTarget = topNav;
        if (_cards.Count > 0)
        {
            _cards[0].UpFocusableView = _activeSubMenu == SettingsSubMenu.None ? topNav : _cards[0];
        }
        foreach (var card in _cards)
        {
            card.LeftFocusableView = null;
        }
    }

    public void SetStatus(string message) => _statusToast.Text = message;

    public void BindState(
        AppUserSettings settings,
        TraktAuthSession? traktSession = null,
        SimklAuthSession? simklSession = null,
        bool traktConfigured = false,
        bool simklConfigured = false,
        bool animeSkipEnvClientConfigured = false,
        IReadOnlyList<(string Key, string Title, string Source)>? availableCatalogs = null,
        bool keepFocusIndex = false,
        LanServerStateSnapshot? lanServerState = null,
        DebridKeys? debridKeys = null,
        bool premiumizeAuthConfigured = false,
        MdbListAuthSession? mdbListSession = null,
        bool mdbListConfigured = false,
        bool mdbListEnvApiKeyConfigured = false,
        IReadOnlyList<MdbListLibraryList>? mdbListLists = null,
        TraktUserStats? traktStats = null)
    {
        _settings = settings;
        _traktSession = traktSession;
        _simklSession = simklSession;
        _mdbListSession = mdbListSession;
        _traktStats = traktStats;
        _traktConfigured = traktConfigured;
        _simklConfigured = simklConfigured;
        _mdbListConfigured = mdbListConfigured;
        _mdbListEnvApiKeyConfigured = mdbListEnvApiKeyConfigured;
        if (mdbListLists is not null) _mdbListLists = mdbListLists;
        _animeSkipEnvClientConfigured = animeSkipEnvClientConfigured;
        if (lanServerState is not null) _lanServerState = lanServerState;
        if (debridKeys is not null) _debridKeys = debridKeys;
        _premiumizeAuthConfigured = premiumizeAuthConfigured;
        if (availableCatalogs is not null) _availableCatalogs = availableCatalogs;

        if (_inSubPicker)
        {
            _inSubPicker = false;
            _subPickerContainer.Hide();
            _mainContainer.Show();
        }
        if (!keepFocusIndex)
        {
            _activeSubMenu = SettingsSubMenu.None;
        }

        RebuildRows(keepFocusIndex: keepFocusIndex);
    }

    private void OpenSubMenu(SettingsSubMenu menu)
    {
        var curFocused = FocusManager.Instance.GetCurrentFocusView() as NuvioFocusableCard;
        int curIdx = curFocused is not null ? _cards.IndexOf(curFocused) : -1;
        if (curIdx >= 0 && curIdx < _cardKeys.Count)
        {
            _mainReturnRowIndex = curIdx;
            _mainFocusedRowKey = _cardKeys[curIdx];
        }

        _activeSubMenu = menu;
        _subMenuReturnRowIndex = 0;
        _subMenuFocusedRowKey = string.Empty;
        RebuildRows(keepFocusIndex: false);
        if (_cards.Count > 0)
        {
            _list.ScrollToIndex(0, animate: false);
            FocusManager.Instance.SetCurrentFocusView(_cards[0]);
        }
    }

    private void CloseSubMenu()
    {
        _activeSubMenu = SettingsSubMenu.None;
        RebuildRows(keepFocusIndex: true);
    }

    private void UpdateSubMenuHeaderChrome()
    {
        if (_activeSubMenu == SettingsSubMenu.None)
        {
            _subMenuTitleLabel.Hide();
            _subMenuHintLabel.Hide();
            _list.Position = new Position(836, 84);
            _list.Size = new Size(940f, 996f);
            _leftIcon.Position = new Position(195, 250);
            return;
        }

        var (title, iconKey) = _activeSubMenu switch
        {
            SettingsSubMenu.General => ("Geral e Idioma", "globe"),
            SettingsSubMenu.Playback => ("Reprodução e Player", "sliders"),
            SettingsSubMenu.Subtitles => (L.T("settings.section_subtitles"), "sliders"),
            SettingsSubMenu.Ambient => (L.T("settings.section_ambient"), "globe"),
            SettingsSubMenu.Integrations => ("Integrações", "puzzle"),
            _ => (string.Empty, "globe")
        };

        _subMenuTitleLabel.Text = title;
        _subMenuTitleLabel.Show();
        _subMenuHintLabel.Text = "Voltar para Ajustes";
        _subMenuHintLabel.Show();
        _list.Position = new Position(836, 152);
        _list.Size = new Size(940f, 928f);
        _leftIcon.Position = new Position(195, 268);
        SetLeftIcon(iconKey);
    }

    private void RebuildRows(bool keepFocusIndex)
    {
        if (keepFocusIndex)
        {
            var curFocused = FocusManager.Instance.GetCurrentFocusView() as NuvioFocusableCard;
            int liveIdx = curFocused is not null ? _cards.IndexOf(curFocused) : -1;
            if (liveIdx >= 0 && liveIdx < _cardKeys.Count)
            {
                CurrentReturnRowIndex = liveIdx;
                CurrentFocusedKey = _cardKeys[liveIdx];
            }
        }
        else
        {
            CurrentReturnRowIndex = 0;
            CurrentFocusedKey = string.Empty;
        }

        _list.ClearEntries();
        _cards.Clear();
        _cardKeys.Clear();
        _cardListEntryIndices.Clear();

        UpdateSubMenuHeaderChrome();

        switch (_activeSubMenu)
        {
            case SettingsSubMenu.None:
                BuildRootMenuRows();
                break;
            case SettingsSubMenu.General:
                BuildGeneralSubMenuRows();
                break;
            case SettingsSubMenu.Playback:
                BuildPlaybackSubMenuRows();
                break;
            case SettingsSubMenu.Subtitles:
                BuildSubtitlesSubMenuRows();
                break;
            case SettingsSubMenu.Ambient:
                BuildAmbientSubMenuRows();
                break;
            case SettingsSubMenu.Integrations:
                BuildIntegrationsSubMenuRows();
                break;
        }

        for (int i = 0; i < _cards.Count; i++)
        {
            _cards[i].LeftFocusableView = null;
            _cards[i].UpFocusableView = i > 0
                ? _cards[i - 1]
                : (_activeSubMenu == SettingsSubMenu.None ? _topReturnTarget : _cards[i]);
            _cards[i].DownFocusableView = i + 1 < _cards.Count ? _cards[i + 1] : _cards[i];
        }

        if (keepFocusIndex)
        {
            RestoreFocusToSavedRow();
        }
    }

    private void BuildRootMenuRows()
    {
        // Conta e Social
        AddPillRow(L.T("settings.profiles_account"), string.Empty, "user", showChevron: true, () => OpenAccountRequested?.Invoke());
        AddPillRow(L.T("nav.party"), "Entrar com código", "user", showChevron: true, () => OpenWatchPartyRequested?.Invoke());

        // Preferências (sub-menus organizados)
        AddSectionLabel("PREFERÊNCIAS");
        AddPillRow("Geral e Idioma", L.GetLanguageNativeName(_settings.AppLanguage), "globe", showChevron: true, () => OpenSubMenu(SettingsSubMenu.General));
        AddPillRow("Reprodução e Player", BuildPlaybackSummary(), "sliders", showChevron: true, () => OpenSubMenu(SettingsSubMenu.Playback));
        AddPillRow("Legendas", $"{_settings.SubtitleFontSize} px · {FormatSubColor(_settings.SubtitleColorHex)}", "sliders", showChevron: true, () => OpenSubMenu(SettingsSubMenu.Subtitles));
        AddPillRow(
            "Modo Ambiente",
            _settings.AmbientModeEnabled ? L.F("settings.ambient_timeout_min", _settings.AmbientModeTimeoutMinutes) : L.T("common.disabled"),
            "globe",
            showChevron: true,
            () => OpenSubMenu(SettingsSubMenu.Ambient));

        // Conteúdo e Integrações
        AddSectionLabel("CONTEÚDO E INTEGRAÇÕES");
        AddPillRow(L.T("settings.addons_sources"), string.Empty, "puzzle", showChevron: true, () => OpenAddonsRequested?.Invoke());
        AddPillRow("Integrações", BuildIntegrationsSummary(), "puzzle", showChevron: true, () => OpenSubMenu(SettingsSubMenu.Integrations));

        // Sistema
        AddSectionLabel(L.T("settings.section_system"));
        AddPillRow(L.T("settings.clear_cache"), string.Empty, "gear", showChevron: true, () => ClearCacheRequested?.Invoke());
        var lanBadge = _lanServerState is { IsRunning: true }
            ? $"PIN {_lanServerState.FormattedPin}"
            : L.T("common.disabled");
        AddPillRow(L.T("settings.diagnostics"), lanBadge, "gear", showChevron: true, () => OpenDiagnosticsRequested?.Invoke());
    }

    private void BuildGeneralSubMenuRows()
    {
        AddSectionLabel(L.T("settings.section_general"));
        AddPillRow(L.T("settings.app_language"), L.GetLanguageNativeName(_settings.AppLanguage), "globe", showChevron: true, () =>
        {
            OpenSubPicker(
                L.T("settings.app_language"),
                "globe",
                L.NormalizeLanguageCode(_settings.AppLanguage),
                L.SupportedLanguages
                    .Select(lang => new PickerChoice(lang.NativeName, lang.EnglishName, lang.Code))
                    .ToArray(),
                val =>
                {
                    L.SetLanguage(val);
                    UpdateSettings(_settings with { AppLanguage = val });
                    SetStatus(L.F("settings.app_language_restart_hint", L.GetLanguageNativeName(val)));
                });
        });
        AddPillRow(L.T("settings.audio_language"), FormatAudioLang(_settings.PreferredAudioLanguage), "globe", showChevron: true, () =>
        {
            var audioChoices = new List<PickerChoice>
            {
                new(L.T("settings.lang_original"), string.Empty, MediaLanguageCatalog.AudioOriginal),
                new("Padrão da mídia", string.Empty, MediaLanguageCatalog.AudioDefault),
                new("Idioma do sistema", string.Empty, MediaLanguageCatalog.AudioDevice)
            };
            foreach (var lang in MediaLanguageCatalog.AllLanguages)
            {
                audioChoices.Add(new PickerChoice(lang.DisplayName, string.Empty, lang.Code));
            }
            var curAudio = MediaLanguageCatalog.NormalizeStoredCode(_settings.PreferredAudioLanguage, isAudio: true);
            OpenSubPicker(
                L.T("settings.audio_language"),
                "globe",
                curAudio,
                audioChoices,
                val => UpdateSettings(_settings with { PreferredAudioLanguage = val }));
        });
        AddPillRow(L.T("settings.auto_subtitles"), FormatSubtitleLang(_settings.PreferredSubtitleLanguage), "globe", showChevron: true, () =>
        {
            var subChoices = new List<PickerChoice>
            {
                new(L.T("common.disabled"), string.Empty, MediaLanguageCatalog.SubtitleOff),
                new("Idioma do sistema", string.Empty, MediaLanguageCatalog.SubtitleDevice)
            };
            foreach (var lang in MediaLanguageCatalog.AllLanguages)
            {
                subChoices.Add(new PickerChoice(lang.DisplayName, string.Empty, lang.Code));
            }
            var curSub = string.Equals(_settings.PreferredSubtitleLanguage, MediaLanguageCatalog.SubtitleOff, StringComparison.OrdinalIgnoreCase)
                ? MediaLanguageCatalog.SubtitleOff
                : MediaLanguageCatalog.NormalizeStoredCode(_settings.PreferredSubtitleLanguage, isAudio: false);
            OpenSubPicker(
                L.T("settings.auto_subtitles"),
                "globe",
                curSub,
                subChoices,
                val => UpdateSettings(_settings with { PreferredSubtitleLanguage = val }));
        });
        AddPillRow(L.T("settings.tmdb_ptbr"), _settings.EnrichMetadataWithTmdbPtBr ? L.T("common.enabled") : L.T("common.disabled"), "globe", showChevron: false, () =>
            UpdateSettings(_settings with { EnrichMetadataWithTmdbPtBr = !_settings.EnrichMetadataWithTmdbPtBr }));
    }

    private void BuildPlaybackSubMenuRows()
    {
        AddSectionLabel(L.T("settings.section_playback"));
        AddPillRow(L.T("settings.auto_play"), _settings.AutoPlayBestSource ? L.T("common.enabled") : L.T("common.disabled"), "sliders", showChevron: false, () =>
            UpdateSettings(_settings with { AutoPlayBestSource = !_settings.AutoPlayBestSource }));
        AddPillRow(L.T("settings.auto_next"), _settings.AutoNextEpisode ? L.T("common.enabled") : L.T("common.disabled"), "sliders", showChevron: false, () =>
            UpdateSettings(_settings with { AutoNextEpisode = !_settings.AutoNextEpisode }));
        int swMins = _settings.StillWatchingMinutes > 0 ? _settings.StillWatchingMinutes : 240;
        string swLabel = !_settings.StillWatchingEnabled
            ? L.T("common.disabled")
            : (swMins >= 60 && swMins % 60 == 0 ? $"{swMins / 60}h" : $"{swMins} min");
        AddPillRow(L.T("settings.still_watching"), swLabel, "sliders", showChevron: true, () =>
        {
            OpenSubPicker(
                L.T("settings.still_watching"),
                "sliders",
                _settings.StillWatchingEnabled ? swMins.ToString() : "0",
                new[]
                {
                    new PickerChoice(L.T("common.disabled"), "Off", "0"),
                    new PickerChoice("2 horas (Séries)", "120 min", "120"),
                    new PickerChoice("3 horas (Séries)", "180 min", "180"),
                    new PickerChoice("4 horas (Séries)", "240 min", "240"),
                    new PickerChoice("6 horas (Séries)", "360 min", "360")
                },
                val =>
                {
                    if (val == "0") UpdateSettings(_settings with { StillWatchingEnabled = false });
                    else if (int.TryParse(val, out int mins)) UpdateSettings(_settings with { StillWatchingEnabled = true, StillWatchingMinutes = mins });
                });
        });
        AddPillRow(L.T("settings.proxy_mode"), _settings.ForceLocalProxy ? "Proxy" : "Direct HW", "sliders", showChevron: false, () =>
            UpdateSettings(_settings with { ForceLocalProxy = !_settings.ForceLocalProxy }));
        AddPillRow(L.T("settings.hide_unsafe"), _settings.HideUnsafeTizenStreams ? L.T("common.enabled") : L.T("common.disabled"), "sliders", showChevron: false, () =>
            UpdateSettings(_settings with { HideUnsafeTizenStreams = !_settings.HideUnsafeTizenStreams }));

        AddSectionLabel(L.T("settings.section_skip"));
        AddPillRow(L.T("settings.animeskip"), _settings.AnimeSkipEnabled ? L.T("common.enabled") : L.T("common.disabled"), "sliders", showChevron: false, () =>
            UpdateSettings(_settings with { AnimeSkipEnabled = !_settings.AnimeSkipEnabled }));
        AddPillRow(L.T("settings.auto_skip_intro"), _settings.AnimeSkipAutoSkipIntro ? L.T("common.enabled") : L.T("common.disabled"), "sliders", showChevron: false, () =>
            UpdateSettings(_settings with { AnimeSkipAutoSkipIntro = !_settings.AnimeSkipAutoSkipIntro }));
        bool hasAnimeSkipId = !string.IsNullOrWhiteSpace(_settings.AnimeSkipClientId) || _animeSkipEnvClientConfigured;
        AddPillRow(L.T("settings.skip_providers"), hasAnimeSkipId ? "IntroDB + AniSkip + Anime-Skip" : "IntroDB + AniSkip", "sliders", showChevron: false, () =>
            SetStatus(hasAnimeSkipId ? "Anime-Skip Client ID ativo." : "Defina NuvioAnimeSkipClientId em local.tizen.props para Anime-Skip."));
    }

    private void BuildSubtitlesSubMenuRows()
    {
        AddSectionLabel("APARÊNCIA");
        AddPillRow(L.T("settings.sub_size"), $"{_settings.SubtitleFontSize} px", "sliders", showChevron: true, () =>
        {
            OpenSubPicker(
                L.T("settings.sub_size"),
                "sliders",
                _settings.SubtitleFontSize.ToString(),
                new[]
                {
                    new PickerChoice("Pequeno / Small", "30 px", "30"),
                    new PickerChoice("Médio / Medium", "36 px", "36"),
                    new PickerChoice("Grande / Large", "44 px", "44"),
                    new PickerChoice("Extra Grande / XL", "52 px", "52")
                },
                val => { if (int.TryParse(val, out int sz)) UpdateSettings(_settings with { SubtitleFontSize = sz }); });
        });
        AddPillRow(L.T("settings.sub_color"), FormatSubColor(_settings.SubtitleColorHex), "sliders", showChevron: true, () =>
        {
            OpenSubPicker(
                L.T("settings.sub_color"),
                "sliders",
                _settings.SubtitleColorHex,
                new[]
                {
                    new PickerChoice("Branco / White", "Nuvio TV", "#FFFFFF"),
                    new PickerChoice("Amarelo / Yellow", "Cinema", "#FFFF00"),
                    new PickerChoice("Azul Claro / Sky", "Night", "#38BDF8")
                },
                val => UpdateSettings(_settings with { SubtitleColorHex = val }));
        });
        AddPillRow(L.T("settings.sub_bg"), _settings.SubtitleBackgroundAlpha >= 0.7f ? "72%" : (_settings.SubtitleBackgroundAlpha >= 0.4f ? "48%" : "0%"), "sliders", showChevron: false, () =>
        {
            float next = _settings.SubtitleBackgroundAlpha >= 0.7f ? 0.48f : (_settings.SubtitleBackgroundAlpha >= 0.4f ? 0f : 0.72f);
            UpdateSettings(_settings with { SubtitleBackgroundAlpha = next });
        });
        AddPillRow(L.T("settings.sub_bold"), _settings.SubtitleBold ? L.T("common.enabled") : L.T("common.disabled"), "sliders", showChevron: false, () =>
            UpdateSettings(_settings with { SubtitleBold = !_settings.SubtitleBold }));
        AddPillRow(L.T("settings.sub_outline"), _settings.SubtitleOutlineEnabled ? L.T("common.enabled") : L.T("common.disabled"), "sliders", showChevron: false, () =>
            UpdateSettings(_settings with { SubtitleOutlineEnabled = !_settings.SubtitleOutlineEnabled }));
        AddPillRow(L.T("settings.sub_offset"), $"{_settings.SubtitleBottomOffset}%", "sliders", showChevron: true, () =>
        {
            OpenSubPicker(
                L.T("settings.sub_offset"),
                "sliders",
                _settings.SubtitleBottomOffset.ToString(),
                new[]
                {
                    new PickerChoice("5%", "Base", "5"),
                    new PickerChoice("10%", "Médio", "10"),
                    new PickerChoice("16%", "Alto", "16")
                },
                val => { if (int.TryParse(val, out int off)) UpdateSettings(_settings with { SubtitleBottomOffset = off }); });
        });

        AddSectionLabel("COMPORTAMENTO");
        AddPillRow(L.T("settings.sub_sdh_filter"), _settings.SubtitleSdhFilter ? L.T("common.enabled") : L.T("common.disabled"), "sliders", showChevron: false, () =>
            UpdateSettings(_settings with { SubtitleSdhFilter = !_settings.SubtitleSdhFilter }));
        AddPillRow(L.T("settings.sub_auto_sync"), _settings.SubtitleAutoSyncEnabled ? L.T("common.enabled") : L.T("common.disabled"), "sliders", showChevron: false, () =>
            UpdateSettings(_settings with { SubtitleAutoSyncEnabled = !_settings.SubtitleAutoSyncEnabled }));
    }

    private void BuildAmbientSubMenuRows()
    {
        AddSectionLabel(L.T("settings.section_ambient"));
        AddPillRow(L.T("settings.ambient_enabled"), _settings.AmbientModeEnabled ? L.T("common.enabled") : L.T("common.disabled"), "globe", showChevron: false, () =>
            UpdateSettings(_settings with { AmbientModeEnabled = !_settings.AmbientModeEnabled }));
        if (_settings.AmbientModeEnabled)
        {
            AddPillRow(L.T("settings.ambient_timeout"), L.F("settings.ambient_timeout_min", _settings.AmbientModeTimeoutMinutes), "sliders", showChevron: true, () =>
            {
                OpenSubPicker(
                    L.T("settings.ambient_timeout"),
                    "sliders",
                    _settings.AmbientModeTimeoutMinutes.ToString(),
                    AmbientModeConstants.TimeoutOptionsMinutes
                        .Select(m => new PickerChoice(L.F("settings.ambient_timeout_min", m), L.T("settings.ambient_enabled"), m.ToString()))
                        .ToArray(),
                    val => { if (int.TryParse(val, out int m)) UpdateSettings(_settings with { AmbientModeTimeoutMinutes = m }); });
            });

            var validSelected = _settings.AmbientModeCatalogKeys
                .Where(k => _availableCatalogs.Any(c => string.Equals(c.Key, k, StringComparison.OrdinalIgnoreCase)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(AmbientModeConstants.MaxCatalogs)
                .ToList();
            string catValue = validSelected.Count == 0
                ? L.T("settings.ambient_catalogs_default")
                : L.F("settings.ambient_catalogs_count", validSelected.Count, AmbientModeConstants.MaxCatalogs);
            AddPillRow(L.T("settings.ambient_catalogs"), catValue, "puzzle", showChevron: true, () =>
            {
                if (_availableCatalogs.Count == 0)
                {
                    SetStatus(L.T("settings.ambient_catalogs_default"));
                    return;
                }
                OpenAmbientCatalogMultiPicker(validSelected);
            });

            AddPillRow(L.T("settings.ambient_preview"), string.Empty, "globe", showChevron: true, () =>
                PreviewAmbientModeRequested?.Invoke());
        }
    }

    private void BuildIntegrationsSubMenuRows()
    {
        AddSectionLabel(L.T("settings.section_tracking"));
        string traktValue = _traktSession?.IsAuthenticated == true
            ? $"@{_traktSession.Username}"
            : (_traktConfigured ? "Conectar" : "Sem credenciais");
        AddPillRow("Trakt", traktValue, "user", showChevron: true, () =>
        {
            if (_traktSession?.IsAuthenticated == true)
            {
                var traktChoices = new List<PickerChoice>
                {
                    new PickerChoice("Sincronizar agora", "Puxar assistidos, watchlist, listas e estatísticas", "sync"),
                    new PickerChoice(_settings.TraktScrobbleEnabled ? "Scrobble automático: Ativado" : "Scrobble automático: Desativado", "Enviar início, pausa e conclusão do player", "toggle_scrobble")
                };
                if (_traktStats is not null)
                {
                    traktChoices.Add(new PickerChoice(
                        $"Estatísticas: {_traktStats.TotalWatchedHours}h assistidas",
                        $"{_traktStats.MoviesWatched} filmes · {_traktStats.ShowsWatched} séries · {_traktStats.EpisodesWatched} episódios",
                        "stats"));
                }
                traktChoices.Add(new PickerChoice("Desconectar Trakt", "Revogar token e sair da conta Trakt", "disconnect"));
                OpenSubPicker(
                    $"Trakt (@{_traktSession.Username})",
                    "user",
                    _settings.TraktScrobbleEnabled ? "scrobble_on" : "scrobble_off",
                    traktChoices,
                    val =>
                    {
                        if (val == "sync") TraktSyncRequested?.Invoke();
                        else if (val == "toggle_scrobble") UpdateSettings(_settings with { TraktScrobbleEnabled = !_settings.TraktScrobbleEnabled });
                        else if (val == "disconnect") TraktDisconnectRequested?.Invoke();
                    });
            }
            else
            {
                TraktConnectRequested?.Invoke();
            }
        });

        string simklValue = _simklSession?.IsAuthenticated == true
            ? $"@{_simklSession.Username}"
            : (_simklConfigured ? "Conectar" : "Sem credenciais");
        AddPillRow("Simkl", simklValue, "user", showChevron: true, () =>
        {
            if (_simklSession?.IsAuthenticated == true)
            {
                OpenSubPicker(
                    $"Simkl (@{_simklSession.Username})",
                    "user",
                    _settings.SimklScrobbleEnabled ? "scrobble_on" : "scrobble_off",
                    new[]
                    {
                        new PickerChoice("Sincronizar agora", "Puxar assistidos e lista do Simkl", "sync"),
                        new PickerChoice(_settings.SimklScrobbleEnabled ? "Scrobble automático: Ativado" : "Scrobble automático: Desativado", "Enviar início, pausa e conclusão do player", "toggle_scrobble"),
                        new PickerChoice("Desconectar Simkl", "Remover token salvo do Simkl", "disconnect")
                    },
                    val =>
                    {
                        if (val == "sync") SimklSyncRequested?.Invoke();
                        else if (val == "toggle_scrobble") UpdateSettings(_settings with { SimklScrobbleEnabled = !_settings.SimklScrobbleEnabled });
                        else if (val == "disconnect") SimklDisconnectRequested?.Invoke();
                    });
            }
            else
            {
                SimklConnectRequested?.Invoke();
            }
        });

        bool hasMdbListOAuth = _mdbListSession?.IsAuthenticated == true;
        bool hasMdbListApiKey = !string.IsNullOrWhiteSpace(_settings.MdbListApiKey) || _mdbListEnvApiKeyConfigured;
        string mdbListValue = hasMdbListOAuth
            ? ($"@{_mdbListSession!.Username}" + (_settings.MdbListEnabled ? string.Empty : " (Off)"))
            : (hasMdbListApiKey
                ? (_settings.MdbListEnabled ? "API Key" : "API Key (Off)")
                : (_mdbListConfigured ? "Conectar" : "Sem credenciais"));
        AddPillRow("MDBList", mdbListValue, "user", showChevron: true, () =>
        {
            if (hasMdbListOAuth || hasMdbListApiKey)
            {
                var choices = new List<PickerChoice>();
                if (hasMdbListOAuth)
                {
                    choices.Add(new PickerChoice("Sincronizar agora", "Puxar assistidos, progresso e watchlist do MDBList", "sync"));
                    choices.Add(new PickerChoice(_settings.MdbListScrobbleEnabled ? "Scrobble automático: Ativado" : "Scrobble automático: Desativado", "Enviar início, pausa e conclusão do player", "toggle_scrobble"));
                }
                else if (_mdbListConfigured)
                {
                    choices.Add(new PickerChoice("Conectar conta MDBList", "Autenticar via código QR / OAuth para sync e scrobble", "connect"));
                }
                choices.Add(new PickerChoice(_settings.MdbListEnabled ? "Ratings MDBList: Ativado" : "Ratings MDBList: Desativado", "Exibir notas multi-fonte na tela de detalhes", "toggle_enabled"));
                choices.Add(new PickerChoice(_settings.MdbListShowOnHero ? "Exibir notas no Hero (Home): Ativado" : "Exibir notas no Hero (Home): Desativado", "Mostrar notas MDBList no destaque principal da Home", "toggle_hero"));
                choices.Add(new PickerChoice("Ordem das notas", "Escolher qual fonte aparece primeiro", "rating_order"));
                if (_mdbListLists.Count > 0)
                {
                    choices.Add(new PickerChoice($"Listas na Biblioteca ({_mdbListLists.Count})", "Mostrar ou ocultar listas personalizadas, dinâmicas e curtidas", "manage_lists"));
                }
                choices.Add(new PickerChoice($"IMDb: {(_settings.MdbListShowImdb ? "Ativado" : "Desativado")}", "Exibir nota IMDb", "toggle_imdb"));
                choices.Add(new PickerChoice($"Trakt: {(_settings.MdbListShowTrakt ? "Ativado" : "Desativado")}", "Exibir nota Trakt", "toggle_trakt"));
                choices.Add(new PickerChoice($"TMDb: {(_settings.MdbListShowTmdb ? "Ativado" : "Desativado")}", "Exibir nota TMDb", "toggle_tmdb"));
                choices.Add(new PickerChoice($"Rotten Tomatoes: {(_settings.MdbListShowTomatoes ? "Ativado" : "Desativado")}", "Exibir Tomatometer", "toggle_tomatoes"));
                choices.Add(new PickerChoice($"Audience (Popcorn): {(_settings.MdbListShowAudience ? "Ativado" : "Desativado")}", "Exibir nota do público", "toggle_audience"));
                choices.Add(new PickerChoice($"Letterboxd: {(_settings.MdbListShowLetterboxd ? "Ativado" : "Desativado")}", "Exibir nota Letterboxd", "toggle_letterboxd"));
                choices.Add(new PickerChoice($"Metacritic: {(_settings.MdbListShowMetacritic ? "Ativado" : "Desativado")}", "Exibir Metascore", "toggle_metacritic"));
                choices.Add(new PickerChoice($"MyAnimeList: {(_settings.MdbListShowMal ? "Ativado" : "Desativado")}", "Exibir nota MAL", "toggle_mal"));
                if (hasMdbListOAuth)
                {
                    choices.Add(new PickerChoice("Desconectar MDBList", "Revogar token e sair da conta MDBList", "disconnect"));
                }
                OpenSubPicker(
                    hasMdbListOAuth ? $"MDBList (@{_mdbListSession!.Username})" : "MDBList (API Key)",
                    "user",
                    _settings.MdbListEnabled ? "toggle_enabled" : string.Empty,
                    choices,
                    val =>
                    {
                        switch (val)
                        {
                            case "sync": MdbListSyncRequested?.Invoke(); break;
                            case "connect": MdbListConnectRequested?.Invoke(); break;
                            case "disconnect": MdbListDisconnectRequested?.Invoke(); break;
                            case "toggle_scrobble": UpdateSettings(_settings with { MdbListScrobbleEnabled = !_settings.MdbListScrobbleEnabled }); break;
                            case "toggle_enabled": UpdateSettings(_settings with { MdbListEnabled = !_settings.MdbListEnabled }); break;
                            case "toggle_hero": UpdateSettings(_settings with { MdbListShowOnHero = !_settings.MdbListShowOnHero }); break;
                            case "rating_order": OpenMdbListRatingOrderPicker(); break;
                            case "manage_lists": OpenMdbListListsVisibilityPicker(); break;
                            case "toggle_imdb": UpdateSettings(_settings with { MdbListShowImdb = !_settings.MdbListShowImdb }); break;
                            case "toggle_trakt": UpdateSettings(_settings with { MdbListShowTrakt = !_settings.MdbListShowTrakt }); break;
                            case "toggle_tmdb": UpdateSettings(_settings with { MdbListShowTmdb = !_settings.MdbListShowTmdb }); break;
                            case "toggle_tomatoes": UpdateSettings(_settings with { MdbListShowTomatoes = !_settings.MdbListShowTomatoes }); break;
                            case "toggle_audience": UpdateSettings(_settings with { MdbListShowAudience = !_settings.MdbListShowAudience }); break;
                            case "toggle_letterboxd": UpdateSettings(_settings with { MdbListShowLetterboxd = !_settings.MdbListShowLetterboxd }); break;
                            case "toggle_metacritic": UpdateSettings(_settings with { MdbListShowMetacritic = !_settings.MdbListShowMetacritic }); break;
                            case "toggle_mal": UpdateSettings(_settings with { MdbListShowMal = !_settings.MdbListShowMal }); break;
                        }
                    });
            }
            else
            {
                MdbListConnectRequested?.Invoke();
            }
        });

        AddSectionLabel("DEBRID DIRETO");
        AddPillRow("Debrid direto", _settings.DebridEnabled ? L.T("common.enabled") : L.T("common.disabled"), "puzzle", showChevron: false, () =>
            UpdateSettings(_settings with { DebridEnabled = !_settings.DebridEnabled }));

        AddPillRow("Provedor preferido", FormatDebridProvider(_settings.PreferredDebridProvider), "puzzle", showChevron: true, () =>
        {
            OpenSubPicker(
                "Provedor Debrid",
                "puzzle",
                _settings.PreferredDebridProvider,
                new[]
                {
                    new PickerChoice("Automático", string.Empty, "auto"),
                    new PickerChoice("TorBox", string.Empty, "torbox"),
                    new PickerChoice("Real-Debrid", string.Empty, "realdebrid"),
                    new PickerChoice("Premiumize", string.Empty, "premiumize")
                },
                val => UpdateSettings(_settings with { PreferredDebridProvider = val }));
        });

        AddPillRow("Pré-resolução instantânea", _settings.DebridPreResolveLimit <= 0 ? L.T("common.disabled") : $"{_settings.DebridPreResolveLimit} fontes", "sliders", showChevron: true, () =>
        {
            OpenSubPicker(
                "Pré-resolução instantânea",
                "sliders",
                _settings.DebridPreResolveLimit.ToString(),
                new[]
                {
                    new PickerChoice(L.T("common.disabled"), string.Empty, "0"),
                    new PickerChoice("2 fontes", string.Empty, "2"),
                    new PickerChoice("3 fontes", string.Empty, "3"),
                    new PickerChoice("5 fontes", string.Empty, "5")
                },
                val => { if (int.TryParse(val, out int lim)) UpdateSettings(_settings with { DebridPreResolveLimit = lim }); });
        });

        void OpenConnectedDebridActions(string providerId, string displayName)
        {
            OpenSubPicker(
                displayName,
                "puzzle",
                "test",
                new[]
                {
                    new PickerChoice("Testar conexão (validar conta)", string.Empty, "test"),
                    new PickerChoice("Desconectar", string.Empty, "disconnect")
                },
                val =>
                {
                    if (val == "test") DebridTestRequested?.Invoke(providerId);
                    else if (val == "disconnect") DebridDisconnectRequested?.Invoke(providerId);
                });
        }

        bool hasTb = !string.IsNullOrWhiteSpace(_debridKeys.TorboxApiKey);
        AddPillRow("TorBox", hasTb ? "Conectado" : "Conectar via QR / LAN", "puzzle", showChevron: true, () =>
        {
            if (hasTb) OpenConnectedDebridActions("torbox", "TorBox");
            else DebridConnectRequested?.Invoke("torbox");
        });

        bool hasPm = !string.IsNullOrWhiteSpace(_debridKeys.PremiumizeApiKey);
        AddPillRow("Premiumize", hasPm ? "Conectado" : (_premiumizeAuthConfigured ? "Conectar via QR / LAN" : "Via conta Nuvio / LAN"), "puzzle", showChevron: true, () =>
        {
            if (hasPm) OpenConnectedDebridActions("premiumize", "Premiumize");
            else DebridConnectRequested?.Invoke("premiumize");
        });

        bool hasRd = !string.IsNullOrWhiteSpace(_debridKeys.RealDebridApiKey);
        AddPillRow("Real-Debrid", hasRd ? "Conectado" : "Via conta Nuvio / LAN", "puzzle", showChevron: true, () =>
        {
            if (hasRd) OpenConnectedDebridActions("realdebrid", "Real-Debrid");
            else SetStatus("Real-Debrid: sincronize pela Conta Nuvio ou cole a API Key em Diagnóstico Técnico → Controle LAN.");
        });
    }

    private string BuildPlaybackSummary()
    {
        var mode = _settings.ForceLocalProxy ? "Proxy" : "Direct HW";
        return _settings.AutoPlayBestSource ? $"Auto-play · {mode}" : mode;
    }

    private string BuildIntegrationsSummary()
    {
        var active = new List<string>(6);
        if (_traktSession?.IsAuthenticated == true) active.Add("Trakt");
        if (_simklSession?.IsAuthenticated == true) active.Add("Simkl");
        if (_mdbListSession?.IsAuthenticated == true || !string.IsNullOrWhiteSpace(_settings.MdbListApiKey) || _mdbListEnvApiKeyConfigured)
            active.Add("MDBList");
        if (!string.IsNullOrWhiteSpace(_debridKeys.TorboxApiKey)) active.Add("TorBox");
        if (!string.IsNullOrWhiteSpace(_debridKeys.RealDebridApiKey)) active.Add("Real-Debrid");
        if (!string.IsNullOrWhiteSpace(_debridKeys.PremiumizeApiKey)) active.Add("Premiumize");

        if (active.Count == 0) return "Configurar";
        if (active.Count <= 2) return string.Join(" · ", active);
        return $"{active.Count} ativas";
    }

    private void OpenSubPicker(string title, string iconKey, string currentValue, IReadOnlyList<PickerChoice> choices, Action<string> onSelect)
    {
        var curFocused = FocusManager.Instance.GetCurrentFocusView() as NuvioFocusableCard;
        int curIdx = curFocused is not null ? _cards.IndexOf(curFocused) : -1;
        if (curIdx >= 0 && curIdx < _cardKeys.Count)
        {
            CurrentReturnRowIndex = curIdx;
            CurrentFocusedKey = _cardKeys[curIdx];
        }
        _inSubPicker = true;
        _subPickerTitle.Text = title;
        _subPickerIcon.ResourceUrl = EnsureOutlineIconSvg(iconKey);
        _subPickerList.ClearEntries();
        _subPickerCards.Clear();

        int selectedIdx = 0;
        for (int i = 0; i < choices.Count; i++)
        {
            var choice = choices[i];
            bool isSelected = string.Equals(choice.Value, currentValue, StringComparison.OrdinalIgnoreCase);
            if (isSelected) selectedIdx = i;
            bool isSingleLinePill = string.IsNullOrWhiteSpace(choice.Subtitle);

            float cardH = isSingleLinePill ? 60f : 78f;
            float holderH = isSingleLinePill ? 66f : 86f;
            float radius = isSingleLinePill ? 30f : 20f;

            var holder = new View
            {
                Size = new Size(940, holderH),
                BackgroundColor = Color.Transparent
            };
            var card = new NuvioFocusableCard(
                width: 800f, height: cardH,
                normalBackground: NuvioUiComponents.SettingsPillNormalBg,
                focusedBackground: Color.White,
                focusRingColor: Color.Transparent,
                cornerRadius: radius, focusedScale: 1.03f, borderless: true, enableDepthShadow: false)
            {
                Position = new Position(48, (holderH - cardH) / 2f)
            };
            holder.Add(card);

            var titleLbl = new TextLabel
            {
                Position = new Position(28, isSingleLinePill ? 0f : 11f),
                Size = new Size(668, isSingleLinePill ? cardH : 34f),
                Text = choice.Title,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = isSingleLinePill ? 24f : 27f,
                TextColor = Color.White,
                VerticalAlignment = VerticalAlignment.Center,
                Ellipsis = true
            };
            NuvioUiComponents.ApplyFontWeight(titleLbl, "extraBold");
            card.Add(titleLbl);

            TextLabel? subLbl = null;
            if (!isSingleLinePill)
            {
                subLbl = new TextLabel
                {
                    Position = new Position(28, 44),
                    Size = new Size(668, 26),
                    Text = choice.Subtitle,
                    FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                    PixelSize = 19f,
                    TextColor = new Color(1f, 1f, 1f, 0.78f),
                    VerticalAlignment = VerticalAlignment.Center,
                    Ellipsis = true
                };
                NuvioUiComponents.ApplyFontWeight(subLbl, "bold");
                card.Add(subLbl);
            }

            TextLabel? checkLbl = null;
            if (isSelected)
            {
                checkLbl = new TextLabel
                {
                    Position = new Position(728, 0),
                    Size = new Size(52, cardH),
                    Text = "✓",
                    FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                    PixelSize = 28f,
                    TextColor = Color.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                NuvioUiComponents.ApplyFontWeight(checkLbl, "extraBold");
                card.Add(checkLbl);
            }

            card.FocusGained += (_, _) =>
            {
                holder.RaiseToTop();
                titleLbl.TextColor = NuvioThemeTokens.FromHex("#111113");
                if (subLbl is not null) subLbl.TextColor = NuvioThemeTokens.FromHex("#48484A");
                if (checkLbl is not null) checkLbl.TextColor = NuvioThemeTokens.FromHex("#111113");
            };
            card.FocusLost += (_, _) =>
            {
                titleLbl.TextColor = Color.White;
                if (subLbl is not null) subLbl.TextColor = new Color(1f, 1f, 1f, 0.78f);
                if (checkLbl is not null) checkLbl.TextColor = Color.White;
            };

            string val = choice.Value;
            card.Activated += (_, _) =>
            {
                _inSubPicker = false;
                _subPickerContainer.Hide();
                _mainContainer.Show();
                onSelect(val);
                if (!_inSubPicker) RestoreFocusToSavedRow();
            };

            _subPickerCards.Add(card);
            _subPickerList.AddEntry(holder, holderH, card);
        }

        for (int i = 0; i < _subPickerCards.Count; i++)
        {
            _subPickerCards[i].UpFocusableView = i > 0 ? _subPickerCards[i - 1] : _subPickerCards[i];
            _subPickerCards[i].DownFocusableView = i + 1 < _subPickerCards.Count ? _subPickerCards[i + 1] : _subPickerCards[i];
            _subPickerCards[i].LeftFocusableView = _subPickerCards[i];
            _subPickerCards[i].RightFocusableView = _subPickerCards[i];
        }

        _mainContainer.Hide();
        _subPickerContainer.Show();
        if (_subPickerCards.Count > 0)
        {
            _subPickerList.ScrollToIndex(selectedIdx, animate: false);
            FocusManager.Instance.SetCurrentFocusView(_subPickerCards[selectedIdx]);
        }
    }

    private void OpenAmbientCatalogMultiPicker(List<string> initialSelected)
    {
        var curFocused = FocusManager.Instance.GetCurrentFocusView() as NuvioFocusableCard;
        int curIdx = curFocused is not null ? _cards.IndexOf(curFocused) : -1;
        if (curIdx >= 0 && curIdx < _cardKeys.Count)
        {
            CurrentReturnRowIndex = curIdx;
            CurrentFocusedKey = _cardKeys[curIdx];
        }
        _inSubPicker = true;
        _subPickerTitle.Text = $"{L.T("settings.ambient_catalogs")} (máx. {AmbientModeConstants.MaxCatalogs})";
        _subPickerIcon.ResourceUrl = EnsureOutlineIconSvg("puzzle");

        var selected = new List<string>(initialSelected);

        void RenderChoices(int focusIdx)
        {
            _subPickerList.ClearEntries();
            _subPickerCards.Clear();

            var entries = new List<(string Key, string Title, string Subtitle, bool IsChecked, bool IsClear)>();
            entries.Add(("__clear__", L.T("settings.ambient_catalogs_clear"), L.T("settings.ambient_catalogs_default"), selected.Count == 0, true));
            foreach (var c in _availableCatalogs)
            {
                bool isSel = selected.Any(k => string.Equals(k, c.Key, StringComparison.OrdinalIgnoreCase));
                entries.Add((c.Key, c.Title, c.Source, isSel, false));
            }

            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                var holder = new View { Size = new Size(940, 86), BackgroundColor = Color.Transparent };
                var card = new NuvioFocusableCard(
                    width: 800f, height: 78f,
                    normalBackground: NuvioUiComponents.SettingsPillNormalBg,
                    focusedBackground: Color.White,
                    focusRingColor: Color.Transparent,
                    cornerRadius: 20f, focusedScale: 1.035f, borderless: true, enableDepthShadow: false)
                {
                    Position = new Position(48, 4)
                };
                holder.Add(card);

                var titleLbl = new TextLabel
                {
                    Position = new Position(28, 11),
                    Size = new Size(668, 34),
                    Text = entry.Title,
                    FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                    PixelSize = 27f,
                    TextColor = Color.White,
                    VerticalAlignment = VerticalAlignment.Center,
                    Ellipsis = true
                };
                NuvioUiComponents.ApplyFontWeight(titleLbl, "extraBold");
                card.Add(titleLbl);

                var subLbl = new TextLabel
                {
                    Position = new Position(28, 44),
                    Size = new Size(668, 26),
                    Text = entry.Subtitle,
                    FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                    PixelSize = 19f,
                    TextColor = new Color(1f, 1f, 1f, 0.78f),
                    VerticalAlignment = VerticalAlignment.Center,
                    Ellipsis = true
                };
                NuvioUiComponents.ApplyFontWeight(subLbl, "bold");
                card.Add(subLbl);

                TextLabel? checkLbl = null;
                if (entry.IsChecked)
                {
                    checkLbl = new TextLabel
                    {
                        Position = new Position(728, 0),
                        Size = new Size(52, 78),
                        Text = "✓",
                        FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                        PixelSize = 30f,
                        TextColor = Color.White,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    NuvioUiComponents.ApplyFontWeight(checkLbl, "extraBold");
                    card.Add(checkLbl);
                }

                card.FocusGained += (_, _) =>
                {
                    holder.RaiseToTop();
                    titleLbl.TextColor = NuvioThemeTokens.FromHex("#111113");
                    subLbl.TextColor = NuvioThemeTokens.FromHex("#48484A");
                    if (checkLbl is not null) checkLbl.TextColor = NuvioThemeTokens.FromHex("#111113");
                };
                card.FocusLost += (_, _) =>
                {
                    titleLbl.TextColor = Color.White;
                    subLbl.TextColor = new Color(1f, 1f, 1f, 0.78f);
                    if (checkLbl is not null) checkLbl.TextColor = Color.White;
                };

                int myIdx = i;
                card.Activated += (_, _) =>
                {
                    if (entry.IsClear)
                    {
                        selected.Clear();
                    }
                    else
                    {
                        int existing = selected.FindIndex(k => string.Equals(k, entry.Key, StringComparison.OrdinalIgnoreCase));
                        if (existing >= 0)
                        {
                            selected.RemoveAt(existing);
                        }
                        else if (selected.Count < AmbientModeConstants.MaxCatalogs)
                        {
                            selected.Add(entry.Key);
                        }
                    }

                    _settings = _settings with { AmbientModeCatalogKeys = new List<string>(selected) };
                    SettingsChanged?.Invoke(_settings);
                    RenderChoices(myIdx);
                };

                _subPickerCards.Add(card);
                _subPickerList.AddEntry(holder, 86f, card);
            }

            for (int i = 0; i < _subPickerCards.Count; i++)
            {
                _subPickerCards[i].UpFocusableView = i > 0 ? _subPickerCards[i - 1] : _subPickerCards[i];
                _subPickerCards[i].DownFocusableView = i + 1 < _subPickerCards.Count ? _subPickerCards[i + 1] : _subPickerCards[i];
                _subPickerCards[i].LeftFocusableView = _subPickerCards[i];
                _subPickerCards[i].RightFocusableView = _subPickerCards[i];
            }

            if (_subPickerCards.Count > 0)
            {
                FocusManager.Instance.SetCurrentFocusView(_subPickerCards[Math.Clamp(focusIdx, 0, _subPickerCards.Count - 1)]);
            }
        }

        _mainContainer.Hide();
        _subPickerContainer.Show();
        RenderChoices(0);
    }

    private void CloseSubPicker()
    {
        _inSubPicker = false;
        _subPickerContainer.Hide();
        _mainContainer.Show();
        RebuildRows(keepFocusIndex: true);
    }

    private void UpdateSettings(AppUserSettings next)
    {
        _settings = next;
        SettingsChanged?.Invoke(next);
        _statusToast.Text = "Ajuste salvo";
        RebuildRows(keepFocusIndex: true);
    }

    private void AddSectionLabel(string text)
    {
        var lbl = new TextLabel
        {
            Position = new Position(76, 14),
            Size = new Size(760, 26),
            Text = text,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 19f,
            TextColor = new Color(1f, 1f, 1f, 0.76f),
            VerticalAlignment = VerticalAlignment.Bottom
        };
        NuvioUiComponents.ApplyFontWeight(lbl, "extraBold");
        var host = new View
        {
            Size = new Size(940, 42),
            BackgroundColor = Color.Transparent
        };
        host.Add(lbl);
        _list.AddEntry(host, 42f);
    }

    private void AddPillRow(string title, string value, string iconKey, bool showChevron, Action onActivated)
    {
        var holder = new View
        {
            Size = new Size(940, 66),
            BackgroundColor = Color.Transparent
        };
        var card = new NuvioFocusableCard(
            width: 800f, height: 58f,
            normalBackground: NuvioUiComponents.SettingsPillNormalBg,
            focusedBackground: Color.White,
            focusRingColor: Color.Transparent,
            cornerRadius: 29f, focusedScale: 1.035f, borderless: true, enableDepthShadow: false)
        {
            Position = new Position(48, 4)
        };
        holder.Add(card);

        var titleLbl = new TextLabel
        {
            Position = new Position(28, 0),
            Size = new Size(446, 58),
            Text = title,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 25f,
            TextColor = Color.White,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(titleLbl, "extraBold");
        card.Add(titleLbl);

        var valLbl = new TextLabel
        {
            Position = new Position(478, 0),
            Size = new Size(showChevron ? 264 : 294, 58),
            Text = value,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 23f,
            TextColor = new Color(1f, 1f, 1f, 0.84f),
            HorizontalAlignment = HorizontalAlignment.End,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(valLbl, "bold");
        card.Add(valLbl);

        TextLabel? chevLbl = null;
        if (showChevron)
        {
            chevLbl = new TextLabel
            {
                Position = new Position(748, 0),
                Size = new Size(36, 58),
                Text = "›",
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 30f,
                TextColor = new Color(1f, 1f, 1f, 0.80f),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            NuvioUiComponents.ApplyFontWeight(chevLbl, "extraBold");
            card.Add(chevLbl);
        }

        int myIndex = _cards.Count;
        string rowKey = title;
        int listEntryIdx = _list.Count;
        card.FocusGained += (_, _) =>
        {
            CurrentReturnRowIndex = myIndex;
            CurrentFocusedKey = rowKey;
            holder.RaiseToTop();
            SetLeftIcon(iconKey);
            titleLbl.TextColor = NuvioThemeTokens.FromHex("#111113");
            valLbl.TextColor = NuvioThemeTokens.FromHex("#55555B");
            if (chevLbl is not null) chevLbl.TextColor = NuvioThemeTokens.FromHex("#55555B");
        };
        card.FocusLost += (_, _) =>
        {
            titleLbl.TextColor = Color.White;
            valLbl.TextColor = new Color(1f, 1f, 1f, 0.84f);
            if (chevLbl is not null) chevLbl.TextColor = new Color(1f, 1f, 1f, 0.80f);
        };
        card.Activated += (_, _) =>
        {
            CurrentReturnRowIndex = myIndex;
            CurrentFocusedKey = rowKey;
            onActivated();
        };
        _cards.Add(card);
        _cardKeys.Add(rowKey);
        _cardListEntryIndices.Add(listEntryIdx);
        _list.AddEntry(holder, 66f, card);
    }

    private void SetLeftIcon(string key)
    {
        try
        {
            _leftIcon.ResourceUrl = EnsureOutlineIconSvg(key);
        }
        catch { /* ignore */ }
    }

    private static string EnsureOutlineIconSvg(string key)
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"nuvio_tvos_settings_v2_{key}.svg");
        if (System.IO.File.Exists(path)) return path;

        string body = key switch
        {
            "user" =>
                "<circle cx='120' cy='84' r='38' fill='none' stroke='#B4B9CB' stroke-width='10'/>" +
                "<path d='M48 196 C48 152 80 132 120 132 C160 132 192 152 192 196' fill='none' stroke='#B4B9CB' stroke-width='10' stroke-linecap='round'/>" +
                "<circle cx='120' cy='120' r='104' fill='none' stroke='#B4B9CB' stroke-width='10'/>",
            "sliders" =>
                "<line x1='36' y1='72' x2='204' y2='72' stroke='#B4B9CB' stroke-width='10' stroke-linecap='round'/>" +
                "<circle cx='92' cy='72' r='18' fill='#2B303D' stroke='#B4B9CB' stroke-width='10'/>" +
                "<line x1='36' y1='120' x2='204' y2='120' stroke='#B4B9CB' stroke-width='10' stroke-linecap='round'/>" +
                "<circle cx='156' cy='120' r='18' fill='#2B303D' stroke='#B4B9CB' stroke-width='10'/>" +
                "<line x1='36' y1='168' x2='204' y2='168' stroke='#B4B9CB' stroke-width='10' stroke-linecap='round'/>" +
                "<circle cx='108' cy='168' r='18' fill='#2B303D' stroke='#B4B9CB' stroke-width='10'/>",
            "puzzle" =>
                "<rect x='40' y='40' width='68' height='68' rx='16' fill='none' stroke='#B4B9CB' stroke-width='10'/>" +
                "<rect x='132' y='40' width='68' height='68' rx='16' fill='none' stroke='#B4B9CB' stroke-width='10'/>" +
                "<rect x='40' y='132' width='68' height='68' rx='16' fill='none' stroke='#B4B9CB' stroke-width='10'/>" +
                "<rect x='132' y='132' width='68' height='68' rx='16' fill='none' stroke='#B4B9CB' stroke-width='10'/>",
            "gear" =>
                "<circle cx='120' cy='120' r='36' fill='none' stroke='#B4B9CB' stroke-width='10'/>" +
                "<circle cx='120' cy='120' r='78' fill='none' stroke='#B4B9CB' stroke-width='10' stroke-dasharray='26 16'/>",
            _ =>
                "<circle cx='120' cy='120' r='98' fill='none' stroke='#B4B9CB' stroke-width='10'/>" +
                "<ellipse cx='120' cy='120' rx='46' ry='98' fill='none' stroke='#B4B9CB' stroke-width='10'/>" +
                "<line x1='22' y1='120' x2='218' y2='120' stroke='#B4B9CB' stroke-width='10'/>" +
                "<path d='M36 74 Q120 98 204 74' fill='none' stroke='#B4B9CB' stroke-width='10'/>" +
                "<path d='M36 166 Q120 142 204 166' fill='none' stroke='#B4B9CB' stroke-width='10'/>"
        };

        string svg = $"<svg xmlns='http://www.w3.org/2000/svg' width='240' height='240' viewBox='0 0 240 240'>{body}</svg>";
        System.IO.File.WriteAllText(path, svg);
        return path;
    }

    private static string FormatAudioLang(string code) =>
        MediaLanguageCatalog.GetDisplayName(code, isAudio: true, originalLabel: L.T("settings.lang_original"), disabledLabel: L.T("common.disabled"));

    private static string FormatSubtitleLang(string code) =>
        MediaLanguageCatalog.GetDisplayName(code, isAudio: false, originalLabel: L.T("settings.lang_original"), disabledLabel: L.T("common.disabled"));

    private static string FormatDebridProvider(string? provider) => (provider ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "torbox" => "TorBox",
        "realdebrid" => "Real-Debrid",
        "premiumize" => "Premiumize",
        _ => "Automático"
    };

    private static string FormatSubColor(string hex) => hex switch
    {
        "#FFFF00" => "Amarelo",
        "#38BDF8" => "Azul Claro",
        _ => "Branco"
    };

    private void OpenMdbListRatingOrderPicker()
    {
        var order = _settings.GetEffectiveMdbListRatingOrder();
        var choices = new List<PickerChoice>(order.Count + 1);
        for (int i = 0; i < order.Count; i++)
        {
            var key = order[i];
            string label = FormatMdbListProviderName(key);
            string sub = i == 0
                ? "1º na fila (já está no topo)"
                : $"{i + 1}º na fila — pressione OK para mover para 1º";
            choices.Add(new PickerChoice($"{i + 1}º · {label}", sub, key));
        }
        choices.Add(new PickerChoice("Restaurar ordem padrão", "IMDb, Trakt, TMDb, Tomatoes, Audience, Letterboxd, Metacritic, MAL", "__reset__"));

        OpenSubPicker(
            "Ordem das Notas MDBList",
            "sliders",
            order.Count > 0 ? order[0] : string.Empty,
            choices,
            val =>
            {
                if (val == "__reset__")
                {
                    UpdateSettings(_settings with { MdbListRatingOrder = new List<string>() });
                    SetStatus("Ordem das notas MDBList restaurada para o padrão.");
                    return;
                }
                var nextOrder = new List<string>(_settings.GetEffectiveMdbListRatingOrder());
                nextOrder.RemoveAll(x => string.Equals(x, val, StringComparison.OrdinalIgnoreCase));
                nextOrder.Insert(0, val);
                UpdateSettings(_settings with { MdbListRatingOrder = nextOrder });
                SetStatus($"{FormatMdbListProviderName(val)} movido para 1º nas notas MDBList.");
                OpenMdbListRatingOrderPicker();
            });
    }

    private void OpenMdbListListsVisibilityPicker()
    {
        if (_mdbListLists.Count == 0)
        {
            SetStatus("Nenhuma lista MDBList sincronizada ainda. Use 'Sincronizar agora'.");
            return;
        }

        var hidden = new HashSet<string>(_settings.MdbListHiddenListKeys ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        var choices = new List<PickerChoice>(_mdbListLists.Count);
        foreach (var list in _mdbListLists)
        {
            bool isHidden = hidden.Contains(list.Key);
            string kindLabel = list.Kind switch
            {
                "dynamic" => "Dinâmica",
                "external" => "Externa",
                "liked" => "Curtida",
                _ => "Pessoal"
            };
            string status = isHidden ? "Oculta" : "Visível";
            choices.Add(new PickerChoice(
                $"{list.Name} ({list.Items.Count})",
                $"{kindLabel} · {status} — pressione OK para alternar",
                list.Key));
        }

        OpenSubPicker(
            "Listas MDBList na Biblioteca",
            "user",
            string.Empty,
            choices,
            key =>
            {
                var nextHidden = new HashSet<string>(_settings.MdbListHiddenListKeys ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
                bool nowHidden;
                if (nextHidden.Contains(key))
                {
                    nextHidden.Remove(key);
                    nowHidden = false;
                }
                else
                {
                    nextHidden.Add(key);
                    nowHidden = true;
                }
                UpdateSettings(_settings with { MdbListHiddenListKeys = nextHidden.ToList() });
                var title = _mdbListLists.FirstOrDefault(l => string.Equals(l.Key, key, StringComparison.OrdinalIgnoreCase))?.Name ?? key;
                SetStatus($"Lista '{title}' {(nowHidden ? "ocultada" : "exibida")} na Biblioteca.");
                OpenMdbListListsVisibilityPicker();
            });
    }

    private static string FormatMdbListProviderName(string? key) => (key ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "imdb" => "IMDb",
        "trakt" => "Trakt",
        "tmdb" => "TMDb",
        "tomatoes" => "Rotten Tomatoes",
        "audience" => "Audience (Popcorn)",
        "letterboxd" => "Letterboxd",
        "metacritic" => "Metacritic",
        "mal" => "MyAnimeList",
        _ => key ?? string.Empty
    };

    private static string FormatAccent(string accent) => accent switch
    {
        "crimson" => "Crimson",
        "emerald" => "Emerald",
        "violet" => "Violet",
        _ => "Ocean"
    };
}

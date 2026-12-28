using System.Globalization;
using Nuvio.Tizen.Core.Calendar;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Poc.Theme;
using Nuvio.Tizen.Poc.UI.Player;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Full-bleed 1920x1080 Calendário de Lançamentos seguindo a lógica do Nuvio Android
/// (modos Mês com painel lateral do dia e Agenda cronológica) e o design Apple TV / tvOS 18 Liquid Glass.
/// </summary>
public sealed class CalendarView : View
{
    private const float PaddingLeft = 104f;
    private const float ContentWidth = 1712f;

    // Month Grid geometry (left 64% -> 1090px: 7 * 146 + 6 * 11 = 1088)
    private const float GridX = PaddingLeft;
    private const float GridY = 238f;
    private const float CellW = 146f;
    private const float CellH = 112f;
    private const float CellGap = 11f;

    // Right Day Detail Panel geometry (frosted glass capsule)
    private const float PanelX = 1230f;
    private const float PanelY = 186f;
    private const float PanelW = 586f;
    private const float PanelH = 790f;

    // Agenda Card geometry (4 * 406 + 3 * 29 = 1711 -> aligned with 104px symmetrical margins)
    private const int AgendaCols = 4;
    private const float AgendaCardW = 406f;
    private const float AgendaCardH = 228f;
    private const float AgendaGap = 29f;

    private static readonly Color ActiveGlassBg = new(1f, 1f, 1f, 0.20f);
    private static readonly Color SubtleCellBg = new(1f, 1f, 1f, 0.055f);
    private static readonly Color OutMonthCellBg = new(1f, 1f, 1f, 0.025f);
    private static readonly Color TodayCellBg = new(1f, 1f, 1f, 0.11f);
    private static readonly Color InactiveText = new(1f, 1f, 1f, 0.86f);
    private static readonly Color MutedText = new(1f, 1f, 1f, 0.56f);
    private static readonly Color FocusedText = NuvioThemeTokens.FromHex("#111113");
    private static readonly string[] WeekdayLabels = { "DOM", "SEG", "TER", "QUA", "QUI", "SEX", "SÁB" };
    private static readonly CultureInfo PtBr = new("pt-BR");

    private readonly PosterImageCache _imageCache;

    // Top controls
    private readonly NuvioFocusableCard _monthTabBtn;
    private readonly View _monthTabBlurBg;
    private readonly TextLabel _monthTabLbl;
    private readonly NuvioFocusableCard _agendaTabBtn;
    private readonly View _agendaTabBlurBg;
    private readonly TextLabel _agendaTabLbl;
    private readonly NuvioFocusableCard _refreshBtn;
    private readonly TextLabel _refreshLbl;
    private readonly TextLabel _statusLbl;
    private readonly HashSet<string> _tabBlurApplied = new(StringComparer.OrdinalIgnoreCase);

    // Month mode containers
    private readonly View _monthContainer;
    private readonly NuvioFocusableCard _prevMonthBtn;
    private readonly NuvioFocusableCard _nextMonthBtn;
    private readonly NuvioFocusableCard _todayBtn;
    private readonly TextLabel _monthTitleLbl;
    private readonly View _gridContainer;
    private readonly List<NuvioFocusableCard> _gridCells = new();
    private readonly View _dayPanel;
    private readonly TextLabel _dayPanelTitleLbl;
    private readonly TextLabel _dayPanelSubLbl;
    private readonly NuvioVerticalList _dayPanelList;
    private readonly List<NuvioFocusableCard> _dayPanelCards = new();

    // Agenda mode container
    private readonly View _agendaContainer;
    private readonly NuvioVerticalList _agendaList;
    private readonly List<NuvioFocusableCard> _agendaFirstRowCards = new();
    private readonly List<List<NuvioFocusableCard>> _agendaRowsOfCards = new();
    private readonly List<List<(ImageView Img, string PrimaryUrl, string? FallbackUrl)>> _agendaRowImages = new();
    private readonly HashSet<int> _hydratedAgendaRows = new();
    private readonly TextLabel _emptyStateLbl;

    // State
    private CalendarViewMode _mode = CalendarViewMode.Month;
    private int _displayYear;
    private int _displayMonth;
    private DateTime _today;
    private DateTime _selectedDate;
    private IReadOnlyList<CalendarDayBucket> _days = Array.Empty<CalendarDayBucket>();
    private Dictionary<DateTime, CalendarDayBucket> _daysByDate = new();
    private string _dataSignature = string.Empty;
    private bool _isRefreshing;
    private bool _isLoaded;
    private View? _topNavReturnTarget;
    private View? _lastFocusedView;
    private int _lastAgendaRowIdx;
    private int _lastAgendaColIdx;
    private bool _monthDirty = true;
    private bool _agendaDirty = true;

    public event Action<CalendarEpisodeItem>? EpisodeActivated;
    public event Action<CalendarViewMode>? ViewModeChanged;
    public event Action? RefreshRequested;
    public event Action? OpenSidebarRequested;

    public CalendarView(PosterImageCache imageCache)
    {
        _imageCache = imageCache;
        _today = DateTime.Now.Date;
        _selectedDate = _today;
        _displayYear = _today.Year;
        _displayMonth = _today.Month;

        Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight);
        Position = new Position(0, 0);
        BackgroundColor = NuvioThemeTokens.SlateBackground;
        ClippingMode = ClippingModeType.ClipToBoundingBox;

        // Top controls bar (aligned with LibraryView Y=98, leaving top-left free for floating pill)
        _statusLbl = new TextLabel
        {
            Position = new Position(PaddingLeft + 260f, 110f),
            Size = new Size(760f, 34f),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 20f,
            TextColor = MutedText,
            HorizontalAlignment = HorizontalAlignment.End,
            VerticalAlignment = VerticalAlignment.Center
        };
        Add(_statusLbl);

        var switcherRow = new View
        {
            Position = new Position(1230f, 98f),
            Size = new Size(586f, 56f),
            BackgroundColor = Color.Transparent,
            Layout = new LinearLayout
            {
                LinearOrientation = LinearLayout.Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.End,
                VerticalAlignment = VerticalAlignment.Center,
                CellPadding = new Size2D(14, 0)
            }
        };
        Add(switcherRow);

        (_monthTabBtn, _monthTabBlurBg, _monthTabLbl) = CreateSeasonStylePill("Mês", 136f, 54f, () => SetViewMode(CalendarViewMode.Month, notify: true));
        (_agendaTabBtn, _agendaTabBlurBg, _agendaTabLbl) = CreateSeasonStylePill("Agenda", 164f, 54f, () => SetViewMode(CalendarViewMode.Agenda, notify: true));
        (_refreshBtn, _, _refreshLbl) = CreateSeasonStylePill("Atualizar", 178f, 54f, () => RefreshRequested?.Invoke());

        switcherRow.Add(_monthTabBtn);
        switcherRow.Add(_agendaTabBtn);
        switcherRow.Add(_refreshBtn);

        _monthTabBtn.RightFocusableView = _agendaTabBtn;
        _agendaTabBtn.LeftFocusableView = _monthTabBtn;
        _agendaTabBtn.RightFocusableView = _refreshBtn;
        _refreshBtn.LeftFocusableView = _agendaTabBtn;
        _refreshBtn.RightFocusableView = _refreshBtn;
        _monthTabBtn.KeyEvent += (s, e) => _mode == CalendarViewMode.Agenda && OnLeftEdgeOpenSidebar(s, e);

        // ===== MONTH MODE CONTAINER =====
        _monthContainer = new View
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            BackgroundColor = Color.Transparent
        };
        Add(_monthContainer);

        // Month Header Row (‹ Dezembro 2026 ›  [Hoje]) — setas circulares em vidro fosco no estilo do Destaque
        _prevMonthBtn = CreateHeroArrowButton("ic_nuvio_chevron_left.svg", GridX, 138f, () => ShiftMonth(-1));
        _monthTitleLbl = new TextLabel
        {
            Position = new Position(GridX + 68f, 138f),
            Size = new Size(340f, 56f),
            Text = FormatMonthYear(_displayYear, _displayMonth),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 31f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(_monthTitleLbl, "bold");
        _nextMonthBtn = CreateHeroArrowButton("ic_nuvio_chevron_right.svg", GridX + 420f, 138f, () => ShiftMonth(1));
        (_todayBtn, _, _) = CreateSeasonStylePill("Hoje", 118f, 54f, JumpToToday);
        _todayBtn.Position = new Position(GridX + 496f, 139f);

        _monthContainer.Add(_prevMonthBtn);
        _monthContainer.Add(_monthTitleLbl);
        _monthContainer.Add(_nextMonthBtn);
        _monthContainer.Add(_todayBtn);

        _prevMonthBtn.RightFocusableView = _nextMonthBtn;
        _prevMonthBtn.KeyEvent += OnLeftEdgeOpenSidebar;
        _nextMonthBtn.LeftFocusableView = _prevMonthBtn;
        _nextMonthBtn.RightFocusableView = _todayBtn;
        _todayBtn.LeftFocusableView = _nextMonthBtn;
        _todayBtn.RightFocusableView = _monthTabBtn;

        // Weekday headers
        for (int c = 0; c < 7; c++)
        {
            var wd = new TextLabel
            {
                Position = new Position(GridX + c * (CellW + CellGap), 204f),
                Size = new Size(CellW, 26f),
                Text = WeekdayLabels[c],
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 15.5f,
                TextColor = MutedText,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            NuvioUiComponents.ApplyFontWeight(wd, "bold");
            _monthContainer.Add(wd);
        }

        _gridContainer = new View
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            BackgroundColor = Color.Transparent
        };
        _monthContainer.Add(_gridContainer);

        // Right Frosted Glass Day Panel (CalendarDayPanel equivalent)
        _dayPanel = NuvioUiComponents.CreateFrostedGlassPanel(
            PanelX, PanelY, PanelW, PanelH,
            cornerRadius: 28f,
            pivotPoint: Position.PivotPointTopLeft,
            borderWidth: 0.7f);
        _dayPanel.BorderlineColor = new Color(1f, 1f, 1f, 0.16f);
        _monthContainer.Add(_dayPanel);

        _dayPanelTitleLbl = new TextLabel
        {
            Position = new Position(26f, 24f),
            Size = new Size(PanelW - 52f, 38f),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 27f,
            TextColor = Color.White,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(_dayPanelTitleLbl, "bold");
        _dayPanel.Add(_dayPanelTitleLbl);

        _dayPanelSubLbl = new TextLabel
        {
            Position = new Position(26f, 64f),
            Size = new Size(PanelW - 52f, 24f),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 17.5f,
            TextColor = MutedText,
            VerticalAlignment = VerticalAlignment.Center
        };
        _dayPanel.Add(_dayPanelSubLbl);

        _dayPanelList = new NuvioVerticalList(PanelW - 36f, PanelH - 114f, gap: 14f)
        {
            Position = new Position(18f, 102f),
            DefaultTopPadding = 10f,
            FirstRowTopPadding = 6f
        };
        _dayPanel.Add(_dayPanelList);

        // ===== AGENDA MODE CONTAINER =====
        _agendaContainer = new View
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            BackgroundColor = Color.Transparent
        };
        _agendaContainer.Hide();
        Add(_agendaContainer);

        _agendaList = new NuvioVerticalList(NuvioThemeTokens.ViewportWidth, 900f, gap: 18f)
        {
            Position = new Position(0, 174f),
            DefaultTopPadding = 16f,
            FirstRowTopPadding = 8f
        };
        _agendaContainer.Add(_agendaList);

        _emptyStateLbl = new TextLabel
        {
            Position = new Position(PaddingLeft, 430f),
            Size = new Size(ContentWidth, 120f),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 24f,
            TextColor = MutedText,
            MultiLine = true,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _emptyStateLbl.Hide();
        Add(_emptyStateLbl);

        UpdateModeSwitcherVisuals();
        RebuildDayPanel();
    }

    public void BindTopExitView(View topPill)
    {
        _topNavReturnTarget = topPill;
        _monthTabBtn.UpFocusableView = topPill;
        _agendaTabBtn.UpFocusableView = topPill;
        _refreshBtn.UpFocusableView = topPill;
        _prevMonthBtn.UpFocusableView = topPill;
        _nextMonthBtn.UpFocusableView = topPill;
        _todayBtn.UpFocusableView = topPill;
    }

    public View? GetPrimaryFocusView()
    {
        if (_mode == CalendarViewMode.Month)
        {
            var selectedTag = _selectedDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var todayCell = _gridCells.FirstOrDefault(c => string.Equals(c.TagId, selectedTag, StringComparison.Ordinal));
            return todayCell ?? (_gridCells.Count > 0 ? _gridCells[0] : _monthTabBtn);
        }
        return _agendaFirstRowCards.Count > 0 ? _agendaFirstRowCards[0] : _agendaTabBtn;
    }

    public View? GetResumeFocusView()
    {
        try
        {
            if (_lastFocusedView is not null && _lastFocusedView.Focusable && _lastFocusedView.GetParent() is not null)
            {
                return _lastFocusedView;
            }
        }
        catch { }
        return GetPrimaryFocusView();
    }

    public void SetViewMode(CalendarViewMode mode, bool notify = false)
    {
        if (_mode == mode)
        {
            UpdateModeSwitcherVisuals();
            return;
        }
        _mode = mode;
        UpdateModeSwitcherVisuals();
        EnsureRendered();
        if (notify) ViewModeChanged?.Invoke(mode);
    }

    public void UpdateData(
        IReadOnlyList<CalendarDayBucket> days,
        Dictionary<DateTime, CalendarDayBucket> daysByDate,
        DateTime today,
        bool isLoaded,
        bool isRefreshing)
    {
        string nextSig = ComputeDataSignature(days, today);
        bool dataChanged = !string.Equals(_dataSignature, nextSig, StringComparison.Ordinal) || _isLoaded != isLoaded;

        _days = days;
        _daysByDate = daysByDate;
        _today = today.Date;
        _isLoaded = isLoaded;
        _isRefreshing = isRefreshing;

        UpdateStatusText();
        if (!dataChanged) return;

        _dataSignature = nextSig;
        _monthDirty = true;
        _agendaDirty = true;

        if (Visibility)
        {
            EnsureRendered();
        }
    }

    public void SetRefreshing(bool isRefreshing)
    {
        _isRefreshing = isRefreshing;
        UpdateStatusText();
    }

    public void EnsureRendered()
    {
        bool hasAny = _days.Count > 0;
        var currentFocus = FocusManager.Instance.GetCurrentFocusView();
        bool focusWasInMonth = IsViewInList(currentFocus, _gridCells) || IsViewInList(currentFocus, _dayPanelCards);
        bool focusWasInAgenda = IsViewInAgendaRows(currentFocus);

        if (_mode == CalendarViewMode.Month)
        {
            _agendaContainer.Hide();
            _monthContainer.Show();
            _emptyStateLbl.Hide();
            if (_monthDirty)
            {
                _monthDirty = false;
                RebuildMonthGrid();
                RebuildDayPanel();
                if (Visibility && (focusWasInMonth || focusWasInAgenda || !IsViewAlive(FocusManager.Instance.GetCurrentFocusView())))
                {
                    var restore = GetPrimaryFocusView();
                    if (restore is not null) FocusManager.Instance.SetCurrentFocusView(restore);
                }
            }
        }
        else
        {
            _monthContainer.Hide();
            _agendaContainer.Show();
            if (_agendaDirty)
            {
                _agendaDirty = false;
                RebuildAgendaList();
                if (Visibility && (focusWasInAgenda || focusWasInMonth || !IsViewAlive(FocusManager.Instance.GetCurrentFocusView())))
                {
                    var restore = ResolveAgendaRestoreFocus();
                    if (restore is not null) FocusManager.Instance.SetCurrentFocusView(restore);
                }
            }
            else if (_agendaRowsOfCards.Count > 0)
            {
                HydrateAgendaRowsAround(Math.Clamp(_lastAgendaRowIdx, 0, _agendaRowsOfCards.Count - 1));
            }

            if (!hasAny)
            {
                _emptyStateLbl.Text = _isRefreshing || !_isLoaded
                    ? "Carregando próximos episódios das suas séries..."
                    : "Nenhum lançamento encontrado nos próximos dias.\nAdicione séries à Biblioteca ou assista a um episódio para preencher o calendário.";
                _emptyStateLbl.Show();
            }
            else
            {
                _emptyStateLbl.Hide();
            }
        }

        RewireModeDownNavigation();
    }

    private void RewireModeDownNavigation()
    {
        if (_mode == CalendarViewMode.Month)
        {
            _monthTabBtn.LeftFocusableView = _todayBtn;
            var downTarget = _gridCells.Count > 0 ? (View)_gridCells[Math.Min(6, _gridCells.Count - 1)] : _prevMonthBtn;
            _monthTabBtn.DownFocusableView = downTarget;
            _agendaTabBtn.DownFocusableView = downTarget;
            _refreshBtn.DownFocusableView = downTarget;
            _prevMonthBtn.DownFocusableView = _gridCells.Count > 0 ? _gridCells[0] : _prevMonthBtn;
            _nextMonthBtn.DownFocusableView = _gridCells.Count > 0 ? _gridCells[Math.Min(3, _gridCells.Count - 1)] : _nextMonthBtn;
            _todayBtn.DownFocusableView = _gridCells.Count > 0 ? _gridCells[Math.Min(5, _gridCells.Count - 1)] : _todayBtn;

            if (Visibility && _topNavReturnTarget is not null)
            {
                // Aponta para controle estável do modo Mês (nunca sofre Dispose ao reconstruir o grid)
                _topNavReturnTarget.DownFocusableView = _prevMonthBtn;
                _topNavReturnTarget.RightFocusableView = _monthTabBtn;
            }
        }
        else
        {
            _monthTabBtn.LeftFocusableView = null;
            if (_agendaFirstRowCards.Count > 0)
            {
                _monthTabBtn.DownFocusableView = _agendaFirstRowCards[0];
                _agendaTabBtn.DownFocusableView = _agendaFirstRowCards[0];
                _refreshBtn.DownFocusableView = _agendaFirstRowCards[Math.Min(1, _agendaFirstRowCards.Count - 1)];
            }
            else
            {
                _monthTabBtn.DownFocusableView = _monthTabBtn;
                _agendaTabBtn.DownFocusableView = _agendaTabBtn;
                _refreshBtn.DownFocusableView = _refreshBtn;
            }

            if (Visibility && _topNavReturnTarget is not null)
            {
                _topNavReturnTarget.DownFocusableView = _agendaFirstRowCards.Count > 0
                    ? (View)_agendaFirstRowCards[0]
                    : _agendaTabBtn;
                _topNavReturnTarget.RightFocusableView = _monthTabBtn;
            }
        }
    }

    private View? ResolveAgendaRestoreFocus()
    {
        if (_agendaRowsOfCards.Count == 0) return _agendaTabBtn;
        int r = Math.Clamp(_lastAgendaRowIdx, 0, _agendaRowsOfCards.Count - 1);
        var row = _agendaRowsOfCards[r];
        if (row.Count == 0) return _agendaTabBtn;
        int c = Math.Clamp(_lastAgendaColIdx, 0, row.Count - 1);
        return row[c];
    }

    private static bool IsViewInList(View? target, List<NuvioFocusableCard> list)
    {
        if (target is null) return false;
        for (int i = 0; i < list.Count; i++)
        {
            if (ReferenceEquals(list[i], target)) return true;
        }
        return false;
    }

    private bool IsViewInAgendaRows(View? target)
    {
        if (target is null) return false;
        for (int r = 0; r < _agendaRowsOfCards.Count; r++)
        {
            if (IsViewInList(target, _agendaRowsOfCards[r])) return true;
        }
        return false;
    }

    private static bool IsViewAlive(View? view)
    {
        if (view is null) return false;
        try
        {
            return view.Focusable && view.GetParent() is not null;
        }
        catch
        {
            return false;
        }
    }

    private static string ComputeDataSignature(IReadOnlyList<CalendarDayBucket> days, DateTime today)
    {
        var sb = new System.Text.StringBuilder(256);
        sb.Append(today.Date.ToString("yyyyMMdd", CultureInfo.InvariantCulture)).Append('|').Append(days.Count);
        for (int i = 0; i < days.Count; i++)
        {
            var d = days[i];
            sb.Append(';').Append(d.Date.ToString("yyyyMMdd", CultureInfo.InvariantCulture)).Append(':').Append(d.Items.Count);
            for (int j = 0; j < d.Items.Count; j++)
            {
                var ep = d.Items[j];
                sb.Append(',').Append(ep.ContentId).Append('s').Append(ep.Season).Append('e').Append(ep.Episode)
                  .Append(ep.IsWatched ? 'w' : 'u').Append(ep.HasAired ? 'a' : 'f');
            }
        }
        return sb.ToString();
    }

    private void UpdateStatusText()
    {
        if (_isRefreshing)
        {
            _statusLbl.Text = _days.Count > 0 ? "Atualizando lançamentos..." : "Buscando lançamentos das suas séries...";
            return;
        }
        if (!_isLoaded)
        {
            _statusLbl.Text = string.Empty;
            return;
        }
        int totalEps = 0;
        foreach (var d in _days) totalEps += d.Items.Count;
        _statusLbl.Text = totalEps > 0
            ? $"{totalEps} episódio(s) em {_days.Count} dia(s)"
            : "Sem lançamentos próximos";
    }

    private void UpdateModeSwitcherVisuals()
    {
        ApplyTabVisual("month", _monthTabBtn, _monthTabBlurBg, _monthTabLbl, _mode == CalendarViewMode.Month);
        ApplyTabVisual("agenda", _agendaTabBtn, _agendaTabBlurBg, _agendaTabLbl, _mode == CalendarViewMode.Agenda);
    }

    private void ApplyTabVisual(string key, NuvioFocusableCard btn, View blurBg, TextLabel lbl, bool active)
    {
        bool focused = ReferenceEquals(FocusManager.Instance.GetCurrentFocusView(), btn);
        if (active && !focused)
        {
            if (_tabBlurApplied.Add(key))
            {
                UiAnimationHelper.TryApplyBackgroundBlur(blurBg, 22f);
            }
            blurBg.Show();
            lbl.TextColor = Color.White;
        }
        else if (!focused)
        {
            blurBg.Hide();
            lbl.TextColor = InactiveText;
        }
    }

    private void ShiftMonth(int delta)
    {
        var next = new DateTime(_displayYear, _displayMonth, 1).AddMonths(delta);
        _displayYear = next.Year;
        _displayMonth = next.Month;
        _monthTitleLbl.Text = FormatMonthYear(_displayYear, _displayMonth);
        _monthDirty = false;
        RebuildMonthGrid();
        RewireModeDownNavigation();
        var firstDayTag = new DateTime(_displayYear, _displayMonth, 1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var focusTarget = _gridCells.FirstOrDefault(c => string.Equals(c.TagId, firstDayTag, StringComparison.Ordinal))
                          ?? (_gridCells.Count > 0 ? _gridCells[0] : _nextMonthBtn);
        FocusManager.Instance.SetCurrentFocusView(focusTarget);
    }

    private void JumpToToday()
    {
        _displayYear = _today.Year;
        _displayMonth = _today.Month;
        _selectedDate = _today;
        _monthTitleLbl.Text = FormatMonthYear(_displayYear, _displayMonth);
        _monthDirty = false;
        RebuildMonthGrid();
        RebuildDayPanel();
        RewireModeDownNavigation();
        var todayTag = _today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var todayCell = _gridCells.FirstOrDefault(c => string.Equals(c.TagId, todayTag, StringComparison.Ordinal));
        if (todayCell is not null) FocusManager.Instance.SetCurrentFocusView(todayCell);
    }

    private void RebuildMonthGrid()
    {
        foreach (var old in _gridCells)
        {
            old.Unparent();
            old.Dispose();
        }
        _gridCells.Clear();
        _monthTitleLbl.Text = FormatMonthYear(_displayYear, _displayMonth);

        var cells = CalendarEngine.BuildMonthGrid(_displayYear, _displayMonth, _today, _daysByDate);
        for (int i = 0; i < cells.Count; i++)
        {
            int row = i / 7;
            int col = i % 7;
            var cell = cells[i];

            var normalBg = cell.IsToday
                ? TodayCellBg
                : (cell.InMonth ? SubtleCellBg : OutMonthCellBg);

            var card = new NuvioFocusableCard(
                width: CellW,
                height: CellH,
                normalBackground: normalBg,
                focusedBackground: new Color(1f, 1f, 1f, 0.24f),
                focusRingColor: Color.White,
                cornerRadius: 16f,
                focusedScale: 1.055f,
                borderless: false)
            {
                Position = new Position(GridX + col * (CellW + CellGap), GridY + row * (CellH + CellGap)),
                BorderlineWidth = cell.IsToday ? 1.5f : 0.6f,
                BorderlineColor = cell.IsToday ? Color.White : new Color(1f, 1f, 1f, cell.InMonth ? 0.12f : 0.05f),
                TagId = cell.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            };

            // Day number top-left (pill for Today)
            var dayNumLbl = new TextLabel
            {
                Position = new Position(10f, 8f),
                Size = new Size(34f, 24f),
                Text = cell.Date.Day.ToString(CultureInfo.InvariantCulture),
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 16.5f,
                TextColor = cell.IsToday
                    ? FocusedText
                    : (cell.InMonth ? Color.White : MutedText),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            NuvioUiComponents.ApplyFontWeight(dayNumLbl, cell.IsToday ? "extraBold" : "bold");
            if (cell.IsToday)
            {
                var todayBadge = new View
                {
                    Position = new Position(10f, 8f),
                    Size = new Size(34f, 24f),
                    BackgroundColor = Color.White
                };
                NuvioUiComponents.ApplyRoundedCorners(todayBadge, 12f);
                dayNumLbl.Position = new Position(0f, 0f);
                todayBadge.Add(dayNumLbl);
                card.Add(todayBadge);
            }
            else
            {
                card.Add(dayNumLbl);
            }

            // Up to 3 mini posters for distinct series airing on this day
            if (cell.ArtworkUrls.Count > 0)
            {
                float thumbW = 36f;
                float thumbH = 54f;
                float startX = 12f;
                float startY = 44f;
                for (int p = 0; p < cell.ArtworkUrls.Count; p++)
                {
                    var mini = new ImageView
                    {
                        Position = new Position(startX + p * (thumbW + 5f), startY),
                        Size = new Size(thumbW, thumbH),
                        FittingMode = FittingModeType.ScaleToFill,
                        BackgroundColor = NuvioThemeTokens.FromHex("#181A20")
                    };
                    NuvioUiComponents.ApplyRoundedCorners(mini, 6f);
                    _imageCache.LoadInto(mini, cell.ArtworkUrls[p], isBackdrop: false, desiredWidth: 72, desiredHeight: 108);
                    card.Add(mini);
                }
            }

            if (cell.OverflowCount > 0)
            {
                var badge = new View
                {
                    Position = new Position(CellW - 42f, 8f),
                    Size = new Size(32f, 22f),
                    BackgroundColor = new Color(1f, 1f, 1f, 0.22f)
                };
                NuvioUiComponents.ApplyRoundedCorners(badge, 11f);
                var badgeLbl = new TextLabel
                {
                    Size = new Size(32f, 22f),
                    Text = $"+{cell.OverflowCount}",
                    FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                    PixelSize = 12.5f,
                    TextColor = Color.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                NuvioUiComponents.ApplyFontWeight(badgeLbl, "bold");
                badge.Add(badgeLbl);
                card.Add(badge);
            }

            var capturedDate = cell.Date;
            card.FocusGained += (_, _) =>
            {
                _lastFocusedView = card;
                if (_selectedDate.Date != capturedDate.Date)
                {
                    _selectedDate = capturedDate;
                    RebuildDayPanel();
                }
            };
            card.Activated += (_, _) =>
            {
                _selectedDate = capturedDate;
                RebuildDayPanel();
                if (_dayPanelCards.Count > 0)
                {
                    FocusManager.Instance.SetCurrentFocusView(_dayPanelCards[0]);
                }
            };

            _gridContainer.Add(card);
            _gridCells.Add(card);
        }

        // Strict D-pad wiring across 6x7 grid
        for (int i = 0; i < _gridCells.Count; i++)
        {
            int row = i / 7;
            int col = i % 7;
            var card = _gridCells[i];

            if (col > 0) card.LeftFocusableView = _gridCells[i - 1];
            else card.KeyEvent += OnLeftEdgeOpenSidebar;

            if (col < 6) card.RightFocusableView = _gridCells[i + 1];
            else card.RightFocusableView = _dayPanelCards.Count > 0 ? _dayPanelCards[0] : card;

            if (row > 0) card.UpFocusableView = _gridCells[i - 7];
            else card.UpFocusableView = col < 2 ? _prevMonthBtn : (col < 5 ? _nextMonthBtn : _todayBtn);

            card.DownFocusableView = row < 5 ? _gridCells[i + 7] : card;
        }

        if (_gridCells.Count > 0)
        {
            _prevMonthBtn.DownFocusableView = _gridCells[0];
            _nextMonthBtn.DownFocusableView = _gridCells[Math.Min(3, _gridCells.Count - 1)];
            _todayBtn.DownFocusableView = _gridCells[Math.Min(5, _gridCells.Count - 1)];
            _monthTabBtn.DownFocusableView = _gridCells[Math.Min(6, _gridCells.Count - 1)];
            _agendaTabBtn.DownFocusableView = _gridCells[Math.Min(6, _gridCells.Count - 1)];
            _refreshBtn.DownFocusableView = _gridCells[Math.Min(6, _gridCells.Count - 1)];
        }
    }

    private void RebuildDayPanel()
    {
        _dayPanelList.ClearEntries();
        _dayPanelCards.Clear();

        _dayPanelTitleLbl.Text = FormatDayHeader(_selectedDate);
        bool hasDay = _daysByDate.TryGetValue(_selectedDate.Date, out var bucket) && bucket.Items.Count > 0;
        if (!hasDay || bucket is null)
        {
            _dayPanelSubLbl.Text = _selectedDate.Date == _today ? "Hoje · Sem lançamentos" : "Sem lançamentos neste dia";
            var empty = new TextLabel
            {
                Size = new Size(PanelW - 56f, 220f),
                Text = _isRefreshing || !_isLoaded
                    ? "Buscando episódios..."
                    : "Nenhum episódio agendado para esta data.",
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 19f,
                TextColor = MutedText,
                MultiLine = true,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            _dayPanelList.AddEntry(empty, 220f);
            RewireRightGridColumnToPanel();
            return;
        }

        string prefix = _selectedDate.Date == _today ? "Hoje · " : string.Empty;
        _dayPanelSubLbl.Text = $"{prefix}{bucket.Items.Count} lançamento(s)";

        for (int i = 0; i < bucket.Items.Count; i++)
        {
            var ep = bucket.Items[i];
            var card = CreateDayPanelEpisodeCard(ep);
            _dayPanelCards.Add(card);
            _dayPanelList.AddEntry(card, 114f, card);
        }

        for (int i = 0; i < _dayPanelCards.Count; i++)
        {
            var c = _dayPanelCards[i];
            c.UpFocusableView = i > 0 ? _dayPanelCards[i - 1] : _monthTabBtn;
            c.DownFocusableView = i + 1 < _dayPanelCards.Count ? _dayPanelCards[i + 1] : c;
            c.RightFocusableView = c;
            int targetRow = Math.Min(5, i);
            int cellIdx = targetRow * 7 + 6;
            c.LeftFocusableView = cellIdx < _gridCells.Count ? _gridCells[cellIdx] : _prevMonthBtn;
        }

        RewireRightGridColumnToPanel();
    }

    private void RewireRightGridColumnToPanel()
    {
        for (int row = 0; row < 6; row++)
        {
            int idx = row * 7 + 6;
            if (idx < _gridCells.Count)
            {
                _gridCells[idx].RightFocusableView = _dayPanelCards.Count > 0 ? _dayPanelCards[0] : _gridCells[idx];
            }
        }
    }

    private NuvioFocusableCard CreateDayPanelEpisodeCard(CalendarEpisodeItem ep)
    {
        const float cardW = PanelW - 36f;
        const float cardH = 114f;
        var card = new NuvioFocusableCard(
            width: cardW,
            height: cardH,
            normalBackground: new Color(1f, 1f, 1f, 0.06f),
            focusedBackground: Color.White,
            focusRingColor: Color.Transparent,
            cornerRadius: 18f,
            focusedScale: 1.025f,
            borderless: true);

        var thumb = new ImageView
        {
            Position = new Position(10f, 10f),
            Size = new Size(166f, 94f),
            FittingMode = FittingModeType.ScaleToFill,
            BackgroundColor = NuvioThemeTokens.FromHex("#15171C")
        };
        NuvioUiComponents.ApplyRoundedCorners(thumb, 12f);
        var (artUrl, fallbackArt) = ResolveEpisodeArtUrls(ep);
        if (!string.IsNullOrWhiteSpace(artUrl))
        {
            _imageCache.LoadInto(thumb, artUrl, isBackdrop: true, desiredWidth: 332, desiredHeight: 188, lowResFallbackUrl: fallbackArt);
        }
        card.Add(thumb);

        var seriesLbl = new TextLabel
        {
            Position = new Position(190f, 12f),
            Size = new Size(cardW - 208f, 28f),
            Text = ep.SeriesName,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 20.5f,
            TextColor = Color.White,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(seriesLbl, "bold");
        card.Add(seriesLbl);

        var epLine = string.IsNullOrWhiteSpace(ep.EpisodeTitle)
            ? $"T{ep.Season} · E{ep.Episode}"
            : $"T{ep.Season} · E{ep.Episode} — {ep.EpisodeTitle}";
        var epLbl = new TextLabel
        {
            Position = new Position(190f, 42f),
            Size = new Size(cardW - 208f, 26f),
            Text = epLine,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 16.5f,
            TextColor = InactiveText,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        card.Add(epLbl);

        var (badgeText, badgeColor) = ResolveBadge(ep);
        var badge = new View
        {
            Position = new Position(190f, 75f),
            Size = new Size(122f, 24f),
            BackgroundColor = badgeColor
        };
        NuvioUiComponents.ApplyRoundedCorners(badge, 12f);
        var badgeLbl = new TextLabel
        {
            Size = new Size(122f, 24f),
            Text = badgeText,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 12f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(badgeLbl, "extraBold");
        badge.Add(badgeLbl);
        card.Add(badge);

        card.FocusGained += (_, _) =>
        {
            _lastFocusedView = card;
            seriesLbl.TextColor = FocusedText;
            epLbl.TextColor = new Color(0.12f, 0.13f, 0.16f, 0.85f);
        };
        card.FocusLost += (_, _) =>
        {
            seriesLbl.TextColor = Color.White;
            epLbl.TextColor = InactiveText;
        };
        card.Activated += (_, _) => EpisodeActivated?.Invoke(ep);
        return card;
    }

    private void RebuildAgendaList()
    {
        _agendaList.ClearEntries();
        _agendaFirstRowCards.Clear();
        _agendaRowsOfCards.Clear();
        _agendaRowImages.Clear();
        _hydratedAgendaRows.Clear();

        if (_days.Count == 0) return;

        const float headerBlockH = 56f;
        foreach (var day in _days)
        {
            for (int offset = 0; offset < day.Items.Count; offset += AgendaCols)
            {
                bool isFirstRowOfDay = offset == 0;
                float cardTopY = isFirstRowOfDay ? headerBlockH : 6f;
                float rowHeight = cardTopY + AgendaCardH + 22f;
                int count = Math.Min(AgendaCols, day.Items.Count - offset);
                int rowIdx = _agendaRowsOfCards.Count;
                var rowView = new View
                {
                    Position = new Position(0f, 0f),
                    Size = new Size(NuvioThemeTokens.ViewportWidth, rowHeight),
                    BackgroundColor = Color.Transparent
                };

                // Embute o cabeçalho da data na primeira fileira do dia para que o scroll mantenha a data sempre visível
                if (isFirstRowOfDay)
                {
                    var headerLbl = NuvioUiComponents.CreateSectionHeader(
                        FormatAgendaDayTitle(day.Date),
                        x: PaddingLeft,
                        y: 2f,
                        width: ContentWidth,
                        pixelSize: 31f);
                    rowView.Add(headerLbl);
                }

                var rowCards = new List<NuvioFocusableCard>(count);
                var rowImages = new List<(ImageView Img, string PrimaryUrl, string? FallbackUrl)>(count);
                for (int c = 0; c < count; c++)
                {
                    int colIdx = c;
                    var ep = day.Items[offset + c];
                    var (card, thumb, primaryUrl, fallbackUrl) = CreateAgendaEpisodeCard(ep, rowIdx, colIdx);
                    card.Position = new Position(PaddingLeft + c * (AgendaCardW + AgendaGap), cardTopY);
                    rowView.Add(card);
                    rowCards.Add(card);
                    if (!string.IsNullOrWhiteSpace(primaryUrl))
                    {
                        rowImages.Add((thumb, primaryUrl!, fallbackUrl));
                    }
                }

                if (_agendaFirstRowCards.Count == 0) _agendaFirstRowCards.AddRange(rowCards);
                _agendaRowsOfCards.Add(rowCards);
                _agendaRowImages.Add(rowImages);
                _agendaList.AddEntry(rowView, rowHeight, rowCards.ToArray());
            }
        }

        // Strict D-pad navigation across agenda rows
        for (int r = 0; r < _agendaRowsOfCards.Count; r++)
        {
            var row = _agendaRowsOfCards[r];
            for (int c = 0; c < row.Count; c++)
            {
                var card = row[c];
                if (c > 0) card.LeftFocusableView = row[c - 1];
                else card.KeyEvent += OnLeftEdgeOpenSidebar;

                card.RightFocusableView = c + 1 < row.Count ? row[c + 1] : card;
                if (r > 0)
                {
                    var prev = _agendaRowsOfCards[r - 1];
                    card.UpFocusableView = prev[Math.Min(c, prev.Count - 1)];
                }
                else
                {
                    card.UpFocusableView = _agendaTabBtn;
                }
                if (r + 1 < _agendaRowsOfCards.Count)
                {
                    var next = _agendaRowsOfCards[r + 1];
                    card.DownFocusableView = next[Math.Min(c, next.Count - 1)];
                }
                else
                {
                    card.DownFocusableView = card;
                }
            }
        }

        // Hidrata apenas as primeiras fileiras visíveis para não saturar a fila de downloads na TV
        HydrateAgendaRowsAround(Math.Clamp(_lastAgendaRowIdx, 0, Math.Max(0, _agendaRowsOfCards.Count - 1)));
    }

    private void HydrateAgendaRowsAround(int centerRow)
    {
        if (_agendaRowImages.Count == 0) return;
        int start = Math.Max(0, centerRow - 1);
        int end = Math.Min(_agendaRowImages.Count - 1, centerRow + 3);
        for (int r = start; r <= end; r++)
        {
            bool already = _hydratedAgendaRows.Contains(r);
            var targets = _agendaRowImages[r];
            for (int i = 0; i < targets.Count; i++)
            {
                var (img, primaryUrl, fallbackUrl) = targets[i];
                if (already && !string.IsNullOrEmpty(img.ResourceUrl) && img.Opacity >= 0.05f) continue;
                _imageCache.LoadInto(img, primaryUrl, isBackdrop: true, desiredWidth: 406, desiredHeight: 228, fadeInOnLoad: true, lowResFallbackUrl: fallbackUrl);
            }
            _hydratedAgendaRows.Add(r);
        }

        // Pré-aquece as 2 fileiras seguintes no cache de disco em background
        int preEnd = Math.Min(_agendaRowImages.Count - 1, end + 2);
        for (int r = end + 1; r <= preEnd; r++)
        {
            var targets = _agendaRowImages[r];
            for (int i = 0; i < targets.Count; i++)
            {
                _imageCache.Preload(targets[i].PrimaryUrl, isBackdrop: true, maxWidthHint: 406);
            }
        }
    }

    private static (string? PrimaryUrl, string? FallbackUrl) ResolveEpisodeArtUrls(CalendarEpisodeItem ep)
    {
        string? primary = !string.IsNullOrWhiteSpace(ep.Thumbnail)
            ? ep.Thumbnail
            : (!string.IsNullOrWhiteSpace(ep.Background) ? ep.Background : ep.Poster);
        string? fallback = null;
        if (!string.IsNullOrWhiteSpace(ep.Background) && !string.Equals(primary, ep.Background, StringComparison.OrdinalIgnoreCase))
        {
            fallback = ep.Background;
        }
        else if (!string.IsNullOrWhiteSpace(ep.Poster) && !string.Equals(primary, ep.Poster, StringComparison.OrdinalIgnoreCase))
        {
            fallback = ep.Poster;
        }
        return (primary, fallback);
    }

    private (NuvioFocusableCard Card, ImageView Thumb, string? PrimaryUrl, string? FallbackUrl) CreateAgendaEpisodeCard(CalendarEpisodeItem ep, int rowIdx, int colIdx)
    {
        // Mesmo padrão dos cards da Home: sem borda ao redor, BoxShadow de profundidade (maior ao focar)
        // e fundo escuro + recuo de 1.5px na base da imagem para eliminar vazamento de brilho nos cantos inferiores.
        var cardBacking = NuvioThemeTokens.FromHex("#121216");
        var card = new NuvioFocusableCard(
            width: AgendaCardW,
            height: AgendaCardH,
            normalBackground: cardBacking,
            focusedBackground: cardBacking,
            focusRingColor: Color.Transparent,
            cornerRadius: NuvioUiComponents.CardCornerRadius,
            focusedScale: 1.07f,
            borderless: true,
            enableDepthShadow: true);
        NuvioUiComponents.ApplyRoundedCorners(card, NuvioUiComponents.CardCornerRadius);

        var thumb = new ImageView
        {
            Position = new Position(0f, 0f),
            Size = new Size(AgendaCardW, AgendaCardH - 1.5f),
            FittingMode = FittingModeType.ScaleToFill,
            Opacity = 0f
        };
        NuvioUiComponents.ApplyRoundedCorners(thumb, NuvioUiComponents.CardCornerRadius);
        var (primaryUrl, fallbackUrl) = ResolveEpisodeArtUrls(ep);
        card.Add(thumb);

        // Efeito de vidro fosco progressivo igual aos cards de Continuar Assistindo
        var thumbBlurImg = new ImageView
        {
            Position = new Position(0f, 0f),
            Size = new Size(AgendaCardW, AgendaCardH),
            FittingMode = FittingModeType.ScaleToFill,
            Opacity = 0f
        };
        NuvioUiComponents.ApplyRoundedCorners(thumbBlurImg, NuvioUiComponents.CardCornerRadius);
        card.Add(thumbBlurImg);
        thumb.ResourceReady += (_, _) =>
        {
            try
            {
                var srcUrl = thumb.ResourceUrl;
                if (!string.IsNullOrEmpty(srcUrl))
                {
                    HomeCatalogView.ApplyContinueWatchingFrostBlur(thumb, thumbBlurImg, srcUrl);
                }
            }
            catch { }
        };

        var scrim = PlayerVisualHelper.CreateVerticalGradient(
            0f, 84f, AgendaCardW, AgendaCardH - 84f,
            NuvioThemeTokens.BottomRadius(NuvioUiComponents.CardCornerRadius),
            (0.00f, Color.Transparent),
            (0.42f, NuvioThemeTokens.FromHex("#16181E", 0.14f)),
            (0.74f, NuvioThemeTokens.FromHex("#14161C", 0.36f)),
            (1.00f, NuvioThemeTokens.FromHex("#12141A", 0.50f)));
        card.Add(scrim);

        var (badgeText, badgeColor) = ResolveBadge(ep);
        var badge = new View
        {
            Position = new Position(14f, 14f),
            Size = new Size(124f, 25f),
            BackgroundColor = badgeColor
        };
        NuvioUiComponents.ApplyRoundedCorners(badge, 12.5f);
        var badgeLbl = new TextLabel
        {
            Size = new Size(124f, 25f),
            Text = badgeText,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 12f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(badgeLbl, "extraBold");
        badge.Add(badgeLbl);
        card.Add(badge);

        var titleLbl = new TextLabel
        {
            Position = new Position(16f, AgendaCardH - 64f),
            Size = new Size(AgendaCardW - 32f, 28f),
            Text = ep.SeriesName,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 21f,
            TextColor = Color.White,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(titleLbl, "bold");
        card.Add(titleLbl);

        var subText = string.IsNullOrWhiteSpace(ep.EpisodeTitle)
            ? $"T{ep.Season} · E{ep.Episode}"
            : $"T{ep.Season} · E{ep.Episode} — {ep.EpisodeTitle}";
        var subLbl = new TextLabel
        {
            Position = new Position(16f, AgendaCardH - 36f),
            Size = new Size(AgendaCardW - 32f, 24f),
            Text = subText,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 16.5f,
            TextColor = new Color(0.92f, 0.94f, 0.98f, 0.84f),
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        card.Add(subLbl);

        card.FocusGained += (_, _) =>
        {
            _lastFocusedView = card;
            _lastAgendaRowIdx = rowIdx;
            _lastAgendaColIdx = colIdx;
            HydrateAgendaRowsAround(rowIdx);
        };
        card.Activated += (_, _) => EpisodeActivated?.Invoke(ep);
        return (card, thumb, primaryUrl, fallbackUrl);
    }

    /// <summary>
    /// Pílula de texto exatamente no padrão das abas de temporada do DetailView:
    /// transparente inativa, vidro fosco (blur 22) quando selecionada, branco sólido com texto preto no foco.
    /// </summary>
    private (NuvioFocusableCard Btn, View BlurBg, TextLabel Lbl) CreateSeasonStylePill(string label, float width, float height, Action onActivate)
    {
        var btn = new NuvioFocusableCard(
            width: width,
            height: height,
            normalBackground: Color.Transparent,
            focusedBackground: Color.White,
            focusRingColor: Color.Transparent,
            cornerRadius: height / 2f,
            focusedScale: 1.05f,
            borderless: true,
            animateBackgroundFill: true,
            focusAnimDurationMs: 170);

        var blurBg = new View
        {
            Position = new Position(0, 0),
            Size = new Size(width, height),
            BackgroundColor = ActiveGlassBg,
            CornerRadius = NuvioThemeTokens.UniformRadius(height / 2f),
            CornerRadiusPolicy = VisualTransformPolicyType.Absolute
        };
        blurBg.Hide();
        btn.Add(blurBg);

        var lbl = new TextLabel
        {
            Size = new Size(width, height),
            Text = label,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 25f,
            TextColor = InactiveText,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(lbl, "bold");
        btn.Add(lbl);

        btn.FocusGained += (_, _) =>
        {
            _lastFocusedView = btn;
            blurBg.Hide();
            lbl.TextColor = FocusedText;
        };
        btn.FocusLost += (_, _) =>
        {
            lbl.TextColor = InactiveText;
            UpdateModeSwitcherVisuals();
        };
        btn.Activated += (_, _) => onActivate();
        return (btn, blurBg, lbl);
    }

    /// <summary>
    /// Botão circular de seta maior (56x56) em vidro fosco com ícone SVG centralizado,
    /// alinhado com o estilo dos botões circulares da tela de destaque.
    /// </summary>
    private NuvioFocusableCard CreateHeroArrowButton(string iconFile, float x, float y, Action onActivate)
    {
        const float size = 56f;
        const float iconSize = 28f;
        var glassRim = new Color(1f, 1f, 1f, 0.18f);
        var btn = new NuvioFocusableCard(
            width: size,
            height: size,
            normalBackground: NuvioUiComponents.GlassPanelBackground,
            focusedBackground: Color.White,
            focusRingColor: Color.Transparent,
            cornerRadius: size / 2f,
            focusedScale: 1.07f,
            borderless: true,
            enableDepthShadow: true)
        {
            Position = new Position(x, y),
            BorderlineWidth = 0.7f,
            BorderlineColor = glassRim
        };
        if (!UiAnimationHelper.TryApplyBackgroundBlur(btn, NuvioUiComponents.GlassBlurRadius))
        {
            btn.SetNormalBackground(NuvioUiComponents.GlassPanelFallbackBackground);
        }

        var iconOffset = (size - iconSize) / 2f;
        var icon = NuvioUiComponents.CreateMonochromeIcon(iconFile, iconOffset, iconOffset, iconSize, Color.White);
        btn.Add(icon);

        btn.FocusGained += (_, _) =>
        {
            _lastFocusedView = btn;
            btn.BorderlineWidth = 0f;
            btn.BorderlineColor = Color.Transparent;
            icon.Color = FocusedText;
        };
        btn.FocusLost += (_, _) =>
        {
            btn.BorderlineWidth = 0.7f;
            btn.BorderlineColor = glassRim;
            icon.Color = Color.White;
        };
        btn.Activated += (_, _) => onActivate();
        return btn;
    }

    private static (string Text, Color Color) ResolveBadge(CalendarEpisodeItem ep)
    {
        if (ep.IsWatched) return ("ASSISTIDO", new Color(0.20f, 0.62f, 0.44f, 0.90f));
        if (ep.IsPremiere) return ("ESTRÉIA", new Color(0.88f, 0.36f, 0.24f, 0.92f));
        if (ep.IsNewSeasonRelease) return ("NOVA TEMP", new Color(0.24f, 0.56f, 0.94f, 0.92f));
        if (ep.HasAired) return ("EXIBIDO", new Color(1f, 1f, 1f, 0.16f));
        return ("EM BREVE", new Color(1f, 1f, 1f, 0.22f));
    }

    private bool OnLeftEdgeOpenSidebar(object source, KeyEventArgs e)
    {
        if (e.Key.State == Key.StateType.Down &&
            string.Equals(e.Key.KeyPressedName, "Left", StringComparison.OrdinalIgnoreCase))
        {
            OpenSidebarRequested?.Invoke();
            return true;
        }
        return false;
    }

    private static string FormatMonthYear(int year, int month)
    {
        var dt = new DateTime(year, month, 1);
        var raw = dt.ToString("MMMM yyyy", PtBr);
        return char.ToUpper(raw[0], PtBr) + raw[1..];
    }

    private static string FormatDayHeader(DateTime date)
    {
        var raw = date.ToString("dddd, d 'de' MMMM", PtBr);
        return char.ToUpper(raw[0], PtBr) + raw[1..];
    }

    private string FormatAgendaDayTitle(DateTime date)
    {
        var d = date.Date;
        if (d == _today) return "Hoje";
        if (d == _today.AddDays(1)) return "Amanhã";
        if (d == _today.AddDays(-1)) return "Ontem";
        var raw = d.ToString("dddd, d 'de' MMM", PtBr);
        return char.ToUpper(raw[0], PtBr) + raw[1..];
    }
}

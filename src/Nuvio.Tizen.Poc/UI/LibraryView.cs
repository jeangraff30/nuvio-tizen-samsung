using Nuvio.Tizen.Core.Localization;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Poc.Theme;
using Nuvio.Tizen.Poc.UI.Player;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Full-bleed 1920x1080 Library view matching HomeCatalogView (#2C2E33 slate background,
/// identical 262x390 Nuvio TV poster cards in a clean aligned 6-column sequence,
/// no duplicate "Biblioteca" header since the floating top pill already shows it).
/// </summary>
public sealed class LibraryView : View
{
    private const int Columns = 6;
    private const float CardW = 262f;
    private const float CardH = 390f;
    private const float CardGap = 28f;
    // 6 * 262 + 5 * 28 = 1712 -> (1920 - 1712) / 2 = 104px simétricos nas duas laterais!
    private const float PaddingLeft = 104f;

    private readonly PosterImageCache _imageCache;
    private readonly NuvioFocusableCard _filterAllBtn;
    private readonly TextLabel _filterAllLbl;
    private readonly NuvioFocusableCard _filterMoviesBtn;
    private readonly TextLabel _filterMoviesLbl;
    private readonly NuvioFocusableCard _filterSeriesBtn;
    private readonly TextLabel _filterSeriesLbl;
    private readonly View _mdbListsRow;
    private readonly List<(NuvioFocusableCard Btn, TextLabel Lbl, string Key)> _mdbListPills = new();
    private readonly TextLabel _statusLabel;
    private readonly NuvioVerticalList _gridList;

    private readonly List<List<NuvioFocusableCard>> _gridCards = new();
    private readonly List<List<(ImageView Img, string? Url)>> _rowImageTargets = new();
    private readonly HashSet<int> _hydratedRows = new();
    private IReadOnlyList<LibraryItem> _allItems = Array.Empty<LibraryItem>();
    private IReadOnlyList<MdbListLibraryList> _mdbLists = Array.Empty<MdbListLibraryList>();
    private string _activeSourceKey = "library";
    private string _filter = "all";
    private View? _topNavReturnTarget;
    private bool _gridDirty = true;
    private int _lastFocusedRow = -1;
    private int _lastFocusedCol = -1;

    public event Action<CatalogItem>? ItemActivated;
    public event Action<CatalogItem>? ItemLongPressed;
    public event Action? OpenSidebarRequested;

    public LibraryView(PosterImageCache imageCache)
    {
        _imageCache = imageCache;
        Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight);
        Position = new Position(0, 0);
        // Mesmo fundo cinza-ardósia da Home (HomeCatalogView)
        BackgroundColor = NuvioThemeTokens.SlateBackground;
        ClippingMode = ClippingModeType.ClipToBoundingBox;

        // Filtros em pílulas alinhados abaixo do pill flutuante "< Biblioteca" (sem repetir o título "Biblioteca")
        var filterRow = new View
        {
            Position = new Position(PaddingLeft, 102),
            Size = new Size(920, 52),
            Layout = new LinearLayout
            {
                LinearOrientation = LinearLayout.Orientation.Horizontal,
                CellPadding = new Size2D(16, 0),
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        Add(filterRow);

        (_filterAllBtn, _filterAllLbl) = CreateFilterPill("Todos", "all");
        (_filterMoviesBtn, _filterMoviesLbl) = CreateFilterPill("Filmes", "movie");
        (_filterSeriesBtn, _filterSeriesLbl) = CreateFilterPill("Séries", "series");
        filterRow.Add(_filterAllBtn);
        filterRow.Add(_filterMoviesBtn);
        filterRow.Add(_filterSeriesBtn);

        _filterAllBtn.RightFocusableView = _filterMoviesBtn;
        _filterAllBtn.KeyEvent += OnLeftEdgeOpenSidebar;
        _filterMoviesBtn.LeftFocusableView = _filterAllBtn;
        _filterMoviesBtn.RightFocusableView = _filterSeriesBtn;
        _filterSeriesBtn.LeftFocusableView = _filterMoviesBtn;

        _mdbListsRow = new View
        {
            Position = new Position(PaddingLeft, 162),
            Size = new Size(1712, 46),
            BackgroundColor = Color.Transparent,
            ClippingMode = ClippingModeType.ClipToBoundingBox,
            Layout = new LinearLayout
            {
                LinearOrientation = LinearLayout.Orientation.Horizontal,
                CellPadding = new Size2D(12, 0),
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        _mdbListsRow.Hide();
        Add(_mdbListsRow);

        _statusLabel = new TextLabel
        {
            Position = new Position(984, 112),
            Size = new Size(832, 32),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 19f,
            TextColor = new Color(1f, 1f, 1f, 0.64f),
            HorizontalAlignment = HorizontalAlignment.End,
            VerticalAlignment = VerticalAlignment.Center
        };
        Add(_statusLabel);

        _gridList = new NuvioVerticalList(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight - 174f, gap: 28f)
        {
            Position = new Position(0, 174)
        };
        Add(_gridList);

        UpdateFilterColors();
    }

    public View GetPrimaryFocusView() =>
        _gridCards.Count > 0 && _gridCards[0].Count > 0 ? _gridCards[0][0] : _filterAllBtn;

    public View GetResumeFocusView()
    {
        if (_lastFocusedRow >= 0 && _lastFocusedRow < _gridCards.Count)
        {
            int c = Math.Clamp(Math.Max(0, _lastFocusedCol), 0, _gridCards[_lastFocusedRow].Count - 1);
            var card = _gridCards[_lastFocusedRow][c];
            if (card.GetParent() is not null) return card;
        }
        return GetPrimaryFocusView();
    }

    public void BindTopExitView(View? topNavTarget)
    {
        _topNavReturnTarget = topNavTarget;
        _filterAllBtn.UpFocusableView = topNavTarget;
        _filterMoviesBtn.UpFocusableView = topNavTarget;
        _filterSeriesBtn.UpFocusableView = topNavTarget;
    }

    public void UpdateItems(IReadOnlyList<LibraryItem> items, bool renderNow = false)
    {
        _allItems = items;
        _gridDirty = true;
        if (renderNow || Visibility)
        {
            RebuildGrid();
        }
    }

    public void UpdateMdbListLists(IReadOnlyList<MdbListLibraryList> lists, IReadOnlyList<string>? hiddenKeys = null, bool renderNow = false)
    {
        var hidden = hiddenKeys is { Count: > 0 }
            ? new HashSet<string>(hiddenKeys, StringComparer.OrdinalIgnoreCase)
            : null;
        _mdbLists = lists
            .Where(l => hidden is null || !hidden.Contains(l.Key))
            .ToList();
        if (_activeSourceKey != "library" && !_mdbLists.Any(l => string.Equals(l.Key, _activeSourceKey, StringComparison.OrdinalIgnoreCase)))
        {
            _activeSourceKey = "library";
        }
        RebuildMdbListPills();
        _gridDirty = true;
        if (renderNow || Visibility)
        {
            RebuildGrid();
        }
    }

    private void RebuildMdbListPills()
    {
        foreach (var (btn, _, _) in _mdbListPills)
        {
            _mdbListsRow.Remove(btn);
            btn.Dispose();
        }
        _mdbListPills.Clear();

        if (_mdbLists.Count == 0)
        {
            _mdbListsRow.Hide();
            _gridList.Position = new Position(0, 174);
            _gridList.Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight - 174f);
            return;
        }

        _mdbListsRow.Show();
        _gridList.Position = new Position(0, 224);
        _gridList.Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight - 224f);

        var entries = new List<(string Key, string Label)> { ("library", "Minha Biblioteca") };
        foreach (var l in _mdbLists.Take(8))
        {
            entries.Add((l.Key, l.Name));
        }

        for (int i = 0; i < entries.Count; i++)
        {
            var (key, label) = entries[i];
            float pillW = Math.Clamp(label.Length * 11.5f + 38f, 128f, 280f);
            var btn = new NuvioFocusableCard(
                width: pillW,
                height: 40f,
                normalBackground: new Color(1f, 1f, 1f, 0.12f),
                focusedBackground: Color.White,
                focusRingColor: Color.Transparent,
                cornerRadius: 20f,
                focusedScale: 1.05f,
                borderless: true,
                enableDepthShadow: false,
                animateBackgroundFill: true);
            var lbl = new TextLabel
            {
                Size = new Size(pillW, 40f),
                Text = label,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 18.5f,
                TextColor = Color.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Ellipsis = true
            };
            NuvioUiComponents.ApplyFontWeight(lbl, "bold");
            btn.Add(lbl);
            var capturedKey = key;
            btn.FocusGained += (_, _) => lbl.TextColor = NuvioThemeTokens.FromHex("#111113");
            btn.FocusLost += (_, _) => lbl.TextColor = _activeSourceKey == capturedKey ? Color.White : new Color(1f, 1f, 1f, 0.78f);
            btn.Activated += (_, _) =>
            {
                _activeSourceKey = capturedKey;
                UpdateMdbListPillColors();
                RebuildGrid();
            };
            if (i == 0) btn.KeyEvent += OnLeftEdgeOpenSidebar;
            btn.UpFocusableView = _filterAllBtn;
            _mdbListsRow.Add(btn);
            _mdbListPills.Add((btn, lbl, key));
        }

        for (int i = 0; i < _mdbListPills.Count; i++)
        {
            if (i > 0) _mdbListPills[i].Btn.LeftFocusableView = _mdbListPills[i - 1].Btn;
            if (i + 1 < _mdbListPills.Count) _mdbListPills[i].Btn.RightFocusableView = _mdbListPills[i + 1].Btn;
        }
        UpdateMdbListPillColors();
    }

    private void UpdateMdbListPillColors()
    {
        foreach (var (btn, lbl, key) in _mdbListPills)
        {
            bool active = string.Equals(_activeSourceKey, key, StringComparison.OrdinalIgnoreCase);
            btn.UpdateNormalBackground(active ? new Color(1f, 1f, 1f, 0.28f) : new Color(1f, 1f, 1f, 0.11f));
            if (!btn.HasFocus())
            {
                lbl.TextColor = active ? Color.White : new Color(1f, 1f, 1f, 0.78f);
            }
        }
    }

    public void EnsureRendered()
    {
        if (_gridDirty)
        {
            RebuildGrid();
        }
    }

    private void SelectFilter(string filter)
    {
        _filter = filter;
        UpdateFilterColors();
        RebuildGrid();
    }

    private void RebuildGrid()
    {
        _gridDirty = false;
        _gridList.ClearEntries();
        _gridCards.Clear();
        _rowImageTargets.Clear();
        _hydratedRows.Clear();

        IReadOnlyList<LibraryItem> sourceItems = _activeSourceKey == "library"
            ? _allItems
            : (_mdbLists.FirstOrDefault(l => string.Equals(l.Key, _activeSourceKey, StringComparison.OrdinalIgnoreCase))?.Items ?? (IReadOnlyList<LibraryItem>)Array.Empty<LibraryItem>());

        var filtered = sourceItems
            .Where(i => _filter == "all" || i.Type.Equals(_filter, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (filtered.Count == 0)
        {
            _statusLabel.Text = L.T("library.empty_title");
            var emptyLbl = new TextLabel
            {
                Position = new Position(PaddingLeft, 120),
                Size = new Size(1784, 48),
                Text = L.T("library.empty_subtitle"),
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 23f,
                TextColor = new Color(1f, 1f, 1f, 0.68f),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            _gridList.AddEntry(emptyLbl, 240f);
            _filterAllBtn.DownFocusableView = null;
            _filterMoviesBtn.DownFocusableView = null;
            _filterSeriesBtn.DownFocusableView = null;
            return;
        }

        _statusLabel.Text = $"{filtered.Count} {(filtered.Count == 1 ? "título" : "títulos")} · Segure OK para opções";

        for (int start = 0; start < filtered.Count; start += Columns)
        {
            int rowIndex = _gridCards.Count;
            var rowPanel = new View
            {
                Size = new Size(NuvioThemeTokens.ViewportWidth, CardH + 64f),
                BackgroundColor = Color.Transparent
            };

            var rowCards = new List<NuvioFocusableCard>();
            var rowTargets = new List<(ImageView Img, string? Url)>();
            int end = Math.Min(filtered.Count, start + Columns);

            for (int idx = start; idx < end; idx++)
            {
                int col = idx - start;
                var item = filtered[idx];
                var (card, img) = CreateHomeStyleCard(item, rowIndex, col);
                card.Position = new Position(PaddingLeft + col * (CardW + CardGap), 22f);
                if (col == 0) card.KeyEvent += OnLeftEdgeOpenSidebar;
                rowPanel.Add(card);
                rowCards.Add(card);
                rowTargets.Add((img, item.Poster));
            }

            for (int c = 0; c < rowCards.Count; c++)
            {
                if (c > 0) rowCards[c].LeftFocusableView = rowCards[c - 1];
                if (c + 1 < rowCards.Count) rowCards[c].RightFocusableView = rowCards[c + 1];
            }

            _gridCards.Add(rowCards);
            _rowImageTargets.Add(rowTargets);
            _gridList.AddEntry(rowPanel, CardH + 64f, rowCards.ToArray());
        }

        // Navegação vertical entre linhas e filtros
        View topRowUpTarget = _mdbListPills.Count > 0 ? _mdbListPills[0].Btn : _filterAllBtn;
        for (int r = 0; r < _gridCards.Count; r++)
        {
            for (int c = 0; c < _gridCards[r].Count; c++)
            {
                _gridCards[r][c].UpFocusableView = r == 0
                    ? topRowUpTarget
                    : _gridCards[r - 1][Math.Min(c, _gridCards[r - 1].Count - 1)];

                if (r + 1 < _gridCards.Count)
                {
                    _gridCards[r][c].DownFocusableView = _gridCards[r + 1][Math.Min(c, _gridCards[r + 1].Count - 1)];
                }
            }
        }

        View? filterDownTarget = _mdbListPills.Count > 0
            ? _mdbListPills[0].Btn
            : (_gridCards.Count > 0 && _gridCards[0].Count > 0 ? _gridCards[0][0] : null);
        _filterAllBtn.DownFocusableView = filterDownTarget;
        _filterMoviesBtn.DownFocusableView = filterDownTarget;
        _filterSeriesBtn.DownFocusableView = filterDownTarget;
        if (_mdbListPills.Count > 0)
        {
            View? gridFirst = _gridCards.Count > 0 && _gridCards[0].Count > 0 ? _gridCards[0][0] : null;
            foreach (var (btn, _, _) in _mdbListPills)
            {
                btn.DownFocusableView = gridFirst;
            }
        }

        int hydrateRow = 0;
        if (_lastFocusedRow >= 0 && _gridCards.Count > 0)
        {
            int r = Math.Clamp(_lastFocusedRow, 0, _gridCards.Count - 1);
            int c = Math.Clamp(Math.Max(0, _lastFocusedCol), 0, _gridCards[r].Count - 1);
            _lastFocusedRow = r;
            _lastFocusedCol = c;
            hydrateRow = r;
            _gridList.ScrollToIndex(r, animate: false);
            if (Visibility)
            {
                var cur = FocusManager.Instance.GetCurrentFocusView();
                if (cur is null || cur.GetParent() is null)
                {
                    FocusManager.Instance.SetCurrentFocusView(_gridCards[r][c]);
                }
            }
        }

        HydrateAroundRow(hydrateRow);
    }

    private (NuvioFocusableCard Card, ImageView Img) CreateHomeStyleCard(LibraryItem item, int rowIndex, int colIndex)
    {
        var catalog = item.ToCatalogItem();

        var card = new NuvioFocusableCard(
            width: CardW,
            height: CardH,
            normalBackground: NuvioThemeTokens.Surface,
            focusedBackground: NuvioThemeTokens.Surface,
            focusRingColor: Color.Transparent,
            cornerRadius: NuvioUiComponents.CardCornerRadius,
            focusedScale: 1.08f,
            borderless: true,
            enableDepthShadow: true);
        NuvioUiComponents.ApplyRoundedCorners(card, NuvioUiComponents.CardCornerRadius);

        var img = new ImageView
        {
            Position = new Position(0, 0),
            Size = new Size(CardW, CardH),
            FittingMode = FittingModeType.ScaleToFill
        };
        NuvioUiComponents.ApplyRoundedCorners(img, NuvioUiComponents.CardCornerRadius);
        card.Add(img);

        var bottomScrim = PlayerVisualHelper.CreateVerticalGradient(
            0f, 250f, CardW, 140f,
            NuvioThemeTokens.BottomRadius(NuvioUiComponents.CardCornerRadius),
            (0.0f, Color.Transparent),
            (0.60f, NuvioThemeTokens.FromHex("#000000", 0.68f)),
            (1.0f, NuvioThemeTokens.FromHex("#000000", 0.92f)));
        card.Add(bottomScrim);

        if (string.IsNullOrWhiteSpace(item.Poster))
        {
            var titleLbl = new TextLabel
            {
                Position = new Position(16, 304),
                Size = new Size(CardW - 32f, 36),
                Text = item.Name.ToUpperInvariant(),
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 22f,
                TextColor = Color.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
                TextShadow = new TextShadow(Color.Black, new Vector2(0f, 2f), 6f),
                Ellipsis = true
            };
            NuvioUiComponents.ApplyFontWeight(titleLbl, "bold");
            card.Add(titleLbl);
        }

        var catText = item.Type.Equals("series", StringComparison.OrdinalIgnoreCase) ? "Série" : "Filme";
        if (!string.IsNullOrWhiteSpace(item.ReleaseInfo)) catText = $"{catText} · {item.ReleaseInfo}";
        var catLbl = new TextLabel
        {
            Position = new Position(14, CardH - 36f),
            Size = new Size(CardW - 28f, 24),
            Text = catText,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 16f,
            TextColor = new Color(1f, 1f, 1f, 0.85f),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(catLbl, "semibold");
        card.Add(catLbl);

        card.FocusGained += (_, _) =>
        {
            _lastFocusedRow = rowIndex;
            _lastFocusedCol = colIndex;
            HydrateAroundRow(rowIndex);
        };
        card.Activated += (_, _) => ItemActivated?.Invoke(catalog);
        card.LongPressed += (_, _) => ItemLongPressed?.Invoke(catalog);
        return (card, img);
    }

    private void HydrateAroundRow(int centerRow)
    {
        for (int r = Math.Max(0, centerRow - 1); r <= Math.Min(_rowImageTargets.Count - 1, centerRow + 2); r++)
        {
            if (!_hydratedRows.Add(r)) continue;
            foreach (var (img, url) in _rowImageTargets[r])
            {
                if (!string.IsNullOrWhiteSpace(url))
                {
                    _imageCache.LoadInto(img, url, isBackdrop: false, desiredWidth: (int)CardW, desiredHeight: (int)CardH);
                }
            }
        }
    }

    private (NuvioFocusableCard Btn, TextLabel Lbl) CreateFilterPill(string label, string key)
    {
        var btn = new NuvioFocusableCard(
            width: 152f, height: 48f,
            normalBackground: new Color(1f, 1f, 1f, 0.14f),
            focusedBackground: Color.White,
            focusRingColor: Color.Transparent,
            cornerRadius: 24f, focusedScale: 1.07f, borderless: true);
        var lbl = new TextLabel
        {
            Size = new Size(152, 48),
            Text = label,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 20f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(lbl, "semibold");
        btn.Add(lbl);
        btn.FocusGained += (_, _) => lbl.TextColor = NuvioThemeTokens.FromHex("#1C1C1E");
        btn.FocusLost += (_, _) => UpdateFilterColors();
        btn.Activated += (_, _) => SelectFilter(key);
        return (btn, lbl);
    }

    private void UpdateFilterColors()
    {
        ApplyPillState(_filterAllBtn, _filterAllLbl, _filter == "all");
        ApplyPillState(_filterMoviesBtn, _filterMoviesLbl, _filter == "movie");
        ApplyPillState(_filterSeriesBtn, _filterSeriesLbl, _filter == "series");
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

    private static void ApplyPillState(NuvioFocusableCard btn, TextLabel lbl, bool active)
    {
        bool focused = ReferenceEquals(FocusManager.Instance.GetCurrentFocusView(), btn);
        btn.BackgroundColor = focused
            ? Color.White
            : (active ? new Color(1f, 1f, 1f, 0.28f) : new Color(1f, 1f, 1f, 0.14f));
        lbl.TextColor = focused ? NuvioThemeTokens.FromHex("#1C1C1E") : Color.White;
    }
}

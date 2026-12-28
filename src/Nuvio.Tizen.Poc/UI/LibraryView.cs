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
    private const float CardH = 393f;
    private const float CardGap = 28f;
    // 6 * 262 + 5 * 28 = 1712 -> (1920 - 1712) / 2 = 104px simétricos nas duas laterais!
    private const float PaddingLeft = 104f;

    private static readonly Color FilterActiveGlassBg = new(1f, 1f, 1f, 0.20f);
    private static readonly Color FilterInactiveText = new(1f, 1f, 1f, 0.88f);
    private static readonly Color FilterFocusedText = NuvioThemeTokens.FromHex("#111113");

    private readonly PosterImageCache _imageCache;
    private readonly NuvioFocusableCard _filterAllBtn;
    private readonly View _filterAllBlurBg;
    private readonly TextLabel _filterAllLbl;
    private readonly NuvioFocusableCard _filterMoviesBtn;
    private readonly View _filterMoviesBlurBg;
    private readonly TextLabel _filterMoviesLbl;
    private readonly NuvioFocusableCard _filterSeriesBtn;
    private readonly View _filterSeriesBlurBg;
    private readonly TextLabel _filterSeriesLbl;
    private readonly HashSet<string> _filterBlurApplied = new(StringComparer.OrdinalIgnoreCase);
    private readonly View _mdbListsRow;
    private readonly List<(NuvioFocusableCard Btn, TextLabel Lbl, string Key)> _mdbListPills = new();
    private readonly TextLabel _statusLabel;
    private readonly NuvioVerticalList _gridList;

    private readonly List<List<NuvioFocusableCard>> _gridCards = new();
    private readonly List<List<(ImageView Img, string? Url)>> _rowImageTargets = new();
    private readonly HashSet<int> _hydratedRows = new();
    private IReadOnlyList<LibraryItem> _allItems = Array.Empty<LibraryItem>();
    private IReadOnlyList<MdbListLibraryList> _mdbLists = Array.Empty<MdbListLibraryList>();
    private string _itemsSignature = string.Empty;
    private string _listsSignature = string.Empty;
    private string _syncStatusSuffix = string.Empty;
    private string _baseStatusText = string.Empty;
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

        // Filtros em pílulas estilo Temporadas do DetailView (Apple TV Liquid Glass)
        var filterRow = new View
        {
            Position = new Position(PaddingLeft, 98),
            Size = new Size(960, 62),
            Layout = new LinearLayout
            {
                LinearOrientation = LinearLayout.Orientation.Horizontal,
                CellPadding = new Size2D(18, 0),
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        Add(filterRow);

        (_filterAllBtn, _filterAllBlurBg, _filterAllLbl) = CreateFilterPill("Todos", "all");
        (_filterMoviesBtn, _filterMoviesBlurBg, _filterMoviesLbl) = CreateFilterPill("Filmes", "movie");
        (_filterSeriesBtn, _filterSeriesBlurBg, _filterSeriesLbl) = CreateFilterPill("Séries", "series");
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
            Position = new Position(PaddingLeft, 168),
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

    public void SetSyncStatus(string? suffix)
    {
        _syncStatusSuffix = suffix ?? string.Empty;
        ApplyStatusText();
    }

    private void ApplyStatusText()
    {
        _statusLabel.Text = string.IsNullOrWhiteSpace(_syncStatusSuffix)
            ? _baseStatusText
            : (string.IsNullOrWhiteSpace(_baseStatusText) ? _syncStatusSuffix : $"{_baseStatusText} · {_syncStatusSuffix}");
    }

    public void UpdateItems(IReadOnlyList<LibraryItem> items, bool renderNow = false)
    {
        var sig = BuildItemsSignature(items);
        bool changed = !string.Equals(sig, _itemsSignature, StringComparison.Ordinal);
        _allItems = items;
        if (changed)
        {
            _itemsSignature = sig;
            _gridDirty = true;
        }
        if (_gridDirty && (renderNow || Visibility))
        {
            RebuildGrid();
        }
    }

    public void UpdateMdbListLists(IReadOnlyList<MdbListLibraryList> lists, IReadOnlyList<string>? hiddenKeys = null, bool renderNow = false)
    {
        var hidden = hiddenKeys is { Count: > 0 }
            ? new HashSet<string>(hiddenKeys, StringComparer.OrdinalIgnoreCase)
            : null;
        var visibleLists = lists
            .Where(l => hidden is null || !hidden.Contains(l.Key))
            .ToList();
        var sig = BuildListsSignature(visibleLists);
        bool changed = !string.Equals(sig, _listsSignature, StringComparison.Ordinal);
        _mdbLists = visibleLists;
        if (_activeSourceKey != "library" && !_mdbLists.Any(l => string.Equals(l.Key, _activeSourceKey, StringComparison.OrdinalIgnoreCase)))
        {
            _activeSourceKey = "library";
            changed = true;
        }
        if (changed)
        {
            _listsSignature = sig;
            RebuildMdbListPills();
            _gridDirty = true;
        }
        if (_gridDirty && (renderNow || Visibility))
        {
            RebuildGrid();
        }
    }

    private static string BuildItemsSignature(IReadOnlyList<LibraryItem> items)
    {
        if (items.Count == 0) return "0";
        var sb = new System.Text.StringBuilder(items.Count * 18);
        sb.Append(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            var it = items[i];
            sb.Append('|').Append(it.Id).Append(':').Append(it.Type).Append(':').Append(it.Poster ?? string.Empty);
        }
        return sb.ToString();
    }

    private static string BuildListsSignature(IReadOnlyList<MdbListLibraryList> lists)
    {
        if (lists.Count == 0) return "0";
        var sb = new System.Text.StringBuilder(lists.Count * 32);
        sb.Append(lists.Count);
        for (int i = 0; i < lists.Count; i++)
        {
            var l = lists[i];
            sb.Append('|').Append(l.Key).Append('=').Append(l.Name).Append('(').Append(l.Items.Count).Append(')');
            if (l.Items.Count > 0)
            {
                sb.Append(':').Append(l.Items[0].Id).Append(':').Append(l.Items[^1].Id);
            }
        }
        return sb.ToString();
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
            btn.SetNormalBackground(active ? new Color(1f, 1f, 1f, 0.28f) : new Color(1f, 1f, 1f, 0.11f));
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
            _baseStatusText = L.T("library.empty_title");
            ApplyStatusText();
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

        _baseStatusText = $"{filtered.Count} {(filtered.Count == 1 ? "título" : "títulos")} · Segure OK para opções";
        ApplyStatusText();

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
                var posterUrl = ResolvePosterUrl(item);
                var (card, img) = CreateHomeStyleCard(item, posterUrl, rowIndex, col);
                card.Position = new Position(PaddingLeft + col * (CardW + CardGap), 22f);
                if (col == 0) card.KeyEvent += OnLeftEdgeOpenSidebar;
                rowPanel.Add(card);
                rowCards.Add(card);
                rowTargets.Add((img, posterUrl));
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

    private static string? ResolvePosterUrl(LibraryItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.Poster))
        {
            var trimmed = item.Poster.Trim();
            if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return trimmed;
            }
            if (trimmed.StartsWith("//", StringComparison.Ordinal))
            {
                return "https:" + trimmed;
            }
            if (trimmed.StartsWith("/", StringComparison.Ordinal))
            {
                return "https://image.tmdb.org/t/p/w500" + trimmed;
            }
        }

        if (!string.IsNullOrWhiteSpace(item.Id) &&
            item.Id.StartsWith("tt", StringComparison.OrdinalIgnoreCase))
        {
            return $"https://images.metahub.space/poster/medium/{item.Id}/img";
        }

        return null;
    }

    private (NuvioFocusableCard Card, ImageView Img) CreateHomeStyleCard(LibraryItem item, string? posterUrl, int rowIndex, int colIndex)
    {
        var catalog = item.ToCatalogItem();
        if (string.IsNullOrWhiteSpace(catalog.Poster) && !string.IsNullOrWhiteSpace(posterUrl))
        {
            catalog = catalog with { Poster = posterUrl };
        }

        var cardBacking = NuvioThemeTokens.FromHex("#141418");
        var card = new NuvioFocusableCard(
            width: CardW,
            height: CardH,
            normalBackground: cardBacking,
            focusedBackground: cardBacking,
            focusRingColor: Color.Transparent,
            cornerRadius: NuvioUiComponents.CardCornerRadius,
            focusedScale: 1.08f,
            borderless: true,
            enableDepthShadow: true);
        NuvioUiComponents.ApplyRoundedCorners(card, NuvioUiComponents.CardCornerRadius);

        // Recua 1.5px na base como na Home para o bottomScrim cobrir 100% da curva inferior
        var img = new ImageView
        {
            Position = new Position(0, 0),
            Size = new Size(CardW, CardH - 1.5f),
            FittingMode = FittingModeType.ScaleToFill,
            Opacity = 0f
        };
        NuvioUiComponents.ApplyRoundedCorners(img, NuvioUiComponents.CardCornerRadius);
        card.Add(img);

        var bottomScrim = PlayerVisualHelper.CreateVerticalGradient(
            0f, 253f, CardW, 140f,
            NuvioThemeTokens.BottomRadius(NuvioUiComponents.CardCornerRadius),
            (0.0f, Color.Transparent),
            (0.52f, NuvioThemeTokens.FromHex("#1A1D24", 0.28f)),
            (1.0f, NuvioThemeTokens.FromHex("#14171E", 0.62f)));
        card.Add(bottomScrim);

        if (string.IsNullOrWhiteSpace(posterUrl))
        {
            var titleLbl = new TextLabel
            {
                Position = new Position(16, 308),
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
        var unfocusedCatColor = new Color(0.92f, 0.94f, 0.97f, 0.84f);
        var catLbl = new TextLabel
        {
            Position = new Position(14, 348),
            Size = new Size(CardW - 28f, 32),
            Text = catText,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 22f,
            TextColor = unfocusedCatColor,
            TextShadow = new TextShadow(new Color(0f, 0f, 0f, 0.34f), new Vector2(0f, 1.5f), 5f),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(catLbl, "extraBold");
        card.Add(catLbl);

        card.FocusGained += (_, _) =>
        {
            _lastFocusedRow = rowIndex;
            _lastFocusedCol = colIndex;
            catLbl.TextColor = Color.White;
            HydrateAroundRow(rowIndex);
        };
        card.FocusLost += (_, _) => catLbl.TextColor = unfocusedCatColor;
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
                    _imageCache.LoadInto(img, url, isBackdrop: false, desiredWidth: (int)CardW, desiredHeight: (int)CardH, fadeInOnLoad: true);
                }
            }
        }
    }

    private (NuvioFocusableCard Btn, View BlurBg, TextLabel Lbl) CreateFilterPill(string label, string key)
    {
        const float pillW = 162f;
        const float pillH = 54f;
        const float pillRadius = 27f;

        var btn = new NuvioFocusableCard(
            width: pillW,
            height: pillH,
            normalBackground: Color.Transparent,
            focusedBackground: Color.White,
            focusRingColor: Color.Transparent,
            cornerRadius: pillRadius,
            focusedScale: 1.05f,
            borderless: true,
            animateBackgroundFill: true,
            focusAnimDurationMs: 170);

        var blurBg = new View
        {
            Position = new Position(0, 0),
            Size = new Size(pillW, pillH),
            BackgroundColor = FilterActiveGlassBg,
            CornerRadius = NuvioThemeTokens.UniformRadius(pillRadius),
            CornerRadiusPolicy = VisualTransformPolicyType.Absolute
        };
        blurBg.Hide();
        btn.Add(blurBg);

        var lbl = new TextLabel
        {
            Size = new Size(pillW, pillH),
            Text = label,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 25f,
            TextColor = FilterInactiveText,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(lbl, "bold");
        btn.Add(lbl);

        btn.FocusGained += (_, _) =>
        {
            blurBg.Hide();
            lbl.TextColor = FilterFocusedText;
        };
        btn.FocusLost += (_, _) => UpdateFilterColors();
        btn.Activated += (_, _) => SelectFilter(key);
        return (btn, blurBg, lbl);
    }

    private void UpdateFilterColors()
    {
        ApplyPillState("all", _filterAllBtn, _filterAllBlurBg, _filterAllLbl, _filter == "all");
        ApplyPillState("movie", _filterMoviesBtn, _filterMoviesBlurBg, _filterMoviesLbl, _filter == "movie");
        ApplyPillState("series", _filterSeriesBtn, _filterSeriesBlurBg, _filterSeriesLbl, _filter == "series");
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

    private void ApplyPillState(string key, NuvioFocusableCard btn, View blurBg, TextLabel lbl, bool active)
    {
        bool focused = ReferenceEquals(FocusManager.Instance.GetCurrentFocusView(), btn);
        if (focused)
        {
            blurBg.Hide();
            lbl.TextColor = FilterFocusedText;
        }
        else if (active)
        {
            if (_filterBlurApplied.Add(key))
            {
                UiAnimationHelper.TryApplyBackgroundBlur(blurBg, 22f);
            }
            blurBg.Show();
            lbl.TextColor = Color.White;
        }
        else
        {
            blurBg.Hide();
            lbl.TextColor = FilterInactiveText;
        }
    }
}

using Nuvio.Tizen.Core.Localization;
using Nuvio.Tizen.Core.Metadata;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Poc.Theme;
using Nuvio.Tizen.Poc.UI.Player;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Full-bleed 1920x1080 Nuvio TV Collections view aligned 1:1 with HomeCatalogView:
/// - Landing: Home-identical Hero showcase (adaptive frosted extraBold description, Home primary pill + bare chevron,
///   centered pagination capsule) with Featured Collections row using Continue Watching frosted glass blur cards,
///   and collection rows using Home poster cards with frosted glass Type · Year typography.
/// - Detail: Full-bleed slate screen with Home-identical 262x393 poster cards displaying Type · Year · ★ Rating
///   in the same Home extraBold frosted glass lettering.
/// </summary>
public sealed class CollectionsView : View
{
    private const float RowPaddingLeft = 88f;
    private const float HeroRowsPeekY = 886f;
    private const float HeroRowsFeaturedY = 744f;
    private const float HeroBottomScrimY = 700f;
    private const float HeroBottomScrimH = 380f;

    private const float FeaturedCardW = 364f;
    private const float FeaturedCardH = 248f;

    private const int DetailGridCols = 6;
    private const float PosterCardW = 262f;
    private const float PosterCardH = 393f;
    private const float PosterCardGap = 34f;
    private const int PosterLogoW = 218;
    private const int PosterLogoH = 62;

    private enum HeroStage
    {
        Expanded,
        FeaturedRow,
        Collapsed
    }

    private sealed class ThematicCardState
    {
        public View BottomScrim { get; }
        public TextLabel PrimaryText { get; }
        public ImageView? SecondaryIcon { get; }
        public bool IsFrostedBlurCard { get; }
        public int DesiredWidth { get; }
        public Color UnfocusedTextColor { get; set; } = new Color(0.92f, 0.94f, 0.97f, 0.84f);
        public Color FocusedTextColor { get; set; } = new Color(1f, 1f, 1f, 0.98f);
        public bool IsFocused { get; set; }
        public string? CurrentAccentUrl { get; set; }

        public ThematicCardState(View bottomScrim, TextLabel primaryText, ImageView? secondaryIcon, bool isFrostedBlurCard, int desiredWidth)
        {
            BottomScrim = bottomScrim;
            PrimaryText = primaryText;
            SecondaryIcon = secondaryIcon;
            IsFrostedBlurCard = isFrostedBlurCard;
            DesiredWidth = desiredWidth;
        }
    }

    private sealed record RowImageTarget(
        ImageView Img,
        string? Url,
        bool IsBackdrop,
        int W,
        int H,
        bool FadeIn,
        ThematicCardState? ThematicState,
        ImageView? FrostBlurImg = null);

    private sealed record CollectionEntry(
        string Key,
        string Title,
        string Eyebrow,
        string Overview,
        string? BackdropUrl,
        bool IsTmdb,
        int TmdbId,
        IReadOnlyList<CatalogItem> Items);

    private sealed record ShelfRowBinding(
        string Key,
        NuvioScrollRow ScrollRow,
        List<RowImageTarget> ImageTargets);

    private readonly PosterImageCache _imageCache;
    private View? _topNavReturnTarget;

    // ── Store Landing Layer (Full-Bleed 1920x1080, Home-identical Hero + Scrollable Collection Rows) ──
    private readonly View _storeContainer;
    private readonly ImageView _heroBackdrop;
    private readonly View _heroLeftScrim;
    private readonly View _heroBottomScrim;
    private readonly View _heroContentLayer;
    private readonly TextLabel _heroTitle;
    private readonly TextLabel _heroEyebrow;
    private readonly TextLabel _heroOverview;
    private readonly NuvioFocusableCard _exploreBtn;
    private readonly NuvioFocusableCard _nextHeroBtn;
    private readonly View _heroDotsHost;
    private readonly View _rowsBackdrop;
    private readonly NuvioVerticalList _rowsList;

    // ── Collection Detail Layer (Full-Bleed 1920x1080) ──
    private readonly View _detailContainer;
    private readonly ImageView _detailTintBackdrop;
    private readonly TextLabel _detailTitle;
    private readonly TextLabel _detailSubtitle;
    private readonly NuvioScrollRow _detailStripRow;
    private readonly NuvioVerticalList _detailGridList;
    private readonly NuvioFocusableCard _detailBackBtn;

    private readonly List<CollectionEntry> _entries = new();
    private readonly Dictionary<int, TmdbCollectionInfo> _tmdbCache = new();
    private readonly List<ShelfRowBinding> _rowBindings = new();
    private readonly HashSet<int> _hydratedRows = new();
    private readonly List<View> _detailGridFirstRow = new();
    private int _heroIndex;
    private string? _heroAccentUrl;
    private HeroStage _heroStage = HeroStage.Expanded;
    private bool _inDetailView;
    private Animation? _heroAnim;

    public event Action<int, string>? TmdbCollectionSelected;
    public event Action<CatalogItem>? ItemActivated;
    public event Action<CatalogItem>? ItemLongPressed;

    public CollectionsView(PosterImageCache imageCache)
    {
        _imageCache = imageCache;
        Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight);
        Position = new Position(0, 0);
        BackgroundColor = NuvioThemeTokens.SlateBackground;
        ClippingMode = ClippingModeType.ClipToBoundingBox;

        // ══════════════════════════════════════════════════════════════════
        // 1. STORE LANDING VIEW (Full-Bleed 1920x1080 — Home-identical Hero)
        // ══════════════════════════════════════════════════════════════════
        _storeContainer = new View
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            BackgroundColor = NuvioThemeTokens.SlateBackground,
            ClippingMode = ClippingModeType.ClipToBoundingBox
        };
        Add(_storeContainer);

        _heroBackdrop = new ImageView
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            FittingMode = FittingModeType.ScaleToFill,
            BackgroundColor = NuvioThemeTokens.FromHex("#1B2234")
        };
        _storeContainer.Add(_heroBackdrop);

        _heroLeftScrim = PlayerVisualHelper.CreateHorizontalGradient(
            0f, 0f, 1100f, NuvioThemeTokens.ViewportHeight,
            (0.0f, NuvioThemeTokens.FromHex("#000000", 0.72f)),
            (0.50f, NuvioThemeTokens.FromHex("#000000", 0.24f)),
            (1.0f, Color.Transparent));
        _storeContainer.Add(_heroLeftScrim);

        _heroBottomScrim = PlayerVisualHelper.CreateVerticalGradient(
            0f, HeroBottomScrimY, NuvioThemeTokens.ViewportWidth, HeroBottomScrimH,
            (0.0f, Color.Transparent),
            (0.45f, NuvioThemeTokens.FromHex("#000000", 0.14f)),
            (0.78f, NuvioThemeTokens.FromHex("#000000", 0.34f)),
            (1.0f, NuvioThemeTokens.FromHex("#000000", 0.52f)));
        _storeContainer.Add(_heroBottomScrim);

        _heroContentLayer = new View
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, 890f),
            BackgroundColor = Color.Transparent
        };
        _storeContainer.Add(_heroContentLayer);

        _heroTitle = new TextLabel
        {
            Position = new Position(68, 412),
            Size = new Size(820, 132),
            Text = L.T("collections.title"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 64f,
            TextColor = Color.White,
            MultiLine = true,
            Ellipsis = true,
            VerticalAlignment = VerticalAlignment.Bottom,
            TextShadow = new TextShadow(Color.Black, new Vector2(0f, 3f), 8f)
        };
        NuvioUiComponents.ApplyFontWeight(_heroTitle, "bold");
        _heroContentLayer.Add(_heroTitle);

        _heroEyebrow = new TextLabel
        {
            Position = new Position(68, 556),
            Size = new Size(1280, 40),
            Text = L.T("collections.subtitle"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 26.5f,
            TextColor = new Color(0.96f, 0.97f, 0.99f, 0.95f),
            TextShadow = new TextShadow(new Color(0f, 0f, 0f, 0.34f), new Vector2(0f, 1.5f), 5f),
            VerticalAlignment = VerticalAlignment.Center,
            MultiLine = false,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(_heroEyebrow, "extraBold");
        _heroContentLayer.Add(_heroEyebrow);

        _heroOverview = new TextLabel
        {
            Position = new Position(68, 604),
            Size = new Size(760, 118),
            Text = L.T("collections.description"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 24.5f,
            TextColor = new Color(0.92f, 0.94f, 0.97f, 0.82f),
            TextShadow = new TextShadow(new Color(0f, 0f, 0f, 0.30f), new Vector2(0f, 1.5f), 6f),
            MultiLine = true,
            LineWrapMode = LineWrapMode.Word,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(_heroOverview, "extraBold");
        _heroContentLayer.Add(_heroOverview);

        // Universal Nuvio TV Hero Action Buttons (idênticos ao destaque da Home)
        _exploreBtn = NuvioUiComponents.CreatePrimaryPillButton(
            68f, 732f, 250f, 64f,
            text: "Explorar",
            leadingIconFile: "ic_nuvio_play.svg",
            out _,
            out _);
        _exploreBtn.FocusGained += (_, _) => SetHeroStage(HeroStage.Expanded);
        _exploreBtn.Activated += (_, _) => OpenHeroCollection();
        _heroContentLayer.Add(_exploreBtn);

        _nextHeroBtn = NuvioUiComponents.CreateBareChevronButton(
            338f, 734f, "ic_nuvio_chevron_right.svg",
            out _,
            diameter: 60f, iconSize: 28f);
        _nextHeroBtn.FocusGained += (_, _) => SetHeroStage(HeroStage.Expanded);
        _nextHeroBtn.Activated += (_, _) => CycleHeroSlide(+1);
        _nextHeroBtn.KeyEvent += (_, e) =>
        {
            if (e.Key.State == Key.StateType.Down &&
                string.Equals(e.Key.KeyPressedName, "Right", StringComparison.OrdinalIgnoreCase))
            {
                CycleHeroSlide(+1);
                return true;
            }
            return false;
        };
        _heroContentLayer.Add(_nextHeroBtn);

        _exploreBtn.RightFocusableView = _nextHeroBtn;
        _nextHeroBtn.LeftFocusableView = _exploreBtn;

        _heroDotsHost = new View
        {
            Position = new Position(780, 842),
            Size = new Size(360, 26),
            BackgroundColor = Color.Transparent
        };
        _heroContentLayer.Add(_heroDotsHost);

        // Smooth Home-style slate backdrop revealed when scrolling down through collection shelves
        _rowsBackdrop = new View
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            BackgroundColor = NuvioThemeTokens.SlateBackground,
            Opacity = 0f
        };
        _storeContainer.Add(_rowsBackdrop);

        // Vertical scrollable list peeking at Home's HeroRowsPeekY (886), lifting cleanly on Row 0 and collapsing to 96 on Row 1+
        _rowsList = new NuvioVerticalList(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight - 96f, gap: 28f)
        {
            Position = new Position(0, HeroRowsPeekY),
            FirstRowTopPadding = 0f
        };
        _storeContainer.Add(_rowsList);

        // ══════════════════════════════════════════════════════════════════
        // 2. COLLECTION DETAIL VIEW (Full-Bleed 1920x1080, mesmo fundo cinza da Home)
        // ══════════════════════════════════════════════════════════════════
        _detailContainer = new View
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            BackgroundColor = NuvioThemeTokens.SlateBackground,
            ClippingMode = ClippingModeType.ClipToBoundingBox
        };

        _detailTintBackdrop = new ImageView
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            FittingMode = FittingModeType.ScaleToFill,
            Opacity = 0f
        };
        _detailTintBackdrop.Hide();
        _detailContainer.Add(_detailTintBackdrop);

        _detailTitle = new TextLabel
        {
            Position = new Position(120, 74),
            Size = new Size(1680, 68),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 50f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextShadow = new TextShadow(Color.Black, new Vector2(0f, 3f), 8f),
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(_detailTitle, "bold");
        _detailContainer.Add(_detailTitle);

        _detailSubtitle = new TextLabel
        {
            Position = new Position(220, 148),
            Size = new Size(1480, 62),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 22.5f,
            TextColor = new Color(0.92f, 0.94f, 0.97f, 0.82f),
            TextShadow = new TextShadow(new Color(0f, 0f, 0f, 0.30f), new Vector2(0f, 1.5f), 6f),
            HorizontalAlignment = HorizontalAlignment.Center,
            MultiLine = true,
            LineWrapMode = LineWrapMode.Word,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(_detailSubtitle, "extraBold");
        _detailContainer.Add(_detailSubtitle);

        // Single centered horizontal strip for compact sagas (<= 6 titles)
        _detailStripRow = new NuvioScrollRow(NuvioThemeTokens.ViewportWidth, 490f, itemWidth: PosterCardW, gap: PosterCardGap, paddingLeft: RowPaddingLeft, paddingTop: 32f)
        {
            Position = new Position(0, 260)
        };
        _detailContainer.Add(_detailStripRow);

        // 6-column vertical scrollable grid for larger collections (> 6 titles)
        _detailGridList = new NuvioVerticalList(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight - 232f, gap: 22f)
        {
            Position = new Position(0, 232)
        };
        _detailGridList.Hide();
        _detailContainer.Add(_detailGridList);

        _detailBackBtn = NuvioUiComponents.CreatePrimaryPillButton(
            (NuvioThemeTokens.ViewportWidth - 284f) / 2f, 900f, 284f, 60f,
            text: L.T("collections.back"),
            leadingIconFile: null,
            out _,
            out _);
        _detailBackBtn.Activated += (_, _) => CloseDetailView();
        _detailContainer.Add(_detailBackBtn);

        _detailContainer.Hide();
        Add(_detailContainer);

        BindCollections(Array.Empty<SyncedCollectionSummary>());
    }

    public bool IsDetailOpen => _inDetailView;

    public bool HandleBackKey()
    {
        if (!_inDetailView) return false;
        CloseDetailView();
        return true;
    }

    public View? GetPrimaryFocusView()
    {
        if (_inDetailView)
        {
            if (_detailGridList.Visibility && _detailGridFirstRow.Count > 0) return _detailGridFirstRow[0];
            return _detailStripRow.FirstItem ?? _detailBackBtn;
        }
        return _exploreBtn;
    }

    public void BindTopExitView(View? topNav)
    {
        _topNavReturnTarget = topNav;
        _exploreBtn.UpFocusableView = topNav;
        _nextHeroBtn.UpFocusableView = topNav;
        if (_detailStripRow.FirstItem is not null)
        {
            _detailStripRow.BindVerticalNeighbors(topNav, _detailBackBtn);
        }
        foreach (var v in _detailGridFirstRow)
        {
            v.UpFocusableView = topNav;
        }
    }

    public void BindCollections(IReadOnlyList<SyncedCollectionSummary> synced)
    {
        _entries.Clear();

        foreach (var col in synced)
        {
            var backdrop = !string.IsNullOrWhiteSpace(col.Backdrop)
                ? col.Backdrop
                : col.Items.FirstOrDefault(i => !string.IsNullOrWhiteSpace(i.Background))?.Background
                  ?? col.Items.FirstOrDefault(i => !string.IsNullOrWhiteSpace(i.Poster))?.Poster;
            string countText = col.Items.Count == 1 ? "1 título" : $"{col.Items.Count} títulos";
            _entries.Add(new CollectionEntry(
                Key: $"sync:{col.Id}",
                Title: col.Title,
                Eyebrow: $"Coleção · {countText}",
                Overview: "Seleção personalizada sincronizada com a sua conta Nuvio.",
                BackdropUrl: backdrop,
                IsTmdb: false,
                TmdbId: 0,
                Items: col.Items));
        }

        foreach (var (id, name) in TmdbMetadataClient.CuratedCollectionPresets)
        {
            if (_tmdbCache.TryGetValue(id, out var cached))
            {
                string countText = cached.Parts.Count == 1 ? "1 filme" : $"{cached.Parts.Count} filmes";
                _entries.Add(new CollectionEntry(
                    Key: $"tmdb:{id}",
                    Title: string.IsNullOrWhiteSpace(cached.Name) ? name : cached.Name,
                    Eyebrow: $"Saga Oficial · {countText}",
                    Overview: string.IsNullOrWhiteSpace(cached.Overview)
                        ? "Todos os filmes da saga reunidos em ordem cronológica."
                        : cached.Overview!,
                    BackdropUrl: cached.Backdrop ?? cached.Poster,
                    IsTmdb: true,
                    TmdbId: id,
                    Items: cached.Parts));
            }
            else
            {
                _entries.Add(new CollectionEntry(
                    Key: $"tmdb:{id}",
                    Title: name,
                    Eyebrow: "Saga Oficial",
                    Overview: "Todos os filmes da saga reunidos em ordem cronológica.",
                    BackdropUrl: null,
                    IsTmdb: true,
                    TmdbId: id,
                    Items: Array.Empty<CatalogItem>()));
            }
        }

        RebuildLandingShelves();
        _heroIndex = Math.Clamp(_heroIndex, 0, Math.Max(0, _entries.Count - 1));
        UpdateHeroDisplay();
    }

    /// <summary>
    /// Enriches a TMDB Saga in the background (Hero backdrop + its own collection shelf row)
    /// WITHOUT forcing navigation into the Detail view.
    /// </summary>
    public void EnrichTmdbCollection(TmdbCollectionInfo info)
    {
        _tmdbCache[info.Id] = info;
        string countText = info.Parts.Count == 1 ? "1 filme" : $"{info.Parts.Count} filmes";
        int existingIdx = _entries.FindIndex(e => e.IsTmdb && e.TmdbId == info.Id);
        if (existingIdx >= 0)
        {
            var cur = _entries[existingIdx];
            _entries[existingIdx] = cur with
            {
                Title = string.IsNullOrWhiteSpace(info.Name) ? cur.Title : info.Name,
                Eyebrow = $"Saga Oficial · {countText}",
                Overview = string.IsNullOrWhiteSpace(info.Overview) ? cur.Overview : info.Overview!,
                BackdropUrl = info.Backdrop ?? info.Poster ?? cur.BackdropUrl,
                Items = info.Parts
            };
        }
        else
        {
            _entries.Add(new CollectionEntry(
                Key: $"tmdb:{info.Id}",
                Title: info.Name,
                Eyebrow: $"Saga Oficial · {countText}",
                Overview: string.IsNullOrWhiteSpace(info.Overview)
                    ? "Todos os filmes da saga reunidos em ordem cronológica."
                    : info.Overview!,
                BackdropUrl: info.Backdrop ?? info.Poster,
                IsTmdb: true,
                TmdbId: info.Id,
                Items: info.Parts));
        }

        if (!_inDetailView)
        {
            bool heroFocused = ReferenceEquals(FocusManager.Instance.GetCurrentFocusView(), _exploreBtn)
                            || ReferenceEquals(FocusManager.Instance.GetCurrentFocusView(), _nextHeroBtn);
            RebuildLandingShelves();
            UpdateHeroDisplay();
            if (heroFocused)
            {
                FocusManager.Instance.SetCurrentFocusView(_exploreBtn);
            }
        }
    }

    public void BindTmdbCollection(TmdbCollectionInfo info)
    {
        _tmdbCache[info.Id] = info;
        string countText = info.Parts.Count == 1 ? "1 filme" : $"{info.Parts.Count} filmes";
        int existingIdx = _entries.FindIndex(e => e.IsTmdb && e.TmdbId == info.Id);
        if (existingIdx >= 0)
        {
            var cur = _entries[existingIdx];
            _entries[existingIdx] = cur with
            {
                Title = string.IsNullOrWhiteSpace(info.Name) ? cur.Title : info.Name,
                Eyebrow = $"Saga Oficial · {countText}",
                Overview = string.IsNullOrWhiteSpace(info.Overview) ? cur.Overview : info.Overview!,
                BackdropUrl = info.Backdrop ?? info.Poster ?? cur.BackdropUrl,
                Items = info.Parts
            };
        }

        BindItems(info.Name, info.Overview ?? "Ordem cronológica", info.Parts, focusResults: true, backdropUrl: info.Backdrop);
    }

    public void BindItems(string title, string? overview, IReadOnlyList<CatalogItem> items, bool focusResults, string? backdropUrl = null)
    {
        _detailTitle.Text = items.Count > 0 ? $"{title} ({items.Count})" : title;
        _detailSubtitle.Text = string.IsNullOrWhiteSpace(overview)
            ? "Selecione qualquer título para abrir detalhes e reproduzir."
            : overview;

        _ = backdropUrl;

        _detailStripRow.ClearItems();
        _detailGridList.ClearEntries();
        _detailGridFirstRow.Clear();

        bool useGrid = items.Count > DetailGridCols;
        if (!useGrid)
        {
            _detailGridList.Hide();
            _detailStripRow.Show();
            _detailBackBtn.Show();

            foreach (var item in items)
            {
                var card = CreateDetailPosterCard(item);
                _detailStripRow.AddItem(card);
            }

            _detailStripRow.BindVerticalNeighbors(_topNavReturnTarget, _detailBackBtn);
            _detailBackBtn.UpFocusableView = _detailStripRow.FirstItem ?? _topNavReturnTarget;
        }
        else
        {
            _detailStripRow.Hide();
            _detailBackBtn.Hide();
            _detailGridList.Show();

            var rows = new List<List<NuvioFocusableCard>>();
            for (int start = 0; start < items.Count; start += DetailGridCols)
            {
                var rowPanel = new View
                {
                    Size = new Size(NuvioThemeTokens.ViewportWidth, PosterCardH + 46f),
                    BackgroundColor = Color.Transparent
                };
                var rowCards = new List<NuvioFocusableCard>();
                int end = Math.Min(items.Count, start + DetailGridCols);
                for (int idx = start; idx < end; idx++)
                {
                    int col = idx - start;
                    var card = CreateDetailPosterCard(items[idx]);
                    card.Position = new Position(RowPaddingLeft + col * (PosterCardW + PosterCardGap), 20f);
                    rowPanel.Add(card);
                    rowCards.Add(card);
                }

                for (int c = 0; c < rowCards.Count; c++)
                {
                    if (c > 0) rowCards[c].LeftFocusableView = rowCards[c - 1];
                    if (c + 1 < rowCards.Count) rowCards[c].RightFocusableView = rowCards[c + 1];
                }

                if (rows.Count == 0)
                {
                    _detailGridFirstRow.AddRange(rowCards);
                }
                rows.Add(rowCards);
                _detailGridList.AddEntry(rowPanel, PosterCardH + 46f, rowCards.ToArray());
            }

            for (int r = 0; r < rows.Count; r++)
            {
                for (int c = 0; c < rows[r].Count; c++)
                {
                    rows[r][c].UpFocusableView = r == 0
                        ? _topNavReturnTarget
                        : rows[r - 1][Math.Min(c, rows[r - 1].Count - 1)];
                    if (r + 1 < rows.Count)
                    {
                        rows[r][c].DownFocusableView = rows[r + 1][Math.Min(c, rows[r + 1].Count - 1)];
                    }
                }
            }
        }

        _inDetailView = true;
        _storeContainer.Hide();
        _detailContainer.Show();
        _detailContainer.RaiseToTop();

        if (focusResults)
        {
            View? target = useGrid
                ? (_detailGridFirstRow.Count > 0 ? _detailGridFirstRow[0] : _detailBackBtn)
                : (_detailStripRow.FirstItem ?? _detailBackBtn);
            FocusManager.Instance.SetCurrentFocusView(target);
        }
    }

    private void RebuildLandingShelves()
    {
        foreach (var binding in _rowBindings)
        {
            foreach (var target in binding.ImageTargets)
            {
                _imageCache.ReleaseFrom(target.Img);
                if (target.FrostBlurImg is not null) _imageCache.ReleaseFrom(target.FrostBlurImg);
            }
        }

        _rowsList.ClearEntries();
        _rowBindings.Clear();
        _hydratedRows.Clear();

        // ── Row 0: Coleções em Destaque (vidro fosco idêntico ao Continuar Assistindo da Home) ──
        if (_entries.Count > 0)
        {
            const float scrollRowH = 296f;
            const float containerH = 334f;
            int rowIdx = _rowBindings.Count;

            var container = new View
            {
                Size = new Size(NuvioThemeTokens.ViewportWidth, containerH),
                BackgroundColor = Color.Transparent
            };
            container.Add(NuvioUiComponents.CreateSectionHeader(L.T("collections.featured"), x: RowPaddingLeft, y: 8f, width: 1500f, pixelSize: 31f));

            var scrollRow = new NuvioScrollRow(NuvioThemeTokens.ViewportWidth, scrollRowH, itemWidth: FeaturedCardW, gap: 32f, paddingLeft: RowPaddingLeft, paddingTop: 22f)
            {
                Position = new Position(0, 44)
            };
            container.Add(scrollRow);

            var targets = new List<RowImageTarget>();
            var focusChildren = new List<View>();

            for (int i = 0; i < _entries.Count; i++)
            {
                int idx = i;
                var entry = _entries[i];
                var (card, bgImg, frostBlurImg, thematicState) = CreateRankedCollectionCard(idx + 1, entry, () =>
                {
                    _heroIndex = idx;
                    UpdateHeroDisplay();
                    OnRowEntered(rowIdx);
                }, () =>
                {
                    _heroIndex = idx;
                    OpenEntry(entry);
                });
                scrollRow.AddItem(card);
                targets.Add(new RowImageTarget(bgImg, entry.BackdropUrl, IsBackdrop: true, (int)FeaturedCardW, (int)FeaturedCardH, FadeIn: true, thematicState, frostBlurImg));
                focusChildren.Add(card);
            }

            _rowsList.AddEntry(container, containerH, focusChildren.ToArray());
            _rowBindings.Add(new ShelfRowBinding("featured_collections", scrollRow, targets));
        }

        // ── Rows 1..N: Fileiras por coleção (cards idênticos à Home com Tipo · Ano em vidro fosco) ──
        foreach (var entry in _entries)
        {
            if (entry.Items.Count == 0) continue;

            int rowIdx = _rowBindings.Count;
            const float scrollRowH = 443f;
            const float containerH = 486f;

            var container = new View
            {
                Size = new Size(NuvioThemeTokens.ViewportWidth, containerH),
                BackgroundColor = Color.Transparent
            };
            container.Add(NuvioUiComponents.CreateSectionHeader(entry.Title, x: RowPaddingLeft, y: 10f, width: 1500f, pixelSize: 31f));

            var scrollRow = new NuvioScrollRow(NuvioThemeTokens.ViewportWidth, scrollRowH, itemWidth: PosterCardW, gap: PosterCardGap, paddingLeft: RowPaddingLeft, paddingTop: 24f)
            {
                Position = new Position(0, 44)
            };
            container.Add(scrollRow);

            var targets = new List<RowImageTarget>();
            var focusChildren = new List<View>();
            int visibleCount = Math.Min(12, entry.Items.Count);

            for (int i = 0; i < visibleCount; i++)
            {
                var item = entry.Items[i];
                var (card, posterImg, logoImg, thematicState) = CreateHomeStyleCollectionItemCard(item, () => OnRowEntered(rowIdx));
                scrollRow.AddItem(card);
                var artUrl = item.IsLandscapePoster ? null : item.Poster;
                targets.Add(new RowImageTarget(posterImg, artUrl, IsBackdrop: false, (int)PosterCardW, (int)PosterCardH, FadeIn: true, thematicState));
                var logoUrl = item.HasCleanTextlessPoster && !string.IsNullOrWhiteSpace(item.Logo) ? item.Logo : null;
                targets.Add(new RowImageTarget(logoImg, logoUrl, IsBackdrop: false, PosterLogoW, PosterLogoH, FadeIn: false, ThematicState: null));
                focusChildren.Add(card);
            }

            var capturedEntry = entry;
            var seeAll = new NuvioFocusableCard(PosterCardW, PosterCardH, NuvioThemeTokens.FromHex("#141418"), NuvioThemeTokens.Accent, Color.Transparent, NuvioUiComponents.CardCornerRadius, 1.08f, borderless: true, enableDepthShadow: true);
            NuvioUiComponents.ApplyRoundedCorners(seeAll, NuvioUiComponents.CardCornerRadius);
            var seeAllLbl = new TextLabel
            {
                Size = new Size(PosterCardW, PosterCardH),
                Text = L.T("collections.view_collection"),
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 24f,
                TextColor = Color.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            NuvioUiComponents.ApplyFontWeight(seeAllLbl, "bold");
            seeAll.Add(seeAllLbl);
            seeAll.FocusGained += (_, _) =>
            {
                seeAllLbl.TextColor = Color.Black;
                OnRowEntered(rowIdx);
            };
            seeAll.FocusLost += (_, _) => seeAllLbl.TextColor = Color.White;
            seeAll.Activated += (_, _) => OpenEntry(capturedEntry);
            scrollRow.AddItem(seeAll);
            focusChildren.Add(seeAll);

            _rowsList.AddEntry(container, containerH, focusChildren.ToArray());
            _rowBindings.Add(new ShelfRowBinding(entry.Key, scrollRow, targets));
        }

        // Liga navegação vertical entre Hero e fileiras de coleções
        for (int r = 0; r < _rowBindings.Count; r++)
        {
            var up = r == 0 ? _exploreBtn : _rowBindings[r - 1].ScrollRow.FirstItem;
            var down = r + 1 < _rowBindings.Count ? _rowBindings[r + 1].ScrollRow.FirstItem : null;
            _rowBindings[r].ScrollRow.BindVerticalNeighbors(up, down);
        }

        var firstRowTarget = _rowBindings.Count > 0 ? _rowBindings[0].ScrollRow.FirstItem : null;
        _exploreBtn.DownFocusableView = firstRowTarget;
        _nextHeroBtn.DownFocusableView = firstRowTarget;

        HydrateRowsAround(0);
    }

    private void OnRowEntered(int rowIdx)
    {
        if (rowIdx == 0)
        {
            SetHeroStage(HeroStage.FeaturedRow);
        }
        else
        {
            SetHeroStage(HeroStage.Collapsed);
        }
        HydrateRowsAround(rowIdx);
    }

    private void SetHeroStage(HeroStage stage)
    {
        if (_heroStage == stage) return;
        _heroStage = stage;

        float targetRowsY;
        float targetHeroY;
        float targetHeroOp;
        float targetBackdropOp;
        float targetDotsOp;

        switch (stage)
        {
            case HeroStage.Expanded:
                targetRowsY = HeroRowsPeekY;
                targetHeroY = 0f;
                targetHeroOp = 1.0f;
                targetBackdropOp = 0.0f;
                targetDotsOp = 1.0f;
                break;
            case HeroStage.FeaturedRow:
                targetRowsY = HeroRowsFeaturedY;
                targetHeroY = -98f;
                targetHeroOp = 1.0f;
                targetBackdropOp = 0.0f;
                targetDotsOp = 0.0f;
                break;
            default:
                targetRowsY = 96f;
                targetHeroY = -200f;
                targetHeroOp = 0.0f;
                targetBackdropOp = 1.0f;
                targetDotsOp = 0.0f;
                break;
        }

        try
        {
            _heroAnim?.Stop();
            _heroAnim?.Dispose();
            _heroAnim = new Animation(260)
            {
                DefaultAlphaFunction = new AlphaFunction(AlphaFunction.BuiltinFunctions.EaseOutSine)
            };
            _heroAnim.AnimateTo(_rowsList, "PositionY", targetRowsY);
            _heroAnim.AnimateTo(_heroContentLayer, "PositionY", targetHeroY);
            _heroAnim.AnimateTo(_heroContentLayer, "Opacity", targetHeroOp);
            _heroAnim.AnimateTo(_heroDotsHost, "Opacity", targetDotsOp);
            _heroAnim.AnimateTo(_heroBackdrop, "Opacity", targetHeroOp);
            _heroAnim.AnimateTo(_heroLeftScrim, "Opacity", targetHeroOp);
            _heroAnim.AnimateTo(_heroBottomScrim, "Opacity", targetHeroOp);
            _heroAnim.AnimateTo(_rowsBackdrop, "Opacity", targetBackdropOp);
            _heroAnim.Play();
        }
        catch
        {
            _rowsList.PositionY = targetRowsY;
            _heroContentLayer.PositionY = targetHeroY;
            _heroContentLayer.Opacity = targetHeroOp;
            _heroDotsHost.Opacity = targetDotsOp;
            _heroBackdrop.Opacity = targetHeroOp;
            _heroLeftScrim.Opacity = targetHeroOp;
            _heroBottomScrim.Opacity = targetHeroOp;
            _rowsBackdrop.Opacity = targetBackdropOp;
        }
    }

    private void HydrateRowsAround(int centerRow)
    {
        if (_rowBindings.Count == 0) return;
        int minRow = Math.Max(0, centerRow - 1);
        int maxRow = Math.Min(_rowBindings.Count - 1, centerRow + 2);

        for (int i = minRow; i <= maxRow; i++)
        {
            if (!_hydratedRows.Add(i)) continue;
            var b = _rowBindings[i];
            foreach (var target in b.ImageTargets)
            {
                if (string.IsNullOrWhiteSpace(target.Url)) continue;
                _imageCache.LoadInto(
                    target.Img,
                    target.Url,
                    isBackdrop: target.IsBackdrop,
                    desiredWidth: target.W,
                    desiredHeight: target.H,
                    fadeInOnLoad: target.FadeIn);

                if (target.ThematicState is not null)
                {
                    ApplyThematicCardTheme(target.ThematicState, target.Url, target.IsBackdrop);
                }
            }
        }

        // Libera texturas de fileiras distantes para manter consumo baixo de RAM na TV
        var toRelease = _hydratedRows.Where(r => r < centerRow - 3 || r > centerRow + 4).ToList();
        foreach (int r in toRelease)
        {
            _hydratedRows.Remove(r);
            foreach (var target in _rowBindings[r].ImageTargets)
            {
                _imageCache.ReleaseFrom(target.Img);
                if (target.FrostBlurImg is not null) _imageCache.ReleaseFrom(target.FrostBlurImg);
            }
        }
    }

    private (NuvioFocusableCard Card, ImageView BgImg, ImageView FrostBlurImg, ThematicCardState ThematicState) CreateRankedCollectionCard(
        int rank,
        CollectionEntry entry,
        Action onFocused,
        Action onActivated)
    {
        var cardBacking = NuvioThemeTokens.FromHex("#141418");
        var card = new NuvioFocusableCard(
            width: FeaturedCardW,
            height: FeaturedCardH,
            normalBackground: cardBacking,
            focusedBackground: cardBacking,
            focusRingColor: Color.Transparent,
            cornerRadius: NuvioUiComponents.CardCornerRadius,
            focusedScale: 1.08f,
            borderless: true,
            enableDepthShadow: true);
        NuvioUiComponents.ApplyRoundedCorners(card, NuvioUiComponents.CardCornerRadius);

        var bgImg = new ImageView
        {
            Position = new Position(0, 0),
            Size = new Size(FeaturedCardW, FeaturedCardH - 1.5f),
            FittingMode = FittingModeType.ScaleToFill,
            Opacity = 0f
        };
        NuvioUiComponents.ApplyRoundedCorners(bgImg, NuvioUiComponents.CardCornerRadius);
        card.Add(bgImg);

        // Vidro fosco progressivo real idêntico ao Continuar Assistindo da Home
        var frostBlurImg = new ImageView
        {
            Position = new Position(0, 0),
            Size = new Size(FeaturedCardW, FeaturedCardH),
            FittingMode = FittingModeType.ScaleToFill,
            Opacity = 0f
        };
        NuvioUiComponents.ApplyRoundedCorners(frostBlurImg, NuvioUiComponents.CardCornerRadius);
        card.Add(frostBlurImg);
        bgImg.ResourceReady += (_, _) =>
        {
            try
            {
                var srcUrl = bgImg.ResourceUrl;
                if (!string.IsNullOrEmpty(srcUrl))
                {
                    HomeCatalogView.ApplyContinueWatchingFrostBlur(bgImg, frostBlurImg, srcUrl);
                }
            }
            catch { }
        };

        var bottomScrim = PlayerVisualHelper.CreateVerticalGradient(
            0f, 92f, FeaturedCardW, 156f,
            NuvioThemeTokens.BottomRadius(NuvioUiComponents.CardCornerRadius),
            (0.00f, Color.Transparent),
            (0.42f, NuvioThemeTokens.FromHex("#16181E", 0.14f)),
            (0.74f, NuvioThemeTokens.FromHex("#14161C", 0.36f)),
            (1.00f, NuvioThemeTokens.FromHex("#12141A", 0.50f)));
        card.Add(bottomScrim);

        // Selo numérico limpo em vidro fosco no canto superior esquerdo
        var rankPill = new View
        {
            Position = new Position(16, 14),
            Size = new Size(52, 34),
            BackgroundColor = new Color(0.08f, 0.09f, 0.12f, 0.62f),
            CornerRadius = NuvioThemeTokens.UniformRadius(17f)
        };
        var rankLbl = new TextLabel
        {
            Position = new Position(0, 0),
            Size = new Size(52, 34),
            Text = $"#{rank}",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 18.5f,
            TextColor = new Color(0.96f, 0.97f, 1f, 0.95f),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(rankLbl, "extraBold");
        rankPill.Add(rankLbl);
        card.Add(rankPill);

        var titleLbl = new TextLabel
        {
            Position = new Position(20, 154),
            Size = new Size(FeaturedCardW - 40f, 38),
            Text = entry.Title,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 24f,
            TextColor = Color.White,
            VerticalAlignment = VerticalAlignment.Center,
            TextShadow = new TextShadow(Color.Black, new Vector2(0f, 2f), 6f),
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(titleLbl, "bold");
        card.Add(titleLbl);

        var initialFrosted = new Color(0.92f, 0.94f, 0.97f, 0.84f);
        var playIcon = NuvioUiComponents.CreateMonochromeIcon("ic_nuvio_play.svg", 20f, 204.5f, 19f, initialFrosted);
        card.Add(playIcon);

        string subtitleText = entry.IsTmdb
            ? (entry.Items.Count > 0
                ? $"Saga · {(entry.Items.Count == 1 ? "1 filme" : $"{entry.Items.Count} filmes")}"
                : "Saga Oficial")
            : (entry.Items.Count > 0
                ? $"Coleção · {(entry.Items.Count == 1 ? "1 título" : $"{entry.Items.Count} títulos")}"
                : "Coleção Nuvio");

        var tagLbl = new TextLabel
        {
            Position = new Position(46, 198),
            Size = new Size(FeaturedCardW - 66f, 32),
            Text = subtitleText,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 20.5f,
            TextColor = initialFrosted,
            TextShadow = new TextShadow(new Color(0f, 0f, 0f, 0.34f), new Vector2(0f, 1f), 5f),
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(tagLbl, "extraBold");
        card.Add(tagLbl);

        var thematicState = new ThematicCardState(bottomScrim, tagLbl, playIcon, isFrostedBlurCard: true, desiredWidth: (int)FeaturedCardW);

        card.FocusGained += (_, _) =>
        {
            thematicState.IsFocused = true;
            playIcon.Color = thematicState.FocusedTextColor;
            tagLbl.TextColor = thematicState.FocusedTextColor;
            onFocused();
        };
        card.FocusLost += (_, _) =>
        {
            thematicState.IsFocused = false;
            playIcon.Color = thematicState.UnfocusedTextColor;
            tagLbl.TextColor = thematicState.UnfocusedTextColor;
        };
        card.Activated += (_, _) => onActivated();
        return (card, bgImg, frostBlurImg, thematicState);
    }

    private (NuvioFocusableCard Card, ImageView PosterImg, ImageView LogoImg, ThematicCardState ThematicState) CreateHomeStyleCollectionItemCard(
        CatalogItem item,
        Action onFocused)
    {
        var captured = item;
        string metaText = BuildTypeAndYearMeta(item);
        var (card, poster, logoImg, thematicState) = CreateHomeStylePosterCardBase(item, metaText, fontSize: 21.5f);

        card.FocusGained += (_, _) => onFocused();
        card.Activated += (_, _) => ItemActivated?.Invoke(captured);
        card.LongPressed += (_, _) => ItemLongPressed?.Invoke(captured);
        return (card, poster, logoImg, thematicState);
    }

    private NuvioFocusableCard CreateDetailPosterCard(CatalogItem item)
    {
        var captured = item;
        string metaText = BuildTypeYearRatingMeta(item);
        var (card, poster, logoImg, thematicState) = CreateHomeStylePosterCardBase(item, metaText, fontSize: 20.5f);

        var artUrl = item.IsLandscapePoster ? null : item.Poster;
        if (!string.IsNullOrWhiteSpace(artUrl))
        {
            _imageCache.LoadInto(poster, artUrl, isBackdrop: false, desiredWidth: (int)PosterCardW, desiredHeight: (int)PosterCardH, fadeInOnLoad: true);
            ApplyThematicCardTheme(thematicState, artUrl, isBackdrop: false);
        }
        if (item.HasCleanTextlessPoster && !string.IsNullOrWhiteSpace(item.Logo))
        {
            _imageCache.LoadInto(logoImg, item.Logo, isBackdrop: false, desiredWidth: PosterLogoW, desiredHeight: PosterLogoH);
        }

        card.Activated += (_, _) => ItemActivated?.Invoke(captured);
        card.LongPressed += (_, _) => ItemLongPressed?.Invoke(captured);
        return card;
    }

    private (NuvioFocusableCard Card, ImageView PosterImg, ImageView LogoImg, ThematicCardState ThematicState) CreateHomeStylePosterCardBase(
        CatalogItem item,
        string metaText,
        float fontSize)
    {
        var artUrl = item.IsLandscapePoster ? null : item.Poster;
        var cardBacking = NuvioThemeTokens.FromHex("#141418");

        var card = new NuvioFocusableCard(
            width: PosterCardW,
            height: PosterCardH,
            normalBackground: cardBacking,
            focusedBackground: cardBacking,
            focusRingColor: Color.Transparent,
            cornerRadius: NuvioUiComponents.CardCornerRadius,
            focusedScale: 1.08f,
            borderless: true,
            enableDepthShadow: true);
        NuvioUiComponents.ApplyRoundedCorners(card, NuvioUiComponents.CardCornerRadius);

        var poster = new ImageView
        {
            Position = new Position(0, 0),
            Size = new Size(PosterCardW, PosterCardH - 1.5f),
            FittingMode = FittingModeType.ScaleToFill,
            Opacity = 0f
        };
        NuvioUiComponents.ApplyRoundedCorners(poster, NuvioUiComponents.CardCornerRadius);
        card.Add(poster);

        var bottomScrim = PlayerVisualHelper.CreateVerticalGradient(
            0f, 253f, PosterCardW, 140f,
            NuvioThemeTokens.BottomRadius(NuvioUiComponents.CardCornerRadius),
            (0.0f, Color.Transparent),
            (0.52f, NuvioThemeTokens.FromHex("#1A1D24", 0.28f)),
            (1.0f, NuvioThemeTokens.FromHex("#14171E", 0.62f)));
        card.Add(bottomScrim);

        var logoImg = new ImageView
        {
            Position = new Position(22, 278),
            Size = new Size(PosterLogoW, PosterLogoH),
            FittingMode = FittingModeType.ShrinkToFit,
            Opacity = 0f
        };
        card.Add(logoImg);

        var titleLbl = new TextLabel
        {
            Position = new Position(16, 308),
            Size = new Size(PosterCardW - 32f, 36),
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

        if (item.HasCleanTextlessPoster)
        {
            if (!string.IsNullOrWhiteSpace(item.Logo))
            {
                titleLbl.Hide();
            }
            else
            {
                logoImg.Hide();
            }
        }
        else if (string.IsNullOrWhiteSpace(artUrl))
        {
            logoImg.Hide();
        }
        else
        {
            logoImg.Hide();
            titleLbl.Hide();
        }

        var metaLbl = new TextLabel
        {
            Position = new Position(12, 348),
            Size = new Size(PosterCardW - 24f, 32),
            Text = metaText,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = fontSize,
            TextColor = new Color(0.92f, 0.94f, 0.97f, 0.84f),
            TextShadow = new TextShadow(new Color(0f, 0f, 0f, 0.34f), new Vector2(0f, 1.5f), 5f),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(metaLbl, "extraBold");
        card.Add(metaLbl);

        var thematicState = new ThematicCardState(bottomScrim, metaLbl, secondaryIcon: null, isFrostedBlurCard: false, desiredWidth: (int)PosterCardW);
        card.FocusGained += (_, _) =>
        {
            thematicState.IsFocused = true;
            metaLbl.TextColor = thematicState.FocusedTextColor;
        };
        card.FocusLost += (_, _) =>
        {
            thematicState.IsFocused = false;
            metaLbl.TextColor = thematicState.UnfocusedTextColor;
        };

        return (card, poster, logoImg, thematicState);
    }

    private void ApplyThematicCardTheme(ThematicCardState state, string artUrl, bool isBackdrop)
    {
        if (string.IsNullOrWhiteSpace(artUrl)) return;
        if (string.Equals(state.CurrentAccentUrl, artUrl, StringComparison.Ordinal)) return;
        state.CurrentAccentUrl = artUrl;

        _imageCache.ResolveAmbientColor(artUrl, isBackdrop, state.DesiredWidth, ambient =>
        {
            if (!string.Equals(state.CurrentAccentUrl, artUrl, StringComparison.Ordinal)) return;
            try
            {
                float avg = (ambient.R + ambient.G + ambient.B) / 3f;
                float vr = Math.Clamp(avg + (ambient.R - avg) * 1.42f, 0f, 1f);
                float vg = Math.Clamp(avg + (ambient.G - avg) * 1.42f, 0f, 1f);
                float vb = Math.Clamp(avg + (ambient.B - avg) * 1.42f, 0f, 1f);

                float midR = Math.Clamp(vr * 0.72f, 0.05f, 0.70f);
                float midG = Math.Clamp(vg * 0.72f, 0.05f, 0.70f);
                float midB = Math.Clamp(vb * 0.72f, 0.05f, 0.70f);
                float deepR = Math.Clamp(vr * 0.54f, 0.04f, 0.58f);
                float deepG = Math.Clamp(vg * 0.54f, 0.04f, 0.58f);
                float deepB = Math.Clamp(vb * 0.54f, 0.04f, 0.58f);

                if (state.IsFrostedBlurCard)
                {
                    PlayerVisualHelper.ApplyLinearGradient(
                        state.BottomScrim,
                        new Vector2(0f, -0.5f),
                        new Vector2(0f, 0.5f),
                        NuvioThemeTokens.BottomRadius(NuvioUiComponents.CardCornerRadius),
                        (0.00f, Color.Transparent),
                        (0.42f, new Color(midR, midG, midB, 0.16f)),
                        (0.74f, new Color(deepR, deepG, deepB, 0.38f)),
                        (1.00f, new Color(deepR, deepG, deepB, 0.52f)));
                }
                else
                {
                    PlayerVisualHelper.ApplyLinearGradient(
                        state.BottomScrim,
                        new Vector2(0f, -0.5f),
                        new Vector2(0f, 0.5f),
                        NuvioThemeTokens.BottomRadius(NuvioUiComponents.CardCornerRadius),
                        (0.00f, Color.Transparent),
                        (0.50f, new Color(midR, midG, midB, 0.30f)),
                        (0.84f, new Color(deepR, deepG, deepB, 0.64f)),
                        (1.00f, new Color(deepR, deepG, deepB, 0.78f)));
                }

                float frostR = Math.Clamp(0.86f + ambient.R * 0.22f, 0.86f, 1.0f);
                float frostG = Math.Clamp(0.86f + ambient.G * 0.22f, 0.86f, 1.0f);
                float frostB = Math.Clamp(0.86f + ambient.B * 0.22f, 0.86f, 1.0f);
                state.UnfocusedTextColor = new Color(frostR, frostG, frostB, 0.84f);
                state.FocusedTextColor = new Color(Math.Min(1f, frostR + 0.08f), Math.Min(1f, frostG + 0.08f), Math.Min(1f, frostB + 0.08f), 0.98f);

                var currentColor = state.IsFocused ? state.FocusedTextColor : state.UnfocusedTextColor;
                state.PrimaryText.TextColor = currentColor;
                state.PrimaryText.TextShadow = new TextShadow(new Color(deepR * 0.35f, deepG * 0.35f, deepB * 0.35f, 0.38f), new Vector2(0f, 1.5f), 5f);
                if (state.SecondaryIcon is not null)
                {
                    state.SecondaryIcon.Color = currentColor;
                }
            }
            catch { }
        });
    }

    private void ApplyHeroFrostedTextTheme(string? bgUrl)
    {
        if (string.IsNullOrWhiteSpace(bgUrl)) return;
        if (string.Equals(_heroAccentUrl, bgUrl, StringComparison.Ordinal)) return;
        _heroAccentUrl = bgUrl;

        _imageCache.ResolveAmbientColor(bgUrl, isBackdrop: true, desiredWidth: 1280, ambient =>
        {
            if (!string.Equals(_heroAccentUrl, bgUrl, StringComparison.Ordinal)) return;
            try
            {
                float metaR = Math.Clamp(0.93f + ambient.R * 0.10f, 0.93f, 1.0f);
                float metaG = Math.Clamp(0.93f + ambient.G * 0.10f, 0.93f, 1.0f);
                float metaB = Math.Clamp(0.93f + ambient.B * 0.10f, 0.93f, 1.0f);

                float frostR = Math.Clamp(0.86f + ambient.R * 0.22f, 0.86f, 1.0f);
                float frostG = Math.Clamp(0.86f + ambient.G * 0.22f, 0.86f, 1.0f);
                float frostB = Math.Clamp(0.86f + ambient.B * 0.22f, 0.86f, 1.0f);

                float shadowR = Math.Clamp(ambient.R * 0.14f, 0f, 0.08f);
                float shadowG = Math.Clamp(ambient.G * 0.14f, 0f, 0.08f);
                float shadowB = Math.Clamp(ambient.B * 0.14f, 0f, 0.08f);

                _heroEyebrow.TextColor = new Color(metaR, metaG, metaB, 0.95f);
                _heroEyebrow.TextShadow = new TextShadow(new Color(shadowR, shadowG, shadowB, 0.34f), new Vector2(0f, 1.5f), 5f);
                _heroOverview.TextColor = new Color(frostR, frostG, frostB, 0.82f);
                _heroOverview.TextShadow = new TextShadow(new Color(shadowR, shadowG, shadowB, 0.30f), new Vector2(0f, 1.5f), 6f);
            }
            catch { }
        });
    }

    private static string BuildTypeAndYearMeta(CatalogItem item)
    {
        var type = item.Type.Equals("series", StringComparison.OrdinalIgnoreCase) ? "Série" : "Filme";
        return string.IsNullOrWhiteSpace(item.ReleaseInfo) ? type : $"{type} · {item.ReleaseInfo}";
    }

    private static string BuildTypeYearRatingMeta(CatalogItem item)
    {
        var parts = new List<string>(3)
        {
            item.Type.Equals("series", StringComparison.OrdinalIgnoreCase) ? "Série" : "Filme"
        };
        if (!string.IsNullOrWhiteSpace(item.ReleaseInfo)) parts.Add(item.ReleaseInfo);
        if (!string.IsNullOrWhiteSpace(item.ImdbRating)) parts.Add($"★ {item.ImdbRating}");
        return string.Join(" · ", parts);
    }

    private void OpenHeroCollection()
    {
        if (_entries.Count == 0) return;
        OpenEntry(_entries[Math.Clamp(_heroIndex, 0, _entries.Count - 1)]);
    }

    private void OpenEntry(CollectionEntry entry)
    {
        if (!entry.IsTmdb || entry.Items.Count > 0)
        {
            BindItems(entry.Title, entry.Overview, entry.Items, focusResults: true, backdropUrl: entry.BackdropUrl);
            return;
        }

        _detailTitle.Text = entry.Title;
        _detailSubtitle.Text = L.T("collections.loading_tmdb");
        _detailStripRow.ClearItems();
        _detailGridList.ClearEntries();
        _detailGridFirstRow.Clear();
        _detailGridList.Hide();
        _detailStripRow.Show();
        _detailBackBtn.Show();
        _inDetailView = true;
        _storeContainer.Hide();
        _detailContainer.Show();
        _detailContainer.RaiseToTop();
        FocusManager.Instance.SetCurrentFocusView(_detailBackBtn);
        TmdbCollectionSelected?.Invoke(entry.TmdbId, entry.Title);
    }

    private void CloseDetailView()
    {
        _inDetailView = false;
        _detailContainer.Hide();
        _storeContainer.Show();
        _storeContainer.RaiseToTop();
        SetHeroStage(HeroStage.Expanded);
        FocusManager.Instance.SetCurrentFocusView(_exploreBtn);
    }

    private void CycleHeroSlide(int delta)
    {
        if (_entries.Count == 0) return;
        _heroIndex = (_heroIndex + delta + _entries.Count) % _entries.Count;
        UpdateHeroDisplay();
    }

    private void UpdateHeroDisplay()
    {
        if (_entries.Count == 0) return;
        var entry = _entries[Math.Clamp(_heroIndex, 0, _entries.Count - 1)];
        _heroTitle.Text = entry.Title;
        _heroEyebrow.Text = entry.Eyebrow;
        _heroOverview.Text = entry.Overview;

        if (!string.IsNullOrWhiteSpace(entry.BackdropUrl))
        {
            _imageCache.LoadInto(_heroBackdrop, entry.BackdropUrl, isBackdrop: true, desiredWidth: 1920, desiredHeight: 1080);
            ApplyHeroFrostedTextTheme(entry.BackdropUrl);
        }
        else
        {
            _imageCache.ReleaseFrom(_heroBackdrop);
        }

        RebuildHeroDots();
    }

    private void RebuildHeroDots()
    {
        while (_heroDotsHost.ChildCount > 0)
        {
            var c = _heroDotsHost.GetChildAt(0);
            _heroDotsHost.Remove(c);
            c.Dispose();
        }

        int total = Math.Min(8, _entries.Count);
        if (total <= 1) return;

        int activeDot = _heroIndex % total;
        float dotW = 8f;
        float activeW = 24f;
        float gap = 8f;
        float pillW = (total - 1) * dotW + activeW + (total - 1) * gap + 24f;

        var pill = new View
        {
            Position = new Position((360f - pillW) / 2f, 3f),
            Size = new Size(pillW, 20f),
            BackgroundColor = new Color(0f, 0f, 0f, 0.42f),
            CornerRadius = NuvioThemeTokens.UniformRadius(10f)
        };
        _heroDotsHost.Add(pill);

        float x = 12f;
        for (int i = 0; i < total; i++)
        {
            float w = i == activeDot ? activeW : dotW;
            pill.Add(new View
            {
                Position = new Position(x, 6f),
                Size = new Size(w, 8f),
                BackgroundColor = i == activeDot ? Color.White : new Color(1f, 1f, 1f, 0.42f),
                CornerRadius = NuvioThemeTokens.UniformRadius(4f)
            });
            x += w + gap;
        }
    }
}

using Nuvio.Tizen.Core.Localization;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Core.Utils;
using Nuvio.Tizen.Poc.Theme;
using Nuvio.Tizen.Poc.UI.Player;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Nuvio TV (tvOS 18 Liquid Glass) Full-Bleed Home View (1920x1080) matching the close-up Samsung TV photos:
/// - Full-screen 1920x1080 Cinema Hero with universal monochrome SVG buttons ([▶ Reproduzir] [+] [ⓘ] ›)
/// - Pre-downloads ALL Hero backdrops & Clearlogos to disk cache for instant switching + 8s auto-rotation
/// - Exact Nuvio TV card curvature (18px) & Inter font weights (Bold headers & Top 10 ranks, Regular genre)
/// - Continue Assistindo: clean borderless rounded card (no progress line), Clearlogo + "▶ T1, E1 · 49 min"
/// - In-place TMDB clean artwork updates (textless posters/backdrops + Clearlogos + PT-BR synopses) without rebuilding
/// - Emits HeroCollapsedChanged so top-left "Início" pill hides when scrolling down below the Hero
/// </summary>
public sealed class HomeCatalogView : View
{
    private const float RowPaddingLeft = 88f;
    private const float HeroRowsPeekY = 886f;
    private const float HeroBottomScrimY = 700f;
    private const float HeroBottomScrimH = 380f;
    private const float SplitRowsY = 296f;
    private const float SplitRowsContentY = 340f;
    private const float SplitHeroShiftY = -590f;
    private const float ScrolledRowsY = 0f;
    private const float ScrolledRowsH = 1080f;

    private enum HeroScrollStage
    {
        Expanded,
        Split,
        Collapsed
    }

    private sealed class EditorialCardState
    {
        public NuvioFocusableCard Card { get; }
        public View FrostedOverlay { get; }
        public View MetaRow { get; }
        public View? AgeBadge;
        public string? CurrentAccentUrl;
        public bool IsFocused;
        public Color UnfocusedMetaColor = new(0.96f, 0.97f, 0.99f, 0.95f);
        public Color FocusedMetaColor = new(1f, 1f, 1f, 1.0f);
        public Color UnfocusedDescColor = new(0.92f, 0.94f, 0.97f, 0.82f);
        public Color FocusedDescColor = new(0.97f, 0.98f, 1.0f, 0.94f);

        public EditorialCardState(NuvioFocusableCard card, View frostedOverlay, View metaRow)
        {
            Card = card;
            FrostedOverlay = frostedOverlay;
            MetaRow = metaRow;
        }
    }

    private sealed class ThematicCardState
    {
        public View BottomScrim { get; }
        public ImageView? FrostBlurImage { get; }
        public TextLabel? PrimaryText { get; }
        public ImageView? SecondaryIcon { get; }
        public bool IsContinueWatching { get; }
        public int DesiredWidth { get; }
        public string? CurrentAccentUrl;
        public bool IsFocused;
        public Color UnfocusedTextColor = new(0.92f, 0.94f, 0.97f, 0.84f);
        public Color FocusedTextColor = new(0.98f, 0.99f, 1.0f, 0.98f);

        public ThematicCardState(View bottomScrim, TextLabel? primaryText, ImageView? secondaryIcon, bool isContinueWatching, int desiredWidth, ImageView? frostBlurImage = null)
        {
            BottomScrim = bottomScrim;
            FrostBlurImage = frostBlurImage;
            PrimaryText = primaryText;
            SecondaryIcon = secondaryIcon;
            IsContinueWatching = isContinueWatching;
            DesiredWidth = desiredWidth;
        }
    }

    private sealed record CardVisualRef(
        ImageView PosterImg,
        ImageView LogoImg,
        TextLabel FallbackTitleLbl,
        TextLabel CategoryLbl,
        TextLabel? DescriptionLbl,
        View BottomScrim,
        bool IsLandscape,
        int ImgW,
        int ImgH,
        int LogoW,
        int LogoH,
        EditorialCardState? Editorial = null);

    private sealed record RowBinding(
        string Key,
        CatalogRowData? CatalogData,
        NuvioScrollRow ScrollRow,
        List<(ImageView Img, string? Url, bool IsBackdrop, int W, int H)> ImageTargets,
        int HydratedStartCard,
        int HydratedEndCard,
        bool LoadMoreSent,
        bool IsRankedTop10,
        float FocusScale = 1.09f,
        bool IsLandscape = false);

    private sealed class RowHeaderState
    {
        public TextLabel Label { get; }
        public float UnfocusedY { get; }
        public float FocusedY { get; }
        public float EstimatedTextWidth { get; }
        public bool IsActive;
        public bool IsLifted;
        public Animation? Anim;

        public RowHeaderState(TextLabel label, float unfocusedY, float focusedY, float estimatedTextWidth)
        {
            Label = label;
            UnfocusedY = unfocusedY;
            FocusedY = focusedY;
            EstimatedTextWidth = estimatedTextWidth;
        }
    }

    private readonly List<RowHeaderState> _rowHeaders = new();
    private int _activeHeaderRowIdx = -1;

    private readonly PosterImageCache _imageCache;
    private readonly View _heroBackdropLayer;
    private View _heroActiveHost;
    private ImageView _heroActiveImg;
    private View _heroStandbyHost;
    private ImageView _heroStandbyImg;
    private int _heroSlideGen;
    private global::Tizen.NUI.Timer? _heroSlideFallbackTimer;
    private Animation? _heroCrossfadeAnim;
    private readonly View _heroLeftScrim;
    private readonly View _heroBottomScrim;
    private readonly View _heroContentLayer;
    private readonly View _heroTextGroup;
    private readonly ImageView _heroLogo;
    private readonly TextLabel _heroTitle;
    private readonly View _heroMetaRow;
    private readonly TextLabel _heroMeta;
    private View? _heroAgeBadge;
    private View? _heroMdbListStrip;
    private readonly Dictionary<string, MdbListRatings> _mdbListHeroRatings = new(StringComparer.OrdinalIgnoreCase);
    private AppUserSettings _mdbListSettings = new();
    private readonly TextLabel _heroOverview;
    private string? _heroAccentUrl;

    private readonly NuvioFocusableCard _heroPlayBtn;
    private readonly NuvioFocusableCard _heroLibBtn;
    private readonly ImageView _heroLibIcon;
    private readonly NuvioFocusableCard _heroInfoBtn;
    private readonly NuvioFocusableCard _heroTrailerBtn;
    private readonly ImageView _heroTrailerIcon;
    private readonly NuvioFocusableCard _heroNextBtn;
    private readonly View _dotsContainer;
    private readonly List<View> _dotViews = new();

    private readonly View _rowsBackdrop;
    private readonly NuvioVerticalList _rowsList;
    private readonly TextLabel _emptyStateLabel;
    private readonly List<RowBinding> _rowBindings = new();
    private readonly Dictionary<string, List<CardVisualRef>> _cardRefsById = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<ImageView, CardVisualRef> _editorialCardRefByPosterImg = new();
    private readonly Dictionary<ImageView, ThematicCardState> _thematicCardByPosterImg = new();
    private readonly HashSet<string> _enrichedRowKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly global::Tizen.NUI.Timer _autoRotateTimer;

    private IReadOnlyList<CatalogRowData> _allCatalogRows = Array.Empty<CatalogRowData>();
    private IReadOnlyList<WatchProgressEntry> _continueWatching = Array.Empty<WatchProgressEntry>();
    private IReadOnlyList<WatchedItemEntry> _watchedItems = Array.Empty<WatchedItemEntry>();
    private IReadOnlySet<string> _watchedContentIds = new HashSet<string>();
    private IReadOnlySet<string> _libraryContentIds = new HashSet<string>();
    private readonly int _heroSessionSeed = Random.Shared.Next();
    private List<CatalogItem> _heroSpotlights = new();
    private int _heroIndex;
    private CatalogItem? _activeHeroItem;
    private string _activeFilter = "all";
    private string _lastHeroUrl = string.Empty;
    private string _lastDataSignature = string.Empty;
    private string _lastCatalogRowsSignature = string.Empty;
    private View? _topPillTarget;
    private HeroScrollStage _heroStage = HeroScrollStage.Expanded;
    private bool _heroCollapsed;
    private bool _autoRotatePaused;
    private bool _inlineTrailerActive;
    private bool _inlineTrailerLoading;
    private bool _heroTrailerRestoringCover;
    private Animation? _heroTrailerFadeAnim;
    private long _lastManualHeroSwitchTicks;
    private Animation? _heroTransitionAnim;
    private global::Tizen.NUI.Timer? _hydrateDebounceTimer;
    private global::Tizen.NUI.Timer? _backdropPrefetchTimer;
    private string? _pendingPrefetchBgUrl;
    private string? _pendingPrefetchLogoUrl;
    private int _pendingHydrateRow = -1;
    private int _lastHydratedRow = -1;
    private View? _lastFocusedView;
    private int _lastFocusedRowIdx = -1;
    private int _lastFocusedColIdx = -1;
    private bool _lastFocusWasHero = true;

    public string ActiveFilter => _activeFilter;
    public bool IsHeroCollapsed => _heroCollapsed;
    public bool IsInlineTrailerActiveOrLoading => _inlineTrailerActive || _inlineTrailerLoading;
    public IReadOnlyList<CatalogItem> HeroSpotlights => _heroSpotlights;

    public event Action<CatalogItem>? ItemActivated;
    public event Action<CatalogItem>? ItemLongPressed;
    public event Action<CatalogItem>? HeroPlayRequested;
    public event Action<CatalogItem>? HeroTrailerRequested;
    public event Action<bool>? InlineTrailerCancelRequested;
    public event Action<CatalogItem>? HeroToggleLibraryRequested;
    public event Action<WatchProgressEntry>? ContinueWatchingFocused;
    public event Action<WatchProgressEntry>? ContinueWatchingActivated;
    public event Action<WatchProgressEntry>? ContinueWatchingLongPressed;
    public event Action<CatalogRowData>? SeeAllRequested;
#pragma warning disable CS0067
    public event Action<CatalogRowData>? LoadMoreRequested;
#pragma warning restore CS0067
    public event Action<CatalogRowData>? RowEnrichmentRequested;
    public event Action? LoadMoreCatalogsRequested;
    public event Action? OpenSidebarRequested;
    public event Action<bool>? HeroCollapsedChanged;

    public HomeCatalogView(PosterImageCache imageCache)
    {
        _imageCache = imageCache;
        Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight);
        Position = new Position(0, 0);
        // Unified Nuvio TV cool slate-gray background matching tvOS catalog canvas
        BackgroundColor = NuvioThemeTokens.SlateBackground;
        ClippingMode = ClippingModeType.ClipToBoundingBox;

        // 1. Full-Screen Edge-to-Edge Nuvio TV Hero Backdrop (ping-pong dual-host inside _heroBackdropLayer
        //    so vertical scroll / trailer fade act on the single layer and horizontal slide waits for GPU ResourceReady!)
        _heroBackdropLayer = new View
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            BackgroundColor = Color.Transparent,
            ClippingMode = ClippingModeType.ClipToBoundingBox
        };
        Add(_heroBackdropLayer);

        _heroStandbyHost = new View
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            BackgroundColor = Color.Transparent,
            ClippingMode = ClippingModeType.ClipToBoundingBox
        };
        _heroStandbyImg = new ImageView
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            FittingMode = FittingModeType.ScaleToFill
        };
        _heroStandbyHost.Add(_heroStandbyImg);
        _heroStandbyHost.Hide();
        _heroBackdropLayer.Add(_heroStandbyHost);

        _heroActiveHost = new View
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            BackgroundColor = Color.Transparent,
            ClippingMode = ClippingModeType.ClipToBoundingBox
        };
        _heroActiveImg = new ImageView
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            FittingMode = FittingModeType.ScaleToFill
        };
        _heroActiveHost.Add(_heroActiveImg);
        _heroBackdropLayer.Add(_heroActiveHost);

        _heroLeftScrim = PlayerVisualHelper.CreateHorizontalGradient(
            0f, 0f, 1100f, NuvioThemeTokens.ViewportHeight,
            (0.0f, NuvioThemeTokens.FromHex("#000000", 0.72f)),
            (0.50f, NuvioThemeTokens.FromHex("#000000", 0.24f)),
            (1.0f, Color.Transparent));
        Add(_heroLeftScrim);

        _heroBottomScrim = PlayerVisualHelper.CreateVerticalGradient(
            0f, HeroBottomScrimY, NuvioThemeTokens.ViewportWidth, HeroBottomScrimH,
            (0.0f, Color.Transparent),
            (0.45f, NuvioThemeTokens.FromHex("#000000", 0.14f)),
            (0.78f, NuvioThemeTokens.FromHex("#000000", 0.34f)),
            (1.0f, NuvioThemeTokens.FromHex("#000000", 0.52f)));
        Add(_heroBottomScrim);

        // 2. Hero Foreground Content (Photo 1)
        _heroContentLayer = new View
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, 890f),
            BackgroundColor = Color.Transparent
        };
        Add(_heroContentLayer);

        // Text + Logo sub-layer animates Slide + Fade independently so focused action buttons stay rock-steady
        _heroTextGroup = new View
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, 725f),
            BackgroundColor = Color.Transparent
        };
        _heroContentLayer.Add(_heroTextGroup);

        _heroLogo = new ImageView
        {
            Position = new Position(68, 396),
            Size = new Size(500, 148),
            FittingMode = FittingModeType.ShrinkToFit
        };
        _heroLogo.Hide();
        _heroTextGroup.Add(_heroLogo);

        _heroTitle = new TextLabel
        {
            Position = new Position(68, 412),
            Size = new Size(760, 132),
            Text = "NUVIO TV",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 64f,
            TextColor = Color.White,
            TextShadow = new TextShadow(Color.Black, new Vector2(0f, 3f), 8f),
            VerticalAlignment = VerticalAlignment.Bottom,
            MultiLine = true,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(_heroTitle, "bold");
        _heroTextGroup.Add(_heroTitle);

        _heroMetaRow = new View
        {
            Position = new Position(68, 556),
            Size = new Size(1280, 40),
            BackgroundColor = Color.Transparent,
            ClippingMode = ClippingModeType.ClipToBoundingBox,
            Layout = new LinearLayout
            {
                LinearOrientation = LinearLayout.Orientation.Horizontal,
                CellPadding = new Size2D(10, 0),
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        _heroMeta = new TextLabel
        {
            WidthSpecification = LayoutParamPolicies.WrapContent,
            HeightSpecification = LayoutParamPolicies.WrapContent,
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 26.5f,
            TextColor = new Color(0.96f, 0.97f, 0.99f, 0.95f),
            TextShadow = new TextShadow(new Color(0f, 0f, 0f, 0.34f), new Vector2(0f, 1.5f), 5f),
            VerticalAlignment = VerticalAlignment.Center,
            MultiLine = false,
            Ellipsis = false
        };
        NuvioUiComponents.ApplyFontWeight(_heroMeta, "extraBold");
        _heroMetaRow.Add(_heroMeta);
        _heroTextGroup.Add(_heroMetaRow);

        _heroOverview = new TextLabel
        {
            Position = new Position(68, 604),
            Size = new Size(760, 118),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 24.5f,
            TextColor = new Color(0.92f, 0.94f, 0.97f, 0.82f),
            TextShadow = new TextShadow(new Color(0f, 0f, 0f, 0.30f), new Vector2(0f, 1.5f), 6f),
            MultiLine = true,
            LineWrapMode = LineWrapMode.Word,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(_heroOverview, "extraBold");
        _heroTextGroup.Add(_heroOverview);

        // Universal Nuvio TV Hero Action Buttons (Photo 1): [▶ Reproduzir]  [+]  [ⓘ]  ›
        _heroPlayBtn = NuvioUiComponents.CreatePrimaryPillButton(
            68f, 732f, 250f, 64f,
            text: L.T("common.play"),
            leadingIconFile: "ic_nuvio_play.svg",
            out _,
            out _);
        _heroPlayBtn.FocusGained += (_, _) => { RememberHeroFocus(_heroPlayBtn); RestoreHeroExpanded(); };
        _heroPlayBtn.Activated += (_, _) =>
        {
            if (_activeHeroItem is not null) HeroPlayRequested?.Invoke(_activeHeroItem);
        };
        _heroPlayBtn.KeyEvent += OnLeftEdgeOpenSidebar;
        _heroContentLayer.Add(_heroPlayBtn);

        _heroLibBtn = NuvioUiComponents.CreateCircularIconButton(338f, 732f, "ic_nuvio_plus.svg", out _heroLibIcon, diameter: 64f, iconSize: 32f);
        _heroLibBtn.FocusGained += (_, _) => { RememberHeroFocus(_heroLibBtn); RestoreHeroExpanded(); };
        _heroLibBtn.Activated += (_, _) =>
        {
            if (_activeHeroItem is not null) HeroToggleLibraryRequested?.Invoke(_activeHeroItem);
        };
        _heroContentLayer.Add(_heroLibBtn);

        _heroInfoBtn = NuvioUiComponents.CreateCircularIconButton(418f, 732f, "ic_nuvio_info.svg", out _, diameter: 64f, iconSize: 34f);
        _heroInfoBtn.FocusGained += (_, _) => { RememberHeroFocus(_heroInfoBtn); RestoreHeroExpanded(); };
        _heroInfoBtn.Activated += (_, _) =>
        {
            if (_activeHeroItem is not null) ItemActivated?.Invoke(_activeHeroItem);
        };
        _heroContentLayer.Add(_heroInfoBtn);

        _heroTrailerBtn = NuvioUiComponents.CreateCircularIconButton(498f, 732f, "ic_nuvio_trailer.svg", out _heroTrailerIcon, diameter: 64f, iconSize: 32f);
        _heroTrailerBtn.FocusGained += (_, _) => { RememberHeroFocus(_heroTrailerBtn); RestoreHeroExpanded(); };
        _heroTrailerBtn.Activated += (_, _) =>
        {
            if (_activeHeroItem is not null) HeroTrailerRequested?.Invoke(_activeHeroItem);
        };
        _heroContentLayer.Add(_heroTrailerBtn);

        // Bare chevron (Photo 1: nothing around it until focused; Right or OK advances spotlight!)
        _heroNextBtn = NuvioUiComponents.CreateBareChevronButton(578f, 734f, "ic_nuvio_chevron_right.svg", out _, diameter: 60f, iconSize: 28f);
        _heroNextBtn.FocusGained += (_, _) => { RememberHeroFocus(_heroNextBtn); RestoreHeroExpanded(); };
        _heroNextBtn.Activated += (_, _) =>
        {
            _lastManualHeroSwitchTicks = Environment.TickCount64;
            CycleSpotlight(+1);
        };
        _heroNextBtn.KeyEvent += (_, e) =>
        {
            if (e.Key.State == Key.StateType.Down &&
                string.Equals(e.Key.KeyPressedName, "Right", StringComparison.OrdinalIgnoreCase))
            {
                _lastManualHeroSwitchTicks = Environment.TickCount64;
                CycleSpotlight(+1);
                return true;
            }
            return false;
        };
        _heroContentLayer.Add(_heroNextBtn);

        _heroPlayBtn.RightFocusableView = _heroLibBtn;
        _heroLibBtn.LeftFocusableView = _heroPlayBtn;
        _heroLibBtn.RightFocusableView = _heroInfoBtn;
        _heroInfoBtn.LeftFocusableView = _heroLibBtn;
        _heroInfoBtn.RightFocusableView = _heroTrailerBtn;
        _heroTrailerBtn.LeftFocusableView = _heroInfoBtn;
        _heroTrailerBtn.RightFocusableView = _heroNextBtn;
        _heroNextBtn.LeftFocusableView = _heroTrailerBtn;

        // Centered Nuvio TV Pagination Capsule
        _dotsContainer = new View
        {
            Position = new Position(780, 842),
            Size = new Size(360, 26),
            BackgroundColor = new Color(0f, 0f, 0f, 0.42f),
            CornerRadius = NuvioThemeTokens.UniformRadius(13f)
        };
        _dotsContainer.Hide();
        _heroContentLayer.Add(_dotsContainer);

        // 3. Unified Cool Slate-Gray Surface (#2B303D) behind Continue Watching & all Scrollable Rails (divisão reta limpa)
        _rowsBackdrop = new View
        {
            Position = new Position(0, HeroRowsPeekY),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            BackgroundColor = NuvioThemeTokens.SlateBackground,
            Opacity = 0.0f
        };
        Add(_rowsBackdrop);

        // 4. Scrollable Rails Area: altura total 1080px SEMPRE (nunca encolher para 194px ao subir,
        // eliminando a faixa cinza embaixo enquanto os cards descem de volta para o destaque).
        _rowsList = new NuvioVerticalList(NuvioThemeTokens.ViewportWidth, ScrolledRowsH, gap: 44f)
        {
            Position = new Position(0, HeroRowsPeekY),
            FirstRowTopPadding = 0f,
            CenterFocusedRow = true
        };
        Add(_rowsList);

        _emptyStateLabel = new TextLabel
        {
            Position = new Position(68, 920),
            Size = new Size(1784, 60),
            Text = L.T("home.loading_catalogs"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 24f,
            TextColor = NuvioThemeTokens.TextSecondary,
            MultiLine = true
        };
        Add(_emptyStateLabel);

        // 4. Automatic Hero Spotlight Carousel Rotation (every 8 seconds when idle on Hero)
        _autoRotateTimer = new global::Tizen.NUI.Timer(8000u);
        _autoRotateTimer.Tick += (_, _) =>
        {
            if (Visibility && !_heroCollapsed && !_autoRotatePaused && _heroSpotlights.Count > 1 &&
                Environment.TickCount64 - _lastManualHeroSwitchTicks >= 5500)
            {
                CycleSpotlight(+1);
            }
            return true;
        };
        _autoRotateTimer.Start();
    }

    public bool TmdbArtworkEnabled { get; set; } = true;

    public void SetAutoRotatePaused(bool paused) => _autoRotatePaused = paused;

    public void SetInlineTrailerState(bool playing, bool loading, Action? onCoverRestored = null)
    {
        bool wasPlaying = _inlineTrailerActive;
        _inlineTrailerActive = playing;
        _inlineTrailerLoading = loading;
        _autoRotatePaused = playing || loading;

        try
        {
            _heroTrailerIcon.ResourceUrl = NuvioUiComponents.IconPath((playing || loading) ? "ic_player_close.svg" : "ic_nuvio_trailer.svg");
        }
        catch { /* ignore */ }

        try
        {
            _heroTrailerFadeAnim?.Stop();
            _heroTrailerFadeAnim?.Dispose();
            _heroTrailerFadeAnim = null;
        }
        catch { /* ignore */ }

        if (playing)
        {
            _heroTrailerRestoringCover = false;
            try
            {
                _heroSlideGen++;
                _heroSlideFallbackTimer?.Stop();
                _heroSlideFallbackTimer?.Dispose();
                _heroSlideFallbackTimer = null;
                _heroCrossfadeAnim?.Stop();
                _heroStandbyHost.Hide();
                _heroStandbyHost.PositionX = 0f;
            }
            catch { /* ignore */ }

            BackgroundColor = Color.Transparent;
            _heroActiveHost.PositionX = 0f;
            try
            {
                _heroTrailerFadeAnim = new Animation(340)
                {
                    DefaultAlphaFunction = new AlphaFunction(new Vector2(0.22f, 1.0f), new Vector2(0.36f, 1.0f))
                };
                _heroTrailerFadeAnim.AnimateTo(_heroBackdropLayer, "Opacity", 0.0f);
                _heroTrailerFadeAnim.Play();
            }
            catch
            {
                _heroBackdropLayer.Opacity = 0.0f;
            }
        }
        else if (wasPlaying && onCoverRestored is not null && _heroStage != HeroScrollStage.Collapsed)
        {
            // Crossfade suave (~300ms) do vídeo em reprodução para a imagem estática de capa antes/durante o scroll vertical
            _heroTrailerRestoringCover = true;
            _heroActiveHost.PositionX = 0f;
            _heroBackdropLayer.Show();
            try
            {
                var anim = new Animation(300)
                {
                    DefaultAlphaFunction = new AlphaFunction(new Vector2(0.22f, 1.0f), new Vector2(0.36f, 1.0f))
                };
                anim.AnimateTo(_heroBackdropLayer, "Opacity", 1.0f);
                anim.Finished += (_, _) =>
                {
                    _heroTrailerRestoringCover = false;
                    if (!_inlineTrailerActive)
                    {
                        BackgroundColor = NuvioThemeTokens.SlateBackground;
                        _heroBackdropLayer.Opacity = _heroStage == HeroScrollStage.Collapsed ? 0.0f : 1.0f;
                        onCoverRestored();
                    }
                };
                _heroTrailerFadeAnim = anim;
                anim.Play();
            }
            catch
            {
                _heroTrailerRestoringCover = false;
                BackgroundColor = NuvioThemeTokens.SlateBackground;
                _heroBackdropLayer.Opacity = 1.0f;
                onCoverRestored();
            }
        }
        else
        {
            // Restaura fundo e capa opacos IMEDIATAMENTE antes de desligar o vídeo nativo (zero vazamento da TV!)
            _heroTrailerRestoringCover = false;
            BackgroundColor = NuvioThemeTokens.SlateBackground;
            _heroActiveHost.PositionX = 0f;
            _heroBackdropLayer.Opacity = _heroStage == HeroScrollStage.Collapsed ? 0.0f : 1.0f;
            onCoverRestored?.Invoke();
        }
    }

    public void BindTopPillTarget(View? topPill)
    {
        _topPillTarget = topPill;
        _heroPlayBtn.UpFocusableView = topPill;
        _heroLibBtn.UpFocusableView = topPill;
        _heroInfoBtn.UpFocusableView = topPill;
        _heroTrailerBtn.UpFocusableView = topPill;
        _heroNextBtn.UpFocusableView = topPill;
    }

    public void SetLoadingMessage(string message)
    {
        // Never overlay loading text over already-loaded catalog rows (prevents infinite "Carregando catálogos...")
        if (_rowBindings.Count > 0)
        {
            _emptyStateLabel.Hide();
            return;
        }
        _emptyStateLabel.Text = message;
        _emptyStateLabel.Show();
    }

    public void SetContentFilter(string filter)
    {
        if (string.Equals(_activeFilter, filter, StringComparison.OrdinalIgnoreCase)) return;
        if (IsInlineTrailerActiveOrLoading) InlineTrailerCancelRequested?.Invoke(false);
        _activeFilter = filter;
        _lastDataSignature = string.Empty;
        _lastCatalogRowsSignature = string.Empty;
        ResetScrollToTop();
        RebuildVisibleRows();
    }

    public void ResetScrollToTop()
    {
        _lastFocusedView = null;
        _lastFocusedRowIdx = -1;
        _lastFocusedColIdx = -1;
        _lastFocusWasHero = true;
        _rowsList.ScrollToY(0f, animate: false);
        RestoreHeroExpanded();
    }

    /// <summary>
    /// Ao apertar Voltar estando navegado nos catálogos abaixo do Hero, retorna suavemente ao topo (Destaque).
    /// Retorna false se o usuário já estiver no topo do Destaque.
    /// </summary>
    public bool ScrollBackToTopIfScrolled()
    {
        if (_lastFocusWasHero && !_heroCollapsed && _rowsList.FocusedIndex <= 0)
        {
            return false;
        }

        _rowsList.ScrollToY(0f, animate: true);
        RestoreHeroExpanded();
        RememberHeroFocus(_heroPlayBtn);
        FocusManager.Instance.SetCurrentFocusView(_heroPlayBtn);
        return true;
    }

    private void RememberHeroFocus(View btn)
    {
        _lastFocusedView = btn;
        _lastFocusWasHero = true;
        _lastFocusedRowIdx = -1;
        _lastFocusedColIdx = -1;
    }

    private void RememberCardFocus(View card, int rowIdx, int colIdx)
    {
        _lastFocusedView = card;
        _lastFocusWasHero = false;
        _lastFocusedRowIdx = rowIdx;
        _lastFocusedColIdx = colIdx;
    }

    public void SetData(
        IReadOnlyList<CatalogRowData> rows,
        IReadOnlyList<WatchProgressEntry> continueWatching,
        IReadOnlySet<string> watchedContentIds,
        IReadOnlySet<string>? libraryContentIds = null,
        IReadOnlyList<WatchedItemEntry>? watchedItems = null)
    {
        _allCatalogRows = rows;
        _continueWatching = continueWatching;
        _watchedContentIds = watchedContentIds;
        if (libraryContentIds is not null) _libraryContentIds = libraryContentIds;
        if (watchedItems is not null) _watchedItems = watchedItems;

        if (rows.Count > 0 || continueWatching.Count > 0)
        {
            _emptyStateLabel.Hide();
        }

        // Performance optimization: skip rebuilding the entire DALi view tree if data is structurally identical!
        var sig = BuildDataSignature(rows, continueWatching, watchedContentIds);
        if (string.Equals(sig, _lastDataSignature, StringComparison.Ordinal) && _rowBindings.Count > 0)
        {
            UpdateHeroLibraryIcon();
            return;
        }

        // Fast path ao voltar do player ou marcar assistido: se os catálogos não mudaram e a fileira 0 já é
        // Continue Assistindo, atualiza SOMENTE a fileira 0 in-place (sem destruir Hero nem os demais catálogos!).
        var catalogRowsSig = BuildCatalogRowsSignature(rows);
        if (string.Equals(catalogRowsSig, _lastCatalogRowsSignature, StringComparison.Ordinal) &&
            _rowBindings.Count > 0 &&
            string.Equals(_rowBindings[0].Key, "continue_watching", StringComparison.Ordinal))
        {
            var filteredCw = WatchProgressEntry.DeduplicateForContinueWatching(
                _continueWatching,
                w => MatchesFilter(w.ContentType),
                maxCount: 20,
                watchedItems: _watchedItems);
            if (filteredCw.Count > 0)
            {
                _lastDataSignature = sig;
                UpdateHeroLibraryIcon();
                UpdateContinueWatchingRowInPlace(filteredCw);
                return;
            }
        }

        _lastDataSignature = sig;
        _lastCatalogRowsSignature = catalogRowsSig;
        RebuildVisibleRows();
    }

    /// <summary>
    /// Smoothly swaps clean TMDB artwork (textless backdrops, textless posters, Clearlogos, PT-BR synopses & genres)
    /// in-place on the Hero and visible catalog cards without tearing down focus or rebuilding rows!
    /// Only displays Clearlogo over a card poster when TMDB actually provided a clean textless poster (preventing double logos!).
    /// </summary>
    public void ApplyEnrichedItemsInPlace(IReadOnlyDictionary<string, CatalogItem> enrichedById)
    {
        if (enrichedById.Count == 0) return;

        bool activeHeroUpdated = false;
        bool heroListChanged = false;
        for (int i = _heroSpotlights.Count - 1; i >= 0; i--)
        {
            if (enrichedById.TryGetValue(_heroSpotlights[i].Id, out var updated))
            {
                if (!updated.IsReleased || !HasRealHorizontalBackdrop(updated))
                {
                    _heroSpotlights.RemoveAt(i);
                    heroListChanged = true;
                    if (i == _heroIndex) activeHeroUpdated = true;
                    else if (i < _heroIndex) _heroIndex = Math.Max(0, _heroIndex - 1);
                    continue;
                }

                _heroSpotlights[i] = updated;
                if (i == _heroIndex)
                {
                    activeHeroUpdated = true;
                }
                else if (i == (_heroIndex + 1) % _heroSpotlights.Count)
                {
                    PreloadHeroSpotlight(updated);
                }
            }
        }

        bool hadNoHeroSpotlights = _heroSpotlights.Count == 0;
        if (heroListChanged || _heroSpotlights.Count < 8)
        {
            int countBefore = _heroSpotlights.Count;
            RefillHeroSpotlightsFromLoadedCatalogs(enrichedById);
            if (_heroSpotlights.Count != countBefore)
            {
                heroListChanged = true;
            }
            if (_heroSpotlights.Count > 0 && (heroListChanged || hadNoHeroSpotlights))
            {
                _heroIndex = hadNoHeroSpotlights ? 0 : Math.Clamp(_heroIndex, 0, _heroSpotlights.Count - 1);
                RebuildHeroDots();
                if (hadNoHeroSpotlights) _lastHeroUrl = string.Empty;
                activeHeroUpdated = true;
            }
            else if (heroListChanged)
            {
                RebuildHeroDots();
            }
        }

        if (activeHeroUpdated && _heroSpotlights.Count > 0 && _heroIndex < _heroSpotlights.Count)
        {
            ApplyHeroItem(_heroSpotlights[_heroIndex], animate: !heroListChanged);
        }

        foreach (var (id, updated) in enrichedById)
        {
            if (!_cardRefsById.TryGetValue(id, out var refs)) continue;
            foreach (var r in refs)
            {
                bool rowIsHydrated = true;
                var artUrl = r.IsLandscape
                    ? (!string.IsNullOrWhiteSpace(updated.Background)
                        ? updated.Background
                        : (!string.IsNullOrWhiteSpace(updated.LandscapePoster) ? updated.LandscapePoster : updated.Poster))
                    : updated.Poster;
                if (!string.IsNullOrWhiteSpace(artUrl))
                {
                    rowIsHydrated = UpdateRowImageTarget(r.PosterImg, artUrl);
                    if (rowIsHydrated)
                    {
                        _imageCache.LoadInto(r.PosterImg, artUrl, isBackdrop: r.IsLandscape, desiredWidth: r.ImgW, desiredHeight: r.ImgH, fadeInOnLoad: true);
                    }
                }

                if (r.IsLandscape)
                {
                    // Card editorial (estilo Apple TV): arte limpa + degradê na cor dominante + Clearlogo + metadados com selo de idade + sinopse fosca
                    r.BottomScrim.Show();
                    if (rowIsHydrated && !string.IsNullOrWhiteSpace(artUrl))
                    {
                        ApplyEditorialAccentTheme(r, artUrl, isBackdrop: true);
                    }
                    if (!string.IsNullOrWhiteSpace(updated.Logo))
                    {
                        r.FallbackTitleLbl.Hide();
                        r.LogoImg.Show();
                        r.LogoImg.RaiseToTop();
                        UpsertRowLogoTarget(r.PosterImg, r.LogoImg, updated.Logo, r.LogoW, r.LogoH);
                        if (rowIsHydrated)
                        {
                            _imageCache.LoadInto(r.LogoImg, updated.Logo, isBackdrop: false, desiredWidth: r.LogoW, desiredHeight: r.LogoH, fadeInOnLoad: true);
                        }
                    }
                    else
                    {
                        UpsertRowLogoTarget(r.PosterImg, r.LogoImg, null, r.LogoW, r.LogoH);
                        _imageCache.ReleaseFrom(r.LogoImg, resetOpacityToZero: true);
                        r.LogoImg.Hide();
                        r.FallbackTitleLbl.Text = updated.Name;
                        r.FallbackTitleLbl.Show();
                    }

                    UpdateEditorialMetaAndBadge(r, updated);
                    if (r.DescriptionLbl is not null)
                    {
                        r.DescriptionLbl.Text = FormatCardDescription(updated.Description);
                    }
                    continue;
                }

                if (rowIsHydrated && !string.IsNullOrWhiteSpace(artUrl) && _thematicCardByPosterImg.TryGetValue(r.PosterImg, out var thematicState))
                {
                    ApplyThematicCardTheme(thematicState, artUrl, isBackdrop: false);
                }

                // Prevent double logo: ONLY show Clearlogo / Title overlay when we have a clean textless poster!
                if (updated.HasCleanTextlessPoster)
                {
                    r.BottomScrim.Show();
                    if (!string.IsNullOrWhiteSpace(updated.Logo))
                    {
                        r.FallbackTitleLbl.Hide();
                        r.LogoImg.Show();
                        r.LogoImg.RaiseToTop();
                        UpsertRowLogoTarget(r.PosterImg, r.LogoImg, updated.Logo, r.LogoW, r.LogoH);
                        if (rowIsHydrated)
                        {
                            _imageCache.LoadInto(r.LogoImg, updated.Logo, isBackdrop: false, desiredWidth: r.LogoW, desiredHeight: r.LogoH, fadeInOnLoad: true);
                        }
                    }
                    else
                    {
                        UpsertRowLogoTarget(r.PosterImg, r.LogoImg, null, r.LogoW, r.LogoH);
                        _imageCache.ReleaseFrom(r.LogoImg, resetOpacityToZero: true);
                        r.LogoImg.Hide();
                        r.FallbackTitleLbl.Text = updated.Name.ToUpperInvariant();
                        r.FallbackTitleLbl.Show();
                    }
                }
                else if (string.IsNullOrWhiteSpace(artUrl))
                {
                    UpsertRowLogoTarget(r.PosterImg, r.LogoImg, null, r.LogoW, r.LogoH);
                    _imageCache.ReleaseFrom(r.LogoImg, resetOpacityToZero: true);
                    r.LogoImg.Hide();
                    r.FallbackTitleLbl.Text = updated.Name.ToUpperInvariant();
                    r.FallbackTitleLbl.Show();
                }
                else
                {
                    UpsertRowLogoTarget(r.PosterImg, r.LogoImg, null, r.LogoW, r.LogoH);
                    _imageCache.ReleaseFrom(r.LogoImg, resetOpacityToZero: true);
                    r.LogoImg.Hide();
                    r.FallbackTitleLbl.Hide();
                }

                var cat = BuildCardCategory(updated);
                if (!string.IsNullOrWhiteSpace(cat))
                {
                    r.CategoryLbl.Text = cat;
                }
            }
        }
    }

    private void UpdateTargetUrl(ImageView targetImg, string newUrl)
    {
        foreach (var b in _rowBindings)
        {
            for (int i = 0; i < b.ImageTargets.Count; i++)
            {
                if (ReferenceEquals(b.ImageTargets[i].Img, targetImg))
                {
                    var cur = b.ImageTargets[i];
                    b.ImageTargets[i] = (cur.Img, newUrl, cur.IsBackdrop, cur.W, cur.H);
                    return;
                }
            }
        }
    }

    private bool UpdateRowImageTarget(ImageView targetImg, string newUrl)
    {
        foreach (var b in _rowBindings)
        {
            for (int i = 0; i < b.ImageTargets.Count; i++)
            {
                if (ReferenceEquals(b.ImageTargets[i].Img, targetImg))
                {
                    var cur = b.ImageTargets[i];
                    b.ImageTargets[i] = (cur.Img, newUrl, cur.IsBackdrop, cur.W, cur.H);
                    int cardIdx = i / 2;
                    return b.HydratedStartCard >= 0 &&
                           cardIdx >= b.HydratedStartCard &&
                           cardIdx <= b.HydratedEndCard;
                }
            }
        }
        return false;
    }

    private void UpsertRowLogoTarget(ImageView posterImg, ImageView logoImg, string? logoUrl, int logoW = 218, int logoH = 62)
    {
        foreach (var b in _rowBindings)
        {
            int posterIdx = -1;
            for (int i = 0; i < b.ImageTargets.Count; i++)
            {
                if (ReferenceEquals(b.ImageTargets[i].Img, logoImg))
                {
                    var cur = b.ImageTargets[i];
                    b.ImageTargets[i] = (cur.Img, logoUrl, false, logoW, logoH);
                    return;
                }
                if (ReferenceEquals(b.ImageTargets[i].Img, posterImg))
                {
                    posterIdx = i;
                }
            }

            if (posterIdx >= 0)
            {
                // Mantém o logo imediatamente ao lado do pôster correspondente para nunca cair fora da janela de hidratação
                b.ImageTargets.Insert(posterIdx + 1, (logoImg, logoUrl, false, logoW, logoH));
                return;
            }
        }
    }

    public void UpdateLibrarySet(IReadOnlySet<string> libraryIds)
    {
        _libraryContentIds = libraryIds;
        UpdateHeroLibraryIcon();
    }

    public void AppendRowItems(string rowKey, IReadOnlyList<CatalogItem> newItems, CatalogRowData updatedData)
    {
        int rowIdx = _rowBindings.FindIndex(b => b.CatalogData is not null && string.Equals(b.CatalogData.Key, rowKey, StringComparison.OrdinalIgnoreCase));
        if (rowIdx < 0) return;

        var binding = _rowBindings[rowIdx];
        var prevUp = rowIdx > 0 ? _rowBindings[rowIdx - 1].ScrollRow.FirstItem : _heroPlayBtn;
        var prevDown = rowIdx + 1 < _rowBindings.Count ? _rowBindings[rowIdx + 1].ScrollRow.FirstItem : null;

        bool isLandscape = binding.IsLandscape;
        int imgW = isLandscape ? 560 : 262;
        int imgH = isLandscape ? 640 : 393;
        int logoW = isLandscape ? 280 : 218;
        int logoH = isLandscape ? 62 : 62;
        int startIndex = binding.CatalogData?.Items.Count ?? 0;
        for (int k = 0; k < Math.Min(10, newItems.Count); k++)
        {
            var item = newItems[k];
            int? rank = binding.IsRankedTop10 && (startIndex + k) < 10 ? (startIndex + k + 1) : null;
            var (card, img, logoImg) = CreateNuvioPosterCard(item, rank, hydrateNow: false, isLandscape: isLandscape);
            binding.ScrollRow.AddItem(card);
            var artUrl = isLandscape ? (!string.IsNullOrWhiteSpace(item.Poster) ? item.Poster : item.Background) : item.Poster;
            binding.ImageTargets.Add((img, artUrl, isLandscape, imgW, imgH));
            var initialLogoUrl = item.HasCleanTextlessPoster && !string.IsNullOrWhiteSpace(item.Logo) ? item.Logo : null;
            binding.ImageTargets.Add((logoImg, initialLogoUrl, false, logoW, logoH));
        }

        binding.ScrollRow.BindVerticalNeighbors(prevUp, prevDown);
        _rowBindings[rowIdx] = binding with { CatalogData = updatedData, LoadMoreSent = false };
        if (Math.Abs(rowIdx - _rowsList.FocusedIndex) <= 1)
        {
            SyncRowVisibleImages(rowIdx);
        }
    }

    /// <summary>Appends newly lazy-loaded catalog rows to the bottom of Home without rebuilding the view tree or losing focus.</summary>
    public void AppendCatalogRows(IReadOnlyList<CatalogRowData> newRows)
    {
        if (newRows.Count == 0) return;

        var existingKeys = new HashSet<string>(_allCatalogRows.Select(r => r.Key), StringComparer.OrdinalIgnoreCase);
        var uniqueNew = newRows.Where(r => r.Items.Count > 0 && existingKeys.Add(r.Key)).ToList();
        if (uniqueNew.Count == 0) return;

        var combined = new List<CatalogRowData>(_allCatalogRows.Count + uniqueNew.Count);
        combined.AddRange(_allCatalogRows);
        combined.AddRange(uniqueNew);
        _allCatalogRows = combined;
        _lastDataSignature = BuildDataSignature(_allCatalogRows, _continueWatching, _watchedContentIds);
        _lastCatalogRowsSignature = BuildCatalogRowsSignature(_allCatalogRows);

        int firstAddedRowIdx = -1;
        foreach (var row in uniqueNew)
        {
            if (!MatchesFilter(row.Type)) continue;
            if (_rowBindings.Any(b => string.Equals(b.Key, row.Key, StringComparison.OrdinalIgnoreCase))) continue;

            int prevLastIdx = _rowBindings.Count - 1;
            bool isRec = row.Key.StartsWith("nuvio:rec:", StringComparison.OrdinalIgnoreCase);
            bool isTop10 = !isRec && (
                row.Title.Contains("Top", StringComparison.OrdinalIgnoreCase) ||
                row.Title.Contains("Popular", StringComparison.OrdinalIgnoreCase));
            AddCatalogRow(row, isTop10);

            int newIdx = _rowBindings.Count - 1;
            if (firstAddedRowIdx < 0) firstAddedRowIdx = newIdx;

            var newFirst = _rowBindings[newIdx].ScrollRow.FirstItem;
            if (prevLastIdx >= 0)
            {
                var prevUp = prevLastIdx > 0 ? _rowBindings[prevLastIdx - 1].ScrollRow.FirstItem : _heroPlayBtn;
                _rowBindings[prevLastIdx].ScrollRow.BindVerticalNeighbors(prevUp, newFirst);
                _rowBindings[newIdx].ScrollRow.BindVerticalNeighbors(_rowBindings[prevLastIdx].ScrollRow.FirstItem, null);
            }
            else
            {
                _emptyStateLabel.Hide();
                _heroPlayBtn.DownFocusableView = newFirst;
                _heroLibBtn.DownFocusableView = newFirst;
                _heroInfoBtn.DownFocusableView = newFirst;
                _heroTrailerBtn.DownFocusableView = newFirst;
                _heroNextBtn.DownFocusableView = newFirst;
                _rowBindings[newIdx].ScrollRow.BindVerticalNeighbors(_heroPlayBtn, null);
            }
        }

        if (firstAddedRowIdx >= 0)
        {
            int center = _lastFocusedRowIdx >= 0 ? _lastFocusedRowIdx : 0;
            if (firstAddedRowIdx <= center + 2)
            {
                HydrateRowsAround(center);
            }
        }
    }

    public View? GetPrimaryFocusView() =>
        _activeHeroItem is not null ? _heroPlayBtn : (_rowBindings.Count > 0 ? _rowBindings[0].ScrollRow.FirstItem : _topPillTarget);

    /// <summary>
    /// Returns the exact card/button the user was last focused on so returning from the Sidebar,
    /// Detail screen, Popups, or Player NEVER jumps Home back to the top.
    /// </summary>
    public View? GetResumeFocusView()
    {
        if (!_lastFocusWasHero && _lastFocusedRowIdx >= 0 && _lastFocusedRowIdx < _rowBindings.Count)
        {
            var items = _rowBindings[_lastFocusedRowIdx].ScrollRow.Items;
            if (items.Count > 0)
            {
                int col = Math.Clamp(_lastFocusedColIdx, 0, items.Count - 1);
                return items[col];
            }
        }
        if (_lastFocusWasHero && _lastFocusedView is not null)
        {
            return _lastFocusedView;
        }
        return GetPrimaryFocusView();
    }

    private void RebuildVisibleRows()
    {
        _rowsList.ClearEntries();
        _rowBindings.Clear();
        _rowHeaders.Clear();
        _activeHeaderRowIdx = -1;
        _cardRefsById.Clear();
        _editorialCardRefByPosterImg.Clear();
        _thematicCardByPosterImg.Clear();
        _enrichedRowKeys.Clear();
        _heroSpotlights.Clear();
        _lastHydratedRow = -1;
        _pendingHydrateRow = -1;
        _lastHeroUrl = string.Empty;

        var filteredCw = WatchProgressEntry.DeduplicateForContinueWatching(
            _continueWatching,
            w => MatchesFilter(w.ContentType),
            maxCount: 20,
            watchedItems: _watchedItems);

        var filteredCatalogs = _allCatalogRows
            .Where(r => r.Items.Count > 0 && MatchesFilter(r.Type))
            .ToList();

        BuildMixedHeroSpotlights(filteredCatalogs);

        if (_heroSpotlights.Count > 0)
        {
            _heroIndex = Math.Clamp(_heroIndex, 0, _heroSpotlights.Count - 1);
            RebuildHeroDots();
            // Carrega o destaque visível PRIMEIRO (prioridade total), depois pré-carrega só os próximos 2
            ApplyHeroItem(_heroSpotlights[_heroIndex], animate: false);
            for (int step = 1; step <= Math.Min(2, _heroSpotlights.Count - 1); step++)
            {
                PreloadHeroSpotlight(_heroSpotlights[(_heroIndex + step) % _heroSpotlights.Count]);
            }
            _heroContentLayer.Show();
        }
        else if (filteredCw.Count > 0)
        {
            var cw0 = filteredCw[0];
            ApplyHeroItem(new CatalogItem
            {
                Id = cw0.ContentId,
                Type = cw0.ContentType,
                Name = cw0.Name,
                Poster = cw0.Poster,
                Background = cw0.Backdrop,
                Logo = cw0.Logo
            }, animate: false);
            _dotsContainer.Hide();
            _heroContentLayer.Show();
        }

        if (filteredCw.Count == 0 && filteredCatalogs.Count == 0)
        {
            _emptyStateLabel.Text = _allCatalogRows.Count == 0
                ? "Carregando catálogos..."
                : L.T("home.empty_category");
            _emptyStateLabel.Show();
            return;
        }
        _emptyStateLabel.Hide();

        if (filteredCw.Count > 0)
        {
            AddContinueWatchingRow(filteredCw);
        }

        int catalogIdx = 0;
        foreach (var row in filteredCatalogs)
        {
            bool isRec = row.Key.StartsWith("nuvio:rec:", StringComparison.OrdinalIgnoreCase);
            bool isTop10 = !isRec && (catalogIdx < 2 ||
                           row.Title.Contains("Top", StringComparison.OrdinalIgnoreCase) ||
                           row.Title.Contains("Popular", StringComparison.OrdinalIgnoreCase));
            AddCatalogRow(row, isTop10);
            catalogIdx++;
        }

        var firstRowItem = _rowBindings.Count > 0 ? _rowBindings[0].ScrollRow.FirstItem : null;
        _heroPlayBtn.DownFocusableView = firstRowItem;
        _heroLibBtn.DownFocusableView = firstRowItem;
        _heroInfoBtn.DownFocusableView = firstRowItem;
        _heroTrailerBtn.DownFocusableView = firstRowItem;
        _heroNextBtn.DownFocusableView = firstRowItem;

        for (int i = 0; i < _rowBindings.Count; i++)
        {
            var up = i > 0 ? _rowBindings[i - 1].ScrollRow.FirstItem : _heroPlayBtn;
            var down = i + 1 < _rowBindings.Count ? _rowBindings[i + 1].ScrollRow.FirstItem : null;
            _rowBindings[i].ScrollRow.BindVerticalNeighbors(up, down);
        }

        int hydrateCenter = 0;
        if (!_lastFocusWasHero && _lastFocusedRowIdx >= 0 && _rowBindings.Count > 0)
        {
            int targetRow = Math.Clamp(_lastFocusedRowIdx, 0, _rowBindings.Count - 1);
            var rowItems = _rowBindings[targetRow].ScrollRow.Items;
            int targetCol = rowItems.Count > 0 ? Math.Clamp(_lastFocusedColIdx, 0, rowItems.Count - 1) : 0;
            _lastFocusedRowIdx = targetRow;
            _lastFocusedColIdx = targetCol;
            _lastFocusedView = rowItems.Count > 0 ? rowItems[targetCol] : null;
            hydrateCenter = targetRow;

            // Preserve split/collapsed Hero + exact vertical & horizontal scroll positions across data refreshes
            bool useSplit = targetRow == 0;
            _heroStage = useSplit ? HeroScrollStage.Split : HeroScrollStage.Collapsed;
            _heroCollapsed = true;
            float rowsY = useSplit ? SplitRowsContentY : ScrolledRowsY;
            float heroShift = useSplit ? SplitHeroShiftY : -NuvioThemeTokens.ViewportHeight;
            _rowsList.PositionY = rowsY;
            _rowsList.SizeHeight = ScrolledRowsH;
            _rowsBackdrop.PositionY = useSplit ? SplitRowsY : 0f;
            _rowsBackdrop.Opacity = 1.0f;
            _heroContentLayer.PositionY = heroShift;
            _heroBackdropLayer.PositionY = heroShift;
            _heroLeftScrim.PositionY = heroShift;
            _heroBottomScrim.PositionY = HeroBottomScrimY + heroShift;
            _heroContentLayer.Opacity = 1f;
            _heroBackdropLayer.Opacity = 1f;
            _heroLeftScrim.Opacity = 1f;
            _heroBottomScrim.Opacity = 1f;
            SetHeroLayersVisibility(useSplit);
            _rowsList.ScrollToIndex(targetRow, animate: false);
            _rowBindings[targetRow].ScrollRow.ScrollToIndex(targetCol, animate: false);
            if (Visibility && _lastFocusedView is not null)
            {
                var cur = FocusManager.Instance.GetCurrentFocusView();
                if (cur is null || cur.GetParent() is null)
                {
                    FocusManager.Instance.SetCurrentFocusView(_lastFocusedView);
                }
            }
        }

        HydrateRowsAround(hydrateCenter);
    }

private void AddContinueWatchingRow(List<WatchProgressEntry> items)
    {
        int rowIdx = _rowBindings.Count;
        const float containerH = 330f;
        const float scrollRowH = 298f;
        const float focusScale = 1.08f;

        var container = new View
        {
            Size = new Size(NuvioThemeTokens.ViewportWidth, containerH),
            BackgroundColor = Color.Transparent
        };

        var headerText = L.T("home.continue_watching");
        var cwHeader = NuvioUiComponents.CreateSectionHeader(headerText, x: RowPaddingLeft, y: 14f, pixelSize: 31f);
        container.Add(cwHeader);
        _rowHeaders.Add(new RowHeaderState(cwHeader, unfocusedY: 14f, focusedY: 0f, NuvioUiComponents.EstimateBoldTextWidth(headerText, 31f)));

        var scrollRow = new NuvioScrollRow(NuvioThemeTokens.ViewportWidth, scrollRowH, itemWidth: 364f, gap: 32f, paddingLeft: RowPaddingLeft, paddingTop: 24f)
        {
            Position = new Position(0, 44)
        };
        scrollRow.Scrolled += (col, _) => OnRowScrolled(rowIdx, col);
        container.Add(scrollRow);

        var targets = new List<(ImageView, string?, bool, int, int)>();
        var focusChildren = new List<View>();

        for (int i = 0; i < Math.Min(20, items.Count); i++)
        {
            var tileCard = BuildContinueWatchingTile(items[i], i == 0, rowIdx, i, targets);
            scrollRow.AddItem(tileCard);
            focusChildren.Add(tileCard);
        }

        _rowsList.AddEntry(container, containerH, focusChildren.ToArray());
        _rowBindings.Add(new RowBinding("continue_watching", null, scrollRow, targets, HydratedStartCard: -1, HydratedEndCard: -1, LoadMoreSent: true, IsRankedTop10: false, FocusScale: focusScale));
    }

    private void UpdateContinueWatchingRowInPlace(List<WatchProgressEntry> items)
    {
        if (_rowBindings.Count == 0 || !string.Equals(_rowBindings[0].Key, "continue_watching", StringComparison.Ordinal)) return;
        var oldBinding = _rowBindings[0];
        var scrollRow = oldBinding.ScrollRow;

        foreach (var (oldImg, _, _, _, _) in oldBinding.ImageTargets)
        {
            _thematicCardByPosterImg.Remove(oldImg);
            _imageCache.ReleaseFrom(oldImg, resetOpacityToZero: true);
        }

        bool wasFocusedOnCw = !_lastFocusWasHero && _lastFocusedRowIdx == 0;
        int prevCol = Math.Max(0, _lastFocusedColIdx);

        scrollRow.ClearItems();
        var targets = new List<(ImageView, string?, bool, int, int)>();
        var focusChildren = new List<View>();
        int count = Math.Min(20, items.Count);
        for (int i = 0; i < count; i++)
        {
            var tileCard = BuildContinueWatchingTile(items[i], i == 0, rowIdx: 0, colIdx: i, targets);
            scrollRow.AddItem(tileCard);
            focusChildren.Add(tileCard);
        }

        _rowsList.ObserveEntryFocusChildren(0, focusChildren);
        _rowBindings[0] = oldBinding with
        {
            ImageTargets = targets,
            HydratedStartCard = -1,
            HydratedEndCard = -1
        };

        var firstRowItem = scrollRow.FirstItem;
        _heroPlayBtn.DownFocusableView = firstRowItem;
        _heroLibBtn.DownFocusableView = firstRowItem;
        _heroInfoBtn.DownFocusableView = firstRowItem;
        _heroTrailerBtn.DownFocusableView = firstRowItem;
        _heroNextBtn.DownFocusableView = firstRowItem;

        var row1First = _rowBindings.Count > 1 ? _rowBindings[1].ScrollRow.FirstItem : null;
        scrollRow.BindVerticalNeighbors(_heroPlayBtn, row1First);
        if (_rowBindings.Count > 1)
        {
            var row2First = _rowBindings.Count > 2 ? _rowBindings[2].ScrollRow.FirstItem : null;
            _rowBindings[1].ScrollRow.BindVerticalNeighbors(firstRowItem, row2First);
        }

        if (wasFocusedOnCw && scrollRow.Items.Count > 0)
        {
            int targetCol = Math.Clamp(prevCol, 0, scrollRow.Items.Count - 1);
            _lastFocusedColIdx = targetCol;
            _lastFocusedView = scrollRow.Items[targetCol];
            scrollRow.ScrollToIndex(targetCol, animate: false);
            if (Visibility)
            {
                var cur = FocusManager.Instance.GetCurrentFocusView();
                if (cur is null || cur.GetParent() is null)
                {
                    FocusManager.Instance.SetCurrentFocusView(_lastFocusedView);
                }
            }
        }

        SyncRowVisibleImages(0);
    }

    private NuvioFocusableCard BuildContinueWatchingTile(
        WatchProgressEntry entry,
        bool isFirst,
        int rowIdx,
        int colIdx,
        List<(ImageView, string?, bool, int, int)> targets)
    {
        // Exact Photo 2: Real GPU curved corners directly on ImageView + 3D Nuvio TV depth BoxShadow!
        // NOTE: Do NOT set ClipToBoundingBox on outer card or it clips the GPU BoxShadow!
        // Fundo escuro + recuo de 1.5px na base da imagem evitam o brilho branco de anti-aliasing nos cantos inferiores.
        var cardBacking = NuvioThemeTokens.FromHex("#121216");
        var card = new NuvioFocusableCard(
            width: 364f,
            height: 248f,
            normalBackground: cardBacking,
            focusedBackground: cardBacking,
            focusRingColor: Color.Transparent,
            cornerRadius: NuvioUiComponents.CardCornerRadius,
            focusedScale: 1.08f,
            borderless: true,
            enableDepthShadow: true);
        NuvioUiComponents.ApplyRoundedCorners(card, NuvioUiComponents.CardCornerRadius);

        var img = new ImageView
        {
            Position = new Position(0, 0),
            Size = new Size(364f, 246.5f),
            FittingMode = FittingModeType.ScaleToFill,
            Opacity = 0f
        };
        NuvioUiComponents.ApplyRoundedCorners(img, NuvioUiComponents.CardCornerRadius);
        card.Add(img);
        var imgUrl = !string.IsNullOrWhiteSpace(entry.Backdrop) ? entry.Backdrop : entry.Poster;
        targets.Add((img, imgUrl, true, 364, 248));

        // Blur progressivo real em alta resolução (182x124, Gaussian 3-pass + rampa alpha no próprio PNG) com cantos arredondados nativos na GPU
        var cwBlurImg = new ImageView
        {
            Position = new Position(0, 0),
            Size = new Size(364f, 248f),
            FittingMode = FittingModeType.ScaleToFill,
            Opacity = 0f
        };
        NuvioUiComponents.ApplyRoundedCorners(cwBlurImg, NuvioUiComponents.CardCornerRadius);
        card.Add(cwBlurImg);
        img.ResourceReady += (_, _) =>
        {
            try
            {
                var srcUrl = img.ResourceUrl;
                if (!string.IsNullOrEmpty(srcUrl))
                {
                    ApplyContinueWatchingFrostBlur(img, cwBlurImg, srcUrl);
                }
            }
            catch { }
        };

        var cwScrim = PlayerVisualHelper.CreateVerticalGradient(
            0f, 92f, 364f, 156f,
            NuvioThemeTokens.BottomRadius(NuvioUiComponents.CardCornerRadius),
            (0.00f, Color.Transparent),
            (0.42f, NuvioThemeTokens.FromHex("#16181E", 0.14f)),
            (0.74f, NuvioThemeTokens.FromHex("#14161C", 0.36f)),
            (1.00f, NuvioThemeTokens.FromHex("#12141A", 0.50f)));
        card.Add(cwScrim);

        var cwLogoImg = new ImageView
        {
            Position = new Position(38, 114),
            Size = new Size(288, 66),
            FittingMode = FittingModeType.ShrinkToFit,
            Opacity = 0f
        };
        card.Add(cwLogoImg);
        if (!string.IsNullOrWhiteSpace(entry.Logo))
        {
            targets.Add((cwLogoImg, entry.Logo, false, 288, 66));
        }
        else
        {
            cwLogoImg.Hide();
            targets.Add((cwLogoImg, null, false, 288, 66));
            var fallbackLbl = new TextLabel
            {
                Position = new Position(22, 134),
                Size = new Size(320, 44),
                Text = entry.Name.ToUpperInvariant(),
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 26f,
                TextColor = Color.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                TextShadow = new TextShadow(Color.Black, new Vector2(0f, 2f), 6f),
                Ellipsis = true
            };
            NuvioUiComponents.ApplyFontWeight(fallbackLbl, "bold");
            card.Add(fallbackLbl);
        }

        // Exact Nuvio TV bottom-left: play triangle SVG + Bold frosted footer
        var initialCwFrosted = new Color(0.92f, 0.94f, 0.97f, 0.84f);
        var playIcon = NuvioUiComponents.CreateMonochromeIcon("ic_nuvio_play.svg", 18f, 203.5f, 23f, initialCwFrosted);
        card.Add(playIcon);
        var infoLbl = new TextLabel
        {
            Position = new Position(48, 198),
            Size = new Size(298, 34),
            Text = BuildContinueWatchingFooter(entry),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 21.5f,
            TextColor = initialCwFrosted,
            TextShadow = new TextShadow(new Color(0f, 0f, 0f, 0.34f), new Vector2(0f, 1f), 5f),
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(infoLbl, "extraBold");
        card.Add(infoLbl);
        var cwState = new ThematicCardState(cwScrim, infoLbl, playIcon, isContinueWatching: true, desiredWidth: 364, frostBlurImage: cwBlurImg);
        _thematicCardByPosterImg[img] = cwState;

        if (isFirst) card.KeyEvent += OnLeftEdgeOpenSidebar;

        card.FocusGained += (_, _) =>
        {
            cwState.IsFocused = true;
            playIcon.Color = cwState.FocusedTextColor;
            infoLbl.TextColor = cwState.FocusedTextColor;
            RememberCardFocus(card, rowIdx, colIdx);
            OnRowEntered(rowIdx, colIdx);
            ScheduleDetailBackdropPrefetch(entry.Backdrop ?? entry.Poster, entry.Logo);
            ContinueWatchingFocused?.Invoke(entry);
        };
        card.FocusLost += (_, _) =>
        {
            cwState.IsFocused = false;
            playIcon.Color = cwState.UnfocusedTextColor;
            infoLbl.TextColor = cwState.UnfocusedTextColor;
        };
        card.Activated += (_, _) => ContinueWatchingActivated?.Invoke(entry);
        card.LongPressed += (_, _) => ContinueWatchingLongPressed?.Invoke(entry);
        return card;
    }

    private static string BuildContinueWatchingFooter(WatchProgressEntry entry)
    {
        if (entry.IsNextUp && entry.Season is > 0 && entry.Episode is > 0)
        {
            return $"T{entry.Season}, E{entry.Episode} · Próximo";
        }
        var remainingText = FormatRemainingTime(entry.PositionMs, entry.DurationMs);
        if (entry.Season is > 0 && entry.Episode is > 0)
        {
            return string.IsNullOrWhiteSpace(remainingText)
                ? $"T{entry.Season}, E{entry.Episode}"
                : $"T{entry.Season}, E{entry.Episode} · {remainingText}";
        }
        return string.IsNullOrWhiteSpace(remainingText) ? "Continuar" : remainingText;
    }

    private static string FormatRemainingTime(long positionMs, long durationMs)
    {
        if (durationMs <= 0) return string.Empty;
        long remMs = Math.Max(60_000, durationMs - Math.Max(0, positionMs));
        int totalMin = (int)Math.Ceiling(remMs / 60_000.0);
        if (totalMin < 60) return $"{totalMin} min";
        int h = totalMin / 60;
        int m = totalMin % 60;
        return m > 0 ? $"{h}h {m} min" : $"{h}h";
    }

    private void AddCatalogRow(CatalogRowData row, bool isRankedTop10)
    {
        int rowIdx = _rowBindings.Count;
        // Catálogos configurados como landscape no AIOMetadata usam cards editoriais verticais grandes (560x640);
        // catálogos padrão exibem exatamente 6 cards 262x393 inteiros na tela (88..1830) + 7º card parcial na borda direita (gap 34px).
        bool isLandscape = row.IsLandscapeRow;
        float cardW = isLandscape ? 560f : 262f;
        float cardH = isLandscape ? 640f : 393f;
        float cardGap = isLandscape ? 28f : 34f;
        float scrollRowH = isLandscape ? 690f : 443f;
        float containerH = isLandscape ? 722f : 475f;
        float focusScale = isLandscape ? 1.05f : 1.08f;
        int imgW = (int)cardW;
        int imgH = (int)cardH;
        int logoW = isLandscape ? 280 : 218;
        int logoH = isLandscape ? 62 : 62;

        var container = new View
        {
            Size = new Size(NuvioThemeTokens.ViewportWidth, containerH),
            BackgroundColor = Color.Transparent
        };

        // Título sobe suavemente (+14px) SOMENTE quando o card ampliado estiver embaixo do texto
        const float headerUnfocusedY = 14f;
        var rowHeader = NuvioUiComponents.CreateSectionHeader(row.Title, x: RowPaddingLeft, y: headerUnfocusedY, width: 1500f, pixelSize: 31f);
        container.Add(rowHeader);
        _rowHeaders.Add(new RowHeaderState(rowHeader, unfocusedY: headerUnfocusedY, focusedY: 0f, NuvioUiComponents.EstimateBoldTextWidth(row.Title, 31f)));

        var scrollRow = new NuvioScrollRow(NuvioThemeTokens.ViewportWidth, scrollRowH, itemWidth: cardW, gap: cardGap, paddingLeft: RowPaddingLeft, paddingTop: 24f)
        {
            Position = new Position(0, 44)
        };
        scrollRow.Scrolled += (col, _) => OnRowScrolled(rowIdx, col);
        container.Add(scrollRow);

        var targets = new List<(ImageView, string?, bool, int, int)>();
        var focusChildren = new List<View>();
        const bool hydrateNow = false;

        // Economia de recursos na TV: limita a 10 cards por fileira na Home; restante somente ao clicar em "Ver Todos ›"
        int visibleCount = Math.Min(10, row.Items.Count);
        for (int i = 0; i < visibleCount; i++)
        {
            var item = row.Items[i];
            int? rank = isRankedTop10 && i < 10 ? i + 1 : null;
            var (card, img, logoImg) = CreateNuvioPosterCard(item, rank, hydrateNow, isLandscape);
            if (i == 0) card.KeyEvent += OnLeftEdgeOpenSidebar;

            int itemIdx = i;
            var capturedItem = item;
            card.FocusGained += (_, _) =>
            {
                RememberCardFocus(card, rowIdx, itemIdx);
                OnRowEntered(rowIdx, itemIdx);
                ScheduleDetailBackdropPrefetch(capturedItem.Background ?? capturedItem.LandscapePoster, capturedItem.Logo);
            };

            scrollRow.AddItem(card);
            bool useBackdrop = isLandscape && !string.IsNullOrWhiteSpace(item.Background);
            // Quando TMDB está ativo, aguarda arte limpa sem texto (placeholder cinza #26262A); sem TMDB, exibe capa original do addon
            var artUrl = isLandscape
                ? (useBackdrop ? item.Background : null)
                : ((item.HasCleanTextlessPoster || !TmdbArtworkEnabled) && !item.IsLandscapePoster ? item.Poster : null);
            targets.Add((img, artUrl, useBackdrop, imgW, imgH));
            var initialLogoUrl = (isLandscape || item.HasCleanTextlessPoster) && !string.IsNullOrWhiteSpace(item.Logo) ? item.Logo : null;
            targets.Add((logoImg, initialLogoUrl, false, logoW, logoH));
            focusChildren.Add(card);
        }

        int seeAllColIdx = visibleCount;
        var seeAll = new NuvioFocusableCard(cardW, cardH, NuvioThemeTokens.Surface, NuvioThemeTokens.Accent, Color.Transparent, NuvioUiComponents.CardCornerRadius, focusScale, borderless: true, enableDepthShadow: true);
        NuvioUiComponents.ApplyRoundedCorners(seeAll, NuvioUiComponents.CardCornerRadius);
        var seeAllLbl = new TextLabel
        {
            Size = new Size(cardW, cardH),
            Text = L.T("common.see_all"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 25f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(seeAllLbl, "bold");
        seeAll.Add(seeAllLbl);
        seeAll.FocusGained += (_, _) =>
        {
            seeAllLbl.TextColor = Color.Black;
            RememberCardFocus(seeAll, rowIdx, seeAllColIdx);
            OnRowEntered(rowIdx, seeAllColIdx);
        };
        seeAll.FocusLost += (_, _) => seeAllLbl.TextColor = Color.White;
        seeAll.Activated += (_, _) => SeeAllRequested?.Invoke(row);
        scrollRow.AddItem(seeAll);
        focusChildren.Add(seeAll);

        _rowsList.AddEntry(container, containerH, focusChildren.ToArray());
        _rowBindings.Add(new RowBinding(row.Key, row, scrollRow, targets, HydratedStartCard: -1, HydratedEndCard: -1, LoadMoreSent: false, IsRankedTop10: isRankedTop10, FocusScale: focusScale, IsLandscape: isLandscape));
    }

    private (NuvioFocusableCard Card, ImageView Img, ImageView LogoImg) CreateNuvioPosterCard(
        CatalogItem item,
        int? rankNumber,
        bool hydrateNow,
        bool isLandscape = false)
    {
        float cardW = isLandscape ? 560f : 262f;
        float cardH = isLandscape ? 640f : 393f;
        float focusScale = isLandscape ? 1.05f : 1.08f;
        int imgW = (int)cardW;
        int imgH = (int)cardH;
        int logoW = isLandscape ? 280 : 218;
        int logoH = isLandscape ? 62 : 62;
        bool useBackdrop = isLandscape && !string.IsNullOrWhiteSpace(item.Background);
        var artUrl = isLandscape
            ? (useBackdrop ? item.Background : null)
            : ((item.HasCleanTextlessPoster || !TmdbArtworkEnabled) && !item.IsLandscapePoster ? item.Poster : null);

        // Real GPU rounded corners directly on ImageView + 3D Nuvio TV depth BoxShadow (placeholder escuro sem brilho nos cantos)
        var cardBacking = NuvioThemeTokens.FromHex("#141418");
        var card = new NuvioFocusableCard(
            width: cardW,
            height: cardH,
            normalBackground: cardBacking,
            focusedBackground: cardBacking,
            focusRingColor: Color.Transparent,
            cornerRadius: NuvioUiComponents.CardCornerRadius,
            focusedScale: focusScale,
            borderless: true,
            enableDepthShadow: true);
        NuvioUiComponents.ApplyRoundedCorners(card, NuvioUiComponents.CardCornerRadius);

        // Recua 1.5px na base para que o bottomScrim cubra 100% da curva inferior sem brilho branco de anti-aliasing
        var img = new ImageView
        {
            Position = new Position(0, 0),
            Size = new Size(cardW, cardH - 1.5f),
            FittingMode = FittingModeType.ScaleToFill,
            Opacity = 0f
        };
        NuvioUiComponents.ApplyRoundedCorners(img, NuvioUiComponents.CardCornerRadius);
        card.Add(img);
        if (hydrateNow && !string.IsNullOrWhiteSpace(artUrl))
        {
            _imageCache.LoadInto(img, artUrl, isBackdrop: useBackdrop, desiredWidth: imgW, desiredHeight: imgH, fadeInOnLoad: true);
        }

        if (rankNumber is >= 1 and <= 10)
        {
            var topScrim = PlayerVisualHelper.CreateVerticalGradient(
                0f, 0f, cardW, isLandscape ? 132f : 110f,
                NuvioThemeTokens.TopRadius(NuvioUiComponents.CardCornerRadius),
                (0.0f, NuvioThemeTokens.FromHex("#000000", 0.50f)),
                (1.0f, Color.Transparent));
            card.Add(topScrim);

            var rankBadge = CreateGradientRankBadge(rankNumber.Value, isLandscape);
            card.Add(rankBadge);
            rankBadge.RaiseToTop();
        }

        float bottomScrimY = isLandscape ? 404f : 253f;
        float bottomScrimH = isLandscape ? 236f : 140f;
        var bottomScrim = isLandscape
            ? PlayerVisualHelper.CreateVerticalGradient(
                0f, bottomScrimY, cardW, bottomScrimH,
                NuvioThemeTokens.BottomRadius(NuvioUiComponents.CardCornerRadius),
                (0.00f, Color.Transparent),
                (0.22f, NuvioThemeTokens.FromHex("#16161B", 0.36f)),
                (0.42f, NuvioThemeTokens.FromHex("#16161B", 0.88f)),
                (0.62f, NuvioThemeTokens.FromHex("#101014", 0.97f)),
                (1.00f, NuvioThemeTokens.FromHex("#101014", 0.99f)))
            : PlayerVisualHelper.CreateVerticalGradient(
                0f, bottomScrimY, cardW, bottomScrimH,
                NuvioThemeTokens.BottomRadius(NuvioUiComponents.CardCornerRadius),
                (0.0f, Color.Transparent),
                (0.52f, NuvioThemeTokens.FromHex("#1A1D24", 0.28f)),
                (1.0f, NuvioThemeTokens.FromHex("#14171E", 0.62f)));
        card.Add(bottomScrim);

        EditorialCardState? editorialState = null;
        if (isLandscape)
        {
            // Suave véu translúcido inferior (efeito vidro fosco Apple TV sem FBO blur pesado)
            var frostedOverlay = PlayerVisualHelper.CreateVerticalGradient(
                0f, 486f, cardW, 154f,
                NuvioThemeTokens.BottomRadius(NuvioUiComponents.CardCornerRadius),
                (0.00f, Color.Transparent),
                (0.45f, new Color(1f, 1f, 1f, 0.045f)),
                (1.00f, new Color(1f, 1f, 1f, 0.075f)));
            card.Add(frostedOverlay);

            // Linha horizontal com LinearLayout (mesmo padrão do DetailView) para evitar corte precoce antes do selo de idade
            var metaRow = new View
            {
                Position = new Position(28, 500),
                Size = new Size(cardW - 56f, 32f),
                BackgroundColor = Color.Transparent,
                ClippingMode = ClippingModeType.ClipToBoundingBox,
                Layout = new LinearLayout
                {
                    LinearOrientation = LinearLayout.Orientation.Horizontal,
                    CellPadding = new Size2D(10, 0),
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            editorialState = new EditorialCardState(card, frostedOverlay, metaRow);
        }

        var logoImg = new ImageView
        {
            Position = new Position(isLandscape ? 28 : 22, isLandscape ? 424 : 278),
            Size = new Size(logoW, logoH),
            FittingMode = FittingModeType.ShrinkToFit,
            Opacity = 0f
        };
        card.Add(logoImg);

        var titleLbl = new TextLabel
        {
            Position = new Position(isLandscape ? 28 : 16, isLandscape ? 410 : 308),
            Size = new Size(cardW - (isLandscape ? 56f : 32f), isLandscape ? 78 : 36),
            Text = isLandscape ? item.Name : item.Name.ToUpperInvariant(),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = isLandscape ? 34f : 22f,
            TextColor = Color.White,
            HorizontalAlignment = isLandscape ? HorizontalAlignment.Begin : HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            MultiLine = isLandscape,
            LineWrapMode = LineWrapMode.Word,
            TextShadow = new TextShadow(Color.Black, new Vector2(0f, 2f), 6f),
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(titleLbl, "bold");
        card.Add(titleLbl);

        if (isLandscape)
        {
            // Card editorial: sempre renderiza Clearlogo (se houver) ou título em negrito sobre a arte limpa
            if (!string.IsNullOrWhiteSpace(item.Logo))
            {
                titleLbl.Hide();
                if (hydrateNow) _imageCache.LoadInto(logoImg, item.Logo, isBackdrop: false, desiredWidth: logoW, desiredHeight: logoH);
            }
            else
            {
                logoImg.Hide();
            }
        }
        else if (item.HasCleanTextlessPoster)
        {
            // ZERO DOUBLE LOGO: only render Clearlogo/Title overlay when poster is clean textless (or missing poster)
            if (!string.IsNullOrWhiteSpace(item.Logo))
            {
                titleLbl.Hide();
                if (hydrateNow) _imageCache.LoadInto(logoImg, item.Logo, isBackdrop: false, desiredWidth: logoW, desiredHeight: logoH);
            }
            else
            {
                logoImg.Hide();
            }
        }
        else if (string.IsNullOrWhiteSpace(artUrl))
        {
            logoImg.Hide();
            // Mantém o placeholder cinza limpo enquanto o enriquecimento TMDB busca a capa sem logo
            titleLbl.Hide();
        }
        else
        {
            // Poster already contains baked-in title artwork from addon -> hide overlay logo/title!
            logoImg.Hide();
            titleLbl.Hide();
        }

        var unfocusedCatColor = editorialState is not null
            ? editorialState.UnfocusedMetaColor
            : NuvioUiComponents.CardSecondaryUnfocusedColor;
        TextLabel catLbl;
        ThematicCardState? posterThematicState = null;
        if (editorialState is not null)
        {
            catLbl = new TextLabel
            {
                WidthSpecification = LayoutParamPolicies.WrapContent,
                HeightSpecification = LayoutParamPolicies.WrapContent,
                Text = BuildEditorialMetaLine(item),
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 22f,
                TextColor = unfocusedCatColor,
                VerticalAlignment = VerticalAlignment.Center,
                TextShadow = new TextShadow(new Color(0f, 0f, 0f, 0.34f), new Vector2(0f, 1.5f), 5f),
                MultiLine = false,
                Ellipsis = false
            };
            NuvioUiComponents.ApplyFontWeight(catLbl, "extraBold");
            editorialState.MetaRow.Add(catLbl);
            card.Add(editorialState.MetaRow);
        }
        else
        {
            catLbl = new TextLabel
            {
                Position = new Position(14, 348),
                Size = new Size(cardW - 28f, 32),
                Text = BuildCardCategory(item),
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 22f,
                TextColor = new Color(0.92f, 0.94f, 0.97f, 0.84f),
                TextShadow = new TextShadow(new Color(0f, 0f, 0f, 0.34f), new Vector2(0f, 1.5f), 5f),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Ellipsis = true
            };
            NuvioUiComponents.ApplyFontWeight(catLbl, "extraBold");
            card.Add(catLbl);
            posterThematicState = new ThematicCardState(bottomScrim, catLbl, null, isContinueWatching: false, desiredWidth: imgW);
        }

        TextLabel? descLbl = null;
        if (isLandscape)
        {
            descLbl = new TextLabel
            {
                Position = new Position(28, 538),
                Size = new Size(cardW - 56f, 82),
                Text = FormatCardDescription(item.Description),
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 21f,
                TextColor = editorialState!.UnfocusedDescColor,
                HorizontalAlignment = HorizontalAlignment.Begin,
                VerticalAlignment = VerticalAlignment.Top,
                MultiLine = true,
                LineWrapMode = LineWrapMode.Word,
                TextShadow = new TextShadow(new Color(0f, 0f, 0f, 0.30f), new Vector2(0f, 1.5f), 6f),
                Ellipsis = true
            };
            NuvioUiComponents.ApplyFontWeight(descLbl, "extraBold");
            card.Add(descLbl);
        }

        if (editorialState is not null)
        {
            var ed = editorialState;
            var descRef = descLbl;
            card.FocusGained += (_, _) =>
            {
                ed.IsFocused = true;
                catLbl.TextColor = ed.FocusedMetaColor;
                if (descRef is not null) descRef.TextColor = ed.FocusedDescColor;
            };
            card.FocusLost += (_, _) =>
            {
                ed.IsFocused = false;
                catLbl.TextColor = ed.UnfocusedMetaColor;
                if (descRef is not null) descRef.TextColor = ed.UnfocusedDescColor;
            };
        }
        else if (posterThematicState is not null)
        {
            var th = posterThematicState;
            card.FocusGained += (_, _) =>
            {
                th.IsFocused = true;
                catLbl.TextColor = th.FocusedTextColor;
            };
            card.FocusLost += (_, _) =>
            {
                th.IsFocused = false;
                catLbl.TextColor = th.UnfocusedTextColor;
            };
        }

        var cardRef = new CardVisualRef(img, logoImg, titleLbl, catLbl, descLbl, bottomScrim, isLandscape, imgW, imgH, logoW, logoH, editorialState);
        if (isLandscape)
        {
            UpdateEditorialMetaAndBadge(cardRef, item);
            _editorialCardRefByPosterImg[img] = cardRef;
            if (hydrateNow && !string.IsNullOrWhiteSpace(artUrl))
            {
                ApplyEditorialAccentTheme(cardRef, artUrl, useBackdrop);
            }
        }
        else if (posterThematicState is not null)
        {
            _thematicCardByPosterImg[img] = posterThematicState;
            if (hydrateNow && !string.IsNullOrWhiteSpace(artUrl))
            {
                ApplyThematicCardTheme(posterThematicState, artUrl, isBackdrop: false);
            }
        }

        if (!_cardRefsById.TryGetValue(item.Id, out var list))
        {
            list = new List<CardVisualRef>();
            _cardRefsById[item.Id] = list;
        }
        list.Add(cardRef);

        if (_watchedContentIds.Contains(item.Id))
        {
            var badge = new View
            {
                Position = new Position(cardW - 48f, 14),
                Size = new Size(34, 34),
                BackgroundColor = new Color(0f, 0f, 0f, 0.78f),
                CornerRadius = NuvioThemeTokens.UniformRadius(17f)
            };
            badge.Add(NuvioUiComponents.CreateMonochromeIcon("ic_nuvio_check.svg", 7f, 7f, 20f, NuvioThemeTokens.Success));
            card.Add(badge);
        }

        card.Activated += (_, _) => ItemActivated?.Invoke(item);
        card.LongPressed += (_, _) => ItemLongPressed?.Invoke(item);
        return (card, img, logoImg);
    }

    private void PreloadHeroSpotlight(CatalogItem item)
    {
        var bgUrl = !string.IsNullOrWhiteSpace(item.Background) ? item.Background : item.Poster;
        if (!string.IsNullOrWhiteSpace(bgUrl))
        {
            _imageCache.Preload(bgUrl, isBackdrop: true);
        }
        if (!string.IsNullOrWhiteSpace(item.Logo))
        {
            _imageCache.Preload(item.Logo, isBackdrop: true);
        }
    }

    private static string BuildCardCategory(CatalogItem item)
    {
        if (item.Genres is { Count: > 0 } && !string.IsNullOrWhiteSpace(item.Genres[0]))
        {
            return item.Genres[0];
        }
        return item.Type.Equals("series", StringComparison.OrdinalIgnoreCase) ? "Série" : "Filme";
    }

    private static string BuildEditorialMetaLine(CatalogItem item)
    {
        var parts = new List<string> { item.Type.Equals("series", StringComparison.OrdinalIgnoreCase) ? "Série" : "Filme" };
        if (item.Genres is { Count: > 0 })
        {
            foreach (var g in item.Genres.Where(x => !string.IsNullOrWhiteSpace(x)).Take(2))
            {
                parts.Add(g.Trim());
            }
        }
        else if (!string.IsNullOrWhiteSpace(item.ImdbRating))
        {
            parts.Add($"★ {item.ImdbRating.Trim()}");
        }
        return string.Join(" · ", parts);
    }

    private static void UpdateEditorialMetaAndBadge(CardVisualRef r, CatalogItem item)
    {
        var metaText = BuildEditorialMetaLine(item);
        var ed = r.Editorial;
        if (ed is null)
        {
            r.CategoryLbl.Text = metaText;
            return;
        }

        if (ed.AgeBadge is not null)
        {
            try
            {
                ed.MetaRow.Remove(ed.AgeBadge);
                ed.AgeBadge.Dispose();
            }
            catch { }
            ed.AgeBadge = null;
        }

        r.CategoryLbl.Text = metaText;
        if (!string.IsNullOrWhiteSpace(item.Certification))
        {
            var badge = NuvioUiComponents.CreateAgeRatingBadge(item.Certification, x: 0f, y: 0f, height: 24f);
            ed.MetaRow.Add(badge);
            ed.AgeBadge = badge;
        }
    }

    private void ApplyEditorialAccentTheme(CardVisualRef r, string artUrl, bool isBackdrop)
    {
        var ed = r.Editorial;
        if (ed is null || string.IsNullOrWhiteSpace(artUrl)) return;
        if (string.Equals(ed.CurrentAccentUrl, artUrl, StringComparison.Ordinal)) return;
        ed.CurrentAccentUrl = artUrl;

        _imageCache.ResolveAmbientColor(artUrl, isBackdrop, r.ImgW, ambient =>
        {
            if (!string.Equals(ed.CurrentAccentUrl, artUrl, StringComparison.Ordinal)) return;

            try
            {
                // Degradê inferior com tom temático mais forte, saturado e quase opaco já na linha do tipo/gênero (estilo Apple TV)
                var (midR, midG, midB, deepR, deepG, deepB) = ComputeThematicTones(ambient, strongerEditorial: true);

                PlayerVisualHelper.ApplyLinearGradient(
                    r.BottomScrim,
                    new Vector2(0f, -0.5f),
                    new Vector2(0f, 0.5f),
                    NuvioThemeTokens.BottomRadius(NuvioUiComponents.CardCornerRadius),
                    (0.00f, Color.Transparent),
                    (0.22f, new Color(midR, midG, midB, 0.48f)),
                    (0.42f, new Color(midR, midG, midB, 0.95f)),
                    (0.62f, new Color(deepR, deepG, deepB, 0.99f)),
                    (1.00f, new Color(deepR, deepG, deepB, 1.00f)));

                // Mesmo estilo de texto do destaque: características em branco nítido negrito + descrição com vibrância de vidro fosco
                float metaR = Math.Clamp(0.93f + ambient.R * 0.10f, 0.93f, 1.0f);
                float metaG = Math.Clamp(0.93f + ambient.G * 0.10f, 0.93f, 1.0f);
                float metaB = Math.Clamp(0.93f + ambient.B * 0.10f, 0.93f, 1.0f);

                float frostR = Math.Clamp(0.86f + ambient.R * 0.22f, 0.86f, 1.0f);
                float frostG = Math.Clamp(0.86f + ambient.G * 0.22f, 0.86f, 1.0f);
                float frostB = Math.Clamp(0.86f + ambient.B * 0.22f, 0.86f, 1.0f);

                PlayerVisualHelper.ApplyLinearGradient(
                    ed.FrostedOverlay,
                    new Vector2(0f, -0.5f),
                    new Vector2(0f, 0.5f),
                    NuvioThemeTokens.BottomRadius(NuvioUiComponents.CardCornerRadius),
                    (0.00f, Color.Transparent),
                    (0.45f, new Color(frostR, frostG, frostB, 0.055f)),
                    (1.00f, new Color(frostR, frostG, frostB, 0.09f)));

                ed.UnfocusedMetaColor = new Color(metaR, metaG, metaB, 0.95f);
                ed.FocusedMetaColor = new Color(1f, 1f, 1f, 1.0f);
                ed.UnfocusedDescColor = new Color(frostR, frostG, frostB, 0.82f);
                ed.FocusedDescColor = new Color(Math.Min(1f, frostR + 0.06f), Math.Min(1f, frostG + 0.06f), Math.Min(1f, frostB + 0.06f), 0.94f);

                float shadowR = Math.Clamp(ambient.R * 0.14f, 0f, 0.08f);
                float shadowG = Math.Clamp(ambient.G * 0.14f, 0f, 0.08f);
                float shadowB = Math.Clamp(ambient.B * 0.14f, 0f, 0.08f);
                var metaShadow = new TextShadow(new Color(shadowR, shadowG, shadowB, 0.34f), new Vector2(0f, 1.5f), 5f);
                var descShadow = new TextShadow(new Color(shadowR, shadowG, shadowB, 0.30f), new Vector2(0f, 1.5f), 6f);
                r.CategoryLbl.TextColor = ed.IsFocused ? ed.FocusedMetaColor : ed.UnfocusedMetaColor;
                r.CategoryLbl.TextShadow = metaShadow;
                if (r.DescriptionLbl is not null)
                {
                    r.DescriptionLbl.TextColor = ed.IsFocused ? ed.FocusedDescColor : ed.UnfocusedDescColor;
                    r.DescriptionLbl.TextShadow = descShadow;
                }
            }
            catch
            {
                // Card pode ter sido descartado durante troca de filtro/perfil
            }
        });
    }

    private static (float midR, float midG, float midB, float deepR, float deepG, float deepB) ComputeThematicTones(Color ambient, bool strongerEditorial)
    {
        // Realça a saturação/croma da cor dominante para manter o tom vivo (ex: turquesa, âmbar, marrom quente)
        float avg = (ambient.R + ambient.G + ambient.B) / 3f;
        float satBoost = strongerEditorial ? 1.68f : 1.42f;
        float vr = Math.Clamp(avg + (ambient.R - avg) * satBoost, 0f, 1f);
        float vg = Math.Clamp(avg + (ambient.G - avg) * satBoost, 0f, 1f);
        float vb = Math.Clamp(avg + (ambient.B - avg) * satBoost, 0f, 1f);

        if (strongerEditorial)
        {
            return (
                Math.Clamp(vr * 0.82f, 0.06f, 0.76f),
                Math.Clamp(vg * 0.82f, 0.06f, 0.76f),
                Math.Clamp(vb * 0.82f, 0.06f, 0.76f),
                Math.Clamp(vr * 0.68f, 0.04f, 0.64f),
                Math.Clamp(vg * 0.68f, 0.04f, 0.64f),
                Math.Clamp(vb * 0.68f, 0.04f, 0.64f));
        }

        return (
            Math.Clamp(vr * 0.72f, 0.05f, 0.70f),
            Math.Clamp(vg * 0.72f, 0.05f, 0.70f),
            Math.Clamp(vb * 0.72f, 0.05f, 0.70f),
            Math.Clamp(vr * 0.54f, 0.04f, 0.58f),
            Math.Clamp(vg * 0.54f, 0.04f, 0.58f),
            Math.Clamp(vb * 0.54f, 0.04f, 0.58f));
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
                var (midR, midG, midB, deepR, deepG, deepB) = ComputeThematicTones(ambient, strongerEditorial: false);
                if (state.IsContinueWatching)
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
                    // Cards de pôster: remove degradê preto duro e aplica tom temático suave da capa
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
                if (state.PrimaryText is not null)
                {
                    state.PrimaryText.TextColor = currentColor;
                    state.PrimaryText.TextShadow = new TextShadow(new Color(deepR * 0.35f, deepG * 0.35f, deepB * 0.35f, 0.38f), new Vector2(0f, 1.5f), 5f);
                }
                if (state.SecondaryIcon is not null)
                {
                    state.SecondaryIcon.Color = currentColor;
                }
            }
            catch { }
        });
    }

    private const int CwFrostBlurMaxFiles = 180;
    private const int CwFrostBlurPruneInterval = 20;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _cwFrostBlurCache = new(StringComparer.Ordinal);
    private static int _cwFrostBlurInitialPruned;
    private static int _cwFrostBlurWritesSincePrune;
    private static int _cwFrostBlurPruning;

    private static void ScheduleFrostBlurCachePrune(bool force = false)
    {
        if (!force && System.Threading.Interlocked.Increment(ref _cwFrostBlurWritesSincePrune) < CwFrostBlurPruneInterval)
        {
            return;
        }
        if (System.Threading.Interlocked.CompareExchange(ref _cwFrostBlurPruning, 1, 0) != 0)
        {
            return;
        }
        System.Threading.Interlocked.Exchange(ref _cwFrostBlurWritesSincePrune, 0);

        _ = Task.Run(() =>
        {
            try
            {
                var tempDir = new System.IO.DirectoryInfo(System.IO.Path.GetTempPath());
                if (!tempDir.Exists) return;

                // Remove arquivos temporários órfãos de gravações interrompidas
                var staleCutoff = DateTime.UtcNow.AddMinutes(-5);
                foreach (var orphan in tempDir.EnumerateFiles("nuvio_cw_frost_v3_*.tmp"))
                {
                    try
                    {
                        if (orphan.LastWriteTimeUtc < staleCutoff) orphan.Delete();
                    }
                    catch { }
                }

                var files = tempDir.GetFiles("nuvio_cw_frost_v3_*.png");
                if (files.Length <= CwFrostBlurMaxFiles) return;

                Array.Sort(files, static (a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
                var removedPaths = new HashSet<string>(StringComparer.Ordinal);
                for (int i = CwFrostBlurMaxFiles; i < files.Length; i++)
                {
                    try
                    {
                        var fullPath = files[i].FullName;
                        files[i].Delete();
                        removedPaths.Add(fullPath);
                    }
                    catch { }
                }

                if (removedPaths.Count > 0)
                {
                    foreach (var kv in _cwFrostBlurCache)
                    {
                        if (removedPaths.Contains(kv.Value))
                        {
                            _cwFrostBlurCache.TryRemove(kv.Key, out _);
                        }
                    }
                }
            }
            catch { }
            finally
            {
                System.Threading.Interlocked.Exchange(ref _cwFrostBlurPruning, 0);
            }
        });
    }

    private static void TouchFrostBlurFileAsync(string path)
    {
        _ = Task.Run(() =>
        {
            try { System.IO.File.SetLastWriteTimeUtc(path, DateTime.UtcNow); } catch { }
        });
    }

    /// <summary>
    /// Gera e faz cache em disco/RAM de um PNG RGBA 182x124 com blur gaussiano real (3 passadas box blur separável)
    /// e transição progressiva smoothstep no canal alpha (0..54% nítido, 54%..84% transição suave, 84%..100% fosco).
    /// Mantém no máximo os 180 arquivos mais recentes (LRU) em disco para evitar crescimento ilimitado na TV.
    /// Sem AlphaMaskURL, o CornerRadius nativo da GPU recorta os cantos em 18px perfeitamente.
    /// </summary>
    internal static void ApplyContinueWatchingFrostBlur(ImageView sourceImg, ImageView targetBlurImg, string sourceResourceUrl)
    {
        if (System.Threading.Interlocked.Exchange(ref _cwFrostBlurInitialPruned, 1) == 0)
        {
            ScheduleFrostBlurCachePrune(force: true);
        }

        var localPath = sourceResourceUrl;
        if (localPath.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            try { localPath = new Uri(localPath).LocalPath; } catch { return; }
        }
        if (string.IsNullOrWhiteSpace(localPath) || !System.IO.File.Exists(localPath))
        {
            return;
        }

        if (_cwFrostBlurCache.TryGetValue(localPath, out var cachedPng) && System.IO.File.Exists(cachedPng))
        {
            targetBlurImg.ResourceUrl = cachedPng;
            targetBlurImg.Opacity = 1f;
            return;
        }

        string outPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"nuvio_cw_frost_v3_{ComputeFnv1a64(localPath):x16}.png");
        if (System.IO.File.Exists(outPath))
        {
            _cwFrostBlurCache[localPath] = outPath;
            TouchFrostBlurFileAsync(outPath);
            targetBlurImg.ResourceUrl = outPath;
            targetBlurImg.Opacity = 1f;
            return;
        }

        // Decodifica 182x124 na UI thread via loader nativo DALi (< 1ms) e processa blur + PNG em background
        const int targetW = 182;
        const int targetH = 124;
        byte[] rawBytes;
        int w, h, bpp;
        bool isBgr;
        try
        {
            using var size = new Size2D(targetW, targetH);
            using var pb = ImageLoader.LoadImageFromFile(localPath, size, FittingModeType.ScaleToFill, SamplingModeType.Box);
            if (pb is null) return;

            w = (int)pb.GetWidth();
            h = (int)pb.GetHeight();
            if (w <= 0 || h <= 0) return;

            var fmt = pb.GetPixelFormat();
            bpp = fmt switch
            {
                PixelFormat.RGB888 => 3,
                PixelFormat.RGBA8888 or PixelFormat.BGRA8888 => 4,
                _ => 0
            };
            if (bpp == 0) return;
            isBgr = fmt == PixelFormat.BGRA8888;

            IntPtr ptr = pb.GetBuffer();
            if (ptr == IntPtr.Zero) return;

            int byteLen = w * h * bpp;
            rawBytes = new byte[byteLen];
            System.Runtime.InteropServices.Marshal.Copy(ptr, rawBytes, 0, byteLen);
        }
        catch
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                int pixelCount = w * h;
                var rgbA = new byte[pixelCount * 3];
                var rgbB = new byte[pixelCount * 3];
                for (int i = 0; i < pixelCount; i++)
                {
                    int s = i * bpp;
                    int d = i * 3;
                    rgbA[d] = rawBytes[isBgr ? s + 2 : s];
                    rgbA[d + 1] = rawBytes[s + 1];
                    rgbA[d + 2] = rawBytes[isBgr ? s : s + 2];
                }

                // 3 passadas de box blur separável (r=9 em 182x124 ≈ sigma ~19px em 364x248, efeito vidro fosco cremoso)
                const int blurRadius = 9;
                for (int pass = 0; pass < 3; pass++)
                {
                    BoxBlurHorizontal(rgbA, rgbB, w, h, blurRadius);
                    BoxBlurVertical(rgbB, rgbA, w, h, blurRadius);
                }

                var scanlines = new byte[h * (1 + w * 4)];
                for (int y = 0; y < h; y++)
                {
                    int rowStart = y * (1 + w * 4);
                    scanlines[rowStart] = 0; // PNG filter None
                    float yn = h > 1 ? y / (float)(h - 1) : 1f;
                    float fade;
                    if (yn <= 0.54f) fade = 0f;
                    else if (yn >= 0.84f) fade = 1f;
                    else
                    {
                        float t = (yn - 0.54f) / 0.30f;
                        fade = t * t * (3f - 2f * t);
                    }
                    byte alphaByte = (byte)Math.Clamp((int)MathF.Round(fade * 255f), 0, 255);

                    int srcRow = y * w * 3;
                    for (int x = 0; x < w; x++)
                    {
                        int sp = srcRow + x * 3;
                        int dp = rowStart + 1 + x * 4;
                        scanlines[dp] = rgbA[sp];
                        scanlines[dp + 1] = rgbA[sp + 1];
                        scanlines[dp + 2] = rgbA[sp + 2];
                        scanlines[dp + 3] = alphaByte;
                    }
                }

                string tmpPath = outPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                WriteRgbaPng(tmpPath, w, h, scanlines);
                System.IO.File.Move(tmpPath, outPath, overwrite: true);
                _cwFrostBlurCache[localPath] = outPath;
                ScheduleFrostBlurCachePrune();

                UiThreadDispatcher.Post(() =>
                {
                    try
                    {
                        if (string.Equals(sourceImg.ResourceUrl, sourceResourceUrl, StringComparison.Ordinal))
                        {
                            targetBlurImg.ResourceUrl = outPath;
                            targetBlurImg.Opacity = 1f;
                        }
                    }
                    catch { }
                });
            }
            catch { }
        });
    }

    private static void BoxBlurHorizontal(byte[] src, byte[] dst, int w, int h, int radius)
    {
        int diam = radius * 2 + 1;
        for (int y = 0; y < h; y++)
        {
            int row = y * w * 3;
            int sumR = 0, sumG = 0, sumB = 0;
            for (int i = -radius; i <= radius; i++)
            {
                int sx = Math.Clamp(i, 0, w - 1);
                int p = row + sx * 3;
                sumR += src[p];
                sumG += src[p + 1];
                sumB += src[p + 2];
            }
            for (int x = 0; x < w; x++)
            {
                int dp = row + x * 3;
                dst[dp] = (byte)(sumR / diam);
                dst[dp + 1] = (byte)(sumG / diam);
                dst[dp + 2] = (byte)(sumB / diam);

                int addX = Math.Min(x + radius + 1, w - 1);
                int remX = Math.Max(x - radius, 0);
                int ap = row + addX * 3;
                int rp = row + remX * 3;
                sumR += src[ap] - src[rp];
                sumG += src[ap + 1] - src[rp + 1];
                sumB += src[ap + 2] - src[rp + 2];
            }
        }
    }

    private static void BoxBlurVertical(byte[] src, byte[] dst, int w, int h, int radius)
    {
        int diam = radius * 2 + 1;
        int stride = w * 3;
        for (int x = 0; x < w; x++)
        {
            int col = x * 3;
            int sumR = 0, sumG = 0, sumB = 0;
            for (int i = -radius; i <= radius; i++)
            {
                int sy = Math.Clamp(i, 0, h - 1);
                int p = sy * stride + col;
                sumR += src[p];
                sumG += src[p + 1];
                sumB += src[p + 2];
            }
            for (int y = 0; y < h; y++)
            {
                int dp = y * stride + col;
                dst[dp] = (byte)(sumR / diam);
                dst[dp + 1] = (byte)(sumG / diam);
                dst[dp + 2] = (byte)(sumB / diam);

                int addY = Math.Min(y + radius + 1, h - 1);
                int remY = Math.Max(y - radius, 0);
                int ap = addY * stride + col;
                int rp = remY * stride + col;
                sumR += src[ap] - src[rp];
                sumG += src[ap + 1] - src[rp + 1];
                sumB += src[ap + 2] - src[rp + 2];
            }
        }
    }

    private static ulong ComputeFnv1a64(string text)
    {
        ulong hash = 14695981039346656037UL;
        foreach (char c in text)
        {
            hash ^= (byte)(c & 0xFF);
            hash *= 1099511628211UL;
            hash ^= (byte)((c >> 8) & 0xFF);
            hash *= 1099511628211UL;
        }
        return hash;
    }

    private static void WriteRgbaPng(string path, int width, int height, byte[] rawScanlines)
    {
        using var ms = new System.IO.MemoryStream();
        ms.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });

        var ihdr = new byte[13];
        WriteBigEndianInt(ihdr, 0, width);
        WriteBigEndianInt(ihdr, 4, height);
        ihdr[8] = 8; // 8-bit
        ihdr[9] = 6; // RGBA
        WritePngChunk(ms, "IHDR", ihdr);

        byte[] compressed;
        using (var cms = new System.IO.MemoryStream())
        {
            using (var zs = new System.IO.Compression.ZLibStream(cms, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
            {
                zs.Write(rawScanlines, 0, rawScanlines.Length);
            }
            compressed = cms.ToArray();
        }
        WritePngChunk(ms, "IDAT", compressed);
        WritePngChunk(ms, "IEND", Array.Empty<byte>());
        System.IO.File.WriteAllBytes(path, ms.ToArray());
    }

    private static void WritePngChunk(System.IO.Stream s, string type, byte[] data)
    {
        var len = new byte[4];
        WriteBigEndianInt(len, 0, data.Length);
        s.Write(len, 0, 4);
        var typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        s.Write(typeBytes, 0, 4);
        if (data.Length > 0) s.Write(data, 0, data.Length);
        uint crc = ComputePngCrc32(typeBytes, data);
        var crcBytes = new byte[4];
        WriteBigEndianInt(crcBytes, 0, unchecked((int)crc));
        s.Write(crcBytes, 0, 4);
    }

    private static void WriteBigEndianInt(byte[] buf, int offset, int value)
    {
        buf[offset] = (byte)((value >> 24) & 0xFF);
        buf[offset + 1] = (byte)((value >> 16) & 0xFF);
        buf[offset + 2] = (byte)((value >> 8) & 0xFF);
        buf[offset + 3] = (byte)(value & 0xFF);
    }

    private static uint ComputePngCrc32(byte[] typeBytes, byte[] data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in typeBytes) crc = UpdateCrcByte(crc, b);
        foreach (byte b in data) crc = UpdateCrcByte(crc, b);
        return crc ^ 0xFFFFFFFFu;
    }

    private static uint UpdateCrcByte(uint crc, byte b)
    {
        crc ^= b;
        for (int i = 0; i < 8; i++)
        {
            crc = (crc & 1u) != 0 ? (crc >> 1) ^ 0xEDB88320u : (crc >> 1);
        }
        return crc;
    }

    private static string FormatCardDescription(string? description)
    {
        if (string.IsNullOrWhiteSpace(description)) return string.Empty;
        var clean = description.Replace("\r", " ").Replace("\n", " ").Trim();
        return clean.Length <= 135 ? clean : clean[..132].TrimEnd() + "...";
    }

    private void ApplyHeroTextContent(CatalogItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.Logo))
        {
            _heroLogo.Show();
            _heroTitle.Hide();
            _imageCache.LoadInto(_heroLogo, item.Logo, isBackdrop: true);
        }
        else
        {
            _heroLogo.Hide();
            _heroTitle.Text = item.Name.ToUpperInvariant();
            _heroTitle.Show();
        }

        MdbListRatings? heroRatings = TryGetHeroMdbListRatings(item);
        bool showMdbListHero = _mdbListSettings.MdbListEnabled && _mdbListSettings.MdbListShowOnHero && heroRatings is { HasAnyRating: true };

        var parts = new List<string> { item.Type.Equals("series", StringComparison.OrdinalIgnoreCase) ? "Série" : "Filme" };
        if (item.Genres is { Count: > 0 })
        {
            parts.AddRange(item.Genres.Where(g => !string.IsNullOrWhiteSpace(g)).Take(2).Select(g => g.Trim()));
        }
        else if (!showMdbListHero && !string.IsNullOrWhiteSpace(item.ImdbRating))
        {
            parts.Add($"★ {item.ImdbRating.Trim()}");
        }
        _heroMeta.Text = string.Join(" · ", parts);

        if (_heroAgeBadge is not null)
        {
            try
            {
                _heroMetaRow.Remove(_heroAgeBadge);
                _heroAgeBadge.Dispose();
            }
            catch { }
            _heroAgeBadge = null;
        }
        if (_heroMdbListStrip is not null)
        {
            try
            {
                _heroMetaRow.Remove(_heroMdbListStrip);
                _heroMdbListStrip.Dispose();
            }
            catch { }
            _heroMdbListStrip = null;
        }
        if (!string.IsNullOrWhiteSpace(item.Certification))
        {
            _heroAgeBadge = NuvioUiComponents.CreateAgeRatingBadge(item.Certification, x: 0f, y: 0f, height: 28f);
            _heroMetaRow.Add(_heroAgeBadge);
        }
        if (showMdbListHero)
        {
            _heroMdbListStrip = new View
            {
                WidthSpecification = LayoutParamPolicies.WrapContent,
                SizeHeight = 30f,
                BackgroundColor = Color.Transparent,
                Layout = new LinearLayout
                {
                    LinearOrientation = LinearLayout.Orientation.Horizontal,
                    CellPadding = new Size2D(12, 0),
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            if (NuvioUiComponents.PopulateMdbListRatingsStrip(_heroMdbListStrip, heroRatings, _mdbListSettings, compact: true) > 0)
            {
                _heroMetaRow.Add(_heroMdbListStrip);
            }
            else
            {
                _heroMdbListStrip.Dispose();
                _heroMdbListStrip = null;
            }
        }

        _heroOverview.Text = item.Description ?? string.Empty;
        ApplyHeroFrostedTextTheme(item);

        UpdateHeroLibraryIcon();
    }

    public void SetMdbListHeroRatings(IReadOnlyDictionary<string, MdbListRatings>? ratingsMap, AppUserSettings settings)
    {
        _mdbListSettings = settings;
        if (ratingsMap is not null)
        {
            foreach (var kv in ratingsMap)
            {
                if (kv.Value.HasAnyRating) _mdbListHeroRatings[kv.Key] = kv.Value;
            }
        }
        if (_heroSpotlights.Count > 0 && _heroIndex >= 0 && _heroIndex < _heroSpotlights.Count)
        {
            ApplyHeroTextContent(_heroSpotlights[_heroIndex]);
        }
    }

    private MdbListRatings? TryGetHeroMdbListRatings(CatalogItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.Id) && _mdbListHeroRatings.TryGetValue(item.Id, out var r1)) return r1;
        return null;
    }

    private void ApplyHeroFrostedTextTheme(CatalogItem item)
    {
        var bgUrl = !string.IsNullOrWhiteSpace(item.Background) ? item.Background : item.Poster;
        if (string.IsNullOrWhiteSpace(bgUrl)) return;
        if (string.Equals(_heroAccentUrl, bgUrl, StringComparison.Ordinal)) return;
        _heroAccentUrl = bgUrl;

        _imageCache.ResolveAmbientColor(bgUrl, isBackdrop: true, desiredWidth: 1280, ambient =>
        {
            if (!string.Equals(_heroAccentUrl, bgUrl, StringComparison.Ordinal)) return;
            try
            {
                // Características em branco nítido negrito + descrição mais grossa com vibrância de vidro fosco (estilo Apple TV)
                float metaR = Math.Clamp(0.93f + ambient.R * 0.10f, 0.93f, 1.0f);
                float metaG = Math.Clamp(0.93f + ambient.G * 0.10f, 0.93f, 1.0f);
                float metaB = Math.Clamp(0.93f + ambient.B * 0.10f, 0.93f, 1.0f);

                float frostR = Math.Clamp(0.86f + ambient.R * 0.22f, 0.86f, 1.0f);
                float frostG = Math.Clamp(0.86f + ambient.G * 0.22f, 0.86f, 1.0f);
                float frostB = Math.Clamp(0.86f + ambient.B * 0.22f, 0.86f, 1.0f);

                float shadowR = Math.Clamp(ambient.R * 0.14f, 0f, 0.08f);
                float shadowG = Math.Clamp(ambient.G * 0.14f, 0f, 0.08f);
                float shadowB = Math.Clamp(ambient.B * 0.14f, 0f, 0.08f);

                _heroMeta.TextColor = new Color(metaR, metaG, metaB, 0.95f);
                _heroMeta.TextShadow = new TextShadow(new Color(shadowR, shadowG, shadowB, 0.34f), new Vector2(0f, 1.5f), 5f);
                _heroOverview.TextColor = new Color(frostR, frostG, frostB, 0.82f);
                _heroOverview.TextShadow = new TextShadow(new Color(shadowR, shadowG, shadowB, 0.30f), new Vector2(0f, 1.5f), 6f);
            }
            catch { }
        });
    }

    private void CancelPendingHeroSlide()
    {
        try
        {
            _heroSlideFallbackTimer?.Stop();
            _heroSlideFallbackTimer?.Dispose();
            _heroSlideFallbackTimer = null;
        }
        catch { /* ignore */ }
        try
        {
            _heroCrossfadeAnim?.Stop();
            _heroCrossfadeAnim?.Dispose();
            _heroCrossfadeAnim = null;
        }
        catch { /* ignore */ }
        _heroActiveHost.Position = new Position(0f, 0f);
        _heroActiveHost.Opacity = 1f;
        _heroActiveHost.Show();
        _heroStandbyHost.Hide();
        _heroStandbyHost.Position = new Position(0f, 0f);
    }

    private void ApplyHeroItem(CatalogItem item, bool animate, int slideDirection = 1)
    {
        _activeHeroItem = item;
        float dir = slideDirection >= 0 ? 1f : -1f;

        var bgUrl = GetHeroHorizontalBackdropUrl(item);
        bool backdropChanged = !string.IsNullOrWhiteSpace(bgUrl) && !string.Equals(bgUrl, _lastHeroUrl, StringComparison.OrdinalIgnoreCase);

        if (backdropChanged)
        {
            bool hasCurrentBackdrop = !string.IsNullOrWhiteSpace(_heroActiveImg.ResourceUrl);
            _lastHeroUrl = bgUrl!;

            if (animate && hasCurrentBackdrop)
            {
                int gen = ++_heroSlideGen;
                CancelPendingHeroSlide();

                // Carrega a NOVA foto no buffer standby fora da tela e só dispara o slide "meio a meio"
                // quando a textura nova já estiver decodificada na GPU (ResourceReady), sem trocar foto no final!
                var standbyImg = _heroStandbyImg;
                var standbyHost = _heroStandbyHost;
                float slideW = NuvioThemeTokens.ViewportWidth;

                // Posiciona o standby em (0,0) ATRÁS da foto atual para o DALi nunca adiar o decode por culling;
                // assim que o ResourceReady disparar na GPU, move para ±1920 e desliza "meio a meio"!
                standbyHost.Position = new Position(0f, 0f);
                standbyHost.Opacity = 1.0f;
                standbyHost.Show();
                _heroActiveHost.RaiseToTop();
                try { standbyImg.ResourceUrl = string.Empty; } catch { }

                bool started = false;
                EventHandler<ImageView.ResourceReadyEventArgs>? onReady = null;

                void BeginSlideNow()
                {
                    if (started) return;
                    started = true;
                    try { standbyImg.ResourceReady -= onReady; } catch { }
                    try
                    {
                        _heroSlideFallbackTimer?.Stop();
                        _heroSlideFallbackTimer?.Dispose();
                        _heroSlideFallbackTimer = null;
                    }
                    catch { }
                    if (gen != _heroSlideGen || _inlineTrailerActive) return;

                    var outgoingHost = _heroActiveHost;
                    var incomingHost = _heroStandbyHost;
                    (_heroActiveHost, _heroStandbyHost) = (_heroStandbyHost, _heroActiveHost);
                    (_heroActiveImg, _heroStandbyImg) = (_heroStandbyImg, _heroActiveImg);

                    ApplyHeroTextContent(item);

                    try
                    {
                        outgoingHost.Position = new Position(0f, 0f);
                        outgoingHost.Opacity = 1.0f;
                        outgoingHost.Show();

                        incomingHost.Position = new Position(dir * slideW, 0f);
                        incomingHost.Opacity = 1.0f;
                        incomingHost.Show();
                        incomingHost.RaiseToTop();

                        _heroTextGroup.PositionX = 0f;
                        _heroTextGroup.Opacity = 0f;

                        _heroCrossfadeAnim?.Stop();
                        _heroCrossfadeAnim?.Dispose();
                        _heroCrossfadeAnim = new Animation(920)
                        {
                            DefaultAlphaFunction = new AlphaFunction(new Vector2(0.35f, 0.0f), new Vector2(0.25f, 1.0f))
                        };
                        _heroCrossfadeAnim.AnimateTo(outgoingHost, "PositionX", -dir * slideW);
                        _heroCrossfadeAnim.AnimateTo(incomingHost, "PositionX", 0.0f);
                        _heroCrossfadeAnim.AnimateTo(_heroTextGroup, "Opacity", 1.0f, 200, 560);
                        _heroCrossfadeAnim.Finished += (_, _) =>
                        {
                            if (gen == _heroSlideGen)
                            {
                                outgoingHost.Hide();
                                outgoingHost.PositionX = 0f;
                            }
                        };
                        _heroCrossfadeAnim.Play();
                    }
                    catch
                    {
                        outgoingHost.Hide();
                        outgoingHost.PositionX = 0f;
                        incomingHost.PositionX = 0f;
                        incomingHost.Opacity = 1f;
                        _heroTextGroup.PositionX = 0f;
                        _heroTextGroup.Opacity = 1f;
                    }
                }

                onReady = (_, _) => BeginSlideNow();
                standbyImg.ResourceReady += onReady;
                var slideItemId = item.Id;
                _imageCache.LoadInto(
                    standbyImg,
                    bgUrl,
                    isBackdrop: true,
                    rejectPortrait: true,
                    onPortraitRejected: () => EvictHeroItemById(slideItemId));

                if (standbyImg.LoadingStatus == ImageView.LoadingStatusType.Ready && !string.IsNullOrEmpty(standbyImg.ResourceUrl))
                {
                    BeginSlideNow();
                }
                else
                {
                    var fallback = new global::Tizen.NUI.Timer(1200u);
                    _heroSlideFallbackTimer = fallback;
                    fallback.Tick += (_, _) =>
                    {
                        fallback.Stop();
                        BeginSlideNow();
                        return false;
                    };
                    fallback.Start();
                }
                return;
            }

            _heroSlideGen++;
            CancelPendingHeroSlide();
            _heroTextGroup.PositionX = 0f;
            _heroTextGroup.Opacity = 1f;
            var activeItemId = item.Id;
            _imageCache.LoadInto(
                _heroActiveImg,
                bgUrl,
                isBackdrop: true,
                rejectPortrait: true,
                onPortraitRejected: () => EvictHeroItemById(activeItemId));
            ApplyHeroTextContent(item);
            return;
        }

        ApplyHeroTextContent(item);
        if (animate)
        {
            try
            {
                _heroCrossfadeAnim?.Stop();
                _heroCrossfadeAnim?.Dispose();
                _heroTextGroup.PositionX = 0f;
                _heroTextGroup.Opacity = 0f;
                _heroCrossfadeAnim = new Animation(380)
                {
                    DefaultAlphaFunction = new AlphaFunction(new Vector2(0.22f, 1.0f), new Vector2(0.36f, 1.0f))
                };
                _heroCrossfadeAnim.AnimateTo(_heroTextGroup, "Opacity", 1.0f);
                _heroCrossfadeAnim.Play();
            }
            catch
            {
                _heroTextGroup.PositionX = 0f;
                _heroTextGroup.Opacity = 1f;
            }
        }
    }

    private void UpdateHeroLibraryIcon()
    {
        bool inLib = _activeHeroItem is not null && _libraryContentIds.Contains(_activeHeroItem.Id);
        _heroLibIcon.ResourceUrl = NuvioUiComponents.IconPath(inLib ? "ic_nuvio_check.svg" : "ic_nuvio_plus.svg");
    }

    private void CycleSpotlight(int delta)
    {
        if (_heroSpotlights.Count <= 1) return;
        if (IsInlineTrailerActiveOrLoading) InlineTrailerCancelRequested?.Invoke(false);
        _heroIndex = (_heroIndex + delta + _heroSpotlights.Count) % _heroSpotlights.Count;
        ApplyHeroItem(_heroSpotlights[_heroIndex], animate: true, slideDirection: delta);
        UpdateHeroDotsVisual();

        // Ensure the next 2 upcoming spotlights are always warmed in disk cache
        PreloadHeroSpotlight(_heroSpotlights[(_heroIndex + 1) % _heroSpotlights.Count]);
    }

    private void RebuildHeroDots()
    {
        _dotViews.Clear();
        while (_dotsContainer.ChildCount > 0)
        {
            var c = _dotsContainer.GetChildAt(0);
            _dotsContainer.Remove(c);
            c.Dispose();
        }

        if (_heroSpotlights.Count <= 1)
        {
            _dotsContainer.Hide();
            return;
        }

        for (int i = 0; i < _heroSpotlights.Count; i++)
        {
            var dot = new View
            {
                Size = new Size(7f, 7f),
                BackgroundColor = new Color(1f, 1f, 1f, 0.40f),
                CornerRadius = NuvioThemeTokens.UniformRadius(3.5f)
            };
            _dotsContainer.Add(dot);
            _dotViews.Add(dot);
        }

        UpdateHeroDotsVisual();
        _dotsContainer.Show();
    }

    private void UpdateHeroDotsVisual()
    {
        const float activeW = 22f;
        const float inactiveW = 7f;
        const float h = 7f;
        const float gap = 10f;
        const float padX = 16f;

        float x = padX;
        for (int i = 0; i < _dotViews.Count; i++)
        {
            bool active = i == _heroIndex;
            float w = active ? activeW : inactiveW;
            _dotViews[i].Position = new Position(x, 9.5f);
            _dotViews[i].Size = new Size(w, h);
            _dotViews[i].CornerRadius = NuvioThemeTokens.UniformRadius(3.5f);
            _dotViews[i].BackgroundColor = active ? Color.White : new Color(1f, 1f, 1f, 0.40f);
            x += w + gap;
        }

        float totalW = x - gap + padX;
        _dotsContainer.SizeWidth = totalW;
        _dotsContainer.PositionX = (NuvioThemeTokens.ViewportWidth - totalW) / 2f;
    }

    private void SetActiveRowHeader(int rowIdx, int colIdx = -1)
    {
        if (_activeHeaderRowIdx != rowIdx && _activeHeaderRowIdx >= 0 && _activeHeaderRowIdx < _rowHeaders.Count)
        {
            var prev = _rowHeaders[_activeHeaderRowIdx];
            if (prev.IsActive || prev.IsLifted)
            {
                prev.IsActive = false;
                prev.IsLifted = false;
                NuvioUiComponents.AnimateSectionHeaderState(prev.Label, isRowActive: false, isLifted: false, prev.UnfocusedY, prev.FocusedY, ref prev.Anim);
            }
        }
        _activeHeaderRowIdx = rowIdx;
        if (rowIdx >= 0 && rowIdx < _rowHeaders.Count && rowIdx < _rowBindings.Count)
        {
            var cur = _rowHeaders[rowIdx];
            var b = _rowBindings[rowIdx];
            int effectiveCol = colIdx >= 0 ? colIdx : b.ScrollRow.FocusedIndex;
            bool shouldLift = RowScrollWindowMath.IsFocusedCardUnderHeader(
                effectiveCol,
                b.ScrollRow.TargetScrollOffset,
                b.ScrollRow.PaddingLeft,
                b.ScrollRow.ItemWidth,
                b.ScrollRow.Gap,
                b.FocusScale,
                cur.EstimatedTextWidth);

            if (!cur.IsActive || cur.IsLifted != shouldLift)
            {
                cur.IsActive = true;
                cur.IsLifted = shouldLift;
                NuvioUiComponents.AnimateSectionHeaderState(cur.Label, isRowActive: true, isLifted: shouldLift, cur.UnfocusedY, cur.FocusedY, ref cur.Anim);
            }
        }
    }

    private void OnRowScrolled(int rowIdx, int colIdx)
    {
        if (rowIdx < 0 || rowIdx >= _rowBindings.Count) return;
        if (_activeHeaderRowIdx == rowIdx)
        {
            SetActiveRowHeader(rowIdx, colIdx);
        }
        SyncRowVisibleImages(rowIdx);
    }

    private void RestoreHeroExpanded()
    {
        SetActiveRowHeader(-1);
        if (_heroStage == HeroScrollStage.Expanded && Math.Abs(_rowsList.PositionY - HeroRowsPeekY) <= 10f) return;
        _heroStage = HeroScrollStage.Expanded;
        _heroCollapsed = false;
        HeroCollapsedChanged?.Invoke(false);
        // Mantém _rowsList em 1080px de altura durante toda a descida para os cards continuarem visíveis até o rodapé (zero faixa cinza)
        if (_rowsList.FocusedIndex != 0) _rowsList.ScrollToY(0f, animate: true);
        AnimateHeroScrollStage(HeroRowsPeekY, rowsBackdropY: HeroRowsPeekY, rowsBackdropOpacity: 0.0f, heroShiftY: 0f, hideHeroAfter: false);
    }

    private void OnRowEntered(int rowIdx, int colIdx)
    {
        if (IsInlineTrailerActiveOrLoading) InlineTrailerCancelRequested?.Invoke(true);
        SetActiveRowHeader(rowIdx, colIdx);
        ScheduleHydrateRowsAround(rowIdx);
        if (_rowBindings.Count > 0 && rowIdx >= _rowBindings.Count - 4)
        {
            LoadMoreCatalogsRequested?.Invoke();
        }

        // Row 0 keeps the Nuvio TV split layout: lower portion of Hero visible at top (0..296) + catalog rows below!
        // Scrolling deeper (row >= 1) smoothly collapses the Hero for full-screen catalog browsing.
        var targetStage = rowIdx == 0 ? HeroScrollStage.Split : HeroScrollStage.Collapsed;
        float targetRowsY = targetStage == HeroScrollStage.Split ? SplitRowsContentY : ScrolledRowsY;
        if (_heroStage == targetStage && Math.Abs(_rowsList.PositionY - targetRowsY) <= 10f) return;

        _heroStage = targetStage;
        bool nowCollapsed = true;
        if (_heroCollapsed != nowCollapsed)
        {
            _heroCollapsed = nowCollapsed;
            HeroCollapsedChanged?.Invoke(true);
        }

        if (targetStage == HeroScrollStage.Split)
        {
            AnimateHeroScrollStage(SplitRowsContentY, rowsBackdropY: SplitRowsY, rowsBackdropOpacity: 1.0f, heroShiftY: SplitHeroShiftY, hideHeroAfter: false);
            if (_rowsList.FocusedIndex != rowIdx) _rowsList.ScrollToIndex(rowIdx, animate: true);
        }
        else
        {
            AnimateHeroScrollStage(ScrolledRowsY, rowsBackdropY: 0f, rowsBackdropOpacity: 1.0f, heroShiftY: -NuvioThemeTokens.ViewportHeight, hideHeroAfter: true);
            if (_rowsList.FocusedIndex != rowIdx) _rowsList.ScrollToIndex(rowIdx, animate: true);
        }
    }

    private void SetHeroLayersVisibility(bool visible)
    {
        if (visible)
        {
            _heroBackdropLayer.Show();
            _heroContentLayer.Show();
            _heroLeftScrim.Show();
            _heroBottomScrim.Show();
        }
        else
        {
            _heroBackdropLayer.Hide();
            _heroContentLayer.Hide();
            _heroLeftScrim.Hide();
            _heroBottomScrim.Hide();
        }
    }

    private void AnimateHeroScrollStage(float rowsY, float rowsBackdropY, float rowsBackdropOpacity, float heroShiftY, bool hideHeroAfter)
    {
        try
        {
            if (!hideHeroAfter)
            {
                SetHeroLayersVisibility(true);
            }
            if (_heroTransitionAnim is null)
            {
                _heroTransitionAnim = new Animation(440)
                {
                    DefaultAlphaFunction = new AlphaFunction(new Vector2(0.22f, 1.0f), new Vector2(0.36f, 1.0f))
                };
                _heroTransitionAnim.Finished += (_, _) =>
                {
                    // Zero hidden 1920x1080 Hero GPU overdraw while browsing catalog rows below!
                    if (_heroStage == HeroScrollStage.Collapsed)
                    {
                        SetHeroLayersVisibility(false);
                    }
                };
            }
            else
            {
                _heroTransitionAnim.Stop();
                _heroTransitionAnim.Clear();
            }

            // Pure GPU PositionY transforms (preserva _heroBackdropLayer.Opacity enquanto o crossfade do trailer estiver em curso!)
            if (!_heroTrailerRestoringCover && !_inlineTrailerActive)
            {
                _heroBackdropLayer.Opacity = 1f;
            }
            _heroContentLayer.Opacity = 1f;
            _heroLeftScrim.Opacity = 1f;
            _heroBottomScrim.Opacity = 1f;

            _heroTransitionAnim.AnimateTo(_rowsList, "PositionY", rowsY);
            _heroTransitionAnim.AnimateTo(_rowsBackdrop, "PositionY", rowsBackdropY);
            _heroTransitionAnim.AnimateTo(_rowsBackdrop, "Opacity", rowsBackdropOpacity);
            _heroTransitionAnim.AnimateTo(_heroContentLayer, "PositionY", heroShiftY);
            _heroTransitionAnim.AnimateTo(_heroBackdropLayer, "PositionY", heroShiftY);
            _heroTransitionAnim.AnimateTo(_heroLeftScrim, "PositionY", heroShiftY);
            _heroTransitionAnim.AnimateTo(_heroBottomScrim, "PositionY", HeroBottomScrimY + heroShiftY);
            _heroTransitionAnim.Play();
        }
        catch
        {
            _rowsList.PositionY = rowsY;
            _rowsBackdrop.PositionY = rowsBackdropY;
            _rowsBackdrop.Opacity = rowsBackdropOpacity;
            _heroContentLayer.PositionY = heroShiftY;
            _heroBackdropLayer.PositionY = heroShiftY;
            _heroLeftScrim.PositionY = heroShiftY;
            _heroBottomScrim.PositionY = HeroBottomScrimY + heroShiftY;
            SetHeroLayersVisibility(!hideHeroAfter);
        }
    }

    /// <summary>
    /// Pré-carrega o backdrop 1080p/720p e a logo do card focado após 130ms de debounce
    /// para que a entrada na tela de detalhes aconteça instantaneamente sem tela preta.
    /// </summary>
    private void ScheduleDetailBackdropPrefetch(string? backdropUrl, string? logoUrl)
    {
        if (string.IsNullOrWhiteSpace(backdropUrl) && string.IsNullOrWhiteSpace(logoUrl)) return;
        _pendingPrefetchBgUrl = backdropUrl;
        _pendingPrefetchLogoUrl = logoUrl;

        if (_backdropPrefetchTimer is null)
        {
            _backdropPrefetchTimer = new global::Tizen.NUI.Timer(130u);
            _backdropPrefetchTimer.Tick += (_, _) =>
            {
                _backdropPrefetchTimer.Stop();
                if (!string.IsNullOrWhiteSpace(_pendingPrefetchBgUrl))
                {
                    _imageCache.Preload(_pendingPrefetchBgUrl, isBackdrop: true, maxWidthHint: 1280);
                }
                if (!string.IsNullOrWhiteSpace(_pendingPrefetchLogoUrl))
                {
                    _imageCache.Preload(_pendingPrefetchLogoUrl, isBackdrop: true, maxWidthHint: 500);
                }
                return false;
            };
        }
        _backdropPrefetchTimer.Stop();
        _backdropPrefetchTimer.Start();
    }

    private void ScheduleHydrateRowsAround(int centerRow)
    {
        if (centerRow == _lastHydratedRow) return;
        _pendingHydrateRow = centerRow;

        // Wait 470ms (AFTER the 440ms vertical scroll animation completes!) so GPU texture uploads NEVER stutter mid-scroll!
        if (_hydrateDebounceTimer is null)
        {
            _hydrateDebounceTimer = new global::Tizen.NUI.Timer(470u);
            _hydrateDebounceTimer.Tick += (_, _) =>
            {
                _hydrateDebounceTimer.Stop();
                if (_pendingHydrateRow >= 0 && _pendingHydrateRow != _lastHydratedRow)
                {
                    HydrateRowsAround(_pendingHydrateRow);
                }
                return false;
            };
        }
        _hydrateDebounceTimer.Stop();
        _hydrateDebounceTimer.Start();
    }

    /// <summary>
    /// Hidrata todos os cards visíveis na tela (incluindo o 6º card e o card parcial da borda) com fade-in suave
    /// a partir do placeholder cinza, e libera as texturas GPU dos cards que saíram completamente da tela para poupar RAM.
    /// </summary>
    private void SyncRowVisibleImages(int rowIdx)
    {
        if (rowIdx < 0 || rowIdx >= _rowBindings.Count) return;
        var b = _rowBindings[rowIdx];
        int totalCards = b.ImageTargets.Count / 2;
        if (totalCards <= 0) return;

        var (firstVisible, lastVisible) = b.ScrollRow.GetVisibleCardRange(minVisiblePx: 1f);

        int desiredStart = firstVisible >= 0 ? Math.Clamp(firstVisible, 0, totalCards - 1) : 0;
        int desiredEnd = lastVisible >= 0
            ? Math.Clamp(lastVisible, desiredStart, totalCards - 1)
            : desiredStart;

        int prevStart = b.HydratedStartCard;
        int prevEnd = b.HydratedEndCard;
        if (prevStart == desiredStart && prevEnd == desiredEnd) return;

        // 1. Libera texturas GPU dos cards que saíram da janela visível (volta a ficar cinza / 0 RAM)
        if (prevStart >= 0 && prevEnd >= prevStart)
        {
            for (int c = prevStart; c <= prevEnd; c++)
            {
                if (c >= desiredStart && c <= desiredEnd) continue;
                ReleaseCardImages(b, c);
            }
        }

        // 2. Carrega com fade-in suave os novos cards que entraram na janela (e re-tenta qualquer card visível que ficou sem textura!)
        for (int c = desiredStart; c <= desiredEnd; c++)
        {
            bool alreadyHydrated = prevStart >= 0 && c >= prevStart && c <= prevEnd;
            if (alreadyHydrated && !IsCardMissingVisibleTexture(b, c)) continue;
            HydrateCardImages(b, c);
        }

        _rowBindings[rowIdx] = b with { HydratedStartCard = desiredStart, HydratedEndCard = desiredEnd };
    }

    private static bool IsCardMissingVisibleTexture(RowBinding b, int cardIdx)
    {
        int baseIdx = cardIdx * 2;
        if (baseIdx < 0 || baseIdx >= b.ImageTargets.Count) return false;
        var (posterImg, posterUrl, _, _, _) = b.ImageTargets[baseIdx];
        if (!string.IsNullOrWhiteSpace(posterUrl) &&
            (string.IsNullOrEmpty(posterImg.ResourceUrl) || posterImg.Opacity < 0.05f))
        {
            return true;
        }
        return false;
    }

    private void HydrateCardImages(RowBinding b, int cardIdx)
    {
        int baseIdx = cardIdx * 2;
        for (int offset = 0; offset < 2; offset++)
        {
            int t = baseIdx + offset;
            if (t < 0 || t >= b.ImageTargets.Count) break;
            var (img, url, isBg, w, h) = b.ImageTargets[t];
            if (!string.IsNullOrWhiteSpace(url))
            {
                _imageCache.LoadInto(img, url, isBackdrop: isBg, desiredWidth: w, desiredHeight: h, fadeInOnLoad: true);
                if (offset == 0)
                {
                    if (_editorialCardRefByPosterImg.TryGetValue(img, out var editorialRef))
                    {
                        ApplyEditorialAccentTheme(editorialRef, url, isBg);
                    }
                    else if (_thematicCardByPosterImg.TryGetValue(img, out var thematicState))
                    {
                        ApplyThematicCardTheme(thematicState, url, isBg);
                    }
                }
            }
        }
    }

    private void ReleaseCardImages(RowBinding b, int cardIdx)
    {
        int baseIdx = cardIdx * 2;
        for (int offset = 0; offset < 2; offset++)
        {
            int t = baseIdx + offset;
            if (t < 0 || t >= b.ImageTargets.Count) break;
            var targetImg = b.ImageTargets[t].Img;
            _imageCache.ReleaseFrom(targetImg, resetOpacityToZero: true);
            if (offset == 0 && _thematicCardByPosterImg.TryGetValue(targetImg, out var thematic) && thematic.FrostBlurImage is not null)
            {
                _imageCache.ReleaseFrom(thematic.FrostBlurImage, resetOpacityToZero: true);
            }
        }
    }

    private void HydrateRowsAround(int centerRow)
    {
        _lastHydratedRow = centerRow;
        // Pipeline leve para 60 FPS na TV:
        // 1) Hidrata imediatamente a fileira ativa; fileiras vizinhas [-1, +1, +2] são postadas 1 por frame no UiThreadDispatcher
        //    para evitar picos de upload de textura GPU durante rolagem rápida.
        // 2) Libera texturas de fileiras distantes (delta < -2 ou delta > 3) para manter a VRAM enxuta.
        if (centerRow >= 0 && centerRow < _rowBindings.Count)
        {
            SyncRowVisibleImages(centerRow);
        }

        for (int i = 0; i < _rowBindings.Count; i++)
        {
            int delta = i - centerRow;
            var b = _rowBindings[i];

            if (delta != 0 && delta >= -1 && delta <= 2)
            {
                int capturedIdx = i;
                UiThreadDispatcher.Post(() => SyncRowVisibleImages(capturedIdx));
            }
            else if ((delta < -2 || delta > 3) && b.HydratedStartCard >= 0)
            {
                foreach (var (img, _, _, _, _) in b.ImageTargets)
                {
                    _imageCache.ReleaseFrom(img, resetOpacityToZero: true);
                }
                _rowBindings[i] = b with { HydratedStartCard = -1, HydratedEndCard = -1 };
            }

            // Pré-enriquece até 3 fileiras à frente para que as capas limpas do TMDB já estejam prontas ao rolar
            if (delta >= 0 && delta <= 3 && b.CatalogData is not null && _enrichedRowKeys.Add(b.Key))
            {
                RowEnrichmentRequested?.Invoke(b.CatalogData);
            }
        }
    }

    private string BuildCatalogRowsSignature(IReadOnlyList<CatalogRowData> rows) =>
        $"{_activeFilter}#{string.Join("|", rows.Select(r => $"{r.Key}:{r.Items.Count}:{(r.IsLandscapeRow ? 1 : 0)}"))}";

    private string BuildDataSignature(
        IReadOnlyList<CatalogRowData> rows,
        IReadOnlyList<WatchProgressEntry> cw,
        IReadOnlySet<string> watched)
    {
        var rowSig = string.Join("|", rows.Select(r => $"{r.Key}:{r.Items.Count}:{(r.IsLandscapeRow ? 1 : 0)}"));
        var dedupCw = WatchProgressEntry.DeduplicateForContinueWatching(cw, w => MatchesFilter(w.ContentType), maxCount: 20, watchedItems: _watchedItems);
        var cwSig = string.Join("|", dedupCw.Select(c =>
            $"{c.ProgressKey}:{(c.IsNextUp ? 1 : 0)}:{c.PositionMs / 60000}:{c.Name}:{(string.IsNullOrWhiteSpace(c.Backdrop) ? 0 : 1)}:{(string.IsNullOrWhiteSpace(c.Poster) ? 0 : 1)}:{(string.IsNullOrWhiteSpace(c.Logo) ? 0 : 1)}"));
        return $"{_activeFilter}#{rowSig}#{cwSig}#{watched.Count}";
    }

    private bool MatchesFilter(string type) => _activeFilter switch
    {
        "movie" => type.Equals("movie", StringComparison.OrdinalIgnoreCase),
        "series" => type.Equals("series", StringComparison.OrdinalIgnoreCase) ||
                    type.Equals("tv", StringComparison.OrdinalIgnoreCase) ||
                    type.Equals("anime", StringComparison.OrdinalIgnoreCase),
        _ => true
    };

    /// <summary>Seleciona 8 destaques misturando Em Alta/Top, Recomendações, Editoriais/Lançamentos e Descoberta com semente por sessão.</summary>
    private void BuildMixedHeroSpotlights(IReadOnlyList<CatalogRowData> filteredCatalogs)
    {
        _heroSpotlights.Clear();
        if (filteredCatalogs.Count == 0) return;

        const int maxSlides = 8;
        var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool balanceTypes = _activeFilter.Equals("all", StringComparison.OrdinalIgnoreCase);

        int StableShuffleScore(string id, int salt)
        {
            unchecked
            {
                int hash = _heroSessionSeed ^ (salt * 397);
                foreach (char ch in id)
                {
                    hash = (hash * 31) ^ ch;
                }
                return hash & 0x7FFFFFFF;
            }
        }

        bool IsRecRow(CatalogRowData r) => r.Key.StartsWith("nuvio:rec:", StringComparison.OrdinalIgnoreCase);
        bool IsTrendingRow(CatalogRowData r, int idx) =>
            !IsRecRow(r) && (idx == 0 ||
                r.Title.Contains("alta", StringComparison.OrdinalIgnoreCase) ||
                r.Title.Contains("trending", StringComparison.OrdinalIgnoreCase) ||
                r.Title.Contains("top", StringComparison.OrdinalIgnoreCase) ||
                r.Title.Contains("popular", StringComparison.OrdinalIgnoreCase));
        bool IsEditorialOrNewRow(CatalogRowData r) =>
            !IsRecRow(r) && (r.IsLandscapeRow ||
                r.Title.Contains("novo", StringComparison.OrdinalIgnoreCase) ||
                r.Title.Contains("lançamento", StringComparison.OrdinalIgnoreCase) ||
                r.Title.Contains("lancamento", StringComparison.OrdinalIgnoreCase) ||
                r.Title.Contains("estreia", StringComparison.OrdinalIgnoreCase) ||
                r.Title.Contains("recente", StringComparison.OrdinalIgnoreCase));

        List<CatalogItem> ExtractPool(IEnumerable<CatalogRowData> rows, int salt, bool skipWatched)
        {
            var candidates = new List<CatalogItem>();
            foreach (var r in rows)
            {
                foreach (var it in r.Items.Take(10))
                {
                    if (string.IsNullOrWhiteSpace(it.Id)) continue;
                    if (!it.IsReleased) continue;
                    if (!HasRealHorizontalBackdrop(it)) continue;
                    if (skipWatched && _watchedContentIds.Contains(it.Id)) continue;
                    candidates.Add(it);
                }
            }
            return candidates
                .OrderByDescending(it => !string.IsNullOrWhiteSpace(it.Background))
                .ThenBy(it => StableShuffleScore(it.Id, salt))
                .ToList();
        }

        void TakeFromPool(List<CatalogItem> pool, int quota, bool alternateType)
        {
            int taken = 0;
            string? lastType = _heroSpotlights.Count > 0 ? _heroSpotlights[^1].Type : null;
            for (int pass = 0; pass < 2 && taken < quota && _heroSpotlights.Count < maxSlides; pass++)
            {
                foreach (var it in pool)
                {
                    if (taken >= quota || _heroSpotlights.Count >= maxSlides) break;
                    if (usedIds.Contains(it.Id)) continue;
                    if (pass == 0 && alternateType && balanceTypes && lastType is not null &&
                        it.Type.Equals(lastType, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (usedIds.Add(it.Id))
                    {
                        _heroSpotlights.Add(it);
                        lastType = it.Type;
                        taken++;
                    }
                }
            }
        }

        var trendingRows = new List<CatalogRowData>();
        var recRows = new List<CatalogRowData>();
        var editorialRows = new List<CatalogRowData>();
        var discoveryRows = new List<CatalogRowData>();

        for (int i = 0; i < filteredCatalogs.Count; i++)
        {
            var r = filteredCatalogs[i];
            if (IsRecRow(r)) recRows.Add(r);
            else if (IsTrendingRow(r, i)) trendingRows.Add(r);
            else if (IsEditorialOrNewRow(r)) editorialRows.Add(r);
            else discoveryRows.Add(r);
        }

        // Rodízio ponderado: 2 Em Alta/Top + 2 Recomendações + 2 Editoriais/Lançamentos + 2 Descoberta (não assistidos)
        TakeFromPool(ExtractPool(trendingRows, salt: 11, skipWatched: true), quota: 2, alternateType: true);
        TakeFromPool(ExtractPool(recRows, salt: 23, skipWatched: true), quota: 2, alternateType: true);
        TakeFromPool(ExtractPool(editorialRows, salt: 37, skipWatched: true), quota: 2, alternateType: true);
        TakeFromPool(ExtractPool(discoveryRows, salt: 53, skipWatched: true), quota: 2, alternateType: true);

        // Completa slots restantes (se algum balde estiver vazio) ainda evitando assistidos
        if (_heroSpotlights.Count < maxSlides)
        {
            TakeFromPool(ExtractPool(filteredCatalogs, salt: 71, skipWatched: true), maxSlides - _heroSpotlights.Count, alternateType: true);
        }
        // Fallback final: se quase tudo já foi assistido, relaxa o filtro para não deixar o Hero vazio
        if (_heroSpotlights.Count < maxSlides)
        {
            TakeFromPool(ExtractPool(filteredCatalogs, salt: 97, skipWatched: false), maxSlides - _heroSpotlights.Count, alternateType: true);
        }

        // Garante que o primeiro slide exibido tenha backdrop 16:9 quando disponível
        int bestFirstIdx = _heroSpotlights.FindIndex(it => !string.IsNullOrWhiteSpace(it.Background));
        if (bestFirstIdx > 0)
        {
            var first = _heroSpotlights[bestFirstIdx];
            _heroSpotlights.RemoveAt(bestFirstIdx);
            _heroSpotlights.Insert(0, first);
        }
    }

    private void RefillHeroSpotlightsFromLoadedCatalogs(IReadOnlyDictionary<string, CatalogItem>? enrichedById = null)
    {
        const int maxSlides = 8;
        if (_heroSpotlights.Count >= maxSlides) return;

        var usedIds = new HashSet<string>(_heroSpotlights.Select(x => x.Id), StringComparer.OrdinalIgnoreCase);
        var filteredCatalogs = _allCatalogRows
            .Where(r => r.Items.Count > 0 && MatchesFilter(r.Type))
            .ToList();

        for (int pass = 0; pass < 2 && _heroSpotlights.Count < maxSlides; pass++)
        {
            bool skipWatched = pass == 0;
            foreach (var row in filteredCatalogs)
            {
                foreach (var raw in row.Items.Take(12))
                {
                    if (_heroSpotlights.Count >= maxSlides) return;
                    var it = enrichedById is not null && !string.IsNullOrWhiteSpace(raw.Id) && enrichedById.TryGetValue(raw.Id, out var updated) ? updated : raw;
                    if (string.IsNullOrWhiteSpace(it.Id) || !it.IsReleased) continue;
                    if (!HasRealHorizontalBackdrop(it)) continue;
                    if (skipWatched && _watchedContentIds.Contains(it.Id)) continue;
                    if (usedIds.Add(it.Id))
                    {
                        _heroSpotlights.Add(it);
                    }
                }
            }
        }
    }

    private static string? GetHeroHorizontalBackdropUrl(CatalogItem item)
    {
        return AmbientSlideBuilder.IsRealHorizontalBackdrop(item.Background, item.Poster) ? item.Background : null;
    }

    private static bool HasRealHorizontalBackdrop(CatalogItem item) =>
        GetHeroHorizontalBackdropUrl(item) is not null;

    private void EvictHeroItemById(string itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return;
        int idx = _heroSpotlights.FindIndex(x => string.Equals(x.Id, itemId, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) return;
        bool wasActive = idx == _heroIndex;
        _heroSpotlights.RemoveAt(idx);
        if (idx < _heroIndex) _heroIndex = Math.Max(0, _heroIndex - 1);
        RefillHeroSpotlightsFromLoadedCatalogs();
        RebuildHeroDots();
        if (_heroSpotlights.Count > 0)
        {
            _heroIndex = Math.Clamp(_heroIndex, 0, _heroSpotlights.Count - 1);
            if (wasActive || _activeHeroItem is null || string.Equals(_activeHeroItem.Id, itemId, StringComparison.OrdinalIgnoreCase))
            {
                _lastHeroUrl = string.Empty;
                ApplyHeroItem(_heroSpotlights[_heroIndex], animate: false);
            }
        }
    }

    private bool OnLeftEdgeOpenSidebar(object source, KeyEventArgs e)
    {
        if (e.Key.State == Key.StateType.Down && e.Key.KeyPressedName == "Left")
        {
            if (IsInlineTrailerActiveOrLoading) InlineTrailerCancelRequested?.Invoke(false);
            OpenSidebarRequested?.Invoke();
            return true;
        }
        return false;
    }

    /// <summary>
    /// Numeração Top 10 estilo Nuvio TV em degradê vertical branco-prata 100% nativo NUI
    /// (6 faixas horizontais com ClipToBoundingBox sobre TextLabel Bold + sombra — zero dependência de SVG gradient).
    /// </summary>
    private static View CreateGradientRankBadge(int rank, bool isLandscape)
    {
        float fontSize = isLandscape ? 76f : 64f;
        float boxW = rank >= 10 ? (isLandscape ? 180f : 150f) : (isLandscape ? 110f : 94f);
        float boxH = isLandscape ? 92f : 78f;
        string text = rank.ToString();

        var root = new View
        {
            Position = new Position(isLandscape ? 22f : 16f, isLandscape ? 14f : 10f),
            Size = new Size(boxW, boxH),
            BackgroundColor = Color.Transparent
        };

        var shadowLbl = new TextLabel
        {
            Position = new Position(0f, 3f),
            Size = new Size(boxW, boxH),
            Text = text,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = fontSize,
            TextColor = NuvioThemeTokens.FromHex("#000000", 0.45f),
            HorizontalAlignment = HorizontalAlignment.Begin,
            VerticalAlignment = VerticalAlignment.Center,
            MultiLine = false,
            Ellipsis = false
        };
        NuvioUiComponents.ApplyFontWeight(shadowLbl, "bold");
        root.Add(shadowLbl);

        Color[] bandColors =
        {
            NuvioThemeTokens.FromHex("#FFFFFF", 1.0f),
            NuvioThemeTokens.FromHex("#F5F7FA", 1.0f),
            NuvioThemeTokens.FromHex("#E6EAEF", 1.0f),
            NuvioThemeTokens.FromHex("#CFD6E0", 1.0f),
            NuvioThemeTokens.FromHex("#B5BFC9", 1.0f),
            NuvioThemeTokens.FromHex("#99A3B0", 1.0f)
        };

        int bands = bandColors.Length;
        float bandH = boxH / bands;
        for (int b = 0; b < bands; b++)
        {
            float sliceY = b * bandH;
            float sliceH = (b == bands - 1) ? (boxH - sliceY) : (bandH + 0.5f);
            var slice = new View
            {
                Position = new Position(0f, sliceY),
                Size = new Size(boxW, sliceH),
                BackgroundColor = Color.Transparent,
                ClippingMode = ClippingModeType.ClipToBoundingBox
            };
            var lbl = new TextLabel
            {
                Position = new Position(0f, -sliceY),
                Size = new Size(boxW, boxH),
                Text = text,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = fontSize,
                TextColor = bandColors[b],
                HorizontalAlignment = HorizontalAlignment.Begin,
                VerticalAlignment = VerticalAlignment.Center,
                MultiLine = false,
                Ellipsis = false
            };
            NuvioUiComponents.ApplyFontWeight(lbl, "bold");
            slice.Add(lbl);
            root.Add(slice);
        }

        return root;
    }
}

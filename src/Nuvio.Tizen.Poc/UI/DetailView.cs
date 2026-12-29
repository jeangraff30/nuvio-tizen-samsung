using Nuvio.Tizen.Core.Localization;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Poc.Theme;
using Nuvio.Tizen.Poc.UI.Player;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Nuvio TV (tvOS 18 Liquid Glass) Full-Bleed Detail Screen (1920x1080) matching Photos 5–9:
/// 1. Full-screen Cinema Hero (backdrop, Clearlogo, metadata + certification chip, synopsis, technical badges,
///    white Play pill + circular Library/Watched/Collection buttons, bottom-right "Estrelando ...")
/// 2. Episodes section with centered Clearlogo, Season pill tabs, and 16:9 thumbnails + frosted glass info box
/// 3. Trailers section (TMDB YouTube thumbnails & titles)
/// 4. Relacionados section (Nuvio TV portrait cards)
/// 5. Elenco e equipe section (216x216 circular actor portraits with real TMDB photos + character names)
/// 6. Como assistir section (Nuvio TV frosted card launching the Stream Source Popup)
/// </summary>
public sealed class DetailView : View
{
    private const float Stage1PeekY = 1026f;
    private const float SeriesHeaderHeight = 276f;
    private const float MovieHeaderHeightWithTrailers = 232f;
    private const float MovieHeaderHeightCompact = 186f;

    private readonly PosterImageCache _imageCache;
    private readonly ImageView _ambientBackdrop;
    private readonly View _backdropScrim;
    private readonly View _stage2BlurContainer;
    private readonly ImageView _stage2BlurBackdrop;
    private readonly View _stage2BlurPass;
    private readonly View _stage2Header;
    private readonly NuvioVerticalList _sectionsList;
    private readonly View _heroLayer;
    private readonly TextLabel _loadingLabel;

    private MetaDetail? _currentMeta;
    private IReadOnlyList<CatalogItem> _recommendations = Array.Empty<CatalogItem>();
    private string _loadedBackdropUrl = string.Empty;
    private bool _loadedBackdropIsRealBackground;
    private int _selectedSeason = 1;
    private bool _inLibrary;
    private bool _isMovieWatched;
    private bool _isScrolledDown;
    private bool _isStage2Deep;
    private float _activeStage2HeaderH = SeriesHeaderHeight;
    private int _episodesBuildGen;
    private int _entryCrossfadeGen;
    private global::Tizen.NUI.Timer? _entryRevealWaitTimer;
    private Action? _pendingEntryRevealAction;
    private long _entryStartedTicks;
    private bool _pendingHeroReveal;
    private bool _backdropFadeInPending;
    private Action? _hydrateEpisodesAction;
    private Animation? _modeTransitionAnim;
    private Animation? _entryFadeAnim;
    private Animation? _overlayRevealAnim;
    private IReadOnlyDictionary<string, WatchProgressEntry> _progressMap = new Dictionary<string, WatchProgressEntry>();
    private IReadOnlySet<string> _watchedEpisodeKeys = new HashSet<string>();
    private IReadOnlyDictionary<string, long> _watchedEpisodeTimestamps = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
    private MdbListRatings? _mdbListRatings;
    private AppUserSettings _mdbListSettings = new();
    private View? _mdbListRatingsStrip;
    private View? _heroLeftScrim;
    private View? _heroBottomScrim;

    private NuvioFocusableCard? _primaryHeroPlayBtn;
    private TextLabel? _primaryHeroPlayLabel;
    private ImageView? _heroLibIcon;
    private ImageView? _heroWatchedIcon;
    private View? _lastFocusedSeasonBtn;
    private (int Season, int Episode)? _lastFocusedEpisode;
    private bool _lastFocusWasSeasonPill;
    private int _lastFocusedHeroBtnIndex;
    private NuvioScrollRow? _activeEpisodesScrollRow;
    private Action<int, bool>? _syncSeasonHighlightAction;
    private readonly Dictionary<(int Season, int Episode), View> _activeEpisodeCardsByKey = new();
    private readonly Dictionary<(int Season, int Episode), int> _activeEpisodeIndexByKey = new();
    private readonly Dictionary<(int Season, int Episode), (TextLabel Label, string? Released, bool HasCert)> _episodeFooterTargets = new();
    private readonly Dictionary<(int Season, int Episode), Action> _episodeStatusRefreshers = new();

    private sealed class SectionHeaderState
    {
        public TextLabel Label { get; }
        public float UnfocusedY { get; }
        public float FocusedY { get; }
        public Animation? Anim;

        public SectionHeaderState(TextLabel label, float unfocusedY, float focusedY)
        {
            Label = label;
            UnfocusedY = unfocusedY;
            FocusedY = focusedY;
        }
    }

    private readonly List<SectionHeaderState> _sectionHeaders = new();
    private int _activeSectionHeaderIdx = -1;

    public event Action<MetaDetail>? PlayMovieRequested;
    public event Action<MetaDetail, EpisodeItem>? PlayEpisodeRequested;
    public event Action<MetaDetail, EpisodeItem>? EpisodeFocused;
    public event Action<MetaDetail, int>? SeasonLongPressed;
    public event Action<MetaDetail, EpisodeItem>? EpisodeLongPressed;
    public event Action<MetaDetail, EpisodeItem?>? PlayLongPressed;
    public event Action<MetaDetail, TrailerVideoItem>? TrailerPlayRequested;
    public event Action<MetaDetail>? ToggleLibraryRequested;
    public event Action<MetaDetail, EpisodeItem?>? ToggleWatchedRequested;
    public event Action<int, string>? CollectionRequested;
    public event Action<CatalogItem>? RecommendationActivated;
    public event Action<CastMemberItem>? CastMemberActivated;

    public DetailView(PosterImageCache imageCache)
    {
        _imageCache = imageCache;
        Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight);
        Position = new Position(0, 0);
        BackgroundColor = NuvioThemeTokens.SlateBackground;
        ClippingMode = ClippingModeType.ClipToBoundingBox;

        // Crisp full-resolution Stage 1 Hero backdrop (zero vertical poster swap mid-entry!)
        _ambientBackdrop = new ImageView
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            FittingMode = FittingModeType.ScaleToFill
        };
        _ambientBackdrop.ResourceReady += (_, _) =>
        {
            _backdropFadeInPending = false;
            _pendingEntryRevealAction?.Invoke();
        };
        Add(_ambientBackdrop);

        // Stage 2 Atmospheric Color-Cloud Blur Backdrop (hidden in Stage 1 = 0 FBO cost!):
        // 1) Low-res 96x54 downsampled backdrop multiplied by 0.54 exposure (deep saturated colors, zero milky wash!)
        // 2) Heavy GPU blur pass (radius 96) melting all shapes into an organic atmospheric color cloud
        // 3) Progressive vertical dark scrim (top lets colors breathe; bottom deepens to rich dark charcoal for readable text)
        _stage2BlurContainer = new View
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            BackgroundColor = NuvioThemeTokens.SlateBackground,
            Opacity = 0f
        };

        _stage2BlurBackdrop = new ImageView
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            FittingMode = FittingModeType.ScaleToFill,
            // Reduce exposure ~46% via direct RGB multiplication (darkens without graying/washing out color saturation!)
            Color = new Color(0.54f, 0.54f, 0.54f, 1.0f)
        };
        _stage2BlurContainer.Add(_stage2BlurBackdrop);

        _stage2BlurPass = new View
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            BackgroundColor = Color.Transparent
        };
        bool hasGpuBlur = UiAnimationHelper.TryApplyBackgroundBlur(_stage2BlurPass, 96f);
        if (!hasGpuBlur)
        {
            UiAnimationHelper.TryApplyGaussianBlur(_stage2BlurBackdrop, 88f);
        }
        _stage2BlurContainer.Add(_stage2BlurPass);

        _stage2BlurContainer.Add(PlayerVisualHelper.CreateVerticalGradient(
            0f, 0f, NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight,
            (0.00f, new Color(0f, 0f, 0f, 0.14f)),
            (0.36f, new Color(0f, 0f, 0f, 0.34f)),
            (0.66f, new Color(0f, 0f, 0f, 0.72f)),
            (1.00f, new Color(0f, 0f, 0f, 0.94f))));

        _stage2BlurContainer.Hide();
        Add(_stage2BlurContainer);

        _backdropScrim = PlayerVisualHelper.CreateVerticalGradient(
            0f, 0f, NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight,
            (0.0f, NuvioThemeTokens.FromHex("#121212", 0.08f)),
            (0.60f, NuvioThemeTokens.FromHex("#121212", 0.16f)),
            (1.0f, NuvioThemeTokens.FromHex("#000000", 0.44f)));
        Add(_backdropScrim);

        // Full-Screen Nuvio TV Cinema Hero placed BEHIND _sectionsList so peeking episode/trailer cards
        // at Y=1004..1080 are 100% bright and unshadowed, and no dark scrim ever passes over Stage 2!
        _heroLayer = new View
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            BackgroundColor = Color.Transparent,
            ClippingMode = ClippingModeType.ClipToBoundingBox
        };
        Add(_heroLayer);

        // Lower scrollable content (starts directly with REAL Episodes / Trailers so Stage 1 peeks them cleanly on top!)
        _sectionsList = new NuvioVerticalList(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight, gap: 28f)
        {
            Position = new Position(0, Stage1PeekY),
            FirstRowTopPadding = 0f,
            DefaultTopPadding = 24f
        };
        Add(_sectionsList);

        // Stage 2 top header (centered Logo + Season pills for Series, or Logo + Trailers title for Movies)
        // Enters with Rise (+96 -> 0) + Fade In in sync with rising Episodes, and hides cleanly in Stage 1.
        _stage2Header = new View
        {
            Position = new Position(0, 96f),
            Size = new Size(NuvioThemeTokens.ViewportWidth, SeriesHeaderHeight),
            BackgroundColor = Color.Transparent,
            ClippingMode = ClippingModeType.ClipToBoundingBox,
            Opacity = 0f
        };
        Add(_stage2Header);

        _loadingLabel = new TextLabel
        {
            Position = new Position(160, 480),
            Size = new Size(1600, 68),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 30f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _loadingLabel.Hide();
        Add(_loadingLabel);

        Hide();
    }

    public View? GetPrimaryFocusView() => _primaryHeroPlayBtn;

    public View? GetResumeFocusView()
    {
        if (_isScrolledDown)
        {
            if (_lastFocusWasSeasonPill && _lastFocusedSeasonBtn is not null && _lastFocusedSeasonBtn.GetParent() is not null)
            {
                return _lastFocusedSeasonBtn;
            }
            if (_lastFocusedEpisode.HasValue &&
                _activeEpisodeCardsByKey.TryGetValue(_lastFocusedEpisode.Value, out var epCard) &&
                epCard.GetParent() is not null)
            {
                return epCard;
            }
            foreach (var kv in _activeEpisodeCardsByKey)
            {
                if (kv.Value.GetParent() is not null) return kv.Value;
            }
        }
        return _primaryHeroPlayBtn;
    }

    public void ShowLoading(CatalogItem preview, Action? onBackgroundCovered = null)
    {
        _episodesBuildGen++;
        _currentMeta = null;
        _recommendations = Array.Empty<CatalogItem>();
        _sectionsList.ClearEntries();
        ClearStage2Header();
        ClearHeroLayer();
        _primaryHeroPlayBtn = null;
        _primaryHeroPlayLabel = null;
        _heroLibIcon = null;
        _heroWatchedIcon = null;
        _isScrolledDown = false;
        _isStage2Deep = false;
        _modeTransitionAnim?.Stop();
        try { _overlayRevealAnim?.Stop(); _overlayRevealAnim?.Dispose(); _overlayRevealAnim = null; } catch { }
        _stage2BlurContainer.PositionY = 0f;
        _stage2BlurContainer.Opacity = 0f;
        _stage2BlurContainer.Hide();
        _ambientBackdrop.Show();
        _stage2Header.PositionY = 110f;
        _stage2Header.Opacity = 0f;
        _sectionsList.PositionY = Stage1PeekY + 14f;
        _sectionsList.Opacity = 0f;
        _loadingLabel.Hide();

        // Etapa 1 (0ms -> 300ms): Mantém o catálogo visível por baixo (Opacity=0) até o backdrop 16:9 definitivo
        // ficar pronto na GPU, evitando tela cinza vazia antes do BindMeta e troca de imagem no meio!
        int entryGen = ++_entryCrossfadeGen;
        CancelPendingEntryWait();
        _entryStartedTicks = 0;
        _pendingHeroReveal = false;
        _backdropFadeInPending = false;
        Opacity = 0f;

        void StartStage1Crossfade()
        {
            if (entryGen != _entryCrossfadeGen) return;
            CancelPendingEntryWait();
            _entryStartedTicks = Environment.TickCount64;
            try
            {
                var oldEntry = _entryFadeAnim;
                _entryFadeAnim = null;
                try { oldEntry?.Stop(); oldEntry?.Dispose(); } catch { }
                var anim = new Animation(300)
                {
                    DefaultAlphaFunction = new AlphaFunction(new Vector2(0.22f, 1.0f), new Vector2(0.36f, 1.0f))
                };
                anim.AnimateTo(this, "Opacity", 1.0f);
                anim.Finished += (_, _) =>
                {
                    if (entryGen == _entryCrossfadeGen) onBackgroundCovered?.Invoke();
                };
                _entryFadeAnim = anim;
                anim.Play();
            }
            catch
            {
                Opacity = 1f;
                onBackgroundCovered?.Invoke();
            }

            if (_pendingHeroReveal)
            {
                _pendingHeroReveal = false;
                PlayHeroOverlayReveal();
            }
        }

        // Mantém a interface oculta inicialmente para entrar na Etapa 2 (~300ms -> 600ms) com fade + leve subida (+8px -> 0)
        _heroLayer.PositionY = 8f;
        _heroLayer.Opacity = 0f;
        _heroLayer.Show();

        var candidateBg = IsRealHorizontalBackdrop(preview.Background, preview.Poster)
            ? preview.Background
            : null;

        if (!string.IsNullOrWhiteSpace(candidateBg))
        {
            bool bgAlreadyCached = _imageCache.IsCachedOnDisk(candidateBg, isBackdrop: true, maxWidthHint: 1280);
            bool alreadyLoadedSame = string.Equals(_loadedBackdropUrl, candidateBg, StringComparison.Ordinal);

            if (!alreadyLoadedSame)
            {
                _loadedBackdropUrl = candidateBg;
                _loadedBackdropIsRealBackground = true;
                SetHasBackdropVisual(true);
                if (!bgAlreadyCached)
                {
                    _pendingEntryRevealAction = StartStage1Crossfade;
                    ScheduleEntryRevealSafetyTimeout(entryGen, StartStage1Crossfade, 550u);
                }
                _imageCache.LoadInto(
                    _ambientBackdrop,
                    candidateBg,
                    isBackdrop: true,
                    desiredWidth: 1280,
                    desiredHeight: 720,
                    clearBeforeLoad: true,
                    fadeInOnLoad: false,
                    rejectPortrait: true,
                    onPortraitRejected: () =>
                    {
                        _loadedBackdropUrl = string.Empty;
                        _loadedBackdropIsRealBackground = false;
                        _backdropFadeInPending = false;
                        _imageCache.ReleaseFrom(_stage2BlurBackdrop, resetOpacityToZero: true);
                        SetHasBackdropVisual(false);
                        _pendingEntryRevealAction?.Invoke();
                    });
                if (_loadedBackdropIsRealBackground)
                {
                    _imageCache.LoadSoftBlurredBackdropInto(_stage2BlurBackdrop, candidateBg, sourceWidthHint: 1280);
                }
            }
            else
            {
                _loadedBackdropIsRealBackground = true;
                SetHasBackdropVisual(true);
                _ambientBackdrop.Opacity = 1f;
            }

            if (bgAlreadyCached || alreadyLoadedSame)
            {
                StartStage1Crossfade();
            }
        }
        else
        {
            _loadedBackdropUrl = string.Empty;
            _loadedBackdropIsRealBackground = false;
            _imageCache.ReleaseFrom(_ambientBackdrop, resetOpacityToZero: true);
            _imageCache.ReleaseFrom(_stage2BlurBackdrop, resetOpacityToZero: true);
            SetHasBackdropVisual(false);
            // Sem backdrop no preview: mantém o catálogo visível por baixo (Opacity=0) até o BindMeta chegar
            // com o backdrop real ou confirmar o fundo cinza-ardósia, evitando tela cinza vazia na entrada.
            _pendingEntryRevealAction = StartStage1Crossfade;
            ScheduleEntryRevealSafetyTimeout(entryGen, StartStage1Crossfade, 1600u);
        }
    }

    private void CancelPendingEntryWait()
    {
        _pendingEntryRevealAction = null;
        var t = _entryRevealWaitTimer;
        _entryRevealWaitTimer = null;
        if (t is not null)
        {
            try { t.Stop(); } catch { }
            UiThreadDispatcher.Post(() => { try { t.Dispose(); } catch { } });
        }
    }

    private void ScheduleEntryRevealSafetyTimeout(int entryGen, Action revealAction, uint timeoutMs)
    {
        var timer = new global::Tizen.NUI.Timer(timeoutMs);
        _entryRevealWaitTimer = timer;
        timer.Tick += (_, _) =>
        {
            if (ReferenceEquals(_entryRevealWaitTimer, timer)) _entryRevealWaitTimer = null;
            try { timer.Stop(); } catch { }
            UiThreadDispatcher.Post(() => { try { timer.Dispose(); } catch { } });
            if (entryGen == _entryCrossfadeGen) revealAction();
            return false;
        };
        timer.Start();
    }

    private static bool IsRealHorizontalBackdrop(string? url, string? posterUrl) =>
        AmbientSlideBuilder.IsRealHorizontalBackdrop(url, posterUrl);

    private void SetHasBackdropVisual(bool hasBackdrop)
    {
        if (hasBackdrop)
        {
            _ambientBackdrop.Show();
            _backdropScrim.Show();
            _heroLeftScrim?.Show();
            _heroBottomScrim?.Show();
        }
        else
        {
            _ambientBackdrop.Opacity = 0f;
            _ambientBackdrop.Hide();
            _backdropScrim.Hide();
            _heroLeftScrim?.Hide();
            _heroBottomScrim?.Hide();
            _stage2BlurContainer.Opacity = 0f;
            _stage2BlurContainer.Hide();
        }
    }

    public void BindMeta(
        MetaDetail meta,
        bool inLibrary,
        bool isMovieWatched,
        IReadOnlyDictionary<string, WatchProgressEntry> progressMap,
        IReadOnlySet<string> watchedEpisodeKeys,
        bool preservePosition = false,
        IReadOnlyDictionary<string, long>? watchedEpisodeTimestamps = null)
    {
        _loadingLabel.Hide();
        bool sameMeta = _currentMeta is not null && string.Equals(_currentMeta.Id, meta.Id, StringComparison.OrdinalIgnoreCase);
        bool keepCurrentStage = sameMeta && (preservePosition || _isScrolledDown);
        bool animateHeroIn = !sameMeta;
        if (!sameMeta)
        {
            _lastFocusedEpisode = null;
            _lastFocusWasSeasonPill = false;
            _lastFocusedHeroBtnIndex = 0;
            _mdbListRatings = null;
        }
        _currentMeta = meta;
        _inLibrary = inLibrary;
        _isMovieWatched = isMovieWatched;
        _progressMap = progressMap;
        _watchedEpisodeKeys = watchedEpisodeKeys;
        _watchedEpisodeTimestamps = watchedEpisodeTimestamps ?? new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        var seasons = meta.GetOrderedSeasons();
        if (!sameMeta || !seasons.Contains(_selectedSeason))
        {
            var featuredEp = PickFeaturedEpisode(meta);
            _selectedSeason = featuredEp is not null && seasons.Contains(featuredEp.Season)
                ? featuredEp.Season
                : (seasons.Count > 0 ? seasons[0] : 1);
        }

        // Mantém o backdrop horizontal já exibido na abertura para evitar troca/piscada de imagem.
        // Só substitui se ainda não houver um backdrop horizontal real carregado.
        bool metaHasRealBg = IsRealHorizontalBackdrop(meta.Background, meta.Poster);
        bool revealNowAfterRebuild = false;
        if (!metaHasRealBg)
        {
            if (!_loadedBackdropIsRealBackground)
            {
                _loadedBackdropUrl = string.Empty;
                _backdropFadeInPending = false;
                _imageCache.ReleaseFrom(_ambientBackdrop, resetOpacityToZero: true);
                _imageCache.ReleaseFrom(_stage2BlurBackdrop, resetOpacityToZero: true);
                SetHasBackdropVisual(false);
                revealNowAfterRebuild = _pendingEntryRevealAction is not null;
            }
        }
        else
        {
            var bg = meta.Background!;
            bool shouldUpdateBg = !string.Equals(_loadedBackdropUrl, bg, StringComparison.Ordinal)
                                  && (string.IsNullOrWhiteSpace(_loadedBackdropUrl) || !_loadedBackdropIsRealBackground);
            if (shouldUpdateBg)
            {
                _loadedBackdropUrl = bg;
                _loadedBackdropIsRealBackground = true;
                SetHasBackdropVisual(true);
                bool waitingForInitialReveal = _pendingEntryRevealAction is not null;
                bool bgAlreadyCached = _imageCache.IsCachedOnDisk(bg, isBackdrop: true, maxWidthHint: 1280);
                _backdropFadeInPending = !waitingForInitialReveal && !bgAlreadyCached;
                if (waitingForInitialReveal && !bgAlreadyCached)
                {
                    var pendingAction = _pendingEntryRevealAction;
                    if (pendingAction is not null)
                    {
                        int curGen = _entryCrossfadeGen;
                        CancelPendingEntryWait();
                        _pendingEntryRevealAction = pendingAction;
                        ScheduleEntryRevealSafetyTimeout(curGen, pendingAction, 550u);
                    }
                }
                _imageCache.LoadInto(
                    _ambientBackdrop,
                    bg,
                    isBackdrop: true,
                    desiredWidth: 1280,
                    desiredHeight: 720,
                    clearBeforeLoad: _ambientBackdrop.Opacity < 0.1f,
                    fadeInOnLoad: _backdropFadeInPending,
                    rejectPortrait: true,
                    onPortraitRejected: () =>
                    {
                        _loadedBackdropUrl = string.Empty;
                        _loadedBackdropIsRealBackground = false;
                        _backdropFadeInPending = false;
                        _imageCache.ReleaseFrom(_stage2BlurBackdrop, resetOpacityToZero: true);
                        SetHasBackdropVisual(false);
                        _pendingEntryRevealAction?.Invoke();
                    });
                if (_loadedBackdropIsRealBackground)
                {
                    _imageCache.LoadSoftBlurredBackdropInto(_stage2BlurBackdrop, bg, sourceWidthHint: 1280);
                    if (waitingForInitialReveal && bgAlreadyCached)
                    {
                        revealNowAfterRebuild = true;
                    }
                }
            }
        }

        RebuildAllSections(focusPrimary: !keepCurrentStage, animateHeroFadeIn: animateHeroIn, restoreExactFocus: keepCurrentStage);

        if (revealNowAfterRebuild)
        {
            _pendingEntryRevealAction?.Invoke();
        }
    }

    public void UpdateMdbListRatings(string metaId, MdbListRatings? ratings, AppUserSettings settings)
    {
        if (_currentMeta is null) return;
        bool matches = string.Equals(_currentMeta.Id, metaId, StringComparison.OrdinalIgnoreCase) ||
                       (!string.IsNullOrWhiteSpace(_currentMeta.ImdbId) && string.Equals(_currentMeta.ImdbId, metaId, StringComparison.OrdinalIgnoreCase));
        if (!matches) return;
        _mdbListRatings = ratings;
        _mdbListSettings = settings;
        PopulateMdbListRatingsStrip();
    }

    private void PopulateMdbListRatingsStrip()
    {
        if (_mdbListRatingsStrip is null) return;
        NuvioUiComponents.PopulateMdbListRatingsStrip(_mdbListRatingsStrip, _mdbListRatings, _mdbListSettings, compact: false);
    }

    public bool TryRefreshProgressInPlace(
        MetaDetail meta,
        bool inLibrary,
        bool isMovieWatched,
        IReadOnlyDictionary<string, WatchProgressEntry> progressMap,
        IReadOnlySet<string> watchedEpisodeKeys,
        IReadOnlyDictionary<string, long>? watchedEpisodeTimestamps = null)
    {
        if (_currentMeta is null ||
            !string.Equals(_currentMeta.Id, meta.Id, StringComparison.OrdinalIgnoreCase) ||
            _primaryHeroPlayBtn is null)
        {
            return false;
        }

        _currentMeta = meta;
        _progressMap = progressMap;
        _watchedEpisodeKeys = watchedEpisodeKeys;
        if (watchedEpisodeTimestamps is not null)
        {
            _watchedEpisodeTimestamps = watchedEpisodeTimestamps;
        }
        UpdateBookmarkAndWatchedState(inLibrary, isMovieWatched);

        // Update materialized episode status bars/icons in place (0ms, zero layout teardown or thumbnail reload!)
        foreach (var refresher in _episodeStatusRefreshers.Values)
        {
            refresher();
        }

        // Keep Hero Play button text synced with the latest episode to resume/watch next
        bool isSeries = meta.Type.Equals("series", StringComparison.OrdinalIgnoreCase) && meta.Videos.Count > 0;
        if (isSeries && _primaryHeroPlayLabel is not null)
        {
            var featuredEp = PickFeaturedEpisode(meta);
            _primaryHeroPlayLabel.Text = featuredEp is not null
                ? $"Reproduzir T{featuredEp.Season}E{featuredEp.Episode}"
                : "Reproduzir episódio";
        }
        return true;
    }

    /// <summary>
    /// Sincroniza a temporada selecionada e o foco do carrossel de episódios com o último episódio assistido
    /// durante a sessão de reprodução (ex.: iniciou no EP 5, avançou para EP 6 e EP 7 e apertou Voltar -> seleciona EP 7!).
    /// </summary>
    public void SyncFocusToEpisode(int season, int episode)
    {
        if (_currentMeta is null || season < 0 || episode <= 0) return;
        bool isSeries = _currentMeta.Type.Equals("series", StringComparison.OrdinalIgnoreCase) && _currentMeta.Videos.Count > 0;
        if (!isSeries) return;

        var seasons = _currentMeta.GetOrderedSeasons();
        if (!seasons.Contains(season)) return;

        _lastFocusedEpisode = (season, episode);
        _lastFocusWasSeasonPill = false;
        _selectedSeason = season;

        if (_activeEpisodeCardsByKey.TryGetValue((season, episode), out var epCard) && epCard.GetParent() is not null)
        {
            _syncSeasonHighlightAction?.Invoke(season, true);
            if (_activeEpisodeIndexByKey.TryGetValue((season, episode), out int epIdx))
            {
                _activeEpisodesScrollRow?.ScrollToIndex(epIdx, animate: false);
                _hydrateEpisodesAction?.Invoke();
            }
            if (_isScrolledDown)
            {
                FocusManager.Instance.SetCurrentFocusView(epCard);
            }
        }
    }

    public void PlayExitCrossfadeAndHide(Action onFinished)
    {
        _episodesBuildGen++;
        _entryCrossfadeGen++;
        CancelPendingEntryWait();
        try
        {
            _modeTransitionAnim?.Stop();
            _overlayRevealAnim?.Stop();
            var oldEntry = _entryFadeAnim;
            _entryFadeAnim = null;
            try { oldEntry?.Stop(); oldEntry?.Dispose(); } catch { }

            var anim = new Animation(230)
            {
                DefaultAlphaFunction = new AlphaFunction(new Vector2(0.22f, 1.0f), new Vector2(0.36f, 1.0f))
            };
            anim.AnimateTo(this, "Opacity", 0f);
            anim.Finished += (_, _) =>
            {
                Hide();
                Opacity = 1f;
                onFinished();
            };
            _entryFadeAnim = anim;
            anim.Play();
        }
        catch
        {
            Hide();
            Opacity = 1f;
            onFinished();
        }
    }

    public void BindRecommendations(IReadOnlyList<CatalogItem> recs)
    {
        _recommendations = recs;
        // Only rebuild if user is still at the Hero top so scrolling through Episodes is never interrupted!
        if (_currentMeta is not null && Visibility && !_isScrolledDown)
        {
            RebuildAllSections(focusPrimary: false, animateHeroFadeIn: false, restoreExactFocus: true);
        }
    }

    public void UpdateBookmarkAndWatchedState(bool inLibrary, bool isMovieWatched)
    {
        _inLibrary = inLibrary;
        _isMovieWatched = isMovieWatched;
        if (_heroLibIcon is not null)
            _heroLibIcon.ResourceUrl = NuvioUiComponents.IconPath(_inLibrary ? "ic_nuvio_check.svg" : "ic_nuvio_plus.svg");
        if (_heroWatchedIcon is not null)
            _heroWatchedIcon.ResourceUrl = NuvioUiComponents.IconPath(_isMovieWatched ? "ic_nuvio_check.svg" : "ic_nav_library.svg");
    }

    private void RebuildAllSections(bool focusPrimary, bool animateHeroFadeIn = false, bool restoreExactFocus = false)
    {
        if (_currentMeta is null) return;
        var meta = _currentMeta;
        bool isSeries = meta.Type.Equals("series", StringComparison.OrdinalIgnoreCase) && meta.Videos.Count > 0;

        _episodesBuildGen++;
        _sectionsList.ClearEntries();
        ClearStage2Header();
        ClearHeroLayer();
        _primaryHeroPlayBtn = null;
        _primaryHeroPlayLabel = null;
        _heroLibIcon = null;
        _heroWatchedIcon = null;
        _lastFocusedSeasonBtn = null;
        _activeEpisodesScrollRow = null;
        _syncSeasonHighlightAction = null;
        _hydrateEpisodesAction = null;
        _activeEpisodeCardsByKey.Clear();
        _activeEpisodeIndexByKey.Clear();
        _episodeStatusRefreshers.Clear();
        _sectionHeaders.Clear();
        _activeSectionHeaderIdx = -1;

        // ── LAYER 1 (Photo 1): Full-Screen 1920x1080 Cinema Hero (Stage 2 cards peek natively at y=1004) ──
        var heroPrimaryEp = isSeries ? PickFeaturedEpisode(meta) : null;
        var heroButtons = BuildHeroLayer(meta, isSeries, heroPrimaryEp);

        // ── LAYER 2 (Photo 2): Unified Stage 2 Header + Scrollable Sections (Episodes/Trailers start at y=0!) ──
        var lowerBands = new List<List<View>>();
        List<View>? seasonBand = null;
        List<View>? episodeBand = null;
        int featuredEpIdx = 0;

        bool movieStartsWithTrailers = !isSeries && meta.Trailers.Count > 0;
        _activeStage2HeaderH = isSeries
            ? SeriesHeaderHeight
            : (movieStartsWithTrailers ? MovieHeaderHeightWithTrailers : MovieHeaderHeightCompact);
        _stage2Header.SizeHeight = _activeStage2HeaderH;

        if (isSeries)
        {
            var (seasonBtns, epBtns, targetEpIdx) = BuildEpisodesSection(meta, heroPrimaryEp);
            if (seasonBtns.Count > 0) { seasonBand = seasonBtns; lowerBands.Add(seasonBtns); }
            if (epBtns.Count > 0) { episodeBand = epBtns; featuredEpIdx = targetEpIdx; lowerBands.Add(epBtns); }
        }
        else
        {
            BuildMovieLogoHeader(meta, includeTrailersLabel: movieStartsWithTrailers);
        }

        if (meta.Trailers.Count > 0)
        {
            var trailerBtns = BuildTrailersSection(meta, omitSectionHeader: movieStartsWithTrailers);
            if (trailerBtns.Count > 0) lowerBands.Add(trailerBtns);
        }

        if (_recommendations.Count > 0)
        {
            var recBtns = BuildRelatedSection(_recommendations);
            if (recBtns.Count > 0) lowerBands.Add(recBtns);
        }

        var castCards = BuildCastSection(meta);
        if (castCards.Count > 0) lowerBands.Add(castCards);

        var howToWatchBtns = BuildHowToWatchSection(meta, isSeries, heroPrimaryEp);
        lowerBands.Add(howToWatchBtns);

        // Pressing Down from Hero jumps directly into the user's current/next episode to watch
        var heroDownTarget = episodeBand is { Count: > 0 }
            ? episodeBand[Math.Clamp(featuredEpIdx, 0, episodeBand.Count - 1)]
            : (lowerBands.Count > 0 && lowerBands[0].Count > 0 ? lowerBands[0][0] : null);
        for (int hIdx = 0; hIdx < heroButtons.Count; hIdx++)
        {
            int capturedHeroIdx = hIdx;
            var hb = heroButtons[hIdx];
            hb.DownFocusableView = heroDownTarget;
            hb.FocusGained += (_, _) =>
            {
                SetActiveSectionHeader(-1);
                _lastFocusedHeroBtnIndex = capturedHeroIdx;
                SetScrolledMode(false);
            };
        }

        // Wire smooth vertical D-Pad navigation across lower bands
        int topStage2BandCap = isSeries ? (seasonBand is not null ? 1 : 0) : 0;
        for (int b = 0; b < lowerBands.Count; b++)
        {
            int bandIndex = b;
            var upTarget = b > 0 && lowerBands[b - 1].Count > 0
                ? lowerBands[b - 1][0]
                : _primaryHeroPlayBtn;
            var downTarget = b + 1 < lowerBands.Count && lowerBands[b + 1].Count > 0
                ? lowerBands[b + 1][0]
                : null;
            bool isTopStage2Band = bandIndex <= topStage2BandCap;
            foreach (var v in lowerBands[b])
            {
                v.UpFocusableView ??= upTarget;
                v.DownFocusableView ??= downTarget;
                v.FocusGained += (_, _) =>
                {
                    SetScrolledMode(true, deep: !isTopStage2Band);
                    if (isTopStage2Band)
                    {
                        _sectionsList.ScrollToY(0f, animate: true);
                    }
                };
            }
        }

        if (focusPrimary)
        {
            _isScrolledDown = false;
            _isStage2Deep = false;
            if (_loadedBackdropIsRealBackground)
            {
                if (!_backdropFadeInPending)
                {
                    _ambientBackdrop.Opacity = 1f;
                }
                SetHasBackdropVisual(true);
            }
            else
            {
                SetHasBackdropVisual(false);
            }
            _stage2BlurContainer.PositionY = 0f;
            _stage2BlurContainer.Opacity = 0f;
            _stage2BlurContainer.Hide();
            _stage2Header.PositionY = 110f;
            _stage2Header.Opacity = 0f;
            _stage2Header.Show();
            _heroLayer.Show();
            _sectionsList.Show();
            _sectionsList.ScrollToY(0f, animate: false);

            if (animateHeroFadeIn)
            {
                if (_pendingEntryRevealAction is not null)
                {
                    // Aguarda a Etapa 1 (crossfade do backdrop) começar para só então disparar a Etapa 2 (+300ms)
                    _heroLayer.Opacity = 0f;
                    _heroLayer.PositionY = 8f;
                    _sectionsList.Opacity = 0f;
                    _sectionsList.PositionY = Stage1PeekY + 8f;
                    _pendingHeroReveal = true;
                }
                else
                {
                    // Etapa 2 (300ms -> 600ms): UI Overlay + bottom peek entram juntos com fade-in (0->1) + leve subida (+8px -> 0)
                    _pendingHeroReveal = false;
                    PlayHeroOverlayReveal();
                }
            }
            else if (!_pendingHeroReveal)
            {
                _heroLayer.Opacity = 1f;
                _heroLayer.PositionY = 0f;
                _sectionsList.Opacity = 1f;
                _sectionsList.PositionY = Stage1PeekY;
            }
            if (_primaryHeroPlayBtn is not null)
            {
                FocusManager.Instance.SetCurrentFocusView(_primaryHeroPlayBtn);
            }
        }
        else if (_isScrolledDown)
        {
            if (_loadedBackdropIsRealBackground)
            {
                _ambientBackdrop.Opacity = 1f;
                SetHasBackdropVisual(true);
                _stage2BlurContainer.PositionY = 0f;
                _stage2BlurContainer.Opacity = 1f;
                _stage2BlurContainer.Show();
            }
            else
            {
                SetHasBackdropVisual(false);
            }
            _stage2Header.PositionY = _isStage2Deep ? -_activeStage2HeaderH : 0f;
            _stage2Header.Opacity = _isStage2Deep ? 0f : 1f;
            _stage2Header.Show();
            _heroLayer.PositionY = -440f;
            _heroLayer.Opacity = 0f;
            _heroLayer.Show();
            _sectionsList.PositionY = _isStage2Deep ? 0f : _activeStage2HeaderH;
            _sectionsList.Opacity = 1f;
            _sectionsList.Show();

            if (restoreExactFocus)
            {
                View? target = null;
                if (_lastFocusWasSeasonPill && _lastFocusedSeasonBtn is not null)
                {
                    target = _lastFocusedSeasonBtn;
                }
                else if (_lastFocusedEpisode.HasValue && _activeEpisodeCardsByKey.TryGetValue(_lastFocusedEpisode.Value, out var epCard))
                {
                    target = epCard;
                    if (_activeEpisodesScrollRow is not null && _activeEpisodeIndexByKey.TryGetValue(_lastFocusedEpisode.Value, out int epIdx))
                    {
                        _activeEpisodesScrollRow.ScrollToIndex(epIdx, animate: false);
                    }
                }
                else if (episodeBand is { Count: > 0 })
                {
                    int idx = Math.Clamp(featuredEpIdx, 0, episodeBand.Count - 1);
                    target = episodeBand[idx];
                    _activeEpisodesScrollRow?.ScrollToIndex(idx, animate: false);
                }
                else if (lowerBands.Count > 0 && lowerBands[0].Count > 0)
                {
                    target = lowerBands[0][0];
                }

                if (target is not null)
                {
                    FocusManager.Instance.SetCurrentFocusView(target);
                }
            }
        }
        else if (restoreExactFocus && heroButtons.Count > 0)
        {
            int hIdx = Math.Clamp(_lastFocusedHeroBtnIndex, 0, heroButtons.Count - 1);
            FocusManager.Instance.SetCurrentFocusView(heroButtons[hIdx]);
        }
    }

    private void PlayHeroOverlayReveal()
    {
        try
        {
            _overlayRevealAnim?.Stop();
            _overlayRevealAnim?.Dispose();

            _heroLayer.Opacity = 0f;
            _heroLayer.PositionY = 8f;
            _sectionsList.Opacity = 0f;
            _sectionsList.PositionY = Stage1PeekY + 8f;

            // Ensure Stage 2 overlay reveal starts around ~300ms after Stage 1 full-bleed crossfade began
            long elapsed = Environment.TickCount64 - _entryStartedTicks;
            int delayMs = elapsed >= 0 && elapsed < 300 ? (int)(300 - elapsed) : 0;
            const int revealMs = 300;

            var anim = new Animation(delayMs + revealMs)
            {
                DefaultAlphaFunction = new AlphaFunction(new Vector2(0.22f, 1.0f), new Vector2(0.36f, 1.0f))
            };
            anim.AnimateTo(_heroLayer, "Opacity", 1f, delayMs, delayMs + revealMs);
            anim.AnimateTo(_heroLayer, "PositionY", 0f, delayMs, delayMs + revealMs);
            anim.AnimateTo(_sectionsList, "Opacity", 1f, delayMs, delayMs + revealMs);
            anim.AnimateTo(_sectionsList, "PositionY", Stage1PeekY, delayMs, delayMs + revealMs);
            _overlayRevealAnim = anim;
            anim.Play();
        }
        catch
        {
            _heroLayer.Opacity = 1f;
            _heroLayer.PositionY = 0f;
            _sectionsList.Opacity = 1f;
            _sectionsList.PositionY = Stage1PeekY;
        }
    }

    private void SetScrolledMode(bool scrolledDown, bool deep = false)
    {
        if (!scrolledDown) deep = false;
        if (_isScrolledDown == scrolledDown && _isStage2Deep == deep) return;
        bool wasScrolledDown = _isScrolledDown;
        bool wasDeep = _isStage2Deep;
        _isScrolledDown = scrolledDown;
        _isStage2Deep = deep;

        float headerH = _activeStage2HeaderH;
        const float heroSlideY = -440f;
        const float headerRiseStartY = 110f;

        float targetHeroY = scrolledDown ? heroSlideY : 0f;
        float targetHeroOpacity = scrolledDown ? 0f : 1f;
        float targetBlurOpacity = scrolledDown ? 1f : 0f;
        float targetHeaderY = scrolledDown ? (deep ? -headerH : 0f) : headerRiseStartY;
        float targetHeaderOpacity = scrolledDown && !deep ? 1f : 0f;
        float targetSectionsY = scrolledDown ? (deep ? 0f : headerH) : Stage1PeekY;

        if (scrolledDown && !wasScrolledDown)
        {
            _hydrateEpisodesAction?.Invoke();
        }

        try
        {
            if (_modeTransitionAnim is null)
            {
                // Synchronized 400ms fluid scroll-snap choreography: cubic-bezier(0.22, 1, 0.36, 1)
                _modeTransitionAnim = new Animation(400)
                {
                    DefaultAlphaFunction = UiAnimationHelper.SmoothDecelCurve()
                };
                _modeTransitionAnim.Finished += (_, _) =>
                {
                    // Hide _stage2BlurContainer in Stage 1 so Stage 1 stays at 0 FBO blur cost
                    if (!_isScrolledDown)
                    {
                        _stage2BlurContainer.Hide();
                    }
                };
            }
            else
            {
                _modeTransitionAnim.Stop();
                _modeTransitionAnim.Clear();
            }

            _sectionsList.Opacity = 1f;
            _sectionsList.Show();
            if (_loadedBackdropIsRealBackground)
            {
                _ambientBackdrop.Opacity = 1f;
                SetHasBackdropVisual(true);
            }
            else
            {
                SetHasBackdropVisual(false);
            }
            _stage2BlurContainer.PositionY = 0f;

            if (scrolledDown && !wasScrolledDown)
            {
                // ── Descendo: 1º Estágio -> 2º Estágio (400ms) ──
                // 1. Static full-bleed backdrop crossfades smoothly into deep atmospheric color-cloud blur (0..220ms)
                if (_loadedBackdropIsRealBackground)
                {
                    if (!_stage2BlurContainer.Visibility)
                    {
                        _stage2BlurContainer.Opacity = 0f;
                        _stage2BlurContainer.Show();
                    }
                    _modeTransitionAnim.AnimateTo(_stage2BlurContainer, "Opacity", 1f, 0, 220);
                }

                // 2. Hero block slides UP (-440px) + fades OUT cleanly (0..220ms)
                _heroLayer.Show();
                _modeTransitionAnim.AnimateTo(_heroLayer, "PositionY", heroSlideY, 0, 380);
                _modeTransitionAnim.AnimateTo(_heroLayer, "Opacity", 0f, 0, 220);

                // 3. Centered logo/title rises UP (+110 -> 0) in sync with Episodes + fades IN (60..360ms)
                if (!deep)
                {
                    _stage2Header.PositionY = headerRiseStartY;
                    _stage2Header.Opacity = 0f;
                    _stage2Header.Show();
                    _modeTransitionAnim.AnimateTo(_stage2Header, "PositionY", 0f, 40, 400);
                    _modeTransitionAnim.AnimateTo(_stage2Header, "Opacity", 1f, 60, 360);
                }

                // 4. Episodes & Trailers block slides UP continuously from bottom peek to Stage 2 (0..400ms)
                _modeTransitionAnim.AnimateTo(_sectionsList, "PositionY", targetSectionsY, 0, 400);
            }
            else if (!scrolledDown && wasScrolledDown)
            {
                // ── Subindo: 2º Estágio -> 1º Estágio (400ms, exact symmetric reverse) ──
                _sectionsList.ScrollToY(0f, animate: false);

                // 1. Atmospheric blur fades out cleanly on the second half (160..400ms), revealing crisp Hero artwork
                _modeTransitionAnim.AnimateTo(_stage2BlurContainer, "Opacity", 0f, 160, 400);

                // 2. Hero block slides DOWN from top (-440 -> 0) + fades IN (100..380ms)
                if (!_heroLayer.Visibility)
                {
                    _heroLayer.PositionY = heroSlideY;
                    _heroLayer.Opacity = 0f;
                    _heroLayer.Show();
                }
                _modeTransitionAnim.AnimateTo(_heroLayer, "PositionY", 0f, 0, 400);
                _modeTransitionAnim.AnimateTo(_heroLayer, "Opacity", 1f, 100, 380);

                // 3. Centered header slides DOWN (0 -> +110) + fades OUT (0..200ms)
                if (_stage2Header.Visibility)
                {
                    _modeTransitionAnim.AnimateTo(_stage2Header, "PositionY", headerRiseStartY, 0, 300);
                    _modeTransitionAnim.AnimateTo(_stage2Header, "Opacity", 0f, 0, 200);
                }

                // 4. Episodes & Trailers block slides DOWN smoothly back to bottom peek (0..400ms)
                _modeTransitionAnim.AnimateTo(_sectionsList, "PositionY", Stage1PeekY, 0, 400);
            }
            else if (scrolledDown && wasScrolledDown && deep != wasDeep)
            {
                // ── Stage 2 Top <-> Stage 2 Deep (Episodes/Seasons <-> Trailers/Related/Cast) ──
                _stage2Header.Show();
                _modeTransitionAnim.AnimateTo(_stage2Header, "PositionY", targetHeaderY, 0, 320);
                _modeTransitionAnim.AnimateTo(_stage2Header, "Opacity", targetHeaderOpacity, 0, 260);
                _modeTransitionAnim.AnimateTo(_sectionsList, "PositionY", targetSectionsY, 0, 340);
            }

            _modeTransitionAnim.Play();
        }
        catch
        {
            _sectionsList.Opacity = 1f;
            _sectionsList.PositionY = targetSectionsY;
            _stage2BlurContainer.PositionY = 0f;
            _stage2BlurContainer.Opacity = _loadedBackdropIsRealBackground ? targetBlurOpacity : 0f;
            _heroLayer.PositionY = targetHeroY;
            _heroLayer.Opacity = targetHeroOpacity;
            _stage2Header.PositionY = targetHeaderY;
            _stage2Header.Opacity = targetHeaderOpacity;
            if (scrolledDown && _loadedBackdropIsRealBackground) _stage2BlurContainer.Show();
            else _stage2BlurContainer.Hide();
        }
    }

    private void ClearStage2Header()
    {
        while (_stage2Header.ChildCount > 0)
        {
            var c = _stage2Header.GetChildAt(0);
            _stage2Header.Remove(c);
            c.Dispose();
        }
    }

    private void ClearHeroLayer()
    {
        _heroLeftScrim = null;
        _heroBottomScrim = null;
        while (_heroLayer.ChildCount > 0)
        {
            var c = _heroLayer.GetChildAt(0);
            _heroLayer.Remove(c);
            c.Dispose();
        }
    }

    private List<View> BuildHeroLayer(MetaDetail meta, bool isSeries, EpisodeItem? featuredEp)
    {
        const float heroH = NuvioThemeTokens.ViewportHeight; // Full-screen 1080px edge-to-edge sobre o _ambientBackdrop persistente
        var section = _heroLayer;

        // Vinhetas escuras apenas quando há backdrop real; sem backdrop, mantém o cinza-ardósia limpo da Home (#2B303D).
        if (_loadedBackdropIsRealBackground)
        {
            _heroLeftScrim = PlayerVisualHelper.CreateHorizontalGradient(
                0f, 0f, 1180f, heroH,
                (0.0f, NuvioThemeTokens.FromHex("#000000", 0.62f)),
                (0.50f, NuvioThemeTokens.FromHex("#000000", 0.18f)),
                (1.0f, Color.Transparent));
            section.Add(_heroLeftScrim);

            _heroBottomScrim = PlayerVisualHelper.CreateVerticalGradient(
                0f, 480f, NuvioThemeTokens.ViewportWidth, heroH - 480f,
                (0.0f, Color.Transparent),
                (0.62f, NuvioThemeTokens.FromHex("#000000", 0.68f)),
                (1.0f, NuvioThemeTokens.FromHex("#000000", 0.90f)));
            section.Add(_heroBottomScrim);
        }

        // Synopsis / Featured Episode Preview (descrição completa sem cortar com "...")
        string previewText;
        if (isSeries && featuredEp is not null)
        {
            var epDesc = !string.IsNullOrWhiteSpace(featuredEp.Overview) ? featuredEp.Overview : meta.Description;
            previewText = $"T{featuredEp.Season}, E{featuredEp.Episode} · {featuredEp.Title}: {epDesc}";
        }
        else
        {
            previewText = meta.Description ?? string.Empty;
        }

        const float descWidth = 960f;
        int estimatedLines = EstimateWrappedLineCount(previewText, maxCharsPerLine: 72);
        float descHeight = Math.Clamp(estimatedLines * 31f + 12f, 70f, 320f);
        float extraDescShift = Math.Min(340f, Math.Max(0f, descHeight - 70f));

        // Nuvio TV status pill above logo (e.g. "Novo episódio: quarta", "Novo", "Disponível em DD/MM/AAAA")
        var eyebrowText = BuildHeroEyebrowText(meta, isSeries);
        View? eyebrowPill = null;
        if (!string.IsNullOrWhiteSpace(eyebrowText))
        {
            float pillTextW = Math.Max(72f, NuvioUiComponents.EstimateBoldTextWidth(eyebrowText!, 21f) + 18f);
            float pillW = Math.Min(680f, pillTextW + 44f);
            eyebrowPill = new View
            {
                Position = new Position(68, Math.Max(120f, 502f - extraDescShift)),
                Size = new Size(pillW, 44),
                BackgroundColor = new Color(0.14f, 0.15f, 0.17f, 0.52f),
                CornerRadius = NuvioThemeTokens.UniformRadius(22f),
                CornerRadiusPolicy = VisualTransformPolicyType.Absolute,
                BorderlineWidth = 0.75f,
                BorderlineColor = new Color(1f, 1f, 1f, 0.24f)
            };
            var eyebrowLbl = new TextLabel
            {
                Position = new Position(12, 0),
                Size = new Size(pillW - 24f, 44),
                Text = eyebrowText!,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 21f,
                TextColor = Color.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            NuvioUiComponents.ApplyFontWeight(eyebrowLbl, "bold");
            eyebrowPill.Add(eyebrowLbl);
            section.Add(eyebrowPill);
        }

        // Clearlogo or crisp bold uppercase Title
        if (!string.IsNullOrWhiteSpace(meta.Logo))
        {
            var logoImg = new ImageView
            {
                Position = new Position(68, Math.Max(176f, 562f - extraDescShift)),
                Size = new Size(440, 134),
                FittingMode = FittingModeType.ShrinkToFit
            };
            if (eyebrowPill is not null)
            {
                var pillRef = eyebrowPill;
                _imageCache.SetLayoutAppliedCallback(logoImg, (_, logoY, _, _) =>
                {
                    pillRef.PositionY = Math.Max(40f, logoY - 44f - 16f);
                });
            }
            _imageCache.LoadInto(logoImg, meta.Logo, isBackdrop: true, desiredWidth: 440, desiredHeight: 134);
            section.Add(logoImg);
        }
        else
        {
            float titleTopY = Math.Max(218f, 604f - extraDescShift);
            if (eyebrowPill is not null)
            {
                eyebrowPill.PositionY = Math.Max(40f, titleTopY + 20f - 44f - 16f);
            }
            section.Add(new TextLabel
            {
                Position = new Position(68, titleTopY),
                Size = new Size(920, 92),
                Text = meta.Name.ToUpperInvariant(),
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 58f,
                TextColor = Color.White,
                TextShadow = new TextShadow(Color.Black, new Vector2(0f, 3f), 8f),
                VerticalAlignment = VerticalAlignment.Bottom,
                Ellipsis = true
            });
        }

        // Metadata line: "Programa de TV · Ficção científica · Suspense · ★ 8.4 · [16]" via LinearLayout horizontal exato
        var metaParts = new List<string> { isSeries ? "Programa de TV" : "Filme" };
        if (meta.Genres.Count > 0) metaParts.AddRange(meta.Genres.Take(2));
        if (!string.IsNullOrWhiteSpace(meta.ImdbRating)) metaParts.Add($"★ {meta.ImdbRating}");
        bool hasCert = !string.IsNullOrWhiteSpace(meta.Certification);
        var metaLineText = string.Join(" · ", metaParts) + (hasCert ? " ·" : string.Empty);

        var metaRow = new View
        {
            Position = new Position(68, Math.Max(320f, 706f - extraDescShift)),
            Size = new Size(960, 34),
            BackgroundColor = Color.Transparent,
            Layout = new LinearLayout
            {
                LinearOrientation = LinearLayout.Orientation.Horizontal,
                CellPadding = new Size2D(8, 0),
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        var metaLbl = new TextLabel
        {
            WidthSpecification = LayoutParamPolicies.WrapContent,
            HeightSpecification = LayoutParamPolicies.WrapContent,
            Text = metaLineText,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 24.5f,
            TextColor = new Color(0.96f, 0.97f, 0.99f, 0.95f),
            TextShadow = new TextShadow(new Color(0f, 0f, 0f, 0.34f), new Vector2(0f, 1.5f), 5f),
            VerticalAlignment = VerticalAlignment.Center,
            MultiLine = false,
            Ellipsis = false
        };
        NuvioUiComponents.ApplyFontWeight(metaLbl, "extraBold");
        metaRow.Add(metaLbl);

        if (hasCert)
        {
            metaRow.Add(NuvioUiComponents.CreateAgeRatingBadge(
                meta.Certification!,
                x: 0f,
                y: 0f,
                height: 27f));
        }
        section.Add(metaRow);

        var previewLbl = new TextLabel
        {
            Position = new Position(68, 746f - extraDescShift),
            Size = new Size(descWidth, descHeight),
            Text = previewText,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 23f,
            TextColor = new Color(0.92f, 0.94f, 0.97f, 0.84f),
            TextShadow = new TextShadow(new Color(0f, 0f, 0f, 0.30f), new Vector2(0f, 1.5f), 6f),
            MultiLine = true,
            LineWrapMode = LineWrapMode.Word,
            Ellipsis = false
        };
        NuvioUiComponents.ApplyFontWeight(previewLbl, "extraBold");
        section.Add(previewLbl);

        // Date + Runtime + MDBList Multi-Source Ratings (no fake hardcoded 4K/HDR/5.1 chips)
        var infoRow = new View
        {
            Position = new Position(68, 824),
            Size = new Size(1240, 34),
            BackgroundColor = Color.Transparent,
            Layout = new LinearLayout
            {
                LinearOrientation = LinearLayout.Orientation.Horizontal,
                CellPadding = new Size2D(16, 0),
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        var dateRuntimeParts = new List<string>();
        var rel = featuredEp?.Released ?? meta.ReleaseInfo;
        if (!string.IsNullOrWhiteSpace(rel)) dateRuntimeParts.Add(FormatShortDate(rel!));
        if (!string.IsNullOrWhiteSpace(meta.Runtime)) dateRuntimeParts.Add(meta.Runtime!);
        if (dateRuntimeParts.Count > 0)
        {
            string dateRuntimeText = string.Join(" · ", dateRuntimeParts);
            infoRow.Add(new TextLabel
            {
                WidthSpecification = LayoutParamPolicies.WrapContent,
                SizeHeight = 30f,
                Text = dateRuntimeText,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 20f,
                TextColor = new Color(1f, 1f, 1f, 0.88f),
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        _mdbListRatingsStrip = new View
        {
            WidthSpecification = LayoutParamPolicies.WrapContent,
            SizeHeight = 30f,
            BackgroundColor = Color.Transparent,
            Layout = new LinearLayout
            {
                LinearOrientation = LinearLayout.Orientation.Horizontal,
                CellPadding = new Size2D(14, 0),
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        infoRow.Add(_mdbListRatingsStrip);
        PopulateMdbListRatingsStrip();
        section.Add(infoRow);

        // Action Row (Photo 1) using universal NuvioUiComponents
        var heroBtns = new List<View>();
        string playLabelText = isSeries
            ? (featuredEp is not null ? $"Reproduzir T{featuredEp.Season}E{featuredEp.Episode}" : "Reproduzir episódio")
            : "Reproduzir";

        var playBtn = NuvioUiComponents.CreatePrimaryPillButton(
            68f, 882f, isSeries ? 316f : 250f, 64f,
            text: playLabelText,
            leadingIconFile: "ic_nuvio_play.svg",
            out var playLbl,
            out _);
        playBtn.Activated += (_, _) =>
        {
            var targetEp = isSeries ? (PickFeaturedEpisode(meta) ?? featuredEp) : null;
            if (isSeries && targetEp is not null) PlayEpisodeRequested?.Invoke(meta, targetEp);
            else PlayMovieRequested?.Invoke(meta);
        };
        playBtn.LongPressed += (_, _) =>
        {
            var targetEp = isSeries ? (PickFeaturedEpisode(meta) ?? featuredEp) : null;
            PlayLongPressed?.Invoke(meta, targetEp);
        };
        section.Add(playBtn);
        heroBtns.Add(playBtn);
        _primaryHeroPlayBtn = playBtn;
        _primaryHeroPlayLabel = playLbl;

        float nextBtnX = (isSeries ? 402f : 336f);
        var libBtn = NuvioUiComponents.CreateCircularIconButton(
            nextBtnX, 882f,
            _inLibrary ? "ic_nuvio_check.svg" : "ic_nuvio_plus.svg",
            out var libIcon, diameter: 64f, iconSize: 32f);
        libBtn.Activated += (_, _) => ToggleLibraryRequested?.Invoke(meta);
        section.Add(libBtn);
        heroBtns.Add(libBtn);
        _heroLibIcon = libIcon;

        var watchedBtn = NuvioUiComponents.CreateCircularIconButton(
            nextBtnX + 80f, 882f,
            _isMovieWatched ? "ic_nuvio_check.svg" : "ic_nav_library.svg",
            out var watchedIcon, diameter: 64f, iconSize: 28f);
        watchedBtn.Activated += (_, _) => ToggleWatchedRequested?.Invoke(meta, null);
        section.Add(watchedBtn);
        heroBtns.Add(watchedBtn);
        _heroWatchedIcon = watchedIcon;

        if (meta.CollectionId is > 0 && !string.IsNullOrWhiteSpace(meta.CollectionName))
        {
            var colBtn = NuvioUiComponents.CreateCircularIconButton(
                nextBtnX + 160f, 882f,
                "ic_nav_collections.svg",
                out _, diameter: 64f, iconSize: 28f);
            colBtn.Activated += (_, _) => CollectionRequested?.Invoke(meta.CollectionId.Value, meta.CollectionName!);
            section.Add(colBtn);
            heroBtns.Add(colBtn);
        }

        for (int i = 0; i < heroBtns.Count; i++)
        {
            if (i > 0) heroBtns[i].LeftFocusableView = heroBtns[i - 1];
            if (i + 1 < heroBtns.Count) heroBtns[i].RightFocusableView = heroBtns[i + 1];
        }

        // Bottom-Right "Estrelando ..." (Exact Photo 1!)
        var starNames = meta.CastMembers.Count > 0
            ? meta.CastMembers.Take(3).Select(c => c.Name).ToList()
            : meta.Cast.Take(3).ToList();
        if (starNames.Count > 0)
        {
            section.Add(new TextLabel
            {
                Position = new Position(1280, 886),
                Size = new Size(572, 66),
                Text = $"Estrelando {string.Join(", ", starNames)}",
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 20f,
                TextColor = new Color(1f, 1f, 1f, 0.88f),
                TextShadow = new TextShadow(Color.Black, new Vector2(0f, 2f), 6f),
                HorizontalAlignment = HorizontalAlignment.End,
                VerticalAlignment = VerticalAlignment.Center,
                MultiLine = true,
                Ellipsis = true
            });
        }

        // Stage 1 bottom peek comes natively from _sectionsList positioned at Stage1PeekY (zero duplicate peek images!)
        return heroBtns;
    }

    private void BuildMovieLogoHeader(MetaDetail meta, bool includeTrailersLabel)
    {
        if (!string.IsNullOrWhiteSpace(meta.Logo))
        {
            var topLogo = new ImageView
            {
                Position = new Position((NuvioThemeTokens.ViewportWidth - 510f) / 2f, 34f),
                Size = new Size(510, 134),
                FittingMode = FittingModeType.ShrinkToFit
            };
            _imageCache.LoadInto(topLogo, meta.Logo, isBackdrop: true, desiredWidth: 510, desiredHeight: 134);
            _stage2Header.Add(topLogo);
        }
        else
        {
            var titleLbl = new TextLabel
            {
                Position = new Position(360, 38),
                Size = new Size(1200, 126),
                Text = meta.Name.ToUpperInvariant(),
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 62f,
                TextColor = Color.White,
                TextShadow = new TextShadow(new Color(0f, 0f, 0f, 0.30f), new Vector2(0f, 2f), 8f),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Ellipsis = true
            };
            NuvioUiComponents.ApplyFontWeight(titleLbl, "extraBold");
            _stage2Header.Add(titleLbl);
        }

        if (includeTrailersLabel)
        {
            var trailersLbl = new TextLabel
            {
                Position = new Position(68, 182),
                Size = new Size(800, 42),
                Text = "Trailers e prévias",
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 28f,
                TextColor = Color.White,
                VerticalAlignment = VerticalAlignment.Center
            };
            NuvioUiComponents.ApplyFontWeight(trailersLbl, "bold");
            _stage2Header.Add(trailersLbl);
        }
    }

    private static string FormatSeasonLabel(int seasonNum) =>
        seasonNum == 0 ? L.T("detail.specials") : L.F("detail.season_n", seasonNum);

    private (List<View> SeasonButtons, List<View> EpisodeCards, int FeaturedEpisodeIndex) BuildEpisodesSection(MetaDetail meta, EpisodeItem? featuredEp)
    {
        // Temporadas regulares (1, 2, 3...) seguidas de Especiais (0) no final (paridade Nuvio)
        // + carrossel contínuo com TODOS os episódios de todas as temporadas!
        var seasons = meta.GetOrderedSeasons();
        var eps = meta.GetAllEpisodesInDisplayOrder();
        var seasonFirstIdx = new Dictionary<int, int>();
        for (int i = 0; i < eps.Count; i++)
        {
            if (!seasonFirstIdx.ContainsKey(eps[i].Season))
            {
                seasonFirstIdx[eps[i].Season] = i;
            }
        }

        // Centered prominent Clearlogo (+40% larger: 510x134) + clean Season bar inside _stage2Header
        if (!string.IsNullOrWhiteSpace(meta.Logo))
        {
            var topLogo = new ImageView
            {
                Position = new Position((NuvioThemeTokens.ViewportWidth - 510f) / 2f, 34f),
                Size = new Size(510, 134),
                FittingMode = FittingModeType.ShrinkToFit
            };
            _imageCache.LoadInto(topLogo, meta.Logo, isBackdrop: true, desiredWidth: 510, desiredHeight: 134);
            _stage2Header.Add(topLogo);
        }
        else
        {
            var titleLbl = new TextLabel
            {
                Position = new Position(360, 38),
                Size = new Size(1200, 126),
                Text = meta.Name.ToUpperInvariant(),
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 62f,
                TextColor = Color.White,
                TextShadow = new TextShadow(new Color(0f, 0f, 0f, 0.30f), new Vector2(0f, 2f), 8f),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Ellipsis = true
            };
            NuvioUiComponents.ApplyFontWeight(titleLbl, "extraBold");
            _stage2Header.Add(titleLbl);
        }

        var seasonBtns = new List<View>();
        var seasonTabInfo = new Dictionary<int, (NuvioFocusableCard Btn, View BlurBg, TextLabel Label, int TabIndex)>();
        var seasonTabBlurApplied = new HashSet<int>();
        NuvioScrollRow? seasonRow = null;
        var activeGlassBg = new Color(1f, 1f, 1f, 0.20f);
        var inactiveText = new Color(1f, 1f, 1f, 0.88f);

        if (seasons.Count <= 1)
        {
            // Single season rule: clean bold white label "Temporada 1" (or "Especiais") aligned flush with first episode card
            int singleNum = seasons.Count == 1 ? seasons[0] : 1;
            var singleLbl = new TextLabel
            {
                Position = new Position(68, 206),
                Size = new Size(600, 44),
                Text = FormatSeasonLabel(singleNum),
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 27f,
                TextColor = Color.White,
                HorizontalAlignment = HorizontalAlignment.Begin,
                VerticalAlignment = VerticalAlignment.Center
            };
            NuvioUiComponents.ApplyFontWeight(singleLbl, "bold");
            _stage2Header.Add(singleLbl);
        }
        else
        {
            // Multiple seasons: active season uses sleek translucent frosted glass pill (rgba(255,255,255,0.20));
            // inactive seasons render as clean borderless bold white text; focused pill flips to solid white + black text!
            seasonRow = new NuvioScrollRow(NuvioThemeTokens.ViewportWidth, 72f, itemWidth: 222f, gap: 18f, paddingLeft: 68f, paddingTop: 6f)
            {
                Position = new Position(0, 192)
            };
            _stage2Header.Add(seasonRow);

            for (int tabIdx = 0; tabIdx < seasons.Count; tabIdx++)
            {
                int seasonNum = seasons[tabIdx];
                bool isSelected = seasonNum == _selectedSeason;
                var btn = new NuvioFocusableCard(
                    width: 222f,
                    height: 54f,
                    normalBackground: Color.Transparent,
                    focusedBackground: Color.White,
                    focusRingColor: Color.Transparent,
                    cornerRadius: 27f,
                    focusedScale: 1.05f,
                    borderless: true,
                    animateBackgroundFill: true,
                    focusAnimDurationMs: 170);

                var pillBlurBg = new View
                {
                    Position = new Position(0, 0),
                    Size = new Size(222f, 54f),
                    BackgroundColor = activeGlassBg,
                    CornerRadius = NuvioThemeTokens.UniformRadius(27f),
                    CornerRadiusPolicy = VisualTransformPolicyType.Absolute
                };
                if (isSelected)
                {
                    seasonTabBlurApplied.Add(seasonNum);
                    UiAnimationHelper.TryApplyBackgroundBlur(pillBlurBg, 22f);
                }
                else
                {
                    pillBlurBg.Hide();
                }
                btn.Add(pillBlurBg);

                var lbl = new TextLabel
                {
                    Size = new Size(222, 54),
                    Text = FormatSeasonLabel(seasonNum),
                    FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                    PixelSize = 25f,
                    TextColor = isSelected ? Color.White : inactiveText,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                NuvioUiComponents.ApplyFontWeight(lbl, "bold");
                btn.Add(lbl);
                seasonRow.AddItem(btn);
                seasonBtns.Add(btn);
                seasonTabInfo[seasonNum] = (btn, pillBlurBg, lbl, tabIdx);
                if (isSelected) _lastFocusedSeasonBtn = btn;
            }
        }

        // Episode Cards Row starts right at Y=0 inside _sectionsList so the REAL episode cards peek cleanly at Y=1026 in Stage 1!
        const float sectionH = 468f;
        var section = new View
        {
            Size = new Size(NuvioThemeTokens.ViewportWidth, sectionH),
            BackgroundColor = Color.Transparent
        };

        var epRow = new NuvioScrollRow(NuvioThemeTokens.ViewportWidth, 456f, itemWidth: 418f, gap: 26f, paddingLeft: 68f)
        {
            Position = new Position(0, 0)
        };
        _activeEpisodesScrollRow = epRow;
        section.Add(epRow);

        var epCards = new List<View>(eps.Count);
        var epMaterialized = new bool[eps.Count];
        var epThumbImgByIdx = new ImageView?[eps.Count];
        var epThumbUrlByIdx = new string?[eps.Count];
        var epThumbLoaded = new bool[eps.Count];
        var epFocusCallbacks = new Action<bool>?[eps.Count];
        _episodeFooterTargets.Clear();
        var contentId = !string.IsNullOrWhiteSpace(meta.ImdbId) ? meta.ImdbId! : meta.Id;
        int buildGen = _episodesBuildGen;
        var unfocusedTint = new Color(1f, 1f, 1f, 0.72f);

        void SetActiveSeasonHighlight(int seasonNum, bool scrollSeasonBar)
        {
            if (buildGen != _episodesBuildGen) return;
            _selectedSeason = seasonNum;
            var focusedNow = FocusManager.Instance.GetCurrentFocusView();
            foreach (var kv in seasonTabInfo)
            {
                bool active = kv.Key == seasonNum;
                var (sBtn, sBlurBg, sLbl, tabIndex) = kv.Value;
                bool isFocusedTab = ReferenceEquals(focusedNow, sBtn);
                if (active && !isFocusedTab)
                {
                    if (seasonTabBlurApplied.Add(kv.Key))
                    {
                        UiAnimationHelper.TryApplyBackgroundBlur(sBlurBg, 22f);
                    }
                    sBlurBg.Show();
                }
                else
                {
                    sBlurBg.Hide();
                }
                if (!isFocusedTab)
                {
                    sLbl.TextColor = active ? Color.White : inactiveText;
                }
                if (active)
                {
                    _lastFocusedSeasonBtn = sBtn;
                    if (scrollSeasonBar && seasonRow is not null)
                    {
                        seasonRow.ScrollToIndex(tabIndex, animate: true);
                    }
                }
            }
        }
        _syncSeasonHighlightAction = SetActiveSeasonHighlight;

        // Cria somente o esqueleto leve de foco (1 view por episódio) e materializa as views internas
        // sob demanda para séries multi-temporada extensas (ex.: Black Clover / One Piece) abrirem instantaneamente (<10ms).
        for (int epIdx = 0; epIdx < eps.Count; epIdx++)
        {
            var ep = eps[epIdx];
            var card = new NuvioFocusableCard(
                width: 418f,
                height: 438f,
                normalBackground: Color.Transparent,
                focusedBackground: Color.Transparent,
                focusRingColor: Color.Transparent,
                cornerRadius: 24f,
                focusedScale: 1.04f,
                borderless: true);
            if (seasonTabInfo.TryGetValue(ep.Season, out var matchingSeasonTab))
            {
                card.UpFocusableView = matchingSeasonTab.Btn;
            }
            epRow.AddItem(card);
            epCards.Add(card);
            _activeEpisodeCardsByKey[(ep.Season, ep.Episode)] = card;
            _activeEpisodeIndexByKey[(ep.Season, ep.Episode)] = epIdx;
        }

        void MaterializeEpisodeCard(int idx)
        {
            if (idx < 0 || idx >= eps.Count || epMaterialized[idx] || buildGen != _episodesBuildGen) return;
            epMaterialized[idx] = true;

            var episode = eps[idx];
            var card = epCards[idx];

            // Top 16:9 Thumbnail with REAL GPU curved corners + vidro progressivo do Continuar Assistindo
            var thumbBacking = NuvioThemeTokens.FromHex("#121216");
            var thumbBox = new View
            {
                Position = new Position(0, 0),
                Size = new Size(418f, 234f),
                BackgroundColor = thumbBacking
            };
            NuvioUiComponents.ApplyRoundedCorners(thumbBox, NuvioUiComponents.CardCornerRadius);
            var thumbImg = new ImageView
            {
                Position = new Position(0, 0),
                Size = new Size(418f, 232.5f),
                FittingMode = FittingModeType.ScaleToFill
            };
            NuvioUiComponents.ApplyRoundedCorners(thumbImg, NuvioUiComponents.CardCornerRadius);
            var thumbUrl = !string.IsNullOrWhiteSpace(episode.Thumbnail) ? episode.Thumbnail : meta.Background;
            epThumbImgByIdx[idx] = thumbImg;
            epThumbUrlByIdx[idx] = thumbUrl;
            thumbBox.Add(thumbImg);

            var thumbBlurImg = new ImageView
            {
                Position = new Position(0, 0),
                Size = new Size(418f, 234f),
                FittingMode = FittingModeType.ScaleToFill,
                Opacity = 0f
            };
            NuvioUiComponents.ApplyRoundedCorners(thumbBlurImg, NuvioUiComponents.CardCornerRadius);
            thumbBox.Add(thumbBlurImg);
            thumbImg.ResourceReady += (_, _) =>
            {
                try
                {
                    var srcUrl = thumbImg.ResourceUrl;
                    if (!string.IsNullOrEmpty(srcUrl))
                    {
                        HomeCatalogView.ApplyContinueWatchingFrostBlur(thumbImg, thumbBlurImg, srcUrl);
                    }
                }
                catch { }
            };

            // Subtle unfocused dim veil (removed on focus so the focused episode pops bright white vs resting gray)
            var thumbDimVeil = new View
            {
                Size = new Size(418f, 234f),
                BackgroundColor = new Color(0f, 0f, 0f, 0.18f)
            };
            NuvioUiComponents.ApplyRoundedCorners(thumbDimVeil, NuvioUiComponents.CardCornerRadius);
            thumbBox.Add(thumbDimVeil);

            var epScrim = PlayerVisualHelper.CreateVerticalGradient(
                0f, 88f, 418f, 146f,
                NuvioThemeTokens.BottomRadius(NuvioUiComponents.CardCornerRadius),
                (0.00f, Color.Transparent),
                (0.42f, NuvioThemeTokens.FromHex("#16181E", 0.14f)),
                (0.74f, NuvioThemeTokens.FromHex("#14161C", 0.36f)),
                (1.00f, NuvioThemeTokens.FromHex("#12141A", 0.50f)));
            thumbBox.Add(epScrim);

            var progKey = WatchProgressEntry.BuildProgressKey(contentId, episode.Season, episode.Episode);

            // Bottom-left inline status row:
            // - In progress (EP 1): [▶] [====--] 47 min (remaining)
            // - Watched (EP 2/3):   [↺] 59 min
            // - Unwatched (EP 4):   [▶] 1 h e 3 min
            var statusRow = new View
            {
                Position = new Position(16, 192),
                Size = new Size(386, 28),
                BackgroundColor = Color.Transparent,
                Layout = new LinearLayout
                {
                    LinearOrientation = LinearLayout.Orientation.Horizontal,
                    CellPadding = new Size2D(0, 0),
                    VerticalAlignment = VerticalAlignment.Center
                }
            };

            const float barW = 50f;
            const float barH = 5.5f;
            var statusIcon = NuvioUiComponents.CreateMonochromeIcon("ic_nuvio_play.svg", 0f, 0f, 20f, unfocusedTint);
            statusIcon.Margin = new Extents(0, 8, 0, 0);
            statusRow.Add(statusIcon);

            var pTrack = new View
            {
                Size = new Size(0f, 0f),
                BackgroundColor = new Color(1f, 1f, 1f, 0.34f),
                CornerRadius = NuvioThemeTokens.UniformRadius(barH / 2f),
                CornerRadiusPolicy = VisualTransformPolicyType.Absolute
            };
            var inlineProgressFill = new View
            {
                Size = new Size(6f, barH),
                BackgroundColor = unfocusedTint,
                CornerRadius = NuvioThemeTokens.UniformRadius(barH / 2f),
                CornerRadiusPolicy = VisualTransformPolicyType.Absolute
            };
            pTrack.Add(inlineProgressFill);
            statusRow.Add(pTrack);

            var statusTimeLbl = new TextLabel
            {
                WidthSpecification = LayoutParamPolicies.WrapContent,
                HeightSpecification = LayoutParamPolicies.WrapContent,
                Text = string.Empty,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 18f,
                TextColor = unfocusedTint,
                TextShadow = new TextShadow(Color.Black, new Vector2(0f, 2f), 4f),
                VerticalAlignment = VerticalAlignment.Center
            };
            NuvioUiComponents.ApplyFontWeight(statusTimeLbl, "semibold");
            statusRow.Add(statusTimeLbl);

            void RefreshStatusVisual()
            {
                bool hasProg = _progressMap.TryGetValue(progKey, out var prog) && prog is { IsCompleted: false, PositionMs: > 5_000 };
                bool epWatched = _watchedEpisodeKeys.Contains($"{meta.Id}:{episode.Season}:{episode.Episode}") || (prog?.IsCompleted == true);

                string statusIconFile = epWatched && !hasProg ? "ic_nuvio_replay.svg" : "ic_nuvio_play.svg";
                float statusIconSz = epWatched && !hasProg ? 21f : 20f;
                statusIcon.ResourceUrl = NuvioUiComponents.IconPath(statusIconFile);
                statusIcon.Size = new Size(statusIconSz, statusIconSz);

                if (hasProg && prog is not null)
                {
                    pTrack.Size = new Size(barW, barH);
                    pTrack.Margin = new Extents(0, 8, 0, 0);
                    inlineProgressFill.SizeWidth = Math.Max(6f, barW * (float)Math.Clamp(prog.ProgressFraction, 0.05, 1.0));
                    pTrack.Show();

                    long remainingMs = prog.DurationMs > prog.PositionMs
                        ? prog.DurationMs - prog.PositionMs
                        : (episode.RuntimeMinutes is > 0 ? Math.Max(60_000L, episode.RuntimeMinutes.Value * 60_000L - prog.PositionMs) : 0L);
                    int remainingMin = remainingMs > 0
                        ? Math.Max(1, (int)Math.Ceiling(remainingMs / 60_000.0))
                        : (episode.RuntimeMinutes ?? 0);
                    statusTimeLbl.Text = remainingMin > 0
                        ? FormatEpisodeDuration(remainingMin)
                        : (!string.IsNullOrWhiteSpace(meta.Runtime) ? meta.Runtime! : $"Ep {episode.Episode}");
                }
                else
                {
                    pTrack.Size = new Size(0f, 0f);
                    pTrack.Margin = new Extents(0, 0, 0, 0);
                    pTrack.Hide();
                    statusTimeLbl.Text = episode.RuntimeMinutes is > 0
                        ? FormatEpisodeDuration(episode.RuntimeMinutes.Value)
                        : (!string.IsNullOrWhiteSpace(meta.Runtime) ? meta.Runtime! : $"Ep {episode.Episode}");
                }
            }

            RefreshStatusVisual();
            _episodeStatusRefreshers[(episode.Season, episode.Episode)] = RefreshStatusVisual;
            thumbBox.Add(statusRow);
            card.Add(thumbBox);

            // Bottom Glassmorphism Episode Description Card (ONLY on the focused card; unfocused cards float cleanly!)
            // Same exact 418px width + 18px corner radius as the thumbnail above, separated by a crisp 12px gap
            var infoBox = new View
            {
                Position = new Position(0, 246),
                Size = new Size(418f, 188f),
                BackgroundColor = Color.Transparent,
                CornerRadius = NuvioThemeTokens.UniformRadius(NuvioUiComponents.CardCornerRadius),
                CornerRadiusPolicy = VisualTransformPolicyType.Absolute,
                BorderlineWidth = 0f
            };
            var infoBlurBg = new View
            {
                Position = new Position(0, 0),
                Size = new Size(418f, 188f),
                BackgroundColor = new Color(1f, 1f, 1f, 0.16f),
                CornerRadius = NuvioThemeTokens.UniformRadius(NuvioUiComponents.CardCornerRadius),
                CornerRadiusPolicy = VisualTransformPolicyType.Absolute,
                BorderlineWidth = 0f
            };
            bool blurApplied = false;
            infoBlurBg.Hide();
            infoBox.Add(infoBlurBg);
            var epEyebrowLbl = new TextLabel
            {
                Position = new Position(18, 12),
                Size = new Size(382, 24),
                Text = episode.Season == 0
                    ? $"{L.T("detail.specials").ToUpperInvariant()} {episode.Episode}"
                    : L.F("detail.episode_n", episode.Episode),
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 18.5f,
                TextColor = new Color(0.93f, 0.95f, 0.98f, 0.78f),
                TextShadow = new TextShadow(new Color(0f, 0f, 0f, 0.26f), new Vector2(0f, 1f), 4f)
            };
            NuvioUiComponents.ApplyFontWeight(epEyebrowLbl, "extraBold");
            infoBox.Add(epEyebrowLbl);

            var epTitleLbl = new TextLabel
            {
                Position = new Position(18, 39),
                Size = new Size(382, 28),
                Text = string.IsNullOrWhiteSpace(episode.Title) ? $"Episódio {episode.Episode}" : episode.Title,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 21.5f,
                TextColor = new Color(0.96f, 0.97f, 0.99f, 0.94f),
                TextShadow = new TextShadow(new Color(0f, 0f, 0f, 0.30f), new Vector2(0f, 1.5f), 5f),
                Ellipsis = true
            };
            NuvioUiComponents.ApplyFontWeight(epTitleLbl, "extraBold");
            infoBox.Add(epTitleLbl);

            var epDescLbl = new TextLabel
            {
                Position = new Position(18, 70),
                Size = new Size(382, 76),
                Text = episode.Overview ?? string.Empty,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 18.5f,
                TextColor = new Color(0.92f, 0.94f, 0.97f, 0.78f),
                TextShadow = new TextShadow(new Color(0f, 0f, 0f, 0.26f), new Vector2(0f, 1f), 5f),
                MultiLine = true,
                LineWrapMode = LineWrapMode.Word,
                Ellipsis = true
            };
            NuvioUiComponents.ApplyFontWeight(epDescLbl, "extraBold");
            infoBox.Add(epDescLbl);

            TextLabel? epFooterLbl = null;
            var footerParts = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(episode.Released))
            {
                footerParts.Add(FormatShortDate(episode.Released!));
            }
            var epRating = episode.Rating;
            if (string.IsNullOrWhiteSpace(epRating) && _currentMeta is not null)
            {
                var refreshed = _currentMeta.Videos.FirstOrDefault(v => v.Season == episode.Season && v.Episode == episode.Episode);
                if (!string.IsNullOrWhiteSpace(refreshed?.Rating)) epRating = refreshed!.Rating;
            }
            if (!string.IsNullOrWhiteSpace(epRating))
            {
                footerParts.Add($"★ {epRating}");
            }
            bool epHasCert = !string.IsNullOrWhiteSpace(meta.Certification);
            if (footerParts.Count > 0 || epHasCert)
            {
                var footerRow = new View
                {
                    Position = new Position(18, 151),
                    Size = new Size(368, 24),
                    BackgroundColor = Color.Transparent,
                    Layout = new LinearLayout
                    {
                        LinearOrientation = LinearLayout.Orientation.Horizontal,
                        CellPadding = new Size2D(7, 0),
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
                var footerText = footerParts.Count > 0
                    ? string.Join(" · ", footerParts) + (epHasCert ? " ·" : string.Empty)
                    : string.Empty;
                epFooterLbl = new TextLabel
                {
                    WidthSpecification = LayoutParamPolicies.WrapContent,
                    HeightSpecification = LayoutParamPolicies.WrapContent,
                    Text = footerText,
                    FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                    PixelSize = 16.5f,
                    TextColor = new Color(0.92f, 0.94f, 0.97f, 0.72f),
                    TextShadow = new TextShadow(new Color(0f, 0f, 0f, 0.24f), new Vector2(0f, 1f), 4f),
                    VerticalAlignment = VerticalAlignment.Center,
                    MultiLine = false,
                    Ellipsis = false
                };
                NuvioUiComponents.ApplyFontWeight(epFooterLbl, "bold");
                footerRow.Add(epFooterLbl);
                _episodeFooterTargets[(episode.Season, episode.Episode)] = (epFooterLbl, episode.Released, epHasCert);

                if (epHasCert)
                {
                    footerRow.Add(NuvioUiComponents.CreateAgeRatingBadge(
                        meta.Certification!,
                        x: 0f,
                        y: 0f,
                        height: 22f));
                }
                infoBox.Add(footerRow);
            }
            card.Add(infoBox);

            epFocusCallbacks[idx] = isFocused =>
            {
                thumbBox.BorderlineWidth = 0f;
                thumbBox.BorderlineColor = Color.Transparent;
                if (isFocused)
                {
                    thumbDimVeil.Hide();
                    statusIcon.Color = Color.White;
                    statusTimeLbl.TextColor = Color.White;
                    if (inlineProgressFill is not null) inlineProgressFill.BackgroundColor = Color.White;
                    epEyebrowLbl.TextColor = new Color(0.96f, 0.97f, 0.99f, 0.94f);
                    epTitleLbl.TextColor = Color.White;
                    epDescLbl.TextColor = new Color(0.95f, 0.96f, 0.99f, 0.92f);
                    if (epFooterLbl is not null) epFooterLbl.TextColor = new Color(0.95f, 0.96f, 0.99f, 0.90f);
                    if (!blurApplied)
                    {
                        blurApplied = true;
                        if (!UiAnimationHelper.TryApplyBackgroundBlur(infoBlurBg, 28f))
                        {
                            infoBlurBg.BackgroundColor = new Color(1f, 1f, 1f, 0.20f);
                        }
                    }
                    infoBlurBg.Show();
                }
                else
                {
                    thumbBox.BorderlineWidth = 0f;
                    thumbBox.BorderlineColor = Color.Transparent;
                    thumbDimVeil.Show();
                    statusIcon.Color = unfocusedTint;
                    statusTimeLbl.TextColor = unfocusedTint;
                    if (inlineProgressFill is not null) inlineProgressFill.BackgroundColor = unfocusedTint;
                    epEyebrowLbl.TextColor = new Color(0.93f, 0.95f, 0.98f, 0.78f);
                    epTitleLbl.TextColor = new Color(0.96f, 0.97f, 0.99f, 0.94f);
                    epDescLbl.TextColor = new Color(0.92f, 0.94f, 0.97f, 0.78f);
                    if (epFooterLbl is not null) epFooterLbl.TextColor = new Color(0.92f, 0.94f, 0.97f, 0.72f);
                    infoBlurBg.Hide();
                }
            };
        }

        void HydrateEpisodeThumbsAround(int centerIdx)
        {
            if (eps.Count == 0 || buildGen != _episodesBuildGen) return;
            var (visFirst, visLast) = epRow.GetVisibleCardRange(minVisiblePx: 1f);
            int start = Math.Max(0, centerIdx - 4);
            int end = Math.Min(eps.Count - 1, centerIdx + 7);
            if (visFirst >= 0 && visLast >= visFirst)
            {
                start = Math.Max(0, Math.Min(start, visFirst - 1));
                end = Math.Min(eps.Count - 1, Math.Max(end, visLast + 2));
            }
            for (int idx = start; idx <= end; idx++)
            {
                MaterializeEpisodeCard(idx);
                var imgView = epThumbImgByIdx[idx];
                var url = epThumbUrlByIdx[idx];
                if (imgView is null || string.IsNullOrWhiteSpace(url)) continue;
                // Re-tenta automaticamente se o ImageView ficou sem textura ou invisível (Opacity < 0.05)
                if (epThumbLoaded[idx] && !string.IsNullOrEmpty(imgView.ResourceUrl) && imgView.Opacity >= 0.05f) continue;
                epThumbLoaded[idx] = true;
                var fallbackBg = (!string.IsNullOrWhiteSpace(meta.Background) && !string.Equals(url, meta.Background, StringComparison.OrdinalIgnoreCase))
                    ? meta.Background
                    : null;
                _imageCache.LoadInto(imgView, url, isBackdrop: true, desiredWidth: 418, desiredHeight: 234, fadeInOnLoad: true, lowResFallbackUrl: fallbackBg);
            }

            // Pré-aquece em background os vizinhos imediatos (esquerda e direita) no cache de disco
            int preLeftStart = Math.Max(0, start - 3);
            for (int idx = preLeftStart; idx < start; idx++)
            {
                var preUrl = !string.IsNullOrWhiteSpace(eps[idx].Thumbnail) ? eps[idx].Thumbnail : meta.Background;
                if (!string.IsNullOrWhiteSpace(preUrl))
                {
                    _imageCache.Preload(preUrl!, isBackdrop: true, maxWidthHint: 418);
                }
            }
            int preStart = end + 1;
            int preEnd = Math.Min(eps.Count - 1, end + 6);
            for (int idx = preStart; idx <= preEnd; idx++)
            {
                var preUrl = !string.IsNullOrWhiteSpace(eps[idx].Thumbnail) ? eps[idx].Thumbnail : meta.Background;
                if (!string.IsNullOrWhiteSpace(preUrl))
                {
                    _imageCache.Preload(preUrl!, isBackdrop: true, maxWidthHint: 418);
                }
            }
        }

        // Conecta os botões de temporada ao carrossel contínuo: focar/navegar nas abas desliza suavemente
        // para o 1º episódio daquela temporada sem rebuild, e pressionar Baixo ou OK vai direto para ele!
        foreach (var kv in seasonTabInfo)
        {
            int seasonNum = kv.Key;
            var (sBtn, sBlurBg, sLbl, _) = kv.Value;
            int firstIdx = seasonFirstIdx.TryGetValue(seasonNum, out int fi) ? fi : 0;
            if (epCards.Count > 0)
            {
                sBtn.DownFocusableView = epCards[Math.Clamp(firstIdx, 0, epCards.Count - 1)];
            }
            sBtn.FocusGained += (_, _) =>
            {
                SetActiveSectionHeader(-1);
                sBlurBg.Hide();
                sLbl.TextColor = Color.Black;
                _lastFocusedSeasonBtn = sBtn;
                _lastFocusWasSeasonPill = true;
                bool seasonChanged = _selectedSeason != seasonNum;
                SetActiveSeasonHighlight(seasonNum, scrollSeasonBar: false);
                if (seasonChanged && epCards.Count > 0)
                {
                    int targetIdx = Math.Clamp(firstIdx, 0, epCards.Count - 1);
                    sBtn.DownFocusableView = epCards[targetIdx];
                    HydrateEpisodeThumbsAround(targetIdx);
                    epRow.ScrollToIndexLeading(targetIdx, animate: true);
                }
            };
            sBtn.FocusLost += (_, _) =>
            {
                bool isActive = _selectedSeason == seasonNum;
                sLbl.TextColor = isActive ? Color.White : inactiveText;
                if (isActive)
                {
                    if (seasonTabBlurApplied.Add(seasonNum))
                    {
                        UiAnimationHelper.TryApplyBackgroundBlur(sBlurBg, 22f);
                    }
                    sBlurBg.Show();
                }
                else
                {
                    sBlurBg.Hide();
                }
            };
            sBtn.Activated += (_, _) =>
            {
                SetActiveSeasonHighlight(seasonNum, scrollSeasonBar: false);
                if (epCards.Count > 0)
                {
                    int targetIdx = Math.Clamp(firstIdx, 0, epCards.Count - 1);
                    sBtn.DownFocusableView = epCards[targetIdx];
                    HydrateEpisodeThumbsAround(targetIdx);
                    epRow.ScrollToIndexLeading(targetIdx, animate: true);
                    FocusManager.Instance.SetCurrentFocusView(epCards[targetIdx]);
                }
            };
            sBtn.LongPressed += (_, _) => SeasonLongPressed?.Invoke(meta, seasonNum);
        }

        for (int epIdx = 0; epIdx < eps.Count; epIdx++)
        {
            int localEpIdx = epIdx;
            var episode = eps[epIdx];
            var card = (NuvioFocusableCard)epCards[epIdx];

            card.FocusGained += (_, _) =>
            {
                MaterializeEpisodeCard(localEpIdx);
                SetActiveSectionHeader(-1);
                epFocusCallbacks[localEpIdx]?.Invoke(true);
                HydrateEpisodeThumbsAround(localEpIdx);
                if (seasonTabInfo.TryGetValue(episode.Season, out var curSeasonTab))
                {
                    curSeasonTab.Btn.DownFocusableView = card;
                }
                if (_selectedSeason != episode.Season)
                {
                    SetActiveSeasonHighlight(episode.Season, scrollSeasonBar: true);
                }
                _lastFocusedEpisode = (episode.Season, episode.Episode);
                _lastFocusWasSeasonPill = false;
                EpisodeFocused?.Invoke(meta, episode);
            };
            card.FocusLost += (_, _) =>
            {
                epFocusCallbacks[localEpIdx]?.Invoke(false);
            };
            card.Activated += (_, _) => PlayEpisodeRequested?.Invoke(meta, episode);
            card.LongPressed += (_, _) => EpisodeLongPressed?.Invoke(meta, episode);
        }

        int featuredIdx = -1;
        if (featuredEp is not null)
        {
            featuredIdx = eps.FindIndex(e => e.Season == featuredEp.Season && e.Episode == featuredEp.Episode);
        }
        if (featuredIdx < 0 && seasonFirstIdx.TryGetValue(_selectedSeason, out int selFirst))
        {
            featuredIdx = selFirst;
        }
        if (featuredIdx < 0) featuredIdx = 0;
        if (featuredIdx < eps.Count)
        {
            SetActiveSeasonHighlight(eps[featuredIdx].Season, scrollSeasonBar: true);
        }

        // Posiciona primeiro no episódio atual/temporada em andamento e hidrata a janela visível real
        // (evita enfileirar downloads da Temporada 1 na frente quando a série já abre na Temporada 3+)
        if (featuredIdx > 0)
        {
            epRow.ScrollToIndex(featuredIdx, animate: false);
        }
        HydrateEpisodeThumbsAround(featuredIdx);

        // Materializa progressivamente os episódios próximos em lotes minúsculos de 3 por frame na UI thread
        int bgStart = Math.Max(0, featuredIdx - 4);
        int bgEnd = Math.Min(eps.Count - 1, featuredIdx + 18);
        void ScheduleNextChunk(int cursor)
        {
            if (cursor > bgEnd || buildGen != _episodesBuildGen) return;
            UiThreadDispatcher.Post(() =>
            {
                if (buildGen != _episodesBuildGen) return;
                int built = 0;
                int c = cursor;
                while (c <= bgEnd && built < 3)
                {
                    if (!epMaterialized[c])
                    {
                        MaterializeEpisodeCard(c);
                        built++;
                    }
                    c++;
                }
                if (c <= bgEnd) ScheduleNextChunk(c);
            });
        }
        ScheduleNextChunk(bgStart);

        _hydrateEpisodesAction = () =>
        {
            int curIdx = epRow.FocusedIndex >= 0 ? epRow.FocusedIndex : featuredIdx;
            HydrateEpisodeThumbsAround(curIdx);
        };
        epRow.Scrolled += (idx, _) => HydrateEpisodeThumbsAround(idx);
        _sectionsList.AddEntry(section, sectionH, epCards.ToArray());
        return (seasonBtns, epCards, featuredIdx);
    }

    private List<View> BuildTrailersSection(MetaDetail meta, bool omitSectionHeader = false)
    {
        const float cardW = 344f;
        const float cardH = 194f;
        float sectionH = omitSectionHeader ? 242f : 270f;
        var section = new View
        {
            Size = new Size(NuvioThemeTokens.ViewportWidth, sectionH),
            BackgroundColor = Color.Transparent
        };

        int headerIdx = omitSectionHeader ? -1 : RegisterSectionHeader(section, "Trailers e prévias", unfocusedY: 14f, focusedY: 0f);

        var row = new NuvioScrollRow(
            NuvioThemeTokens.ViewportWidth,
            236f,
            itemWidth: cardW,
            gap: 24f,
            paddingLeft: 68f,
            paddingTop: omitSectionHeader ? 14f : 20f)
        {
            Position = new Position(0, omitSectionHeader ? 0f : 44f)
        };
        section.Add(row);

        var cards = new List<View>();
        var trailerBacking = NuvioThemeTokens.FromHex("#121216");
        foreach (var tr in meta.Trailers.Take(8))
        {
            var card = new NuvioFocusableCard(
                width: cardW,
                height: cardH,
                normalBackground: trailerBacking,
                focusedBackground: trailerBacking,
                focusRingColor: Color.Transparent,
                cornerRadius: NuvioUiComponents.CardCornerRadius,
                focusedScale: 1.08f,
                borderless: true,
                enableDepthShadow: true);
            NuvioUiComponents.ApplyRoundedCorners(card, NuvioUiComponents.CardCornerRadius);

            var img = new ImageView
            {
                Position = new Position(0, 0),
                Size = new Size(cardW, cardH),
                FittingMode = FittingModeType.ScaleToFill
            };
            NuvioUiComponents.ApplyRoundedCorners(img, NuvioUiComponents.CardCornerRadius);
            if (!string.IsNullOrWhiteSpace(tr.ThumbnailUrl))
            {
                _imageCache.LoadInto(
                    img,
                    tr.ThumbnailUrl,
                    isBackdrop: true,
                    desiredWidth: (int)cardW,
                    desiredHeight: (int)cardH,
                    lowResFallbackUrl: tr.FallbackThumbnailUrl);
            }
            card.Add(img);

            var trBlurImg = new ImageView
            {
                Position = new Position(0, 0),
                Size = new Size(cardW, cardH),
                FittingMode = FittingModeType.ScaleToFill,
                Opacity = 0f
            };
            NuvioUiComponents.ApplyRoundedCorners(trBlurImg, NuvioUiComponents.CardCornerRadius);
            card.Add(trBlurImg);
            img.ResourceReady += (_, _) =>
            {
                try
                {
                    var srcUrl = img.ResourceUrl;
                    if (!string.IsNullOrEmpty(srcUrl))
                    {
                        HomeCatalogView.ApplyContinueWatchingFrostBlur(img, trBlurImg, srcUrl);
                    }
                }
                catch { }
            };

            var trScrim = PlayerVisualHelper.CreateVerticalGradient(
                0f, 70f, cardW, cardH - 70f,
                NuvioThemeTokens.BottomRadius(NuvioUiComponents.CardCornerRadius),
                (0.00f, Color.Transparent),
                (0.42f, NuvioThemeTokens.FromHex("#16181E", 0.14f)),
                (0.74f, NuvioThemeTokens.FromHex("#14161C", 0.36f)),
                (1.00f, NuvioThemeTokens.FromHex("#12141A", 0.50f)));
            card.Add(trScrim);

            card.Add(new TextLabel
            {
                Position = new Position(14, 132),
                Size = new Size(cardW - 28f, 26),
                Text = tr.Name,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 19f,
                TextColor = Color.White,
                TextShadow = new TextShadow(new Color(0f, 0f, 0f, 0.34f), new Vector2(0f, 1f), 5f),
                Ellipsis = true
            });
            var langHint = tr.Language.Equals("pt", StringComparison.OrdinalIgnoreCase)
                ? "Português"
                : "Legendado PT";
            card.Add(new TextLabel
            {
                Position = new Position(14, 160),
                Size = new Size(cardW - 28f, 22),
                Text = $"▶  {tr.Type} · {langHint}",
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 15f,
                TextColor = new Color(1f, 1f, 1f, 0.84f),
                TextShadow = new TextShadow(new Color(0f, 0f, 0f, 0.30f), new Vector2(0f, 1f), 4f)
            });

            var capturedTrailer = tr;
            card.FocusGained += (_, _) => SetActiveSectionHeader(headerIdx);
            card.Activated += (_, _) => TrailerPlayRequested?.Invoke(meta, capturedTrailer);

            row.AddItem(card);
            cards.Add(card);
        }

        _sectionsList.AddEntry(section, sectionH, cards.ToArray());
        return cards;
    }

    private List<View> BuildRelatedSection(IReadOnlyList<CatalogItem> recs)
    {
        const float sectionH = 478f;
        var section = new View
        {
            Size = new Size(NuvioThemeTokens.ViewportWidth, sectionH),
            BackgroundColor = Color.Transparent
        };

        int headerIdx = RegisterSectionHeader(section, "Relacionados", unfocusedY: 14f, focusedY: 0f);

        var row = new NuvioScrollRow(NuvioThemeTokens.ViewportWidth, 428f, itemWidth: 252f, gap: 26f, paddingLeft: 68f, paddingTop: 24f)
        {
            Position = new Position(0, 44)
        };
        section.Add(row);

        var cards = new List<View>();
        foreach (var item in recs.Take(16))
        {
            var rec = item;
            var card = new NuvioFocusableCard(
                width: 252f,
                height: 374f,
                normalBackground: NuvioThemeTokens.Surface,
                focusedBackground: NuvioThemeTokens.Surface,
                focusRingColor: Color.Transparent,
                cornerRadius: NuvioUiComponents.CardCornerRadius,
                focusedScale: 1.10f,
                borderless: true,
                enableDepthShadow: true);
            NuvioUiComponents.ApplyRoundedCorners(card, NuvioUiComponents.CardCornerRadius);

            var img = new ImageView
            {
                Size = new Size(252f, 374f),
                FittingMode = FittingModeType.ScaleToFill
            };
            NuvioUiComponents.ApplyRoundedCorners(img, NuvioUiComponents.CardCornerRadius);
            if (!string.IsNullOrWhiteSpace(rec.Poster))
            {
                _imageCache.LoadInto(img, rec.Poster, isBackdrop: false);
            }
            card.Add(img);

            card.FocusGained += (_, _) => SetActiveSectionHeader(headerIdx);
            card.Activated += (_, _) => RecommendationActivated?.Invoke(rec);
            row.AddItem(card);
            cards.Add(card);
        }

        _sectionsList.AddEntry(section, sectionH, cards.ToArray());
        return cards;
    }

    private List<View> BuildCastSection(MetaDetail meta)
    {
        var members = meta.CastMembers.Count > 0
            ? meta.CastMembers
            : meta.Cast.Select(name => new CastMemberItem { Name = name }).ToList();

        if (!string.IsNullOrWhiteSpace(meta.Director) && !members.Any(m => m.Name.Equals(meta.Director, StringComparison.OrdinalIgnoreCase)))
        {
            members = members.Append(new CastMemberItem { Name = meta.Director!, Character = "Direção" }).ToList();
        }

        if (members.Count == 0) return new List<View>();

        const float sectionH = 416f;
        var section = new View
        {
            Size = new Size(NuvioThemeTokens.ViewportWidth, sectionH),
            BackgroundColor = Color.Transparent
        };

        int headerIdx = RegisterSectionHeader(section, "Elenco e equipe", unfocusedY: 14f, focusedY: 0f);

        var row = new NuvioScrollRow(NuvioThemeTokens.ViewportWidth, 372f, itemWidth: 232f, gap: 36f, paddingLeft: 68f, paddingTop: 28f)
        {
            Position = new Position(0, 44)
        };
        section.Add(row);

        // Strict Nuvio TV surface palette for cast fallbacks + REAL circular rounded photo ImageView!
        Color[] palette = { NuvioThemeTokens.Surface, NuvioThemeTokens.Secondary, NuvioThemeTokens.Border };
        var cards = new List<View>();
        // Tipografia translúcida em vidro fosco idêntica à descrição do destaque (sem caixa atrás):
        // nome do ator mais branco e nome do personagem voltado ao cinza abaixo
        var unfocusedNameColor = new Color(0.96f, 0.97f, 0.99f, 0.90f);
        var unfocusedRoleColor = new Color(0.72f, 0.75f, 0.80f, 0.76f);
        var focusedRoleColor = new Color(0.80f, 0.83f, 0.88f, 0.88f);
        var frostTextShadow = new TextShadow(new Color(0f, 0f, 0f, 0.30f), new Vector2(0f, 1.5f), 6f);

        for (int i = 0; i < Math.Min(14, members.Count); i++)
        {
            var m = members[i];
            var holder = new NuvioFocusableCard(
                width: 232f,
                height: 308f,
                normalBackground: Color.Transparent,
                focusedBackground: Color.Transparent,
                focusRingColor: Color.Transparent,
                cornerRadius: 24f,
                focusedScale: 1.15f,
                borderless: true);

            // Exact Nuvio TV 216x216 Circular Portrait with real circular photo masking + depth shadow!
            var circle = new View
            {
                Position = new Position(8, 4),
                Size = new Size(216f, 216f),
                BackgroundColor = palette[i % palette.Length],
                CornerRadius = NuvioThemeTokens.UniformRadius(108f),
                CornerRadiusPolicy = VisualTransformPolicyType.Absolute,
                BorderlineWidth = 0f
            };

            var initials = BuildInitials(m.Name);
            circle.Add(new TextLabel
            {
                Size = new Size(216, 216),
                Text = initials,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 54f,
                TextColor = NuvioThemeTokens.TextPrimary,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });

            if (!string.IsNullOrWhiteSpace(m.ProfileUrl))
            {
                var photo = new ImageView
                {
                    Size = new Size(216f, 216f),
                    FittingMode = FittingModeType.ScaleToFill,
                    CornerRadius = NuvioThemeTokens.UniformRadius(108f),
                    CornerRadiusPolicy = VisualTransformPolicyType.Absolute
                };
                _imageCache.LoadInto(photo, m.ProfileUrl, isBackdrop: false);
                circle.Add(photo);
            }
            holder.Add(circle);

            var castNameLbl = new TextLabel
            {
                Position = new Position(4, 232),
                Size = new Size(224, 30),
                Text = m.Name,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 21f,
                TextColor = unfocusedNameColor,
                TextShadow = frostTextShadow,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Ellipsis = true
            };
            NuvioUiComponents.ApplyFontWeight(castNameLbl, "extraBold");
            holder.Add(castNameLbl);

            TextLabel? castRoleLbl = null;
            if (!string.IsNullOrWhiteSpace(m.Character))
            {
                castRoleLbl = new TextLabel
                {
                    Position = new Position(4, 264),
                    Size = new Size(224, 26),
                    Text = m.Character!,
                    FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                    PixelSize = 17f,
                    TextColor = unfocusedRoleColor,
                    TextShadow = frostTextShadow,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Ellipsis = true
                };
                NuvioUiComponents.ApplyFontWeight(castRoleLbl, "extraBold");
                holder.Add(castRoleLbl);
            }

            var capturedMember = m;
            holder.FocusGained += (_, _) =>
            {
                SetActiveSectionHeader(headerIdx);
                castNameLbl.TextColor = Color.White;
                if (castRoleLbl is not null) castRoleLbl.TextColor = focusedRoleColor;
            };
            holder.FocusLost += (_, _) =>
            {
                castNameLbl.TextColor = unfocusedNameColor;
                if (castRoleLbl is not null) castRoleLbl.TextColor = unfocusedRoleColor;
            };
            holder.Activated += (_, _) => CastMemberActivated?.Invoke(capturedMember);
            row.AddItem(holder);
            cards.Add(holder);
        }

        _sectionsList.AddEntry(section, sectionH, cards.ToArray());
        return cards;
    }

    private List<View> BuildHowToWatchSection(MetaDetail meta, bool isSeries, EpisodeItem? featuredEp)
    {
        const float sectionH = 220f;
        var section = new View
        {
            Size = new Size(NuvioThemeTokens.ViewportWidth, sectionH),
            BackgroundColor = Color.Transparent
        };

        int headerIdx = RegisterSectionHeader(section, "Como assistir", unfocusedY: 14f, focusedY: 0f);

        var watchCard = new NuvioFocusableCard(
            width: 460f,
            height: 126f,
            normalBackground: NuvioThemeTokens.FromHex("#1C1C1E", 0.80f),
            focusedBackground: Color.White,
            focusRingColor: Color.Transparent,
            cornerRadius: 26f,
            focusedScale: 1.04f,
            borderless: true,
            enableDepthShadow: true)
        {
            Position = new Position(68, 56)
        };

        var brandBox = new View
        {
            Position = new Position(18, 20),
            Size = new Size(146, 86),
            BackgroundColor = NuvioThemeTokens.FromHex("#101622"),
            CornerRadius = NuvioThemeTokens.UniformRadius(18f)
        };
        brandBox.Add(new TextLabel
        {
            Size = new Size(146, 86),
            Text = "NUVIO",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 26f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        });
        watchCard.Add(brandBox);

        var titleLbl = new TextLabel
        {
            Position = new Position(184, 24),
            Size = new Size(256, 30),
            Text = L.T("common.play"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 23f,
            TextColor = Color.White
        };
        var sub1 = new TextLabel
        {
            Position = new Position(184, 56),
            Size = new Size(256, 24),
            Text = L.T("detail.choose_source"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 17f,
            TextColor = new Color(1f, 1f, 1f, 0.78f),
            Ellipsis = true
        };
        var seasons = meta.Videos.Select(v => v.Season).Where(s => s > 0).Distinct().OrderBy(s => s).ToList();
        var movieMetaParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(meta.ReleaseInfo)) movieMetaParts.Add(meta.ReleaseInfo!);
        if (!string.IsNullOrWhiteSpace(meta.Runtime)) movieMetaParts.Add(meta.Runtime!);
        if (!string.IsNullOrWhiteSpace(meta.ImdbRating)) movieMetaParts.Add($"★ {meta.ImdbRating}");
        var sub2Text = isSeries && seasons.Count > 0
            ? (seasons.Count == 1 ? "Temporada 1" : $"Temporadas {seasons[0]}–{seasons[^1]}")
            : (movieMetaParts.Count > 0 ? string.Join(" · ", movieMetaParts) : "Ver fontes disponíveis");
        var sub2 = new TextLabel
        {
            Position = new Position(184, 82),
            Size = new Size(256, 24),
            Text = sub2Text,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 16f,
            TextColor = new Color(1f, 1f, 1f, 0.64f),
            Ellipsis = true
        };
        watchCard.Add(titleLbl);
        watchCard.Add(sub1);
        watchCard.Add(sub2);

        watchCard.FocusGained += (_, _) =>
        {
            SetActiveSectionHeader(headerIdx);
            titleLbl.TextColor = Color.Black;
            sub1.TextColor = new Color(0f, 0f, 0f, 0.76f);
            sub2.TextColor = new Color(0f, 0f, 0f, 0.62f);
        };
        watchCard.FocusLost += (_, _) =>
        {
            titleLbl.TextColor = Color.White;
            sub1.TextColor = new Color(1f, 1f, 1f, 0.78f);
            sub2.TextColor = new Color(1f, 1f, 1f, 0.64f);
        };
        watchCard.Activated += (_, _) =>
        {
            if (isSeries && featuredEp is not null) PlayEpisodeRequested?.Invoke(meta, featuredEp);
            else PlayMovieRequested?.Invoke(meta);
        };
        section.Add(watchCard);

        _sectionsList.AddEntry(section, sectionH, watchCard);
        return new List<View> { watchCard };
    }

    private int RegisterSectionHeader(View section, string title, float unfocusedY, float focusedY)
    {
        var lbl = NuvioUiComponents.CreateSectionHeader(title, x: 68f, y: unfocusedY, width: 900f, pixelSize: 32f);
        section.Add(lbl);
        int idx = _sectionHeaders.Count;
        _sectionHeaders.Add(new SectionHeaderState(lbl, unfocusedY, focusedY));
        return idx;
    }

    private void SetActiveSectionHeader(int idx)
    {
        if (_activeSectionHeaderIdx == idx) return;
        if (_activeSectionHeaderIdx >= 0 && _activeSectionHeaderIdx < _sectionHeaders.Count)
        {
            var prev = _sectionHeaders[_activeSectionHeaderIdx];
            NuvioUiComponents.AnimateSectionHeaderFocus(prev.Label, isFocused: false, prev.UnfocusedY, prev.FocusedY, ref prev.Anim);
        }
        _activeSectionHeaderIdx = idx;
        if (idx >= 0 && idx < _sectionHeaders.Count)
        {
            var cur = _sectionHeaders[idx];
            NuvioUiComponents.AnimateSectionHeaderFocus(cur.Label, isFocused: true, cur.UnfocusedY, cur.FocusedY, ref cur.Anim);
        }
    }

    public void ApplyEpisodeRatingsInPlace(MetaDetail updatedMeta)
    {
        if (_currentMeta is null || !string.Equals(_currentMeta.Id, updatedMeta.Id, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        _currentMeta = updatedMeta;
        if (_episodeFooterTargets.Count == 0 || updatedMeta.Videos.Count == 0)
        {
            return;
        }

        foreach (var ep in updatedMeta.Videos)
        {
            if (string.IsNullOrWhiteSpace(ep.Rating)) continue;
            if (!_episodeFooterTargets.TryGetValue((ep.Season, ep.Episode), out var target)) continue;

            var parts = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(target.Released))
            {
                parts.Add(FormatShortDate(target.Released!));
            }
            parts.Add($"★ {ep.Rating}");
            target.Label.Text = string.Join(" · ", parts) + (target.HasCert ? " ·" : string.Empty);
        }
    }

    private static int EstimateWrappedLineCount(string text, int maxCharsPerLine)
    {
        if (string.IsNullOrWhiteSpace(text) || maxCharsPerLine <= 0) return 1;
        int totalLines = 0;
        foreach (var rawParagraph in text.Replace("\r", string.Empty).Split('\n'))
        {
            var words = rawParagraph.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0)
            {
                totalLines += 1;
                continue;
            }
            int lines = 1;
            int curLen = 0;
            foreach (var w in words)
            {
                if (curLen == 0)
                {
                    curLen = w.Length;
                }
                else if (curLen + 1 + w.Length <= maxCharsPerLine)
                {
                    curLen += 1 + w.Length;
                }
                else
                {
                    lines++;
                    curLen = w.Length;
                }
            }
            totalLines += lines;
        }
        return Math.Max(1, totalLines);
    }

    private static string? BuildHeroEyebrowText(MetaDetail meta, bool isSeries)
    {
        var today = DateTime.Today;
        if (isSeries && meta.Videos.Count > 0)
        {
            DateTime? nextUpcoming = null;
            DateTime? latestAired = null;
            foreach (var ep in meta.Videos)
            {
                if (ep.Season <= 0) continue;
                if (!TryParseIsoDate(ep.Released, out var dt)) continue;
                var d = dt.Date;
                if (d >= today)
                {
                    if (nextUpcoming is null || d < nextUpcoming.Value) nextUpcoming = d;
                }
                else
                {
                    if (latestAired is null || d > latestAired.Value) latestAired = d;
                }
            }

            if (nextUpcoming is not null)
            {
                var diff = (nextUpcoming.Value - today).TotalDays;
                if (diff <= 7)
                {
                    return $"Novo episódio: {GetPortugueseWeekday(nextUpcoming.Value.DayOfWeek)}";
                }
                return $"Novo episódio: {nextUpcoming.Value:dd/MM}";
            }

            if (latestAired is not null && (today - latestAired.Value).TotalDays <= 14)
            {
                return "Novo episódio";
            }
        }

        if (TryParseIsoDate(meta.ReleaseInfo, out var relDate))
        {
            var rd = relDate.Date;
            if (rd > today)
            {
                return $"Disponível em {rd:dd/MM/yyyy}";
            }
            if ((today - rd).TotalDays <= 30)
            {
                return "Novo";
            }
        }

        return null;
    }

    private static bool TryParseIsoDate(string? raw, out DateTime result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(raw) || raw.Trim().Length < 8) return false;
        return DateTime.TryParse(raw.Trim(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeLocal, out result);
    }

    private static string GetPortugueseWeekday(DayOfWeek day) => day switch
    {
        DayOfWeek.Monday => "segunda",
        DayOfWeek.Tuesday => "terça",
        DayOfWeek.Wednesday => "quarta",
        DayOfWeek.Thursday => "quinta",
        DayOfWeek.Friday => "sexta",
        DayOfWeek.Saturday => "sábado",
        DayOfWeek.Sunday => "domingo",
        _ => string.Empty
    };

    public EpisodeItem? GetFeaturedEpisode() => _currentMeta is not null ? PickFeaturedEpisode(_currentMeta) : null;

    private EpisodeItem? PickFeaturedEpisode(MetaDetail meta)
    {
        if (meta.Videos.Count == 0) return null;
        var ordered = meta.Videos
            .Where(v => v.Season > 0)
            .OrderBy(v => v.Season)
            .ThenBy(v => v.Episode)
            .ToList();
        if (ordered.Count == 0) ordered = meta.Videos.OrderBy(v => v.Season).ThenBy(v => v.Episode).ToList();
        var contentId = !string.IsNullOrWhiteSpace(meta.ImdbId) ? meta.ImdbId! : meta.Id;

        // Regra igual ao Nuvio Android (nextUpFromFurthestEpisode + applyRewatchRunPositions):
        // 1. Encontra o episódio concluído mais avançado da série E também o concluído MAIS RECENTE.
        //    Se o usuário está REASSISTINDO uma série já concluída (episódio anterior concluído com timestamp
        //    estritamente mais novo que o episódio mais avançado), a semente efetiva passa a ser o episódio reassistido!
        int furthestCompletedIdx = -1;
        long furthestCompletedTs = -1;
        int recentCompletedIdx = -1;
        long recentCompletedTs = -1;
        int bestInProgressIdx = -1;
        long bestInProgressTs = -1;

        for (int i = 0; i < ordered.Count; i++)
        {
            var ep = ordered[i];
            var key = WatchProgressEntry.BuildProgressKey(contentId, ep.Season, ep.Episode);
            var altKey = WatchProgressEntry.BuildProgressKey(meta.Id, ep.Season, ep.Episode);
            if (!_progressMap.TryGetValue(key, out var p) && !string.Equals(altKey, key, StringComparison.OrdinalIgnoreCase))
            {
                _progressMap.TryGetValue(altKey, out p);
            }

            var watchedKey = $"{meta.Id}:{ep.Season}:{ep.Episode}";
            bool completed = _watchedEpisodeKeys.Contains(watchedKey) ||
                             (p?.IsCompleted == true);
            if (completed)
            {
                long ts = p is { IsCompleted: true } ? p.LastWatchedMs : -1;
                if (_watchedEpisodeTimestamps.TryGetValue(watchedKey, out var wTs) && wTs > ts)
                {
                    ts = wTs;
                }
                furthestCompletedIdx = i;
                furthestCompletedTs = ts;
                if (ts > recentCompletedTs || (ts == recentCompletedTs && i > recentCompletedIdx))
                {
                    recentCompletedTs = ts;
                    recentCompletedIdx = i;
                }
            }
            else if (p is { IsCompleted: false, PositionMs: > 5_000 })
            {
                if (p.LastWatchedMs >= bestInProgressTs)
                {
                    bestInProgressTs = p.LastWatchedMs;
                    bestInProgressIdx = i;
                }
            }
        }

        bool isActiveRewatch = recentCompletedIdx >= 0 &&
                               furthestCompletedIdx >= 0 &&
                               recentCompletedIdx < furthestCompletedIdx &&
                               recentCompletedTs > furthestCompletedTs;
        int effectiveCompletedIdx = isActiveRewatch ? recentCompletedIdx : furthestCompletedIdx;
        long effectiveCompletedTs = isActiveRewatch ? recentCompletedTs : furthestCompletedTs;

        // 2. Episódio em andamento só vence se for igual/posterior ao episódio concluído efetivo
        //    OU se tiver sido reproduzido MAIS RECENTEMENTE que ele.
        if (bestInProgressIdx >= 0 &&
            (effectiveCompletedIdx < 0 || bestInProgressIdx >= effectiveCompletedIdx || (effectiveCompletedTs >= 0 && bestInProgressTs > effectiveCompletedTs)))
        {
            return ordered[bestInProgressIdx];
        }

        // 3. Próximo episódio lançado após o episódio concluído efetivo (NextUp / Rewatch NextUp)
        if (effectiveCompletedIdx >= 0)
        {
            for (int i = effectiveCompletedIdx + 1; i < ordered.Count; i++)
            {
                if (ordered[i].IsReleased) return ordered[i];
            }
        }

        // 4. Fallback: primeiro episódio lançado não assistido, ou último lançado
        for (int i = 0; i < ordered.Count; i++)
        {
            var ep = ordered[i];
            if (!ep.IsReleased) continue;
            var key = WatchProgressEntry.BuildProgressKey(contentId, ep.Season, ep.Episode);
            bool completed = _watchedEpisodeKeys.Contains($"{meta.Id}:{ep.Season}:{ep.Episode}") ||
                             (_progressMap.TryGetValue(key, out var p) && p.IsCompleted);
            if (!completed) return ep;
        }

        return ordered.LastOrDefault(e => e.IsReleased) ?? ordered[0];
    }

    private static string FormatEpisodeDuration(int totalMinutes)
    {
        if (totalMinutes <= 0) return string.Empty;
        int h = totalMinutes / 60;
        int m = totalMinutes % 60;
        if (h > 0 && m > 0) return $"{h} h e {m} min";
        if (h > 0) return $"{h} h";
        return $"{m} min";
    }

    private static string FormatShortDate(string raw)
    {
        if (DateTime.TryParse(raw, out var dt))
            return dt.ToString("dd/MM/yyyy");
        return raw.Length > 12 ? raw[..10] : raw;
    }

    private static string BuildInitials(string name)
    {
        var parts = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2) return $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[^1][0])}";
        return name.Length >= 2 ? name[..2].ToUpperInvariant() : name.ToUpperInvariant();
    }
}

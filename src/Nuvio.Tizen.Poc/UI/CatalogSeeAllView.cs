using Nuvio.Tizen.Core.Localization;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Poc.Theme;
using Nuvio.Tizen.Poc.UI.Player;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Nuvio TV-style "Ver Todos" full catalog grid view using the exact same poster cards as HomeCatalogView
/// (vertical 262x393 in 6 centered columns with adaptive frosted thematic scrim and extraBold frosted typography),
/// with optimized incremental infinite scroll and bounded lazy row hydration/release for Tizen TV RAM.
/// </summary>
public sealed class CatalogSeeAllView : View
{
    private const float PaddingLeft = 88f;
    private const int Columns = 6;
    private const float CardW = 262f;
    private const float CardH = 393f;
    private const float GapX = 34f;
    private const float PadTop = 24f;
    private const float RowHeight = CardH + PadTop + 34f;
    private const int ImgW = (int)CardW;
    private const int ImgH = (int)CardH;
    private const int LogoW = 218;
    private const int LogoH = 62;

    private readonly PosterImageCache _imageCache;
    private readonly TextLabel _titleLabel;
    private readonly TextLabel _countLabel;
    private readonly NuvioVerticalList _gridList;
    private readonly View _loadingPill;
    private readonly TextLabel _loadingPillLabel;

    private sealed class ThematicCardState
    {
        public View BottomScrim { get; }
        public TextLabel CategoryLabel { get; }
        public Color UnfocusedTextColor { get; set; } = new Color(0.92f, 0.94f, 0.97f, 0.84f);
        public Color FocusedTextColor { get; set; } = new Color(1f, 1f, 1f, 0.98f);
        public bool IsFocused { get; set; }
        public string? CurrentAccentUrl { get; set; }

        public ThematicCardState(View bottomScrim, TextLabel categoryLabel)
        {
            BottomScrim = bottomScrim;
            CategoryLabel = categoryLabel;
        }
    }

    private sealed record SeeAllCardRef(
        int RowIdx,
        ImageView PosterImg,
        ImageView LogoImg,
        TextLabel FallbackTitleLbl,
        TextLabel CategoryLbl,
        ThematicCardState ThematicState);

    private sealed record RowImageTarget(
        ImageView Img,
        string? Url,
        int W,
        int H,
        bool FadeIn,
        ThematicCardState? ThematicState);

    private readonly List<View> _rowContainers = new();
    private readonly List<List<NuvioFocusableCard>> _gridCards = new();
    private readonly List<List<RowImageTarget>> _rowImageTargets = new();
    private readonly Dictionary<string, List<SeeAllCardRef>> _cardRefsById = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<int> _hydratedRows = new();

    private CatalogRowData? _currentRow;
    private int _renderedItemCount;
    private int _lastFocusedRow = -1;
    private int _lastFocusedCol = -1;
    private bool _loadingMore;

    public bool TmdbArtworkEnabled { get; set; } = true;

#pragma warning disable CS0067
    public event Action? BackRequested;
#pragma warning restore CS0067
    public event Action<CatalogItem>? ItemActivated;
    public event Action<CatalogItem>? ItemLongPressed;
    public event Action<CatalogRowData>? LoadMoreRequested;

    public CatalogSeeAllView(PosterImageCache imageCache)
    {
        _imageCache = imageCache;
        Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight);
        Position = new Position(0, 0);
        BackgroundColor = NuvioThemeTokens.SlateBackground;
        ClippingMode = ClippingModeType.ClipToBoundingBox;

        _titleLabel = new TextLabel
        {
            Position = new Position(PaddingLeft, 40f),
            Size = new Size(1400f, 54f),
            Text = "Catálogo",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 40f,
            TextColor = Color.White,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(_titleLabel, "bold");
        Add(_titleLabel);

        _countLabel = new TextLabel
        {
            Position = new Position(NuvioThemeTokens.ViewportWidth - 360f, 48f),
            Size = new Size(272f, 40f),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 21f,
            TextColor = new Color(1f, 1f, 1f, 0.56f),
            HorizontalAlignment = HorizontalAlignment.End,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(_countLabel, "medium");
        Add(_countLabel);

        _gridList = new NuvioVerticalList(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight - 122f, gap: 18f)
        {
            Position = new Position(0, 118f)
        };
        Add(_gridList);

        _loadingPill = new View
        {
            Position = new Position((NuvioThemeTokens.ViewportWidth - 310f) / 2f, NuvioThemeTokens.ViewportHeight - 74f),
            Size = new Size(310f, 48f),
            BackgroundColor = new Color(0.08f, 0.09f, 0.12f, 0.86f),
            CornerRadius = NuvioThemeTokens.UniformRadius(24f)
        };
        _loadingPillLabel = new TextLabel
        {
            Position = new Position(0, 0),
            Size = new Size(310f, 48f),
            Text = L.T("common.loading"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 20f,
            TextColor = new Color(0.94f, 0.96f, 1f, 0.92f),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(_loadingPillLabel, "semibold");
        _loadingPill.Add(_loadingPillLabel);
        _loadingPill.Hide();
        Add(_loadingPill);
    }

    public void BindCatalog(CatalogRowData row)
    {
        _currentRow = row;
        _loadingMore = false;
        SetLoadingIndicatorVisible(false);
        _lastFocusedRow = 0;
        _lastFocusedCol = 0;
        UpdateHeader(row);
        RebuildGrid(focusFirst: true, preserveScroll: false);
    }

    public void RefreshCatalog(CatalogRowData updatedRow)
    {
        bool sameCatalog = _currentRow is not null &&
            string.Equals(_currentRow.Key, updatedRow.Key, StringComparison.OrdinalIgnoreCase);

        _currentRow = updatedRow;
        _loadingMore = false;
        SetLoadingIndicatorVisible(false);
        UpdateHeader(updatedRow);

        if (sameCatalog && _renderedItemCount > 0 && updatedRow.Items.Count >= _renderedItemCount)
        {
            if (updatedRow.Items.Count > _renderedItemCount)
            {
                AppendItemsIncremental(updatedRow.Items, _renderedItemCount);
                HydrateAroundRow(Math.Max(0, _lastFocusedRow));
            }
            return;
        }

        RebuildGrid(focusFirst: false, preserveScroll: true);
    }

    public void NotifyLoadMoreFinished(bool hasMore)
    {
        _loadingMore = false;
        SetLoadingIndicatorVisible(false);
        if (_currentRow is not null && _currentRow.HasMore != hasMore)
        {
            _currentRow = _currentRow with { HasMore = hasMore };
        }
    }

    public View GetPrimaryFocusView() =>
        _gridCards.Count > 0 && _gridCards[0].Count > 0 ? _gridCards[0][0] : _gridList;

    public View GetResumeFocusView()
    {
        if (_lastFocusedRow >= 0 && _lastFocusedRow < _gridCards.Count)
        {
            var row = _gridCards[_lastFocusedRow];
            if (row.Count > 0)
            {
                int col = Math.Clamp(Math.Max(0, _lastFocusedCol), 0, row.Count - 1);
                if (row[col].GetParent() is not null) return row[col];
            }
        }
        return GetPrimaryFocusView();
    }

    private void UpdateHeader(CatalogRowData row)
    {
        _titleLabel.Text = row.Title;
        _countLabel.Text = row.Items.Count == 1 ? "1 título" : $"{row.Items.Count} títulos";
    }

    private void SetLoadingIndicatorVisible(bool visible)
    {
        if (visible)
        {
            _loadingPillLabel.Text = L.T("common.loading");
            _loadingPill.Show();
            _loadingPill.RaiseToTop();
        }
        else
        {
            _loadingPill.Hide();
        }
    }

    private void RebuildGrid(bool focusFirst, bool preserveScroll)
    {
        foreach (var targets in _rowImageTargets)
        {
            foreach (var target in targets)
            {
                _imageCache.ReleaseFrom(target.Img);
            }
        }

        _gridList.ClearEntries();
        _rowContainers.Clear();
        _gridCards.Clear();
        _rowImageTargets.Clear();
        _cardRefsById.Clear();
        _hydratedRows.Clear();
        _renderedItemCount = 0;

        if (_currentRow is null || _currentRow.Items.Count == 0) return;

        AppendItemsIncremental(_currentRow.Items, startIndex: 0);

        int hydrateCenter = 0;
        if (preserveScroll && _lastFocusedRow >= 0 && _gridCards.Count > 0)
        {
            int r = Math.Clamp(_lastFocusedRow, 0, _gridCards.Count - 1);
            int c = Math.Clamp(Math.Max(0, _lastFocusedCol), 0, _gridCards[r].Count - 1);
            _lastFocusedRow = r;
            _lastFocusedCol = c;
            hydrateCenter = r;
            _gridList.ScrollToIndex(r, animate: false);
            if (Visibility)
            {
                FocusManager.Instance.SetCurrentFocusView(_gridCards[r][c]);
            }
        }
        else if (focusFirst)
        {
            _gridList.ScrollToIndex(0, animate: false);
            FocusManager.Instance.SetCurrentFocusView(GetPrimaryFocusView());
        }

        HydrateAroundRow(hydrateCenter);
        MaybeTriggerInfiniteLoad(hydrateCenter);
    }

    private void AppendItemsIncremental(IReadOnlyList<CatalogItem> allItems, int startIndex)
    {
        if (startIndex >= allItems.Count) return;

        int firstTouchedRow = _gridCards.Count > 0 ? _gridCards.Count - 1 : 0;
        int cursor = startIndex;

        // 1. Se a última linha existente estiver incompleta (< 6 cards), completa-a no lugar sem reconstruir a lista
        if (_gridCards.Count > 0 && _gridCards[^1].Count < Columns)
        {
            int lastRowIdx = _gridCards.Count - 1;
            var rowContainer = _rowContainers[lastRowIdx];
            var rowCards = _gridCards[lastRowIdx];
            var rowTargets = _rowImageTargets[lastRowIdx];
            var newlyAddedToLastRow = new List<View>();
            bool rowAlreadyHydrated = _hydratedRows.Contains(lastRowIdx);

            while (cursor < allItems.Count && rowCards.Count < Columns)
            {
                int colIdx = rowCards.Count;
                var item = allItems[cursor++];
                var (card, posterTarget, logoTarget) = BuildCardInRow(item, lastRowIdx, colIdx);
                rowContainer.Add(card);
                rowCards.Add(card);
                rowTargets.Add(posterTarget);
                rowTargets.Add(logoTarget);
                newlyAddedToLastRow.Add(card);

                if (rowAlreadyHydrated)
                {
                    HydrateTarget(posterTarget);
                    HydrateTarget(logoTarget);
                }
            }

            if (newlyAddedToLastRow.Count > 0)
            {
                _gridList.ObserveEntryFocusChildren(lastRowIdx, newlyAddedToLastRow);
            }
        }

        // 2. Cria apenas as novas linhas necessárias a partir de cursor
        while (cursor < allItems.Count)
        {
            int rowIdx = _gridCards.Count;
            int take = Math.Min(Columns, allItems.Count - cursor);
            var rowContainer = new View
            {
                Position = new Position(0, 0),
                Size = new Size(NuvioThemeTokens.ViewportWidth, RowHeight),
                BackgroundColor = Color.Transparent
            };

            var rowCards = new List<NuvioFocusableCard>(take);
            var rowTargets = new List<RowImageTarget>(take * 2);

            for (int c = 0; c < take; c++)
            {
                var item = allItems[cursor++];
                var (card, posterTarget, logoTarget) = BuildCardInRow(item, rowIdx, c);
                rowContainer.Add(card);
                rowCards.Add(card);
                rowTargets.Add(posterTarget);
                rowTargets.Add(logoTarget);
            }

            _rowContainers.Add(rowContainer);
            _gridCards.Add(rowCards);
            _rowImageTargets.Add(rowTargets);
            _gridList.AddEntry(rowContainer, RowHeight, rowCards.Cast<View>().ToArray());
        }

        _renderedItemCount = allItems.Count;

        // 3. Atualiza vizinhos de foco apenas da linha de fronteira em diante (O(novos itens))
        int wireStart = Math.Max(0, firstTouchedRow - 1);
        for (int r = wireStart; r < _gridCards.Count; r++)
        {
            var row = _gridCards[r];
            for (int c = 0; c < row.Count; c++)
            {
                row[c].LeftFocusableView = c > 0 ? row[c - 1] : null;
                row[c].RightFocusableView = c + 1 < row.Count ? row[c + 1] : null;
                row[c].UpFocusableView = r > 0 ? _gridCards[r - 1][Math.Min(c, _gridCards[r - 1].Count - 1)] : row[c];
                row[c].DownFocusableView = r + 1 < _gridCards.Count
                    ? _gridCards[r + 1][Math.Min(c, _gridCards[r + 1].Count - 1)]
                    : null;
            }
        }
    }

    private (NuvioFocusableCard Card, RowImageTarget PosterTarget, RowImageTarget LogoTarget) BuildCardInRow(
        CatalogItem item,
        int rowIdx,
        int colIdx)
    {
        var (card, img, logoImg, thematicState) = CreateHomeStylePosterCard(item, rowIdx);
        card.Position = new Position(PaddingLeft + colIdx * (CardW + GapX), PadTop);

        card.FocusGained += (_, _) =>
        {
            _lastFocusedRow = rowIdx;
            _lastFocusedCol = colIdx;
            HydrateAroundRow(rowIdx);
            MaybeTriggerInfiniteLoad(rowIdx);
        };

        card.KeyEvent += (_, e) =>
        {
            if (e.Key.State == Key.StateType.Down &&
                string.Equals(e.Key.KeyPressedName, "Down", StringComparison.OrdinalIgnoreCase) &&
                rowIdx >= _gridCards.Count - 1)
            {
                MaybeTriggerInfiniteLoad(rowIdx);
            }
            return false;
        };

        var artUrl = (item.HasCleanTextlessPoster || !TmdbArtworkEnabled) && !item.IsLandscapePoster ? item.Poster : null;
        var posterTarget = new RowImageTarget(img, artUrl, ImgW, ImgH, FadeIn: true, thematicState);
        var logoUrl = item.HasCleanTextlessPoster && !string.IsNullOrWhiteSpace(item.Logo) ? item.Logo : null;
        var logoTarget = new RowImageTarget(logoImg, logoUrl, LogoW, LogoH, FadeIn: false, ThematicState: null);
        return (card, posterTarget, logoTarget);
    }

    private void MaybeTriggerInfiniteLoad(int focusedRow)
    {
        if (_loadingMore || _currentRow is null) return;
        if (!_currentRow.SupportsSkip || !_currentRow.HasMore) return;
        if (_gridCards.Count == 0) return;

        // Dispara antecipadamente ao chegar nas últimas 2 fileiras para rolagem infinita contínua
        if (focusedRow >= _gridCards.Count - 2)
        {
            _loadingMore = true;
            SetLoadingIndicatorVisible(true);
            LoadMoreRequested?.Invoke(_currentRow);
        }
    }

    private void HydrateTarget(RowImageTarget target)
    {
        if (string.IsNullOrWhiteSpace(target.Url)) return;
        _imageCache.LoadInto(
            target.Img,
            target.Url,
            isBackdrop: false,
            desiredWidth: target.W,
            desiredHeight: target.H,
            fadeInOnLoad: target.FadeIn);

        if (target.ThematicState is not null)
        {
            ApplyThematicCardTheme(target.ThematicState, target.Url);
        }
    }

    private void HydrateAroundRow(int centerRow)
    {
        if (_rowImageTargets.Count == 0) return;
        int minRow = Math.Max(0, centerRow - 2);
        int maxRow = Math.Min(_rowImageTargets.Count - 1, centerRow + 3);

        for (int r = minRow; r <= maxRow; r++)
        {
            if (!_hydratedRows.Add(r)) continue;
            foreach (var target in _rowImageTargets[r])
            {
                HydrateTarget(target);
            }
        }

        // Libera texturas fora da janela ativa para manter o uso de RAM/VRAM estável em listas infinitas
        var toRelease = _hydratedRows.Where(r => r < centerRow - 4 || r > centerRow + 5).ToList();
        foreach (int r in toRelease)
        {
            _hydratedRows.Remove(r);
            foreach (var target in _rowImageTargets[r])
            {
                _imageCache.ReleaseFrom(target.Img);
            }
        }
    }

    public void ApplyEnrichedItemsInPlace(IReadOnlyDictionary<string, CatalogItem> enrichedById)
    {
        if (enrichedById.Count == 0 || _cardRefsById.Count == 0) return;

        foreach (var (id, updated) in enrichedById)
        {
            if (!_cardRefsById.TryGetValue(id, out var refs)) continue;
            foreach (var r in refs)
            {
                bool rowHydrated = _hydratedRows.Contains(r.RowIdx);
                var artUrl = updated.IsLandscapePoster ? null : updated.Poster;
                if (!string.IsNullOrWhiteSpace(artUrl))
                {
                    UpdateRowTarget(r.RowIdx, r.PosterImg, artUrl, ImgW, ImgH);
                    if (rowHydrated)
                    {
                        _imageCache.LoadInto(r.PosterImg, artUrl, isBackdrop: false, desiredWidth: ImgW, desiredHeight: ImgH, fadeInOnLoad: true);
                        ApplyThematicCardTheme(r.ThematicState, artUrl);
                    }
                }

                if (updated.HasCleanTextlessPoster)
                {
                    if (!string.IsNullOrWhiteSpace(updated.Logo))
                    {
                        r.FallbackTitleLbl.Hide();
                        r.LogoImg.Show();
                        r.LogoImg.RaiseToTop();
                        UpdateRowTarget(r.RowIdx, r.LogoImg, updated.Logo, LogoW, LogoH);
                        if (rowHydrated)
                        {
                            _imageCache.LoadInto(r.LogoImg, updated.Logo, isBackdrop: false, desiredWidth: LogoW, desiredHeight: LogoH);
                        }
                    }
                    else
                    {
                        UpdateRowTarget(r.RowIdx, r.LogoImg, null, LogoW, LogoH);
                        _imageCache.ReleaseFrom(r.LogoImg);
                        r.LogoImg.Hide();
                        r.FallbackTitleLbl.Text = updated.Name.ToUpperInvariant();
                        r.FallbackTitleLbl.Show();
                    }
                }
                else if (string.IsNullOrWhiteSpace(artUrl))
                {
                    UpdateRowTarget(r.RowIdx, r.LogoImg, null, LogoW, LogoH);
                    _imageCache.ReleaseFrom(r.LogoImg);
                    r.LogoImg.Hide();
                    r.FallbackTitleLbl.Text = updated.Name.ToUpperInvariant();
                    r.FallbackTitleLbl.Show();
                }
                else
                {
                    UpdateRowTarget(r.RowIdx, r.LogoImg, null, LogoW, LogoH);
                    _imageCache.ReleaseFrom(r.LogoImg);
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

    private void UpdateRowTarget(int rowIdx, ImageView targetImg, string? newUrl, int w, int h)
    {
        if (rowIdx < 0 || rowIdx >= _rowImageTargets.Count) return;
        var list = _rowImageTargets[rowIdx];
        for (int i = 0; i < list.Count; i++)
        {
            if (ReferenceEquals(list[i].Img, targetImg))
            {
                list[i] = list[i] with { Url = newUrl, W = w, H = h };
                return;
            }
        }
    }

    private (NuvioFocusableCard Card, ImageView Img, ImageView LogoImg, ThematicCardState ThematicState) CreateHomeStylePosterCard(
        CatalogItem item,
        int rowIdx)
    {
        var artUrl = (item.HasCleanTextlessPoster || !TmdbArtworkEnabled) && !item.IsLandscapePoster ? item.Poster : null;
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

        // Recua 1.5px na base para que o bottomScrim cubra 100% da curva inferior sem brilho de anti-aliasing (idêntico à Home)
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

        var logoImg = new ImageView
        {
            Position = new Position(22, 278),
            Size = new Size(LogoW, LogoH),
            FittingMode = FittingModeType.ShrinkToFit,
            Opacity = 0f
        };
        card.Add(logoImg);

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

        var catLbl = new TextLabel
        {
            Position = new Position(14, 348),
            Size = new Size(CardW - 28f, 32),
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

        var thematicState = new ThematicCardState(bottomScrim, catLbl);
        card.FocusGained += (_, _) =>
        {
            thematicState.IsFocused = true;
            catLbl.TextColor = thematicState.FocusedTextColor;
        };
        card.FocusLost += (_, _) =>
        {
            thematicState.IsFocused = false;
            catLbl.TextColor = thematicState.UnfocusedTextColor;
        };

        if (!string.IsNullOrWhiteSpace(item.Id))
        {
            if (!_cardRefsById.TryGetValue(item.Id, out var list))
            {
                list = new List<SeeAllCardRef>(1);
                _cardRefsById[item.Id] = list;
            }
            list.Add(new SeeAllCardRef(rowIdx, img, logoImg, titleLbl, catLbl, thematicState));
        }

        card.Activated += (_, _) => ItemActivated?.Invoke(item);
        card.LongPressed += (_, _) => ItemLongPressed?.Invoke(item);
        return (card, img, logoImg, thematicState);
    }

    private void ApplyThematicCardTheme(ThematicCardState state, string artUrl)
    {
        if (string.IsNullOrWhiteSpace(artUrl)) return;
        if (string.Equals(state.CurrentAccentUrl, artUrl, StringComparison.Ordinal)) return;
        state.CurrentAccentUrl = artUrl;

        _imageCache.ResolveAmbientColor(artUrl, isBackdrop: false, desiredWidth: ImgW, ambient =>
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

                PlayerVisualHelper.ApplyLinearGradient(
                    state.BottomScrim,
                    new Vector2(0f, -0.5f),
                    new Vector2(0f, 0.5f),
                    NuvioThemeTokens.BottomRadius(NuvioUiComponents.CardCornerRadius),
                    (0.00f, Color.Transparent),
                    (0.50f, new Color(midR, midG, midB, 0.30f)),
                    (0.84f, new Color(deepR, deepG, deepB, 0.64f)),
                    (1.00f, new Color(deepR, deepG, deepB, 0.78f)));

                float frostR = Math.Clamp(0.86f + ambient.R * 0.22f, 0.86f, 1.0f);
                float frostG = Math.Clamp(0.86f + ambient.G * 0.22f, 0.86f, 1.0f);
                float frostB = Math.Clamp(0.86f + ambient.B * 0.22f, 0.86f, 1.0f);
                state.UnfocusedTextColor = new Color(frostR, frostG, frostB, 0.84f);
                state.FocusedTextColor = new Color(Math.Min(1f, frostR + 0.08f), Math.Min(1f, frostG + 0.08f), Math.Min(1f, frostB + 0.08f), 0.98f);

                state.CategoryLabel.TextColor = state.IsFocused ? state.FocusedTextColor : state.UnfocusedTextColor;
                state.CategoryLabel.TextShadow = new TextShadow(new Color(deepR * 0.35f, deepG * 0.35f, deepB * 0.35f, 0.38f), new Vector2(0f, 1.5f), 5f);
            }
            catch { }
        });
    }

    private static string BuildCardCategory(CatalogItem item)
    {
        if (item.Genres is { Count: > 0 } && !string.IsNullOrWhiteSpace(item.Genres[0]))
        {
            return item.Genres[0];
        }
        return item.Type.Equals("series", StringComparison.OrdinalIgnoreCase) ? "Série" : "Filme";
    }
}

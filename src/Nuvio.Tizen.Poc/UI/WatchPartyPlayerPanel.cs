using System.Runtime.InteropServices;
using Nuvio.Tizen.Core.Party;
using Nuvio.Tizen.Core.Utils;
using Nuvio.Tizen.Poc.Theme;
using Nuvio.Tizen.Poc.UI.Player;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Floating tvOS 18 Liquid Glass popover anchored right above the Watch Together
/// circular HUD button in the player, matching NuvioPlayerPopover (Legendas / Áudio / Fontes).
/// </summary>
public sealed class WatchPartyPlayerPanel : View
{
    private const float CardWidth = 486f;
    private const float CardBottomY = 824f;
    private const float MaxListHeight = 560f;
    private const float HorizontalInset = 18f;
    private const int QrPixelSize = 156;

    private static readonly Color MutedText = new(1f, 1f, 1f, 0.58f);
    private static readonly Color SecondaryText = new(1f, 1f, 1f, 0.82f);
    private static readonly Color FocusedText = NuvioThemeTokens.FromHex("#111113");
    private static readonly Color GlassTileBg = new(1f, 1f, 1f, 0.09f);
    private static readonly Color PrimaryTileBg = new(1f, 1f, 1f, 0.18f);
    private static readonly Color DangerBg = new(0.86f, 0.24f, 0.24f, 0.22f);
    private static readonly Color DangerFocusBg = new(0.92f, 0.26f, 0.26f, 1f);
    private static readonly Color OnlineDot = new(0.22f, 0.82f, 0.48f, 1f);
    private static readonly Color ReconnectingDot = new(0.95f, 0.68f, 0.20f, 1f);
    private static readonly Color CatchUpAccent = new(0.22f, 0.56f, 0.96f, 0.34f);

    private readonly View _card;
    private readonly TextLabel _headerLabel;
    private readonly View _listViewport;
    private readonly View _listTrack;
    private readonly View _topEdgeFade;
    private readonly View _bottomEdgeFade;

    private readonly List<NuvioFocusableCard> _focusItems = new();
    private readonly List<float> _focusTopY = new();
    private readonly List<float> _focusHeight = new();

    private PixelData? _qrPixelData;
    private ImageUrl? _qrImageUrl;
    private Animation? _cardAnim;
    private Animation? _scrollAnim;
    private float _currentViewportH = 340f;
    private float _currentContentH = 340f;
    private bool _isOpen;
    private bool _isClosing;

    public bool IsOpen => _isOpen && Visibility && !_isClosing;

    public event Action? StartSessionRequested;
    public event Action? CatchUpRequested;
    public event Action? SwitchPartyMediaRequested;
    public event Action? WatchWithPartyRequested;
    public event Action? LeaveRequested;
    public event Action? EndRequested;
    public event Action<string>? RemoveMemberRequested;
    public event Action<bool>? HostOnlyToggled;
    public event Action<bool>? SharingToggled;
    public event Action? CloseRequested;

    public WatchPartyPlayerPanel()
    {
        Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight);
        Position = new Position(0, 0);
        BackgroundColor = Color.Transparent;

        // Universal Liquid Glass capsule matching NuvioPlayerPopover (#1C1C1E @ 0.78, radius 40, blur 38, ZERO outer border)
        _card = NuvioUiComponents.CreateFrostedGlassPanel(
            1205f, 340f, CardWidth, 420f,
            cornerRadius: NuvioUiComponents.GlassPanelCornerRadius,
            pivotPoint: Position.PivotPointBottomRight);
        Add(_card);

        _headerLabel = new TextLabel
        {
            Position = new Position(32f, 24f),
            Size = new Size(CardWidth - 64f, 30f),
            Text = "Assistir juntos",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 20f,
            TextColor = new Color(1f, 1f, 1f, 0.72f),
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(_headerLabel, "semibold");
        _card.Add(_headerLabel);

        _listViewport = new View
        {
            Position = new Position(0f, 62f),
            Size = new Size(CardWidth, 340f),
            BackgroundColor = Color.Transparent,
            ClippingMode = ClippingModeType.ClipToBoundingBox
        };
        _listTrack = new View
        {
            Position = new Position(0f, 0f),
            Size = new Size(CardWidth, 340f),
            BackgroundColor = Color.Transparent
        };
        _listViewport.Add(_listTrack);

        var fadeSolid = NuvioThemeTokens.FromHex("#0F1013", 0.68f);
        _topEdgeFade = PlayerVisualHelper.CreateVerticalGradient(
            12f, 0f, CardWidth - 24f, 28f,
            (0.0f, fadeSolid),
            (1.0f, Color.Transparent));
        _topEdgeFade.Hide();
        _listViewport.Add(_topEdgeFade);

        _bottomEdgeFade = PlayerVisualHelper.CreateVerticalGradient(
            12f, 312f, CardWidth - 24f, 28f,
            (0.0f, Color.Transparent),
            (1.0f, fadeSolid));
        _bottomEdgeFade.Hide();
        _listViewport.Add(_bottomEdgeFade);

        _card.Add(_listViewport);
        Hide();
    }

    public void Open(
        PartyUiState state,
        PartyMedia? currentPlayerMedia,
        bool isSupported,
        bool canStart,
        bool canShareStream,
        long? behindMs,
        float anchorCenterX = 1554f)
    {
        StopCardAnim();
        _isClosing = false;
        _isOpen = true;
        PositionAnchorForButton(anchorCenterX);
        Render(state, currentPlayerMedia, isSupported, canStart, canShareStream, behindMs, animateOpen: true, preserveFocusIdx: 0);
    }

    public void RefreshIfOpen(
        PartyUiState state,
        PartyMedia? currentPlayerMedia,
        bool isSupported,
        bool canStart,
        bool canShareStream,
        long? behindMs)
    {
        if (!IsOpen) return;
        var currentFocus = FocusManager.Instance.GetCurrentFocusView();
        int idx = currentFocus is NuvioFocusableCard c ? _focusItems.IndexOf(c) : 0;
        Render(state, currentPlayerMedia, isSupported, canStart, canShareStream, behindMs, animateOpen: false, preserveFocusIdx: Math.Max(0, idx));
    }

    public void Close(bool immediate = false)
    {
        if (!_isOpen && !Visibility) return;
        foreach (var b in _focusItems) b.Focusable = false;
        _isOpen = false;

        if (immediate || !Visibility)
        {
            StopCardAnim();
            _isClosing = false;
            _card.Opacity = 1f;
            _card.Scale = new Vector3(1f, 1f, 1f);
            Hide();
            CloseRequested?.Invoke();
            return;
        }

        if (_isClosing) return;
        _isClosing = true;
        CloseRequested?.Invoke();

        try
        {
            StopCardAnim();
            var anim = new Animation(165)
            {
                DefaultAlphaFunction = UiAnimationHelper.SmoothDecelCurve()
            };
            anim.AnimateTo(_card, "Opacity", 0.0f);
            anim.AnimateTo(_card, "Scale", new Vector3(0.85f, 0.85f, 1f));
            _cardAnim = anim;
            anim.Finished += (_, _) =>
            {
                if (ReferenceEquals(_cardAnim, anim)) _cardAnim = null;
                try { anim.Dispose(); } catch { }
                if (_isClosing)
                {
                    _isClosing = false;
                    Hide();
                    _card.Opacity = 1f;
                    _card.Scale = new Vector3(1f, 1f, 1f);
                }
            };
            anim.Play();
        }
        catch
        {
            _isClosing = false;
            Hide();
            _card.Opacity = 1f;
            _card.Scale = new Vector3(1f, 1f, 1f);
        }
    }

    private void PositionAnchorForButton(float anchorCenterX)
    {
        float cardX = Math.Clamp(anchorCenterX - CardWidth * 0.72f, 48f, NuvioThemeTokens.ViewportWidth - CardWidth - 48f);
        float pivotX = Math.Clamp((anchorCenterX - cardX) / CardWidth, 0.16f, 0.92f);
        _card.PositionX = cardX;
        _card.PivotPoint = new Position(pivotX, 1.0f, 0f);
        _card.PositionUsesPivotPoint = false;
    }

    private void ClearTrack()
    {
        StopScrollAnim();
        _focusItems.Clear();
        _focusTopY.Clear();
        _focusHeight.Clear();
        while (_listTrack.ChildCount > 0)
        {
            var child = _listTrack.GetChildAt(0);
            _listTrack.Remove(child);
            try { child.Dispose(); } catch { }
        }
    }

    private void Render(
        PartyUiState state,
        PartyMedia? currentPlayerMedia,
        bool isSupported,
        bool canStart,
        bool canShareStream,
        long? behindMs,
        bool animateOpen,
        int preserveFocusIdx)
    {
        ClearTrack();

        float w = CardWidth - HorizontalInset * 2f;
        float y = 10f;
        var party = state.Party;

        if (party is null)
        {
            var desc = new TextLabel
            {
                Position = new Position(32f, y),
                Size = new Size(CardWidth - 64f, 68f),
                Text = "Convide seus amigos. Cada um usa sua própria fonte e todos assistem em sincronia.",
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 18.5f,
                TextColor = SecondaryText,
                MultiLine = true
            };
            _listTrack.Add(desc);
            y += 78f;

            if (!isSupported)
            {
                AddInfoNote("O recurso Assistir juntos não está disponível para este conteúdo.", ref y);
            }
            else if (!canStart)
            {
                AddInfoNote("Entre na sua conta do Nuvio para assistir com amigos.", ref y);
            }
            else
            {
                var startBtn = CreatePillButton(
                    state.Busy ? "Criando sessão..." : "Criar sessão",
                    w, 58f,
                    PrimaryTileBg, Color.White,
                    Color.White, FocusedText,
                    () => StartSessionRequested?.Invoke());
                AddFocusableItem(startBtn, y, 58f);
                y += 66f;
            }
        }
        else
        {
            // Compact Code + QR + Live status card
            var codeCard = new View
            {
                Position = new Position(HorizontalInset, y),
                Size = new Size(w, 160f),
                BackgroundColor = new Color(1f, 1f, 1f, 0.06f)
            };
            NuvioUiComponents.ApplyRoundedCorners(codeCard, 22f);

            var qrBox = new View
            {
                Position = new Position(14f, 14f),
                Size = new Size(132f, 132f),
                BackgroundColor = Color.White
            };
            NuvioUiComponents.ApplyRoundedCorners(qrBox, 14f);
            var qrImg = new ImageView
            {
                Position = new Position(7f, 7f),
                Size = new Size(118f, 118f),
                FittingMode = FittingModeType.ShrinkToFit
            };
            RenderQrInto(qrImg, party.InviteLink);
            qrBox.Add(qrImg);
            codeCard.Add(qrBox);

            var codeCap = new TextLabel
            {
                Position = new Position(162f, 16f),
                Size = new Size(w - 176f, 20f),
                Text = "CÓDIGO DA SESSÃO",
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 13f,
                TextColor = MutedText
            };
            NuvioUiComponents.ApplyFontWeight(codeCap, "bold");
            codeCard.Add(codeCap);

            var codeLbl = new TextLabel
            {
                Position = new Position(162f, 38f),
                Size = new Size(w - 176f, 46f),
                Text = PartyCodeHelper.Format(party.Code),
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 36f,
                TextColor = Color.White,
                VerticalAlignment = VerticalAlignment.Center
            };
            NuvioUiComponents.ApplyFontWeight(codeLbl, "extraBold");
            codeCard.Add(codeLbl);

            var dot = new View
            {
                Position = new Position(164f, 94f),
                Size = new Size(10f, 10f),
                BackgroundColor = party.Connected ? OnlineDot : ReconnectingDot
            };
            NuvioUiComponents.ApplyRoundedCorners(dot, 5f);
            codeCard.Add(dot);

            var connLbl = new TextLabel
            {
                Position = new Position(182f, 87f),
                Size = new Size(w - 196f, 24f),
                Text = party.Connected
                    ? $"{party.Members.Count} de {party.MaxMembers} vagas · Ao vivo"
                    : "Reconectando...",
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 15.5f,
                TextColor = SecondaryText,
                VerticalAlignment = VerticalAlignment.Center,
                Ellipsis = true
            };
            codeCard.Add(connLbl);

            var scanLbl = new TextLabel
            {
                Position = new Position(162f, 115f),
                Size = new Size(w - 176f, 34f),
                Text = "Escaneie com o celular para entrar",
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 13.5f,
                TextColor = MutedText,
                MultiLine = true
            };
            codeCard.Add(scanLbl);

            _listTrack.Add(codeCard);
            y += 172f;

            // Behind / Catch up CTA
            if (behindMs.HasValue && behindMs.Value > 0)
            {
                var catchBtn = CreatePillButton(
                    $"Sincronizar ({WatchPartyView.FormatDurationShort(behindMs.Value)} atrás)",
                    w, 54f,
                    CatchUpAccent, Color.White,
                    Color.White, FocusedText,
                    () => CatchUpRequested?.Invoke());
                AddFocusableItem(catchBtn, y, 54f);
                y += 62f;
            }

            // Different media CTA
            if (currentPlayerMedia is not null && !string.Equals(currentPlayerMedia.Key, party.Media.Key, StringComparison.Ordinal))
            {
                if (party.IsHost)
                {
                    var switchBtn = CreatePillButton(
                        $"Mudar para {currentPlayerMedia.Title}",
                        w, 54f,
                        new Color(1f, 1f, 1f, 0.16f), Color.White,
                        Color.White, FocusedText,
                        () => SwitchPartyMediaRequested?.Invoke());
                    AddFocusableItem(switchBtn, y, 54f);
                    y += 62f;
                }
                else
                {
                    var joinMediaBtn = CreatePillButton(
                        $"Assistir com o grupo ({party.Media.Title})",
                        w, 54f,
                        new Color(1f, 1f, 1f, 0.16f), Color.White,
                        Color.White, FocusedText,
                        () => WatchWithPartyRequested?.Invoke());
                    AddFocusableItem(joinMediaBtn, y, 54f);
                    y += 62f;
                }
            }

            AddDivider(ref y);

            // Members
            for (int i = 0; i < party.Members.Count; i++)
            {
                var m = party.Members[i];
                bool isHost = string.Equals(m.Id, party.HostMemberId, StringComparison.Ordinal);
                bool isSelf = string.Equals(m.Id, party.MemberId, StringComparison.Ordinal);
                party.Presence.TryGetValue(m.Id, out var presence);
                bool canRemove = party.IsHost && !isSelf;

                var row = CreateCompactMemberRow(m, isHost, isSelf, presence, party.Media.Key, canRemove, w);
                AddFocusableItem(row, y, 66f);
                y += 72f;
            }

            // Host controls
            if (party.IsHost)
            {
                AddDivider(ref y);

                var hostOnly = CreateCompactToggleRow(
                    "Só eu controlo a reprodução",
                    party.HostOnly,
                    w,
                    () => HostOnlyToggled?.Invoke(!party.HostOnly));
                AddFocusableItem(hostOnly, y, 58f);
                y += 64f;

                if (canShareStream)
                {
                    var share = CreateCompactToggleRow(
                        "Compartilhar minha fonte",
                        party.Sharing,
                        w,
                        () => SharingToggled?.Invoke(!party.Sharing));
                    AddFocusableItem(share, y, 58f);
                    y += 64f;
                }
            }

            AddDivider(ref y);

            var leaveBtn = CreatePillButton(
                "Sair da sessão",
                w, 54f,
                GlassTileBg, Color.White,
                Color.White, FocusedText,
                () => LeaveRequested?.Invoke());
            AddFocusableItem(leaveBtn, y, 54f);
            y += 62f;

            if (party.IsHost)
            {
                var endBtn = CreatePillButton(
                    "Encerrar para todos",
                    w, 54f,
                    DangerBg, DangerFocusBg,
                    new Color(1f, 0.78f, 0.76f, 1f), Color.White,
                    () => EndRequested?.Invoke());
                AddFocusableItem(endBtn, y, 54f);
                y += 62f;
            }

            AddInfoNote("Para conversar, abra Assistir juntos no celular usando este perfil.", ref y);
        }

        float contentH = Math.Max(72f, y + 10f);
        float viewportH = Math.Min(MaxListHeight, contentH);
        float cardH = 62f + viewportH + 14f;

        _currentContentH = contentH;
        _currentViewportH = viewportH;

        _listTrack.SizeHeight = contentH;
        _listTrack.PositionY = 0f;
        _listViewport.SizeHeight = viewportH;
        _bottomEdgeFade.PositionY = Math.Max(0f, viewportH - 28f);
        _topEdgeFade.RaiseToTop();
        _bottomEdgeFade.RaiseToTop();

        _card.SizeHeight = cardH;
        _card.PositionY = Math.Max(48f, CardBottomY - cardH);

        WireVerticalFocus();

        bool wasHidden = !Visibility;
        Show();
        RaiseToTop();

        if (animateOpen || wasHidden)
        {
            try
            {
                _card.Opacity = 0.02f;
                _card.Scale = new Vector3(0.82f, 0.82f, 1f);
                var anim = new Animation(200)
                {
                    DefaultAlphaFunction = UiAnimationHelper.SmoothDecelCurve()
                };
                anim.AnimateTo(_card, "Opacity", 1.0f);
                anim.AnimateTo(_card, "Scale", new Vector3(1f, 1f, 1f));
                _cardAnim = anim;
                anim.Finished += (_, _) =>
                {
                    if (ReferenceEquals(_cardAnim, anim)) _cardAnim = null;
                    try { anim.Dispose(); } catch { }
                };
                anim.Play();
            }
            catch
            {
                _card.Opacity = 1f;
                _card.Scale = new Vector3(1f, 1f, 1f);
            }
        }
        else
        {
            _card.Opacity = 1f;
            _card.Scale = new Vector3(1f, 1f, 1f);
        }

        if (_focusItems.Count > 0)
        {
            int focusIdx = Math.Clamp(preserveFocusIdx, 0, _focusItems.Count - 1);
            EnsureIndexVisible(focusIdx, animate: false);
            FocusManager.Instance.SetCurrentFocusView(_focusItems[focusIdx]);
        }
        else
        {
            UpdateScrollEdgeFades(0f);
        }
    }

    private void AddFocusableItem(NuvioFocusableCard card, float y, float h)
    {
        card.Position = new Position(HorizontalInset, y);
        int idx = _focusItems.Count;
        card.FocusGained += (_, _) => EnsureIndexVisible(idx, animate: true);
        _listTrack.Add(card);
        _focusItems.Add(card);
        _focusTopY.Add(y);
        _focusHeight.Add(h);
    }

    private void AddDivider(ref float y)
    {
        y += 4f;
        _listTrack.Add(new View
        {
            Position = new Position(32f, y),
            Size = new Size(CardWidth - 64f, 1f),
            BackgroundColor = new Color(1f, 1f, 1f, 0.16f)
        });
        y += 12f;
    }

    private void AddInfoNote(string text, ref float y)
    {
        var lbl = new TextLabel
        {
            Position = new Position(32f, y),
            Size = new Size(CardWidth - 64f, 54f),
            Text = text,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 17f,
            TextColor = MutedText,
            MultiLine = true
        };
        _listTrack.Add(lbl);
        y += 62f;
    }

    private void WireVerticalFocus()
    {
        for (int i = 0; i < _focusItems.Count; i++)
        {
            var item = _focusItems[i];
            item.LeftFocusableView = item;
            item.RightFocusableView = item;
            item.UpFocusableView = i > 0 ? _focusItems[i - 1] : item;
            item.DownFocusableView = i + 1 < _focusItems.Count ? _focusItems[i + 1] : item;
        }
    }

    private void EnsureIndexVisible(int idx, bool animate)
    {
        if (idx < 0 || idx >= _focusTopY.Count) return;
        float maxScroll = Math.Max(0f, _currentContentH - _currentViewportH);
        if (maxScroll <= 1f)
        {
            _listTrack.PositionY = 0f;
            UpdateScrollEdgeFades(0f);
            return;
        }

        float itemTop = _focusTopY[idx];
        float itemBottom = itemTop + _focusHeight[idx];
        float currentScroll = -_listTrack.PositionY;
        float targetScroll = currentScroll;

        const float pad = 26f;
        if (itemTop - pad < currentScroll)
        {
            targetScroll = Math.Max(0f, itemTop - pad);
        }
        else if (itemBottom + pad > currentScroll + _currentViewportH)
        {
            targetScroll = Math.Min(maxScroll, itemBottom + pad - _currentViewportH);
        }

        if (idx == 0) targetScroll = 0f;
        targetScroll = Math.Clamp(targetScroll, 0f, maxScroll);
        UpdateScrollEdgeFades(targetScroll);

        float targetY = -targetScroll;
        if (!animate || Math.Abs(_listTrack.PositionY - targetY) < 1f)
        {
            StopScrollAnim();
            _listTrack.PositionY = targetY;
            return;
        }

        try
        {
            StopScrollAnim();
            var anim = new Animation(180)
            {
                DefaultAlphaFunction = UiAnimationHelper.SmoothDecelCurve()
            };
            anim.AnimateTo(_listTrack, "PositionY", targetY);
            _scrollAnim = anim;
            anim.Finished += (_, _) =>
            {
                if (ReferenceEquals(_scrollAnim, anim)) _scrollAnim = null;
                try { anim.Dispose(); } catch { }
            };
            anim.Play();
        }
        catch
        {
            _listTrack.PositionY = targetY;
        }
    }

    private void UpdateScrollEdgeFades(float scrollOffset)
    {
        float maxScroll = Math.Max(0f, _currentContentH - _currentViewportH);
        if (maxScroll <= 2f)
        {
            _topEdgeFade.Hide();
            _bottomEdgeFade.Hide();
            return;
        }
        if (scrollOffset > 4f) _topEdgeFade.Show();
        else _topEdgeFade.Hide();

        if (scrollOffset < maxScroll - 4f) _bottomEdgeFade.Show();
        else _bottomEdgeFade.Hide();
    }

    private void StopCardAnim()
    {
        var a = _cardAnim;
        _cardAnim = null;
        if (a is not null)
        {
            try { a.Stop(); a.Dispose(); } catch { }
        }
    }

    private void StopScrollAnim()
    {
        var a = _scrollAnim;
        _scrollAnim = null;
        if (a is not null)
        {
            try { a.Stop(); a.Dispose(); } catch { }
        }
    }

    private NuvioFocusableCard CreateCompactMemberRow(
        PartyMember member,
        bool isHost,
        bool isSelf,
        PartyPresence? presence,
        string partyMediaKey,
        bool canRemove,
        float width)
    {
        var card = new NuvioFocusableCard(
            width: width,
            height: 66f,
            normalBackground: Color.Transparent,
            focusedBackground: Color.White,
            focusRingColor: Color.Transparent,
            cornerRadius: 20f,
            focusedScale: 1.03f,
            borderless: true,
            animateBackgroundFill: true,
            focusAnimDurationMs: 150);

        var avatarColor = !string.IsNullOrWhiteSpace(member.AvatarColor)
            ? NuvioThemeTokens.FromHex(member.AvatarColor)
            : NuvioThemeTokens.AccentOcean;
        var avatar = new View
        {
            Position = new Position(14f, 13f),
            Size = new Size(40f, 40f),
            BackgroundColor = avatarColor
        };
        NuvioUiComponents.ApplyRoundedCorners(avatar, 20f);
        var initial = string.IsNullOrWhiteSpace(member.DisplayName) ? "N" : member.DisplayName.Trim()[0].ToString().ToUpperInvariant();
        var initLbl = new TextLabel
        {
            Size = new Size(40f, 40f),
            Text = initial,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 17f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(initLbl, "bold");
        avatar.Add(initLbl);
        card.Add(avatar);

        string suffix = isHost && isSelf ? " · Org · Você" : isHost ? " · Organizador" : isSelf ? " · Você" : string.Empty;
        var nameLbl = new TextLabel
        {
            Position = new Position(64f, 10f),
            Size = new Size(width - (canRemove ? 168f : 78f), 24f),
            Text = member.DisplayName + suffix,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 18f,
            TextColor = Color.White,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(nameLbl, "bold");
        card.Add(nameLbl);

        var statusLbl = new TextLabel
        {
            Position = new Position(64f, 35f),
            Size = new Size(width - (canRemove ? 168f : 78f), 22f),
            Text = WatchPartyView.FormatMemberStatus(presence, partyMediaKey),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 14.5f,
            TextColor = SecondaryText,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        card.Add(statusLbl);

        TextLabel? remLbl = null;
        if (canRemove)
        {
            remLbl = new TextLabel
            {
                Position = new Position(width - 96f, 16f),
                Size = new Size(82f, 34f),
                Text = "Remover",
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 14.5f,
                TextColor = new Color(1f, 0.56f, 0.52f, 1f),
                HorizontalAlignment = HorizontalAlignment.End,
                VerticalAlignment = VerticalAlignment.Center
            };
            NuvioUiComponents.ApplyFontWeight(remLbl, "bold");
            card.Add(remLbl);
            card.Activated += (_, _) => RemoveMemberRequested?.Invoke(member.Id);
        }

        card.FocusGained += (_, _) =>
        {
            nameLbl.TextColor = FocusedText;
            statusLbl.TextColor = new Color(0.14f, 0.16f, 0.20f, 0.85f);
            if (remLbl is not null) remLbl.TextColor = new Color(0.80f, 0.16f, 0.16f, 1f);
        };
        card.FocusLost += (_, _) =>
        {
            nameLbl.TextColor = Color.White;
            statusLbl.TextColor = SecondaryText;
            if (remLbl is not null) remLbl.TextColor = new Color(1f, 0.56f, 0.52f, 1f);
        };
        return card;
    }

    private NuvioFocusableCard CreateCompactToggleRow(string title, bool enabled, float width, Action onToggle)
    {
        var card = new NuvioFocusableCard(
            width: width,
            height: 58f,
            normalBackground: Color.Transparent,
            focusedBackground: Color.White,
            focusRingColor: Color.Transparent,
            cornerRadius: 29f,
            focusedScale: 1.03f,
            borderless: true,
            animateBackgroundFill: true,
            focusAnimDurationMs: 150);

        var lbl = new TextLabel
        {
            Position = new Position(18f, 0f),
            Size = new Size(width - 104f, 58f),
            Text = title,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 18f,
            TextColor = Color.White,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(lbl, "bold");
        card.Add(lbl);

        var pill = new View
        {
            Position = new Position(width - 78f, 14f),
            Size = new Size(62f, 30f),
            BackgroundColor = enabled ? OnlineDot : new Color(1f, 1f, 1f, 0.22f)
        };
        NuvioUiComponents.ApplyRoundedCorners(pill, 15f);
        var stateLbl = new TextLabel
        {
            Size = new Size(62f, 30f),
            Text = enabled ? "SIM" : "NÃO",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 13f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(stateLbl, "extraBold");
        pill.Add(stateLbl);
        card.Add(pill);

        card.FocusGained += (_, _) =>
        {
            lbl.TextColor = FocusedText;
            if (!enabled)
            {
                pill.BackgroundColor = new Color(0.12f, 0.14f, 0.18f, 0.24f);
                stateLbl.TextColor = FocusedText;
            }
        };
        card.FocusLost += (_, _) =>
        {
            lbl.TextColor = Color.White;
            pill.BackgroundColor = enabled ? OnlineDot : new Color(1f, 1f, 1f, 0.22f);
            stateLbl.TextColor = Color.White;
        };
        card.Activated += (_, _) => onToggle();
        return card;
    }

    private static NuvioFocusableCard CreatePillButton(string text, float width, float height, Color normalBg, Color focusBg, Color normalFg, Color focusFg, Action onActivate)
    {
        var btn = new NuvioFocusableCard(
            width: width,
            height: height,
            normalBackground: normalBg,
            focusedBackground: focusBg,
            focusRingColor: Color.Transparent,
            cornerRadius: height / 2f,
            focusedScale: 1.03f,
            borderless: true,
            animateBackgroundFill: true,
            focusAnimDurationMs: 150);

        var lbl = new TextLabel
        {
            Size = new Size(width, height),
            Text = text,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 18.5f,
            TextColor = normalFg,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(lbl, "bold");
        btn.Add(lbl);
        btn.FocusGained += (_, _) => lbl.TextColor = focusFg;
        btn.FocusLost += (_, _) => lbl.TextColor = normalFg;
        btn.Activated += (_, _) => onActivate();
        return btn;
    }

    private void RenderQrInto(ImageView target, string payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return;
        try
        {
            var rgba = QrCodeEncoder.RenderRgba(payload, QrPixelSize, quietZoneModules: 2);
            using var pb = new PixelBuffer((uint)QrPixelSize, (uint)QrPixelSize, PixelFormat.RGBA8888);
            IntPtr dstPtr = pb.GetBuffer();
            if (dstPtr == IntPtr.Zero) return;

            Marshal.Copy(rgba, 0, dstPtr, rgba.Length);
            var nextPixelData = PixelBuffer.Convert(pb);
            var nextImageUrl = nextPixelData.GenerateUrl();

            target.ResourceUrl = nextImageUrl.ToString();

            var prevUrl = _qrImageUrl;
            var prevData = _qrPixelData;
            _qrImageUrl = nextImageUrl;
            _qrPixelData = nextPixelData;

            prevUrl?.Dispose();
            prevData?.Dispose();
        }
        catch { }
    }
}

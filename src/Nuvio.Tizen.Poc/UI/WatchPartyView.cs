using System.Runtime.InteropServices;
using Nuvio.Tizen.Core.Party;
using Nuvio.Tizen.Core.Utils;
using Nuvio.Tizen.Poc.Theme;
using Nuvio.Tizen.Poc.UI.Player;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Full-bleed 1920x1080 Apple TV / tvOS 18 Liquid Glass Watch Together screen
/// matching NuvioTV Android PartyScreen.kt (Join with 6-char code + live preview,
/// and Active session lobby with QR code, members, host controls, and Watch with Party).
/// </summary>
public sealed class WatchPartyView : View
{
    private const float PaddingLeft = 104f;
    private const float ContentWidth = 1712f;
    private const int QrPixelSize = 220;

    private static readonly Color MutedText = new(1f, 1f, 1f, 0.58f);
    private static readonly Color SecondaryText = new(1f, 1f, 1f, 0.80f);
    private static readonly Color FocusedText = NuvioThemeTokens.FromHex("#111113");
    private static readonly Color GlassTileBg = new(1f, 1f, 1f, 0.085f);
    private static readonly Color DangerBg = new(0.86f, 0.24f, 0.24f, 0.24f);
    private static readonly Color DangerFocusBg = new(0.92f, 0.26f, 0.26f, 1f);
    private static readonly Color OnlineDot = new(0.22f, 0.82f, 0.48f, 1f);
    private static readonly Color ReconnectingDot = new(0.95f, 0.68f, 0.20f, 1f);

    private readonly PosterImageCache _imageCache;
    private readonly ImageView _backdropImg;
    private readonly TextLabel _titleLbl;
    private readonly TextLabel _subtitleLbl;

    // Join mode
    private readonly View _joinContainer;
    private readonly TextLabel[] _codeSlots = new TextLabel[PartyCodeHelper.CodeLength];
    private readonly View[] _codeSlotBoxes = new View[PartyCodeHelper.CodeLength];
    private readonly TextLabel _joinErrorLbl;
    private readonly List<NuvioFocusableCard> _keyButtons = new();
    private readonly NuvioFocusableCard _backspaceBtn;
    private readonly NuvioFocusableCard _clearBtn;
    private readonly View _previewPanel;
    private readonly ImageView _previewArtImg;
    private readonly TextLabel _previewTitleLbl;
    private readonly TextLabel _previewMetaLbl;
    private readonly TextLabel _previewSeatsLbl;
    private readonly TextLabel _previewHintLbl;
    private readonly NuvioFocusableCard _joinSubmitBtn;
    private readonly TextLabel _joinSubmitLbl;

    // Active party mode
    private readonly View _activeContainer;
    private readonly ImageView _activeArtImg;
    private readonly TextLabel _activeMediaTitleLbl;
    private readonly TextLabel _activeMediaSubLbl;
    private readonly NuvioFocusableCard _watchWithPartyBtn;
    private readonly TextLabel _activeCodeLbl;
    private readonly View _activeConnDot;
    private readonly TextLabel _activeConnLbl;
    private readonly ImageView _activeQrImg;
    private readonly TextLabel _activeSeatsLbl;
    private readonly NuvioVerticalList _membersList;
    private readonly List<NuvioFocusableCard> _activeRightControls = new();

    private PixelData? _qrPixelData;
    private ImageUrl? _qrImageUrl;
    private string _lastQrPayload = string.Empty;
    private string _lastBackdropUrl = string.Empty;

    private string _enteredCode = string.Empty;
    private PartyPreview? _preview;
    private PartyUiState _state = new();
    private bool _isAvailable = true;
    private bool _canUse;
    private View? _topNavReturnTarget;
    private View? _lastFocusedView;
    private CancellationTokenSource? _previewCts;

    public event Func<string, CancellationToken, Task<PartyPreview>>? PreviewRequested;
    public event Func<string, Task<PartyError?>>? JoinRequested;
    public event Action<PartyMedia>? WatchWithPartyRequested;
    public event Action? LeaveRequested;
    public event Action? EndRequested;
    public event Action<string>? RemoveMemberRequested;
    public event Action<bool>? HostOnlyToggled;
    public event Action<bool>? SharingToggled;
    public event Action? OpenSidebarRequested;

    public WatchPartyView(PosterImageCache imageCache)
    {
        _imageCache = imageCache;
        Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight);
        Position = new Position(0, 0);
        BackgroundColor = NuvioThemeTokens.SlateBackground;
        ClippingMode = ClippingModeType.ClipToBoundingBox;

        // Full-bleed dynamic backdrop
        _backdropImg = new ImageView
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            FittingMode = FittingModeType.ScaleToFill,
            Opacity = 0f
        };
        Add(_backdropImg);

        var backdropScrim = PlayerVisualHelper.CreateVerticalGradient(
            0f, 0f, NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight,
            NuvioThemeTokens.UniformRadius(0f),
            (0.00f, NuvioThemeTokens.FromHex("#0D0F14", 0.72f)),
            (0.55f, NuvioThemeTokens.FromHex("#0D0F14", 0.86f)),
            (1.00f, NuvioThemeTokens.FromHex("#0D0F14", 0.96f)));
        Add(backdropScrim);

        // Header aligned with Calendar/Library
        _titleLbl = new TextLabel
        {
            Position = new Position(PaddingLeft, 128f),
            Size = new Size(1100f, 52f),
            Text = "Assistir juntos",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 42f,
            TextColor = Color.White,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(_titleLbl, "bold");
        Add(_titleLbl);

        _subtitleLbl = new TextLabel
        {
            Position = new Position(PaddingLeft, 182f),
            Size = new Size(1280f, 32f),
            Text = "Entre em uma sessão com o código de um amigo",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 21f,
            TextColor = MutedText,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        Add(_subtitleLbl);

        // ============================================================
        // 1. JOIN MODE CONTAINER
        // ============================================================
        _joinContainer = new View
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            BackgroundColor = Color.Transparent
        };
        Add(_joinContainer);

        // 6-character code slots (ABC   DEF)
        for (int i = 0; i < PartyCodeHelper.CodeLength; i++)
        {
            float gapExtra = i >= 3 ? 28f : 0f;
            float slotX = PaddingLeft + i * 96f + gapExtra;
            var box = new View
            {
                Position = new Position(slotX, 248f),
                Size = new Size(82f, 92f),
                BackgroundColor = GlassTileBg,
                BorderlineWidth = 1.2f,
                BorderlineColor = new Color(1f, 1f, 1f, 0.16f)
            };
            NuvioUiComponents.ApplyRoundedCorners(box, 20f);

            var lbl = new TextLabel
            {
                Size = new Size(82f, 92f),
                Text = string.Empty,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 42f,
                TextColor = Color.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            NuvioUiComponents.ApplyFontWeight(lbl, "extraBold");
            box.Add(lbl);
            _joinContainer.Add(box);
            _codeSlotBoxes[i] = box;
            _codeSlots[i] = lbl;
        }

        _joinErrorLbl = new TextLabel
        {
            Position = new Position(PaddingLeft, 352f),
            Size = new Size(920f, 34f),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 19f,
            TextColor = new Color(1f, 0.54f, 0.50f, 1f),
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        _joinContainer.Add(_joinErrorLbl);

        // 8 x 4 D-pad keyboard for PartyCodeHelper.Alphabet (32 chars)
        const int cols = 8;
        const float keyW = 94f;
        const float keyH = 74f;
        const float keyGapX = 14f;
        const float keyGapY = 14f;
        const float kbStartY = 404f;

        for (int i = 0; i < PartyCodeHelper.Alphabet.Length; i++)
        {
            char ch = PartyCodeHelper.Alphabet[i];
            int r = i / cols;
            int c = i % cols;
            var keyBtn = CreateGlassKeyButton(ch.ToString(), keyW, keyH, () => AppendCodeChar(ch));
            keyBtn.Position = new Position(PaddingLeft + c * (keyW + keyGapX), kbStartY + r * (keyH + keyGapY));
            _joinContainer.Add(keyBtn);
            _keyButtons.Add(keyBtn);
        }

        float actionRowY = kbStartY + 4 * (keyH + keyGapY) + 14f;
        _backspaceBtn = CreatePillButton("Apagar", 260f, 62f, GlassTileBg, Color.White, Color.White, FocusedText, BackspaceCode);
        _backspaceBtn.Position = new Position(PaddingLeft, actionRowY);
        _clearBtn = CreatePillButton("Limpar", 240f, 62f, GlassTileBg, Color.White, Color.White, FocusedText, ClearCode);
        _clearBtn.Position = new Position(PaddingLeft + 278f, actionRowY);
        _joinContainer.Add(_backspaceBtn);
        _joinContainer.Add(_clearBtn);

        var hostHintLbl = new TextLabel
        {
            Position = new Position(PaddingLeft, actionRowY + 84f),
            Size = new Size(880f, 34f),
            Text = "Para criar uma sessão, abra um filme ou episódio e clique no ícone Assistir juntos no player.",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 18.5f,
            TextColor = MutedText,
            VerticalAlignment = VerticalAlignment.Center
        };
        _joinContainer.Add(hostHintLbl);

        // Right Frosted Glass Preview Card
        const float prevX = 1090f;
        const float prevY = 248f;
        const float prevW = 726f;
        const float prevH = 684f;
        _previewPanel = NuvioUiComponents.CreateFrostedGlassPanel(
            prevX, prevY, prevW, prevH,
            cornerRadius: 32f,
            pivotPoint: Position.PivotPointTopLeft,
            borderWidth: 0.7f);
        _previewPanel.BorderlineColor = new Color(1f, 1f, 1f, 0.16f);
        _joinContainer.Add(_previewPanel);

        _previewArtImg = new ImageView
        {
            Position = new Position(32f, 32f),
            Size = new Size(prevW - 64f, 320f),
            FittingMode = FittingModeType.ScaleToFill,
            BackgroundColor = NuvioThemeTokens.FromHex("#14171F"),
            Opacity = 0f
        };
        NuvioUiComponents.ApplyRoundedCorners(_previewArtImg, 22f);
        _previewPanel.Add(_previewArtImg);

        _previewTitleLbl = new TextLabel
        {
            Position = new Position(32f, 376f),
            Size = new Size(prevW - 64f, 44f),
            Text = "Digite o código de 6 letras",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 30f,
            TextColor = Color.White,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(_previewTitleLbl, "bold");
        _previewPanel.Add(_previewTitleLbl);

        _previewMetaLbl = new TextLabel
        {
            Position = new Position(32f, 424f),
            Size = new Size(prevW - 64f, 64f),
            Text = "Convide seus amigos. Cada um usa sua própria fonte, e todos assistem em sincronia.",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 20f,
            TextColor = SecondaryText,
            MultiLine = true
        };
        _previewPanel.Add(_previewMetaLbl);

        _previewSeatsLbl = new TextLabel
        {
            Position = new Position(32f, 502f),
            Size = new Size(prevW - 64f, 32f),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 19f,
            TextColor = MutedText,
            VerticalAlignment = VerticalAlignment.Center
        };
        _previewPanel.Add(_previewSeatsLbl);

        (_joinSubmitBtn, _joinSubmitLbl) = CreatePrimaryButtonWithLabel("Entrar", prevW - 64f, 66f, OnSubmitJoin);
        _joinSubmitBtn.Position = new Position(32f, 556f);
        _previewPanel.Add(_joinSubmitBtn);

        _previewHintLbl = new TextLabel
        {
            Position = new Position(32f, 634f),
            Size = new Size(prevW - 64f, 30f),
            Text = "Para conversar, abra Assistir juntos no celular usando este perfil.",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 16.5f,
            TextColor = MutedText,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        _previewPanel.Add(_previewHintLbl);

        // Wire Join D-pad keyboard grid
        WireJoinKeyboardNavigation();

        // ============================================================
        // 2. ACTIVE PARTY CONTAINER
        // ============================================================
        _activeContainer = new View
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            BackgroundColor = Color.Transparent
        };
        _activeContainer.Hide();
        Add(_activeContainer);

        // Left Frosted Glass Card: Media + Watch with Party + Code + QR
        const float leftW = 810f;
        const float cardH = 736f;
        var leftPanel = NuvioUiComponents.CreateFrostedGlassPanel(
            PaddingLeft, 238f, leftW, cardH,
            cornerRadius: 32f,
            pivotPoint: Position.PivotPointTopLeft,
            borderWidth: 0.7f);
        leftPanel.BorderlineColor = new Color(1f, 1f, 1f, 0.16f);
        _activeContainer.Add(leftPanel);

        _activeArtImg = new ImageView
        {
            Position = new Position(32f, 32f),
            Size = new Size(leftW - 64f, 276f),
            FittingMode = FittingModeType.ScaleToFill,
            BackgroundColor = NuvioThemeTokens.FromHex("#14171F"),
            Opacity = 0f
        };
        NuvioUiComponents.ApplyRoundedCorners(_activeArtImg, 22f);
        leftPanel.Add(_activeArtImg);

        _activeMediaTitleLbl = new TextLabel
        {
            Position = new Position(32f, 324f),
            Size = new Size(leftW - 64f, 40f),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 30f,
            TextColor = Color.White,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(_activeMediaTitleLbl, "bold");
        leftPanel.Add(_activeMediaTitleLbl);

        _activeMediaSubLbl = new TextLabel
        {
            Position = new Position(32f, 366f),
            Size = new Size(leftW - 64f, 28f),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 19f,
            TextColor = SecondaryText,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        leftPanel.Add(_activeMediaSubLbl);

        (_watchWithPartyBtn, _) = CreatePrimaryButtonWithLabel("Assistir com o grupo", leftW - 64f, 64f, () =>
        {
            var media = _state.Party?.Media;
            if (media is not null) WatchWithPartyRequested?.Invoke(media);
        });
        _watchWithPartyBtn.Position = new Position(32f, 412f);
        _watchWithPartyBtn.KeyEvent += OnLeftEdgeOpenSidebar;
        leftPanel.Add(_watchWithPartyBtn);

        // Code + QR row at bottom of left panel
        var qrBox = new View
        {
            Position = new Position(32f, 502f),
            Size = new Size(204f, 204f),
            BackgroundColor = Color.White
        };
        NuvioUiComponents.ApplyRoundedCorners(qrBox, 18f);
        _activeQrImg = new ImageView
        {
            Position = new Position(10f, 10f),
            Size = new Size(184f, 184f),
            FittingMode = FittingModeType.ShrinkToFit
        };
        qrBox.Add(_activeQrImg);
        leftPanel.Add(qrBox);

        var codeCaption = new TextLabel
        {
            Position = new Position(262f, 506f),
            Size = new Size(490f, 28f),
            Text = "CÓDIGO DA SESSÃO",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 15.5f,
            TextColor = MutedText,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(codeCaption, "bold");
        leftPanel.Add(codeCaption);

        _activeCodeLbl = new TextLabel
        {
            Position = new Position(262f, 536f),
            Size = new Size(490f, 62f),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 48f,
            TextColor = Color.White,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(_activeCodeLbl, "extraBold");
        leftPanel.Add(_activeCodeLbl);

        _activeConnDot = new View
        {
            Position = new Position(264f, 610f),
            Size = new Size(14f, 14f),
            BackgroundColor = ReconnectingDot
        };
        NuvioUiComponents.ApplyRoundedCorners(_activeConnDot, 7f);
        leftPanel.Add(_activeConnDot);

        _activeConnLbl = new TextLabel
        {
            Position = new Position(288f, 602f),
            Size = new Size(460f, 30f),
            Text = "Reconectando...",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 18.5f,
            TextColor = SecondaryText,
            VerticalAlignment = VerticalAlignment.Center
        };
        leftPanel.Add(_activeConnLbl);

        var qrHint = new TextLabel
        {
            Position = new Position(262f, 642f),
            Size = new Size(510f, 60f),
            Text = "Escaneie com o celular para entrar ou compartilhe o código em qualquer app do Nuvio.",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 17f,
            TextColor = MutedText,
            MultiLine = true
        };
        leftPanel.Add(qrHint);

        // Right Frosted Glass Card: Participants + Host Controls + Leave/End
        const float rightX = PaddingLeft + leftW + 32f;
        const float rightW = ContentWidth - leftW - 32f;
        var rightPanel = NuvioUiComponents.CreateFrostedGlassPanel(
            rightX, 238f, rightW, cardH,
            cornerRadius: 32f,
            pivotPoint: Position.PivotPointTopLeft,
            borderWidth: 0.7f);
        rightPanel.BorderlineColor = new Color(1f, 1f, 1f, 0.16f);
        _activeContainer.Add(rightPanel);

        var membersHeader = new TextLabel
        {
            Position = new Position(32f, 26f),
            Size = new Size(460f, 38f),
            Text = "Participantes e controles",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 27f,
            TextColor = Color.White,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(membersHeader, "bold");
        rightPanel.Add(membersHeader);

        _activeSeatsLbl = new TextLabel
        {
            Position = new Position(rightW - 260f, 30f),
            Size = new Size(228f, 30f),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 18.5f,
            TextColor = MutedText,
            HorizontalAlignment = HorizontalAlignment.End,
            VerticalAlignment = VerticalAlignment.Center
        };
        rightPanel.Add(_activeSeatsLbl);

        _membersList = new NuvioVerticalList(rightW - 48f, cardH - 96f, gap: 14f)
        {
            Position = new Position(24f, 78f),
            DefaultTopPadding = 10f,
            FirstRowTopPadding = 6f
        };
        rightPanel.Add(_membersList);

        UpdateCodeSlotVisuals();
        UpdateJoinStateVisuals();
    }

    public void BindTopExitView(View topPill)
    {
        _topNavReturnTarget = topPill;
        for (int c = 0; c < 8 && c < _keyButtons.Count; c++)
        {
            _keyButtons[c].UpFocusableView = topPill;
        }
        _joinSubmitBtn.UpFocusableView = topPill;
        _watchWithPartyBtn.UpFocusableView = topPill;
        if (_activeRightControls.Count > 0)
        {
            _activeRightControls[0].UpFocusableView = topPill;
        }
    }

    public View? GetPrimaryFocusView()
    {
        if (_state.Party is not null) return _watchWithPartyBtn;
        return _keyButtons.Count > 0 ? _keyButtons[0] : _joinSubmitBtn;
    }

    public View? GetResumeFocusView()
    {
        try
        {
            if (_lastFocusedView is not null && _lastFocusedView.Focusable && _lastFocusedView.GetParent() is not null)
            {
                bool inActive = _state.Party is not null;
                if (inActive && (_lastFocusedView == _watchWithPartyBtn || _activeRightControls.Contains(_lastFocusedView)))
                    return _lastFocusedView;
                if (!inActive && (_keyButtons.Contains(_lastFocusedView) || _lastFocusedView == _backspaceBtn || _lastFocusedView == _clearBtn || _lastFocusedView == _joinSubmitBtn))
                    return _lastFocusedView;
            }
        }
        catch { }
        return GetPrimaryFocusView();
    }

    public void UpdateState(PartyUiState state, bool isAvailable, bool canUse)
    {
        bool wasActive = _state.Party is not null;
        _state = state;
        _isAvailable = isAvailable;
        _canUse = canUse;

        if (state.Party is not null)
        {
            _joinContainer.Hide();
            _activeContainer.Show();
            RenderActiveParty(state.Party);
            if (!wasActive && Visibility)
            {
                FocusManager.Instance.SetCurrentFocusView(_watchWithPartyBtn);
            }
            if (Visibility && _topNavReturnTarget is not null)
            {
                _topNavReturnTarget.DownFocusableView = _watchWithPartyBtn;
            }
        }
        else
        {
            _activeContainer.Hide();
            _joinContainer.Show();
            _subtitleLbl.Text = "Entre em uma sessão com o código de um amigo";
            UpdateJoinStateVisuals();
            if (wasActive && Visibility)
            {
                FocusManager.Instance.SetCurrentFocusView(_keyButtons[0]);
            }
            if (Visibility && _topNavReturnTarget is not null)
            {
                _topNavReturnTarget.DownFocusableView = _keyButtons[0];
            }
        }
    }

    private void WireJoinKeyboardNavigation()
    {
        const int cols = 8;
        int rows = (_keyButtons.Count + cols - 1) / cols;
        for (int i = 0; i < _keyButtons.Count; i++)
        {
            int r = i / cols;
            int c = i % cols;
            var btn = _keyButtons[i];

            if (c > 0) btn.LeftFocusableView = _keyButtons[i - 1];
            else btn.KeyEvent += OnLeftEdgeOpenSidebar;

            if (c + 1 < cols && i + 1 < _keyButtons.Count) btn.RightFocusableView = _keyButtons[i + 1];
            else btn.RightFocusableView = _joinSubmitBtn;

            if (r > 0) btn.UpFocusableView = _keyButtons[i - cols];
            else if (_topNavReturnTarget is not null) btn.UpFocusableView = _topNavReturnTarget;

            if (r + 1 < rows && i + cols < _keyButtons.Count) btn.DownFocusableView = _keyButtons[i + cols];
            else btn.DownFocusableView = c < 4 ? _backspaceBtn : _clearBtn;
        }

        _backspaceBtn.UpFocusableView = _keyButtons[24];
        _backspaceBtn.DownFocusableView = _backspaceBtn;
        _backspaceBtn.RightFocusableView = _clearBtn;
        _backspaceBtn.KeyEvent += OnLeftEdgeOpenSidebar;

        _clearBtn.UpFocusableView = _keyButtons[28];
        _clearBtn.DownFocusableView = _clearBtn;
        _clearBtn.LeftFocusableView = _backspaceBtn;
        _clearBtn.RightFocusableView = _joinSubmitBtn;

        _joinSubmitBtn.LeftFocusableView = _keyButtons[7];
        _joinSubmitBtn.RightFocusableView = _joinSubmitBtn;
        _joinSubmitBtn.DownFocusableView = _joinSubmitBtn;
    }

    private void AppendCodeChar(char c)
    {
        if (_state.Busy || _enteredCode.Length >= PartyCodeHelper.CodeLength) return;
        _enteredCode += c;
        _joinErrorLbl.Text = string.Empty;
        UpdateCodeSlotVisuals();
        if (_enteredCode.Length == PartyCodeHelper.CodeLength)
        {
            TriggerPreviewLookup(_enteredCode);
        }
        else
        {
            ClearPreview();
        }
    }

    private void BackspaceCode()
    {
        if (_state.Busy || _enteredCode.Length == 0) return;
        _enteredCode = _enteredCode[..^1];
        _joinErrorLbl.Text = string.Empty;
        ClearPreview();
        UpdateCodeSlotVisuals();
    }

    private void ClearCode()
    {
        if (_state.Busy) return;
        _enteredCode = string.Empty;
        _joinErrorLbl.Text = string.Empty;
        ClearPreview();
        UpdateCodeSlotVisuals();
    }

    private void UpdateCodeSlotVisuals()
    {
        for (int i = 0; i < PartyCodeHelper.CodeLength; i++)
        {
            bool filled = i < _enteredCode.Length;
            bool isNext = i == _enteredCode.Length;
            _codeSlots[i].Text = filled ? _enteredCode[i].ToString() : string.Empty;
            _codeSlotBoxes[i].BorderlineWidth = isNext ? 2f : 1.2f;
            _codeSlotBoxes[i].BorderlineColor = isNext
                ? Color.White
                : new Color(1f, 1f, 1f, filled ? 0.34f : 0.14f);
        }
        UpdateJoinStateVisuals();
    }

    private void ClearPreview()
    {
        try { _previewCts?.Cancel(); _previewCts?.Dispose(); } catch { }
        _previewCts = null;
        _preview = null;
        _previewArtImg.Opacity = 0f;
        _previewArtImg.ResourceUrl = string.Empty;
        _previewTitleLbl.Text = "Digite o código de 6 letras";
        _previewMetaLbl.Text = "Convide seus amigos. Cada um usa sua própria fonte, e todos assistem em sincronia.";
        _previewSeatsLbl.Text = string.Empty;
        UpdateBackdrop(null);
    }

    private void TriggerPreviewLookup(string code)
    {
        var handler = PreviewRequested;
        if (handler is null) return;
        try { _previewCts?.Cancel(); _previewCts?.Dispose(); } catch { }
        var cts = new CancellationTokenSource();
        _previewCts = cts;

        _previewTitleLbl.Text = $"Buscando sessão {PartyCodeHelper.Format(code)}...";
        _previewMetaLbl.Text = "Consultando informações da sala...";
        _previewSeatsLbl.Text = string.Empty;

        _ = Task.Run(async () =>
        {
            PartyPreview result;
            try
            {
                result = await handler(code, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch { result = new PartyPreview { Error = "network" }; }

            if (cts.IsCancellationRequested) return;
            UiThreadDispatcher.Post(() =>
            {
                if (!string.Equals(_enteredCode, code, StringComparison.Ordinal)) return;
                var err = PartyCodeHelper.ParseError(result.Error);
                if (err is null && result.Media is not null)
                {
                    _preview = result;
                    _previewTitleLbl.Text = FormatMediaTitle(result.Media);
                    var hostName = result.Host?.DisplayName;
                    _previewMetaLbl.Text = !string.IsNullOrWhiteSpace(hostName)
                        ? $"Organizada por {hostName}"
                        : "Sessão pronta para entrar";
                    _previewSeatsLbl.Text = result.MaxMembers > 0
                        ? $"{result.Members} de {result.MaxMembers} vagas"
                        : string.Empty;
                    var art = !string.IsNullOrWhiteSpace(result.Media.Background) ? result.Media.Background : result.Media.Poster;
                    if (!string.IsNullOrWhiteSpace(art))
                    {
                        _imageCache.LoadInto(_previewArtImg, art, isBackdrop: true, desiredWidth: 662, desiredHeight: 320, fadeInOnLoad: true);
                        UpdateBackdrop(art);
                    }
                    if (result.IsFull)
                    {
                        _joinErrorLbl.Text = FormatPartyError(PartyError.Full);
                    }
                    else if (Visibility)
                    {
                        FocusManager.Instance.SetCurrentFocusView(_joinSubmitBtn);
                    }
                }
                else if (err.HasValue)
                {
                    _preview = null;
                    _previewTitleLbl.Text = "Sessão não encontrada";
                    _previewMetaLbl.Text = FormatPartyError(err.Value);
                    _joinErrorLbl.Text = FormatPartyError(err.Value);
                }
                UpdateJoinStateVisuals();
            });
        });
    }

    private void OnSubmitJoin()
    {
        if (!_isAvailable)
        {
            _joinErrorLbl.Text = FormatPartyError(PartyError.Unavailable);
            return;
        }
        if (!_canUse)
        {
            _joinErrorLbl.Text = FormatPartyError(PartyError.SignInRequired);
            return;
        }
        if (!PartyCodeHelper.IsValid(_enteredCode) || _state.Busy)
        {
            _joinErrorLbl.Text = "Digite os 6 caracteres do código da sessão.";
            return;
        }
        var handler = JoinRequested;
        if (handler is null) return;

        var code = _enteredCode;
        _joinErrorLbl.Text = string.Empty;
        _joinSubmitLbl.Text = "Entrando...";

        _ = Task.Run(async () =>
        {
            var err = await handler(code).ConfigureAwait(false);
            UiThreadDispatcher.Post(() =>
            {
                _joinSubmitLbl.Text = "Entrar";
                if (err.HasValue)
                {
                    _joinErrorLbl.Text = FormatPartyError(err.Value);
                }
            });
        });
    }

    private void UpdateJoinStateVisuals()
    {
        if (!_isAvailable)
        {
            _joinErrorLbl.Text = FormatPartyError(PartyError.Unavailable);
        }
        else if (!_canUse)
        {
            _joinErrorLbl.Text = FormatPartyError(PartyError.SignInRequired);
        }
        _joinSubmitLbl.Text = _state.Busy ? "Entrando..." : "Entrar";
    }

    private void RenderActiveParty(ActiveParty party)
    {
        var hostName = party.FindMember(party.HostMemberId)?.DisplayName;
        _subtitleLbl.Text = !string.IsNullOrWhiteSpace(hostName)
            ? $"Organizada por {hostName}"
            : "Sessão ativa em sincronia";

        _activeMediaTitleLbl.Text = party.Media.Title;
        _activeMediaSubLbl.Text = party.Media.Season.HasValue && party.Media.Episode.HasValue
            ? $"T{party.Media.Season} E{party.Media.Episode}" + (string.IsNullOrWhiteSpace(party.Media.EpisodeTitle) ? string.Empty : $" — {party.Media.EpisodeTitle}")
            : "Filme em sincronia";

        var art = !string.IsNullOrWhiteSpace(party.Media.Background) ? party.Media.Background : party.Media.Poster;
        if (!string.IsNullOrWhiteSpace(art))
        {
            _imageCache.LoadInto(_activeArtImg, art, isBackdrop: true, desiredWidth: 746, desiredHeight: 276, fadeInOnLoad: true);
            UpdateBackdrop(art);
        }

        _activeCodeLbl.Text = PartyCodeHelper.Format(party.Code);
        _activeConnDot.BackgroundColor = party.Connected ? OnlineDot : ReconnectingDot;
        _activeConnLbl.Text = party.Connected ? "Conectado em tempo real" : "Reconectando...";
        _activeSeatsLbl.Text = $"{party.Members.Count} de {party.MaxMembers} vagas";

        RenderQr(party.InviteLink);

        // Rebuild right column list (members + host toggles + leave/end)
        var currentFocus = FocusManager.Instance.GetCurrentFocusView();
        int focusedIdx = _activeRightControls.IndexOf(currentFocus as NuvioFocusableCard ?? null!);

        _membersList.ClearEntries();
        _activeRightControls.Clear();

        float rowW = _membersList.SizeWidth;
        for (int i = 0; i < party.Members.Count; i++)
        {
            var m = party.Members[i];
            bool isHost = string.Equals(m.Id, party.HostMemberId, StringComparison.Ordinal);
            bool isSelf = string.Equals(m.Id, party.MemberId, StringComparison.Ordinal);
            party.Presence.TryGetValue(m.Id, out var presence);
            bool canRemove = party.IsHost && !isSelf;

            var card = CreateMemberRowCard(m, isHost, isSelf, presence, party.Media.Key, canRemove, rowW);
            _membersList.AddEntry(card, 84f, card);
            _activeRightControls.Add(card);
        }

        if (party.IsHost)
        {
            var hostOnlyCard = CreateToggleRowCard(
                "Só eu controlo a reprodução",
                "Os outros participantes ainda podem pausar ou voltar para si mesmos.",
                party.HostOnly,
                rowW,
                () => HostOnlyToggled?.Invoke(!party.HostOnly));
            _membersList.AddEntry(hostOnlyCard, 86f, hostOnlyCard);
            _activeRightControls.Add(hostOnlyCard);

            var shareCard = CreateToggleRowCard(
                "Compartilhar minha fonte",
                "Permite aos amigos usar o seu link do player (pode conter chave Debrid).",
                party.Sharing,
                rowW,
                () => SharingToggled?.Invoke(!party.Sharing));
            _membersList.AddEntry(shareCard, 86f, shareCard);
            _activeRightControls.Add(shareCard);
        }

        var leaveBtn = CreatePillButton("Sair da sessão", rowW, 60f, GlassTileBg, Color.White, Color.White, FocusedText, () => LeaveRequested?.Invoke());
        _membersList.AddEntry(leaveBtn, 60f, leaveBtn);
        _activeRightControls.Add(leaveBtn);

        if (party.IsHost)
        {
            var endBtn = CreatePillButton("Encerrar para todos", rowW, 60f, DangerBg, DangerFocusBg, new Color(1f, 0.78f, 0.76f, 1f), Color.White, () => EndRequested?.Invoke());
            _membersList.AddEntry(endBtn, 60f, endBtn);
            _activeRightControls.Add(endBtn);
        }

        // Strict D-pad wiring between left Watch button and right list
        _watchWithPartyBtn.RightFocusableView = _activeRightControls.Count > 0 ? _activeRightControls[0] : _watchWithPartyBtn;
        _watchWithPartyBtn.DownFocusableView = _watchWithPartyBtn;
        if (_topNavReturnTarget is not null) _watchWithPartyBtn.UpFocusableView = _topNavReturnTarget;

        for (int i = 0; i < _activeRightControls.Count; i++)
        {
            var ctrl = _activeRightControls[i];
            ctrl.LeftFocusableView = _watchWithPartyBtn;
            ctrl.RightFocusableView = ctrl;
            ctrl.UpFocusableView = i > 0 ? _activeRightControls[i - 1] : (_topNavReturnTarget ?? ctrl);
            ctrl.DownFocusableView = i + 1 < _activeRightControls.Count ? _activeRightControls[i + 1] : ctrl;
        }

        if (focusedIdx >= 0 && _activeRightControls.Count > 0 && Visibility)
        {
            var restore = _activeRightControls[Math.Clamp(focusedIdx, 0, _activeRightControls.Count - 1)];
            FocusManager.Instance.SetCurrentFocusView(restore);
        }
    }

    private NuvioFocusableCard CreateMemberRowCard(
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
            height: 84f,
            normalBackground: GlassTileBg,
            focusedBackground: Color.White,
            focusRingColor: Color.Transparent,
            cornerRadius: 20f,
            focusedScale: 1.02f,
            borderless: true);

        var avatarColor = !string.IsNullOrWhiteSpace(member.AvatarColor)
            ? NuvioThemeTokens.FromHex(member.AvatarColor)
            : NuvioThemeTokens.AccentOcean;
        var avatar = new View
        {
            Position = new Position(16f, 17f),
            Size = new Size(50f, 50f),
            BackgroundColor = avatarColor
        };
        NuvioUiComponents.ApplyRoundedCorners(avatar, 25f);
        var initial = string.IsNullOrWhiteSpace(member.DisplayName) ? "N" : member.DisplayName.Trim()[0].ToString().ToUpperInvariant();
        var initLbl = new TextLabel
        {
            Size = new Size(50f, 50f),
            Text = initial,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 21f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(initLbl, "bold");
        avatar.Add(initLbl);
        card.Add(avatar);

        string roleSuffix = isHost && isSelf ? " · Organizador · Você"
            : isHost ? " · Organizador"
            : isSelf ? " · Você"
            : string.Empty;

        var nameLbl = new TextLabel
        {
            Position = new Position(80f, 14f),
            Size = new Size(width - (canRemove ? 220f : 104f), 30f),
            Text = member.DisplayName + roleSuffix,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 21f,
            TextColor = Color.White,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(nameLbl, "bold");
        card.Add(nameLbl);

        var statusLbl = new TextLabel
        {
            Position = new Position(80f, 44f),
            Size = new Size(width - (canRemove ? 220f : 104f), 26f),
            Text = FormatMemberStatus(presence, partyMediaKey),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 16.5f,
            TextColor = SecondaryText,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        card.Add(statusLbl);

        TextLabel? actionLbl = null;
        if (canRemove)
        {
            actionLbl = new TextLabel
            {
                Position = new Position(width - 130f, 24f),
                Size = new Size(112f, 36f),
                Text = "Remover",
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 16.5f,
                TextColor = new Color(1f, 0.56f, 0.52f, 1f),
                HorizontalAlignment = HorizontalAlignment.End,
                VerticalAlignment = VerticalAlignment.Center
            };
            NuvioUiComponents.ApplyFontWeight(actionLbl, "bold");
            card.Add(actionLbl);
            card.Activated += (_, _) => RemoveMemberRequested?.Invoke(member.Id);
        }

        card.FocusGained += (_, _) =>
        {
            _lastFocusedView = card;
            nameLbl.TextColor = FocusedText;
            statusLbl.TextColor = new Color(0.14f, 0.16f, 0.20f, 0.85f);
            if (actionLbl is not null) actionLbl.TextColor = new Color(0.80f, 0.16f, 0.16f, 1f);
        };
        card.FocusLost += (_, _) =>
        {
            nameLbl.TextColor = Color.White;
            statusLbl.TextColor = SecondaryText;
            if (actionLbl is not null) actionLbl.TextColor = new Color(1f, 0.56f, 0.52f, 1f);
        };
        return card;
    }

    private NuvioFocusableCard CreateToggleRowCard(string title, string subtitle, bool enabled, float width, Action onToggle)
    {
        var card = new NuvioFocusableCard(
            width: width,
            height: 86f,
            normalBackground: GlassTileBg,
            focusedBackground: Color.White,
            focusRingColor: Color.Transparent,
            cornerRadius: 20f,
            focusedScale: 1.02f,
            borderless: true);

        var titleLbl = new TextLabel
        {
            Position = new Position(20f, 14f),
            Size = new Size(width - 132f, 30f),
            Text = title,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 20.5f,
            TextColor = Color.White,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(titleLbl, "bold");
        card.Add(titleLbl);

        var subLbl = new TextLabel
        {
            Position = new Position(20f, 44f),
            Size = new Size(width - 132f, 28f),
            Text = subtitle,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 15.5f,
            TextColor = SecondaryText,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        card.Add(subLbl);

        var pill = new View
        {
            Position = new Position(width - 96f, 25f),
            Size = new Size(76f, 36f),
            BackgroundColor = enabled ? OnlineDot : new Color(1f, 1f, 1f, 0.22f)
        };
        NuvioUiComponents.ApplyRoundedCorners(pill, 18f);
        var stateLbl = new TextLabel
        {
            Size = new Size(76f, 36f),
            Text = enabled ? "SIM" : "NÃO",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 14.5f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(stateLbl, "extraBold");
        pill.Add(stateLbl);
        card.Add(pill);

        card.FocusGained += (_, _) =>
        {
            _lastFocusedView = card;
            titleLbl.TextColor = FocusedText;
            subLbl.TextColor = new Color(0.14f, 0.16f, 0.20f, 0.85f);
            if (!enabled)
            {
                pill.BackgroundColor = new Color(0.12f, 0.14f, 0.18f, 0.24f);
                stateLbl.TextColor = FocusedText;
            }
        };
        card.FocusLost += (_, _) =>
        {
            titleLbl.TextColor = Color.White;
            subLbl.TextColor = SecondaryText;
            pill.BackgroundColor = enabled ? OnlineDot : new Color(1f, 1f, 1f, 0.22f);
            stateLbl.TextColor = Color.White;
        };
        card.Activated += (_, _) => onToggle();
        return card;
    }

    private NuvioFocusableCard CreateGlassKeyButton(string text, float width, float height, Action onActivate)
    {
        var btn = new NuvioFocusableCard(
            width: width,
            height: height,
            normalBackground: GlassTileBg,
            focusedBackground: Color.White,
            focusRingColor: Color.Transparent,
            cornerRadius: 18f,
            focusedScale: 1.07f,
            borderless: true);

        var lbl = new TextLabel
        {
            Size = new Size(width, height),
            Text = text,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 27f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(lbl, "bold");
        btn.Add(lbl);
        btn.FocusGained += (_, _) => { _lastFocusedView = btn; lbl.TextColor = FocusedText; };
        btn.FocusLost += (_, _) => lbl.TextColor = Color.White;
        btn.Activated += (_, _) => onActivate();
        return btn;
    }

    private NuvioFocusableCard CreatePillButton(string text, float width, float height, Color normalBg, Color focusBg, Color normalFg, Color focusFg, Action onActivate)
    {
        var btn = new NuvioFocusableCard(
            width: width,
            height: height,
            normalBackground: normalBg,
            focusedBackground: focusBg,
            focusRingColor: Color.Transparent,
            cornerRadius: height / 2f,
            focusedScale: 1.03f,
            borderless: true);

        var lbl = new TextLabel
        {
            Size = new Size(width, height),
            Text = text,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 21f,
            TextColor = normalFg,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(lbl, "bold");
        btn.Add(lbl);
        btn.FocusGained += (_, _) => { _lastFocusedView = btn; lbl.TextColor = focusFg; };
        btn.FocusLost += (_, _) => lbl.TextColor = normalFg;
        btn.Activated += (_, _) => onActivate();
        return btn;
    }

    private (NuvioFocusableCard Btn, TextLabel Lbl) CreatePrimaryButtonWithLabel(string text, float width, float height, Action onActivate)
    {
        var btn = new NuvioFocusableCard(
            width: width,
            height: height,
            normalBackground: new Color(1f, 1f, 1f, 0.20f),
            focusedBackground: Color.White,
            focusRingColor: Color.Transparent,
            cornerRadius: height / 2f,
            focusedScale: 1.03f,
            borderless: true);

        var lbl = new TextLabel
        {
            Size = new Size(width, height),
            Text = text,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 23f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(lbl, "bold");
        btn.Add(lbl);
        btn.FocusGained += (_, _) => { _lastFocusedView = btn; lbl.TextColor = FocusedText; };
        btn.FocusLost += (_, _) => lbl.TextColor = Color.White;
        btn.Activated += (_, _) => onActivate();
        return (btn, lbl);
    }

    private void UpdateBackdrop(string? url)
    {
        var clean = url?.Trim() ?? string.Empty;
        if (string.Equals(_lastBackdropUrl, clean, StringComparison.Ordinal)) return;
        _lastBackdropUrl = clean;
        if (string.IsNullOrEmpty(clean))
        {
            _backdropImg.Opacity = 0f;
            _backdropImg.ResourceUrl = string.Empty;
            return;
        }
        _imageCache.LoadInto(_backdropImg, clean, isBackdrop: true, desiredWidth: 960, desiredHeight: 540, fadeInOnLoad: true);
    }

    private void RenderQr(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload) || string.Equals(_lastQrPayload, payload, StringComparison.Ordinal)) return;
        _lastQrPayload = payload;
        try
        {
            var rgba = QrCodeEncoder.RenderRgba(payload, QrPixelSize, quietZoneModules: 2);
            using var pb = new PixelBuffer((uint)QrPixelSize, (uint)QrPixelSize, PixelFormat.RGBA8888);
            IntPtr dstPtr = pb.GetBuffer();
            if (dstPtr == IntPtr.Zero) return;

            Marshal.Copy(rgba, 0, dstPtr, rgba.Length);
            var nextPixelData = PixelBuffer.Convert(pb);
            var nextImageUrl = nextPixelData.GenerateUrl();

            _activeQrImg.ResourceUrl = nextImageUrl.ToString();

            var prevUrl = _qrImageUrl;
            var prevData = _qrPixelData;
            _qrImageUrl = nextImageUrl;
            _qrPixelData = nextPixelData;

            prevUrl?.Dispose();
            prevData?.Dispose();
        }
        catch { }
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

    internal static string FormatMediaTitle(PartyMedia media)
    {
        if (media.Season.HasValue && media.Episode.HasValue)
        {
            return $"{media.Title} · T{media.Season} E{media.Episode}";
        }
        return media.Title;
    }

    internal static string FormatMemberStatus(PartyPresence? presence, string partyMediaKey)
    {
        if (presence is null) return "Desconectado";
        if (!string.IsNullOrWhiteSpace(presence.MediaKey) &&
            !string.Equals(presence.MediaKey, partyMediaKey, StringComparison.Ordinal))
        {
            return "Assistindo a outro conteúdo";
        }
        return presence.Status switch
        {
            PartyMemberStatus.Ready => "Assistindo",
            PartyMemberStatus.Buffering => "Carregando vídeo",
            PartyMemberStatus.Loading => "Carregando",
            PartyMemberStatus.Behind => presence.BehindMs.HasValue && presence.BehindMs.Value > 0
                ? $"{FormatDurationShort(presence.BehindMs.Value)} de atraso"
                : "Atrasado",
            _ => "Escolhendo uma fonte"
        };
    }

    internal static string FormatDurationShort(long ms)
    {
        long sec = Math.Max(1L, ms / 1000L);
        if (sec < 60) return $"{sec}s";
        long min = sec / 60;
        long rem = sec % 60;
        return rem > 0 ? $"{min}m {rem}s" : $"{min}m";
    }

    internal static string FormatPartyError(PartyError error) => error switch
    {
        PartyError.NotFound => "Não encontramos nenhuma sessão com esse código.",
        PartyError.Full => "Esta sessão está lotada.",
        PartyError.Removed => "Você não pode entrar nesta sessão.",
        PartyError.Ended => "Esta sessão já foi encerrada.",
        PartyError.RateLimited => "Muitas tentativas. Tente novamente em alguns minutos.",
        PartyError.SignInRequired => "Entre na sua conta do Nuvio para assistir com amigos.",
        PartyError.Unavailable => "O recurso Assistir juntos não está disponível no momento.",
        _ => "Não foi possível conectar à sessão. Verifique sua conexão."
    };
}

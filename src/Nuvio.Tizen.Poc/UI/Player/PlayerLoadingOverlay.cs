using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Poc.Theme;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI.Player;

/// <summary>
/// Minimalist Nuvio TV-style playback loading screen:
/// pure black backdrop (#000000) with a single centered white radial spinner,
/// fading out smoothly once the first video frame renders.
/// </summary>
public sealed class PlayerLoadingOverlay : View
{
    private readonly View _spinnerHost;
    private Action? _onFadeInCompleted;
    private Animation? _spinAnim;
    private Animation? _fadeAnim;
    private bool _dismissing;

    public event Action? VideoReadyFadeStarted;

    public PlayerLoadingOverlay(PosterImageCache _)
    {
        Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight);
        Position = new Position(0, 0);
        BackgroundColor = Color.Black;

        _spinnerHost = CreateNuvioActivitySpinner(68f);
        _spinnerHost.Position = new Position(
            (NuvioThemeTokens.ViewportWidth - 68f) / 2f,
            (NuvioThemeTokens.ViewportHeight - 68f) / 2f);
        Add(_spinnerHost);

        Hide();
    }

    public static View CreateNuvioActivitySpinner(float size = 68f)
    {
        var host = new View
        {
            Size = new Size(size, size),
            BackgroundColor = Color.Transparent,
            PivotPoint = Position.PivotPointCenter,
            PositionUsesPivotPoint = false
        };

        int petals = size <= 36f ? 8 : 12;
        float radius = size * 0.34f;
        float petalW = Math.Max(2.2f, size * (petals <= 8 ? 0.105f : 0.082f));
        float petalH = Math.Max(6.5f, size * (petals <= 8 ? 0.27f : 0.25f));
        float center = size / 2f;

        for (int i = 0; i < petals; i++)
        {
            float angleDeg = i * (360f / petals);
            float rad = angleDeg * (MathF.PI / 180f);
            float alpha = 0.22f + 0.78f * ((float)(i + 1) / petals);

            float cx = center + MathF.Sin(rad) * radius;
            float cy = center - MathF.Cos(rad) * radius;

            var petal = new View
            {
                Size = new Size(petalW, petalH),
                Position = new Position(cx - petalW / 2f, cy - petalH / 2f),
                BackgroundColor = new Color(1f, 1f, 1f, alpha),
                CornerRadius = NuvioThemeTokens.UniformRadius(petalW / 2f),
                CornerRadiusPolicy = VisualTransformPolicyType.Absolute,
                PivotPoint = Position.PivotPointCenter,
                Orientation = new Rotation(new Radian(rad), PositionAxis.Z)
            };
            host.Add(petal);
        }

        return host;
    }

    public static Animation? StartSpinnerRotation(View spinner)
    {
        try
        {
            var anim = new Animation(950) { Looping = true };
            anim.AnimateBy(spinner, "Orientation", new Rotation(new Radian(MathF.PI * 2f), PositionAxis.Z));
            anim.Play();
            return anim;
        }
        catch
        {
            return null;
        }
    }

    public void ShowForRequest(
        StreamPlaybackRequest _,
        bool animateFadeIn = false,
        float startOpacity = 0.01f,
        Action? onFadeInCompleted = null)
    {
        StopAnimations();
        _dismissing = false;
        _onFadeInCompleted = onFadeInCompleted;
        Show();
        RaiseToTop();
        _spinAnim = StartSpinnerRotation(_spinnerHost);

        if (animateFadeIn && startOpacity < 0.96f)
        {
            float clampedStart = Math.Clamp(startOpacity, 0.01f, 0.95f);
            int remainingMs = Math.Clamp((int)MathF.Round(280f * (1f - clampedStart)), 120, 280);
            try
            {
                Opacity = clampedStart;
                var anim = new Animation(remainingMs)
                {
                    DefaultAlphaFunction = UiAnimationHelper.SmoothDecelCurve()
                };
                anim.AnimateTo(this, "Opacity", 1.0f);
                anim.Finished += (_, _) =>
                {
                    if (ReferenceEquals(_fadeAnim, anim)) _fadeAnim = null;
                    try { anim.Dispose(); } catch { }
                    if (!_dismissing)
                    {
                        Opacity = 1.0f;
                        InvokeFadeInCompletedOnce();
                    }
                };
                _fadeAnim = anim;
                anim.Play();
                return;
            }
            catch
            {
                Opacity = 1.0f;
            }
        }

        Opacity = 1.0f;
        InvokeFadeInCompletedOnce();
    }

    private void InvokeFadeInCompletedOnce()
    {
        var cb = _onFadeInCompleted;
        _onFadeInCompleted = null;
        try { cb?.Invoke(); } catch { }
    }

    public void SetStatus(string _)
    {
        // Minimalist Nuvio TV loading keeps pure black + centered spinner without text clutter.
    }

    public void UpdateFromSnapshot(PlayerTelemetrySnapshot snapshot)
    {
        if (!Visibility || _dismissing) return;

        if (snapshot.HasVideoStarted)
        {
            FadeOutAndHide();
        }
    }

    public void HideImmediate()
    {
        StopAnimations();
        _onFadeInCompleted = null;
        _dismissing = false;
        Opacity = 1.0f;
        Hide();
    }

    private void FadeOutAndHide()
    {
        if (_dismissing || !Visibility) return;
        _dismissing = true;
        // Ensure dashboard underneath is hidden before fading out to the live hardware video plane
        InvokeFadeInCompletedOnce();
        try
        {
            VideoReadyFadeStarted?.Invoke();
        }
        catch { }
        try
        {
            _fadeAnim?.Stop();
            _fadeAnim?.Dispose();
            _fadeAnim = new Animation(240)
            {
                DefaultAlphaFunction = new AlphaFunction(AlphaFunction.BuiltinFunctions.EaseOut)
            };
            _fadeAnim.AnimateTo(this, "Opacity", 0.0f);
            _fadeAnim.Finished += (_, _) =>
            {
                StopSpin();
                Hide();
                Opacity = 1.0f;
                _dismissing = false;
            };
            _fadeAnim.Play();
        }
        catch
        {
            HideImmediate();
        }
    }

    private void StopSpin()
    {
        try
        {
            _spinAnim?.Stop();
            _spinAnim?.Dispose();
            _spinAnim = null;
        }
        catch { }
    }

    private void StopAnimations()
    {
        StopSpin();
        try
        {
            _fadeAnim?.Stop();
            _fadeAnim?.Dispose();
            _fadeAnim = null;
        }
        catch { }
    }
}

using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace FluentFlyoutWPF.Classes;

/// <summary>
/// Jelly-like hover and press animation.
/// Button: hover squashes it wider, press squashes it further, release springs it up
/// with the sides pulled in, wobbles and settles. Anchored at the bottom center,
/// like jelly sitting on a plate. Tuned in design/jelly-buttons/prototype.html.
/// Knob (seekbar thumb): same idea, anchored at the center, and hovering makes it
/// bounce once before it settles a little larger.
/// </summary>
public static class JellyEffect
{
    private sealed record Profile(
        bool AnchorBottom,
        double HoverX, double HoverY, double HoverMs, bool HoverBounce,
        double PressX, double PressY, double PressMs,
        double Stretch, double Pinch, double Wobble, double ReleaseMs);

    // Parameters chosen in the prototype (2026-12-08):
    // hoverFat 0.16, hoverSquash 0.10, hoverMs 300, pressFat 0.18, pressSquash 0.25, pressMs 90,
    // stretch 0.15, pinch 0.12, wobble 0.4, releaseMs 500, origin bottom.
    private static readonly Profile ButtonProfile = new(
        AnchorBottom: true,
        HoverX: 1.16, HoverY: 0.90, HoverMs: 300, HoverBounce: false,
        PressX: 1.18, PressY: 0.75, PressMs: 90,
        Stretch: 0.15, Pinch: 0.12, Wobble: 0.4, ReleaseMs: 500);

    private static readonly Profile KnobProfile = new(
        AnchorBottom: false,
        HoverX: 1.12, HoverY: 1.12, HoverMs: 420, HoverBounce: true,
        PressX: 1.22, PressY: 0.92, PressMs: 90,
        Stretch: 0.10, Pinch: 0.10, Wobble: 0.4, ReleaseMs: 450);

    // CSS ease-out and ease-in-out curves.
    private static readonly KeySpline EaseOut = new(0, 0, 0.58, 1);
    private static readonly KeySpline EaseInOut = new(0.42, 0, 0.58, 1);

    /// <summary>Button behavior, anchored at the bottom center.</summary>
    public static readonly DependencyProperty IsEnabledProperty =
        DependencyProperty.RegisterAttached(
            "IsEnabled", typeof(bool), typeof(JellyEffect),
            new PropertyMetadata(false, (d, e) => OnEnabledChanged(d, (bool)e.NewValue, ButtonProfile)));

    public static bool GetIsEnabled(DependencyObject obj) => (bool)obj.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(DependencyObject obj, bool value) => obj.SetValue(IsEnabledProperty, value);

    /// <summary>Knob behavior, anchored at the center, with a bounce on hover.</summary>
    public static readonly DependencyProperty IsKnobProperty =
        DependencyProperty.RegisterAttached(
            "IsKnob", typeof(bool), typeof(JellyEffect),
            new PropertyMetadata(false, (d, e) => OnEnabledChanged(d, (bool)e.NewValue, KnobProfile)));

    public static bool GetIsKnob(DependencyObject obj) => (bool)obj.GetValue(IsKnobProperty);

    public static void SetIsKnob(DependencyObject obj, bool value) => obj.SetValue(IsKnobProperty, value);

    private sealed class State
    {
        public required Profile Profile;
        public readonly ScaleTransform Scale = new(1, 1);
        public RotateTransform? Rotation;
        public bool Pressed;
    }

    private static readonly DependencyProperty StateProperty =
        DependencyProperty.RegisterAttached("State", typeof(State), typeof(JellyEffect), new PropertyMetadata(null));

    private static State? GetState(object sender) => (sender as DependencyObject)?.GetValue(StateProperty) as State;

    /// <summary>
    /// Rotates the element around its center while keeping the jelly scale
    /// (used for the widget's counter-rotation on vertical taskbars). Null removes the rotation.
    /// Falls back to a plain RenderTransform if the jelly effect is not enabled on the element.
    /// </summary>
    public static void SetRotation(FrameworkElement element, double? angle)
    {
        if (element.GetValue(StateProperty) is not State state)
        {
            element.RenderTransformOrigin = new Point(0.5, 0.5);
            element.RenderTransform = angle is double a ? new RotateTransform(a) : Transform.Identity;
            return;
        }

        state.Rotation = angle is double deg ? new RotateTransform(deg) : null;
        ApplyTransform(element, state);
    }

    private static void OnEnabledChanged(DependencyObject d, bool enabled, Profile profile)
    {
        if (d is not FrameworkElement element) return;

        if (enabled)
        {
            if (element.GetValue(StateProperty) is State) return;
            var state = new State { Profile = profile };
            element.SetValue(StateProperty, state);
            ApplyTransform(element, state);
            element.SizeChanged += OnSizeChanged;
            element.MouseEnter += OnMouseEnter;
            element.MouseLeave += OnMouseLeave;
            element.PreviewMouseLeftButtonDown += OnMouseDown;
            element.PreviewMouseLeftButtonUp += OnMouseUp;
            element.LostMouseCapture += OnLostMouseCapture;
        }
        else
        {
            if (element.GetValue(StateProperty) is not State state) return;
            element.SizeChanged -= OnSizeChanged;
            element.MouseEnter -= OnMouseEnter;
            element.MouseLeave -= OnMouseLeave;
            element.PreviewMouseLeftButtonDown -= OnMouseDown;
            element.PreviewMouseLeftButtonUp -= OnMouseUp;
            element.LostMouseCapture -= OnLostMouseCapture;
            state.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            state.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            element.ClearValue(StateProperty);
            element.RenderTransform = state.Rotation ?? Transform.Identity;
            element.RenderTransformOrigin = new Point(0.5, 0.5);
        }
    }

    // Scale and rotation have different anchors, so both use explicit centers and the origin stays at 0,0.
    private static void ApplyTransform(FrameworkElement element, State state)
    {
        UpdateCenters(element, state);
        element.RenderTransformOrigin = new Point(0, 0);
        if (state.Rotation == null)
        {
            element.RenderTransform = state.Scale;
        }
        else
        {
            var group = new TransformGroup();
            group.Children.Add(state.Scale);
            group.Children.Add(state.Rotation);
            element.RenderTransform = group;
        }
    }

    private static void UpdateCenters(FrameworkElement element, State state)
    {
        double w = element.ActualWidth > 0 ? element.ActualWidth : element.Width;
        double h = element.ActualHeight > 0 ? element.ActualHeight : element.Height;
        if (double.IsNaN(w) || double.IsNaN(h)) return;

        state.Scale.CenterX = w / 2;
        state.Scale.CenterY = state.Profile.AnchorBottom ? h : h / 2;
        if (state.Rotation != null)
        {
            state.Rotation.CenterX = w / 2;
            state.Rotation.CenterY = h / 2;
        }
    }

    private static void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is FrameworkElement element && GetState(sender) is State state)
            UpdateCenters(element, state);
    }

    private static void OnMouseEnter(object sender, MouseEventArgs e)
    {
        if (GetState(sender) is not State state || state.Pressed) return;
        Profile p = state.Profile;
        if (p.HoverBounce)
            Wobble(state, p.HoverMs, p.HoverX, p.HoverY,
                (p.HoverX + 0.12, p.HoverY - 0.08), (p.HoverX - 0.08, p.HoverY + 0.08), (p.HoverX + 0.03, p.HoverY - 0.03));
        else
            AnimateTo(state, p.HoverX, p.HoverY, p.HoverMs);
    }

    private static void OnMouseLeave(object sender, MouseEventArgs e)
    {
        if (GetState(sender) is State state && !state.Pressed)
            AnimateTo(state, 1, 1, 300);
    }

    private static void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (GetState(sender) is not State state) return;
        state.Pressed = true;
        AnimateTo(state, state.Profile.PressX, state.Profile.PressY, state.Profile.PressMs);
    }

    private static void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement element || GetState(sender) is not State state || !state.Pressed) return;
        state.Pressed = false;

        // While the element holds mouse capture, IsMouseOver is not reliable; test the position instead.
        Point p = e.GetPosition(element);
        bool inside = p.X >= 0 && p.Y >= 0 && p.X <= element.ActualWidth && p.Y <= element.ActualHeight;
        Release(state, inside);
    }

    private static void OnLostMouseCapture(object sender, MouseEventArgs e)
    {
        // Capture lost without a mouse-up (e.g. window deactivated while pressed).
        if (sender is not UIElement element || GetState(sender) is not State state || !state.Pressed) return;
        state.Pressed = false;
        Release(state, element.IsMouseOver);
    }

    private static void Release(State state, bool hovered)
    {
        Profile p = state.Profile;
        double restX = hovered ? p.HoverX : 1;
        double restY = hovered ? p.HoverY : 1;
        double w = p.Wobble;
        double w2 = p.Wobble * p.Wobble;
        Wobble(state, p.ReleaseMs, restX, restY,
            (1 - p.Pinch, 1 + p.Stretch),
            (1 + p.Pinch * w, 1 - p.Stretch * w),
            (1 - p.Pinch * w2, 1 + p.Stretch * w2));
    }

    // Three wobble frames at 30% / 55% / 78% of the duration, then the rest shape.
    private static void Wobble(State state, double ms, double restX, double restY,
        (double X, double Y) a, (double X, double Y) b, (double X, double Y) c)
    {
        if (!SystemParameters.ClientAreaAnimation)
        {
            SetImmediately(state.Scale, restX, restY);
            return;
        }

        var x = new DoubleAnimationUsingKeyFrames { Duration = Ms(ms) };
        x.KeyFrames.Add(new LinearDoubleKeyFrame(a.X, KeyTime.FromPercent(0.30)));
        x.KeyFrames.Add(new SplineDoubleKeyFrame(b.X, KeyTime.FromPercent(0.55), EaseInOut));
        x.KeyFrames.Add(new SplineDoubleKeyFrame(c.X, KeyTime.FromPercent(0.78), EaseInOut));
        x.KeyFrames.Add(new SplineDoubleKeyFrame(restX, KeyTime.FromPercent(1.0), EaseInOut));

        var y = new DoubleAnimationUsingKeyFrames { Duration = Ms(ms) };
        y.KeyFrames.Add(new LinearDoubleKeyFrame(a.Y, KeyTime.FromPercent(0.30)));
        y.KeyFrames.Add(new SplineDoubleKeyFrame(b.Y, KeyTime.FromPercent(0.55), EaseInOut));
        y.KeyFrames.Add(new SplineDoubleKeyFrame(c.Y, KeyTime.FromPercent(0.78), EaseInOut));
        y.KeyFrames.Add(new SplineDoubleKeyFrame(restY, KeyTime.FromPercent(1.0), EaseInOut));

        state.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, x, HandoffBehavior.SnapshotAndReplace);
        state.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, y, HandoffBehavior.SnapshotAndReplace);
    }

    private static void AnimateTo(State state, double toX, double toY, double ms)
    {
        if (!SystemParameters.ClientAreaAnimation)
        {
            SetImmediately(state.Scale, toX, toY);
            return;
        }

        state.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, EaseTo(toX, ms), HandoffBehavior.SnapshotAndReplace);
        state.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, EaseTo(toY, ms), HandoffBehavior.SnapshotAndReplace);
    }

    private static DoubleAnimationUsingKeyFrames EaseTo(double to, double ms)
    {
        var anim = new DoubleAnimationUsingKeyFrames { Duration = Ms(ms) };
        anim.KeyFrames.Add(new SplineDoubleKeyFrame(to, KeyTime.FromPercent(1.0), EaseOut));
        return anim;
    }

    private static void SetImmediately(ScaleTransform scale, double x, double y)
    {
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        scale.ScaleX = x;
        scale.ScaleY = y;
    }

    private static Duration Ms(double ms) => new(TimeSpan.FromMilliseconds(ms));
}

using FluentFlyout.Classes.Settings;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace FluentFlyoutWPF;

/// <summary>
/// Fork: hover glow of the media flyout. A thin line on one edge plus a glow fading inward from it,
/// in the song color. The edge is the top, or the seam with the taskbar widget while the widget is
/// attached; then hovering either of the two lights both (the widget glows from its side of the seam).
/// The glow is strongest at a spot under the mouse pointer's tip (see GlowSpot).
/// </summary>
public partial class MainWindow
{
    private const double GlowLine = 2;   // thicker than the widget's: the window border covers part of it
    private const double WindowCornerRadius = 8; // Windows 11 rounded window corners

    private const int AttachedHoverLeaveDelayMs = 150; // crossing the gap to the widget should not blink
    private System.Windows.Threading.DispatcherTimer? _glowLeaveTimer;
    private bool _glowHoverSelf;
    private bool _glowHoverPartner;
    private Color? _glowSongColor;
    private readonly FluentFlyoutWPF.Classes.GlowSpot _glowSpot = new();

    private void SetUpHoverGlow()
    {
        MouseEnter += (_, _) =>
        {
            _glowLeaveTimer?.Stop();
            SetSelfHover(true);
        };
        MouseLeave += (_, _) =>
        {
            if (taskbarWindow?.AttachedSide == null)
            {
                SetSelfHover(false);
                return;
            }
            if (_glowLeaveTimer == null)
            {
                _glowLeaveTimer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(AttachedHoverLeaveDelayMs)
                };
                _glowLeaveTimer.Tick += (_, _) =>
                {
                    _glowLeaveTimer.Stop();
                    SetSelfHover(false);
                };
            }
            _glowLeaveTimer.Stop();
            _glowLeaveTimer.Start();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) return;
            _glowLeaveTimer?.Stop();
            SetSelfHover(false); // hidden under the mouse: no MouseLeave
        };
    }

    private void SetSelfHover(bool hovered)
    {
        if (_glowHoverSelf == hovered) return;
        _glowHoverSelf = hovered;
        UpdateHoverGlow();
        taskbarWindow?.Widget.SetPartnerHover(hovered);
    }

    /// <summary>The taskbar widget tells the flyout whether the mouse is over it.</summary>
    internal void SetPartnerHover(bool hovered)
    {
        if (_glowHoverPartner == hovered) return;
        _glowHoverPartner = hovered;
        UpdateHoverGlow();
    }

    private void SetGlowSongColor(Color? color)
    {
        _glowSongColor = color;
        if (_glowHoverSelf || _glowHoverPartner)
            UpdateHoverGlow();
    }

    private void UpdateHoverGlow()
    {
        string? side = taskbarWindow?.AttachedSide;
        bool on = _glowHoverSelf || (_glowHoverPartner && side != null && IsVisible);
        if (!on)
        {
            _glowSpot.Stop();
            AnimateGlowOpacity(0);
            return;
        }

        var light = SettingsManager.Current;
        Color c;
        byte glowAlpha;
        if (_glowSongColor is Color song)
        {
            c = song;
            glowAlpha = ToGlowAlpha(light.HoverLightFlyoutGlowAlpha);
        }
        else
        {
            WindowsThemeDetector.GetWindowsTheme(out _, out var systemTheme);
            c = systemTheme == WindowsThemeDetector.ThemeMode.Dark ? Colors.White : Color.FromRgb(0x40, 0x40, 0x40);
            glowAlpha = ToGlowAlpha(light.HoverLightFlyoutGlowAlpha * (0x26 / (double)0x6B)); // white/grey needs far less
        }
        double glowDepth = Math.Max(0, light.HoverLightFlyoutEdgeDepth);

        // The widget sits on this side of the flyout, so the seam is the flyout's edge on that side.
        string edge = side ?? "top";
        var (line, start, end, horizontal, vertical) = edge switch
        {
            "bottom" => (new Thickness(0, 0, 0, GlowLine), new Point(0.5, 1), new Point(0.5, 0), HorizontalAlignment.Stretch, VerticalAlignment.Bottom),
            "left" => (new Thickness(GlowLine, 0, 0, 0), new Point(0, 0.5), new Point(1, 0.5), HorizontalAlignment.Left, VerticalAlignment.Stretch),
            "right" => (new Thickness(0, 0, GlowLine, 0), new Point(1, 0.5), new Point(0, 0.5), HorizontalAlignment.Right, VerticalAlignment.Stretch),
            _ => (new Thickness(0, GlowLine, 0, 0), new Point(0.5, 0), new Point(0.5, 1), HorizontalAlignment.Stretch, VerticalAlignment.Top),
        };
        bool across = edge is "left" or "right";
        FlyoutGlow.Width = across ? glowDepth : double.NaN;
        FlyoutGlow.Height = across ? double.NaN : glowDepth;
        FlyoutGlow.HorizontalAlignment = horizontal;
        FlyoutGlow.VerticalAlignment = vertical;
        // The window's content overhangs its visible area (measured 12-08 at 150% scaling: 1.33 DIP on the
        // top and left, 0.67 on the right and bottom), and the window draws a 1 px border over its edge.
        // Inset the line and the outline per side so they sit just inside the edge all around.
        var inset = new Thickness(1);
        try
        {
            if (FlyoutRing.Parent is FrameworkElement root)
            {
                Point origin = root.TranslatePoint(new Point(0, 0), this);
                inset = new Thickness(
                    1 + Math.Max(0, -origin.X),
                    1 + Math.Max(0, -origin.Y),
                    1 + Math.Max(0, origin.X + root.ActualWidth - ActualWidth),
                    1 + Math.Max(0, origin.Y + root.ActualHeight - ActualHeight));
            }
        }
        catch (InvalidOperationException) { }
        FlyoutLine.Margin = inset;
        FlyoutRing.Margin = inset;
        double maxInset = Math.Max(Math.Max(inset.Left, inset.Top), Math.Max(inset.Right, inset.Bottom));
        FlyoutRing.CornerRadius = new CornerRadius(Math.Max(0, WindowCornerRadius - maxInset));

        // On the seam edge an even line and glow; on every edge the outline lit near the pointer, with a
        // glow reaching in from there. Strengths and sizes are the HoverLight* settings.
        FlyoutLine.BorderThickness = line;
        FlyoutLine.BorderBrush = new SolidColorBrush(Color.FromArgb(ToGlowAlpha(light.HoverLightFlyoutLineAlpha), c.R, c.G, c.B));
        FlyoutRing.BorderThickness = new Thickness(Math.Clamp(light.HoverLightFlyoutRingWidth, 0.25, 6));
        FlyoutGlow.Background = new LinearGradientBrush(
            new GradientStopCollection
            {
                new GradientStop(Color.FromArgb((byte)Math.Round(glowAlpha * FluentFlyoutWPF.Classes.GlowSpot.BaseLevel), c.R, c.G, c.B), 0),
                new GradientStop(Color.FromArgb(0, c.R, c.G, c.B), 1),
            },
            start, end);
        _glowSpot.TrackRing(FlyoutRing, Color.FromArgb(ToGlowAlpha(light.HoverLightFlyoutRingAlpha), c.R, c.G, c.B), light.HoverLightFlyoutRingRadius,
            FlyoutSpotGlow, Color.FromArgb(glowAlpha, c.R, c.G, c.B), light.HoverLightFlyoutGlowRadius);
        _glowSpot.Start();
        AnimateGlowOpacity(1);
    }

    private static byte ToGlowAlpha(double value) => (byte)Math.Clamp(Math.Round(value), 0, 255);

    private void AnimateGlowOpacity(double to)
    {
        var fade = new DoubleAnimation
        {
            To = to,
            Duration = TimeSpan.FromMilliseconds(200),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        FlyoutGlow.BeginAnimation(OpacityProperty, fade);
        FlyoutSpotGlow.BeginAnimation(OpacityProperty, fade);
        FlyoutLine.BeginAnimation(OpacityProperty, fade);
        FlyoutRing.BeginAnimation(OpacityProperty, fade);
    }
}

using FluentFlyout.Classes.Settings;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using static FluentFlyout.Classes.NativeMethods;

namespace FluentFlyoutWPF.Classes;

/// <summary>
/// Fork: hover light that follows the mouse pointer's tip. A ring (see <see cref="TrackRing"/>) lights the
/// point of an element's outline nearest the pointer; the spot travels along the outline, so it runs around
/// corners rather than jumping. Optionally a glow layer gets a soft radial glow at the same spot, reaching
/// into the element. The pointer is read from the screen, so the attached widget and flyout each light the
/// point of their own outline nearest it, and the two spots line up across the seam.
/// </summary>
internal sealed class GlowSpot
{
    // The tuning lives in the settings (HoverLight*, defaults tuned 12-08 on design/glow-tuning).
    // A ring is at full strength while the pointer is inside its element. Outside (over the other
    // window) it fades with the pointer's distance to the outline: full up to RingNear, gone at RingFar.

    /// <summary>Strength of the even glow on the seam edge, of the spot glow's.</summary>
    public static double BaseLevel => Math.Clamp(SettingsManager.Current.HoverLightBaseLevel, 0, 1);

    // Spot profile from the center outward: a bell curve, sampled, exactly zero at the end.
    private const int Samples = 7;

    private readonly Dictionary<Border, Ring> _rings = new();
    private bool _running;
    private bool _snap;
    private TimeSpan _lastFrame;

    private sealed class Ring
    {
        public required RadialGradientBrush Brush;
        public double Radius;
        public Border? GlowLayer;
        public RadialGradientBrush? GlowBrush;
        public double Along;   // smoothed spot position along the outline, DIP clockwise from the top-left
        public bool Fresh = true;
    }

    private static double[] BuildProfile()
    {
        var profile = new double[Samples];
        double sigma = Math.Clamp(SettingsManager.Current.HoverLightSpotSigma, 0.05, 2); // of the radius
        for (int i = 0; i < Samples; i++)
        {
            double d = (double)i / (Samples - 1);
            profile[i] = i == Samples - 1 ? 0 : Math.Exp(-d * d / (2 * sigma * sigma));
        }
        return profile;
    }

    private static RadialGradientBrush CreateSpotBrush(Color color, double radius)
    {
        double[] profile = BuildProfile();
        var stops = new GradientStopCollection(Samples);
        for (int i = 0; i < Samples; i++)
        {
            byte a = (byte)Math.Round(color.A * profile[i]);
            stops.Add(new GradientStop(Color.FromArgb(a, color.R, color.G, color.B), (double)i / (Samples - 1)));
        }
        return new RadialGradientBrush(stops)
        {
            MappingMode = BrushMappingMode.Absolute,
            RadiusX = radius,
            RadiusY = radius,
            Center = new Point(-1e6, -1e6), // until placed: off the element
            GradientOrigin = new Point(-1e6, -1e6),
        };
    }

    /// <summary>
    /// Lights the ring's outline (its border, all sides) in <paramref name="color"/> around the point nearest
    /// the pointer, in a spot of <paramref name="radius"/> DIP. With <paramref name="glowLayer"/>, that layer's
    /// background gets a radial glow in <paramref name="glowColor"/> of <paramref name="glowRadius"/> DIP at
    /// the same spot.
    /// </summary>
    public void TrackRing(Border ring, Color color, double radius, Border? glowLayer = null, Color glowColor = default, double glowRadius = 0)
    {
        var brush = CreateSpotBrush(color, radius);
        ring.BorderBrush = brush;
        if (!_rings.TryGetValue(ring, out var state))
        {
            state = new Ring { Brush = brush };
            _rings[ring] = state;
        }
        state.Brush = brush; // a new color keeps where the spot is
        state.Radius = radius;

        if (glowLayer != null)
        {
            state.GlowLayer = glowLayer;
            state.GlowBrush = CreateSpotBrush(glowColor, glowRadius);
            glowLayer.Background = state.GlowBrush;
        }
        else
        {
            state.GlowLayer = null;
            state.GlowBrush = null;
        }

        if (_running && !state.Fresh)
            PlaceRing(ring, state, null, 1);
    }

    public void Start()
    {
        if (_running) return;
        _running = true;
        _snap = true;
        foreach (var ring in _rings.Values)
            ring.Fresh = true; // a new hover starts at the pointer, not where the last one ended
        CompositionTarget.Rendering += OnRendering;
        Step(TimeSpan.Zero);
    }

    public void Stop()
    {
        if (!_running) return;
        _running = false;
        CompositionTarget.Rendering -= OnRendering;
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        var time = e is RenderingEventArgs r ? r.RenderingTime : TimeSpan.Zero;
        if (time == _lastFrame) return; // Rendering can fire more than once per frame
        Step(time);
    }

    private void Step(TimeSpan time)
    {
        if (!GetCursorPos(out POINT cursor)) return;
        var screen = new Point(cursor.X, cursor.Y);

        double dt = (time - _lastFrame).TotalMilliseconds;
        _lastFrame = time;
        double k;
        double followMs = SettingsManager.Current.HoverLightFollowMs;
        if (_snap || dt <= 0 || dt > 250 || followMs <= 0 || !SystemParameters.ClientAreaAnimation)
        {
            k = 1;
            _snap = false;
        }
        else
        {
            k = 1 - Math.Exp(-dt / followMs);
        }

        foreach (var (ring, state) in _rings)
            PlaceRing(ring, state, screen, k);
    }

    /// <summary>
    /// Moves a ring's spot toward the outline point nearest the pointer, along the outline.
    /// <paramref name="cursor"/> null keeps the spot where it is (new brushes only).
    /// </summary>
    private static void PlaceRing(Border ring, Ring state, Point? cursor, double k)
    {
        double w = ring.ActualWidth, h = ring.ActualHeight;
        if (w <= 0 || h <= 0) return;
        double perimeter = 2 * (w + h);

        if (cursor is Point screen)
        {
            Point p;
            try
            {
                if (PresentationSource.FromVisual(ring) == null) return;
                p = ring.PointFromScreen(screen); // handles DPI and the vertical widget's rotation
            }
            catch (InvalidOperationException)
            {
                return;
            }

            // nearest outline point (the rounded corners are small enough to treat as square)
            double x = Math.Clamp(p.X, 0, w), y = Math.Clamp(p.Y, 0, h);
            bool inside = x == p.X && y == p.Y;
            if (x > 0 && x < w && y > 0 && y < h) // inside: go to the nearest side
            {
                double left = x, right = w - x, top = y, bottom = h - y;
                double min = Math.Min(Math.Min(left, right), Math.Min(top, bottom));
                if (min == top) y = 0;
                else if (min == bottom) y = h;
                else if (min == left) x = 0;
                else x = w;
            }
            double target = ToAlong(x, y, w, h);
            double distance = Math.Sqrt((p.X - x) * (p.X - x) + (p.Y - y) * (p.Y - y));

            if (state.Fresh)
            {
                state.Along = target;
                state.Fresh = false;
            }
            else
            {
                double delta = target - state.Along; // the shorter way around
                delta -= perimeter * Math.Round(delta / perimeter);
                state.Along = (state.Along + delta * k) % perimeter;
                if (state.Along < 0) state.Along += perimeter;
            }

            double far = Math.Max(1, SettingsManager.Current.HoverLightRingFar);
            double near = Math.Min(SettingsManager.Current.HoverLightRingNear, far - 1);
            state.Brush.Opacity = inside ? 1 : Math.Clamp((far - distance) / (far - near), 0, 1);
        }

        Point c = FromAlong(state.Along, w, h);
        state.Brush.Center = c;
        state.Brush.GradientOrigin = c;

        if (state.GlowLayer is Border layer && state.GlowBrush is RadialGradientBrush glow)
        {
            Point g;
            try
            {
                g = ring.TranslatePoint(c, layer);
            }
            catch (InvalidOperationException)
            {
                return;
            }
            glow.Center = g;
            glow.GradientOrigin = g;
            glow.Opacity = state.Brush.Opacity;
        }
    }

    // Position along the outline, clockwise from the top-left corner, and back.
    private static double ToAlong(double x, double y, double w, double h)
    {
        if (y <= 0) return x;               // top
        if (x >= w) return w + y;           // right
        if (y >= h) return w + h + (w - x); // bottom
        return 2 * w + h + (h - y);         // left
    }

    private static Point FromAlong(double s, double w, double h)
    {
        if (s < w) return new Point(s, 0);
        s -= w;
        if (s < h) return new Point(w, s);
        s -= h;
        if (s < w) return new Point(w - s, h);
        s -= w;
        return new Point(0, h - s);
    }
}

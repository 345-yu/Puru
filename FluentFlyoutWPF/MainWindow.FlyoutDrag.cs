// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using FluentFlyout.Classes.Settings;
using FluentFlyoutWPF.Classes;
using FluentFlyoutWPF.Classes.Utils;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using static FluentFlyout.Classes.NativeMethods;

namespace FluentFlyoutWPF;

/// <summary>
/// Fork change: the media flyout can be dragged with the mouse by any area without text or controls
/// (cover, background, gaps). It stays inside the work area, snaps to the screen edges and the horizontal center,
/// and reopens where it was left. Picking a position in the settings again discards the dragged position.
/// </summary>
public partial class MainWindow
{
    private const int FlyoutDragThresholdPx = 6;

    private static readonly string FlyoutPositionFile = Path.Combine(
        FluentFlyoutWPF.Classes.AppIdentity.DataFolder, "media-flyout-position.txt");

    private bool _flyoutDragPending;
    private bool _flyoutDragging;
    private POINT _flyoutDragStartCursor;
    private RECT _flyoutDragStartWindow;
    private string? _flyoutSnapWidgetSide;

    private void InitializeFlyoutDrag()
    {
        // The layout panels have no background, so the mouse falls through empty areas and only the
        // cover receives it. A transparent background makes them hit-testable without painting anything.
        if (Content is Panel root && root.Background == null)
            root.Background = Brushes.Transparent;

        PreviewMouseLeftButtonDown += Flyout_PreviewMouseLeftButtonDown;
        PreviewMouseMove += Flyout_PreviewMouseMove;
        PreviewMouseLeftButtonUp += Flyout_PreviewMouseLeftButtonUp;
        PreviewMouseRightButtonUp += Flyout_PreviewMouseRightButtonUp;
        LostMouseCapture += (s, e) =>
        {
            // Only our own capture ending matters (child controls losing capture bubble up here too)
            if (_flyoutDragging && ReferenceEquals(e.OriginalSource, this))
                FinishFlyoutDrag();
        };
    }

    /// <summary>
    /// Text and controls (buttons, the seekbar and similar) keep their own mouse behavior;
    /// everything else (cover, background, gaps) is a drag handle.
    /// </summary>
    private static bool IsTextOrInteractiveElement(DependencyObject? d)
    {
        while (d != null)
        {
            if (d is ButtonBase or RangeBase or Thumb or TextBoxBase or TextBlock)
                return true;
            if (d is Window)
                return false;

            d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return false;
    }

    private void Flyout_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (IsTextOrInteractiveElement(e.OriginalSource as DependencyObject))
            return;

        GetCursorPos(out _flyoutDragStartCursor);
        GetWindowRect(new WindowInteropHelper(this).Handle, out _flyoutDragStartWindow);
        _flyoutDragPending = true;
    }

    private void Flyout_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_flyoutDragPending && !_flyoutDragging)
            return;

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _flyoutDragPending = false;
            if (_flyoutDragging)
                FinishFlyoutDrag();
            return;
        }

        GetCursorPos(out POINT p);
        int dx = p.X - _flyoutDragStartCursor.X;
        int dy = p.Y - _flyoutDragStartCursor.Y;

        if (!_flyoutDragging)
        {
            if (Math.Abs(dx) < FlyoutDragThresholdPx && Math.Abs(dy) < FlyoutDragThresholdPx)
                return; // still a click

            _flyoutDragPending = false;
            _flyoutDragging = true;
            StopFlyoutGlide(); // the mouse takes over
            CaptureMouse();
        }

        var (x, y) = ConstrainFlyoutPosition(_flyoutDragStartWindow.Left + dx, _flyoutDragStartWindow.Top + dy, p, out _flyoutSnapWidgetSide);
        WindowHelper.SetPosition(this, x, y);
        taskbarWindow?.FollowFlyout(); // an attached widget moves along
        e.Handled = true;
    }

    /// <summary>Right-click on the flyout detaches an attached taskbar widget.</summary>
    private void Flyout_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (taskbarWindow?.DetachFromFlyout() == true)
            e.Handled = true;
    }

    private void Flyout_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _flyoutDragPending = false;
        if (!_flyoutDragging)
            return;

        e.Handled = true; // the release ends the drag, it is not a click
        FinishFlyoutDrag();
    }

    private void FinishFlyoutDrag()
    {
        if (!_flyoutDragging)
            return;
        _flyoutDragging = false;
        if (IsMouseCaptured)
            ReleaseMouseCapture();

        Rect win = WindowHelper.GetPlacement(this);
        SaveFlyoutPosition((int)win.Left, (int)win.Top);
        Logger.Info("Media flyout dragged to {X},{Y}", (int)win.Left, (int)win.Top);

        // Dropped on top of a free widget (e.g. after overshooting): the widget is pushed out and attaches
        if (taskbarWindow?.PushOutOfFlyout() == true)
        {
            _flyoutSnapWidgetSide = null;
        }
        // Dropped right next to a free widget: the widget attaches to the flyout
        else if (_flyoutSnapWidgetSide != null)
        {
            Logger.Info("Media flyout snapped to the taskbar widget: widget side={Side}", _flyoutSnapWidgetSide);
            taskbarWindow?.AttachToFlyout(_flyoutSnapWidgetSide);
            _flyoutSnapWidgetSide = null;
        }
        else
        {
            taskbarWindow?.OnFlyoutDragFinished();
        }
    }

    /// <summary>
    /// Called when the taskbar widget attaches to the flyout: moves the flyout, if needed, so that the
    /// flyout and the widget fit on screen together, and remembers that position.
    /// </summary>
    internal void KeepFlyoutGroupOnScreen()
    {
        Rect win = WindowHelper.GetPlacement(this);
        var center = new POINT { X = (int)(win.Left + win.Width / 2), Y = (int)(win.Top + win.Height / 2) };
        // Clamp only: no snapping here, so the pair does not jump when it already fits
        var (x, y) = ConstrainFlyoutPosition((int)win.Left, (int)win.Top, center, snapToTargets: false);
        if (x == (int)win.Left && y == (int)win.Top)
            return;

        GlideFlyoutTo(x, y);
        SaveFlyoutPosition(x, y);
        Logger.Info("Media flyout moves to {X},{Y} to fit the attached widget", x, y);
    }

    // Short eased glide of the flyout (used when it makes room for the attached widget)
    private const double FlyoutGlideMs = 220;
    private bool _flyoutGliding;
    private int _flyoutGlideFromX, _flyoutGlideFromY, _flyoutGlideToX, _flyoutGlideToY;
    private readonly System.Diagnostics.Stopwatch _flyoutGlideClock = new();
    private VsyncTicker? _flyoutGlideTicker; // one step per screen refresh

    private void GlideFlyoutTo(int x, int y)
    {
        Rect win = WindowHelper.GetPlacement(this);
        if (SettingsManager.Current.FlyoutAnimationSpeed == 0)
        {
            StopFlyoutGlide();
            WindowHelper.SetPosition(this, x, y);
            taskbarWindow?.FollowFlyout();
            taskbarWindow?.SaveAttachedPlacement();
            return;
        }

        _flyoutGlideFromX = (int)win.Left;
        _flyoutGlideFromY = (int)win.Top;
        _flyoutGlideToX = x;
        _flyoutGlideToY = y;
        _flyoutGlideClock.Restart();
        _flyoutGliding = true;
        _flyoutGlideTicker ??= new VsyncTicker(Dispatcher, FlyoutGlideStep);
        _flyoutGlideTicker.Start();
    }

    private void StopFlyoutGlide()
    {
        if (!_flyoutGliding)
            return;
        _flyoutGliding = false;
        _flyoutGlideTicker?.Stop();
    }

    private void FlyoutGlideStep()
    {
        if (!_flyoutGliding)
        {
            _flyoutGlideTicker?.Stop();
            return;
        }

        double p = Math.Clamp(_flyoutGlideClock.Elapsed.TotalMilliseconds / FlyoutGlideMs, 0, 1);
        double eased = 1 - Math.Pow(1 - p, 3); // ease-out cubic
        int nx = (int)Math.Round(_flyoutGlideFromX + (_flyoutGlideToX - _flyoutGlideFromX) * eased);
        int ny = (int)Math.Round(_flyoutGlideFromY + (_flyoutGlideToY - _flyoutGlideFromY) * eased);
        WindowHelper.SetPosition(this, nx, ny);
        taskbarWindow?.FollowFlyout(); // the attached widget springs along

        if (p >= 1)
        {
            StopFlyoutGlide();
            taskbarWindow?.SaveAttachedPlacement();
        }
    }

    /// <summary>
    /// Keeps the whole flyout inside the work area of the monitor under the cursor (physical pixels),
    /// then snaps it magnetically: to each edge at the same 16 DIP margin as the built-in positions,
    /// and to the horizontal center. Snapping applies while dragging, so the drop lands where it shows.
    /// With the taskbar widget attached, the flyout and the widget count as one block: the block stays
    /// on screen and its outer edges snap to the margins instead of the flyout's own edges.
    /// </summary>
    private (int x, int y) ConstrainFlyoutPosition(int x, int y, POINT cursor, bool snapToTargets = true)
        => ConstrainFlyoutPosition(x, y, cursor, out _, snapToTargets);

    /// <param name="widgetSide">Set when the flyout snapped onto a free (not attached) taskbar widget:
    /// the flyout side the widget is on, i.e. where it attaches if the flyout is dropped here.</param>
    private (int x, int y) ConstrainFlyoutPosition(int x, int y, POINT cursor, out string? widgetSide, bool snapToTargets = true)
    {
        widgetSide = null;
        var monitor = MonitorUtil.GetMonitor(cursor);
        Rect wa = monitor.workArea;
        Rect win = WindowHelper.GetPlacement(this);
        var (eL, eT, eR, eB) = taskbarWindow?.GetFlyoutGroupExtents() ?? (0, 0, 0, 0);

        int minX = (int)wa.Left + eL, maxX = Math.Max(minX, (int)(wa.Right - win.Width) - eR);
        int minY = (int)wa.Top + eT, maxY = Math.Max(minY, (int)(wa.Bottom - win.Height) - eB);
        x = Math.Clamp(x, minX, maxX);
        y = Math.Clamp(y, minY, maxY);

        if (!snapToTargets)
            return (x, y);

        double dpi = monitor.dpiX > 0 ? monitor.dpiX / 96.0 : 1.0;
        int margin = (int)(FlyoutEdgeMarginDip * dpi);
        int snap = (int)(FlyoutSnapDistanceDip * dpi);
        int centerX = (int)(wa.Left + (wa.Width - win.Width - eL - eR) / 2) + eL;

        x = SnapTo(x, snap, minX + margin, maxX - margin, centerX);
        y = SnapTo(y, snap, minY + margin, maxY - margin);

        // Magnet the other way round: the flyout is drawn onto a free taskbar widget, on the flyout side the
        // widget is on (see TaskbarWindow.SideOf), in either orientation: touching the end of a horizontal
        // widget attaches it beside the flyout, turned vertical. When the widget keeps its orientation the
        // flyout is also drawn toward centering on it. The pull is soft (see SoftPull) so the flyout never
        // jumps under the mouse; on drop the widget glides the rest of the way. This wins over the
        // screen-edge snapping.
        if (taskbarWindow != null && taskbarWindow.TryGetFreeWidgetRect(out RECT w, out bool vertical))
        {
            int gap = (int)(FlyoutWidgetGapDip * dpi);
            int range = (int)(FlyoutWidgetSnapDip * dpi);
            int fw = (int)win.Width, fh = (int)win.Height;
            bool alongX = x < w.Right && x + fw > w.Left;
            bool alongY = y < w.Bottom && y + fh > w.Top;
            var flyout = new RECT { Left = x, Top = y, Right = x + fw, Bottom = y + fh };

            switch (FluentFlyout.Windows.TaskbarWindow.SideOf(flyout, w.Left, w.Top, w.Right, w.Bottom))
            {
                case "bottom" when alongX: // flyout above the widget
                    int above = w.Top - gap - fh;
                    if (Math.Abs(y - above) <= range && above >= wa.Top) { y = SoftPull(y, above, range); widgetSide = "bottom"; }
                    break;
                case "top" when alongX: // flyout below the widget
                    int below = w.Bottom + gap;
                    if (Math.Abs(y - below) <= range && below + fh <= wa.Bottom) { y = SoftPull(y, below, range); widgetSide = "top"; }
                    break;
                case "right" when alongY: // flyout left of the widget
                    int leftOf = w.Left - gap - fw;
                    if (Math.Abs(x - leftOf) <= range && leftOf >= wa.Left) { x = SoftPull(x, leftOf, range); widgetSide = "right"; }
                    break;
                case "left" when alongY: // flyout right of the widget
                    int rightOf = w.Right + gap;
                    if (Math.Abs(x - rightOf) <= range && rightOf + fw <= wa.Right) { x = SoftPull(x, rightOf, range); widgetSide = "left"; }
                    break;
            }

            if (widgetSide is "top" or "bottom" && !vertical)
                x = SoftPull(x, (w.Left + w.Right) / 2 - fw / 2, range);
            else if (widgetSide is "left" or "right" && vertical)
                y = SoftPull(y, (w.Top + w.Bottom) / 2 - fh / 2, range);
        }
        return (x, y);
    }

    /// <summary>
    /// A soft magnet: within <paramref name="range"/> the value is drawn toward the target, by nothing at
    /// the edge of the range and almost fully when close (the remaining offset is d²/range). Continuous, so
    /// there is no jump when the magnet engages or lets go.
    /// </summary>
    internal static int SoftPull(int value, int target, int range)
    {
        int d = value - target;
        if (range <= 0 || Math.Abs(d) > range)
            return value;
        return target + (int)Math.Round(d * (double)Math.Abs(d) / range);
    }

    private const double FlyoutEdgeMarginDip = 16;
    private const double FlyoutSnapDistanceDip = 24;
    private const double FlyoutWidgetGapDip = 8;   // same gap as an attached widget
    private const double FlyoutWidgetSnapDip = 32; // same distance as attaching the widget to the flyout

    /// <summary>The flyout is being dragged (an attached widget then only moves along).</summary>
    internal bool IsFlyoutDragging => _flyoutDragging;

    /// <summary>Returns the nearest target within <paramref name="snap"/> pixels, or the value unchanged.</summary>
    private static int SnapTo(int value, int snap, params int[] targets)
    {
        int best = value;
        int bestDist = snap + 1;
        foreach (int t in targets)
        {
            int d = Math.Abs(value - t);
            if (d < bestDist)
            {
                best = t;
                bestDist = d;
            }
        }
        return best;
    }

    /// <summary>
    /// The dragged position, if any, and the monitor it is on. The position is only valid while the
    /// Position setting is the one it was dragged with.
    /// </summary>
    private bool TryLoadFlyoutPosition(out int x, out int y, out MonitorUtil.MonitorInfo monitor)
    {
        x = y = 0;
        monitor = default;
        try
        {
            if (!File.Exists(FlyoutPositionFile))
                return false;

            var parts = File.ReadAllText(FlyoutPositionFile).Trim().Split(' ');
            if (parts.Length != 3
                || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out x)
                || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out y)
                || !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int savedPosition))
                return false;

            if (savedPosition != SettingsManager.Current.Position)
            {
                // A position was picked in the settings after dragging: that choice wins
                File.Delete(FlyoutPositionFile);
                return false;
            }

            monitor = MonitorUtil.GetMonitor(new POINT { X = x, Y = y }, MonitorFromWindowFlags.DEFAULTTONULL);
            return monitor.workArea.Width > 0 && monitor.workArea.Height > 0;
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Could not read media flyout position; using the Position setting");
            return false;
        }
    }

    private static void SaveFlyoutPosition(int x, int y)
    {
        // Off the UI thread: this runs right as the attached widget starts gliding
        BackgroundFileWriter.Write(FlyoutPositionFile, string.Create(CultureInfo.InvariantCulture,
            $"{x} {y} {SettingsManager.Current.Position}"));
    }
}

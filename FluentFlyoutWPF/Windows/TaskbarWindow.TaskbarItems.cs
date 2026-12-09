// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using FluentFlyout.Classes.Settings;
using FluentFlyoutWPF.Classes.Utils;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using static FluentFlyout.Classes.NativeMethods;

namespace FluentFlyout.Windows;

/// <summary>
/// Fork: keeps the dragged (standalone) widget off the Windows taskbar's own buttons. The buttons (Start,
/// pinned and running apps, tray icons, clock...) are read with UI Automation while the taskbar is shown,
/// since an auto-hidden taskbar has no readable buttons. A widget in the taskbar's row that covers any of
/// them is pushed, with the jelly bounce, into the nearest free stretch of the row that fits it.
/// </summary>
public partial class TaskbarWindow
{
    private const int TaskbarItemsRefreshMs = 3000; // at most one query per 3 s while the taskbar is shown
    private const double TaskbarItemsMergeDip = 16; // buttons closer than this count as one block

    // Occupied stretches of the taskbar row (physical pixels, along X), and the shown taskbar they were read from
    private List<(int start, int end)> _taskbarItems = [];
    private RECT _taskbarItemsBand;
    private bool _taskbarItemsKnown;
    private bool _taskbarItemsQueryRunning;
    private long _taskbarItemsQueriedAt = long.MinValue / 2;

    /// <summary>Starts a background read of the taskbar's buttons if the taskbar is shown and the last
    /// read is old enough. Horizontal taskbars only.</summary>
    private void RefreshTaskbarItems(IntPtr taskbarHandle)
    {
        if (!StandaloneMode || taskbarHandle == IntPtr.Zero || _taskbarItemsQueryRunning)
            return;
        if (Environment.TickCount64 - _taskbarItemsQueriedAt < TaskbarItemsRefreshMs)
            return;
        if (!GetWindowRect(taskbarHandle, out RECT tb) || tb.Right - tb.Left <= tb.Bottom - tb.Top)
            return;

        // An auto-hidden taskbar sits mostly off-screen and exposes no buttons: wait until it is shown
        Rect mon = MonitorUtil.GetMonitor(taskbarHandle).monitorArea;
        if (tb.Top < mon.Top || tb.Bottom > mon.Bottom)
            return;

        _taskbarItemsQueriedAt = Environment.TickCount64;
        _taskbarItemsQueryRunning = true;
        var watch = System.Diagnostics.Stopwatch.StartNew();

        Task.Run(() =>
        {
            var rects = new List<Rect>();
            var root = AutomationElement.FromHandle(taskbarHandle);
            var buttons = root.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
            foreach (AutomationElement button in buttons)
            {
                Rect r = button.Current.BoundingRectangle;
                if (!r.IsEmpty && r.Width > 0 && r.Height > 0)
                    rects.Add(r);
            }
            return rects;
        }).ContinueWith(task => Dispatcher.BeginInvoke(() =>
        {
            _taskbarItemsQueryRunning = false;
            if (task.IsFaulted)
            {
                Logger.Warn(task.Exception?.GetBaseException(), "Reading the taskbar buttons failed");
                return;
            }
            OnTaskbarItemsRead(task.Result, tb, mon, watch.ElapsedMilliseconds);
        }));
    }

    private void OnTaskbarItemsRead(List<Rect> buttons, RECT tb, Rect mon, long ms)
    {
        double dpi = MonitorUtil.GetMonitor(new POINT { X = (tb.Left + tb.Right) / 2, Y = (tb.Top + tb.Bottom) / 2 }).dpiX / 96.0;
        int mergeGap = (int)(TaskbarItemsMergeDip * (dpi > 0 ? dpi : 1.0));
        int width = tb.Right - tb.Left;

        // Buttons inside the taskbar row; anything spanning half the taskbar is a container, not a button
        var spans = buttons
            .Where(r => r.Width < width / 2.0
                && r.Top + r.Height / 2 >= tb.Top && r.Top + r.Height / 2 <= tb.Bottom
                && r.Right > tb.Left && r.Left < tb.Right)
            .Select(r => (start: (int)Math.Floor(r.Left), end: (int)Math.Ceiling(r.Right)))
            .OrderBy(s => s.start)
            .ToList();

        // Nothing readable (e.g. read while the taskbar was sliding away): keep what was known and retry soon
        if (spans.Count == 0)
        {
            _taskbarItemsQueriedAt = long.MinValue / 2;
            return;
        }

        var merged = new List<(int start, int end)>();
        foreach (var s in spans)
        {
            if (merged.Count > 0 && s.start - merged[^1].end <= mergeGap)
                merged[^1] = (merged[^1].start, Math.Max(merged[^1].end, s.end));
            else
                merged.Add(s);
        }

        bool changed = !_taskbarItemsKnown || !merged.SequenceEqual(_taskbarItems)
            || tb.Top != _taskbarItemsBand.Top || tb.Bottom != _taskbarItemsBand.Bottom;
        _taskbarItems = merged;
        _taskbarItemsBand = tb;
        _taskbarItemsKnown = true;

        if (changed)
            Logger.Info("Taskbar buttons: {Blocks} ({Count} buttons, taskbar {L},{T},{R},{B}, read in {Ms} ms)",
                string.Join(" ", merged.Select(m => $"[{m.start}-{m.end}]")), spans.Count, tb.Left, tb.Top, tb.Right, tb.Bottom, ms);

        AvoidTaskbarItems("taskbar buttons read");
    }

    /// <summary>
    /// If the content (on-screen, physical pixels) lies in the taskbar's row and covers any taskbar button,
    /// the horizontal shift that moves it into the nearest free stretch of the row that fits it, keeping
    /// the attach gap from the buttons and the edge distance from the screen edges. False if it covers
    /// nothing, the buttons are not known yet, or no stretch is long enough.
    /// </summary>
    private bool TryAvoidTaskbarItems(int cl, int ct, int cr, int cb, Rect mon, double dpi, out int dx)
    {
        dx = 0;
        if (!CoversTaskbarItems(cl, ct, cr, cb, mon, dpi))
            return false;

        int margin = (int)(AttachGapDip * dpi);
        var blocked = _taskbarItems.Select(i => (start: i.start - margin, end: i.end + margin)).ToList();

        int edge = (int)(SettingsManager.Current.TaskbarWidgetEdgeDistance * dpi);
        int lo = (int)mon.Left + edge, hi = (int)mon.Right - edge;
        int len = cr - cl;
        int? best = null;

        int cursor = lo;
        foreach (var b in blocked.Append((start: hi, end: hi)))
        {
            int gapEnd = Math.Min(b.start, hi);
            if (gapEnd - cursor >= len)
            {
                int x = Math.Clamp(cl, cursor, gapEnd - len);
                if (best == null || Math.Abs(x - cl) < Math.Abs(best.Value))
                    best = x - cl;
            }
            cursor = Math.Max(cursor, b.end);
        }

        if (best is not int shift || shift == 0)
            return false;
        dx = shift;
        return true;
    }

    /// <summary>
    /// True if the content (on-screen, physical pixels) lies in the taskbar's row and covers a taskbar button
    /// or comes closer to one than the attach gap.
    /// </summary>
    private bool CoversTaskbarItems(int cl, int ct, int cr, int cb, Rect mon, double dpi)
    {
        if (!_taskbarItemsKnown || _taskbarItems.Count == 0)
            return false;

        RECT band = _taskbarItemsBand;
        if (cb <= band.Top || ct >= band.Bottom || band.Right <= mon.Left || band.Left >= mon.Right)
            return false; // not in this taskbar's row

        int margin = (int)(AttachGapDip * dpi);
        return _taskbarItems.Any(i => cr > i.start - margin && cl < i.end + margin);
    }

    /// <summary>Pushes the resting widget off the taskbar buttons, if it covers any (see TryAvoidTaskbarItems).</summary>
    private void AvoidTaskbarItems(string reason)
    {
        if (!StandaloneMode || _isClosing || _dragging || _springActive || _layoutVertical
            || _placement is not { Attach: null, Vertical: false } p || _lastContentRect == Rect.Empty)
            return;

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out RECT win))
            return;

        Rect c = _lastContentRect;
        int cl = win.Left + (int)c.Left, ct = win.Top + (int)c.Top;
        int cr = win.Left + (int)c.Right, cb = win.Top + (int)c.Bottom;
        var monitor = MonitorUtil.GetMonitor(hwnd);
        double dpi = monitor.dpiX > 0 ? monitor.dpiX / 96.0 : 1.0;
        if (!TryAvoidTaskbarItems(cl, ct, cr, cb, monitor.monitorArea, dpi, out int dx))
            return;

        // Shift from where the widget actually is: the saved Primary may lie past the screen end (the strip
        // is clamped onto the monitor), and shifting that would fall short
        int widgetStart = win.Left + (int)_lastWidgetRect.Left;
        Logger.Info("Widget moves off the taskbar buttons ({Reason}): {From}-{To} shifted {Dx}px", reason, cl, cr, dx);
        ApplyPlacement(p with { Primary = widgetStart + dx }, jellySide: dx < 0 ? "left" : "right");
        if (_springActive)
            _springReason = "taskbar";
    }
}

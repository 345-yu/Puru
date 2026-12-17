// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using FluentFlyout.Classes.Settings;
using FluentFlyoutWPF;
using FluentFlyoutWPF.Classes;
using FluentFlyoutWPF.Classes.Utils;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Windows.Media.Control;
using static FluentFlyout.Classes.NativeMethods;

namespace FluentFlyout.Windows;

/// <summary>
/// Interaction logic for TaskbarWindow.xaml
/// </summary>
public partial class TaskbarWindow : Window
{
    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

    private const double SmallTaskbarDetectionThreshold = 40;

    private readonly DispatcherTimer _timer;
    private readonly int _nativeWidgetsPadding = 216;
    private readonly double _scale = 0.9;

    private IntPtr _trayHandle;
    private AutomationElement? _widgetElement;
    private AutomationElement? _trayElement;
    private AutomationElement? _taskbarFrameElement;
    // reference to main window for flyout functions
    private MainWindow? _mainWindow;
    private int _lastSelectedMonitor = -1;
    private IntPtr _lastTaskbarHandle;
    private bool _positionUpdateInProgress;
    private bool _isClosing;
    private readonly Dictionary<string, Task> _pendingAutomationTasks = [];

    private GlobalSystemMediaTransportControlsSessionPlaybackStatus? _lastPlaybackStatus;
    private DispatcherTimer? _autoHideTimer;

    // Fork change: render the widget as a standalone top-level window instead of a child of the taskbar,
    // so it stays visible while an auto-hide taskbar is hidden (the taskbar no longer has to show with it).
    // static readonly rather than const: the taskbar-child branches stay compiled (they keep upstream merges simple) without CS0162
    private static readonly bool StandaloneMode = true;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    // Drag-to-move (standalone mode). Dropping the widget near a screen edge docks it there:
    // top/bottom edges keep it horizontal, left/right edges make it vertical; elsewhere it floats horizontally.
    private const int DragThresholdPx = 6;
    private const double SnapDistanceDip = 16;
    private static readonly string PlacementFile = System.IO.Path.Combine(
        FluentFlyoutWPF.Classes.AppIdentity.DataFolder, "standalone-widget.txt");

    /// <summary>Saved widget placement in physical screen pixels: strip orientation, strip start on the
    /// cross axis (Y for horizontal, X for vertical) and widget anchor on the primary axis.
    /// Flipped: vertical and rotated the other way (cover at the bottom); the anchor is then the widget END,
    /// so the cover stays put whatever the widget length.
    /// Attach: side of the media flyout the widget is attached to ("top", "bottom", "left", "right");
    /// the position then follows the flyout and Cross/Primary only hold the last resolved position.</summary>
    private sealed record StandalonePlacement(bool Vertical, int Cross, int Primary, bool Flipped = false, string? Attach = null);

    /// <summary>Side of the media flyout the widget is attached to, or null when it is not attached.</summary>
    internal string? AttachedSide => StandaloneMode ? _placement?.Attach : null;

    // Magnet to the media flyout
    private const double AttachGapDip = 8;        // gap between the flyout and the widget content
    private const double AttachSnapDip = 32;      // drop this close to a flyout side to attach
    private const double AttachEdgeAlignDip = 40; // flyout this close to a screen edge: align the widget to that side

    // Card-flip animation when the orientation changes
    private const int FlipShrinkMs = 90;
    private const int FlipGrowMs = 160;

    private StandalonePlacement? _placement = LoadPlacement();
    private int _placementPrimaryInStrip;
    private int _taskbarThickness = 48;
    private Rect _lastWidgetRect = Rect.Empty;
    private Rect _lastContentRect = Rect.Empty; // widget + visualizer, window-relative physical pixels
    private double _lastDpiScale = 1.0;
    private bool _layoutVertical;
    private bool _layoutFlipped;
    private bool _lastIsMainTaskbarSelected = true;
    private bool _dragPending;
    private bool _dragging;
    private POINT _dragStartCursor;
    private RECT _dragStartWindow;

    // Last flyout position seen fully shown; used while it is hidden or animating
    private RECT _flyoutRestRect;
    private bool _hasFlyoutRest;
    private RECT _lastFollowedFlyoutRect;
    private int _attachExtentPx; // gap + content thickness beyond the flyout side, physical pixels
    private int _flipGeneration; // a newer placement change cancels an unfinished flip animation
    private System.ComponentModel.DependencyPropertyDescriptor? _flyoutOpacityDescriptor;

    public TaskbarWindow()
    {
        WindowHelper.SetNoActivate(this);
        InitializeComponent();
        WindowHelper.SetTopmost(this, SettingsManager.Current.TaskbarWidgetAlwaysOnTop, bringToFront: false);

        // Set DataContext for bindings
        DataContext = SettingsManager.Current;

        if (StandaloneMode)
        {
            Widget.PreviewMouseLeftButtonDown += Widget_PreviewMouseLeftButtonDown;
            Widget.PreviewMouseMove += Widget_PreviewMouseMove;
            Widget.PreviewMouseLeftButtonUp += Widget_PreviewMouseLeftButtonUp;
            Widget.LostMouseCapture += (s, e) =>
            {
                // Only the widget's own capture ending matters: a button losing capture when the drag
                // starts bubbles up here too and must not end the drag
                if (_dragging && ReferenceEquals(e.OriginalSource, Widget))
                    FinishDrag();
            };
        }

        _timer = new DispatcherTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(1500); // slow auto-update for display changes
        _timer.Tick += (s, e) => UpdatePosition();
        _timer.Start();

        Show();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        HwndSource source = (HwndSource)PresentationSource.FromDependencyObject(this);
        source.AddHook(WindowProc);
        MinimizedWindowHider.Attach(this, "Taskbar widget", onRestored: UpdatePosition);
    }

    private IntPtr WindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg is WM_DPICHANGED or WM_DPICHANGED_AFTERPARENT)
        {
            // WPF processes WM_DPICHANGED itself. Refresh placement after that layout
            // pass; PMv2 child windows receive the AFTERPARENT variant instead.
            Dispatcher.BeginInvoke(() =>
            {
                InvalidateMeasure();
                InvalidateArrange();
                InvalidateVisual();
                UpdateLayout();
                UpdatePosition();
            }, DispatcherPriority.Loaded);
        }

        // Some interface mods may collect information from all windows associated with the taskbar,
        // causing the widget and the entire taskbar to freeze.
        // For example, Nilesoft Shell and "Click on empty taskbar space" from Windhawk.
        // Therefore, we are preventing the propagation of this message.
        // Also prevents the widget from blocking taskbar's message processing, which is another source of freezes.
        switch (msg)
        {
            case 0x003D: // WM_GETOBJECT (Sent by Microsoft UI Automation to obtain information about an accessible object contained in a server application)
            case 0x0018: // WM_SHOWWINDOW
            case 0x0046: // WM_WINDOWPOSCHANGING - Triggers during alt-tabs, window changes
            case 0x0083: // WM_NCCALCSIZE - Can trigger layout storms
            case 0x0281: // WM_IME_SETCONTEXT - IME conflicts
            case 0x0282: // WM_IME_NOTIFY
                handled = true;
                return IntPtr.Zero;

                // Handle other known harmless messages that are sent when FluentFlyout starts, Windows locks, etc.
                // Needs testing
                //case 0x0047:
                //case 0x02B1:
                //case 0x001E:
                //case 0x0164:
                //case 0xC25F:
                //    handled = true;
                //    return IntPtr.Zero;
        }

        return IntPtr.Zero;
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        SetupWindow();
        _mainWindow = (MainWindow)Application.Current.MainWindow;
        Widget.SetMainWindow(_mainWindow);

        // Fork diagnostics: when and why the widget disappears (auto-hide, no media, ...)
        IsVisibleChanged += (s, args) => Logger.Info("Widget window {State} (media status {Status})",
            (bool)args.NewValue ? "shown" : "hidden", _lastPlaybackStatus);
        Widget.IsVisibleChanged += (s, args) => Logger.Info("Widget content {State} (media status {Status})",
            (bool)args.NewValue ? "shown" : "hidden", _lastPlaybackStatus);

        if (StandaloneMode && _mainWindow != null)
        {
            // An attached widget follows the media flyout
            _mainWindow.LocationChanged += MainWindow_LocationChanged;
            _flyoutOpacityDescriptor = System.ComponentModel.DependencyPropertyDescriptor.FromProperty(OpacityProperty, typeof(Window));
            _flyoutOpacityDescriptor?.AddValueChanged(_mainWindow, MainWindow_OpacityChanged);
        }
    }

    private IntPtr GetSelectedTaskbarHandle(out bool isMainTaskbarSelected)
    {
        var monitors = MonitorUtil.GetMonitors();
        var selectedMonitor = monitors[Math.Clamp(SettingsManager.Current.TaskbarWidgetSelectedMonitor, 0, monitors.Count - 1)];
        isMainTaskbarSelected = true;

        // Get the main taskbar and check if it is on the selected monitor.
        var mainHwnd = FindWindow("Shell_TrayWnd", null);
        if (MonitorUtil.GetMonitor(mainHwnd).deviceId == selectedMonitor.deviceId)
            return mainHwnd;

        if (monitors.Count == 1)
            return mainHwnd;

        isMainTaskbarSelected = false;
        if (monitors.Count == 2)
        {
            var hwnd = FindWindow("Shell_SecondaryTrayWnd", null);
            if (MonitorUtil.GetMonitor(hwnd).deviceId == selectedMonitor.deviceId)
            {
                return hwnd;
            }
            else
            {
                isMainTaskbarSelected = true;
                return mainHwnd;
            }
        }

        // If there are more than two monitors, we will need to enumerate all existing windows
        // to find all Shell_SecondaryTrayWnd among them.

        IntPtr secondHwnd = IntPtr.Zero;
        StringBuilder className = new(256); // 256 is the maximum class name length
        IntPtr checkWindowClass(IntPtr wnd)
        {
            var len = GetClassName(wnd, className, className.Capacity);
            if (className.Equals("Shell_SecondaryTrayWnd"))
            {
                if (MonitorUtil.GetMonitor(wnd).deviceId == selectedMonitor.deviceId)
                {
                    return wnd;
                }
            }
            return IntPtr.Zero;
        }

        // Get the threadId of the main taskbar and check all windows created in the same thread.
        // This is very fast, but in some cases Shell_TrayWnd and other Shell_SecondaryTrayWnd's may be created in different threads.
        // Actually, I couldn't achieve that kind of behavior.
        if (mainHwnd != IntPtr.Zero)
        {
            uint threadId = GetWindowThreadProcessId(mainHwnd, IntPtr.Zero);
            EnumThreadWindows(threadId, (wnd, param) =>
            {
                secondHwnd = checkWindowClass(wnd);
                if (secondHwnd != IntPtr.Zero)
                    return false; // stop

                return true;
            }, IntPtr.Zero);

            if (secondHwnd != IntPtr.Zero)
                return secondHwnd;
        }

        // If for some reason the taskbars were created in different threads or simply could not be found,
        // we try to find them among all existing windows.
        EnumWindows((wnd, param) =>
        {
            secondHwnd = checkWindowClass(wnd);
            if (secondHwnd != IntPtr.Zero)
                return false; // stop

            return true;
        }, IntPtr.Zero);

        if (secondHwnd != IntPtr.Zero)
            return secondHwnd;

        // Logger.Debug($"No taskbar found on the selected monitor. Using the main taskbar.");
        isMainTaskbarSelected = true;
        return mainHwnd;
    }

    private void SetupWindow()
    {
        try
        {
            var interop = new WindowInteropHelper(this);
            IntPtr taskbarWindowHandle = interop.Handle;

            //Background = _hitTestTransparent; // ensures that non-content areas also trigger MouseEnter event

            IntPtr taskbarHandle = GetSelectedTaskbarHandle(out bool isMainTaskbarSelected);
            ResetTaskbarCachesIfHandleChanged(taskbarHandle);

            if (StandaloneMode)
            {
                // Keep the window top-level; hide it from Alt+Tab.
                int exStyle = GetWindowLong(taskbarWindowHandle, GWL_EXSTYLE);
                SetWindowLong(taskbarWindowHandle, GWL_EXSTYLE, exStyle | WS_EX_TOOLWINDOW);
            }
            else
            {
                // This prevents the window from trying to float above the taskbar as a separate entity
                int style = GetWindowLong(taskbarWindowHandle, GWL_STYLE);
                style = (style & ~WS_POPUP) | WS_CHILD;
                SetWindowLong(taskbarWindowHandle, GWL_STYLE, style);

                SetParent(taskbarWindowHandle, taskbarHandle); // if this window is created faster than the Taskbar is loaded, then taskbarHandle will be NULL.
            }

            CalculateAndSetPosition(taskbarHandle, taskbarWindowHandle, isMainTaskbarSelected);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Taskbar Widget error during setup");
        }
    }

    private void UpdateWindowRegion(IntPtr windowHandle, params Rect[] rects)
    {
        IntPtr rgn = CreateRectRgn(0, 0, 0, 0);
        foreach (var r in rects)
        {
            // make sure rect is not empty - happens when setting elements to collapsed
            if (r == Rect.Empty)
                continue;

            IntPtr newRgn = CreateRectRgn((int)r.Left, (int)r.Top, (int)r.Right, (int)r.Bottom);
            if (newRgn == IntPtr.Zero)
            {
                Logger.Error($"Taskbar Widget error during CreateRectRgn({(int)r.Left}, {(int)r.Top}, {(int)r.Right}, {(int)r.Bottom}).");
                goto on_error;
            }

            if (CombineRgn(rgn, rgn, newRgn, 2 /*RGN_OR*/) == 0)
            {
                Logger.Error($"Taskbar Widget error during CombineRgn. Combined regions: {string.Join(", ", rects.Select(i => $"RECT({(int)i.Left}, {(int)i.Top}, {(int)i.Right}, {(int)i.Bottom})"))}");
                DeleteObject(newRgn);
                goto on_error;
            }

            DeleteObject(newRgn);
        }

        if (SetWindowRgn(windowHandle, rgn, true) == 0)
        {
            Logger.Error($"Taskbar Widget error during SetWindowRgn.");
            goto on_error;
        }

        // Simple debugging to display the window region:
#if false
        var whiteRect = WidgetCanvas.Children.Cast<FrameworkElement>().FirstOrDefault(e => e.Name == "test_border");
        if (whiteRect == null)
        {
            whiteRect = new System.Windows.Shapes.Rectangle() { Name = "test_border", Width = 20000, Height = 20000, Fill = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Colors.Black) };
            WidgetCanvas.Children.Add(whiteRect);
            Canvas.SetLeft(whiteRect, -10000);
            Canvas.SetTop(whiteRect, -10000);
        }
#endif

        return;

on_error:

// All regions that were not sent without errors to SetWindowRgn must be destroyed manually
        DeleteObject(rgn);
        if (SetWindowRgn(windowHandle, IntPtr.Zero, true) == 0)
            Logger.Error("Taskbar Widget error during window region reset.");
    }

    private void UpdatePosition()
    {
        if (_isClosing || MainWindow.ExplorerRestarting)
        {
            // Explorer is restarting -- do NOTHING
            return;
        }

        // Minimized by another program: it stays hidden, and is placed again once restored
        if (MinimizedWindowHider.IsMinimized(this))
            return;

        // Don't fight the user while the widget is being dragged, or while the flyout drags it along
        if (_dragging || _springActive || (_placement?.Attach != null && _mainWindow?.IsFlyoutDragging == true))
            return;

        // Check premium status before allowing widget to be displayed
        if (!SettingsManager.Current.TaskbarWidgetEnabled || !SettingsManager.Current.IsPremiumUnlocked)
            return;

        try
        {
            var interop = new WindowInteropHelper(this);
            IntPtr taskbarHandle = GetSelectedTaskbarHandle(out bool isMainTaskbarSelected);
            ResetTaskbarCachesIfHandleChanged(taskbarHandle);

            if (interop.Handle == IntPtr.Zero)
            {
                if (MainWindow.ExplorerRestarting)
                {
                    Logger.Info("Skipping TaskbarWindow recovery during Explorer restart");
                    return;
                }

                _timer.Stop();

                Dispatcher.BeginInvoke(() =>
                {
                    try
                    {
                        _mainWindow?.RecreateTaskbarWindow();
                    }
                    catch (Exception ex)
                    {
                        Logger.Error(ex, "Failed to signal MainWindow to recover Taskbar Widget window");
                    }
                }, DispatcherPriority.Background);

                return;
            }

            // If the Taskbar was not found during initialization or another taskbar was selected,
            // then we need to set the Taskbar as the Parent here.
            if (!StandaloneMode && GetParent(interop.Handle) != taskbarHandle)
            {
                SetParent(interop.Handle, taskbarHandle);
            }

            if (taskbarHandle != IntPtr.Zero && interop.Handle != IntPtr.Zero)
            {
                RefreshTaskbarItems(taskbarHandle);
                Dispatcher.BeginInvoke(() =>
                {
                    CalculateAndSetPosition(taskbarHandle, interop.Handle, isMainTaskbarSelected);
                    AvoidTaskbarItems("check");
                }, DispatcherPriority.Background);
            }
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Taskbar Widget error during position update");
        }
    }

    private void ResetTaskbarCachesIfHandleChanged(IntPtr taskbarHandle)
    {
        if (_lastTaskbarHandle == taskbarHandle)
            return;

        _lastTaskbarHandle = taskbarHandle;
        _trayHandle = IntPtr.Zero;
        _widgetElement = null;
        _trayElement = null;
        _taskbarFrameElement = null;
        _pendingAutomationTasks.Clear();
    }

    /// <param name="fast">Fork change: with a saved placement, skip the taskbar queries (UI Automation) and
    /// use the last measured taskbar thickness. Used when following the flyout and for the flip animation.</param>
    private void CalculateAndSetPosition(IntPtr taskbarHandle, IntPtr taskbarWindowHandle, bool isMainTaskbarSelected, bool fast = false)
    {
        // Moving a minimized window would bring its leftover strip back on screen
        if (IsIconic(taskbarWindowHandle))
            return;

        // Prevent overlapping updates - if a previous update is still running
        // (e.g. waiting for an automation query timeout), skip this tick.
        if (_positionUpdateInProgress)
            return;
        _positionUpdateInProgress = true;

        try
        {
            // get DPI scaling
            double dpiScale = GetDpiForWindow(taskbarHandle) / 96.0;

            // Guard against invalid DPI (e.g. during explorer restart when handle is stale)
            if (dpiScale <= 0)
                return;

            _lastIsMainTaskbarSelected = isMainTaskbarSelected;
            bool skipTaskbar = fast && StandaloneMode && _placement != null;

            // Get Taskbar dimensions
            RECT taskbarRect = default;

            if (skipTaskbar)
            {
                // The saved placement replaces the taskbar below
            }
            else if (!SettingsManager.Current.LegacyTaskbarWidthEnabled)
            {
                // first, try to find the Taskbar.TaskbarFrame element in the XAML
                // this should give us the actual bounds of the taskbar, excluding invisible margins on some Windows configurations
                (bool success, Rect result) = GetTaskbarFrameRect(taskbarHandle);
                if (success)
                {
                    taskbarRect = new RECT
                    {
                        Left = (int)result.Left,
                        Top = (int)result.Top,
                        Right = (int)result.Right,
                        Bottom = (int)result.Bottom
                    };
                }
                else
                {
                    // fallback to GetWindowRect if we fail to get the frame bounds for some reason
                    GetWindowRect(taskbarHandle, out taskbarRect);
                }
            }
            else
            {
                // legacy method - GetWindowRect on the entire taskbar, which includes invisible margins on some Windows configurations
                GetWindowRect(taskbarHandle, out taskbarRect);
            }

            bool usingPlacement = false;
            bool flipped = false;
            if (StandaloneMode)
            {
                if (!skipTaskbar)
                {
                    int realThickness = Math.Min(taskbarRect.Right - taskbarRect.Left, taskbarRect.Bottom - taskbarRect.Top);
                    if (realThickness > 0)
                        _taskbarThickness = realThickness;
                }

                // Attached to the flyout: work out where that puts the widget now
                if (_placement?.Attach != null && TryResolveAttachedPlacement(_placement, out var resolved))
                    _placement = resolved;

                // A saved placement replaces the taskbar with a virtual strip of the same thickness
                if (_placement != null && TryGetPlacementStrip(_placement, out RECT strip, out double stripDpi, out int primaryInStrip))
                {
                    taskbarRect = strip;
                    dpiScale = stripDpi;
                    _placementPrimaryInStrip = primaryInStrip;
                    usingPlacement = true;
                    flipped = _placement.Vertical && _placement.Flipped;
                }
                else if (skipTaskbar)
                {
                    return; // no taskbar data to fall back on in the fast path
                }
            }

            int taskbarHeight = taskbarRect.Bottom - taskbarRect.Top;
            int taskbarWidth = taskbarRect.Right - taskbarRect.Left;

            // Vertical taskbar support: rotate and reposition widget when taskbar is taller than wide
            bool isVertical = taskbarHeight > taskbarWidth;
            double taskbarCrossSize = (isVertical ? taskbarWidth : taskbarHeight) / dpiScale;
            bool isSmallTaskbar = taskbarCrossSize < SmallTaskbarDetectionThreshold;
            int containerWidth = taskbarWidth;
            int containerHeight = taskbarHeight;

            Widget.SetSmallTaskbarMode(isSmallTaskbar);
            TaskbarVisualizer.SetSmallTaskbarMode(isSmallTaskbar);

            _layoutVertical = isVertical;
            _layoutFlipped = flipped && isVertical;
            _lastDpiScale = dpiScale;

            if (StandaloneMode)
            {
                // Screen coordinates. An auto-hidden taskbar is moved mostly off-screen, so shift the
                // container back inside the monitor along the cross axis: the widget then sits where
                // the taskbar would be when shown, whether the taskbar is currently shown or hidden.
                Rect mon = MonitorUtil.GetMonitor(taskbarHandle).monitorArea;
                int x = taskbarRect.Left;
                int y = taskbarRect.Top;
                if (usingPlacement)
                {
                    // The virtual strip is already on-screen
                }
                else if (!isVertical)
                {
                    if (taskbarRect.Top < mon.Top) y = (int)mon.Top;
                    else if (taskbarRect.Bottom > mon.Bottom) y = (int)mon.Bottom - taskbarHeight;
                }
                else
                {
                    if (taskbarRect.Left < mon.Left) x = (int)mon.Left;
                    else if (taskbarRect.Right > mon.Right) x = (int)mon.Right - taskbarWidth;
                }

                bool show = Visibility == Visibility.Visible && !IsFullscreenForeground();
                // fork: when not kept on top, leave the z-order alone so other apps can stay above it
                bool onTop = SettingsManager.Current.TaskbarWidgetAlwaysOnTop;
                int insertAfter = onTop ? RestingInsertAfter(taskbarHandle) : HWND_TOP;
                SetWindowPos(taskbarWindowHandle, insertAfter,
                         x, y,
                         containerWidth, containerHeight,
                         SWP_NOACTIVATE | SWP_ASYNCWINDOWPOS | (onTop ? 0 : SWP_NOZORDER) | (show ? SWP_SHOWWINDOW : SWP_HIDEWINDOW));
            }
            else
            {
                // Following SetWindowPos will set the position relative to the parent window,
                // so those coordinates need to be converted.
                POINT containerPos = new() { X = taskbarRect.Left, Y = taskbarRect.Top };
                ScreenToClient(taskbarHandle, ref containerPos);

                // Apply using SetWindowPos (Bypassing WPF layout engine).
                // HWND_TOP keeps this child window at the top of the taskbar's child z-order:
                // Explorer's taskbar XAML content bridge (Windows.UI.Composition.DesktopWindowContentBridge)
                // spans the whole taskbar and otherwise ends up above this window, hiding the widget.
                // Do NOT pass SWP_NOZORDER here, it would turn hWndInsertAfter into a no-op.
                SetWindowPos(taskbarWindowHandle, HWND_TOP,
                         containerPos.X, containerPos.Y,
                         containerWidth, containerHeight,
                         SWP_NOACTIVATE | SWP_ASYNCWINDOWPOS | SWP_SHOWWINDOW);
            }
            var wRect = PositionWidget(taskbarHandle, taskbarRect, dpiScale, isMainTaskbarSelected, isVertical);
            var vRect = PositionVisualizer(taskbarHandle, taskbarRect, dpiScale, isMainTaskbarSelected, isVertical);

            UpdateWindowRegion(taskbarWindowHandle, wRect, vRect);
            _lastWidgetRect = wRect;
            _lastContentRect = vRect == Rect.Empty ? wRect : Rect.Union(wRect, vRect);

            _lastSelectedMonitor = SettingsManager.Current.TaskbarWidgetSelectedMonitor;
        }
        finally
        {
            _positionUpdateInProgress = false;
        }
    }

    private Rect PositionWidget(IntPtr taskbarHandle, RECT taskbarRect, double dpiScale, bool isMainTaskbarSelected, bool isVertical)
    {
        if (!SettingsManager.Current.TaskbarWidgetEnabled)
            return Rect.Empty;

        bool flipped = isVertical && _layoutFlipped;
        bool isTaskbarOnLeft = true;
        if (isVertical)
        {
            var monitorArea = MonitorUtil.GetMonitor(taskbarHandle).monitorArea;
            double distanceToLeft = Math.Abs(taskbarRect.Left - monitorArea.Left);
            double distanceToRight = Math.Abs(monitorArea.Right - taskbarRect.Right);
            isTaskbarOnLeft = distanceToLeft <= distanceToRight;
        }

        Widget.SetVerticalMode(isVertical, flipped, isTaskbarOnLeft);

        // Calculate widget size
        var (logicalWidth, logicalHeight) = Widget.CalculateSize(dpiScale);

        int physicalWidth = (int)(logicalWidth * dpiScale * _scale);
        int physicalHeight = (int)(logicalHeight * dpiScale);

        int taskbarHeight = taskbarRect.Bottom - taskbarRect.Top;
        int taskbarWidth = taskbarRect.Right - taskbarRect.Left;

        // Apply orientation transform (flipped only reorders the widget's parts, see SetVerticalMode)
        SetRotation(Widget, isVertical ? 90 : null);
        Widget.RenderTransform = System.Windows.Media.Transform.Identity;

        // On a vertical taskbar the widget is rotated 90°, so the axes flip:
        //   primarySize = taskbarHeight, positioning runs along Y
        //   crossSize   = taskbarWidth,  widget is centered along X
        //   physicalWidth  = visual extent along primary axis (logical width = visual height after rotation)
        //   physicalHeight = visual extent along cross axis   (logical height = visual width after rotation)
        int primarySize = isVertical ? taskbarHeight : taskbarWidth;
        int crossSize = isVertical ? taskbarWidth : taskbarHeight;

        // Center on the cross axis; both orientations use physicalHeight for the cross dimension
        int crossPos = (crossSize - physicalHeight) / 2;

        // Primary axis position (calculated per-case below)
        int primaryPos = 0;

        if (StandaloneMode && _placement != null)
        {
            // Dragged by the user: keep the widget where it was dropped, but keep the widget and the
            // visualizer next to it fully on the strip (i.e. on screen)
            int visualizerBefore = 0, visualizerAfter = 0;
            if (SettingsManager.Current.TaskbarVisualizerEnabled)
            {
                int v = (int)Math.Ceiling(TaskbarVisualizer.Width * dpiScale);
                if (EffectiveVisualizerPosition(flipped) == 0) visualizerBefore = v;
                else visualizerAfter = v;
            }
            int minPrimary = visualizerBefore;
            int maxPrimary = Math.Max(minPrimary, primarySize - physicalWidth - visualizerAfter);
            // A flipped placement is anchored at the widget end (where the cover is)
            int desired = flipped ? _placementPrimaryInStrip - physicalWidth : _placementPrimaryInStrip;
            primaryPos = Math.Clamp(desired, minPrimary, maxPrimary);
        }
        else
        {
        switch (SettingsManager.Current.TaskbarWidgetPosition)
        {
            case 0: // near start (left for horizontal, top for vertical)
                primaryPos = 20;

                if (SettingsManager.Current.TaskbarVisualizerEnabled && SettingsManager.Current.TaskbarVisualizerPosition == 0)
                    primaryPos += (int)(TaskbarVisualizer.Width * dpiScale) + 4;

                if (!SettingsManager.Current.TaskbarWidgetPadding)
                    break;

                // automatic widget padding to the start
                try
                {
                    // find widget button in XAML
                    (bool found, Rect nativeWidgetRect) = GetTaskbarWidgetRect(taskbarHandle);

                    // Accept only if the native Widgets button is in the start half of the taskbar
                    bool inStartHalf = isVertical
                        ? nativeWidgetRect.Bottom < (taskbarRect.Top + taskbarRect.Bottom) / 2.0
                        : nativeWidgetRect.Right < (taskbarRect.Left + taskbarRect.Right) / 2.0;

                    if (found && inStartHalf)
                    {
                        // Convert absolute screen position to relative position within taskbar
                        primaryPos = isVertical
                            ? (int)(nativeWidgetRect.Bottom - taskbarRect.Top) + 2
                            : (int)(nativeWidgetRect.Right - taskbarRect.Left) + 2;
                    }
                }
                catch (Exception ex)
                {
                    // fallback to default padding
                    Logger.Warn(ex, "Failed to get Widgets button position.");
                    primaryPos += _nativeWidgetsPadding + 2;
                }
                break;

            case 1: // center of the taskbar
                primaryPos = (primarySize - physicalWidth) / 2;

                if (SettingsManager.Current.TaskbarVisualizerEnabled)
                    if (SettingsManager.Current.TaskbarVisualizerPosition == 0)
                        primaryPos += (int)(TaskbarVisualizer.Width * dpiScale) / 2 + 4;
                    else
                        primaryPos -= (int)(TaskbarVisualizer.Width * dpiScale) / 2 - 4;
                break;

            case 2: // near end (right for horizontal, bottom for vertical)
                try
                {
                    if (SettingsManager.Current.TaskbarVisualizerEnabled && SettingsManager.Current.TaskbarVisualizerPosition == 1)
                        primaryPos -= (int)(TaskbarVisualizer.Width * dpiScale) - 4;

                    // Horizontal only: try to position next to native Widgets button on the end side
                    if (!isVertical && SettingsManager.Current.TaskbarWidgetPadding)
                    {
                        try
                        {
                            // find widget button in XAML
                            (bool found, Rect nativeWidgetRect) = GetTaskbarWidgetRect(taskbarHandle);

                            // make sure it's on the right side, otherwise ignore (widget might be to the left)
                            if (found && nativeWidgetRect.Left > (taskbarRect.Left + taskbarRect.Right) / 2.0)
                            {
                                // Convert absolute screen position to relative position within taskbar
                                primaryPos += (int)(nativeWidgetRect.Left - taskbarRect.Left) - 1 - physicalWidth;
                                break;
                            }
                        }
                        catch (Exception ex) // catch exception when getting widget position
                        {
                            Logger.Warn(ex, "Failed to get Widgets button position.");
                        }
                    }

                    // try to position next to system tray
                    if (!isMainTaskbarSelected)
                    {
                        // find secondary tray with automation
                        (bool found, Rect trayRect) = GetSystemTrayRect(taskbarHandle);

                        if (found)
                        {
                            // Convert absolute screen position to relative position within taskbar
                            double trayOffset = isVertical
                                ? trayRect.Top - taskbarRect.Top
                                : trayRect.Left - taskbarRect.Left;
                            primaryPos += (int)trayOffset - physicalWidth - (isVertical ? 2 : 1);
                            break;
                        }
                    }
                    else
                    {
                        // Primary taskbar: for vertical, try automation first (more reliable on ExplorerPatcher)
                        if (isVertical)
                        {
                            (bool trayFound, Rect trayAutomationRect) = GetSystemTrayRect(taskbarHandle);
                            if (trayFound && trayAutomationRect.Top >= taskbarRect.Top)
                            {
                                primaryPos += (int)(trayAutomationRect.Top - taskbarRect.Top) - physicalWidth - 2;
                                break;
                            }
                        }

                        // Primary taskbar: TrayNotifyWnd (original approach for horizontal, fallback for vertical)
                        if (_trayHandle == IntPtr.Zero || _lastSelectedMonitor != SettingsManager.Current.TaskbarWidgetSelectedMonitor)
                            _trayHandle = FindWindowEx(taskbarHandle, IntPtr.Zero, "TrayNotifyWnd", null);

                        if (_trayHandle != IntPtr.Zero)
                        {
                            GetWindowRect(_trayHandle, out RECT trayWndRect);
                            // Convert absolute screen position to relative position within taskbar
                            double trayOffset = isVertical
                                ? trayWndRect.Top - taskbarRect.Top
                                : trayWndRect.Left - taskbarRect.Left;

                            // For vertical: validate the tray is in the lower half of the taskbar
                            if (!isVertical || trayOffset > taskbarHeight / 2)
                            {
                                primaryPos += (int)trayOffset - physicalWidth - (isVertical ? 2 : 6); // trayOffset isn't 100% accurate, so we subtract a few pixels
                                break;
                            }
                        }
                        else if (!isVertical)
                        {
                            // TrayNotifyWnd not found on horizontal: fallback to right alignment,
                            // since we are aligning to the right side and know the size of the taskbar.
                            primaryPos += taskbarWidth - physicalWidth - 20;
                            break;
                        }
                    }

                    // Final fallback: place near the end of the taskbar
                    primaryPos += primarySize - physicalWidth - 20;
                }
                catch (Exception ex)
                {
                    // Fallback to left alignment
                    Logger.Warn(ex, "Failed to get System Tray position.");
                    primaryPos = isVertical ? primarySize - physicalWidth - 20 : 20;
                }
                break;
        }

        primaryPos += SettingsManager.Current.TaskbarWidgetManualPadding;
        }

        // Set widget position within canvas
        // primaryPos → left (horizontal) or top (vertical); crossPos → top (horizontal) or left (vertical)
        Canvas.SetLeft(Widget, (isVertical ? crossPos : primaryPos) / dpiScale);
        Canvas.SetTop(Widget, (isVertical ? primaryPos : crossPos) / dpiScale);
        Widget.Width = physicalWidth / dpiScale;
        Widget.Height = physicalHeight / dpiScale;

        // After 90° LayoutTransform the visual bounding rect has swapped dimensions
        double rectW = isVertical ? physicalHeight : physicalWidth;
        double rectH = isVertical ? physicalWidth : physicalHeight;
        return new Rect(Canvas.GetLeft(Widget) * dpiScale, Canvas.GetTop(Widget) * dpiScale, rectW, rectH);
    }

    private Rect PositionVisualizer(IntPtr taskbarHandle, RECT taskbarRect, double dpiScale, bool isMainTaskbarSelected, bool isVertical)
    {
        if (!SettingsManager.Current.TaskbarVisualizerEnabled)
            return Rect.Empty;

        // Rotate visualizer 90° on vertical taskbar so it fits the slim width (-90° when the widget is flipped)
        bool flipped = isVertical && _layoutFlipped;
        SetRotation(TaskbarVisualizer, isVertical ? (flipped ? -90 : 90) : null);

        int taskbarHeight = taskbarRect.Bottom - taskbarRect.Top;
        int taskbarWidth = taskbarRect.Right - taskbarRect.Left;

        // TaskbarVisualizer.Height (40) is the cross-axis extent for both orientations:
        //   horizontal: actual height = 40, centered vertically (-1 to match native element alignment)
        //   vertical:   visual width after rotation = 40, centered horizontally
        int crossSize = isVertical ? taskbarWidth : taskbarHeight;
        int crossOffset = isVertical ? 0 : -1; // -1 aligns with native taskbar elements on horizontal
        int crossPos = (crossSize - (int)(TaskbarVisualizer.Height * dpiScale)) / 2 + crossOffset;

        // TaskbarVisualizer.Width (84) is the primary-axis extent for both orientations:
        //   horizontal: actual width = 84
        //   vertical:   visual height after rotation = 84
        // Position adjacent to the widget along the primary axis
        double widgetPrimaryStart = isVertical ? Canvas.GetTop(Widget) : Canvas.GetLeft(Widget);
        int primaryPos;

        switch (EffectiveVisualizerPosition(flipped))
        {
            case 0: // before widget (left for horizontal, above for vertical)
                primaryPos = (int)(widgetPrimaryStart * dpiScale) - (int)(TaskbarVisualizer.Width * dpiScale);
                break;

            case 1: // after widget (right for horizontal, below for vertical)
                // Widget.Width holds the logical width; after 90° rotation its visual height = Widget.Width * dpiScale
                primaryPos = (int)(widgetPrimaryStart * dpiScale) + (int)(Widget.Width * dpiScale);
                break;

            default:
                primaryPos = 0;
                break;
        }

        // Set visualizer position within canvas
        // primaryPos → left (horizontal) or top (vertical); crossPos → top (horizontal) or left (vertical)
        Canvas.SetLeft(TaskbarVisualizer, (isVertical ? crossPos : primaryPos) / dpiScale);
        Canvas.SetTop(TaskbarVisualizer, (isVertical ? primaryPos : crossPos) / dpiScale);

        // After 90° LayoutTransform the visual bounding rect has swapped dimensions
        double rectW = isVertical ? TaskbarVisualizer.Height * dpiScale : TaskbarVisualizer.Width * dpiScale;
        double rectH = isVertical ? TaskbarVisualizer.Width * dpiScale : TaskbarVisualizer.Height * dpiScale;
        return new Rect(Canvas.GetLeft(TaskbarVisualizer) * dpiScale, Canvas.GetTop(TaskbarVisualizer) * dpiScale, rectW, rectH);
    }

    /// <summary>
    /// Fork: where a settled, always-on-top standalone widget goes in the z-order. UpdatePosition runs every
    /// 1.5 s to keep the widget above the taskbar; raising it to the very top also put it over our own media
    /// flyout once per tick (seen 12-08 as a blink where they overlap). So while the flyout is shown, on top
    /// and above the taskbar, the widget goes just below the flyout, which still keeps it above the taskbar.
    /// If the taskbar has come above the flyout, going below the flyout would leave the widget under the
    /// taskbar, so then it goes to the top as before.
    /// </summary>
    private int RestingInsertAfter(IntPtr taskbarHandle)
    {
        if (_mainWindow is not { IsVisible: true } flyout)
            return HWND_TOPMOST;
        IntPtr flyoutHandle = new WindowInteropHelper(flyout).Handle;
        const int WS_EX_TOPMOST = 0x8;
        if (flyoutHandle == IntPtr.Zero || (GetWindowLong(flyoutHandle, GWL_EXSTYLE) & WS_EX_TOPMOST) == 0)
            return HWND_TOPMOST;

        // Walk up from the taskbar: it sits near the top of the topmost band, so this is a short walk
        int steps = 0;
        for (IntPtr h = GetRelatedWindow(taskbarHandle, GW_HWNDPREV); h != IntPtr.Zero && steps < 200; h = GetRelatedWindow(h, GW_HWNDPREV), steps++)
        {
            if (h == flyoutHandle)
                return (int)flyoutHandle; // window handles fit in 32 bits
        }
        return HWND_TOPMOST;
    }

    /// <summary>
    /// Fork: puts a settled standalone widget back in its resting z-order (see <see cref="RestingInsertAfter"/>)
    /// once a glide ends, instead of waiting for the next UpdatePosition tick.
    /// </summary>
    private void ApplyRestingZOrder(IntPtr hwnd)
    {
        if (!StandaloneMode || !SettingsManager.Current.TaskbarWidgetAlwaysOnTop)
            return;
        IntPtr taskbarHandle = GetSelectedTaskbarHandle(out _);
        if (taskbarHandle == IntPtr.Zero)
            return;
        SetWindowPos(hwnd, RestingInsertAfter(taskbarHandle), 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_ASYNCWINDOWPOS);
    }

    /// <summary>
    /// Fork: a widget that is moving on its own (gliding into place) stays above everything of ours, the media
    /// flyout included, the same as while it is dragged. It returns below a shown flyout when it settles.
    /// </summary>
    private int MovingInsertAfter() => SettingsManager.Current.TaskbarWidgetAlwaysOnTop ? HWND_TOPMOST : HWND_TOP;

    /// <summary>Fork: applies the "keep the widget above other apps" setting right away.</summary>
    public void ApplyAlwaysOnTop()
    {
        Dispatcher.Invoke(() =>
        {
            bool onTop = SettingsManager.Current.TaskbarWidgetAlwaysOnTop;
            WindowHelper.SetTopmost(this, onTop, bringToFront: false);
            Logger.Info("Widget kept above other apps: {OnTop}", onTop);
        });
    }

    private const int NoMediaGraceMs = 3000;
    private DispatcherTimer? _noMediaTimer;
    private bool _showingMedia; // UI thread only

    /// <summary>
    /// Fork: "no media" ("-") only clears the widget once it has lasted <see cref="NoMediaGraceMs"/>. Some
    /// players (Chrome / YouTube Music) drop their media session for a moment when switching tracks, which
    /// made the widget vanish until the next song loaded; within the grace period the old song stays.
    /// </summary>
    public void UpdateUi(string title, string artist, BitmapImage? icon, GlobalSystemMediaTransportControlsSessionPlaybackStatus? playbackStatus, GlobalSystemMediaTransportControlsSessionPlaybackControls? playbackControls = null, ImageSource? mediaPlayerIcon = null)
    {
        bool noMedia = title == "-" && artist == "-";
        bool deferred = Dispatcher.Invoke(() =>
        {
            if (!noMedia)
            {
                _noMediaTimer?.Stop();
                _showingMedia = true;
                return false;
            }
            if (!_showingMedia || _isClosing)
                return false;

            if (_noMediaTimer == null)
            {
                _noMediaTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(NoMediaGraceMs), DispatcherPriority.Normal, (s, e) =>
                {
                    _noMediaTimer!.Stop();
                    _showingMedia = false;
                    Logger.Info("No media session for {Ms} ms: clearing the widget", NoMediaGraceMs);
                    UpdateUiNow("-", "-", null, GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed);
                }, Dispatcher);
            }
            if (!_noMediaTimer.IsEnabled)
            {
                Logger.Info("No media session: keeping the last song for up to {Ms} ms", NoMediaGraceMs);
                _noMediaTimer.Start();
            }
            return true;
        });
        if (deferred)
            return;

        UpdateUiNow(title, artist, icon, playbackStatus, playbackControls, mediaPlayerIcon);
    }

    private void UpdateUiNow(string title, string artist, BitmapImage? icon, GlobalSystemMediaTransportControlsSessionPlaybackStatus? playbackStatus, GlobalSystemMediaTransportControlsSessionPlaybackControls? playbackControls = null, ImageSource? mediaPlayerIcon = null)
    {
        // Check premium status - hide widget if not unlocked
        if ((!SettingsManager.Current.TaskbarWidgetEnabled || !SettingsManager.Current.IsPremiumUnlocked))
        {
            if (_timer.IsEnabled) // pause timer to save resources
                _timer.Stop();

            Dispatcher.Invoke(() =>
            {
                Visibility = Visibility.Collapsed;
            });
            return;
        }

        // Fork diagnostics: media status changes (e.g. the player pausing briefly between tracks)
        if (playbackStatus != _lastPlaybackStatus)
            Logger.Info("Media status {Old} -> {New} (\"{Title}\")", _lastPlaybackStatus, playbackStatus, title);

        // Autohide - Widget hides when playback is paused
        _lastPlaybackStatus = playbackStatus;

        bool hideWhilePaused = SettingsManager.Current.TaskbarWidgetAutoHide
            && playbackStatus != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

        if ((SettingsManager.Current.TaskbarWidgetAutoHide))
        {
            // Media events arrive on arbitrary threads. A DispatcherTimer is bound to the dispatcher of the thread
            // that creates it, so one created on a thread without a message loop never ticks and, being kept in
            // _autoHideTimer, blocks every later hide timer. Keep all of this on the UI thread.
            Dispatcher.Invoke(() =>
            {
                if (playbackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                {
                    _autoHideTimer?.Stop();
                    _autoHideTimer = null;

                    Visibility = Visibility.Visible;
                }
                // Start delayed hide (not needed if the widget is already hidden)
                else if (_autoHideTimer == null && Visibility == Visibility.Visible)
                {
                    var localTimer = new DispatcherTimer
                    {
                        Interval = TimeSpan.FromMilliseconds(750)
                    };

                    localTimer.Tick += (s, e) =>
                    {
                        localTimer.Stop();
                        if (_autoHideTimer == localTimer)
                            _autoHideTimer = null;

                        if (_lastPlaybackStatus != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                        {
                            Visibility = Visibility.Collapsed;
                        }
                    };

                    _autoHideTimer = localTimer;
                    localTimer.Start();
                }
            });
        }

        if (!_timer.IsEnabled)
            _timer.Start();

        // Delegate UI update to widget control
        Widget.UpdateUi(title, artist, icon, playbackStatus, playbackControls, mediaPlayerIcon);

        // Update position after UI change
        Dispatcher.BeginInvoke(() => UpdatePosition(), DispatcherPriority.Background);

        // Don't re-show a widget that auto-hide has hidden: updates for paused/closed sessions
        // (e.g. another, filtered-out app being paused) must not make it flash up again
        if (!hideWhilePaused)
        {
            Dispatcher.Invoke(() =>
            {
                Visibility = Visibility.Visible;
            });
        }
    }

    private void Widget_PreviewMouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        GetCursorPos(out _dragStartCursor);
        GetWindowRect(new WindowInteropHelper(this).Handle, out _dragStartWindow);
        _dragPending = true;
    }

    private void Widget_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_dragPending && !_dragging)
            return;

        if (e.LeftButton != System.Windows.Input.MouseButtonState.Pressed)
        {
            _dragPending = false;
            if (_dragging)
                FinishDrag();
            return;
        }

        GetCursorPos(out POINT p);
        int dx = p.X - _dragStartCursor.X;
        int dy = p.Y - _dragStartCursor.Y;

        if (!_dragging)
        {
            if (Math.Abs(dx) < DragThresholdPx && Math.Abs(dy) < DragThresholdPx)
                return; // still a click

            _dragPending = false;
            _dragging = true;
            StopSpring(); // the mouse takes over from any glide in progress
            // Taking capture cancels a pending button press, so the drag never becomes a click
            Widget.CaptureMouse();
        }

        int newX = _dragStartWindow.Left + dx;
        int newY = _dragStartWindow.Top + dy;
        (newX, newY) = PullTowardFlyout(newX, newY);

        // Keep the visible content (widget + visualizer) inside the monitor under the cursor
        Rect content = _lastContentRect;
        if (content != Rect.Empty)
        {
            Rect mon = MonitorUtil.GetMonitor(p).monitorArea;
            int minX = (int)(mon.Left - content.Left);
            int maxX = (int)(mon.Right - content.Right);
            int minY = (int)(mon.Top - content.Top);
            int maxY = (int)(mon.Bottom - content.Bottom);
            if (minX <= maxX) newX = Math.Clamp(newX, minX, maxX);
            if (minY <= maxY) newY = Math.Clamp(newY, minY, maxY);
        }

        // a widget that is not kept on top is raised while dragged, so it stays in view
        SetWindowPos(new WindowInteropHelper(this).Handle, SettingsManager.Current.TaskbarWidgetAlwaysOnTop ? HWND_TOPMOST : HWND_TOP,
            newX, newY, 0, 0,
            SWP_NOSIZE | SWP_NOACTIVATE);
        e.Handled = true;
    }

    private const double DragPullDip = 20; // weaker than the 32 DIP attach distance: helps aim, never grabs

    /// <summary>
    /// While dragging: a weak soft pull toward the attach position on the flyout side the widget is on
    /// (see <see cref="SideOf"/>), in either orientation: a horizontal widget beside the flyout is eased to
    /// just outside that side and turns vertical when dropped. Works from both sides of that position, so
    /// it also eases the widget back out when it slightly overshoots.
    /// </summary>
    private (int x, int y) PullTowardFlyout(int x, int y)
    {
        Rect c = _lastContentRect;
        if (c == Rect.Empty || !TryGetLiveFlyoutRect(out RECT f))
            return (x, y);

        double dpi = _lastDpiScale > 0 ? _lastDpiScale : 1.0;
        int gap = (int)(AttachGapDip * dpi);
        int range = (int)(DragPullDip * dpi);
        int cl = x + (int)c.Left, ct = y + (int)c.Top, cr = x + (int)c.Right, cb = y + (int)c.Bottom;
        bool alongX = cr > f.Left && cl < f.Right;
        bool alongY = cb > f.Top && ct < f.Bottom;

        switch (SideOf(f, cl, ct, cr, cb))
        {
            case "top" when alongX: y = MainWindow.SoftPull(y, y + (f.Top - gap) - cb, range); break;
            case "bottom" when alongX: y = MainWindow.SoftPull(y, y + (f.Bottom + gap) - ct, range); break;
            case "left" when alongY: x = MainWindow.SoftPull(x, x + (f.Left - gap) - cr, range); break;
            case "right" when alongY: x = MainWindow.SoftPull(x, x + (f.Right + gap) - cl, range); break;
        }
        return (x, y);
    }

    private void Widget_PreviewMouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        _dragPending = false;
        if (!_dragging)
            return;

        e.Handled = true; // swallow the release so the widget's click action doesn't run
        FinishDrag();
    }

    private void FinishDrag()
    {
        if (!_dragging)
            return;
        _dragging = false;
        if (Widget.IsMouseCaptured)
            Widget.ReleaseMouseCapture();

        StandalonePlacement? newPlacement = null;
        string? jellySide = null;
        try
        {
            if (_lastWidgetRect == Rect.Empty)
                return;

            GetWindowRect(new WindowInteropHelper(this).Handle, out RECT win);
            GetCursorPos(out POINT cursor);

            // Widget bounds on screen (physical pixels)
            int wl = win.Left + (int)_lastWidgetRect.Left;
            int wt = win.Top + (int)_lastWidgetRect.Top;
            int wb = wt + (int)_lastWidgetRect.Height;

            // Visible content (widget + visualizer) on screen: this is what touches the screen edges
            Rect c = _lastContentRect == Rect.Empty ? _lastWidgetRect : _lastContentRect;
            int cl = win.Left + (int)c.Left;
            int ct = win.Top + (int)c.Top;
            int cr = win.Left + (int)c.Right;
            int cb = win.Top + (int)c.Bottom;

            var monitor = MonitorUtil.GetMonitor(cursor);
            Rect mon = monitor.monitorArea;
            double dpi = monitor.dpiX > 0 ? monitor.dpiX / 96.0 : 1.0;
            int snap = (int)(SnapDistanceDip * dpi);
            int t = _taskbarThickness;

            // Dropped (partly) inside the flyout, e.g. after overshooting: it is pushed out through the side
            // its center is on, with a jelly bounce, and attaches there. This wins over everything else.
            string? overlapSide = FindOverlapSide(cl, ct, cr, cb, out int overlapPx);
            if (overlapSide != null)
            {
                newPlacement = new StandalonePlacement(overlapSide is "left" or "right", 0, 0, overlapSide == "right", overlapSide);
                jellySide = overlapSide;
                Logger.Info("Standalone widget dropped onto the media flyout: pushed out to side={Side} (overlap {Overlap}px)", overlapSide, overlapPx);
                return;
            }

            // Two-step docking rule:
            //  1. Trigger: the content touches a screen edge (it is stopped there while dragging).
            //  2. Decision: dock to that edge only if the CURSOR is also near it (within one taskbar
            //     thickness), i.e. the user keeps pushing into the edge. If the content touches two
            //     edges (a corner), the edge nearer to the cursor wins.
            //  Otherwise the widget floats horizontally where it was dropped.
            int band = Math.Max(snap, t);
            var touching = new List<(string edge, int cursorDist)>();
            if (ct - mon.Top <= snap) touching.Add(("top", cursor.Y - (int)mon.Top));
            if (mon.Bottom - cb <= snap) touching.Add(("bottom", (int)mon.Bottom - 1 - cursor.Y));
            if (cl - mon.Left <= snap) touching.Add(("left", cursor.X - (int)mon.Left));
            if (mon.Right - cr <= snap) touching.Add(("right", (int)mon.Right - 1 - cursor.X));

            var edgeHit = touching
                .Where(e => e.cursorDist <= band)
                .OrderBy(e => e.cursorDist)
                .FirstOrDefault();
            string edge = edgeHit.edge ?? "free";

            // A screen edge right beside the flyout: docked there, the widget would only be squeezed into the
            // narrow gap next to the flyout, so it attaches to that flyout side instead (the flyout moves over
            // if the pair does not fit). This wins over the cursor-distance rule below.
            int roomPx = 0;
            string? crowdedSide = edge == "free" ? null
                : FindCrowdedFlyoutSide(edge, cl, ct, cr, cb, mon, monitor.workArea, dpi, out roomPx);
            if (crowdedSide != null)
            {
                newPlacement = new StandalonePlacement(crowdedSide is "left" or "right", 0, 0, crowdedSide == "right", crowdedSide);
                Logger.Info("Standalone widget dropped at the {Edge} screen edge beside the media flyout ({Room}px of room): attached to side={Side} instead",
                    edge, roomPx, crowdedSide);
                return;
            }

            // Magnet: dropped next to a side of the media flyout -> attach to that side (the flyout then
            // moves if the pair would not fit on screen). If a screen edge also qualifies, whichever of the
            // two the cursor is nearer to wins.
            string? attach = FindAttachSide(cl, ct, cr, cb, dpi, cursor, out int attachCursorDist);
            if (attach != null && (edge == "free" || attachCursorDist <= edgeHit.cursorDist))
            {
                newPlacement = new StandalonePlacement(attach is "left" or "right", 0, 0, attach == "right", attach);
                Logger.Info("Standalone widget attached to the media flyout: side={Side} (cursor {AttachDist}px from the flyout, edge={Edge} {EdgeDist}px)",
                    attach, attachCursorDist, edge, edge == "free" ? -1 : edgeHit.cursorDist);
                return;
            }
            if (attach != null)
                Logger.Info("Screen edge {Edge} beats the flyout side {Side}: cursor {EdgeDist}px from the edge, {AttachDist}px from the flyout",
                    edge, attach, edgeHit.cursorDist, attachCursorDist);

            // The right edge flips the widget (cover at the bottom), like the right side of the flyout
            bool toVertical = edge is "left" or "right";
            bool toFlipped = edge == "right";

            // Where along the edge: keep the widget where it is when the orientation stays the same;
            // when it changes, put the cover under the cursor instead. The cover is at the widget start,
            // or at the end when flipped (a flipped placement is anchored at the widget end).
            bool keep = toVertical == _layoutVertical && toFlipped == _layoutFlipped;
            int x = keep ? wl : cursor.X - t / 2;
            int y = keep ? (toFlipped ? wb : wt) : (toFlipped ? cursor.Y + t / 2 : cursor.Y - t / 2);

            // Keep the anchor on this monitor even if the widget was dropped partly off-screen
            x = Math.Clamp(x, (int)mon.Left, (int)mon.Right - 1);
            y = Math.Clamp(y, (int)mon.Top, (int)mon.Bottom - 1);

            // Floating: same row as before if it was horizontal, otherwise the cursor's row
            int floatCross = _layoutVertical ? cursor.Y - t / 2 : (wt + wb) / 2 - t / 2;

            newPlacement = edge switch
            {
                "top" => new StandalonePlacement(false, (int)mon.Top, x),
                "bottom" => new StandalonePlacement(false, (int)mon.Bottom - t, x),
                "left" => new StandalonePlacement(true, (int)mon.Left, y),
                "right" => new StandalonePlacement(true, (int)mon.Right - t, y, Flipped: true),
                _ => new StandalonePlacement(false, Math.Clamp(floatCross, (int)mon.Top, (int)mon.Bottom - t), x),
            };

            Logger.Info("Standalone widget dropped: edge={Edge} placement={Placement}", edge, newPlacement);

            // Dropped onto the taskbar's own buttons (known from the last time the taskbar was shown): pushed
            // into the nearest free stretch of the taskbar row, with the jelly bounce. A widget that turns
            // horizontal here is checked once it is laid out (on the next position update).
            if (!toVertical && !_layoutVertical
                && TryAvoidTaskbarItems(cl, newPlacement.Cross, cr, newPlacement.Cross + t, mon, dpi, out int shift))
            {
                newPlacement = newPlacement with { Primary = newPlacement.Primary + shift };
                jellySide = shift < 0 ? "left" : "right";
                Logger.Info("Widget dropped on the taskbar buttons: pushed {Shift}px", shift);
            }
            _taskbarItemsQueriedAt = long.MinValue / 2; // read the buttons again soon: the taskbar is likely shown now
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Standalone widget drag finish failed");
        }
        finally
        {
            if (newPlacement != null)
                ApplyPlacement(newPlacement, jellySide);
            else
                UpdatePosition();
        }
    }

    /// <summary>
    /// If the content overlaps the shown flyout: the flyout side it is pushed out through, i.e. the side its
    /// center is on (see <see cref="SideOf"/>), and how far it reached in past that side. Null if no overlap.
    /// </summary>
    private string? FindOverlapSide(int cl, int ct, int cr, int cb, out int overlapPx)
    {
        overlapPx = 0;
        if (!TryGetLiveFlyoutRect(out RECT f))
            return null;
        if (cr <= f.Left || cl >= f.Right || cb <= f.Top || ct >= f.Bottom)
            return null;

        string side = SideOf(f, cl, ct, cr, cb);
        overlapPx = side switch
        {
            "top" => cb - f.Top,
            "bottom" => f.Bottom - ct,
            "left" => cr - f.Left,
            _ => f.Right - cl,
        };
        return side;
    }

    /// <summary>
    /// Which side of <paramref name="f"/> the content's center is on, measured against f's own proportions
    /// (the boundaries are f's diagonals). This is the side the user is visibly aiming at, whatever the
    /// widget's current orientation: a horizontal widget pushed into the left part of the flyout means
    /// "left", even though moving it up or down would be the shorter way out.
    /// </summary>
    internal static string SideOf(RECT f, int cl, int ct, int cr, int cb)
    {
        double halfW = Math.Max(1, (f.Right - f.Left) / 2.0);
        double halfH = Math.Max(1, (f.Bottom - f.Top) / 2.0);
        double nx = ((cl + cr) / 2.0 - (f.Left + f.Right) / 2.0) / halfW;
        double ny = ((ct + cb) / 2.0 - (f.Top + f.Bottom) / 2.0) / halfH;
        if (Math.Abs(nx) > Math.Abs(ny))
            return nx < 0 ? "left" : "right";
        return ny < 0 ? "top" : "bottom";
    }

    /// <summary>
    /// Switches to a new placement. If that changes the orientation or flip, the widget folds away along
    /// its old length, switches, and unfolds along the new one (a card flip; the strip is too thin to spin).
    /// </summary>
    /// <param name="jellySide">Set when the widget is pushed out of the flyout through that side: it then
    /// bounces away from the flyout and, if it keeps its orientation, squashes like jelly.</param>
    private void ApplyPlacement(StandalonePlacement placement, string? jellySide = null)
    {
        // A newer change wins over an unfinished flip
        int generation = ++_flipGeneration;
        WidgetCanvas.RenderTransform = Transform.Identity;

        bool flipping = placement.Vertical != _layoutVertical || (placement.Vertical && placement.Flipped) != _layoutFlipped;

        void Switch()
        {
            // Resolved only now: measuring switches the widget's orientation, which must not show while folding
            if (placement.Attach != null && TryResolveAttachedPlacement(placement, out var resolved))
                placement = resolved;

            // Same orientation: glide to the new place; otherwise lay out at once (hidden by the flip)
            if (flipping)
            {
                _placement = placement;
                LayoutNow();
            }
            else
            {
                MoveToPlacement(placement);
                if (_springActive)
                    _springReason = placement.Attach != null ? "attach" : "drop";
            }

            if (jellySide != null)
                Jelly(jellySide, squash: !flipping, generation);
            SavePlacement(placement);

            // An attached pair must fit on screen as a whole: move the flyout if needed
            if (placement.Attach != null)
                _mainWindow?.KeepFlyoutGroupOnScreen();
        }

        if (!flipping || _lastContentRect == Rect.Empty || SettingsManager.Current.FlyoutAnimationSpeed == 0)
        {
            Switch();
            return;
        }

        var fold = new ScaleTransform(1, 1);
        SetScaleCenter(fold);
        WidgetCanvas.RenderTransform = fold;

        var shrink = new System.Windows.Media.Animation.DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(FlipShrinkMs))
        {
            EasingFunction = new System.Windows.Media.Animation.QuadraticEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseIn }
        };
        shrink.Completed += (s, e) =>
        {
            if (generation != _flipGeneration)
                return;
            Switch();

            var unfold = new ScaleTransform(1, 1);
            SetScaleCenter(unfold);
            var axis = _layoutVertical ? ScaleTransform.ScaleYProperty : ScaleTransform.ScaleXProperty;
            unfold.SetValue(axis, 0.0);
            WidgetCanvas.RenderTransform = unfold;

            var grow = new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(FlipGrowMs))
            {
                EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
            };
            grow.Completed += (s2, e2) =>
            {
                if (generation == _flipGeneration)
                    WidgetCanvas.RenderTransform = Transform.Identity;
            };
            unfold.BeginAnimation(axis, grow);
        };
        fold.BeginAnimation(_layoutVertical ? ScaleTransform.ScaleYProperty : ScaleTransform.ScaleXProperty, shrink);
    }

    private const double JellyImpulseDipPerSec = 450;

    /// <summary>
    /// Jelly bounce after being pushed out of the flyout: an extra push away from the flyout (the spring
    /// brings it back), and optionally a quick squash along the push direction that wobbles back.
    /// </summary>
    private void Jelly(string side, bool squash, int generation)
    {
        if (SettingsManager.Current.FlyoutAnimationSpeed == 0)
            return;

        double impulse = JellyImpulseDipPerSec * (_lastDpiScale > 0 ? _lastDpiScale : 1.0);
        var (ix, iy) = side switch
        {
            "top" => (0.0, -impulse),
            "bottom" => (0.0, impulse),
            "left" => (-impulse, 0.0),
            _ => (impulse, 0.0),
        };

        if (_springActive)
        {
            _springVX += ix;
            _springVY += iy;
        }
        else
        {
            // Already in place (e.g. after a flip): bounce out from here and back
            GetWindowRect(new WindowInteropHelper(this).Handle, out RECT win);
            SpringTo(win.Left, win.Top, ix, iy);
        }
        _springReason ??= "push-out";

        if (!squash)
            return;

        var scale = new ScaleTransform(1, 1);
        SetScaleCenter(scale);
        WidgetCanvas.RenderTransform = scale;

        var wobble = new System.Windows.Media.Animation.DoubleAnimationUsingKeyFrames();
        wobble.KeyFrames.Add(new System.Windows.Media.Animation.EasingDoubleKeyFrame(0.8,
            System.Windows.Media.Animation.KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(80)),
            new System.Windows.Media.Animation.QuadraticEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }));
        wobble.KeyFrames.Add(new System.Windows.Media.Animation.EasingDoubleKeyFrame(1.0,
            System.Windows.Media.Animation.KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(420)),
            new System.Windows.Media.Animation.ElasticEase { Oscillations = 2, Springiness = 6, EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }));
        wobble.Completed += (s, e) =>
        {
            if (generation == _flipGeneration)
                WidgetCanvas.RenderTransform = Transform.Identity;
        };
        bool alongY = side is "top" or "bottom";
        scale.BeginAnimation(alongY ? ScaleTransform.ScaleYProperty : ScaleTransform.ScaleXProperty, wobble);
    }

    /// <summary>Scale around the center of the visible content (widget + visualizer).</summary>
    private void SetScaleCenter(ScaleTransform scale)
    {
        Rect c = _lastContentRect == Rect.Empty ? _lastWidgetRect : _lastContentRect;
        if (c == Rect.Empty || _lastDpiScale <= 0)
            return;
        scale.CenterX = (c.Left + c.Width / 2) / _lastDpiScale;
        scale.CenterY = (c.Top + c.Height / 2) / _lastDpiScale;
    }

    /// <summary>Re-lays out the widget right away (no taskbar queries when a placement is set).</summary>
    private void LayoutNow()
    {
        StopSpring();
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (_lastTaskbarHandle == IntPtr.Zero || hwnd == IntPtr.Zero)
        {
            UpdatePosition();
            return;
        }
        CalculateAndSetPosition(_lastTaskbarHandle, hwnd, _lastIsMainTaskbarSelected, fast: true);
    }

    /// <summary>Sets a rotation layout transform only when it changes: a new transform object forces a
    /// layout pass every time, which shows as stutter when the widget follows the flyout.</summary>
    private static void SetRotation(FrameworkElement element, double? angle)
    {
        if (angle == null)
        {
            if (element.LayoutTransform is not null && element.LayoutTransform != Transform.Identity)
                element.LayoutTransform = Transform.Identity;
            return;
        }
        if (element.LayoutTransform is RotateTransform r && r.Angle == angle.Value)
            return;
        element.LayoutTransform = new RotateTransform(angle.Value);
    }

    /// <summary>Visualizer side relative to the widget; a flipped widget mirrors it.</summary>
    private static int EffectiveVisualizerPosition(bool flipped)
    {
        int p = SettingsManager.Current.TaskbarVisualizerPosition;
        return flipped && p is 0 or 1 ? 1 - p : p;
    }

    // ---- Magnet to the media flyout ----

    /// <summary>The flyout's window rect, if it is shown and fully faded in (not mid open/close animation).</summary>
    private bool TryGetLiveFlyoutRect(out RECT rect)
    {
        rect = default;
        if (_mainWindow == null)
            return false;
        IntPtr h = new WindowInteropHelper(_mainWindow).Handle;
        if (h == IntPtr.Zero || !IsWindowVisible(h) || IsIconic(h) || _mainWindow.Opacity < 0.99)
            return false;
        return GetWindowRect(h, out rect);
    }

    /// <summary>Where the flyout is now, or where it last rested if it is hidden or animating.</summary>
    private bool TryGetFlyoutRestRect(out RECT rect)
    {
        if (TryGetLiveFlyoutRect(out rect))
        {
            _flyoutRestRect = rect;
            _hasFlyoutRest = true;
            return true;
        }
        rect = _flyoutRestRect;
        return _hasFlyoutRest;
    }

    private const double EdgeCrowdedDip = 80; // less free room than this between an edge dock and the flyout: attach instead

    /// <summary>
    /// For a drop at a screen edge: the flyout side facing that edge if the widget is beside the flyout there
    /// and docking at the edge would leave less than <see cref="EdgeCrowdedDip"/> of free room between the
    /// docked widget and the flyout. The taskbar's own edge never counts: the widget sits on the taskbar
    /// there, which is a place of its own. Null otherwise.
    /// </summary>
    /// <param name="roomPx">The free room that docking would leave (physical pixels, may be negative).</param>
    private string? FindCrowdedFlyoutSide(string edge, int cl, int ct, int cr, int cb, Rect mon, Rect wa, double dpi, out int roomPx)
    {
        roomPx = 0;
        if (!TryGetLiveFlyoutRect(out RECT f))
            return null;

        bool taskbarEdge = edge switch
        {
            "top" => wa.Top > mon.Top,
            "bottom" => wa.Bottom < mon.Bottom,
            "left" => wa.Left > mon.Left,
            _ => wa.Right < mon.Right,
        } || IsTaskbarRowAtEdge(edge, mon); // an auto-hide taskbar does not shrink the work area
        if (taskbarEdge)
            return null;

        // Beside the flyout along that edge (within the attach distance of its span)
        int snap = (int)(AttachSnapDip * dpi);
        bool beside = edge is "left" or "right"
            ? cb > f.Top - snap && ct < f.Bottom + snap
            : cr > f.Left - snap && cl < f.Right + snap;
        if (!beside)
            return null;

        roomPx = edge switch
        {
            "top" => f.Top - (int)mon.Top,
            "bottom" => (int)mon.Bottom - f.Bottom,
            "left" => f.Left - (int)mon.Left,
            _ => (int)mon.Right - f.Right,
        } - _taskbarThickness;
        return roomPx < (int)(EdgeCrowdedDip * dpi) ? edge : null;
    }

    /// <summary>
    /// True if the taskbar row last read (see RefreshTaskbarItems) lies along this edge of the monitor.
    /// Unlike the work area, this also finds an auto-hide taskbar.
    /// </summary>
    private bool IsTaskbarRowAtEdge(string edge, Rect mon)
    {
        if (!_taskbarItemsKnown)
            return false;
        RECT b = _taskbarItemsBand;
        if (b.Right <= mon.Left || b.Left >= mon.Right || b.Bottom <= mon.Top || b.Top >= mon.Bottom)
            return false; // another monitor's taskbar
        bool horizontal = b.Right - b.Left > b.Bottom - b.Top;
        return edge switch
        {
            "top" => horizontal && b.Top <= mon.Top,
            "bottom" => horizontal && b.Bottom >= mon.Bottom,
            "left" => !horizontal && b.Left <= mon.Left,
            _ => !horizontal && b.Right >= mon.Right,
        };
    }

    /// <summary>The flyout side the dropped content is next to (gap within the attach distance, overlapping
    /// along that side), nearest first; null if none or the flyout is not shown.</summary>
    /// <param name="cursorDist">How far the cursor is from that flyout side (its line), in pixels.</param>
    private string? FindAttachSide(int cl, int ct, int cr, int cb, double dpi, POINT cursor, out int cursorDist)
    {
        cursorDist = int.MaxValue;
        string? side = FindAttachSide(cl, ct, cr, cb, dpi);
        if (side == null || !TryGetLiveFlyoutRect(out RECT f))
            return side;

        cursorDist = side switch
        {
            "top" => Math.Abs(cursor.Y - f.Top),
            "bottom" => Math.Abs(cursor.Y - f.Bottom),
            "left" => Math.Abs(cursor.X - f.Left),
            _ => Math.Abs(cursor.X - f.Right),
        };
        return side;
    }

    private string? FindAttachSide(int cl, int ct, int cr, int cb, double dpi)
    {
        if (!TryGetLiveFlyoutRect(out RECT f))
            return null;

        int snap = (int)(AttachSnapDip * dpi);
        bool alongX = cr > f.Left && cl < f.Right;
        bool alongY = cb > f.Top && ct < f.Bottom;
        var sides = new List<(string side, int gap)>();
        if (alongX)
        {
            sides.Add(("top", Math.Abs(f.Top - cb)));
            sides.Add(("bottom", Math.Abs(ct - f.Bottom)));
        }
        if (alongY)
        {
            sides.Add(("left", Math.Abs(f.Left - cr)));
            sides.Add(("right", Math.Abs(cl - f.Right)));
        }
        return sides.Where(s => s.gap <= snap).OrderBy(s => s.gap).Select(s => s.side).FirstOrDefault();
    }

    /// <summary>
    /// Position for a widget attached to a flyout side: an 8 DIP gap from the flyout; along the side, aligned
    /// to the flyout's left/top end when the flyout is near that screen edge, to its right/bottom end when
    /// near the opposite edge, centered otherwise. Left side: vertical, cover on top. Right side: flipped.
    /// </summary>
    private bool TryResolveAttachedPlacement(StandalonePlacement placement, out StandalonePlacement resolved)
        => TryResolveAttachedPlacement(placement, out resolved, allowSideSwitch: true);

    /// <param name="allowSideSwitch">If the widget would cover taskbar buttons on the top or bottom side (e.g. a
    /// flyout resting just above the taskbar), try the opposite side instead and use it if it is clear.</param>
    private bool TryResolveAttachedPlacement(StandalonePlacement placement, out StandalonePlacement resolved, bool allowSideSwitch)
    {
        resolved = placement;
        if (!TryGetFlyoutRestRect(out RECT f))
            return false;

        var monitor = MonitorUtil.GetMonitor(new POINT { X = (f.Left + f.Right) / 2, Y = (f.Top + f.Bottom) / 2 });
        Rect wa = monitor.workArea;
        double dpi = monitor.dpiX > 0 ? monitor.dpiX / 96.0 : 1.0;
        int t = _taskbarThickness;

        string side = placement.Attach!;
        bool vertical = side is "left" or "right";
        bool flipped = side == "right";

        // Content size in the attached orientation
        var m = MeasureContent(vertical, flipped, dpi);
        int pw = m.widgetLength;
        int visualizerBefore = m.before;
        int thickness = Math.Max(m.widgetThickness, m.visualizerThickness); // across the strip, centered in it
        int length = m.before + pw + m.after;                              // along the strip
        int gap = (int)(AttachGapDip * dpi);
        _attachExtentPx = gap + thickness;

        int cross = side switch
        {
            "top" => f.Top - gap - (t + thickness) / 2,
            "bottom" => f.Bottom + gap - (t - thickness) / 2,
            "left" => f.Left - gap - (t + thickness) / 2,
            _ => f.Right + gap - (t - thickness) / 2,
        };

        int fs = vertical ? f.Top : f.Left;
        int fe = vertical ? f.Bottom : f.Right;
        int ss = (int)(vertical ? wa.Top : wa.Left);
        int se = (int)(vertical ? wa.Bottom : wa.Right);
        int near = (int)(AttachEdgeAlignDip * dpi);
        int contentStart = fs - ss <= near ? fs
            : se - fe <= near ? fe - length
            : fs + (fe - fs - length) / 2;
        int widgetStart = contentStart + visualizerBefore;
        int primary = flipped ? widgetStart + pw : widgetStart;

        resolved = new StandalonePlacement(vertical, cross, primary, flipped, side);

        if (allowSideSwitch && !vertical)
        {
            Rect mon = monitor.monitorArea;
            int ct = cross + (t - thickness) / 2;
            if (CoversTaskbarItems(contentStart, ct, contentStart + length, ct + thickness, mon, dpi))
            {
                string other = side == "bottom" ? "top" : "bottom";
                if (TryResolveAttachedPlacement(placement with { Attach = other }, out var alt, allowSideSwitch: false))
                {
                    int act = alt.Cross + (t - thickness) / 2;
                    bool onScreen = act >= mon.Top && act + thickness <= mon.Bottom;
                    if (onScreen && !CoversTaskbarItems(contentStart, act, contentStart + length, act + thickness, mon, dpi))
                    {
                        Logger.Info("Attached widget would cover taskbar buttons on flyout side={Side}: moved to side={Other}", side, other);
                        resolved = alt;
                    }
                }
            }
        }
        return true;
    }

    /// <summary>
    /// How far an attached widget sticks out beyond each flyout side (physical pixels), so the flyout
    /// can keep the pair on screen and snap the pair's outer edges. All zero if not attached.
    /// </summary>
    internal (int left, int top, int right, int bottom) GetFlyoutGroupExtents()
    {
        // Also while auto-hide has hidden the widget, so it has room when it comes back
        if (_placement?.Attach == null || _attachExtentPx <= 0 || !SettingsManager.Current.TaskbarWidgetEnabled)
            return (0, 0, 0, 0);

        int e = _attachExtentPx;
        return _placement.Attach switch
        {
            "top" => (0, e, 0, 0),
            "bottom" => (0, 0, 0, e),
            "left" => (e, 0, 0, 0),
            _ => (0, 0, e, 0),
        };
    }

    /// <summary>Follows the flyout while it is shown; called on its moves and when it finishes fading in.</summary>
    internal void FollowFlyout()
    {
        if (!StandaloneMode || _isClosing || _dragging || _placement?.Attach == null)
            return;
        if (!TryGetLiveFlyoutRect(out RECT f))
            return;
        if (f.Left == _lastFollowedFlyoutRect.Left && f.Top == _lastFollowedFlyoutRect.Top
            && f.Right == _lastFollowedFlyoutRect.Right && f.Bottom == _lastFollowedFlyoutRect.Bottom)
            return;

        _lastFollowedFlyoutRect = f;

        // Glides after the flyout on a spring (elastic follow); alignment changes glide the same way.
        // Only a change of orientation or size needs a new layout.
        if (TryResolveAttachedPlacement(_placement!, out var next))
            MoveToPlacement(next);
    }

    private const double DetachDistanceDip = 24;
    private const double DetachImpulseDipPerSec = 500;

    /// <summary>
    /// Right-click on the flyout: the attached widget lets go and springs a little away from the flyout
    /// (it bounces even where the screen edge leaves no room), then stays where it is, free.
    /// </summary>
    internal bool DetachFromFlyout()
    {
        if (!StandaloneMode || _dragging || _placement?.Attach is not string side)
            return false;

        var handlerTime = System.Diagnostics.Stopwatch.StartNew();
        var p = _placement;
        double dpi = _lastDpiScale > 0 ? _lastDpiScale : 1.0;
        int away = (int)(DetachDistanceDip * dpi);
        int sign = side is "top" or "left" ? -1 : 1;
        int t = _taskbarThickness;

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        GetWindowRect(hwnd, out RECT win);
        Rect mon = MonitorUtil.GetMonitor(hwnd).monitorArea;
        int cross = p.Vertical
            ? Math.Clamp(p.Cross + sign * away, (int)mon.Left, (int)mon.Right - t)
            : Math.Clamp(p.Cross + sign * away, (int)mon.Top, (int)mon.Bottom - t);

        var free = p with { Cross = cross, Attach = null };
        double impulse = sign * DetachImpulseDipPerSec * dpi;
        MoveToPlacement(free, p.Vertical ? impulse : 0, p.Vertical ? 0 : impulse);
        _springReason = _springActive ? "detach" : null;
        SavePlacement(free);
        Logger.Info("Standalone widget detached from the media flyout: was side={Side}, handled in {Ms:F1} ms",
            side, handlerTime.Elapsed.TotalMilliseconds);
        return true;
    }

    /// <summary>
    /// Screen rect of the visible content (widget + visualizer) when the widget is shown and NOT attached,
    /// so the flyout can snap onto it; vertical tells its current orientation.
    /// </summary>
    internal bool TryGetFreeWidgetRect(out RECT content, out bool vertical)
    {
        content = default;
        vertical = _layoutVertical;
        if (!StandaloneMode || _placement?.Attach != null || _dragging || Visibility != Visibility.Visible
            || !SettingsManager.Current.TaskbarWidgetEnabled)
            return false;

        Rect c = _lastContentRect == Rect.Empty ? _lastWidgetRect : _lastContentRect;
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (c == Rect.Empty || hwnd == IntPtr.Zero || !IsWindowVisible(hwnd))
            return false;

        GetWindowRect(hwnd, out RECT win);
        content = new RECT
        {
            Left = win.Left + (int)c.Left,
            Top = win.Top + (int)c.Top,
            Right = win.Left + (int)c.Right,
            Bottom = win.Top + (int)c.Bottom,
        };
        return true;
    }

    /// <summary>
    /// The flyout was dropped overlapping the free widget: the widget is pushed out through the side that
    /// needs the shortest move, with the jelly bounce, and attaches there (same as dropping the widget
    /// into the flyout). Returns false if they do not overlap.
    /// </summary>
    internal bool PushOutOfFlyout()
    {
        if (!TryGetFreeWidgetRect(out RECT c, out _))
            return false;

        string? side = FindOverlapSide(c.Left, c.Top, c.Right, c.Bottom, out int overlapPx);
        if (side == null)
            return false;

        Logger.Info("Media flyout dropped onto the widget: widget pushed out to side={Side} (overlap {Overlap}px)", side, overlapPx);
        _lastFollowedFlyoutRect = default;
        ApplyPlacement(new StandalonePlacement(side is "left" or "right", 0, 0, side == "right", side), jellySide: side);
        return true;
    }

    /// <summary>The flyout was dropped onto the widget: attach the widget to the given flyout side.</summary>
    internal void AttachToFlyout(string side)
    {
        if (!StandaloneMode || _dragging)
            return;
        _lastFollowedFlyoutRect = default;
        ApplyPlacement(new StandalonePlacement(side is "left" or "right", 0, 0, side == "right", side));
    }

    /// <summary>The flyout drag ended: save the attached position (the widget finishes gliding there).</summary>
    internal void OnFlyoutDragFinished()
    {
        if (_placement?.Attach == null)
            return;
        SavePlacement(_placement);
    }

    /// <summary>Saves the attached position, for the next start.</summary>
    internal void SaveAttachedPlacement()
    {
        if (_placement?.Attach != null)
            SavePlacement(_placement);
    }

    private void MainWindow_LocationChanged(object? sender, EventArgs e) => FollowFlyout();

    private void MainWindow_OpacityChanged(object? sender, EventArgs e)
    {
        if (_mainWindow != null && _mainWindow.Opacity >= 0.99)
            FollowFlyout();
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    /// <summary>
    /// Builds the virtual taskbar strip for a saved placement. Fails if the placement is no longer on any monitor
    /// (e.g. the monitor layout changed), in which case the regular taskbar-based position is used.
    /// </summary>
    private bool TryGetPlacementStrip(StandalonePlacement placement, out RECT strip, out double dpiScale, out int primaryInStrip)
    {
        strip = default;
        dpiScale = 1.0;
        primaryInStrip = 0;

        int t = _taskbarThickness;
        POINT anchor = placement.Vertical
            ? new POINT { X = placement.Cross + t / 2, Y = placement.Primary }
            : new POINT { X = placement.Primary, Y = placement.Cross + t / 2 };

        // An attached widget is placed next to the flyout, which is on screen: use the nearest monitor
        var monitor = MonitorUtil.GetMonitor(anchor, placement.Attach != null
            ? MonitorFromWindowFlags.DEFAULTTONEAREST
            : MonitorFromWindowFlags.DEFAULTTONULL);
        Rect mon = monitor.monitorArea;
        if (mon.Width <= 0 || mon.Height <= 0)
            return false;

        dpiScale = monitor.dpiX > 0 ? monitor.dpiX / 96.0 : 1.0;

        // The strip is only as long as the content (visualizer + widget), kept on the monitor. Moving the
        // widget then only moves the window: its size and contents stay the same, which lets it glide.
        bool flipped = placement.Vertical && placement.Flipped;
        var m = MeasureContent(placement.Vertical, flipped, dpiScale);
        int length = m.before + m.widgetLength + m.after + StripSlackPx;
        int widgetStart = flipped ? placement.Primary - m.widgetLength : placement.Primary;
        // The user's edge distance: room at both ends of the row, and away from the edge it is docked to
        // (the taskbar's edge included). Not for an attached widget.
        int edgeRoom = placement.Attach == null ? (int)(SettingsManager.Current.TaskbarWidgetEdgeDistance * dpiScale) : 0;
        int monStart = (int)(placement.Vertical ? mon.Top : mon.Left) + edgeRoom;
        int monEnd = (int)(placement.Vertical ? mon.Bottom : mon.Right) - edgeRoom;
        int stripStart = Math.Clamp(widgetStart - m.before, monStart, Math.Max(monStart, monEnd - length));

        int cross = placement.Cross;
        if (edgeRoom > 0)
        {
            string? docked = placement.Vertical
                ? (cross == (int)mon.Left ? "left" : cross == (int)mon.Right - t ? "right" : null)
                : (cross == (int)mon.Top ? "top" : cross == (int)mon.Bottom - t ? "bottom" : null);
            if (docked != null)
                cross += docked is "left" or "top" ? edgeRoom : -edgeRoom;
        }

        strip = placement.Vertical
            ? new RECT { Left = cross, Right = cross + t, Top = stripStart, Bottom = stripStart + length }
            : new RECT { Left = stripStart, Right = stripStart + length, Top = cross, Bottom = cross + t };
        primaryInStrip = placement.Primary - stripStart;
        return true;
    }

    private const int StripSlackPx = 2; // rounding room at the end of a compact strip

    /// <summary>Widget length and thickness and the visualizer before/after it along the strip,
    /// in physical pixels, for the given orientation.</summary>
    private (int widgetLength, int widgetThickness, int before, int after, int visualizerThickness) MeasureContent(bool vertical, bool flipped, double dpi)
    {
        Widget.SetVerticalMode(vertical, flipped);
        var (lw, lh) = Widget.CalculateSize(dpi);
        int pw = (int)(lw * dpi * _scale);
        int ph = (int)(lh * dpi);

        int before = 0, after = 0, vh = 0;
        if (SettingsManager.Current.TaskbarVisualizerEnabled)
        {
            int v = (int)Math.Ceiling(TaskbarVisualizer.Width * dpi);
            vh = (int)(TaskbarVisualizer.Height * dpi);
            if (EffectiveVisualizerPosition(flipped) == 0) before = v;
            else after = v;
        }
        return (pw, ph, before, after, vh);
    }

    // ---- Elastic movement ----

    private const double SpringFrequencyHz = 3.2; // how quickly it catches up
    private const double SpringDampingRatio = 0.5; // < 1 overshoots a little: the sway
    private bool _springActive;
    private double _springX, _springY, _springVX, _springVY;
    private int _springTargetX, _springTargetY;
    private VsyncTicker? _springTicker;

    /// <summary>
    /// Glides the window to (x, y) on a damped spring, one step per screen refresh (see VsyncTicker).
    /// A new target while it is moving just redirects it, which gives the elastic follow.
    /// Optional impulse in pixels per second.
    /// </summary>
    private void SpringTo(int x, int y, double impulseX = 0, double impulseY = 0)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        _springTargetX = x;
        _springTargetY = y;

        if (SettingsManager.Current.FlyoutAnimationSpeed == 0)
        {
            StopSpring();
            SetWindowPos(hwnd, 0, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
            ApplyRestingZOrder(hwnd);
            return;
        }

        if (!_springActive)
        {
            GetWindowRect(hwnd, out RECT win);
            if (win.Left == x && win.Top == y && impulseX == 0 && impulseY == 0)
                return;
            _springX = win.Left;
            _springY = win.Top;
            _springVX = _springVY = 0;
            _springActive = true;
            _springWatch.Restart();
            _springFrames = 0;
            _springMaxGapMs = 0;
            _springFirstFrameMs = -1;
            _springLastWallMs = 0;
            _springTicker ??= new VsyncTicker(Dispatcher, SpringStep);
            _springTicker.Start();
        }
        _springVX += impulseX;
        _springVY += impulseY;
    }

    private void StopSpring()
    {
        if (!_springActive)
            return;
        _springActive = false;
        _springTicker?.Stop();
    }

    private void SpringStep()
    {
        if (!_springActive || _isClosing)
        {
            _springTicker?.Stop();
            return;
        }

        // Real elapsed time since the previous step (also shows a stalled UI thread as a long gap)
        double wallMs = _springWatch.Elapsed.TotalMilliseconds;
        double dt = Math.Clamp((wallMs - _springLastWallMs) / 1000.0, 0.001, 0.05);
        if (_springFirstFrameMs < 0)
            _springFirstFrameMs = wallMs;
        else
            _springMaxGapMs = Math.Max(_springMaxGapMs, wallMs - _springLastWallMs);
        _springLastWallMs = wallMs;
        _springFrames++;

        double w = 2 * Math.PI * SpringFrequencyHz;
        double k = w * w, c = 2 * SpringDampingRatio * w;
        int steps = Math.Max(1, (int)Math.Ceiling(dt / 0.004)); // integrate in steps of at most 4 ms
        double h = dt / steps;
        for (int i = 0; i < steps; i++)
        {
            _springVX += (k * (_springTargetX - _springX) - c * _springVX) * h;
            _springVY += (k * (_springTargetY - _springY) - c * _springVY) * h;
            _springX += _springVX * h;
            _springY += _springVY * h;
        }

        bool settled = Math.Abs(_springTargetX - _springX) < 0.5 && Math.Abs(_springTargetY - _springY) < 0.5
            && Math.Abs(_springVX) < 20 && Math.Abs(_springVY) < 20;
        int nx = settled ? _springTargetX : (int)Math.Round(_springX);
        int ny = settled ? _springTargetY : (int)Math.Round(_springY);

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            // fork: while gliding the widget stays above the media flyout (it is what moves); once settled
            // it goes back to its resting order, below a shown flyout
            if (!StandaloneMode || settled)
                SetWindowPos(hwnd, 0, nx, ny, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
            else
                SetWindowPos(hwnd, MovingInsertAfter(), nx, ny, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE);
            if (settled)
                ApplyRestingZOrder(hwnd);
        }

        if (settled || hwnd == IntPtr.Zero)
        {
            StopSpring();
            if (_springReason != null)
            {
                Logger.Info("Widget glide ({Reason}): {Frames} frames in {Total:F0} ms, first frame after {First:F0} ms, longest gap {Gap:F0} ms",
                    _springReason, _springFrames, wallMs, _springFirstFrameMs, _springMaxGapMs);
                _springReason = null;
            }
        }
    }

    // Glide timing, logged for attach/detach/drop glides (not for every follow)
    private readonly System.Diagnostics.Stopwatch _springWatch = new();
    private int _springFrames;
    private double _springMaxGapMs, _springFirstFrameMs, _springLastWallMs;
    private string? _springReason;

    /// <summary>
    /// Switches to a placement: glides there when only the position changes (same orientation, size and
    /// DPI, so the window just moves), otherwise lays the widget out again at once.
    /// </summary>
    private void MoveToPlacement(StandalonePlacement placement, double impulseX = 0, double impulseY = 0)
    {
        _placement = placement;
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero && _lastContentRect != Rect.Empty
            && placement.Vertical == _layoutVertical && (placement.Vertical && placement.Flipped) == _layoutFlipped
            && TryGetPlacementStrip(placement, out RECT strip, out double dpi, out _)
            && Math.Abs(dpi - _lastDpiScale) < 0.001
            && GetWindowRect(hwnd, out RECT win)
            && strip.Right - strip.Left == win.Right - win.Left
            && strip.Bottom - strip.Top == win.Bottom - win.Top)
        {
            SpringTo(strip.Left, strip.Top, impulseX, impulseY);
            return;
        }
        LayoutNow();
    }

    private static StandalonePlacement? LoadPlacement()
    {
        try
        {
            if (!System.IO.File.Exists(PlacementFile))
                return null;

            // "H|V cross primary [F|N attach|-]" (the last two fields were added later and are optional)
            var parts = System.IO.File.ReadAllText(PlacementFile).Trim().Split(' ');
            if (parts.Length != 3 && parts.Length != 5)
                return null;

            bool flipped = parts.Length == 5 && parts[3] == "F";
            string? attach = parts.Length == 5 && parts[4] is "top" or "bottom" or "left" or "right" ? parts[4] : null;
            return new StandalonePlacement(
                parts[0] == "V",
                int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture),
                int.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture),
                flipped,
                attach);
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Could not read standalone widget placement; using default position");
            return null;
        }
    }

    private static void SavePlacement(StandalonePlacement placement)
    {
        // Off the UI thread: this often runs right as a glide or flip starts
        BackgroundFileWriter.Write(PlacementFile, string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{(placement.Vertical ? "V" : "H")} {placement.Cross} {placement.Primary} {(placement.Flipped ? "F" : "N")} {placement.Attach ?? "-"}"));
    }

    /// <summary>
    /// Whether the standalone topmost widget hides for a full-screen app. Exclusive D3D full-screen always
    /// hides it (showing a window there can minimize the game). Borderless full-screen games and videos
    /// (QUNS_BUSY) and presentation mode hide it unless TaskbarWidgetShowOverFullscreen is on.
    /// </summary>
    private static bool IsFullscreenForeground()
    {
        try
        {
            if (SHQueryUserNotificationState(out QUERY_USER_NOTIFICATION_STATE state) != 0)
                return false;

            if (state == QUERY_USER_NOTIFICATION_STATE.QUNS_RUNNING_D3D_FULL_SCREEN)
                return true;
            if (SettingsManager.Current.TaskbarWidgetShowOverFullscreen)
                return false;
            return state is QUERY_USER_NOTIFICATION_STATE.QUNS_BUSY
                or QUERY_USER_NOTIFICATION_STATE.QUNS_PRESENTATION_MODE;
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Fullscreen check failed");
            return false;
        }
    }

    public void RefreshAppVolumeTooltip()
    {
        Widget.RefreshAppVolumeTooltip();
    }

    public void UpdatePlaybackProgress(TimeSpan position, TimeSpan duration, DateTimeOffset lastUpdatedAt, bool isPlaying)
    {
        if (!SettingsManager.Current.TaskbarWidgetEnabled || !SettingsManager.Current.IsPremiumUnlocked)
        {
            Widget.StopPlaybackProgress();
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => Widget.UpdatePlaybackProgress(position, duration, lastUpdatedAt, isPlaying));
            return;
        }

        Widget.UpdatePlaybackProgress(position, duration, lastUpdatedAt, isPlaying);
    }

    private (bool, Rect) GetTaskbarXamlElementRect(IntPtr taskbarHandle, ref AutomationElement? elementCache, string elementName)
    {
        if (taskbarHandle == IntPtr.Zero)
            return (false, Rect.Empty);

        try
        {
            // reset if monitor changed
            if (_lastSelectedMonitor != SettingsManager.Current.TaskbarWidgetSelectedMonitor)
                elementCache = null;

            // find widget in XAML
            if (elementCache == null)
            {
                if (_pendingAutomationTasks.TryGetValue(elementName, out var pendingTask) && !pendingTask.IsCompleted)
                    return (false, Rect.Empty);

                AutomationElement? found = null;
                var findTask = Task.Run(() =>
                {
                    var root = AutomationElement.FromHandle(taskbarHandle);
                    found = root.FindFirst(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.AutomationIdProperty, elementName));
                });
                _pendingAutomationTasks[elementName] = findTask;

                if (!findTask.Wait(1000))
                {
                    Logger.Warn("Timeout querying taskbar XAML element: " + elementName);
                    return (false, Rect.Empty);
                }

                // Propagate any exception from the background thread
                findTask.GetAwaiter().GetResult();
                elementCache = found;
            }

            if (elementCache == null) // widget most likely disabled
                return (false, Rect.Empty);

            try
            {
                if (_pendingAutomationTasks.TryGetValue(elementName, out var pendingTask) && !pendingTask.IsCompleted)
                {
                    elementCache = null;
                    return (false, Rect.Empty);
                }

                var cachedElement = elementCache;
                var boundsTask = Task.Run(() => cachedElement.Current.BoundingRectangle);
                _pendingAutomationTasks[elementName] = boundsTask;

                if (!boundsTask.Wait(500))
                {
                    Logger.Warn("Timeout getting bounds for taskbar XAML element: " + elementName);
                    elementCache = null;
                    return (false, Rect.Empty);
                }

                Rect elementRect = boundsTask.GetAwaiter().GetResult();

                if (elementRect == Rect.Empty) // widget shown before but most likely disabled now
                {
                    elementCache = null; // reset cache
                    return (false, Rect.Empty);
                }

                return (true, elementRect);
            }
            catch (ElementNotAvailableException)
            {
                // element became stale, reset cache
                Logger.Warn("Taskbar XAML element became stale, resetting cache: " + elementName);
                elementCache = null;
                return (false, Rect.Empty);
            }
        }
        catch (COMException ex)
        {
            Logger.Warn(ex, "COM error retrieving taskbar XAML element Rect: " + elementName);
            elementCache = null; // reset cache on error
            return (false, Rect.Empty);
        }
        catch (ElementNotAvailableException)
        {
            Logger.Warn("Taskbar XAML element not available, resetting cache: " + elementName);
            elementCache = null;
            return (false, Rect.Empty);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Error retrieving taskbar XAML element Rect: " + elementName);
            elementCache = null; // reset cache on error
            return (false, Rect.Empty);
        }
    }

    /// <summary>
    /// Attempts to locate the Windows taskbar widgets button and retrieves its bounding rectangle.
    /// </summary>
    /// <returns>A tuple where the first value indicates whether the widgets button was found (<see langword="true"/> if found;
    /// otherwise, <see langword="false"/>), and the second value is the bounding rectangle of the button if found, or
    /// <see cref="Rect.Empty"/> if not found.</returns>
    private (bool, Rect) GetTaskbarWidgetRect(IntPtr taskbarHandle)
    {
        return GetTaskbarXamlElementRect(taskbarHandle, ref _widgetElement, "WidgetsButton");
    }

    private (bool, Rect) GetSystemTrayRect(IntPtr taskbarHandle)
    {
        return GetTaskbarXamlElementRect(taskbarHandle, ref _trayElement, "SystemTrayIcon");
    }

    private (bool, Rect) GetTaskbarFrameRect(IntPtr taskbarHandle)
    {
        return GetTaskbarXamlElementRect(taskbarHandle, ref _taskbarFrameElement, "TaskbarFrame");
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosing = true;
        _timer.Stop();
        StopSpring();
        _noMediaTimer?.Stop();
        _springTicker?.Dispose();
        if (_mainWindow != null)
        {
            _mainWindow.LocationChanged -= MainWindow_LocationChanged;
            _flyoutOpacityDescriptor?.RemoveValueChanged(_mainWindow, MainWindow_OpacityChanged);
        }
        _autoHideTimer?.Stop();
        _autoHideTimer = null;
        Widget.StopPlaybackProgress();
        _widgetElement = null;
        _trayElement = null;
        _taskbarFrameElement = null;
        _pendingAutomationTasks.Clear();
        base.OnClosed(e);
    }
}
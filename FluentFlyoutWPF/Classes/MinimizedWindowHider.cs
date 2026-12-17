// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Windows;
using System.Windows.Interop;
using static FluentFlyout.Classes.NativeMethods;

namespace FluentFlyoutWPF.Classes;

/// <summary>
/// Fork: other programs can minimize Puru's windows, e.g. a screen automation tool clearing the desktop.
/// Windows shrinks a minimized window without a taskbar button to a small strip in the bottom-left corner
/// of the screen. This keeps that strip off screen until the window is restored.
/// </summary>
internal static class MinimizedWindowHider
{
    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

    private const int WM_SIZE = 0x0005;
    private const int SIZE_MINIMIZED = 1;
    private const int OffScreen = -32000; // where Windows itself parks minimized windows that have a taskbar button

    /// <summary>Call once the window has a handle. <paramref name="onRestored"/> runs after it is restored.</summary>
    public static void Attach(Window window, string name, Action? onRestored = null)
    {
        if (HwndSource.FromHwnd(new WindowInteropHelper(window).Handle) is not { } source)
            return;

        bool minimized = false;
        source.AddHook((IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            if (msg != WM_SIZE)
                return IntPtr.Zero;

            if (wParam.ToInt64() == SIZE_MINIMIZED)
            {
                SetWindowPos(hwnd, 0, OffScreen, OffScreen, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                if (!minimized)
                    Logger.Info("{Window} minimized by another program: hidden until it is restored", name);
                minimized = true;
            }
            else if (minimized)
            {
                minimized = false;
                Logger.Info("{Window} restored", name);
                if (onRestored != null)
                    window.Dispatcher.BeginInvoke(onRestored);
            }
            return IntPtr.Zero;
        });
    }

    public static bool IsMinimized(Window window)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        return hwnd != IntPtr.Zero && IsIconic(hwnd);
    }

    /// <summary>Brings the window back if it is minimized, without taking the focus.</summary>
    public static void Restore(Window? window)
    {
        if (window != null && IsMinimized(window))
            ShowWindow(new WindowInteropHelper(window).Handle, SW_SHOWNOACTIVATE);
    }
}

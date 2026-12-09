// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Threading;

namespace FluentFlyoutWPF.Classes;

/// <summary>
/// Fork change: calls an action on the UI thread once per screen refresh while running.
/// WPF's own frame loop (CompositionTarget.Rendering) drops to about 60-70 fps when nothing else is
/// animating, which looks uneven on high-refresh screens; this waits for each DWM composition
/// (DwmFlush) on a background thread instead, and posts one tick at a time to the UI thread
/// (a tick is never queued while the previous one is still waiting).
/// </summary>
internal sealed class VsyncTicker : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly Action _tick;
    private readonly AutoResetEvent _wake = new(false);
    private Thread? _thread;
    private volatile bool _running;
    private volatile bool _disposed;
    private int _tickPending;

    public VsyncTicker(Dispatcher dispatcher, Action tick)
    {
        _dispatcher = dispatcher;
        _tick = tick;
    }

    public bool IsRunning => _running;

    public void Start()
    {
        if (_disposed)
            return;
        _running = true;
        if (_thread == null)
        {
            _thread = new Thread(Loop) { IsBackground = true, Name = "VsyncTicker", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
        }
        _wake.Set();
    }

    public void Stop() => _running = false;

    public void Dispose()
    {
        _disposed = true;
        _running = false;
        _wake.Set();
    }

    private void Loop()
    {
        var wait = new System.Diagnostics.Stopwatch();
        while (!_disposed)
        {
            if (!_running)
            {
                _wake.WaitOne();
                continue;
            }

            // Wait for the next composition; if DWM has nothing to do it can return at once, so never spin
            wait.Restart();
            if (DwmFlush() != 0 || wait.Elapsed.TotalMilliseconds < 1)
                Thread.Sleep(1);

            if (_running && Interlocked.Exchange(ref _tickPending, 1) == 0)
                _dispatcher.BeginInvoke(DispatcherPriority.Normal, Run);
        }
    }

    private void Run()
    {
        Interlocked.Exchange(ref _tickPending, 0);
        if (_running && !_disposed)
            _tick();
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();
}

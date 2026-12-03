using System;
using System.Threading;
using Nexus.Overlay.Win32;

namespace Nexus.Overlay.PerfOverlay;

/// <summary>
/// Main-thread side of the performance overlay: starts its thread while the
/// feature is on, hands it each new config, and stops it when off, which
/// leaves the host exactly as it is without the feature.
/// </summary>
internal sealed class PerfOverlayController
{
    private const int StopJoinMs = 1000;
    private readonly object _gate = new();
    private Thread? _thread;
    private Thread? _stopping;
    private IntPtr _hwnd;
    private PerfOverlayConfig? _pending;

    /// <summary>The overlay thread is running; keeps the host from idle-exiting.</summary>
    public bool Active
    {
        get { lock (_gate) return _thread is not null; }
    }

    public void Apply(Func<int, PerfFeed?> fetch, PerfOverlayState? state)
    {
        var config = PerfOverlayConfig.From(state);
        if (!config.Enabled)
        {
            Stop();
            return;
        }
        IntPtr hwnd;
        lock (_gate)
        {
            if (_thread is not null && config == _pending) return;
            _pending = config;
            if (_thread is null)
            {
                _hwnd = IntPtr.Zero;
                var previous = _stopping;
                _stopping = null;
                _thread = new Thread(() =>
                {
                    // A stopped thread may still be inside a feed request; its window goes before this one exists.
                    if (previous is not null && !previous.Join(StopJoinMs)) Log.Warn("perf-overlay: previous thread did not stop in time");
                    PerfOverlayWindow.Run(this, fetch);
                })
                {
                    IsBackground = true,
                    Name = "perf-overlay",
                    Priority = ThreadPriority.BelowNormal,
                };
                _thread.Start();
                Log.Info("perf-overlay: started");
                return;
            }
            hwnd = _hwnd;
        }
        // Before the window exists the thread reads the pending config itself when it attaches.
        if (hwnd != IntPtr.Zero) Native.PostMessageW(hwnd, PerfOverlayWindow.WmApplyConfig, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>Never waits: the overlay thread closes after its current tick, and a restart waits for it on its own thread.</summary>
    public void Stop()
    {
        Thread? thread;
        IntPtr hwnd;
        lock (_gate)
        {
            thread = _thread;
            hwnd = _hwnd;
            _thread = null;
            _hwnd = IntPtr.Zero;
            _pending = null;
            if (thread is not null) _stopping = thread;
        }
        if (thread is null) return;
        // Before the window exists, Attach sees the thread replaced and it exits on its own.
        if (hwnd != IntPtr.Zero) Native.PostMessageW(hwnd, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        Log.Info("perf-overlay: stopped");
    }

    /// <summary>Overlay thread, once its window exists: the config to start with, or null when stopped meanwhile.</summary>
    internal PerfOverlayConfig? Attach(IntPtr hwnd)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_thread, Thread.CurrentThread)) return null;
            _hwnd = hwnd;
            return _pending;
        }
    }

    internal PerfOverlayConfig? Current()
    {
        lock (_gate)
            return ReferenceEquals(_thread, Thread.CurrentThread) ? _pending : null;
    }

    /// <summary>Overlay thread, on exit (also after a failure, so the next state poll starts a fresh one).</summary>
    internal void Detach()
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_thread, Thread.CurrentThread)) return;
            _thread = null;
            _hwnd = IntPtr.Zero;
        }
    }
}

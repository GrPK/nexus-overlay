using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nexus.Overlay.Win32;

namespace Nexus.Overlay.PerfOverlay;

/// <summary>
/// The performance overlay: a layered, click-through, non-activating topmost
/// window owned by its own below-normal, EcoQoS thread. It wakes only on its
/// update timer, the show/hide shortcut, a foreground change or a config
/// message; each wake is one small feed request and, only when pixels
/// changed, a CPU redraw of the changed rows and one UpdateLayeredWindow.
/// Nothing is injected into or hooked inside any other process.
/// </summary>
internal sealed unsafe class PerfOverlayWindow : IWin32WindowOwner
{
    public const uint WmApplyConfig = 0x8000 + 0x51; // WM_APP range
    private const string ClassName = "Nexus.Overlay.Performance";
    private const uint WmHotkey = 0x0312;
    private const uint WmDpiChanged = 0x02E0;
    private const int HotkeyId = 0x5046;
    private const uint MaMoNoActivate = 3;
    private const int WsExLayered = 0x00080000;
    private const int WsExTransparent = 0x00000020;
    private const uint WdaNone = 0;
    private const uint WdaExcludeFromCapture = 0x11;
    private const uint SwpNoOwnerZOrder = 0x0200;
    private const uint UlwAlpha = 2;
    private const uint ForegroundSettleMs = 60;
    private const uint IdleCadenceMs = 1000;
    private const int MaxFeedMisses = 10;
    private const long HotkeyRetryMs = 30_000;
    private const int ScreenMarginPx = 10;
    private static readonly UIntPtr TickTimer = new(1);

    [ThreadStatic] private static PerfOverlayWindow? _current;

    private readonly PerfOverlayController _controller;
    private readonly PerfFeedSource _source;
    private readonly PerfHiddenLatch _latch = new();
    private IntPtr _hwnd;
    private IntPtr _hook;
    private PerfOverlayConfig _config = new();
    private bool _configApplied;
    private string _hotkeyStatus = "";
    private bool _hotkeyRegistered;
    private long _hotkeyAttemptMs = long.MinValue;
    private uint _cadenceMs;

    private PerfGlyphAtlas? _atlas;
    private PerfOverlayLayout? _layout;
    private string[] _rowSignatures = Array.Empty<string>();
    private float[] _graphTimes = Array.Empty<float>();
    private IntPtr _memDc;
    private IntPtr _surface;
    private IntPtr _oldSurface;
    private uint* _pixels;
    private uint[] _background = Array.Empty<uint>();
    private bool _shown;
    private int _feedMisses;
    private IntPtr _gameMonitor;
    private int _x = int.MinValue;
    private int _y = int.MinValue;
    private List<(string Id, Native.RECT Bounds)>? _displays;

    private PerfOverlayWindow(PerfOverlayController controller, PerfFeedSource source)
    {
        _controller = controller;
        _source = source;
    }

    /// <summary>Thread body: create the window, pump its messages until WM_QUIT, tear down.</summary>
    public static void Run(PerfOverlayController controller, PerfFeedSource source)
    {
        PerfThreadQos.Apply();
        var window = new PerfOverlayWindow(controller, source);
        try
        {
            if (window.Create())
            {
                while (Native.GetMessageW(out var msg, IntPtr.Zero, 0, 0))
                {
                    Native.TranslateMessage(ref msg);
                    Native.DispatchMessageW(ref msg);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error($"perf-overlay: thread failed: {ex.Message}");
        }
        finally
        {
            window.Teardown();
            controller.Detach();
        }
    }

    private bool Create()
    {
        var ex = (uint)(Native.WS_EX_TOPMOST | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW | WsExLayered | WsExTransparent);
        _hwnd = Win32Window.Create(ClassName, "Nexus Performance Overlay", Native.WS_POPUP, ex, 0, 0, 1, 1, this);
        _current = this;
        var config = _controller.Attach(_hwnd);
        if (config is null) return false;
        // Out of context: callbacks arrive on this thread's queue; nothing loads into other processes.
        _hook = Native.SetWinEventHook(Native.EVENT_SYSTEM_FOREGROUND, Native.EVENT_SYSTEM_FOREGROUND, IntPtr.Zero,
            &OnWinEvent, 0, 0, Native.WINEVENT_OUTOFCONTEXT | Native.WINEVENT_SKIPOWNPROCESS);
        ApplyConfig(config);
        Log.Info($"perf-overlay: window 0x{_hwnd:X} hook=0x{_hook:X}");
        return true;
    }

    private void Teardown()
    {
        _current = null;
        if (_hook != IntPtr.Zero) Native.UnhookWinEvent(_hook);
        _hook = IntPtr.Zero;
        UnregisterShortcut();
        if (_hwnd != IntPtr.Zero)
        {
            Native.KillTimer(_hwnd, TickTimer);
            if (Native.IsWindow(_hwnd)) Native.DestroyWindow(_hwnd);
            Win32Window.Unregister(_hwnd);
            _hwnd = IntPtr.Zero;
        }
        FreeSurface();
        _atlas?.Dispose();
        _atlas = null;
    }

    public IntPtr? HandleMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case Native.WM_TIMER when wParam == (IntPtr)(long)TickTimer.ToUInt64():
                Guard(Tick);
                return IntPtr.Zero;
            case WmApplyConfig:
                if (_controller.Current() is { } config) Guard(() => ApplyConfig(config));
                return IntPtr.Zero;
            case WmHotkey when (int)wParam == HotkeyId:
                Guard(ToggleHidden);
                return IntPtr.Zero;
            case Native.WM_DISPLAYCHANGE:
                _displays = null;
                _gameMonitor = IntPtr.Zero;
                _x = int.MinValue;
                Schedule(ForegroundSettleMs);
                return IntPtr.Zero;
            case WmDpiChanged:
                return IntPtr.Zero;
            case Native.WM_NCHITTEST:
                return (IntPtr)Native.HTTRANSPARENT;
            case Native.WM_MOUSEACTIVATE:
                return (IntPtr)MaMoNoActivate;
            case Native.WM_CLOSE:
                Native.DestroyWindow(hwnd);
                return IntPtr.Zero;
            case Native.WM_DESTROY:
                Native.PostQuitMessage(0);
                return IntPtr.Zero;
            default:
                return null;
        }
    }

    private static void Guard(Action action)
    {
        try { action(); }
        catch (Exception ex) { Log.Error($"perf-overlay: {ex.Message}"); }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static void OnWinEvent(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        try { _current?.OnForeground(); }
        catch (Exception ex) { Log.Error($"perf-overlay: foreground: {ex.Message}"); }
    }

    // A game that takes the foreground may also have raised itself above us: re-assert, then re-evaluate shortly.
    private void OnForeground()
    {
        if (_shown) Raise();
        if (_cadenceMs != 0 || _config.Preview) Schedule(ForegroundSettleMs);
    }

    private void ApplyConfig(PerfOverlayConfig config)
    {
        var first = !_configApplied;
        var old = _config;
        _config = config;
        _configApplied = true;
        if (first || old.HideFromCapture != config.HideFromCapture)
            SetWindowDisplayAffinity(_hwnd, config.HideFromCapture ? WdaExcludeFromCapture : WdaNone);
        if (config.Enabled && !_hotkeyRegistered) RegisterShortcut();
        else if (!config.Enabled) UnregisterShortcut();
        if (!first && old.DisplayId != config.DisplayId) _displays = null;
        _layout = null;
        Schedule(0);
    }

    private void RegisterShortcut()
    {
        _hotkeyAttemptMs = Environment.TickCount64;
        var ok = RegisterHotKey(_hwnd, HotkeyId, PerfHotkey.Modifiers, PerfHotkey.VirtualKey);
        var status = PerfHotkey.Status(ok, ok ? 0 : Marshal.GetLastWin32Error());
        _hotkeyRegistered = ok;
        if (status != _hotkeyStatus) Log.Info($"perf-overlay: shortcut {status}");
        _hotkeyStatus = status;
    }

    private void UnregisterShortcut()
    {
        if (_hotkeyRegistered && _hwnd != IntPtr.Zero) UnregisterHotKey(_hwnd, HotkeyId);
        _hotkeyRegistered = false;
        _hotkeyStatus = "";
    }

    private void ToggleHidden()
    {
        if (!_config.Enabled) return;
        var hidden = _latch.Toggle(_config.Hidden, Environment.TickCount64);
        _source.PostHidden(hidden);
        Log.Info($"perf-overlay: shortcut -> {(hidden ? "hidden" : "shown")}");
        if (hidden && !_config.Preview) Hide();
        Schedule(0);
    }

    /// <summary>Fires the tick timer after <paramref name="delayMs"/>; the tick re-arms its own cadence.</summary>
    private void Schedule(uint delayMs)
    {
        if (_hwnd == IntPtr.Zero) return;
        Native.SetTimer(_hwnd, TickTimer, Math.Max(10u, delayMs), IntPtr.Zero);
        _cadenceMs = uint.MaxValue;
    }

    private void SetCadence(uint ms)
    {
        if (ms == _cadenceMs) return;
        _cadenceMs = ms;
        if (ms == 0) Native.KillTimer(_hwnd, TickTimer);
        else Native.SetTimer(_hwnd, TickTimer, ms, IntPtr.Zero);
    }

    private void Tick()
    {
        var now = Environment.TickCount64;
        var hidden = _latch.Hidden(_config.Hidden, now);
        if (hidden && !_config.Preview)
        {
            // Nothing to show until the shortcut or Settings changes it: no polling at all.
            Hide();
            SetCadence(0);
            return;
        }
        if (_config.Enabled && !_hotkeyRegistered && now - _hotkeyAttemptMs > HotkeyRetryMs) RegisterShortcut();

        var frames = PerfGraph.FramesFor(_layout?.GraphWidth is > 0 and var g ? g : 200);
        var feed = _source.Fetch(_config.ShowFrametime ? frames : 0, _hotkeyStatus);
        if (feed is null && _shown && ++_feedMisses < MaxFeedMisses)
        {
            // A slow or missed request keeps the last frame on screen; only a service that stays gone hides it.
            SetCadence((uint)_config.IntervalMs);
            return;
        }
        if (feed is not null) _feedMisses = 0;
        var foreground = Native.GetForegroundWindow();
        var fullscreen = IsFullscreen(foreground, out var foregroundMonitor);
        if (feed is null || !PerfVisibility.Visible(_config, hidden, feed, fullscreen))
        {
            Hide();
            SetCadence(_config.Preview ? (uint)_config.IntervalMs : Math.Max(IdleCadenceMs, (uint)_config.IntervalMs));
            return;
        }

        var monitor = PickMonitor(foreground, foregroundMonitor, feed.Fps is not null && (feed.Game || fullscreen));
        var info = new Native.MonitorInfoNative { cbSize = Marshal.SizeOf<Native.MonitorInfoNative>() };
        if (monitor == IntPtr.Zero || !Native.GetMonitorInfoW(monitor, ref info))
        {
            Hide();
            SetCadence((uint)_config.IntervalMs);
            return;
        }
        var dpi = Native.GetDpiForMonitor(monitor, Native.MDT_EFFECTIVE_DPI, out var dpiX, out _) == 0 && dpiX > 0 ? dpiX : 96u;
        var scale = dpi / 96.0 * _config.ScalePercent / 100.0;
        if (_atlas is null || _atlas.Scale != scale)
        {
            _atlas?.Dispose();
            _atlas = new PerfGlyphAtlas(scale);
            _layout = null;
        }

        var frame = PerfOverlayRows.Build(_config, feed);
        var layout = PerfOverlayLayout.Compute(frame, scale, _config.Plate, _atlas.Measure, _atlas.Metrics);
        var dirty = Render(frame, layout, out var full);

        var coversMonitor = fullscreen && foregroundMonitor == monitor;
        var area = coversMonitor ? info.rcMonitor : info.rcWork;
        var margin = (int)Math.Round(ScreenMarginPx * dpi / 96.0);
        var (x, y) = PerfOverlayLayout.Place(_config.Corner, new PerfRect(area.Left, area.Top, area.Right, area.Bottom),
            layout.Width, layout.Height, margin);
        var moved = x != _x || y != _y;
        if (full || dirty.Height > 0 || moved)
        {
            Present(x, y, layout.Width, layout.Height, full || dirty.Height == 0 ? null : dirty);
            _x = x;
            _y = y;
        }
        if (!_shown)
        {
            Native.ShowWindow(_hwnd, Native.SW_SHOWNOACTIVATE);
            _shown = true;
            Raise();
        }
        else if (CoveredByVisibleWindow())
        {
            Raise();
        }
        SetCadence((uint)_config.IntervalMs);
    }

    private void Raise() => Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0,
        Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | SwpNoOwnerZOrder);

    // Anything above a topmost window is another topmost window; the walk is bounded so a deep stack of hidden ones stays cheap.
    private bool CoveredByVisibleWindow()
    {
        var above = Native.GetWindow(_hwnd, Native.GW_HWNDPREV);
        for (var i = 0; above != IntPtr.Zero && i < 64; i++, above = Native.GetWindow(above, Native.GW_HWNDPREV))
            if (Native.IsWindowVisible(above)) return true;
        return false;
    }

    private void Hide()
    {
        if (!_shown) return;
        Native.ShowWindow(_hwnd, Native.SW_HIDE);
        _shown = false;
    }

    private static bool IsFullscreen(IntPtr window, out IntPtr monitor)
    {
        monitor = IntPtr.Zero;
        if (window == IntPtr.Zero || IsShell(window)) return false;
        monitor = Native.MonitorFromWindow(window, Native.MONITOR_DEFAULTTONEAREST);
        var info = new Native.MonitorInfoNative { cbSize = Marshal.SizeOf<Native.MonitorInfoNative>() };
        if (monitor == IntPtr.Zero || !Native.GetMonitorInfoW(monitor, ref info)) return false;
        if (!Native.GetWindowRect(window, out var r)) return false;
        var m = info.rcMonitor;
        return r.Left <= m.Left && r.Top <= m.Top && r.Right >= m.Right && r.Bottom >= m.Bottom;
    }

    private static bool IsShell(IntPtr window)
    {
        var buffer = stackalloc char[32];
        var n = Native.GetClassNameW(window, buffer, 32);
        if (n <= 0) return false;
        var name = new string(buffer, 0, n);
        return name is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";
    }

    // The chosen display, else the display of the last game in front (it stays there when focus moves away), else the primary.
    private IntPtr PickMonitor(IntPtr foreground, IntPtr foregroundMonitor, bool gameInFront)
    {
        if (_config.DisplayId.Length > 0)
        {
            _displays ??= EnumerateDisplays();
            foreach (var (id, bounds) in _displays)
            {
                if (!string.Equals(id, _config.DisplayId, StringComparison.Ordinal)) continue;
                var rect = bounds;
                return Native.MonitorFromRect(ref rect, Native.MONITOR_DEFAULTTONEAREST);
            }
        }
        if (gameInFront && foreground != IntPtr.Zero)
            _gameMonitor = foregroundMonitor != IntPtr.Zero ? foregroundMonitor : Native.MonitorFromWindow(foreground, Native.MONITOR_DEFAULTTONEAREST);
        return _gameMonitor != IntPtr.Zero ? _gameMonitor : Native.MonitorFromPoint(new Native.POINT(), Native.MONITOR_DEFAULTTOPRIMARY);
    }

    private static List<(string, Native.RECT)> EnumerateDisplays()
    {
        var list = new List<(string, Native.RECT)>();
        foreach (var m in Monitors.Enumerate())
        {
            var id = DisplayIdentity.ResolveStableId(m.DeviceName);
            if (!string.IsNullOrEmpty(id)) list.Add((id, m.Bounds));
        }
        return list;
    }

    // ---------------------------------------------------------------- drawing

    /// <summary>Redraws the rows whose content changed; returns their union (empty when nothing changed).</summary>
    private PerfRect Render(PerfOverlayFrame frame, PerfOverlayLayout layout, out bool full)
    {
        full = !PerfOverlayLayout.SameGeometry(_layout, layout) || _pixels == null;
        if (full)
        {
            EnsureSurface(layout.Width, layout.Height);
            _background = new uint[layout.Width * layout.Height];
            if (_config.Plate)
            {
                var radius = (int)Math.Round(6 * _atlas!.Scale);
                PerfRaster.FillRoundRect(_background, layout.Width, new PerfRect(0, 0, layout.Width, layout.Height), radius, PerfRaster.Plate);
            }
            _background.AsSpan().CopyTo(Pixels(layout));
            _rowSignatures = new string[layout.Rows.Length];
            _graphTimes = Array.Empty<float>();
        }
        _layout = layout;

        var pixels = Pixels(layout);
        int dirtyTop = int.MaxValue, dirtyBottom = int.MinValue;
        for (var i = 0; i < frame.Rows.Count; i++)
        {
            var row = frame.Rows[i];
            var place = layout.Rows[i];
            var signature = row.Signature;
            var graphChanged = row.Row == PerfRow.Frametime
                && !frame.FrameTimesMs.AsSpan().SequenceEqual(_graphTimes);
            if (!full && signature == _rowSignatures[i] && !graphChanged) continue;
            _rowSignatures[i] = signature;
            if (row.Row == PerfRow.Frametime) _graphTimes = (float[])frame.FrameTimesMs.Clone();

            var band = new PerfRect(0, place.Top, layout.Width, Math.Min(layout.Height, place.Bottom));
            for (var y = band.Top; y < band.Bottom; y++)
                _background.AsSpan(y * layout.Width, layout.Width).CopyTo(pixels.Slice(y * layout.Width, layout.Width));
            DrawRow(pixels, layout, row, place, band, frame, outline: true);
            DrawRow(pixels, layout, row, place, band, frame, outline: false);
            dirtyTop = Math.Min(dirtyTop, band.Top);
            dirtyBottom = Math.Max(dirtyBottom, band.Bottom);
        }
        return dirtyTop > dirtyBottom ? default : new PerfRect(0, dirtyTop, layout.Width, dirtyBottom);
    }

    private Span<uint> Pixels(PerfOverlayLayout layout) => new(_pixels, layout.Width * layout.Height);

    // Two passes per row: every outline first, then every fill, so one glyph's outline never covers its neighbor.
    private void DrawRow(Span<uint> px, PerfOverlayLayout layout, PerfRowView row, PerfRowPlace place, PerfRect clip,
        PerfOverlayFrame frame, bool outline)
    {
        var w = layout.Width;
        if (row.Label.Length > 0)
            DrawText(px, w, clip, PerfFont.Label, row.Label, place.LabelLeft, place.LabelTop, PerfRaster.Label, outline);
        for (var k = 0; k < row.Cells.Length && k < place.Cells.Length; k++)
        {
            var cell = row.Cells[k];
            if (cell.Text.Length == 0) continue;
            var at = place.Cells[k];
            var color = PerfRaster.LevelColor(cell.Level);
            DrawText(px, w, clip, PerfFont.Value, cell.Text, at.ValueRight - _atlas!.Measure(PerfFont.Value, cell.Text), at.ValueTop, color, outline);
            if (cell.Unit.Length > 0)
                DrawText(px, w, clip, PerfFont.Unit, cell.Unit, at.UnitLeft, at.UnitTop, color, outline);
        }
        if (place.Graph.Width > 0) DrawGraph(px, w, clip, place.Graph, frame, layout, outline);
    }

    private void DrawText(Span<uint> px, int stride, PerfRect clip, PerfFont font, string text, int x, int top, uint color, bool outline)
    {
        foreach (var c in text)
        {
            var g = _atlas!.Glyph(font, c);
            if (g.FillW > 0)
            {
                if (outline) PerfRaster.BlendMask(px, stride, clip, x + g.LineX, top + g.LineY, g.Outline, g.LineW, g.LineH, PerfRaster.Outline);
                else PerfRaster.BlendMask(px, stride, clip, x + g.FillX, top + g.FillY, g.Fill, g.FillW, g.FillH, color);
            }
            x += g.Advance;
        }
    }

    private static void DrawGraph(Span<uint> px, int stride, PerfRect clip, PerfRect graph, PerfOverlayFrame frame,
        PerfOverlayLayout layout, bool outline)
    {
        var r = layout.OutlineRadius;
        var t = layout.LineThickness;
        var baseY = graph.Bottom - 1;
        var times = frame.FrameTimesMs;
        var capacity = PerfGraph.FramesFor(graph.Width);
        var start = Math.Max(0, times.Length - capacity);
        var count = times.Length - start;
        var median = frame.MedianMs > 0 ? frame.MedianMs : PerfGraph.Median(times);
        var top = PerfGraph.TopMs(median);
        if (outline)
        {
            PerfRaster.FillRect(px, stride, clip, new PerfRect(graph.Left - r, baseY - r, graph.Right + r, baseY + 1 + r), PerfRaster.Outline);
            for (var i = 1; i < count; i++)
                Segment(px, stride, clip, graph, times, start, i, count, capacity, top, t + 2 * r, PerfRaster.Outline);
            return;
        }
        PerfRaster.FillRect(px, stride, clip, new PerfRect(graph.Left, baseY, graph.Right, baseY + 1), PerfRaster.Baseline);
        for (var i = 1; i < count; i++)
            if (!PerfGraph.IsSpike(times[start + i], median))
                Segment(px, stride, clip, graph, times, start, i, count, capacity, top, t, PerfRaster.GraphLine);
        for (var i = 1; i < count; i++)
            if (PerfGraph.IsSpike(times[start + i], median))
                Segment(px, stride, clip, graph, times, start, i, count, capacity, top, t, PerfRaster.Spike);
    }

    private static void Segment(Span<uint> px, int stride, PerfRect clip, PerfRect graph, float[] times, int start, int i,
        int count, int capacity, float top, int thickness, uint color)
    {
        var x0 = PerfGraph.X(i - 1, count, capacity, graph);
        var x1 = PerfGraph.X(i, count, capacity, graph);
        var y0 = PerfGraph.Y(times[start + i - 1], top, graph);
        var y1 = PerfGraph.Y(times[start + i], top, graph);
        PerfRaster.Line(px, stride, clip, x0, y0, x1, y1, thickness, color);
    }

    private void EnsureSurface(int width, int height)
    {
        FreeSurface();
        _memDc = PerfGlyphAtlas.CreateCompatibleDC(IntPtr.Zero);
        var header = new PerfGlyphAtlas.BITMAPINFOHEADER
        {
            biSize = (uint)sizeof(PerfGlyphAtlas.BITMAPINFOHEADER),
            biWidth = width,
            biHeight = -height,
            biPlanes = 1,
            biBitCount = 32,
        };
        void* bits;
        _surface = PerfGlyphAtlas.CreateDIBSection(_memDc, &header, 0, &bits, IntPtr.Zero, 0);
        if (_surface == IntPtr.Zero) throw new InvalidOperationException($"CreateDIBSection failed err={Marshal.GetLastWin32Error()}");
        _oldSurface = PerfGlyphAtlas.SelectObject(_memDc, _surface);
        _pixels = (uint*)bits;
    }

    private void FreeSurface()
    {
        if (_memDc == IntPtr.Zero) return;
        PerfGlyphAtlas.SelectObject(_memDc, _oldSurface);
        if (_surface != IntPtr.Zero) PerfGlyphAtlas.DeleteObject(_surface);
        PerfGlyphAtlas.DeleteDC(_memDc);
        _memDc = IntPtr.Zero;
        _surface = IntPtr.Zero;
        _pixels = null;
    }

    private void Present(int x, int y, int width, int height, PerfRect? dirty)
    {
        var dst = new Native.POINT { x = x, y = y };
        var size = new SIZE { cx = width, cy = height };
        var src = new Native.POINT();
        var blend = new BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
        var rect = dirty is { } d ? new Native.RECT { Left = d.Left, Top = d.Top, Right = d.Right, Bottom = d.Bottom } : default;
        var info = new UPDATELAYEREDWINDOWINFO
        {
            cbSize = (uint)sizeof(UPDATELAYEREDWINDOWINFO),
            pptDst = &dst,
            psize = &size,
            hdcSrc = _memDc,
            pptSrc = &src,
            pblend = &blend,
            dwFlags = UlwAlpha,
            prcDirty = dirty is null ? null : &rect,
        };
        if (UpdateLayeredWindowIndirect(_hwnd, &info)) return;
        var err = Marshal.GetLastWin32Error();
        info.prcDirty = null;
        if (!UpdateLayeredWindowIndirect(_hwnd, &info))
            Log.Warn($"perf-overlay: UpdateLayeredWindowIndirect failed err={err}/{Marshal.GetLastWin32Error()}");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE
    {
        public int cx;
        public int cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UPDATELAYEREDWINDOWINFO
    {
        public uint cbSize;
        public IntPtr hdcDst;
        public Native.POINT* pptDst;
        public SIZE* psize;
        public IntPtr hdcSrc;
        public Native.POINT* pptSrc;
        public uint crKey;
        public BLENDFUNCTION* pblend;
        public uint dwFlags;
        public Native.RECT* prcDirty;
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern bool UpdateLayeredWindowIndirect(IntPtr hwnd, UPDATELAYEREDWINDOWINFO* info);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hwnd, int id);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
}

/// <summary>Where the overlay's data comes from: the service feed (graph frames, shortcut status) and where the shortcut's hide state goes.</summary>
internal sealed record PerfFeedSource(Func<int, string, PerfFeed?> Fetch, Action<bool> PostHidden);

/// <summary>Keeps the overlay thread out of a game's way: below-normal priority (set by the controller) plus EcoQoS on Windows 11, which steers it to efficiency cores on hybrid CPUs.</summary>
internal static unsafe class PerfThreadQos
{
    private const int ThreadPowerThrottling = 3;
    private const uint ThrottlingCurrentVersion = 1;
    private const uint ThrottlingExecutionSpeed = 1;

    public static void Apply()
    {
        var state = new THREAD_POWER_THROTTLING_STATE
        {
            Version = ThrottlingCurrentVersion,
            ControlMask = ThrottlingExecutionSpeed,
            StateMask = ThrottlingExecutionSpeed,
        };
        var ok = SetThreadInformation(GetCurrentThread(), ThreadPowerThrottling, &state, (uint)sizeof(THREAD_POWER_THROTTLING_STATE));
        Log.Info($"perf-overlay: thread EcoQoS {(ok ? "on" : $"unavailable err={Marshal.GetLastWin32Error()}")}");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct THREAD_POWER_THROTTLING_STATE
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetThreadInformation(IntPtr thread, int infoClass, void* info, uint size);
}

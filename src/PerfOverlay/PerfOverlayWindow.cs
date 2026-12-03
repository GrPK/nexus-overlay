using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nexus.Overlay.Win32;

namespace Nexus.Overlay.PerfOverlay;

/// <summary>
/// The performance overlay: a layered, click-through, non-activating topmost
/// window owned by its own below-normal, EcoQoS thread. It wakes only on its
/// once-a-second timer, a foreground change or a config message; each wake
/// is one small feed request and, only when pixels
/// changed, a CPU redraw of the changed rows and one UpdateLayeredWindow.
/// Nothing is injected into or hooked inside any other process.
/// </summary>
internal sealed unsafe class PerfOverlayWindow : IWin32WindowOwner
{
    public const uint WmApplyConfig = 0x8000 + 0x51; // WM_APP range
    private const string ClassName = "Nexus.Overlay.Performance";
    private const uint WmDpiChanged = 0x02E0;
    private const uint MaMoNoActivate = 3;
    private const int WsExLayered = 0x00080000;
    private const int WsExTransparent = 0x00000020;
    private const uint WdaNone = 0;
    private const uint WdaExcludeFromCapture = 0x11;
    private const uint SwpNoOwnerZOrder = 0x0200;
    private const uint UlwAlpha = 2;
    private const uint ForegroundSettleMs = 60;
    private const uint CadenceMs = 1000;
    private const int ScreenMarginPx = 10;
    private static readonly UIntPtr TickTimer = new(1);

    [ThreadStatic] private static PerfOverlayWindow? _current;

    private readonly PerfOverlayController _controller;
    private readonly Func<int, PerfFeed?> _fetch;
    private IntPtr _hwnd;
    private IntPtr _hook;
    private PerfOverlayConfig _config = new();
    private bool _configApplied;
    private bool _cadenceArmed;

    private PerfGlyphAtlas? _atlas;
    private PerfCompiledLayout? _layout;
    private PerfLayoutKey _key;
    private PerfItemRuntime[] _items = Array.Empty<PerfItemRuntime>();
    private bool[] _present = Array.Empty<bool>();
    private bool[] _widen = Array.Empty<bool>();
    private bool[] _changed = Array.Empty<bool>();
    private bool[] _dirty = Array.Empty<bool>();
    private bool _wantsFrameGraph;
    private readonly float[] _scratch = new float[PerfGraph.MaxFrames];
    private readonly Action _tickAction;
    private IntPtr _memDc;
    private IntPtr _surface;
    private IntPtr _oldSurface;
    private uint* _pixels;
    private uint[] _base = Array.Empty<uint>();
    private bool _shown;
    private int _feedMisses;
    private IntPtr _gameMonitor;
    private int _x = int.MinValue;
    private int _y = int.MinValue;
    private List<(string Id, Native.RECT Bounds)>? _displays;

    private PerfOverlayWindow(PerfOverlayController controller, Func<int, PerfFeed?> fetch)
    {
        _controller = controller;
        _fetch = fetch;
        _tickAction = Tick;
    }

    /// <summary>Thread body: create the window, pump its messages until WM_QUIT, tear down.</summary>
    public static void Run(PerfOverlayController controller, Func<int, PerfFeed?> fetch)
    {
        var window = new PerfOverlayWindow(controller, fetch);
        try
        {
            PerfThreadQos.Apply();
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
        InstallClockFormat();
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

    // The clock follows the user's short time format without seconds; both halves of the day are probed so the layout can reserve the wider form.
    private static void InstallClockFormat()
    {
        PerfFormat.SystemTime = WriteUserTime;
        Span<char> a = stackalloc char[PerfFormat.MaxChars];
        Span<char> b = stackalloc char[PerfFormat.MaxChars];
        var na = WriteUserTime(new DateTime(2000, 1, 1, 11, 59, 0), a);
        var nb = WriteUserTime(new DateTime(2000, 1, 1, 23, 59, 0), b);
        if (na <= 0 || nb <= 0)
        {
            PerfFormat.SystemTime = null;
            return;
        }
        PerfFormat.ClockSamples = new[] { new string(a[..na]), new string(b[..nb]) };
    }

    private static int WriteUserTime(DateTime local, Span<char> dest)
    {
        const uint TimeNoSeconds = 0x2;
        var t = new SYSTEMTIME { wYear = (ushort)local.Year, wMonth = (ushort)local.Month, wDay = (ushort)local.Day, wHour = (ushort)local.Hour, wMinute = (ushort)local.Minute };
        fixed (char* p = dest)
        {
            var n = GetTimeFormatEx(null, TimeNoSeconds, &t, null, p, dest.Length);
            return n > 0 ? n - 1 : 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEMTIME
    {
        public ushort wYear, wMonth, wDayOfWeek, wDay, wHour, wMinute, wSecond, wMilliseconds;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetTimeFormatEx(string? locale, uint flags, SYSTEMTIME* time, string? format, char* buffer, int length);

    private void Teardown()
    {
        _current = null;
        if (_hook != IntPtr.Zero) Native.UnhookWinEvent(_hook);
        _hook = IntPtr.Zero;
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
                Guard(_tickAction);
                return IntPtr.Zero;
            case WmApplyConfig:
                if (_controller.Current() is { } config) Guard(() => ApplyConfig(config));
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

    // A game that takes the foreground may also have raised itself above us: re-assert, then re-pick the display shortly.
    private void OnForeground()
    {
        if (_shown) Raise();
        Schedule(ForegroundSettleMs);
    }

    private void ApplyConfig(PerfOverlayConfig config)
    {
        var first = !_configApplied;
        var old = _config;
        _config = config;
        _configApplied = true;
        if (first || old.HideFromCapture != config.HideFromCapture)
            SetWindowDisplayAffinity(_hwnd, config.HideFromCapture ? WdaExcludeFromCapture : WdaNone);
        if (!first && old.DisplayId != config.DisplayId) _displays = null;
        if (first || !old.Items.AsSpan().SequenceEqual(config.Items))
        {
            _items = new PerfItemRuntime[config.Items.Length];
            for (var i = 0; i < _items.Length; i++) _items[i] = new PerfItemRuntime();
            _present = new bool[_items.Length];
            _widen = new bool[_items.Length];
            _wantsFrameGraph = false;
            foreach (var item in config.Items) _wantsFrameGraph |= item.Metric is { IsFrametime: true } && item.Show == PerfShow.Graph;
            _layout = null;
        }
        else if (!old.SameLook(config))
        {
            _layout = null;
        }
        Schedule(0);
    }

    /// <summary>Fires the tick timer after <paramref name="delayMs"/>; the tick re-arms the cadence.</summary>
    private void Schedule(uint delayMs)
    {
        if (_hwnd == IntPtr.Zero) return;
        Native.SetTimer(_hwnd, TickTimer, Math.Max(10u, delayMs), IntPtr.Zero);
        _cadenceArmed = false;
    }

    private void ArmCadence()
    {
        if (_cadenceArmed) return;
        _cadenceArmed = true;
        Native.SetTimer(_hwnd, TickTimer, CadenceMs, IntPtr.Zero);
    }

    private void Tick()
    {
        ArmCadence();
        var frames = PerfGraph.FramesFor(_layout?.FrameGraphWidth is > 0 and var g ? g : 200);
        var feed = _fetch(_wantsFrameGraph ? frames : 0);
        _feedMisses = feed is null ? _feedMisses + 1 : 0;
        if (!PerfVisibility.Visible(_config, feed is not null, _shown, _feedMisses))
        {
            Hide();
            return;
        }
        if (feed is null) return;
        var foreground = Native.GetForegroundWindow();
        var fullscreen = IsFullscreen(foreground, out var foregroundMonitor);

        var monitor = PickMonitor(foreground, foregroundMonitor, feed.Presenting && (feed.Game || fullscreen));
        var info = new Native.MonitorInfoNative { cbSize = Marshal.SizeOf<Native.MonitorInfoNative>() };
        if (monitor == IntPtr.Zero || !Native.GetMonitorInfoW(monitor, ref info))
        {
            Hide();
            return;
        }
        var dpi = Native.GetDpiForMonitor(monitor, Native.MDT_EFFECTIVE_DPI, out var dpiX, out _) == 0 && dpiX > 0 ? dpiX : 96u;
        var scale = dpi / 96.0 * _config.ScalePercent / 100.0;
        if (_atlas is null || _atlas.Scale != scale || _atlas.Outlined != _config.Outline)
        {
            _atlas?.Dispose();
            _atlas = new PerfGlyphAtlas(scale, _config.Outline);
            _atlas.Prewarm();
            _layout = null;
        }

        UpdateItems(feed);
        var key = CurrentKey();
        var full = _layout is null || key != _key;
        if (full)
        {
            var compiled = PerfOverlayLayout.Compile(_config, _present, _widen, key.Cores, scale, _atlas.Measure, _atlas.Metrics);
            // A failed surface leaves no layout, so the next tick recompiles instead of drawing into a null buffer.
            _layout = null;
            EnsureSurface(compiled.Width, compiled.Height);
            _layout = compiled;
            _key = key;
            _changed = new bool[_layout.Slots.Length];
            _dirty = new bool[_layout.Slots.Length];
        }
        var layout = _layout!;
        var dirty = Render(layout, full);

        var coversMonitor = fullscreen && foregroundMonitor == monitor;
        var area = coversMonitor ? info.rcMonitor : info.rcWork;
        var marginX = (int)Math.Round((ScreenMarginPx + _config.OffsetX) * dpi / 96.0);
        var marginY = (int)Math.Round((ScreenMarginPx + _config.OffsetY) * dpi / 96.0);
        var (x, y) = PerfOverlayLayout.Place(_config.Corner, new PerfRect(area.Left, area.Top, area.Right, area.Bottom),
            layout.Width, layout.Height, marginX, marginY);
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
    }

    private void UpdateItems(PerfFeed feed)
    {
        var now = DateTime.Now;
        for (var i = 0; i < _items.Length; i++)
        {
            var item = _config.Items[i];
            var rt = _items[i];
            rt.Apply(item, feed.Find(item.Id), feed, now);
            _present[i] = rt.Present;
            if (item.Metric is { } m && !m.IsClock && rt.Text.Length > m.Template.Length + (_widen[i] ? 1 : 0)) _widen[i] = true;
        }
    }

    private PerfLayoutKey CurrentKey()
    {
        ulong present = 0, widen = 0;
        var cores = 0;
        for (var i = 0; i < _items.Length && i < 64; i++)
        {
            if (_present[i]) present |= 1UL << i;
            if (_widen[i]) widen |= 1UL << i;
            if (_config.Items[i].Metric is { IsCores: true }) cores = _items[i].CoreCount;
        }
        return new PerfLayoutKey(present, widen, cores);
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
        var name = new ReadOnlySpan<char>(buffer, n);
        return name.SequenceEqual("Progman") || name.SequenceEqual("WorkerW")
            || name.SequenceEqual("Shell_TrayWnd") || name.SequenceEqual("Shell_SecondaryTrayWnd");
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

    /// <summary>Repaints the items whose content changed (all of them after a compile); returns the union of what was touched, empty when nothing was.</summary>
    private PerfRect Render(PerfCompiledLayout layout, bool full)
    {
        var slots = layout.Slots;
        if (full)
        {
            _base = new uint[layout.Width * layout.Height];
            BuildBase(layout);
            _base.AsSpan().CopyTo(Pixels(layout));
            for (var i = 0; i < slots.Length; i++) _dirty[i] = true;
        }
        else
        {
            for (var i = 0; i < slots.Length; i++)
            {
                _changed[i] = _items[slots[i].ItemIndex].Changed;
                _dirty[i] = false;
            }
            for (var i = 0; i < slots.Length; i++)
            {
                if (!_changed[i]) continue;
                _dirty[i] = true;
                foreach (var n in slots[i].Neighbors) _dirty[n] = true;
            }
        }

        var pixels = Pixels(layout);
        var union = default(PerfRect);
        var any = false;
        for (var i = 0; i < slots.Length; i++)
        {
            if (!_dirty[i]) continue;
            var ink = slots[i].Ink;
            for (var y = ink.Top; y < ink.Bottom; y++)
                _base.AsSpan(y * layout.Width + ink.Left, ink.Width).CopyTo(pixels.Slice(y * layout.Width + ink.Left, ink.Width));
            union = any ? union.Union(ink) : ink;
            any = true;
        }
        if (!any) return default;
        // Two passes: every outline first, then every fill, so one glyph's outline never covers its neighbor.
        if (_config.Outline)
        {
            for (var i = 0; i < slots.Length; i++)
                if (_dirty[i]) DrawSlot(pixels, layout, slots[i], outline: true);
        }
        for (var i = 0; i < slots.Length; i++)
        {
            if (!_dirty[i]) continue;
            DrawSlot(pixels, layout, slots[i], outline: false);
            _items[slots[i].ItemIndex].MarkDrawn();
        }
        return union;
    }

    private Span<uint> Pixels(PerfCompiledLayout layout) =>
        _pixels is null ? throw new InvalidOperationException("no surface") : new(_pixels, layout.Width * layout.Height);

    // Plate, group tags, separators and bar tracks: nothing that changes between ticks.
    private void BuildBase(PerfCompiledLayout layout)
    {
        var w = layout.Width;
        var whole = new PerfRect(0, 0, w, layout.Height);
        if (_config.Plate && _config.PlateOpacity > 0)
        {
            var radius = (int)Math.Round(6 * _atlas!.Scale);
            PerfRaster.FillRoundRect(_base, w, whole, radius, PerfRaster.WithOpacity(_config.PlateColor, _config.PlateOpacity));
        }
        var r = layout.OutlineRadius;
        var trackColor = PerfRaster.WithOpacity(_config.LabelColor, 30);
        var separatorColor = PerfRaster.WithOpacity(_config.LabelColor, 45);
        if (_config.Outline)
        {
            foreach (var s in layout.Statics)
            {
                if (s.Kind == PerfStaticKind.Text) DrawText(_base, w, whole, s.Font, s.Text, s.X, s.Y, 0, outline: true);
                else if (s.Kind == PerfStaticKind.Track) PerfRaster.FillRect(_base, w, whole, new PerfRect(s.Rect.Left - r, s.Rect.Top - r, s.Rect.Right + r, s.Rect.Bottom + r), PerfRaster.Outline);
            }
        }
        foreach (var s in layout.Statics)
        {
            switch (s.Kind)
            {
                case PerfStaticKind.Text: DrawText(_base, w, whole, s.Font, s.Text, s.X, s.Y, _config.LabelColor, outline: false); break;
                case PerfStaticKind.Track: PerfRaster.FillRect(_base, w, whole, s.Rect, trackColor); break;
                case PerfStaticKind.Separator: PerfRaster.FillRect(_base, w, whole, s.Rect, separatorColor); break;
            }
        }
    }

    private void DrawSlot(Span<uint> px, PerfCompiledLayout layout, PerfSlot slot, bool outline)
    {
        var rt = _items[slot.ItemIndex];
        var w = layout.Width;
        var clip = slot.Ink;
        var baseColor = slot.Item.Color ?? _config.ValueColor;
        var color = PerfRaster.LevelColor(rt.Level, baseColor, _config.ThresholdColors);
        if (slot.HasText && rt.Text.Length > 0)
        {
            var text = rt.Text;
            DrawText(px, w, clip, PerfFont.Value, text, slot.ValueRight - _atlas!.Measure(PerfFont.Value, text), slot.ValueTop, color, outline);
            if (slot.Unit.Length > 0) DrawText(px, w, clip, PerfFont.Unit, slot.Unit, slot.UnitLeft, slot.UnitTop, color, outline);
        }
        switch (slot.Shape)
        {
            case PerfShape.Bar when !outline:
                var fill = (int)Math.Round(rt.Fill * slot.ShapeRect.Width);
                PerfRaster.FillRect(px, w, clip, new PerfRect(slot.ShapeRect.Left, slot.ShapeRect.Top, slot.ShapeRect.Left + fill, slot.ShapeRect.Bottom), color);
                break;
            case PerfShape.Cores when !outline:
                DrawCores(px, w, clip, slot, rt, baseColor);
                break;
            case PerfShape.FrameGraph:
                var median = rt.FrameMedian > 0 ? rt.FrameMedian : PerfGraph.Median(rt.Frames, _scratch);
                DrawLineGraph(px, w, clip, slot.ShapeRect, layout, rt.Frames, PerfGraph.TopMs(median),
                    PerfGraph.FramesFor(slot.ShapeRect.Width), median, baseColor, outline);
                break;
            case PerfShape.Sparkline:
                DrawHistory(px, w, clip, slot, rt, layout, baseColor, outline);
                break;
        }
    }

    private void DrawCores(Span<uint> px, int stride, PerfRect clip, PerfSlot slot, PerfItemRuntime rt, uint color)
    {
        var rect = slot.ShapeRect;
        var cw = Math.Max(2, (int)Math.Round(3 * _atlas!.Scale));
        var gap = Math.Max(1, (int)Math.Round(_atlas.Scale));
        var cores = rt.Cores;
        var x = rect.Left;
        for (var i = 0; i < cores.Length; i++)
        {
            var h = (int)Math.Round(cores[i] / 100f * rect.Height);
            if (h > 0) PerfRaster.FillRect(px, stride, clip, new PerfRect(x, rect.Bottom - h, x + cw, rect.Bottom), color);
            x += cw + gap;
        }
    }

    private void DrawHistory(Span<uint> px, int stride, PerfRect clip, PerfSlot slot, PerfItemRuntime rt, PerfCompiledLayout layout, uint color, bool outline)
    {
        var count = rt.HistoryCount;
        float peak = 0;
        for (var i = 0; i < count; i++) peak = Math.Max(peak, rt.History(i));
        var percent = slot.Item.Metric!.Unit == "%";
        var top = PerfGraph.HistoryTop(percent, peak);
        var graph = slot.ShapeRect;
        var r = layout.OutlineRadius;
        var t = layout.LineThickness;
        var baseY = graph.Bottom - 1;
        if (outline)
        {
            PerfRaster.FillRect(px, stride, clip, new PerfRect(graph.Left - r, baseY - r, graph.Right + r, baseY + 1 + r), PerfRaster.Outline);
            for (var i = 1; i < count; i++) HistorySegment(px, stride, clip, graph, rt, i, count, top, t + 2 * r, PerfRaster.Outline);
            return;
        }
        PerfRaster.FillRect(px, stride, clip, new PerfRect(graph.Left, baseY, graph.Right, baseY + 1), PerfRaster.Baseline);
        for (var i = 1; i < count; i++) HistorySegment(px, stride, clip, graph, rt, i, count, top, t, color);
    }

    private static void HistorySegment(Span<uint> px, int stride, PerfRect clip, PerfRect graph, PerfItemRuntime rt, int i, int count, float top, int thickness, uint color)
    {
        const int capacity = PerfItemRuntime.HistorySize;
        PerfRaster.Line(px, stride, clip, PerfGraph.X(i - 1, count, capacity, graph), PerfGraph.Y(rt.History(i - 1), top, graph),
            PerfGraph.X(i, count, capacity, graph), PerfGraph.Y(rt.History(i), top, graph), thickness, color);
    }

    private void DrawText(Span<uint> px, int stride, PerfRect clip, PerfFont font, ReadOnlySpan<char> text, int x, int top, uint color, bool outline)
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

    private void DrawLineGraph(Span<uint> px, int stride, PerfRect clip, PerfRect graph, PerfCompiledLayout layout, ReadOnlySpan<float> times,
        float top, int capacity, double median, uint color, bool outline)
    {
        var r = layout.OutlineRadius;
        var t = layout.LineThickness;
        var baseY = graph.Bottom - 1;
        var start = Math.Max(0, times.Length - capacity);
        var count = times.Length - start;
        if (outline)
        {
            PerfRaster.FillRect(px, stride, clip, new PerfRect(graph.Left - r, baseY - r, graph.Right + r, baseY + 1 + r), PerfRaster.Outline);
            for (var i = 1; i < count; i++) FrameSegment(px, stride, clip, graph, times, start, i, count, capacity, top, t + 2 * r, PerfRaster.Outline);
            return;
        }
        PerfRaster.FillRect(px, stride, clip, new PerfRect(graph.Left, baseY, graph.Right, baseY + 1), PerfRaster.Baseline);
        var spikes = _config.ThresholdColors;
        for (var i = 1; i < count; i++)
            if (!spikes || !PerfGraph.IsSpike(times[start + i], median)) FrameSegment(px, stride, clip, graph, times, start, i, count, capacity, top, t, color);
        if (!spikes) return;
        for (var i = 1; i < count; i++)
            if (PerfGraph.IsSpike(times[start + i], median)) FrameSegment(px, stride, clip, graph, times, start, i, count, capacity, top, t, PerfRaster.Spike);
    }

    private static void FrameSegment(Span<uint> px, int stride, PerfRect clip, PerfRect graph, ReadOnlySpan<float> times, int start, int i,
        int count, int capacity, float top, int thickness, uint color)
    {
        PerfRaster.Line(px, stride, clip, PerfGraph.X(i - 1, count, capacity, graph), PerfGraph.Y(times[start + i - 1], top, graph),
            PerfGraph.X(i, count, capacity, graph), PerfGraph.Y(times[start + i], top, graph), thickness, color);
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
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
}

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

using System;
using System.Collections.Generic;
using System.Globalization;

namespace Nexus.Overlay.PerfOverlay;

internal enum PerfCorner { TopLeft, TopRight, BottomLeft, BottomRight }

internal enum PerfRow { Gpu, Cpu, Ram, Fps, Frametime }

/// <summary>A cell that only shows while its detail setting is on.</summary>
internal enum PerfDetail { None, Clock, Power }

internal enum PerfLevel { Ok, Warn, Critical }

/// <summary>The perfOverlay block of /overlay/state, normalized.</summary>
internal sealed record PerfOverlayConfig
{
    public const int MinScalePercent = 50;
    public const int MaxScalePercent = 200;
    public const int DefaultIntervalMs = 500;

    public bool Enabled { get; init; }
    public bool Preview { get; init; }
    public bool Hidden { get; init; }
    public bool ShowAlways { get; init; }
    public PerfCorner Corner { get; init; }
    public string DisplayId { get; init; } = "";
    public int ScalePercent { get; init; } = 100;
    public bool ShowGpu { get; init; } = true;
    public bool ShowCpu { get; init; } = true;
    public bool ShowRam { get; init; } = true;
    public bool ShowFps { get; init; } = true;
    public bool ShowFrametime { get; init; } = true;
    public bool ShowClock { get; init; } = true;
    public bool ShowPower { get; init; } = true;
    public bool Plate { get; init; }
    public bool HideFromCapture { get; init; }
    public int IntervalMs { get; init; } = DefaultIntervalMs;

    /// <summary>The overlay thread runs: the feature is on, or Settings is previewing it.</summary>
    public bool Active => Enabled || Preview;

    public static PerfOverlayConfig From(PerfOverlayState? s)
    {
        if (s is null) return new PerfOverlayConfig();
        return new PerfOverlayConfig
        {
            Enabled = s.Enabled,
            Preview = s.Preview,
            Hidden = s.Hidden,
            ShowAlways = string.Equals(s.Show, "always", StringComparison.Ordinal),
            Corner = s.Corner switch
            {
                "top-right" => PerfCorner.TopRight,
                "bottom-left" => PerfCorner.BottomLeft,
                "bottom-right" => PerfCorner.BottomRight,
                _ => PerfCorner.TopLeft,
            },
            DisplayId = s.DisplayId ?? "",
            ScalePercent = Math.Clamp(s.ScalePercent, MinScalePercent, MaxScalePercent),
            ShowGpu = s.ShowGpu,
            ShowCpu = s.ShowCpu,
            ShowRam = s.ShowRam,
            ShowFps = s.ShowFps,
            ShowFrametime = s.ShowFrametime,
            ShowClock = s.ShowClock,
            ShowPower = s.ShowPower,
            Plate = s.Plate,
            HideFromCapture = s.HideFromCapture,
            IntervalMs = s.IntervalMs is 250 or 500 or 1000 ? s.IntervalMs : DefaultIntervalMs,
        };
    }
}

/// <summary>One value column of a row: its unit and the widest text it reserves room for.</summary>
internal readonly record struct PerfCellSpec(string Unit, string Template, PerfDetail Detail = PerfDetail.None);

internal sealed record PerfRowSpec(PerfRow Row, string Label, PerfCellSpec[] Cells);

/// <summary>A cell as drawn; an empty Text has no reading (or its detail is off) and leaves its column blank.</summary>
internal readonly record struct PerfCell(string Text, string Unit, string Template, PerfLevel Level);

internal sealed record PerfRowView(PerfRow Row, string Label, PerfCell[] Cells)
{
    /// <summary>Changes exactly when the row's pixels do (the graph row adds its frame times separately).</summary>
    public string Signature
    {
        get
        {
            var parts = new string[Cells.Length + 1];
            parts[0] = Label;
            for (var i = 0; i < Cells.Length; i++)
                parts[i + 1] = $"{Cells[i].Text}|{Cells[i].Unit}|{(int)Cells[i].Level}";
            return string.Join('\u001f', parts);
        }
    }
}

/// <summary>Everything one overlay tick draws.</summary>
internal sealed class PerfOverlayFrame
{
    public List<PerfRowView> Rows { get; } = new();
    /// <summary>Newest frame times in ms, oldest first; empty without the graph row.</summary>
    public float[] FrameTimesMs { get; init; } = Array.Empty<float>();
    public double MedianMs { get; init; }
}

/// <summary>
/// The rows and values the overlay can show, as one declarative list; which
/// rows and details are on is data (<see cref="Shows(PerfRow, PerfOverlayConfig)"/>),
/// so a detail-level preset maps onto it in one place.
/// </summary>
internal static class PerfOverlayRows
{
    private static readonly PerfCellSpec[] DeviceCells =
    {
        new("°C", "100"),
        new("%", "100"),
        new("MHz", "9999", PerfDetail.Clock),
        new("W", "99.9", PerfDetail.Power),
    };

    public static readonly PerfRowSpec[] All =
    {
        new(PerfRow.Gpu, "GPU", DeviceCells),
        new(PerfRow.Cpu, "CPU", DeviceCells),
        new(PerfRow.Ram, "RAM", new[] { new PerfCellSpec("MB", "99999") }),
        new(PerfRow.Fps, "FPS", new[] { new PerfCellSpec("", "999"), new PerfCellSpec("1%", "999"), new PerfCellSpec("AVG", "999") }),
        new(PerfRow.Frametime, "", new[] { new PerfCellSpec("ms", "99.9") }),
    };

    public static bool Shows(PerfRow row, PerfOverlayConfig c) => row switch
    {
        PerfRow.Gpu => c.ShowGpu,
        PerfRow.Cpu => c.ShowCpu,
        PerfRow.Ram => c.ShowRam,
        PerfRow.Fps => c.ShowFps,
        PerfRow.Frametime => c.ShowFrametime,
        _ => false,
    };

    public static bool Shows(PerfDetail detail, PerfOverlayConfig c) => detail switch
    {
        PerfDetail.Clock => c.ShowClock,
        PerfDetail.Power => c.ShowPower,
        _ => true,
    };

    /// <summary>The rows to draw for one feed; a row whose source has no data is left out.</summary>
    public static PerfOverlayFrame Build(PerfOverlayConfig c, PerfFeed? feed)
    {
        var fps = feed?.Fps;
        var frame = new PerfOverlayFrame
        {
            FrameTimesMs = c.ShowFrametime && fps is not null ? fps.FrameTimesMs ?? Array.Empty<float>() : Array.Empty<float>(),
            MedianMs = fps?.MedianMs ?? 0,
        };
        if (feed is null) return frame;
        foreach (var spec in All)
        {
            if (!Shows(spec.Row, c)) continue;
            (string Text, PerfLevel Level)[]? values = spec.Row switch
            {
                PerfRow.Gpu => Device(feed.Gpu),
                PerfRow.Cpu => Device(feed.Cpu),
                PerfRow.Ram => feed.Ram is { } ram ? new[] { (PerfFormat.Whole(ram.UsedMb), PerfFormat.Level(ram.Level)) } : null,
                PerfRow.Fps => fps is null ? null : new[]
                {
                    (PerfFormat.Whole(fps.Fps), PerfLevel.Ok),
                    (PerfFormat.Whole(fps.Low1Fps), PerfLevel.Ok),
                    (PerfFormat.Whole(fps.AvgFps), PerfLevel.Ok),
                },
                PerfRow.Frametime => fps is null ? null : new[] { (PerfFormat.Tenths(fps.FrameMs), PerfLevel.Ok) },
                _ => null,
            };
            if (values is null) continue;
            var cells = new PerfCell[spec.Cells.Length];
            for (var i = 0; i < cells.Length; i++)
            {
                var cell = spec.Cells[i];
                var (text, level) = i < values.Length && Shows(cell.Detail, c) ? values[i] : ("", PerfLevel.Ok);
                cells[i] = new PerfCell(text, cell.Unit, cell.Template, level);
            }
            frame.Rows.Add(new PerfRowView(spec.Row, spec.Label, cells));
        }
        return frame;
    }

    private static (string, PerfLevel)[]? Device(PerfDevice? d) => d is null ? null : new[]
    {
        (PerfFormat.Whole(d.TempC), PerfFormat.Level(d.TempLevel)),
        (PerfFormat.Percent(d.LoadPct), PerfLevel.Ok),
        (PerfFormat.Whole(d.ClockMhz), PerfLevel.Ok),
        (PerfFormat.Tenths(d.PowerW), PerfLevel.Ok),
    };
}

internal static class PerfFormat
{
    public static string Whole(double? v) =>
        v is { } x && double.IsFinite(x) ? Math.Round(Math.Max(0, x), MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture) : "";

    public static string Percent(double? v) => v is { } x && double.IsFinite(x) ? Whole(Math.Clamp(x, 0, 100)) : "";

    /// <summary>One decimal below 100, whole numbers above, so the text stays within four glyphs.</summary>
    public static string Tenths(double? v)
    {
        if (v is not { } x || !double.IsFinite(x)) return "";
        x = Math.Max(0, x);
        return Math.Round(x, 1, MidpointRounding.AwayFromZero) < 100
            ? x.ToString("0.0", CultureInfo.InvariantCulture)
            : Whole(x);
    }

    public static PerfLevel Level(string? level) => level switch
    {
        "warn" => PerfLevel.Warn,
        "critical" => PerfLevel.Critical,
        _ => PerfLevel.Ok,
    };
}

internal static class PerfVisibility
{
    /// <summary>On screen now. The shortcut's hide beats the Settings preview. "In games" needs a presenting focused app that is a known game or fills its display.</summary>
    public static bool Visible(PerfOverlayConfig c, bool hidden, PerfFeed? feed, bool foregroundFullscreen)
    {
        if (c.Enabled && hidden) return false;
        if (feed?.Preview ?? c.Preview) return true;
        if (!c.Enabled) return false;
        if (c.ShowAlways) return true;
        return feed?.Fps is not null && (feed.Game || foregroundFullscreen);
    }
}

/// <summary>
/// The shortcut's hide state: the host flips it at once and posts it; until
/// the service's copy agrees (or a short grace passes) the local value wins,
/// so a state poll in flight cannot flash the old value back.
/// </summary>
internal sealed class PerfHiddenLatch
{
    public const long GraceMs = 10_000;
    private bool? _local;
    private long _setAtMs;

    public bool Hidden(bool serviceHidden, long nowMs)
    {
        if (_local is { } local)
        {
            if (local != serviceHidden && nowMs - _setAtMs < GraceMs) return local;
            _local = null;
        }
        return serviceHidden;
    }

    public bool Toggle(bool serviceHidden, long nowMs)
    {
        var next = !Hidden(serviceHidden, nowMs);
        _local = next;
        _setAtMs = nowMs;
        return next;
    }
}

internal static class PerfHotkey
{
    /// <summary>Ctrl+Alt+F10: Ctrl+Alt+letter is AltGr on many layouts, and graphics drivers claim Ctrl+Alt+F11/F12 and the arrows.</summary>
    public const uint Modifiers = ModControl | ModAlt | ModNoRepeat;
    public const uint VirtualKey = 0x79; // VK_F10
    public const string StatusOk = "ok";
    public const string StatusInUse = "in-use";
    public const string StatusFailed = "failed";

    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModNoRepeat = 0x4000;
    private const int ErrorHotkeyAlreadyRegistered = 1409;

    public static string Status(bool registered, int lastError) =>
        registered ? StatusOk : lastError == ErrorHotkeyAlreadyRegistered ? StatusInUse : StatusFailed;
}

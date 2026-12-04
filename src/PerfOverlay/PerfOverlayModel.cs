using System;
using System.Collections.Generic;

namespace Nexus.Overlay.PerfOverlay;

internal enum PerfCorner { TopLeft, TopCenter, TopRight, BottomLeft, BottomCenter, BottomRight }

internal enum PerfLayoutKind { Stacked, Strip }

internal enum PerfShow { Number, Bar, Graph }

internal enum PerfGraphSize { Small, Medium, Large }

internal enum PerfGroup { Fps, Gpu, Cpu, Memory, System }

internal enum PerfLevel { Ok, Warn, Critical }

/// <summary>How a metric's reading becomes text; every format writes at most <see cref="PerfFormat.MaxChars"/> characters.</summary>
internal enum PerfValueFormat { Whole, Percent, Tenths, Time }

/// <summary>What the overlay knows about one catalog metric: where it groups, its unit, and the widest text its column reserves.</summary>
internal sealed record PerfMetricInfo(string Id, PerfGroup Group, string ColumnKey, string Unit, string Template, PerfValueFormat Format, string SubLabel = "", string Prefix = "")
{
    public bool IsFrametime => Id == PerfMetrics.FrametimeId;
    public bool IsCores => Id == PerfMetrics.CoresId;
    public bool IsClock => Id == PerfMetrics.TimeId;
}

/// <summary>The metrics the overlay can draw, keyed by the service's catalog ids. An id it does not know (a newer service) is skipped.</summary>
internal static class PerfMetrics
{
    public const string FrametimeId = "frametime";
    public const string CoresId = "cpu.cores";
    public const string TimeId = "system.time";

    private static readonly PerfMetricInfo[] All =
    {
        new("fps", PerfGroup.Fps, "fps", "", "999", PerfValueFormat.Whole),
        new("fps.low1", PerfGroup.Fps, "low1", "1%", "999", PerfValueFormat.Whole),
        new("fps.avg", PerfGroup.Fps, "avg", "AVG", "999", PerfValueFormat.Whole),
        new(FrametimeId, PerfGroup.Fps, "frametime", "ms", "99.9", PerfValueFormat.Tenths, "FRAME"),
        new("gpu.load", PerfGroup.Gpu, "load", "%", "100", PerfValueFormat.Percent, "LOAD"),
        new("gpu.temp", PerfGroup.Gpu, "temp", "°C", "100", PerfValueFormat.Whole, "TEMP"),
        new("gpu.hotspot", PerfGroup.Gpu, "hotspot", "°C", "100", PerfValueFormat.Whole, "", "HOT"),
        new("gpu.memtemp", PerfGroup.Gpu, "memtemp", "°C", "100", PerfValueFormat.Whole, "", "MEM"),
        new("gpu.clock", PerfGroup.Gpu, "clock", "MHz", "9999", PerfValueFormat.Whole),
        new("gpu.power", PerfGroup.Gpu, "power", "W", "99.9", PerfValueFormat.Tenths, "PWR"),
        new("gpu.vram", PerfGroup.Gpu, "vram", "MB", "99999", PerfValueFormat.Whole, "VRAM"),
        new("gpu.fan", PerfGroup.Gpu, "fan", "RPM", "9999", PerfValueFormat.Whole),
        new("cpu.load", PerfGroup.Cpu, "load", "%", "100", PerfValueFormat.Percent, "LOAD"),
        new("cpu.temp", PerfGroup.Cpu, "temp", "°C", "100", PerfValueFormat.Whole, "TEMP"),
        new("cpu.clock", PerfGroup.Cpu, "clock", "MHz", "9999", PerfValueFormat.Whole),
        new("cpu.power", PerfGroup.Cpu, "power", "W", "99.9", PerfValueFormat.Tenths, "PWR"),
        new(CoresId, PerfGroup.Cpu, "cores", "", "", PerfValueFormat.Percent, "CORES"),
        new("ram.used", PerfGroup.Memory, "used", "MB", "99999", PerfValueFormat.Whole, "USED"),
        new(TimeId, PerfGroup.System, "time", "", "00:00", PerfValueFormat.Time),
    };

    private static readonly Dictionary<string, PerfMetricInfo> ById = Index();

    private static Dictionary<string, PerfMetricInfo> Index()
    {
        var map = new Dictionary<string, PerfMetricInfo>(StringComparer.Ordinal);
        foreach (var m in All) map[m.Id] = m;
        return map;
    }

    public static PerfMetricInfo? Find(string? id) => id is not null && ById.TryGetValue(id, out var m) ? m : null;

    /// <summary>The label a group's first line carries.</summary>
    public static string GroupLabel(PerfGroup group) => group switch
    {
        PerfGroup.Fps => "FPS",
        PerfGroup.Gpu => "GPU",
        PerfGroup.Cpu => "CPU",
        PerfGroup.Memory => "RAM",
        _ => "",
    };
}

/// <summary>One configured item: its metric (null when the id is unknown), how it is drawn, and its own color if it has one.</summary>
internal sealed record PerfItemConfig(string Id, PerfMetricInfo? Metric, PerfShow Show, uint? Color);

/// <summary>The perfOverlay block of /overlay/state, normalized. Compared by value so an unchanged poll never recompiles the layout.</summary>
internal sealed record PerfOverlayConfig
{
    public const int MinScalePercent = 50;
    public const int MaxScalePercent = 200;
    public const int MaxOffsetPx = 400;
    public const uint DefaultValueColor = 0xFFFF8A1F;
    public const uint DefaultLabelColor = 0xFFC9CED8;

    public bool Enabled { get; init; }
    public string DisplayId { get; init; } = "";
    public bool HideFromCapture { get; init; }
    public PerfCorner Corner { get; init; }
    public int OffsetX { get; init; }
    public int OffsetY { get; init; }
    public int ScalePercent { get; init; } = 100;
    public PerfLayoutKind Layout { get; init; }
    public uint ValueColor { get; init; } = DefaultValueColor;
    public uint LabelColor { get; init; } = DefaultLabelColor;
    public bool Outline { get; init; } = true;
    public bool Plate { get; init; }
    public int PlateOpacity { get; init; } = 60;
    public uint PlateColor { get; init; } = 0xFF000000;
    public bool ThresholdColors { get; init; } = true;
    public PerfGraphSize GraphSize { get; init; } = PerfGraphSize.Medium;
    public PerfItemConfig[] Items { get; init; } = Array.Empty<PerfItemConfig>();
    /// <summary>Draws placeholders for items without a reading; never part of the compiled look.</summary>
    public bool Editing { get; init; }

    public bool Equals(PerfOverlayConfig? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        return Enabled == other.Enabled && DisplayId == other.DisplayId && HideFromCapture == other.HideFromCapture
            && Corner == other.Corner && OffsetX == other.OffsetX && OffsetY == other.OffsetY && ScalePercent == other.ScalePercent
            && Layout == other.Layout && ValueColor == other.ValueColor && LabelColor == other.LabelColor
            && Outline == other.Outline && Plate == other.Plate && PlateOpacity == other.PlateOpacity
            && PlateColor == other.PlateColor && ThresholdColors == other.ThresholdColors && GraphSize == other.GraphSize
            && Editing == other.Editing && Items.AsSpan().SequenceEqual(other.Items);
    }

    public override int GetHashCode()
    {
        var h = new HashCode();
        h.Add(Enabled);
        h.Add(DisplayId);
        h.Add(Corner);
        h.Add(Layout);
        h.Add(ScalePercent);
        h.Add(Items.Length);
        return h.ToHashCode();
    }

    /// <summary>Whether two configs compile to the same layout and atlas; a move, display change or capture flag does not.</summary>
    public bool SameLook(PerfOverlayConfig other) =>
        Layout == other.Layout && ValueColor == other.ValueColor && LabelColor == other.LabelColor
        && Outline == other.Outline && Plate == other.Plate && PlateOpacity == other.PlateOpacity
        && PlateColor == other.PlateColor && ThresholdColors == other.ThresholdColors && GraphSize == other.GraphSize
        && ScalePercent == other.ScalePercent && Items.AsSpan().SequenceEqual(other.Items);

    public static PerfOverlayConfig From(PerfOverlayState? s)
    {
        if (s is null) return new PerfOverlayConfig();
        var items = new List<PerfItemConfig>(s.Items?.Count ?? 0);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in s.Items ?? new List<PerfItemState>())
        {
            if (item is null || !seen.Add(item.Id ?? "")) continue;
            items.Add(new PerfItemConfig(item.Id ?? "", PerfMetrics.Find(item.Id), ParseShow(item.Show), ParseColor(item.Color)));
        }
        return new PerfOverlayConfig
        {
            Enabled = s.Enabled,
            DisplayId = s.DisplayId ?? "",
            HideFromCapture = s.HideFromCapture,
            Corner = s.Corner switch
            {
                "top-center" => PerfCorner.TopCenter,
                "top-right" => PerfCorner.TopRight,
                "bottom-left" => PerfCorner.BottomLeft,
                "bottom-center" => PerfCorner.BottomCenter,
                "bottom-right" => PerfCorner.BottomRight,
                _ => PerfCorner.TopLeft,
            },
            OffsetX = Math.Clamp(s.OffsetX, 0, MaxOffsetPx),
            OffsetY = Math.Clamp(s.OffsetY, 0, MaxOffsetPx),
            ScalePercent = Math.Clamp(s.ScalePercent, MinScalePercent, MaxScalePercent),
            Layout = s.Layout == "strip" ? PerfLayoutKind.Strip : PerfLayoutKind.Stacked,
            ValueColor = ParseColor(s.ValueColor) ?? DefaultValueColor,
            LabelColor = ParseColor(s.LabelColor) ?? DefaultLabelColor,
            Outline = s.Outline,
            Plate = s.Plate,
            PlateOpacity = Math.Clamp(s.PlateOpacity, 0, 100),
            PlateColor = ParseColor(s.PlateColor) ?? 0xFF000000,
            ThresholdColors = s.ThresholdColors,
            GraphSize = s.GraphSize switch
            {
                "small" => PerfGraphSize.Small,
                "large" => PerfGraphSize.Large,
                _ => PerfGraphSize.Medium,
            },
            Items = items.ToArray(),
            Editing = s.Editing,
        };
    }

    private static PerfShow ParseShow(string? show) => show switch
    {
        "bar" => PerfShow.Bar,
        "graph" => PerfShow.Graph,
        _ => PerfShow.Number,
    };

    /// <summary>"#RRGGBB" to opaque 0xFFRRGGBB; null for anything else.</summary>
    public static uint? ParseColor(string? hex)
    {
        if (hex is null || hex.Length != 7 || hex[0] != '#') return null;
        return uint.TryParse(hex.AsSpan(1), System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out var rgb)
            ? 0xFF000000u | rgb
            : null;
    }
}

/// <summary>Writes readings as text into caller buffers, so a tick formats nothing on the heap.</summary>
internal static class PerfFormat
{
    /// <summary>Capacity of every text buffer; a formatted value or clock must fit.</summary>
    public const int MaxChars = 12;

    public static int Write(PerfValueFormat format, double value, Span<char> dest) => format switch
    {
        PerfValueFormat.Percent => Whole(Math.Clamp(double.IsFinite(value) ? value : 0, 0, 100), dest),
        PerfValueFormat.Tenths => Tenths(value, dest),
        _ => Whole(value, dest),
    };

    public static int Whole(double value, Span<char> dest)
    {
        if (!double.IsFinite(value)) return 0;
        var n = (long)Math.Round(Math.Max(0, Math.Min(value, 99_999_999)), MidpointRounding.AwayFromZero);
        return n.TryFormat(dest, out var written, default, System.Globalization.CultureInfo.InvariantCulture) ? written : 0;
    }

    /// <summary>One decimal while the value is small, whole numbers beyond, so the text width stays bounded.</summary>
    public static int Tenths(double value, Span<char> dest)
    {
        if (!double.IsFinite(value)) return 0;
        var x = Math.Max(0, Math.Min(value, 99_999_999));
        var tenths = (long)Math.Round(x * 10, MidpointRounding.AwayFromZero);
        if (tenths >= 1000) return Whole(x, dest);
        if (dest.Length < 4) return 0;
        var whole = tenths / 10;
        var n = 0;
        if (whole >= 10) dest[n++] = (char)('0' + whole / 10);
        dest[n++] = (char)('0' + whole % 10);
        dest[n++] = '.';
        dest[n++] = (char)('0' + tenths % 10);
        return n;
    }

    public delegate int TimeWriter(DateTime local, Span<char> dest);

    /// <summary>The user's short time format, set by the window on Windows; null falls back to HH:mm.</summary>
    public static TimeWriter? SystemTime { get; set; }

    /// <summary>Forms the clock can print (for example morning and evening); the layout reserves the widest by pixels.</summary>
    public static string[] ClockSamples { get; set; } = Array.Empty<string>();

    public static int Time(DateTime local, Span<char> dest)
    {
        if (SystemTime is { } writer)
        {
            var n = writer(local, dest);
            if (n > 0) return n;
        }
        return FixedTime(local, dest);
    }

    /// <summary>"HH:mm".</summary>
    public static int FixedTime(DateTime local, Span<char> dest)
    {
        if (dest.Length < 5) return 0;
        dest[0] = (char)('0' + local.Hour / 10);
        dest[1] = (char)('0' + local.Hour % 10);
        dest[2] = ':';
        dest[3] = (char)('0' + local.Minute / 10);
        dest[4] = (char)('0' + local.Minute % 10);
        return 5;
    }

    public static PerfLevel Level(string? level) => level switch
    {
        "warn" => PerfLevel.Warn,
        "critical" => PerfLevel.Critical,
        _ => PerfLevel.Ok,
    };
}

/// <summary>
/// The live state of one configured item between ticks: the text last drawn, its level, bar fill, and rolling history.
/// <see cref="Apply"/> reports whether anything the item draws changed, so a tick repaints only those items.
/// </summary>
internal sealed class PerfItemRuntime
{
    /// <summary>One-second samples kept for a non-frame-time graph.</summary>
    public const int HistorySize = 60;
    public const int MaxCores = 64;
    /// <summary>Tracks a placeholder cores item draws before any reading says how many there are.</summary>
    public const int PlaceholderCores = 8;
    public const string PlaceholderText = "--";

    private readonly char[] _text = new char[PerfFormat.MaxChars];
    private readonly float[] _history = new float[HistorySize];
    private readonly float[] _cores = new float[MaxCores];
    private readonly float[] _frames = new float[PerfGraph.MaxFrames];
    private int _historyCount;
    private int _historyHead;
    private int _textLength;
    private int _coreCount;
    private int _frameCount;
    private float _frameMedian;
    private long _clockMinute = -1;

    public bool Present { get; private set; }
    /// <summary>Present only because the editing lease asked for a placeholder: no reading, drawn muted.</summary>
    public bool IsPlaceholder { get; private set; }
    public PerfLevel Level { get; private set; }
    /// <summary>The bar's fill as a 0..1 fraction of its capacity.</summary>
    public float Fill { get; private set; }
    public float Value { get; private set; }
    /// <summary>Something drawn changed since <see cref="MarkDrawn"/>.</summary>
    public bool Changed { get; private set; }

    public ReadOnlySpan<char> Text => _text.AsSpan(0, _textLength);
    public int CoreCount => _coreCount;
    public ReadOnlySpan<float> Cores => _cores.AsSpan(0, _coreCount);
    public int HistoryCount => _historyCount;
    public ReadOnlySpan<float> Frames => _frames.AsSpan(0, _frameCount);
    public float FrameMedian => _frameMedian;

    public float History(int index) => _history[(_historyHead + index) % HistorySize];

    public void MarkDrawn() => Changed = false;

    public void ForceRedraw() => Changed = true;

    /// <summary>
    /// Takes this tick's reading. <paramref name="reading"/> is null when the service sent none; the clock needs none.
    /// Returns whether the item's presence or anything it draws changed.
    /// </summary>
    public bool Apply(PerfItemConfig item, PerfReading? reading, PerfFeed? feed, DateTime now, bool editing = false)
    {
        var metric = item.Metric;
        if (metric is null) return Set(false);
        Span<char> buffer = stackalloc char[PerfFormat.MaxChars];
        var changed = false;
        var length = 0;
        var present = false;
        var level = PerfLevel.Ok;
        var fill = 0f;
        float value = 0;

        if (metric.IsClock)
        {
            // Formatted once a minute; between minutes the drawn text is reused.
            var minute = now.Ticks / TimeSpan.TicksPerMinute;
            if (minute == _clockMinute && _textLength > 0)
            {
                _text.AsSpan(0, _textLength).CopyTo(buffer);
                length = _textLength;
            }
            else
            {
                length = PerfFormat.Time(now, buffer);
                _clockMinute = minute;
            }
            present = true;
        }
        else if (reading?.V is { } v && double.IsFinite(v))
        {
            present = true;
            value = (float)v;
            length = PerfFormat.Write(metric.Format, v, buffer);
            level = PerfFormat.Level(reading.Level);
            if (item.Show == PerfShow.Bar)
            {
                var capacity = reading.Total is { } t && t > 0 ? t : 100;
                fill = (float)Math.Clamp(v / capacity, 0, 1);
            }
        }

        if (metric.IsCores)
        {
            var cores = reading?.Cores;
            var count = Math.Min(cores?.Length ?? 0, MaxCores);
            present = count > 0;
            if (count != _coreCount) changed = true;
            for (var i = 0; i < count; i++)
            {
                var c = (float)Math.Clamp(double.IsFinite(cores![i]) ? cores[i] : 0, 0, 100);
                if (Math.Abs(c - _cores[i]) >= 0.5f) changed = true;
                _cores[i] = c;
            }
            _coreCount = count;
        }

        if (metric.IsFrametime && item.Show == PerfShow.Graph && feed is not null)
        {
            var times = feed.FrameTimesMs ?? Array.Empty<float>();
            var count = Math.Min(times.Length, _frames.Length);
            var start = times.Length - count;
            if (count != _frameCount || !times.AsSpan(start, count).SequenceEqual(_frames.AsSpan(0, count))) changed = true;
            times.AsSpan(start, count).CopyTo(_frames);
            _frameCount = count;
            _frameMedian = feed.MedianMs is { } m && double.IsFinite(m) ? (float)m : 0;
        }

        if (present && item.Show == PerfShow.Graph && !metric.IsFrametime)
        {
            // A graph moves every tick: one more sample, so it always repaints.
            if (_historyCount < HistorySize)
            {
                _history[(_historyHead + _historyCount) % HistorySize] = value;
                _historyCount++;
            }
            else
            {
                _history[_historyHead] = value;
                _historyHead = (_historyHead + 1) % HistorySize;
            }
            changed = true;
        }

        var placeholder = editing && !present;
        if (placeholder)
        {
            present = true;
            length = PlaceholderText.Length;
            PlaceholderText.CopyTo(buffer);
            level = PerfLevel.Ok;
            // No stale trace behind a placeholder: a graph shows its empty baseline.
            if (_historyCount > 0 || _frameCount > 0) changed = true;
            _historyCount = 0;
            _historyHead = 0;
            _frameCount = 0;
            if (metric.IsCores)
            {
                if (_coreCount != PlaceholderCores) changed = true;
                Array.Clear(_cores, 0, PlaceholderCores);
                _coreCount = PlaceholderCores;
            }
        }
        if (placeholder != IsPlaceholder) changed = true;
        IsPlaceholder = placeholder;
        if (!buffer[..length].SequenceEqual(_text.AsSpan(0, _textLength))) changed = true;
        buffer[..length].CopyTo(_text);
        _textLength = length;
        if (level != Level) changed = true;
        Level = level;
        if (Math.Abs(fill - Fill) > 0.0001f) changed = true;
        Fill = fill;
        Value = value;
        if (present != Present) changed = true;
        Present = present;
        if (changed) Changed = true;
        return changed;
    }

    private bool Set(bool present)
    {
        var changed = present != Present;
        Present = present;
        if (changed) Changed = true;
        return changed;
    }

    /// <summary>Forgets history and drawn state, for a config change.</summary>
    public void Reset()
    {
        _historyCount = 0;
        _historyHead = 0;
        _textLength = 0;
        _coreCount = 0;
        _frameCount = 0;
        _clockMinute = -1;
        Present = false;
        IsPlaceholder = false;
        Changed = true;
    }
}

internal static class PerfVisibility
{
    /// <summary>Polls in a row that may fail before a shown overlay hides.</summary>
    public const int MaxFeedMisses = 10;

    /// <summary>On screen while on with a fresh feed; a slow or missed poll keeps the last frame up until the service stays gone.</summary>
    public static bool Visible(PerfOverlayConfig c, bool hasFeed, bool shown, int feedMisses) =>
        c.Enabled && (hasFeed || (shown && feedMisses < MaxFeedMisses));
}

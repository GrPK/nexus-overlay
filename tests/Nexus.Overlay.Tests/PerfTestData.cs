using Nexus.Overlay;

namespace Nexus.Overlay.Tests;

/// <summary>What the service tells the overlay about each built-in metric, for building state items in tests (mirrors the service catalog).</summary>
internal static class PerfTestData
{
    public static readonly Dictionary<string, (string Unit, string Template, string Format, string Sub, string Prefix, string Label)> Display = new()
    {
        ["fps"] = ("", "999", "whole", "", "", "FPS"),
        ["fps.low1"] = ("1%", "999", "whole", "", "", "FPS"),
        ["fps.avg"] = ("AVG", "999", "whole", "", "", "FPS"),
        ["frametime"] = ("ms", "99.9", "tenths", "FRAME", "", "FPS"),
        ["gpu.load"] = ("%", "100", "percent", "LOAD", "", "GPU"),
        ["gpu.temp"] = ("°C", "100", "whole", "TEMP", "", "GPU"),
        ["gpu.hotspot"] = ("°C", "100", "whole", "", "HOT", "GPU"),
        ["gpu.memtemp"] = ("°C", "100", "whole", "", "MEM", "GPU"),
        ["gpu.clock"] = ("MHz", "9999", "whole", "", "", "GPU"),
        ["gpu.power"] = ("W", "99.9", "tenths", "PWR", "", "GPU"),
        ["gpu.vram"] = ("MB", "99999", "whole", "VRAM", "", "GPU"),
        ["gpu.fan"] = ("RPM", "9999", "whole", "", "", "GPU"),
        ["cpu.load"] = ("%", "100", "percent", "LOAD", "", "CPU"),
        ["cpu.temp"] = ("°C", "100", "whole", "TEMP", "", "CPU"),
        ["cpu.clock"] = ("MHz", "9999", "whole", "", "", "CPU"),
        ["cpu.power"] = ("W", "99.9", "tenths", "PWR", "", "CPU"),
        ["cpu.cores"] = ("", "", "percent", "CORES", "", "CPU"),
        ["ram.used"] = ("MB", "99999", "whole", "USED", "", "RAM"),
        ["system.time"] = ("", "00:00", "time", "", "", ""),
    };

    /// <summary>"id", "id:mode" or either with "@label"; the row id is the metric id.</summary>
    public static PerfItemState Item(string spec)
    {
        string? label = null;
        var at = spec.IndexOf('@');
        if (at >= 0)
        {
            label = spec[(at + 1)..];
            spec = spec[..at];
        }
        var parts = spec.Split(':');
        var d = Display[parts[0]];
        return new PerfItemState
        {
            Id = parts[0], Metric = parts[0], Label = label ?? d.Label, Show = parts.Length > 1 ? parts[1] : parts[0] == "frametime" ? "graph" : "number",
            Unit = d.Unit, Template = d.Template, Format = d.Format, SubLabel = d.Sub, Prefix = d.Prefix,
        };
    }

    /// <summary>A sensor item: no metric, a label, and what its type implies.</summary>
    public static PerfItemState Sensor(string id, string label, string unit, string tag, string show = "number", string format = "whole", string template = "9999") =>
        new() { Id = id, Label = label, Show = show, Unit = unit, SubLabel = tag, Format = format, Template = template };
}

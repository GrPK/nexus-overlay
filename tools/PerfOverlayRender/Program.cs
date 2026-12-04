using System.IO.Compression;
using Nexus.Overlay;
using Nexus.Overlay.PerfOverlay;

// Usage: PerfOverlayRender <output dir>
// Writes one PNG sheet per (layout, graph size, scale): every built-in preset over mid-gray (left) and white (right).
var outDir = args.Length > 0 ? args[0] : "render";
Directory.CreateDirectory(outDir);

var presets = new (string Name, string Layout, string[] Items, int Opacity, string Size)[]
{
    ("fps", "stacked", new[] { "fps" }, 0, ""),
    ("frames", "stacked", new[] { "fps", "fps.low1", "fps.avg", "frametime:graph" }, 0, ""),
    ("strip", "strip", new[] { "fps", "fps.low1", "frametime:graph", "gpu.load", "gpu.temp", "cpu.load", "cpu.temp", "ram.used", "gpu.vram@VRAM" }, 60, ""),
    ("standard", "stacked", new[] { "gpu.temp", "gpu.load", "gpu.clock", "gpu.power", "cpu.temp", "cpu.load", "cpu.clock", "cpu.power", "ram.used", "fps", "fps.low1", "fps.avg", "frametime:graph" }, 0, ""),
    ("detailed", "stacked", new[]
    {
        "gpu.load:bar", "gpu.temp", "gpu.hotspot", "gpu.memtemp", "gpu.clock", "gpu.power", "gpu.fan", "gpu.vram:bar",
        "cpu.load:bar", "cpu.temp", "cpu.clock", "cpu.power", "cpu.cores:bar", "ram.used:bar",
        "fps", "fps.low1", "fps.avg", "frametime:graph", "system.time",
    }, 70, "large"),
};

foreach (var layoutName in new[] { "stacked", "strip" })
foreach (var size in new[] { "small", "medium", "large" })
foreach (var scalePercent in new[] { 100, 150 })
{
    var tiles = new List<(string Name, uint[] Pixels, int W, int H)>();
    foreach (var preset in presets)
    {
        var state = new PerfOverlayState
        {
            Enabled = true,
            Layout = layoutName,
            PlateOpacity = preset.Opacity,
            GraphSize = size,
            ScalePercent = scalePercent,
            Items = preset.Items.Select(Item).ToList(),
        };
        var (pixels, w, h) = Render(PerfOverlayConfig.From(state), scalePercent / 100.0);
        tiles.Add((preset.Name, pixels, w, h));
        var single = new List<(string Name, uint[] Pixels, int W, int H)> { (preset.Name, pixels, w, h) };
        Directory.CreateDirectory(Path.Combine(outDir, "tiles"));
        WritePng(Path.Combine(outDir, "tiles", $"{layoutName}-{size}-{scalePercent}-{preset.Name}.png"), Sheet(single, 0x808080u), SheetW(single), SheetH(single));
    }
    foreach (var (bgName, bg) in new[] { ("gray", 0x808080u), ("white", 0xFFFFFFu) })
        WritePng(Path.Combine(outDir, $"{layoutName}-{size}-{scalePercent}-{bgName}.png"), Sheet(tiles, bg), SheetW(tiles), SheetH(tiles));
}
// Editing case: the Customize modal is open and nothing has a reading (no game, no sensors), so every item is a placeholder.
foreach (var scalePercent in new[] { 100, 150 })
{
    var tiles = new List<(string Name, uint[] Pixels, int W, int H)>();
    foreach (var name in new[] { "standard", "detailed" })
    foreach (var layoutName in new[] { "stacked", "strip" })
    {
        var preset = presets.Single(p => p.Name == name);
        var state = new PerfOverlayState
        {
            Enabled = true,
            Editing = true,
            Layout = layoutName,
            PlateOpacity = preset.Opacity,
            GraphSize = "medium",
            ScalePercent = scalePercent,
            Items = preset.Items.Select(Item).ToList(),
        };
        var (pixels, w, h) = Render(PerfOverlayConfig.From(state), scalePercent / 100.0, _ => new PerfFeed());
        tiles.Add((name + "-" + layoutName, pixels, w, h));
    }
    foreach (var (bgName, bg) in new[] { ("gray", 0x808080u), ("white", 0xFFFFFFu) })
        WritePng(Path.Combine(outDir, $"editing-medium-{scalePercent}-{bgName}.png"), Sheet(tiles, bg), SheetW(tiles), SheetH(tiles));
}
// The backing plate is one opacity: standard at 0 (none), 30, 60 and 100 percent.
{
    var tiles = new List<(string Name, uint[] Pixels, int W, int H)>();
    foreach (var opacity in new[] { 0, 30, 60, 100 })
    {
        var preset = presets.Single(p => p.Name == "standard");
        var state = new PerfOverlayState { Enabled = true, Layout = "stacked", PlateOpacity = opacity, GraphSize = "medium", ScalePercent = 100, Items = preset.Items.Select(Item).ToList() };
        var (pixels, w, h) = Render(PerfOverlayConfig.From(state), 1.0);
        tiles.Add(("plate-" + opacity, pixels, w, h));
    }
    foreach (var (bgName, bg) in new[] { ("gray", 0x808080u), ("white", 0xFFFFFFu) })
        WritePng(Path.Combine(outDir, $"plate-{bgName}.png"), Sheet(tiles, bg), SheetW(tiles), SheetH(tiles));
}

// The frame-time graph is one point per tick, the worst frame of that second, so it scrolls at the same pace at any frame rate.
// A stutter happens at tick 50; each row is the graph a few ticks later, at 60 and at 240 fps.
{
    var preset = presets.Single(p => p.Name == "frames");
    var tiles = new List<(string Name, uint[] Pixels, int W, int H)>();
    foreach (var fps in new[] { 60, 240 })
    {
        var step = 1000.0 / fps;
        PerfFeed Frames(int tick) => new()
        {
            Game = true,
            Presenting = true,
            MedianMs = step,
            Items =
            {
                new PerfReading { Id = "fps", V = fps },
                new PerfReading { Id = "fps.low1", V = fps * 0.7 },
                new PerfReading { Id = "fps.avg", V = fps * 0.98 },
                new PerfReading { Id = "frametime", V = step, Peak = tick == 50 ? 140 : step * (1.1 + 0.15 * Math.Sin(tick * 0.9)) },
            },
        };
        foreach (var snapshot in new[] { 52, 56, 60, 64 })
        {
            var state = new PerfOverlayState { Enabled = true, Layout = "stacked", GraphSize = "medium", ScalePercent = 100, Items = preset.Items.Select(Item).ToList() };
            var (pixels, w, h) = Render(PerfOverlayConfig.From(state), 1.0, Frames, ticks: snapshot + 1);
            tiles.Add(($"fps{fps}-tick{snapshot}", pixels, w, h));
        }
    }
    foreach (var (bgName, bg) in new[] { ("gray", 0x808080u), ("white", 0xFFFFFFu) })
        WritePng(Path.Combine(outDir, $"frametime-pace-{bgName}.png"), Sheet(tiles, bg), SheetW(tiles), SheetH(tiles));
}

// Custom sensor lines: a label of its own, units and tags from the sensor type, a label at the cap, and sources without a reading.
foreach (var scalePercent in new[] { 100, 150 })
foreach (var editing in new[] { false, true })
{
    var tiles = new List<(string Name, uint[] Pixels, int W, int H)>();
    foreach (var layoutName in new[] { "stacked", "strip" })
    {
        var state = new PerfOverlayState
        {
            Enabled = true,
            Editing = editing,
            Layout = layoutName,
            PlateOpacity = 60,
            GraphSize = "medium",
            ScalePercent = scalePercent,
            Items = new List<PerfItemState>
            {
                Item("gpu.temp@GPU"),
                Item("gpu.load@GPU"),
                new PerfItemState { Id = "pump", Label = "PUMP", Show = "number", Unit = "RPM", SubLabel = "FAN", Format = "whole", Template = "9999" },
                new PerfItemState { Id = "liq", Label = "PUMP", Show = "number", Unit = "°C", SubLabel = "TEMP", Format = "whole", Template = "100" },
                new PerfItemState { Id = "pumpload", Label = "PUMP", Show = "bar", Unit = "%", SubLabel = "CTRL", Format = "percent", Template = "100" },
                new PerfItemState { Id = "vcore", Label = "WWWWWW", Show = "number", Unit = "V", SubLabel = "VOLT", Format = "hundredths", Template = "9.99" },
                new PerfItemState { Id = "flow", Label = "WWWWWW", Show = "graph", Unit = "L/h", SubLabel = "FLOW", Format = "tenths", Template = "99.9" },
                new PerfItemState { Id = "missing", Label = "CASE", Show = "number", Unit = "°C", SubLabel = "TEMP", Format = "whole", Template = "100" },
                new PerfItemState { Id = "missingbar", Label = "CASE", Show = "bar", Unit = "%", SubLabel = "LOAD", Format = "percent", Template = "100" },
            },
        };
        var (pixels, w, h) = Render(PerfOverlayConfig.From(state), scalePercent / 100.0, SensorFeed);
        tiles.Add(("sensor-" + layoutName, pixels, w, h));
    }
    foreach (var (bgName, bg) in new[] { ("gray", 0x808080u), ("white", 0xFFFFFFu) })
        WritePng(Path.Combine(outDir, $"custom-{(editing ? "editing" : "shown")}-{scalePercent}-{bgName}.png"), Sheet(tiles, bg), SheetW(tiles), SheetH(tiles));
}
Console.WriteLine("done");
return 0;

static string DefaultMode(string id) => id == "frametime" ? "graph" : "number";

// "id", "id:mode" or either with "@label".
static PerfItemState Item(string spec)
{
    string? label = null;
    var at = spec.IndexOf('@');
    if (at >= 0)
    {
        label = spec[(at + 1)..];
        spec = spec[..at];
    }
    var parts = spec.Split(':');
    var d = DisplayTable.Display[parts[0]];
    return new PerfItemState
    {
        Id = parts[0], Metric = parts[0], Label = label ?? d.Label, Show = parts.Length > 1 ? parts[1] : DefaultMode(parts[0]),
        Unit = d.Unit, Template = d.Template, Format = d.Format, SubLabel = d.Sub, Prefix = d.Prefix,
    };
}

static (uint[] Pixels, int W, int H) Render(PerfOverlayConfig config, double scale, Func<int, PerfFeed>? feeds = null, int ticks = 4)
{
    feeds ??= Feed;
    using var atlas = new PerfGlyphAtlas(scale, config.Outline);
    atlas.Prewarm();
    var items = new PerfItemRuntime[config.Items.Length];
    for (var i = 0; i < items.Length; i++) items[i] = new PerfItemRuntime();
    var present = new bool[items.Length];
    var widen = new bool[items.Length];
    var cores = 0;
    var now = new DateTime(2026, 1, 1, 14, 38, 0);
    for (var tick = 0; tick < ticks; tick++)
    {
        var feed = feeds(tick);
        for (var i = 0; i < items.Length; i++)
        {
            var item = config.Items[i];
            items[i].Apply(item, feed.Find(item.Id), feed, now, config.Editing);
            present[i] = items[i].Present;
            if (item.Metric is { IsCores: true }) cores = items[i].CoreCount;
        }
    }
    var layout = PerfOverlayLayout.Compile(config, present, widen, cores, scale, atlas.Measure, atlas.Metrics);
    var buffer = new uint[layout.Width * layout.Height];
    var painter = new PerfPainter { Config = config, Atlas = atlas, Items = items };
    unsafe
    {
        fixed (uint* p = buffer) painter.Render(layout, p, full: true);
    }
    return (buffer, layout.Width, layout.Height);
}

static PerfFeed SensorFeed(int tick)
{
    var feed = Feed(tick);
    feed.Items.Add(new PerfReading { Id = "pump", V = 1850 });
    feed.Items.Add(new PerfReading { Id = "liq", V = 31 });
    feed.Items.Add(new PerfReading { Id = "pumpload", V = 64 });
    feed.Items.Add(new PerfReading { Id = "vcore", V = 1.256 });
    feed.Items.Add(new PerfReading { Id = "flow", V = 24.5 + tick * 3 });
    return feed;
}

static PerfFeed Feed(int tick)
{
    var cores = new double[16];
    for (var i = 0; i < cores.Length; i++) cores[i] = (i * 37 + tick * 5) % 100;
    return new PerfFeed
    {
        Game = true,
        Presenting = true,
        MedianMs = 6.9,
        Items =
        {
            new PerfReading { Id = "fps", V = 142.3 },
            new PerfReading { Id = "fps.low1", V = 98.1 },
            new PerfReading { Id = "fps.avg", V = 131.4 },
            new PerfReading { Id = "frametime", V = 7.04, Peak = tick == 2 ? 31 : 7.9 },
            new PerfReading { Id = "gpu.load", V = 37 + tick },
            new PerfReading { Id = "gpu.temp", V = 64, Level = "ok" },
            new PerfReading { Id = "gpu.hotspot", V = 71 },
            new PerfReading { Id = "gpu.memtemp", V = 68 },
            new PerfReading { Id = "gpu.clock", V = 2550 },
            new PerfReading { Id = "gpu.power", V = 182.4 },
            new PerfReading { Id = "gpu.fan", V = 1450 },
            new PerfReading { Id = "gpu.vram", V = 6000, Total = 16384 },
            new PerfReading { Id = "cpu.load", V = 63 },
            new PerfReading { Id = "cpu.temp", V = 96, Level = "critical" },
            new PerfReading { Id = "cpu.clock", V = 4800 },
            new PerfReading { Id = "cpu.power", V = 120.2 },
            new PerfReading { Id = "cpu.cores", V = 50, Cores = cores },
            new PerfReading { Id = "ram.used", V = 9670, Total = 32768, Level = "ok" },
        },
    };
}

const int Pad = 24;

static int SheetW(List<(string Name, uint[] Pixels, int W, int H)> tiles) => tiles.Max(t => t.W) + 2 * Pad;

static int SheetH(List<(string Name, uint[] Pixels, int W, int H)> tiles) => tiles.Sum(t => t.H + Pad) + Pad;

static uint[] Sheet(List<(string Name, uint[] Pixels, int W, int H)> tiles, uint bg)
{
    int w = SheetW(tiles), h = SheetH(tiles);
    var canvas = new uint[w * h];
    Array.Fill(canvas, 0xFF000000u | bg);
    var y = Pad;
    foreach (var t in tiles)
    {
        for (var row = 0; row < t.H; row++)
        for (var col = 0; col < t.W; col++)
        {
            var src = t.Pixels[row * t.W + col];
            var inv = 255 - (src >> 24);
            var dst = canvas[(y + row) * w + Pad + col];
            var r = ((src >> 16) & 0xFF) + ((dst >> 16) & 0xFF) * inv / 255;
            var g = ((src >> 8) & 0xFF) + ((dst >> 8) & 0xFF) * inv / 255;
            var b = (src & 0xFF) + (dst & 0xFF) * inv / 255;
            canvas[(y + row) * w + Pad + col] = 0xFF000000u | (Math.Min(r, 255u) << 16) | (Math.Min(g, 255u) << 8) | Math.Min(b, 255u);
        }
        // Window bounds as a 1 px magenta frame just outside the tile, so tightness is visible.
        Frame(canvas, w, Pad - 1, y - 1, t.W + 2, t.H + 2, 0xFFFF00FFu);
        y += t.H + Pad;
    }
    return canvas;
}

static void Frame(uint[] c, int stride, int x, int y, int w, int h, uint color)
{
    for (var i = 0; i < w; i++) { c[y * stride + x + i] = color; c[(y + h - 1) * stride + x + i] = color; }
    for (var j = 0; j < h; j++) { c[(y + j) * stride + x] = color; c[(y + j) * stride + x + w - 1] = color; }
}

static void WritePng(string path, uint[] argb, int w, int h)
{
    using var raw = new MemoryStream();
    using (var z = new ZLibStream(raw, CompressionLevel.Optimal, leaveOpen: true))
    {
        var row = new byte[1 + w * 3];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var p = argb[y * w + x];
                row[1 + x * 3] = (byte)(p >> 16);
                row[2 + x * 3] = (byte)(p >> 8);
                row[3 + x * 3] = (byte)p;
            }
            z.Write(row);
        }
    }
    using var fs = File.Create(path);
    fs.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
    var ihdr = new byte[13];
    BitConverter.TryWriteBytes(ihdr.AsSpan(0), System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(w));
    BitConverter.TryWriteBytes(ihdr.AsSpan(4), System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(h));
    ihdr[8] = 8;
    ihdr[9] = 2;
    Chunk(fs, "IHDR", ihdr);
    Chunk(fs, "IDAT", raw.ToArray());
    Chunk(fs, "IEND", Array.Empty<byte>());
}

static void Chunk(Stream s, string type, byte[] data)
{
    Span<byte> len = stackalloc byte[4];
    System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
    s.Write(len);
    var body = new byte[4 + data.Length];
    System.Text.Encoding.ASCII.GetBytes(type).CopyTo(body, 0);
    data.CopyTo(body, 4);
    s.Write(body);
    System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(len, Crc32(body));
    s.Write(len);
}

static uint Crc32(byte[] data)
{
    var c = 0xFFFFFFFFu;
    foreach (var b in data)
    {
        c ^= b;
        for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
    }
    return ~c;
}

internal static class DisplayTable
{
    // What the service tells the overlay about each built-in metric (mirrors the service catalog): unit, template, format, tags, default label.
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
}

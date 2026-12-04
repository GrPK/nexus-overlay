using System.IO.Compression;
using Nexus.Overlay;
using Nexus.Overlay.PerfOverlay;

// Usage: PerfOverlayRender <output dir>
// Writes one PNG sheet per (layout, graph size, scale): every built-in preset over mid-gray (left) and white (right).
var outDir = args.Length > 0 ? args[0] : "render";
Directory.CreateDirectory(outDir);

var presets = new (string Name, string Layout, string[] Items, bool Plate, int Opacity, string Size)[]
{
    ("fps", "stacked", new[] { "fps" }, false, 60, ""),
    ("frames", "stacked", new[] { "fps", "fps.low1", "fps.avg", "frametime:graph" }, false, 60, ""),
    ("strip", "strip", new[] { "fps", "fps.low1", "frametime:graph", "gpu.load", "gpu.temp", "cpu.load", "cpu.temp", "ram.used", "gpu.vram" }, true, 60, ""),
    ("standard", "stacked", new[] { "gpu.temp", "gpu.load", "gpu.clock", "gpu.power", "cpu.temp", "cpu.load", "cpu.clock", "cpu.power", "ram.used", "fps", "fps.low1", "fps.avg", "frametime:graph" }, false, 60, ""),
    ("detailed", "stacked", new[]
    {
        "gpu.load:bar", "gpu.temp", "gpu.hotspot", "gpu.memtemp", "gpu.clock", "gpu.power", "gpu.fan", "gpu.vram:bar",
        "cpu.load:bar", "cpu.temp", "cpu.clock", "cpu.power", "cpu.cores:bar", "ram.used:bar",
        "fps", "fps.low1", "fps.avg", "frametime:graph", "system.time",
    }, true, 70, "large"),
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
            Plate = preset.Plate,
            PlateOpacity = preset.Opacity,
            GraphSize = size,
            ScalePercent = scalePercent,
            Items = preset.Items.Select(spec =>
            {
                var parts = spec.Split(':');
                var metric = PerfMetrics.Find(parts[0]);
                return new PerfItemState { Id = parts[0], Show = parts.Length > 1 ? parts[1] : DefaultMode(parts[0]) };
            }).ToList(),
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
            Plate = preset.Plate,
            PlateOpacity = preset.Opacity,
            GraphSize = "medium",
            ScalePercent = scalePercent,
            Items = preset.Items.Select(spec =>
            {
                var parts = spec.Split(':');
                return new PerfItemState { Id = parts[0], Show = parts.Length > 1 ? parts[1] : DefaultMode(parts[0]) };
            }).ToList(),
        };
        var (pixels, w, h) = Render(PerfOverlayConfig.From(state), scalePercent / 100.0, _ => new PerfFeed());
        tiles.Add((name + "-" + layoutName, pixels, w, h));
    }
    foreach (var (bgName, bg) in new[] { ("gray", 0x808080u), ("white", 0xFFFFFFu) })
        WritePng(Path.Combine(outDir, $"editing-medium-{scalePercent}-{bgName}.png"), Sheet(tiles, bg), SheetW(tiles), SheetH(tiles));
}
Console.WriteLine("done");
return 0;

static string DefaultMode(string id) => id == "frametime" ? "graph" : "number";

static (uint[] Pixels, int W, int H) Render(PerfOverlayConfig config, double scale, Func<int, PerfFeed>? feeds = null)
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
    for (var tick = 0; tick < 4; tick++)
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

static PerfFeed Feed(int tick)
{
    var times = new float[200];
    for (var i = 0; i < times.Length; i++) times[i] = 6.9f + 0.6f * MathF.Sin(i * 0.4f);
    times[60] = 31f;
    times[61] = 9f;
    times[140] = 24f;
    var cores = new double[16];
    for (var i = 0; i < cores.Length; i++) cores[i] = (i * 37 + tick * 5) % 100;
    return new PerfFeed
    {
        Game = true,
        Presenting = true,
        FrameTimesMs = times,
        MedianMs = 6.9,
        Items =
        {
            new PerfReading { Id = "fps", V = 142.3 },
            new PerfReading { Id = "fps.low1", V = 98.1 },
            new PerfReading { Id = "fps.avg", V = 131.4 },
            new PerfReading { Id = "frametime", V = 7.04 },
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

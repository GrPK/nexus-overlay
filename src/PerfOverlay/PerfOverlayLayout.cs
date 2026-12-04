using System;
using System.Collections.Generic;

namespace Nexus.Overlay.PerfOverlay;

internal enum PerfFont { Label, Value, Unit }

/// <summary>GDI text metrics of one font, in pixels from the top of its glyph cell.</summary>
internal readonly record struct PerfFontMetrics(int Ascent, int InternalLeading, int Height)
{
    public int CapHeight => Ascent - InternalLeading;
}

internal readonly record struct PerfRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
    public bool Intersects(PerfRect o) => Left < o.Right && o.Left < Right && Top < o.Bottom && o.Top < Bottom;
    public PerfRect Union(PerfRect o) => new(Math.Min(Left, o.Left), Math.Min(Top, o.Top), Math.Max(Right, o.Right), Math.Max(Bottom, o.Bottom));
}

internal enum PerfShape { None, Bar, Sparkline, FrameGraph, Cores }

/// <summary>
/// One drawn item in its place. Geometry never changes after compile; only the item's runtime values do.
/// A slot with text draws a value right-aligned to <see cref="ValueRight"/> and its unit at <see cref="UnitLeft"/>.
/// </summary>
internal sealed class PerfSlot
{
    public int ItemIndex;
    public PerfItemConfig Item = null!;
    public PerfShape Shape;
    public bool HasText;
    public int ValueRight, ValueTop, UnitLeft, UnitTop;
    /// <summary>The value starts at <see cref="ValueRight"/> and the unit follows it by <see cref="UnitGap"/>, so a readout hugs its track.</summary>
    public bool LeftAligned;
    public int UnitGap;
    public string Unit = "";
    public PerfRect ShapeRect;
    /// <summary>Everything the slot can touch, outline included; the repaint region.</summary>
    public PerfRect Ink;
    /// <summary>Other slots whose Ink overlaps this one's; they repaint together.</summary>
    public int[] Neighbors = Array.Empty<int>();
}

internal enum PerfStaticKind { Text, Separator, Track }

/// <summary>Drawn once per compile into the base buffer: group tags, separators and bar tracks.</summary>
internal readonly record struct PerfStatic(PerfStaticKind Kind, PerfFont Font, string Text, int X, int Y, PerfRect Rect);

/// <summary>Which items have readings (and which need a wider column); a change recompiles the layout.</summary>
internal readonly record struct PerfLayoutKey(ulong Present, ulong Widen, int Cores);

/// <summary>Pixel geometry of one config: the window bounds hug the content.</summary>
internal sealed class PerfCompiledLayout
{
    public int Width, Height, OutlineRadius, LineThickness;
    public PerfSlot[] Slots = Array.Empty<PerfSlot>();
    public PerfStatic[] Statics = Array.Empty<PerfStatic>();
    /// <summary>Width of the frame-time graph, 0 without one; the fetch asks for this many frames.</summary>
    public int FrameGraphWidth;
}

internal static class PerfOverlayLayout
{
    /// <summary>Base sizes at 100 % and 96 DPI.</summary>
    public const int ValueEmPx = 18;
    public const int LabelEmPx = 17;
    public const int UnitEmPx = 10;
    private const double PlatePad = 6, LabelGap = 10, CellGap = 9, UnitGap = 1, RowGap = 2, BlockGap = 4, PrefixGap = 4.5, ShapeGap = 5, SeparatorGap = 8, TagGap = 6;

    public static int Outline(double scale) => Math.Max(1, (int)Math.Round(scale));

    private readonly record struct Dims(int GraphW, int GraphH, int BarW, int BarH, int SparkW, int SparkH, int StripBarW, int StripBarH);

    private static Dims DimsFor(PerfGraphSize size) => size switch
    {
        PerfGraphSize.Small => new Dims(100, 18, 80, 6, 40, 14, 36, 5),
        PerfGraphSize.Large => new Dims(220, 40, 170, 12, 80, 24, 70, 9),
        _ => new Dims(140, 26, 110, 8, 56, 18, 50, 7),
    };

    private sealed class Entry
    {
        public int Item;
        public PerfItemConfig Config = null!;
        public PerfMetricInfo Metric = null!;
        public bool Widen;
        public string Template = "";
        public PerfShow Show => Config.Show;
    }

    private sealed class Line
    {
        public string Label = "";
        public bool Numbers;
        public bool Labeled;
        public readonly List<Entry> Entries = new();
        public ColumnSet? Columns;
        public int Top, Height;
    }

    private sealed class ColumnSet
    {
        public readonly List<int> ValueW = new();
        public readonly List<int> UnitW = new();
        public readonly List<int> PrefixW = new();
        public readonly List<int> CellW = new();
        public int[] Start = Array.Empty<int>();
        public int[] ValueRight = Array.Empty<int>();
        public int[] UnitLeft = Array.Empty<int>();
    }

    public static PerfCompiledLayout Compile(PerfOverlayConfig c, ReadOnlySpan<bool> present, ReadOnlySpan<bool> widen, int coreCount,
        double scale, Func<PerfFont, string, int> measure, Func<PerfFont, PerfFontMetrics> metrics)
    {
        var entries = new List<Entry>();
        for (var i = 0; i < c.Items.Length; i++)
        {
            var cfg = c.Items[i];
            if (i >= present.Length || !present[i]) continue;
            var wide = i < widen.Length && widen[i];
            entries.Add(new Entry { Item = i, Config = cfg, Metric = cfg.Metric, Widen = wide, Template = TemplateFor(cfg.Metric, wide, measure) });
        }
        var ctx = new Ctx(c, scale, measure, metrics, coreCount);
        return c.Layout == PerfLayoutKind.Strip ? Strip(ctx, entries) : Stacked(ctx, entries);
    }

    private static string TemplateFor(PerfMetricInfo metric, bool widen, Func<PerfFont, string, int> measure)
    {
        if (!metric.IsClock) return widen ? metric.Template + "9" : metric.Template;
        var best = metric.Template;
        var width = measure(PerfFont.Value, best);
        foreach (var sample in PerfFormat.ClockSamples)
        {
            var w = measure(PerfFont.Value, sample);
            if (w <= width) continue;
            best = sample;
            width = w;
        }
        return best;
    }

    private sealed class Ctx
    {
        public readonly PerfOverlayConfig Config;
        public readonly double Scale;
        public readonly Func<PerfFont, string, int> Measure;
        public readonly PerfFontMetrics Value, Label, Unit;
        public readonly int R, Ink, Pad, LabelGap, CellGap, UnitGap, RowGap, TextHeight, CoreCount;
        public readonly Dims D;
        public readonly List<PerfSlot> Slots = new();
        public readonly List<PerfStatic> Statics = new();
        public int FrameGraphWidth;

        public Ctx(PerfOverlayConfig config, double scale, Func<PerfFont, string, int> measure, Func<PerfFont, PerfFontMetrics> metrics, int coreCount)
        {
            Config = config;
            Scale = scale;
            Measure = measure;
            Value = metrics(PerfFont.Value);
            Label = metrics(PerfFont.Label);
            Unit = metrics(PerfFont.Unit);
            R = config.Outline ? Outline(scale) : 0;
            Ink = config.Outline ? R + 1 : 0;
            Pad = config.Plate ? Px(PlatePad) : 0;
            LabelGap = Px(PerfOverlayLayout.LabelGap);
            CellGap = Px(PerfOverlayLayout.CellGap);
            UnitGap = Math.Max(1, Px(PerfOverlayLayout.UnitGap));
            RowGap = Px(PerfOverlayLayout.RowGap);
            TextHeight = Value.CapHeight + 2 * Ink;
            CoreCount = coreCount;
            var d = DimsFor(config.GraphSize);
            D = new Dims(Px(d.GraphW), Px(d.GraphH), Px(d.BarW), Px(d.BarH), Px(d.SparkW), Px(d.SparkH), Px(d.StripBarW), Px(d.StripBarH));
        }

        public int Px(double v) => (int)Math.Round(v * Scale);
        public int CoreBarW => Math.Max(2, Px(3));
        public int CoreGap => Math.Max(1, Px(1));
        public int CoresWidth => Math.Max(1, CoreCount) * (CoreBarW + CoreGap) - CoreGap;
    }

    // ------------------------------------------------------------ stacked

    /// <summary>Where shape lines start: shared track column and the widths bar readouts share.</summary>
    private readonly record struct ShapeCtx(bool UseSub, int SubWidth, int TrackLeft);

    private const int MaxCellsPerLine = 4;

    private static PerfCompiledLayout Stacked(Ctx x, List<Entry> entries)
    {
        var lines = BuildLines(entries);
        var labelWidth = 0;
        foreach (var line in lines)
        {
            if (!line.Labeled) continue;
            labelWidth = Math.Max(labelWidth, x.Measure(PerfFont.Label, line.Label));
        }
        var left = x.Pad + x.Ink;
        var cellsLeft = left + (labelWidth > 0 ? labelWidth + x.LabelGap : 0);
        var sc = ShapeContext(x, lines, cellsLeft);
        // With sub-labels, values, tracks and graphs all start at one x; without them the cells column is the values column.
        AssignColumns(x, lines, sc.UseSub ? sc.TrackLeft : cellsLeft, sc.UseSub);

        var right = left;
        var y = x.Pad;
        Line? frameLine = null;
        string? previous = null;
        foreach (var line in lines)
        {
            // Dense configs (sub-labeled lines) get air between group blocks.
            if (sc.UseSub && previous is not null && previous != line.Label) y += x.Px(BlockGap);
            previous = line.Label;
            line.Top = y;
            var entry = line.Entries[0];
            line.Height = line.Numbers ? x.TextHeight
                : entry.Metric.IsCores ? Math.Max(x.TextHeight, x.D.SparkH + 2 * x.Ink)
                : entry.Show == PerfShow.Bar ? Math.Max(x.TextHeight, x.D.BarH + 2 * x.Ink)
                : x.D.GraphH + 2 * x.Ink;
            if (!sc.UseSub && !line.Numbers && entry.Metric.IsFrametime) frameLine = line;
            else right = Math.Max(right, PlaceLine(x, line, sc, cellsLeft, left, 0));
            y += line.Height + x.RowGap;
        }
        if (frameLine is not null)
        {
            var entry = frameLine.Entries[0];
            var textW = x.Measure(PerfFont.Value, entry.Template);
            var unitW = x.Measure(PerfFont.Unit, entry.Metric.Unit);
            var span = right - ShapeStart(entry, frameLine, sc, cellsLeft, left) - x.CellGap - textW - x.UnitGap - unitW;
            right = Math.Max(right, PlaceLine(x, frameLine, sc, cellsLeft, left, Math.Max(x.D.GraphW, span)));
        }

        foreach (var line in lines)
        {
            if (!line.Labeled) continue;
            x.Statics.Add(new PerfStatic(PerfStaticKind.Text, PerfFont.Label, line.Label, left, BaselineOf(x, line) - x.Label.Ascent, default));
        }

        if (lines.Count > 0) y -= x.RowGap;
        return Finish(x, right + x.Ink + x.Pad, y + x.Pad);
    }

    // Sub-labels exist only when a bar or a non-frame graph does; a lone frame-time graph keeps its sub-label-free look.
    private static ShapeCtx ShapeContext(Ctx x, List<Line> lines, int cellsLeft)
    {
        var useSub = false;
        foreach (var line in lines)
            useSub |= !line.Numbers && !line.Entries[0].Metric.IsFrametime;
        var subW = 0;
        if (useSub)
        {
            foreach (var line in lines)
            {
                if (!line.Numbers) subW = Math.Max(subW, x.Measure(PerfFont.Unit, line.Entries[0].Metric.SubLabel));
            }
        }
        return new ShapeCtx(useSub, subW, cellsLeft + (useSub ? subW + x.Px(ShapeGap) : 0));
    }

    private static int ShapeStart(Entry e, Line line, ShapeCtx sc, int cellsLeft, int left) =>
        sc.UseSub ? sc.TrackLeft : e.Metric.IsFrametime && !line.Labeled ? left : cellsLeft;

    // Blocks are runs of one group. Number items fill a line up to the cell limit; every bar or graph takes its own line.
    private static List<Line> BuildLines(List<Entry> entries)
    {
        var lines = new List<Line>();
        Line? numbers = null;
        string? group = null;
        var blockHasLine = false;
        Line NewLine(Entry e, bool isNumbers)
        {
            var line = new Line { Label = e.Metric.Label, Numbers = isNumbers };
            line.Labeled = !blockHasLine && e.Metric.Label.Length > 0;
            blockHasLine = true;
            lines.Add(line);
            return line;
        }
        foreach (var e in entries)
        {
            if (group != e.Metric.Label)
            {
                group = e.Metric.Label;
                numbers = null;
                blockHasLine = false;
            }
            Line line;
            if (e.Show == PerfShow.Number)
            {
                if (numbers is null || numbers.Entries.Count >= MaxCellsPerLine) numbers = NewLine(e, true);
                line = numbers;
            }
            else
            {
                numbers = null;
                line = NewLine(e, false);
            }
            line.Entries.Add(e);
        }
        return lines;
    }

    // Column N of every GPU or CPU number line shares one x; other groups lay their lines out alone.
    private static void AssignColumns(Ctx x, List<Line> lines, int cellsLeft, bool leftAligned)
    {
        var shared = new ColumnSet();
        var sets = new List<ColumnSet> { shared };
        foreach (var line in lines)
        {
            if (!line.Numbers) continue;
            if (string.Equals(line.Label, "GPU", StringComparison.OrdinalIgnoreCase) || string.Equals(line.Label, "CPU", StringComparison.OrdinalIgnoreCase))
            {
                line.Columns = shared;
                continue;
            }
            var own = new ColumnSet();
            line.Columns = own;
            sets.Add(own);
        }
        foreach (var line in lines)
        {
            if (!line.Numbers) continue;
            var set = line.Columns!;
            for (var k = 0; k < line.Entries.Count; k++)
            {
                var e = line.Entries[k];
                while (set.ValueW.Count <= k)
                {
                    set.ValueW.Add(0);
                    set.UnitW.Add(0);
                    set.PrefixW.Add(0);
                    set.CellW.Add(0);
                }
                if (e.Metric.Prefix.Length > 0) set.PrefixW[k] = Math.Max(set.PrefixW[k], x.Measure(PerfFont.Unit, e.Metric.Prefix) + x.Px(PrefixGap));
                set.ValueW[k] = Math.Max(set.ValueW[k], x.Measure(PerfFont.Value, e.Template));
                if (e.Metric.Unit.Length > 0) set.UnitW[k] = Math.Max(set.UnitW[k], x.Measure(PerfFont.Unit, e.Metric.Unit));
                var own = (e.Metric.Prefix.Length > 0 ? x.Measure(PerfFont.Unit, e.Metric.Prefix) + x.Px(PrefixGap) : 0)
                    + x.Measure(PerfFont.Value, e.Template)
                    + (e.Metric.Unit.Length > 0 ? x.UnitGap + x.Measure(PerfFont.Unit, e.Metric.Unit) : 0);
                set.CellW[k] = Math.Max(set.CellW[k], own);
            }
        }
        foreach (var set in sets)
        {
            var n = set.ValueW.Count;
            set.ValueRight = new int[n];
            set.UnitLeft = new int[n];
            set.Start = new int[n];
            var px = cellsLeft;
            if (leftAligned)
            {
                // Each cell starts at its column's left edge: prefix, then value, then the unit right after the value.
                for (var k = 0; k < n; k++)
                {
                    set.Start[k] = px;
                    px += set.CellW[k] + x.CellGap;
                }
                continue;
            }
            for (var k = 0; k < n; k++)
            {
                if (k > 0) px += x.CellGap;
                set.ValueRight[k] = px + set.PrefixW[k] + set.ValueW[k];
                set.UnitLeft[k] = set.ValueRight[k] + x.UnitGap;
                px = set.ValueRight[k] + (set.UnitW[k] > 0 ? x.UnitGap + set.UnitW[k] : 0);
            }
        }
    }

    // Every line centers its text on the same axis, so labels, values and sub-labels share a baseline.
    private static int BaselineOf(Ctx x, Line line) => line.Top + (line.Height - x.Value.CapHeight) / 2 + x.Value.CapHeight;

    private static void PlaceLeftAlignedCell(Ctx x, PerfSlot slot, Entry e, ColumnSet set, int k, Line line, int baseline, int valueTop, int unitTop)
    {
        var start = set.Start[k];
        var valueLeft = start;
        if (e.Metric.Prefix.Length > 0)
        {
            x.Statics.Add(new PerfStatic(PerfStaticKind.Text, PerfFont.Unit, e.Metric.Prefix, start, baseline - x.Unit.Ascent, default));
            valueLeft += x.Measure(PerfFont.Unit, e.Metric.Prefix) + x.Px(PrefixGap);
        }
        slot.LeftAligned = true;
        slot.UnitGap = x.UnitGap;
        slot.ValueRight = valueLeft;
        slot.ValueTop = valueTop;
        slot.UnitTop = unitTop;
        slot.Unit = e.Metric.Unit;
        slot.Ink = new PerfRect(start - x.Ink, line.Top, start + set.CellW[k] + x.Ink, line.Top + line.Height);
    }

    /// <summary>Adds the slots of one line and returns its right edge. <paramref name="frameWidth"/> sets the frame-time graph's width.</summary>
    private static int PlaceLine(Ctx x, Line line, ShapeCtx sc, int cellsLeft, int left, int frameWidth)
    {
        var baseline = BaselineOf(x, line);
        var valueTop = baseline - x.Value.CapHeight - x.Value.InternalLeading;
        var unitTop = valueTop + x.Value.InternalLeading - x.Unit.InternalLeading;
        if (line.Numbers)
        {
            var right = left;
            var set = line.Columns!;
            for (var k = 0; k < line.Entries.Count; k++)
            {
                var e = line.Entries[k];
                var slot = NewSlot(e, PerfShape.None);
                slot.HasText = true;
                if (sc.UseSub)
                {
                    PlaceLeftAlignedCell(x, slot, e, set, k, line, baseline, valueTop, unitTop);
                    right = Math.Max(right, slot.Ink.Right - x.Ink);
                    x.Slots.Add(slot);
                    continue;
                }
                slot.ValueRight = set.ValueRight[k];
                slot.ValueTop = valueTop;
                slot.UnitLeft = set.UnitLeft[k];
                slot.UnitTop = unitTop;
                slot.Unit = e.Metric.Unit;
                if (e.Metric.Prefix.Length > 0)
                {
                    var prefixW = x.Measure(PerfFont.Unit, e.Metric.Prefix);
                    x.Statics.Add(new PerfStatic(PerfStaticKind.Text, PerfFont.Unit, e.Metric.Prefix,
                        set.ValueRight[k] - set.ValueW[k] - x.Px(PrefixGap) - prefixW, baseline - x.Unit.Ascent, default));
                }
                var end = set.ValueRight[k] + (set.UnitW[k] > 0 ? x.UnitGap + set.UnitW[k] : 0);
                slot.Ink = new PerfRect(set.ValueRight[k] - set.ValueW[k] - x.Ink, line.Top, end + x.Ink, line.Top + line.Height);
                right = Math.Max(right, end);
                x.Slots.Add(slot);
            }
            return right;
        }

        var entry = line.Entries[0];
        var start = ShapeStart(entry, line, sc, cellsLeft, left);
        if (sc.UseSub)
            x.Statics.Add(new PerfStatic(PerfStaticKind.Text, PerfFont.Unit, entry.Metric.SubLabel, cellsLeft, baseline - x.Unit.Ascent, default));
        if (entry.Metric.IsCores)
        {
            var coresTop = line.Top + (line.Height - x.D.SparkH) / 2;
            var shape = new PerfRect(start, coresTop, start + x.CoresWidth, coresTop + x.D.SparkH);
            var slot = NewSlot(entry, PerfShape.Cores);
            slot.ShapeRect = shape;
            slot.Ink = new PerfRect(shape.Left - x.Ink, line.Top, shape.Right + x.Ink, line.Top + line.Height);
            AddCoreTracks(x, shape);
            x.Slots.Add(slot);
            return shape.Right;
        }

        var isBar = entry.Show == PerfShow.Bar;
        var shapeW = isBar || sc.UseSub ? x.D.BarW : frameWidth > 0 ? frameWidth : x.D.GraphW;
        var shapeH = isBar ? x.D.BarH : x.D.GraphH;
        var top = line.Top + (line.Height - shapeH) / 2;
        var rect = new PerfRect(start, top, start + shapeW, top + shapeH);
        var s = NewSlot(entry, isBar ? PerfShape.Bar : entry.Metric.IsFrametime ? PerfShape.FrameGraph : PerfShape.Sparkline);
        s.ShapeRect = rect;
        if (isBar) x.Statics.Add(new PerfStatic(PerfStaticKind.Track, PerfFont.Value, "", 0, 0, rect));
        if (entry.Metric.IsFrametime) x.FrameGraphWidth = shapeW;
        var valueW = x.Measure(PerfFont.Value, entry.Template);
        var unitW = entry.Metric.Unit.Length > 0 ? x.Measure(PerfFont.Unit, entry.Metric.Unit) : 0;
        s.HasText = true;
        s.Unit = entry.Metric.Unit;
        s.UnitTop = unitTop;
        s.ValueTop = valueTop;
        int textEnd;
        if (sc.UseSub)
        {
            // The readout hugs the track's end, so readouts of equal-width tracks line up.
            s.LeftAligned = true;
            s.UnitGap = x.UnitGap;
            s.ValueRight = rect.Right + x.CellGap;
            textEnd = s.ValueRight + valueW + (unitW > 0 ? x.UnitGap + unitW : 0);
        }
        else
        {
            s.ValueRight = rect.Right + x.CellGap + valueW;
            s.UnitLeft = s.ValueRight + x.UnitGap;
            textEnd = s.ValueRight + (unitW > 0 ? x.UnitGap + unitW : 0);
        }
        s.Ink = new PerfRect(rect.Left - x.Ink, line.Top, textEnd + x.Ink, line.Top + line.Height);
        x.Slots.Add(s);
        return textEnd;
    }

    private static PerfSlot NewSlot(Entry e, PerfShape shape) => new() { ItemIndex = e.Item, Item = e.Config, Shape = shape };

    private static PerfRect Inflate(PerfRect r, int by) => new(r.Left - by, r.Top - by, r.Right + by, r.Bottom + by);

    private static void AddCoreTracks(Ctx x, PerfRect shape)
    {
        var px = shape.Left;
        for (var i = 0; i < x.CoreCount; i++)
        {
            x.Statics.Add(new PerfStatic(PerfStaticKind.Track, PerfFont.Value, "", 0, 0, new PerfRect(px, shape.Top, px + x.CoreBarW, shape.Bottom)));
            px += x.CoreBarW + x.CoreGap;
        }
    }

    // ------------------------------------------------------------ strip

    private static PerfCompiledLayout Strip(Ctx x, List<Entry> entries)
    {
        var shapeH = Math.Max(x.D.SparkH, x.D.StripBarH);
        var hasShape = false;
        foreach (var e in entries) hasShape |= e.Show != PerfShow.Number || e.Metric.IsCores;
        var lineH = hasShape ? Math.Max(x.TextHeight, x.D.SparkH + 2 * x.Ink) : x.TextHeight;
        var top = x.Pad;
        var valueTop = top + (lineH - x.Value.CapHeight) / 2 - x.Value.InternalLeading;
        var baseline = valueTop + x.Value.InternalLeading + x.Value.CapHeight;
        var unitTop = valueTop + x.Value.InternalLeading - x.Unit.InternalLeading;
        var cx = x.Pad + x.Ink;
        var right = cx;
        string? group = null;
        var sepW = Math.Max(1, x.Px(1));
        foreach (var e in entries)
        {
            var tag = e.Metric.Label;
            if (group != tag)
            {
                if (group is not null)
                {
                    cx += x.Px(SeparatorGap);
                    x.Statics.Add(new PerfStatic(PerfStaticKind.Separator, PerfFont.Label, "", 0, 0, new PerfRect(cx, top + x.Ink, cx + sepW, top + lineH - x.Ink)));
                    cx += sepW + x.Px(SeparatorGap);
                }
                group = tag;
                if (tag.Length > 0)
                {
                    x.Statics.Add(new PerfStatic(PerfStaticKind.Text, PerfFont.Label, tag, cx, baseline - x.Label.Ascent, default));
                    cx += x.Measure(PerfFont.Label, tag) + x.Px(TagGap);
                }
            }
            else
            {
                cx += x.CellGap;
            }
            cx = PlaceStripItem(x, e, cx, top, lineH, valueTop, unitTop);
            right = Math.Max(right, cx);
        }
        return Finish(x, right + x.Ink + x.Pad, top + lineH + x.Pad);
    }

    private static int PlaceStripItem(Ctx x, Entry e, int cx, int top, int lineH, int valueTop, int unitTop)
    {
        var slot = NewSlot(e, PerfShape.None);
        var end = cx;
        var left = cx;
        if (e.Metric.IsCores)
        {
            var h = x.D.SparkH;
            var shape = new PerfRect(cx, top + (lineH - h) / 2, cx + x.CoresWidth, top + (lineH - h) / 2 + h);
            slot.Shape = PerfShape.Cores;
            slot.ShapeRect = shape;
            AddCoreTracks(x, shape);
            end = shape.Right;
        }
        else
        {
            if (e.Show != PerfShow.Number)
            {
                var isBar = e.Show == PerfShow.Bar;
                var w = isBar ? x.D.StripBarW : x.D.SparkW;
                var h = isBar ? x.D.StripBarH : x.D.SparkH;
                var shape = new PerfRect(cx, top + (lineH - h) / 2, cx + w, top + (lineH - h) / 2 + h);
                slot.Shape = isBar ? PerfShape.Bar : e.Metric.IsFrametime ? PerfShape.FrameGraph : PerfShape.Sparkline;
                slot.ShapeRect = shape;
                if (isBar) x.Statics.Add(new PerfStatic(PerfStaticKind.Track, PerfFont.Value, "", 0, 0, shape));
                if (e.Metric.IsFrametime) x.FrameGraphWidth = w;
                cx = shape.Right + x.Px(ShapeGap);
            }
            if (e.Metric.Prefix.Length > 0)
            {
                x.Statics.Add(new PerfStatic(PerfStaticKind.Text, PerfFont.Unit, e.Metric.Prefix, cx, valueTop + x.Value.InternalLeading + x.Value.CapHeight - x.Unit.Ascent, default));
                cx += x.Measure(PerfFont.Unit, e.Metric.Prefix) + x.Px(PrefixGap);
            }
            var valueW = x.Measure(PerfFont.Value, e.Template);
            var unitW = e.Metric.Unit.Length > 0 ? x.Measure(PerfFont.Unit, e.Metric.Unit) : 0;
            slot.HasText = true;
            slot.ValueRight = cx + valueW;
            slot.ValueTop = valueTop;
            slot.UnitLeft = slot.ValueRight + x.UnitGap;
            slot.UnitTop = unitTop;
            slot.Unit = e.Metric.Unit;
            end = slot.ValueRight + (unitW > 0 ? x.UnitGap + unitW : 0);
        }
        slot.Ink = new PerfRect(left - x.Ink, top, end + x.Ink, top + lineH);
        x.Slots.Add(slot);
        return end;
    }

    // ------------------------------------------------------------ shared

    private static PerfCompiledLayout Finish(Ctx x, int width, int height)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        var slots = x.Slots.ToArray();
        for (var i = 0; i < slots.Length; i++)
        {
            var r = slots[i].Ink;
            slots[i].Ink = new PerfRect(Math.Max(0, r.Left), Math.Max(0, r.Top), Math.Min(width, r.Right), Math.Min(height, r.Bottom));
        }
        for (var i = 0; i < slots.Length; i++)
        {
            var near = new List<int>();
            for (var j = 0; j < slots.Length; j++)
            {
                if (i != j && slots[i].Ink.Intersects(slots[j].Ink)) near.Add(j);
            }
            slots[i].Neighbors = near.ToArray();
        }
        return new PerfCompiledLayout
        {
            Width = width,
            Height = height,
            OutlineRadius = x.R,
            LineThickness = Math.Max(1, x.Px(1.25)),
            Slots = slots,
            Statics = x.Statics.ToArray(),
            FrameGraphWidth = x.FrameGraphWidth,
        };
    }

    /// <summary>Pixels of an inward offset: <paramref name="percent"/> of a quarter of the work-area dimension, never DPI-scaled.</summary>
    public static int OffsetPx(int percent, int dimension) =>
        (int)Math.Round(Math.Clamp(percent, 0, PerfOverlayConfig.MaxOffsetPercent) / 100.0 * 0.25 * dimension, MidpointRounding.AwayFromZero);

    /// <summary>Window origin for an anchor of <paramref name="area"/>; the margins inset from the anchored edges, and a centered axis ignores its margin.</summary>
    public static (int X, int Y) Place(PerfCorner corner, PerfRect area, int width, int height, int marginX, int marginY)
    {
        var x = corner switch
        {
            PerfCorner.TopLeft or PerfCorner.BottomLeft => area.Left + marginX,
            PerfCorner.TopCenter or PerfCorner.BottomCenter => area.Left + (area.Width - width) / 2,
            _ => area.Right - marginX - width,
        };
        var y = corner is PerfCorner.TopLeft or PerfCorner.TopCenter or PerfCorner.TopRight
            ? area.Top + marginY
            : area.Bottom - marginY - height;
        return (x, y);
    }
}

/// <summary>Graph math: vertical scale, stutter marks, and pixel positions.</summary>
internal static class PerfGraph
{
    public const int MaxFrames = 512;
    private const float MinTopMs = 8f;
    private const float TopStepMs = 5f;

    /// <summary>One pixel per frame up to the service's cap.</summary>
    public static int FramesFor(int graphWidth) => Math.Clamp(graphWidth, 2, MaxFrames);

    /// <summary>The value at the graph's top edge: a round number about 2.5x the median, so steady pacing sits low and spikes stand out.</summary>
    public static float TopMs(double medianMs)
    {
        var top = Math.Max(MinTopMs, 2.5 * (double.IsFinite(medianMs) ? medianMs : 0));
        return (float)(Math.Ceiling(top / TopStepMs) * TopStepMs);
    }

    /// <summary>The value at a history graph's top: the percent ceiling for percentages, else a round step above the peak.</summary>
    public static float HistoryTop(bool percent, float peak)
    {
        if (percent) return 100f;
        var step = 10f;
        return Math.Max(20f, (float)Math.Ceiling(Math.Max(0, peak) * 1.2f / step) * step);
    }

    /// <summary>A stutter: more than twice the median and more than 8 ms over it.</summary>
    public static bool IsSpike(float ms, double medianMs) => medianMs > 0 && ms > 2 * medianMs && ms > medianMs + 8;

    public static int Y(float ms, float topMs, PerfRect graph)
    {
        var f = topMs > 0 && float.IsFinite(ms) ? Math.Clamp(ms / topMs, 0f, 1f) : 0f;
        return graph.Bottom - 1 - (int)Math.Round(f * (graph.Height - 1));
    }

    /// <summary>Frames are right-aligned, <paramref name="capacity"/> frames spanning the width, so a short history grows in from the right.</summary>
    public static int X(int index, int count, int capacity, PerfRect graph)
    {
        if (capacity <= 1) return graph.Right - 1;
        var fromRight = count - 1 - index;
        return graph.Right - 1 - (int)Math.Round(fromRight * (graph.Width - 1) / (double)(capacity - 1));
    }

    /// <summary>Median of <paramref name="values"/>, sorted in <paramref name="scratch"/> so nothing is allocated.</summary>
    public static double Median(ReadOnlySpan<float> values, float[] scratch)
    {
        var n = Math.Min(values.Length, scratch.Length);
        if (n == 0) return 0;
        values[..n].CopyTo(scratch);
        Array.Sort(scratch, 0, n);
        return n % 2 == 1 ? scratch[n / 2] : (scratch[n / 2 - 1] + scratch[n / 2]) / 2.0;
    }
}

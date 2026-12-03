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
}

/// <summary>Where one cell draws: the value right-aligned to ValueRight, the unit raised to the value's cap top.</summary>
internal readonly record struct PerfCellPlace(int ValueRight, int ValueTop, int UnitLeft, int UnitTop);

internal sealed record PerfRowPlace(int Top, int Bottom, int LabelLeft, int LabelTop, PerfCellPlace[] Cells, PerfRect Graph);

/// <summary>Pixel geometry of one frame; window bounds hug the drawn content.</summary>
internal sealed record PerfOverlayLayout(int Width, int Height, int OutlineRadius, int LineThickness, PerfRowPlace[] Rows)
{
    /// <summary>Base sizes at 100 % and 96 DPI.</summary>
    public const int ValueEmPx = 18;
    public const int LabelEmPx = 17;
    public const int UnitEmPx = 10;
    private const double PlatePad = 6, LabelGap = 10, CellGap = 9, UnitGap = 1, RowGap = 2, GraphHeight = 26, MinGraphWidth = 140;

    public static int Outline(double scale) => Math.Max(1, (int)Math.Round(scale));

    /// <summary>Width of the frame-time graph, 0 without one.</summary>
    public int GraphWidth
    {
        get
        {
            foreach (var row in Rows) if (row.Graph.Width > 0) return row.Graph.Width;
            return 0;
        }
    }

    /// <summary>Same pixel positions for every row and cell, so unchanged rows can keep their pixels.</summary>
    public static bool SameGeometry(PerfOverlayLayout? a, PerfOverlayLayout? b)
    {
        if (a is null || b is null) return false;
        if (a.Width != b.Width || a.Height != b.Height || a.OutlineRadius != b.OutlineRadius
            || a.LineThickness != b.LineThickness || a.Rows.Length != b.Rows.Length) return false;
        for (var i = 0; i < a.Rows.Length; i++)
        {
            var x = a.Rows[i];
            var y = b.Rows[i];
            if (x.Top != y.Top || x.Bottom != y.Bottom || x.LabelLeft != y.LabelLeft || x.LabelTop != y.LabelTop
                || x.Graph != y.Graph || !x.Cells.AsSpan().SequenceEqual(y.Cells)) return false;
        }
        return true;
    }

    public static PerfOverlayLayout Compute(PerfOverlayFrame frame, double scale, bool plate,
        Func<PerfFont, string, int> measure, Func<PerfFont, PerfFontMetrics> metrics)
    {
        int Px(double v) => (int)Math.Round(v * scale);
        var r = Outline(scale);
        var ink = r + 1;
        var pad = plate ? Px(PlatePad) : 0;
        var labelGap = Px(LabelGap);
        var cellGap = Px(CellGap);
        var unitGap = Math.Max(1, Px(UnitGap));
        var rowGap = Px(RowGap);
        var value = metrics(PerfFont.Value);
        var label = metrics(PerfFont.Label);
        var unit = metrics(PerfFont.Unit);
        var textHeight = value.CapHeight + 2 * ink;

        var labelWidth = 0;
        foreach (var row in frame.Rows)
            if (row.Label.Length > 0) labelWidth = Math.Max(labelWidth, measure(PerfFont.Label, row.Label));
        var left = pad + ink;
        var cellsLeft = left + (labelWidth > 0 ? labelWidth + labelGap : 0);

        // GPU and CPU share columns; every other row lays its cells out on its own.
        var device = new List<PerfRowView>();
        foreach (var row in frame.Rows)
            if (row.Row is PerfRow.Gpu or PerfRow.Cpu) device.Add(row);
        var deviceColumns = Columns(device, measure);

        var places = new PerfRowPlace?[frame.Rows.Count];
        var right = left;
        var y = pad;
        PerfRowView? graphRow = null;
        var graphIndex = -1;
        for (var i = 0; i < frame.Rows.Count; i++)
        {
            var row = frame.Rows[i];
            if (row.Row == PerfRow.Frametime)
            {
                graphRow = row;
                graphIndex = i;
                continue;
            }
            var columns = row.Row is PerfRow.Gpu or PerfRow.Cpu ? deviceColumns : Columns(new[] { row }, measure);
            var valueTop = y + ink - value.InternalLeading;
            var cells = PlaceCells(columns, cellsLeft, cellGap, unitGap, valueTop, y + ink - unit.InternalLeading, out var rowRight);
            right = Math.Max(right, rowRight);
            places[i] = new PerfRowPlace(y, y + textHeight, left, y + ink + value.CapHeight - label.Ascent, cells, default);
            y += textHeight + rowGap;
        }

        if (graphRow is not null)
        {
            var columns = Columns(new[] { graphRow }, measure);
            var msWidth = columns[0].ValueWidth + unitGap + columns[0].UnitWidth;
            var graphHeight = Px(GraphHeight);
            var graphWidth = Math.Max(Px(MinGraphWidth), right - left - cellGap - msWidth);
            var graph = new PerfRect(left, y + ink, left + graphWidth, y + ink + graphHeight);
            var valueTop = graph.Top + (graphHeight - value.CapHeight) / 2 - value.InternalLeading;
            var unitTop = valueTop + value.InternalLeading - unit.InternalLeading;
            var cells = PlaceCells(columns, graph.Right + cellGap, cellGap, unitGap, valueTop, unitTop, out var rowRight);
            right = Math.Max(right, rowRight);
            // Rows above stop where they stop; the graph row moves past them when it is wider.
            places[graphIndex] = new PerfRowPlace(y, y + graphHeight + 2 * ink, left, 0, cells, graph);
            y += graphHeight + 2 * ink + rowGap;
        }

        if (frame.Rows.Count > 0) y -= rowGap;
        var width = right + ink + pad;
        var height = y + pad;
        var rows = new PerfRowPlace[frame.Rows.Count];
        for (var i = 0; i < rows.Length; i++) rows[i] = places[i]!;
        return new PerfOverlayLayout(Math.Max(1, width), Math.Max(1, height), r, Math.Max(1, Px(1.25)), rows);
    }

    private readonly record struct Column(bool Present, int ValueWidth, int UnitWidth);

    // A column is present when any of its rows has a reading; the value width reserves the template so digits do not shift.
    private static Column[] Columns(IReadOnlyList<PerfRowView> rows, Func<PerfFont, string, int> measure)
    {
        var count = 0;
        foreach (var row in rows) count = Math.Max(count, row.Cells.Length);
        var columns = new Column[count];
        for (var k = 0; k < count; k++)
        {
            var present = false;
            var valueWidth = 0;
            var unitWidth = 0;
            foreach (var row in rows)
            {
                if (k >= row.Cells.Length) continue;
                var cell = row.Cells[k];
                if (cell.Text.Length == 0) continue;
                present = true;
                valueWidth = Math.Max(valueWidth, Math.Max(measure(PerfFont.Value, cell.Template), measure(PerfFont.Value, cell.Text)));
                if (cell.Unit.Length > 0) unitWidth = Math.Max(unitWidth, measure(PerfFont.Unit, cell.Unit));
            }
            columns[k] = new Column(present, valueWidth, unitWidth);
        }
        return columns;
    }

    private static PerfCellPlace[] PlaceCells(Column[] columns, int x, int cellGap, int unitGap, int valueTop, int unitTop, out int right)
    {
        var cells = new PerfCellPlace[columns.Length];
        right = x;
        var first = true;
        for (var k = 0; k < columns.Length; k++)
        {
            var column = columns[k];
            if (!column.Present)
            {
                cells[k] = new PerfCellPlace(x, valueTop, x, unitTop);
                continue;
            }
            if (!first) x += cellGap;
            first = false;
            var valueRight = x + column.ValueWidth;
            cells[k] = new PerfCellPlace(valueRight, valueTop, valueRight + unitGap, unitTop);
            x = valueRight + (column.UnitWidth > 0 ? unitGap + column.UnitWidth : 0);
            right = x;
        }
        return cells;
    }

    /// <summary>Window origin for a corner of <paramref name="area"/>, inset by <paramref name="margin"/>.</summary>
    public static (int X, int Y) Place(PerfCorner corner, PerfRect area, int width, int height, int margin)
    {
        var x = corner is PerfCorner.TopLeft or PerfCorner.BottomLeft ? area.Left + margin : area.Right - margin - width;
        var y = corner is PerfCorner.TopLeft or PerfCorner.TopRight ? area.Top + margin : area.Bottom - margin - height;
        return (x, y);
    }
}

/// <summary>Frame-time graph math: vertical scale, stutter marks, and pixel positions.</summary>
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

    public static double Median(ReadOnlySpan<float> values)
    {
        if (values.Length == 0) return 0;
        var sorted = values.ToArray();
        Array.Sort(sorted);
        var n = sorted.Length;
        return n % 2 == 1 ? sorted[n / 2] : (sorted[n / 2 - 1] + sorted[n / 2]) / 2.0;
    }
}

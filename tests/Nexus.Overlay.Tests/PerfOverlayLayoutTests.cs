using Nexus.Overlay;
using Nexus.Overlay.PerfOverlay;
using Xunit;

namespace Nexus.Overlay.Tests;

public class PerfOverlayLayoutTests
{
    // Every glyph 10 px wide for values and labels, 6 px for units.
    private static int Measure(PerfFont font, string text) => text.Length * (font == PerfFont.Unit ? 6 : 10);

    private static PerfFontMetrics Metrics(PerfFont font) => font switch
    {
        PerfFont.Unit => new PerfFontMetrics(10, 2, 12),
        _ => new PerfFontMetrics(18, 4, 22),
    };

    private static PerfOverlayFrame Frame(PerfOverlayConfig? config = null, Action<PerfFeed>? edit = null)
    {
        var feed = new PerfFeed
        {
            Gpu = new PerfDevice { TempC = 41, LoadPct = 0, ClockMhz = 2550, PowerW = 52.9 },
            Cpu = new PerfDevice { TempC = 61, LoadPct = 83, ClockMhz = 4800, PowerW = 88 },
            Ram = new PerfRam { UsedMb = 9670 },
            Fps = new PerfFps { Fps = 180, FrameMs = 5.5, Low1Fps = 142, AvgFps = 165, FrameTimesMs = new[] { 5f } },
        };
        edit?.Invoke(feed);
        return PerfOverlayRows.Build(config ?? new PerfOverlayConfig { Enabled = true }, feed);
    }

    private static PerfOverlayLayout Layout(PerfOverlayFrame frame, double scale = 1, bool plate = false) =>
        PerfOverlayLayout.Compute(frame, scale, plate, Measure, Metrics);

    [Fact]
    public void Gpu_and_cpu_share_column_positions()
    {
        var layout = Layout(Frame());
        Assert.Equal(layout.Rows[0].Cells, layout.Rows[1].Cells.Select((c, i) => c with { ValueTop = layout.Rows[0].Cells[i].ValueTop, UnitTop = layout.Rows[0].Cells[i].UnitTop }));
    }

    [Fact]
    public void Values_reserve_their_template_so_digits_do_not_shift()
    {
        var a = Layout(Frame(edit: f => f.Gpu!.TempC = 5));
        var b = Layout(Frame(edit: f => f.Gpu!.TempC = 99));
        Assert.True(PerfOverlayLayout.SameGeometry(a, b));
    }

    [Fact]
    public void A_value_wider_than_its_template_widens_the_layout()
    {
        var a = Layout(Frame());
        var b = Layout(Frame(edit: f => f.Fps!.Fps = 1200));
        Assert.True(b.Width > a.Width || !PerfOverlayLayout.SameGeometry(a, b));
    }

    [Fact]
    public void Rows_stack_without_overlap_and_the_window_hugs_them()
    {
        var layout = Layout(Frame());
        for (var i = 1; i < layout.Rows.Length; i++)
            Assert.True(layout.Rows[i].Top >= layout.Rows[i - 1].Bottom);
        Assert.Equal(layout.Rows[^1].Bottom, layout.Height);
        Assert.Equal(0, layout.Rows[0].Top);
    }

    [Fact]
    public void The_plate_pads_every_side()
    {
        var bare = Layout(Frame());
        var plated = Layout(Frame(), plate: true);
        Assert.Equal(bare.Width + 12, plated.Width);
        Assert.Equal(bare.Height + 12, plated.Height);
    }

    [Fact]
    public void A_column_with_no_reading_collapses()
    {
        var withPower = Layout(Frame());
        var noPower = Layout(Frame(edit: f => { f.Gpu!.PowerW = null; f.Cpu!.PowerW = null; }));
        Assert.True(noPower.Width < withPower.Width);
    }

    [Fact]
    public void The_graph_spans_the_rows_above_with_the_ms_value_at_its_right()
    {
        var layout = Layout(Frame());
        var graphRow = layout.Rows[^1];
        Assert.True(graphRow.Graph.Width > 0);
        Assert.Equal(graphRow.Graph.Width, layout.GraphWidth);
        Assert.True(graphRow.Cells[0].ValueRight > graphRow.Graph.Right);
        Assert.True(graphRow.Graph.Bottom <= graphRow.Bottom);
    }

    [Fact]
    public void Scale_grows_every_dimension()
    {
        var small = Layout(Frame(), scale: 1);
        var big = Layout(Frame(), scale: 2);
        Assert.True(big.Height > small.Height);
        Assert.True(big.OutlineRadius == 2 && small.OutlineRadius == 1);
    }

    [Fact]
    public void An_empty_frame_has_no_rows_and_no_area_to_speak_of()
    {
        var layout = Layout(new PerfOverlayFrame());
        Assert.Empty(layout.Rows);
        Assert.True(layout.Width <= 4 && layout.Height <= 4);
    }

    [Theory]
    [InlineData(0, 10, 10)]
    [InlineData(1, 1920 - 10 - 200, 10)]
    [InlineData(2, 10, 1040 - 10 - 100)]
    [InlineData(3, 1920 - 10 - 200, 1040 - 10 - 100)]
    public void Corners_inset_by_the_margin(int corner, int x, int y)
    {
        Assert.Equal((x, y), PerfOverlayLayout.Place((PerfCorner)corner, new PerfRect(0, 0, 1920, 1040), 200, 100, 10));
    }

    [Fact]
    public void Corners_follow_a_secondary_display_origin()
    {
        Assert.Equal((-1910, 10), PerfOverlayLayout.Place(PerfCorner.TopLeft, new PerfRect(-1920, 0, 0, 1080), 200, 100, 10));
    }
}

public class PerfGraphTests
{
    [Theory]
    [InlineData(5.5, 15)]
    [InlineData(16.7, 45)]
    [InlineData(1, 10)]
    [InlineData(0, 10)]
    public void The_top_is_a_round_multiple_above_the_median(double median, float expected)
    {
        Assert.Equal(expected, PerfGraph.TopMs(median));
    }

    [Theory]
    [InlineData(25, 5.5, true)]
    [InlineData(12, 5.5, false)]
    [InlineData(40, 16.7, true)]
    [InlineData(30, 16.7, false)]
    [InlineData(30, 0, false)]
    public void A_spike_is_twice_the_median_and_8_ms_over_it(float ms, double median, bool expected)
    {
        Assert.Equal(expected, PerfGraph.IsSpike(ms, median));
    }

    [Fact]
    public void Y_maps_zero_to_the_baseline_and_clips_at_the_top()
    {
        var g = new PerfRect(0, 10, 100, 36);
        Assert.Equal(35, PerfGraph.Y(0, 20, g));
        Assert.Equal(10, PerfGraph.Y(20, 20, g));
        Assert.Equal(10, PerfGraph.Y(500, 20, g));
        Assert.Equal(35, PerfGraph.Y(float.NaN, 20, g));
    }

    [Fact]
    public void A_full_history_spans_the_width_and_a_short_one_grows_from_the_right()
    {
        var g = new PerfRect(10, 0, 110, 20);
        Assert.Equal(10, PerfGraph.X(0, 100, 100, g));
        Assert.Equal(109, PerfGraph.X(99, 100, 100, g));
        Assert.Equal(109, PerfGraph.X(9, 10, 100, g));
        Assert.Equal(100, PerfGraph.X(0, 10, 100, g));
    }

    [Fact]
    public void Frames_requested_match_the_width_up_to_the_cap()
    {
        Assert.Equal(240, PerfGraph.FramesFor(240));
        Assert.Equal(PerfGraph.MaxFrames, PerfGraph.FramesFor(4000));
    }

    [Fact]
    public void Median_of_even_and_odd_runs()
    {
        Assert.Equal(2, PerfGraph.Median(new[] { 3f, 1f, 2f }));
        Assert.Equal(2.5, PerfGraph.Median(new[] { 4f, 1f, 2f, 3f }));
        Assert.Equal(0, PerfGraph.Median(Array.Empty<float>()));
    }
}

public class PerfRasterTests
{
    private static (int R, int G, int B) White => (255, 255, 255);
    private static (int R, int G, int B) Black => (0, 0, 0);

    [Fact]
    public void Dilate_grows_a_dot_into_a_disc()
    {
        var grown = PerfRaster.Dilate(new byte[] { 255 }, 1, 1, 1);
        Assert.Equal(new byte[] { 255, 255, 255, 255, 255, 255, 255, 255, 255 }, grown);
        var wider = PerfRaster.Dilate(new byte[] { 255 }, 1, 1, 2);
        Assert.Equal(25, wider.Length);
        Assert.Equal(0, wider[0]);
        Assert.Equal(255, wider[2]);
        Assert.Equal(255, wider[12]);
    }

    [Fact]
    public void Over_is_premultiplied_source_over()
    {
        Assert.Equal(0xFFFF8A1Fu, PerfRaster.Over(0, 0xFFFF8A1F, 255));
        Assert.Equal(0u, PerfRaster.Over(0, 0xFFFF8A1F, 0));
        var half = PerfRaster.Over(0, 0xFFFFFFFF, 128);
        Assert.Equal(128u, half >> 24);
        Assert.Equal(128u, (half >> 16) & 0xFF);
        Assert.Equal(0x73000000u, PerfRaster.Over(0, PerfRaster.Plate, 255));
    }

    [Fact]
    public void Line_draws_both_ends_and_stays_inside_the_clip()
    {
        var px = new uint[10 * 10];
        PerfRaster.Line(px, 10, new PerfRect(0, 0, 10, 5), 0, 0, 9, 9, 1, 0xFFFFFFFF);
        Assert.NotEqual(0u, px[0]);
        Assert.NotEqual(0u, px[4 * 10 + 4]);
        Assert.Equal(0u, px[9 * 10 + 9]);
    }

    [Fact]
    public void Round_rect_corners_are_transparent_and_the_middle_is_filled()
    {
        var px = new uint[20 * 20];
        PerfRaster.FillRoundRect(px, 20, new PerfRect(0, 0, 20, 20), 6, PerfRaster.Plate);
        Assert.Equal(0u, px[0]);
        Assert.Equal(0x73000000u, px[10 * 20 + 10]);
    }

    // A 6x6 glyph block, outlined the way the window draws text, read over pure white and pure black.
    [Theory]
    [InlineData(PerfRaster.Value)]
    [InlineData(PerfRaster.Warn)]
    [InlineData(PerfRaster.Critical)]
    [InlineData(PerfRaster.Label)]
    public void Outlined_text_reads_over_white_and_black(uint fill)
    {
        const int size = 12;
        var px = new uint[size * size];
        var clip = new PerfRect(0, 0, size, size);
        var glyph = Enumerable.Repeat((byte)255, 36).ToArray();
        var outline = PerfRaster.Dilate(glyph, 6, 6, 1);
        PerfRaster.BlendMask(px, size, clip, 2, 2, outline, 8, 8, PerfRaster.Outline);
        PerfRaster.BlendMask(px, size, clip, 3, 3, glyph, 6, 6, fill);
        var inside = px[5 * size + 5];
        var ring = px[2 * size + 5];
        foreach (var background in new[] { White, Black })
        {
            var fillSeen = PerfRaster.Composite(inside, background);
            var ringSeen = PerfRaster.Composite(ring, background);
            var bgSeen = background;
            // The dark ring separates the bright fill from any background: strong contrast on both sides of it.
            Assert.True(PerfRaster.Contrast(fillSeen, ringSeen) >= 7, $"fill vs outline over {background}");
            Assert.True(PerfRaster.Contrast(ringSeen, bgSeen) >= 7 || PerfRaster.Contrast(fillSeen, bgSeen) >= 7,
                $"glyph vs background over {background}");
        }
    }

    [Fact]
    public void Composite_of_transparent_is_the_background()
    {
        Assert.Equal((10, 20, 30), PerfRaster.Composite(0, (10, 20, 30)));
    }
}

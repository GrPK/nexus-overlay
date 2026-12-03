using System.Text.Json;
using Nexus.Overlay;
using Nexus.Overlay.PerfOverlay;
using Xunit;

namespace Nexus.Overlay.Tests;

public class PerfOverlayModelTests
{
    private static PerfFeed Feed() => new()
    {
        Game = true,
        Gpu = new PerfDevice { TempC = 41, LoadPct = 0, ClockMhz = 2550, PowerW = 52.94 },
        Cpu = new PerfDevice { TempC = 96, TempLevel = "critical", LoadPct = 83.4, ClockMhz = 4800, PowerW = 120.2 },
        Ram = new PerfRam { UsedMb = 9670, Level = "warn" },
        Fps = new PerfFps { Fps = 180.4, FrameMs = 5.54, Low1Fps = 142.2, AvgFps = 165, MedianMs = 5.5, FrameTimesMs = new[] { 5.5f, 5.6f } },
    };

    [Fact]
    public void State_block_parses_and_normalizes()
    {
        const string json = """
            {"perfOverlay":{"enabled":true,"corner":"bottom-right","displayId":"MON-1",
             "scalePercent":900,"showGpu":false,"showClock":false,"plate":true,"hideFromCapture":true}}
            """;
        var state = JsonSerializer.Deserialize(json, ApiJson.Default.OverlayState)!;
        var c = PerfOverlayConfig.From(state.PerfOverlay);
        Assert.True(c.Enabled);
        Assert.Equal(PerfCorner.BottomRight, c.Corner);
        Assert.Equal("MON-1", c.DisplayId);
        Assert.Equal(PerfOverlayConfig.MaxScalePercent, c.ScalePercent);
        Assert.False(c.ShowGpu);
        Assert.True(c.ShowCpu);
        Assert.False(c.ShowClock);
        Assert.True(c.Plate);
        Assert.True(c.HideFromCapture);
    }

    [Fact]
    public void An_older_service_without_the_block_leaves_the_overlay_off()
    {
        var state = JsonSerializer.Deserialize("{}", ApiJson.Default.OverlayState)!;
        Assert.Null(state.PerfOverlay);
        var c = PerfOverlayConfig.From(state.PerfOverlay);
        Assert.False(c.Enabled);
        Assert.Equal(PerfCorner.TopLeft, c.Corner);
    }

    [Fact]
    public void Feed_parses()
    {
        const string json = """
            {"game":true,"gpu":{"tempC":41,"tempLevel":"ok","loadPct":0,"clockMhz":2550,"powerW":52.9},
             "cpu":null,"ram":{"usedMb":9670,"level":"ok"},
             "fps":{"fps":180,"frameMs":5.55,"avgFps":165.2,"low1Fps":142.1,"medianMs":5.5,"api":null,"frameTimesMs":[5.5,6.1]}}
            """;
        var feed = JsonSerializer.Deserialize(json, ApiJson.Default.PerfFeed)!;
        Assert.True(feed.Game);
        Assert.Equal(2550, feed.Gpu!.ClockMhz);
        Assert.Null(feed.Cpu);
        Assert.Equal(new[] { 5.5f, 6.1f }, feed.Fps!.FrameTimesMs);
    }

    [Fact]
    public void Rows_follow_the_declarative_order_with_formatted_values_and_levels()
    {
        var frame = PerfOverlayRows.Build(new PerfOverlayConfig { Enabled = true }, Feed());
        Assert.Equal(new[] { PerfRow.Gpu, PerfRow.Cpu, PerfRow.Ram, PerfRow.Fps, PerfRow.Frametime }, frame.Rows.Select(r => r.Row));
        Assert.Equal(new[] { "41", "0", "2550", "52.9" }, frame.Rows[0].Cells.Select(c => c.Text));
        Assert.Equal(new[] { "°C", "%", "MHz", "W" }, frame.Rows[0].Cells.Select(c => c.Unit));
        Assert.Equal(new[] { "96", "83", "4800", "120" }, frame.Rows[1].Cells.Select(c => c.Text));
        Assert.Equal(PerfLevel.Critical, frame.Rows[1].Cells[0].Level);
        Assert.Equal(PerfLevel.Ok, frame.Rows[1].Cells[1].Level);
        Assert.Equal("9670", frame.Rows[2].Cells[0].Text);
        Assert.Equal(PerfLevel.Warn, frame.Rows[2].Cells[0].Level);
        Assert.Equal(new[] { "180", "142", "165" }, frame.Rows[3].Cells.Select(c => c.Text));
        Assert.Equal("5.5", frame.Rows[4].Cells[0].Text);
        Assert.Equal(new[] { 5.5f, 5.6f }, frame.FrameTimesMs);
        Assert.Equal(5.5, frame.MedianMs);
    }

    [Fact]
    public void Turned_off_rows_and_details_are_left_out()
    {
        var c = new PerfOverlayConfig { Enabled = true, ShowCpu = false, ShowRam = false, ShowFrametime = false, ShowClock = false, ShowPower = false };
        var frame = PerfOverlayRows.Build(c, Feed());
        Assert.Equal(new[] { PerfRow.Gpu, PerfRow.Fps }, frame.Rows.Select(r => r.Row));
        Assert.Equal(new[] { "41", "0", "", "" }, frame.Rows[0].Cells.Select(c => c.Text));
        Assert.Empty(frame.FrameTimesMs);
    }

    [Fact]
    public void Rows_without_data_are_left_out()
    {
        var feed = Feed();
        feed.Cpu = null;
        feed.Fps = null;
        var frame = PerfOverlayRows.Build(new PerfOverlayConfig { Enabled = true }, feed);
        Assert.Equal(new[] { PerfRow.Gpu, PerfRow.Ram }, frame.Rows.Select(r => r.Row));
        Assert.Empty(PerfOverlayRows.Build(new PerfOverlayConfig { Enabled = true }, null).Rows);
    }

    [Fact]
    public void Every_row_kind_has_one_spec()
    {
        Assert.Equal(Enum.GetValues<PerfRow>(), PerfOverlayRows.All.Select(s => s.Row));
    }

    [Theory]
    [InlineData(52.94, "52.9")]
    [InlineData(99.94, "99.9")]
    [InlineData(99.96, "100")]
    [InlineData(452.4, "452")]
    [InlineData(0, "0.0")]
    [InlineData(-3, "0.0")]
    public void Tenths_keep_four_glyphs(double value, string expected) => Assert.Equal(expected, PerfFormat.Tenths(value));

    [Fact]
    public void Missing_or_non_finite_readings_format_empty()
    {
        Assert.Equal("", PerfFormat.Whole(null));
        Assert.Equal("", PerfFormat.Whole(double.NaN));
        Assert.Equal("", PerfFormat.Tenths(double.PositiveInfinity));
        Assert.Equal("100", PerfFormat.Percent(104));
        Assert.Equal("181", PerfFormat.Whole(180.5));
    }

    [Fact]
    public void Signature_changes_with_text_and_level_only()
    {
        var a = new PerfRowView(PerfRow.Cpu, "CPU", new[] { new PerfCell("61", "°C", "100", PerfLevel.Ok) });
        var same = new PerfRowView(PerfRow.Cpu, "CPU", new[] { new PerfCell("61", "°C", "100", PerfLevel.Ok) });
        var hotter = new PerfRowView(PerfRow.Cpu, "CPU", new[] { new PerfCell("61", "°C", "100", PerfLevel.Warn) });
        Assert.Equal(a.Signature, same.Signature);
        Assert.NotEqual(a.Signature, hotter.Signature);
    }
}

public class PerfVisibilityTests
{
    private static readonly PerfOverlayConfig On = new() { Enabled = true };

    [Fact]
    public void Off_never_shows()
    {
        Assert.False(PerfVisibility.Visible(new PerfOverlayConfig(), hasFeed: true, shown: true, feedMisses: 0));
    }

    [Fact]
    public void On_with_a_feed_shows_without_a_game_in_front()
    {
        Assert.True(PerfVisibility.Visible(On, hasFeed: true, shown: false, feedMisses: 0));
    }

    [Fact]
    public void A_missed_poll_keeps_the_last_frame_up()
    {
        Assert.True(PerfVisibility.Visible(On, hasFeed: false, shown: true, feedMisses: PerfVisibility.MaxFeedMisses - 1));
    }

    [Fact]
    public void A_service_that_stays_gone_hides_it()
    {
        Assert.False(PerfVisibility.Visible(On, hasFeed: false, shown: true, feedMisses: PerfVisibility.MaxFeedMisses));
    }

    [Fact]
    public void Nothing_to_draw_before_the_first_feed()
    {
        Assert.False(PerfVisibility.Visible(On, hasFeed: false, shown: false, feedMisses: 1));
    }
}

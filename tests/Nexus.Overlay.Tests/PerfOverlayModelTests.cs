using System.Text.Json;
using Nexus.Overlay;
using Nexus.Overlay.PerfOverlay;
using Xunit;

namespace Nexus.Overlay.Tests;

public class PerfOverlayModelTests
{
    private static PerfOverlayConfig Config(params (string Id, string Show)[] items) => PerfOverlayConfig.From(new PerfOverlayState
    {
        Enabled = true,
        Items = items.Select(i => PerfTestData.Item(i.Id + ":" + i.Show)).ToList(),
    });

    [Fact]
    public void State_block_parses_and_normalizes()
    {
        const string json = """
            {"perfOverlay":{"enabled":true,"displayId":"MON-1","hideFromCapture":true,"corner":"bottom-center",
             "offsetX":900,"offsetY":12,"scalePercent":900,"layout":"strip","valueColor":"#112233","labelColor":"nope",
             "outline":false,"plateOpacity":70,"thresholdColors":false,"graphSize":"large",
             "items":[{"id":"gpu.load","label":"GPU","metric":"gpu.load","show":"bar","color":"#00FF00","unit":"%","subLabel":"LOAD","format":"percent","template":"100"},
                      {"id":"gpu.load","label":"GPU","metric":"gpu.load","show":"number"},
                      {"id":"pump","label":"PUMP","show":"number","unit":"RPM","subLabel":"FAN","prefix":"","format":"tenths","template":"99.9"}]}}
            """;
        var state = JsonSerializer.Deserialize(json, ApiJson.Default.OverlayState)!;
        var c = PerfOverlayConfig.From(state.PerfOverlay);
        Assert.True(c.Enabled);
        Assert.Equal(PerfCorner.BottomCenter, c.Corner);
        Assert.Equal("MON-1", c.DisplayId);
        Assert.True(c.HideFromCapture);
        Assert.Equal(PerfOverlayConfig.MaxOffsetPercent, c.OffsetX);
        Assert.Equal(12, c.OffsetY);
        Assert.Equal(PerfOverlayConfig.MaxScalePercent, c.ScalePercent);
        Assert.Equal(PerfLayoutKind.Strip, c.Layout);
        Assert.Equal(0xFF112233u, c.ValueColor);
        Assert.Equal(PerfOverlayConfig.DefaultLabelColor, c.LabelColor);
        Assert.False(c.Outline);
        Assert.True(c.Plate);
        Assert.Equal(70, c.PlateOpacity);
        Assert.False(c.ThresholdColors);
        Assert.Equal(PerfGraphSize.Large, c.GraphSize);
        Assert.Equal(2, c.Items.Length);
        Assert.Equal(PerfShow.Bar, c.Items[0].Show);
        Assert.Equal(0xFF00FF00u, c.Items[0].Color);
        var gpu = c.Items[0].Metric;
        Assert.Equal(("GPU", "%", "100", PerfValueFormat.Percent, "LOAD"), (gpu.Label, gpu.Unit, gpu.Template, gpu.Format, gpu.SubLabel));
        var pump = c.Items[1].Metric;
        Assert.Equal("", pump.Id);
        Assert.Equal(("PUMP", "RPM", PerfValueFormat.Tenths), (pump.Label, pump.Unit, pump.Format));
        Assert.False(pump.IsFrametime || pump.IsCores || pump.IsClock);
    }

    [Fact]
    public void A_zero_opacity_means_no_plate_and_the_plate_color_is_fixed()
    {
        var none = PerfOverlayConfig.From(new PerfOverlayState { PlateOpacity = 0 });
        Assert.False(none.Plate);
        Assert.True(PerfOverlayConfig.From(new PerfOverlayState { PlateOpacity = 1 }).Plate);
        Assert.Equal(0xFF000000u, PerfOverlayConfig.PlateColor);
        Assert.Equal(0, PerfOverlayConfig.From(new PerfOverlayState()).PlateOpacity);
    }

    [Fact]
    public void An_older_service_without_the_block_leaves_the_overlay_off()
    {
        var state = JsonSerializer.Deserialize("{}", ApiJson.Default.OverlayState)!;
        Assert.Null(state.PerfOverlay);
        var c = PerfOverlayConfig.From(state.PerfOverlay);
        Assert.False(c.Enabled);
        Assert.Equal(PerfCorner.TopLeft, c.Corner);
        Assert.Empty(c.Items);
    }

    [Fact]
    public void Configs_compare_by_value_including_their_items()
    {
        Assert.Equal(Config(("fps", "number")), Config(("fps", "number")));
        Assert.NotEqual(Config(("fps", "number")), Config(("fps.avg", "number")));
        Assert.NotEqual(Config(("gpu.load", "number")), Config(("gpu.load", "bar")));
        Assert.True(Config(("fps", "number")).SameLook(Config(("fps", "number")) with { Corner = PerfCorner.BottomRight, OffsetX = 40, DisplayId = "x", HideFromCapture = true }));
        Assert.False(Config(("fps", "number")).SameLook(Config(("fps", "number")) with { PlateOpacity = 60 }));
    }

    [Fact]
    public void Feed_parses_and_finds_readings_by_id()
    {
        const string json = """
            {"game":true,"presenting":true,
             "items":[{"id":"gpu.temp","v":41,"level":"warn"},{"id":"cpu.cores","v":30,"cores":[10,50]},{"id":"frametime","v":7.1,"peak":22.4},{"id":"gpu.vram","v":6000,"total":16384}],
             "medianMs":5.8}
            """;
        var feed = JsonSerializer.Deserialize(json, ApiJson.Default.PerfFeed)!;
        Assert.True(feed.Game && feed.Presenting);
        Assert.Equal("warn", feed.Find("gpu.temp")!.Level);
        Assert.Equal(new[] { 10.0, 50.0 }, feed.Find("cpu.cores")!.Cores);
        Assert.Equal(16384, feed.Find("gpu.vram")!.Total);
        Assert.Null(feed.Find("fps"));
        Assert.Equal(5.8, feed.MedianMs);
    }

    [Theory]
    [InlineData(52.94, "52.9")]
    [InlineData(99.94, "99.9")]
    [InlineData(99.96, "100")]
    [InlineData(452.4, "452")]
    [InlineData(0, "0.0")]
    [InlineData(-3, "0.0")]
    public void Tenths_keep_four_glyphs(double value, string expected)
    {
        Span<char> buffer = stackalloc char[PerfFormat.MaxChars];
        Assert.Equal(expected, new string(buffer[..PerfFormat.Tenths(value, buffer)]));
    }

    [Theory]
    [InlineData(180.5, "181")]
    [InlineData(0.4, "0")]
    [InlineData(-5, "0")]
    [InlineData(9670, "9670")]
    public void Whole_rounds_away_from_zero_and_never_goes_negative(double value, string expected)
    {
        Span<char> buffer = stackalloc char[PerfFormat.MaxChars];
        Assert.Equal(expected, new string(buffer[..PerfFormat.Whole(value, buffer)]));
    }

    [Fact]
    public void Non_finite_readings_format_empty_and_percent_clamps()
    {
        Span<char> buffer = stackalloc char[PerfFormat.MaxChars];
        Assert.Equal(0, PerfFormat.Whole(double.NaN, buffer));
        Assert.Equal(0, PerfFormat.Tenths(double.PositiveInfinity, buffer));
        Assert.Equal("100", new string(buffer[..PerfFormat.Write(PerfValueFormat.Percent, 104, buffer)]));
    }

    [Fact]
    public void Time_is_hours_and_minutes()
    {
        Span<char> buffer = stackalloc char[PerfFormat.MaxChars];
        Assert.Equal("07:05", new string(buffer[..PerfFormat.FixedTime(new DateTime(2026, 1, 1, 7, 5, 59), buffer)]));
    }

    [Theory]
    [InlineData("hundredths", 1.256, "1.26")]
    [InlineData("hundredths", 12.34, "12.3")]
    [InlineData("hundredths", 123.4, "123")]
    [InlineData("hundredths", 0, "0.00")]
    [InlineData("percent", 63.4, "63")]
    public void Formats_write_the_expected_text(string name, double value, string expected)
    {
        var format = Enum.Parse<PerfValueFormat>(name, ignoreCase: true);
        Span<char> buffer = stackalloc char[PerfFormat.MaxChars];
        Assert.Equal(expected, new string(buffer[..PerfFormat.Write(format, value, buffer)]));
    }

    [Fact]
    public void Labels_and_units_are_read_from_the_config_not_a_built_in_table()
    {
        var c = PerfOverlayConfig.From(new PerfOverlayState
        {
            Items = new List<PerfItemState> { new() { Id = "x", Label = "ÄÖ→☃", Unit = "µV", SubLabel = "ΔT", Show = "graph", Format = "tenths", Template = "99.9" } },
        });
        var m = c.Items[0].Metric;
        Assert.Equal(("ÄÖ→☃", "µV", "ΔT"), (m.Label, m.Unit, m.SubLabel));
    }

    // ---- runtime

    private static PerfItemConfig Item(string id, PerfShow show = PerfShow.Number) =>
        PerfOverlayConfig.From(new PerfOverlayState { Items = new List<PerfItemState> { PerfTestData.Item(id + ":" + show.ToString().ToLowerInvariant()) } }).Items[0];

    private static PerfFeed Feed(params PerfReading[] readings) => new() { Items = readings.ToList() };

    private static readonly DateTime Now = new(2026, 1, 1, 12, 0, 0);

    [Fact]
    public void An_unchanged_reading_does_not_ask_for_a_repaint()
    {
        var rt = new PerfItemRuntime();
        var item = Item("gpu.temp");
        var feed = Feed(new PerfReading { Id = "gpu.temp", V = 41.2 });
        Assert.True(rt.Apply(item, feed.Find("gpu.temp"), feed, Now));
        rt.MarkDrawn();
        Assert.False(rt.Apply(item, feed.Find("gpu.temp"), feed, Now));
        Assert.False(rt.Changed);
        Assert.Equal("41", rt.Text.ToString());
    }

    [Fact]
    public void A_new_text_or_level_asks_for_a_repaint()
    {
        var rt = new PerfItemRuntime();
        var item = Item("cpu.temp");
        rt.Apply(item, new PerfReading { Id = "cpu.temp", V = 70 }, null, Now);
        rt.MarkDrawn();
        Assert.False(rt.Apply(item, new PerfReading { Id = "cpu.temp", V = 70.4 }, null, Now));
        Assert.True(rt.Apply(item, new PerfReading { Id = "cpu.temp", V = 71 }, null, Now));
        rt.MarkDrawn();
        Assert.True(rt.Apply(item, new PerfReading { Id = "cpu.temp", V = 71, Level = "critical" }, null, Now));
        Assert.Equal(PerfLevel.Critical, rt.Level);
    }

    [Fact]
    public void A_missing_reading_is_absent_and_flips_presence_once()
    {
        var rt = new PerfItemRuntime();
        var item = Item("gpu.fan");
        Assert.False(rt.Apply(item, null, null, Now));
        Assert.False(rt.Present);
        rt.Apply(item, new PerfReading { Id = "gpu.fan", V = 1400 }, null, Now);
        Assert.True(rt.Present);
        Assert.True(rt.Apply(item, null, null, Now));
        Assert.False(rt.Present);
    }

    [Fact]
    public void The_clock_is_always_present_and_changes_by_the_minute()
    {
        var rt = new PerfItemRuntime();
        var item = Item("system.time");
        Assert.True(rt.Apply(item, null, null, Now));
        rt.MarkDrawn();
        Assert.False(rt.Apply(item, null, null, Now.AddSeconds(30)));
        Assert.True(rt.Apply(item, null, null, Now.AddMinutes(1)));
        Assert.Equal("12:01", rt.Text.ToString());
    }

    [Fact]
    public void The_clock_uses_the_installed_formatter_and_reformats_only_when_the_minute_changes()
    {
        var calls = 0;
        PerfFormat.SystemTime = (t, dest) => { calls++; "9:05 PM".AsSpan().CopyTo(dest); return 7; };
        try
        {
            var rt = new PerfItemRuntime();
            var item = Item("system.time");
            rt.Apply(item, null, null, Now);
            rt.Apply(item, null, null, Now.AddSeconds(20));
            rt.Apply(item, null, null, Now.AddSeconds(40));
            Assert.Equal(1, calls);
            Assert.Equal("9:05 PM", rt.Text.ToString());
            rt.Apply(item, null, null, Now.AddMinutes(1));
            Assert.Equal(2, calls);
        }
        finally
        {
            PerfFormat.SystemTime = null;
        }
    }

    [Fact]
    public void A_bar_fills_by_its_capacity_or_a_hundred()
    {
        var vram = new PerfItemRuntime();
        vram.Apply(Item("gpu.vram", PerfShow.Bar), new PerfReading { Id = "gpu.vram", V = 4096, Total = 16384 }, null, Now);
        Assert.Equal(0.25f, vram.Fill);
        var load = new PerfItemRuntime();
        load.Apply(Item("gpu.load", PerfShow.Bar), new PerfReading { Id = "gpu.load", V = 50 }, null, Now);
        Assert.Equal(0.5f, load.Fill);
    }

    [Fact]
    public void Core_loads_are_kept_and_a_count_change_repaints()
    {
        var rt = new PerfItemRuntime();
        var item = Item("cpu.cores", PerfShow.Bar);
        rt.Apply(item, new PerfReading { Id = "cpu.cores", V = 30, Cores = new[] { 10.0, 50.0 } }, null, Now);
        rt.MarkDrawn();
        Assert.Equal(2, rt.CoreCount);
        Assert.False(rt.Apply(item, new PerfReading { Id = "cpu.cores", V = 30, Cores = new[] { 10.2, 50.1 } }, null, Now));
        Assert.True(rt.Apply(item, new PerfReading { Id = "cpu.cores", V = 30, Cores = new[] { 10.0, 50.0, 5.0 } }, null, Now));
    }

    [Fact]
    public void A_history_graph_keeps_sixty_samples_and_repaints_every_tick()
    {
        var rt = new PerfItemRuntime();
        var item = Item("gpu.power", PerfShow.Graph);
        for (var i = 0; i < PerfItemRuntime.HistorySize + 5; i++)
        {
            rt.MarkDrawn();
            Assert.True(rt.Apply(item, new PerfReading { Id = "gpu.power", V = i }, null, Now));
        }
        Assert.Equal(PerfItemRuntime.HistorySize, rt.HistoryCount);
        Assert.Equal(5, rt.History(0));
        Assert.Equal(PerfItemRuntime.HistorySize + 4, rt.History(PerfItemRuntime.HistorySize - 1));
    }

    [Fact]
    public void The_frame_time_graph_takes_one_point_per_tick_the_worst_frame_of_the_second_while_the_readout_stays_the_average()
    {
        var rt = new PerfItemRuntime();
        var item = Item("frametime", PerfShow.Graph);
        var feed = new PerfFeed { MedianMs = 5.5, Items = { new PerfReading { Id = "frametime", V = 6.9, Peak = 7.4 } } };
        rt.Apply(item, feed.Find("frametime"), feed, Now);
        Assert.Equal(1, rt.HistoryCount);
        Assert.Equal(7.4f, rt.History(0));
        Assert.Equal("6.9", rt.Text.ToString());
        Assert.Equal(5.5f, rt.FrameMedian);
        rt.MarkDrawn();
        feed.Items[0].Peak = 31;
        Assert.True(rt.Apply(item, feed.Find("frametime"), feed, Now));
        Assert.Equal(2, rt.HistoryCount);
        Assert.Equal(31f, rt.History(1));
    }

    [Theory]
    [InlineData(60)]
    [InlineData(240)]
    public void The_graph_advances_one_point_per_tick_at_any_frame_rate_and_keeps_sixty_seconds(int fps)
    {
        var rt = new PerfItemRuntime();
        var item = Item("frametime", PerfShow.Graph);
        for (var tick = 0; tick < 75; tick++)
        {
            var feed = new PerfFeed { Items = { new PerfReading { Id = "frametime", V = 1000.0 / fps, Peak = tick == 70 ? 150 : 1000.0 / fps * 1.1 } } };
            rt.Apply(item, feed.Find("frametime"), feed, Now);
        }
        Assert.Equal(PerfItemRuntime.HistorySize, rt.HistoryCount);
        // The stutter sat at tick 70, so it is the 5th newest of 75, whatever the frame rate.
        Assert.Equal(150f, rt.History(PerfItemRuntime.HistorySize - 1 - 4));
    }

    [Fact]
    public void A_frame_time_graph_without_a_peak_falls_back_to_the_current_value()
    {
        var rt = new PerfItemRuntime();
        var item = Item("frametime", PerfShow.Graph);
        var feed = new PerfFeed { Items = { new PerfReading { Id = "frametime", V = 8 } } };
        rt.Apply(item, feed.Find("frametime"), feed, Now);
        Assert.Equal(8f, rt.History(0));
    }

    [Fact]
    public void While_editing_an_item_without_a_reading_is_a_placeholder_and_real_values_take_the_normal_dirty_path()
    {
        var rt = new PerfItemRuntime();
        var item = Item("gpu.fan");
        Assert.True(rt.Apply(item, null, null, Now, editing: true));
        Assert.True(rt.Present);
        Assert.True(rt.IsPlaceholder);
        Assert.Equal("--", rt.Text.ToString());
        rt.MarkDrawn();
        Assert.False(rt.Apply(item, null, null, Now, editing: true));
        Assert.True(rt.Apply(item, new PerfReading { Id = "gpu.fan", V = 1400 }, null, Now, editing: true));
        Assert.False(rt.IsPlaceholder);
        Assert.Equal("1400", rt.Text.ToString());
        rt.MarkDrawn();
        Assert.True(rt.Apply(item, null, null, Now, editing: true));
        Assert.True(rt.IsPlaceholder);
    }

    [Fact]
    public void A_graph_whose_sensor_drops_out_while_editing_shows_an_empty_baseline_not_its_old_trace()
    {
        var rt = new PerfItemRuntime();
        var item = Item("gpu.power", PerfShow.Graph);
        for (var i = 0; i < 5; i++) rt.Apply(item, new PerfReading { Id = "gpu.power", V = 100 + i }, null, Now, editing: true);
        Assert.Equal(5, rt.HistoryCount);
        rt.MarkDrawn();
        Assert.True(rt.Apply(item, null, null, Now, editing: true));
        Assert.True(rt.IsPlaceholder);
        Assert.Equal(0, rt.HistoryCount);
        rt.Apply(item, new PerfReading { Id = "gpu.power", V = 50 }, null, Now, editing: true);
        Assert.Equal(1, rt.HistoryCount);

        var frames = new PerfItemRuntime();
        var frameItem = Item("frametime", PerfShow.Graph);
        var feed = new PerfFeed { Items = { new PerfReading { Id = "frametime", V = 6, Peak = 9 } } };
        frames.Apply(frameItem, feed.Find("frametime"), feed, Now, editing: true);
        Assert.Equal(1, frames.HistoryCount);
        var idle = new PerfFeed();
        frames.Apply(frameItem, null, idle, Now, editing: true);
        Assert.Equal(0, frames.HistoryCount);
    }

    [Fact]
    public void Outside_editing_a_missing_reading_stays_absent()
    {
        var rt = new PerfItemRuntime();
        rt.Apply(Item("gpu.fan"), null, null, Now, editing: false);
        Assert.False(rt.Present);
        Assert.False(rt.IsPlaceholder);
    }

    [Fact]
    public void Placeholder_bars_are_empty_and_placeholder_cores_hold_a_fixed_count()
    {
        var bar = new PerfItemRuntime();
        bar.Apply(Item("gpu.load", PerfShow.Bar), null, null, Now, editing: true);
        Assert.Equal(0f, bar.Fill);
        var cores = new PerfItemRuntime();
        cores.Apply(Item("cpu.cores", PerfShow.Bar), null, null, Now, editing: true);
        Assert.Equal(PerfItemRuntime.PlaceholderCores, cores.CoreCount);
        Assert.True(cores.Cores.ToArray().All(c => c == 0));
    }

    [Fact]
    public void The_editing_flag_parses_changes_equality_but_not_the_compiled_look()
    {
        var on = JsonSerializer.Deserialize("""{"perfOverlay":{"enabled":true,"editing":true,"items":[{"id":"fps","show":"number"}]}}""", ApiJson.Default.OverlayState)!;
        var editing = PerfOverlayConfig.From(on.PerfOverlay);
        Assert.True(editing.Editing);
        var plain = editing with { Editing = false };
        Assert.NotEqual(editing, plain);
        Assert.True(editing.SameLook(plain));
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

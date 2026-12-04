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

    private static PerfOverlayConfig Config(string layout, params string[] specs) => PerfOverlayConfig.From(new PerfOverlayState
    {
        Enabled = true,
        Layout = layout,
        Items = specs.Select(PerfTestData.Item).ToList(),
    });

    private static PerfCompiledLayout Compile(PerfOverlayConfig c, double scale = 1, int cores = 0, bool[]? present = null, bool[]? widen = null) =>
        PerfOverlayLayout.Compile(c, present ?? Enumerable.Repeat(true, c.Items.Length).ToArray(), widen ?? new bool[c.Items.Length], cores, scale, Measure, Metrics);

    private static PerfSlot Slot(PerfCompiledLayout l, int item) => l.Slots.Single(s => s.ItemIndex == item);

    private static readonly string[] Standard =
    {
        "gpu.load", "gpu.temp", "gpu.clock", "gpu.power", "cpu.load", "cpu.temp", "cpu.clock", "cpu.power",
        "ram.used", "fps", "fps.low1", "fps.avg", "frametime:graph",
    };

    [Fact]
    public void Stacked_groups_consecutive_items_of_a_group_onto_one_line_and_labels_it_once()
    {
        var layout = Compile(Config("stacked", Standard));
        var labels = layout.Statics.Where(s => s.Kind == PerfStaticKind.Text).Select(s => s.Text).ToArray();
        Assert.Equal(new[] { "GPU", "CPU", "RAM", "FPS" }, labels);
        Assert.Equal(PerfShape.FrameGraph, Slot(layout, 12).Shape);
        Assert.Equal(13, layout.Slots.Length);
    }

    [Fact]
    public void Gpu_and_cpu_lines_share_column_positions_by_metric()
    {
        var layout = Compile(Config("stacked", Standard));
        for (var k = 0; k < 4; k++)
        {
            Assert.Equal(Slot(layout, k).ValueRight, Slot(layout, 4 + k).ValueRight);
            Assert.Equal(Slot(layout, k).UnitLeft, Slot(layout, 4 + k).UnitLeft);
        }
        Assert.True(Slot(layout, 1).ValueRight > Slot(layout, 0).UnitLeft);
        Assert.True(Slot(layout, 4).ValueTop > Slot(layout, 0).ValueTop);
    }

    [Fact]
    public void Number_items_wrap_after_four_cells_and_every_line_starts_at_the_cells_column()
    {
        var layout = Compile(Config("stacked", "gpu.temp", "gpu.hotspot", "gpu.memtemp", "gpu.clock", "gpu.power", "gpu.fan", "cpu.temp", "cpu.clock"));
        Assert.Equal(Slot(layout, 0).ValueTop, Slot(layout, 3).ValueTop);
        Assert.True(Slot(layout, 4).ValueTop > Slot(layout, 3).ValueTop);
        Assert.Equal(Slot(layout, 4).ValueTop, Slot(layout, 5).ValueTop);
        Assert.Equal(Slot(layout, 0).ValueRight, Slot(layout, 4).ValueRight);
        Assert.Equal(Slot(layout, 1).ValueRight, Slot(layout, 5).ValueRight);
        Assert.Equal(Slot(layout, 0).ValueRight, Slot(layout, 6).ValueRight);
        Assert.Equal(Slot(layout, 1).ValueRight, Slot(layout, 7).ValueRight);
        Assert.Single(layout.Statics.Where(s => s.Text == "GPU"));
    }

    [Fact]
    public void Bar_and_graph_lines_use_sub_labels_and_one_track_column_and_do_not_move_number_columns()
    {
        var numbersOnly = Compile(Config("stacked", "gpu.temp", "gpu.clock"));
        var withBars = Compile(Config("stacked", "gpu.load:bar", "gpu.temp", "gpu.clock", "gpu.vram:bar", "cpu.temp:graph"));
        var subs = withBars.Statics.Where(s => s.Font == PerfFont.Unit).Select(s => s.Text).ToArray();
        Assert.Equal(new[] { "LOAD", "VRAM", "TEMP" }, subs);
        Assert.Equal(Slot(withBars, 0).ShapeRect.Left, Slot(withBars, 3).ShapeRect.Left);
        Assert.Equal(Slot(withBars, 0).ShapeRect.Left, Slot(withBars, 4).ShapeRect.Left);
        Assert.Equal(Slot(withBars, 0).ShapeRect.Width, Slot(withBars, 3).ShapeRect.Width);
        Assert.Equal(Slot(withBars, 0).ValueRight, Slot(withBars, 3).ValueRight);
        Assert.Equal(Slot(withBars, 0).ShapeRect.Left, Slot(withBars, 1).ValueRight);
        Assert.Empty(numbersOnly.Statics.Where(s => s.Font == PerfFont.Unit));
    }

    [Fact]
    public void With_sub_labels_values_tracks_and_graphs_share_one_left_edge()
    {
        var layout = Compile(Config("stacked", "gpu.load:bar", "gpu.temp", "gpu.clock", "cpu.cores:bar", "fps", "frametime:graph", "system.time"));
        var trackLeft = Slot(layout, 0).ShapeRect.Left;
        Assert.Equal(trackLeft, Slot(layout, 3).ShapeRect.Left);
        Assert.Equal(trackLeft, Slot(layout, 5).ShapeRect.Left);
        Assert.All(new[] { 1, 4, 6 }, i =>
        {
            Assert.True(Slot(layout, i).LeftAligned);
            Assert.Equal(trackLeft, Slot(layout, i).ValueRight);
        });
    }

    [Fact]
    public void Without_sub_labels_number_lines_stay_at_the_cells_column()
    {
        var layout = Compile(Config("stacked", "gpu.temp", "fps", "frametime:graph"));
        Assert.Empty(layout.Statics.Where(s => s.Font == PerfFont.Unit));
        Assert.Equal(Slot(layout, 0).ValueRight - 30, Slot(layout, 1).ValueRight - 30);
    }

    [Fact]
    public void Readouts_hug_their_track_and_a_frame_graph_has_the_bar_track_width()
    {
        var layout = Compile(Config("stacked", "gpu.load:bar", "gpu.vram:bar", "frametime:graph"));
        foreach (var slot in layout.Slots)
        {
            Assert.True(slot.LeftAligned);
            Assert.Equal(slot.ShapeRect.Right + 9, slot.ValueRight);
        }
        Assert.Equal(Slot(layout, 0).ShapeRect.Width, Slot(layout, 2).ShapeRect.Width);
        Assert.Equal(Slot(layout, 0).ShapeRect.Width, layout.FrameGraphWidth);
    }

    [Fact]
    public void In_sub_labeled_configs_a_prefix_hugs_its_own_value_and_the_cell_gap_precedes_it()
    {
        var layout = Compile(Config("stacked", "gpu.load:bar", "gpu.temp", "gpu.hotspot", "gpu.memtemp", "gpu.clock"));
        var hot = layout.Statics.Single(s => s.Text == "HOT");
        var mem = layout.Statics.Single(s => s.Text == "MEM");
        var gap = Slot(layout, 2).ValueRight - (hot.X + Measure(PerfFont.Unit, "HOT"));
        Assert.True(gap > 0 && gap < 9);
        Assert.Equal(gap, Slot(layout, 3).ValueRight - (mem.X + Measure(PerfFont.Unit, "MEM")));
        // The full cell gap sits between the previous cell's end and the prefix.
        var previousEnd = Slot(layout, 1).ValueRight + 30 + 1 + 12;
        Assert.Equal(9, hot.X - previousEnd);
    }

    [Fact]
    public void Hotspot_and_memory_temperatures_carry_a_prefix_and_a_plain_unit()
    {
        var layout = Compile(Config("stacked", "gpu.temp", "gpu.hotspot", "gpu.memtemp", "gpu.clock"));
        var prefixes = layout.Statics.Where(s => s.Kind == PerfStaticKind.Text && s.Font == PerfFont.Unit).Select(s => s.Text).ToArray();
        Assert.Equal(new[] { "HOT", "MEM" }, prefixes);
        Assert.Equal("°C", Slot(layout, 1).Unit);
        Assert.Equal("°C", Slot(layout, 2).Unit);
        var hot = layout.Statics.Single(s => s.Text == "HOT");
        Assert.True(hot.X + Measure(PerfFont.Unit, "HOT") < Slot(layout, 1).ValueRight);
    }

    [Fact]
    public void The_clock_sits_on_its_own_unlabeled_line_at_the_cells_column()
    {
        var layout = Compile(Config("stacked", "gpu.temp", "cpu.cores:bar", "system.time"));
        var time = Slot(layout, 2);
        Assert.Equal(["GPU", "CPU"], layout.Statics.Where(s => s.Kind == PerfStaticKind.Text && s.Font == PerfFont.Label).Select(s => s.Text));
        Assert.True(time.Ink.Top >= Slot(layout, 1).Ink.Bottom);
        Assert.Equal(Slot(layout, 0).ValueRight, time.ValueRight);
    }

    [Fact]
    public void Lines_whose_order_disagrees_do_not_align_and_keep_the_users_order()
    {
        var layout = Compile(Config("stacked", "gpu.temp", "gpu.load", "cpu.load", "cpu.temp"));
        Assert.True(Slot(layout, 1).ValueRight > Slot(layout, 0).ValueRight);
        Assert.True(Slot(layout, 3).ValueRight > Slot(layout, 2).ValueRight);
    }

    [Fact]
    public void Bars_and_graphs_take_their_own_lines_between_number_lines()
    {
        var layout = Compile(Config("stacked", "gpu.load:bar", "gpu.temp", "gpu.clock", "gpu.vram:bar", "gpu.fan", "cpu.temp:graph"));
        var bar = Slot(layout, 0);
        var numbers = Slot(layout, 1);
        var vram = Slot(layout, 3);
        var fan = Slot(layout, 4);
        Assert.Equal(PerfShape.Bar, bar.Shape);
        Assert.True(numbers.ValueTop > bar.ShapeRect.Top);
        Assert.Equal(numbers.ValueTop, Slot(layout, 2).ValueTop);
        Assert.True(vram.ShapeRect.Top > numbers.ValueTop);
        Assert.True(fan.ValueTop > vram.ShapeRect.Top);
        Assert.Equal(PerfShape.Sparkline, Slot(layout, 5).Shape);
        Assert.True(bar.HasText);
        Assert.True(bar.ValueRight > bar.ShapeRect.Right);
    }

    [Fact]
    public void Lines_stack_without_overlap_and_the_window_hugs_them()
    {
        var layout = Compile(Config("stacked", Standard));
        var inks = layout.Slots.Select(s => s.Ink).ToArray();
        Assert.Equal(0, inks.Min(r => r.Top));
        Assert.Equal(layout.Height, inks.Max(r => r.Bottom));
        Assert.True(inks.Max(r => r.Right) <= layout.Width);
        Assert.True(layout.Width - inks.Max(r => r.Right) <= 2);
    }

    [Fact]
    public void The_frame_graph_spans_the_lines_above_and_sets_the_frame_request_width()
    {
        var layout = Compile(Config("stacked", Standard));
        var graph = Slot(layout, 12);
        Assert.Equal(graph.ShapeRect.Width, layout.FrameGraphWidth);
        Assert.True(graph.ShapeRect.Width >= 140);
        Assert.True(graph.ValueRight > graph.ShapeRect.Right);
        Assert.Equal(0, Compile(Config("stacked", "fps")).FrameGraphWidth);
    }

    [Fact]
    public void The_plate_pads_every_side()
    {
        var bare = Compile(Config("stacked", Standard));
        var plated = Compile(Config("stacked", Standard) with { PlateOpacity = 60 });
        Assert.Equal(bare.Width + 12, plated.Width);
        Assert.Equal(bare.Height + 12, plated.Height);
    }

    [Fact]
    public void Without_an_outline_the_window_is_tighter()
    {
        var outlined = Compile(Config("stacked", "fps", "fps.low1"));
        var plain = Compile(Config("stacked", "fps", "fps.low1") with { Outline = false });
        Assert.Equal(0, plain.OutlineRadius);
        Assert.True(plain.Width < outlined.Width);
        Assert.True(plain.Height < outlined.Height);
    }

    [Fact]
    public void A_template_widens_when_a_value_outgrows_it()
    {
        var c = Config("stacked", "fps");
        var narrow = Compile(c);
        var wide = Compile(c, widen: new[] { true });
        Assert.Equal(narrow.Width + 10, wide.Width);
    }

    [Fact]
    public void Items_without_a_reading_take_no_room()
    {
        var c = Config("stacked", "gpu.load", "gpu.fan", "gpu.clock");
        var all = Compile(c);
        var some = Compile(c, present: new[] { true, false, true });
        Assert.Equal(2, some.Slots.Length);
        Assert.True(some.Width < all.Width);
        Assert.Empty(Compile(c, present: new[] { false, false, false }).Slots);
    }

    [Fact]
    public void Scale_grows_every_dimension()
    {
        var small = Compile(Config("stacked", Standard), scale: 1);
        var big = Compile(Config("stacked", Standard), scale: 2);
        Assert.True(big.Height > small.Height);
        Assert.True(big.Width > small.Width);
        Assert.True(big.OutlineRadius == 2 && small.OutlineRadius == 1);
    }

    [Fact]
    public void Graph_size_changes_the_graph_and_bar_dimensions()
    {
        int GraphWidth(string size) => Compile(Config("stacked", "cpu.temp:graph") with { GraphSize = Enum.Parse<PerfGraphSize>(size) }).Slots[0].ShapeRect.Width;
        Assert.True(GraphWidth("Small") < GraphWidth("Medium"));
        Assert.True(GraphWidth("Medium") < GraphWidth("Large"));
    }

    [Fact]
    public void Cores_draw_one_track_per_core()
    {
        var layout = Compile(Config("stacked", "cpu.cores:bar"), cores: 8);
        Assert.Equal(PerfShape.Cores, layout.Slots[0].Shape);
        Assert.Equal(8, layout.Statics.Count(s => s.Kind == PerfStaticKind.Track));
        var more = Compile(Config("stacked", "cpu.cores:bar"), cores: 16);
        Assert.True(more.Width > layout.Width);
    }

    [Fact]
    public void An_empty_config_has_no_slots_and_no_area_to_speak_of()
    {
        var layout = Compile(Config("stacked"));
        Assert.Empty(layout.Slots);
        Assert.True(layout.Width <= 4 && layout.Height <= 4);
    }

    private static readonly Dictionary<string, (string Layout, string[] Items)> BuiltIns = new()
    {
        ["fps"] = ("stacked", new[] { "fps" }),
        ["frames"] = ("stacked", new[] { "fps", "fps.low1", "fps.avg", "frametime:graph" }),
        ["strip"] = ("strip", new[] { "fps", "fps.low1", "frametime:graph", "gpu.load", "gpu.temp", "cpu.load", "cpu.temp", "ram.used", "gpu.vram" }),
        ["standard"] = ("stacked", Standard),
        ["detailed"] = ("stacked", new[]
        {
            "gpu.load:bar", "gpu.temp", "gpu.hotspot", "gpu.memtemp", "gpu.clock", "gpu.power", "gpu.vram:bar", "gpu.fan",
            "cpu.load:bar", "cpu.temp", "cpu.clock", "cpu.power", "cpu.cores:bar", "ram.used:bar",
            "fps", "fps.low1", "fps.avg", "frametime:graph", "system.time",
        }),
    };

    [Theory]
    [InlineData("fps")]
    [InlineData("frames")]
    [InlineData("strip")]
    [InlineData("standard")]
    [InlineData("detailed")]
    public void Nothing_a_built_in_preset_draws_leaves_its_line_at_any_graph_size(string preset)
    {
        foreach (var size in Enum.GetValues<PerfGraphSize>())
        {
            foreach (var scale in new[] { 1.0, 2.0 })
            {
                var (layout, items) = BuiltIns[preset];
                var layoutResult = Compile(Config(layout, items) with { GraphSize = size }, scale, cores: 16);
                AssertContained(layoutResult);
            }
        }
    }

    private static void AssertContained(PerfCompiledLayout l)
    {
        var window = new PerfRect(0, 0, l.Width, l.Height);
        foreach (var s in l.Slots)
        {
            Assert.True(s.Ink.Left >= 0 && s.Ink.Top >= 0 && s.Ink.Right <= window.Right && s.Ink.Bottom <= window.Bottom);
            if (s.Shape != PerfShape.None)
            {
                Assert.True(s.ShapeRect.Top >= s.Ink.Top && s.ShapeRect.Bottom <= s.Ink.Bottom, $"{s.Item.Id} shape leaves its line");
                Assert.True(s.ShapeRect.Left >= s.Ink.Left && s.ShapeRect.Right <= s.Ink.Right);
            }
        }
        foreach (var a in l.Slots)
        {
            foreach (var b in l.Slots)
            {
                if (a == b || a.Ink.Top == b.Ink.Top) continue;
                if (a.Ink.Top < b.Ink.Top)
                    Assert.True(a.Ink.Bottom <= b.Ink.Top || a.Ink.Right <= b.Ink.Left || b.Ink.Right <= a.Ink.Left, $"{a.Item.Id} overlaps {b.Item.Id}");
            }
        }
    }

    [Fact]
    public void A_cores_line_is_as_tall_as_the_bars_it_draws_and_does_not_reach_the_next_line()
    {
        var layout = Compile(Config("stacked", "cpu.load", "cpu.cores:bar", "ram.used:bar") with { GraphSize = PerfGraphSize.Large }, cores: 16);
        var cores = Slot(layout, 1);
        Assert.True(cores.Ink.Height >= cores.ShapeRect.Height);
        Assert.True(cores.Ink.Bottom <= Slot(layout, 2).Ink.Top);
    }

    [Fact]
    public void A_group_label_never_sits_on_a_graph()
    {
        var layout = Compile(Config("stacked", "frametime:graph", "fps", "fps.low1"));
        var graph = Slot(layout, 0);
        var label = layout.Statics.Single(s => s.Kind == PerfStaticKind.Text && s.Text == "FPS");
        Assert.True(label.X + Measure(PerfFont.Label, "FPS") <= graph.ShapeRect.Left);
        var unlabeled = Compile(Config("stacked", "fps", "frametime:graph"));
        Assert.True(Slot(unlabeled, 1).ShapeRect.Left < Slot(unlabeled, 0).ValueRight);
    }

    [Fact]
    public void The_clock_reserves_the_widest_form_by_pixels()
    {
        PerfFormat.ClockSamples = new[] { "11:59 AM", "23:59", "9:00 PM" };
        try
        {
            var wide = Compile(Config("stacked", "system.time"));
            PerfFormat.ClockSamples = Array.Empty<string>();
            var narrow = Compile(Config("stacked", "system.time"));
            Assert.Equal(narrow.Width + 30, wide.Width);
        }
        finally
        {
            PerfFormat.ClockSamples = Array.Empty<string>();
        }
    }

    // ---- strip

    [Fact]
    public void The_strip_is_one_line_with_group_tags_and_separators()
    {
        var layout = Compile(Config("strip", "fps", "fps.low1", "frametime:graph", "gpu.load", "gpu.temp", "cpu.load", "ram.used"));
        var tags = layout.Statics.Where(s => s.Kind == PerfStaticKind.Text).Select(s => s.Text).ToArray();
        Assert.Equal(new[] { "FPS", "GPU", "CPU", "RAM" }, tags);
        Assert.Equal(3, layout.Statics.Count(s => s.Kind == PerfStaticKind.Separator));
        var lines = layout.Slots.Select(s => s.Ink.Top).Distinct().Count();
        Assert.Equal(1, lines);
        Assert.Equal(PerfShape.FrameGraph, Slot(layout, 2).Shape);
        Assert.True(Slot(layout, 2).ShapeRect.Width < 140);
        Assert.Equal(56, layout.FrameGraphWidth);
    }

    [Fact]
    public void The_strip_tag_is_the_items_label_so_a_vram_label_makes_its_own_block()
    {
        var layout = Compile(Config("strip", "gpu.load", "gpu.vram@VRAM", "cpu.load"));
        var tags = layout.Statics.Where(s => s.Kind == PerfStaticKind.Text).Select(s => s.Text).ToArray();
        Assert.Equal(new[] { "GPU", "VRAM", "CPU" }, tags);
        Assert.Equal(new[] { "GPU", "CPU" }, Compile(Config("strip", "gpu.load", "gpu.vram", "cpu.load")).Statics.Where(s => s.Kind == PerfStaticKind.Text).Select(s => s.Text));
    }

    private static PerfOverlayConfig CustomConfig(string layout, params PerfItemState[] items) =>
        PerfOverlayConfig.From(new PerfOverlayState { Enabled = true, Layout = layout, Items = items.ToList() });

    [Fact]
    public void Consecutive_items_with_one_label_share_a_line_whatever_their_source_and_a_bar_gets_its_own_line_under_it()
    {
        var c = CustomConfig("stacked",
            PerfTestData.Sensor("pump", "PUMP", "RPM", "FAN"),
            PerfTestData.Sensor("liq", "PUMP", "°C", "TEMP", template: "100"),
            PerfTestData.Sensor("duty", "PUMP", "%", "CTRL", show: "bar", format: "percent", template: "100"),
            PerfTestData.Sensor("rail", "12V", "V", "VOLT", format: "hundredths", template: "9.99"));
        var l = Compile(c);
        Assert.Equal(new[] { "PUMP", "12V" }, l.Statics.Where(s => s.Kind == PerfStaticKind.Text && s.Font == PerfFont.Label).Select(s => s.Text));
        Assert.Equal(Slot(l, 0).ValueTop, Slot(l, 1).ValueTop);
        Assert.Equal("RPM", Slot(l, 0).Unit);
        Assert.Equal("°C", Slot(l, 1).Unit);
        Assert.Equal(PerfShape.Bar, Slot(l, 2).Shape);
        Assert.True(Slot(l, 2).ShapeRect.Top > Slot(l, 1).Ink.Bottom - 1);
        Assert.Contains(l.Statics, s => s.Font == PerfFont.Unit && s.Text == "CTRL");
        Assert.Equal("V", Slot(l, 3).Unit);
    }

    [Fact]
    public void At_most_four_number_cells_share_a_line_for_any_label()
    {
        var items = Enumerable.Range(0, 6).Select(i => PerfTestData.Sensor("s" + i, "TEMPS", "°C", "TEMP", template: "100")).ToArray();
        var l = Compile(CustomConfig("stacked", items));
        Assert.Equal(1, l.Slots.Take(4).Select(s => s.ValueTop).Distinct().Count());
        Assert.True(l.Slots[4].ValueTop > l.Slots[3].ValueTop);
        Assert.Equal(new[] { "TEMPS" }, l.Statics.Where(s => s.Kind == PerfStaticKind.Text).Select(s => s.Text));
    }

    [Fact]
    public void A_label_of_any_characters_at_the_cap_widens_the_label_column_and_each_label_is_a_static_built_at_compile()
    {
        var narrow = Compile(CustomConfig("stacked", PerfTestData.Sensor("a", "AB", "W", "PWR", template: "99.9", format: "tenths")));
        var wide = Compile(CustomConfig("stacked", PerfTestData.Sensor("a", "WWWWWW", "W", "PWR", template: "99.9", format: "tenths")));
        Assert.True(wide.Width > narrow.Width);
        Assert.Equal("WWWWWW", wide.Statics.Single(s => s.Kind == PerfStaticKind.Text).Text);
        Assert.Equal("ÄÖ☃", Compile(CustomConfig("stacked", PerfTestData.Sensor("a", "ÄÖ☃", "W", "PWR"))).Statics.Single(s => s.Kind == PerfStaticKind.Text).Text);
    }

    [Fact]
    public void An_unlabeled_item_draws_no_label_and_the_strip_separates_blocks_by_label()
    {
        var l = Compile(CustomConfig("strip",
            PerfTestData.Sensor("a", "FAN", "RPM", "FAN"), PerfTestData.Sensor("b", "FAN", "RPM", "FAN"),
            PerfTestData.Sensor("c", "", "V", "VOLT", format: "hundredths", template: "9.99")));
        Assert.Equal(new[] { "FAN" }, l.Statics.Where(s => s.Kind == PerfStaticKind.Text).Select(s => s.Text));
        Assert.Single(l.Statics, s => s.Kind == PerfStaticKind.Separator);
    }

    [Fact]
    public void Strip_items_read_left_to_right_in_order()
    {
        var layout = Compile(Config("strip", "gpu.load", "gpu.temp", "cpu.load", "ram.used:bar"));
        var rights = layout.Slots.Select(s => s.ValueRight).ToArray();
        Assert.Equal(rights.OrderBy(r => r), rights);
        Assert.True(layout.Height < Compile(Config("stacked", "gpu.load", "gpu.temp", "cpu.load", "ram.used:bar")).Height);
    }

    [Fact]
    public void The_strip_with_the_plate_is_padded_and_tight()
    {
        var bare = Compile(Config("strip", "fps", "gpu.load"));
        var plated = Compile(Config("strip", "fps", "gpu.load") with { PlateOpacity = 60 });
        Assert.Equal(bare.Width + 12, plated.Width);
        Assert.Equal(bare.Height + 12, plated.Height);
    }

    [Fact]
    public void Overlapping_slots_are_neighbors_and_distant_ones_are_not()
    {
        var layout = Compile(Config("stacked", "gpu.load", "gpu.temp", "cpu.load"));
        foreach (var slot in layout.Slots)
            foreach (var n in slot.Neighbors)
                Assert.Contains(Array.IndexOf(layout.Slots, slot), layout.Slots[n].Neighbors);
        Assert.DoesNotContain(2, layout.Slots[0].Neighbors);
    }

    // ---- placement

    [Theory]
    [InlineData(0, 10, 10)]
    [InlineData(1, 860, 10)]
    [InlineData(2, 1920 - 10 - 200, 10)]
    [InlineData(3, 10, 1040 - 10 - 100)]
    [InlineData(4, 860, 1040 - 10 - 100)]
    [InlineData(5, 1920 - 10 - 200, 1040 - 10 - 100)]
    public void Anchors_inset_by_the_margin(int corner, int x, int y)
    {
        Assert.Equal((x, y), PerfOverlayLayout.Place((PerfCorner)corner, new PerfRect(0, 0, 1920, 1040), 200, 100, 10, 10));
    }

    [Theory]
    [InlineData(100, 2560, 640)]
    [InlineData(100, 1440, 360)]
    [InlineData(50, 2560, 320)]
    [InlineData(50, 1440, 180)]
    [InlineData(100, 1920, 480)]
    [InlineData(100, 1080, 270)]
    [InlineData(10, 1920, 48)]
    [InlineData(33, 1920, 158)]
    [InlineData(33, 1080, 89)]
    [InlineData(1, 1920, 5)]
    [InlineData(0, 1920, 0)]
    [InlineData(250, 1920, 480)]
    [InlineData(-4, 1920, 0)]
    public void An_offset_percent_is_that_share_of_a_quarter_of_the_work_area_dimension(int percent, int dimension, int expected)
    {
        Assert.Equal(expected, PerfOverlayLayout.OffsetPx(percent, dimension));
    }

    [Fact]
    public void The_offset_pixels_add_to_the_edge_margin_inward_from_the_anchor_on_both_work_areas()
    {
        foreach (var (w, h) in new[] { (2560, 1440), (1920, 1080) })
        {
            var area = new PerfRect(0, 0, w, h);
            var mx = 10 + PerfOverlayLayout.OffsetPx(40, w);
            var my = 10 + PerfOverlayLayout.OffsetPx(25, h);
            Assert.Equal((mx, my), PerfOverlayLayout.Place(PerfCorner.TopLeft, area, 200, 100, mx, my));
            Assert.Equal((w - mx - 200, h - my - 100), PerfOverlayLayout.Place(PerfCorner.BottomRight, area, 200, 100, mx, my));
        }
        Assert.Equal(10 + 256, 10 + PerfOverlayLayout.OffsetPx(40, 2560));
        Assert.Equal(10 + 192, 10 + PerfOverlayLayout.OffsetPx(40, 1920));
    }

    [Fact]
    public void Offsets_move_inward_from_the_anchored_edges()
    {
        var area = new PerfRect(0, 0, 1920, 1040);
        Assert.Equal((50, 70), PerfOverlayLayout.Place(PerfCorner.TopLeft, area, 200, 100, 50, 70));
        Assert.Equal((1920 - 50 - 200, 1040 - 70 - 100), PerfOverlayLayout.Place(PerfCorner.BottomRight, area, 200, 100, 50, 70));
        Assert.Equal((860, 70), PerfOverlayLayout.Place(PerfCorner.TopCenter, area, 200, 100, 50, 70));
    }

    [Fact]
    public void Anchors_follow_a_secondary_display_origin()
    {
        Assert.Equal((-1910, 10), PerfOverlayLayout.Place(PerfCorner.TopLeft, new PerfRect(-1920, 0, 0, 1080), 200, 100, 10, 10));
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
        var scratch = new float[PerfGraph.MaxFrames];
        Assert.Equal(2, PerfGraph.Median(new[] { 3f, 1f, 2f }, scratch));
        Assert.Equal(2.5, PerfGraph.Median(new[] { 4f, 1f, 2f, 3f }, scratch));
        Assert.Equal(0, PerfGraph.Median(Array.Empty<float>(), scratch));
    }

    [Theory]
    [InlineData(true, 10, 100)]
    [InlineData(false, 5, 20)]
    [InlineData(false, 40, 50)]
    public void A_history_graph_tops_at_a_round_step_above_its_peak(bool percent, float peak, float expected)
    {
        Assert.Equal(expected, PerfGraph.HistoryTop(percent, peak));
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
        Assert.Equal(0x72000000u, PerfRaster.Over(0, PerfRaster.WithOpacity(0, 45), 255));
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
        PerfRaster.FillRoundRect(px, 20, new PerfRect(0, 0, 20, 20), 6, PerfRaster.WithOpacity(0, 45));
        Assert.Equal(0u, px[0]);
        Assert.Equal(0x72000000u, px[10 * 20 + 10]);
    }

    // A 6x6 glyph block, outlined the way the window draws text, read over pure white and pure black.
    [Theory]
    [InlineData(PerfOverlayConfig.DefaultValueColor)]
    [InlineData(PerfRaster.Warn)]
    [InlineData(PerfRaster.Critical)]
    [InlineData(PerfOverlayConfig.DefaultLabelColor)]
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

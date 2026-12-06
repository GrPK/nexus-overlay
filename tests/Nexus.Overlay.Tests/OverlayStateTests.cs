using System.Text.Json;
using Nexus.Overlay;
using Xunit;

public class OverlayStateTests
{
    [Fact]
    public void Parses_the_service_document()
    {
        const string json = """
            {"autoLaunch":true,"reserveMonitor":false,"y70Backdrop":"desktop","y70CompatibilityRendering":true,"y70KeepCursorOff":true,"panelScreenOff":true,
             "assignments":[{"displayId":"d1","panelDeviceId":"p1","reserveMonitor":true,"backdrop":"wallpaper","keepCursorOff":true,"alwaysOnTop":false}],
             "streams":[{"sessionId":"s1","panelDeviceId":"p2","cssWidth":800,"cssHeight":480,"dpr":1.5,"fps":30,"bitrateKbps":4000,"codec":"h264"}]}
            """;
        var state = JsonSerializer.Deserialize(json, ApiJson.Default.OverlayState)!;
        Assert.True(state.AutoLaunch);
        Assert.False(state.ReserveMonitor);
        Assert.Equal("desktop", state.Y70Backdrop);
        Assert.True(state.Y70CompatibilityRendering);
        Assert.True(state.Y70KeepCursorOff);
        Assert.True(state.PanelScreenOff);
        Assert.Single(state.Assignments);
        Assert.Equal("wallpaper", state.Assignments[0].Backdrop);
        Assert.True(state.Assignments[0].KeepCursorOff);
        Assert.False(state.Assignments[0].AlwaysOnTop);
        Assert.Single(state.Streams);
        Assert.Equal(1.5, state.Streams[0].Dpr);
    }

    [Fact]
    public void Missing_fields_take_the_safe_defaults()
    {
        var state = JsonSerializer.Deserialize("{}", ApiJson.Default.OverlayState)!;
        Assert.False(state.AutoLaunch);
        Assert.True(state.ReserveMonitor);
        Assert.Equal("", state.Y70Backdrop);
        Assert.False(state.Y70CompatibilityRendering);
        Assert.False(state.Y70KeepCursorOff);
        Assert.False(state.PanelScreenOff);
        Assert.True(state.PanelAlwaysOnTop);
        Assert.Empty(state.Assignments);
        Assert.Empty(state.Streams);
    }

    [Fact]
    public void Panel_always_on_top_parses_independently_of_the_monitor_guard()
    {
        var state = JsonSerializer.Deserialize("{\"reserveMonitor\":true,\"panelAlwaysOnTop\":false}", ApiJson.Default.OverlayState)!;
        Assert.True(state.ReserveMonitor);
        Assert.False(state.PanelAlwaysOnTop);
    }
}

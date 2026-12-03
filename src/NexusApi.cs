using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace Nexus.Overlay;

/// <summary>
/// Minimal HTTP client for the local nexus-service: the auth token via
/// <c>/pair</c> (loopback-restricted) and the one state document the host
/// reconciles against via <c>/overlay/state</c>. Everything else flows
/// through the SPA + WebSocket inside the WebView2.
/// </summary>
internal sealed class NexusApi
{
    public string ServiceOrigin { get; }
    public string Token { get; private set; } = "";

    private readonly HttpClient _http;

    public NexusApi(string origin)
    {
        ServiceOrigin = origin.TrimEnd('/');
        _http = new HttpClient
        {
            BaseAddress = new Uri(ServiceOrigin),
            Timeout = TimeSpan.FromSeconds(5),
        };
    }

    public async Task<string> PairAsync()
    {
        try
        {
            using var resp = await _http.GetAsync("/pair");
            if (!resp.IsSuccessStatusCode) return "";
            await using var stream = await resp.Content.ReadAsStreamAsync();
            var doc = await JsonSerializer.DeserializeAsync(stream, ApiJson.Default.PairResponse);
            Token = doc?.Token ?? "";
            return Token;
        }
        catch
        {
            return "";
        }
    }

    /// <summary>Null = the request failed; the caller changes nothing on null.</summary>
    public async Task<OverlayState?> GetStateAsync()
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "/overlay/state");
            if (!string.IsNullOrEmpty(Token))
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token);
            using var resp = await _http.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return null;
            await using var stream = await resp.Content.ReadAsStreamAsync();
            return await JsonSerializer.DeserializeAsync(stream, ApiJson.Default.OverlayState);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// One performance-overlay tick, sent synchronously from the overlay's own
    /// thread so no thread-pool work competes with a game. Null = failed.
    /// </summary>
    public PerfFeed? GetPerfFeed(int frames, string hotkeyStatus)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get,
                $"/overlay/perf?frames={frames}&hotkey={Uri.EscapeDataString(hotkeyStatus)}");
            if (!string.IsNullOrEmpty(Token))
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token);
            using var cts = new System.Threading.CancellationTokenSource(PerfFeedTimeout);
            using var resp = _http.Send(req, HttpCompletionOption.ResponseContentRead, cts.Token);
            if (!resp.IsSuccessStatusCode) return null;
            using var stream = resp.Content.ReadAsStream(cts.Token);
            return JsonSerializer.Deserialize(stream, ApiJson.Default.PerfFeed);
        }
        catch
        {
            return null;
        }
    }

    private static readonly TimeSpan PerfFeedTimeout = TimeSpan.FromMilliseconds(1500);

    /// <summary>Fire and forget: persists the shortcut's hide state.</summary>
    public void PostPerfHidden(bool hidden) => _ = PostPerfHiddenAsync(hidden);

    private async Task PostPerfHiddenAsync(bool hidden)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/overlay/perf/hidden")
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new PerfHiddenBody { Hidden = hidden }, ApiJson.Default.PerfHiddenBody),
                    System.Text.Encoding.UTF8,
                    "application/json"),
            };
            if (!string.IsNullOrEmpty(Token))
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token);
            using var resp = await _http.SendAsync(req).ConfigureAwait(false);
        }
        catch
        {
            /* the next state poll carries the service's value */
        }
    }

    /// <summary>True when the service accepted the monitor map.</summary>
    public async Task<bool> PostMonitorsAsync(List<OverlayMonitorEntry> monitors)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/overlay/monitors")
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new OverlayMonitorsBody { Monitors = monitors }, ApiJson.Default.OverlayMonitorsBody),
                    System.Text.Encoding.UTF8,
                    "application/json"),
            };
            if (!string.IsNullOrEmpty(Token))
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token);
            using var resp = await _http.SendAsync(req).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Fire and forget: diagnostics must never delay or fail a caller.</summary>
    public void PostClientMem(ClientMemSample sample) => _ = PostClientMemAsync(sample);

    private async Task PostClientMemAsync(ClientMemSample sample)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/diagnostics/client-mem")
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(sample, ApiJson.Default.ClientMemSample),
                    System.Text.Encoding.UTF8,
                    "application/json"),
            };
            if (!string.IsNullOrEmpty(Token))
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token);
            using var resp = await _http.SendAsync(req).ConfigureAwait(false);
        }
        catch
        {
            /* diagnostics POST is best-effort */
        }
    }
}

internal sealed class PairResponse
{
    [JsonPropertyName("token")]
    public string Token { get; set; } = "";
}

/// <summary>GET /overlay/state. Field names mirror the service DTO.</summary>
internal sealed class OverlayState
{
    [JsonPropertyName("autoLaunch")]
    public bool AutoLaunch { get; set; }
    [JsonPropertyName("reserveMonitor")]
    public bool ReserveMonitor { get; set; } = true;
    [JsonPropertyName("panelAlwaysOnTop")]
    public bool PanelAlwaysOnTop { get; set; } = true;
    [JsonPropertyName("y70Backdrop")]
    public string Y70Backdrop { get; set; } = "";
    [JsonPropertyName("y70CompatibilityRendering")]
    public bool Y70CompatibilityRendering { get; set; }
    [JsonPropertyName("y70KeepCursorOff")]
    public bool Y70KeepCursorOff { get; set; }
    [JsonPropertyName("assignments")]
    public List<DisplayAssignment> Assignments { get; set; } = new();
    [JsonPropertyName("streams")]
    public List<StreamAssignment> Streams { get; set; } = new();
    [JsonPropertyName("identify")]
    public IdentifyState? Identify { get; set; }
    /// <summary>Null from a service that predates the performance overlay.</summary>
    [JsonPropertyName("perfOverlay")]
    public PerfOverlayState? PerfOverlay { get; set; }
}

/// <summary>The perfOverlay block of /overlay/state; names mirror the service DTO.</summary>
internal sealed class PerfOverlayState
{
    public bool Enabled { get; set; }
    public bool Preview { get; set; }
    public bool Hidden { get; set; }
    public string Show { get; set; } = "games";
    public string Corner { get; set; } = "top-left";
    public string DisplayId { get; set; } = "";
    public int ScalePercent { get; set; } = 100;
    public bool ShowGpu { get; set; } = true;
    public bool ShowCpu { get; set; } = true;
    public bool ShowRam { get; set; } = true;
    public bool ShowFps { get; set; } = true;
    public bool ShowFrametime { get; set; } = true;
    public bool ShowClock { get; set; } = true;
    public bool ShowPower { get; set; } = true;
    public bool Plate { get; set; }
    public bool HideFromCapture { get; set; }
    public int IntervalMs { get; set; } = 500;
}

/// <summary>GET /overlay/perf. A null row has no data on this machine or is turned off.</summary>
internal sealed class PerfFeed
{
    public bool Preview { get; set; }
    public bool Game { get; set; }
    public PerfDevice? Gpu { get; set; }
    public PerfDevice? Cpu { get; set; }
    public PerfRam? Ram { get; set; }
    public PerfFps? Fps { get; set; }
}

internal sealed class PerfDevice
{
    public double? TempC { get; set; }
    public string TempLevel { get; set; } = "ok";
    public double? LoadPct { get; set; }
    public double? ClockMhz { get; set; }
    public double? PowerW { get; set; }
}

internal sealed class PerfRam
{
    public double? UsedMb { get; set; }
    public string Level { get; set; } = "ok";
}

internal sealed class PerfFps
{
    public double Fps { get; set; }
    public double FrameMs { get; set; }
    public double? AvgFps { get; set; }
    public double? Low1Fps { get; set; }
    public double? MedianMs { get; set; }
    public string? Api { get; set; }
    public float[] FrameTimesMs { get; set; } = Array.Empty<float>();
}

internal sealed class PerfHiddenBody
{
    public bool Hidden { get; set; }
}

/// <summary>A display identify still showing. A new token restarts it; RemainingMs is what is left.</summary>
internal sealed class IdentifyState
{
    [JsonPropertyName("token")]
    public long Token { get; set; }
    [JsonPropertyName("remainingMs")]
    public int RemainingMs { get; set; }
    [JsonPropertyName("displays")]
    public List<IdentifyEntry> Displays { get; set; } = new();
}

internal sealed class IdentifyEntry
{
    [JsonPropertyName("displayId")]
    public string DisplayId { get; set; } = "";
    [JsonPropertyName("label")]
    public string Label { get; set; } = "";
    [JsonPropertyName("name")]
    public string? Name { get; set; }
}

internal sealed class DisplayAssignment
{
    [JsonPropertyName("displayId")]
    public string DisplayId { get; set; } = "";
    [JsonPropertyName("panelDeviceId")]
    public string PanelDeviceId { get; set; } = "";
    [JsonPropertyName("reserveMonitor")]
    public bool ReserveMonitor { get; set; } = true;
    [JsonPropertyName("backdrop")]
    public string Backdrop { get; set; } = "";
    [JsonPropertyName("keepCursorOff")]
    public bool KeepCursorOff { get; set; }
    [JsonPropertyName("alwaysOnTop")]
    public bool AlwaysOnTop { get; set; } = true;
    [JsonPropertyName("clickThrough")]
    public bool ClickThrough { get; set; }
    [JsonPropertyName("isPrimary")]
    public bool IsPrimary { get; set; }
}

/// <summary>One row of POST /overlay/monitors.</summary>
internal sealed class OverlayMonitorEntry
{
    [JsonPropertyName("index")]
    public int Index { get; set; }
    [JsonPropertyName("displayId")]
    public string DisplayId { get; set; } = "";
    [JsonPropertyName("primary")]
    public bool Primary { get; set; }
}

internal sealed class OverlayMonitorsBody
{
    [JsonPropertyName("monitors")]
    public List<OverlayMonitorEntry> Monitors { get; set; } = new();
}

/// <summary>
/// One desired streamed-panel session. SessionIds are boot-scoped and
/// re-minted on any config change, so the reconcile diff is a pure
/// spawn/close on sessionId.
/// </summary>
internal sealed class StreamAssignment
{
    [JsonPropertyName("sessionId")]
    public string SessionId { get; set; } = "";
    [JsonPropertyName("panelDeviceId")]
    public string PanelDeviceId { get; set; } = "";
    [JsonPropertyName("cssWidth")]
    public int CssWidth { get; set; }
    [JsonPropertyName("cssHeight")]
    public int CssHeight { get; set; }
    [JsonPropertyName("dpr")]
    public double Dpr { get; set; } = 1.0;
    [JsonPropertyName("fps")]
    public int Fps { get; set; } = 60;
    [JsonPropertyName("bitrateKbps")]
    public int BitrateKbps { get; set; } = 8000;
    [JsonPropertyName("codec")]
    public string Codec { get; set; } = "h264";
    [JsonPropertyName("frameSection")]
    public string? FrameSection { get; set; }
    [JsonPropertyName("frameSectionBytes")]
    public int FrameSectionBytes { get; set; }
    /// <summary>The glass reports touch, streamed on GET /panel/streams/{sessionId}/touch.</summary>
    [JsonPropertyName("touch")]
    public bool Touch { get; set; }
}

/// <summary>
/// Host-side WebView2 working-set sample. Property names serialize camelCase
/// to match the service's ClientMemBody: totalWsMB, largestWsMB, largestPid,
/// children.
/// </summary>
internal sealed class ClientMemSample
{
    public string Source { get; set; } = "host";
    public int TotalWsMB { get; set; }
    public int LargestWsMB { get; set; }
    public int LargestPid { get; set; }
    public int Children { get; set; }
}

[JsonSerializable(typeof(ClientMemSample))]
[JsonSerializable(typeof(PairResponse))]
[JsonSerializable(typeof(OverlayState))]
[JsonSerializable(typeof(IdentifyState))]
[JsonSerializable(typeof(DisplayAssignment))]
[JsonSerializable(typeof(List<DisplayAssignment>))]
[JsonSerializable(typeof(OverlayMonitorEntry))]
[JsonSerializable(typeof(OverlayMonitorsBody))]
[JsonSerializable(typeof(StreamAssignment))]
[JsonSerializable(typeof(List<StreamAssignment>))]
[JsonSerializable(typeof(PerfOverlayState))]
[JsonSerializable(typeof(PerfFeed))]
[JsonSerializable(typeof(PerfHiddenBody))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal partial class ApiJson : JsonSerializerContext
{
}

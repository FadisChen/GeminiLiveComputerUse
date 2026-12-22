using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using LiveAgent.Core.Live;
using Microsoft.Extensions.Time.Testing;

namespace LiveAgent.Tests;

public class LiveTests
{
    private static readonly LiveSetup Setup = new("gemini-4-live", "目標", new JsonArray(new JsonObject { ["name"] = "t" }), MediaResolution.High, 16000, 8000);

    [Fact]
    public void Setup_carries_compression_resumption_and_resolution()
    {
        var s = JsonNode.Parse(LiveProtocol.Setup(Setup, "h"))!["setup"]!;
        Assert.Equal("models/gemini-4-live", s["model"]!.ToString());
        Assert.Equal("AUDIO", s["generationConfig"]!["responseModalities"]![0]!.ToString());
        Assert.Equal("MEDIA_RESOLUTION_HIGH", s["generationConfig"]!["mediaResolution"]!.ToString());
        Assert.Equal("16000", s["contextWindowCompression"]!["triggerTokens"]!.GetValue<string>());
        Assert.Equal("8000", s["contextWindowCompression"]!["slidingWindow"]!["targetTokens"]!.GetValue<string>());
        Assert.Equal("h", s["sessionResumption"]!["handle"]!.ToString());
        Assert.Empty(JsonNode.Parse(LiveProtocol.Setup(Setup, null))!["setup"]!["sessionResumption"]!.AsObject());
    }

    [Fact]
    public void Parses_what_the_loop_needs()
    {
        var m = LiveProtocol.Parse("""{"usageMetadata":{"promptTokenCount":10,"totalTokenCount":12,"promptTokensDetails":[{"modality":"IMAGE","tokenCount":7}]},"sessionResumptionUpdate":{"newHandle":"x","resumable":false},"goAway":{"timeLeft":"5s"},"serverContent":{"turnComplete":true,"outputTranscription":{"text":"嗨"}}}""")!;
        Assert.Equal((10, 12, 7), (m.Usage!.Prompt, m.Usage.Total, m.Usage.PromptOf("image")));
        Assert.Null(m.ResumeHandle);
        Assert.True(m.GoAway && m.TurnComplete);
        Assert.Equal("嗨", m.Transcript);
        Assert.Null(LiveProtocol.Parse("not json"));
    }

    [Theory]
    [InlineData(1011, null, "You exceeded your current quota", true, false, CloseKind.Quota)]
    [InlineData(1006, 429, "", false, false, CloseKind.Quota)]
    [InlineData(1007, null, "API key not valid", false, false, CloseKind.Fatal)]
    [InlineData(1006, 403, "", false, false, CloseKind.Fatal)]
    [InlineData(1008, null, "", false, true, CloseKind.HandleRejected)]
    [InlineData(1008, null, "inactivity", true, false, CloseKind.Transient)]
    [InlineData(1006, null, "", true, false, CloseKind.Transient)]
    public void Classifies_closes(int code, int? http, string reason, bool ready, bool resuming, CloseKind expected) =>
        Assert.Equal(expected, LiveClient.Classify(new TransportEvent.Closed(code, http, reason), ready, resuming));

    [Fact]
    public async Task A_rejected_handle_falls_back_to_a_new_session()
    {
        var server = new FakeServer((c, m) =>
        {
            if (m["setup"]!["sessionResumption"]!["handle"] is not null) c.Drop(1008, "bad handle");
            else { c.Say("""{"setupComplete":{}}"""); c.Say("""{"sessionResumptionUpdate":{"newHandle":"old","resumable":true}}"""); }
        }, autoSetup: false);
        await using var client = new LiveClient(server.Create, "k", Setup);
        Assert.False(await client.ConnectAsync(default));
        Assert.Equal("old", client.Handle);
        Assert.False(await client.ConnectAsync(default)); // tried with the handle, then without
        Assert.Equal(3, server.Connections.Count);
    }

    [Fact]
    public async Task Quota_errors_wait_and_grow_and_finally_give_up()
    {
        var time = new FakeTimeProvider();
        var waits = new List<string>();
        var server = new FakeServer((c, _) => c.Drop(1011, "exceeded your current quota"), autoSetup: false);
        await using var client = new LiveClient(server.Create, "k", Setup, time, waits.Add);
        var connect = client.ConnectAsync(default);
        for (var i = 0; i < 5000 && !connect.IsCompleted; i++) { time.Advance(TimeSpan.FromSeconds(5)); await Task.Delay(1); }
        var e = await Assert.ThrowsAsync<LiveClosedException>(() => connect);
        Assert.Equal(CloseKind.Fatal, e.Kind);
        Assert.Equal(8, server.Connections.Count);
        Assert.Contains(waits, w => w.Contains("30 秒")); Assert.Contains(waits, w => w.Contains("60 秒")); Assert.Contains(waits, w => w.Contains("300 秒"));
    }

    [Fact]
    public async Task Sends_the_last_frame_again_while_idle_and_nothing_after_dispose()
    {
        var time = new FakeTimeProvider();
        var server = new FakeServer((_, _) => { });
        var client = new LiveClient(server.Create, "k", Setup, time);
        await client.ConnectAsync(default);
        client.SendTurn("x", [1, 2, 3]);
        int Frames() => server.Sent.Count(m => m["realtimeInput"]?["video"] is not null);
        for (var i = 0; i < 11; i++) { time.Advance(TimeSpan.FromSeconds(5)); await Task.Delay(5); }
        Assert.Equal(0, Frames());
        for (var i = 0; i < 100 && Frames() == 0; i++) { time.Advance(TimeSpan.FromSeconds(5)); await Task.Delay(5); }
        Assert.Equal(1, Frames());
        await client.DisposeAsync();
        var after = server.Sent.Count;
        time.Advance(TimeSpan.FromMinutes(5));
        await Task.Delay(20);
        Assert.Equal(after, server.Sent.Count);
    }

    [Theory]
    [InlineData(FrameDelivery.FrameThenResponse, "realtimeInput,toolResponse")]
    [InlineData(FrameDelivery.ResponsePart, "toolResponse")]
    [InlineData(FrameDelivery.ResponseThenTurn, "toolResponse,clientContent")]
    public async Task Delivers_the_frame_each_way(FrameDelivery delivery, string expected)
    {
        var server = new FakeServer((_, _) => { });
        await using var client = new LiveClient(server.Create, "k", Setup);
        await client.ConnectAsync(default);
        client.SendToolResponse([(new ToolCall("1", "t", []), new JsonObject())], [9], delivery);
        Assert.Equal(expected, string.Join(',', server.Sent.Skip(1).Select(m => m.First().Key)));
        Assert.Equal(delivery == FrameDelivery.ResponsePart, server.Sent.Last()["toolResponse"]?["functionResponses"]![0]!["parts"] is not null);
    }

    [Fact]
    public void Meter_waits_for_room_and_counts_a_turn_once()
    {
        var time = new FakeTimeProvider();
        var meter = new TokenMeter(50_000, time);
        Usage U(int total) => new(total, 0, total, []);
        meter.Record(1, U(10_000)); meter.Record(1, U(20_000));
        Assert.Equal(20_000, meter.InWindow());
        Assert.Equal(TimeSpan.Zero, meter.Delay());
        time.Advance(TimeSpan.FromSeconds(10));
        meter.Record(2, U(20_000));
        Assert.Equal(TimeSpan.FromSeconds(50), meter.Delay());
        time.Advance(TimeSpan.FromSeconds(50));
        Assert.Equal(TimeSpan.Zero, meter.Delay());
        Assert.Equal(20_000, meter.InWindow());
    }

    /// <summary>The real socket code against a local server, with a message larger than one buffer and a server close reason.</summary>
    [Fact]
    public async Task Works_over_a_real_websocket()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0); probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
        using var http = new HttpListener();
        http.Prefixes.Add($"http://localhost:{port}/");
        http.Start();
        var serving = Task.Run(async () =>
        {
            var context = await http.GetContextAsync();
            Assert.Equal("secret", context.Request.Headers["x-goog-api-key"]);
            var socket = (await context.AcceptWebSocketAsync(null)).WebSocket;
            async Task<JsonNode> Read()
            {
                using var all = new MemoryStream();
                var buffer = new byte[8192];
                WebSocketReceiveResult r;
                do { r = await socket.ReceiveAsync(buffer, default); all.Write(buffer, 0, r.Count); } while (!r.EndOfMessage);
                return JsonNode.Parse(all.ToArray())!;
            }
            Task Say(string s) => socket.SendAsync(Encoding.UTF8.GetBytes(s), WebSocketMessageType.Binary, true, default);
            Assert.NotNull((await Read())["setup"]);
            await Say("""{"setupComplete":{}}""");
            var turn = await Read();
            await Say("{\"serverContent\":{\"outputTranscription\":{\"text\":\"" + new string('字', 20000) + "\"}}}");
            await socket.CloseOutputAsync((WebSocketCloseStatus)1011, "You exceeded your current quota", default);
            return turn;
        });
        await using var client = new LiveClient(() => new WebSocketLiveTransport(new Uri($"ws://localhost:{port}/")), "secret", Setup);
        await client.ConnectAsync(default);
        client.SendTurn("看", new byte[600_000]); // a frame-sized message
        string? text = null;
        var closed = await Assert.ThrowsAsync<LiveClosedException>(async () =>
        {
            while (true) text = (await client.ReceiveAsync(TimeSpan.FromSeconds(10), default))!.Message.Transcript ?? text;
        });
        Assert.Equal(CloseKind.Quota, closed.Kind);
        Assert.Equal(20000, text!.Length);
        Assert.Equal(800_000, (await serving)["clientContent"]!["turns"]![0]!["parts"]![0]!["inlineData"]!["data"]!.ToString().Length);
    }
}

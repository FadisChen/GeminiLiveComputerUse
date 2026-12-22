using System.Text.Json.Nodes;
using LiveAgent.Core.Agent;
using LiveAgent.Core.Live;

namespace LiveAgent.Tests;

public class SpeechTests
{
    private sealed class FakeSpeaker : ISpeaker
    {
        public List<byte> Played { get; } = [];
        public List<string> Said { get; } = [];
        public int Cleared { get; private set; }
        public void Play(byte[] pcm) => Played.AddRange(pcm);
        public void Clear() => Cleared++;
        public Task DrainAsync(CancellationToken ct) => Task.CompletedTask;
        public Task SayAsync(string text, CancellationToken ct) { Said.Add(text); return Task.CompletedTask; }
    }

    private const string Finish = """{"toolCall":{"functionCalls":[{"id":"f","name":"finish","args":{"success":true,"summary":"已存檔"}}]}}""";
    private static string Audio(params byte[] pcm) => $"{{\"serverContent\":{{\"modelTurn\":{{\"parts\":[{{\"inlineData\":{{\"mimeType\":\"audio/pcm;rate=24000\",\"data\":\"{Convert.ToBase64String(pcm)}\"}}}}]}}}}}}";
    private const string Generated = """{"serverContent":{"generationComplete":true}}""";

    private readonly FakeSpeaker _speaker = new();

    /// <summary>A task that finishes at once, then the report; <paramref name="afterFinish"/> is the server's reaction to being asked to speak.</summary>
    private async Task<(RunResult, FakeServer)> Run(Action<FakeServer.Connection> afterFinish, bool hearAll = false, string beforeFinish = "")
    {
        var server = new FakeServer((c, m) =>
        {
            if (m["toolResponse"] is not null) { afterFinish(c); return; }
            if (beforeFinish.Length > 0) c.Say(beforeFinish);
            c.Say(Finish);
        });
        var desktop = new FakeDesktop();
        var meter = new TokenMeter(60000);
        await using var client = new LiveClient(server.Create, "k", new LiveSetup("m", "目標", [], MediaResolution.High, 16000, 8000));
        var loop = new AgentLoop(client, desktop, desktop, desktop, meter, new AgentOptions(), speaker: hearAll ? _speaker : null);
        var result = await loop.RunAsync(default);
        await new SpokenReport(client, meter, _speaker, FrameDelivery.FrameThenResponse) { Patience = TimeSpan.FromMilliseconds(200) }
            .RunAsync(result, loop.FinishCalls, default).WaitAsync(TimeSpan.FromSeconds(10));
        return (result, server);
    }

    [Fact]
    public async Task The_model_says_the_result_and_no_picture_is_sent_any_more()
    {
        var (_, server) = await Run(c => { c.Say(Audio(1, 2)); c.Say(Audio(3, 4)); c.Say(Generated); });
        Assert.Equal([1, 2, 3, 4], _speaker.Played);
        Assert.Empty(_speaker.Said);
        Assert.Contains("已存檔", server.Sent.Last()["toolResponse"]!["functionResponses"]![0]!["response"]!["result"]!.ToString());
        Assert.DoesNotContain(server.Sent, m => m["realtimeInput"] is not null);
    }

    [Fact]
    public async Task Windows_reads_the_result_when_the_model_stays_silent()
    {
        await Run(_ => { });
        Assert.Contains("已存檔", Assert.Single(_speaker.Said));
    }

    [Fact]
    public async Task Windows_reads_the_result_after_an_empty_turn()
    {
        await Run(c => c.Say("""{"serverContent":{"turnComplete":true}}"""));
        Assert.Single(_speaker.Said);
    }

    [Fact]
    public async Task Windows_reads_the_result_when_the_connection_breaks_during_the_speech()
    {
        var (result, _) = await Run(c => { c.Say(Audio(1, 2)); c.Drop(); });
        Assert.Equal(RunStatus.Done, result.Status);
        Assert.Single(_speaker.Said);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Speech_during_the_task_is_heard_only_when_chosen(bool all)
    {
        await Run(c => { c.Say(Audio(9, 9)); c.Say(Generated); }, all, Audio(1, 1));
        Assert.Equal(all ? [1, 1, 9, 9] : [9, 9], _speaker.Played);
    }

    [Fact]
    public async Task A_task_the_model_did_not_end_is_read_by_Windows()
    {
        await using var client = new LiveClient(() => throw new InvalidOperationException(), "k", new LiveSetup("m", "", [], MediaResolution.High, 1, 1));
        await new SpokenReport(client, new TokenMeter(1), _speaker, default).RunAsync(new RunResult(RunStatus.Failed, "沒有進展", 5, 0), [], default);
        Assert.Equal("任務未完成。沒有進展", Assert.Single(_speaker.Said));
    }

    [Fact]
    public void Damaged_or_other_data_is_not_played()
    {
        Assert.Null(LiveProtocol.Parse("""{"serverContent":{"modelTurn":{"parts":[{"inlineData":{"mimeType":"audio/pcm","data":"%%"}},{"inlineData":{"mimeType":"image/png","data":"AAAA"}},{"text":"x"}]}}}""")!.Audio);
    }

    [Fact]
    public void The_model_is_only_told_to_speak_when_it_will_be_heard()
    {
        Assert.Contains("不要說話、", AgentPrompt.Instruction("g", false));
        Assert.DoesNotContain("不要說話、", AgentPrompt.Instruction("g", false, speak: true));
    }
}

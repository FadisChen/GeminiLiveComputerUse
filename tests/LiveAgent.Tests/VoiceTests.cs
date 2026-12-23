using System.Text.Json.Nodes;
using LiveAgent.Core.Agent;
using LiveAgent.Core.Live;

namespace LiveAgent.Tests;

public class VoiceTests
{
    private const int F7 = 0x76;

    private sealed class Clock : TimeProvider
    {
        public long Ticks;
        public override long GetTimestamp() => Ticks;
        public override long TimestampFrequency => 1000;
    }

    [Fact]
    public void Holding_sends_and_tapping_types()
    {
        var clock = new Clock();
        var talk = new TalkKey(F7, clock);
        Assert.Equal((true, TalkEvent.Start), talk.OnKey(F7, true, false));
        Assert.Equal((true, (TalkEvent?)null), talk.OnKey(F7, true, false)); // auto-repeat
        clock.Ticks += 1000;
        Assert.Equal((true, TalkEvent.Send), talk.OnKey(F7, false, false));
        talk.OnKey(F7, true, false);
        clock.Ticks += 100;
        Assert.Equal((true, TalkEvent.Tap), talk.OnKey(F7, false, false));
    }

    [Fact]
    public void Other_keys_simulated_keys_and_a_disabled_key_pass_through()
    {
        var talk = new TalkKey(F7);
        Assert.Equal((false, (TalkEvent?)null), talk.OnKey(0x41, true, false));
        Assert.Equal((false, (TalkEvent?)null), talk.OnKey(F7, true, injected: true));
        talk.Enabled = false;
        Assert.Equal((false, (TalkEvent?)null), talk.OnKey(F7, true, false));
        talk.Enabled = true;
        // Still the same press: it belongs to the app that saw it go down.
        Assert.Equal((false, (TalkEvent?)null), talk.OnKey(F7, true, false));
        Assert.Equal((false, (TalkEvent?)null), talk.OnKey(F7, false, false));
    }

    [Fact]
    public void Disabling_while_held_still_takes_the_release()
    {
        var talk = new TalkKey(F7);
        talk.OnKey(F7, true, false);
        talk.Enabled = false;
        Assert.True(talk.OnKey(F7, false, false).Take);
    }

    [Fact]
    public void Silence_and_a_blip_are_not_an_instruction()
    {
        static byte[] Sound(int samples, short value) => Enumerable.Range(0, samples).SelectMany(_ => BitConverter.GetBytes(value)).ToArray();
        Assert.False(SpokenInput.Audible(Sound(16_000, 0)));
        Assert.False(SpokenInput.Audible(Sound(1_000, 5_000)));
        Assert.True(SpokenInput.Audible(Sound(16_000, -5_000)));
        Assert.Equal(short.MaxValue, SpokenInput.Peak(Sound(1, short.MinValue)));
    }

    [Fact]
    public void Only_a_voice_session_turns_the_servers_detection_off()
    {
        var setup = new LiveSetup("m", "i", [], MediaResolution.High, 1, 1);
        Assert.Null(JsonNode.Parse(LiveProtocol.Setup(setup, null))!["setup"]!["realtimeInputConfig"]);
        var voice = JsonNode.Parse(LiveProtocol.Setup(setup with { Voice = true }, null))!["setup"]!;
        Assert.True((bool)voice["realtimeInputConfig"]!["automaticActivityDetection"]!["disabled"]!);
    }

    // ---- the loop ------------------------------------------------------------------------------

    private readonly FakeDesktop _desktop = new();
    private readonly List<string> _goals = [];

    private static string Call(string name, string args = "{}") => $"{{\"toolCall\":{{\"functionCalls\":[{{\"id\":\"c\",\"name\":\"{name}\",\"args\":{args}}}]}}}}";
    private static readonly string SetGoal = Call("set_goal", """{"goal":"儲存檔案"}""");
    private static readonly string Click = Call("click", """{"x":500,"y":500,"target":"儲存"}""");
    private static readonly string Finish = Call("finish", """{"success":true,"summary":"好了"}""");

    /// <summary>The server answers each turn of the client with the next step.</summary>
    private async Task<(RunResult, FakeServer)> Run(params Action<FakeServer.Connection>[] steps)
    {
        var queue = new Queue<Action<FakeServer.Connection>>(steps);
        var server = new FakeServer((c, m) =>
        {
            var turn = m["toolResponse"] is not null || m["clientContent"] is not null || m["realtimeInput"]?["activityEnd"] is not null;
            if (turn && queue.TryDequeue(out var step)) step(c);
        });
        var setup = new LiveSetup("m", "聽目標", AgentPrompt.VoiceTools(), MediaResolution.High, 16000, 8000) { Voice = true };
        await using var client = new LiveClient(server.Create, "k", setup);
        var options = new AgentOptions
        {
            DryRun = false, VerifySuccess = false, SettleFirst = TimeSpan.Zero, AfterApproval = TimeSpan.Zero,
            SettlePoll = TimeSpan.FromMilliseconds(1), SettleMax = TimeSpan.FromMilliseconds(20), ReplyTimeout = TimeSpan.FromMilliseconds(300),
        };
        var goals = new GoalSource(goal => "目標是：" + goal, Speech: new byte[5000], OnGoal: _goals.Add);
        var loop = new AgentLoop(client, _desktop, _desktop, _desktop, new TokenMeter(60000), options, goals: goals);
        return (await loop.RunAsync(default).WaitAsync(TimeSpan.FromSeconds(20)), server);
    }

    private static Action<FakeServer.Connection> Say(string json) => c => c.Say(json);
    private static string Instruction(FakeServer.Connection c) => c.Setup!["systemInstruction"]!["parts"]![0]!["text"]!.ToString();

    [Fact]
    public async Task The_speech_is_one_turn_and_the_task_runs_in_a_session_like_a_typed_one()
    {
        var (result, server) = await Run(Say(SetGoal), Say(Click), Say(Finish));
        Assert.Equal((RunStatus.Done, 1), (result.Status, result.Steps)); // writing the goal down is not a step
        Assert.Equal(["儲存檔案"], _goals);
        var sent = server.Sent.ToList();
        Assert.NotNull(sent[1]["realtimeInput"]!["activityStart"]);
        Assert.Equal("audio/pcm;rate=16000", sent[2]["realtimeInput"]!["audio"]!["mimeType"]!.ToString());
        Assert.NotNull(sent[4]["realtimeInput"]!["activityEnd"]);
        Assert.Equal(2, server.Connections.Count);
        var task = server.Connections[1];
        Assert.Equal("目標是：儲存檔案", Instruction(task));
        Assert.Null(task.Setup!["realtimeInputConfig"]);
        Assert.DoesNotContain("set_goal", task.Setup!["tools"]!.ToJsonString());
        Assert.NotNull(sent[6]["clientContent"]!["turns"]![0]!["parts"]![0]!["inlineData"]);
    }

    [Fact]
    public async Task Nothing_is_done_before_the_goal_is_written_down()
    {
        var (result, server) = await Run(Say(Click), Say(SetGoal), Say(Finish));
        Assert.Equal(RunStatus.Done, result.Status);
        Assert.Empty(_desktop.Executed);
        Assert.Contains(server.Sent, m => m["toolResponse"]?["functionResponses"]![0]!["response"]!["error"]?.ToString().Contains("set_goal") == true);
    }

    [Fact]
    public async Task Words_that_were_not_understood_end_the_task_without_guessing()
    {
        var (result, _) = await Run(Say(Call("set_goal", """{"goal":"  "}""")));
        Assert.Equal(RunStatus.Failed, result.Status);
        Assert.Contains("再說一次", result.Summary);
        Assert.Empty(_desktop.Executed);
    }

    [Fact]
    public async Task A_lost_connection_after_the_goal_keeps_it()
    {
        var (result, server) = await Run(Say(SetGoal), c => c.Drop(), Say(Finish));
        Assert.Equal(RunStatus.Done, result.Status);
        Assert.Equal("目標是：儲存檔案", Instruction(server.Connections[^1]));
        Assert.Single(server.Sent, m => m["realtimeInput"]?["activityEnd"] is not null);
    }

    [Fact]
    public async Task Before_the_goal_a_new_connection_hears_the_speech_again()
    {
        var (result, server) = await Run(c => c.Drop(), Say(SetGoal), Say(Finish));
        Assert.Equal(RunStatus.Done, result.Status);
        Assert.NotNull(server.Connections[1].Setup!["realtimeInputConfig"]); // the second try at the speech
        Assert.Equal(2, server.Sent.Count(m => m["realtimeInput"]?["activityEnd"] is not null));
    }
}

using LiveAgent.Core.Agent;
using LiveAgent.Core.Live;

namespace LiveAgent.Tests;

public class SteerTests
{
    private readonly FakeDesktop _desktop = new();
    private readonly Interjection _interjection = new();
    private readonly List<string> _goals = [];

    private static string Call(string name, string args) => $"{{\"toolCall\":{{\"functionCalls\":[{{\"id\":\"c\",\"name\":\"{name}\",\"args\":{args}}}]}}}}";
    private static readonly string Click = Call("click", """{"x":500,"y":500,"target":"儲存"}""");
    private static readonly string Finish = Call("finish", """{"success":true,"summary":"好了"}""");
    private static Action<FakeServer.Connection> Say(string json) => c => c.Say(json);
    private static string Instruction(FakeServer.Connection c) => c.Setup!["systemInstruction"]!["parts"]![0]!["text"]!.ToString();

    private async Task<(RunResult, FakeServer)> Run(params Action<FakeServer.Connection>[] steps)
    {
        var queue = new Queue<Action<FakeServer.Connection>>(steps);
        var server = new FakeServer((c, m) =>
        {
            var turn = m["toolResponse"] is not null || m["clientContent"] is not null || m["realtimeInput"]?["activityEnd"] is not null;
            if (turn && queue.TryDequeue(out var step)) step(c);
        });
        await using var client = new LiveClient(server.Create, "k", new LiveSetup("m", "目標是：原本", AgentPrompt.Tools(), MediaResolution.High, 16000, 8000));
        var options = new AgentOptions
        {
            DryRun = false, VerifySuccess = false, SettleFirst = TimeSpan.Zero, AfterApproval = TimeSpan.Zero,
            SettlePoll = TimeSpan.FromMilliseconds(1), SettleMax = TimeSpan.FromMilliseconds(20), ReplyTimeout = TimeSpan.FromMilliseconds(300),
        };
        var goals = new GoalSource(goal => "目標是：" + goal, "原本", OnGoal: _goals.Add, Interjection: _interjection);
        var loop = new AgentLoop(client, _desktop, _desktop, _desktop, new TokenMeter(60000), options, goals: goals);
        return (await loop.RunAsync(default).WaitAsync(TimeSpan.FromSeconds(20)), server);
    }

    /// <summary>The user starts speaking while the model decides, and is done a moment later.</summary>
    private Action<FakeServer.Connection> Interrupt(string next, Said? said) => c =>
    {
        _interjection.Begin();
        _ = Task.Run(async () =>
        {
            await Task.Delay(200);
            Assert.Empty(_desktop.Executed); // nothing happens while the user speaks
            if (said is null) _interjection.Cancel();
            else _interjection.Send(said);
        });
        c.Say(next);
    };

    [Fact]
    public async Task A_typed_addition_drops_the_pending_action_and_starts_a_session_with_both()
    {
        var (result, server) = await Run(Interrupt(Click, new Said("改存到桌面", null)), Say(Finish));
        Assert.Equal(RunStatus.Done, result.Status);
        Assert.Empty(_desktop.Executed);
        Assert.Equal(2, server.Connections.Count);
        Assert.Contains("原本", Instruction(server.Connections[1]));
        Assert.Contains("改存到桌面", Instruction(server.Connections[1]));
    }

    [Fact]
    public async Task Cancelling_goes_on_in_the_same_session()
    {
        var (result, server) = await Run(Interrupt(Click, null), Say(Finish));
        Assert.Equal(RunStatus.Done, result.Status);
        Assert.Single(_desktop.Executed);
        Assert.Single(server.Connections);
    }

    [Fact]
    public async Task A_finish_that_comes_while_the_user_speaks_does_not_end_the_task()
    {
        var (result, _) = await Run(Interrupt(Finish, new Said("再存一次", null)), Say(Click), Say(Finish));
        Assert.Equal((RunStatus.Done, 1), (result.Status, result.Steps));
    }

    [Fact]
    public async Task A_spoken_addition_is_written_down_first_and_then_carried_out()
    {
        var update = Call("set_goal", """{"goal":"原本，而且要存到桌面"}""");
        var (result, server) = await Run(Interrupt(Click, new Said(null, new byte[5000])), Say(update), Say(Finish));
        Assert.Equal(RunStatus.Done, result.Status);
        Assert.Equal(["原本，而且要存到桌面"], _goals);
        Assert.Equal(3, server.Connections.Count);
        Assert.NotNull(server.Connections[1].Setup!["realtimeInputConfig"]);
        Assert.Contains("原本", Instruction(server.Connections[1]));
        Assert.Null(server.Connections[2].Setup!["realtimeInputConfig"]);
        Assert.Equal("目標是：原本，而且要存到桌面", Instruction(server.Connections[2]));
    }

    [Fact]
    public async Task An_addition_that_was_not_understood_keeps_the_old_goal()
    {
        var unclear = Call("finish", """{"success":false,"summary":"聽不清楚"}""");
        var (result, server) = await Run(Interrupt(Click, new Said(null, new byte[5000])), Say(unclear), Say(Finish));
        Assert.Equal(RunStatus.Done, result.Status);
        Assert.Equal("目標是：原本", Instruction(server.Connections[2]));
    }
}

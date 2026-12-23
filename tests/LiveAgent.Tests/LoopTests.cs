using System.Text.Json.Nodes;
using LiveAgent.Core.Agent;
using LiveAgent.Core.Live;

namespace LiveAgent.Tests;

public class LoopTests
{
    private readonly FakeDesktop _desktop = new();
    private const string Handle = """{"sessionResumptionUpdate":{"newHandle":"h1","resumable":true}}""";

    private static string Call(string id, string name, string args = "{}") =>
        $"{{\"toolCall\":{{\"functionCalls\":[{{\"id\":\"{id}\",\"name\":\"{name}\",\"args\":{args}}}]}}}}";
    private static string Click(string id, int x = 500, string target = "儲存") => Call(id, "click", $"{{\"x\":{x},\"y\":500,\"target\":\"{target}\"}}");
    private static readonly string Finish = Call("end", "finish", """{"success":true,"summary":"好了"}""");

    private async Task<(RunResult Result, FakeServer Server)> Run(Action<FakeServer.Connection, JsonObject, int> reply, AgentOptions? options = null, CancellationToken ct = default)
    {
        var n = 0;
        var server = new FakeServer((c, m) => { if (m["realtimeInput"] is null) reply(c, m, ++n); });
        await using var client = new LiveClient(server.Create, "k", new LiveSetup("m", "目標", [], MediaResolution.High, 16000, 8000));
        var quick = (options ?? new AgentOptions { DryRun = false }) with
        {
            VerifySuccess = false, // FinishTests covers the check
            SettleFirst = TimeSpan.Zero, AfterApproval = TimeSpan.Zero, SettlePoll = TimeSpan.FromMilliseconds(1), SettleMax = TimeSpan.FromMilliseconds(20), ReplyTimeout = TimeSpan.FromMilliseconds(300),
        };
        var loop = new AgentLoop(client, _desktop, _desktop, _desktop, new TokenMeter(60000), quick);
        return (await loop.RunAsync(ct).WaitAsync(TimeSpan.FromSeconds(20)), server);
    }

    [Fact]
    public async Task Acts_then_sends_the_new_frame_with_the_result()
    {
        var (result, server) = await Run((c, _, n) => c.Say(n == 1 ? Click("a") : Finish));
        Assert.Equal(RunStatus.Done, result.Status);
        Assert.Single(_desktop.Executed);
        var sent = server.Sent.ToList();
        Assert.NotNull(sent[1]["clientContent"]!["turns"]![0]!["parts"]![0]!["inlineData"]);
        var answer = sent[2]["toolResponse"]!["functionResponses"]![0]!;
        Assert.Equal("a", answer["id"]!.ToString());
        Assert.NotNull(answer["parts"]![0]!["inlineData"]);
    }

    [Fact]
    public async Task Uncertain_dispatch_stops_before_a_second_click()
    {
        _desktop.ExecutionResult = new(false, "結果待確認") { Uncertain = true };
        var (result, _) = await Run((c, _, _) => c.Say(Click("a")));
        Assert.Equal(RunStatus.Cancelled, result.Status);
        Assert.Equal("結果待確認", result.Summary);
        Assert.Single(_desktop.Executed);
    }

    [Fact]
    public async Task Dry_run_never_acts_or_asks()
    {
        _desktop.Element = null;
        var (result, _) = await Run((c, _, n) => c.Say(n == 1 ? Click("a") : Finish), new AgentOptions());
        Assert.Equal(RunStatus.Done, result.Status);
        Assert.StartsWith("【試行】", result.Summary);
        Assert.Empty(_desktop.Executed);
        Assert.Empty(_desktop.Asked);
    }

    [Fact]
    public async Task A_result_lost_with_the_connection_travels_in_the_recap_and_is_not_done_again()
    {
        FakeServer.Connection? first = null;
        _desktop.OnExecute = _ => { _desktop.OnExecute = null; first!.Drop(); };
        JsonObject? recap = null;
        var (result, server) = await Run((c, m, n) =>
        {
            first ??= c;
            switch (n)
            {
                case 1: c.Say(Handle); c.Say(Click("a")); break;
                case 2: recap = m; c.Say(Click("b", 505)); break; // the model tries the same thing
                default: c.Say(Finish); break;
            }
        });
        Assert.Equal(RunStatus.Done, result.Status);
        Assert.Equal(1, result.Resyncs);
        Assert.Single(_desktop.Executed);
        Assert.Contains("不要重複執行", recap!["clientContent"]!["turns"]![0]!["parts"]![1]!["text"]!.ToString());
        Assert.Equal("h1", server.Connections[1].Setup!["sessionResumption"]!["handle"]!.ToString());
        Assert.Contains("已經執行過", server.Sent.Last(m => m["toolResponse"] is not null).ToJsonString(new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }

    private static string Usage(int prompt) => $"{{\"usageMetadata\":{{\"promptTokenCount\":{prompt},\"totalTokenCount\":{prompt}}}}}";
    private static string? Reminder(JsonObject m) => m["toolResponse"]?["functionResponses"]?[0]?["response"]?["reminder"]?.ToString();

    [Fact]
    public async Task Reminds_the_model_once_after_the_context_was_compressed()
    {
        _desktop.OnExecute = _ => _desktop.Shade ^= 64;
        int[] prompts = [9000, 15000, 8000, 8500];
        var (result, server) = await Run((c, _, n) =>
        {
            if (n > prompts.Length) { c.Say(Finish); return; }
            c.Say(Usage(prompts[n - 1]));
            c.Say(n == 1 ? Call("c1", "click", """{"x":40,"y":500,"target":"儲存","progress":"已填好第一頁，剩第二頁"}""") : Click("c" + n, n * 40));
        });
        Assert.Equal(RunStatus.Done, result.Status);
        var reminders = server.Sent.Where(m => m["toolResponse"] is not null).Select(Reminder).ToList();
        Assert.Equal([false, false, true, false], reminders.Select(r => r is not null));
        Assert.Contains("已填好第一頁，剩第二頁", reminders[2]);
        Assert.Contains("已執行 3 個動作", reminders[2]);
    }

    [Fact]
    public async Task Progress_notes_survive_a_lost_connection_and_drops_do_not_count_as_being_stuck()
    {
        // Every action is followed by a drop, and the model then repeats it: refused, but not a sign of being stuck.
        var recaps = new List<string>();
        FakeServer.Connection? link = null;
        _desktop.OnExecute = _ => { _desktop.Shade ^= 64; link!.Drop(); };
        var clicks = 0;
        var (result, _) = await Run((c, m, n) =>
        {
            link = c;
            if (m["clientContent"] is not null && n > 1) recaps.Add(m["clientContent"]!["turns"]![0]!["parts"]![1]!["text"]!.ToString());
            if (_desktop.Executed.Count >= 3) { c.Say(Finish); return; }
            if (n == 1 || m["toolResponse"] is not null) clicks++;
            c.Say(Call("c" + n, "click", $"{{\"x\":{clicks * 40},\"y\":500,\"target\":\"儲存\",\"progress\":\"階段 {clicks}\"}}"));
        });
        Assert.Equal((RunStatus.Done, 3), (result.Status, result.Resyncs));
        Assert.Contains("你先前記下的進度：階段 3", recaps[^1]);
    }

    [Fact]
    public async Task Moves_to_a_new_connection_after_goAway()
    {
        var (result, server) = await Run((c, _, n) =>
        {
            if (n == 1) { c.Say(Handle); c.Say("""{"goAway":{"timeLeft":"50s"}}"""); c.Say(Click("a")); }
            else c.Say(Finish);
        });
        Assert.Equal(RunStatus.Done, result.Status);
        Assert.Equal(2, server.Connections.Count);
        Assert.Single(_desktop.Executed);
    }

    [Fact]
    public async Task Does_not_act_when_the_screen_changed_after_the_decision()
    {
        var (_, server) = await Run((c, _, n) => { if (n == 1) { _desktop.Shade = 200; c.Say(Click("a")); } else c.Say(Finish); });
        Assert.Empty(_desktop.Executed);
        Assert.Contains(server.Sent, m => m["toolResponse"]?["functionResponses"]![0]!["parts"] is not null);
    }

    [Fact]
    public async Task Does_not_press_keys_into_another_window()
    {
        await Run((c, _, n) => { if (n == 1) { _desktop.Foreground = 2; c.Say(Call("a", "press_keys", """{"keys":"ctrl+a"}""")); } else c.Say(Finish); });
        Assert.Empty(_desktop.Executed);
    }

    [Theory]
    [InlineData("複製", "退格鍵", "複製")]
    [InlineData("按上一頁", "下一頁按鈕", "上一頁")]
    [InlineData("按下一頁", "上一頁按鈕", "下一頁")]
    public async Task Wrong_button_returns_fresh_coordinates_then_only_the_corrected_click_runs(string label, string wrong, string correct)
    {
        _desktop.Element = _desktop.Element! with { Name = wrong };
        var (_, server) = await Run((c, _, n) =>
        {
            if (n == 2) _desktop.Element = _desktop.Element! with { Name = correct };
            c.Say(n switch { 1 => Click("a", target: label), 2 => Click("b", 620, label), _ => Finish });
        }, new AgentOptions { DryRun = false, Confirm = ConfirmMode.Important });

        Assert.Equal(620, Assert.IsType<ClickAction>(Assert.Single(_desktop.Executed)).Target.X);
        Assert.Empty(_desktop.Asked);
        var answer = server.Sent.ElementAt(2)["toolResponse"]!["functionResponses"]![0]!;
        Assert.NotNull(answer["parts"]);
        Assert.Contains(wrong, answer["response"]!["error"]!.ToString());
        Assert.Equal("清單", answer["response"]!["elements"]!.ToString());
    }

    [Fact]
    public async Task Foreground_switch_blocks_click_even_if_pixels_are_identical()
    {
        _desktop.OnAsk = () => _desktop.Foreground = 2;
        await Run((c, _, n) => c.Say(n == 1 ? Click("a", target: "刪除") : Finish));
        Assert.Single(_desktop.Asked);
        Assert.Empty(_desktop.Executed);
    }

    [Fact]
    public async Task Important_mode_still_asks_before_deleting()
    {
        await Run((c, _, n) => c.Say(n == 1 ? Click("a", target: "刪除") : Finish), new AgentOptions { DryRun = false, Confirm = ConfirmMode.Important });
        Assert.Single(_desktop.Asked);
    }

    [Fact]
    public async Task A_refused_confirmation_stops_the_task()
    {
        _desktop.Answer = false;
        var (result, _) = await Run((c, _, _) => c.Say(Click("a", target: "刪除")));
        Assert.Equal(RunStatus.Cancelled, result.Status);
        Assert.Single(_desktop.Asked);
        Assert.Empty(_desktop.Executed);
    }

    [Fact]
    public async Task Does_not_act_on_a_call_cancelled_during_the_confirmation()
    {
        FakeServer.Connection? link = null;
        _desktop.OnAsk = () => link!.Say("""{"toolCallCancellation":{"ids":["a"]}}""");
        await Run((c, _, n) => { link = c; c.Say(n == 1 ? Click("a", target: "刪除") : Finish); });
        Assert.Empty(_desktop.Executed);
    }

    [Fact]
    public async Task Stopping_during_a_confirmation_prevents_the_action()
    {
        using var stop = new CancellationTokenSource();
        _desktop.OnAsk = stop.Cancel;
        var (result, _) = await Run((c, _, _) => c.Say(Click("a", target: "刪除")), ct: stop.Token);
        Assert.Equal(RunStatus.Cancelled, result.Status);
        Assert.Empty(_desktop.Executed);
    }

    [Fact]
    public async Task Asks_at_the_step_limit_and_again_after_as_many_more()
    {
        _desktop.OnExecute = _ => _desktop.Shade ^= 64;
        _desktop.Continue.Enqueue(true);
        _desktop.Continue.Enqueue(false);
        var (result, _) = await Run((c, _, n) => c.Say(Click("c" + n, n * 40)), new AgentOptions { DryRun = false, MaxSteps = 3 });
        Assert.Equal((RunStatus.Cancelled, 6), (result.Status, _desktop.Executed.Count));
        Assert.Empty(_desktop.Continue);
    }

    [Fact]
    public async Task Stops_when_the_screen_no_longer_changes()
    {
        var (result, _) = await Run((c, _, n) => c.Say(Click("c" + n, n * 40)));
        Assert.Equal((RunStatus.Failed, 5), (result.Status, _desktop.Executed.Count));
        Assert.Contains("沒有進展", result.Summary);
    }

    [Fact]
    public async Task Stops_when_requests_never_make_sense_even_in_a_dry_run()
    {
        var (result, _) = await Run((c, _, n) => c.Say(Call("c" + n, "nonsense")), new AgentOptions());
        Assert.Contains("沒有進展", result.Summary);
    }

    [Fact]
    public async Task A_dry_run_is_not_stuck_because_nothing_changes()
    {
        var (result, _) = await Run((c, _, n) => c.Say(n <= 9 ? Click("c" + n, n * 40) : Finish), new AgentOptions());
        Assert.Equal((RunStatus.Done, 9), (result.Status, result.Steps));
    }

    [Fact]
    public async Task Gives_up_on_a_model_that_only_talks()
    {
        var (result, _) = await Run((c, _, _) => c.Say("""{"serverContent":{"turnComplete":true}}"""));
        Assert.Equal(RunStatus.Failed, result.Status);
    }

    [Fact]
    public async Task Only_the_first_of_several_calls_runs()
    {
        var (_, server) = await Run((c, _, n) => c.Say(n == 1
            ? """{"toolCall":{"functionCalls":[{"id":"a","name":"wait","args":{"seconds":1}},{"id":"b","name":"wait","args":{"seconds":1}}]}}""" : Finish));
        Assert.Single(_desktop.Executed);
        Assert.Equal(2, server.Sent.Single(m => m["toolResponse"] is not null)["toolResponse"]!["functionResponses"]!.AsArray().Count);
    }
}

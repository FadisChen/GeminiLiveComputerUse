using System.Text;
using System.Text.Json.Nodes;
using LiveAgent.Core.Live;

namespace LiveAgent.Core.Agent;

public enum RunStatus { Done, Failed, Cancelled }

public sealed record RunResult(RunStatus Status, string Summary, int Steps, int Resyncs);

public sealed record AgentOptions
{
    public bool DryRun { get; init; } = true;
    public ConfirmMode Confirm { get; init; } = ConfirmMode.All;
    /// <summary>Ask the model to check a success against the screen before the task ends.</summary>
    public bool VerifySuccess { get; init; } = true;
    /// <summary>After this many steps the user is asked whether to go on, and again after as many more.</summary>
    public int MaxSteps { get; init; } = 100;
    public FrameDelivery Delivery { get; init; } = FrameDelivery.ResponsePart;
    public TimeSpan ReplyTimeout { get; init; } = TimeSpan.FromSeconds(45);
    /// <summary>First pause after an action; then the screen is polled until it stops changing.</summary>
    public TimeSpan SettleFirst { get; init; } = TimeSpan.FromMilliseconds(400);
    /// <summary>After a confirmation: the dialog fades out and the focus returns before the screen is compared.</summary>
    public TimeSpan AfterApproval { get; init; } = TimeSpan.FromMilliseconds(400);
    public TimeSpan SettlePoll { get; init; } = TimeSpan.FromMilliseconds(250);
    public TimeSpan SettleMax { get; init; } = TimeSpan.FromSeconds(3);
}

/// <summary>
/// Where the goal comes from and how it can change: typed or spoken at the start, and added to during the task.
/// <paramref name="InstructionFor"/> makes the system instruction for a goal; <paramref name="OnGoal"/> shows a goal the
/// model wrote down, before anything is done for it.
/// </summary>
public sealed record GoalSource(Func<string, string> InstructionFor, string? Typed = null, byte[]? Speech = null,
    Action<string>? OnGoal = null, Interjection? Interjection = null);

/// <summary>One attempted action, for the console and the run log.</summary>
public sealed record StepRecord(int Step, string Description, string Log, string Outcome, bool Performed, string? Element, int ContextTokens, int TokensPerMinute)
{
    public long ReceiveMs { get; init; }
    public long ActionMs { get; init; }
    public long SettleMs { get; init; }
}

/// <summary>
/// Look → decide → check → act → look again, until the model finishes or a limit is reached. Runs one action at a time and
/// keeps its own record of what was done, so a lost connection never makes it do something twice.
/// </summary>
public sealed class AgentLoop(LiveClient client, IScreen screen, IExecutor executor, IApprovalGate approvals, TokenMeter meter,
    AgentOptions options, TimeProvider? time = null, Action<string>? status = null, Action<StepRecord>? onStep = null,
    GoalSource? goals = null)
{
    private const double StaleShare = 0.15;
    private const double SettledShare = 0.002;
    private const double CompressedShare = 0.75;
    private const int MaxNudges = 2;
    private const int MaxNotes = 300;
    private const int MaxChecks = 3;
    /// <summary>The summary when a spoken goal could not be made out; it needs no further explanation.</summary>
    public const string NotHeard = "沒有聽清楚要做什麼，請再說一次。";
    private const string Opening = "這是目前的螢幕。請依目標呼叫第一個工具。";
    private static readonly TimeSpan TurnGrace = TimeSpan.FromSeconds(5);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly List<string> _performed = [];
    private ProgressWatch _progress = new();
    private int _limit = options.MaxSteps;
    private Frame _frame = null!;
    private AgentAction? _last;
    private AgentAction? _guard;
    private string? _lastOutcome;
    private string? _notes;
    private int _lastPrompt;
    private bool _forgot;
    private int _steps;
    private TimeSpan _receiveTime;
    /// <summary>How many actions had been performed when the model was last asked to check its success.</summary>
    private int _checked;
    private int _checks;
    private int _resyncs;
    /// <summary>The goal in words; null while it is only in the first recording.</summary>
    private string? _goal = goals?.Typed;
    /// <summary>The recording the current session is writing down; null in a session that carries the task out.</summary>
    private byte[]? _hearing = goals?.Speech;

    /// <summary>The calls with which the model ended the task; they are not answered yet.</summary>
    public IReadOnlyList<ToolCall> FinishCalls { get; private set; } = [];

    private sealed record Outcome(string Message, bool Ok, bool Performed, string? Stop = null, bool ConnectionFault = false, bool Superseded = false, string? Elements = null);

    public async Task<RunResult> RunAsync(CancellationToken ct)
    {
        try
        {
            await client.ConnectAsync(ct).ConfigureAwait(false);
            _frame = screen.Capture();
            // A spoken task sends the speech alone: the picture goes to the session that carries it out.
            if (_hearing is null) client.SendTurn(Opening, _frame.Jpeg);
            else client.SendSpeech(_hearing);
            return await LoopAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return End(RunStatus.Cancelled, "已停止任務。"); }
        catch (LiveClosedException e) { return End(RunStatus.Failed, "連線無法使用：" + e.Message); }
        catch (ScreenUnavailableException e) { return End(RunStatus.Failed, e.Message); }
    }

    private async Task<RunResult> LoopAsync(CancellationToken ct)
    {
        var nudges = 0;
        var turnEnded = false;
        while (true)
        {
            Inbound? inbound;
            var receiving = _time.GetTimestamp();
            try { inbound = await client.ReceiveAsync(turnEnded ? TurnGrace : options.ReplyTimeout, ct).ConfigureAwait(false); }
            catch (LiveClosedException e) when (e.Kind != CloseKind.Fatal)
            {
                await ResyncAsync(e.Message, ct).ConfigureAwait(false);
                turnEnded = false;
                continue;
            }

            _receiveTime += _time.GetElapsedTime(receiving);
            if (inbound is null)
            {
                // Silence while the user is speaking up is not the model's fault.
                if (await SteerAsync(ct).ConfigureAwait(false))
                {
                    (nudges, turnEnded) = (0, false);
                    continue;
                }
                if (++nudges > MaxNudges) return End(RunStatus.Failed, "模型沒有呼叫工具，任務停止。");
                // A turn that ended without a call needs a push; plain silence more likely means a stuck connection.
                if (!turnEnded && nudges > 1) await ResyncAsync("模型沒有回應", ct).ConfigureAwait(false);
                else
                {
                    status?.Invoke("提醒模型呼叫工具");
                    await PaceAsync(ct).ConfigureAwait(false);
                    client.SendTurn("請直接呼叫一個工具執行下一步，或用 finish 結束。", null);
                }
                turnEnded = false;
                continue;
            }

            var message = inbound.Message;
            if (message.Usage is { } usage)
            {
                meter.Record(inbound.Epoch, usage);
                // The context only ever grows, except when the server drops its oldest part.
                if (usage.Prompt > 0)
                {
                    if (usage.Prompt < _lastPrompt * CompressedShare) _forgot = true;
                    _lastPrompt = usage.Prompt;
                }
            }
            if (!string.IsNullOrWhiteSpace(message.Transcript)) status?.Invoke("模型：" + message.Transcript.Trim());
            if (message.ToolCalls.Count > 0)
            {
                nudges = 0;
                turnEnded = false;
                if (await HandleAsync(message.ToolCalls, ct).ConfigureAwait(false) is { } end) return end;
            }
            else if (message.TurnComplete && inbound.Epoch == client.Epoch) turnEnded = true;
        }
    }

    private async Task<RunResult?> HandleAsync(IReadOnlyList<ToolCall> calls, CancellationToken ct)
    {
        var call = calls[0];
        // Before anything, also before finish: what the user adds can change what the call should be.
        if (await SteerAsync(ct).ConfigureAwait(false)) return null;
        if (_hearing is not null && await HandleGoalAsync(calls, ct).ConfigureAwait(false) is { Handled: true } heard) return heard.End;
        var parsed = ActionParser.Parse(call.Name, call.Args);
        if (parsed.Action is FinishAction finish)
        {
            // A claim of success is checked once against the screen as it is now, and again after further actions.
            if (finish.Success && options.VerifySuccess && !options.DryRun && _checked != _performed.Count && _checks < MaxChecks)
            {
                await AskToVerifyAsync(calls, ct).ConfigureAwait(false);
                return null;
            }
            FinishCalls = calls;
            return End(finish.Success ? RunStatus.Done : RunStatus.Failed, (options.DryRun ? "【試行】" : "") + finish.Summary);
        }

        if (call.Args["progress"]?.ToString().ReplaceLineEndings(" ").Trim() is { Length: > 0 } notes)
            _notes = notes.Length > MaxNotes ? notes[..MaxNotes] : notes;
        var before = _frame;
        Outcome outcome;
        if (parsed.Action is not { } action) outcome = new(parsed.Error!, false, false);
        else
        {
            if (_steps >= _limit)
            {
                status?.Invoke($"已執行 {_steps} 步，等待你決定是否繼續");
                if (!await approvals.ContinueAsync(_steps, options.MaxSteps, ct).ConfigureAwait(false))
                    return End(RunStatus.Cancelled, $"已執行 {_steps} 步，沒有選擇繼續，任務未完成。");
                _limit += options.MaxSteps;
                await Task.Delay(options.AfterApproval, _time, ct).ConfigureAwait(false);
            }
            _steps++;
            var started = _time.GetTimestamp();
            var (result, element) = await StepAsync(call, action, ct).ConfigureAwait(false);
            var actionTime = _time.GetElapsedTime(started);
            outcome = result;
            if (outcome.Performed)
            {
                _performed.Add(action.Describe());
                _last = action;
                _lastOutcome = outcome.Message;
            }
            var settling = _time.GetTimestamp();
            try
            {
                if (outcome.Performed) await SettleAsync(action, ct).ConfigureAwait(false);
            }
            finally
            {
                // Preserve the execution record even if capture fails or Esc interrupts settling.
                onStep?.Invoke(new StepRecord(_steps, action.Describe(), action.Log(), outcome.Message, outcome.Performed, element, meter.LastTurn, meter.InWindow())
                {
                    ReceiveMs = (long)_receiveTime.TotalMilliseconds,
                    ActionMs = (long)actionTime.TotalMilliseconds,
                    SettleMs = (long)_time.GetElapsedTime(settling).TotalMilliseconds,
                });
            }
            _receiveTime = TimeSpan.Zero;
            if (outcome.Stop is { } stop) return End(RunStatus.Cancelled, stop);
            // The session that asked for this action is gone.
            if (outcome.Superseded) return null;
        }

        // Nothing changes in a dry run, except that requests can still make no sense.
        // A step lost to the connection says nothing about the task.
        bool? changed = outcome.ConnectionFault || (options.DryRun && outcome.Ok) ? null : outcome.Performed && ProgressWatch.Changed(before, _frame);
        if (_progress.After(parsed.Action, changed) is { } stuck)
            // A listing is screen content and no use to the user.
            return End(RunStatus.Failed, $"{stuck}，任務停止。" + (parsed.Action is ListElementsAction ? "" : $"最後的結果：{outcome.Message}"));
        // The call cannot be answered on a connection that is gone or going: the result travels in the resync instead.
        if (!client.Connected || client.GoAway)
        {
            await ResyncAsync(client.GoAway ? "伺服器要求換線" : "連線中斷", ct).ConfigureAwait(false);
            return null;
        }
        var response = new JsonObject { [outcome.Ok ? "result" : "error"] = outcome.Message };
        if (outcome.Elements is { } elements) response["elements"] = elements;
        var answers = new List<(ToolCall, JsonObject)> { (call, response) };
        foreach (var extra in calls.Skip(1))
            answers.Add((extra, new JsonObject { ["error"] = "一次只能執行一個動作，這個動作沒有執行。" }));
        if (_forgot)
        {
            _forgot = false;
            status?.Invoke("較早的對話已被壓縮，附上進度摘要");
            response["reminder"] = "較早的對話已被移除。" + History();
        }
        await PaceAsync(ct).ConfigureAwait(false);
        client.SendToolResponse(answers, _frame.Id != before.Id ? _frame.Jpeg : null, options.Delivery);
        return null;
    }

    /// <summary>A session that hears a recording: nothing is done until the goal is written down and shown.</summary>
    private async Task<(bool Handled, RunResult? End)> HandleGoalAsync(IReadOnlyList<ToolCall> calls, CancellationToken ct)
    {
        var call = calls[0];
        var finishing = call.Name == "finish";
        var goal = call.Name == AgentPrompt.SetGoalName ? call.Args["goal"]?.ToString().ReplaceLineEndings(" ").Trim() : null;
        if (call.Name != AgentPrompt.SetGoalName && !finishing)
        {
            if (!client.Connected || client.GoAway)
            {
                await ResyncAsync(client.GoAway ? "伺服器要求換線" : "連線中斷", ct).ConfigureAwait(false);
                return (true, null);
            }
            await PaceAsync(ct).ConfigureAwait(false);
            client.SendToolResponse(calls.Select(c => (c, new JsonObject { ["error"] = "請先呼叫 set_goal 寫下使用者的目標。" })).ToList(), null, options.Delivery);
            return (true, null);
        }
        if (string.IsNullOrEmpty(goal))
        {
            // An addition that was not understood changes nothing.
            if (_goal is { } old)
            {
                status?.Invoke("沒有聽清楚補充的指示，照原本的目標繼續");
                await CarryOutAsync(old, ct).ConfigureAwait(false);
                return (true, null);
            }
            // finish passes: it is how the model says it could not make out the words.
            return finishing ? (false, null) : (true, End(RunStatus.Failed, NotHeard));
        }
        await CarryOutAsync(goal, ct).ConfigureAwait(false);
        return (true, null);
    }

    /// <summary>A new session, set up as for a typed goal, that does the rest of the work.</summary>
    private async Task CarryOutAsync(string goal, CancellationToken ct)
    {
        _goal = goal;
        _hearing = null;
        goals!.OnGoal?.Invoke(goal);
        client.Restart(goals.InstructionFor(goal), AgentPrompt.Tools());
        await client.ConnectAsync(ct).ConfigureAwait(false);
        (_lastPrompt, _forgot) = (0, false);
        _frame = screen.Capture();
        await PaceAsync(ct).ConfigureAwait(false);
        client.SendTurn(_performed.Count == 0 ? Opening : "使用者更新了指示。" + History() + "附上目前的螢幕，請依它判斷進度並呼叫下一個工具。", _frame.Jpeg);
    }

    /// <summary>
    /// Waits while the user is speaking up. True when they added something: the session is a new one then, and whatever the
    /// old one asked for is dropped.
    /// </summary>
    private async Task<bool> SteerAsync(CancellationToken ct)
    {
        if (goals?.Interjection is not { Pending: true } interjection) return false;
        status?.Invoke("暫停，等你的指示");
        if (await interjection.TakeAsync(ct).ConfigureAwait(false) is not { } said)
        {
            status?.Invoke("繼續執行");
            return false;
        }
        // The new instruction starts with a clean slate.
        _progress = new();
        (_checked, _checks, _guard) = (-1, 0, null);
        if (said.Speech is { } pcm)
        {
            _hearing = pcm;
            // A first recording that was never written down leaves nothing to add to: this one replaces it.
            client.Restart(_goal is { } goal ? AgentPrompt.HearingUpdate(goal) : AgentPrompt.HearingUpdate("（沒有）"), AgentPrompt.VoiceTools(), voice: true);
            await client.ConnectAsync(ct).ConfigureAwait(false);
            client.SendSpeech(pcm);
        }
        else await CarryOutAsync($"{_goal}\n使用者後來補充（與前面衝突時以這句為準）：{said.Text}", ct).ConfigureAwait(false);
        return true;
    }

    private async Task AskToVerifyAsync(IReadOnlyList<ToolCall> calls, CancellationToken ct)
    {
        if (!client.Connected || client.GoAway)
        {
            await ResyncAsync(client.GoAway ? "伺服器要求換線" : "連線中斷", ct).ConfigureAwait(false);
            return;
        }
        status?.Invoke("核對畫面上的結果");
        _frame = screen.Capture();
        var answers = calls.Select((c, i) => (c, new JsonObject
        {
            [i == 0 ? "result" : "error"] = i == 0
                ? "任務還沒結束。請依附上的最新畫面逐項核對目標：每一項都已看得到完成的結果時，直接再呼叫 finish，不要再做其他動作；缺任何一項就繼續操作，做不到就用 success=false。答案必須是畫面上顯示的內容，不要自己推算。"
                : "一次只能執行一個動作，這個動作沒有執行。",
        })).ToList();
        await PaceAsync(ct).ConfigureAwait(false);
        client.SendToolResponse(answers, _frame.Jpeg, options.Delivery);
        _checked = _performed.Count;
        _checks++;
    }

    private async Task<(Outcome, string?)> StepAsync(ToolCall call, AgentAction action, CancellationToken ct)
    {
        if (action is ListElementsAction)
        {
            _frame = screen.Capture();
            return (new(executor.ListElements(_frame, 1500), true, false), null);
        }
        if (_guard is { } done)
        {
            _guard = null;
            if (!action.Repeatable && SameAs(done, action))
                return (new("這個動作在重新連線前已經執行過，沒有再次執行。請看最新影像確認結果；如果真的需要再做一次，請再呼叫一次。", false, false, ConnectionFault: true), null);
        }

        Target? target = null;
        if (action is ClickElementAction clickElement) target = executor.ResolveElement(clickElement, _frame);
        if (action.At is { } at)
        {
            var (x, y) = _frame.ToScreen(at.X, at.Y);
            target = executor.Resolve(x, y);
        }
        var element = target?.Element is { } e ? $"{e.Role}「{e.Name}」" : null;
        var focused = action is TypeTextAction or PressKeysAction ? executor.Focused() : null;
        var safety = SafetyPolicy.Evaluate(action, target, focused).In(options.Confirm);
        if (safety.Verdict == Verdict.Refuse) return (new("已擋下：" + safety.Reason, false, false), element);
        if (options.DryRun)
            return (new((safety.Verdict == Verdict.Confirm ? $"（實際執行時需要確認：{safety.Reason}）" : "") + "試行模式：沒有實際執行，請假設已成功並繼續規劃。", true, false), element);
        // Important suppresses ordinary confirmation prompts. A named control that contradicts
        // the request needs fresh coordinates instead of silently accepting the wrong click.
        if (options.Confirm == ConfirmMode.Important && safety.Verdict == Verdict.Allow &&
            action is ClickAction click && target?.Element is { Interactive: true, Editable: false } hit &&
            !string.IsNullOrWhiteSpace(hit.Name) && !SafetyPolicy.Matches(click.Target.Label, hit.Name))
        {
            _frame = screen.Capture();
            var listing = executor.ListElements(_frame, 1500);
            return (new($"未點擊：該位置是{hit.Role}「{hit.Name}」。請依新畫面與 elements 重新定位，使用清單原名或改用快捷鍵。", false, false,
                Elements: listing), element);
        }
        if (safety.Verdict == Verdict.Confirm)
        {
            status?.Invoke($"等待確認：{action.Describe()}（{safety.Reason}）");
            if (!await approvals.ApproveAsync(action.Describe(), safety.Reason, ct).ConfigureAwait(false))
                return (new("使用者拒絕", false, false, $"使用者拒絕了「{action.Describe()}」，任務已停止。"), element);
            await Task.Delay(options.AfterApproval, _time, ct).ConfigureAwait(false);
        }

        if (await SteerAsync(ct).ConfigureAwait(false))
            return (new("使用者有新的指示，這個動作沒有執行。", false, false, Superseded: true), element);

        // The decision was made on a picture; act only while the screen still looks like it.
        var now = screen.Capture();
        if (Changed(action, target, now))
        {
            _frame = now;
            return (new("畫面在決定後已經改變，動作沒有執行。請依最新影像重新判斷。", false, false), element);
        }
        if (client.IsCancelled(call.Id)) return (new("這個呼叫已被取消，沒有執行。", false, false), element);
        if (!client.Connected) return (new("連線中斷，動作沒有執行。", false, false, ConnectionFault: true), element);
        ct.ThrowIfCancellationRequested();
        status?.Invoke("正在：" + action.Describe());
        var result = await executor.ExecuteAsync(action, target, ct).ConfigureAwait(false);
        if (result.Uncertain)
        {
            _frame = screen.Capture();
            return (new(result.Message, false, false, Stop: result.Message), element);
        }
        return (new(result.Message, result.Ok, result.Ok), element);
    }

    private bool Changed(AgentAction action, Target? target, Frame now) => action switch
    {
        WaitAction or OpenAppAction or OpenUrlAction => false,
        _ when target is not null => _frame.Foreground != now.Foreground || FrameDiff.Around(_frame, now, target.X, target.Y) > StaleShare,
        // Keys go to whatever window is in front.
        _ => _frame.Foreground != now.Foreground,
    };

    internal static bool SameAs(AgentAction done, AgentAction next) => (done, next) switch
    {
        // The model never hits the same pixel twice.
        (ClickAction a, ClickAction b) => a.Right == b.Right && a.Double == b.Double && Near(a.Target, b.Target),
        (ClickElementAction a, ClickElementAction b) => a.Label == b.Label,
        (ClickElementAction a, ClickAction b) => a.Label == b.Target.Label,
        (ClickAction a, ClickElementAction b) => a.Target.Label == b.Label,
        (TypeTextAction a, TypeTextAction b) => a.Text == b.Text,
        _ => done == next,
    };

    private static bool Near(Point a, Point b) => Math.Abs(a.X - b.X) <= 15 && Math.Abs(a.Y - b.Y) <= 15;

    /// <summary>Waits until two looks in a row are the same, or the limit.</summary>
    private async Task SettleAsync(AgentAction action, CancellationToken ct)
    {
        var started = _time.GetTimestamp();
        // Wait already slept in the executor. Scroll feedback is normally immediate.
        // Keep the original delay for clicks, launches and input that may navigate.
        var first = action switch
        {
            WaitAction => TimeSpan.Zero,
            ScrollAction => options.SettleFirst / 4,
            _ => options.SettleFirst,
        };
        await Task.Delay(first, _time, ct).ConfigureAwait(false);
        var previous = screen.Capture();
        while (_time.GetElapsedTime(started) < options.SettleMax)
        {
            await Task.Delay(options.SettlePoll, _time, ct).ConfigureAwait(false);
            var next = screen.Capture();
            var share = previous.Foreground == next.Foreground ? FrameDiff.Whole(previous, next) : 1;
            previous = next;
            if (share < SettledShare) break;
        }
        _frame = previous;
    }

    private async Task PaceAsync(CancellationToken ct)
    {
        while (meter.Delay() is var wait && wait > TimeSpan.Zero)
        {
            status?.Invoke($"接近每分鐘 token 上限，等待 {Math.Ceiling(wait.TotalSeconds):0} 秒");
            await Task.Delay(wait, _time, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Rebuilds the connection and tells the model where things stand, whether or not the server remembers the session.</summary>
    private async Task ResyncAsync(string why, CancellationToken ct)
    {
        status?.Invoke("重新連線：" + why);
        var resumed = await client.ConnectAsync(ct).ConfigureAwait(false);
        _resyncs++;
        _guard = _last;
        (_lastPrompt, _forgot) = (0, false); // the recap below covers it
        _frame = screen.Capture();
        await PaceAsync(ct).ConfigureAwait(false);
        // While a recording is being written down there is nothing to recap: the speech is all there is.
        if (_hearing is not null) client.SendSpeech(_hearing);
        else client.SendTurn(Recap(resumed), _frame.Jpeg);
        status?.Invoke(resumed ? "已續接原本的對話" : "已用本機紀錄建立新對話");
    }

    private string Recap(bool resumed) =>
        (resumed ? "連線已恢復。" : "連線已重新建立，先前的對話不存在。") + History() + "附上目前的螢幕，請依它判斷進度並呼叫下一個工具。";

    /// <summary>What must not be forgotten when the server's memory of the conversation is gone.</summary>
    private string History()
    {
        var text = new StringBuilder();
        if (_performed.Count == 0) text.Append("目前還沒有執行任何動作。");
        else
        {
            text.Append($"到目前為止已執行 {_performed.Count} 個動作，不要重複執行。最近的動作：\n");
            foreach (var p in _performed.TakeLast(10)) text.Append("- ").Append(p).Append('\n');
            text.Append("最後一個動作的結果：").Append(_lastOutcome).Append('\n');
        }
        if (_notes is not null) text.Append("你先前記下的進度：").Append(_notes).Append('\n');
        return text.ToString();
    }

    private RunResult End(RunStatus s, string summary) => new(s, summary, _steps, _resyncs);
}

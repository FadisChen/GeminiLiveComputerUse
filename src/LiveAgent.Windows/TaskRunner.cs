using LiveAgent.Core.Agent;
using LiveAgent.Core.Live;

namespace LiveAgent.Windows;

/// <summary>With <paramref name="Speech"/> the goal is what was said, and <paramref name="Goal"/> is empty.</summary>
public sealed record TaskRequest(string Goal, bool Execute, int MaxSteps, byte[]? Speech = null);

public sealed record TaskOutcome(RunResult Result, long Tokens, string LogPath)
{
    public string Title => Result.Status switch { RunStatus.Done => "完成", RunStatus.Failed => "未完成", _ => "已停止" };
    public string Numbers => $"步數 {Result.Steps}，重新連線 {Result.Resyncs} 次，{(Tokens > 0 ? $"累計 {Tokens:N0} tokens" : "token 用量未取得")}。紀錄：{LogPath}";
    public string Describe() => $"{Title}：{Result.Summary}\n{Numbers}";
}

/// <summary>Puts a task together from the real parts; the console and the window differ only in how they show it and ask.</summary>
public static class TaskRunner
{
    /// <summary><paramref name="onResult"/> runs as soon as the result is settled; this returns after it has also been spoken.</summary>
    public static async Task<TaskOutcome> RunAsync(TaskRequest request, string key, Settings settings, IApprovalGate approvals,
        Action<string> status, Action<StepRecord> onStep, Action<TaskOutcome> onResult, CancellationToken ct, Action<string>? onGoal = null,
        Action<string>? onExplain = null, Interjection? interjection = null)
    {
        using var log = new JsonLog("runs", "run");
        using var executor = new DesktopExecutor();
        var meter = new TokenMeter(settings.TokensPerMinute);
        using var speaker = settings.Voice == VoiceMode.Off ? null : new WindowsSpeaker(status);
        var journal = new RunJournal(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        void Note(string text) => log.Write(journal.Event(text));
        void Connection(string text) { Note(text); status(text); }
        // Of what the loop reports only trouble is kept: the rest repeats the steps or holds what was typed or said.
        void Progress(string text)
        {
            if (text.StartsWith("重新連線", StringComparison.Ordinal) || text.StartsWith("提醒模型", StringComparison.Ordinal)) Note(text);
            status(text);
        }
        var goal = request.Goal;
        string Instruction(string? goal) => AgentPrompt.Instruction(goal, !request.Execute, speak: settings.Voice == VoiceMode.All);
        var goals = new GoalSource(Instruction, request.Speech is null ? request.Goal : null, request.Speech,
            heard => { goal = heard; onGoal?.Invoke(heard); }, interjection);
        var setup = request.Speech is null
            ? settings.Setup(Instruction(request.Goal), AgentPrompt.Tools())
            : settings.Setup(Instruction(null), AgentPrompt.VoiceTools()) with { Voice = true };
        await using var client = new LiveClient(() => new WebSocketLiveTransport(), key, setup, log: Connection);
        var loop = new AgentLoop(client, new DesktopScreen(settings.Area, settings.MaxWidth), executor, approvals, meter,
            new AgentOptions { DryRun = !request.Execute, MaxSteps = request.MaxSteps, Confirm = settings.Confirm, Delivery = settings.Delivery }, status: Progress,
            onStep: s =>
            {
                onStep(s);
                log.Write(journal.Step(s));
            }, speaker: settings.Voice == VoiceMode.All ? speaker : null, goals: goals);
        RunResult result;
        try { result = await loop.RunAsync(ct).ConfigureAwait(false); }
        catch (Exception e) when (e is not CommandException && !ct.IsCancellationRequested)
        {
            result = new RunResult(RunStatus.Failed, "發生未預期的錯誤：" + e.Message, 0, 0);
        }
        var byModel = loop.FinishCalls.Count > 0;
        log.Write(journal.End(result, byModel, meter.Total));
        var outcome = new TaskOutcome(result, meter.Total, log.FilePath);
        onResult(outcome);
        // What the model ended itself it also explains itself; the rest is worked out from the journal.
        var explain = result.Status == RunStatus.Failed && !byModel && result.Summary != AgentLoop.NotHeard;
        if (!ct.IsCancellationRequested)
            try
            {
                if (explain) await ExplainAsync().ConfigureAwait(false);
                else await new SpokenReport(client, meter, speaker, settings.Delivery, status).RunAsync(result, loop.FinishCalls, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { } // Esc: enough heard
        // The usage of the last turn only arrives now.
        log.Write(new { meter.Total, usage = meter.LastReport });
        return outcome with { Tokens = meter.Total };

        async Task ExplainAsync()
        {
            status("分析失敗原因");
            await using var asker = new LiveClient(() => new WebSocketLiveTransport(), key, settings.Setup(FailureReport.Instruction, []));
            var (text, heard) = await new FailureReport(asker, meter).AskAsync(journal.Digest(goal), speaker, ct).ConfigureAwait(false);
            // No network, a refused key or no quota left: then Gemini cannot say anything about it either.
            text ??= "連不上 Gemini，無法分析紀錄。請檢查網路、API Key 與額度。停止原因：" + result.Summary;
            onExplain?.Invoke(text);
            if (speaker is null) return;
            await speaker.DrainAsync(ct).ConfigureAwait(false);
            if (!heard) await speaker.SayAsync(text, ct).ConfigureAwait(false);
        }
    }
}

/// <summary>The user's agreement that the screen is sent to Google; asked once.</summary>
public static class Consent
{
    public const string Notice = """
        執行期間會持續擷取主螢幕畫面並傳給 Google Gemini。
        使用免費層時，Google 會用這些內容改進產品，也可能由人工審閱。請先關閉含有個人或機密資料的視窗。
        """;

    /// <summary>Asked separately, the first time the microphone is used.</summary>
    public const string MicrophoneNotice = """
        按住說話時會錄下麥克風的聲音並傳給 Google Gemini；放開後停止，錄音不存檔。
        使用免費層時，Google 會用這些內容改進產品，也可能由人工審閱。
        """;

    private static string FilePath => Path.Combine(Settings.Folder, "consent.json");
    private static string MicrophonePath => Path.Combine(Settings.Folder, "consent-microphone.json");
    public static bool Given => File.Exists(FilePath);
    public static bool MicrophoneGiven => File.Exists(MicrophonePath);

    public static void Give() => Write(FilePath);
    public static void GiveMicrophone() => Write(MicrophonePath);

    private static void Write(string path)
    {
        Directory.CreateDirectory(Settings.Folder);
        File.WriteAllText(path, $$"""{"agreedAt":"{{DateTimeOffset.Now:O}}"}""");
    }
}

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
        Action<string> status, Action<StepRecord> onStep, Action<TaskOutcome> onResult, CancellationToken ct, Action<string>? onGoal = null)
    {
        using var log = new JsonLog("runs", "run");
        using var executor = new DesktopExecutor();
        var meter = new TokenMeter(settings.TokensPerMinute);
        using var speaker = settings.Voice == VoiceMode.Off ? null : new WindowsSpeaker(status);
        string Instruction(string? goal) => AgentPrompt.Instruction(goal, !request.Execute, speak: settings.Voice == VoiceMode.All);
        var spoken = request.Speech is { } pcm ? new SpokenGoal(pcm, Instruction, onGoal) : null;
        var setup = spoken is null
            ? settings.Setup(Instruction(request.Goal), AgentPrompt.Tools())
            : settings.Setup(Instruction(null), AgentPrompt.VoiceTools()) with { Voice = true };
        await using var client = new LiveClient(() => new WebSocketLiveTransport(), key, setup, log: status);
        var loop = new AgentLoop(client, new DesktopScreen(settings.Area, settings.MaxWidth), executor, approvals, meter,
            new AgentOptions { DryRun = !request.Execute, MaxSteps = request.MaxSteps, Confirm = settings.Confirm, Delivery = settings.Delivery }, status: status,
            onStep: s =>
            {
                onStep(s);
                // The typed text is left out; so is the outcome of listing, which is screen content.
                log.Write(new { s.Step, action = s.Log, s.Performed, s.Element, s.ContextTokens, s.TokensPerMinute });
            }, speaker: settings.Voice == VoiceMode.All ? speaker : null, spoken: spoken);
        var result = await loop.RunAsync(ct).ConfigureAwait(false);
        log.Write(new { status = result.Status.ToString(), result.Steps, result.Resyncs, meter.Total });
        var outcome = new TaskOutcome(result, meter.Total, log.FilePath);
        onResult(outcome);
        if (!ct.IsCancellationRequested)
            try { await new SpokenReport(client, meter, speaker, settings.Delivery, status).RunAsync(result, loop.FinishCalls, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { } // Esc: enough heard
        // The usage of the last turn only arrives now.
        log.Write(new { meter.Total, usage = meter.LastReport });
        return outcome with { Tokens = meter.Total };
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

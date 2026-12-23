namespace LiveAgent.Core.Agent;

/// <summary>
/// What a run leaves behind: entries for the log file, and the same in words for explaining a failure. Typed text, what
/// the model said, listings of the screen and the path of the user's folder stay out of both.
/// </summary>
public sealed class RunJournal(string userFolder)
{
    private const int MaxDigest = 6000;
    private static readonly string Listing = new ListElementsAction().Log();
    private readonly List<string> _lines = [];

    public object Step(StepRecord s)
    {
        var outcome = s.Log == Listing ? null : Clean(s.Outcome);
        Add($"第 {s.Step} 步 {Clean(s.Log)}（{(s.Performed ? "有執行" : "沒有執行")}）{(outcome is null ? "" : "：" + outcome)}");
        return new { s.Step, action = Clean(s.Log), s.Performed, s.Element, outcome, s.ContextTokens, s.TokensPerMinute, s.ReceiveMs, s.ActionMs, s.SettleMs };
    }

    /// <summary>Trouble with the connection or with the model.</summary>
    public object Event(string text)
    {
        var line = Clean(text);
        Add(line);
        return new { @event = line };
    }

    /// <summary>A reason is kept only when the program ended the task: otherwise it is the model's or names what was typed.</summary>
    public object End(RunResult result, bool byModel, long tokens)
    {
        var reason = result.Status == RunStatus.Failed && !byModel ? Clean(result.Summary) : null;
        if (reason is not null) Add("結束原因：" + reason);
        return new { status = result.Status.ToString(), reason, result.Steps, result.Resyncs, Total = tokens };
    }

    /// <summary>The goal and the latest entries, within the size limit.</summary>
    public string Digest(string goal)
    {
        string log;
        lock (_lines) log = string.Join('\n', _lines);
        if (log.Length > MaxDigest) log = "…" + log[^MaxDigest..];
        return $"目標：{goal}\n紀錄：\n{log}";
    }

    private void Add(string line)
    {
        lock (_lines) _lines.Add(line);
    }

    private string Clean(string text)
    {
        var line = text.ReplaceLineEndings(" ");
        return userFolder.Length == 0 ? line : line.Replace(userFolder, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
    }
}

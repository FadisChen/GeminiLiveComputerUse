namespace LiveAgent.Core.Agent;

/// <summary>Notices that a task is going nowhere: nothing changes any more, or the same thing is done over and over.</summary>
internal sealed class ProgressWatch
{
    public const int StillLimit = 5, RepeatLimit = 10;
    /// <summary>About 120 pixels of a 1440-wide picture: more than a blinking caret, less than one typed character of normal size.</summary>
    private const double ChangedShare = 0.0001;

    private int _still;
    private int _repeats;
    private AgentAction? _last;

    public static bool Changed(Frame before, Frame after) =>
        before.Foreground != after.Foreground || FrameDiff.Whole(before, after) > ChangedShare;

    /// <summary>
    /// Call after every request of the model; <paramref name="action"/> is null for one that made no sense. Returns why to stop, or null.
    /// <paramref name="changed"/> is null when the screen says nothing, as in a dry run.
    /// </summary>
    public string? After(AgentAction? action, bool? changed)
    {
        if (changed == true) _still = 0;
        // Waiting for something slow is not being stuck; the step limit covers waiting forever.
        else if (changed == false && action is not WaitAction) _still++;

        if (action is not null)
        {
            _repeats = _last is not null && AgentLoop.SameAs(_last, action) ? _repeats + 1 : 1;
            _last = action;
        }
        if (_still >= StillLimit) return $"連續 {StillLimit} 步沒有進展（畫面沒有變化或動作沒有執行）";
        if (_repeats >= RepeatLimit && !RepeatsNormally(action)) return $"連續 {RepeatLimit} 次重複同一個動作";
        return null;
    }

    /// <summary>Scrolling on, or going through a form or a list with single keys.</summary>
    private static bool RepeatsNormally(AgentAction? action) => action is null or { Repeatable: true } || action is PressKeysAction k && !k.Keys.Contains('+');
}

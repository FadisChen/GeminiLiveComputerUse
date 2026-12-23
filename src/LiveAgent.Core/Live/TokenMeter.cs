namespace LiveAgent.Core.Live;

/// <summary>
/// Tokens used in the last 60 seconds, to stay below the free tier's per-minute limit. Counts the whole context of every
/// turn, as billing does; whether the limit is counted that way is what "probe tokens" finds out.
/// </summary>
public sealed class TokenMeter(int budget, TimeProvider? time = null)
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(60);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly List<(long Epoch, DateTimeOffset At, int Total)> _turns = [];

    public int LastTurn { get; private set; }
    public int MaxPrompt { get; private set; }
    public long Total { get; private set; }
    /// <summary>The server's latest usage report as sent, for the run log; it holds numbers only.</summary>
    public string? LastReport { get; private set; }

    /// <summary>Usage can be reported more than once for a turn: the largest report counts.</summary>
    public void Record(long epoch, Usage usage)
    {
        var i = _turns.FindIndex(t => t.Epoch == epoch);
        var before = i < 0 ? 0 : _turns[i].Total;
        var total = Math.Max(before, usage.Total);
        if (i < 0) _turns.Add((epoch, _time.GetUtcNow(), total));
        else _turns[i] = (epoch, _time.GetUtcNow(), total);
        Total += total - before;
        LastTurn = total;
        LastReport = usage.Raw.ToJsonString();
        MaxPrompt = Math.Max(MaxPrompt, usage.Prompt);
    }

    public int InWindow()
    {
        var from = _time.GetUtcNow() - Window;
        _turns.RemoveAll(t => t.At <= from);
        return _turns.Sum(t => t.Total);
    }

    /// <summary>How long to wait so that one more turn like the last one fits the budget.</summary>
    public TimeSpan Delay()
    {
        var used = InWindow();
        foreach (var turn in _turns.OrderBy(t => t.At).ToList())
        {
            if (used + LastTurn <= budget) break;
            used -= turn.Total;
            if (used + LastTurn <= budget || turn == _turns[^1]) return turn.At + Window - _time.GetUtcNow();
        }
        return TimeSpan.Zero;
    }
}

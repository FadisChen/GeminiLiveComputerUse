namespace LiveAgent.Core.Agent;

/// <summary>
/// Decides what F8 (yes) and F9 (no) mean while a question is open. Keys sent by programs never count, so the model cannot
/// answer for the user. Called from the keyboard hook and from the asking side.
/// </summary>
public sealed class ApprovalKeys(TimeProvider? time = null)
{
    public const int Yes = 0x77, No = 0x78;
    /// <summary>A key or click that was already on its way when the question appeared was not meant for it.</summary>
    private static readonly TimeSpan Guard = TimeSpan.FromMilliseconds(500);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _lock = new();
    private readonly HashSet<int> _down = [];
    private readonly HashSet<int> _taken = [];
    private bool _open;
    private long _since;

    public void Open()
    {
        lock (_lock) (_open, _since) = (true, _time.GetTimestamp());
    }

    public void Close()
    {
        lock (_lock) _open = false;
    }

    /// <summary>False during the first moments of a question, when "yes" is not accepted.</summary>
    public bool Ready
    {
        get { lock (_lock) return _open && _time.GetElapsedTime(_since) >= Guard; }
    }

    /// <summary>Whether the app in front must not see the key, and the answer it gives, if any.</summary>
    public (bool Take, bool? Answer) OnKey(int key, bool down, bool injected)
    {
        if (injected || key is not (Yes or No)) return (false, null);
        lock (_lock)
        {
            if (!down)
            {
                _down.Remove(key);
                return (_taken.Remove(key), null);
            }
            // A key held since before the question belongs to the app in front, which must also see it go up.
            if (!_down.Add(key) || !_open) return (_taken.Contains(key), null);
            _taken.Add(key);
            if (key == Yes && _time.GetElapsedTime(_since) < Guard) return (true, null);
            _open = false;
            return (true, key == Yes);
        }
    }
}

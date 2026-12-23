namespace LiveAgent.Core.Agent;

/// <summary>What the user added while a task was running: typed, or recorded.</summary>
public sealed record Said(string? Text, byte[]? Speech);

/// <summary>
/// The user speaking up during a task. From <see cref="Begin"/> on the task does nothing to the computer, until
/// <see cref="Send"/> or <see cref="Cancel"/>. The UI calls these; the loop takes the result.
/// </summary>
public sealed class Interjection
{
    private readonly Lock _lock = new();
    private TaskCompletionSource<Said?>? _open;

    public bool Pending
    {
        get { lock (_lock) return _open is not null; }
    }

    public void Begin()
    {
        lock (_lock)
            if (_open is null || _open.Task.IsCompleted) _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public void Send(Said said)
    {
        lock (_lock) _open?.TrySetResult(said);
    }

    public void Cancel()
    {
        lock (_lock) _open?.TrySetResult(null);
    }

    /// <summary>Waits for the user to finish; null when nothing is to change.</summary>
    internal async Task<Said?> TakeAsync(CancellationToken ct)
    {
        while (true)
        {
            TaskCompletionSource<Said?>? open;
            lock (_lock) open = _open;
            if (open is null) return null;
            var said = await open.Task.WaitAsync(ct).ConfigureAwait(false);
            lock (_lock)
            {
                if (_open != open) continue; // the user started again meanwhile
                _open = null;
                return said;
            }
        }
    }
}

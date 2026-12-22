namespace LiveAgent.Core.Live;

public abstract record TransportEvent
{
    private TransportEvent() { }
    public sealed record Open : TransportEvent;
    public sealed record Message(string Text) : TransportEvent;
    /// <summary><paramref name="Reason"/> is the text of the server's close frame; empty when the connection just failed.</summary>
    public sealed record Closed(int Code, int? HttpCode = null, string Reason = "") : TransportEvent;
}

/// <summary>One connection. <see cref="Open"/> is called once; events arrive on any thread, one at a time.</summary>
public interface ILiveTransport
{
    void Open(string key, Action<TransportEvent> receive);
    /// <summary>Queues a text message without blocking; false when it was not accepted.</summary>
    bool Send(string text);
    /// <summary>Aborts the connection; no more events after this. Callable more than once.</summary>
    void Close();
}

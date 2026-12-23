using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace LiveAgent.Core.Live;

public enum CloseKind
{
    /// <summary>Network trouble or a server that ended the connection: resume.</summary>
    Transient,
    /// <summary>Out of quota: wait long before trying again.</summary>
    Quota,
    /// <summary>The server refuses the resume handle or what the session holds: start a new session.</summary>
    HandleRejected,
    /// <summary>The key or the setup is refused: retrying cannot help.</summary>
    Fatal,
}

public sealed class LiveClosedException(CloseKind kind, string detail) : Exception(detail)
{
    public CloseKind Kind { get; } = kind;
}

/// <summary><paramref name="Epoch"/> is how many inputs had been sent when the message arrived: an older one answers an earlier input.</summary>
public sealed record Inbound(ServerMessage Message, long Epoch);

/// <summary>
/// One logical Live session over any number of connections. The owner pulls messages with <see cref="ReceiveAsync"/>;
/// a lost connection surfaces there as <see cref="LiveClosedException"/> and is rebuilt with <see cref="ConnectAsync"/>.
/// </summary>
public sealed class LiveClient : IAsyncDisposable
{
    private const int MaxFailures = 8;
    private static readonly TimeSpan SetupTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan Stable = TimeSpan.FromSeconds(60);
    /// <summary>The server closes a session after 120 s without client input.</summary>
    internal static readonly TimeSpan HeartbeatAfter = TimeSpan.FromSeconds(60);

    private readonly Func<ILiveTransport> _factory;
    private readonly string _key;
    private volatile LiveSetup _setup;
    private readonly TimeProvider _time;
    private readonly Action<string>? _log;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _heartbeat;
    private volatile Link? _link;
    private volatile string? _handle;
    private byte[]? _lastFrame;
    private long _lastSent;
    private long _epoch;
    private int _failures;
    private CloseKind _lastKind;

    public LiveClient(Func<ILiveTransport> factory, string key, LiveSetup setup, TimeProvider? time = null, Action<string>? log = null)
    {
        (_factory, _key, _setup, _time, _log) = (factory, key, setup, time ?? TimeProvider.System, log);
        _heartbeat = HeartbeatAsync(_stop.Token);
    }

    private sealed class Link(ILiveTransport transport, bool resuming)
    {
        public ILiveTransport Transport { get; } = transport;
        public bool Resuming { get; } = resuming;
        public Channel<Inbound> Incoming { get; } = Channel.CreateUnbounded<Inbound>();
        public ConcurrentDictionary<string, bool> Cancelled { get; } = new();
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long ReadyAt;
        public volatile bool Closed;
        public volatile bool GoAway;
    }

    public string? Handle => _handle;
    public int Connections { get; private set; }
    public bool Connected => _link is { Closed: false } l && l.Ready.Task.IsCompletedSuccessfully;
    /// <summary>The server announced the end of this connection.</summary>
    public bool GoAway => _link?.GoAway == true;
    public long Epoch => Interlocked.Read(ref _epoch);
    public bool IsCancelled(string callId) => _link?.Cancelled.ContainsKey(callId) == true;

    /// <summary>
    /// Replaces the current connection, retrying with backoff. True when the server resumed the earlier session,
    /// false when it is a new one that knows nothing but the system instruction.
    /// </summary>
    public async Task<bool> ConnectAsync(CancellationToken ct)
    {
        Drop();
        while (true)
        {
            if (_failures >= MaxFailures) throw new LiveClosedException(CloseKind.Fatal, $"連續 {MaxFailures} 次連線失敗，已停止重試。");
            if (_failures > 0)
            {
                var wait = Backoff(_lastKind, _failures);
                _log?.Invoke($"{(_lastKind == CloseKind.Quota ? "額度不足" : "連線中斷")}，{wait.TotalSeconds:0} 秒後重試（第 {_failures} 次）");
                await Task.Delay(wait, _time, ct).ConfigureAwait(false);
            }
            try { return await OpenAsync(ct).ConfigureAwait(false); }
            catch (LiveClosedException e) when (e.Kind != CloseKind.Fatal) { _log?.Invoke("連線失敗：" + e.Message); }
        }
    }

    internal static TimeSpan Backoff(CloseKind kind, int failures) => kind switch
    {
        CloseKind.Quota => TimeSpan.FromSeconds(Math.Min(30 * Math.Pow(2, failures - 1), 300)),
        CloseKind.HandleRejected => TimeSpan.Zero,
        _ => TimeSpan.FromSeconds(Math.Min(Math.Pow(2, failures - 1), 30)),
    };

    private async Task<bool> OpenAsync(CancellationToken ct)
    {
        var handle = _handle;
        var link = new Link(_factory(), handle is not null);
        _link = link;
        link.Transport.Open(_key, e => OnEvent(link, e, handle));
        using var timeout = new CancellationTokenSource(SetupTimeout, _time);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try { await link.Ready.Task.WaitAsync(both.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Close(link, CloseKind.Transient, "等待設定完成逾時");
            throw new LiveClosedException(CloseKind.Transient, "等待設定完成逾時");
        }
        catch (OperationCanceledException) { Drop(); throw; }
        Connections++;
        return link.Resuming;
    }

    private void OnEvent(Link link, TransportEvent e, string? handle)
    {
        if (link.Closed) return;
        switch (e)
        {
            case TransportEvent.Open:
                link.Transport.Send(LiveProtocol.Setup(_setup, handle));
                break;
            case TransportEvent.Closed c:
                var ready = link.Ready.Task.IsCompletedSuccessfully;
                Close(link, Classify(c, ready, link.Resuming), Describe(c));
                break;
            case TransportEvent.Message m when LiveProtocol.Parse(m.Text) is { } message:
                if (message.Error is { } error)
                {
                    Close(link, Classify(new TransportEvent.Closed(1008, null, error), link.Ready.Task.IsCompletedSuccessfully, link.Resuming), error);
                    return;
                }
                if (message.ResumeHandle is { } next) _handle = next;
                if (message.GoAway) link.GoAway = true;
                foreach (var id in message.Cancelled) link.Cancelled[id] = true;
                if (message.SetupComplete)
                {
                    link.ReadyAt = _time.GetTimestamp();
                    Interlocked.Exchange(ref _lastSent, link.ReadyAt);
                    link.Ready.TrySetResult();
                }
                link.Incoming.Writer.TryWrite(new Inbound(message, Epoch));
                break;
        }
    }

    private void Close(Link link, CloseKind kind, string detail)
    {
        if (link.Closed) return;
        link.Closed = true;
        link.Transport.Close();
        if (kind is CloseKind.HandleRejected) _handle = null;
        var lasted = link.Ready.Task.IsCompletedSuccessfully && _time.GetElapsedTime(link.ReadyAt) >= Stable;
        _failures = lasted ? 1 : _failures + 1;
        _lastKind = kind;
        var error = new LiveClosedException(kind, detail);
        link.Incoming.Writer.TryComplete(error);
        if (link.Ready.TrySetException(error)) _ = link.Ready.Task.Exception; // observed: nobody may be waiting any more
    }

    internal static CloseKind Classify(TransportEvent.Closed c, bool ready, bool resuming)
    {
        if (c.HttpCode == 429 || c.Reason.Contains("quota", StringComparison.OrdinalIgnoreCase) ||
            c.Reason.Contains("RESOURCE_EXHAUSTED", StringComparison.OrdinalIgnoreCase)) return CloseKind.Quota;
        var refused = c.HttpCode is 400 or 401 or 403 or 404 || c.Code is 1007 or 1008;
        if (!ready && refused) return resuming ? CloseKind.HandleRejected : CloseKind.Fatal;
        return ready && c.Code == 1007 ? CloseKind.HandleRejected : CloseKind.Transient;
    }

    private static string Describe(TransportEvent.Closed c)
    {
        var reason = c.Reason.Length > 200 ? c.Reason[..200] : c.Reason;
        return $"{(c.HttpCode is { } h ? $"HTTP {h}" : $"代碼 {c.Code}")}{(reason.Length > 0 ? "：" + reason : "")}";
    }

    /// <summary>The next message, or null after <paramref name="timeout"/>. Throws <see cref="LiveClosedException"/> once the connection is gone.</summary>
    public async Task<Inbound?> ReceiveAsync(TimeSpan timeout, CancellationToken ct)
    {
        var link = _link ?? throw new LiveClosedException(CloseKind.Transient, "尚未連線");
        using var timer = new CancellationTokenSource(timeout, _time);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
        try
        {
            while (await link.Incoming.Reader.WaitToReadAsync(both.Token).ConfigureAwait(false))
                if (link.Incoming.Reader.TryRead(out var m)) return m;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        throw new LiveClosedException(CloseKind.Transient, "連線已關閉");
    }

    /// <summary>Sends a user turn with an optional image.</summary>
    public void SendTurn(string text, byte[]? jpeg)
    {
        if (jpeg is not null) _lastFrame = jpeg;
        SendInput(LiveProtocol.Turn(text, jpeg));
    }

    /// <summary>Sends recorded speech as one turn of the user; needs <see cref="LiveSetup.Voice"/>.</summary>
    public void SendSpeech(byte[] pcm)
    {
        const int piece = 3200; // 100 ms
        Send(LiveProtocol.ActivityStart());
        for (var at = 0; at < pcm.Length; at += piece) Send(LiveProtocol.Audio(pcm[at..Math.Min(at + piece, pcm.Length)]));
        SendInput(LiveProtocol.ActivityEnd());
    }

    /// <summary>
    /// Makes the next <see cref="ConnectAsync"/> start a new session with another goal. <paramref name="voice"/> is for a
    /// session that will be given speech; such a session does not reliably see the pictures sent with tool results, so it
    /// only hears the goal.
    /// </summary>
    public void Restart(string instruction, JsonArray tools, bool voice = false)
    {
        _setup = _setup with { Instruction = instruction, Tools = tools, Voice = voice };
        _handle = null;
        _lastFrame = null;
    }

    public void SendToolResponse(IReadOnlyList<(ToolCall Call, JsonObject Response)> answers, byte[]? jpeg, FrameDelivery delivery)
    {
        if (jpeg is not null) _lastFrame = jpeg;
        switch (delivery)
        {
            case FrameDelivery.FrameThenResponse:
                if (jpeg is not null) Send(LiveProtocol.Frame(jpeg));
                SendInput(LiveProtocol.ToolResponse(answers));
                break;
            case FrameDelivery.ResponsePart:
                SendInput(LiveProtocol.ToolResponse(answers, jpeg));
                break;
            case FrameDelivery.ResponseThenTurn:
                SendInput(LiveProtocol.ToolResponse(answers));
                if (jpeg is not null) SendInput(LiveProtocol.Turn("這是動作後的最新畫面，請依此決定下一步。", jpeg));
                break;
        }
    }

    private void SendInput(string message)
    {
        Interlocked.Increment(ref _epoch);
        Send(message);
    }

    // A refused message needs no handling here: the connection is gone and the next receive says so.
    private void Send(string message)
    {
        if (_link is not { Closed: false } link || !link.Transport.Send(message)) return;
        Interlocked.Exchange(ref _lastSent, _time.GetTimestamp());
    }

    /// <summary>Breaks the connection as a network failure would; for the endurance probe.</summary>
    public void SimulateDrop()
    {
        if (_link is { } link) Close(link, CloseKind.Transient, "測試用斷線");
    }

    /// <summary>Repeats the last frame when nothing was sent for a while, e.g. while the user reads a confirmation.</summary>
    private async Task HeartbeatAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5), _time);
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                if (Connected && _lastFrame is { } frame && _time.GetElapsedTime(Interlocked.Read(ref _lastSent)) >= HeartbeatAfter)
                    Send(LiveProtocol.Frame(frame));
        }
        catch (OperationCanceledException) { }
    }

    private void Drop()
    {
        if (_link is not { } link) return;
        link.Closed = true;
        link.Transport.Close();
        link.Incoming.Writer.TryComplete();
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        Drop();
        await _heartbeat.ConfigureAwait(false);
        _stop.Dispose();
    }
}

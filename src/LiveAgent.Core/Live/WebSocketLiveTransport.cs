using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;

namespace LiveAgent.Core.Live;

/// <summary>The Live socket over <see cref="ClientWebSocket"/>.</summary>
public sealed class WebSocketLiveTransport(Uri? url = null) : ILiveTransport
{
    private const long MaxQueuedBytes = 8_000_000;
    private static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(20);

    private readonly Uri _url = url ?? new Uri(LiveProtocol.Url);
    private readonly Channel<byte[]> _outgoing = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _abort = new();
    private long _queued;

    public void Open(string key, Action<TransportEvent> receive) => _ = Task.Run(() => RunAsync(key, receive));

    public bool Send(string text)
    {
        if (_abort.IsCancellationRequested || Interlocked.Read(ref _queued) > MaxQueuedBytes) return false;
        var bytes = Encoding.UTF8.GetBytes(text);
        Interlocked.Add(ref _queued, bytes.Length);
        if (_outgoing.Writer.TryWrite(bytes)) return true;
        Interlocked.Add(ref _queued, -bytes.Length);
        return false;
    }

    public void Close()
    {
        _outgoing.Writer.TryComplete();
        _abort.Cancel();
    }

    /// <summary>Codes .NET rejects in a close frame (missing/abnormal-close markers) are answered with a normal close.</summary>
    public static int EchoCloseCode(int code) => code is < 1000 or >= 5000 or (>= 1004 and <= 1006) or (>= 1015 and <= 2999) ? 1000 : code;

    private async Task RunAsync(string key, Action<TransportEvent> receive)
    {
        var token = _abort.Token;
        // Close() ends the events: whoever aborts the connection no longer wants to hear about it.
        void Report(TransportEvent value) { if (!token.IsCancellationRequested) receive(value); }
        using var socket = new ClientWebSocket();
        var upgraded = false;
        var closed = false;
        try
        {
            socket.Options.SetRequestHeader("x-goog-api-key", key);
            socket.Options.CollectHttpResponseDetails = true;
            // The timeout makes a dead link fail; the interval alone would not.
            socket.Options.KeepAliveInterval = KeepAlive;
            socket.Options.KeepAliveTimeout = KeepAlive;
            using (var connect = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                connect.CancelAfter(KeepAlive);
                await socket.ConnectAsync(_url, connect.Token).ConfigureAwait(false);
            }
            upgraded = true;
            var sender = SendAllAsync(socket, token);
            Report(new TransportEvent.Open());
            var buffer = new byte[16 * 1024];
            using var message = new MemoryStream();
            while (true)
            {
                var result = await socket.ReceiveAsync(new Memory<byte>(buffer), token).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) break;
                message.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage) continue;
                // Text and binary frames both carry UTF-8 JSON; decode only once the message is whole.
                Report(new TransportEvent.Message(Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length)));
                message.SetLength(0);
            }
            var code = (int?)socket.CloseStatus ?? 1005;
            // Report first, then echo.
            closed = true;
            Report(new TransportEvent.Closed(code, Reason: socket.CloseStatusDescription ?? ""));
            _outgoing.Writer.TryComplete();
            await sender.WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
            using var echo = CancellationTokenSource.CreateLinkedTokenSource(token);
            echo.CancelAfter(TimeSpan.FromSeconds(5));
            await socket.CloseOutputAsync((WebSocketCloseStatus)EchoCloseCode(code), null, echo.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Do not expose exception text: it can include sensitive request details.
            var status = upgraded ? 0 : (int)socket.HttpStatusCode;
            if (!closed) Report(new TransportEvent.Closed(1006, status == 0 ? null : status));
        }
        finally { _outgoing.Writer.TryComplete(); }
    }

    /// <summary>ClientWebSocket allows one outstanding send, so everything goes through here.</summary>
    private async Task SendAllAsync(ClientWebSocket socket, CancellationToken token)
    {
        try
        {
            await foreach (var bytes in _outgoing.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                await socket.SendAsync(bytes, WebSocketMessageType.Text, true, token).ConfigureAwait(false);
                Interlocked.Add(ref _queued, -bytes.Length);
            }
        }
        // A broken socket shows up in the receive loop, which reports it.
        catch (Exception) { }
    }
}

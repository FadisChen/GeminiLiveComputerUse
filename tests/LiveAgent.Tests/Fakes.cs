using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using LiveAgent.Core.Agent;
using LiveAgent.Core.Live;

namespace LiveAgent.Tests;

/// <summary>A server in memory: <paramref name="onSend"/> sees every client message with the connection it came on.</summary>
internal sealed class FakeServer(Action<FakeServer.Connection, JsonObject> onSend, bool autoSetup = true)
{
    public List<Connection> Connections { get; } = [];
    public ConcurrentQueue<JsonObject> Sent { get; } = new();

    public ILiveTransport Create()
    {
        var c = new Connection(this);
        Connections.Add(c);
        return c;
    }

    internal sealed class Connection(FakeServer server) : ILiveTransport
    {
        private Action<TransportEvent>? _receive;
        public JsonObject? Setup { get; private set; }

        public void Open(string key, Action<TransportEvent> receive)
        {
            _receive = receive;
            receive(new TransportEvent.Open());
        }

        public bool Send(string text)
        {
            var message = (JsonObject)JsonNode.Parse(text)!;
            server.Sent.Enqueue(message);
            if (message["setup"] is JsonObject setup)
            {
                Setup = setup;
                if (server.AutoSetup) Say("""{"setupComplete":{}}""");
                else server.OnSend(this, message);
            }
            else server.OnSend(this, message);
            return true;
        }

        public void Say(string json) => _receive?.Invoke(new TransportEvent.Message(json));
        public void Drop(int code = 1006, string reason = "", int? http = null) => _receive?.Invoke(new TransportEvent.Closed(code, http, reason));
        public void Close() => _receive = null;
    }

    private bool AutoSetup => autoSetup;
    private Action<Connection, JsonObject> OnSend => onSend;
}

internal sealed class FakeDesktop : IScreen, IExecutor, IApprovalGate
{
    private long _id;
    public List<AgentAction> Executed { get; } = [];
    public List<string> Asked { get; } = [];
    public byte Shade { get; set; } = 100;
    public nint Foreground { get; set; } = 1;
    public ElementInfo? Element { get; set; } = new("按鈕", "儲存", true, false, false, 0, 0, 1000, 1000);
    public ElementInfo? Focus { get; set; } = new("編輯", "內容", true, true, false, 0, 0, 1000, 1000);
    public bool Answer { get; set; } = true;
    public Action? OnAsk { get; set; }
    public Action<AgentAction>? OnExecute { get; set; }
    public ActionResult ExecutionResult { get; set; } = ActionResult.Done("好");

    public Frame Capture() => Make(++_id, Shade, Foreground);

    public static Frame Make(long id, byte shade, nint foreground = 1, int width = 1000, int height = 1000) =>
        new(id, [0xFF, 0xD8, (byte)id], 0, 0, width, height, Enumerable.Repeat(shade, 100 * 100).ToArray(), 100, 100, foreground, "");

    public Target Resolve(int x, int y) => new(x, y, Element);
    public ElementInfo? Focused() => Focus;
    public string ListElements(Frame frame, int maxChars, string? query = null) => "清單";
    public Task<ActionResult> ExecuteAsync(AgentAction action, Target? target, CancellationToken ct)
    {
        Executed.Add(action);
        OnExecute?.Invoke(action);
        return Task.FromResult(ExecutionResult);
    }

    public Queue<bool> Continue { get; } = new();
    public Task<bool> ContinueAsync(int steps, int more, CancellationToken ct) => Task.FromResult(Continue.Dequeue());

    public Task<bool> ApproveAsync(string description, string reason, CancellationToken ct)
    {
        Asked.Add(description);
        OnAsk?.Invoke();
        return Task.FromResult(Answer);
    }
}

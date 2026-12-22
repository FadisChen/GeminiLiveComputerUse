using System.Text.Json;
using System.Text.Json.Nodes;

namespace LiveAgent.Core.Live;

/// <summary>
/// Passes everything through and reports it, for the probes: when the real server behaves unlike its documentation, the
/// exact messages are needed. Not for real tasks, whose messages hold what the user typed.
/// </summary>
public sealed class RecordingTransport(ILiveTransport inner, Action<object> write) : ILiveTransport
{
    public void Open(string key, Action<TransportEvent> receive) => inner.Open(key, e =>
    {
        write(e switch
        {
            TransportEvent.Message m => new { wire = "in", message = Redact(m.Text) },
            TransportEvent.Closed c => new { wire = "closed", c.Code, c.HttpCode, c.Reason },
            _ => new { wire = "open" },
        });
        receive(e);
    });

    public bool Send(string text)
    {
        var accepted = inner.Send(text);
        write(new { wire = "out", accepted, message = Redact(text) });
        return accepted;
    }

    public void Close() => inner.Close();

    /// <summary>Images and audio become their length; a resume handle gives access to the session, so it is hidden.</summary>
    internal static JsonNode? Redact(string text)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(text); }
        catch (JsonException) { return $"（不是 JSON，{text.Length} 字元）"; }
        Clean(node);
        return node;
    }

    private static void Clean(JsonNode? node)
    {
        if (node is JsonArray array) foreach (var item in array) Clean(item);
        if (node is not JsonObject o) return;
        foreach (var (name, value) in o.ToList())
            if (name == "data" && value is JsonValue) o[name] = $"（base64，{value.ToString().Length} 字元）";
            else if (name is "handle" or "newHandle" && value is JsonValue) o[name] = "（已隱藏）";
            else Clean(value);
    }
}

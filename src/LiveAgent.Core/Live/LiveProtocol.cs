using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LiveAgent.Core.Live;

public enum MediaResolution { Low, Medium, High }

/// <summary>How the screen after an action reaches the model. The documentation gives no ordering guarantee, so "probe freshness" picks one.</summary>
public enum FrameDelivery
{
    /// <summary>realtimeInput.video, then toolResponse.</summary>
    FrameThenResponse,
    /// <summary>The image inside functionResponse.parts.</summary>
    ResponsePart,
    /// <summary>toolResponse, then a clientContent turn holding the image.</summary>
    ResponseThenTurn,
}

/// <summary>Everything a connection is set up with. The same values are repeated when resuming.</summary>
public sealed record LiveSetup(string Model, string Instruction, JsonArray Tools, MediaResolution Resolution, int TriggerTokens, int TargetTokens)
{
    /// <summary>The client says where speech starts and ends; only for a session that is given recorded speech.</summary>
    public bool Voice { get; init; }
}

public sealed record ToolCall(string Id, string Name, JsonObject Args);

public sealed record Usage(int Prompt, int Response, int Total, JsonObject Raw)
{
    /// <summary>Prompt tokens of one modality ("IMAGE", "VIDEO", "TEXT", "AUDIO").</summary>
    public int PromptOf(string modality) => (Raw["promptTokensDetails"] as JsonArray)?.OfType<JsonObject>()
        .Where(d => string.Equals(d["modality"]?.ToString(), modality, StringComparison.OrdinalIgnoreCase))
        .Sum(d => LiveProtocol.Int(d["tokenCount"])) ?? 0;
}

/// <summary>One server message; it can carry several things at once.</summary>
public sealed record ServerMessage
{
    public bool SetupComplete { get; init; }
    public IReadOnlyList<ToolCall> ToolCalls { get; init; } = [];
    public IReadOnlyList<string> Cancelled { get; init; } = [];
    public bool HasModelTurn { get; init; }
    public bool TurnComplete { get; init; }
    /// <summary>Everything was generated; the turn can end later, once it would have been heard.</summary>
    public bool GenerationComplete { get; init; }
    public bool Interrupted { get; init; }
    /// <summary>Speech, 24 kHz 16-bit mono; null when the message has none.</summary>
    public byte[]? Audio { get; init; }
    public string? Transcript { get; init; }
    public Usage? Usage { get; init; }
    public bool GoAway { get; init; }
    /// <summary>A handle that may be used to resume; null when this message brings none.</summary>
    public string? ResumeHandle { get; init; }
    public string? Error { get; init; }
}

public static class LiveProtocol
{
    public const string DefaultModel = "gemini-4-live";
    public const string Url = "wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContent";
    private const string Jpeg = "image/jpeg";
    private static readonly JsonSerializerOptions Wire = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Setup(LiveSetup s, string? handle)
    {
        var resumption = new JsonObject();
        if (handle is not null) resumption["handle"] = handle;
        var message = new JsonObject
        {
            ["setup"] = new JsonObject
            {
                ["model"] = "models/" + s.Model,
                ["generationConfig"] = new JsonObject
                {
                    ["responseModalities"] = new JsonArray("AUDIO"),
                    ["mediaResolution"] = "MEDIA_RESOLUTION_" + s.Resolution.ToString().ToUpperInvariant(),
                },
                ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = s.Instruction }) },
                ["outputAudioTranscription"] = new JsonObject(),
                ["sessionResumption"] = resumption,
                ["contextWindowCompression"] = new JsonObject
                {
                    ["triggerTokens"] = s.TriggerTokens.ToString(CultureInfo.InvariantCulture),
                    ["slidingWindow"] = new JsonObject { ["targetTokens"] = s.TargetTokens.ToString(CultureInfo.InvariantCulture) },
                },
            },
        };
        if (s.Tools.Count > 0) message["setup"]!["tools"] = new JsonArray(new JsonObject { ["functionDeclarations"] = s.Tools.DeepClone() });
        // Recorded speech has no silence after it that the server could detect the end by.
        if (s.Voice) message["setup"]!["realtimeInputConfig"] = new JsonObject { ["automaticActivityDetection"] = new JsonObject { ["disabled"] = true } };
        return Text(message);
    }

    public static string ActivityStart() => """{"realtimeInput":{"activityStart":{}}}""";
    public static string ActivityEnd() => """{"realtimeInput":{"activityEnd":{}}}""";

    /// <summary>A piece of recorded speech: PCM, 16 kHz, 16-bit, mono.</summary>
    public static string Audio(byte[] pcm) => Text(new JsonObject
    {
        ["realtimeInput"] = new JsonObject { ["audio"] = new JsonObject { ["mimeType"] = "audio/pcm;rate=16000", ["data"] = Convert.ToBase64String(pcm) } },
    });

    public static string Frame(byte[] jpeg) => Text(new JsonObject
    {
        ["realtimeInput"] = new JsonObject { ["video"] = Blob(jpeg) },
    });

    /// <summary>A complete user turn. The image rides in the same turn because separate streams have no guaranteed order.</summary>
    public static string Turn(string text, byte[]? jpeg)
    {
        var parts = new JsonArray();
        if (jpeg is not null) parts.Add((JsonNode)new JsonObject { ["inlineData"] = Blob(jpeg) });
        parts.Add((JsonNode)new JsonObject { ["text"] = text });
        return Text(new JsonObject
        {
            ["clientContent"] = new JsonObject
            {
                ["turns"] = new JsonArray(new JsonObject { ["role"] = "user", ["parts"] = parts }),
                ["turnComplete"] = true,
            },
        });
    }

    /// <summary>Answers calls in order; <paramref name="jpeg"/> goes into the first answer.</summary>
    public static string ToolResponse(IReadOnlyList<(ToolCall Call, JsonObject Response)> answers, byte[]? jpeg = null)
    {
        var list = new JsonArray();
        foreach (var (call, response) in answers)
        {
            var item = new JsonObject { ["id"] = call.Id, ["name"] = call.Name, ["response"] = response.DeepClone() };
            if (jpeg is not null && list.Count == 0) item["parts"] = new JsonArray(new JsonObject { ["inlineData"] = Blob(jpeg) });
            list.Add((JsonNode)item);
        }
        return Text(new JsonObject { ["toolResponse"] = new JsonObject { ["functionResponses"] = list } });
    }

    /// <summary>Null when the text is not a JSON object. Unknown fields are ignored.</summary>
    public static ServerMessage? Parse(string text)
    {
        JsonObject? m;
        try { m = JsonNode.Parse(text) as JsonObject; }
        catch (JsonException) { return null; }
        if (m is null) return null;

        var content = m["serverContent"] as JsonObject;
        var update = m["sessionResumptionUpdate"] as JsonObject;
        var handle = update?["newHandle"]?.ToString();
        return new ServerMessage
        {
            SetupComplete = m["setupComplete"] is not null,
            ToolCalls = Items(m["toolCall"]?["functionCalls"]).OfType<JsonObject>()
                .Select(c => new ToolCall(c["id"]?.ToString() ?? "", c["name"]?.ToString() ?? "", c["args"]?.DeepClone() as JsonObject ?? [])).ToList(),
            Cancelled = Items(m["toolCallCancellation"]?["ids"]).Where(i => i is not null).Select(i => i!.ToString()).ToList(),
            HasModelTurn = content?["modelTurn"] is not null,
            TurnComplete = Flag(content?["turnComplete"]),
            GenerationComplete = Flag(content?["generationComplete"]),
            Interrupted = Flag(content?["interrupted"]),
            Audio = Speech(content?["modelTurn"]?["parts"]),
            Transcript = content?["outputTranscription"]?["text"]?.ToString(),
            Usage = m["usageMetadata"] is JsonObject u
                ? new Usage(Int(u["promptTokenCount"]), Int(u["responseTokenCount"]), Int(u["totalTokenCount"]), (JsonObject)u.DeepClone()) : null,
            GoAway = m["goAway"] is not null,
            ResumeHandle = Flag(update?["resumable"]) && !string.IsNullOrWhiteSpace(handle) ? handle : null,
            Error = m["error"] is JsonObject e ? $"{e["code"]} {e["status"]} {e["message"]}".Trim() : null,
        };
    }

    private static byte[]? Speech(JsonNode? parts)
    {
        var all = new List<byte>();
        foreach (var part in Items(parts))
            if (part?["inlineData"] is JsonObject data && data["mimeType"]?.ToString().StartsWith("audio/pcm", StringComparison.OrdinalIgnoreCase) == true)
                try { all.AddRange(Convert.FromBase64String(data["data"]?.ToString() ?? "")); }
                catch (FormatException) { } // a damaged piece is a gap in the sound, nothing more
        return all.Count > 0 ? [.. all] : null;
    }

    internal static int Int(JsonNode? n) => n is not null && int.TryParse(n.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : 0;
    private static bool Flag(JsonNode? n) => string.Equals(n?.ToString(), "true", StringComparison.OrdinalIgnoreCase);
    private static IEnumerable<JsonNode?> Items(JsonNode? n) => n as JsonArray ?? [];
    private static JsonObject Blob(byte[] jpeg) => new() { ["mimeType"] = Jpeg, ["data"] = Convert.ToBase64String(jpeg) };
    private static string Text(JsonObject o) => o.ToJsonString(Wire);
}

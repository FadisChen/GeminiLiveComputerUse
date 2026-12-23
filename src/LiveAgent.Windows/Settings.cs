using System.Text.Json;
using System.Text.Json.Serialization;
using LiveAgent.Core.Agent;
using LiveAgent.Core.Live;

namespace LiveAgent.Windows;

/// <summary>Values the probes measure; %APPDATA%\LiveAgent\settings.json, edited by hand or by a passed probe.</summary>
public sealed record Settings
{
    public string Model { get; init; } = LiveProtocol.DefaultModel;
    public MediaResolution Resolution { get; init; } = MediaResolution.High;
    public CaptureArea Area { get; init; } = CaptureArea.Screen;
    public FrameDelivery Delivery { get; init; } = FrameDelivery.ResponsePart;
    public int MaxWidth { get; init; } = 1440;
    public int TriggerTokens { get; init; } = 16_000;
    public int TargetTokens { get; init; } = 8_000;
    /// <summary>Tokens per minute to stay under; the free tier allows 65,000.</summary>
    public int TokensPerMinute { get; init; } = 60_000;

    /// <summary>What is said out loud.</summary>
    [JsonConverter(typeof(SavedVoice))]
    public VoiceMode Voice { get; init; } = VoiceMode.Result;

    /// <summary>Held to speak an instruction; a name of <see cref="System.Windows.Forms.Keys"/>.</summary>
    public string TalkKey { get; init; } = "F7";

    /// <summary>Which actions wait for the user's yes.</summary>
    public ConfirmMode Confirm { get; init; } = ConfirmMode.All;

    public static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LiveAgent");
    private static string File_ => Path.Combine(Folder, "settings.json");
    internal static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public static Settings Load()
    {
        if (!File.Exists(File_)) return new Settings();
        try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(File_), Json) ?? new Settings(); }
        catch (JsonException e) { throw new CommandException($"settings.json 格式錯誤：{e.Message}"); }
    }

    /// <summary>Returns the path of the file.</summary>
    public string Save()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(File_, JsonSerializer.Serialize(this, Json));
        return File_;
    }

    /// <summary>The virtual key code of <see cref="TalkKey"/>.</summary>
    public int TalkKeyCode() => Enum.TryParse<System.Windows.Forms.Keys>(TalkKey, ignoreCase: true, out var key) && key != System.Windows.Forms.Keys.None
        ? (int)key : throw new CommandException($"settings.json 的 TalkKey「{TalkKey}」不是按鍵名稱。");

    public LiveSetup Setup(string instruction, System.Text.Json.Nodes.JsonArray tools) =>
        new(Model, instruction, tools, Resolution, TriggerTokens, TargetTokens);
}

/// <summary>Anything but "Off" is <see cref="VoiceMode.Result"/>: older files can hold "All", which is gone.</summary>
internal sealed class SavedVoice : JsonConverter<VoiceMode>
{
    public override VoiceMode Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String && string.Equals(reader.GetString(), nameof(VoiceMode.Off), StringComparison.OrdinalIgnoreCase)
            ? VoiceMode.Off : VoiceMode.Result;

    public override void Write(Utf8JsonWriter writer, VoiceMode value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString());
}

/// <summary>A problem the user can fix; shown without a stack trace.</summary>
public sealed class CommandException(string message) : Exception(message);

/// <summary>One JSON object per line.</summary>
public sealed class JsonLog : IDisposable
{
    private static readonly JsonSerializerOptions Line = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly StreamWriter _writer;
    public string FilePath { get; }

    public JsonLog(string folder, string name)
    {
        var directory = Path.Combine(Settings.Folder, folder);
        Directory.CreateDirectory(directory);
        FilePath = Path.Combine(directory, $"{DateTime.Now:yyyyMMdd-HHmmss}-{name}.jsonl");
        _writer = new StreamWriter(FilePath) { AutoFlush = true };
    }

    public void Write(object value)
    {
        lock (_writer) _writer.WriteLine(JsonSerializer.Serialize(new { at = DateTimeOffset.Now, data = value }, Line));
    }

    public void Dispose() => _writer.Dispose();
}

using System.Globalization;
using System.Text.Json.Nodes;

namespace LiveAgent.Core.Agent;

/// <summary>A point in the model's 0–999 coordinates and what it says is there.</summary>
public sealed record Point(int X, int Y, string Label);

/// <summary>The only things the model may ask for. Each maps to one function declaration.</summary>
public abstract record AgentAction
{
    public virtual Point? At => null;
    /// <summary>Changes something when run twice, so it must not be repeated by accident after a reconnect.</summary>
    public virtual bool Repeatable => false;
    public abstract string Describe();
    /// <summary>For the run log: like <see cref="Describe"/>, without what was typed.</summary>
    public virtual string Log() => Describe();
}

public sealed record ClickAction(Point Target, bool Right = false, bool Double = false) : AgentAction
{
    public override Point? At => Target;
    public override string Describe() => $"{(Double ? "連按兩下" : Right ? "按右鍵" : "點擊")}「{Target.Label}」";
}

public sealed record ClickElementAction(int Id, string Label) : AgentAction
{
    public override string Describe() => $"點擊元素 #{Id}「{Label}」";
}

public sealed record TypeTextAction(Point? Target, string Text, bool Append, bool PressEnter) : AgentAction
{
    public override Point? At => Target;
    private string Where => Target is null ? "目前焦點" : $"「{Target.Label}」";
    public override string Describe() => $"在{Where}輸入「{Text.ReplaceLineEndings("⏎")}」{(PressEnter ? "並按 Enter" : "")}";
    public override string Log() => $"在{Where}輸入 {Text.Length} 字{(PressEnter ? "並按 Enter" : "")}";
}

public sealed record PressKeysAction(string Keys) : AgentAction
{
    public override string Describe() => $"按下 {Keys}";
}

public sealed record ScrollAction(Point? Target, string Direction, int Amount) : AgentAction
{
    public override Point? At => Target;
    public override bool Repeatable => true;
    public override string Describe() => $"向{Direction switch { "up" => "上", "down" => "下", "left" => "左", _ => "右" }}捲動 {Amount} 格";
}

public sealed record OpenAppAction(string AppName) : AgentAction
{
    public override string Describe() => $"開啟程式「{AppName}」";
}

public sealed record OpenUrlAction(Uri Url) : AgentAction
{
    public override string Describe() => $"用瀏覽器開啟 {Url}";
}

public sealed record WaitAction(int Seconds) : AgentAction
{
    public override bool Repeatable => true;
    public override string Describe() => $"等待 {Seconds} 秒";
}

public sealed record ListElementsAction : AgentAction
{
    public override bool Repeatable => true;
    public override string Describe() => "讀取元素清單";
}

public sealed record FinishAction(bool Success, string Summary) : AgentAction
{
    public override string Describe() => (Success ? "完成：" : "無法完成：") + Summary;
}

public sealed record ParsedAction(AgentAction? Action, string? Error)
{
    public static implicit operator ParsedAction(AgentAction a) => new(a, null);
    public static ParsedAction Fail(string error) => new(null, error);
}

/// <summary>Validates a function call. Anything malformed is refused with a message the model can act on.</summary>
public static class ActionParser
{
    public const int MaxTypeChars = 500;

    public static ParsedAction Parse(string name, JsonObject args) => name switch
    {
        "click_element" => Int(args, "id") is { } id and > 0 && Str(args, "target")?.Trim() is { Length: > 0 and <= 80 } label
            ? new ClickElementAction(id, label) : ParsedAction.Fail("請從最新清單照抄 id 與 target 名稱。"),
        "click" => At(args, required: true) is var (p, error) && error is not null
            ? ParsedAction.Fail(error) : new ClickAction(p!, Str(args, "button") == "right", Bool(args, "double_click")),
        "type_text" => ParseType(args),
        "press_keys" => KeyCombo.Normalize(Str(args, "keys")) is { } keys
            ? new PressKeysAction(keys) : ParsedAction.Fail("keys 格式不正確，請用像 ctrl+s、alt+tab、enter 的按鍵名稱，最多 4 個按鍵。"),
        "scroll" => ParseScroll(args),
        "open_app" => Str(args, "name")?.Trim() is { Length: > 0 and <= 100 } app
            ? new OpenAppAction(app) : ParsedAction.Fail("name 必須是開始功能表上的程式名稱（1～100 字）。"),
        "open_url" => ParseUrl(args),
        "wait" => Int(args, "seconds") is { } s and >= 1 and <= 5 ? new WaitAction(s) : ParsedAction.Fail("seconds 必須是 1～5 的整數。"),
        "list_elements" => new ListElementsAction(),
        "finish" => Str(args, "summary")?.Trim() is { Length: > 0 and <= 500 } summary
            ? new FinishAction(Bool(args, "success"), summary) : ParsedAction.Fail("summary 必須是 1～500 字的結果說明。"),
        _ => ParsedAction.Fail($"沒有名為 {name} 的工具。"),
    };

    private static ParsedAction ParseType(JsonObject args)
    {
        var (p, error) = At(args, required: false);
        if (error is not null) return ParsedAction.Fail(error);
        var text = Str(args, "text") ?? "";
        if (text.Length is 0 or > MaxTypeChars) return ParsedAction.Fail($"text 必須是 1～{MaxTypeChars} 字。");
        return new TypeTextAction(p, text, Bool(args, "append"), Bool(args, "press_enter"));
    }

    private static ParsedAction ParseScroll(JsonObject args)
    {
        var (p, error) = At(args, required: false);
        if (error is not null) return ParsedAction.Fail(error);
        var direction = Str(args, "direction")?.ToLowerInvariant();
        if (direction is not ("up" or "down" or "left" or "right")) return ParsedAction.Fail("direction 必須是 up、down、left 或 right。");
        var amount = args["amount"] is null ? 3 : Int(args, "amount");
        return amount is >= 1 and <= 10 ? new ScrollAction(p, direction, amount.Value) : ParsedAction.Fail("amount 必須是 1～10。");
    }

    private static ParsedAction ParseUrl(JsonObject args) =>
        Str(args, "url")?.Trim() is { Length: > 0 and <= 2048 } raw && Uri.TryCreate(raw, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) && uri.UserInfo.Length == 0
            ? new OpenUrlAction(uri) : ParsedAction.Fail("url 必須是完整的 http 或 https 網址。");

    private static (Point? At, string? Error) At(JsonObject args, bool required)
    {
        if (args["x"] is null && args["y"] is null && !required) return (null, null);
        if (Int(args, "x") is not { } x || Int(args, "y") is not { } y || x is < 0 or > 999 || y is < 0 or > 999)
            return (null, "x 與 y 都必須是 0～999 的整數。");
        var label = Str(args, "target")?.ReplaceLineEndings(" ").Trim() ?? "";
        if (label.Length == 0) return (null, "指定座標時必須用 target 說明該位置是什麼。");
        return (new Point(x, y, label.Length > 80 ? label[..80] : label), null);
    }

    private static string? Str(JsonObject o, string key) => o[key]?.ToString();
    private static bool Bool(JsonObject o, string key) => string.Equals(Str(o, key), "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>Accepts 3, 3.0 and "3" (models are loose with numbers); rejects 2.5.</summary>
    private static int? Int(JsonObject o, string key) =>
        double.TryParse(Str(o, key), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d == Math.Floor(d) && Math.Abs(d) < int.MaxValue ? (int)d : null;
}

namespace LiveAgent.Core.Agent;

public enum Verdict { Allow, Confirm, Refuse }

public sealed record Safety(Verdict Verdict, string Reason);

/// <summary>
/// Local, model-independent check before every action. The model's own label and what accessibility reports are both
/// looked at, and any doubt asks the user: the model picks points from a picture and can be wrong about what is there.
/// </summary>
public static class SafetyPolicy
{
    private static readonly string[] SensitiveWords =
    [
        "送出", "傳送", "發送", "寄出", "提交", "付款", "支付", "購買", "結帳", "下單", "訂購", "刪除", "移除", "清除", "清空",
        "發佈", "發布", "張貼", "分享", "解除安裝", "格式化", "轉帳", "永久", "關閉", "結束", "登出", "不要儲存", "不儲存",
        "submit", "send", "pay", "buy", "purchase", "checkout", "order", "delete", "remove", "erase", "post",
        "publish", "share", "uninstall", "format", "transfer", "close", "exit", "quit", "sign out", "log out", "don't save",
    ];

    private static readonly HashSet<string> SafeKeys = new(StringComparer.Ordinal)
    {
        "tab", "shift+tab", "esc", "space", "backspace", "up", "down", "left", "right", "home", "end", "pageup",
        "pagedown", "ctrl+home", "ctrl+end", "ctrl+a", "ctrl+c", "ctrl+x", "ctrl+v", "ctrl+z", "ctrl+y", "ctrl+f",
        "ctrl+t", "ctrl+n", "ctrl+l", "ctrl+tab", "ctrl+shift+tab", "alt+tab", "alt+left", "alt+right", "f5", "f6",
        "f3", "f1", "ctrl+=", "ctrl+-", "ctrl+0", "win", "win+d", "win+e", "win+up", "win+down",
        "win+left", "win+right", "alt", "f10", "apps", "shift+f10",
    };

    /// <summary>Accessibility names calculator keys in words.</summary>
    private static readonly Dictionary<string, string> Spoken = new()
    {
        ["零"] = "0", ["一"] = "1", ["二"] = "2", ["三"] = "3", ["四"] = "4", ["五"] = "5", ["六"] = "6", ["七"] = "7", ["八"] = "8", ["九"] = "9",
        ["加"] = "+", ["減"] = "-", ["乘"] = "×", ["除"] = "÷", ["等於"] = "=", ["加號"] = "+", ["減號"] = "-", ["乘以"] = "×", ["除以"] = "÷",
        ["Zero"] = "0", ["One"] = "1", ["Two"] = "2", ["Three"] = "3", ["Four"] = "4", ["Five"] = "5", ["Six"] = "6", ["Seven"] = "7",
        ["Eight"] = "8", ["Nine"] = "9", ["Plus"] = "+", ["Minus"] = "-", ["Multiply by"] = "×", ["Divide by"] = "÷", ["Equals"] = "=",
    };

    public static Safety Evaluate(AgentAction action, Target? target, ElementInfo? focused)
    {
        if (target?.Refusal is { } refusal) return new(Verdict.Refuse, refusal);
        return action switch
        {
            WaitAction or ScrollAction or ListElementsAction or FinishAction => Allow,
            ClickAction c => Click(c.Target, target),
            TypeTextAction t => Type(t, target, focused),
            PressKeysAction k => Keys(k.Keys, focused),
            OpenAppAction => Allow,
            OpenUrlAction => Confirm("網址可能把資料帶到外部網站"),
            _ => Confirm("未分類的動作"),
        };
    }

    private static Safety Click(Point at, Target? target)
    {
        if (LooksSensitive(at.Label)) return Confirm($"「{at.Label}」看起來會送出、付款、關閉或刪除");
        if (target?.Element is not { Interactive: true } e) return Confirm("無法確認這個位置是什麼");
        if (LooksSensitive(e.Name)) return Confirm($"「{e.Name}」看起來會送出、付款、關閉或刪除");
        // Fields and document areas are named after their content or not at all.
        if (!e.Editable && !Matches(at.Label, e.Name)) return Confirm($"模型說要點「{at.Label}」，但該位置是{e.Role}「{e.Name}」");
        return Allow;
    }

    private static Safety Type(TypeTextAction t, Target? target, ElementInfo? focused)
    {
        var into = t.Target is null ? focused : target?.Element;
        if (into?.IsPassword == true) return new(Verdict.Refuse, "不會在密碼欄位輸入");
        // A newline typed into a chat box or terminal acts like Enter.
        if (t.PressEnter || t.Text.AsSpan().ContainsAny('\n', '\r')) return Confirm("輸入後按 Enter 可能送出內容");
        return into is { Editable: true } ? Allow : Confirm("無法確認這個位置是輸入欄位");
    }

    private static Safety Keys(string keys, ElementInfo? focused)
    {
        if (focused?.IsPassword == true && TypesText(keys)) return new(Verdict.Refuse, "不會在密碼欄位輸入");
        // Space presses the button that has the focus.
        if (keys == "space" && LooksSensitive(focused?.Name)) return Confirm($"空白鍵會按下「{focused!.Name}」");
        return SafeKeys.Contains(keys) || (keys.Length == 1 && char.IsAsciiLetterOrDigit(keys[0]))
            ? Allow : Confirm($"{keys} 可能送出、儲存、關閉或執行指令");
    }

    public static bool TypesText(string keys)
    {
        var parts = keys.Split('+');
        return keys is "ctrl+v" or "shift+insert" || (!parts.Any(p => p is "ctrl" or "alt" or "win") && (parts[^1].Length == 1 || parts[^1] == "space"));
    }

    public static bool LooksSensitive(string? name) =>
        !string.IsNullOrWhiteSpace(name) && SensitiveWords.Any(w => name.Contains(w, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether the model's label can mean the element: they share a Chinese character, a word of 3+ letters, or a digit/symbol.</summary>
    internal static bool Matches(string label, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (label.Contains(name, StringComparison.OrdinalIgnoreCase) || name.Contains(label, StringComparison.OrdinalIgnoreCase)) return true;
        if (Spoken.TryGetValue(name.Trim(), out var symbol))
            return label.Contains(symbol) || (symbol == "×" && label.Contains('*')) || (symbol == "÷" && label.Contains('/')) || (symbol == "-" && label.Contains('−'));
        const string generic = "按鈕選單項目連結圖示欄位標籤的";
        if (label.Any(c => c >= 0x4E00 && c <= 0x9FFF && !generic.Contains(c) && name.Contains(c))) return true;
        return label.Split([' ', '-', '_', '.', ',', '(', ')', '「', '」'], StringSplitOptions.RemoveEmptyEntries)
            .Any(w => w.Length >= 3 && w.All(char.IsAscii) && !w.Equals("button", StringComparison.OrdinalIgnoreCase) && name.Contains(w, StringComparison.OrdinalIgnoreCase));
    }

    private static readonly Safety Allow = new(Verdict.Allow, "");
    private static Safety Confirm(string why) => new(Verdict.Confirm, why);
}

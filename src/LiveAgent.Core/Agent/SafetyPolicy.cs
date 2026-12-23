using System.Text.RegularExpressions;

namespace LiveAgent.Core.Agent;

public enum Verdict { Allow, Confirm, Refuse }

/// <summary>Which doubts are put to the user. Refusals are the same in both.</summary>
public enum ConfirmMode
{
    All,
    /// <summary>Only what may pay, send, submit, publish or delete.</summary>
    Important,
}

/// <summary><see cref="Critical"/> marks a confirmation that no mode skips.</summary>
public sealed record Safety(Verdict Verdict, string Reason, bool Critical = false)
{
    public Safety In(ConfirmMode mode) =>
        mode == ConfirmMode.Important && Verdict == Verdict.Confirm && !Critical ? new(Verdict.Allow, "") : this;
}

/// <summary>
/// Local, model-independent check before every action. The model's own label and what accessibility reports are both
/// looked at, and any doubt asks the user: the model picks points from a picture and can be wrong about what is there.
/// </summary>
public static class SafetyPolicy
{
    /// <summary>Money, something leaving the computer or something lost: asked about in every mode.</summary>
    private static readonly string[] CriticalWords =
    [
        "送出", "傳送", "發送", "寄出", "提交", "送件", "送單", "送審", "付款", "支付", "購買", "買單", "結帳", "下單", "下標", "訂購",
        "訂閱", "繳費", "匯款", "轉帳", "儲值", "捐款", "刷卡", "申請", "報名", "預約", "確認", "確定", "刪除", "移除", "清除", "清空",
        "發佈", "發布", "發表", "張貼", "分享", "解除安裝", "格式化", "永久", "不要儲存", "不儲存",
        "submit", "send", "pay", "buy", "purchase", "checkout", "order", "subscribe", "confirm", "delete", "remove", "erase", "post",
        "publish", "share", "uninstall", "format", "transfer", "don't save",
    ];

    private static readonly string[] OtherSensitiveWords = ["關閉", "結束", "登出", "close", "exit", "quit", "sign out", "log out"];

    // Only the browser's own bar: "Email address" or a form's 網址 field submits on Enter.
    private static readonly string[] SearchWords = ["搜尋", "search", "網址與搜尋列", "網址列", "address bar", "address and search bar"];

    /// <summary>A sum typed into a calculator: an operator between numbers, and nothing but arithmetic.</summary>
    private static readonly Regex Sum = new(@"^(?=.*(\d\s*[+*×÷]\s*\(?\d|=))[\d\s+\-*/×÷().,%=]+$", RegexOptions.CultureInvariant);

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
            ClickElementAction c => Click(new Point(0, 0, c.Label), target),
            TypeTextAction t => Type(t, target, focused),
            PressKeysAction k => Keys(k.Keys, focused),
            OpenAppAction => Allow,
            OpenUrlAction u => Confirm("網址可能把資料帶到外部網站", critical: u.Url.PathAndQuery.Length > 200),
            _ => Confirm("未分類的動作"),
        };
    }

    private static Safety Click(Point at, Target? target)
    {
        // Critical words first, on both names: text that accessibility calls plain can still be a button.
        var element = target?.Element;
        if (IsCritical(at.Label)) return Confirm($"「{at.Label}」看起來會付款、送出或刪除", critical: true);
        if (IsCritical(element?.Name)) return Confirm($"「{element!.Name}」看起來會付款、送出或刪除", critical: true);
        if (LooksSensitive(at.Label)) return Confirm($"「{at.Label}」看起來會關閉或登出");
        if (element is not { Interactive: true } e) return Confirm("無法確認這個位置是什麼");
        if (LooksSensitive(e.Name)) return Confirm($"「{e.Name}」看起來會關閉或登出");
        // Fields and document areas are named after their content or not at all.
        if (!e.Editable && !Matches(at.Label, e.Name)) return Confirm($"模型說要點「{at.Label}」，但該位置是{e.Role}「{e.Name}」");
        return Allow;
    }

    private static Safety Type(TypeTextAction t, Target? target, ElementInfo? focused)
    {
        var into = t.Target is null ? focused : target?.Element;
        if (into?.IsPassword == true) return new(Verdict.Refuse, "不會在密碼欄位輸入");
        // A newline typed into a chat box or terminal acts like Enter.
        var newline = t.Text.AsSpan().ContainsAny('\n', '\r');
        if (t.PressEnter || newline)
        {
            var harmless = !newline && (Sum.IsMatch(t.Text) || IsSearch(t.Target?.Label) || IsSearch(into?.Name));
            return Confirm("輸入後按 Enter 可能送出內容", critical: !harmless);
        }
        return into is { Editable: true } ? Allow : Confirm("無法確認這個位置是輸入欄位");
    }

    private static Safety Keys(string keys, ElementInfo? focused)
    {
        if (focused?.IsPassword == true && TypesText(keys)) return new(Verdict.Refuse, "不會在密碼欄位輸入");
        // Space presses the button that has the focus.
        if (keys == "space" && LooksSensitive(focused?.Name)) return Confirm($"空白鍵會按下「{focused!.Name}」", IsCritical(focused.Name));
        if (SafeKeys.Contains(keys) || (keys.Length == 1 && char.IsAsciiLetterOrDigit(keys[0]))) return Allow;
        var parts = keys.Split('+');
        // Enter submits forms and sends messages; alt+s sends mail.
        var critical = parts.Contains("delete") || keys == "alt+s" || (parts.Contains("enter") && !(keys == "enter" && IsSearch(focused?.Name)));
        return Confirm($"{keys} 可能送出、儲存、關閉或執行指令", critical);
    }

    public static bool TypesText(string keys)
    {
        var parts = keys.Split('+');
        return keys is "ctrl+v" or "shift+insert" || (!parts.Any(p => p is "ctrl" or "alt" or "win") && (parts[^1].Length == 1 || parts[^1] == "space"));
    }

    public static bool LooksSensitive(string? name) => IsCritical(name) || Has(OtherSensitiveWords, name);
    private static bool IsCritical(string? name) => Has(CriticalWords, name);
    private static bool IsSearch(string? name) => Has(SearchWords, name) && !IsCritical(name);
    private static bool Has(string[] words, string? name) =>
        !string.IsNullOrWhiteSpace(name) && words.Any(w => name.Contains(w, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether the model's label can mean the element: they share a Chinese character, a word of 3+ letters, or a digit/symbol.</summary>
    internal static bool Matches(string label, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (label.Contains(name, StringComparison.OrdinalIgnoreCase) || name.Contains(label, StringComparison.OrdinalIgnoreCase)) return true;
        if (Spoken.TryGetValue(name.Trim(), out var symbol))
            return label.Contains(symbol) || (symbol == "×" && label.Contains('*')) || (symbol == "÷" && label.Contains('/')) || (symbol == "-" && label.Contains('−'));
        // Opposite page controls share 一頁, which would pass the loose character check below.
        if ((label.Contains("上一頁") && name.Contains("下一頁")) ||
            (label.Contains("下一頁") && name.Contains("上一頁"))) return false;
        const string generic = "按鈕選單項目連結圖示欄位標籤的";
        if (label.Any(c => c >= 0x4E00 && c <= 0x9FFF && !generic.Contains(c) && name.Contains(c))) return true;
        return label.Split([' ', '-', '_', '.', ',', '(', ')', '「', '」'], StringSplitOptions.RemoveEmptyEntries)
            .Any(w => w.Length >= 3 && w.All(char.IsAscii) && !w.Equals("button", StringComparison.OrdinalIgnoreCase) && name.Contains(w, StringComparison.OrdinalIgnoreCase));
    }

    private static readonly Safety Allow = new(Verdict.Allow, "");
    private static Safety Confirm(string why, bool critical = false) => new(Verdict.Confirm, why, critical);
}

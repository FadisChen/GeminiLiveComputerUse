using LiveAgent.Core.Agent;

namespace LiveAgent.Tests;

public class ConfirmTests
{
    private static ElementInfo Element(string name, bool interactive = true, bool editable = false) =>
        new("按鈕", name, interactive, editable, false, 0, 0, 10, 10);

    private static Verdict Important(AgentAction action, ElementInfo? at = null, ElementInfo? focused = null) =>
        SafetyPolicy.Evaluate(action, at is null ? null : new Target(1, 1, at), focused).In(ConfirmMode.Important).Verdict;

    private static ClickAction Click(string label) => new(new Point(1, 1, label));

    [Theory]
    [InlineData("付款", "付款", true)]
    [InlineData("下一步", "提交訂單", true)]
    [InlineData("確定", "確定", true)]
    [InlineData("付款", "付款", false)]
    public void Critical_clicks_still_ask(string label, string name, bool interactive) =>
        Assert.Equal(Verdict.Confirm, Important(Click(label), Element(name, interactive)));

    [Theory]
    [InlineData("搜尋按鈕", "search", true)]
    [InlineData("某個圖示", "", false)]
    [InlineData("分頁", "關閉", true)]
    public void Doubts_pass(string label, string name, bool interactive) =>
        Assert.Equal(Verdict.Allow, Important(Click(label), Element(name, interactive)));

    [Theory]
    [InlineData("王小明", "搜尋欄位", Verdict.Allow)]
    [InlineData("35+18+92", "顯示", Verdict.Allow)]
    [InlineData("12345678", "顯示", Verdict.Confirm)]
    [InlineData("0912-345-678", "電話", Verdict.Confirm)]
    [InlineData("你好", "訊息", Verdict.Confirm)]
    [InlineData("a@b.c", "Email address", Verdict.Confirm)]
    public void Enter_asks_unless_it_searches_or_calculates(string text, string focused, Verdict expected) =>
        Assert.Equal(expected, Important(new TypeTextAction(null, text, false, true), focused: Element(focused, editable: true)));

    [Theory]
    [InlineData("enter", "訊息", Verdict.Confirm)]
    [InlineData("enter", "網址與搜尋列", Verdict.Allow)]
    [InlineData("ctrl+enter", "網址與搜尋列", Verdict.Confirm)]
    [InlineData("delete", "清單", Verdict.Confirm)]
    [InlineData("ctrl+s", "內容", Verdict.Allow)]
    public void Keys(string keys, string focused, Verdict expected) =>
        Assert.Equal(expected, Important(new PressKeysAction(keys), focused: Element(focused)));
}

using System.Text.Json.Nodes;
using LiveAgent.Core.Agent;

namespace LiveAgent.Tests;

public class ActionTests
{
    private static ParsedAction Parse(string name, string args) => ActionParser.Parse(name, (JsonObject)JsonNode.Parse(args)!);
    private static ElementInfo Element(string name, bool interactive = true, bool editable = false, bool password = false) => new("按鈕", name, interactive, editable, password, 0, 0, 10, 10);
    private static Verdict Click(string label, ElementInfo? e) => SafetyPolicy.Evaluate(new ClickAction(new Point(1, 1, label)), new Target(1, 1, e), null).Verdict;

    [Theory]
    [InlineData("click", """{"x":1000,"y":0,"target":"a"}""")]
    [InlineData("click", """{"x":1.5,"y":0,"target":"a"}""")]
    [InlineData("click", """{"x":1,"y":2}""")]
    [InlineData("click_element", """{"id":0,"target":"儲存"}""")]
    [InlineData("click_element", """{"id":1}""")]
    [InlineData("type_text", """{"text":""}""")]
    [InlineData("type_text", """{"text":"a","x":3}""")]
    [InlineData("open_url", """{"url":"file:///c:/x"}""")]
    [InlineData("open_url", """{"url":"https://user:pw@example.com"}""")]
    [InlineData("press_keys", """{"keys":"ctrl+banana"}""")]
    [InlineData("scroll", """{"direction":"down","amount":11}""")]
    [InlineData("shell", "{}")]
    public void Refuses_malformed_calls(string name, string args) => Assert.NotNull(Parse(name, args).Error);

    [Fact]
    public void Accepts_loose_numbers() =>
        Assert.Equal(new ClickAction(new Point(3, 4, "a")), Parse("click", """{"x":"3","y":4.0,"target":"a"}""").Action);

    [Fact]
    public void Element_id_cannot_skip_critical_confirmation()
    {
        var action = Assert.IsType<ClickElementAction>(Parse("click_element", """{"id":3,"target":"付款"}""").Action);
        var safety = SafetyPolicy.Evaluate(action, new Target(1, 1, Element("付款")), null);
        Assert.Equal(Verdict.Confirm, safety.In(ConfirmMode.Important).Verdict);
    }

    [Fact]
    public void Typed_text_stays_out_of_the_log() =>
        Assert.DoesNotContain("秘密", Parse("type_text", """{"text":"秘密"}""").Action!.Log());

    // Physical pixels at 100, 150 and 200 % scaling, and an offset window.
    [Theory]
    [InlineData(0, 0, 1920, 1080)]
    [InlineData(0, 0, 2880, 1620)]
    [InlineData(0, 0, 3840, 2160)]
    [InlineData(300, 150, 1100, 700)]
    public void Coordinates_survive_the_round_trip(int left, int top, int width, int height)
    {
        var f = new Frame(1, [], left, top, width, height, [], 0, 0, 0, "");
        foreach (var n in new[] { 0, 1, 250, 500, 998, 999 })
        {
            var (x, y) = f.ToScreen(n, n);
            Assert.InRange(x, left, left + width - 1);
            Assert.InRange(y, top, top + height - 1);
            var back = f.ToNormalized(x, y);
            Assert.True(Math.Abs(back.X - n) <= 2 && Math.Abs(back.Y - n) <= 2); // a cell can be about one pixel
        }
    }

    [Fact]
    public void Difference_is_local()
    {
        var a = FakeDesktop.Make(1, 100);
        var b = a with { Gray = (byte[])a.Gray.Clone() };
        for (var y = 0; y < 20; y++) for (var x = 0; x < 20; x++) b.Gray[y * 100 + x] = 200;
        Assert.True(FrameDiff.Around(a, b, 100, 100) > 0.5);
        Assert.Equal(0, FrameDiff.Around(a, b, 800, 800));
        Assert.Equal(1, FrameDiff.Around(a, b with { Left = 5 }, 800, 800));
    }

    [Fact]
    public void Clicks_are_allowed_only_when_both_sides_agree()
    {
        Assert.Equal(Verdict.Allow, Click("儲存按鈕", Element("儲存(S)")));
        Assert.Equal(Verdict.Allow, Click("7", Element("七")));
        Assert.Equal(Verdict.Confirm, Click("取消按鈕", Element("儲存")));      // names disagree
        Assert.Equal(Verdict.Confirm, Click("下一步", Element("刪除")));        // accessibility says delete
        Assert.Equal(Verdict.Confirm, Click("刪除", Element("項目")));          // the model says delete
        Assert.Equal(Verdict.Confirm, Click("圖示", null));                     // nothing known
        Assert.Equal(Verdict.Confirm, Click("畫布", Element("畫布", interactive: false)));
        Assert.Equal(Verdict.Refuse, SafetyPolicy.Evaluate(new ClickAction(new Point(1, 1, "x")), new Target(1, 1, null, Refusal: "admin"), null).Verdict);
    }

    [Fact]
    public void Passwords_are_never_typed()
    {
        var password = Element("密碼", editable: true, password: true);
        Assert.Equal(Verdict.Refuse, SafetyPolicy.Evaluate(new TypeTextAction(null, "x", false, false), null, password).Verdict);
        Assert.Equal(Verdict.Refuse, SafetyPolicy.Evaluate(new TypeTextAction(new Point(1, 1, "欄位"), "x", false, true), new Target(1, 1, password), null).Verdict);
        Assert.Equal(Verdict.Refuse, SafetyPolicy.Evaluate(new PressKeysAction("a"), null, password).Verdict);
        Assert.Equal(Verdict.Refuse, SafetyPolicy.Evaluate(new PressKeysAction("ctrl+v"), null, password).Verdict);
    }

    [Theory]
    [InlineData("enter", Verdict.Confirm)]
    [InlineData("alt+f4", Verdict.Confirm)]
    [InlineData("win+r", Verdict.Confirm)]
    [InlineData("ctrl+a", Verdict.Allow)]
    [InlineData("a", Verdict.Allow)]
    public void Keys(string keys, Verdict expected) => Assert.Equal(expected, SafetyPolicy.Evaluate(new PressKeysAction(keys), null, null).Verdict);

    [Fact]
    public void Newlines_and_urls_ask()
    {
        var field = Element("內容", editable: true);
        Assert.Equal(Verdict.Allow, SafetyPolicy.Evaluate(new TypeTextAction(null, "a", false, false), null, field).Verdict);
        Assert.Equal(Verdict.Confirm, SafetyPolicy.Evaluate(new TypeTextAction(null, "a\nb", false, false), null, field).Verdict);
        Assert.Equal(Verdict.Confirm, SafetyPolicy.Evaluate(new OpenUrlAction(new Uri("https://example.com")), null, null).Verdict);
    }
}

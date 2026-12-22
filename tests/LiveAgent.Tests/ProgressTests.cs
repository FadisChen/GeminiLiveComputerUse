using LiveAgent.Core.Agent;

namespace LiveAgent.Tests;

public class ProgressTests
{
    private readonly ProgressWatch _watch = new();
    private static ClickAction Click(int x = 500) => new(new Point(x, 500, "下一步"));

    private int StepsUntilStop(Func<int, AgentAction?> action, bool? changed)
    {
        for (var i = 1; i <= 50; i++) if (_watch.After(action(i), changed) is not null) return i;
        return -1;
    }

    [Fact] public void The_same_click_is_stopped_even_if_the_screen_changes() => Assert.Equal(10, StepsUntilStop(i => Click(500 + i % 2 * 5), true));
    [Fact] public void Different_clicks_that_change_something_go_on() => Assert.Equal(-1, StepsUntilStop(i => Click(i % 2 * 100), true));
    [Fact] public void Scrolling_goes_on_while_the_page_moves() => Assert.Equal(-1, StepsUntilStop(_ => new ScrollAction(null, "down", 3), true));
    [Fact] public void Scrolling_at_the_end_of_a_page_stops() => Assert.Equal(5, StepsUntilStop(_ => new ScrollAction(null, "down", 3), false));
    [Fact] public void Single_keys_may_repeat_but_shortcuts_may_not()
    {
        Assert.Equal(-1, StepsUntilStop(_ => new PressKeysAction("tab"), true));
        Assert.Equal(10, StepsUntilStop(_ => new PressKeysAction("ctrl+n"), true));
    }
    [Fact] public void Waiting_is_not_being_stuck() => Assert.Equal(-1, StepsUntilStop(_ => new WaitAction(5), false));

    [Fact] public void Steps_lost_to_the_connection_do_not_count() => Assert.Equal(-1, StepsUntilStop(i => Click(i % 2 * 100), null));

    [Fact]
    public void One_change_starts_the_count_again()
    {
        for (var i = 0; i < 4; i++) Assert.Null(_watch.After(Click(i * 100), false));
        Assert.Null(_watch.After(Click(900), true));
        for (var i = 0; i < 4; i++) Assert.Null(_watch.After(Click(i * 100), false));
        Assert.NotNull(_watch.After(null, false));
    }

    [Fact]
    public void A_typed_character_counts_as_a_change_and_a_caret_does_not()
    {
        static Frame F(int dark)
        {
            var gray = Enumerable.Repeat((byte)255, 1440 * 810).ToArray();
            Array.Fill(gray, (byte)0, 5000, dark);
            return new Frame(1, [], 0, 0, 1920, 1080, gray, 1440, 810, 1, "");
        }
        Assert.True(ProgressWatch.Changed(F(0), F(150)));
        Assert.False(ProgressWatch.Changed(F(0), F(30)));
    }
}

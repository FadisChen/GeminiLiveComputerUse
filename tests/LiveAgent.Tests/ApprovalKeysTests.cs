using LiveAgent.Core.Agent;
using Microsoft.Extensions.Time.Testing;

namespace LiveAgent.Tests;

public class ApprovalKeysTests
{
    private readonly FakeTimeProvider _time = new();
    private readonly ApprovalKeys _keys;

    public ApprovalKeysTests() => _keys = new ApprovalKeys(_time);

    private void Ask(int waitMs = 600) { _keys.Open(); _time.Advance(TimeSpan.FromMilliseconds(waitMs)); }

    [Theory]
    [InlineData(ApprovalKeys.Yes, true)]
    [InlineData(ApprovalKeys.No, false)]
    public void Answers_once_and_hides_the_whole_press_from_the_app(int key, bool expected)
    {
        Ask();
        Assert.Equal((true, expected), _keys.OnKey(key, true, false));
        Assert.Equal((true, (bool?)null), _keys.OnKey(key, true, false)); // held down
        Assert.Equal((true, (bool?)null), _keys.OnKey(key, false, false));
        Assert.Equal((false, (bool?)null), _keys.OnKey(key, true, false)); // no question any more
    }

    [Fact]
    public void Keys_sent_by_programs_never_answer()
    {
        Ask();
        Assert.Equal((false, (bool?)null), _keys.OnKey(ApprovalKeys.Yes, true, true));
        Assert.True(_keys.Ready);
    }

    [Fact]
    public void Yes_right_after_the_question_appears_is_ignored_but_no_counts()
    {
        Ask(100);
        Assert.False(_keys.Ready);
        Assert.Equal((true, (bool?)null), _keys.OnKey(ApprovalKeys.Yes, true, false));
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal((true, (bool?)null), _keys.OnKey(ApprovalKeys.Yes, true, false)); // still the same press
        Ask(100);
        Assert.Equal((true, false), _keys.OnKey(ApprovalKeys.No, true, false));
    }

    [Fact]
    public void A_key_held_since_before_the_question_stays_with_the_app()
    {
        Assert.Equal((false, (bool?)null), _keys.OnKey(ApprovalKeys.Yes, true, false));
        Ask();
        Assert.Equal((false, (bool?)null), _keys.OnKey(ApprovalKeys.Yes, true, false));
        Assert.Equal((false, (bool?)null), _keys.OnKey(ApprovalKeys.Yes, false, false));
        Assert.Equal((true, true), _keys.OnKey(ApprovalKeys.Yes, true, false));
    }

    [Fact]
    public void Other_keys_and_closed_questions_are_left_alone()
    {
        Ask();
        Assert.Equal((false, (bool?)null), _keys.OnKey(0x41, true, false));
        _keys.Close();
        Assert.Equal((false, (bool?)null), _keys.OnKey(ApprovalKeys.Yes, true, false));
    }
}

using System.Text.Json.Nodes;
using LiveAgent.Core.Live;

namespace LiveAgent.Tests;

public class ProbeTests
{
    private static List<(DateTime, Usage)> Turns(int secondsApart, params (int Prompt, int Image)[] turns) => turns.Select((t, i) =>
        (new DateTime(2026, 1, 1).AddSeconds(i * secondsApart), new Usage(t.Prompt, 0, t.Prompt,
            (JsonObject)JsonNode.Parse($$$"""{"promptTokensDetails":[{"modality":"IMAGE","tokenCount":{{{t.Image}}}}]}""")!))).ToList();

    [Fact]
    public void Frame_cost_ignores_the_drop_after_compression()
    {
        var r = TokenReport.Analyze(Turns(5, (1000, 280), (1300, 560), (1600, 840), (900, 280), (1200, 560)), TimeSpan.FromSeconds(25), false);
        Assert.Equal((280, 1600, 1), (r.PerFrame, r.MaxPrompt, r.Compressions));
        Assert.Equal(6000, r.BusiestRecounted);
        Assert.Equal(1000 + 300 + 300 + 300, r.BusiestAdded);
        Assert.Equal(QuotaCounting.Unknown, r.Counting);
    }

    [Fact]
    public void Being_stopped_early_means_the_context_is_recounted()
    {
        var r = TokenReport.Analyze(Turns(3, [.. Enumerable.Range(0, 10).Select(i => (6000 + i * 300, i * 280))]), TimeSpan.FromSeconds(30), true);
        Assert.Equal(QuotaCounting.WholeContext, r.Counting);
        Assert.Equal(65_000 / 7350.0, r.StepsPerMinute, 3);
    }

    [Fact]
    public void Going_past_the_limit_unhindered_means_only_new_tokens_count()
    {
        var r = TokenReport.Analyze(Turns(3, [.. Enumerable.Repeat((10_000, 280), 40)]), TimeSpan.FromMinutes(2), false);
        Assert.Equal(200_000, r.BusiestRecounted); // 20 turns fit in a minute
        Assert.Equal((QuotaCounting.OnlyNew, 20), (r.Counting, r.StepsPerMinute));
    }

    [Fact]
    public void Recording_hides_pictures_and_handles_and_passes_everything_on()
    {
        var server = new FakeServer((c, _) => c.Say("""{"sessionResumptionUpdate":{"newHandle":"secret","resumable":true}}"""));
        var log = new List<string>();
        var transport = new RecordingTransport(server.Create(), o => log.Add(System.Text.Json.JsonSerializer.Serialize(o)));
        var seen = new List<TransportEvent>();
        transport.Open("the-key", seen.Add);
        transport.Send(LiveProtocol.Turn("hello", [1, 2, 3, 4, 5, 6]));
        Assert.Equal(2, seen.Count);
        Assert.Contains("secret", ((TransportEvent.Message)seen[1]).Text);
        Assert.Contains(Convert.ToBase64String([1, 2, 3, 4, 5, 6]), server.Sent.Single().ToJsonString());
        var all = string.Join('\n', log);
        Assert.Contains("hello", all);
        Assert.DoesNotContain("secret", all);
        Assert.DoesNotContain("AQIDBAUG", all);
        Assert.DoesNotContain("the-key", all);
    }
}

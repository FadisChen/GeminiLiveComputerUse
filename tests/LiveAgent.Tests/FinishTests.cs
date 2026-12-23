using LiveAgent.Core.Agent;
using LiveAgent.Core.Live;

namespace LiveAgent.Tests;

public class FinishTests
{
    private static string Call(string id, string name, string args) =>
        $"{{\"toolCall\":{{\"functionCalls\":[{{\"id\":\"{id}\",\"name\":\"{name}\",\"args\":{args}}}]}}}}";

    [Fact]
    public async Task Success_is_checked_once_and_the_usage_after_it_is_counted()
    {
        var turns = 0;
        var server = new FakeServer((c, m) =>
        {
            if (m["realtimeInput"] is not null) return;
            switch (++turns)
            {
                case 1: c.Say(Call("a", "click", """{"x":500,"y":500,"target":"儲存"}""")); break;
                case 2 or 3: c.Say(Call("f" + turns, "finish", """{"success":true,"summary":"好了"}""")); break;
                default:
                    c.Say("""{"serverContent":{"generationComplete":true}}""");
                    c.Say("""{"serverContent":{"turnComplete":true},"usageMetadata":{"promptTokenCount":70,"totalTokenCount":80}}""");
                    break;
            }
        });
        var desktop = new FakeDesktop();
        var meter = new TokenMeter(60000);
        await using var client = new LiveClient(server.Create, "k", new LiveSetup("m", "目標", [], MediaResolution.High, 16000, 8000));
        var loop = new AgentLoop(client, desktop, desktop, desktop, meter,
            new AgentOptions { DryRun = false, SettleFirst = TimeSpan.Zero, SettlePoll = TimeSpan.FromMilliseconds(1), SettleMax = TimeSpan.FromMilliseconds(20) });
        var result = await loop.RunAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal((RunStatus.Done, 1), (result.Status, result.Steps));
        Assert.Equal("f3", Assert.Single(loop.FinishCalls).Id);
        Assert.Contains(server.Sent, m => m["toolResponse"]?["functionResponses"]?[0]?["id"]?.ToString() == "f2");

        await new SpokenReport(client, meter, null, FrameDelivery.FrameThenResponse) { Patience = TimeSpan.FromMilliseconds(200) }
            .RunAsync(result, loop.FinishCalls, default).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(80, meter.Total);
    }
}

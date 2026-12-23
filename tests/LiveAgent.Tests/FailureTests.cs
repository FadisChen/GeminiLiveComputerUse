using System.Text.Json.Nodes;
using LiveAgent.Core.Agent;
using LiveAgent.Core.Live;

namespace LiveAgent.Tests;

public class FailureTests
{
    private sealed class Speaker : ISpeaker
    {
        public List<byte> Played { get; } = [];
        public void Play(byte[] pcm) => Played.AddRange(pcm);
        public void Clear() { }
        public Task DrainAsync(CancellationToken ct) => Task.CompletedTask;
        public Task SayAsync(string text, CancellationToken ct) => Task.CompletedTask;
    }

    private static StepRecord Step(AgentAction action, string outcome) => new(1, action.Describe(), action.Log(), outcome, true, null, 0, 0);

    [Fact]
    public void The_journal_keeps_no_typed_text_listing_user_folder_or_words_of_the_model()
    {
        var journal = new RunJournal(@"C:\Users\somebody");
        var written = new[]
        {
            journal.Step(Step(new TypeTextAction(null, "秘密內容", false, true), "已輸入 4 字")),
            journal.Step(Step(new ListElementsAction(), "畫面清單內容")),
            journal.Event(@"操作失敗：找不到 C:\Users\somebody\檔案"),
            journal.End(new RunResult(RunStatus.Failed, "模型說的話", 2, 0), byModel: true, 0),
        };
        var all = System.Text.Json.JsonSerializer.Serialize(written, new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })
            + journal.Digest("目標");
        Assert.DoesNotContain("秘密內容", all);
        Assert.DoesNotContain("畫面清單內容", all);
        Assert.DoesNotContain("somebody", all);
        Assert.DoesNotContain("模型說的話", all);
        Assert.Contains("已輸入 4 字", all);
    }

    [Fact]
    public void The_digest_keeps_the_reason_and_stays_small()
    {
        var journal = new RunJournal("");
        for (var i = 0; i < 500; i++) journal.Event("重新連線：" + new string('x', 50));
        journal.End(new RunResult(RunStatus.Failed, "沒有進展", 1, 0), byModel: false, 0);
        var digest = journal.Digest("存檔");
        Assert.StartsWith("目標：存檔", digest);
        Assert.EndsWith("結束原因：沒有進展", digest);
        Assert.InRange(digest.Length, 1, 6100);
    }

    private static LiveClient Client(FakeServer server) =>
        new(server.Create, "k", new LiveSetup("m", FailureReport.Instruction, [], MediaResolution.High, 16000, 8000));

    [Fact]
    public async Task The_explanation_is_the_transcript_and_is_heard()
    {
        var server = new FakeServer((c, m) =>
        {
            if (m["clientContent"] is null) return;
            c.Say("""{"serverContent":{"outputTranscription":{"text":"找不到按鈕，"}}}""");
            c.Say("""{"serverContent":{"modelTurn":{"parts":[{"inlineData":{"mimeType":"audio/pcm;rate=24000","data":"AQI="}}]},"outputTranscription":{"text":"再試一次。"},"turnComplete":true}}""");
        });
        var speaker = new Speaker();
        await using var client = Client(server);
        var (text, heard) = await new FailureReport(client, new TokenMeter(60000)).AskAsync("紀錄", speaker, default);
        Assert.Equal(("找不到按鈕，再試一次。", true), (text, heard));
        Assert.Equal([1, 2], speaker.Played);
        Assert.Null(server.Sent.First()["setup"]!["tools"]);
    }

    [Fact]
    public async Task No_answer_in_time_gives_up()
    {
        await using var client = Client(new FakeServer((_, _) => { }));
        var report = new FailureReport(client, new TokenMeter(60000)) { Limit = TimeSpan.FromMilliseconds(200) };
        Assert.Equal((null, false), await report.AskAsync("紀錄", null, default).WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task A_refused_key_gives_up_at_once()
    {
        var server = new FakeServer((c, m) => { if (m["setup"] is not null) c.Drop(1008, "API key not valid"); }, autoSetup: false);
        await using var client = Client(server);
        Assert.Equal((null, false), await new FailureReport(client, new TokenMeter(60000)).AskAsync("紀錄", null, default).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Single(server.Connections);
    }
}

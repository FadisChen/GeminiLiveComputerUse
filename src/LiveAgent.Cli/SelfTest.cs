using System.Drawing;
using System.Text.Json.Nodes;
using LiveAgent.Core.Agent;
using LiveAgent.Core.Live;
using LiveAgent.Windows;

namespace LiveAgent.Cli;

/// <summary>Everything that touches the desktop, without the network: a scripted "server" stands in for Gemini.</summary>
internal static class SelfTest
{
    public static async Task<int> RunAsync()
    {
        var failed = 0;
        void Check(string what, bool ok, string detail = "")
        {
            if (!ok) failed++;
            Console.WriteLine($"{(ok ? "通過" : "失敗")}  {what}{(detail.Length > 0 ? "：" + detail : "")}");
        }

        using var stage = new TestStage();
        var form = stage.Show(() => new SceneForm());
        using var executor = new DesktopExecutor(allowOwnWindows: true);
        var screen = new DesktopScreen();
        var frame = screen.Capture();
        Check("擷取螢幕", frame.Jpeg is [0xFF, 0xD8, ..] && frame.GrayWidth <= 1440, $"{frame.Width}×{frame.Height} → {frame.GrayWidth}×{frame.GrayHeight}，{frame.Jpeg.Length / 1024} KB");

        (int X, int Y) Centre(System.Windows.Forms.Control c) { var b = form.Bounds_(c); return (b.X + b.Width / 2, b.Y + b.Height / 2); }
        var wrong = new List<string>();
        foreach (var (description, control) in form.Targets)
        {
            // Through the model's coordinates and back, as in a real step.
            var (cx, cy) = Centre(control);
            var n = frame.ToNormalized(cx, cy);
            var (x, y) = frame.ToScreen(n.X, n.Y);
            var target = executor.Resolve(x, y);
            if (target.Element is not { Interactive: true } || !form.Bounds_(control).Contains(target.X, target.Y)) wrong.Add($"{description}→{target.Element?.Role}「{target.Element?.Name}」");
        }
        Check("20 個控制項的座標與元素查詢", wrong.Count == 0, string.Join("；", wrong));

        var lone = form.Bounds_(form.LoneButton);
        var snapped = executor.Resolve(lone.Right + 7, lone.Y + lone.Height / 2);
        Check("差一點點時吸附到唯一的元素", snapped is { Snapped: true, Element.Name: "計算" } && lone.Contains(snapped.X, snapped.Y));
        Check("離太遠時不吸附", executor.Resolve(lone.Right + 40, lone.Y + lone.Height / 2) is { Snapped: false, Element.Interactive: false } or { Element: null });

        var password = Centre(form.PasswordBox);
        var into = executor.Resolve(password.X, password.Y);
        Check("辨識密碼欄位並拒絕", SafetyPolicy.Evaluate(new TypeTextAction(new Core.Agent.Point(0, 0, "密碼"), "x", false, false), into, null).Verdict == Verdict.Refuse);
        await executor.ExecuteAsync(new TypeTextAction(new Core.Agent.Point(0, 0, "密碼"), "x", false, false), into, default);
        Check("執行器也不在密碼欄位輸入", form.Invoke(() => form.PasswordBox.Text).Length == 0);
        Check("元素清單", executor.ListElements(frame, 1500) is { Length: <= 1500 } list && list.Contains("儲存"));

        // A whole task: save, fill in the name, replace it, finish. The connection drops in the middle.
        var save = Point(form.Targets.First(t => t.Description.Contains("儲存")).Control);
        var name = Point(form.NameBox);
        string Call(string tool, (int X, int Y) p, string rest) => $"{{\"name\":\"{tool}\",\"args\":{{\"x\":{p.X},\"y\":{p.Y},{rest}}}}}";
        (int, int) Point(System.Windows.Forms.Control c) { var (x, y) = Centre(c); return frame.ToNormalized(x, y); }
        var script = new Queue<string>(
        [
            Call("click", save, """"target":"儲存""""),
            Call("type_text", name, """"target":"姓名","text":"王小明 abc""""),
            "DROP",
            Call("type_text", name, """"target":"姓名","text":"王小明 abc""""), // repeated after the reconnect: must be refused
            Call("type_text", name, """"target":"姓名","text":"李小華""""),
            """{"name":"finish","args":{"success":true,"summary":"已儲存"}}""",
        ]);
        var steps = new List<StepRecord>();
        await using (var client = new LiveClient(() => new ScriptedTransport(script), "none",
            new Settings().Setup("test", AgentPrompt.Tools())))
        {
            var loop = new AgentLoop(client, screen, executor, new DialogApproval(), new TokenMeter(60_000), new AgentOptions { DryRun = false }, onStep: steps.Add);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var result = await loop.RunAsync(limit.Token);
            Check("完整任務（腳本代替模型）", result.Status == RunStatus.Done && result.Resyncs == 1, $"{result.Status}，{result.Steps} 步，重新連線 {result.Resyncs} 次");
        }
        Check("真的點到按鈕一次", form.Invoke(() => form.SaveClicks) == 1);
        Check("斷線後不重複輸入", steps.Count(s => s.Performed && s.Log.Contains("7 字")) == 1, string.Join("；", steps.Select(s => $"{s.Log}={s.Performed}")));
        Check("輸入文字並取代原內容", form.Invoke(() => form.NameBox.Text) == "李小華", form.Invoke(() => form.NameBox.Text));

        // The question must go away when the task is stopped.
        using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(1.5)))
        {
            var closed = false;
            try { await new DialogApproval().ApproveAsync("自我檢查（會自動關閉）", "測試停止時是否關閉對話框", stop.Token).WaitAsync(TimeSpan.FromSeconds(8)); }
            catch (OperationCanceledException) { closed = true; }
            catch (TimeoutException) { }
            Check("停止時關閉確認對話框", closed);
        }
        using (var watch = new EscapeWatch(() => { })) Check("Esc 監看", watch.Active);

        Console.WriteLine(failed == 0 ? "\n全部通過（未連線 Gemini）。" : $"\n{failed} 項失敗。");
        return failed == 0 ? 0 : 1;
    }

    /// <summary>Answers every input with the next scripted tool call.</summary>
    private sealed class ScriptedTransport(Queue<string> script) : ILiveTransport
    {
        private Action<TransportEvent> _receive = _ => { };
        private int _calls;

        public void Open(string key, Action<TransportEvent> receive)
        {
            _receive = receive;
            Task.Run(() => receive(new TransportEvent.Open()));
        }

        public bool Send(string text)
        {
            var message = JsonNode.Parse(text)!;
            Task.Run(() =>
            {
                if (message["setup"] is not null)
                {
                    Message("""{"setupComplete":{}}""");
                    Message("""{"sessionResumptionUpdate":{"newHandle":"h","resumable":true}}""");
                }
                else if (message["realtimeInput"] is null)
                {
                    var next = script.Dequeue();
                    if (next == "DROP") _receive(new TransportEvent.Closed(1006));
                    else Message($$$"""{"toolCall":{"functionCalls":[{{{next.Insert(1, $"\"id\":\"c{++_calls}\",")}}}]}}""");
                }
            });
            return true;
        }

        private void Message(string text) => _receive(new TransportEvent.Message(text));
        public void Close() => _receive = _ => { };
    }
}

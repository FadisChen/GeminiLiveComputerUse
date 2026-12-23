using System.Drawing;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using LiveAgent.App;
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
        var listing = executor.ListElements(frame, 1500);
        var match = System.Text.RegularExpressions.Regex.Match(listing, @"#(\d+) target=「儲存」");
        Check("清單提供儲存按鈕 ID", match.Success);
        if (match.Success)
        {
            var click = new ClickElementAction(int.Parse(match.Groups[1].Value), "儲存");
            Check("ID 命中指定按鈕", executor.ResolveElement(click, frame).Element?.Name == "儲存");
            Check("拒絕 ID 與名稱不符", executor.ResolveElement(click with { Label = "列印" }, frame).Refusal is not null);
            Check("新影格不接受舊 ID", executor.ResolveElement(click, screen.Capture()).Refusal is not null);
            executor.ListElements(frame, 1500);
            Check("重新列舉後舊 ID 失效", executor.ResolveElement(click, frame).Refusal is not null);
        }

        // A whole task: save, fill in the name, replace it, finish. The connection drops in the middle.
        var save = Point(form.Targets.First(t => t.Description.Contains("儲存")).Control);
        var name = Point(form.NameBox);
        string Call(string tool, (int X, int Y) p, string rest) => $"{{\"name\":\"{tool}\",\"args\":{{\"x\":{p.X},\"y\":{p.Y},{rest}}}}}";
        (int, int) Point(System.Windows.Forms.Control c) { var (x, y) = Centre(c); return frame.ToNormalized(x, y); }
        var script = new Queue<string>(
        [
            Call("click", save, "\"target\":\"儲存\""),
            Call("type_text", name, "\"target\":\"姓名\",\"text\":\"王小明 abc\""),
            "DROP",
            Call("type_text", name, "\"target\":\"姓名\",\"text\":\"王小明 abc\""), // repeated after the reconnect: must be refused
            Call("type_text", name, "\"target\":\"姓名\",\"text\":\"李小華\""),
            """{"name":"finish","args":{"success":true,"summary":"已儲存"}}""",
            """{"name":"finish","args":{"success":true,"summary":"已儲存"}}""", // once more, after being asked to check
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

        var heard = new List<TalkEvent>();
        using (var talk = new TalkKeyWatch(new TalkKey(new Settings().TalkKeyCode()), e => { lock (heard) heard.Add(e); }))
        {
            await executor.ExecuteAsync(new PressKeysAction("f7"), null, default);
            await Task.Delay(300);
            Check("模擬的 F7 不能讓它收音", talk.Active && heard.Count == 0);
        }

        await OverlayAsync(form, executor, screen, Check);

        Console.WriteLine(failed == 0 ? "\n全部通過（未連線 Gemini）。" : $"\n{failed} 項失敗。");
        return failed == 0 ? 0 : 1;
    }

    /// <summary>The bar and the frame must not get in the way of the model, and only the user can answer the bar's question.</summary>
    private static async Task OverlayAsync(SceneForm form, DesktopExecutor executor, DesktopScreen screen, Action<string, bool, string> check)
    {
        TestStage.Front(form);
        await Task.Delay(500);
        var before = screen.Capture();
        TaskOverlay overlay = null!;
        HudWindow hud = null!;
        using var ready = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            hud = new HudWindow();
            hud.Show(); // takes the focus, as when the user has just typed a goal
            hud.WindowState = System.Windows.WindowState.Minimized;
            overlay = new TaskOverlay(hud);
            overlay.Show();
            ready.Set();
            Dispatcher.Run();
        }) { IsBackground = true, Name = "Overlay" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
        await Task.Delay(500);
        check("開始後原本的前景視窗取回焦點", screen.Capture().Foreground == before.Foreground, "");
        var ui = Dispatcher.FromThread(thread)!;
        try
        {
            check("HUD 與光框可從影像排除", overlay.Visible, "");
            if (!overlay.Visible) return;
            await Task.Delay(500);
            (int X, int Y) CentreOf(System.Windows.FrameworkElement e) => ui.Invoke(() =>
            {
                var p = e.PointToScreen(new System.Windows.Point(e.ActualWidth / 2, e.ActualHeight / 2));
                return ((int)p.X, (int)p.Y);
            });
            var bar = CentreOf(hud.StatusRow);
            var after = screen.Capture();
            check("HUD 與光框不在影像中", FrameDiff.Whole(before, after) < 0.002 && FrameDiff.Around(before, after, bar.X, bar.Y) < 0.02, "");
            check("HUD 與光框不搶焦點", before.Foreground == after.Foreground, "");
            check("HUD 底下的位置可操作", executor.Resolve(bar.X, bar.Y).Element?.Name != "LiveAgent" && WindowsSetup.WindowAt(bar.X, bar.Y) != ui.Invoke(() => hud.Handle), "");
            var wrong = form.Targets.Where(t =>
            {
                var b = form.Bounds_(t.Control);
                return executor.Resolve(b.X + b.Width / 2, b.Y + b.Height / 2).Element is not { Interactive: true };
            }).Select(t => t.Description).ToList();
            check("顯示光框時仍查得到 20 個控制項", wrong.Count == 0, string.Join("；", wrong));

            var question = overlay.ApproveAsync("自我檢查（會自動回答）", "測試模擬按鍵與滑鼠按鈕", default);
            await Task.Delay(1000);
            await executor.ExecuteAsync(new PressKeysAction("f8"), null, default);
            await Task.Delay(300);
            check("模擬的 F8 不能同意", !question.IsCompleted, "");
            var asking = screen.Capture();
            check("確認問題不在影像中", FrameDiff.Whole(before, asking) < 0.002, "");
            var no = CentreOf(hud.NoButton);
            check("確認按鈕在畫面內", System.Windows.Forms.Screen.PrimaryScreen!.WorkingArea.Contains(no.X, no.Y), "");
            await executor.ExecuteAsync(new ClickAction(new Core.Agent.Point(0, 0, "拒絕"), false, false), new Target(no.X, no.Y, null), default);
            var answered = await Task.WhenAny(question, Task.Delay(3000)) == question;
            check("用滑鼠按「拒絕」", answered && !await question, "");
            bar = CentreOf(hud.StatusRow);
            check("回答後HUD 底下的位置恢復可操作", WindowsSetup.WindowAt(bar.X, bar.Y) != ui.Invoke(() => hud.Handle), "");
            check("回答後焦點不變", screen.Capture().Foreground == before.Foreground, "");
            ui.Invoke(hud.OpenTyping);
            await Task.Delay(500);
            check("任務中可打字補充指示", ui.Invoke(() => hud.SteerBox.IsKeyboardFocused) && screen.Capture().Foreground == ui.Invoke(() => hud.Handle), "");
            ui.Invoke(() => hud.CloseTyping(cancel: true));
            await Task.Delay(500);
            check("打字結束後焦點還給原本的視窗", screen.Capture().Foreground == before.Foreground, "");
            ui.Invoke(overlay.Dispose);
            ui.Invoke(() => { hud.Activate(); hud.Goal.Focus(); });
            await Task.Delay(500);
            check("結束後 HUD 可取得焦點", ui.Invoke(() => hud.IsActive && hud.Goal.IsKeyboardFocused), "");
        }
        finally
        {
            ui.Invoke(overlay.Dispose);
            ui.Invoke(hud.Close);
            ui.InvokeShutdown();
            thread.Join(2000);
        }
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

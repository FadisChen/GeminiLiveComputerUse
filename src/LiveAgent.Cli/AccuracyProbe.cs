using System.Diagnostics;
using System.Drawing;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using LiveAgent.Core.Agent;
using LiveAgent.Windows;

namespace LiveAgent.Cli;

internal sealed partial class Probes
{
    private async Task<bool> AccuracyAsync(CancellationToken ct)
    {
        using var stage = new TestStage();
        var form = stage.Show(() => new Form { Text = "按鈕定位測試", ClientSize = new Size(1040, 540),
            StartPosition = FormStartPosition.CenterScreen });
        var hits = new List<int>();
        string[] names = ["複製", "退格", "上一頁", "下一頁", "選取", "選取"];
        string[] groups = ["編輯", "分頁", "來源", "目的地"];
        var buttons = form.Invoke(() =>
        {
            var panels = groups.Select((name, i) => new GroupBox { Text = name, AccessibleName = name,
                Bounds = new Rectangle(180 + i * 150, 160, 138, 80) }).ToArray();
            form.Controls.AddRange(panels);
            return names.Select((name, i) =>
            {
                var b = new Button { Text = name, Bounds = new Rectangle(4 + (i < 4 ? i % 2 : 0) * 58, 28, 57, 32) };
                panels[i < 4 ? i / 2 : i - 2].Controls.Add(b);
                b.Click += (_, _) => hits.Add(i);
                return b;
            }).ToArray();
        });
        var observations = new List<(bool Hybrid, bool First, int Wrong, int Blocked, long Ms, int Steps, bool Correct)>();
        for (int i = 0; i < buttons.Length; i++)
        foreach (var hybrid in i % 2 == 0 ? new[] { false, true } : new[] { true, false })
        {
            ct.ThrowIfCancellationRequested();
            TestStage.Front(form);
            form.Invoke(() => { form.ActiveControl = null; hits.Clear(); });
            var bounds = form.Invoke(() => buttons.Select(b => b.RectangleToScreen(b.ClientRectangle)).ToArray());
            using var desktop = new DesktopExecutor(allowOwnWindows: true);
            var fixture = new AccuracyDesktop(desktop, form.Invoke(() => form.Handle), bounds, hybrid);
            var goal = $"按一次「{groups[i < 4 ? i / 2 : i - 2]}」區域的「{names[i]}」。";
            var instruction = hybrid ? AgentPrompt.Instruction(goal, false) :
                string.Join('\n', AgentPrompt.Instruction(goal, false).Split('\n').Select(line =>
                    line.Contains("click_element") ? "一般左鍵使用 click；密集按鈕先 list_elements，選用清單的座標。" : line));
            var tools = hybrid ? AgentPrompt.Tools("list_elements", "click", "click_element") : AgentPrompt.Tools("list_elements", "click");
            await using var client = Client(settings, instruction, tools);
            using var trial = CancellationTokenSource.CreateLinkedTokenSource(ct);
            trial.CancelAfter(TimeSpan.FromSeconds(90));
            int steps = 0, blocked = 0;
            string path = "未執行";
            var watch = Stopwatch.StartNew();
            var loop = new AgentLoop(client, fixture, fixture, new NoApproval(), _meter,
                new AgentOptions { DryRun = false, Confirm = ConfirmMode.Important, Delivery = settings.Delivery },
                onStep: step =>
                {
                    steps++;
                    if (step.Performed) path = step.Log;
                    if (step.Performed || steps >= 6) trial.Cancel();
                    if (!step.Performed && step.Log != "讀取元素清單") blocked++;
                });
            var run = await loop.RunAsync(trial.Token);
            ct.ThrowIfCancellationRequested();
            var events = form.Invoke(() => hits.ToArray());
            var wrong = events.Count(n => n != i);
            bool correct = events.SequenceEqual(new[] { i });
            observations.Add((hybrid, correct && blocked == 0, wrong, blocked, watch.ElapsedMilliseconds, steps, correct));
            Result($"{(hybrid ? "混合" : "座標")} {goal} {path}，實際事件 [{string.Join(",", events.Select(n => groups[n < 4 ? n / 2 : n - 2] + "/" + names[n]))}]，攔下 {blocked}，{steps} 步，{watch.ElapsedMilliseconds} ms");
            if (steps == 0 && run.Status == RunStatus.Failed) { Result(run.Summary); return false; }
        }
        foreach (var arm in observations.GroupBy(o => o.Hybrid))
            Result($"{(arm.Key ? "混合" : "座標")} 首次正確 {arm.Count(o => o.First)}/{arm.Count()}，最終正確 {arm.Count(o => o.Correct)}，誤點 {arm.Sum(o => o.Wrong)}，攔下 {arm.Sum(o => o.Blocked)}，含連線平均每步 {arm.Sum(o => o.Ms) / Math.Max(1,arm.Sum(o => o.Steps))} ms");
        return observations.Where(o => o.Hybrid).All(o => o.Correct);
    }

    private sealed class AccuracyDesktop(DesktopExecutor inner, nint handle, Rectangle[] buttons, bool hybrid) : IExecutor, IScreen
    {
        public Frame Capture()
        {
            var frame = new DesktopScreen(CaptureArea.Window).Capture();
            if (frame.Foreground != handle) throw new ScreenUnavailableException("測試視窗失去焦點");
            return frame;
        }
        public Target Resolve(int x, int y) => inner.Resolve(x, y);
        public Target ResolveElement(ClickElementAction click, Frame frame) => inner.ResolveElement(click, frame);
        public ElementInfo? Focused() => null;
        public string ListElements(Frame frame, int maxChars, string? query = null)
        {
            var list = inner.ListElements(frame, maxChars, query);
            return hybrid ? list : Regex.Replace(list, @"(?m)^(?:#\d+ )?target=「(.*?)」 (\S+) (\(\d+,\d+\)).*$", "$2「$1」$3");
        }
        public Task<ActionResult> ExecuteAsync(AgentAction action, Target? target, CancellationToken ct)
        {
            if (action is not (ClickElementAction or ClickAction { Right: false, Double: false }) ||
                target is null || !buttons.Any(b => b.Contains(target.X, target.Y)) ||
                WindowsSetup.WindowAt(target.X, target.Y) != handle)
                return Task.FromResult(ActionResult.Failed("只允許點擊測試按鈕"));
            return inner.ExecuteAsync(action, target, ct);
        }
    }
}

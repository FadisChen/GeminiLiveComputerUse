using System.Diagnostics;
using System.Drawing;
using System.Text.Json.Nodes;
using FlaUI.UIA3;
using LiveAgent.Core.Agent;
using LiveAgent.Core.Live;
using LiveAgent.Windows;

namespace LiveAgent.Cli;

/// <summary>The go/no-go measurements of docs/features.md. Only windows made for the test (and Calculator) are on the screen.</summary>
internal sealed partial class Probes(string key, Settings settings)
{
    public static readonly string[] Names = ["connect", "grounding", "freshness", "tokens", "endurance", "voice", "accuracy"];
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(45);
    private readonly TokenMeter _meter = new(settings.TokensPerMinute);
    private readonly List<string> _results = [];
    private JsonLog _log = null!;

    /// <summary>The lines worth keeping, without the progress messages in between.</summary>
    public IReadOnlyList<string> Results => _results;

    public async Task<bool> RunAsync(string name, CancellationToken ct)
    {
        Console.WriteLine($"開始 {name}。期間請不要操作電腦，按 Esc 停止。");
        using var log = _log = new JsonLog("probes", name);
        Console.WriteLine($"明細：{log.FilePath}");
        var passed = name switch
        {
            "connect" => await ConnectAsync(ct),
            "grounding" => await GroundingAsync(log, ct),
            "freshness" => await FreshnessAsync(log, ct),
            "tokens" => await TokensAsync(log, ct),
            "voice" => await VoiceAsync(ct),
            "accuracy" => await AccuracyAsync(ct),
            _ => await EnduranceAsync(log, ct),
        };
        Result($"{name}：{(passed ? "通過" : "未通過")}");
        return passed;
    }

    private LiveClient Client(Settings s, string instruction, JsonArray tools) =>
        new(() => new RecordingTransport(new WebSocketLiveTransport(), _log.Write), key, s.Setup(instruction, tools), log: Say);

    private static void Say(string text) => Console.WriteLine($"{DateTime.Now:HH:mm:ss} {text}");

    private void Result(string text)
    {
        _results.Add(text);
        Say(text);
    }

    /// <summary>The next tool call, or null when none came.</summary>
    private async Task<ToolCall?> CallAsync(LiveClient client, Action<Usage>? usage, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < CallTimeout)
        {
            if (await client.ReceiveAsync(CallTimeout - watch.Elapsed, ct) is not { } inbound) return null;
            if (inbound.Message.Usage is { } u) { _meter.Record(inbound.Epoch, u); usage?.Invoke(u); }
            if (inbound.Message.ToolCalls is [var call, ..]) return call;
        }
        return null;
    }

    private async Task PaceAsync(CancellationToken ct)
    {
        while (_meter.Delay() is var wait && wait > TimeSpan.Zero) await Task.Delay(wait, ct);
    }

    // ---- connect -------------------------------------------------------------------------------

    /// <summary>One turn with a picture and one tool response: the smallest exchange that uses every message a task needs.</summary>
    private async Task<bool> ConnectAsync(CancellationToken ct)
    {
        using var stage = new TestStage();
        var form = stage.Show(() => new NumberForm());
        var screen = new DesktopScreen(settings.Area, settings.MaxWidth);
        await using var client = Client(settings, NumberInstruction, ReportTool());
        var watch = Stopwatch.StartNew();
        await client.ConnectAsync(ct);
        Result($"連線與設定完成，{watch.ElapsedMilliseconds} ms");

        ToolCall? call = null;
        for (var i = 0; i < 2; i++)
        {
            form.Next();
            Thread.Sleep(200);
            var jpeg = screen.Capture().Jpeg;
            watch.Restart();
            if (call is null) client.SendTurn("開始。", jpeg);
            else client.SendToolResponse([(call, new JsonObject { ["result"] = "數字已改變，請回報新的數字。" })], jpeg, settings.Delivery);
            call = await CallAsync(client, null, ct);
            if (call is null) { Result($"第 {i + 1} 次沒有收到工具呼叫"); return false; }
            Result($"第 {i + 1} 次呼叫 {call.Name}，{watch.ElapsedMilliseconds} ms，數字{(Number(call) == form.Value ? "正確" : "不正確")}");
        }
        return true;
    }

    private static int? Number(ToolCall? call) =>
        double.TryParse(call?.Args["number"]?.ToString(), System.Globalization.CultureInfo.InvariantCulture, out var d) ? (int)d : null;

    // ---- voice ---------------------------------------------------------------------------------

    /// <summary>
    /// What a spoken task relies on and the documentation does not promise: recorded speech leads to set_goal with what was
    /// said. The voice of Windows speaks the sentence.
    /// </summary>
    private async Task<bool> VoiceAsync(CancellationToken ct)
    {
        var speech = await SynthesizedSpeech.RecordAsync("請在小算盤計算一百二十三乘以四百五十六。", ct);
        var setup = settings.Setup(AgentPrompt.Instruction(null, false), AgentPrompt.VoiceTools()) with { Voice = true };
        await using var client = new LiveClient(() => new RecordingTransport(new WebSocketLiveTransport(), _log.Write), key, setup, log: Say);
        await client.ConnectAsync(ct);
        client.SendSpeech(speech);
        var call = await CallAsync(client, null, ct);
        var goal = call?.Name == AgentPrompt.SetGoalName ? call.Args["goal"]?.ToString() ?? "" : "";
        Result($"錄音 {speech.Length / 32000.0:0.0} 秒 → {call?.Name ?? "沒有呼叫工具"}「{goal}」");
        return goal.Contains("小算盤") && (goal.Contains("123") || goal.Contains("一百二十三")) && (goal.Contains("456") || goal.Contains("四百五十六"));
    }

    // ---- grounding -----------------------------------------------------------------------------

    private sealed record Spot(string Description, Rectangle Bounds);

    private static readonly (string Id, string Label)[] CalculatorKeys =
    [
        .. Enumerable.Range(0, 10).Select(i => ($"num{i}Button", i.ToString())),
        ("plusButton", "+"), ("minusButton", "−"), ("multiplyButton", "×"), ("divideButton", "÷"), ("equalButton", "="),
        ("decimalSeparatorButton", ". 小數點"), ("clearButton", "C"), ("backSpaceButton", "⌫ 倒退"), ("squareRootButton", "√ 根號"), ("xpower2Button", "x² 平方"),
    ];

    private async Task<bool> GroundingAsync(JsonLog log, CancellationToken ct)
    {
        using var stage = new TestStage();
        using var executor = new DesktopExecutor(allowOwnWindows: true);
        var scene = stage.Show(() => new SceneForm());
        var scenes = new List<(string Name, Action Front, List<Spot> Spots)>
        {
            ("表單", () => TestStage.Reveal(scene), scene.Targets.Select(t => new Spot(t.Description, scene.Bounds_(t.Control))).ToList()),
        };
        using var calculator = Calculator.Open();
        // The form has number buttons too, and would show behind the calculator.
        scenes.Add(("小算盤", () => { scene.Invoke(scene.Hide); calculator.Front(); }, calculator.Find(CalculatorKeys).Select(f => new Spot($"小算盤的「{f.Label}」按鍵", f.Bounds)).ToList()));
        if (scenes[1].Spots.Count != 20) throw new CommandException($"小算盤只找到 {scenes[1].Spots.Count}/20 個按鍵，請切換到「標準」模式後重試。");

        var tools = new JsonArray(AgentPrompt.Tool("point", "指出位置。", new JsonObject
        {
            ["x"] = new JsonObject { ["type"] = "INTEGER", ["description"] = "0～999，由左到右" },
            ["y"] = new JsonObject { ["type"] = "INTEGER", ["description"] = "0～999，由上到下" },
        }, "x", "y"));
        const string instruction = "你會看到一張螢幕影像。每次收到一個目標，就呼叫 point 指出它的正中央。x、y 是 0～999 的整數，左上角 (0,0)，右下角 (999,999)。不要說話。";

        (Settings Settings, double Raw, double Snapped)? best = null;
        foreach (var area in new[] { CaptureArea.Screen, CaptureArea.Window })
            foreach (var resolution in new[] { MediaResolution.Medium, MediaResolution.High })
            {
                var s = settings with { Area = area, Resolution = resolution };
                int raw = 0, snapped = 0, total = 0;
                foreach (var (name, front, spots) in scenes)
                    foreach (var group in spots.Chunk(10))
                    {
                        front();
                        var frame = new DesktopScreen(s.Area, s.MaxWidth).Capture();
                        var answers = await PointAsync(s, instruction, tools, frame, group, ct);
                        for (var i = 0; i < group.Length; i++)
                        {
                            total++;
                            var hit = false;
                            var fixedHit = false;
                            if (answers[i] is { } p)
                            {
                                var (x, y) = frame.ToScreen(p.X, p.Y);
                                hit = group[i].Bounds.Contains(x, y);
                                var target = executor.Resolve(x, y);
                                fixedHit = group[i].Bounds.Contains(target.X, target.Y);
                            }
                            if (hit) raw++;
                            if (fixedHit) snapped++;
                            log.Write(new { area = area.ToString(), resolution = resolution.ToString(), scene = name, group[i].Description, answer = answers[i]?.ToString(), hit, fixedHit });
                        }
                    }
                Result($"{(area == CaptureArea.Screen ? "全螢幕" : "視窗裁切")}／{resolution}：原始 {raw}/{total}，吸附後 {snapped}/{total}");
                var result = (s, (double)raw / total, (double)snapped / total);
                // The whole screen comes first and is kept once it is good enough: a cropped picture hides the taskbar.
                if (best is { } b && (Passes(b) && b.Settings.Area != area || (result.Item3, result.Item2).CompareTo((b.Snapped, b.Raw)) <= 0)) continue;
                best = result;
            }
        static bool Passes((Settings, double Raw, double Snapped) r) => r is { Raw: >= 0.8, Snapped: >= 0.95 };
        var passed = Passes(best!.Value);
        if (passed) Say("設定已更新：" + best.Value.Settings.Save());
        return passed;
    }

    /// <summary>One picture, several questions: the context stays small. A lost connection repeats the group.</summary>
    private async Task<(int X, int Y)?[]> PointAsync(Settings s, string instruction, JsonArray tools, Frame frame, Spot[] spots, CancellationToken ct)
    {
        await using var client = Client(s, instruction, tools);
        for (var attempt = 0; ; attempt++)
        {
            var answers = new (int, int)?[spots.Length];
            try
            {
                // Always a new session: resuming would leave the earlier questions in it.
                await client.ConnectAsync(ct);
                await PaceAsync(ct);
                client.SendTurn($"目標：{spots[0].Description}", frame.Jpeg);
                for (var i = 0; i < spots.Length; i++)
                {
                    if (await CallAsync(client, null, ct) is not { } call) break; // unanswered ones count as misses
                    if (ActionParser.Parse("click", new JsonObject { ["x"] = call.Args["x"]?.DeepClone(), ["y"] = call.Args["y"]?.DeepClone(), ["target"] = "?" }).Action?.At is { } at)
                        answers[i] = (at.X, at.Y);
                    await PaceAsync(ct);
                    if (i + 1 < spots.Length)
                        client.SendToolResponse([(call, new JsonObject { ["result"] = $"收到。下一個目標：{spots[i + 1].Description}" })], null, s.Delivery);
                }
                return answers;
            }
            catch (LiveClosedException e) when (e.Kind != CloseKind.Fatal && attempt < 3) { Say("重做這一組：" + e.Message); }
        }
    }

    // ---- freshness -----------------------------------------------------------------------------

    private const string NumberInstruction = "螢幕上有一個四位數字。看到後呼叫 report 回報目前影像中的數字。每次回報後數字會改變，收到結果時請依最新影像再次回報。不要說話。";

    private static JsonArray ReportTool() => new(AgentPrompt.Tool("report", "回報目前影像中的四位數字。",
        new JsonObject { ["number"] = new JsonObject { ["type"] = "INTEGER", ["description"] = "四位數字" } }, "number"));

    private async Task<bool> FreshnessAsync(JsonLog log, CancellationToken ct)
    {
        using var stage = new TestStage();
        var form = stage.Show(() => new NumberForm());
        var screen = new DesktopScreen(settings.Area, settings.MaxWidth);
        const int rounds = 20;
        FrameDelivery? winner = null;
        foreach (var delivery in Enum.GetValues<FrameDelivery>())
        {
            int right = 0, stale = 0;
            string? problem = null;
            await using var client = Client(settings, NumberInstruction, ReportTool());
            try
            {
                await client.ConnectAsync(ct);
                form.Next();
                Thread.Sleep(200);
                client.SendTurn("開始。", screen.Capture().Jpeg);
                // The first answer rides with a user turn, so it says nothing about tool responses.
                var call = await CallAsync(client, null, ct);
                for (var i = 0; i < rounds && call is not null; i++)
                {
                    var old = form.Value;
                    form.Next();
                    Thread.Sleep(200);
                    var jpeg = screen.Capture().Jpeg;
                    await PaceAsync(ct);
                    client.SendToolResponse([(call, new JsonObject { ["result"] = "數字已改變，請回報新的數字。" })], jpeg, delivery);
                    call = await CallAsync(client, null, ct);
                    var said = Number(call);
                    if (said == form.Value) right++;
                    else if (said == old) stale++;
                    log.Write(new { delivery = delivery.ToString(), round = i + 1, expected = form.Value, old, said });
                }
                if (call is null) problem = "模型停止呼叫工具";
            }
            catch (LiveClosedException e) when (e.Kind != CloseKind.Fatal || client.Connections > 0) { problem = e.Message; }
            Result($"{delivery}：正確 {right}/{rounds}，讀到舊數字 {stale}{(problem is null ? "" : "，中斷：" + problem)}");
            if (right == rounds) winner ??= delivery;
        }
        if (winner is { } w) Say("設定已更新：" + (settings with { Delivery = w }).Save());
        return winner is not null;
    }

    // ---- tokens --------------------------------------------------------------------------------

    private async Task<bool> TokensAsync(JsonLog log, CancellationToken ct)
    {
        using var stage = new TestStage();
        var form = stage.Show(() => new NumberForm());
        var screen = new DesktopScreen(settings.Area, settings.MaxWidth);
        await using var client = Client(settings, NumberInstruction, ReportTool());
        var turns = new List<(DateTime At, Usage Usage)>();
        string? ended = null;
        var quota = false;
        Usage? last = null;
        void Note(Usage u) { last = u; log.Write(u.Raw); }

        var watch = Stopwatch.StartNew();
        try
        {
            await client.ConnectAsync(ct);
            form.Next();
            Thread.Sleep(200);
            client.SendTurn("開始。", screen.Capture().Jpeg);
            while (watch.Elapsed < TimeSpan.FromMinutes(4))
            {
                var call = await CallAsync(client, Note, ct);
                if (last is not null) { turns.Add((DateTime.Now, last)); last = null; }
                if (call is null) { ended = "模型停止呼叫工具"; break; }
                form.Next();
                Thread.Sleep(200);
                // No pacing: running into the limit is the point.
                client.SendToolResponse([(call, new JsonObject { ["result"] = "數字已改變，請回報新的數字。" })], screen.Capture().Jpeg, settings.Delivery);
            }
        }
        catch (LiveClosedException e) when (client.Connections > 0) { ended = e.Message; quota = e.Kind == CloseKind.Quota; }

        if (turns.Count < 2) { Result("沒有收到足夠的用量資料。" + ended); return false; }
        var r = TokenReport.Analyze(turns, watch.Elapsed, quota);
        Result($"{turns.Count} 回合，{watch.Elapsed.TotalSeconds:0} 秒；結束原因：{ended ?? "時間到"}");
        Result($"每張影格約 {r.PerFrame} tokens；最大 context {r.MaxPrompt:N0}；觀察到壓縮 {r.Compressions} 次");
        Result($"最忙的一分鐘：重算歷史 {r.BusiestRecounted:N0}，只算新增 {r.BusiestAdded:N0}");
        Result(r.Counting switch
        {
            QuotaCounting.WholeContext => "推論：額度會重算歷史。",
            QuotaCounting.OnlyNew => "推論：額度不重算歷史（已超過 65,000 仍未受限），可提高 settings.json 的 TokensPerMinute。",
            _ => quota ? "推論：兩種算法都可能，需再測。" : "未明顯超過上限，無法判斷算法。",
        });
        Result($"估計可持續約 {r.StepsPerMinute:0.0} 步／分鐘（平均每回合 {r.AverageTurn:N0} tokens）");
        return r.StepsPerMinute >= 4;
    }

    // ---- endurance -----------------------------------------------------------------------------

    private async Task<bool> EnduranceAsync(JsonLog log, CancellationToken ct)
    {
        var duration = TimeSpan.FromMinutes(15);
        using var stage = new TestStage();
        var form = stage.Show(() => new ChaseForm(duration));
        using var real = new DesktopExecutor(allowOwnWindows: true);
        const string goal = "一直點擊畫面上標示為「目標」加數字的按鈕；它每次被點後會換位置。不要點「略過」按鈕。畫面顯示「全部完成」時結束，並在 summary 寫出代號 K7391。";
        var contexts = new List<int>();
        await using var client = Client(settings, AgentPrompt.Instruction(goal, false), AgentPrompt.Tools("click", "wait", "finish"));
        var bounds = form.Invoke(() => form.Bounds);
        var loop = new AgentLoop(client, new DesktopScreen(settings.Area, settings.MaxWidth), new FencedExecutor(real, bounds), new NoApproval(), _meter,
            new AgentOptions { DryRun = false, MaxSteps = 2000, Delivery = settings.Delivery }, status: Say,
            onStep: s => { contexts.Add(s.ContextTokens); log.Write(s); });
        using var drop = new System.Threading.Timer(_ => client.SimulateDrop(), null, duration / 2, Timeout.InfiniteTimeSpan);
        var watch = Stopwatch.StartNew();
        var result = await loop.RunAsync(ct);
        ct.ThrowIfCancellationRequested();

        var (hits, misses, repeats) = form.Invoke(() => (form.Hits, form.Misses, form.Repeats));
        var compressed = contexts.Zip(contexts.Skip(1), (a, b) => b < a * 0.75).Count(x => x);
        var rate = result.Steps / watch.Elapsed.TotalMinutes;
        Result($"結果 {result.Status}：{result.Summary}");
        Result($"{watch.Elapsed.TotalMinutes:0.0} 分鐘，命中 {hits}、點錯 {misses}、重複動作 {repeats}，重新連線 {result.Resyncs} 次，壓縮 {compressed} 次，{rate:0.0} 步／分鐘");
        return result.Status == RunStatus.Done && result.Summary.Contains("K7391") && watch.Elapsed >= duration && result.Resyncs > 0 && compressed > 0 && repeats == 0 && rate >= 4;
    }

    /// <summary>Clicks only inside the test window, whatever the model asks.</summary>
    private sealed class FencedExecutor(IExecutor inner, Rectangle fence) : IExecutor
    {
        public Target Resolve(int x, int y) => fence.Contains(x, y) ? inner.Resolve(x, y) : new Target(x, y, null, Refusal: "超出測試視窗");
        public ElementInfo? Focused() => inner.Focused();
        public string ListElements(Frame frame, int maxChars, string? query = null) => inner.ListElements(frame, maxChars, query);
        public Task<ActionResult> ExecuteAsync(AgentAction action, Target? target, CancellationToken ct) => action is ClickAction or WaitAction
            ? inner.ExecuteAsync(action, target, ct) : Task.FromResult(ActionResult.Failed("實測中不允許這個動作"));
    }

    /// <summary>Nobody is there to ask; a doubtful click in the fenced window is harmless and counted as a miss.</summary>
    private sealed class NoApproval : IApprovalGate
    {
        public Task<bool> ApproveAsync(string description, string reason, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> ContinueAsync(int steps, int more, CancellationToken ct) => Task.FromResult(false);
    }

    // ---- calculator ----------------------------------------------------------------------------

    private sealed class Calculator : IDisposable
    {
        private readonly UIA3Automation _automation = new();
        private readonly nint _window;
        private readonly bool _started;

        private Calculator(nint window, bool started) => (_window, _started) = (window, started);

        public static Calculator Open()
        {
            static nint Find() => Process.GetProcessesByName("CalculatorApp").Length == 0 ? 0 : NativeFind("小算盤") is var a && a != 0 ? a : NativeFind("Calculator");
            var window = Find();
            var started = window == 0;
            if (started) Process.Start(new ProcessStartInfo("explorer.exe", "shell:AppsFolder\\Microsoft.WindowsCalculator_8wekyb3d8bbwe!App") { UseShellExecute = false })?.Dispose();
            for (var i = 0; i < 50 && window == 0; i++) { Thread.Sleep(200); window = Find(); }
            if (window == 0) throw new CommandException("無法開啟小算盤。");
            Thread.Sleep(1500);
            return new Calculator(window, started);
        }

        public void Front()
        {
            if (!WindowsSetup.BringToFront(_window)) throw new CommandException("無法把小算盤切到前景。");
            Thread.Sleep(400);
        }

        public List<(string Label, Rectangle Bounds)> Find((string Id, string Label)[] keys)
        {
            Front();
            var root = _automation.FromHandle(_window);
            return keys.Select(k => (k.Label, Element: root.FindFirstDescendant(c => c.ByAutomationId(k.Id)))).Where(k => k.Element is not null)
                .Select(k => (k.Label, k.Element!.BoundingRectangle)).ToList();
        }

        public void Dispose()
        {
            // One that was open before is the user's.
            if (_started) try { _automation.FromHandle(_window).Patterns.Window.Pattern.Close(); } catch (Exception e) when (e is System.Runtime.InteropServices.COMException or FlaUI.Core.Exceptions.PatternNotSupportedException) { }
            _automation.Dispose();
        }

        [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "FindWindowW", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern nint FindWindow(string cls, string title);
        private static nint NativeFind(string title) => FindWindow("ApplicationFrameWindow", title);
    }
}

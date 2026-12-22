using System.Text;
using LiveAgent.Cli;
using LiveAgent.Core.Agent;
using LiveAgent.Core.Live;
using LiveAgent.Windows;

WindowsSetup.UsePhysicalPixels();
var needsDesktop = args is ["selftest" or "probe" or "run", ..];
Console.OutputEncoding = Encoding.UTF8;
var keys = new KeyStore(Path.Combine(Settings.Folder, "key.bin"));
try
{
    if (needsDesktop && WindowsSetup.Locked()) throw new CommandException("電腦目前已鎖定，請解鎖後再執行。");
    return args switch
    {
        ["key"] => SaveKey(),
        ["key", "delete"] => DeleteKey(),
        ["selftest"] => await SelfTest.RunAsync(),
        ["probe", var name] => await ProbeAsync(name),
        ["run", var goal, .. var rest] when !string.IsNullOrWhiteSpace(goal) && !goal.StartsWith("--") => await RunAsync(goal.Trim(), rest),
        _ => Help(),
    };
}
catch (ScreenUnavailableException e) { Console.Error.WriteLine(e.Message); return 1; }
catch (CommandException e) { Console.Error.WriteLine(e.Message); return 1; }

int Help()
{
    Console.WriteLine("""
        LiveAgent：用 gemini-4-live 看螢幕操作電腦

          key                       儲存 Gemini API Key（加密，只限此 Windows 帳號）；環境變數 GEMINI_API_KEY 優先
          key delete                刪除已儲存的 Key
          selftest                  不連線的本機檢查（會短暫控制滑鼠與鍵盤）
          probe <名稱>              可行性實測：connect、grounding、freshness、tokens、endurance；all 依序全部執行
          run "目標" [選項]         執行任務，預設試行（不操作電腦）
              --execute             實際操作電腦
              --max-steps <n>       步數上限，預設 30

        任務中按 Esc 停止。
        """);
    return 2;
}

int SaveKey()
{
    Console.Write("貼上 Gemini API Key 後按 Enter（不會顯示）：");
    var text = new StringBuilder();
    if (Console.IsInputRedirected) text.Append(Console.ReadLine());
    else
        while (Console.ReadKey(intercept: true) is { Key: not ConsoleKey.Enter } k)
        {
            if (k.Key == ConsoleKey.Backspace) { if (text.Length > 0) text.Length--; }
            else if (!char.IsControl(k.KeyChar)) text.Append(k.KeyChar);
        }
    Console.WriteLine();
    if (string.IsNullOrWhiteSpace(text.ToString())) throw new CommandException("沒有輸入內容，Key 沒有變更。");
    keys.Save(text.ToString());
    Console.WriteLine("已加密儲存。");
    return 0;
}

int DeleteKey()
{
    Console.WriteLine(keys.Delete() ? "已刪除。" : "沒有已儲存的 Key。");
    return 0;
}

string RequireKey() => keys.Load() ?? throw new CommandException("找不到 API Key。請執行「key」儲存，或設定環境變數 GEMINI_API_KEY。");

void RequireConsent()
{
    var file = Path.Combine(Settings.Folder, "consent.json");
    if (File.Exists(file)) return;
    Console.WriteLine("""
        執行期間會持續擷取主螢幕畫面並傳給 Google Gemini。
        使用免費層時，Google 會用這些內容改進產品，也可能由人工審閱。請先關閉含有個人或機密資料的視窗。
        """);
    Console.Write("輸入 yes 表示同意：");
    if (!string.Equals(Console.ReadLine()?.Trim(), "yes", StringComparison.OrdinalIgnoreCase)) throw new CommandException("未同意，沒有擷取任何畫面。");
    Directory.CreateDirectory(Settings.Folder);
    File.WriteAllText(file, $$"""{"agreedAt":"{{DateTimeOffset.Now:O}}"}""");
}

async Task<int> ProbeAsync(string name)
{
    if (name != "all" && !Probes.Names.Contains(name)) return Help();
    var key = RequireKey();
    RequireConsent();
    using var stop = new CancellationTokenSource();
    using var escape = new EscapeWatch(stop.Cancel);
    if (!escape.Active) throw new CommandException("無法啟用 Esc 停止功能，沒有開始。");
    var results = new List<string>();
    try
    {
        foreach (var probe in name == "all" ? Probes.Names : [name])
        {
            // Every probe starts with an empty token count of its own, so the last minute of the one before must be over.
            if (probe is not "connect" && results.Count > 0) { Console.WriteLine("等待 60 秒，讓上一項的額度過期。"); await Task.Delay(TimeSpan.FromSeconds(60), stop.Token); }
            var probes = new Probes(key, Settings.Load()); // the one before may have saved a better setting
            try { if (!await probes.RunAsync(probe, stop.Token)) return 1; }
            finally { results.AddRange(probes.Results); }
        }
        return 0;
    }
    catch (OperationCanceledException) { Console.WriteLine("已停止。"); return 1; }
    catch (LiveClosedException e) { throw new CommandException("連線無法使用：" + e.Message); }
    finally { if (results.Count > 0) Console.WriteLine($"\n===== 結果 {DateTime.Now:yyyy-MM-dd HH:mm} =====\n{string.Join('\n', results)}"); }
}

async Task<int> RunAsync(string goal, string[] options)
{
    var execute = false;
    var maxSteps = 30;
    for (var i = 0; i < options.Length; i++)
        if (options[i] == "--execute") execute = true;
        else if (options[i] == "--max-steps" && i + 1 < options.Length && int.TryParse(options[++i], out var n) && n > 0) maxSteps = n;
        else throw new CommandException($"無法辨識的選項：{options[i]}");

    var key = RequireKey();
    var settings = Settings.Load();
    RequireConsent();
    using var stop = new CancellationTokenSource();
    using var escape = new EscapeWatch(stop.Cancel);
    if (!escape.Active) throw new CommandException("無法啟用 Esc 停止功能，沒有開始。");
    using var log = new JsonLog("runs", "run");
    using var executor = new DesktopExecutor();
    var meter = new TokenMeter(settings.TokensPerMinute);
    void Status(string text) => Console.WriteLine($"{DateTime.Now:HH:mm:ss} {text}");

    Console.WriteLine(execute ? "實際操作模式。按 Esc 停止。" : "試行模式：只規劃，不操作電腦。按 Esc 停止。");
    RunResult result;
    await using (var client = new LiveClient(() => new WebSocketLiveTransport(), key,
        settings.Setup(AgentPrompt.Instruction(goal, !execute), AgentPrompt.Tools()), log: Status))
    using (new HiddenConsole())
    {
        var loop = new AgentLoop(client, new DesktopScreen(settings.Area, settings.MaxWidth), executor, new DialogApproval(), meter,
            new AgentOptions { DryRun = !execute, MaxSteps = maxSteps, Delivery = settings.Delivery }, status: Status,
            onStep: s =>
            {
                Status($"第 {s.Step} 步 {s.Description} → {s.Outcome}");
                // The typed text is left out; so is the outcome of listing, which is screen content.
                log.Write(new { s.Step, action = s.Log, s.Performed, s.Element, s.ContextTokens, s.TokensPerMinute });
            });
        result = await loop.RunAsync(stop.Token);
    }
    log.Write(new { status = result.Status.ToString(), result.Steps, result.Resyncs, meter.Total });
    Console.WriteLine($"\n{result.Status switch { RunStatus.Done => "完成", RunStatus.Failed => "未完成", _ => "已停止" }}：{result.Summary}");
    Console.WriteLine($"步數 {result.Steps}，重新連線 {result.Resyncs} 次，累計 {meter.Total:N0} tokens。紀錄：{log.FilePath}");
    return result.Status == RunStatus.Done ? 0 : 1;
}

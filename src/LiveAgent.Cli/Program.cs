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
          probe <名稱>              可行性實測：connect、grounding、freshness、tokens、endurance、voice；all 依序全部執行
          run "目標" [選項]         執行任務，預設試行（不操作電腦）
              --execute             實際操作電腦
              --max-steps <n>       每執行 n 步詢問是否繼續，預設 100
              --voice <模式>        off 不出聲、result 只報結果（預設）、all 全程播放
              --confirm <模式>      all 有疑慮就確認（預設）、important 只確認付款、送出、刪除等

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
    if (Consent.Given) return;
    Console.WriteLine(Consent.Notice);
    Console.Write("輸入 yes 表示同意：");
    if (!string.Equals(Console.ReadLine()?.Trim(), "yes", StringComparison.OrdinalIgnoreCase)) throw new CommandException("未同意，沒有擷取任何畫面。");
    Consent.Give();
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
    var maxSteps = 100;
    VoiceMode? voice = null;
    ConfirmMode? confirm = null;
    for (var i = 0; i < options.Length; i++)
        if (options[i] == "--execute") execute = true;
        else if (options[i] == "--max-steps" && i + 1 < options.Length && int.TryParse(options[++i], out var n) && n > 0) maxSteps = n;
        else if (options[i] == "--voice" && i + 1 < options.Length && options[i + 1] is "off" or "result" or "all") voice = Enum.Parse<VoiceMode>(options[++i], ignoreCase: true);
        else if (options[i] == "--confirm" && i + 1 < options.Length && options[i + 1] is "all" or "important") confirm = Enum.Parse<ConfirmMode>(options[++i], ignoreCase: true);
        else throw new CommandException($"無法辨識的選項：{options[i]}");

    var key = RequireKey();
    var settings = Settings.Load();
    if (voice is { } v) settings = settings with { Voice = v };
    if (confirm is { } c) settings = settings with { Confirm = c };
    RequireConsent();
    using var stop = new CancellationTokenSource();
    using var escape = new EscapeWatch(stop.Cancel);
    if (!escape.Active) throw new CommandException("無法啟用 Esc 停止功能，沒有開始。");
    void Status(string text) => Console.WriteLine($"{DateTime.Now:HH:mm:ss} {text}");

    Console.WriteLine(execute ? "實際操作模式。按 Esc 停止。" : "試行模式：只規劃，不操作電腦。按 Esc 停止。");
    TaskOutcome outcome;
    using (var hidden = new HiddenConsole())
        outcome = await TaskRunner.RunAsync(new TaskRequest(goal, execute, maxSteps), key, settings, new DialogApproval(), Status,
            s => Status($"第 {s.Step} 步 {s.Description} → {s.Outcome}"),
            o => { hidden.Dispose(); Console.WriteLine("\n" + o.Describe()); }, stop.Token,
            onExplain: why => Console.WriteLine("原因分析：" + why));
    Console.WriteLine(outcome.Numbers);
    return outcome.Result.Status == RunStatus.Done ? 0 : 1;
}

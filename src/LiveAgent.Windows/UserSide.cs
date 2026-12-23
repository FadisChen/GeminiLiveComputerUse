using System.Security.Cryptography;
using System.Text;
using LiveAgent.Core.Agent;

namespace LiveAgent.Windows;

/// <summary>A topmost question with "cancel" as the default. No answer within the limit counts as no.</summary>
public sealed class DialogApproval : IApprovalGate
{
    private const uint OkCancel = 0x1, Warning = 0x30, DefaultSecond = 0x100, Foreground = 0x10000, Topmost = 0x40000;
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(5);

    public Task<bool> ApproveAsync(string description, string reason, CancellationToken ct) =>
        AskAsync($"即將執行：\n{description}\n\n需要確認的原因：{reason}\n\n按「確定」執行，按「取消」拒絕並停止任務。", ct);

    public Task<bool> ContinueAsync(int steps, int more, CancellationToken ct) =>
        AskAsync($"任務已執行 {steps} 步，尚未完成。\n\n按「確定」再執行最多 {more} 步，按「取消」停止任務。", ct);

    private static async Task<bool> AskAsync(string text, CancellationToken ct)
    {
        var before = Native.GetForegroundWindow();
        var caption = "LiveAgent 確認 " + Guid.NewGuid().ToString("N")[..6]; // unique, so only this dialog can be closed below
        var answer = Task.Factory.StartNew(() => Native.MessageBoxW(0, text,
            caption, OkCancel | Warning | DefaultSecond | Foreground | Topmost), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            if (await Task.WhenAny(answer, Task.Delay(Limit, ct)).ConfigureAwait(false) != answer) Dismiss(caption, answer);
            var yes = await answer.ConfigureAwait(false) == 1;
            ct.ThrowIfCancellationRequested();
            return yes;
        }
        finally { if (before != 0) Native.BringToFront(before); }
    }

    private static void Dismiss(string caption, Task answer)
    {
        while (!answer.IsCompleted)
        {
            var dialog = Native.FindWindowW("#32770", caption);
            if (dialog != 0) Native.PostMessageW(dialog, 0x0010 /* WM_CLOSE */, 0, 0);
            answer.Wait(100);
        }
    }
}

/// <summary>Esc anywhere stops the task. The hook needs a message loop, so it has its own thread.</summary>
public sealed class EscapeWatch : IDisposable
{
    private readonly System.Windows.Forms.ApplicationContext _context = new();
    private readonly Thread _thread;

    public EscapeWatch(Action onEscape)
    {
        using var started = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            using var hook = new EscapeHook(onEscape);
            hook.Start();
            Active = hook.IsActive;
            started.Set();
            System.Windows.Forms.Application.Run(_context);
        }) { IsBackground = true, Name = "Escape" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        started.Wait();
    }

    public bool Active { get; private set; }

    public void Dispose()
    {
        _context.ExitThread();
        _thread.Join(1000);
    }
}

/// <summary>Moves the terminal out of the picture while a task runs, and brings it back.</summary>
public sealed class HiddenConsole : IDisposable
{
    private nint _window;

    public HiddenConsole()
    {
        // Under Windows Terminal the console window is a hidden stand-in owned by the real one; elsewhere (VS Code)
        // the terminal is simply the window the command was typed in.
        var owner = Native.GetAncestor(Native.GetConsoleWindow(), Native.GA_ROOTOWNER);
        _window = owner != 0 && Native.IsWindowVisible(owner) ? owner : Native.GetForegroundWindow();
        if (_window == 0) return;
        Native.ShowWindow(_window, Native.SW_MINIMIZE);
        Thread.Sleep(500); // the animation would be in the first picture
    }

    public void Dispose()
    {
        if (_window != 0) Native.ShowWindow(_window, Native.SW_RESTORE);
        _window = 0;
    }
}

/// <summary>The API key, encrypted for this Windows account on this PC.</summary>
public sealed class KeyStore(string path)
{
    public const string Variable = "GEMINI_API_KEY";
    private static readonly byte[] Entropy = "LiveAgent.ApiKey.v1"u8.ToArray();

    /// <summary>The environment variable wins over the saved key.</summary>
    public string? Load()
    {
        if (Environment.GetEnvironmentVariable(Variable) is { } v && !string.IsNullOrWhiteSpace(v)) return v.Trim();
        if (!File.Exists(path)) return null;
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.CurrentUser)); }
        catch (CryptographicException) { return null; } // saved by another account or PC
    }

    public void Save(string key)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, ProtectedData.Protect(Encoding.UTF8.GetBytes(key.Trim()), Entropy, DataProtectionScope.CurrentUser));
    }

    public bool Delete()
    {
        if (!File.Exists(path)) return false;
        File.Delete(path);
        return true;
    }
}

public static class WindowsSetup
{
    /// <summary>Physical pixels everywhere: must run before any window or screen call.</summary>
    public static void UsePhysicalPixels() => Native.SetProcessDpiAwarenessContext(-4 /* PER_MONITOR_AWARE_V2 */);
    public static bool BringToFront(nint window) => Native.BringToFront(window);
    public static nint Foreground() => Native.GetForegroundWindow();
    /// <summary>The top-level window a click at this point goes to.</summary>
    public static nint WindowAt(int x, int y) => Native.GetAncestor(Native.WindowFromPoint(new System.Drawing.Point(x, y)), Native.GA_ROOT);
    /// <summary>The sign-in screen covers the desktop: nothing can be brought to front, clicked or typed.</summary>
    public static bool Locked()
    {
        // Other sessions (remote desktop, another user) have a sign-in screen of their own.
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        var locked = false;
        foreach (var p in System.Diagnostics.Process.GetProcessesByName("LogonUI"))
            using (p) locked |= p.SessionId == self.SessionId;
        return locked;
    }
}

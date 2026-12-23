using System.Diagnostics;
using System.Runtime.InteropServices;
using LiveAgent.Core.Agent;

namespace LiveAgent.Windows;

/// <summary>Window styles for what is shown on top of the desktop while a task runs. Positions are physical pixels.</summary>
public static class Overlay
{
    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x11, WDA_NONE = 0;
    private const int SW_SHOWNOACTIVATE = 4;
    private const uint SWP_NOSIZE = 0x1, SWP_NOACTIVATE = 0x10;
    private const nint HWND_TOPMOST = -1;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern nint SetWindowLongPtr(nint window, int index, nint value);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(nint window, uint affinity);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Native.RECT rect);

    /// <summary>
    /// For a layered window that is not visible yet: never takes the focus, stays out of Alt+Tab and out of screenshots, and lets
    /// clicks through. False when it would show up in the pictures sent to the model; it must not be shown then.
    /// </summary>
    public static bool Prepare(nint window)
    {
        SetWindowLongPtr(window, GWL_EXSTYLE, (nint)((long)GetWindowLongPtr(window, GWL_EXSTYLE) | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT));
        return SetWindowDisplayAffinity(window, WDA_EXCLUDEFROMCAPTURE);
    }

    [DllImport("user32.dll")] private static extern bool ShowWindow(nint window, int command);

    /// <summary>
    /// Turns a shown or minimized window into one that never takes the focus, lets clicks through and stays out of
    /// screenshots. False, with nothing changed, when it would show up in the pictures.
    /// </summary>
    public static bool EnterTaskMode(nint window)
    {
        if (!SetWindowDisplayAffinity(window, WDA_EXCLUDEFROMCAPTURE)) return false;
        SetWindowLongPtr(window, GWL_EXSTYLE, (nint)((long)GetWindowLongPtr(window, GWL_EXSTYLE) | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT));
        return true;
    }

    public static void LeaveTaskMode(nint window)
    {
        SetWindowDisplayAffinity(window, WDA_NONE);
        SetWindowLongPtr(window, GWL_EXSTYLE, (nint)((long)GetWindowLongPtr(window, GWL_EXSTYLE) & ~(WS_EX_NOACTIVATE | WS_EX_TRANSPARENT)));
    }

    /// <summary>For typing into a window in task mode; turned off again right after.</summary>
    public static void AllowFocus(nint window, bool allow)
    {
        var style = (long)GetWindowLongPtr(window, GWL_EXSTYLE);
        SetWindowLongPtr(window, GWL_EXSTYLE, (nint)(allow ? style & ~WS_EX_NOACTIVATE : style | WS_EX_NOACTIVATE));
    }

    /// <summary>Restores a minimized window and leaves the focus where it is.</summary>
    public static void ShowWithoutFocus(nint window) => ShowWindow(window, SW_SHOWNOACTIVATE);

    public static void LetClicksThrough(nint window, bool through)
    {
        var style = (long)GetWindowLongPtr(window, GWL_EXSTYLE);
        SetWindowLongPtr(window, GWL_EXSTYLE, (nint)(through ? style | WS_EX_TRANSPARENT : style & ~WS_EX_TRANSPARENT));
    }

    /// <summary>The four strips along the edges of the primary screen.</summary>
    public static IReadOnlyList<System.Drawing.Rectangle> Edges(int thickness)
    {
        var s = System.Windows.Forms.Screen.PrimaryScreen!.Bounds;
        return
        [
            new(s.Left, s.Top, s.Width, thickness), new(s.Left, s.Bottom - thickness, s.Width, thickness),
            new(s.Left, s.Top, thickness, s.Height), new(s.Right - thickness, s.Top, thickness, s.Height),
        ];
    }

    public static void Place(nint window, System.Drawing.Rectangle at) =>
        SetWindowPos(window, HWND_TOPMOST, at.X, at.Y, at.Width, at.Height, SWP_NOACTIVATE);
}

/// <summary>Feeds the keyboard to <see cref="ApprovalKeys"/>.</summary>
public sealed class ApprovalKeyWatch(ApprovalKeys keys, Action<bool> onAnswer) : IDisposable
{
    private readonly KeyboardHook _hook = new("ApprovalKeys", (key, down, injected) =>
    {
        var (take, answer) = keys.OnKey(key, down, injected);
        if (answer is { } yes) onAnswer(yes);
        return take;
    });

    /// <summary>False when Windows refused the hook: only the buttons work then.</summary>
    public bool Active => _hook.Active;

    public void Dispose() => _hook.Dispose();
}

/// <summary>Feeds the keyboard to <see cref="TalkKey"/>.</summary>
public sealed class TalkKeyWatch(TalkKey talk, Action<TalkEvent> onEvent) : IDisposable
{
    private readonly KeyboardHook _hook = new("TalkKey", (key, down, injected) =>
    {
        var (take, happened) = talk.OnKey(key, down, injected);
        if (happened is { } e) onEvent(e);
        return take;
    });

    public bool Active => _hook.Active;

    public void Dispose() => _hook.Dispose();
}

/// <summary>
/// A low-level keyboard hook on its own thread: a busy window would make Windows drop it. The handler returns true to keep
/// the key from the app in front, and must return quickly.
/// </summary>
internal sealed class KeyboardHook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13, WM_KEYDOWN = 0x0100, WM_SYSKEYDOWN = 0x0104;
    private const uint LLKHF_INJECTED = 0x10;

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public nint dwExtraInfo; }

    private delegate nint HookProc(int code, nint wParam, nint lParam);

    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetWindowsHookExW(int id, HookProc proc, nint module, uint threadId);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nint wParam, nint lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string? name);

    private readonly System.Windows.Forms.ApplicationContext _context = new();
    private readonly Thread _thread;
    private readonly HookProc _proc; // kept alive: the delegate must not be collected while hooked

    public KeyboardHook(string name, Func<int, bool, bool, bool> handle)
    {
        _proc = (code, wParam, lParam) =>
        {
            if (code >= 0)
            {
                var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                if (handle((int)info.vkCode, wParam is WM_KEYDOWN or WM_SYSKEYDOWN, (info.flags & LLKHF_INJECTED) != 0)) return 1;
            }
            return CallNextHookEx(0, code, wParam, lParam);
        };
        using var started = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            using var module = Process.GetCurrentProcess().MainModule;
            var hook = SetWindowsHookExW(WH_KEYBOARD_LL, _proc, GetModuleHandleW(module?.ModuleName), 0);
            Active = hook != 0;
            started.Set();
            System.Windows.Forms.Application.Run(_context);
            if (hook != 0) UnhookWindowsHookEx(hook);
        }) { IsBackground = true, Name = name };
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

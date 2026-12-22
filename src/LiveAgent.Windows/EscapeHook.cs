using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LiveAgent.Windows;

/// <summary>
/// System-wide Esc while a task runs (WH_KEYBOARD_LL). Keys the app sends itself are marked as injected by
/// Windows and ignored, so a planned "esc" key press does not stop the task. Must be started on a thread with a
/// message loop (the WPF UI thread).
/// </summary>
public sealed class EscapeHook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int VK_ESCAPE = 0x1B;
    private const uint LLKHF_INJECTED = 0x10;

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public nint dwExtraInfo; }

    private delegate nint HookProc(int code, nint wParam, nint lParam);

    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetWindowsHookExW(int id, HookProc proc, nint module, uint threadId);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nint wParam, nint lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string? name);

    private readonly Action _onEscape;
    private readonly HookProc _proc; // kept alive: the delegate must not be collected while hooked
    private nint _hook;

    public EscapeHook(Action onEscape)
    {
        _onEscape = onEscape;
        _proc = Callback;
    }

    public bool IsActive => _hook != 0;

    public void Start()
    {
        if (_hook != 0) return;
        using var module = Process.GetCurrentProcess().MainModule;
        _hook = SetWindowsHookExW(WH_KEYBOARD_LL, _proc, GetModuleHandleW(module?.ModuleName), 0);
    }

    public void Stop()
    {
        if (_hook == 0) return;
        UnhookWindowsHookEx(_hook);
        _hook = 0;
    }

    private nint Callback(int code, nint wParam, nint lParam)
    {
        if (code >= 0 && (wParam == WM_KEYDOWN || wParam == WM_SYSKEYDOWN))
        {
            var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            if (info.vkCode == VK_ESCAPE && (info.flags & LLKHF_INJECTED) == 0) _onEscape();
        }
        return CallNextHookEx(_hook, code, wParam, lParam);
    }

    public void Dispose() => Stop();
}

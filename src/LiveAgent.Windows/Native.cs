using System.Runtime.InteropServices;
using System.Text;

namespace LiveAgent.Windows;

internal static class Native
{
    public delegate bool EnumWindowsProc(nint hWnd, nint lParam);

    [DllImport("user32.dll")] public static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hWnd);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, nint lParam);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(nint hWnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hWnd);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(nint hWnd, out uint processId);
    [DllImport("user32.dll")] private static extern int GetWindowTextLengthW(nint hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(nint hWnd, StringBuilder text, int max);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint hWnd, uint cmd);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint hWnd, int index);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hWnd, int attribute, out int value, int size);
    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(nint hWnd, int attribute, out RECT value, int size);
    [DllImport("user32.dll")] public static extern bool ShowWindow(nint hWnd, int cmd);
    [DllImport("user32.dll")] public static extern nint GetAncestor(nint hWnd, uint flags);
    [DllImport("user32.dll")] public static extern nint WindowFromPoint(System.Drawing.Point point);
    [DllImport("user32.dll")] public static extern bool PostMessageW(nint hWnd, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern nint FindWindowW(string? cls, string? title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int MessageBoxW(nint owner, string text, string caption, uint type);
    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(nint value);
    [DllImport("kernel32.dll")] public static extern nint GetConsoleWindow();
    [DllImport("user32.dll")] private static extern void keybd_event(byte vk, byte scan, uint flags, nint extra);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(nint process, uint access, out nint token);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool GetTokenInformation(nint token, int cls, out int info, int length, out int returned);
    [DllImport("user32.dll")] private static extern nint GetKeyboardLayout(uint threadId);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint threadId, ref GUITHREADINFO info);

    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public int Size, Flags;
        public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public RECT CaretRect;
    }

    public const uint GA_ROOT = 2, GA_ROOTOWNER = 3;
    public const int SW_MINIMIZE = 6, SW_RESTORE = 9;
    public const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const int DWMWA_CLOAKED = 14;
    private const int ERROR_ACCESS_DENIED = 5;

    public static string Title(nint hWnd)
    {
        var length = GetWindowTextLengthW(hWnd);
        if (length <= 0) return "";
        var text = new StringBuilder(length + 1);
        GetWindowTextW(hWnd, text, text.Capacity);
        return text.ToString();
    }

    public static uint ProcessId(nint hWnd)
    {
        GetWindowThreadProcessId(hWnd, out var pid);
        return pid;
    }

    /// <summary>The windows a person would see in Alt+Tab, topmost first.</summary>
    public static List<nint> AppWindows()
    {
        var list = new List<nint>();
        EnumWindows((h, _) => { if (IsAppWindow(h)) list.Add(h); return true; }, 0);
        return list;
    }

    public static bool IsAppWindow(nint hWnd)
    {
        if (!IsWindowVisible(hWnd) || GetWindow(hWnd, 4 /* GW_OWNER */) != 0 || GetWindowTextLengthW(hWnd) == 0) return false;
        var ex = (long)GetWindowLongPtr(hWnd, -20 /* GWL_EXSTYLE */);
        if ((ex & (0x80 /* TOOLWINDOW */ | 0x08000000 /* NOACTIVATE */)) != 0) return false;
        return DwmGetWindowAttribute(hWnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) != 0 || cloaked == 0;
    }

    /// <summary>The input language (LANGID) keys sent to this window are interpreted with.</summary>
    public static ushort InputLanguage(nint hWnd)
    {
        var thread = GetWindowThreadProcessId(hWnd, out _);
        // The focused control can live on another thread (app frames hosting another process): its layout counts.
        var info = new GUITHREADINFO { Size = Marshal.SizeOf<GUITHREADINFO>() };
        if (GetGUIThreadInfo(thread, ref info) && info.Focus != 0) thread = GetWindowThreadProcessId(info.Focus, out _);
        var layout = GetKeyboardLayout(thread);
        if (layout == 0) layout = GetKeyboardLayout(0); // consoles report none: use the default input language
        return unchecked((ushort)(long)layout);
    }

    /// <summary>True when the process is elevated (or closed to us) and this one is not: Windows blocks input to it.</summary>
    public static bool OutOfReach(uint pid) => IsElevated(pid) && !IsElevated((uint)Environment.ProcessId);

    private static bool IsElevated(uint pid)
    {
        var process = OpenProcess(0x1000 /* QUERY_LIMITED_INFORMATION */, false, pid);
        if (process == 0) return Marshal.GetLastPInvokeError() == ERROR_ACCESS_DENIED;
        try
        {
            if (!OpenProcessToken(process, 0x0008 /* QUERY */, out var token)) return Marshal.GetLastPInvokeError() == ERROR_ACCESS_DENIED;
            try { return GetTokenInformation(token, 20 /* TokenElevation */, out var elevated, sizeof(int), out _) && elevated != 0; }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(process); }
    }

    /// <summary>
    /// Brings a window to the front. Windows only lets the foreground process do this; an Alt tap first is the
    /// documented-by-practice way to be allowed when the app itself is not in front.
    /// </summary>
    public static bool BringToFront(nint hWnd)
    {
        if (GetForegroundWindow() == hWnd) return true;
        if (IsIconic(hWnd)) ShowWindow(hWnd, SW_RESTORE);
        if (SetForegroundWindow(hWnd) && WaitForeground(hWnd)) return true;
        keybd_event(0x12, 0, 0, 0);      // Alt down
        keybd_event(0x12, 0, 0x0002, 0); // Alt up
        SetForegroundWindow(hWnd);
        return WaitForeground(hWnd);
    }

    private static bool WaitForeground(nint hWnd)
    {
        for (var i = 0; i < 20; i++)
        {
            if (GetForegroundWindow() == hWnd) return true;
            Thread.Sleep(25);
        }
        return false;
    }
}

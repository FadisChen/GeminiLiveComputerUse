using System.Runtime.InteropServices;
using System.Text;

namespace LiveAgent.Windows;

/// <summary>
/// The Windows clipboard through Win32: no WPF or WinForms, and usable from any thread (each call opens,
/// finishes and closes on the calling thread).
/// </summary>
public static class ClipboardText
{
    private const uint CF_DIB = 8, CF_UNICODETEXT = 13, CF_HDROP = 15, CF_DIBV5 = 17;
    private const uint GMEM_MOVEABLE = 0x0002;
    private static readonly nint HWND_MESSAGE = -3;

    // Keeps content out of clipboard history, cloud sync and clipboard monitors.
    private static readonly uint ExcludeFormat = RegisterClipboardFormatW("ExcludeClipboardContentFromMonitorProcessing");

    // What a borrow puts back. Only formats whose handle is plain global memory; CF_BITMAP is rebuilt by Windows
    // from CF_DIB. "Preferred DropEffect" keeps a cut of files a cut.
    private static readonly HashSet<uint> Restorable =
    [
        CF_UNICODETEXT, CF_HDROP, CF_DIB, CF_DIBV5,
        RegisterClipboardFormatW("Preferred DropEffect"),
        RegisterClipboardFormatW("HTML Format"),
        RegisterClipboardFormatW("Rich Text Format"),
        RegisterClipboardFormatW("PNG"),
    ];

    /// <summary>False when the clipboard could not be opened; <paramref name="text"/> is null when it holds no text.</summary>
    public static bool TryGet(out string? text)
    {
        string? found = null;
        var ok = Open(() =>
        {
            if (Read(CF_UNICODETEXT) is { } bytes)
            {
                var s = Encoding.Unicode.GetString(bytes);
                var end = s.IndexOf('\0');
                found = end < 0 ? s : s[..end];
            }
            return true;
        });
        text = found;
        return ok;
    }

    /// <summary>Replaces the clipboard with <paramref name="text"/>.</summary>
    public static bool Set(string text, bool excludeFromHistory = false) =>
        Open(() => Write([(CF_UNICODETEXT, TextBytes(text))], excludeFromHistory));

    /// <summary>
    /// Puts <paramref name="text"/> on the clipboard for a moment, kept out of history. Disposing puts the previous
    /// text, files or image back, unless something else was copied meanwhile. Null when the clipboard is unavailable.
    /// </summary>
    public static IDisposable? Borrow(string text)
    {
        var previous = new List<(uint, byte[])>();
        var emptied = false;
        var ok = Open(() =>
        {
            for (var f = EnumClipboardFormats(0); f != 0; f = EnumClipboardFormats(f))
                if (Restorable.Contains(f) && Read(f) is { } bytes)
                    previous.Add((f, bytes));
            emptied = true;
            return Write([(CF_UNICODETEXT, TextBytes(text))], exclude: true);
        });
        var loan = new Loan(previous, GetClipboardSequenceNumber());
        if (ok) return loan;
        if (emptied) loan.Dispose(); // emptied but not filled: give the old content back
        return null;
    }

    private sealed class Loan(List<(uint, byte[])> previous, uint sequence) : IDisposable
    {
        private bool _done;

        public void Dispose()
        {
            if (_done) return;
            _done = true;
            Open(() =>
            {
                if (GetClipboardSequenceNumber() != sequence) return false; // newer content wins
                // Excluded again: the original may have been hidden from history (password managers).
                return Write(previous, exclude: previous.Count > 0);
            });
        }
    }

    private static byte[] TextBytes(string text) => Encoding.Unicode.GetBytes(text + "\0");

    /// <summary>The owner is a throwaway message-only window: with no owner, SetClipboardData fails after EmptyClipboard.</summary>
    private static bool Open(Func<bool> action)
    {
        var owner = CreateWindowExW(0, "STATIC", null, 0, 0, 0, 0, 0, HWND_MESSAGE, 0, 0, 0);
        if (owner == 0) return false;
        try
        {
            for (var attempt = 0; attempt < 10; attempt++)
            {
                if (OpenClipboard(owner))
                {
                    try { return action(); }
                    finally { CloseClipboard(); }
                }
                Thread.Sleep(30); // another program has it open
            }
            return false;
        }
        finally { DestroyWindow(owner); } // this thread pumps no messages, so the window must not stay the owner
    }

    private static byte[]? Read(uint format)
    {
        var handle = GetClipboardData(format);
        if (handle == 0) return null;
        var size = (long)GlobalSize(handle);
        if (size <= 0 || size > int.MaxValue) return null;
        var source = GlobalLock(handle);
        if (source == 0) return null;
        try
        {
            var bytes = new byte[size];
            Marshal.Copy(source, bytes, 0, bytes.Length);
            return bytes;
        }
        finally { GlobalUnlock(handle); }
    }

    private static bool Write(IReadOnlyList<(uint Format, byte[] Data)> items, bool exclude)
    {
        if (!EmptyClipboard()) return false;
        if (exclude && !Put(ExcludeFormat, new byte[4])) return false;
        var ok = true;
        foreach (var (format, data) in items) ok &= Put(format, data);
        return ok;
    }

    private static bool Put(uint format, byte[] data)
    {
        var handle = GlobalAlloc(GMEM_MOVEABLE, (nuint)data.Length);
        if (handle == 0) return false;
        var target = GlobalLock(handle);
        if (target != 0)
        {
            Marshal.Copy(data, 0, target, data.Length);
            GlobalUnlock(handle);
            if (SetClipboardData(format, handle) != 0) return true; // the system owns the memory now
        }
        GlobalFree(handle);
        return false;
    }

    [DllImport("user32.dll")] private static extern bool OpenClipboard(nint owner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern uint EnumClipboardFormats(uint format);
    [DllImport("user32.dll")] private static extern nint GetClipboardData(uint format);
    [DllImport("user32.dll")] private static extern nint SetClipboardData(uint format, nint handle);
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormatW(string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(uint exStyle, string className, string? name, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("kernel32.dll")] private static extern nint GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint handle);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint handle);
    [DllImport("kernel32.dll")] private static extern nuint GlobalSize(nint handle);
    [DllImport("kernel32.dll")] private static extern nint GlobalFree(nint handle);
}

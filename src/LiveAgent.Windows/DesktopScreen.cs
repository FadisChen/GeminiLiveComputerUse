using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using LiveAgent.Core.Agent;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace LiveAgent.Windows;

public enum CaptureArea { Screen, Window }

/// <summary>Pictures of the primary screen (or only the foreground window), scaled down for the model. Nothing is saved.</summary>
public sealed class DesktopScreen(CaptureArea area = CaptureArea.Screen, int maxWidth = 1440) : IScreen
{
    private static long _ids;

    public Frame Capture()
    {
        for (var attempt = 0; ; attempt++)
        {
            // A locked PC can still be captured, but it shows the sign-in screen.
            if (WindowsSetup.Locked()) throw new ScreenUnavailableException("電腦已鎖定，任務停止。");
            try { return Take(); }
            // The secure desktop (UAC, lock screen) refuses capture; a mode change can too, for a moment.
            catch (Exception e) when (e is COMException or InvalidOperationException or ArgumentException or IOException)
            {
                if (attempt > 0) throw new ScreenUnavailableException("無法擷取螢幕（可能已鎖定或顯示系統管理員提示），任務停止。", e);
                Thread.Sleep(500);
            }
        }
    }

    private Frame Take()
    {
        var foreground = Native.GetForegroundWindow();
        var bounds = System.Windows.Forms.Screen.PrimaryScreen?.Bounds ?? throw new InvalidOperationException("No screen.");
        if (area == CaptureArea.Window && foreground != 0 &&
            Native.DwmGetWindowAttribute(foreground, Native.DWMWA_EXTENDED_FRAME_BOUNDS, out Native.RECT r, Marshal.SizeOf<Native.RECT>()) == 0)
        {
            var window = System.Drawing.Rectangle.Intersect(bounds, System.Drawing.Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom));
            if (window is { Width: > 100, Height: > 100 }) bounds = window;
        }
        var (pixels, width, height) = Copy(bounds, maxWidth);
        var gray = new byte[width * height];
        for (int i = 0, p = 0; i < gray.Length; i++, p += 4)
            gray[i] = (byte)((pixels[p + 2] * 299 + pixels[p + 1] * 587 + pixels[p] * 114) / 1000);
        return new Frame(Interlocked.Increment(ref _ids), Encode(pixels, width, height), bounds.X, bounds.Y, bounds.Width, bounds.Height,
            gray, width, height, foreground, Native.Title(foreground));
    }

    private static (byte[], int, int) Copy(System.Drawing.Rectangle from, int maxWidth)
    {
        var width = Math.Min(from.Width, maxWidth);
        var height = Math.Max(1, (int)Math.Round(from.Height * (width / (double)from.Width)));
        var screen = GetDC(0);
        if (screen == 0) throw Failed();
        var memory = CreateCompatibleDC(screen);
        var header = new BitmapInfo { Size = 40, Width = width, Height = -height /* top-down */, Planes = 1, BitCount = 32 };
        var bitmap = CreateDIBSection(screen, ref header, 0, out var bits, 0, 0);
        var previous = bitmap == 0 ? 0 : SelectObject(memory, bitmap);
        try
        {
            if (bitmap == 0 || bits == 0) throw Failed();
            SetStretchBltMode(memory, 4 /* HALFTONE */);
            SetBrushOrgEx(memory, 0, 0, 0);
            if (!StretchBlt(memory, 0, 0, width, height, screen, from.X, from.Y, from.Width, from.Height, 0x00CC0020 | 0x40000000 /* SRCCOPY | CAPTUREBLT */)) throw Failed();
            var pixels = new byte[width * height * 4];
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            return (pixels, width, height);
        }
        finally
        {
            if (previous != 0) SelectObject(memory, previous);
            if (bitmap != 0) DeleteObject(bitmap);
            DeleteDC(memory);
            ReleaseDC(0, screen);
        }
    }

    private static InvalidOperationException Failed() => new("Screen capture failed.");

    private static byte[] Encode(byte[] bgra, int width, int height)
    {
        using var stream = new InMemoryRandomAccessStream();
        var options = new BitmapPropertySet { ["ImageQuality"] = new BitmapTypedValue(0.8f, PropertyType.Single) };
        var encoder = BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, stream, options).AsTask().GetAwaiter().GetResult();
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)width, (uint)height, 96, 96, bgra);
        encoder.FlushAsync().AsTask().GetAwaiter().GetResult();
        stream.Seek(0);
        var bytes = new byte[stream.Size];
        stream.ReadAsync(bytes.AsBuffer(), (uint)bytes.Length, InputStreamOptions.None).AsTask().GetAwaiter().GetResult();
        return bytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public int Size, Width, Height;
        public short Planes, BitCount;
        public int Compression, SizeImage, XPelsPerMeter, YPelsPerMeter, ClrUsed, ClrImportant;
    }

    [DllImport("user32.dll")] private static extern nint GetDC(nint window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint window, nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint dc, ref BitmapInfo info, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint handle);
    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(nint dc, int mode);
    [DllImport("gdi32.dll")] private static extern bool SetBrushOrgEx(nint dc, int x, int y, nint previous);
    [DllImport("gdi32.dll")] private static extern bool StretchBlt(nint target, int x, int y, int width, int height, nint source, int sx, int sy, int sourceWidth, int sourceHeight, uint rop);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint handle);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
}

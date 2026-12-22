namespace LiveAgent.Core.Agent;

/// <summary>
/// One picture of the screen as the model sees it. <see cref="Left"/>…<see cref="Height"/> are the captured area in
/// physical pixels; <see cref="Gray"/> is the same picture (<see cref="GrayWidth"/> × <see cref="GrayHeight"/>) for comparisons.
/// </summary>
public sealed record Frame(long Id, byte[] Jpeg, int Left, int Top, int Width, int Height,
    byte[] Gray, int GrayWidth, int GrayHeight, nint Foreground, string ForegroundTitle)
{
    public const int Scale = 1000;

    /// <summary>Normalised 0–999 to the physical pixel in the middle of that cell.</summary>
    public (int X, int Y) ToScreen(int x, int y) =>
        (Left + (int)((x + 0.5) * Width / Scale), Top + (int)((y + 0.5) * Height / Scale));

    public (int X, int Y) ToNormalized(int screenX, int screenY) =>
        (Math.Clamp((int)((long)(screenX - Left) * Scale / Width), 0, Scale - 1), Math.Clamp((int)((long)(screenY - Top) * Scale / Height), 0, Scale - 1));
}

public static class FrameDiff
{
    private const int PixelChange = 25;

    /// <summary>Share (0–1) of pixels that changed within <paramref name="radius"/> physical pixels of a point; 1 when the areas differ.</summary>
    public static double Around(Frame a, Frame b, int screenX, int screenY, int radius = 60)
    {
        if (!Comparable(a, b)) return 1;
        var sx = (double)a.GrayWidth / a.Width;
        var sy = (double)a.GrayHeight / a.Height;
        int cx = (int)((screenX - a.Left) * sx), cy = (int)((screenY - a.Top) * sy);
        int rx = Math.Max(4, (int)(radius * sx)), ry = Math.Max(4, (int)(radius * sy));
        return Changed(a, b, Math.Max(0, cx - rx), Math.Max(0, cy - ry), Math.Min(a.GrayWidth, cx + rx + 1), Math.Min(a.GrayHeight, cy + ry + 1));
    }

    public static double Whole(Frame a, Frame b) => Comparable(a, b) ? Changed(a, b, 0, 0, a.GrayWidth, a.GrayHeight) : 1;

    private static bool Comparable(Frame a, Frame b) =>
        (a.Left, a.Top, a.Width, a.Height, a.GrayWidth, a.GrayHeight) == (b.Left, b.Top, b.Width, b.Height, b.GrayWidth, b.GrayHeight);

    private static double Changed(Frame a, Frame b, int x0, int y0, int x1, int y1)
    {
        if (x1 <= x0 || y1 <= y0) return 1;
        long changed = 0;
        for (var y = y0; y < y1; y++)
            for (var x = x0; x < x1; x++)
            {
                var i = y * a.GrayWidth + x;
                if (Math.Abs(a.Gray[i] - b.Gray[i]) > PixelChange) changed++;
            }
        return (double)changed / ((long)(x1 - x0) * (y1 - y0));
    }
}

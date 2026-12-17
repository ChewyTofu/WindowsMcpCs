using System.Drawing;
using System.Drawing.Imaging;

namespace WindowsMcpCs.Desktop;

internal static class Screenshotter
{
    public sealed record Display(int Index, Rectangle Bounds, bool Primary);

    public static List<Display> Displays() =>
        Screen.AllScreens.Select((s, i) => new Display(i, s.Bounds, s.Primary)).ToList();

    public static (byte[] Png, Rectangle Area) Capture(
        int? display, Rectangle? region, IntPtr? window)
    {
        Rectangle area;
        if (window is { } hwnd && hwnd != IntPtr.Zero)
        {
            Win32.GetWindowRect(hwnd, out var r);
            area = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
        }
        else if (region is { } reg) area = reg;
        else if (display is { } d && d >= 0 && d < Screen.AllScreens.Length)
            area = Screen.AllScreens[d].Bounds;
        else area = SystemInformation.VirtualScreen;
        if (area.Width <= 0 || area.Height <= 0)
            throw new InvalidOperationException($"empty capture area {area}");
        using var bmp = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
            g.CopyFromScreen(area.Location, Point.Empty, area.Size);
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return (ms.ToArray(), area);
    }
}

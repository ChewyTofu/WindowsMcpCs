using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;

namespace WindowsMcpCs.Desktop;

/// <summary>
/// Screen capture ported from desktop/screenshot.py + service.py
/// get_screenshot/get_annotated_screenshot and tools/_snapshot_helpers.py
/// scale/cap handling. Backend chain: the Python dxcam (DXGI) backend has
/// no BCL equivalent here, so capture is BitBlt (Graphics.CopyFromScreen),
/// reported as "mss" in auto mode (mss is also BitBlt) or "pillow" when
/// WINDOWS_MCP_SCREENSHOT_BACKEND=pillow; an explicit dxcam request falls
/// through to pillow exactly like an unavailable backend does in Python.
/// </summary>
internal static class Screenshotter
{
    public sealed record Display(int Index, Rectangle Bounds, bool Primary);

    public static List<Display> Displays() =>
        DisplayInfo.Displays()
            .Select(d => new Display(d.Index,
                Rectangle.FromLTRB(d.Left, d.Top, d.Right, d.Bottom), d.Primary))
            .ToList();

    public static string BackendName()
    {
        var value = (Environment.GetEnvironmentVariable(
            "WINDOWS_MCP_SCREENSHOT_BACKEND") ?? "auto").Trim().ToLowerInvariant();
        return value is "auto" or "dxcam" or "mss" or "pillow" ? value : "auto";
    }

    /// <summary>Capture a rect (null = whole virtual screen) as a bitmap.</summary>
    public static (Bitmap Image, string Backend) CaptureBitmap(Rectangle? rect)
    {
        var area = rect ?? Win32.VirtualScreenRect();
        if (area.Width <= 0 || area.Height <= 0)
            throw new InvalidOperationException($"empty capture area {area}");
        var requested = BackendName();
        // Hide the control overlay and wait for its acknowledgement before
        // reading pixels; flash after the capture (control area owns both).
        ControlState.HideOverlayForCaptureAsync().GetAwaiter().GetResult();
        Bitmap bitmap;
        try
        {
            Win32.DwmFlushSafe();
            bitmap = BitBlt(area);
        }
        finally
        {
            ControlState.ShowOverlayAfterCapture();
        }
        ControlState.FlashCapture();
        var backend = requested switch
        {
            "pillow" => "pillow",
            "dxcam" => "pillow", // unavailable backend falls through
            _ => "mss",
        };
        return (bitmap, backend);
    }

    private static Bitmap BitBlt(Rectangle area)
    {
        var bitmap = new Bitmap(area.Width, area.Height,
            PixelFormat.Format32bppArgb);
        try
        {
            using var graphics = Graphics.FromImage(bitmap);
            graphics.CopyFromScreen(area.Location, Point.Empty, area.Size);
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    public static void DrawGridLines(Bitmap image, (int Columns, int Rows) grid)
    {
        using var graphics = Graphics.FromImage(image);
        using var pen = new Pen(Color.FromArgb(200, 200, 200), 1);
        for (var i = 1; i < grid.Columns; i++)
        {
            var x = image.Width * i / grid.Columns;
            graphics.DrawLine(pen, x, 0, x, image.Height);
        }
        for (var i = 1; i < grid.Rows; i++)
        {
            var y = image.Height * i / grid.Rows;
            graphics.DrawLine(pen, 0, y, image.Width, y);
        }
    }

    /// <summary>
    /// Annotated copy: grid, random-color boxes + label ids for the
    /// interactive nodes, cursor marker (service.py get_annotated_screenshot).
    /// </summary>
    public static Bitmap Annotate(
        Bitmap screenshot, IReadOnlyList<UiTree.ElementNode> nodes,
        (int X, int Y)? cursorPos, (int Columns, int Rows)? grid,
        Rectangle? captureRect)
    {
        var annotated = (Bitmap)screenshot.Clone();
        using var graphics = Graphics.FromImage(annotated);
        using var font = new Font("Arial", 12, GraphicsUnit.Pixel);
        var width = annotated.Width;
        var height = annotated.Height;

        (int W, int H) LabelSize(string text)
        {
            var size = graphics.MeasureString(text, font);
            return ((int)size.Width + 4, (int)size.Height + 4);
        }

        void DrawLabel(string text, float x, float y, Color color)
        {
            var (labelWidth, labelHeight) = LabelSize(text);
            var labelX = (int)Math.Clamp(x, 0, Math.Max(0, width - labelWidth));
            var labelY = (int)Math.Clamp(y, 0, Math.Max(0, height - labelHeight));
            using var brush = new SolidBrush(color);
            graphics.FillRectangle(brush, labelX, labelY, labelWidth, labelHeight);
            graphics.DrawString(text, font, Brushes.White,
                labelX + 2, labelY + 2);
        }

        var leftOffset = captureRect?.Left ?? Win32.VirtualScreenRect().Left;
        var topOffset = captureRect?.Top ?? Win32.VirtualScreenRect().Top;

        if (grid is { } gridLines) DrawGridLines(annotated, gridLines);

        for (var i = 0; i < nodes.Count; i++)
        {
            var box = nodes[i].Bounds;
            var color = Color.FromArgb(
                Random.Shared.Next(256), Random.Shared.Next(256),
                Random.Shared.Next(256));
            var left = (int)Math.Clamp(box.Left - leftOffset, 0, width - 1);
            var top = (int)Math.Clamp(box.Top - topOffset, 0, height - 1);
            var right = (int)Math.Clamp(box.Right - leftOffset, 0, width - 1);
            var bottom = (int)Math.Clamp(box.Bottom - topOffset, 0, height - 1);
            if (right <= left || bottom <= top) continue;
            using var pen = new Pen(color, 2);
            graphics.DrawRectangle(pen, left, top, right - left, bottom - top);
            var labelText = i.ToString(CultureInfo.InvariantCulture);
            var (labelWidth, labelHeight) = LabelSize(labelText);
            var labelX = right - labelWidth;
            var labelY = top - labelHeight - 2;
            if (labelY < 0) labelY = bottom + 2;
            DrawLabel(labelText, labelX, labelY, color);
        }

        if (cursorPos is { } cursor)
        {
            var cx = cursor.X - leftOffset;
            var cy = cursor.Y - topOffset;
            const int r = 15;
            using var ellipsePen = new Pen(Color.Red, 3);
            graphics.DrawEllipse(ellipsePen, cx - r, cy - r, 2 * r, 2 * r);
            using var linePen = new Pen(Color.Red, 2);
            graphics.DrawLine(linePen, cx - r, cy, cx + r, cy);
            graphics.DrawLine(linePen, cx, cy - r, cx, cy + r);
            DrawLabel("CURSOR", cx + r, cy - r, Color.Red);
        }
        return annotated;
    }

    // ---- Scale / cap (tools/_snapshot_helpers.py) ----

    internal static double ScreenshotScale()
    {
        var value = Environment.GetEnvironmentVariable(
            "WINDOWS_MCP_SCREENSHOT_SCALE") ?? "1.0";
        if (!double.TryParse(value, NumberStyles.Float,
                CultureInfo.InvariantCulture, out var scale))
            scale = 1.0;
        if (scale is < 0.1 or > 1.0) scale = Math.Clamp(scale, 0.1, 1.0);
        return scale;
    }

    internal static (int Width, int Height)? MaxImageSize()
    {
        var value = (Environment.GetEnvironmentVariable(
            "WINDOWS_MCP_MAX_IMAGE_SIZE") ?? "").Trim().ToLowerInvariant();
        if (value.Length == 0) return (1920, 1080);
        if (value is "none" or "off" or "0") return null;
        var parts = value.Split('x');
        if (parts.Length == 2 &&
            int.TryParse(parts[0], out var w) &&
            int.TryParse(parts[1], out var h) && w > 0 && h > 0)
            return (w, h);
        return (1920, 1080);
    }

    /// <summary>
    /// Apply configured scale + image cap; returns the (possibly resized)
    /// bitmap, the applied scale and the original size. Takes ownership
    /// of <paramref name="image"/>.
    /// </summary>
    public static (Bitmap Image, double Scale, (int Width, int Height) Original)
        ApplyScale(Bitmap image)
    {
        var original = (image.Width, image.Height);
        var scale = ScreenshotScale();
        if (MaxImageSize() is { } cap)
        {
            var scaleWidth = image.Width > cap.Width
                ? (double)cap.Width / image.Width : 1.0;
            var scaleHeight = image.Height > cap.Height
                ? (double)cap.Height / image.Height : 1.0;
            scale = Math.Min(scale, Math.Min(scaleWidth, scaleHeight));
        }
        if (scale == 1.0) return (image, scale, original);
        var resized = Resize(image, scale);
        image.Dispose();
        return (resized, scale, original);
    }

    public static Bitmap Resize(Bitmap image, double scale)
    {
        var width = Math.Max(1, (int)(image.Width * scale));
        var height = Math.Max(1, (int)(image.Height * scale));
        var resized = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var graphics = Graphics.FromImage(resized);
        graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        graphics.DrawImage(image, 0, 0, width, height);
        return resized;
    }

    public static byte[] ToPng(Bitmap image)
    {
        using var stream = new MemoryStream();
        image.Save(stream, ImageFormat.Png);
        return stream.ToArray();
    }

    // ---- save_path (desktop/screenshot_file.py) ----

    public static string SaveScreenshot(byte[]? bytes, string savePath)
    {
        if (bytes == null || bytes.Length == 0)
            throw new ArgumentException(
                "No screenshot was captured, so nothing could be saved.");
        var raw = savePath.Trim();
        if (raw.Length == 0)
            throw new ArgumentException("save_path must not be empty.");
        var expanded = Environment.ExpandEnvironmentVariables(raw);
        if (expanded == "~" ||
            expanded.StartsWith("~/") || expanded.StartsWith("~\\"))
        {
            var home = Environment.GetFolderPath(
                Environment.SpecialFolder.UserProfile);
            expanded = expanded.Length == 1
                ? home
                : Path.Combine(home, expanded[2..]);
        }
        if (!Path.IsPathFullyQualified(expanded))
            throw new ArgumentException(
                $"save_path must be an absolute path, got '{savePath}'.");
        var path = expanded;
        if (Directory.Exists(path) || raw.EndsWith('/') || raw.EndsWith('\\'))
        {
            var stamp = DateTime.Now.ToString(
                "yyyyMMdd-HHmmss-ffffff", CultureInfo.InvariantCulture);
            path = Path.Combine(path, $"screenshot-{stamp}.png");
        }
        else if (!path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
        {
            path += ".png";
        }
        var parent = Path.GetDirectoryName(path);
        if (parent != null) Directory.CreateDirectory(parent);
        try
        {
            using var stream = new FileStream(
                path, FileMode.CreateNew, FileAccess.Write);
            stream.Write(bytes, 0, bytes.Length);
        }
        catch (IOException) when (File.Exists(path))
        {
            throw new IOException($"[Errno 17] File exists: '{path}'");
        }
        return Path.GetFullPath(path);
    }

    // ---- Legacy capture kept for existing callers ----

    public static (byte[] Png, Rectangle Area) Capture(
        int? display, Rectangle? region, IntPtr? window)
    {
        Rectangle area;
        Bitmap bitmap;
        if (window is { } hwnd && hwnd != IntPtr.Zero)
        {
            Win32.GetWindowRect(hwnd, out var r);
            area = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
            bitmap = WindowCapture.PrintWindowBitmap(hwnd);
        }
        else if (region is { } reg)
        {
            area = reg;
            bitmap = CaptureBitmap(area).Image;
        }
        else if (display is { } d)
        {
            var displays = DisplayInfo.Displays();
            var found = displays.FirstOrDefault(x => x.Index == d)
                        ?? throw new ArgumentException(
                            $"Invalid display index {d}. Available displays: " +
                            string.Join(",", displays.Select(x => x.Index)));
            area = Rectangle.FromLTRB(
                found.Left, found.Top, found.Right, found.Bottom);
            bitmap = CaptureBitmap(area).Image;
        }
        else
        {
            area = Win32.VirtualScreenRect();
            bitmap = CaptureBitmap(null).Image;
        }
        using (bitmap) return (ToPng(bitmap), area);
    }
}

using System.Drawing;
using System.Drawing.Imaging;

namespace WindowsMcpCs.Desktop;

internal sealed class WindowCaptureError(string message) : Exception(message);

/// <summary>
/// Capture one top-level window via PrintWindow (desktop/window_capture.py),
/// even while other windows cover it. A minimized window errors unless
/// restore_minimized explicitly restores it first.
/// </summary>
internal static class WindowCapture
{
    internal sealed record Info(
        long Hwnd, string Title, uint Pid, string ProcessName, bool Minimized);

    internal static string PyRepr(string value)
    {
        var escaped = value
            .Replace("\\", "\\\\")
            .Replace("'", "\\'")
            .Replace("\n", "\\n")
            .Replace("\r", "\\r")
            .Replace("\t", "\\t");
        return $"'{escaped}'";
    }

    private static Info Describe(IntPtr hwnd)
    {
        var pid = Win32.WindowPid(hwnd);
        return new Info(
            hwnd.ToInt64(), Win32.WindowTitle(hwnd), pid,
            Win32.ProcessNameForPid(pid), Win32.IsIconic(hwnd));
    }

    private static bool Matches(
        Info info, string? title, string? processName, long? pid)
    {
        if (!string.IsNullOrEmpty(title) &&
            !info.Title.Contains(title, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrEmpty(processName))
        {
            var wanted = processName.ToLowerInvariant();
            var actual = info.ProcessName.ToLowerInvariant();
            if (wanted != actual &&
                StripExe(wanted) != StripExe(actual))
                return false;
        }
        if (pid is { } p && info.Pid != p) return false;
        return true;

        static string StripExe(string name) =>
            name.EndsWith(".exe") ? name[..^4] : name;
    }

    internal static Info Resolve(
        long? hwnd, string? title, string? processName, long? pid)
    {
        if (hwnd is { } handle)
        {
            var ptr = new IntPtr(handle);
            if (!Win32.IsWindow(ptr))
                throw new WindowCaptureError(
                    $"No window with hwnd={handle} exists.");
            var info = Describe(ptr);
            if (!Matches(info, title, processName, pid))
                throw new WindowCaptureError(
                    $"Window hwnd={handle} ({PyRepr(info.Title)}, pid={info.Pid}, " +
                    $"process={PyRepr(info.ProcessName)}) does not match the other selectors.");
            return info;
        }

        var candidates = new List<Info>();
        Win32.EnumWindows((window, _) =>
        {
            if (Win32.IsWindowVisible(window) &&
                Win32.GetWindowTextLength(window) > 0)
            {
                var info = Describe(window);
                if (Matches(info, title, processName, pid))
                    candidates.Add(info);
            }
            return true;
        }, IntPtr.Zero);

        var selectorParts = new List<string>();
        if (title != null) selectorParts.Add($"window_title={PyRepr(title)}");
        if (processName != null)
            selectorParts.Add($"process_name={PyRepr(processName)}");
        if (pid != null) selectorParts.Add($"pid={pid}");
        var selector = string.Join(", ", selectorParts);
        if (candidates.Count == 0)
            throw new WindowCaptureError(
                $"No visible top-level window matches {selector}.");
        if (candidates.Count > 1)
        {
            var listing = string.Join("; ", candidates.Take(10).Select(c =>
                $"hwnd={c.Hwnd} pid={c.Pid} process={PyRepr(c.ProcessName)} " +
                $"title={PyRepr(c.Title)}"));
            throw new WindowCaptureError(
                $"{candidates.Count} windows match {selector}; narrow it down with " +
                $"window_hwnd or pid. Candidates: {listing}");
        }
        return candidates[0];
    }

    internal static Bitmap PrintWindowBitmap(IntPtr hwnd)
    {
        if (!Win32.GetWindowRect(hwnd, out var rect))
            throw new WindowCaptureError(
                $"GetWindowRect failed for hwnd={hwnd.ToInt64()}.");
        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0)
            throw new WindowCaptureError(
                $"Window hwnd={hwnd.ToInt64()} has no capturable size ({width}x{height}).");
        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        try
        {
            using var graphics = Graphics.FromImage(bitmap);
            var hdc = graphics.GetHdc();
            try
            {
                // PW_RENDERFULLCONTENT first, plain PrintWindow as fallback.
                var ok = Win32.PrintWindow(hwnd, hdc, 0x00000002);
                if (!ok) ok = Win32.PrintWindow(hwnd, hdc, 0);
                if (!ok)
                    throw new WindowCaptureError(
                        $"PrintWindow failed for hwnd={hwnd.ToInt64()}; the app may block " +
                        "window capture (some GPU/DRM surfaces do).");
            }
            finally { graphics.ReleaseHdc(hdc); }
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    internal static (Bitmap Image, Info Info, bool Restored) Capture(
        long? hwnd, string? title, string? processName, long? pid,
        bool restoreMinimized)
    {
        var info = Resolve(hwnd, title, processName, pid);
        var restored = false;
        if (info.Minimized)
        {
            if (!restoreMinimized)
                throw new WindowCaptureError(
                    $"Window is minimized and cannot be captured: hwnd={info.Hwnd} " +
                    $"pid={info.Pid} process={PyRepr(info.ProcessName)} " +
                    $"title={PyRepr(info.Title)}. " +
                    "Pass restore_minimized=true to explicitly restore it first " +
                    "(it will stay restored), or restore it yourself and retry.");
            Win32.ShowWindow(new IntPtr(info.Hwnd), Win32.SwRestore);
            restored = true;
            for (var i = 0; i < 50; i++)
            {
                if (!Win32.IsIconic(new IntPtr(info.Hwnd))) break;
                Thread.Sleep(20);
            }
            Thread.Sleep(150);
            info = Describe(new IntPtr(info.Hwnd));
            if (info.Minimized)
                throw new WindowCaptureError(
                    $"Window hwnd={info.Hwnd} stayed minimized after restore attempt.");
        }
        return (PrintWindowBitmap(new IntPtr(info.Hwnd)), info, restored);
    }
}

using System.Runtime.InteropServices;
using System.Text;

namespace WindowsMcpCs.Desktop;

internal static class Win32
{
    [StructLayout(LayoutKind.Sequential)]
    public struct Point { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    public struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] public static extern bool GetCursorPos(out Point p);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, IntPtr extra);
    [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, IntPtr extra);
    [DllImport("user32.dll")] public static extern short VkKeyScan(char ch);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out Rect r);
    [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr hwnd, int x, int y, int w, int h, bool repaint);
    [DllImport("user32.dll")] public static extern int GetWindowText(IntPtr hwnd, StringBuilder sb, int max);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] public static extern uint GetDoubleClickTime();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr SendMessage(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);

    public delegate bool EnumProc(IntPtr hwnd, IntPtr l);

    public const uint MouseLeftDown = 0x0002, MouseLeftUp = 0x0004,
        MouseRightDown = 0x0008, MouseRightUp = 0x0010,
        MouseMiddleDown = 0x0020, MouseMiddleUp = 0x0040,
        MouseWheel = 0x0800, MouseHWheel = 0x1000;
    public const uint KeyUp = 0x0002;
    public const int SwRestore = 9, SwShow = 5;

    public static string WindowTitle(IntPtr hwnd)
    {
        var sb = new StringBuilder(512);
        GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    public sealed record WindowInfo(IntPtr Hwnd, string Title, uint Pid, Rect Bounds);

    public static List<WindowInfo> VisibleWindows()
    {
        var list = new List<WindowInfo>();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            var title = WindowTitle(hwnd);
            if (title.Length == 0) return true;
            GetWindowThreadProcessId(hwnd, out var pid);
            GetWindowRect(hwnd, out var r);
            list.Add(new WindowInfo(hwnd, title, pid, r));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static void ClickAt(int x, int y, string button, int clicks)
    {
        SetCursorPos(x, y);
        var (down, up) = button switch
        {
            "right" => (MouseRightDown, MouseRightUp),
            "middle" => (MouseMiddleDown, MouseMiddleUp),
            _ => (MouseLeftDown, MouseLeftUp),
        };
        for (var i = 0; i < Math.Max(1, clicks); i++)
        {
            mouse_event(down, 0, 0, 0, IntPtr.Zero);
            Thread.Sleep(50);
            mouse_event(up, 0, 0, 0, IntPtr.Zero);
            if (i + 1 < clicks) Thread.Sleep((int)Math.Min(GetDoubleClickTime() / 2, 250));
        }
    }

    public static void Key(byte vk, bool down) =>
        keybd_event(vk, 0, down ? 0u : KeyUp, IntPtr.Zero);

    public static void Tap(byte vk) { Key(vk, true); Thread.Sleep(20); Key(vk, false); }

    public static readonly Dictionary<string, byte> KeyNames =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["ctrl"] = 0x11, ["control"] = 0x11, ["alt"] = 0x12, ["shift"] = 0x10,
            ["win"] = 0x5B, ["windows"] = 0x5B, ["enter"] = 0x0D, ["return"] = 0x0D,
            ["esc"] = 0x1B, ["escape"] = 0x1B, ["tab"] = 0x09, ["space"] = 0x20,
            ["backspace"] = 0x08, ["delete"] = 0x2E, ["del"] = 0x2E,
            ["home"] = 0x24, ["end"] = 0x23, ["pageup"] = 0x21, ["pagedown"] = 0x22,
            ["up"] = 0x26, ["down"] = 0x28, ["left"] = 0x25, ["right"] = 0x27,
            ["insert"] = 0x2D, ["capslock"] = 0x14,
            ["f1"] = 0x70, ["f2"] = 0x71, ["f3"] = 0x72, ["f4"] = 0x73,
            ["f5"] = 0x74, ["f6"] = 0x75, ["f7"] = 0x76, ["f8"] = 0x77,
            ["f9"] = 0x78, ["f10"] = 0x79, ["f11"] = 0x7A, ["f12"] = 0x7B,
        };

    public static byte VkFor(string name)
    {
        if (KeyNames.TryGetValue(name, out var vk)) return vk;
        if (name.Length == 1)
        {
            var scan = VkKeyScan(name[0]);
            if (scan != -1) return (byte)(scan & 0xFF);
        }
        throw new ArgumentException($"unknown key: {name}");
    }

    public static void Shortcut(string shortcut)
    {
        var parts = shortcut.Split('+', StringSplitOptions.TrimEntries |
                                         StringSplitOptions.RemoveEmptyEntries);
        var vks = parts.Select(VkFor).ToList();
        foreach (var vk in vks) { Key(vk, true); Thread.Sleep(20); }
        for (var i = vks.Count - 1; i >= 0; i--) { Key(vks[i], false); Thread.Sleep(20); }
    }

    /// <summary>Types text via clipboard paste for Unicode safety, restoring prior text.</summary>
    public static void TypeText(string text)
    {
        string? prior = null;
        RunSta(() => { if (Clipboard.ContainsText()) prior = Clipboard.GetText(); });
        RunSta(() => Clipboard.SetText(text));
        Shortcut("ctrl+v");
        Thread.Sleep(60);
        if (prior != null) RunSta(() => Clipboard.SetText(prior));
    }

    public static T RunSta<T>(Func<T> func)
    {
        T result = default!;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { result = func(); } catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error != null) throw error;
        return result;
    }

    public static void RunSta(Action action) => RunSta<object?>(() => { action(); return null; });
}

using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace WindowsMcpCs.Desktop;

/// <summary>
/// Win32 surface for the desktop/input tools, ported from
/// py/src/windows_mcp/uia/core.py + desktop/service.py helpers.
/// Input injection mirrors the Python paths: mouse_event absolute events
/// for clicks/wheel, keybd_event for SendKeys, SendInput for Shortcut.
/// </summary>
internal static class Win32
{
    [StructLayout(LayoutKind.Sequential)]
    public struct Point { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    public struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct MonitorInfoEx
    {
        public uint CbSize;
        public Rect RcMonitor;
        public Rect RcWork;
        public uint DwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string SzDevice;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DisplayDevice
    {
        public uint Cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx, Dy;
        public uint MouseData, DwFlags, Time;
        public IntPtr DwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeybdInput
    {
        public ushort WVk, WScan;
        public uint DwFlags, Time;
        public IntPtr DwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HardwareInput
    {
        public uint UMsg;
        public ushort WParamL, WParamH;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mi;
        [FieldOffset(0)] public KeybdInput Ki;
        [FieldOffset(0)] public HardwareInput Hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion Union;
    }

    public delegate bool EnumProc(IntPtr hwnd, IntPtr l);
    public delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref Rect rect, IntPtr data);

    [DllImport("user32.dll")] public static extern bool GetCursorPos(out Point p);
    [DllImport("user32.dll", EntryPoint = "SetCursorPos", SetLastError = true)]
    private static extern bool SetCursorPosNative(int x, int y);
    // Kept for existing callers; new code uses SetCursorPosOrThrow.
    public static bool SetCursorPos(int x, int y) => SetCursorPosNative(x, y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, IntPtr extra);
    [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, IntPtr extra);
    [DllImport("user32.dll")] public static extern short VkKeyScan(char ch);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern short VkKeyScanW(char ch);
    [DllImport("user32.dll")] public static extern uint MapVirtualKey(uint code, uint mapType);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool BringWindowToTop(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool IsZoomed(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool IsWindowEnabled(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out Rect r);
    [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr hwnd, int x, int y, int w, int h, bool repaint);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowText(IntPtr hwnd, StringBuilder sb, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowTextLength(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetClassName(IntPtr hwnd, StringBuilder sb, int max);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] public static extern uint GetDoubleClickTime();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr SendMessage(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr SendMessage(IntPtr hwnd, uint msg, IntPtr w, StringBuilder l);
    [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(Point p);
    [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr FindWindow(string? className, string? windowName);
    [DllImport("user32.dll")] public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);
    [DllImport("user32.dll")] public static extern bool AllowSetForegroundWindow(int pid);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] public static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, ref Input input, int size);
    [DllImport("user32.dll")] public static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc cb, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfoEx info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool EnumDisplayDevices(string? device, uint index, ref DisplayDevice deviceInfo, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool EnumDisplaySettings(string? device, int mode, byte[] devMode);
    [DllImport("user32.dll")] public static extern uint GetDpiForSystem();
    [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
    [DllImport("gdi32.dll")] public static extern int GetDeviceCaps(IntPtr hdc, int index);
    [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);
    [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr hdc);
    [DllImport("shcore.dll")] public static extern int GetDpiForMonitor(IntPtr hMonitor, int dpiType, out uint dpiX, out uint dpiY);
    [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern void SetLastError(uint error);
    [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder name, ref uint size);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid folderId, uint flags, IntPtr token, out IntPtr path);
    [DllImport("dwmapi.dll")] private static extern int DwmFlush();

    // Clipboard (uia/core.py Get/SetClipboardText + snapshot).
    [DllImport("user32.dll")] private static extern bool OpenClipboard(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern uint EnumClipboardFormats(uint format);
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardData(uint format);
    [DllImport("user32.dll")] private static extern IntPtr SetClipboardData(uint format, IntPtr data);
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormat(string name);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr mem);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr mem);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr mem);
    [DllImport("kernel32.dll")] private static extern UIntPtr GlobalSize(IntPtr mem);

    public const uint MouseMove = 0x0001, MouseLeftDown = 0x0002, MouseLeftUp = 0x0004,
        MouseRightDown = 0x0008, MouseRightUp = 0x0010,
        MouseMiddleDown = 0x0020, MouseMiddleUp = 0x0040,
        MouseWheel = 0x0800, MouseHWheel = 0x1000,
        MouseAbsolute = 0x8000, MouseVirtualDesk = 0x4000;
    public const uint KeyExtended = 0x0001, KeyUpFlag = 0x0002, KeyUnicode = 0x0004;
    // Legacy alias used by older code in this project.
    public const uint KeyUp = KeyUpFlag;
    public const int SwRestore = 9, SwShow = 5;
    public const uint GaRoot = 2, GwEnabledPopup = 6;
    public const int GwlStyle = -16;

    public static string WindowTitle(IntPtr hwnd)
    {
        var length = GetWindowTextLength(hwnd);
        if (length <= 0) return "";
        var sb = new StringBuilder(length + 1);
        GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    public static string WindowClass(IntPtr hwnd)
    {
        var sb = new StringBuilder(256);
        GetClassName(hwnd, sb, sb.Capacity);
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

    public static uint WindowPid(IntPtr hwnd)
    {
        try
        {
            GetWindowThreadProcessId(hwnd, out var pid);
            return pid;
        }
        catch { return 0; }
    }

    /// <summary>Executable basename (with .exe) owning a pid, "" when unknown.</summary>
    public static string ProcessNameForPid(uint pid)
    {
        if (pid == 0) return "";
        var handle = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (handle == IntPtr.Zero) return "";
        try
        {
            var size = 32768u;
            var sb = new StringBuilder((int)size);
            return QueryFullProcessImageName(handle, 0, sb, ref size)
                ? Path.GetFileName(sb.ToString())
                : "";
        }
        finally { CloseHandle(handle); }
    }

    public static string WindowProcessName(IntPtr hwnd) =>
        ProcessNameForPid(WindowPid(hwnd));

    public static Rectangle VirtualScreenRect() => new(
        GetSystemMetrics(76), GetSystemMetrics(77),
        GetSystemMetrics(78), GetSystemMetrics(79));

    public static void ValidateScreenPoint(int x, int y)
    {
        var screen = VirtualScreenRect();
        var right = screen.Left + screen.Width - 1;
        var bottom = screen.Top + screen.Height - 1;
        if (x < screen.Left || x > right || y < screen.Top || y > bottom)
            throw new ArgumentException(
                $"Coordinates ({x},{y}) are outside the desktop bounds " +
                $"x={screen.Left}..{right}, y={screen.Top}..{bottom}");
    }

    public static (int X, int Y) CursorPos()
    {
        GetCursorPos(out var p);
        return (p.X, p.Y);
    }

    public static void SetCursorPosOrThrow(int x, int y)
    {
        SetLastError(0);
        if (!SetCursorPosNative(x, y))
        {
            var error = Marshal.GetLastWin32Error();
            var message =
                $"SetCursorPos({x}, {y}) failed. Check access to the input desktop " +
                "and whether the foreground application is elevated.";
            if (error != 0)
                throw new System.ComponentModel.Win32Exception(error, message);
            throw new IOException(message + " Windows did not provide an error code.");
        }
    }

    public static void AbsoluteMouseEvent(uint buttonFlag, int x, int y)
    {
        var screen = VirtualScreenRect();
        var nx = (uint)Math.Round((x - screen.Left) * 65535.0 / Math.Max(screen.Width - 1, 1));
        var ny = (uint)Math.Round((y - screen.Top) * 65535.0 / Math.Max(screen.Height - 1, 1));
        mouse_event(buttonFlag | MouseMove | MouseAbsolute | MouseVirtualDesk,
            nx, ny, 0, IntPtr.Zero);
    }

    private static (uint Down, uint Up) ButtonFlags(string button) => button switch
    {
        "right" => (MouseRightDown, MouseRightUp),
        "middle" => (MouseMiddleDown, MouseMiddleUp),
        _ => (MouseLeftDown, MouseLeftUp),
    };

    /// <summary>One click like uia.Click/RightClick/MiddleClick (50ms press).</summary>
    public static void ClickOnce(int x, int y, string button, int waitMs = 0)
    {
        SetCursorPosOrThrow(x, y);
        var (down, up) = ButtonFlags(button);
        AbsoluteMouseEvent(down, x, y);
        Thread.Sleep(50);
        AbsoluteMouseEvent(up, x, y);
        if (waitMs > 0) Thread.Sleep(waitMs);
    }

    public static void ClickAt(int x, int y, string button, int clicks)
    {
        for (var i = 0; i < Math.Max(1, clicks); i++)
            ClickOnce(x, y, button);
    }

    public static void PressMouse(int x, int y, int waitMs = 50)
    {
        SetCursorPosOrThrow(x, y);
        AbsoluteMouseEvent(MouseLeftDown, x, y);
        if (waitMs > 0) Thread.Sleep(waitMs);
    }

    public static void ReleaseMouse(int waitMs = 50)
    {
        var (x, y) = CursorPos();
        AbsoluteMouseEvent(MouseLeftUp, x, y);
        if (waitMs > 0) Thread.Sleep(waitMs);
    }

    /// <summary>One wheel notch (120) like uia.WheelUp/WheelDown(1).</summary>
    public static void WheelOnce(bool up)
    {
        mouse_event(MouseWheel, 0, 0, up ? 120u : unchecked((uint)-120), IntPtr.Zero);
        Thread.Sleep(50);
    }

    public static string ModalDialogWarning(int x, int y)
    {
        try
        {
            var root = GetAncestor(WindowFromPoint(new Point { X = x, Y = y }), GaRoot);
            if (root == IntPtr.Zero || IsWindowEnabled(root)) return "";
            var popup = GetWindow(root, GwEnabledPopup);
            var title = popup != root ? WindowTitle(popup) : "";
            var dialog = title.Length > 0
                ? $"the modal dialog '{title}'"
                : "an open modal dialog";
            return $"Warning: the window there is disabled by {dialog}, so the click went nowhere.";
        }
        catch { return ""; }
    }

    public static string? BlockingPopup(int x, int y)
    {
        try
        {
            var root = GetAncestor(WindowFromPoint(new Point { X = x, Y = y }), GaRoot);
            if (root == IntPtr.Zero || IsWindowEnabled(root)) return null;
            var popup = GetWindow(root, GwEnabledPopup);
            if (popup == IntPtr.Zero || popup == root) return null;
            var title = WindowTitle(popup);
            return title.Length > 0
                ? $"the modal dialog '{title}'"
                : "an open modal dialog";
        }
        catch { return null; }
    }

    public static void RefuseIfBlocked(int x, int y)
    {
        var popup = BlockingPopup(x, y);
        if (popup != null)
            throw new InvalidOperationException(
                $"The window at ({x},{y}) is disabled by {popup}. Nothing was typed; " +
                "target the dialog instead.");
    }

    public static void DwmFlushSafe()
    {
        try { DwmFlush(); } catch { /* best effort */ }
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

    public static void RunSta(Action action) =>
        RunSta<object?>(() => { action(); return null; });

    // ---- Keyboard: key tables from uia/enums.py ----

    public static readonly Dictionary<string, int> SpecialKeyNames =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["LBUTTON"] = 0x01, ["RBUTTON"] = 0x02, ["CANCEL"] = 0x03,
            ["MBUTTON"] = 0x04, ["XBUTTON1"] = 0x05, ["XBUTTON2"] = 0x06,
            ["BACK"] = 0x08, ["TAB"] = 0x09, ["CLEAR"] = 0x0C,
            ["RETURN"] = 0x0D, ["ENTER"] = 0x0D, ["SHIFT"] = 0x10,
            ["CTRL"] = 0x11, ["CONTROL"] = 0x11, ["ALT"] = 0x12,
            ["PAUSE"] = 0x13, ["CAPITAL"] = 0x14, ["KANA"] = 0x15,
            ["HANGUEL"] = 0x15, ["HANGUL"] = 0x15, ["JUNJA"] = 0x17,
            ["FINAL"] = 0x18, ["HANJA"] = 0x19, ["KANJI"] = 0x19,
            ["ESC"] = 0x1B, ["ESCAPE"] = 0x1B, ["CONVERT"] = 0x1C,
            ["NONCONVERT"] = 0x1D, ["ACCEPT"] = 0x1E, ["MODECHANGE"] = 0x1F,
            ["SPACE"] = 0x20, ["PRIOR"] = 0x21, ["PAGEUP"] = 0x21,
            ["NEXT"] = 0x22, ["PAGEDOWN"] = 0x22, ["END"] = 0x23,
            ["HOME"] = 0x24, ["LEFT"] = 0x25, ["UP"] = 0x26,
            ["RIGHT"] = 0x27, ["DOWN"] = 0x28, ["SELECT"] = 0x29,
            ["PRINT"] = 0x2A, ["EXECUTE"] = 0x2B, ["SNAPSHOT"] = 0x2C,
            ["PRINTSCREEN"] = 0x2C, ["INSERT"] = 0x2D, ["INS"] = 0x2D,
            ["DELETE"] = 0x2E, ["DEL"] = 0x2E, ["HELP"] = 0x2F,
            ["WIN"] = 0x5B, ["LWIN"] = 0x5B, ["RWIN"] = 0x5C,
            ["APPS"] = 0x5D, ["SLEEP"] = 0x5F,
            ["NUMPAD0"] = 0x60, ["NUMPAD1"] = 0x61, ["NUMPAD2"] = 0x62,
            ["NUMPAD3"] = 0x63, ["NUMPAD4"] = 0x64, ["NUMPAD5"] = 0x65,
            ["NUMPAD6"] = 0x66, ["NUMPAD7"] = 0x67, ["NUMPAD8"] = 0x68,
            ["NUMPAD9"] = 0x69, ["MULTIPLY"] = 0x6A, ["ADD"] = 0x6B,
            ["SEPARATOR"] = 0x6C, ["SUBTRACT"] = 0x6D, ["DECIMAL"] = 0x6E,
            ["DIVIDE"] = 0x6F,
            ["F1"] = 0x70, ["F2"] = 0x71, ["F3"] = 0x72, ["F4"] = 0x73,
            ["F5"] = 0x74, ["F6"] = 0x75, ["F7"] = 0x76, ["F8"] = 0x77,
            ["F9"] = 0x78, ["F10"] = 0x79, ["F11"] = 0x7A, ["F12"] = 0x7B,
            ["F13"] = 0x7C, ["F14"] = 0x7D, ["F15"] = 0x7E, ["F16"] = 0x7F,
            ["F17"] = 0x80, ["F18"] = 0x81, ["F19"] = 0x82, ["F20"] = 0x83,
            ["F21"] = 0x84, ["F22"] = 0x85, ["F23"] = 0x86, ["F24"] = 0x87,
            ["NUMLOCK"] = 0x90, ["SCROLL"] = 0x91,
            ["LSHIFT"] = 0xA0, ["RSHIFT"] = 0xA1,
            ["LCONTROL"] = 0xA2, ["LCTRL"] = 0xA2,
            ["RCONTROL"] = 0xA3, ["RCTRL"] = 0xA3,
            ["LALT"] = 0xA4, ["RALT"] = 0xA5,
            ["BROWSER_BACK"] = 0xA6, ["BROWSER_FORWARD"] = 0xA7,
            ["BROWSER_REFRESH"] = 0xA8, ["BROWSER_STOP"] = 0xA9,
            ["BROWSER_SEARCH"] = 0xAA, ["BROWSER_FAVORITES"] = 0xAB,
            ["BROWSER_HOME"] = 0xAC, ["VOLUME_MUTE"] = 0xAD,
            ["VOLUME_DOWN"] = 0xAE, ["VOLUME_UP"] = 0xAF,
            ["MEDIA_NEXT_TRACK"] = 0xB0, ["MEDIA_PREV_TRACK"] = 0xB1,
            ["MEDIA_STOP"] = 0xB2, ["MEDIA_PLAY_PAUSE"] = 0xB3,
            ["LAUNCH_MAIL"] = 0xB4, ["LAUNCH_MEDIA_SELECT"] = 0xB5,
            ["LAUNCH_APP1"] = 0xB6, ["LAUNCH_APP2"] = 0xB7,
            ["OEM_1"] = 0xBA, ["OEM_PLUS"] = 0xBB, ["OEM_COMMA"] = 0xBC,
            ["OEM_MINUS"] = 0xBD, ["OEM_PERIOD"] = 0xBE, ["OEM_2"] = 0xBF,
            ["OEM_3"] = 0xC0, ["OEM_4"] = 0xDB, ["OEM_5"] = 0xDC,
            ["OEM_6"] = 0xDD, ["OEM_7"] = 0xDE, ["OEM_8"] = 0xDF,
            ["OEM_102"] = 0xE2, ["PROCESSKEY"] = 0xE5, ["PACKET"] = 0xE7,
            ["ATTN"] = 0xF6, ["CRSEL"] = 0xF7, ["EXSEL"] = 0xF8,
            ["EREOF"] = 0xF9, ["PLAY"] = 0xFA, ["ZOOM"] = 0xFB,
            ["NONAME"] = 0xFC, ["PA1"] = 0xFD, ["OEM_CLEAR"] = 0xFE,
        };

    public static readonly Dictionary<char, int> CharacterCodes = BuildCharacterCodes();

    private static Dictionary<char, int> BuildCharacterCodes()
    {
        var map = new Dictionary<char, int>();
        for (var c = '0'; c <= '9'; c++) map[c] = c;
        for (var c = 'a'; c <= 'z'; c++) { map[c] = char.ToUpperInvariant(c); map[char.ToUpperInvariant(c)] = char.ToUpperInvariant(c); }
        map[' '] = 0x20; map['`'] = 0xC0; map['-'] = 0xBD; map['='] = 0xBB;
        map['['] = 0xDB; map[']'] = 0xDD; map['\\'] = 0xDC; map[';'] = 0xBA;
        map['\''] = 0xDE; map[','] = 0xBC; map['.'] = 0xBE; map['/'] = 0xBF;
        return map;
    }

    // Legacy name table kept for existing callers.
    public static readonly Dictionary<string, byte> KeyNames =
        SpecialKeyNames.ToDictionary(kv => kv.Key.ToLowerInvariant(), kv => (byte)kv.Value);

    public static byte VkFor(string name)
    {
        if (SpecialKeyNames.TryGetValue(name, out var vk)) return (byte)vk;
        if (name.Length == 1 && CharacterCodes.TryGetValue(name[0], out var cvk))
            return (byte)cvk;
        throw new ArgumentException($"unknown key: {name}");
    }

    private static readonly Dictionary<int, int> ScanCodes = new()
    {
        [0xA0] = 0x02A, [0xA1] = 0x136, [0xA2] = 0x01D, [0xA3] = 0x11D,
        [0xA4] = 0x038, [0xA5] = 0x138, [0x5B] = 0x15B, [0x5C] = 0x15C,
        [0x60] = 0x52, [0x61] = 0x4F, [0x62] = 0x50, [0x63] = 0x51,
        [0x64] = 0x4B, [0x65] = 0x4C, [0x66] = 0x4D, [0x67] = 0x47,
        [0x68] = 0x48, [0x69] = 0x49, [0x6E] = 0x53, [0x90] = 0x145,
        [0x6F] = 0x135, [0x6A] = 0x037, [0x6D] = 0x04A, [0x6B] = 0x04E,
    };

    public static int VkToScan(int vk)
    {
        if (ScanCodes.TryGetValue(vk, out var scan)) return scan;
        var mapped = (int)MapVirtualKey((uint)vk, 0);
        if (mapped == 0) return 0;
        if (vk is 0x5D or 0x03 or 0x2C or 0x6F or 0x90) mapped |= 0x0100;
        return mapped;
    }

    public static void Key(byte vk, bool down) =>
        keybd_event(vk, (byte)VkToScan(vk),
            (down ? 0u : KeyUpFlag) | KeyExtended, IntPtr.Zero);

    public static void Tap(byte vk) { Key(vk, true); Key(vk, false); }

    public static void SendUnicodeChar(char ch)
    {
        // One KEYEVENTF_UNICODE pair per UTF-16 unit; Windows recombines
        // consecutive surrogate halves into the original character.
        foreach (var down in new[] { true, false })
        {
            var input = new Input
            {
                Type = 1, // INPUT_KEYBOARD
                Union = new InputUnion
                {
                    Ki = new KeybdInput
                    {
                        WVk = 0,
                        WScan = ch,
                        DwFlags = KeyUnicode | (down ? 0u : KeyUpFlag),
                    },
                },
            };
            SendInput(1, ref input, Marshal.SizeOf<Input>());
        }
    }

    /// <summary>
    /// SendKeys port (uia/core.py): braced special keys, hold-key chords
    /// ({Ctrl}v, {Ctrl}{Shift}{End}), {key N} repeats, {{} / {}} escapes,
    /// plain characters as Unicode packets. Unknown braced names raise
    /// before any input; an interrupted send releases keys it pressed.
    /// </summary>
    public static void SendKeys(string text, int intervalMs = 10, int waitMs = 0)
    {
        if (text.Length == 0) return;
        var holdKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "WIN", "LWIN", "RWIN", "SHIFT", "LSHIFT", "RSHIFT", "CTRL",
            "CONTROL", "LCTRL", "RCTRL", "LCONTROL", "ALT", "LALT", "RALT",
        };
        // (vk, flags) for key events; vk == -1 marks a Unicode char in Char.
        var keys = new List<(int Vk, uint Flags, char Char)>();
        var i = 0;
        var insertIndex = 0;
        var hold = false;
        var include = false;
        int? lastKeyValue = null;

        void InsertKey(int vk, bool isHoldName)
        {
            if (lastKeyValue == vk) insertIndex++;
            keys.Insert(insertIndex, (vk, KeyExtended, '\0'));
            keys.Insert(insertIndex + 1, (vk, KeyExtended | KeyUpFlag, '\0'));
            lastKeyValue = vk;
            if (include) insertIndex++;
            else if (isHoldName) insertIndex++;
            else hold = false;
        }

        while (true)
        {
            if (text[i] == '{')
            {
                var rindex = text.IndexOf('}', i);
                if (rindex == i + 1) rindex = text.IndexOf('}', i + 2);
                if (rindex == -1)
                    throw new ArgumentException(
                        "\"{\" or \"{}\" is not valid, use \"{{}\" for \"{\", use \"{}}\" for \"}\"");
                var keyStr = text.Substring(i + 1, rindex - i - 1);
                var key = keyStr.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (key.Length == 0)
                    throw new ArgumentException(
                        $"\"{text.Substring(i, rindex - i + 1)}\" is not valid, use \"{{Space}}\" or \" \" for \" \"");
                if ((key.Length == 2 && !key[1].All(char.IsDigit)) || key.Length > 2)
                    throw new ArgumentException(
                        $"\"{text.Substring(i, rindex - i + 1)}\" is not valid");
                var upperKey = key[0].ToUpperInvariant();
                if (!SpecialKeyNames.ContainsKey(upperKey) && key[0].Length != 1)
                    throw new ArgumentException($"Unknown key name: '{key[0]}'");
                var count = key.Length > 1 ? int.Parse(key[1]) : 1;
                for (var j = 0; j < count; j++)
                {
                    if (hold)
                    {
                        if (SpecialKeyNames.TryGetValue(upperKey, out var svk))
                            InsertKey(svk, holdKeys.Contains(upperKey));
                        else if (CharacterCodes.TryGetValue(key[0][0], out var cvk))
                            InsertKey(cvk, false);
                        else
                        {
                            keys.Insert(insertIndex, (-1, 0u, key[0][0]));
                            lastKeyValue = null;
                            if (include) insertIndex++;
                            else hold = false;
                        }
                    }
                    else if (SpecialKeyNames.TryGetValue(upperKey, out var svk))
                    {
                        keys.Add((svk, KeyExtended, '\0'));
                        keys.Add((svk, KeyExtended | KeyUpFlag, '\0'));
                        lastKeyValue = svk;
                        if (holdKeys.Contains(upperKey))
                        {
                            hold = true;
                            insertIndex = keys.Count - 1;
                        }
                    }
                    else
                    {
                        keys.Add((-1, 0u, key[0][0]));
                        lastKeyValue = null;
                    }
                }
                i = rindex + 1;
            }
            else if (text[i] == '(')
            {
                if (hold) include = true;
                else { keys.Add((-1, 0u, text[i])); lastKeyValue = null; }
                i++;
            }
            else if (text[i] == ')')
            {
                if (hold) { include = false; hold = false; }
                else { keys.Add((-1, 0u, text[i])); lastKeyValue = null; }
                i++;
            }
            else
            {
                if (hold && CharacterCodes.TryGetValue(text[i], out var cvk))
                {
                    if (include && lastKeyValue == cvk) insertIndex++;
                    keys.Insert(insertIndex, (cvk, KeyExtended, '\0'));
                    keys.Insert(insertIndex + 1, (cvk, KeyExtended | KeyUpFlag, '\0'));
                    lastKeyValue = cvk;
                    if (include) insertIndex++;
                    else hold = false;
                }
                else
                {
                    keys.Add((-1, 0u, text[i]));
                    lastKeyValue = null;
                    if (hold && !include) hold = false;
                    else if (hold) insertIndex++;
                }
                i++;
            }
            if (i >= text.Length) break;
        }

        const int hotkeyMs = 10;
        var pressed = new Dictionary<int, (int Scan, uint Flags)>();
        try
        {
            for (var k = 0; k < keys.Count; k++)
            {
                var (vk, flags, ch) = keys[k];
                if (vk < 0)
                {
                    SendUnicodeChar(ch);
                    if (intervalMs > 0) Thread.Sleep(intervalMs);
                }
                else
                {
                    var scan = VkToScan(vk);
                    if ((flags & KeyUpFlag) == 0)
                        pressed[vk] = (scan, flags | KeyUpFlag);
                    keybd_event((byte)vk, (byte)scan, flags, IntPtr.Zero);
                    if ((flags & KeyUpFlag) != 0) pressed.Remove(vk);
                    if (k + 1 == keys.Count)
                    {
                        if (intervalMs > 0) Thread.Sleep(intervalMs);
                    }
                    else if ((flags & KeyUpFlag) != 0)
                    {
                        var next = keys[k + 1];
                        var ms = next.Vk < 0 || (next.Flags & KeyUpFlag) == 0
                            ? intervalMs : hotkeyMs;
                        if (ms > 0) Thread.Sleep(ms);
                    }
                    else Thread.Sleep(hotkeyMs);
                }
            }
        }
        catch
        {
            foreach (var (vk, (scan, flags)) in pressed.Reverse())
            {
                try { keybd_event((byte)vk, (byte)scan, flags, IntPtr.Zero); }
                catch { /* attempt every release */ }
            }
            throw;
        }
        if (waitMs > 0) Thread.Sleep(waitMs);
    }

    public static string EscapeTextForSendKeys(string text)
    {
        var sb = new StringBuilder();
        foreach (var ch in text)
        {
            switch (ch)
            {
                case '{': sb.Append("{{}"); break;
                case '}': sb.Append("{}}"); break;
                case '\n': sb.Append("{Enter}"); break;
                case '\t': sb.Append("{Tab}"); break;
                case '\r': break;
                default: sb.Append(ch); break;
            }
        }
        return sb.ToString();
    }

    // ---- Shortcut (desktop/service.py _shortcut_to_vks / _send_shortcut_vk) ----

    private static readonly Dictionary<string, string> KeyAliases =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["backspace"] = "Back", ["capslock"] = "Capital",
            ["scrolllock"] = "Scroll", ["windows"] = "Win",
            ["command"] = "Win", ["option"] = "Alt",
            ["comma"] = ",", ["period"] = ".", ["dot"] = ".",
            ["minus"] = "-", ["dash"] = "-", ["hyphen"] = "-",
            ["equal"] = "=", ["equals"] = "=", ["plus"] = "=",
            ["semicolon"] = ";", ["slash"] = "/", ["backslash"] = "\\",
            ["grave"] = "`", ["backtick"] = "`",
            ["bracketleft"] = "[", ["lbracket"] = "[",
            ["bracketright"] = "]", ["rbracket"] = "]",
            ["apostrophe"] = "'", ["quote"] = "'",
        };

    private static readonly Dictionary<string, int> ModifierVks =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["ctrl"] = 0x11, ["control"] = 0x11, ["shift"] = 0x10,
            ["alt"] = 0x12, ["win"] = 0x5B, ["windows"] = 0x5B,
            ["command"] = 0x5B, ["cmd"] = 0x5B, ["meta"] = 0x5B,
            ["super"] = 0x5B,
        };

    public static readonly HashSet<int> ExtendedVks = new()
    {
        0x03, 0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28,
        0x2C, 0x2D, 0x2E, 0x5B, 0x5C, 0x5D, 0x6F, 0x90, 0xA3, 0xA5,
    };

    private static (int Vk, List<int> Implicit) CharShortcutVks(char ch)
    {
        if (CharacterCodes.TryGetValue(ch, out var vk)) return (vk, new List<int>());
        var res = VkKeyScanW(ch);
        if (res == -1)
            throw new ArgumentException(
                $"Character '{ch}' cannot be typed as a shortcut key");
        var modifiers = new List<int>();
        var state = (res >> 8) & 0x07;
        if ((state & 0x01) != 0) modifiers.Add(0x10);
        if ((state & 0x02) != 0) modifiers.Add(0x11);
        if ((state & 0x04) != 0) modifiers.Add(0x12);
        return (res & 0xFF, modifiers);
    }

    public static List<int> ShortcutVks(string shortcut)
    {
        var parts = shortcut.Split('+').Select(p => p.Trim()).ToList();
        if (shortcut.Trim().Length == 0 || parts.Any(p => p.Length == 0))
            throw new ArgumentException(
                $"Invalid shortcut '{shortcut}': empty key name. " +
                "Use names such as \"plus\", \"comma\", \"minus\" for punctuation keys.");
        var vks = new List<int>();
        foreach (var part in parts)
        {
            var key = part.ToLowerInvariant();
            if (ModifierVks.TryGetValue(key, out var mvk))
            {
                vks.Add(mvk);
                continue;
            }
            var name = KeyAliases.TryGetValue(key, out var alias) ? alias : part;
            int vk;
            if (name.Length == 1)
            {
                var (cvk, implicitMods) = CharShortcutVks(name[0]);
                vk = cvk;
                foreach (var modifier in implicitMods)
                    if (!vks.Contains(modifier)) vks.Add(modifier);
            }
            else if (!SpecialKeyNames.TryGetValue(name.ToUpperInvariant(), out vk))
            {
                throw new ArgumentException(
                    $"Invalid shortcut '{shortcut}': unknown key name '{part}'.");
            }
            vks.Add(vk);
        }
        return vks;
    }

    public static void SendShortcutVk(int vk, bool down)
    {
        var flags = (down ? 0u : KeyUpFlag) |
                    (ExtendedVks.Contains(vk) ? KeyExtended : 0u);
        var input = new Input
        {
            Type = 1,
            Union = new InputUnion
            {
                Ki = new KeybdInput
                {
                    WVk = (ushort)vk,
                    WScan = (ushort)(MapVirtualKey((uint)vk, 0) & 0xFF),
                    DwFlags = flags,
                },
            },
        };
        var inserted = SendInput(1, ref input, Marshal.SizeOf<Input>());
        if (inserted == 0)
            throw new InvalidOperationException(
                $"SendInput inserted no events for vk=0x{vk:X2} (down={(down ? "True" : "False")}); " +
                "another thread blocked the input");
    }

    public static void Shortcut(string shortcut)
    {
        var vks = ShortcutVks(shortcut);
        var held = new List<int>();
        Exception? failure = null;
        try
        {
            for (var i = 0; i < vks.Count - 1; i++)
            {
                SendShortcutVk(vks[i], true);
                held.Add(vks[i]);
                Thread.Sleep(20);
            }
            SendShortcutVk(vks[^1], true);
            Thread.Sleep(20);
            SendShortcutVk(vks[^1], false);
            Thread.Sleep(20);
        }
        catch (Exception ex) { failure = ex; }
        finally
        {
            for (var i = held.Count - 1; i >= 0; i--)
            {
                try
                {
                    SendShortcutVk(held[i], false);
                    Thread.Sleep(20);
                }
                catch (Exception ex) { failure ??= ex; }
            }
        }
        if (failure != null) throw failure;
    }

    /// <summary>Legacy helper: clipboard paste with conditional restore.</summary>
    public static void TypeText(string text)
    {
        var prior = GetClipboardSnapshot();
        SetClipboardText(text);
        Thread.Sleep(50);
        try { SendKeys("{Ctrl}v", intervalMs: 10, waitMs: 50); }
        finally
        {
            if (prior != null && GetClipboardText() == text)
                SetClipboardSnapshot(prior);
        }
    }

    // ---- Clipboard (uia/core.py) ----

    private static readonly object ClipboardLock = new();
    private const uint CfUnicodeText = 13;

    private static bool OpenClipboardRetry()
    {
        var deadline = DateTime.UtcNow.AddSeconds(0.2);
        while (DateTime.UtcNow < deadline)
        {
            if (OpenClipboard(IntPtr.Zero)) return true;
            Thread.Sleep(5);
        }
        return false;
    }

    public static string GetClipboardText()
    {
        lock (ClipboardLock)
        {
            if (!OpenClipboardRetry()) return "";
            try
            {
                if (!IsClipboardFormatAvailable(CfUnicodeText)) return "";
                var data = GetClipboardData(CfUnicodeText);
                if (data == IntPtr.Zero) return "";
                var ptr = GlobalLock(data);
                if (ptr == IntPtr.Zero) return "";
                try { return Marshal.PtrToStringUni(ptr) ?? ""; }
                finally { GlobalUnlock(data); }
            }
            finally { CloseClipboard(); }
        }
    }

    public static bool SetClipboardText(string text)
    {
        lock (ClipboardLock)
        {
            if (!OpenClipboardRetry()) return false;
            try
            {
                EmptyClipboard();
                var bytes = Encoding.Unicode.GetBytes(text + "\0");
                var mem = GlobalAlloc(0x2, (UIntPtr)bytes.Length);
                if (mem == IntPtr.Zero) return false;
                var ptr = GlobalLock(mem);
                if (ptr == IntPtr.Zero) { GlobalFree(mem); return false; }
                Marshal.Copy(bytes, 0, ptr, bytes.Length);
                GlobalUnlock(mem);
                if (SetClipboardData(CfUnicodeText, mem) == IntPtr.Zero)
                {
                    GlobalFree(mem);
                    return false;
                }
                return true;
            }
            finally { CloseClipboard(); }
        }
    }

    private static readonly HashSet<uint> ClipboardHandleFormats =
        new() { 2, 3, 9, 14, 0x80, 0x82, 0x83, 0x8E };
    private static HashSet<uint>? _oleFormats;

    private static HashSet<uint> OleFormats =>
        _oleFormats ??= new HashSet<uint>
        {
            RegisterClipboardFormat("DataObject"),
            RegisterClipboardFormat("Ole Private Data"),
        };

    /// <summary>Every global-memory clipboard format, or null if unopenable.</summary>
    public static List<(uint Format, byte[] Data)>? GetClipboardSnapshot()
    {
        lock (ClipboardLock)
        {
            if (!OpenClipboardRetry()) return null;
            try
            {
                var snapshot = new List<(uint, byte[])>();
                uint format = 0;
                while ((format = EnumClipboardFormats(format)) != 0)
                {
                    if (ClipboardHandleFormats.Contains(format) ||
                        (format >= 0x200 && format < 0x400) ||
                        OleFormats.Contains(format))
                        continue;
                    var data = GetClipboardData(format);
                    if (data == IntPtr.Zero) continue;
                    var size = (long)GlobalSize(data);
                    var ptr = GlobalLock(data);
                    if (ptr == IntPtr.Zero) continue;
                    try
                    {
                        var bytes = new byte[size];
                        if (size > 0) Marshal.Copy(ptr, bytes, 0, (int)size);
                        snapshot.Add((format, bytes));
                    }
                    finally { GlobalUnlock(data); }
                }
                return snapshot;
            }
            finally { CloseClipboard(); }
        }
    }

    public static bool SetClipboardSnapshot(List<(uint Format, byte[] Data)> snapshot)
    {
        lock (ClipboardLock)
        {
            if (!OpenClipboardRetry()) return false;
            try
            {
                EmptyClipboard();
                var ok = true;
                foreach (var (format, data) in snapshot)
                {
                    var mem = GlobalAlloc(0x2, (UIntPtr)Math.Max(data.Length, 1));
                    var ptr = mem == IntPtr.Zero ? IntPtr.Zero : GlobalLock(mem);
                    if (ptr == IntPtr.Zero)
                    {
                        if (mem != IntPtr.Zero) GlobalFree(mem);
                        ok = false;
                        continue;
                    }
                    if (data.Length > 0) Marshal.Copy(data, 0, ptr, data.Length);
                    GlobalUnlock(mem);
                    if (SetClipboardData(format, mem) == IntPtr.Zero)
                    {
                        GlobalFree(mem);
                        ok = false;
                    }
                }
                return ok;
            }
            finally { CloseClipboard(); }
        }
    }

    // ---- Window activation / virtual desktops / misc helpers ----

    public static void BringWindowToTopEx(IntPtr target)
    {
        if (!IsWindow(target)) throw new ArgumentException("Invalid window handle");
        try
        {
            if (IsIconic(target)) ShowWindow(target, SwRestore);
            var foreground = GetForegroundWindow();
            if (!IsWindow(foreground))
            {
                SetForegroundWindow(target);
                BringWindowToTop(target);
                return;
            }
            var foregroundThread = GetWindowThreadProcessId(foreground, out _);
            var targetThread = GetWindowThreadProcessId(target, out _);
            var currentTid = GetCurrentThreadId();
            if (foregroundThread == 0 || targetThread == 0 ||
                foregroundThread == targetThread)
            {
                SetForegroundWindow(target);
                BringWindowToTop(target);
                return;
            }
            AllowSetForegroundWindow(-1);
            var attached = new List<uint>();
            try
            {
                foreach (var thread in new[] { foregroundThread, targetThread })
                {
                    if (thread != 0 && thread != currentTid)
                    {
                        try
                        {
                            if (AttachThreadInput(currentTid, thread, true))
                                attached.Add(thread);
                        }
                        catch { /* elevated process: still try below */ }
                    }
                }
                SetForegroundWindow(target);
                BringWindowToTop(target);
                SetWindowPos(target, IntPtr.Zero, 0, 0, 0, 0,
                    0x0002 | 0x0001 | 0x0040); // NOMOVE|NOSIZE|SHOWWINDOW, HWND_TOP
            }
            finally
            {
                for (var i = attached.Count - 1; i >= 0; i--)
                    AttachThreadInput(currentTid, attached[i], false);
            }
        }
        catch (ArgumentException) { throw; }
        catch { /* py logs and continues */ }
    }

    [ComImport]
    [Guid("a5cd92ff-29be-454c-8d04-d82879fb3f1b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IVirtualDesktopManager
    {
        [PreserveSig] int IsWindowOnCurrentVirtualDesktop(IntPtr topLevelWindow, out bool onCurrentDesktop);
        [PreserveSig] int GetWindowDesktopId(IntPtr topLevelWindow, out Guid desktopId);
        [PreserveSig] int MoveWindowToDesktop(IntPtr topLevelWindow, ref Guid desktopId);
    }

    private static readonly ThreadLocal<IVirtualDesktopManager?> VdmManager = new(() =>
    {
        try
        {
            var type = Type.GetTypeFromCLSID(
                new Guid("aa509086-5ca9-4c25-8f95-589d3c07b48a"));
            return type == null
                ? null
                : Activator.CreateInstance(type) as IVirtualDesktopManager;
        }
        catch { return null; }
    });

    public static bool IsWindowOnCurrentDesktop(IntPtr hwnd)
    {
        try
        {
            var manager = VdmManager.Value;
            if (manager == null) return true;
            return manager.IsWindowOnCurrentVirtualDesktop(hwnd, out var on) != 0 || on;
        }
        catch { return true; }
    }

    /// <summary>
    /// Virtual desktops from the Explorer registry state (names under
    /// Desktops\{guid}\Name, order in VirtualDesktopIDs). Falls back to a
    /// single "Default Desktop" like the Python manager does when the
    /// internal interface is unavailable.
    /// </summary>
    public static (string Current, List<string> All) VirtualDesktops()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\VirtualDesktops");
            if (key?.GetValue("VirtualDesktopIDs") is byte[] ids && ids.Length >= 16)
            {
                var names = new List<string>();
                var guids = new List<Guid>();
                for (var i = 0; i + 16 <= ids.Length; i += 16)
                {
                    var guid = new Guid(ids.AsSpan(i, 16));
                    guids.Add(guid);
                    names.Add(DesktopName(key, guid) ?? $"Desktop {names.Count + 1}");
                }
                var current = names[0];
                if (key.GetValue("CurrentVirtualDesktop") is byte[] cur && cur.Length >= 16)
                {
                    var index = guids.IndexOf(new Guid(cur.AsSpan(0, 16)));
                    if (index >= 0) current = names[index];
                }
                if (names.Count > 0) return (current, names);
            }
        }
        catch { /* fall through */ }
        return ("Default Desktop", new List<string> { "Default Desktop" });
    }

    private static string? DesktopName(Microsoft.Win32.RegistryKey root, Guid guid)
    {
        foreach (var form in new[]
                 {
                     "{" + guid.ToString().ToUpperInvariant() + "}",
                     "{" + guid + "}",
                 })
        {
            using var sub = root.OpenSubKey(@"Desktops\" + form);
            if (sub?.GetValue("Name") is string name && name.Length > 0)
                return name;
        }
        return null;
    }

    private static readonly Regex KnownFolderRe =
        new(@"^\{([0-9A-Fa-f-]{36})\}(?:\\(.*))?$", RegexOptions.Compiled);

    public static string ResolveKnownFolderGuidPath(string pathText)
    {
        var match = KnownFolderRe.Match(pathText);
        if (!match.Success) return pathText;
        try
        {
            var folderId = new Guid(match.Groups[1].Value);
            if (SHGetKnownFolderPath(ref folderId, 0, IntPtr.Zero, out var pathPtr) != 0)
                return pathText;
            try
            {
                var basePath = Marshal.PtrToStringUni(pathPtr) ?? "";
                var rest = match.Groups[2].Value;
                return rest.Length == 0 ? basePath : Path.Combine(basePath, rest);
            }
            finally { Marshal.FreeCoTaskMem(pathPtr); }
        }
        catch { return pathText; }
    }

    public static string PsQuote(string value)
    {
        var sb = new StringBuilder("'");
        foreach (var ch in value)
        {
            sb.Append(ch);
            if (ch is '\'' or '\u2018' or '\u2019' or '\u201A' or '\u201B')
                sb.Append(ch);
        }
        return sb.Append('\'').ToString();
    }

    /// <summary>Python str.title() approximation.</summary>
    public static string TitleCase(string text)
    {
        var sb = new StringBuilder(text.Length);
        var previousIsLetter = false;
        foreach (var ch in text)
        {
            if (char.IsLetter(ch))
            {
                sb.Append(previousIsLetter
                    ? char.ToLowerInvariant(ch)
                    : char.ToUpperInvariant(ch));
                previousIsLetter = true;
            }
            else
            {
                sb.Append(ch);
                previousIsLetter = false;
            }
        }
        return sb.ToString();
    }

    public static string RemovePrivateUseChars(string text)
    {
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch >= '\uE000' && ch <= '\uF8FF') continue;
            if (char.IsHighSurrogate(ch) && i + 1 < text.Length &&
                char.IsLowSurrogate(text[i + 1]))
            {
                var code = char.ConvertToUtf32(ch, text[i + 1]);
                if ((code >= 0xF0000 && code <= 0xFFFFD) ||
                    (code >= 0x100000 && code <= 0x10FFFD))
                {
                    i++;
                    continue;
                }
            }
            sb.Append(ch);
        }
        return sb.ToString();
    }

    public static string RepairSurrogates(string text)
    {
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (char.IsHighSurrogate(ch) && i + 1 < text.Length &&
                char.IsLowSurrogate(text[i + 1]))
            {
                sb.Append(ch).Append(text[i + 1]);
                i++;
            }
            else if (char.IsSurrogate(ch)) sb.Append('\uFFFD');
            else sb.Append(ch);
        }
        return sb.ToString();
    }

    public static string CleanSnapshotText(string text) =>
        RepairSurrogates(RemovePrivateUseChars(text));

    // ---- Fuzzy matching (fuzzywuzzy WRatio approximation) ----

    private static int Levenshtein(string a, string b)
    {
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) prev[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }

    private static double Ratio(string a, string b)
    {
        if (a.Length == 0 && b.Length == 0) return 100;
        if (a.Length == 0 || b.Length == 0) return 0;
        return 100.0 * (a.Length + b.Length - Levenshtein(a, b)) / (a.Length + b.Length);
    }

    private static double PartialRatio(string a, string b)
    {
        var (shorter, longer) = a.Length <= b.Length ? (a, b) : (b, a);
        if (shorter.Length == 0) return longer.Length == 0 ? 100 : 0;
        var best = 0.0;
        for (var i = 0; i + shorter.Length <= longer.Length; i++)
            best = Math.Max(best, Ratio(shorter, longer.Substring(i, shorter.Length)));
        return best;
    }

    private static string[] Tokens(string text) =>
        text.Split(new[] { ' ', '\t', '-', '_' }, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>fuzzywuzzy fuzz.WRatio: max of ratio/partial/token variants.</summary>
    public static double FuzzyScore(string query, string candidate)
    {
        var a = query.ToLowerInvariant();
        var b = candidate.ToLowerInvariant();
        var baseRatio = Ratio(a, b);
        var lenRatio = Math.Max(a.Length, b.Length) /
                       (double)Math.Max(1, Math.Min(a.Length, b.Length));
        double partialScale = lenRatio < 1.5 ? 0.9 : 0.6;
        var partial = PartialRatio(a, b) * partialScale;
        var sortedA = string.Join(" ", Tokens(a).OrderBy(t => t));
        var sortedB = string.Join(" ", Tokens(b).OrderBy(t => t));
        var tokenSort = Ratio(sortedA, sortedB) * 0.95;
        var setA = Tokens(a).ToHashSet();
        var setB = Tokens(b).ToHashSet();
        var intersection = string.Join(" ", setA.Intersect(setB).OrderBy(t => t));
        var restA = string.Join(" ", setA.Except(setB).OrderBy(t => t));
        var restB = string.Join(" ", setB.Except(setA).OrderBy(t => t));
        var combinedA = (intersection + " " + restA).Trim();
        var combinedB = (intersection + " " + restB).Trim();
        var tokenSet = Math.Max(Ratio(intersection, combinedA),
            Math.Max(Ratio(intersection, combinedB), Ratio(combinedA, combinedB))) * 0.95;
        return Math.Max(baseRatio, Math.Max(partial, Math.Max(tokenSort, tokenSet)));
    }

    /// <summary>process.extractOne with score_cutoff; first best wins ties.</summary>
    public static (string Name, double Score)? FuzzyExtractOne(
        string query, IEnumerable<string> choices, double scoreCutoff = 70)
    {
        (string, double)? best = null;
        foreach (var choice in choices)
        {
            var score = FuzzyScore(query, choice);
            if (best == null || score > best.Value.Item2) best = (choice, score);
        }
        return best is { } found && found.Item2 >= scoreCutoff ? found : null;
    }

    public static string? GetEditText(IntPtr hwnd)
    {
        try
        {
            var length = (int)SendMessage(hwnd, 0x000E, IntPtr.Zero, IntPtr.Zero);
            if (length < 0) return null;
            var sb = new StringBuilder(length + 1);
            SendMessage(hwnd, 0x000D, new IntPtr(sb.Capacity), sb);
            return sb.ToString();
        }
        catch { return null; }
    }
}

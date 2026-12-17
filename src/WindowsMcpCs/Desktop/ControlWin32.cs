using System.Runtime.InteropServices;
using System.Text;

namespace WindowsMcpCs.Desktop;

/// <summary>
/// Win32 bindings for desktop-control ownership (port of
/// py desktop/control_win32.py). Kept separate from Desktop/Win32.cs,
/// which belongs to the desktop-tools area.
/// </summary>
internal static class ControlWin32
{
    public const int WhKeyboardLl = 13;
    public const int WhMouseLl = 14;
    public const uint WdaExcludeFromCapture = 0x00000011;

    // Ctrl+Alt+Shift+Backspace takeover chord (normalized VKs).
    public static readonly HashSet<int> Chord = new() { 0x10, 0x11, 0x12, 0x08 };

    // VKs that carry KEYEVENTF_EXTENDEDKEY in the original shortcut path
    // (py desktop/service.py _EXTENDED_VKS).
    private static readonly HashSet<int> ExtendedVks = new()
    {
        0x03,
        0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28,
        0x2C, 0x2D, 0x2E,
        0x5B, 0x5C, 0x5D,
        0x6F, 0x90, 0xA3, 0xA5,
    };

    public static bool IsExtendedVk(int vk) => ExtendedVks.Contains(vk);

    /// <summary>Collapse left/right modifiers to the generic VK.</summary>
    public static int NormalizeKey(int vk) => vk switch
    {
        0xA0 or 0xA1 => 0x10,
        0xA2 or 0xA3 => 0x11,
        0xA4 or 0xA5 => 0x12,
        _ => vk,
    };

    /// <summary>Hook message to (button id, down); ids 1=left 2=right 3=middle 4/5=X.</summary>
    public static (int Id, bool Down)? MouseButton(int message, uint data)
    {
        switch (message)
        {
            case 0x0201: return (1, true);
            case 0x0202: return (1, false);
            case 0x0204: return (2, true);
            case 0x0205: return (2, false);
            case 0x0207: return (3, true);
            case 0x0208: return (3, false);
            case 0x020B:
            case 0x020C:
                var x = (int)((data >> 16) & 0xFFFF);
                if (x is 1 or 2) return (x + 3, message == 0x020B);
                return null;
            default:
                return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MouseHookData
    {
        public Point Pt;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct KeyHookData
    {
        public uint VkCode;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct WndClassEx
    {
        public uint CbSize;
        public uint Style;
        public IntPtr WndProc;
        public int ClsExtra;
        public int WndExtra;
        public IntPtr Instance;
        public IntPtr Icon;
        public IntPtr Cursor;
        public IntPtr Background;
        public string? MenuName;
        public string ClassName;
        public IntPtr IconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Msg
    {
        public IntPtr Hwnd;
        public uint Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public Point Pt;
        public uint Private;
    }

    public delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);
    public delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr SetWindowsHookExW(int id, HookProc proc, IntPtr instance, uint threadId);

    [DllImport("user32.dll")]
    public static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern ushort RegisterClassExW(ref WndClassEx wc);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr CreateWindowExW(
        uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    public static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool UnregisterClassW(string className, IntPtr instance);

    [DllImport("user32.dll")]
    public static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool PeekMessageW(out Msg msg, IntPtr hwnd, uint min, uint max, uint remove);

    [DllImport("user32.dll")]
    public static extern bool TranslateMessage(ref Msg msg);

    [DllImport("user32.dll")]
    public static extern IntPtr DispatchMessageW(ref Msg msg);

    [DllImport("user32.dll")]
    public static extern uint MsgWaitForMultipleObjectsEx(
        uint count, IntPtr handles, uint milliseconds, uint wakeMask, uint flags);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr CreateEventW(IntPtr attrs, bool manualReset, bool initial, string? name);

    [DllImport("kernel32.dll")]
    public static extern bool SetEvent(IntPtr handle);

    [DllImport("kernel32.dll")]
    public static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr GetModuleHandleW(string? name);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);

    [DllImport("user32.dll")]
    public static extern bool CloseDesktop(IntPtr desktop);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool GetUserObjectInformationW(
        IntPtr obj, int index, StringBuilder? buffer, uint length, out uint needed);

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode)]
    public static extern bool WTSQuerySessionInformationW(
        IntPtr server, uint sessionId, int infoClass, out IntPtr buffer, out uint bytes);

    [DllImport("wtsapi32.dll")]
    public static extern void WTSFreeMemory(IntPtr buffer);

    [DllImport("user32.dll")]
    public static extern short GetAsyncKeyState(int vk);

    [DllImport("user32.dll")]
    public static extern uint MapVirtualKeyW(uint code, uint mapType);

    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll")]
    public static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);

    /// <summary>
    /// Require an active session on the normal user input desktop
    /// (Winlogon means UAC/lock screen). Port of _interactive_desktop.
    /// </summary>
    public static bool InteractiveDesktop()
    {
        try
        {
            // WTS_CURRENT_SESSION, WTSConnectState=8; WTSActive=0.
            if (!WTSQuerySessionInformationW(IntPtr.Zero, 0xFFFFFFFF, 8, out var buffer, out var bytes))
                return false;
            try
            {
                if (bytes < sizeof(int)) return false;
                if (Marshal.ReadInt32(buffer) != 0) return false;
            }
            finally
            {
                WTSFreeMemory(buffer);
            }
            var desktop = OpenInputDesktop(0, false, 0x0001); // DESKTOP_READOBJECTS
            if (desktop == IntPtr.Zero) return false;
            try
            {
                var name = new StringBuilder(64);
                return GetUserObjectInformationW(desktop, 2, name, 128, out _)
                    && string.Equals(name.ToString(), "default", StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                CloseDesktop(desktop);
            }
        }
        catch
        {
            return false;
        }
    }

    // ---- SendInput -------------------------------------------------------

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeybdInput
    {
        public ushort Vk;
        public ushort Scan;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeybdInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion Union;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, ref Input input, int size);

    private const uint KeyEventExtended = 0x0001;
    private const uint KeyEventUp = 0x0002;

    /// <summary>
    /// Inject one key event through SendInput with its scan code, the path
    /// the original shortcut code uses. Throws when nothing was inserted
    /// (another thread blocked the input).
    /// </summary>
    public static void SendKey(ushort vk, bool down, bool extended)
    {
        var scan = (ushort)(MapVirtualKeyW(vk, 0) & 0xFF);
        var flags = down ? 0u : KeyEventUp;
        if (extended || IsExtendedVk(vk)) flags |= KeyEventExtended;
        var input = new Input
        {
            Type = 1, // INPUT_KEYBOARD
            Union = new InputUnion
            {
                Keyboard = new KeybdInput { Vk = vk, Scan = scan, Flags = flags },
            },
        };
        if (SendInput(1, ref input, Marshal.SizeOf<Input>()) == 0)
            throw new InvalidOperationException(
                $"SendInput inserted no events for vk=0x{vk:X2} (down={down}); " +
                "another thread blocked the input");
    }

    private static (uint Down, uint Up, uint Data) ButtonFlags(string button) => button switch
    {
        "left" => (0x0002u, 0x0004u, 0u),
        "right" => (0x0008u, 0x0010u, 0u),
        "middle" => (0x0020u, 0x0040u, 0u),
        "x1" => (0x0080u, 0x0100u, 1u),
        "x2" => (0x0080u, 0x0100u, 2u),
        _ => throw new ArgumentException($"Unknown mouse button: {button}", nameof(button)),
    };

    public static string NormalizeButton(string button)
    {
        var b = (button ?? "").Trim().ToLowerInvariant();
        return b switch
        {
            "left" or "right" or "middle" or "x1" or "x2" => b,
            "xbutton1" => "x1",
            "xbutton2" => "x2",
            _ => throw new ArgumentException($"Unknown mouse button: {button}", nameof(button)),
        };
    }

    /// <summary>Inject one mouse button event at the current cursor position.</summary>
    public static void SendButton(string button, bool down)
    {
        var (downFlag, upFlag, data) = ButtonFlags(NormalizeButton(button));
        var input = new Input
        {
            Type = 0, // INPUT_MOUSE
            Union = new InputUnion
            {
                Mouse = new MouseInput
                {
                    MouseData = data,
                    Flags = down ? downFlag : upFlag,
                },
            },
        };
        if (SendInput(1, ref input, Marshal.SizeOf<Input>()) == 0)
            throw new InvalidOperationException(
                $"SendInput inserted no events for mouse button {button} (down={down}); " +
                "another thread blocked the input");
    }
}

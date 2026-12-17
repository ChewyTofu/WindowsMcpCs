using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace WindowsMcpCs.Tools;

/// <summary>
/// Low-level process launching via CreateProcessW, needed because the
/// Python original relies on creation flags ProcessStartInfo cannot set:
/// CREATE_NEW_PROCESS_GROUP (so CTRL_BREAK_EVENT can target the command),
/// stderr merged into the stdout pipe (Terminal, preserving write order),
/// a real new console with a title (interactive/mirror Terminal windows),
/// and stdin bound to NUL (PowerShell must not inherit the MCP pipe).
/// </summary>
internal sealed class WinProcess : IDisposable
{
    public int Pid { get; }
    public IntPtr Handle { get; private set; }
    /// <summary>Pipe the parent writes the child's stdin to (StdInMode.Pipe).</summary>
    public FileStream? Stdin { get; }
    /// <summary>Pipe reading the child's stdout (StdOutMode.Pipe). Ownership
    /// passes to the reader; Dispose does not close it.</summary>
    public FileStream? Stdout { get; }
    /// <summary>Pipe reading the child's stderr (StdErrMode.Pipe).</summary>
    public FileStream? Stderr { get; }

    internal WinProcess(int pid, IntPtr handle, FileStream? stdin,
        FileStream? stdout, FileStream? stderr)
    {
        Pid = pid;
        Handle = handle;
        Stdin = stdin;
        Stdout = stdout;
        Stderr = stderr;
    }

    private long? _exitCode;

    public bool HasExited =>
        _exitCode != null ||
        (Handle != IntPtr.Zero &&
         WinNative.WaitForSingleObject(Handle, 0) == WinNative.WaitObject0);

    /// <summary>Exit code as an unsigned value, or null while running.
    /// Cached so status still works after Dispose (Batch kill closes a
    /// terminal session while its send is still returning).</summary>
    public long? ExitCode
    {
        get
        {
            if (_exitCode != null) return _exitCode;
            if (!HasExited) return null;
            if (WinNative.GetExitCodeProcess(Handle, out var code))
                _exitCode = code;
            return _exitCode;
        }
    }

    public bool Wait(int milliseconds) =>
        Handle != IntPtr.Zero &&
        WinNative.WaitForSingleObject(Handle, (uint)Math.Max(0, milliseconds)) ==
            WinNative.WaitObject0;

    public Task<bool> WaitAsync(TimeSpan timeout) =>
        Task.Run(() => Wait((int)Math.Min(timeout.TotalMilliseconds, int.MaxValue)));

    public void Terminate()
    {
        if (Handle != IntPtr.Zero && !HasExited)
            WinNative.TerminateProcess(Handle, 1);
    }

    public void Dispose()
    {
        _ = ExitCode; // cache before the handle goes away
        try { Stdin?.Dispose(); } catch { /* already closed */ }
        if (Handle != IntPtr.Zero)
        {
            WinNative.CloseHandle(Handle);
            Handle = IntPtr.Zero;
        }
    }
}

internal enum StdInMode { Inherit, Pipe, DevNull }
internal enum StdOutMode { Inherit, Pipe, DevNull }
internal enum StdErrMode { Inherit, Pipe, MergeWithStdout, DevNull }

internal static class WinProcessLauncher
{
    public static WinProcess Start(
        string fileName,
        IReadOnlyList<string> args,
        string? cwd = null,
        IReadOnlyDictionary<string, string>? env = null,
        StdInMode stdin = StdInMode.Inherit,
        StdOutMode stdout = StdOutMode.Inherit,
        StdErrMode stderr = StdErrMode.Inherit,
        bool newConsole = false,
        bool showNoActivate = false,
        bool noWindow = false,
        bool newProcessGroup = false,
        string? title = null)
    {
        var childHandles = new List<IntPtr>();
        FileStream? stdinStream = null, stdoutStream = null, stderrStream = null;
        var si = new WinNative.StartupInfo
        {
            cb = Marshal.SizeOf<WinNative.StartupInfo>(),
            lpTitle = title,
        };
        if (showNoActivate)
        {
            // Show the new console without activating it: the window is
            // visible but the user's keyboard focus stays where it was.
            si.dwFlags |= WinNative.StartfUseShowWindow;
            si.wShowWindow = WinNative.SwShowNoActivate;
        }
        var redirect = stdin != StdInMode.Inherit ||
                       stdout != StdOutMode.Inherit ||
                       stderr != StdErrMode.Inherit;
        try
        {
            if (redirect)
            {
                si.dwFlags |= WinNative.StartfUseStdHandles;
                si.hStdInput = WinNative.GetStdHandle(WinNative.StdInputHandle);
                si.hStdOutput = WinNative.GetStdHandle(WinNative.StdOutputHandle);
                si.hStdError = WinNative.GetStdHandle(WinNative.StdErrorHandle);

                if (stdin == StdInMode.Pipe)
                {
                    var (read, write) = WinNative.CreatePipePair();
                    si.hStdInput = read;
                    childHandles.Add(read);
                    WinNative.ClearInherit(write);
                    stdinStream = new FileStream(
                        new SafeFileHandle(write, ownsHandle: true),
                        FileAccess.Write, 4096, isAsync: false);
                }
                else if (stdin == StdInMode.DevNull)
                {
                    si.hStdInput = WinNative.OpenDevNull(write: false);
                    childHandles.Add(si.hStdInput);
                }

                IntPtr stdoutChild = IntPtr.Zero;
                if (stdout == StdOutMode.Pipe)
                {
                    var (read, write) = WinNative.CreatePipePair();
                    stdoutChild = write;
                    si.hStdOutput = write;
                    childHandles.Add(write);
                    WinNative.ClearInherit(read);
                    stdoutStream = new FileStream(
                        new SafeFileHandle(read, ownsHandle: true),
                        FileAccess.Read, 65536, isAsync: false);
                }
                else if (stdout == StdOutMode.DevNull)
                {
                    si.hStdOutput = WinNative.OpenDevNull(write: true);
                    childHandles.Add(si.hStdOutput);
                }

                switch (stderr)
                {
                    case StdErrMode.Pipe:
                    {
                        var (read, write) = WinNative.CreatePipePair();
                        si.hStdError = write;
                        childHandles.Add(write);
                        WinNative.ClearInherit(read);
                        stderrStream = new FileStream(
                            new SafeFileHandle(read, ownsHandle: true),
                            FileAccess.Read, 65536, isAsync: false);
                        break;
                    }
                    case StdErrMode.MergeWithStdout:
                        // Same pipe handle for both streams: writes keep
                        // their real order, as stderr=subprocess.STDOUT.
                        si.hStdError = stdoutChild != IntPtr.Zero
                            ? stdoutChild
                            : si.hStdOutput;
                        break;
                    case StdErrMode.DevNull:
                        si.hStdError = WinNative.OpenDevNull(write: true);
                        childHandles.Add(si.hStdError);
                        break;
                }
            }

            uint flags = WinNative.CreateUnicodeEnvironment;
            if (newConsole) flags |= WinNative.CreateNewConsole;
            if (noWindow) flags |= WinNative.CreateNoWindow;
            if (newProcessGroup) flags |= WinNative.CreateNewProcessGroup;

            var commandLine = new StringBuilder(Quote(fileName));
            foreach (var arg in args)
                commandLine.Append(' ').Append(Quote(arg));

            char[]? envBlock = null;
            if (env != null)
            {
                var sb = new StringBuilder();
                foreach (var kv in env.OrderBy(
                             kv => kv.Key, StringComparer.OrdinalIgnoreCase))
                    sb.Append(kv.Key).Append('=').Append(kv.Value).Append('\0');
                sb.Append('\0');
                envBlock = sb.ToString().ToCharArray();
            }

            var appName = fileName.Contains('\\') || fileName.Contains('/')
                ? fileName
                : null;
            var ok = WinNative.CreateProcessW(
                appName, commandLine, IntPtr.Zero, IntPtr.Zero,
                bInheritHandles: redirect, flags, envBlock, cwd,
                ref si, out var pi);
            if (!ok)
                throw new Win32Exception(Marshal.GetLastWin32Error());
            WinNative.CloseHandle(pi.hThread);
            return new WinProcess((int)pi.dwProcessId, pi.hProcess,
                stdinStream, stdoutStream, stderrStream);
        }
        catch
        {
            try { stdinStream?.Dispose(); } catch { }
            try { stdoutStream?.Dispose(); } catch { }
            try { stderrStream?.Dispose(); } catch { }
            throw;
        }
        finally
        {
            foreach (var h in childHandles)
                WinNative.CloseHandle(h);
        }
    }

    /// <summary>Quote one argument for a Windows command line.</summary>
    internal static string Quote(string arg)
    {
        if (arg.Length > 0 && !arg.Any(c => c is ' ' or '\t' or '"'))
            return arg;
        var sb = new StringBuilder("\"");
        var backslashes = 0;
        foreach (var c in arg)
        {
            if (c == '\\') { backslashes++; continue; }
            if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1).Append('"');
                backslashes = 0;
                continue;
            }
            sb.Append('\\', backslashes).Append(c);
            backslashes = 0;
        }
        sb.Append('\\', backslashes * 2).Append('"');
        return sb.ToString();
    }
}

internal sealed record ProcessEntry(int Pid, int ParentPid, string Name);

internal static class WinNative
{
    public const uint WaitObject0 = 0;
    public const int StdInputHandle = -10;
    public const int StdOutputHandle = -11;
    public const int StdErrorHandle = -12;
    public const uint StartfUseShowWindow = 0x1;
    public const short SwShowNoActivate = 4;
    public const uint StartfUseStdHandles = 0x100;
    public const uint CreateNewConsole = 0x10;
    public const uint CreateNewProcessGroup = 0x200;
    public const uint CreateUnicodeEnvironment = 0x400;
    public const uint CreateNoWindow = 0x8000000;
    public const uint CtrlBreakEvent = 1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct StartupInfo
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public uint dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars;
        public uint dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ProcessInformation
    {
        public IntPtr hProcess, hThread;
        public uint dwProcessId, dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SecurityAttributes
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        public int bInheritHandle;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool CreateProcessW(
        string? lpApplicationName, StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes, IntPtr lpThreadAttributes,
        bool bInheritHandles, uint dwCreationFlags,
        char[]? lpEnvironment, string? lpCurrentDirectory,
        ref StartupInfo lpStartupInfo, out ProcessInformation lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(out IntPtr hReadPipe,
        out IntPtr hWritePipe, ref SecurityAttributes lpPipeAttributes,
        uint nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetHandleInformation(IntPtr hObject,
        uint dwMask, uint dwFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(string lpFileName,
        uint dwDesiredAccess, uint dwShareMode,
        ref SecurityAttributes lpSecurityAttributes,
        uint dwCreationDisposition, uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll")]
    public static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GenerateConsoleCtrlEvent(uint dwCtrlEvent,
        uint dwProcessGroupId);

    [DllImport("shell32.dll")]
    public static extern bool IsUserAnAdmin();

    /// <summary>Pipe with both ends inheritable; the launcher
    /// clears inherit on the parent end.</summary>
    public static (IntPtr Read, IntPtr Write) CreatePipePair()
    {
        var sa = new SecurityAttributes
        {
            nLength = Marshal.SizeOf<SecurityAttributes>(),
            bInheritHandle = 1,
        };
        if (!CreatePipe(out var read, out var write, ref sa, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return (read, write);
    }

    public static IntPtr OpenDevNull(bool write)
    {
        var sa = new SecurityAttributes
        {
            nLength = Marshal.SizeOf<SecurityAttributes>(),
            bInheritHandle = 1,
        };
        var handle = CreateFileW("NUL",
            write ? 0x40000000u : 0x80000000u, // GENERIC_WRITE / GENERIC_READ
            0x3, // FILE_SHARE_READ | FILE_SHARE_WRITE
            ref sa, 3 /* OPEN_EXISTING */, 0, IntPtr.Zero);
        if (handle == new IntPtr(-1))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return handle;
    }

    public static void ClearInherit(IntPtr handle) =>
        SetHandleInformation(handle, 1 /* HANDLE_FLAG_INHERIT */, 0);

    // ---- process snapshot / inspection (kill_command_tree, Process tool) ----

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint dwSize, cntUsage, th32ProcessID;
        public UIntPtr th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32FirstW(IntPtr hSnapshot, ref ProcessEntry32 lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32NextW(IntPtr hSnapshot, ref ProcessEntry32 lppe);

    public static List<ProcessEntry> SnapshotProcesses()
    {
        var result = new List<ProcessEntry>();
        var snapshot = CreateToolhelp32Snapshot(0x2 /* TH32CS_SNAPPROCESS */, 0);
        if (snapshot == new IntPtr(-1)) return result;
        try
        {
            var entry = new ProcessEntry32
            {
                dwSize = (uint)Marshal.SizeOf<ProcessEntry32>(),
                szExeFile = "",
            };
            if (!Process32FirstW(snapshot, ref entry)) return result;
            do
            {
                result.Add(new ProcessEntry((int)entry.th32ProcessID,
                    (int)entry.th32ParentProcessID, entry.szExeFile ?? ""));
                entry.dwSize = (uint)Marshal.SizeOf<ProcessEntry32>();
            } while (Process32NextW(snapshot, ref entry));
        }
        finally
        {
            CloseHandle(snapshot);
        }
        return result;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess,
        bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess,
        uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

    public static string? ProcessImagePath(int pid)
    {
        var handle = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */,
            false, (uint)pid);
        if (handle == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            var size = (uint)sb.Capacity;
            return QueryFullProcessImageNameW(handle, 0, sb, ref size)
                ? sb.ToString()
                : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    public static bool TerminateByPid(int pid)
    {
        var handle = OpenProcess(0x1 /* PROCESS_TERMINATE */, false, (uint)pid);
        if (handle == IntPtr.Zero) return false;
        try { return TerminateProcess(handle, 1); }
        finally { CloseHandle(handle); }
    }

    public static bool IsElevated()
    {
        try { return IsUserAnAdmin(); }
        catch { return false; }
    }

    // ---- registry reads for environment repair / Desktop folder ----

    public static readonly IntPtr HkeyLocalMachine =
        new(unchecked((int)0x80000002));
    public static readonly IntPtr HkeyCurrentUser =
        new(unchecked((int)0x80000001));

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RegOpenKeyExW(IntPtr hKey, string lpSubKey,
        uint ulOptions, uint samDesired, out IntPtr phkResult);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RegEnumValueW(IntPtr hKey, uint dwIndex,
        StringBuilder lpValueName, ref uint lpcchValueName, IntPtr lpReserved,
        out uint lpType, byte[]? lpData, ref uint lpcbData);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern int RegCloseKey(IntPtr hKey);

    /// <summary>All (name, value, type) under a registry key; empty on error.
    /// Types: 1 = REG_SZ, 2 = REG_EXPAND_SZ.</summary>
    public static List<(string Name, string Value, uint Type)> ReadRegistryValues(
        IntPtr hive, string subKey)
    {
        var result = new List<(string, string, uint)>();
        if (RegOpenKeyExW(hive, subKey, 0, 0x20019 /* KEY_READ */, out var key) != 0)
            return result;
        try
        {
            for (uint i = 0; ; i++)
            {
                var name = new StringBuilder(16384);
                var nameLen = (uint)name.Capacity;
                var dataLen = 0u;
                var rc = RegEnumValueW(key, i, name, ref nameLen, IntPtr.Zero,
                    out var type, null, ref dataLen);
                if (rc == 259) break; // ERROR_NO_MORE_ITEMS
                if (rc != 0 && rc != 234) break; // ERROR_MORE_DATA expected
                var data = new byte[Math.Max(dataLen, 2)];
                var name2 = new StringBuilder(16384);
                var nameLen2 = (uint)name2.Capacity;
                var dataLen2 = (uint)data.Length;
                rc = RegEnumValueW(key, i, name2, ref nameLen2, IntPtr.Zero,
                    out type, data, ref dataLen2);
                if (rc != 0) continue;
                var value = type is 1 or 2
                    ? Encoding.Unicode.GetString(data, 0,
                        (int)Math.Min(dataLen2, data.Length)).TrimEnd('\0')
                    : "";
                result.Add((name2.ToString(), value, type));
            }
        }
        finally
        {
            RegCloseKey(key);
        }
        return result;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetComputerNameW(StringBuilder lpBuffer,
        ref uint lpnSize);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetUserNameW(StringBuilder lpBuffer,
        ref uint lpcbBuffer);

    public static string ComputerName()
    {
        var sb = new StringBuilder(257);
        var size = (uint)sb.Capacity;
        return GetComputerNameW(sb, ref size) ? sb.ToString() : "";
    }

    public static string UserName()
    {
        var sb = new StringBuilder(257);
        var size = (uint)sb.Capacity;
        return GetUserNameW(sb, ref size) ? sb.ToString() : "";
    }

    [DllImport("shell32.dll", SetLastError = true)]
    private static extern int SHGetKnownFolderPath(ref Guid rfid, uint dwFlags,
        IntPtr hToken, out IntPtr ppszPath);

    [DllImport("ole32.dll")]
    private static extern void CoTaskMemFree(IntPtr pv);

    /// <summary>The user's Desktop folder (platformdirs user_desktop_dir).</summary>
    public static string DesktopDirectory()
    {
        try
        {
            var desktop = new Guid("B4BFCC3A-DB2C-424C-B0D7-7FEF7961F2C4");
            if (SHGetKnownFolderPath(ref desktop, 0, IntPtr.Zero, out var ptr) == 0 &&
                ptr != IntPtr.Zero)
            {
                try
                {
                    var path = Marshal.PtrToStringUni(ptr);
                    if (!string.IsNullOrEmpty(path)) return path;
                }
                finally { CoTaskMemFree(ptr); }
            }
        }
        catch { /* fall through to the profile-relative default */ }
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Desktop");
    }
}

/// <summary>Small Python-formatting helpers so messages match the original.</summary>
internal static class PyText
{
    /// <summary>Python repr() of a string (single quotes unless it has one).</summary>
    public static string Repr(string value)
    {
        var quote = value.Contains('\'') && !value.Contains('"') ? '"' : '\'';
        var sb = new StringBuilder();
        sb.Append(quote);
        foreach (var c in value)
        {
            if (c == quote || c == '\\') sb.Append('\\').Append(c);
            else if (c == '\n') sb.Append("\\n");
            else if (c == '\r') sb.Append("\\r");
            else if (c == '\t') sb.Append("\\t");
            else if (c < 0x20 || c == 0x7f)
                sb.Append("\\x").Append(((int)c).ToString("x2"));
            else sb.Append(c);
        }
        return sb.Append(quote).ToString();
    }

    /// <summary>Python f"{n:,}" thousands grouping.</summary>
    public static string Grouped(long value) =>
        value.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Python str(float) approximation for the Wait message.</summary>
    public static string FloatStr(double value)
    {
        if (value == Math.Truncate(value) && Math.Abs(value) < 1e16)
            return ((long)value).ToString(
                System.Globalization.CultureInfo.InvariantCulture);
        var s = value.ToString("R",
            System.Globalization.CultureInfo.InvariantCulture);
        // Python uses lowercase e with a signed two-digit exponent.
        var e = s.IndexOf('E');
        if (e >= 0)
        {
            var mantissa = s[..e];
            var exp = int.Parse(s[(e + 1)..]);
            s = $"{mantissa}e{(exp < 0 ? "-" : "+")}{Math.Abs(exp):D2}";
        }
        return s;
    }

    /// <summary>Drop Unicode Private Use Area characters (tree titles).</summary>
    public static string RemovePrivateUse(string text)
    {
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length &&
                char.IsLowSurrogate(text[i + 1]))
            {
                var rune = char.ConvertToUtf32(c, text[i + 1]);
                if (rune is >= 0xF0000 and <= 0x10FFFD) { i++; continue; }
                sb.Append(c).Append(text[i + 1]);
                i++;
                continue;
            }
            if (c is >= '\uE000' and <= '\uF8FF') continue;
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>Replace unpaired surrogates with U+FFFD; pairs stay as-is
    /// (a .NET string already holds them as a pair).</summary>
    public static string RepairSurrogates(string text)
    {
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                {
                    sb.Append(c).Append(text[i + 1]);
                    i++;
                }
                else sb.Append('\uFFFD');
            }
            else if (char.IsLowSurrogate(c)) sb.Append('\uFFFD');
            else sb.Append(c);
        }
        return sb.ToString();
    }
}

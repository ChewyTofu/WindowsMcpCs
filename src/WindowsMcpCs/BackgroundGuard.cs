using System.Runtime.InteropServices;
using System.Text;

namespace WindowsMcpCs;

/// <summary>
/// Detects a background launch: the server process has no console
/// window the user can see. That covers a hidden console
/// (Start-Process -WindowStyle Hidden, conhost --headless), a
/// detached/no-window launch (CreateNoWindow, service, scheduled
/// task), and a stdio launch by an MCP client (pipes, no console).
///
/// A visible classic console is foreground. Windows Terminal hosts
/// the console in an invisible pseudo-console window, so a pseudo
/// console with console stdin/stdout/stderr counts as foreground;
/// without that, every Windows Terminal launch would be refused.
/// Known limit: a deliberately hidden Windows Terminal window also
/// presents a pseudo console, so it is not distinguished.
///
/// The opt-in lives only in config ([server] allow_background,
/// default false, edited in the config GUI). There is deliberately
/// no CLI flag or environment variable, so a caller that can run
/// commands cannot bypass the guard by adding an argument.
/// </summary>
internal static class BackgroundGuard
{
    public static bool IsBackgroundLaunch(out string reason)
    {
        var consoleWindow = GetConsoleWindow();
        bool hasConsole = consoleWindow != IntPtr.Zero;
        bool consoleVisible =
            hasConsole && IsWindowVisible(consoleWindow);
        bool pseudoConsole = hasConsole && !consoleVisible &&
            ConsoleWindowClass(consoleWindow) == "PseudoConsoleWindow";
        bool stdoutIsConsole = IsConsoleHandle(StdOutputHandle);
        bool stderrIsConsole = IsConsoleHandle(StdErrorHandle);

        bool background = IsBackground(
            hasConsole, consoleVisible, pseudoConsole,
            stdoutIsConsole, stderrIsConsole);
        reason = !hasConsole
            ? "no console window is attached to this process"
            : "the console window is hidden";
        return background;
    }

    /// <summary>Pure decision, split out for tests.</summary>
    internal static bool IsBackground(
        bool hasConsole, bool consoleVisible, bool pseudoConsole,
        bool stdoutIsConsole, bool stderrIsConsole)
    {
        if (!hasConsole) return true;
        if (consoleVisible) return false;
        // Windows Terminal: invisible pseudo-console, real console IO.
        if (pseudoConsole && (stdoutIsConsole || stderrIsConsole))
            return false;
        return true;
    }

    private const int StdOutputHandle = -11;
    private const int StdErrorHandle = -12;

    private static bool IsConsoleHandle(int which)
    {
        var handle = GetStdHandle(which);
        return handle != IntPtr.Zero &&
               handle != new IntPtr(-1) &&
               GetConsoleMode(handle, out _);
    }

    private static string ConsoleWindowClass(IntPtr window)
    {
        var name = new StringBuilder(256);
        return GetClassName(window, name, name.Capacity) > 0
            ? name.ToString()
            : "";
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetConsoleWindow();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetConsoleMode(
        IntPtr hConsoleHandle, out uint lpMode);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetClassName(
        IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
}

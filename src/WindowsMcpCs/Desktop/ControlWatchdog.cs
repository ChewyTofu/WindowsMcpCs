using System.Runtime.InteropServices;
using System.Text;

namespace WindowsMcpCs.Desktop;

/// <summary>
/// Opt-in UIA focus watchdog (port of py watchdog/service.py +
/// __main__._watchdog_enabled).
///
/// Off unless WINDOWS_MCP_WATCHDOG is on/1/true/yes/enabled
/// (case-insensitive, trimmed). It is opt-in because its only consumer is
/// a focus-change debug log: the accessibility tree is built on demand
/// for every tool call regardless, so leaving it off changes no tool
/// behaviour. Focus is tracked by polling (0.25 s), never by registering
/// a native event handler that calls back into managed code. Failures
/// degrade to running without a watchdog; they never take the server
/// down.
///
/// Rendering simplification: the original polls
/// IUIAutomation.GetFocusedElement and reports its runtime id. Without a
/// UIAutomationClient reference (no new packages/references), this polls
/// the foreground window and its focused control via GetGUIThreadInfo and
/// reports "hwnd:title" identity changes to the callback.
/// </summary>
public static class UiaWatchdog
{
    private static readonly object Gate = new();
    private static Thread? _thread;
    private static readonly ManualResetEventSlim StopEvent = new(false);
    private static Action<string>? _focusCallback;

    public static bool EnabledByEnvironment
    {
        get
        {
            var value = Environment.GetEnvironmentVariable("WINDOWS_MCP_WATCHDOG");
            if (value == null) return false;
            return value.Trim().ToLowerInvariant()
                is "on" or "1" or "true" or "yes" or "enabled";
        }
    }

    public static bool IsRunning
    {
        get { lock (Gate) return _thread is { IsAlive: true }; }
    }

    public static void SetFocusCallback(Action<string>? callback)
    {
        lock (Gate) _focusCallback = callback;
    }

    /// <summary>Start if the environment opted in; returns whether it runs.</summary>
    public static bool StartIfEnabled(Action<string>? focusCallback = null)
    {
        if (!EnabledByEnvironment) return false;
        try
        {
            Start(focusCallback);
            return IsRunning;
        }
        catch
        {
            try { Stop(); } catch { }
            return false;
        }
    }

    public static void Start(Action<string>? focusCallback = null)
    {
        lock (Gate)
        {
            if (focusCallback != null) _focusCallback = focusCallback;
            if (_thread is { IsAlive: true }) return;
            StopEvent.Reset();
            _thread = new Thread(Run)
            {
                Name = "WatchDogThread",
                IsBackground = true,
            };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
        }
    }

    public static void Stop()
    {
        Thread? thread;
        lock (Gate) thread = _thread;
        StopEvent.Set();
        thread?.Join(TimeSpan.FromSeconds(2));
        lock (Gate)
        {
            if (_thread == thread) _thread = null;
        }
    }

    private static void Run()
    {
        string? lastIdentity = null;
        var consecutiveFailures = 0;
        while (!StopEvent.IsSet)
        {
            try
            {
                var identity = FocusIdentity();
                consecutiveFailures = 0;
                if (identity != null && identity != lastIdentity)
                {
                    lastIdentity = identity;
                    Action<string>? callback;
                    lock (Gate) callback = _focusCallback;
                    try { callback?.Invoke(identity); }
                    catch { /* A consumer failure must not kill the watchdog. */ }
                }
            }
            catch
            {
                // Repeated failures back off (original: rebuild after 5,
                // backoff capped at 30 s); polling state is disposable.
                consecutiveFailures++;
                var backoff = Math.Min(30.0, 0.25 * Math.Pow(2, Math.Min(consecutiveFailures, 7)));
                StopEvent.Wait(TimeSpan.FromSeconds(backoff));
                continue;
            }
            StopEvent.Wait(TimeSpan.FromSeconds(0.25));
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public uint Size;
        public uint Flags;
        public IntPtr Active;
        public IntPtr Focus;
        public IntPtr Capture;
        public IntPtr MenuOwner;
        public IntPtr MoveSize;
        public IntPtr Caret;
        public int CaretLeft;
        public int CaretTop;
        public int CaretRight;
        public int CaretBottom;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint threadId, ref GuiThreadInfo info);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hwnd, StringBuilder text, int max);

    private static string? FocusIdentity()
    {
        var foreground = GetForegroundWindow();
        if (foreground == IntPtr.Zero) return null;
        var focus = foreground;
        var threadId = GetWindowThreadProcessId(foreground, out _);
        if (threadId != 0)
        {
            var info = new GuiThreadInfo
            {
                Size = (uint)Marshal.SizeOf<GuiThreadInfo>(),
            };
            if (GetGUIThreadInfo(threadId, ref info) && info.Focus != IntPtr.Zero)
                focus = info.Focus;
        }
        var title = new StringBuilder(256);
        GetWindowTextW(foreground, title, title.Capacity);
        return $"{foreground.ToInt64():X}:{focus.ToInt64():X}:{title}";
    }
}

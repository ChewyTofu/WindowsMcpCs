using System.Diagnostics;
using System.Text;

namespace WindowsMcpCs.Tools;

/// <summary>
/// Persistent terminal sessions, ported from the Python fork's
/// tools/terminal.py semantics: the optional name IS the session_id
/// (trimmed), an unnamed session gets a 12-hex-digit id, a name already
/// used by a running session is an error, output is kept in a capped
/// buffer with absolute offsets and an incremental read cursor.
/// Visible mirror/interactive windows are not reproduced; visible=true
/// is accepted, validated like the original, and reported as hidden.
/// </summary>
internal sealed class TerminalSessions
{
    internal const int MaxBufferChars = 1_000_000;
    internal const int MaxReturnChars = 50_000;

    internal sealed class Session
    {
        public required string Id;
        public required string Shell;
        public string? Cwd;
        public required Process Proc;
        public bool Visible;
        public string WindowMode = "mirror";
        public DateTimeOffset CreatedAt = DateTimeOffset.Now;
        public StringBuilder Buffer = new();
        public int BaseOffset;
        public int ReadCursor;
        public DateTimeOffset LastOutputAt = DateTimeOffset.Now;
        public object Gate = new();

        public int TotalOffset { get { lock (Gate) return BaseOffset + Buffer.Length; } }

        public void Append(string text)
        {
            if (text.Length == 0) return;
            lock (Gate)
            {
                Buffer.Append(text);
                LastOutputAt = DateTimeOffset.Now;
                var overflow = Buffer.Length - MaxBufferChars;
                if (overflow > 0)
                {
                    Buffer.Remove(0, overflow);
                    BaseOffset += overflow;
                }
            }
        }

        public (string Text, int Start, bool Truncated) SliceFrom(int offset)
        {
            lock (Gate)
            {
                var truncated = offset < BaseOffset;
                var start = Math.Max(offset, BaseOffset);
                var text = Buffer.ToString(start - BaseOffset,
                    Buffer.Length - (start - BaseOffset));
                if (text.Length > MaxReturnChars)
                {
                    var dropped = text.Length - MaxReturnChars;
                    text = text[dropped..];
                    start += dropped;
                    truncated = true;
                }
                return (text, start, truncated);
            }
        }
    }

    private readonly Dictionary<string, Session> _sessions = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public Session Start(string? shell, string? cwd, string? name,
        bool visible = false, string? windowMode = "mirror")
    {
        var shellKey = (shell ?? "cmd").Trim().ToLowerInvariant();
        if (shellKey is not ("cmd" or "powershell"))
            throw new ArgumentException(
                $"unknown shell '{shell}'; use one of ['cmd', 'powershell']");
        if (cwd != null && !Directory.Exists(cwd))
            throw new ArgumentException($"cwd is not a directory: {cwd}");
        var windowModeKey = (windowMode ?? "mirror").Trim().ToLowerInvariant();
        if (windowModeKey is not ("mirror" or "interactive"))
            throw new ArgumentException(
                $"unknown window_mode '{windowMode}'; use 'mirror' or 'interactive'");
        if (windowModeKey == "interactive" && !visible)
            throw new ArgumentException(
                "window_mode='interactive' requires visible=true");
        var sessionId = (name ?? "").Trim();
        if (sessionId.Length == 0) sessionId = Guid.NewGuid().ToString("N")[..12];

        lock (_gate)
        {
            if (_sessions.TryGetValue(sessionId, out var existing) &&
                !existing.Proc.HasExited)
                throw new ArgumentException(
                    $"terminal session '{sessionId}' is already running");
        }

        var isPs = shellKey == "powershell";
        var psi = new ProcessStartInfo
        {
            FileName = isPs ? "powershell.exe" : "cmd.exe",
            Arguments = isPs ? "-NoLogo -NoExit -NoProfile" : "/Q",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (!string.IsNullOrEmpty(cwd)) psi.WorkingDirectory = cwd;
        var proc = Process.Start(psi)
                   ?? throw new InvalidOperationException("failed to start shell");
        var session = new Session
        {
            Id = sessionId, Shell = shellKey, Cwd = cwd, Proc = proc,
            Visible = visible, WindowMode = windowModeKey,
        };
        void Pump(StreamReader reader) => _ = Task.Run(() =>
        {
            var buf = new char[4096];
            int n;
            try
            {
                while ((n = reader.Read(buf, 0, buf.Length)) > 0)
                    session.Append(new string(buf, 0, n));
            }
            catch { /* pipe closed on session close */ }
        });
        Pump(proc.StandardOutput);
        Pump(proc.StandardError);
        lock (_gate) _sessions[sessionId] = session;
        if (isPs) Write(session, "[Console]::OutputEncoding=[Text.Encoding]::UTF8");
        return session;
    }

    public Session Get(string? sessionId)
    {
        if (string.IsNullOrEmpty(sessionId))
            throw new ArgumentException("session_id is required for this mode");
        lock (_gate)
            return _sessions.TryGetValue(sessionId, out var s)
                ? s : throw new ArgumentException($"no terminal session '{sessionId}'");
    }

    public List<Session> List()
    {
        lock (_gate) return _sessions.Values.ToList();
    }

    public static void Write(Session s, string command)
    {
        if (s.Proc.HasExited)
            throw new ArgumentException(
                $"terminal session '{s.Id}' has exited (exit code {s.Proc.ExitCode})");
        s.Proc.StandardInput.Write(command + "\n");
        s.Proc.StandardInput.Flush();
    }

    public Session Close(string? sessionId)
    {
        var s = Get(sessionId);
        try { if (!s.Proc.HasExited) s.Proc.Kill(entireProcessTree: true); } catch { }
        try { s.Proc.WaitForExit(3000); } catch { }
        lock (_gate) _sessions.Remove(s.Id);
        return s;
    }
}

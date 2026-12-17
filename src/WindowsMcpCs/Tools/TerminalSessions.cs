using System.Diagnostics;
using System.Text;

namespace WindowsMcpCs.Tools;

/// <summary>
/// Persistent terminal sessions: cwd/environment survive across sends
/// because one shell process is kept. Visible mirror/interactive windows
/// of the Python version are not reproduced; visible=true is accepted
/// and reported as not mirrored instead of silently pretending.
/// </summary>
internal sealed class TerminalSessions
{
    internal sealed class Session
    {
        public required string Id;
        public required string Name;
        public required Process Proc;
        public StringBuilder Buffer = new();
        public object Gate = new();
        public DateTimeOffset Started = DateTimeOffset.Now;
    }

    private readonly Dictionary<string, Session> _sessions = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private int _counter;

    public Session Start(string shell, string? cwd, string? name)
    {
        var isPs = shell.Contains("powershell", StringComparison.OrdinalIgnoreCase) ||
                   shell.Contains("pwsh", StringComparison.OrdinalIgnoreCase);
        var psi = new ProcessStartInfo
        {
            FileName = isPs ? "powershell.exe" : "cmd.exe",
            Arguments = isPs ? "-NoLogo -NoProfile -ExecutionPolicy Bypass" : "/Q",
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
        string id;
        lock (_gate) id = "term-" + (++_counter);
        var session = new Session { Id = id, Name = name ?? id, Proc = proc };
        void Pump(StreamReader reader) => _ = Task.Run(() =>
        {
            var buf = new char[4096];
            int n;
            while ((n = reader.Read(buf, 0, buf.Length)) > 0)
                lock (session.Gate) session.Buffer.Append(buf, 0, n);
        });
        Pump(proc.StandardOutput);
        Pump(proc.StandardError);
        lock (_gate) _sessions[id] = session;
        return session;
    }

    public Session Get(string id)
    {
        lock (_gate)
            return _sessions.TryGetValue(id, out var s)
                ? s : throw new ArgumentException($"unknown terminal session: {id}");
    }

    public List<Session> List()
    {
        lock (_gate) return _sessions.Values.ToList();
    }

    public bool Close(string id)
    {
        Session? s;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(id, out s)) return false;
            _sessions.Remove(id);
        }
        try { if (!s.Proc.HasExited) s.Proc.Kill(entireProcessTree: true); } catch { }
        s.Proc.Dispose();
        return true;
    }

    public static string Read(Session s, int offset)
    {
        lock (s.Gate)
        {
            var text = s.Buffer.ToString();
            return offset >= text.Length ? "" : text[offset..];
        }
    }

    public static int Length(Session s)
    {
        lock (s.Gate) return s.Buffer.Length;
    }
}

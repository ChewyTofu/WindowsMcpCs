using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using WindowsMcpCs.Mcp;

namespace WindowsMcpCs.Tools;

/// <summary>
/// Integration point for MCP progress notifications while a PowerShell
/// command runs (tools/_shell_progress.py). Core sets
/// <see cref="Current"/> for a call that carried a progressToken; the
/// handler receives (elapsedSecondsRoundedToTenths, message) every 15s.
/// Without a handler the command runs exactly as before.
/// </summary>
public static class ShellProgress
{
    public static readonly AsyncLocal<Func<double, string, Task>?> Current = new();
}

/// <summary>
/// Port of powershell/service.py + powershell/utils.py: pwsh preferred,
/// -EncodedCommand, repaired environment/PATH, home cwd, stdin from NUL,
/// no -ExecutionPolicy Bypass, CLIXML stderr decoding, stdout preferred
/// over stderr, CTRL_BREAK then kill of console-sharing descendants only.
/// </summary>
internal static class PowerShellRunner
{
    public const long CommandTimedOut = -1;
    private const double GracePeriodSeconds = 2.0;
    private const double PipeDrainSeconds = 0.5;

    // ---------- quoting (powershell/utils.py) ----------

    private static readonly char[] SingleQuotes =
        ['\'', '\u2018', '\u2019', '\u201a', '\u201b'];

    public static string PsQuote(string value)
    {
        var sb = new StringBuilder("'");
        foreach (var c in value)
        {
            sb.Append(c);
            if (SingleQuotes.Contains(c)) sb.Append(c);
        }
        return sb.Append('\'').ToString();
    }

    public static string PsQuoteForXml(string value)
    {
        var escaped = value
            .Replace("&", "&amp;")
            .Replace("<", "&lt;")
            .Replace(">", "&gt;")
            .Replace("\"", "&quot;")
            .Replace("'", "&apos;");
        return PsQuote(escaped);
    }

    // ---------- CLIXML (powershell/utils.py decode_clixml) ----------

    private const string ClixmlMarker = "#< CLIXML";
    private static readonly Regex ClixmlDocument =
        new(@"<Objs\b.*?</Objs>", RegexOptions.Singleline);
    private static readonly Regex ClixmlEscape =
        new(@"_x([0-9A-Fa-f]{4})_");

    public static string DecodeClixml(string text)
    {
        if (!text.Contains(ClixmlMarker)) return text;
        // Python: replace the first "#< CLIXML\r\n", then the first
        // remaining bare marker.
        text = ReplaceFirst(text, ClixmlMarker + "\r\n", "");
        text = ReplaceFirst(text, ClixmlMarker, "");
        return ClixmlDocument.Replace(text, match =>
        {
            try
            {
                var root = XElement.Parse(match.Value);
                var sb = new StringBuilder();
                foreach (var node in root.Elements())
                {
                    if (node.Name.LocalName == "S")
                        sb.Append(ClixmlUnescape(node.Value));
                }
                return sb.ToString();
            }
            catch
            {
                return match.Value;
            }
        });
    }

    private static string ReplaceFirst(string text, string oldValue,
        string newValue)
    {
        var idx = text.IndexOf(oldValue, StringComparison.Ordinal);
        return idx < 0 ? text
            : text[..idx] + newValue + text[(idx + oldValue.Length)..];
    }

    private static string ClixmlUnescape(string text) =>
        PyText.RepairSurrogates(ClixmlEscape.Replace(text,
            m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString()));

    // ---------- output cap (tools/shell.py cap_output) ----------

    public static string CapOutput(string text, int maxOutput)
    {
        if (maxOutput <= 0 || text.Length <= maxOutput) return text;
        if (maxOutput < 5) return text[..maxOutput];

        string MakeMarker(long omitted) =>
            $"\n...[Output truncated: {PyText.Grouped(omitted)} of " +
            $"{PyText.Grouped(text.Length)} characters omitted. " +
            "Re-run the command writing its output to a file (for example " +
            "'... | Out-File -Encoding utf8 <path>') and read that file in parts with " +
            "the FileSystem tool's offset/limit, or raise max_output (0 disables " +
            "capping).]...\n";

        var marker = MakeMarker(text.Length);
        if (marker.Length + 2 > maxOutput) marker = "...";
        var budget = maxOutput - marker.Length;
        var head = Math.Max(budget * 2 / 5, 1);
        var tail = budget - head;
        if (marker != "...") marker = MakeMarker(text.Length - head - tail);
        return text[..head] + marker + text[^tail..];
    }

    // ---------- environment (powershell/service.py _prepare_env) ----------

    private const string FallbackPathExt =
        ".COM;.EXE;.BAT;.CMD;.VBS;.VBE;.JS;.JSE;.WSF;.WSH;.MSC;.CPL;.PY;.PYW";

    private static (Dictionary<string, string> Vars, string Path, string PathExt)
        ReadRegEnv(IntPtr hive, string subKey)
    {
        var vars = new Dictionary<string, string>();
        var path = "";
        var pathext = "";
        foreach (var (name, value, type) in
                 WinNative.ReadRegistryValues(hive, subKey))
        {
            if (type is not (1 or 2)) continue;
            var v = type == 2
                ? Environment.ExpandEnvironmentVariables(value)
                : value;
            if (name.Equals("PATH", StringComparison.OrdinalIgnoreCase))
                path = v;
            else if (name.Equals("PATHEXT", StringComparison.OrdinalIgnoreCase))
                pathext = v;
            else
                vars[name] = v;
        }
        return (vars, path, pathext);
    }

    internal static string DedupPath(params string[] segments)
    {
        var seen = new HashSet<string>();
        var kept = new List<string>();
        foreach (var p in string.Join(";", segments.Where(s => s.Length > 0))
                     .Split(';'))
        {
            var norm = p.ToLowerInvariant().TrimEnd('\\');
            if (norm.Length > 0 && seen.Add(norm)) kept.Add(p);
        }
        return string.Join(";", kept);
    }

    internal static Dictionary<string, string> PrepareEnv()
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry e in
                 Environment.GetEnvironmentVariables())
            env[(string)e.Key] = (string?)e.Value ?? "";

        // uv pins its interpreter with PYTHONHOME; leaking it breaks other
        // Pythons found on PATH inside the shell (#350).
        env.Remove("PYTHONHOME");

        try
        {
            var (machineVars, machinePath, machinePathExt) = ReadRegEnv(
                WinNative.HkeyLocalMachine,
                @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment");
            var (userVars, userPath, userPathExt) = ReadRegEnv(
                WinNative.HkeyCurrentUser, "Environment");

            var registryVars = new Dictionary<string, (string, string)>(
                StringComparer.OrdinalIgnoreCase);
            foreach (var kv in machineVars) registryVars[kv.Key] = (kv.Key, kv.Value);
            foreach (var kv in userVars) registryVars[kv.Key] = (kv.Key, kv.Value);
            foreach (var (name, value) in registryVars.Values)
            {
                if (!env.TryGetValue(name, out var existing) ||
                    existing.Length == 0)
                    env[name] = value;
            }

            if (machinePath.Length > 0 || userPath.Length > 0)
                env["PATH"] = DedupPath(
                    env.GetValueOrDefault("PATH", ""), machinePath, userPath);

            var effectivePathExt = userPathExt.Length > 0
                ? userPathExt : machinePathExt;
            if (effectivePathExt.Length > 0 &&
                !env.GetValueOrDefault("PATHEXT", "")
                    .Contains(".EXE", StringComparison.OrdinalIgnoreCase))
                env["PATHEXT"] = effectivePathExt;
        }
        catch
        {
            if (!env.GetValueOrDefault("PATHEXT", "")
                    .Contains(".EXE", StringComparison.OrdinalIgnoreCase))
                env["PATHEXT"] = FallbackPathExt;
        }

        if (env.GetValueOrDefault("COMPUTERNAME", "").Length == 0)
        {
            var name = WinNative.ComputerName();
            if (name.Length > 0) env["COMPUTERNAME"] = name;
        }
        if (env.GetValueOrDefault("USERNAME", "").Length == 0)
        {
            var name = WinNative.UserName();
            if (name.Length > 0) env["USERNAME"] = name;
        }

        var profile = Environment.GetFolderPath(
            Environment.SpecialFolder.UserProfile);
        env.TryAdd("USERPROFILE", profile);
        var drive = Path.GetPathRoot(profile)?.TrimEnd('\\') ?? "";
        env.TryAdd("HOMEDRIVE", drive);
        env.TryAdd("HOMEPATH",
            profile.Length > drive.Length ? profile[drive.Length..] : "\\");
        env.TryAdd("USERDOMAIN", env.GetValueOrDefault("COMPUTERNAME", ""));
        return env;
    }

    // ---------- shell resolution (_resolve_shell) ----------

    private static string? Which(string name, string? searchPath, string pathExt)
    {
        var extensions = name.Contains('.')
            ? new[] { "" }
            : pathExt.Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Prepend("").ToArray();
        if (name.Contains('\\') || name.Contains('/'))
        {
            foreach (var ext in extensions)
                if (File.Exists(name + ext)) return name + ext;
            return null;
        }
        foreach (var dir in (searchPath ?? "").Split(
                     ';', StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var ext in extensions)
            {
                var candidate = Path.Combine(dir.Trim('"'), name + ext);
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }

    internal static string ResolveShell(string? shell,
        IReadOnlyDictionary<string, string> env)
    {
        var searchPath = env.GetValueOrDefault("PATH");
        var pathExt = env.GetValueOrDefault("PATHEXT", FallbackPathExt);
        var names = shell != null
            ? new[] { shell }
            : new[] { "pwsh", "powershell" };
        foreach (var name in names)
        {
            var found = Which(name, searchPath, pathExt);
            if (found != null) return found;
        }
        if (shell != null &&
            !Path.GetFileNameWithoutExtension(shell)
                .Equals("powershell", StringComparison.OrdinalIgnoreCase))
            return shell;
        var systemRoot = env.GetValueOrDefault("SystemRoot",
            Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows");
        return Path.Combine(systemRoot, "System32", "WindowsPowerShell",
            "v1.0", "powershell.exe");
    }

    // ---------- kill_command_tree ----------

    private static readonly HashSet<string> ConsoleHosts =
        new(StringComparer.OrdinalIgnoreCase) { "conhost.exe", "openconsole.exe" };

    private static bool IsGuiProgram(int pid)
    {
        try
        {
            var exe = WinNative.ProcessImagePath(pid);
            if (exe == null) return false;
            using var fs = File.OpenRead(exe);
            var dos = new byte[64];
            if (fs.Read(dos, 0, 64) < 64 || dos[0] != (byte)'M' || dos[1] != (byte)'Z')
                return false;
            fs.Seek(BitConverter.ToInt32(dos, 60), SeekOrigin.Begin);
            var nt = new byte[4 + 20 + 70];
            var read = fs.Read(nt, 0, nt.Length);
            if (read < 94 || nt[0] != (byte)'P' || nt[1] != (byte)'E' ||
                nt[2] != 0 || nt[3] != 0)
                return false;
            return BitConverter.ToUInt16(nt, 92) == 2; // WINDOWS_GUI
        }
        catch
        {
            return false;
        }
    }

    /// <summary>End the command and the console programs sharing its
    /// console; GUI/detached programs it started keep running (#584).</summary>
    public static void KillCommandTree(int pid)
    {
        var all = WinNative.SnapshotProcesses();
        var byParent = all.GroupBy(p => p.ParentPid)
            .ToDictionary(g => g.Key, g => g.ToList());
        var victims = new List<int> { pid };
        if (byParent.TryGetValue(pid, out var children))
        {
            foreach (var child in children)
            {
                if (RunsOnItsOwn(child, byParent)) continue;
                victims.Add(child.Pid);
                AddDescendants(child.Pid, byParent, victims);
            }
        }
        foreach (var victim in victims)
            WinNative.TerminateByPid(victim);
    }

    private static bool RunsOnItsOwn(ProcessEntry process,
        Dictionary<int, List<ProcessEntry>> byParent)
    {
        if (ConsoleHosts.Contains(process.Name)) return false;
        if (byParent.TryGetValue(process.Pid, out var kids) &&
            kids.Any(k => ConsoleHosts.Contains(k.Name)))
            return true;
        return IsGuiProgram(process.Pid);
    }

    private static void AddDescendants(int pid,
        Dictionary<int, List<ProcessEntry>> byParent, List<int> into)
    {
        if (!byParent.TryGetValue(pid, out var kids)) return;
        foreach (var kid in kids)
        {
            into.Add(kid.Pid);
            AddDescendants(kid.Pid, byParent, into);
        }
    }

    // ---------- pipe reader (_PipeReader) ----------

    internal sealed class PipeReader
    {
        private readonly List<byte[]> _chunks = [];
        private readonly object _gate = new();
        private bool _keep = true;
        private readonly Task _task;
        private readonly Action<byte[]>? _onChunk;

        public PipeReader(FileStream stream, Action<byte[]>? onChunk = null)
        {
            _onChunk = onChunk;
            _task = Task.Run(() =>
            {
                var buf = new byte[65536];
                try
                {
                    int n;
                    while ((n = stream.Read(buf, 0, buf.Length)) > 0)
                    {
                        var chunk = buf[..n];
                        bool keep;
                        lock (_gate)
                        {
                            keep = _keep;
                            if (keep) _chunks.Add(chunk);
                        }
                        if (keep) Notify(chunk);
                    }
                }
                catch { /* pipe closed */ }
                finally
                {
                    try { stream.Dispose(); } catch { }
                }
            });
        }

        private void Notify(byte[] chunk)
        {
            if (_onChunk == null) return;
            try { _onChunk(chunk); }
            catch { /* progress callback must not stop the drain */ }
        }

        public async Task JoinUntil(DateTimeOffset deadline)
        {
            var remaining = deadline - DateTimeOffset.Now;
            if (remaining <= TimeSpan.Zero) return;
            try { await _task.WaitAsync(remaining); }
            catch (TimeoutException) { }
        }

        public void StopKeeping()
        {
            lock (_gate) _keep = false;
        }

        public string TakeOutput()
        {
            byte[] data;
            lock (_gate)
            {
                _keep = false;
                data = _chunks.SelectMany(c => c).ToArray();
                _chunks.Clear();
            }
            var text = new UTF8Encoding(false, false).GetString(data);
            // Universal newlines, as a text-mode pipe gives them. A final
            // partial character (pipe held by another program) decodes to
            // U+FFFD here where Python keeps it pending; negligible.
            return text.Replace("\r\n", "\n").Replace("\r", "\n");
        }
    }

    // ---------- execute_command ----------

    /// <summary>Run a command; returns (output, status) where status is
    /// <see cref="CommandTimedOut"/> (-1) on timeout, else the exit code.</summary>
    public static async Task<(string Output, long Status)> ExecuteAsync(
        string command, int timeout = 10, string? shell = null,
        Action<string, byte[]>? onOutput = null)
    {
        string? resolvedShell = shell;
        var startedAt = Stopwatch.StartNew();
        try
        {
            var utf8Command =
                "$OutputEncoding = [System.Text.Encoding]::UTF8; " +
                "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; " +
                command;
            var encoded = Convert.ToBase64String(
                Encoding.Unicode.GetBytes(utf8Command));
            var env = PrepareEnv();
            env["NO_COLOR"] = "1";
            resolvedShell = ResolveShell(shell, env);

            var args = new List<string> { "-NoProfile" };
            var shellName = Path.GetFileNameWithoutExtension(resolvedShell)
                .ToLowerInvariant();
            if (shellName == "powershell")
            {
                args.Add("-OutputFormat");
                args.Add("Text");
            }
            args.Add("-EncodedCommand");
            args.Add(encoded);

            var home = Environment.GetFolderPath(
                Environment.SpecialFolder.UserProfile);
            using var proc = WinProcessLauncher.Start(
                resolvedShell, args, cwd: home, env: env,
                stdin: StdInMode.DevNull,
                stdout: StdOutMode.Pipe, stderr: StdErrMode.Pipe,
                noWindow: true, newProcessGroup: true);

            using var killable = Killable.Register(
                $"process: PowerShell command process (pid {proc.Pid})",
                () =>
                {
                    KillCommandTree(proc.Pid);
                    return Task.FromResult(proc.Wait(2000));
                });

            var stdoutReader = new PipeReader(proc.Stdout!,
                onOutput == null ? null : chunk => onOutput("stdout", chunk));
            var stderrReader = new PipeReader(proc.Stderr!,
                onOutput == null ? null : chunk => onOutput("stderr", chunk));

            async Task<(string, string)> CollectOutput()
            {
                var deadline = DateTimeOffset.Now +
                               TimeSpan.FromSeconds(PipeDrainSeconds);
                await stdoutReader.JoinUntil(deadline);
                await stderrReader.JoinUntil(deadline);
                stdoutReader.StopKeeping();
                stderrReader.StopKeeping();
                return (stdoutReader.TakeOutput(), stderrReader.TakeOutput());
            }

            try
            {
                if (!await proc.WaitAsync(TimeSpan.FromSeconds(timeout)))
                {
                    // Graceful stop first: CTRL_BREAK to the process group.
                    WinNative.GenerateConsoleCtrlEvent(
                        WinNative.CtrlBreakEvent, (uint)proc.Pid);
                    if (!await proc.WaitAsync(
                            TimeSpan.FromSeconds(GracePeriodSeconds)))
                    {
                        KillCommandTree(proc.Pid);
                        await proc.WaitAsync(
                            TimeSpan.FromSeconds(GracePeriodSeconds));
                    }
                    var (partialOut, partialErr) = await CollectOutput();
                    var elapsed = startedAt.Elapsed.TotalSeconds;
                    var chunks = new[] { partialOut, partialErr }
                        .Select(s => DecodeClixml(s).Trim())
                        .Where(s => s.Length > 0)
                        .ToList();
                    var message =
                        $"Command execution timed out after {elapsed:F1}s " +
                        $"(timeout limit: {timeout}s)";
                    message += chunks.Count > 0
                        ? $". Output collected before the timeout:\n" +
                          string.Join("\n", chunks)
                        : ". No output was collected before the timeout.";
                    return (message, CommandTimedOut);
                }
            }
            catch (Exception)
            {
                stdoutReader.StopKeeping();
                stderrReader.StopKeeping();
                KillCommandTree(proc.Pid);
                throw;
            }

            var (stdout, stderr) = await CollectOutput();
            var exitCode = proc.ExitCode ?? 0;
            var output = stdout.Length > 0 ? stdout : DecodeClixml(stderr);
            if (exitCode != 0 && output.Contains("Access is denied") &&
                !WinNative.IsElevated())
            {
                output +=
                    "\n\nHINT: This command may require an elevated " +
                    "(Administrator) terminal. The Windows-MCP server is " +
                    "currently running at a lower integrity level.";
            }
            return (output, exitCode);
        }
        catch (Exception e)
        {
            var (type, message) = e is Win32Exception wex
                ? (wex.NativeErrorCode == 2 ? "FileNotFoundError" : "OSError",
                   $"[WinError {wex.NativeErrorCode}] {wex.Message}")
                : (e.GetType().Name, e.Message);
            return ($"Command execution failed: {type}: {message} " +
                    $"(shell: {resolvedShell})", 1);
        }
    }

    // ---------- progress tail (tools/_shell_progress.py) ----------

    internal sealed class OutputTail
    {
        public const int MaxLines = 5;
        public const int MaxLineChars = 200;
        private readonly List<string> _lines = [];
        private readonly Dictionary<string, string> _partial = new();
        private readonly Dictionary<string, Decoder> _decoders = new();
        private readonly HashSet<string> _skipped = [];
        private readonly object _gate = new();

        public void Feed(string stream, byte[] chunk)
        {
            lock (_gate)
            {
                if (_skipped.Contains(stream)) return;
                if (!_decoders.TryGetValue(stream, out var decoder))
                    _decoders[stream] = decoder =
                        new UTF8Encoding(false, false).GetDecoder();
                var chars = new char[chunk.Length + 4];
                var count = decoder.GetChars(chunk, 0, chunk.Length,
                    chars, 0, flush: false);
                var text = _partial.GetValueOrDefault(stream, "") +
                           new string(chars, 0, count);
                if (stream == "stderr" && text.Contains(ClixmlMarker))
                {
                    var prefix = text.Split(ClixmlMarker)[0]
                        .Replace("\r\n", "\n").Replace("\r", "\n");
                    foreach (var line in prefix.Split('\n')[..^1])
                        Add(line);
                    _skipped.Add(stream);
                    _partial.Remove(stream);
                    return;
                }
                var parts = text.Replace("\r\n", "\n").Replace("\r", "\n")
                    .Split('\n');
                foreach (var line in parts[..^1]) Add(line);
                var partial = parts[^1];
                _partial[stream] = partial.Length > MaxLineChars * 4
                    ? partial[^(MaxLineChars * 4)..]
                    : partial;
            }
        }

        private void Add(string line)
        {
            line = line.TrimEnd();
            if (line.Length == 0) return;
            if (line.Length > MaxLineChars)
                line = "..." + line[^(MaxLineChars - 3)..];
            _lines.Add(line);
            if (_lines.Count > MaxLines) _lines.RemoveAt(0);
        }

        public List<string> Lines()
        {
            lock (_gate) return [.. _lines];
        }
    }

    internal static string FormatProgressMessage(double elapsed, double timeout,
        List<string> lines)
    {
        var message =
            $"PowerShell command running for {elapsed:F0}s (timeout {PyText.FloatStr(timeout)}s)";
        return lines.Count == 0
            ? message + "; no output yet."
            : message + ". Last output:\n" + string.Join("\n", lines);
    }
}

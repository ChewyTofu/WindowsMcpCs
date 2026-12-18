using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using WindowsMcpCs.Mcp;

namespace WindowsMcpCs.Tools;

/// <summary>
/// Port of tools/terminal.py: persistent cmd/PowerShell sessions, name is
/// the session_id, capped output buffer with absolute offsets and an
/// incremental read cursor, stderr merged into stdout in write order,
/// visible mirror (one-way cmd window tailing a log) and interactive
/// (the shell's real console, driven through a helper process attached
/// to that console) windows.
/// </summary>
internal sealed class TerminalSessions
{
    internal const int MaxBufferChars = 1_000_000;
    internal const int MaxReturnChars = 50_000;
    private static readonly UTF8Encoding Utf8NoBom = new(false, false);

    internal sealed class Session
    {
        public required string Id;
        public required string Shell;
        public string? Cwd;
        public required WinProcess Proc;
        public bool Visible;
        public string WindowMode = "mirror";
        public WinProcess? Viewer;
        public WinProcess? Helper;
        public string? MirrorPath;
        public string? EventPath;
        public double CreatedAt =
            (DateTimeOffset.UtcNow - DateTimeOffset.UnixEpoch).TotalSeconds;
        public StringBuilder Buffer = new();
        public int BaseOffset;
        public int ReadCursor;
        public DateTimeOffset LastOutputAt = DateTimeOffset.Now;
        public object Gate = new();
        public object MirrorGate = new();

        public int TotalOffset
        {
            get { lock (Gate) return BaseOffset + Buffer.Length; }
        }

        public void MirrorWrite(string text)
        {
            if (MirrorPath == null) return;
            try
            {
                lock (MirrorGate)
                    File.AppendAllText(MirrorPath, text, Utf8NoBom);
            }
            catch { /* mirror is best-effort */ }
        }

        public void Append(string text)
        {
            if (text.Length == 0) return;
            MirrorWrite(text);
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
                return Slice(Buffer.ToString(), BaseOffset, offset);
        }
    }

    /// <summary>slice_from: newest MaxReturnChars kept, offset may be
    /// negative (clamped to the buffer base, truncated) or past the end
    /// (empty text, offset reported as given).</summary>
    internal static (string Text, int Start, bool Truncated) Slice(
        string buffer, int baseOffset, int offset)
    {
        var truncated = offset < baseOffset;
        var start = Math.Max(offset, baseOffset);
        var index = Math.Min(start - baseOffset, buffer.Length);
        var text = buffer[index..];
        if (text.Length > MaxReturnChars)
        {
            var dropped = text.Length - MaxReturnChars;
            text = text[dropped..];
            start += dropped;
            truncated = true;
        }
        return (text, start, truncated);
    }

    private readonly Dictionary<string, Session> _sessions = new();
    private readonly object _gate = new();

    /// <summary>window_mode='interactive' alone implies visible=true;
    /// only an explicit visible=false conflicts with it. Omitted visible
    /// with mirror stays hidden.</summary>
    internal static bool ResolveVisible(string windowModeKey, bool? visible)
    {
        if (windowModeKey == "interactive" && visible == false)
            throw new ArgumentException(
                "window_mode='interactive' conflicts with visible=false; " +
                "omit visible or set visible=true");
        return visible ?? windowModeKey == "interactive";
    }

    private static string WindowTitle(string sessionId, string windowMode)
    {
        var title = $"Windows-MCP Terminal {sessionId} ({windowMode})";
        return new string(title.Where(c => !"&|<>^%\"".Contains(c)).ToArray());
    }

    public Session Start(string? shell, string? cwd, string? name,
        bool? visible = null, string? windowMode = "mirror")
    {
        var shellKey = (string.IsNullOrEmpty(shell) ? "cmd" : shell)
            .Trim().ToLowerInvariant();
        if (shellKey is not ("cmd" or "powershell"))
            throw new ArgumentException(
                $"unknown shell {PyText.Repr(shell ?? "")}; use one of " +
                "['cmd', 'powershell']");
        if (cwd != null && !Directory.Exists(cwd))
            throw new ArgumentException($"cwd is not a directory: {cwd}");
        var windowModeKey = (string.IsNullOrEmpty(windowMode)
            ? "mirror" : windowMode).Trim().ToLowerInvariant();
        if (windowModeKey is not ("mirror" or "interactive"))
            throw new ArgumentException(
                $"unknown window_mode {PyText.Repr(windowMode ?? "")}; use " +
                "'mirror' or 'interactive'");
        var visibleValue = ResolveVisible(windowModeKey, visible);
        var sessionId = (name ?? "").Trim();
        if (sessionId.Length == 0)
            sessionId = Guid.NewGuid().ToString("N")[..12];

        Session session;
        lock (_gate)
        {
            if (_sessions.TryGetValue(sessionId, out var existing) &&
                !existing.Proc.HasExited)
            {
                if (existing.Helper is { HasExited: true } deadHelper)
                    throw new ArgumentException(
                        $"terminal session {PyText.Repr(sessionId)} is broken: " +
                        $"its interactive console helper has exited " +
                        $"(exit code {deadHelper.ExitCode}) while the shell " +
                        "is still running, so send cannot reach it; close " +
                        "the session (mode='close') and then start it again");
                throw new ArgumentException(
                    $"terminal session {PyText.Repr(sessionId)} is already running");
            }
            var interactive = visibleValue && windowModeKey == "interactive";
            var (file, args) = shellKey == "powershell"
                ? ("powershell.exe",
                   new[] { "-NoLogo", "-NoExit", "-NoProfile" })
                : ("cmd.exe", new[] { "/Q" });
            var proc = interactive
                ? WinProcessLauncher.Start(file, args, cwd: cwd,
                    newConsole: true, showNoActivate: true,
                    title: WindowTitle(sessionId, "interactive"))
                : WinProcessLauncher.Start(file, args, cwd: cwd,
                    stdin: StdInMode.Pipe, stdout: StdOutMode.Pipe,
                    stderr: StdErrMode.MergeWithStdout, noWindow: true);
            session = new Session
            {
                Id = sessionId, Shell = shellKey, Cwd = cwd, Proc = proc,
                Visible = visibleValue, WindowMode = windowModeKey,
            };
            if (visibleValue)
            {
                try
                {
                    if (interactive) OpenConsoleHelper(session);
                    else OpenMirror(session);
                }
                catch
                {
                    proc.Terminate();
                    throw;
                }
            }
            _sessions[sessionId] = session;
        }
        var readerStream = session.Helper?.Stdout ?? session.Proc.Stdout;
        if (readerStream != null)
            _ = Task.Run(() => Reader(session, readerStream));
        InstallShellIntegration(session);
        return session;
    }

    private static void OpenMirror(Session session)
    {
        var path = Path.Combine(Path.GetTempPath(),
            $"windows-mcp-terminal-{session.Id}-{Guid.NewGuid():N}.log");
        File.WriteAllText(path,
            $"Windows-MCP Terminal session {session.Id} ({session.Shell})\n" +
            "Mirror window: commands and output appear here live.\n" +
            "Typing here does not reach the session; " +
            "closing this window only stops watching.\n",
            Utf8NoBom);
        session.MirrorPath = path;
        // Follower: reopens the log every poll (a handle that read to EOF
        // never sees appended data on Windows) and writes new bytes to
        // the mirror console.
        var script =
            $"$path = {PowerShellRunner.PsQuote(path)}\n" +
            "$pos = 0\n" +
            "$out = [Console]::OpenStandardOutput()\n" +
            "while ($true) {\n" +
            "  try {\n" +
            "    $fs = [IO.File]::Open($path, 'Open', 'Read', 'ReadWrite')\n" +
            "    try {\n" +
            "      if ($fs.Length -gt $pos) {\n" +
            "        $fs.Position = $pos\n" +
            "        $buf = New-Object byte[] ($fs.Length - $pos)\n" +
            "        $n = $fs.Read($buf, 0, $buf.Length)\n" +
            "        if ($n -gt 0) { $out.Write($buf, 0, $n); $out.Flush(); $pos += $n }\n" +
            "      }\n" +
            "    } finally { $fs.Dispose() }\n" +
            "  } catch {}\n" +
            "  Start-Sleep -Milliseconds 200\n" +
            "}\n";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var batPath = path + ".bat";
        File.WriteAllText(batPath,
            "@echo off\r\n" +
            "chcp 65001 >nul\r\n" +
            $"title {WindowTitle(session.Id, "mirror")}\r\n" +
            $"powershell.exe -NoProfile -EncodedCommand {encoded}\r\n",
            Encoding.ASCII);
        session.Viewer = WinProcessLauncher.Start(
            "cmd.exe", ["/k", Path.GetFileName(batPath)],
            cwd: Path.GetDirectoryName(batPath), newConsole: true,
            showNoActivate: true);
    }

    private static void OpenConsoleHelper(Session session)
    {
        var script = ConsoleHelperScript(session.Proc.Pid);
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var powershell = Path.Combine(
            Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows",
            "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        session.Helper = WinProcessLauncher.Start(
            powershell, ["-NoProfile", "-EncodedCommand", encoded],
            stdin: StdInMode.Pipe, stdout: StdOutMode.Pipe,
            stderr: StdErrMode.DevNull, noWindow: true);
    }

    /// <summary>Helper attached to the interactive shell's console:
    /// injects stdin lines as key events, reads completed screen lines
    /// back to stdout. Same algorithm as the Python helper. The embedded
    /// C# must stay C# 5 compatible: Windows PowerShell 5.1 Add-Type
    /// uses the old compiler and rejects e.g. 'out var', which killed
    /// the helper at startup ('The pipe is being closed.' on send).</summary>
    private static string ConsoleHelperScript(int shellPid) => $$"""
        $src = @'
        using System;
        using System.IO;
        using System.Runtime.InteropServices;
        using System.Text;
        using System.Threading;
        public static class ConsoleHelper
        {
            [DllImport("kernel32.dll")] static extern bool FreeConsole();
            [DllImport("kernel32.dll", SetLastError = true)]
            static extern bool AttachConsole(uint pid);
            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            static extern IntPtr CreateFileW(string name, uint access,
                uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);
            [StructLayout(LayoutKind.Sequential)]
            struct Coord { public short X, Y; }
            [StructLayout(LayoutKind.Sequential)]
            struct SmallRect { public short Left, Top, Right, Bottom; }
            [StructLayout(LayoutKind.Sequential)]
            struct ScreenInfo
            {
                public Coord Size, Cursor;
                public ushort Attributes;
                public SmallRect Window;
                public Coord MaxWindow;
            }
            [StructLayout(LayoutKind.Explicit)]
            struct InputRecord
            {
                [FieldOffset(0)] public ushort EventType;
                [FieldOffset(4)] public int KeyDown;
                [FieldOffset(8)] public ushort Repeat;
                [FieldOffset(10)] public ushort Vk;
                [FieldOffset(12)] public ushort Scan;
                [FieldOffset(14)] public char UnicodeChar;
                [FieldOffset(16)] public uint Control;
            }
            [DllImport("kernel32.dll", SetLastError = true)]
            static extern bool GetConsoleScreenBufferInfo(IntPtr handle,
                out ScreenInfo info);
            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            static extern bool ReadConsoleOutputCharacterW(IntPtr handle,
                char[] buf, uint len, Coord coord, out uint read);
            [DllImport("kernel32.dll", SetLastError = true)]
            static extern bool WriteConsoleInputW(IntPtr handle,
                InputRecord[] records, uint len, out uint written);
            [DllImport("kernel32.dll", SetLastError = true)]
            static extern bool FlushConsoleInputBuffer(IntPtr handle);
            static IntPtr hin, hout;
            static void Inject(string text)
            {
                // Before every agent command: drop queued keys, then
                // Esc clears anything already typed on the prompt line
                // (flush alone cannot remove consumed line-edit input,
                // e.g. a stray "df" turning echo into "dfecho"). This
                // deliberately deletes input the person typed but had
                // not submitted yet; that tradeoff keeps agent commands
                // from merging with stray keys.
                FlushConsoleInputBuffer(hin);
                text = "\u001b" + text;
                var records = new InputRecord[text.Length * 2];
                var i = 0;
                foreach (var ch in text)
                {
                    foreach (var down in new[] { true, false })
                    {
                        records[i++] = new InputRecord
                        {
                            EventType = 1,
                            KeyDown = down ? 1 : 0,
                            Repeat = 1,
                            Vk = ch == '\r' ? (ushort)0x0D
                                : ch == '\u001b' ? (ushort)0x1B : (ushort)0,
                            UnicodeChar = ch,
                        };
                    }
                }
                if (records.Length > 0)
                {
                    uint written;
                    WriteConsoleInputW(hin, records, (uint)records.Length,
                        out written);
                }
            }
            static string[] CompletedLines()
            {
                ScreenInfo info;
                if (!GetConsoleScreenBufferInfo(hout, out info))
                    return null;
                var width = info.Size.X;
                var cursorY = info.Cursor.Y;
                if (width <= 0 || cursorY <= 0) return new string[0];
                var start = Math.Max(0, cursorY - 2000);
                var lines = new string[cursorY - start];
                var buf = new char[width];
                for (var y = start; y < cursorY; y++)
                {
                    var coord = new Coord { X = 0, Y = (short)y };
                    uint read;
                    if (ReadConsoleOutputCharacterW(hout, buf, (uint)width,
                            coord, out read))
                        lines[y - start] = new string(buf, 0,
                            (int)Math.Min(read, (uint)width)).TrimEnd();
                    else
                        lines[y - start] = "";
                }
                return lines;
            }
            static bool IsPromptLine(string line)
            {
                if (!line.EndsWith(">")) return false;
                if (line == "PS>") return true;
                var body = line.StartsWith("PS ")
                    ? line.Substring(3) : line;
                return body.Length > 3 && char.IsLetter(body[0]) &&
                    body[1] == ':' && body[2] == '\\';
            }
            public static int Run(int shellPid)
            {
                FreeConsole();
                var attached = false;
                for (var i = 0; i < 50 && !attached; i++)
                {
                    attached = AttachConsole((uint)shellPid);
                    if (!attached) Thread.Sleep(100);
                }
                if (!attached) return 1;
                hin = CreateFileW("CONIN$", 0xC0000000, 3, IntPtr.Zero, 3, 0,
                    IntPtr.Zero);
                hout = CreateFileW("CONOUT$", 0xC0000000, 3, IntPtr.Zero, 3, 0,
                    IntPtr.Zero);
                if (hin == new IntPtr(-1) || hout == new IntPtr(-1)) return 1;
                var pump = new Thread(() =>
                {
                    var reader = new StreamReader(
                        Console.OpenStandardInput(), Encoding.UTF8);
                    string line;
                    while ((line = reader.ReadLine()) != null)
                        Inject(line + "\r");
                });
                pump.IsBackground = true;
                pump.Start();
                var stdout = Console.OpenStandardOutput();
                var prev = new string[0];
                var lastPromptY = -1;
                while (true)
                {
                    Thread.Sleep(200);
                    var cur = CompletedLines();
                    if (cur == null) break;
                    // Shell-integration completion for a real console:
                    // OSC sequences are stripped by the console host,
                    // so watch for the shell drawing a new prompt line
                    // and emit OSC 133;D into the session stream.
                    ScreenInfo promptInfo;
                    if (GetConsoleScreenBufferInfo(hout, out promptInfo) &&
                        promptInfo.Cursor.Y != lastPromptY &&
                        promptInfo.Cursor.Y > 0)
                    {
                        var width = promptInfo.Size.X;
                        var buf = new char[width];
                        var coord = new Coord
                            { X = 0, Y = promptInfo.Cursor.Y };
                        uint read;
                        if (width > 0 &&
                            ReadConsoleOutputCharacterW(hout, buf,
                                (uint)width, coord, out read))
                        {
                            var line = new string(buf, 0,
                                (int)Math.Min(read, (uint)width)).TrimEnd();
                            if (IsPromptLine(line))
                            {
                                lastPromptY = promptInfo.Cursor.Y;
                                var osc = Encoding.UTF8.GetBytes(
                                    "\u001b]133;D\u001b\\\n");
                                stdout.Write(osc, 0, osc.Length);
                                stdout.Flush();
                            }
                        }
                    }
                    var overlap = 0;
                    for (var k = Math.Min(prev.Length, cur.Length); k > 0; k--)
                    {
                        var match = true;
                        for (var j = 0; j < k; j++)
                            if (prev[prev.Length - k + j] != cur[j])
                            { match = false; break; }
                        if (match) { overlap = k; break; }
                    }
                    if (overlap < cur.Length)
                    {
                        var text = string.Join("\n", cur, overlap,
                            cur.Length - overlap) + "\n";
                        var bytes = Encoding.UTF8.GetBytes(text);
                        stdout.Write(bytes, 0, bytes.Length);
                        stdout.Flush();
                    }
                    prev = cur;
                }
                return 0;
            }
        }
        '@
        Add-Type -TypeDefinition $src
        exit [ConsoleHelper]::Run({{shellPid}})
        """;

    private static void Reader(Session session, FileStream stream)
    {
        var decoder = Utf8NoBom.GetDecoder();
        var bytes = new byte[65536];
        var chars = new char[65540];
        try
        {
            int n;
            while ((n = stream.Read(bytes, 0, bytes.Length)) > 0)
            {
                var count = decoder.GetChars(bytes, 0, n, chars, 0, false);
                if (count > 0)
                    session.Append(new string(chars, 0, count));
            }
        }
        catch { /* pipe closed on session close */ }
        finally
        {
            try
            {
                var count = decoder.GetChars([], 0, 0, chars, 0, true);
                if (count > 0)
                    session.Append(new string(chars, 0, count));
            }
            catch { }
            try { stream.Dispose(); } catch { }
        }
    }

    public static void Write(Session session, string command)
    {
        if (session.Proc.HasExited)
            throw new ArgumentException(
                $"terminal session {PyText.Repr(session.Id)} has exited " +
                $"(exit code {session.Proc.ExitCode})");
        if (session.Helper is { HasExited: true } helper)
            throw new ArgumentException(
                $"interactive console helper for session " +
                $"{PyText.Repr(session.Id)} has exited " +
                $"(exit code {helper.ExitCode}); the shell may still be " +
                "running but send cannot reach it; close the session " +
                "(mode='close') and then start it again");
        var target = session.Helper ?? session.Proc;
        var bytes = Utf8NoBom.GetBytes(command + "\n");
        target.Stdin!.Write(bytes, 0, bytes.Length);
        target.Stdin.Flush();
    }

    public Session Get(string? sessionId)
    {
        if (string.IsNullOrEmpty(sessionId))
            throw new ArgumentException("session_id is required for this mode");
        lock (_gate)
        {
            if (_sessions.TryGetValue(sessionId, out var session))
                return session;
        }
        throw new ArgumentException(
            $"no terminal session {PyText.Repr(sessionId)}");
    }

    public static JsonObject Status(Session session)
    {
        var exitCode = session.Proc.ExitCode;
        var helperExitCode = session.Helper?.ExitCode;
        return new JsonObject
        {
            ["session_id"] = session.Id,
            ["shell"] = session.Shell,
            ["cwd"] = session.Cwd,
            ["pid"] = session.Proc.Pid,
            // alive means the session can still be driven: an
            // interactive shell whose console helper died is not
            // alive even though the shell process still runs.
            ["alive"] = exitCode == null &&
                (session.Helper == null || helperExitCode == null),
            ["exit_code"] = exitCode == null ? null : JsonValue.Create(exitCode.Value),
            ["created_at"] = session.CreatedAt,
            ["visible"] = session.Visible,
            ["window_mode"] = session.WindowMode,
            ["viewer_pid"] = session.Viewer == null
                ? null : JsonValue.Create(session.Viewer.Pid),
            ["helper_pid"] = session.Helper == null
                ? null : JsonValue.Create(session.Helper.Pid),
            ["helper_alive"] = session.Helper == null
                ? null : JsonValue.Create(helperExitCode == null),
            ["helper_exit_code"] = helperExitCode == null
                ? null : JsonValue.Create(helperExitCode.Value),
            ["output_offset"] = session.TotalOffset,
            ["read_cursor"] = session.ReadCursor,
        };
    }

    /// <summary>Default completion timeout for send when neither
    /// timeout_seconds nor wait_seconds is given. Changeable per call;
    /// an explicit 0 means input-only (return immediately).</summary>
    internal const double DefaultSendTimeoutSeconds = 300;

    // Shell integration (OSC 133): the shell itself signals command
    // completion through its prompt, the same mechanism terminal shell
    // integration uses. PowerShell gets a prompt function that emits
    // OSC 133;D;<exit code> and appends the code to a per-session
    // event file (the event file is what interactive sessions use,
    // because a real console strips OSC sequences from its screen
    // buffer). cmd gets a PROMPT string emitting OSC 133;D and
    // OSC 133;A; cmd prompt strings have no exit-code code, so cmd
    // completion carries no exit code. In an interactive cmd console
    // the helper watches for the new prompt line and emits the same
    // OSC 133;D sequence into the session stream.
    internal static string PowerShellPromptFunction(string eventPath) =>
        "function prompt { $__wmcp_ok = $?; " +
        "$__wmcp_code = if ($__wmcp_ok) { 0 } " +
        "elseif ($null -ne $LASTEXITCODE) { $LASTEXITCODE } else { 1 }; " +
        "try { [IO.File]::AppendAllText(" +
        PowerShellRunner.PsQuote(eventPath) +
        ", \"D $__wmcp_code`n\") } catch { }; " +
        "$__wmcp_e = [char]27; " +
        "\"$__wmcp_e]133;D;$__wmcp_code$__wmcp_e\\$__wmcp_e]133;A" +
        "$__wmcp_e\\PS $($executionContext.SessionState.Path." +
        "CurrentLocation)> \" }";

    internal const string CmdPromptCommand =
        "prompt $E]133;D$E\\$E]133;A$E\\$P$G";

    private static readonly Regex Osc133 =
        new("\u001b\\]133;[^\u0007\u001b]*(?:\u0007|\u001b\\\\)",
            RegexOptions.Compiled);
    private static readonly Regex Osc133Done =
        new("\u001b\\]133;D(?:;(-?\\d+))?(?:\u0007|\u001b\\\\)",
            RegexOptions.Compiled);

    /// <summary>Completion signal in session output since a send:
    /// an OSC 133;D sequence, with exit code when the shell provides
    /// one (PowerShell yes, cmd no).</summary>
    internal static bool TryParseOscCompletion(
        string output, out int? exitCode)
    {
        exitCode = null;
        var match = Osc133Done.Match(output);
        if (!match.Success) return false;
        if (match.Groups[1].Success)
            exitCode = int.Parse(match.Groups[1].Value);
        return true;
    }

    /// <summary>Remove OSC 133 shell-integration sequences from text
    /// returned to the caller.</summary>
    internal static string StripOsc(string output) =>
        Osc133.Replace(output, "");

    private void InstallShellIntegration(Session session)
    {
        if (session.Shell == "powershell")
        {
            session.EventPath = Path.Combine(Path.GetTempPath(),
                $"windows-mcp-terminal-{session.Id}-" +
                $"{Guid.NewGuid():N}.events");
            File.WriteAllText(session.EventPath, "", Utf8NoBom);
            Write(session,
                "[Console]::OutputEncoding=[Text.Encoding]::UTF8");
            Write(session, PowerShellPromptFunction(session.EventPath));
        }
        else
        {
            Write(session, CmdPromptCommand);
        }
        // Wait for the first prompt signal so it cannot be mistaken
        // for the first command's completion. Best effort: a shell
        // that never signals still starts, sends then time out with
        // running=true instead of completing.
        var deadline = DateTimeOffset.Now.AddSeconds(5);
        while (DateTimeOffset.Now < deadline)
        {
            if (session.Proc.HasExited) break;
            if (CompletionSignalSeen(session, 0, 0, out _)) break;
            Thread.Sleep(50);
        }
    }

    private static long EventLength(Session session)
    {
        if (session.EventPath == null) return 0;
        try { return new FileInfo(session.EventPath).Length; }
        catch { return 0; }
    }

    private static bool CompletionSignalSeen(Session session,
        int startOffset, long eventOffset, out int? exitCode)
    {
        exitCode = null;
        if (session.EventPath != null &&
            EventLength(session) > eventOffset)
        {
            try
            {
                using var fs = new FileStream(session.EventPath,
                    FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                fs.Position = eventOffset;
                using var reader = new StreamReader(fs, Utf8NoBom);
                var text = reader.ReadToEnd();
                var lines = text.Split('\n')
                    .Where(line => line.StartsWith("D "));
                var last = lines.LastOrDefault();
                if (last != null &&
                    int.TryParse(last[2..].Trim(), out var code))
                {
                    exitCode = code;
                    return true;
                }
            }
            catch { /* event file momentarily unavailable */ }
        }
        var (output, _, _) = session.SliceFrom(startOffset);
        return TryParseOscCompletion(output, out exitCode);
    }

    /// <summary>Send one command and return when the shell signals
    /// completion through its prompt (OSC 133 shell integration
    /// installed at session start), with the new output and, for
    /// PowerShell, the command exit code. timeoutSeconds bounds the
    /// wait (default <see cref="DefaultSendTimeoutSeconds"/>); on
    /// timeout the output so far returns with completed=false,
    /// timed_out=true and the command still running. An explicit
    /// timeout of 0 is input-only and returns at once.</summary>
    public async Task<JsonObject> Send(string? sessionId, string? command,
        double timeoutSeconds = DefaultSendTimeoutSeconds)
    {
        if (command == null)
            throw new ArgumentException("command is required for mode 'send'");
        if (timeoutSeconds < 0 || double.IsNaN(timeoutSeconds) ||
            double.IsInfinity(timeoutSeconds))
            throw new ArgumentException(
                "timeout_seconds must be a finite number >= 0 " +
                "(0 means input-only, return immediately)");
        var session = Get(sessionId);
        using var killable = Killable.Register(
            $"terminal_session: terminal session {session.Id} " +
            $"(pid {session.Proc.Pid})",
            () =>
            {
                try { Close(session.Id); }
                catch (ArgumentException) { /* already closed */ }
                return Task.FromResult(session.Proc.HasExited);
            });
        var startOffset = session.TotalOffset;
        var eventOffset = EventLength(session);
        session.MirrorWrite($"> {command}\n");
        Write(session, command);
        var completed = false;
        var timedOut = false;
        int? commandExitCode = null;
        if (timeoutSeconds > 0)
        {
            var deadline = DateTimeOffset.Now +
                           TimeSpan.FromSeconds(timeoutSeconds);
            while (true)
            {
                if (CompletionSignalSeen(session, startOffset,
                        eventOffset, out var code))
                {
                    completed = true;
                    commandExitCode = code;
                    break;
                }
                if (session.Proc.HasExited)
                {
                    await Task.Delay(50);
                    if (CompletionSignalSeen(session, startOffset,
                            eventOffset, out code))
                        commandExitCode = code;
                    else
                        commandExitCode = (int?)session.Proc.ExitCode;
                    completed = true;
                    break;
                }
                if (session.Helper is { HasExited: true })
                    break;
                if (DateTimeOffset.Now >= deadline)
                {
                    timedOut = true;
                    break;
                }
                await Task.Delay(50);
            }
        }
        var (text, start, truncated) = session.SliceFrom(startOffset);
        var result = Status(session);
        result["output"] = StripOsc(text);
        result["offset"] = start;
        result["next_offset"] = session.TotalOffset;
        result["truncated"] = truncated;
        result["completed"] = completed;
        result["timed_out"] = timedOut;
        result["command_exit_code"] = commandExitCode == null
            ? null : JsonValue.Create(commandExitCode.Value);
        result["running"] = !completed && !session.Proc.HasExited;
        return result;
    }

    public JsonObject Read(string? sessionId, int? offset)
    {
        var session = Get(sessionId);
        var from = offset ?? session.ReadCursor;
        var (text, start, truncated) = session.SliceFrom(from);
        var next = session.TotalOffset;
        if (offset == null) session.ReadCursor = next;
        var result = Status(session);
        result["output"] = text;
        result["offset"] = start;
        result["next_offset"] = next;
        result["truncated"] = truncated;
        return result;
    }

    public JsonObject List()
    {
        List<Session> sessions;
        lock (_gate) sessions = _sessions.Values.ToList();
        var array = new JsonArray();
        foreach (var session in sessions) array.Add(Status(session));
        return new JsonObject { ["sessions"] = array };
    }

    public JsonObject Close(string? sessionId)
    {
        var session = Get(sessionId);
        var proc = session.Proc;
        if (!proc.HasExited)
        {
            TaskKillTree(proc.Pid);
            if (!proc.HasExited)
            {
                proc.Terminate();
                if (!proc.Wait(3000))
                {
                    proc.Terminate();
                    proc.Wait(3000);
                }
            }
        }
        if (session.Helper is { } helper && !helper.HasExited)
        {
            helper.Terminate();
            if (!helper.Wait(3000)) helper.Terminate();
        }
        if (session.Viewer is { } viewer && !viewer.HasExited)
        {
            TaskKillTree(viewer.Pid);
            if (!viewer.HasExited) viewer.Terminate();
        }
        if (session.MirrorPath != null)
        {
            foreach (var file in new[]
                     {
                         session.MirrorPath,
                         session.MirrorPath + ".py",
                         session.MirrorPath + ".bat",
                     })
            {
                try { File.Delete(file); } catch { }
            }
            session.MirrorPath = null;
        }
        if (session.EventPath != null)
        {
            try { File.Delete(session.EventPath); } catch { }
            session.EventPath = null;
        }
        lock (_gate) _sessions.Remove(session.Id);
        var result = Status(session);
        result["closed"] = true;
        proc.Dispose();
        session.Helper?.Dispose();
        session.Viewer?.Dispose();
        return result;
    }

    private static void TaskKillTree(int pid)
    {
        try
        {
            using var killer = WinProcessLauncher.Start(
                "taskkill", ["/PID", pid.ToString(), "/T", "/F"],
                stdin: StdInMode.DevNull, stdout: StdOutMode.DevNull,
                stderr: StdErrMode.DevNull, noWindow: true);
            killer.Wait(10000);
        }
        catch { /* caller falls back to Terminate */ }
    }
}

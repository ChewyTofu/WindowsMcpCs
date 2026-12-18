using System.Text;
using System.Text.Json.Nodes;
using WindowsMcpCs.Mcp;

namespace WindowsMcpCs.Tools;

/// <summary>
/// Persistent cmd/PowerShell sessions over pipes. The shell process stays
/// alive between calls, output accumulates in a capped buffer with
/// absolute offsets, and stderr is merged into stdout in write order.
/// A visible session shows a one-way mirror window tailing a log; typing
/// in that window never reaches the session. There is no interactive
/// real-console mode: it was removed because a real console strips the
/// OSC 133 completion sequences from its screen buffer, forcing a
/// console-scraping helper and auxiliary event files, and because it
/// shared one input queue between the person at the PC and the agent.
///
/// Completion comes from shell integration installed at session open:
/// a PowerShell prompt function and a cmd PROMPT string emit OSC 133;D
/// (with the exit code for PowerShell; cmd prompt strings have no
/// exit-code code, so cmd completion carries no exit code) when the
/// shell draws the next prompt. The pipe output is parsed incrementally
/// as chunks arrive, so send/wait return on the completion signal
/// itself, never on output going quiet and never by rescanning output.
/// </summary>
internal sealed class TerminalSessions
{
    internal const int MaxBufferChars = 1_000_000;
    internal const int MaxCommandRecords = 1_000;
    internal const int MaxReturnChars = 50_000;

    /// <summary>Default completion timeout for send/wait when neither
    /// timeout_seconds nor wait_seconds is given. Changeable per call;
    /// an explicit 0 means input-only for send and check-once for wait.</summary>
    internal const double DefaultRunTimeoutSeconds = 300;

    private static readonly UTF8Encoding Utf8NoBom = new(false, false);

    /// <summary>One recorded OSC 133;D completion. EndOffset is the
    /// absolute clean-output offset where the command output ended
    /// (where the sequence started in the stream); Sequence orders
    /// completions so the first prompt can be told apart from the first
    /// command.</summary>
    internal sealed record Completion(long Sequence, int EndOffset,
        long? ExitCode);

    /// <summary>One sent command's record, keyed by caller-chosen
    /// command_id when given. result by command_id waits on this exact
    /// record; offset result is the auxiliary path. Records are kept
    /// per session up to MaxCommandRecords, oldest completed first
    /// evicted; an evicted or unknown id is an explicit error.</summary>
    internal sealed class CommandRecord
    {
        public string? CommandId;
        public int StartOffset;
        public Completion? Completion;
        // Delivered: a run/result response carrying this record's
        // completed output has been returned by the server. The
        // server cannot know whether the client received it, so a
        // later result re-query still returns the output with
        // already_delivered=true instead of blocking duplicates.
        public bool Delivered;
        public string State => Completion == null ? "running"
            : Delivered ? "delivered" : "completed";
    }

    internal sealed class Session
    {
        public required string Id;
        public required string Shell;
        public string? Cwd;
        public required WinProcess Proc;
        public bool Visible;
        public WinProcess? Viewer;
        public string? MirrorPath;
        public double CreatedAt =
            (DateTimeOffset.UtcNow - DateTimeOffset.UnixEpoch).TotalSeconds;
        public StringBuilder Buffer = new();
        public int BaseOffset;
        // Consume cursor: send/wait completion returns advance it to
        // the completion offset, so the next send or default wait does
        // not re-emit the consumed range. The retained clean buffer
        // itself stays (up to MaxBufferChars) so an explicit-offset
        // wait can re-query a consumed range after a lost response.
        public int ConsumeCursor;
        public long ConsumedSequence;
        public DateTimeOffset LastOutputAt = DateTimeOffset.Now;
        public object Gate = new();
        public object MirrorGate = new();
        public object WriteGate = new();
        public Osc133Parser Parser = new();
        public List<Completion> Completions = new();
        public Dictionary<string, CommandRecord> CommandRecords = new();
        public Queue<CommandRecord> PendingCommands = new();
        public List<CommandRecord> RecordOrder = new();
        public long CompletionSequence;
        // Completions at or below this sequence are the initial prompt,
        // never a command completion. MaxValue until install finishes.
        public long ReadySequence = long.MaxValue;
        public bool ReaderDone;
        public bool Closed;
        // Serializes completion-waiting runs on this session so two
        // commands cannot interleave. Input-only sends (timeout 0,
        // feeding a running program) bypass it on purpose.
        public SemaphoreSlim RunGate = new(1, 1);
        private TaskCompletionSource _changed = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public int TotalOffset
        {
            get { lock (Gate) return BaseOffset + Buffer.Length; }
        }

        /// <summary>Task that completes on the next session change
        /// (completion, reader end, close, install finishing).</summary>
        public Task ChangedTask
        {
            get { lock (Gate) return _changed.Task; }
        }

        public void NotifyChanged()
        {
            TaskCompletionSource old;
            lock (Gate)
            {
                old = _changed;
                _changed = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            }
            old.TrySetResult();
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

        private void AppendClean(string text)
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
                    // Completions fully behind the kept buffer can no
                    // longer produce their output; keep the newest one
                    // behind the base so wait still knows it happened.
                    var behind = Completions.FindAll(
                        c => c.EndOffset < BaseOffset);
                    if (behind.Count > 1)
                        Completions.RemoveRange(0, behind.Count - 1);
                }
            }
        }

        /// <summary>Feed one raw pipe chunk through the incremental
        /// OSC 133 parser. Only this chunk (plus a held partial
        /// sequence) is examined; clean text lands in the buffer and
        /// the mirror, completions are recorded with their offset.</summary>
        public void Append(string text)
        {
            if (text.Length == 0) return;
            Parser.Feed(text, AppendClean, exitCode =>
            {
                lock (Gate)
                {
                    var completion = new Completion(
                        ++CompletionSequence,
                        BaseOffset + Buffer.Length, exitCode);
                    Completions.Add(completion);
                    if (CompletionSequence > ReadySequence &&
                        PendingCommands.Count > 0)
                        PendingCommands.Dequeue().Completion = completion;
                    if (Completions.Count > 10_000)
                        Completions.RemoveRange(0,
                            Completions.Count - 10_000);
                }
                NotifyChanged();
            });
        }

        public (string Text, int Start, bool Truncated) SliceFrom(int offset) =>
            SliceRange(offset, TotalOffset);

        public (string Text, int Start, bool Truncated) SliceRange(
            int offset, int endOffset)
        {
            lock (Gate)
                return Slice(Buffer.ToString(), BaseOffset, offset,
                    endOffset);
        }
    }

    /// <summary>slice_from: newest MaxReturnChars kept, offset may be
    /// negative (clamped to the buffer base, truncated) or past the end
    /// (empty text, offset reported as given). endOffset bounds the
    /// slice (a completion offset) when it is inside the buffer.</summary>
    internal static (string Text, int Start, bool Truncated) Slice(
        string buffer, int baseOffset, int offset, int? endOffset = null)
    {
        var truncated = offset < baseOffset;
        var start = Math.Max(offset, baseOffset);
        var index = Math.Min(start - baseOffset, buffer.Length);
        var endIndex = endOffset == null
            ? buffer.Length
            : Math.Clamp(endOffset.Value - baseOffset, index, buffer.Length);
        var text = buffer[index..endIndex];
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

    /// <summary>Sessions are visible (mirror window) by default so the
    /// person at the PC can watch; visible=false hides the window.</summary>
    internal static bool ResolveVisible(bool? visible) => visible ?? true;

    private static string WindowTitle(string sessionId)
    {
        var title = $"Windows-MCP Terminal {sessionId} (mirror)";
        return new string(title.Where(c => !"&|<>^%\"".Contains(c)).ToArray());
    }

    public Session Open(string? shell, string? cwd, string? name,
        bool? visible = null)
    {
        var shellKey = (string.IsNullOrEmpty(shell) ? "cmd" : shell)
            .Trim().ToLowerInvariant();
        if (shellKey is not ("cmd" or "powershell"))
            throw new ArgumentException(
                $"unknown shell {PyText.Repr(shell ?? "")}; use one of " +
                "['cmd', 'powershell']");
        if (cwd != null && !Directory.Exists(cwd))
            throw new ArgumentException($"cwd is not a directory: {cwd}");
        var visibleValue = ResolveVisible(visible);
        var sessionId = (name ?? "").Trim();
        if (sessionId.Length == 0)
            sessionId = Guid.NewGuid().ToString("N")[..12];

        Session session;
        lock (_gate)
        {
            if (_sessions.TryGetValue(sessionId, out var existing) &&
                !existing.Proc.HasExited)
                throw new ArgumentException(
                    $"terminal session {PyText.Repr(sessionId ?? "")} is already running");
            var (file, args) = shellKey == "powershell"
                ? ("powershell.exe",
                   new[] { "-NoLogo", "-NoExit", "-NoProfile" })
                : ("cmd.exe", new[] { "/Q" });
            var proc = WinProcessLauncher.Start(file, args, cwd: cwd,
                stdin: StdInMode.Pipe, stdout: StdOutMode.Pipe,
                stderr: StdErrMode.MergeWithStdout, noWindow: true);
            session = new Session
            {
                Id = sessionId, Shell = shellKey, Cwd = cwd, Proc = proc,
                Visible = visibleValue,
            };
            if (visibleValue)
            {
                try { OpenMirror(session); }
                catch
                {
                    proc.Terminate();
                    throw;
                }
            }
            _sessions[sessionId] = session;
        }
        // Hold the send gate through shell-integration install so a
        // send racing the start cannot run before the prompt signal
        // exists or mistake the first prompt for its completion.
        session.RunGate.Wait();
        try
        {
            if (session.Proc.Stdout is { } stream)
                _ = Task.Run(() => Reader(session, stream));
            InstallShellIntegration(session);
        }
        finally { session.RunGate.Release(); }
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
            $"title {WindowTitle(session.Id)}\r\n" +
            $"powershell.exe -NoProfile -EncodedCommand {encoded}\r\n",
            Encoding.ASCII);
        session.Viewer = WinProcessLauncher.Start(
            "cmd.exe", ["/k", Path.GetFileName(batPath)],
            cwd: Path.GetDirectoryName(batPath), newConsole: true,
            showNoActivate: true);
    }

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
            lock (session.Gate) session.ReaderDone = true;
            session.NotifyChanged();
            try { stream.Dispose(); } catch { }
        }
    }

    public static void Write(Session session, string command)
    {
        if (session.Proc.HasExited)
            throw new ArgumentException(
                $"terminal session {PyText.Repr(session.Id)} has exited " +
                $"(exit code {session.Proc.ExitCode})");
        var bytes = Utf8NoBom.GetBytes(command + "\n");
        lock (session.WriteGate)
        {
            session.Proc.Stdin!.Write(bytes, 0, bytes.Length);
            session.Proc.Stdin.Flush();
        }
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
            $"no terminal session {PyText.Repr(sessionId ?? "")}");
    }

    public static JsonObject Status(Session session)
    {
        var exitCode = session.Proc.ExitCode;
        Completion? last;
        lock (session.Gate)
            last = session.Completions.LastOrDefault(
                c => c.Sequence > session.ReadySequence);
        return new JsonObject
        {
            ["session_id"] = session.Id,
            ["shell"] = session.Shell,
            ["cwd"] = session.Cwd,
            ["pid"] = session.Proc.Pid,
            ["alive"] = exitCode == null,
            ["exit_code"] = exitCode == null
                ? null : JsonValue.Create(exitCode.Value),
            ["created_at"] = session.CreatedAt,
            ["visible"] = session.Visible,
            ["viewer_pid"] = session.Viewer == null
                ? null : JsonValue.Create(session.Viewer.Pid),
            ["output_offset"] = session.TotalOffset,
            ["consume_cursor"] = session.ConsumeCursor,
            ["buffer_base_offset"] = session.BaseOffset,
            ["last_completion_offset"] = last == null
                ? null : JsonValue.Create(last.EndOffset),
            ["last_command_exit_code"] = last?.ExitCode == null
                ? null : JsonValue.Create(last.ExitCode.Value),
        };
    }

    // Shell integration (OSC 133): the shell itself signals command
    // completion through its prompt, the same mechanism terminal shell
    // integration uses. PowerShell gets a prompt function emitting
    // OSC 133;D;<exit code> then OSC 133;A; cmd gets a PROMPT string
    // emitting OSC 133;D then OSC 133;A (cmd prompt strings have no
    // exit-code code, so cmd completion carries no exit code).
    // Changing the prompt inside the session breaks the signal.
    internal static string PowerShellPromptFunction() =>
        "function prompt { $__wmcp_ok = $?; " +
        "$__wmcp_code = if ($__wmcp_ok) { 0 } " +
        "elseif ($null -ne $LASTEXITCODE) { $LASTEXITCODE } else { 1 }; " +
        "$__wmcp_e = [char]27; " +
        "\"$__wmcp_e]133;D;$__wmcp_code$__wmcp_e\\$__wmcp_e]133;A" +
        "$__wmcp_e\\PS $($executionContext.SessionState.Path." +
        "CurrentLocation)> \" }";

    internal const string CmdPromptCommand =
        "prompt $E]133;D$E\\$E]133;A$E\\$P$G";

    private static void InstallShellIntegration(Session session)
    {
        if (session.Shell == "powershell")
        {
            Write(session,
                "[Console]::OutputEncoding=[Text.Encoding]::UTF8");
            Write(session, PowerShellPromptFunction());
        }
        else
        {
            Write(session, CmdPromptCommand);
        }
        // Wait (event wait, no polling) for the first prompt signal so
        // it cannot be mistaken for the first command's completion.
        // Best effort: a shell that never signals still starts, sends
        // then time out with running=true instead of completing.
        var deadline = DateTimeOffset.Now.AddSeconds(5);
        while (true)
        {
            lock (session.Gate)
            {
                if (session.CompletionSequence > 0 ||
                    session.ReaderDone || session.Proc.HasExited)
                    break;
            }
            var remaining = deadline - DateTimeOffset.Now;
            if (remaining <= TimeSpan.Zero) break;
            var changed = session.ChangedTask;
            // Re-check after capturing the task so a signal that landed
            // between the check and the capture is not slept through:
            // the captured task is the post-signal generation only if
            // the sequence is still 0 under the same lock.
            lock (session.Gate)
            {
                if (session.CompletionSequence > 0 ||
                    session.ReaderDone || session.Proc.HasExited)
                    break;
            }
            changed.Wait(remaining);
        }
        lock (session.Gate)
        {
            session.ReadySequence = session.CompletionSequence;
            session.ConsumedSequence = session.CompletionSequence;
            session.ConsumeCursor = session.BaseOffset +
                session.Buffer.Length;
        }
        session.NotifyChanged();
    }

    private static void CheckTimeout(double timeoutSeconds)
    {
        if (timeoutSeconds < 0 || double.IsNaN(timeoutSeconds) ||
            double.IsInfinity(timeoutSeconds))
            throw new ArgumentException(
                "timeout_seconds must be a finite number >= 0 " +
                "(0 means input-only for run, peek for result)");
    }

    /// <summary>Event-wait for the first completion after
    /// startOffset (past completions return at once), shell exit, or
    /// the timeout. No polling: the wait wakes on the parser recording
    /// a completion, the reader ending, the process exiting, or close.</summary>
    private static async Task<(bool Completed, bool TimedOut,
        Completion? Completion)> WaitForCompletionAsync(
        Session session, int startOffset, double timeoutSeconds,
        long afterSequence = 0)
    {
        var deadline = DateTimeOffset.Now +
                       TimeSpan.FromSeconds(timeoutSeconds);
        while (true)
        {
            Completion? found;
            bool readerDone, closed;
            lock (session.Gate)
            {
                found = session.Completions.FirstOrDefault(c =>
                    c.Sequence > session.ReadySequence &&
                    c.Sequence > afterSequence &&
                    c.EndOffset > startOffset);
                readerDone = session.ReaderDone;
                closed = session.Closed;
            }
            if (found != null) return (true, false, found);
            if (session.Proc.HasExited && (readerDone || closed))
                return (true, false, null);
            if (closed) return (session.Proc.HasExited, false, null);
            var remaining = deadline - DateTimeOffset.Now;
            if (remaining <= TimeSpan.Zero)
                return (false, timeoutSeconds > 0, null);
            var changed = session.ChangedTask;
            // Same capture race guard as install: if a completion
            // landed after the check above, the loop re-checks before
            // sleeping on a stale generation only when the captured
            // task is already the new one; NotifyChanged completes the
            // old generation, so a completion after capture wakes us,
            // and one before capture is seen by this re-check.
            lock (session.Gate)
            {
                if (session.Completions.Any(c =>
                        c.Sequence > session.ReadySequence &&
                        c.Sequence > afterSequence &&
                        c.EndOffset > startOffset) ||
                    session.ReaderDone || session.Closed)
                    continue;
            }
            var wake = await Task.WhenAny(changed,
                Task.Delay(remaining),
                session.Proc.WaitAsync(remaining));
            if (wake != changed &&
                DateTimeOffset.Now >= deadline &&
                !session.Proc.HasExited)
            {
                // One last check before declaring the timeout, so a
                // completion racing the deadline still counts.
                lock (session.Gate)
                {
                    found = session.Completions.FirstOrDefault(c =>
                        c.Sequence > session.ReadySequence &&
                        c.Sequence > afterSequence &&
                        c.EndOffset > startOffset);
                }
                if (found != null) return (true, false, found);
                return (false, true, null);
            }
        }
    }

    private static void Consume(Session session, Completion? completion)
    {
        lock (session.Gate)
        {
            var end = completion?.EndOffset ??
                session.BaseOffset + session.Buffer.Length;
            if (end > session.ConsumeCursor)
                session.ConsumeCursor = end;
            if (completion != null &&
                completion.Sequence > session.ConsumedSequence)
                session.ConsumedSequence = completion.Sequence;
        }
    }

    private static JsonObject CompletionResult(Session session,
        int startOffset, bool completed, bool timedOut,
        Completion? completion)
    {
        var endOffset = completion?.EndOffset ?? session.TotalOffset;
        var (text, start, truncated) =
            session.SliceRange(startOffset, endOffset);
        var result = Status(session);
        result["output"] = text;
        result["offset"] = start;
        result["next_offset"] = endOffset;
        result["completion_offset"] = completion == null
            ? null : JsonValue.Create(completion.EndOffset);
        result["truncated"] = truncated;
        result["completed"] = completed;
        result["timed_out"] = timedOut;
        var code = completion?.ExitCode ??
            (completed ? session.Proc.ExitCode : null);
        result["command_exit_code"] = code == null
            ? null : JsonValue.Create(code.Value);
        result["running"] = !completed && !session.Proc.HasExited;
        return result;
    }

    private static CommandRecord RegisterCommand(Session session,
        string? commandId, int startOffset)
    {
        lock (session.Gate)
        {
            if (!string.IsNullOrEmpty(commandId) &&
                session.CommandRecords.ContainsKey(commandId))
                throw new ArgumentException(
                    $"command_id {PyText.Repr(commandId)} is already used " +
                    $"in session {PyText.Repr(session.Id)}; command_id " +
                    "must be unique per session while its record is " +
                    $"retained (up to {MaxCommandRecords} records)");
            var record = new CommandRecord
            {
                CommandId = string.IsNullOrEmpty(commandId)
                    ? null : commandId,
                StartOffset = startOffset,
            };
            session.PendingCommands.Enqueue(record);
            session.RecordOrder.Add(record);
            if (record.CommandId != null)
                session.CommandRecords[record.CommandId] = record;
            while (session.RecordOrder.Count > MaxCommandRecords)
            {
                var oldest = session.RecordOrder[0];
                if (oldest.Completion == null) break;
                session.RecordOrder.RemoveAt(0);
                if (oldest.CommandId != null)
                    session.CommandRecords.Remove(oldest.CommandId);
            }
            return record;
        }
    }

    private static JsonObject AnnotateRecord(JsonObject result,
        Session session, CommandRecord? record, bool completed)
    {
        if (record == null)
        {
            result["command_state"] = completed ? "completed" : "running";
            result["already_delivered"] = false;
            return result;
        }
        bool already;
        lock (session.Gate)
        {
            already = completed && record.Delivered;
            if (completed) record.Delivered = true;
            result["command_state"] = completed
                ? "delivered" : record.State;
        }
        result["already_delivered"] = already;
        if (record.CommandId != null)
            result["command_id"] = record.CommandId;
        return result;
    }

    private static CommandRecord? RecordFor(Session session,
        Completion? completion)
    {
        if (completion == null) return null;
        lock (session.Gate)
            return session.RecordOrder.FirstOrDefault(r =>
                r.Completion?.Sequence == completion.Sequence);
    }

    private static async Task<JsonObject> ResultByCommandIdAsync(
        Session session, string commandId, double timeoutSeconds)
    {
        CommandRecord record;
        lock (session.Gate)
        {
            if (!session.CommandRecords.TryGetValue(commandId,
                    out var found))
                throw new ArgumentException(
                    $"unknown or expired command_id " +
                    $"{PyText.Repr(commandId)} in session " +
                    $"{PyText.Repr(session.Id)}; command records are " +
                    $"retained up to {MaxCommandRecords} per session " +
                    "and the oldest completed records expire first; " +
                    "the command was not re-executed");
            record = found;
        }
        var deadline = DateTimeOffset.Now +
            TimeSpan.FromSeconds(timeoutSeconds);
        while (true)
        {
            Completion? completion;
            bool readerDone, closed;
            lock (session.Gate)
            {
                completion = record.Completion;
                readerDone = session.ReaderDone;
                closed = session.Closed;
            }
            if (completion != null)
            {
                if (record.StartOffset >= session.ConsumeCursor)
                    Consume(session, completion);
                var done = CompletionResult(session, record.StartOffset,
                    completed: true, timedOut: false, completion);
                return AnnotateRecord(done, session, record,
                    completed: true);
            }
            if (session.Proc.HasExited && (readerDone || closed))
            {
                Consume(session, null);
                var exited = CompletionResult(session,
                    record.StartOffset, completed: true,
                    timedOut: false, completion: null);
                return AnnotateRecord(exited, session, record,
                    completed: true);
            }
            var remaining = deadline - DateTimeOffset.Now;
            if (remaining <= TimeSpan.Zero)
            {
                var timed = CompletionResult(session, record.StartOffset,
                    completed: false,
                    timedOut: timeoutSeconds > 0, completion: null);
                return AnnotateRecord(timed, session, record,
                    completed: false);
            }
            var changed = session.ChangedTask;
            lock (session.Gate)
            {
                if (record.Completion != null || session.ReaderDone ||
                    session.Closed)
                    continue;
            }
            await Task.WhenAny(changed, Task.Delay(remaining),
                session.Proc.WaitAsync(remaining));
        }
    }

    /// <summary>Run one command and return its result unit when the
    /// shell signals
    /// completion, with the command output (OSC sequences and the
    /// following prompt excluded) and, for PowerShell, the exit code.
    /// Completion-waiting runs on one session are serialized; runs on
    /// other sessions and other tools run in parallel. timeoutSeconds
    /// bounds the completion wait after the command is written
    /// (default <see cref="DefaultRunTimeoutSeconds"/>); on timeout
    /// the output so far returns with completed=false, timed_out=true,
    /// running=true. An explicit timeout of 0 is input-only (feeds a
    /// running program, bypasses the run gate) and returns at once.
    /// result is not needed after a completed run; use result with
    /// the command_id after a timeout or a lost response.</summary>
    public async Task<JsonObject> Run(string? sessionId, string? command,
        double timeoutSeconds = DefaultRunTimeoutSeconds,
        string? commandId = null)
    {
        if (command == null)
            throw new ArgumentException("command is required for mode 'run'");
        CheckTimeout(timeoutSeconds);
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
        if (timeoutSeconds == 0)
        {
            var inputStart = session.ConsumeCursor;
            var inputRecord = RegisterCommand(session, commandId,
                inputStart);
            session.MirrorWrite($"> {command}\n");
            Write(session, command);
            var inputResult = CompletionResult(session, inputStart,
                completed: false, timedOut: false, completion: null);
            return AnnotateRecord(inputResult, session, inputRecord,
                completed: false);
        }
        await session.RunGate.WaitAsync();
        try
        {
            int startOffset;
            long afterSequence;
            lock (session.Gate)
            {
                startOffset = session.ConsumeCursor;
                afterSequence = session.ConsumedSequence;
            }
            var record = RegisterCommand(session, commandId,
                startOffset);
            session.MirrorWrite($"> {command}\n");
            Write(session, command);
            var (completed, timedOut, completion) =
                await WaitForCompletionAsync(session, startOffset,
                    timeoutSeconds, afterSequence);
            if (completed) Consume(session, completion);
            var result = CompletionResult(session, startOffset,
                completed, timedOut, completion);
            return AnnotateRecord(result, session, record, completed);
        }
        finally { session.RunGate.Release(); }
    }

    /// <summary>Query a command result without sending anything:
    /// by command_id (primary) or after an offset (auxiliary). An
    /// already-completed result returns at once; with
    /// timeoutSeconds &gt; 0 this event-waits for completion up to
    /// that bound, and explicit 0 returns the current state at once
    /// (peek, including output so far). Omitted offset starts from
    /// the consume cursor; an explicit offset re-queries the
    /// retained buffer including consumed ranges. The command is
    /// never re-executed.</summary>
    public async Task<JsonObject> Result(string? sessionId, int? offset,
        double timeoutSeconds = DefaultRunTimeoutSeconds,
        string? commandId = null)
    {
        CheckTimeout(timeoutSeconds);
        if (offset is < 0)
            throw new ArgumentException("offset must be >= 0 for mode 'result'");
        Session session;
        try { session = Get(sessionId); }
        catch (ArgumentException)
        {
            throw new ArgumentException(
                $"no terminal session {PyText.Repr(sessionId ?? "")}; if the " +
                "server restarted, the session buffer and completion " +
                "records are gone and the command result is unknown; " +
                "it was not re-executed automatically");
        }
        if (!string.IsNullOrEmpty(commandId))
            return await ResultByCommandIdAsync(session, commandId,
                timeoutSeconds);
        int startOffset;
        long afterSequence;
        lock (session.Gate)
        {
            // Default result starts at the consume cursor and only
            // matches unconsumed completions. An explicit offset
            // re-queries the retained buffer, including consumed
            // ranges, which is the lost-response recovery path.
            startOffset = offset ?? session.ConsumeCursor;
            afterSequence = offset == null
                ? session.ConsumedSequence : 0;
        }
        var (completed, timedOut, completion) =
            await WaitForCompletionAsync(session, startOffset,
                timeoutSeconds, afterSequence);
        if (completed && (offset == null ||
                startOffset >= session.ConsumeCursor))
            Consume(session, completion);
        return AnnotateRecord(
            CompletionResult(session, startOffset, completed,
                timedOut, completion),
            session, RecordFor(session, completion), completed);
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
        lock (session.Gate) session.Closed = true;
        session.NotifyChanged();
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
        lock (_gate) _sessions.Remove(session.Id);
        var result = Status(session);
        result["closed"] = true;
        proc.Dispose();
        session.Viewer?.Dispose();
        session.NotifyChanged();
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

/// <summary>
/// Incremental OSC 133 parser over pipe output chunks, designed after
/// the VT parser state machine in microsoft/terminal (MIT): ground /
/// escape / OSC-string / OSC-termination states, BEL or ST (ESC \)
/// terminators, state carried across chunk boundaries so a sequence
/// split at any position is still detected. Design reference only; no
/// code copied.
///
/// Only OSC 133 sequences are consumed. Other OSC sequences and other
/// control strings pass through verbatim, so output text is not
/// corrupted. A held sequence is capped: an over-long OSC 133 sequence
/// is discarded up to its terminator instead of buffering without
/// bound, and an over-long other OSC is flushed verbatim and the rest
/// passes through. Malformed OSC 133 (for example 133;D;garbage) is
/// consumed without recording a completion.
/// </summary>
internal sealed class Osc133Parser
{
    internal const int MaxOscPayloadChars = 1024;

    private enum State { Ground, Esc, Osc, OscEsc, Discard, DiscardEsc }

    private State _state = State.Ground;
    private readonly StringBuilder _pending = new();

    public void Feed(string text, Action<string> onText,
        Action<long?> onCompletion)
    {
        var clean = new StringBuilder();
        void FlushClean()
        {
            if (clean.Length == 0) return;
            onText(clean.ToString());
            clean.Clear();
        }

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            switch (_state)
            {
                case State.Ground:
                    if (ch == '\u001b')
                    {
                        _pending.Clear();
                        _pending.Append(ch);
                        _state = State.Esc;
                    }
                    else clean.Append(ch);
                    break;
                case State.Esc:
                    if (ch == ']')
                    {
                        _pending.Append(ch);
                        _state = State.Osc;
                    }
                    else if (ch == '\u001b')
                    {
                        // Previous ESC was a lone control; keep it and
                        // stay in escape state for the new one.
                        clean.Append(_pending);
                        _pending.Clear();
                        _pending.Append(ch);
                    }
                    else
                    {
                        clean.Append(_pending);
                        clean.Append(ch);
                        _pending.Clear();
                        _state = State.Ground;
                    }
                    break;
                case State.Osc:
                    if (ch == '\u0007')
                    {
                        FinishOsc("\u0007", clean, FlushClean, onCompletion);
                    }
                    else if (ch == '\u001b')
                    {
                        _state = State.OscEsc;
                    }
                    else
                    {
                        _pending.Append(ch);
                        if (_pending.Length > MaxOscPayloadChars + 2)
                        {
                            if (PayloadStartsWith133())
                            {
                                _pending.Clear();
                                _state = State.Discard;
                            }
                            else
                            {
                                clean.Append(_pending);
                                _pending.Clear();
                                _state = State.Ground;
                            }
                        }
                    }
                    break;
                case State.OscEsc:
                    if (ch == '\\')
                    {
                        FinishOsc("\u001b\\", clean, FlushClean,
                            onCompletion);
                    }
                    else
                    {
                        // Aborted OSC: the held bytes are plain output,
                        // then this char is read as following an ESC.
                        clean.Append(_pending);
                        _pending.Clear();
                        _pending.Append('\u001b');
                        _state = State.Esc;
                        i--;
                    }
                    break;
                case State.Discard:
                    if (ch == '\u0007') _state = State.Ground;
                    else if (ch == '\u001b') _state = State.DiscardEsc;
                    break;
                case State.DiscardEsc:
                    if (ch == '\\') _state = State.Ground;
                    else if (ch != '\u001b') _state = State.Discard;
                    break;
            }
        }
        FlushClean();
    }

    private bool PayloadStartsWith133() =>
        _pending.Length >= 6 &&
        _pending[2] == '1' && _pending[3] == '3' &&
        _pending[4] == '3' && _pending[5] == ';';

    private void FinishOsc(string terminator, StringBuilder clean,
        Action flushClean, Action<long?> onCompletion)
    {
        var payload = _pending.ToString(2, _pending.Length - 2);
        var raw = _pending.ToString() + terminator;
        _pending.Clear();
        _state = State.Ground;
        if (!payload.StartsWith("133;", StringComparison.Ordinal))
        {
            clean.Append(raw);
            return;
        }
        // OSC 133 prompt marks are consumed, never shown as output.
        if (payload == "133;D")
        {
            flushClean();
            onCompletion(null);
            return;
        }
        if (payload.StartsWith("133;D;", StringComparison.Ordinal))
        {
            var codeText = payload[6..];
            // Extra parameters after the exit code are tolerated; the
            // first field must be the integer exit code.
            var firstField = codeText.Split(';')[0];
            if (long.TryParse(firstField, out var code))
            {
                flushClean();
                onCompletion(code);
            }
            // Malformed exit code: consumed, no completion recorded.
        }
        // 133;A/B/C and unknown 133 marks: consumed, no completion.
    }
}

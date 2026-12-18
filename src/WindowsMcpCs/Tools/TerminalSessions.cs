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
/// as chunks arrive, so run/result return on the completion signal
/// itself, never on output going quiet and never by rescanning output.
/// </summary>
internal sealed class TerminalSessions
{
    internal const int MaxBufferChars = 1_000_000;
    internal const int DefaultMaxOutputChars = 50_000;

    // Live [terminal] settings, refreshed from config per call.
    // BufferChars is the one retained-output limit; command records
    // have no count cap and expire with their output range.
    public int BufferChars { get; private set; } = MaxBufferChars;
    public int ConfiguredMaxOutputChars { get; private set; } =
        DefaultMaxOutputChars;

    public void ApplySettings(int bufferChars, int maxOutputChars)
    {
        CheckMaxOutputChars(maxOutputChars);
        if (bufferChars <= 0)
            throw new ArgumentException(
                "terminal.buffer_chars must be a positive integer");
        BufferChars = bufferChars;
        ConfiguredMaxOutputChars = maxOutputChars;
        lock (_gate)
            foreach (var session in _sessions.Values)
                session.ApplyBufferCap(bufferChars);
    }

    /// <summary>Default completion timeout for run/result when neither
    /// timeout_seconds nor wait_seconds is given. Changeable per call;
    /// an explicit 0 means input-only for run and check-once for result.</summary>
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
    /// record; offset result is the auxiliary path. Records have no
    /// count cap: a record lives while its output range remains in
    /// the retained clean buffer and expires when that range is
    /// pushed out past the buffer cap; an expired or unknown id is
    /// an explicit error.</summary>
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
        // Temporary batch file for a wrapped multi-line cmd run;
        // deleted once the record completes (cmd reads batch files
        // incrementally, so it must survive a timeout).
        public string? CleanupPath;
        public string State => Completion == null ? "running"
            : Delivered ? "delivered" : "completed";
    }

    internal sealed class Session
    {
        public required string Id;
        public required string Shell;
        public string? Cwd;
        public string? Owner;
        public bool Reused;
        public required WinProcess Proc;
        public bool Visible;
        public WinProcess? Viewer;
        public string? MirrorPath;
        public double CreatedAt =
            (DateTimeOffset.UtcNow - DateTimeOffset.UnixEpoch).TotalSeconds;
        public StringBuilder Buffer = new();
        public int BaseOffset;
        public int BufferCap = MaxBufferChars;
        // Consume cursor: run/result completion returns advance it
        // to the completion offset, so the next run or default
        // result does not re-emit the consumed range. The retained
        // clean buffer itself stays (up to BufferCap) so an
        // explicit-offset result can re-query a consumed range
        // after a lost response.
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
        // never a command completion. MaxValue until the first prompt
        // signal is seen, however late it arrives: the install wait is
        // best-effort, so a slow shell's first signal can land during
        // the first run and must still not count as its completion.
        public long ReadySequence = long.MaxValue;
        public bool InstallPending = true;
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
                TrimLocked();
            }
        }

        public void ApplyBufferCap(int cap)
        {
            lock (Gate)
            {
                BufferCap = cap;
                TrimLocked();
            }
        }

        // Caller holds Gate. The retained clean buffer is the one
        // storage limit: text past the cap drops from the front,
        // and completed command records whose whole range fell
        // behind the new base offset (and behind the consume
        // cursor) expire with it. Output-less records expire the
        // same way once later output pushes the base past them,
        // so they cannot accumulate without bound while output
        // flows; with no output at all nothing is lost and every
        // record stays recoverable.
        private void TrimLocked()
        {
            var overflow = Buffer.Length - BufferCap;
            if (overflow > 0)
            {
                Buffer.Remove(0, overflow);
                BaseOffset += overflow;
            }
            PruneExpiredLocked();
        }

        private void PruneExpiredLocked()
        {
            // Completions fully behind the kept buffer can no longer
            // produce their output; keep the newest completion so
            // status still reports the last one.
            while (Completions.Count > 1 &&
                   Completions[0].EndOffset < BaseOffset)
                Completions.RemoveAt(0);
            for (int i = RecordOrder.Count - 1; i >= 0; i--)
            {
                var record = RecordOrder[i];
                if (record.Completion == null) continue;
                int end = record.Completion.EndOffset;
                if (end <= BaseOffset && end <= ConsumeCursor)
                {
                    RecordOrder.RemoveAt(i);
                    if (record.CommandId != null)
                        CommandRecords.Remove(record.CommandId);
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
                    if (InstallPending)
                    {
                        // First signal ever: the install prompt, even
                        // when it arrives after the install wait gave
                        // up and a command is already queued behind it.
                        InstallPending = false;
                        ReadySequence = CompletionSequence;
                        ConsumedSequence = CompletionSequence;
                        if (completion.EndOffset > ConsumeCursor)
                            ConsumeCursor = completion.EndOffset;
                    }
                    else if (CompletionSequence > ReadySequence &&
                        PendingCommands.Count > 0)
                        PendingCommands.Dequeue().Completion = completion;
                    PruneExpiredLocked();
                }
                NotifyChanged();
            });
        }

        public SliceResult SliceFrom(int offset,
            int maxOutputChars = DefaultMaxOutputChars) =>
            SliceRange(offset, TotalOffset, maxOutputChars);

        public SliceResult SliceRange(int offset, int endOffset,
            int maxOutputChars = DefaultMaxOutputChars)
        {
            lock (Gate)
                return Slice(Buffer.ToString(), BaseOffset, offset,
                    endOffset, maxOutputChars);
        }
    }

    /// <summary>One returned output segment. NextOffset is the offset
    /// to pass to the next result query to continue paging; HasMore
    /// says a further segment exists inside the requested range.
    /// OutputLost distinguishes text actually dropped past the
    /// retained-buffer cap from a merely paged (truncated) return.</summary>
    internal sealed record SliceResult(string Text, int Start,
        int NextOffset, int EndOffset, bool Truncated, bool HasMore,
        bool OutputLost, int? LostFromOffset, int? LostToOffset);

    internal static void CheckMaxOutputChars(int maxOutputChars)
    {
        if (maxOutputChars <= 0)
            throw new ArgumentException(
                "max_output_chars must be a positive integer " +
                "(default 50000; raise it or page with result offset " +
                "for longer output)");
    }

    /// <summary>Return at most maxOutputChars from the start of the
    /// requested range (never the newest tail), so paging forward
    /// from NextOffset reconstructs the whole range. An offset behind
    /// the retained base is output_lost; an offset past the end
    /// returns empty text with the offset reported as given.</summary>
    internal static SliceResult Slice(string buffer, int baseOffset,
        int offset, int? endOffset = null,
        int maxOutputChars = DefaultMaxOutputChars)
    {
        CheckMaxOutputChars(maxOutputChars);
        var requestedEnd = endOffset ?? baseOffset + buffer.Length;
        var outputLost = offset < baseOffset && requestedEnd > offset;
        var start = Math.Max(offset, baseOffset);
        var index = Math.Min(start - baseOffset, buffer.Length);
        var endIndex = Math.Clamp(requestedEnd - baseOffset, index,
            buffer.Length);
        var available = endIndex - index;
        var take = Math.Min(available, maxOutputChars);
        var text = buffer[index..(index + take)];
        var nextOffset = start + take;
        var hasMore = take < available;
        return new SliceResult(text, start, nextOffset, requestedEnd,
            outputLost || hasMore, hasMore, outputLost,
            outputLost ? offset : null,
            outputLost ? Math.Min(baseOffset, requestedEnd) : null);
    }

    private readonly Dictionary<string, Session> _sessions = new();
    private readonly object _gate = new();

    /// <summary>Sessions are visible (mirror window) by default so the
    /// person at the PC can watch; visible=false hides the window.</summary>
    internal static bool ResolveVisible(bool? visible) => visible ?? true;

    internal static string WindowTitle(Session session)
    {
        var cwd = session.Cwd ?? Environment.CurrentDirectory;
        var owner = string.IsNullOrEmpty(session.Owner)
            ? "" : $" owner={session.Owner}";
        var title = $"Windows-MCP Terminal {session.Id} " +
            $"[{session.Shell}] {cwd}{owner} (mirror)";
        return new string(title.Where(c =>
            !"&|<>^%\"\r\n".Contains(c)).ToArray());
    }

    private static string NormalizeCwd(string? cwd)
    {
        var full = Path.GetFullPath(cwd ?? Environment.CurrentDirectory);
        return full.TrimEnd(Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar);
    }

    private static string? NormalizeOwner(string? owner) =>
        string.IsNullOrWhiteSpace(owner) ? null : owner.Trim();

    public Session Open(string? shell, string? cwd, string? name,
        bool? visible = null, bool reuse = true, string? owner = null)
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
        var ownerValue = NormalizeOwner(owner);
        var requestedId = (name ?? "").Trim();
        var sessionId = requestedId.Length == 0
            ? Guid.NewGuid().ToString("N")[..12] : requestedId;

        Session session;
        lock (_gate)
        {
            // Reuse is the default so repeated open calls do not pile
            // up sessions and mirror windows. A named session reuses
            // by id; an unnamed open reuses a live session with the
            // same shell, cwd, owner, and visibility. Parallel agents
            // keep separate sessions by passing distinct name/owner
            // values (or reuse=false for a guaranteed fresh session).
            Session? existing = null;
            if (requestedId.Length > 0)
                _sessions.TryGetValue(sessionId, out existing);
            else if (reuse)
                existing = _sessions.Values.FirstOrDefault(candidate =>
                    !candidate.Closed && !candidate.Proc.HasExited
                    && candidate.Shell == shellKey
                    && NormalizeCwd(candidate.Cwd) == NormalizeCwd(cwd)
                    && candidate.Owner == ownerValue
                    && candidate.Visible == visibleValue);
            if (existing != null && !existing.Closed
                && !existing.Proc.HasExited)
            {
                if (!reuse)
                    throw new ArgumentException(
                        $"terminal session {PyText.Repr(existing.Id)} " +
                        "is already running; pass reuse=true (the " +
                        "default) to reuse it or close it first");
                if (existing.Shell != shellKey
                    || NormalizeCwd(existing.Cwd) != NormalizeCwd(cwd)
                    || existing.Owner != ownerValue)
                    throw new ArgumentException(
                        $"terminal session {PyText.Repr(existing.Id)} " +
                        "already exists with a different shell, cwd, " +
                        "or owner; use list to inspect it, a different " +
                        "name/owner for a separate session, or close it");
                if (visibleValue
                    && (existing.Viewer == null
                        || existing.Viewer.HasExited))
                {
                    CloseMirror(existing);
                    existing.Visible = true;
                    OpenMirror(existing);
                }
                existing.Reused = true;
                return existing;
            }
            if (existing != null)
            {
                // Dead session under the same name: its mirror window
                // must not outlive it.
                CloseMirror(existing);
                _sessions.Remove(existing.Id);
            }
            var (file, args) = shellKey == "powershell"
                ? ("powershell.exe",
                   new[] { "-NoLogo", "-NoExit", "-NoProfile" })
                : ("cmd.exe", new[] { "/Q" });
            var proc = WinProcessLauncher.Start(file, args, cwd: cwd,
                env: SessionEnvironment(shellKey),
                stdin: StdInMode.Pipe, stdout: StdOutMode.Pipe,
                stderr: StdErrMode.MergeWithStdout, noWindow: true);
            session = new Session
            {
                Id = sessionId, Shell = shellKey, Cwd = cwd, Proc = proc,
                Owner = ownerValue, Visible = visibleValue,
                BufferCap = BufferChars,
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

    // A cmd session launched from another terminal session inherits
    // that shell's PROMPT environment variable, whose OSC 133 marks
    // would make the child's very first prompt look like the install
    // signal and the install prompt look like the first command's
    // completion. Start cmd with the plain default prompt; shell
    // integration then installs its own prompt command.
    private static Dictionary<string, string>? SessionEnvironment(
        string shellKey)
    {
        if (shellKey != "cmd") return null;
        var env = new Dictionary<string, string>(
            StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry entry in
                 Environment.GetEnvironmentVariables())
            env[(string)entry.Key] = (string)entry.Value!;
        env["PROMPT"] = "$P$G";
        return env;
    }

    private static void OpenMirror(Session session)
    {
        var path = Path.Combine(Path.GetTempPath(),
            $"windows-mcp-terminal-{session.Id}-{Guid.NewGuid():N}.log");
        File.WriteAllText(path,
            $"Windows-MCP Terminal session {session.Id} ({session.Shell}) " +
            $"cwd={session.Cwd ?? Environment.CurrentDirectory}" +
            (session.Owner == null ? "" : $" owner={session.Owner}") +
            "\n" +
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
            $"$serverPid = {Environment.ProcessId}\n" +
            "$pos = 0\n" +
            "$out = [Console]::OpenStandardOutput()\n" +
            "while ($true) {\n" +
            "  if (-not (Test-Path -LiteralPath $path)) { break }\n" +
            "  if (-not (Get-Process -Id $serverPid " +
            "-ErrorAction SilentlyContinue)) { break }\n" +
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
            $"title {WindowTitle(session)}\r\n" +
            $"powershell.exe -NoProfile -EncodedCommand {encoded}\r\n",
            Encoding.ASCII);
        // /c, never /k: the follower exits when the log is deleted
        // or the server process dies, and the console window must
        // close with it. /k kept the empty window alive forever,
        // which is how orphan mirror windows accumulated across
        // server restarts.
        session.Viewer = WinProcessLauncher.Start(
            "cmd.exe", ["/c", Path.GetFileName(batPath)],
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
            // Shell exited: the mirror window closes with it instead
            // of lingering as a dead watcher.
            CloseMirror(session);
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
        long completionSequence, readySequence;
        bool installPending;
        lock (session.Gate)
        {
            last = session.Completions.LastOrDefault(
                c => c.Sequence > session.ReadySequence);
            completionSequence = session.CompletionSequence;
            readySequence = session.ReadySequence;
            installPending = session.InstallPending;
        }
        return new JsonObject
        {
            ["session_id"] = session.Id,
            ["shell"] = session.Shell,
            ["cwd"] = session.Cwd,
            ["owner"] = session.Owner,
            ["reused"] = session.Reused,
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
            ["completion_sequence"] = completionSequence,
            ["ready_sequence"] = readySequence == long.MaxValue
                ? null : JsonValue.Create(readySequence),
            ["install_pending"] = installPending,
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
            if (session.CompletionSequence > 0)
            {
                session.InstallPending = false;
                session.ReadySequence = session.CompletionSequence;
                session.ConsumedSequence = session.CompletionSequence;
            }
            // No signal yet: leave InstallPending/ReadySequence alone
            // so the late first signal is still treated as the
            // install prompt by Append, not as a command completion.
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
        long afterSequence = 0, bool emptyAtStart = false)
    {
        var deadline = DateTimeOffset.Now +
                       TimeSpan.FromSeconds(timeoutSeconds);
        // An output-less command completes exactly at startOffset.
        // That counts only when afterSequence already excludes every
        // earlier completion (run and default result); an explicit
        // offset re-query must not match the previous completion
        // sitting at that offset, so it requires EndOffset past it.
        bool Matches(Completion c) =>
            c.Sequence > session.ReadySequence &&
            c.Sequence > afterSequence &&
            (emptyAtStart
                ? c.EndOffset >= startOffset
                : c.EndOffset > startOffset);
        while (true)
        {
            Completion? found;
            bool readerDone, closed;
            lock (session.Gate)
            {
                found = session.Completions.FirstOrDefault(Matches);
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
                if (session.Completions.Any(Matches) ||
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
                    found = session.Completions.FirstOrDefault(Matches);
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
        Completion? completion,
        int maxOutputChars = DefaultMaxOutputChars)
    {
        var endOffset = completion?.EndOffset ?? session.TotalOffset;
        var slice = session.SliceRange(startOffset, endOffset,
            maxOutputChars);
        var result = Status(session);
        result["output"] = slice.Text;
        result["offset"] = slice.Start;
        result["next_offset"] = slice.NextOffset;
        result["output_end_offset"] = slice.EndOffset;
        result["completion_offset"] = completion == null
            ? null : JsonValue.Create(completion.EndOffset);
        result["truncated"] = slice.Truncated;
        result["has_more"] = slice.HasMore;
        result["output_lost"] = slice.OutputLost;
        result["lost_from_offset"] = slice.LostFromOffset == null
            ? null : JsonValue.Create(slice.LostFromOffset.Value);
        result["lost_to_offset"] = slice.LostToOffset == null
            ? null : JsonValue.Create(slice.LostToOffset.Value);
        result["max_output_chars"] = maxOutputChars;
        result["completed"] = completed;
        result["timed_out"] = timedOut;
        var code = completion?.ExitCode ??
            (completed ? session.Proc.ExitCode : null);
        result["command_exit_code"] = code == null
            ? null : JsonValue.Create(code.Value);
        result["running"] = !completed && !session.Proc.HasExited;
        return result;
    }

    internal static CommandRecord RegisterCommand(Session session,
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
                    "retained in the session output buffer");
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
        Session session, string commandId, double timeoutSeconds,
        int? offset = null,
        int maxOutputChars = DefaultMaxOutputChars)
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
                    "retained while their output range stays in the " +
                    "session clean-output buffer and expire when that " +
                    "range is pushed out past the buffer cap; " +
                    "the command was not re-executed");
            record = found;
        }
        var segmentOffset = offset ?? record.StartOffset;
        if (segmentOffset < record.StartOffset)
            throw new ArgumentException(
                $"offset {segmentOffset} is before command_id " +
                $"{PyText.Repr(commandId)} start offset " +
                $"{record.StartOffset}; page from the run/result " +
                "next_offset instead");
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
                DeleteCleanup(record);
                if (record.StartOffset >= session.ConsumeCursor)
                    Consume(session, completion);
                if (segmentOffset > completion.EndOffset)
                    throw new ArgumentException(
                        $"offset {segmentOffset} is past command_id " +
                        $"{PyText.Repr(commandId)} completion offset " +
                        $"{completion.EndOffset}");
                var done = CompletionResult(session, segmentOffset,
                    completed: true, timedOut: false, completion,
                    maxOutputChars);
                return AnnotateRecord(done, session, record,
                    completed: true);
            }
            if (session.Proc.HasExited && (readerDone || closed))
            {
                Consume(session, null);
                var exited = CompletionResult(session,
                    segmentOffset, completed: true,
                    timedOut: false, completion: null,
                    maxOutputChars);
                return AnnotateRecord(exited, session, record,
                    completed: true);
            }
            var remaining = deadline - DateTimeOffset.Now;
            if (remaining <= TimeSpan.Zero)
            {
                var timed = CompletionResult(session, segmentOffset,
                    completed: false,
                    timedOut: timeoutSeconds > 0, completion: null,
                    maxOutputChars);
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


    private static void DeleteCleanup(CommandRecord? record)
    {
        if (record?.CleanupPath == null) return;
        try { File.Delete(record.CleanupPath); } catch { }
        record.CleanupPath = null;
    }

    /// <summary>Prepare one run submission so it produces exactly
    /// one prompt completion. A multi-line command written raw
    /// prompts after every line, so run returned after the first
    /// line and every later run returned the previous line's
    /// output (one-command lag). PowerShell multi-line runs as a
    /// dot-sourced script block (variables and cwd persist); cmd
    /// multi-line runs through a temporary batch file invoked with
    /// call (cwd and environment persist). Single-line commands
    /// are written unchanged.</summary>
    private static string PrepareRunCommand(Session session,
        string command, CommandRecord record)
    {
        if (!command.Contains('\n')) return command;
        if (session.Shell == "powershell")
        {
            var script = command.Replace("\r\n", "\n");
            var encoded = Convert.ToBase64String(
                Encoding.UTF8.GetBytes(script));
            return ". ([ScriptBlock]::Create(" +
                "[Text.Encoding]::UTF8.GetString(" +
                $"[Convert]::FromBase64String('{encoded}'))))";
        }
        var path = Path.Combine(Path.GetTempPath(),
            $"windows-mcp-run-{Guid.NewGuid():N}.bat");
        var body = command.Replace("\r\n", "\n")
            .Replace("\n", "\r\n");
        File.WriteAllText(path, "@echo off\r\n" + body + "\r\n",
            Utf8NoBom);
        record.CleanupPath = path;
        return $"call \"{path}\"";
    }

    /// <summary>Drain completions left by earlier submissions
    /// (a timed-out run, an input-only send, or an extra prompt
    /// signal) before writing a new command. Without this, the
    /// next run matched the first unconsumed completion and
    /// returned the previous command's output, shifting every
    /// later result by one command. Drained output stays in the
    /// retained buffer and remains recoverable by command_id or
    /// explicit offset. Returns false when the deadline passes
    /// with a previous command still running; the new command is
    /// then not sent.</summary>
    private static async Task<bool> DrainPendingAsync(
        Session session, DateTimeOffset deadline)
    {
        while (true)
        {
            CommandRecord? pending;
            lock (session.Gate)
            {
                var unconsumed = session.Completions.FirstOrDefault(
                    c => c.Sequence > session.ReadySequence &&
                         c.Sequence > session.ConsumedSequence);
                if (unconsumed != null)
                {
                    Consume(session, unconsumed);
                    continue;
                }
                pending = session.PendingCommands.Count > 0
                    ? session.PendingCommands.Peek() : null;
                if (pending == null) return true;
                if (pending.Completion != null)
                {
                    Consume(session, pending.Completion);
                    DeleteCleanup(pending);
                    continue;
                }
            }
            if (session.Proc.HasExited || session.Closed)
                return true;
            var remaining = deadline - DateTimeOffset.Now;
            if (remaining <= TimeSpan.Zero) return false;
            var changed = session.ChangedTask;
            lock (session.Gate)
            {
                if (pending.Completion != null ||
                    session.ReaderDone || session.Closed)
                    continue;
            }
            await Task.WhenAny(changed, Task.Delay(remaining),
                session.Proc.WaitAsync(remaining));
        }
    }

    /// <summary>Event-wait for this exact record's completion,
    /// shell exit, or the deadline. Waiting on the record (not
    /// the first unconsumed completion) keeps a run's result
    /// attributed to its own command.</summary>
    private static async Task<(bool Completed, bool TimedOut,
        Completion? Completion)> WaitForRecordAsync(
        Session session, CommandRecord record,
        DateTimeOffset deadline)
    {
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
                return (true, false, completion);
            if (session.Proc.HasExited && (readerDone || closed))
                return (true, false, null);
            if (closed) return (session.Proc.HasExited, false, null);
            var remaining = deadline - DateTimeOffset.Now;
            if (remaining <= TimeSpan.Zero)
                return (false, true, null);
            var changed = session.ChangedTask;
            lock (session.Gate)
            {
                if (record.Completion != null ||
                    session.ReaderDone || session.Closed)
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
        string? commandId = null,
        int maxOutputChars = DefaultMaxOutputChars)
    {
        if (command == null)
            throw new ArgumentException("command is required for mode 'run'");
        CheckTimeout(timeoutSeconds);
        CheckMaxOutputChars(maxOutputChars);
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
                completed: false, timedOut: false, completion: null,
                maxOutputChars);
            return AnnotateRecord(inputResult, session, inputRecord,
                completed: false);
        }
        await session.RunGate.WaitAsync();
        try
        {
            var deadline = DateTimeOffset.Now +
                TimeSpan.FromSeconds(timeoutSeconds);
            if (!await DrainPendingAsync(session, deadline))
            {
                // A previous command is still running and the
                // timeout budget is spent draining it. The new
                // command was not sent and its command_id was not
                // registered, so the caller can retry the same id
                // or recover the previous command by result.
                int drainStart;
                lock (session.Gate)
                    drainStart = session.ConsumeCursor;
                var notSent = CompletionResult(session, drainStart,
                    completed: false, timedOut: true,
                    completion: null, maxOutputChars);
                notSent["sent"] = false;
                if (!string.IsNullOrEmpty(commandId))
                    notSent["command_id"] = commandId;
                return AnnotateRecord(notSent, session, null,
                    completed: false);
            }
            int startOffset;
            lock (session.Gate)
                startOffset = session.ConsumeCursor;
            var record = RegisterCommand(session, commandId,
                startOffset);
            session.MirrorWrite($"> {command}\n");
            Write(session,
                PrepareRunCommand(session, command, record));
            var (completed, timedOut, completion) =
                await WaitForRecordAsync(session, record, deadline);
            if (completed)
            {
                Consume(session, completion);
                DeleteCleanup(record);
            }
            var result = CompletionResult(session, startOffset,
                completed, timedOut, completion, maxOutputChars);
            result["sent"] = true;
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
        string? commandId = null,
        int maxOutputChars = DefaultMaxOutputChars)
    {
        CheckTimeout(timeoutSeconds);
        CheckMaxOutputChars(maxOutputChars);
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
                timeoutSeconds, offset, maxOutputChars);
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
                timeoutSeconds, afterSequence,
                emptyAtStart: offset == null);
        if (completed && (offset == null ||
                startOffset >= session.ConsumeCursor))
            Consume(session, completion);
        return AnnotateRecord(
            CompletionResult(session, startOffset, completed,
                timedOut, completion, maxOutputChars),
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
        CloseMirror(session);
        lock (_gate) _sessions.Remove(session.Id);
        var result = Status(session);
        result["closed"] = true;
        proc.Dispose();
        session.NotifyChanged();
        return result;
    }

    /// <summary>Close the mirror window and delete its log files.
    /// Idempotent; called on session close, shell exit, and server
    /// shutdown so mirror windows never outlive their session.</summary>
    internal static void CloseMirror(Session session)
    {
        if (session.Viewer is { } viewer)
        {
            if (!viewer.HasExited)
            {
                TaskKillTree(viewer.Pid);
                if (!viewer.HasExited) viewer.Terminate();
            }
            session.Viewer = null;
            viewer.Dispose();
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
    }

    /// <summary>Extract the mirror batch file name from a viewer
    /// command line, or null when the process is not a mirror
    /// viewer. Viewers run
    /// <c>cmd.exe /c|/k windows-mcp-terminal-&lt;id&gt;-&lt;guid&gt;.log.bat</c>
    /// from the temp folder.</summary>
    internal static string? MirrorBatFileName(string? commandLine)
    {
        if (string.IsNullOrEmpty(commandLine)) return null;
        foreach (var token in commandLine.Split(
                     [' ', '"'], StringSplitOptions.RemoveEmptyEntries))
        {
            var name = Path.GetFileName(token);
            if (name.StartsWith("windows-mcp-terminal-",
                    StringComparison.OrdinalIgnoreCase)
                && name.EndsWith(".log.bat",
                    StringComparison.OrdinalIgnoreCase))
                return name;
        }
        return null;
    }

    /// <summary>Read the server PID embedded in a mirror batch
    /// file's encoded follower script, or null when unreadable.
    /// The follower script carries <c>$serverPid = &lt;pid&gt;</c> so
    /// it can exit when its server dies; the same value tells a
    /// later server whether the viewer is an orphan.</summary>
    internal static int? MirrorServerPid(string? batText)
    {
        if (string.IsNullOrEmpty(batText)) return null;
        const string marker = "-EncodedCommand ";
        var at = batText.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0) return null;
        var encoded = batText[(at + marker.Length)..]
            .Split([' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault();
        if (encoded == null) return null;
        try
        {
            var script = Encoding.Unicode.GetString(
                Convert.FromBase64String(encoded));
            const string pidMarker = "$serverPid = ";
            var pidAt = script.IndexOf(pidMarker,
                StringComparison.Ordinal);
            if (pidAt < 0) return null;
            var digits = new string(script[(pidAt + pidMarker.Length)..]
                .TakeWhile(char.IsDigit).ToArray());
            return int.TryParse(digits, out var pid) ? pid : null;
        }
        catch { return null; }
    }

    /// <summary>A mirror viewer is an orphan when its batch file is
    /// gone or the server that created it is no longer running.
    /// A viewer whose server is alive belongs to that server and
    /// is never touched.</summary>
    internal static bool IsOrphanMirror(
        string? commandLine, string? batText, Func<int, bool> pidAlive)
    {
        if (MirrorBatFileName(commandLine) == null) return false;
        var serverPid = MirrorServerPid(batText);
        return serverPid == null || !pidAlive(serverPid.Value);
    }

    private static bool PidAlive(int pid)
    {
        if (pid == Environment.ProcessId) return true;
        try
        {
            using var proc = System.Diagnostics.Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch { return false; }
    }

    /// <summary>Kill mirror viewers left behind by a previous
    /// server (restart or force-kill) and delete their log/batch
    /// files. Called once at serve startup, before any session of
    /// this server exists; viewers of a still-running server are
    /// kept. Returns how many orphans were removed.</summary>
    public static int CleanupOrphanMirrors()
    {
        var removed = 0;
        try
        {
            const string query =
                "Get-CimInstance Win32_Process -Filter \"Name='cmd.exe'\" " +
                "| Where-Object { $_.CommandLine -like " +
                "'*windows-mcp-terminal-*.log.bat*' } " +
                "| Select-Object ProcessId,CommandLine " +
                "| ConvertTo-Json -Compress";
            using var probe = WinProcessLauncher.Start(
                "powershell.exe",
                ["-NoProfile", "-Command", query],
                stdin: StdInMode.DevNull, stdout: StdOutMode.Pipe,
                stderr: StdErrMode.DevNull, noWindow: true);
            var output = new StreamReader(probe.Stdout!).ReadToEnd();
            if (!probe.Wait(30000)) return 0;
            if (string.IsNullOrWhiteSpace(output)) return 0;
            var parsed = JsonNode.Parse(output);
            var rows = parsed is JsonArray array
                ? array : new JsonArray(parsed);
            foreach (var row in rows)
            {
                var pid = row?["ProcessId"]?.GetValue<int>() ?? 0;
                var commandLine = row?["CommandLine"]?.GetValue<string>();
                var batName = MirrorBatFileName(commandLine);
                if (pid <= 0 || batName == null) continue;
                var batPath = Path.Combine(Path.GetTempPath(), batName);
                string? batText = null;
                try { batText = File.ReadAllText(batPath); }
                catch { /* missing batch file: orphan */ }
                if (!IsOrphanMirror(commandLine, batText, PidAlive))
                    continue;
                TaskKillTree(pid);
                var logPath = batPath[..^".bat".Length];
                foreach (var file in new[] { logPath, batPath })
                {
                    try { File.Delete(file); } catch { }
                }
                removed++;
            }
        }
        catch { /* startup cleanup is best-effort */ }
        return removed;
    }

    /// <summary>Close every session (server shutdown): shells and
    /// mirror windows end together.</summary>
    public void CloseAll()
    {
        List<string> ids;
        lock (_gate) ids = _sessions.Keys.ToList();
        foreach (var id in ids)
        {
            try { Close(id); } catch { /* shutdown best-effort */ }
        }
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

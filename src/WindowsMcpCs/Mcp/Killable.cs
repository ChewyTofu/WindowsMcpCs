using System.Text.Json.Nodes;

namespace WindowsMcpCs.Mcp;

/// <summary>
/// Killable-work registry for the Batch whole-batch timeout
/// (py infrastructure/killable.py). Cancelling a task does not stop work
/// that already left the async context, so while a Batch step runs, tools
/// that start work which can be ended from outside register it here:
/// the PowerShell command process and a Terminal.send session. Batch
/// opens a scope per step (AsyncLocal, so registrations from worker
/// threads land in the same list). On timeout Batch kills everything
/// registered for that step and confirms death before returning.
/// Work that registered nothing is in-process work Batch cannot kill;
/// the report says so instead of pretending otherwise.
/// </summary>
public static class Killable
{
    /// <summary>How long Batch waits, after the deadline, for killable
    /// work to die before reporting it as possibly still running.</summary>
    public const double KillGraceSeconds = 5.0;

    internal sealed class Work
    {
        public required string Kind;
        public required string Label;
        public required Func<Task<bool>> Kill;
        public Func<bool>? IsRunning;
        public int? Pid;
        public string? SessionId;
        public bool Finished;

        public JsonObject Describe()
        {
            var item = new JsonObject
            {
                ["kind"] = Kind,
                ["label"] = Label,
            };
            if (Pid != null) item["pid"] = Pid.Value;
            if (SessionId != null) item["session_id"] = SessionId;
            return item;
        }

        public bool Running()
        {
            if (Finished) return false;
            try { return IsRunning?.Invoke() ?? true; }
            catch { return true; }
        }
    }

    private static readonly AsyncLocal<List<Work>?> Current = new();

    internal sealed class StepScope(List<Work> works, List<Work>? previous)
        : IDisposable
    {
        public List<Work> Works { get; } = works;
        public void Dispose() => Current.Value = previous;
    }

    internal static StepScope BeginStep()
    {
        var works = new List<Work>();
        var previous = Current.Value;
        Current.Value = works;
        return new StepScope(works, previous);
    }

    private sealed class Registration(Work work) : IDisposable
    {
        public void Dispose() => work.Finished = true;
    }

    /// <summary>
    /// Register work with the running Batch step, if there is one.
    /// Outside a Batch step this is a no-op registration. Dispose the
    /// returned handle when the work finishes normally; it is then
    /// reported as already finished rather than still running.
    /// <paramref name="kill"/> ends the work and returns true when it is
    /// confirmed dead.
    /// </summary>
    public static IDisposable Register(string description,
        Func<Task<bool>> kill)
    {
        var kind = description.Contains("terminal",
                StringComparison.OrdinalIgnoreCase)
            ? "terminal_session"
            : "process";
        return Register(kind, description, kill, null, null, null);
    }

    /// <summary>Full form matching py KillableWork fields.</summary>
    public static IDisposable Register(string kind, string label,
        Func<Task<bool>> kill, Func<bool>? isRunning = null,
        int? pid = null, string? sessionId = null)
    {
        var work = new Work
        {
            Kind = kind,
            Label = label,
            Kill = kill,
            IsRunning = isRunning,
            Pid = pid,
            SessionId = sessionId,
        };
        var works = Current.Value;
        if (works != null)
        {
            lock (works) works.Add(work);
        }
        return new Registration(work);
    }

    internal static Task<JsonObject> TerminateCurrentAsync() =>
        TerminateAsync(Current.Value ?? []);

    internal static async Task<JsonObject> TerminateAsync(
        List<Work> works, double graceSeconds = KillGraceSeconds)
    {
        List<Work> snapshot;
        lock (works) snapshot = [.. works];
        var deadline = DateTimeOffset.UtcNow +
                       TimeSpan.FromSeconds(graceSeconds);
        var items = new JsonArray();
        var running = new List<(Work Work, JsonObject Item)>();
        foreach (var work in snapshot)
        {
            var item = work.Describe();
            items.Add(item);
            if (work.Running())
            {
                running.Add((work, item));
            }
            else
            {
                item["killed"] = false;
                item["still_running"] = false;
                item["already_finished"] = true;
            }
        }

        if (running.Count > 0)
        {
            // Issue every kill first, then confirm: one slow kill must
            // not delay ending the others.
            var killTasks = running.Select(async entry =>
            {
                try { return (Ok: await entry.Work.Kill(), Error: (string?)null); }
                catch (Exception ex)
                {
                    return (Ok: false,
                        Error: $"{ex.GetType().Name}: {ex.Message}");
                }
            }).ToArray();
            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining > TimeSpan.Zero)
            {
                var all = Task.WhenAll(killTasks);
                await Task.WhenAny(all, Task.Delay(remaining));
            }
            // Poll is_running until the grace deadline (py: 0.05s).
            while (DateTimeOffset.UtcNow < deadline &&
                   running.Any(e => e.Work.IsRunning != null && e.Work.Running()))
                await Task.Delay(50);
            for (var i = 0; i < running.Count; i++)
            {
                var (work, item) = running[i];
                bool still;
                if (work.IsRunning != null)
                {
                    still = work.Running();
                }
                else if (killTasks[i].IsCompletedSuccessfully)
                {
                    still = !killTasks[i].Result.Ok;
                }
                else
                {
                    still = true;
                }
                item["killed"] = !still;
                item["still_running"] = still;
                if (still && killTasks[i].IsCompletedSuccessfully &&
                    killTasks[i].Result.Error != null)
                    item["kill_error"] = killTasks[i].Result.Error;
            }
        }

        var killedAny = items.Any(i => i!["killed"]?.GetValue<bool>() == true);
        var stillRunning = items.Count == 0 ||
            items.Any(i => i!["still_running"]?.GetValue<bool>() == true);
        string note;
        if (items.Count == 0)
        {
            note = "no killable subprocess or terminal work was registered " +
                   "for this step; cancellation was delivered, but in-process " +
                   "work in a worker thread cannot be killed and may still " +
                   "be running";
        }
        else if (stillRunning)
        {
            note = "kill was attempted for the registered work but it was " +
                   $"not confirmed dead within {graceSeconds:g}s; it may " +
                   "still be running";
        }
        else if (killedAny)
        {
            note = "registered killable work was killed and confirmed dead";
            if (items.Any(i => i!["kind"]?.GetValue<string>() ==
                               "terminal_session"))
                note += "; the terminal session was closed and its state is lost";
            if (items.Any(i => i!["kind"]?.GetValue<string>() == "process"))
                note += "; programs the command started to run on their own " +
                        "(GUI or detached) are left running, as with the " +
                        "PowerShell tool's own timeout";
        }
        else
        {
            note = "registered work had already finished when the deadline passed";
        }
        return new JsonObject
        {
            ["cancelled"] = true,
            ["killed"] = killedAny && !stillRunning,
            ["still_running"] = stillRunning,
            ["killable_work"] = items,
            ["note"] = note,
        };
    }
}

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using WindowsMcpCs.Authorization;

namespace WindowsMcpCs.Desktop;

/// <summary>A held desktop-control lease. Dispose ends the outer call.</summary>
public interface IControlLease : IDisposable
{
    /// <summary>Throw ControlPreemptedException if this lease was preempted/released.</summary>
    void Checkpoint();
}

/// <summary>
/// The running call lost desktop control (takeover, release=true, fault,
/// overlay failure, request closed). Code is CONTROL_PREEMPTED and
/// Status carries the coordinator status plus executed_steps.
/// </summary>
public class ControlPreemptedException : Exception
{
    public ControlPreemptedException(string message, int executedSteps = 0)
        : base(message)
    {
        ExecutedSteps = executedSteps;
    }

    public int ExecutedSteps { get; }
    public virtual string Code => "CONTROL_PREEMPTED";
    public JsonObject? Status { get; internal set; }
}

/// <summary>
/// A control call was refused before it started. Code is one of
/// USER_CONTROL / TAKEOVER_PENDING / CONTROL_UNAVAILABLE /
/// CONTROL_DENIED / PHYSICAL_INPUT_HELD; Status is the coordinator
/// status object. The dispatcher converts this to a structured error
/// result {"code": ..., "status": ...}, as the original gate does.
/// </summary>
public sealed class ControlDeniedException : Exception
{
    public ControlDeniedException(string code, JsonObject status)
        : base($"{code}: {status["state"]?.GetValue<string>()}")
    {
        Code = code;
        Status = status;
    }

    public string Code { get; }
    public JsonObject Status { get; }
}

/// <summary>Test seams; production uses the defaults.</summary>
internal sealed class ControlOptions
{
    public bool StartThreads = true;
    public bool UseOverlay = true;
    public Func<int, string>? ConsentAsk;
    public Func<double>? Clock;
}

/// <summary>
/// Desktop ownership coordinator: faithful port of
/// py desktop/control.py (+ control_hooks/worker/recovery/win32 and the
/// gate flow in tools/control_notifications.py).
///
/// States: disabled / unavailable / user / ready / ai /
/// takeover_pending. AI ownership lasts until the outer call ends (a
/// Batch lease holds it across steps), Ctrl+Alt+Shift+Backspace, or
/// release=true. Mouse movement/buttons/wheel never take the desktop
/// back, mark user activity, or block acquisition; the only user
/// release is Ctrl+Alt+Shift+Backspace. Physical keyboard activity
/// outside a lease marks the user state until idle, and while AI owns
/// the desktop low-level hooks suppress physical input (injected
/// input passes).
/// Before a new control period a consent countdown may ask the person
/// (default 10 s, 0 = off): Allow starts immediately with a 1 s grace,
/// Deny/close refuses and does not ask again until idle, an unattended
/// timeout allows, a timeout with input refuses. Consent persists until
/// takeover. The blue overlay must acknowledge visibility before a lease
/// tool runs; overlay death invalidates the lease and fails open.
///
/// Construction starts the coordinator (overlay, hooks, worker) like the
/// original server lifespan: with control enabled and no interactive
/// desktop (or hooks that cannot install) the constructor throws, which
/// fails server startup exactly as the original does. One instance per
/// process is expected; InputLedger and the capture facade are static.
/// Control settings are read once here (restart to change), matching the
/// original.
/// </summary>
public sealed class ControlState : IDisposable
{
    private const double ConsentGraceSeconds = 1.0;
    private const double CallLeaseTimeoutSeconds = 30.0;

    private readonly object _gate = new();
    private readonly ControlOptions _options;
    private readonly string _languageTag;

    public bool Enabled { get; }
    public double IdleTimeoutSeconds { get; }
    public double ConsentCountdownSeconds { get; }

    // Granted by the consent prompt; revoked whenever the person takes the desktop.
    private bool _consented;
    // Refused, ignored while working, or took the desktop back: do not ask again until idle.
    private bool _declined;
    private double _consentStarted;
    // Keyboard input stamped before this moment is not user activity: inf
    // while the prompt is open, then the moment the person allowed control.
    private double _inputFloor;
    private string _state = "unavailable";
    private long _generation;
    private int _activeCalls;
    private double? _activeCallSince;
    // Outer calls (Batch) holding ownership across their GUI sub-calls.
    private int _holdDepth;
    private double _lastUser;
    private double _lastKeyboardEvent; // Written before hook events enter the queue.
    private bool _visualArmed;
    private bool _visualPaused;
    private double _visualEventStamp;
    private readonly ConcurrentQueue<string> _events = new();
    private readonly ManualResetEventSlim _wakeWorker = new(false);
    private volatile bool _stop;
    private readonly ManualResetEventSlim _ready = new(false);
    private Thread? _pumpThread;
    private Thread? _workerThread;
    private Exception? _startupError;
    private double _threadBeat;
    private IntPtr _pumpEvent;
    private volatile bool _pumpIdle;
    private double _pumpPingAt;
    private volatile bool _suppress; // Atomic snapshot read by the hook callbacks.
    private double _deadline;
    private volatile bool _emergency;
    private string? _failReason;
    private volatile bool _fastTakeover;
    private volatile bool _fastPending;
    private volatile bool _rotating;
    private readonly ConcurrentDictionary<int, byte> _pressed = new();
    private readonly ConcurrentDictionary<int, byte> _mouseDown = new();
    private readonly ConcurrentDictionary<int, byte> _deliveredKeys = new();
    private readonly ConcurrentDictionary<int, byte> _deliveredMouse = new();
    private readonly ConcurrentDictionary<int, byte> _quarantine = new();
    private IntPtr _mouseHook;
    private IntPtr _keyHook;
    private ControlWin32.HookProc? _mouseCallback;
    private ControlWin32.HookProc? _keyCallback;
    private ControlWin32.WndProc? _windowCallback;
    private volatile bool _rotate;
    private object _faultToken = new();
    private object? _rehookCompleted;
    private ControlOverlay? _overlay;
    private bool _disposed;

    private readonly SemaphoreSlim _callLock = new(1, 1);
    private readonly SemaphoreSlim _captureLock = new(1, 1);
    private long? _captureGeneration;
    private bool _captureHeld;

    [ThreadStatic] private static bool _beginNotificationActive;

    private static readonly AsyncLocal<Lease?> Current = new();
    private static ControlState? _currentInstance;
    private static int _processExitHooked;

    /// <summary>
    /// USER_CONTROL / AI_CONTROL_AVAILABLE transitions with the new
    /// generation, for the core to push as send_log_message. Fires on
    /// whichever thread observed the transition; handlers must not block.
    /// </summary>
    public event Action<string, long>? StateChanged;

    /// <summary>Every applied status snapshot (extra, beyond the contract).</summary>
    public event Action<JsonObject>? StatusChanged;

    private string _notifiedState = "unavailable";
    private long _notifiedGeneration = -1;

    /// <summary>
    /// Optional UIA-worker status provider for StatusJson's ui_busy /
    /// uia_worker fields (owned by the desktop/system area). Defaults to
    /// an idle worker shape matching py thread_affinity.uia_worker_status.
    /// </summary>
    public static Func<JsonObject>? UiaWorkerStatusProvider { get; set; }

    public ControlState(ServerConfig config) : this(config, new ControlOptions())
    {
    }

    internal ControlState(ServerConfig config, ControlOptions options)
        : this(
            config.ControlEnabled,
            config.ControlIdleTimeoutSeconds,
            config.ControlConsentCountdownSeconds,
            config.Language ?? "",
            options)
    {
    }

    internal ControlState(
        bool enabled, double idleTimeoutSeconds, double consentCountdownSeconds,
        string languageTag, ControlOptions options)
    {
        _options = options;
        Enabled = enabled;
        IdleTimeoutSeconds = idleTimeoutSeconds;
        ConsentCountdownSeconds = consentCountdownSeconds;
        _languageTag = languageTag;
        _currentInstance = this;
        InputLedger.KeyPhysicalDelivered = PhysicalKeyDown;
        InputLedger.ButtonPhysicalDelivered = PhysicalMouseDown;
        if (Interlocked.Exchange(ref _processExitHooked, 1) == 0)
        {
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                try { InputLedger.ReleaseAll(); } catch { }
            };
        }
        // The UIA watchdog is opt-in and independent of control enablement;
        // failure degrades to running without it, as in the original.
        UiaWatchdog.StartIfEnabled();
        Start();
    }

    private void InitNotified()
    {
        lock (_gate)
        {
            var snapshot = SnapshotLocked(Now());
            _notifiedState = snapshot.State;
            _notifiedGeneration = snapshot.Generation;
        }
    }

    private double Now() => _options.Clock?.Invoke() ?? ControlClock.NowSeconds;

    private double LastKeyboardEvent
    {
        get => Volatile.Read(ref _lastKeyboardEvent);
        set => Volatile.Write(ref _lastKeyboardEvent, value);
    }

    private double Deadline
    {
        get => Volatile.Read(ref _deadline);
        set => Volatile.Write(ref _deadline, value);
    }

    // ---- status ----------------------------------------------------------

    private sealed record Snapshot(
        string State, long Generation, double WaitSeconds, bool Enabled,
        double IdleTimeoutSeconds, string? Reason)
    {
        public JsonObject ToJson()
        {
            var json = new JsonObject
            {
                ["state"] = State,
                ["generation"] = Generation,
                ["wait_seconds"] = WaitSeconds,
                ["enabled"] = Enabled,
                ["idle_timeout_seconds"] = IdleTimeoutSeconds,
            };
            if (Reason != null) json["reason"] = Reason;
            return json;
        }
    }

    private Snapshot SnapshotLocked(double now)
    {
        var state =
            !Enabled ? "disabled"
            : _emergency || _stop || _state == "unavailable" ? "unavailable"
            : _fastTakeover ? "user"
            : _fastPending && _state == "ai" ? "takeover_pending"
            : _state;
        var lastInput = Math.Max(_lastUser, LastKeyboardEvent);
        var wait = state == "user"
            ? Math.Max(0.0, lastInput + IdleTimeoutSeconds - now)
            : 0.0;
        return new Snapshot(
            state, _generation, wait, Enabled, IdleTimeoutSeconds,
            state == "unavailable" ? _failReason : null);
    }

    private Snapshot StatusSnapshot()
    {
        if (!Enabled)
        {
            // A read must not tick ownership or release holds between MCP calls.
            lock (_gate) return SnapshotLocked(Now());
        }
        if (_emergency) MarkUnavailable();
        var now = Now();
        Snapshot result;
        bool changed;
        lock (_gate)
        {
            changed = _emergency ? SetLocked("unavailable") : TickLocked(now);
            result = SnapshotLocked(now);
        }
        if (changed) Notify(result);
        return result;
    }

    /// <summary>
    /// state, generation, wait_seconds, enabled, idle_timeout_seconds
    /// [, reason], ui_busy, uia_worker (py tools/control_status.py).
    /// </summary>
    public JsonObject StatusJson()
    {
        var json = StatusSnapshot().ToJson();
        var worker = UiaWorkerStatusProvider?.Invoke() ?? new JsonObject
        {
            ["busy"] = false,
            ["busy_seconds"] = 0.0,
            ["abandoned_calls"] = 0,
            ["queued_calls"] = 0,
            ["last_completed_age_seconds"] = null,
        };
        json["ui_busy"] = worker["busy"]?.GetValue<bool>() ?? false;
        json["uia_worker"] = worker;
        return json;
    }

    private void Notify(Snapshot result)
    {
        if (result.State != "ai")
        {
            // Serialize hold cleanup against a new lease, before any
            // listener can wait on a visual effect or an MCP transport.
            lock (_gate)
            {
                if (result.Generation != _generation) return;
                try
                {
                    InputLedger.ReleaseAll();
                }
                catch
                {
                    FailOpen();
                    SetLocked("unavailable");
                    result = SnapshotLocked(Now());
                }
            }
        }
        ApplyOverlay(result);
        // USER_CONTROL / AI_CONTROL_AVAILABLE, generation-ordered like the
        // original notifier (cross-thread delivery can reorder events).
        string? eventName = null;
        lock (_gate)
        {
            if (result.Generation > _notifiedGeneration)
            {
                var previous = _notifiedState;
                _notifiedState = result.State;
                _notifiedGeneration = result.Generation;
                if (result.State == "user" && previous is "ready" or "ai" or "takeover_pending")
                    eventName = "USER_CONTROL";
                else if (result.State == "ready" && previous == "user")
                    eventName = "AI_CONTROL_AVAILABLE";
            }
        }
        try { StatusChanged?.Invoke(result.ToJson()); } catch { }
        if (eventName != null)
        {
            try { StateChanged?.Invoke(eventName, result.Generation); } catch { }
        }
    }

    private void ApplyOverlay(Snapshot result)
    {
        var overlay = _overlay;
        if (overlay == null) return;
        // Only a new MCP lease waits for the visible acknowledgement on
        // its own thread; other transitions must not block callers (and
        // never the hook pump).
        if (result.State == "ai" && _beginNotificationActive)
        {
            ApplyOverlayNow(result);
        }
        else
        {
            _ = Task.Run(() => ApplyOverlayNow(result));
        }
    }

    private void ApplyOverlayNow(Snapshot result)
    {
        var overlay = _overlay;
        if (overlay == null) return;
        try
        {
            // Queued updates can arrive after a later takeover; never let
            // an old AI event re-show the indicator in user mode.
            if (result.Generation != StatusSnapshot().Generation) return;
            if (result.State == "ai")
            {
                if (overlay.Change(active: true, pending: false, generation: result.Generation))
                    ArmVisible(result.Generation);
            }
            else if (result.State == "takeover_pending")
            {
                overlay.Change(pending: true, generation: result.Generation);
            }
            else
            {
                overlay.Change(active: false, generation: result.Generation);
            }
        }
        catch (Exception exc)
        {
            // A missing visual indicator invalidates the AI control lease.
            FailOpen($"AI control indicator failed: {DescribeFailure(exc)}");
        }
    }

    internal static string DescribeFailure(Exception exc)
    {
        try
        {
            var root = exc;
            var seen = new HashSet<Exception> { root };
            while (root.InnerException is { } inner && seen.Add(inner))
                root = inner;
            var text = root.Message.Trim();
            return text.Length > 0 ? $"{root.GetType().Name}: {text}" : root.GetType().Name;
        }
        catch
        {
            return "unknown failure";
        }
    }

    private bool SetLocked(string state)
    {
        if (state == _state) return false;
        var previous = _state;
        _state = state;
        if (state != "ai") InputLedger.BlockNew();
        if (state is "user" or "unavailable") _consented = false;
        if (state == "ready") _declined = false;
        else if (state == "user" && previous == "ai") _declined = true;
        _generation++;
        _visualArmed = state == "ai" && _overlay == null;
        _visualPaused = false;
        _visualEventStamp = LastKeyboardEvent;
        if (state != "takeover_pending") _fastPending = false;
        _suppress = _visualArmed && !_emergency;
        if (_stop)
        {
            _suppress = false;
            InputLedger.BlockNew();
        }
        Deadline = _suppress ? Now() + 1.0 : 0.0;
        _wakeWorker.Set(); // Each state has its own worker cadence.
        return true;
    }

    private bool TickLocked(double now)
    {
        // Zero means no input has been observed, even with a timeout
        // longer than uptime.
        var stamp = LastKeyboardEvent;
        var recent = stamp > 0 && stamp > _inputFloor
            && now - stamp < IdleTimeoutSeconds;
        if (_state == "ready" && recent)
        {
            _lastUser = LastKeyboardEvent;
            return SetLocked("user");
        }
        if (_state == "user"
            && _pressed.IsEmpty
            && now - Math.Max(_lastUser, LastKeyboardEvent) >= IdleTimeoutSeconds)
        {
            return SetLocked("ready");
        }
        if (_state == "ai"
            && _activeCalls > 0
            && _activeCallSince is { } since
            && now - since >= CallLeaseTimeoutSeconds)
        {
            // Time-bound the input suppression lease when a call stalls.
            return SetLocked("ready");
        }
        return false;
    }

    // ---- consent ---------------------------------------------------------

    internal bool WouldAsk() => ConsentCountdownSeconds > 0 && !_declined;

    internal bool OpenConsent()
    {
        if (StatusSnapshot().State is not ("ready" or "user"))
            return false; // Within a lease, or blocked anyway by BeginCall.
        lock (_gate)
        {
            if (_consented || _declined || ConsentCountdownSeconds <= 0
                || _state is not ("ready" or "user"))
                return false;
            // Moving the mouse to the prompt must not count as taking the desktop.
            _inputFloor = double.PositiveInfinity;
            _consentStarted = Now();
            return true;
        }
    }

    internal void CloseConsent(string answer)
    {
        var now = Now();
        bool changed;
        Snapshot result;
        lock (_gate)
        {
            var touched = LastKeyboardEvent > _consentStarted;
            var granted = answer == "allow" || (answer == "timeout" && !touched);
            // Input that answered the prompt, or follows a click on Allow
            // within the grace, is not a takeover. Input after an
            // unattended countdown still is.
            if (!granted) _inputFloor = 0.0;
            else if (answer == "allow") _inputFloor = now + ConsentGraceSeconds;
            else _inputFloor = now;
            if (granted && _state == "user")
                changed = SetLocked("ready"); // The person handed it over.
            else if (touched && !granted && _state == "ready")
            {
                _lastUser = now;
                changed = SetLocked("user");
            }
            else
            {
                changed = false;
            }
            _consented = granted;
            _declined = touched && !granted;
            result = SnapshotLocked(now);
        }
        if (changed) Notify(result);
    }

    private async Task RequestConsentAsync(CancellationToken ct)
    {
        if (!OpenConsent()) return;
        var seconds = (int)Math.Round(ConsentCountdownSeconds);
        var answer = "error";
        try
        {
            // Amber edges while consent is asked (no banner/cursor glow).
            if (_overlay is { } overlay)
                await Task.Run(() => overlay.Change(consent: true), ct).ConfigureAwait(false);
            try
            {
                answer = _options.ConsentAsk is { } ask
                    ? await Task.Run(() => ask(seconds), ct).ConfigureAwait(false)
                    : await Task.Run(
                        () => ControlConsent.Ask(seconds, _languageTag), ct)
                        .ConfigureAwait(false);
            }
            finally
            {
                if (_overlay is { } overlayAfter)
                {
                    try
                    {
                        await Task.Run(() => overlayAfter.Change(consent: false))
                            .ConfigureAwait(false);
                    }
                    catch { /* The answer still decides; health checks follow. */ }
                }
            }
        }
        catch (OperationCanceledException)
        {
            CloseConsent("error");
            throw;
        }
        catch
        {
            answer = "error";
        }
        CloseConsent(answer);
        // An ignored prompt that saw input returns timeout; BeginCall
        // then reports USER_CONTROL.
        if (answer is not ("allow" or "timeout"))
        {
            throw new ControlDeniedException(
                answer == "deny" ? "CONTROL_DENIED" : "CONTROL_UNAVAILABLE",
                StatusSnapshot().ToJson());
        }
    }

    // ---- lease lifecycle ---------------------------------------------------

    private static string BlockedCode(string state) => state switch
    {
        "user" => "USER_CONTROL",
        "takeover_pending" => "TAKEOVER_PENDING",
        _ => "CONTROL_UNAVAILABLE",
    };

    private long BeginCall()
    {
        if (_emergency) MarkUnavailable();
        var now = Now();
        long token;
        Snapshot result;
        bool changed;
        lock (_gate)
        {
            changed = _emergency ? SetLocked("unavailable") : TickLocked(now);
            if (!_pressed.IsEmpty)
            {
                throw new ControlDeniedException(
                    "PHYSICAL_INPUT_HELD", SnapshotLocked(now).ToJson());
            }
            if (_stop || _emergency || _fastTakeover || _fastPending
                || _rotating || _visualPaused || _state is not ("ready" or "ai"))
            {
                var status = SnapshotLocked(now);
                throw new ControlDeniedException(BlockedCode(status.State), status.ToJson());
            }
            try
            {
                InputLedger.Enable(); // Any failed release keeps the lease closed.
            }
            catch (InvalidOperationException)
            {
                FailOpen();
                SetLocked("unavailable");
                throw new ControlDeniedException(
                    "CONTROL_UNAVAILABLE", SnapshotLocked(now).ToJson());
            }
            if (_stop)
            {
                InputLedger.BlockNew();
                throw new ControlDeniedException(
                    "CONTROL_UNAVAILABLE", SnapshotLocked(now).ToJson());
            }
            changed = SetLocked("ai") || changed;
            _activeCalls++;
            _activeCallSince ??= now;
            token = _generation;
            result = SnapshotLocked(now);
        }
        if (changed)
        {
            _beginNotificationActive = true;
            try { Notify(result); }
            finally { _beginNotificationActive = false; }
        }
        return token;
    }

    private void EndCall(long token)
    {
        // Ownership ends as soon as the outer call ends; an outer hold
        // (Batch) keeps it across sub-calls until that call ends instead.
        bool changed = false;
        Snapshot? result = null;
        lock (_gate)
        {
            _activeCalls = Math.Max(0, _activeCalls - 1);
            if (_activeCalls == 0)
            {
                _activeCallSince = null;
                if (_holdDepth == 0 && _state == "ai")
                    changed = SetLocked("ready");
                result = SnapshotLocked(Now());
            }
        }
        if (changed && result != null) Notify(result);
    }

    /// <summary>
    /// Keep ownership across an outer call's GUI sub-calls (Batch). The
    /// hold alone takes no ownership; it only stops the lease from
    /// releasing between sub-calls.
    /// </summary>
    public void HoldOwnership()
    {
        lock (_gate) _holdDepth++;
    }

    public void ReleaseOwnershipHold()
    {
        bool changed;
        Snapshot result;
        lock (_gate)
        {
            _holdDepth = Math.Max(0, _holdDepth - 1);
            changed = _holdDepth == 0 && _activeCalls == 0 && _state == "ai"
                && SetLocked("ready");
            result = SnapshotLocked(Now());
        }
        if (changed) Notify(result);
    }

    /// <summary>
    /// End AI control at the agent's request (ControlStatus release=true);
    /// a running call stops at its next checkpoint.
    /// </summary>
    public void RequestRelease()
    {
        bool changed;
        Snapshot result;
        lock (_gate)
        {
            changed = _state == "ai" && SetLocked("ready");
            result = SnapshotLocked(Now());
        }
        if (changed) Notify(result);
    }

    private void Checkpoint(long token, bool requestClosed, int executedSteps)
    {
        lock (_gate)
        {
            if (requestClosed || _stop || _state != "ai" || _generation != token
                || _fastTakeover || _fastPending || _rotating || _emergency
                || !_suppress)
            {
                var status = SnapshotLocked(Now()).ToJson();
                status["executed_steps"] = executedSteps;
                throw new ControlPreemptedException(
                    $"CONTROL_PREEMPTED: {status["state"]?.GetValue<string>()}",
                    executedSteps)
                { Status = status };
            }
        }
    }

    internal bool PhysicalKeyDown(ushort vk)
    {
        // A swallowed physical down did not reach the app, so the AI must
        // release its own injected down when its tool is preempted.
        var normalized = ControlWin32.NormalizeKey(vk);
        var aliases = normalized switch
        {
            0x10 => new[] { 0x10, 0xA0, 0xA1 },
            0x11 => new[] { 0x11, 0xA2, 0xA3 },
            0x12 => new[] { 0x12, 0xA4, 0xA5 },
            _ => new[] { (int)vk },
        };
        return aliases.Any(key => _deliveredKeys.ContainsKey(key));
    }

    internal bool PhysicalMouseDown(string button)
    {
        var id = ControlWin32.NormalizeButton(button) switch
        {
            "left" => 1,
            "right" => 2,
            "middle" => 3,
            "x1" => 4,
            _ => 5,
        };
        return _deliveredMouse.ContainsKey(id);
    }

    // ---- public lease API --------------------------------------------------

    public static IControlLease? CurrentLease => Current.Value;

    /// <summary>Publish the acquired lease as current for this async
    /// flow. AsyncLocal set inside AcquireAsync after an await does not
    /// flow back to the caller, so the dispatcher (and Batch loop) set
    /// it synchronously before invoking the tool/step.</summary>
    public static void SetCurrent(IControlLease? lease) =>
        Current.Value = lease as Lease;

    public static int ExecutedStepsCurrent => Current.Value?.Steps ?? 0;

    /// <summary>
    /// Validate each desktop input step inside a guarded call. No-op when
    /// no lease is current (disabled control / non-control call).
    /// </summary>
    public static void CheckpointCurrent() => Current.Value?.Checkpoint();

    /// <summary>Count one executed desktop input step for executed_steps.</summary>
    public static void RecordStepCurrent()
    {
        if (Current.Value is { } lease) lease.RecordStep();
    }

    private sealed class Lease : IControlLease
    {
        private readonly ControlState? _owner;
        private readonly long _token;
        private readonly bool _holdsCallLock;
        private int _refCount = 1;
        private int _steps;
        private volatile bool _requestClosed;
        private volatile bool _fullyDisposed;

        public Lease(ControlState? owner, long token, bool holdsCallLock)
        {
            _owner = owner;
            _token = token;
            _holdsCallLock = holdsCallLock;
        }

        public ControlState? Owner => _owner;
        public int Steps => Volatile.Read(ref _steps);
        public bool FullyDisposed => _fullyDisposed;

        public void RecordStep() => Interlocked.Increment(ref _steps);

        public Lease AddRef()
        {
            Interlocked.Increment(ref _refCount);
            return this;
        }

        public void Checkpoint()
        {
            // Disabled / non-control leases create no ownership to lose.
            if (_owner == null || !_owner.Enabled) return;
            _owner.Checkpoint(_token, _requestClosed, Steps);
        }

        public void Dispose()
        {
            if (Interlocked.Decrement(ref _refCount) > 0) return;
            _fullyDisposed = true;
            _requestClosed = true;
            if (ReferenceEquals(Current.Value, this)) Current.Value = null;
            try
            {
                if (_owner is { Enabled: true }) _owner.EndCall(_token);
            }
            finally
            {
                if (_holdsCallLock) _owner?._callLock.Release();
            }
        }
    }

    private void RejectUserState()
    {
        var status = StatusSnapshot();
        if (status.State == "user" && WouldAsk())
            return; // Ask the person at the desk instead of refusing silently.
        if (status.State is not ("ready" or "ai"))
            throw new ControlDeniedException(BlockedCode(status.State), status.ToJson());
    }

    /// <summary>
    /// Acquire desktop control for one outer call. Control calls are
    /// serialized (waiting rechecks ownership every 0.1 s so a takeover
    /// is not hidden behind a running call); a nested acquire from the
    /// same async context (Batch steps) returns the same lease,
    /// refcounted. With control disabled every call is still serialized
    /// but no lease/consent/ownership is created. Non-control calls while
    /// enabled neither wait nor lease.
    /// </summary>
    public async Task<IControlLease> AcquireAsync(
        bool needsControl, CancellationToken ct = default)
    {
        if (Current.Value is { FullyDisposed: false } current
            && ReferenceEquals(current.Owner, this))
        {
            return current.AddRef();
        }
        if (!Enabled)
        {
            await _callLock.WaitAsync(ct).ConfigureAwait(false);
            var disabledLease = new Lease(this, token: 0, holdsCallLock: true);
            Current.Value = disabledLease;
            return disabledLease;
        }
        if (!needsControl)
            return new Lease(null, token: 0, holdsCallLock: false);

        RejectUserState();
        while (!await _callLock.WaitAsync(100, ct).ConfigureAwait(false))
            RejectUserState();
        var lockHeld = true;
        try
        {
            await RequestConsentAsync(ct).ConfigureAwait(false);
            var token = BeginCall();
            var lease = new Lease(this, token, holdsCallLock: true);
            Current.Value = lease;
            try
            {
                // A synchronous indicator failure can invalidate the lease
                // during BeginCall's state notification; no tool may run
                // before the overlay-visible acknowledgement armed it.
                lease.Checkpoint();
            }
            catch
            {
                lease.Dispose(); // Releases the call lock itself.
                lockHeld = false;
                throw;
            }
            return lease;
        }
        catch
        {
            if (lockHeld) _callLock.Release();
            throw;
        }
    }

    // ---- overlay arm / capture --------------------------------------------

    internal void ArmVisible(long generation)
    {
        // Suppress physical input only after the AI indicator is visible.
        lock (_gate)
        {
            if (_state != "ai" || _generation != generation || _visualPaused) return;
            if (_stop
                || LastKeyboardEvent != _visualEventStamp
                || !_pressed.IsEmpty
                || _fastTakeover || _fastPending || _emergency)
                return;
            InputLedger.Enable();
            _visualArmed = true;
            Deadline = Now() + 1.0;
            _suppress = true;
            if (_stop || LastKeyboardEvent != _visualEventStamp)
            {
                _suppress = false;
                _visualArmed = false;
                InputLedger.BlockNew();
            }
            else
            {
                _wakeWorker.Set();
            }
        }
    }

    private long? PauseForCapture()
    {
        // Release physical input before an AI indicator is hidden for capture.
        lock (_gate)
        {
            if (_state != "ai" || !_visualArmed) return null;
            _suppress = false;
            _visualArmed = false;
            _visualPaused = true;
            _visualEventStamp = LastKeyboardEvent;
            InputLedger.BlockNew();
            return _generation;
        }
    }

    private void ResumeAfterCapture(long? generation, bool restored)
    {
        if (generation == null) return;
        if (!restored || (_overlay != null && !_overlay.IsHealthy()))
        {
            FailOpen();
            return;
        }
        lock (_gate)
        {
            if (generation == _generation) _visualPaused = false;
        }
        ArmVisible(generation.Value);
    }

    /// <summary>
    /// Hide the AI indicator for a screenshot and wait for the hide
    /// acknowledgement; physical-input suppression is released first so a
    /// stalled capture cannot leave the user blocked by an invisible AI.
    /// Also cancels any capture flash and waits for it to close. Pair
    /// with ShowOverlayAfterCapture. Captures are serialized.
    /// </summary>
    public static async Task HideOverlayForCaptureAsync(CancellationToken ct = default)
    {
        var self = _currentInstance;
        if (self == null)
        {
            if (!CaptureFlash.CancelActive())
                throw new InvalidOperationException(
                    "Previous screenshot flash did not close before capture");
            return;
        }
        await self._captureLock.WaitAsync(ct).ConfigureAwait(false);
        self._captureHeld = true;
        try
        {
            self._captureGeneration = self.PauseForCapture();
            if (self._overlay is { } overlay)
            {
                await Task.Run(() => overlay.Change(suspendedDelta: 1), ct)
                    .ConfigureAwait(false);
            }
            if (!CaptureFlash.CancelActive())
                throw new InvalidOperationException(
                    "Previous screenshot flash did not close before capture");
        }
        catch
        {
            // Restore before reporting: a failed hide must not leave the
            // indicator suspended or suppression released.
            var generation = self._captureGeneration;
            self._captureGeneration = null;
            var restored = true;
            try
            {
                if (self._overlay is { } overlay)
                    await Task.Run(() => overlay.Change(suspendedDelta: -1))
                        .ConfigureAwait(false);
            }
            catch
            {
                restored = false;
            }
            self.ResumeAfterCapture(generation, restored);
            self._captureHeld = false;
            self._captureLock.Release();
            throw;
        }
    }

    /// <summary>Sync wrapper for HideOverlayForCaptureAsync.</summary>
    public static void HideOverlayForCapture() =>
        HideOverlayForCaptureAsync().GetAwaiter().GetResult();

    /// <summary>
    /// Restore the indicator after capture (acknowledged) and re-arm
    /// suppression only if no user event occurred while it was hidden.
    /// </summary>
    public static void ShowOverlayAfterCapture()
    {
        var self = _currentInstance;
        if (self == null || !self._captureHeld) return;
        var generation = self._captureGeneration;
        self._captureGeneration = null;
        var restored = true;
        try
        {
            if (self._overlay is { } overlay)
                overlay.Change(suspendedDelta: -1);
        }
        catch
        {
            restored = false;
        }
        self.ResumeAfterCapture(generation, restored);
        self._captureHeld = false;
        self._captureLock.Release();
    }

    /// <summary>Orange capture flash for ~3.5 s (all monitors).</summary>
    public static void FlashCapture() => CaptureFlash.Show();

    /// <summary>Orange capture flash around one captured rectangle.</summary>
    public static void FlashCapture(int left, int top, int right, int bottom) =>
        CaptureFlash.Show(new System.Drawing.Rectangle(
            left, top, right - left, bottom - top));

    /// <summary>Click ripple at a point; no-op unless AI control shows.</summary>
    public static void Ripple(int x, int y) => _currentInstance?._overlay?.Ripple(x, y);

    // ---- start / stop -------------------------------------------------------

    private void Start()
    {
        if (!Enabled)
        {
            InputLedger.Enable();
            lock (_gate) _state = "ready"; // Snapshot reports "disabled".
            InitNotified();
            return; // No monitor, overlay, or ownership notifications.
        }
        if (!_options.StartThreads)
        {
            // Test mode: state machine only, driven via the Simulate seams.
            // Ledger stays blocked until a lease enables it (fail closed).
            lock (_gate)
            {
                _state = "ready";
                _generation++;
            }
            InitNotified();
            return;
        }
        try
        {
            if (_options.UseOverlay)
            {
                _overlay = new ControlOverlay();
                _overlay.Start();
            }
            if (!ControlWin32.InteractiveDesktop())
            {
                throw new InvalidOperationException(
                    "No active interactive desktop for physical input control");
            }
            InputLedger.ReleaseAll();
            InputLedger.BlockNew(); // Enabled by BeginCall per lease.
            _emergency = false;
            _failReason = null;
            _fastTakeover = false;
            _fastPending = false;
            _rotating = false;
            _stop = false;
            _faultToken = new object();
            _rehookCompleted = null;
            _pumpThread = new Thread(RunInputMonitor)
            {
                Name = "windows-mcp-input",
                IsBackground = true,
            };
            _pumpThread.Start();
            if (!_ready.Wait(TimeSpan.FromSeconds(3)) || _startupError != null)
            {
                StopInternal();
                throw new InvalidOperationException(
                    "Physical input monitor could not start", _startupError);
            }
            _workerThread = new Thread(RunWorker)
            {
                Name = "windows-mcp-input-watch",
                IsBackground = true,
            };
            _workerThread.Start();
            Snapshot result;
            lock (_gate)
            {
                var now = Now();
                // A new server must not impose a cooldown without physical input.
                var elapsed = now - LastKeyboardEvent;
                var recentInput = LastKeyboardEvent > 0 && elapsed < IdleTimeoutSeconds;
                if (recentInput) _lastUser = LastKeyboardEvent;
                SetLocked(recentInput ? "user" : "ready");
                result = SnapshotLocked(now);
            }
            InitNotified();
            Notify(result);
        }
        catch
        {
            try { _overlay?.Stop(); } catch { }
            _overlay = null;
            InputLedger.BlockNew();
            try { InputLedger.ReleaseAll(); } catch { }
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }

    /// <summary>Stop hooks/worker/overlay and release all injected input.</summary>
    public void Stop()
    {
        if (!Enabled)
        {
            InputLedger.BlockNew();
            InputLedger.ReleaseAll();
            return;
        }
        StopInternal();
        try { _overlay?.Stop(); } catch { }
        _overlay = null;
    }

    private void StopInternal()
    {
        _stop = true; // Publish shutdown before revoking input permissions.
        _suppress = false;
        Deadline = 0.0;
        InputLedger.BlockNew();
        _wakeWorker.Set();
        WakePump();
        _pumpThread?.Join(TimeSpan.FromSeconds(2));
        _workerThread?.Join(TimeSpan.FromSeconds(1));
        bool changed;
        Snapshot result;
        lock (_gate)
        {
            changed = SetLocked("unavailable");
            result = SnapshotLocked(Now());
        }
        try
        {
            InputLedger.ReleaseAll();
        }
        finally
        {
            if (changed) Notify(result);
        }
        if (_pumpThread is { IsAlive: true } || _workerThread is { IsAlive: true })
            throw new InvalidOperationException("Physical input monitor did not stop cleanly");
        while (_events.TryDequeue(out _)) { }
        _pressed.Clear();
        _mouseDown.Clear();
        _deliveredKeys.Clear();
        _deliveredMouse.Clear();
        _quarantine.Clear();
        _pumpThread = null;
        _workerThread = null;
    }

    // ---- fail-open / recovery ------------------------------------------------

    internal void FailOpenWithReason(string? reason) => FailOpen(reason);

    private void FailOpen(string? reason = null)
    {
        if (!string.IsNullOrEmpty(reason)) _failReason = reason;
        _faultToken = new object(); // Invalidate any older hook installation.
        _suppress = false;
        Deadline = 0.0;
        InputLedger.BlockNew(); // Atomic flag; hooks must never wait for AI injection.
        _emergency = true;
        _rotate = true;
        WakePump(); // Reinstall hooks now, not at the next rotation.
        _wakeWorker.Set();
    }

    private void MarkUnavailable()
    {
        // Clear injected holds before any visual or MCP listener can delay us.
        InputLedger.BlockNew();
        try { InputLedger.ReleaseAll(); }
        catch { /* Keep failed holds for the next watchdog/recovery attempt. */ }
        if (!Monitor.TryEnter(_gate)) return;
        Snapshot result;
        bool changed;
        try
        {
            changed = SetLocked("unavailable");
            result = SnapshotLocked(Now());
        }
        finally
        {
            Monitor.Exit(_gate);
        }
        if (changed) Notify(result);
    }

    private void RecoverAfterRehook(object? fault = null, bool? healthy = null, double? sampledAt = null)
    {
        // Reopen the lease only after hooks, display and held inputs are safe.
        if (healthy != null && sampledAt == null) return;
        fault ??= _faultToken;
        bool Current() =>
            ReferenceEquals(fault, _faultToken) && !_stop
            && (sampledAt == null || Now() - sampledAt.Value < 0.25);
        if (!_emergency || !Current()) return;
        bool changed;
        Snapshot result;
        try
        {
            InputLedger.ReleaseAll();
            if (InputLedger.Pending().Length > 0) return;
            var isHealthy = healthy
                ?? ((_overlay == null || _overlay.IsHealthy())
                    && ControlWin32.InteractiveDesktop());
            if (!isHealthy) return;
            lock (_gate)
            {
                if (!Current()) return;
                InputLedger.Enable();
                if (!Current())
                {
                    InputLedger.BlockNew();
                    return;
                }
                _emergency = false;
                _failReason = null;
                _fastTakeover = false;
                _fastPending = false;
                _lastUser = Now();
                changed = SetLocked("user");
                if (!Current())
                {
                    _emergency = true;
                    SetLocked("unavailable");
                    InputLedger.BlockNew();
                    return;
                }
                result = SnapshotLocked(_lastUser);
            }
        }
        catch
        {
            return; // A failed release or health check keeps control unavailable.
        }
        if (changed) Notify(result);
    }

    private void WakePump()
    {
        try
        {
            var handle = _pumpEvent;
            if (handle != IntPtr.Zero) ControlWin32.SetEvent(handle);
        }
        catch { /* Called from fail-open paths, which must never raise. */ }
    }

    private void QueueEvent(string kind)
    {
        // Bounded like the original queue (4096): overflow fails open
        // rather than blocking the hook pump.
        if (_events.Count >= 4096)
        {
            FailOpen();
            return;
        }
        _events.Enqueue(kind);
        _wakeWorker.Set();
    }

    private void HandleEvent(string kind)
    {
        var now = Now();
        bool changed;
        Snapshot result;
        lock (_gate)
        {
            if (_emergency)
            {
                changed = SetLocked("unavailable");
            }
            else
            {
                changed = TickLocked(now);
                // Queued events carry no stamp; if the newest input
                // predates the consent floor, so does every queued event.
                var userInput = kind == "key" && LastKeyboardEvent >= _inputFloor;
                if (userInput && _state == "ai" && !_visualArmed)
                {
                    // Physical input was delivered while the indicator was not armed.
                    _lastUser = now;
                    changed = SetLocked("user") || changed;
                }
                if (kind == "hotkey")
                {
                    _lastUser = now;
                    changed = SetLocked("user") || changed;
                    // The takeover chord declines even if the call already ended.
                    _declined = true;
                    _fastTakeover = false;
                }
                else if (userInput && _state is "ready" or "user")
                {
                    _lastUser = now;
                    changed = SetLocked("user") || changed;
                }
            }
            result = SnapshotLocked(now);
        }
        if (changed) Notify(result);
    }

    // ---- physical input hooks (py desktop/control_hooks.py) ------------------

    // Japanese NLS mode keys / VK_DBE_* and Korean Hangul/Hanja keys report
    // input mode, not a held key: their async state stays "down", so they
    // must not be recorded as held/delivered (original #474/#668 notes).
    private static readonly HashSet<int> NlsModeScancodes = new() { 0x29, 0x3A, 0x70 };
    private static readonly HashSet<int> KoreanImeVks = new() { 0x15, 0x19 };

    /// <summary>
    /// Core mouse-hook decision. Returns true to suppress. Mouse
    /// movement/buttons/wheel are not user activity for ownership:
    /// they never stamp LastKeyboardEvent, so they cannot move the
    /// state to user, refuse consent, or delay reacquisition. Buttons
    /// are tracked only for delivered-input bookkeeping, and physical
    /// mouse input is swallowed while AI owns the desktop.
    /// </summary>
    internal bool MouseHookCore((int Id, bool Down)? button, bool injected)
    {
        if (injected) return false; // LL mouse injection flags.
        try
        {
            if (button is { } b)
            {
                if (b.Down) _mouseDown[b.Id] = 0;
                else _mouseDown.TryRemove(b.Id, out _);
            }
            if (_suppress && !_emergency)
            {
                if (Now() <= Deadline) return true;
                FailOpen();
            }
        }
        catch
        {
            FailOpen();
        }
        return false;
    }

    /// <summary>Core keyboard-hook decision. Returns true to suppress.</summary>
    internal bool KeyHookCore(int vk, int scanCode, uint flags, bool down, out bool modeSwitch)
    {
        modeSwitch = false;
        if ((flags & 0x10) != 0) return false; // LLKHF_INJECTED: AI SendInput stays usable.
        try
        {
            LastKeyboardEvent = Now();
            modeSwitch = KoreanImeVks.Contains(vk)
                || (vk is >= 0xF0 and <= 0xF6
                    && NlsModeScancodes.Contains(scanCode)
                    && (flags & 0x01) == 0);
            var wasDown = _pressed.ContainsKey(vk);
            if (!modeSwitch)
            {
                if (down) _pressed[vk] = 0;
                else _pressed.TryRemove(vk, out _);
            }
            if (_quarantine.ContainsKey(vk))
            {
                if (!down)
                {
                    _quarantine.TryRemove(vk, out _);
                    QueueEvent("key"); // Idle starts after the last chord key is released.
                }
                return true;
            }
            if (down && vk == 0x08 && !wasDown && !_fastTakeover && _suppress
                && ControlWin32.Chord.IsSubsetOf(
                    _pressed.Keys.Select(ControlWin32.NormalizeKey)))
            {
                foreach (var held in _pressed.Keys)
                {
                    if (ControlWin32.Chord.Contains(ControlWin32.NormalizeKey(held)))
                        _quarantine[held] = 0;
                }
                _fastTakeover = true;
                _suppress = false; // Release first, then tell the coordinator.
                InputLedger.BlockNew();
                QueueEvent("hotkey");
                return true;
            }
            QueueEvent("key");
            if (_suppress && !_emergency)
            {
                if (Now() <= Deadline) return true;
                FailOpen();
            }
        }
        catch
        {
            FailOpen();
        }
        return false;
    }

    private IntPtr PhysicalMouseHook(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code < 0)
            return ControlWin32.CallNextHookEx(_mouseHook, code, wParam, lParam);
        (int Id, bool Down)? button = null;
        var valid = false;
        try
        {
            var data = Marshal.PtrToStructure<ControlWin32.MouseHookData>(lParam);
            if ((data.Flags & 1) != 0)
                return ControlWin32.CallNextHookEx(_mouseHook, code, wParam, lParam);
            valid = true;
            button = ControlWin32.MouseButton((int)wParam, data.MouseData);
            if (MouseHookCore(button, injected: false))
                return (IntPtr)1;
        }
        catch
        {
            FailOpen();
        }
        var result = ControlWin32.CallNextHookEx(_mouseHook, code, wParam, lParam);
        if (valid && button is { } b)
        {
            if (b.Down)
            {
                if (result == IntPtr.Zero) _deliveredMouse[b.Id] = 0;
            }
            else
            {
                _deliveredMouse.TryRemove(b.Id, out _);
            }
        }
        return result;
    }

    private IntPtr PhysicalKeyHook(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code < 0)
            return ControlWin32.CallNextHookEx(_keyHook, code, wParam, lParam);
        int? vk = null;
        var down = false;
        var modeSwitch = false;
        try
        {
            var data = Marshal.PtrToStructure<ControlWin32.KeyHookData>(lParam);
            if ((data.Flags & 0x10) != 0)
                return ControlWin32.CallNextHookEx(_keyHook, code, wParam, lParam);
            vk = (int)data.VkCode;
            down = (int)wParam is 0x0100 or 0x0104; // WM_KEYDOWN / WM_SYSKEYDOWN
            if (KeyHookCore(vk.Value, (int)data.ScanCode, data.Flags, down, out modeSwitch))
                return (IntPtr)1;
        }
        catch
        {
            FailOpen();
        }
        var result = ControlWin32.CallNextHookEx(_keyHook, code, wParam, lParam);
        if (vk is { } key && !modeSwitch)
        {
            if (down)
            {
                if (result == IntPtr.Zero) _deliveredKeys[key] = 0;
            }
            else
            {
                _deliveredKeys.TryRemove(key, out _);
            }
        }
        return result;
    }

    private void InstallHooks(IntPtr instance)
    {
        var mouse = ControlWin32.SetWindowsHookExW(
            ControlWin32.WhMouseLl, _mouseCallback!, instance, 0);
        var key = ControlWin32.SetWindowsHookExW(
            ControlWin32.WhKeyboardLl, _keyCallback!, instance, 0);
        if (mouse == IntPtr.Zero || key == IntPtr.Zero)
        {
            if (mouse != IntPtr.Zero) ControlWin32.UnhookWindowsHookEx(mouse);
            if (key != IntPtr.Zero) ControlWin32.UnhookWindowsHookEx(key);
            throw new InvalidOperationException(
                $"SetWindowsHookEx failed: {Marshal.GetLastWin32Error()}");
        }
        var oldMouse = _mouseHook;
        var oldKey = _keyHook;
        _mouseHook = mouse;
        _keyHook = key;
        if (oldMouse != IntPtr.Zero) ControlWin32.UnhookWindowsHookEx(oldMouse);
        if (oldKey != IntPtr.Zero) ControlWin32.UnhookWindowsHookEx(oldKey);
    }

    // ---- hook pump (py desktop/control_win32.py run_input_monitor) -----------

    private void RunInputMonitor()
    {
        var recovery = new StaleInputRecovery();
        var name = $"WindowsMCPControl{Environment.CurrentManagedThreadId}";
        var instance = ControlWin32.GetModuleHandleW(null);
        _mouseCallback = PhysicalMouseHook;
        _keyCallback = PhysicalKeyHook;
        _windowCallback = (hwnd, msg, w, l) =>
            ControlWin32.DefWindowProcW(hwnd, msg, w, l);
        var wc = new ControlWin32.WndClassEx
        {
            CbSize = (uint)Marshal.SizeOf<ControlWin32.WndClassEx>(),
            WndProc = Marshal.GetFunctionPointerForDelegate(_windowCallback),
            Instance = instance,
            ClassName = name,
        };
        var atom = ControlWin32.RegisterClassExW(ref wc);
        var hwnd = IntPtr.Zero;
        // Auto-reset: one SetEvent from any thread ends exactly one wait.
        var wake = ControlWin32.CreateEventW(IntPtr.Zero, false, false, null);
        _pumpEvent = wake;
        try
        {
            if (atom == 0)
                throw new InvalidOperationException(
                    $"RegisterClassEx failed: {Marshal.GetLastWin32Error()}");
            if (wake == IntPtr.Zero)
                throw new InvalidOperationException(
                    $"CreateEvent failed: {Marshal.GetLastWin32Error()}");
            hwnd = ControlWin32.CreateWindowExW(
                0, name, name, 0, 0, 0, 0, 0,
                IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
            if (hwnd == IntPtr.Zero)
                throw new InvalidOperationException(
                    $"CreateWindowEx failed: {Marshal.GetLastWin32Error()}");
            InstallHooks(instance);
            _ready.Set();
            var lastRotate = Now();
            while (!_stop)
            {
                // Beat before clearing idle: the worker reads idle first.
                Volatile.Write(ref _threadBeat, Now());
                _pumpIdle = false;
                while (ControlWin32.PeekMessageW(out var msg, IntPtr.Zero, 0, 0, 1))
                {
                    ControlWin32.TranslateMessage(ref msg);
                    ControlWin32.DispatchMessageW(ref msg);
                }
                recovery.Sample(this, Now(), vk => ControlWin32.GetAsyncKeyState(vk));
                // Windows silently drops a low-level hook that times out;
                // reinstall every 5 s and immediately after a fault.
                if (_rotate || Now() - lastRotate >= 5.0)
                {
                    _rotating = true; // Pause AI without letting physical down leak.
                    try
                    {
                        _rotate = false;
                        var fault = _faultToken;
                        InstallHooks(instance);
                        lastRotate = Now();
                        _rehookCompleted = fault;
                        _wakeWorker.Set();
                    }
                    finally
                    {
                        _rotating = false;
                    }
                }
                // Block until there is something to pump instead of
                // sleeping past it (hook latency is charged to input).
                var rotateIn = Math.Max(0, (int)Math.Round((lastRotate + 5.0 - Now()) * 1000));
                var timeout = !_pressed.IsEmpty || !_mouseDown.IsEmpty
                    ? Math.Min(rotateIn, 100)
                    : rotateIn;
                _pumpIdle = true; // Liveness is proven by answering a ping.
                var handles = Marshal.AllocHGlobal(IntPtr.Size);
                try
                {
                    Marshal.WriteIntPtr(handles, wake);
                    ControlWin32.MsgWaitForMultipleObjectsEx(
                        1, handles, (uint)timeout, 0x04FF, 0x0004 | 0x0002);
                }
                finally
                {
                    Marshal.FreeHGlobal(handles);
                }
            }
        }
        catch (Exception exc)
        {
            _startupError = exc;
            FailOpen();
            _ready.Set();
        }
        finally
        {
            _pumpIdle = false;
            _suppress = false;
            if (_mouseHook != IntPtr.Zero) ControlWin32.UnhookWindowsHookEx(_mouseHook);
            if (_keyHook != IntPtr.Zero) ControlWin32.UnhookWindowsHookEx(_keyHook);
            _mouseHook = IntPtr.Zero;
            _keyHook = IntPtr.Zero;
            if (hwnd != IntPtr.Zero) ControlWin32.DestroyWindow(hwnd);
            if (atom != 0) ControlWin32.UnregisterClassW(name, instance);
            _pumpEvent = IntPtr.Zero;
            if (wake != IntPtr.Zero) ControlWin32.CloseHandle(wake);
        }
    }

    // ---- worker (py desktop/control_worker.py) --------------------------------

    private double HealthInterval()
    {
        lock (_gate)
        {
            if (_state == "ai" || _suppress) return 0.25;
            if (_emergency) return 1.0;
            return 2.0;
        }
    }

    private double WorkerWaitSeconds(double? healthDone)
    {
        if (healthDone == null) return 0.01;
        var now = Now();
        var due = healthDone.Value + HealthInterval();
        lock (_gate)
        {
            if (_state == "user" && _pressed.IsEmpty)
            {
                var idleAt = Math.Max(_lastUser, LastKeyboardEvent) + IdleTimeoutSeconds;
                if (idleAt > now) due = Math.Min(due, idleAt);
            }
        }
        return Math.Max(due - now, 0.001);
    }

    private bool PumpAlive(double now)
    {
        var idle = _pumpIdle; // Read before the beat.
        var beat = Volatile.Read(ref _threadBeat);
        if (now - beat <= 1.0) return true;
        if (!idle) return false;
        var ping = Volatile.Read(ref _pumpPingAt);
        if (ping <= beat)
        {
            Volatile.Write(ref _pumpPingAt, now);
            WakePump();
            return true;
        }
        return now - ping <= 1.0;
    }

    private void RefreshDeadline(double now, object fault)
    {
        bool Current() =>
            ReferenceEquals(fault, _faultToken) && !_emergency && !_stop
            && Now() - now < 0.25;
        if (!Monitor.TryEnter(_gate))
        {
            FailOpen();
            return;
        }
        try
        {
            if (Current() && _state == "ai" && _visualArmed && !_fastTakeover)
            {
                Deadline = now + 1.0;
                _suppress = true;
                if (!Current())
                {
                    _suppress = false;
                    Deadline = 0.0;
                    InputLedger.BlockNew();
                }
            }
            else
            {
                _suppress = false;
            }
        }
        finally
        {
            Monitor.Exit(_gate);
        }
    }

    private void RunWorker()
    {
        double? healthDone = null;
        while (true)
        {
            _wakeWorker.Wait(TimeSpan.FromSeconds(WorkerWaitSeconds(healthDone)));
            _wakeWorker.Reset();
            if (_stop) return;
            try
            {
                if (_emergency) MarkUnavailable();
                var drained = 0;
                while (drained < 128 && _events.TryDequeue(out var kind))
                {
                    if (_stop) return;
                    HandleEvent(kind);
                    drained++;
                }
                if (drained >= 128) _wakeWorker.Set();
                HandleEvent("tick");
                var fault = _faultToken;
                var canRecover = ReferenceEquals(_rehookCompleted, fault) && !_rotating;
                if (_emergency && !canRecover) continue;
                if (healthDone != null && Now() < healthDone.Value + HealthInterval())
                    continue;
                bool healthy;
                try
                {
                    healthy = (_overlay == null || _overlay.IsHealthy())
                        && ControlWin32.InteractiveDesktop();
                }
                finally
                {
                    healthDone = Now();
                }
                var now = Now();
                if (!healthy
                    || _pumpThread is not { IsAlive: true }
                    || !PumpAlive(now))
                {
                    FailOpen();
                    MarkUnavailable();
                    continue;
                }
                if (_emergency && canRecover)
                    RecoverAfterRehook(fault, healthy: true, sampledAt: now);
                if (!_emergency)
                    RefreshDeadline(now, fault);
            }
            catch
            {
                FailOpen();
                MarkUnavailable();
            }
        }
    }

    // ---- stale-input recovery (py desktop/control_recovery.py) ----------------

    private sealed class StaleInputRecovery
    {
        private static readonly Dictionary<int, int> MouseVk = new()
        {
            [1] = 0x01, [2] = 0x02, [3] = 0x04, [4] = 0x05, [5] = 0x06,
        };

        private (long, double, double, int[], int[])? _signature;
        private int _count;
        private double _nextSample;

        private void Reset()
        {
            _signature = null;
            _count = 0;
            _nextSample = 0.0;
        }

        private static (long, double, double, int[], int[])? Snapshot(
            ControlState owner, double now)
        {
            var idleAi = owner._state is "ai" or "takeover_pending"
                && owner._activeCalls == 0;
            if (!owner.Enabled
                || (owner._state is not ("user" or "ready") && !idleAi)
                || owner._emergency || owner._stop
                || now - Math.Max(owner._lastUser, owner.LastKeyboardEvent)
                    < owner.IdleTimeoutSeconds
                || (owner._pressed.IsEmpty && owner._mouseDown.IsEmpty))
                return null;
            return (
                owner._generation,
                owner._lastUser,
                owner.LastKeyboardEvent,
                owner._pressed.Keys.OrderBy(k => k).ToArray(),
                owner._mouseDown.Keys.OrderBy(k => k).ToArray());
        }

        private static bool SameSignature(
            (long, double, double, int[], int[])? a,
            (long, double, double, int[], int[])? b) =>
            a == null || b == null
                ? a == null && b == null
                : a.Value.Item1 == b.Value.Item1
                  && a.Value.Item2.Equals(b.Value.Item2)
                  && a.Value.Item3.Equals(b.Value.Item3)
                  && a.Value.Item4.SequenceEqual(b.Value.Item4)
                  && a.Value.Item5.SequenceEqual(b.Value.Item5);

        public void Sample(ControlState owner, double now, Func<int, short> keyState)
        {
            // Clear stale holds after five spaced all-up samples while
            // idle outside AI. Never block the hook pump on the lock.
            if (!Monitor.TryEnter(owner._gate))
            {
                Reset();
                return;
            }
            (long, double, double, int[], int[])? signature;
            try { signature = Snapshot(owner, now); }
            finally { Monitor.Exit(owner._gate); }
            if (signature == null)
            {
                Reset();
                return;
            }
            if (!SameSignature(signature, _signature))
            {
                Reset();
                _signature = signature;
            }
            if (now < _nextSample) return;
            var keys = signature.Value.Item4;
            var buttons = signature.Value.Item5;
            var states = keys.Select(keyState).ToList();
            states.AddRange(buttons.Select(b => keyState(MouseVk[b])));
            _nextSample = owner.Now() + 0.1;
            if (!Monitor.TryEnter(owner._gate))
            {
                Reset();
                return;
            }
            try
            {
                if (!SameSignature(Snapshot(owner, now), signature))
                {
                    Reset();
                    return;
                }
                if (states.Any(s => (s & 0x8000) != 0))
                {
                    _count = 0;
                    return;
                }
                if (++_count < 5) return;
                foreach (var key in keys)
                {
                    owner._pressed.TryRemove(key, out _);
                    owner._deliveredKeys.TryRemove(key, out _);
                    owner._quarantine.TryRemove(key, out _);
                }
                foreach (var button in buttons)
                {
                    owner._mouseDown.TryRemove(button, out _);
                    owner._deliveredMouse.TryRemove(button, out _);
                }
                Reset();
                owner._wakeWorker.Set();
            }
            finally
            {
                Monitor.Exit(owner._gate);
            }
        }
    }

    // ---- test seams ------------------------------------------------------------

    internal bool ConsentedForTests { get { lock (_gate) return _consented; } }
    internal bool DeclinedForTests { get { lock (_gate) return _declined; } }
    internal string StateForTests => StatusSnapshot().State;

    /// <summary>Drive the keyboard hook core; true means suppressed.</summary>
    internal bool SimulatePhysicalKey(int vk, bool down, int scanCode = 0, uint flags = 0)
    {
        var suppressed = KeyHookCore(vk, scanCode, flags, down, out var modeSwitch);
        if (!suppressed && !modeSwitch)
        {
            if (down) _deliveredKeys[vk] = 0;
            else _deliveredKeys.TryRemove(vk, out _);
        }
        return suppressed;
    }

    /// <summary>Drive the mouse hook core; button id 0 means move/wheel.</summary>
    internal bool SimulatePhysicalMouse(int buttonId, bool down)
    {
        (int, bool)? button = buttonId == 0 ? null : (buttonId, down);
        var suppressed = MouseHookCore(button, injected: false);
        if (!suppressed && button is { } b)
        {
            if (b.Item2) _deliveredMouse[b.Item1] = 0;
            else _deliveredMouse.TryRemove(b.Item1, out _);
        }
        return suppressed;
    }

    /// <summary>Process queued hook events and one tick, as the worker does.</summary>
    internal void DrainEventsForTests()
    {
        while (_events.TryDequeue(out var kind)) HandleEvent(kind);
        HandleEvent("tick");
    }

    internal void FailOpenForTests(string? reason = null) => FailOpen(reason);

    internal void RecoverForTests()
    {
        // Pretend the pump reinstalled hooks for the current fault.
        _rehookCompleted = _faultToken;
        RecoverAfterRehook(_faultToken, healthy: true, sampledAt: Now());
    }
}

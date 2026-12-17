using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace WindowsMcpCs.Desktop;

/// <summary>Click-through, non-activating topmost form used by the overlays.</summary>
internal class OverlayForm : Form
{
    private readonly bool _excludeFromCapture;

    public OverlayForm(bool excludeFromCapture = true)
    {
        _excludeFromCapture = excludeFromCapture;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        // WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE
        // are added in CreateParams; clicks pass through to the desktop.
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x00080000 | 0x00000020 | 0x00000080 | 0x08000000;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (_excludeFromCapture)
            ControlWin32.SetWindowDisplayAffinity(Handle, ControlWin32.WdaExcludeFromCapture);
    }

    public void ShowTopmost()
    {
        if (!Visible) Show();
        TopMost = true;
        BringToFront();
    }

    public void SetRegion(Region? region)
    {
        var old = Region;
        Region = region;
        old?.Dispose();
    }

    public static Region FrameRegion(int width, int height, int thickness, int inset = 0)
    {
        var path = new GraphicsPath();
        path.AddRectangle(new Rectangle(inset, inset, width - 2 * inset, height - 2 * inset));
        var inner = thickness;
        if (width - 2 * (inset + inner) > 0 && height - 2 * (inset + inner) > 0)
            path.AddRectangle(new Rectangle(
                inset + inner, inset + inner,
                width - 2 * (inset + inner), height - 2 * (inset + inner)));
        return new Region(path);
    }

    public static Region RingRegion(int size, int thickness, bool centerDisc)
    {
        var path = new GraphicsPath();
        path.AddEllipse(0, 0, size, size);
        path.AddEllipse(thickness, thickness, size - 2 * thickness, size - 2 * thickness);
        var region = new Region(path);
        if (centerDisc)
        {
            var disc = new GraphicsPath();
            var d = size / 2;
            disc.AddEllipse((size - d) / 2, (size - d) / 2, d, d);
            region.Union(disc);
            disc.Dispose();
        }
        path.Dispose();
        return region;
    }
}

/// <summary>
/// AI-control indicator: blue border + banner + cursor ring on every
/// monitor while AI owns the desktop, amber border for consent and amber
/// border+banner while a takeover is pending, click ripple, hidden and
/// acknowledged before capture. Simplified rendering of
/// py desktop/control_overlay.py; the state/ack/health semantics match:
/// callers wait for an acknowledgement (3 s), a missed ack makes health
/// false until a later state applies, stale generations never re-show.
/// All windows carry WDA_EXCLUDEFROMCAPTURE.
/// </summary>
internal sealed class ControlOverlay
{
    public static readonly Color Blue = Color.FromArgb(45, 145, 255);
    public static readonly Color Amber = Color.FromArgb(255, 170, 55);

    private const double AckTimeoutSeconds = 3.0;
    private const double RippleSeconds = 0.45;

    private readonly object _gate = new();
    private Thread? _thread;
    private Form? _host;
    private readonly ManualResetEventSlim _started = new(false);

    private bool _active;
    private bool _pending;
    private bool _consent;
    private int _suspended;
    private bool _stopping;
    private long _version;
    private long _applied;
    private long _generation = -1;
    private Exception? _error;
    private bool _missedAck;
    private double _heartbeat;
    private bool _idle = true;
    private double _pingAt;
    private (int X, int Y)? _ripple;
    private double _rippleStart;

    // Overlay-thread-only window state.
    private readonly List<OverlayForm> _borders = new();
    private readonly List<OverlayForm> _banners = new();
    private OverlayForm? _ring;
    private OverlayForm? _rippleForm;
    private string _screenSignature = "";
    private double _lastScreenCheck;

    private static double Now() => ControlClock.NowSeconds;

    public void Start()
    {
        lock (_gate)
        {
            if (_thread is { IsAlive: true }) return;
            _thread = new Thread(Run)
            {
                Name = "windows-mcp-control-indicator",
                IsBackground = true,
            };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
        }
        if (!_started.Wait(TimeSpan.FromSeconds(3)))
            throw new InvalidOperationException("AI control indicator thread did not start");
        lock (_gate)
        {
            if (_error != null || _thread is not { IsAlive: true })
                throw new InvalidOperationException(
                    "AI control indicator thread failed at startup", _error);
        }
    }

    public void Stop()
    {
        Form? host;
        lock (_gate)
        {
            _stopping = true;
            Monitor.PulseAll(_gate);
            host = _host;
        }
        try
        {
            host?.BeginInvoke(new Action(() =>
            {
                DestroyLayers();
                Application.ExitThread();
            }));
        }
        catch { /* Thread already gone; join below reports it. */ }
        if (_thread is { IsAlive: true } && !_thread.Join(TimeSpan.FromSeconds(3)))
            throw new InvalidOperationException("AI control indicator did not stop");
    }

    /// <summary>
    /// Change desired state and wait for the owner thread to apply it.
    /// Returns false for a stale generation (never applied).
    /// </summary>
    public bool Change(
        bool? active = null, bool? pending = null, bool? consent = null,
        int suspendedDelta = 0, long? generation = null)
    {
        long version;
        bool priorActive, priorPending, priorConsent;
        int priorSuspended;
        lock (_gate)
        {
            if (generation is { } g && g < _generation) return false;
            if (_stopping) throw new InvalidOperationException("AI control indicator is stopping");
            if (_error != null)
                throw new InvalidOperationException("AI control indicator failed", _error);
            if (_thread is not { IsAlive: true })
                throw new InvalidOperationException("AI control indicator stopped");
            priorActive = _active;
            priorPending = _pending;
            priorConsent = _consent;
            priorSuspended = _suspended;
            if (generation is { } gen) _generation = gen;
            if (active is { } a) _active = a;
            if (pending is { } p) _pending = p;
            if (consent is { } c) _consent = c;
            _suspended += suspendedDelta;
            if (_suspended < 0)
            {
                _suspended = 0;
                throw new InvalidOperationException("unbalanced screenshot indicator suspension");
            }
            version = ++_version;
        }
        Wake();
        lock (_gate)
        {
            var deadline = Now() + AckTimeoutSeconds;
            while (_applied < version && !_stopping && _error == null
                   && _thread is { IsAlive: true })
            {
                var remaining = deadline - Now();
                if (remaining <= 0) break;
                Monitor.Wait(_gate, TimeSpan.FromSeconds(Math.Min(remaining, 0.25)));
            }
            if (_applied < version && !_stopping && _error == null
                && _thread is { IsAlive: true })
            {
                // This attempt did not ack, so the caller must not grant a
                // lease. Drop the unacked request if it is still the latest.
                var requestedActive = _active;
                var requestedPending = _pending;
                var requestedGeneration = _generation;
                if (_version == version)
                {
                    _active = priorActive;
                    _pending = priorPending;
                    _consent = priorConsent;
                    _suspended = priorSuspended;
                    _version++;
                }
                _missedAck = true;
                Monitor.PulseAll(_gate);
                throw new InvalidOperationException(
                    "AI control indicator did not acknowledge state change " +
                    $"(active={requestedActive}, pending={requestedPending}, " +
                    $"generation={requestedGeneration}, version={version})");
            }
            if (_stopping) throw new InvalidOperationException("AI control indicator is stopping");
            if (_error != null)
                throw new InvalidOperationException("AI control indicator failed", _error);
            if (_applied >= version) _missedAck = false;
            return true;
        }
    }

    public void Ripple(int x, int y)
    {
        lock (_gate)
        {
            _ripple = (x, y);
            _rippleStart = Now();
        }
        Wake();
    }

    /// <summary>
    /// Reject an alive but stalled window owner after one second. A
    /// drawing owner beats at the refresh rate; a parked owner proves
    /// liveness by answering a ping within a second. A missed ack stays
    /// unhealthy until a later state applies.
    /// </summary>
    public bool IsHealthy()
    {
        lock (_gate)
        {
            if (_thread is not { IsAlive: true } || _stopping || _error != null || _missedAck)
                return false;
            var idle = _idle; // Read before the beat, as in the original.
            var now = Now();
            var beat = _heartbeat;
            if (now - beat is >= 0 and <= 1.0) return true;
            if (!idle) return false;
            if (_pingAt <= beat)
            {
                _pingAt = now;
                WakeLocked();
                return true;
            }
            return now - _pingAt is >= 0 and <= 1.0;
        }
    }

    private void Wake()
    {
        lock (_gate) WakeLocked();
    }

    private void WakeLocked()
    {
        Monitor.PulseAll(_gate);
        try { _host?.BeginInvoke(new Action(Apply)); }
        catch { /* Owner thread gone; health/ack paths report it. */ }
    }

    private void Run()
    {
        try
        {
            _host = new Form
            {
                FormBorderStyle = FormBorderStyle.None,
                ShowInTaskbar = false,
                Size = new Size(1, 1),
                Location = new Point(-32000, -32000),
            };
            _ = _host.Handle; // Create the handle so BeginInvoke works.
            var timer = new System.Windows.Forms.Timer { Interval = 50 };
            timer.Tick += (_, _) => Apply();
            timer.Start();
            lock (_gate)
            {
                _heartbeat = Now();
                _idle = false;
            }
            _started.Set();
            Application.Run();
            timer.Stop();
        }
        catch (Exception exc)
        {
            lock (_gate)
            {
                _error ??= exc;
                Monitor.PulseAll(_gate);
            }
            _started.Set();
        }
        finally
        {
            lock (_gate) Monitor.PulseAll(_gate);
        }
    }

    // Runs only on the overlay thread (timer / BeginInvoke).
    private void Apply()
    {
        try
        {
            bool active, pending, consent;
            int suspended;
            long version;
            (int X, int Y)? ripple;
            double rippleStart;
            lock (_gate)
            {
                active = _active;
                pending = _pending;
                consent = _consent;
                suspended = _suspended;
                version = _version;
                ripple = _ripple;
                rippleStart = _rippleStart;
                _heartbeat = Now();
                _idle = false;
            }

            var now = Now();
            if (now - _lastScreenCheck >= 0.5)
            {
                _lastScreenCheck = now;
                var signature = string.Join(";",
                    Screen.AllScreens.Select(s => s.Bounds.ToString()));
                if (signature != _screenSignature)
                {
                    _screenSignature = signature;
                    RebuildLayers();
                }
            }
            if (_borders.Count == 0) RebuildLayers();

            // A consent prompt shows amber edges alone; its dialog explains
            // them. Pending takeover keeps the banner but turns amber and
            // stops cursor following.
            var shown = (active || consent) && suspended == 0;
            var amber = pending || !active;
            var color = amber ? Amber : Blue;

            foreach (var border in _borders)
            {
                border.BackColor = color;
                border.Opacity = 0.85;
                if (shown) border.ShowTopmost(); else border.Hide();
            }
            foreach (var banner in _banners)
            {
                if (shown && active) banner.ShowTopmost(); else banner.Hide();
            }
            if (_ring != null)
            {
                if (shown && active && !amber)
                {
                    _ring.BackColor = Blue;
                    if (ControlWin32.GetCursorPos(out var pt))
                        _ring.Location = new Point(pt.X - 44, pt.Y - 44);
                    _ring.ShowTopmost();
                }
                else
                {
                    _ring.Hide();
                }
            }

            if (_rippleForm != null)
            {
                var elapsed = now - rippleStart;
                if (ripple is { } point && shown && !amber && elapsed < RippleSeconds)
                {
                    var t = elapsed / RippleSeconds;
                    var size = (int)(24 + 72 * t);
                    _rippleForm.Size = new Size(size, size);
                    _rippleForm.Location = new Point(point.X - size / 2, point.Y - size / 2);
                    _rippleForm.BackColor = Blue;
                    _rippleForm.Opacity = 0.75 * (1 - t);
                    _rippleForm.SetRegion(OverlayForm.RingRegion(size, 4, centerDisc: false));
                    _rippleForm.ShowTopmost();
                }
                else
                {
                    _rippleForm.Hide();
                    if (ripple != null && elapsed >= RippleSeconds)
                        lock (_gate) _ripple = null;
                }
            }

            lock (_gate)
            {
                if (version > _applied) _applied = version;
                _heartbeat = Now();
                _idle = !shown;
                Monitor.PulseAll(_gate);
            }
        }
        catch (Exception exc)
        {
            lock (_gate)
            {
                _error ??= exc;
                Monitor.PulseAll(_gate);
            }
        }
    }

    private void RebuildLayers()
    {
        DestroyLayers();
        foreach (var screen in Screen.AllScreens)
        {
            var bounds = screen.Bounds;
            var border = new OverlayForm
            {
                Bounds = bounds,
                BackColor = Blue,
            };
            border.SetRegion(OverlayForm.FrameRegion(bounds.Width, bounds.Height, 5));
            _borders.Add(border);

            var bannerWidth = Math.Min(680, Math.Max(280, bounds.Width - 80));
            var banner = new OverlayForm
            {
                Bounds = new Rectangle(
                    bounds.X + (bounds.Width - bannerWidth) / 2,
                    bounds.Y + 18, bannerWidth, 64),
                BackColor = Color.FromArgb(24, 32, 48),
                Opacity = 0.92,
            };
            var title = new Label
            {
                Text = "AI is controlling this computer",
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 13, FontStyle.Bold),
                AutoSize = false,
                TextAlign = ContentAlignment.MiddleCenter,
                Dock = DockStyle.Top,
                Height = 34,
            };
            var hint = new Label
            {
                Text = "Press Ctrl + Alt + Shift + Backspace to take over",
                ForeColor = Color.FromArgb(190, 210, 235),
                Font = new Font("Segoe UI", 10),
                AutoSize = false,
                TextAlign = ContentAlignment.MiddleCenter,
                Dock = DockStyle.Fill,
            };
            banner.Controls.Add(hint);
            banner.Controls.Add(title);
            _banners.Add(banner);
        }
        _ring = new OverlayForm
        {
            Size = new Size(88, 88),
            BackColor = Blue,
            Opacity = 0.9,
        };
        _ring.SetRegion(OverlayForm.RingRegion(88, 5, centerDisc: true));
        var ai = new Label
        {
            Text = "AI",
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 12, FontStyle.Bold),
            AutoSize = false,
            TextAlign = ContentAlignment.MiddleCenter,
            Dock = DockStyle.Fill,
            BackColor = Color.Transparent,
        };
        _ring.Controls.Add(ai);
        _rippleForm = new OverlayForm
        {
            Size = new Size(96, 96),
            BackColor = Blue,
            Opacity = 0,
        };
    }

    private void DestroyLayers()
    {
        foreach (var form in _borders.Concat(_banners)) form.Dispose();
        _borders.Clear();
        _banners.Clear();
        _ring?.Dispose();
        _ring = null;
        _rippleForm?.Dispose();
        _rippleForm = null;
    }
}

/// <summary>Monotonic seconds shared by the control area.</summary>
internal static class ControlClock
{
    private static readonly long Start = System.Diagnostics.Stopwatch.GetTimestamp();

    public static double NowSeconds =>
        (System.Diagnostics.Stopwatch.GetTimestamp() - Start)
        / (double)System.Diagnostics.Stopwatch.Frequency;
}

/// <summary>
/// Brief orange-red glow around the captured area for ~3.5 s after a
/// screenshot (port of py desktop/flash_overlay.py, simplified rendering).
/// Disabled by WINDOWS_MCP_DISABLE_FLASH=1/true/yes/on. A new flash
/// cancels the previous one; capture cancels and waits for all flash
/// windows to close so a flash never appears in a captured image.
/// </summary>
internal static class CaptureFlash
{
    private static readonly object Gate = new();
    private static readonly HashSet<FlashRun> All = new();
    private static FlashRun? _active;

    private sealed class FlashRun
    {
        public readonly ManualResetEventSlim Stop = new(false);
        public readonly ManualResetEventSlim Closed = new(false);
    }

    public static bool Disabled
    {
        get
        {
            var value = (Environment.GetEnvironmentVariable("WINDOWS_MCP_DISABLE_FLASH") ?? "")
                .Trim().ToLowerInvariant();
            return value is "1" or "true" or "yes" or "on";
        }
    }

    public static bool CancelActive(double timeoutSeconds = 0.25)
    {
        FlashRun[] runs;
        lock (Gate)
        {
            runs = All.ToArray();
            _active = null;
        }
        foreach (var run in runs) run.Stop.Set();
        var deadline = ControlClock.NowSeconds + timeoutSeconds;
        return runs.All(run =>
            run.Closed.Wait(TimeSpan.FromSeconds(
                Math.Max(0, deadline - ControlClock.NowSeconds))));
    }

    public static void Show(Rectangle? captureRect = null)
    {
        if (Disabled) return;
        Rectangle[] rects;
        bool fullScreen;
        try
        {
            if (captureRect is { } rect)
            {
                rects = new[] { rect };
                fullScreen = false;
            }
            else
            {
                rects = Screen.AllScreens.Select(s => s.Bounds).ToArray();
                fullScreen = true;
            }
        }
        catch
        {
            return;
        }
        rects = rects.Where(r => r.Width > 0 && r.Height > 0).Distinct().ToArray();
        if (rects.Length == 0) return;

        var run = new FlashRun();
        FlashRun? previous;
        lock (Gate)
        {
            previous = _active;
            _active = run;
            All.Add(run);
        }
        previous?.Stop.Set();
        var thread = new Thread(() => Run(rects, fullScreen, run))
        {
            Name = "windows-mcp-flash",
            IsBackground = true,
        };
        thread.SetApartmentState(ApartmentState.STA);
        try
        {
            thread.Start();
        }
        catch
        {
            lock (Gate)
            {
                All.Remove(run);
                if (_active == run) _active = null;
            }
            run.Closed.Set();
            throw;
        }
    }

    private static double Intensity(double t, bool fullScreen)
    {
        if (fullScreen) return 1.0 - Math.Abs(2 * t - 1);
        if (t < 0.15) return t / 0.15;
        if (t < 0.65) return 1.0;
        return Math.Max(0, 1.0 - (t - 0.65) / 0.35);
    }

    private static void Run(Rectangle[] rects, bool fullScreen, FlashRun run)
    {
        var forms = new List<OverlayForm>();
        try
        {
            foreach (var rect in rects)
            {
                var form = new OverlayForm(excludeFromCapture: false)
                {
                    Bounds = rect,
                    BackColor = Color.FromArgb(0xFF, 0x45, 0x00),
                    Opacity = 0,
                };
                // Full-screen glow sits just inside the monitor edge.
                form.SetRegion(OverlayForm.FrameRegion(
                    rect.Width, rect.Height, 14, inset: fullScreen ? 6 : 0));
                forms.Add(form);
                form.ShowTopmost();
            }
            var started = ControlClock.NowSeconds;
            while (!run.Stop.IsSet)
            {
                var elapsedMs = (ControlClock.NowSeconds - started) * 1000;
                if (elapsedMs >= 3500) break;
                var opacity = 0.85 * Intensity(elapsedMs / 3500.0, fullScreen);
                foreach (var form in forms) form.Opacity = opacity;
                Application.DoEvents();
                run.Stop.Wait(TimeSpan.FromMilliseconds(30));
            }
        }
        catch
        {
            // A failed flash must never fail the screenshot that asked for it.
        }
        finally
        {
            foreach (var form in forms)
            {
                try { form.Dispose(); } catch { }
            }
            lock (Gate)
            {
                All.Remove(run);
                if (_active == run) _active = null;
            }
            run.Closed.Set();
        }
    }
}

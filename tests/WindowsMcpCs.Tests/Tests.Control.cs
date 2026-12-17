using WindowsMcpCs.Desktop;

namespace WindowsMcpCs.Tests;

/// <summary>
/// Desktop-control semantics from py desktop/control*.py, driven through
/// the internal test seams (fake clock, simulated hook events, consent
/// answers) so no interactive desktop is needed. One live overlay case
/// runs only when an interactive desktop is present.
/// </summary>
public static class ControlTests
{
    private static int _failures;

    private static void Check(string name, bool condition, string detail = "")
    {
        Console.WriteLine($"{(condition ? "PASS" : "FAIL")} control {name} {detail}");
        if (!condition) _failures++;
    }

    private sealed class Harness
    {
        public double Now = 1000.0;
        public int AskCount;
        public Func<int, string> Answer = _ => "allow";
        public ControlState Control = null!;

        public Harness(bool enabled = true, double idle = 5.0, double consent = 10.0)
        {
            InputLedger.ResetForTests();
            Control = new ControlState(enabled, idle, consent, "", new ControlOptions
            {
                StartThreads = false,
                UseOverlay = false,
                Clock = () => Now,
                ConsentAsk = seconds =>
                {
                    AskCount++;
                    return Answer(seconds);
                },
            });
        }

        public string State => Control.StatusJson()["state"]!.GetValue<string>();

        public void Key(int vk, bool down = true)
        {
            Control.SimulatePhysicalKey(vk, down);
            Control.DrainEventsForTests();
        }

        public void TapKey(int vk)
        {
            Key(vk, down: true);
            Key(vk, down: false);
        }
    }

    private static async Task<string> AcquireCode(ControlState control)
    {
        try
        {
            using var lease = await control.AcquireAsync(needsControl: true);
            return "ok";
        }
        catch (ControlDeniedException exc)
        {
            return exc.Code;
        }
        catch (ControlPreemptedException)
        {
            return "CONTROL_PREEMPTED";
        }
    }

    public static int Run()
    {
        _failures = 0;
        RunAsync().GetAwaiter().GetResult();
        return _failures;
    }

    private static async Task RunAsync()
    {
        // Disabled: no ownership/consent, calls still serialized, ledger open.
        {
            var h = new Harness(enabled: false);
            var status = h.Control.StatusJson();
            Check("disabled state", h.State == "disabled");
            Check("disabled fields",
                status["enabled"]!.GetValue<bool>() == false
                && status["generation"] != null
                && status["wait_seconds"] != null
                && status["idle_timeout_seconds"] != null
                && status["ui_busy"] != null
                && status["uia_worker"] != null);
            using var lease = await h.Control.AcquireAsync(needsControl: true);
            ControlState.SetCurrent(lease);
            lease.Checkpoint();
            ControlState.CheckpointCurrent();
            Check("disabled lease current",
                ReferenceEquals(ControlState.CurrentLease, lease));
            var sent = new List<string>();
            InputLedger.KeySenderOverride = (vk, down, _) => sent.Add($"{vk:X2}:{(down ? "down" : "up")}");
            InputLedger.PressKey(0x41);
            InputLedger.ReleaseKey(0x41);
            InputLedger.ReleaseKey(0x41); // duplicate up: no second send
            Check("ledger press/release once", sent.Count == 2, string.Join(",", sent));
        }

        // Ready -> ai -> ready; generation moves; non-control call is free.
        {
            var h = new Harness(consent: 0);
            Check("initial ready", h.State == "ready");
            using (var free = await h.Control.AcquireAsync(needsControl: false))
            {
                Check("non-control no lease state", h.State == "ready");
            }
            var genBefore = h.Control.StatusJson()["generation"]!.GetValue<long>();
            using (var lease = await h.Control.AcquireAsync(needsControl: true))
            {
                ControlState.SetCurrent(lease);
                Check("ai while leased", h.State == "ai");
                lease.Checkpoint();
                // Nested acquire (Batch step) returns the same lease.
                using var nested = await h.Control.AcquireAsync(needsControl: true);
                Check("nested same lease", ReferenceEquals(lease, nested));
            }
            Check("ready after lease", h.State == "ready");
            Check("generation advanced",
                h.Control.StatusJson()["generation"]!.GetValue<long>() > genBefore);
        }

        // Physical key in ready -> user; idle timeout -> ready + event.
        {
            var h = new Harness(idle: 5, consent: 0);
            var events = new List<string>();
            h.Control.StateChanged += (name, _) => events.Add(name);
            h.TapKey(0x41);
            Check("key makes user", h.State == "user");
            var wait = h.Control.StatusJson()["wait_seconds"]!.GetValue<double>();
            Check("wait_seconds counts down", wait is > 4.0 and <= 5.0, wait.ToString());
            Check("user blocks without consent",
                await AcquireCode(h.Control) == "USER_CONTROL");
            h.Now += 5.0;
            Check("idle returns ready", h.State == "ready");
            Check("state events",
                events.SequenceEqual(new[] { "USER_CONTROL", "AI_CONTROL_AVAILABLE" }),
                string.Join(",", events));
        }

        // Consent allow: persists until takeover; chord takes over.
        {
            var h = new Harness(idle: 5, consent: 10);
            h.TapKey(0x41);
            Check("consent user first", h.State == "user");
            using (var lease = await h.Control.AcquireAsync(needsControl: true))
            {
                Check("consent allow ai", h.State == "ai" && h.AskCount == 1);
                // Mouse move/button and a plain key are suppressed, not takeover.
                Check("mouse move suppressed",
                    h.Control.SimulatePhysicalMouse(0, down: false));
                Check("mouse button suppressed",
                    h.Control.SimulatePhysicalMouse(1, down: true));
                h.Control.SimulatePhysicalMouse(1, down: false);
                Check("plain key suppressed", h.Control.SimulatePhysicalKey(0x42, true));
                h.Control.SimulatePhysicalKey(0x42, false);
                h.Control.DrainEventsForTests();
                Check("still ai after input", h.State == "ai");
                // Injected input passes the hook core.
                Check("injected key passes",
                    !h.Control.SimulatePhysicalKey(0x43, true, flags: 0x10));
                // Held AI input is released by the takeover.
                var sent = new List<string>();
                InputLedger.KeySenderOverride =
                    (vk, down, _) => sent.Add($"{vk:X2}:{(down ? "down" : "up")}");
                InputLedger.PressKey(0x10);
                // Ctrl+Alt+Shift+Backspace takeover chord.
                h.Control.SimulatePhysicalKey(0xA2, true);
                h.Control.SimulatePhysicalKey(0xA4, true);
                h.Control.SimulatePhysicalKey(0xA0, true);
                Check("chord suppressed", h.Control.SimulatePhysicalKey(0x08, true));
                h.Control.DrainEventsForTests();
                Check("chord takeover user", h.State == "user");
                Check("takeover declines consent", h.Control.DeclinedForTests);
                Check("ledger released on takeover",
                    sent.Contains("10:up") && InputLedger.Pending().Length == 0,
                    string.Join(",", sent));
                var preempted = false;
                try { lease.Checkpoint(); }
                catch (ControlPreemptedException) { preempted = true; }
                Check("checkpoint preempted after takeover", preempted);
                // Quarantined chord keys stay suppressed until released.
                Check("quarantine suppresses release",
                    h.Control.SimulatePhysicalKey(0xA2, false));
                h.Control.SimulatePhysicalKey(0xA4, false);
                h.Control.SimulatePhysicalKey(0xA0, false);
                h.Control.SimulatePhysicalKey(0x08, false);
                h.Control.DrainEventsForTests();
            }
            // Declined: no second prompt until idle, then consent asks again.
            Check("declined blocks without asking",
                await AcquireCode(h.Control) == "USER_CONTROL" && h.AskCount == 1);
            h.Now += 6.0;
            Check("idle after takeover ready", h.State == "ready");
            using (await h.Control.AcquireAsync(needsControl: true))
            {
                Check("consent asked again after idle", h.AskCount == 2 && h.State == "ai");
            }
            // Consent persisted across that lease: next acquire does not ask.
            using (await h.Control.AcquireAsync(needsControl: true))
            {
                Check("consent persists until takeover", h.AskCount == 2);
            }
        }

        // Consent deny (with input) and timeout variants.
        {
            var h = new Harness(idle: 5, consent: 10);
            h.TapKey(0x41);
            h.Answer = _ =>
            {
                h.Now += 0.1;
                h.Control.SimulatePhysicalKey(0x42, true);
                h.Control.SimulatePhysicalKey(0x42, false);
                return "deny";
            };
            Check("consent deny code",
                await AcquireCode(h.Control) == "CONTROL_DENIED");
            h.Control.DrainEventsForTests();
            Check("deny declines until idle",
                await AcquireCode(h.Control) == "USER_CONTROL" && h.AskCount == 1);
        }
        {
            var h = new Harness(idle: 5, consent: 10);
            h.TapKey(0x41);
            h.Answer = _ => "timeout"; // unattended: nobody touched it
            Check("consent timeout no input allows",
                await AcquireCode(h.Control) == "ok");
        }
        {
            var h = new Harness(idle: 5, consent: 10);
            h.TapKey(0x41);
            h.Answer = _ =>
            {
                h.Now += 0.1;
                h.Control.SimulatePhysicalKey(0x42, true);
                h.Control.SimulatePhysicalKey(0x42, false);
                return "timeout"; // ignored while working: stays user
            };
            Check("consent timeout with input refuses",
                await AcquireCode(h.Control) == "USER_CONTROL");
        }
        {
            var h = new Harness(idle: 5, consent: 10);
            h.TapKey(0x41);
            h.Answer = _ => "error";
            Check("consent error unavailable",
                await AcquireCode(h.Control) == "CONTROL_UNAVAILABLE");
        }

        // Allow while a physical key is still held -> PHYSICAL_INPUT_HELD.
        {
            var h = new Harness(idle: 5, consent: 10);
            h.Key(0x41, down: true);
            Check("held key user", h.State == "user");
            Check("physical held blocks",
                await AcquireCode(h.Control) == "PHYSICAL_INPUT_HELD");
            h.Key(0x41, down: false);
        }

        // release=true stops the running call at its checkpoint, with steps.
        {
            var h = new Harness(consent: 0);
            using var lease = await h.Control.AcquireAsync(needsControl: true);
            ControlState.SetCurrent(lease);
            ControlState.RecordStepCurrent();
            ControlState.RecordStepCurrent();
            h.Control.RequestRelease();
            Check("release returns ready", h.State == "ready");
            try
            {
                lease.Checkpoint();
                Check("release preempts", false);
            }
            catch (ControlPreemptedException exc)
            {
                Check("release preempts with steps",
                    exc.Code == "CONTROL_PREEMPTED" && exc.ExecutedSteps == 2
                    && exc.Status?["executed_steps"]?.GetValue<int>() == 2);
            }
        }

        // Serialization: a second control call waits, rechecking ownership.
        {
            var h = new Harness(consent: 0);
            var first = await h.Control.AcquireAsync(needsControl: true);
            var secondDone = new ManualResetEventSlim(false);
            string? secondState = null;
            var secondThread = new Thread(() =>
            {
                using var second = h.Control.AcquireAsync(needsControl: true)
                    .GetAwaiter().GetResult();
                secondState = h.State;
                secondDone.Set();
            });
            secondThread.Start();
            await Task.Delay(250);
            Check("second call waits", !secondDone.IsSet);
            first.Dispose();
            Check("second call then runs",
                secondDone.Wait(TimeSpan.FromSeconds(5)) && secondState == "ai");
            secondThread.Join();
            Check("ready after both", h.State == "ready");
        }

        // 30 s lease expiry bounds a stalled call.
        {
            var h = new Harness(consent: 0);
            using var lease = await h.Control.AcquireAsync(needsControl: true);
            h.Now += 31;
            h.Control.DrainEventsForTests();
            Check("lease expiry ready", h.State == "ready");
            var preempted = false;
            try { lease.Checkpoint(); }
            catch (ControlPreemptedException) { preempted = true; }
            Check("lease expiry preempts", preempted);
        }

        // Fail-open -> unavailable with reason; recovery -> user -> ready.
        {
            var h = new Harness(idle: 5, consent: 0);
            using (var lease = await h.Control.AcquireAsync(needsControl: true))
            {
                h.Control.FailOpenForTests("boom");
                h.Control.DrainEventsForTests();
                var status = h.Control.StatusJson();
                Check("fail-open unavailable",
                    status["state"]!.GetValue<string>() == "unavailable"
                    && status["reason"]!.GetValue<string>() == "boom");
                var preempted = false;
                try { lease.Checkpoint(); }
                catch (ControlPreemptedException) { preempted = true; }
                Check("fail-open preempts", preempted);
                Check("fail-open blocks ledger", InputLedger.IsBlocked);
            }
            Check("unavailable blocks acquire",
                await AcquireCode(h.Control) == "CONTROL_UNAVAILABLE");
            h.Control.RecoverForTests();
            Check("recovery to user", h.State == "user");
            h.Now += 6;
            Check("recovery idle ready", h.State == "ready");
            Check("acquire after recovery", await AcquireCode(h.Control) == "ok");
        }

        // Ledger: fail-closed, duplicate hold, send failure, steal prevention.
        {
            var h = new Harness(consent: 0);
            Check("ledger blocked before lease", InputLedger.IsBlocked);
            var blocked = false;
            try { InputLedger.PressKey(0x41); }
            catch (InputUnavailableException) { blocked = true; }
            Check("ledger fail-closed", blocked);

            using var lease = await h.Control.AcquireAsync(needsControl: true);
            var sent = new List<string>();
            InputLedger.KeySenderOverride =
                (vk, down, _) => sent.Add($"{vk:X2}:{(down ? "down" : "up")}");
            InputLedger.PressKey(0x41);
            var duplicate = false;
            try { InputLedger.PressKey(0x41); }
            catch (InvalidOperationException) { duplicate = true; }
            Check("ledger duplicate hold rejected", duplicate);
            // A delivered physical down owns the up: no stealing duplicate.
            InputLedger.KeyPhysicalDelivered = _ => true;
            InputLedger.ReleaseKey(0x41);
            Check("ledger does not steal physical up", sent.Count == 1);
            InputLedger.KeyPhysicalDelivered = _ => false;
            // Send failure after recording still attempts the release.
            InputLedger.KeySenderOverride = (vk, down, _) =>
            {
                sent.Add($"{vk:X2}:{(down ? "down" : "up")}");
                if (down) throw new InvalidOperationException("send failed");
            };
            var threw = false;
            try { InputLedger.PressKey(0x42); }
            catch (InvalidOperationException) { threw = true; }
            Check("ledger send failure releases",
                threw && InputLedger.Pending().Length == 0
                && sent.Contains("42:up"));
            InputLedger.KeySenderOverride = null;
        }

        // Capture hide/show: suppression released while hidden, re-armed after.
        {
            var h = new Harness(consent: 0);
            using var lease = await h.Control.AcquireAsync(needsControl: true);
            await ControlState.HideOverlayForCaptureAsync();
            var preempted = false;
            try { lease.Checkpoint(); }
            catch (ControlPreemptedException) { preempted = true; }
            Check("capture pause releases suppression", preempted);
            ControlState.ShowOverlayAfterCapture();
            lease.Checkpoint();
            Check("capture resume re-arms", h.State == "ai");
        }

        // Korean IME mode key is not a physical hold.
        {
            var h = new Harness(idle: 5, consent: 0);
            h.Key(0x15, down: true); // VK_HANGUL never sends an up
            h.Now += 6;
            Check("ime mode key does not block idle", h.State == "ready");
            Check("acquire after ime key", await AcquireCode(h.Control) == "ok");
        }

        // Environment opt-ins.
        {
            var oldWatchdog = Environment.GetEnvironmentVariable("WINDOWS_MCP_WATCHDOG");
            var oldFlash = Environment.GetEnvironmentVariable("WINDOWS_MCP_DISABLE_FLASH");
            try
            {
                Environment.SetEnvironmentVariable("WINDOWS_MCP_WATCHDOG", null);
                Check("watchdog off by default", !UiaWatchdog.EnabledByEnvironment);
                Environment.SetEnvironmentVariable("WINDOWS_MCP_WATCHDOG", " YES ");
                Check("watchdog opt-in values", UiaWatchdog.EnabledByEnvironment);
                Environment.SetEnvironmentVariable("WINDOWS_MCP_WATCHDOG", "off");
                Check("watchdog other values off", !UiaWatchdog.EnabledByEnvironment);
                Environment.SetEnvironmentVariable("WINDOWS_MCP_DISABLE_FLASH", "on");
                Check("flash disable env", CaptureFlash.Disabled);
                Environment.SetEnvironmentVariable("WINDOWS_MCP_DISABLE_FLASH", "0");
                Check("flash enabled otherwise", !CaptureFlash.Disabled);
            }
            finally
            {
                Environment.SetEnvironmentVariable("WINDOWS_MCP_WATCHDOG", oldWatchdog);
                Environment.SetEnvironmentVariable("WINDOWS_MCP_DISABLE_FLASH", oldFlash);
            }
        }

        // Virtual desktops: shape only (COM may be unavailable in a session).
        {
            try
            {
                var all = VirtualDesktopInfo.GetAllDesktops();
                var current = VirtualDesktopInfo.GetCurrentDesktop();
                Check("vdm lists desktops",
                    all.Count >= 1 && current.Id.Length > 0 && current.Name.Length > 0,
                    $"{all.Count} desktops, current {current.Name}");
                Check("vdm window check fails open",
                    VirtualDesktopInfo.IsWindowOnCurrentDesktop(IntPtr.Zero));
            }
            catch (Exception exc)
            {
                Console.WriteLine($"SKIP control vdm ({exc.GetType().Name}: {exc.Message})");
            }
        }

        // Live overlay + hooks, only with an interactive desktop.
        if (ControlWin32.InteractiveDesktop())
        {
            InputLedger.ResetForTests();
            var live = new ControlState(
                enabled: true, idleTimeoutSeconds: 0.1, consentCountdownSeconds: 0,
                languageTag: "", new ControlOptions());
            try
            {
                IControlLease? lease = null;
                for (var attempt = 0; attempt < 25 && lease == null; attempt++)
                {
                    try
                    {
                        lease = await live.AcquireAsync(needsControl: true);
                    }
                    catch (ControlDeniedException exc) when (exc.Code == "USER_CONTROL")
                    {
                        await Task.Delay(200);
                    }
                }
                using var held = lease
                    ?? throw new InvalidOperationException("live lease never granted");
                lease = held;
                lease.Checkpoint(); // overlay-visible ack armed suppression
                Check("live overlay lease ai",
                    live.StatusJson()["state"]!.GetValue<string>() == "ai");
                await ControlState.HideOverlayForCaptureAsync();
                ControlState.ShowOverlayAfterCapture();
                lease.Checkpoint();
                Check("live capture hide/show", true);
            }
            finally
            {
                live.Stop();
            }
        }
        else
        {
            Console.WriteLine("SKIP control live overlay (no interactive desktop)");
        }

        InputLedger.ResetForTests();
    }
}

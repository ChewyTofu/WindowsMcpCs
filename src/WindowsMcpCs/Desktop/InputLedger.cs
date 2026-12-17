namespace WindowsMcpCs.Desktop;

/// <summary>
/// A physical takeover or fault blocked a new injected key/button down.
/// Port of py desktop/control_ledger.py InputUnavailable. Subclasses
/// ControlPreemptedException so dispatchers that already convert
/// preemption into a structured error also cover this case; the original
/// gate maps it to CONTROL_PREEMPTED (or CONTROL_UNAVAILABLE while the
/// coordinator is unavailable).
/// </summary>
public sealed class InputUnavailableException : ControlPreemptedException
{
    public InputUnavailableException(string message)
        : base(message, ControlState.ExecutedStepsCurrent)
    {
    }
}

/// <summary>
/// Track AI-held keys and mouse buttons until each injected down is
/// cleared (port of py desktop/control_ledger.py).
///
/// Every down is recorded before injection, because a send routine may
/// inject and then raise. Release-all runs on takeover, fault and
/// shutdown. A release never injects a duplicate "up" that would steal a
/// physical key/button whose own down reached the application after a
/// takeover: when the physical down was delivered, its own physical up
/// clears the state. New downs fail closed while blocked.
/// </summary>
public static class InputLedger
{
    private sealed class Hold
    {
        public required Action SendUp;
        public required Func<bool> PhysicalDownDelivered;
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<string, Hold> Holds = new(StringComparer.Ordinal);
    private static readonly List<string> Order = new();

    // Fail closed until a ControlState enables input (disabled control, an
    // AI lease, or capture/consent plumbing in the coordinator).
    private static volatile bool _blocked = true;

    // Set by ControlState so releases can avoid stealing physical input.
    internal static Func<ushort, bool>? KeyPhysicalDelivered;
    internal static Func<string, bool>? ButtonPhysicalDelivered;

    // Test seams: replace real SendInput injection.
    internal static Action<ushort, bool, bool>? KeySenderOverride;
    internal static Action<string, bool>? ButtonSenderOverride;

    internal static bool IsBlocked => _blocked;

    internal static void BlockNew() => _blocked = true;

    internal static void Enable()
    {
        lock (Gate)
        {
            if (Holds.Count > 0)
                throw new InvalidOperationException("AI input remains held");
            _blocked = false;
        }
    }

    internal static string[] Pending()
    {
        lock (Gate) return Order.ToArray();
    }

    internal static void ResetForTests()
    {
        lock (Gate)
        {
            Holds.Clear();
            Order.Clear();
            _blocked = true;
            KeySenderOverride = null;
            ButtonSenderOverride = null;
            KeyPhysicalDelivered = null;
            ButtonPhysicalDelivered = null;
        }
    }

    private static string KeyName(ushort vk, bool extended) =>
        extended ? $"key:0x{vk:X2}:ext" : $"key:0x{vk:X2}";

    public static void PressKey(ushort vk, bool extended = false)
    {
        if (vk == 0) throw new ArgumentException("vk must not be 0", nameof(vk));
        Press(
            KeyName(vk, extended),
            () => SendKey(vk, down: true, extended),
            () => SendKey(vk, down: false, extended),
            () => KeyPhysicalDelivered?.Invoke(vk) ?? false);
    }

    public static void ReleaseKey(ushort vk, bool extended = false) =>
        Release(KeyName(vk, extended));

    public static void PressButton(string button)
    {
        var name = ControlWin32.NormalizeButton(button);
        Press(
            $"mouse:{name}",
            () => SendButton(name, down: true),
            () => SendButton(name, down: false),
            () => ButtonPhysicalDelivered?.Invoke(name) ?? false);
    }

    public static void ReleaseButton(string button) =>
        Release($"mouse:{ControlWin32.NormalizeButton(button)}");

    private static void SendKey(ushort vk, bool down, bool extended)
    {
        if (KeySenderOverride is { } sender) sender(vk, down, extended);
        else ControlWin32.SendKey(vk, down, extended);
    }

    private static void SendButton(string button, bool down)
    {
        if (ButtonSenderOverride is { } sender) sender(button, down);
        else ControlWin32.SendButton(button, down);
    }

    private static void Press(
        string name, Action sendDown, Action sendUp, Func<bool> physicalDownDelivered)
    {
        lock (Gate)
        {
            if (_blocked)
                throw new InputUnavailableException("AI input is unavailable");
            if (Holds.ContainsKey(name))
                throw new InvalidOperationException($"AI input already held: {name}");
            // Record before injection: a send routine may inject and then raise.
            Holds[name] = new Hold
            {
                SendUp = sendUp,
                PhysicalDownDelivered = physicalDownDelivered,
            };
            Order.Add(name);
            try
            {
                // Keep the lock through injection so a watchdog cannot send
                // up before the matching down has actually reached Windows.
                sendDown();
            }
            catch
            {
                try { ReleaseLocked(name); }
                catch { /* Keep the entry for shutdown's second attempt. */ }
                throw;
            }
        }
    }

    private static void Release(string name)
    {
        lock (Gate) ReleaseLocked(name);
    }

    private static void ReleaseLocked(string name)
    {
        if (!Holds.TryGetValue(name, out var hold)) return;
        // If a physical down reached the app after takeover, its own up
        // will clear the state. Injecting another up would steal the key.
        if (!hold.PhysicalDownDelivered())
            hold.SendUp();
        Holds.Remove(name);
        Order.Remove(name);
    }

    /// <summary>
    /// Release every held key/button. All releases are attempted even if
    /// one fails; the first failure is then rethrown and its entry kept.
    /// </summary>
    public static void ReleaseAll()
    {
        string[] names;
        lock (Gate) names = Order.ToArray();
        Exception? first = null;
        foreach (var name in names)
        {
            try { Release(name); }
            catch (Exception exc) { first ??= exc; }
        }
        if (first != null) throw first;
    }
}

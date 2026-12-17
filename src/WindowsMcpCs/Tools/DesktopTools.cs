using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Automation;
using WindowsMcpCs.Desktop;
using WindowsMcpCs.Mcp;

namespace WindowsMcpCs.Tools;

/// <summary>
/// Desktop/input tools ported from py tools/input.py, multi.py, app.py,
/// snapshot.py and desktop/service.py. Label ids are Snapshot integers;
/// a label wins over loc when both are given.
/// </summary>
internal sealed class DesktopTools
{
    private readonly ControlState? _control;

    public DesktopTools() : this(null) { }

    public DesktopTools(ControlState? control) => _control = control;

    private void Checkpoint()
    {
        _ = _control;
        ControlState.CheckpointCurrent();
    }

    // ---- Argument helpers ----

    private static bool Has(JsonObject a, string key) => Args.Has(a, key);

    private static int? LabelArg(JsonObject a) =>
        Has(a, "label") ? Args.IntOr(a, "label", 0) : null;

    private static (int X, int Y) ResolveTarget(JsonObject a)
    {
        // Label wins over loc; loc is not even parsed when a label is given.
        if (LabelArg(a) is { } label) return SnapshotState.Resolve(label);
        return Args.Loc(a, "loc") ??
               throw new ArgumentException("Either loc or label must be provided.");
    }

    private static void RequireLocOrLabel(JsonObject a)
    {
        if (!Has(a, "loc") && !Has(a, "label"))
            throw new ArgumentException("Either loc or label must be provided.");
    }

    private static JsonArray? NodeArray(JsonObject a, string key)
    {
        var node = Args.Node(a, key);
        if (node == null) return null;
        if (node is JsonValue value && value.TryGetValue<string>(out var text))
        {
            try { node = JsonNode.Parse(text); }
            catch { throw new ArgumentException($"{key} must be a JSON array"); }
        }
        return node as JsonArray ??
               throw new ArgumentException($"{key} must be a list");
    }

    private static bool IsBoolNode(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<bool>(out _);

    private static int PointItem(JsonNode? node, string name)
    {
        if (IsBoolNode(node))
            throw new ArgumentException(
                $"{name} must contain integers, not booleans");
        if (node is JsonValue value)
        {
            if (value.TryGetValue<long>(out var l) &&
                l is >= int.MinValue and <= int.MaxValue)
                return (int)l;
            if (value.TryGetValue<double>(out var d) &&
                d == Math.Truncate(d) &&
                d is >= int.MinValue and <= int.MaxValue)
                return (int)d;
            if (value.TryGetValue<string>(out var s))
            {
                var stripped = s.Trim();
                if (System.Text.RegularExpressions.Regex.IsMatch(
                        stripped, @"^[+-]?\d+$") &&
                    int.TryParse(stripped, out var parsed))
                    return parsed;
            }
        }
        throw new ArgumentException($"{name} must contain exactly 2 integers");
    }

    private static (int X, int Y) PointFromNode(JsonNode? node, string name)
    {
        if (node is not JsonArray arr || arr.Count != 2)
            throw new ArgumentException(
                $"{name} must be a list of exactly 2 integers [x, y]");
        return (PointItem(arr[0], name), PointItem(arr[1], name));
    }

    private static string PyNodeRepr(JsonNode? node) => node switch
    {
        null => "None",
        JsonValue v when v.TryGetValue<string>(out var s) =>
            WindowCapture.PyRepr(s),
        JsonValue v when v.TryGetValue<bool>(out var b) => b ? "True" : "False",
        JsonArray arr =>
            "[" + string.Join(", ", arr.Select(PyNodeRepr)) + "]",
        _ => node.ToJsonString(),
    };

    private static long LongArg(JsonObject a, string key)
    {
        var node = Args.Node(a, key);
        if (node is JsonValue value)
        {
            if (value.TryGetValue<long>(out var l)) return l;
            if (value.TryGetValue<double>(out var d) && d == Math.Truncate(d))
                return (long)d;
            if (value.TryGetValue<string>(out var s) &&
                long.TryParse(s.Trim(), out var parsed))
                return parsed;
        }
        throw new ArgumentException($"{key} must be an integer");
    }

    // ---- Click ----

    public ToolResult Click(JsonObject a)
    {
        RequireLocOrLabel(a);
        var clicks = Args.IntOr(a, "clicks", 1);
        var button = Args.StrOr(a, "button", "left") ?? "left";
        if (button is not ("left" or "right" or "middle"))
            throw new ArgumentException(
                "button must be one of: left, right, middle");
        if (clicks < 0)
            throw new ArgumentException("clicks must be 0 or more");
        var (x, y) = ResolveTarget(a);
        Checkpoint();
        Win32.ValidateScreenPoint(x, y);
        string warning;
        if (clicks == 0)
        {
            Checkpoint();
            Win32.SetCursorPosOrThrow(x, y);
            warning = "";
        }
        else
        {
            warning = Win32.ModalDialogWarning(x, y);
            for (var i = 0; i < clicks; i++)
            {
                Checkpoint();
                var waitMs = button == "left" && clicks >= 2 && i < clicks - 1
                    ? (int)(Win32.GetDoubleClickTime() / 2)
                    : 0;
                Win32.ClickOnce(x, y, button, waitMs);
            }
        }
        var numClicks = clicks switch
        {
            0 => "Hover",
            1 => "Single",
            2 => "Double",
            3 => "Triple",
            _ => $"{clicks}x",
        };
        var answer = $"{numClicks} {button} clicked at ({x},{y}).";
        return ToolResult.Text(
            warning.Length > 0 ? $"{answer} {warning}" : answer);
    }

    // ---- Type ----

    private static AutomationElement? FocusedControl()
    {
        try { return AutomationElement.FocusedElement; }
        catch { return null; }
    }

    private static AutomationElement? FocusedElementAt(int x, int y)
    {
        AutomationElement? clicked;
        try
        {
            clicked = AutomationElement.FromPoint(
                new System.Windows.Point(x, y));
        }
        catch { return null; }
        if (clicked == null) return null;
        var deadline = DateTime.UtcNow.AddSeconds(0.5);
        while (true)
        {
            var focused = FocusedControl();
            try
            {
                if (focused != null && Automation.Compare(focused, clicked))
                    return focused;
            }
            catch { return null; }
            if (DateTime.UtcNow >= deadline) return null;
            Thread.Sleep(50);
        }
    }

    private static string ControlTypeNameOf(AutomationElement element)
    {
        var name = element.Current.ControlType?.ProgrammaticName ?? "";
        var dot = name.LastIndexOf('.');
        return (dot >= 0 ? name[(dot + 1)..] : name) + "Control";
    }

    private static string Describe(AutomationElement? element)
    {
        if (element == null) return "an unknown element";
        try
        {
            var kind = ControlTypeNameOf(element);
            var name = element.Current.Name ?? "";
            if (name.Length > 40) name = name[..40];
            return name.Length > 0 ? $"{kind} '{name}'" : kind;
        }
        catch { return "an unknown element"; }
    }

    private static int? EditStyle(AutomationElement? element)
    {
        if (element == null) return null;
        try
        {
            var handle = element.Current.NativeWindowHandle;
            var className = element.Current.ClassName ?? "";
            if (handle == 0 ||
                !className.Contains("edit", StringComparison.OrdinalIgnoreCase))
                return null;
            return (int)Win32.GetWindowLongPtr(
                new IntPtr(handle), Win32.GwlStyle).ToInt64();
        }
        catch { return null; }
    }

    private static bool IsPassword(AutomationElement? element)
    {
        if (element == null) return false;
        try
        {
            if (element.Current.IsPassword) return true;
        }
        catch { /* fall through */ }
        var style = EditStyle(element);
        return style is { } s && (s & 0x0020) != 0; // ES_PASSWORD
    }

    private static bool IsMultiline(AutomationElement? element)
    {
        if (element == null) return false;
        try
        {
            if (element.Current.ControlType == ControlType.Document)
                return true;
        }
        catch { /* fall through */ }
        var style = EditStyle(element);
        return style is { } s && (s & 0x0004) != 0; // ES_MULTILINE
    }

    private static bool IsTextField(AutomationElement? element)
    {
        if (element == null) return false;
        try
        {
            var type = element.Current.ControlType;
            if (type == ControlType.Edit || type == ControlType.Document)
                return true;
        }
        catch { /* fall through */ }
        if (EditStyle(element) != null) return true;
        try
        {
            return element.TryGetCurrentPattern(
                       ValuePattern.Pattern, out var patternObj) &&
                   patternObj is ValuePattern pattern &&
                   !pattern.Current.IsReadOnly;
        }
        catch { return false; }
    }

    private static string? ReadValue(AutomationElement? element)
    {
        if (element == null || IsPassword(element)) return null;
        try
        {
            if (element.TryGetCurrentPattern(
                    ValuePattern.Pattern, out var patternObj) &&
                patternObj is ValuePattern pattern)
                return pattern.Current.Value;
        }
        catch { /* fall through */ }
        if (EditStyle(element) != null)
            return Win32.GetEditText(
                new IntPtr(element.Current.NativeWindowHandle));
        return null;
    }

    private string ClearField(AutomationElement? control)
    {
        if (control != null && !IsTextField(control))
            return $"Warning: did not clear: the focused element is {Describe(control)}," +
                   " not a text field. The text was typed there; check where it landed.";
        string[] keys;
        string how;
        if (control != null && IsMultiline(control))
        {
            keys = new[] { "{Ctrl}{Home}", "{Ctrl}{Shift}{End}", "{Back}" };
            how = "Ctrl+Home, Ctrl+Shift+End, Backspace";
        }
        else
        {
            keys = new[] { "{Home}", "{Shift}{End}", "{Back}" };
            how = "Home, Shift+End, Backspace";
        }
        foreach (var key in keys)
        {
            Checkpoint();
            Win32.SendKeys(key, intervalMs: 10, waitMs: 50);
        }
        if (control == null)
            return $"Cleared with {how} (focused element unknown).";
        var remaining = ReadValue(control);
        if (!string.IsNullOrEmpty(remaining))
        {
            try
            {
                if (control.TryGetCurrentPattern(
                        ValuePattern.Pattern, out var patternObj) &&
                    patternObj is ValuePattern pattern &&
                    !pattern.Current.IsReadOnly)
                {
                    Checkpoint();
                    pattern.SetValue("");
                    Thread.Sleep(50);
                    remaining = ReadValue(control);
                    how += ", then UIA ValuePattern";
                }
            }
            catch { /* keep the warning below */ }
        }
        if (!string.IsNullOrEmpty(remaining))
            return $"Warning: {Describe(control)} still held text after clearing ({how}).";
        return $"Cleared {Describe(control)} with {how}.";
    }

    private static bool ImeCompositionPending(AutomationElement? control)
    {
        if (control == null) return false;
        try
        {
            // TextEditPattern (10032) has no managed wrapper in every
            // runtime; reach it by id + reflection, best-effort.
            var pattern = AutomationPattern.LookupById(10032);
            if (pattern == null ||
                !control.TryGetCurrentPattern(pattern, out var patternObj) ||
                patternObj == null)
                return false;
            var method = patternObj.GetType().GetMethod("GetActiveComposition");
            return method?.Invoke(patternObj, null) != null;
        }
        catch { return false; }
    }

    private static string LettersAndDigits(string text) =>
        new(text.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    private (string Note, bool Landed) ReadBack(
        AutomationElement? control, string text, bool clear,
        bool hasControlChars)
    {
        var now = FocusedControl();
        if (control == null)
        {
            control = now;
            if (control == null) return ("", true);
        }
        else if (now != null)
        {
            bool moved;
            try { moved = !Automation.Compare(control, now); }
            catch { moved = false; }
            if (moved)
                return ($"Warning: focus moved to {Describe(now)} while typing;" +
                        " some keystrokes may have gone there.", true);
        }
        if (IsPassword(control) || !clear && IsMultiline(control))
            return ("", true);
        var value = ReadValue(control);
        if (value == null)
        {
            if (clear || IsTextField(control)) return ("", true);
            return ($"Could not read the text back: the focused element is {Describe(control)}.",
                true);
        }
        const int limit = 200;
        var shown = value.Length <= limit ? value : value[..limit] + "…";
        if (hasControlChars)
            return ($"Field reads back '{shown}'.", true);
        var wanted = LettersAndDigits(text);
        var landed = wanted.Length > 0
            ? LettersAndDigits(value).Contains(wanted)
            : value.Contains(text, StringComparison.OrdinalIgnoreCase);
        if (!landed)
        {
            var note = $"The typed text did not arrive: the field reads back '{shown}'.";
            if (ImeCompositionPending(control))
                note += " An IME composition may be pending: the keys went to the IME's" +
                        " candidate window, not the field. Switch the IME to English mode," +
                        " or type 20 or more characters, then try again.";
            return (note, false);
        }
        if (clear && value != text)
            return ($"Warning: the field reads back '{shown}', not the typed text.",
                true);
        return ($"Field reads back '{shown}'.", true);
    }

    private void PasteText(string text)
    {
        Checkpoint();
        List<(uint Format, byte[] Data)>? prior = null;
        try { prior = Win32.GetClipboardSnapshot(); }
        catch { /* restore is best-effort */ }
        Win32.SetClipboardText(text);
        Thread.Sleep(50);
        try
        {
            Checkpoint();
            Win32.SendKeys("{Ctrl}v", intervalMs: 10, waitMs: 50);
        }
        finally
        {
            if (prior != null)
            {
                try
                {
                    if (Win32.GetClipboardText() == text)
                        Win32.SetClipboardSnapshot(prior);
                }
                catch { /* best effort */ }
            }
        }
    }

    private string TypeInternal(
        int x, int y, string text, string caretPosition, bool clear,
        bool pressEnter)
    {
        Checkpoint();
        Win32.ValidateScreenPoint(x, y);
        Win32.RefuseIfBlocked(x, y);
        Win32.ClickOnce(x, y, "left");
        if (caretPosition is "start" or "end")
        {
            var key = caretPosition == "start" ? "{Home}" : "{End}";
            var field = FocusedElementAt(x, y);
            if (field != null && IsMultiline(field)) key = "{Ctrl}" + key;
            Checkpoint();
            Win32.SendKeys(key, intervalMs: 10, waitMs: 50);
        }
        var notes = new List<string>();
        AutomationElement? target = null;
        if (clear)
        {
            target = FocusedControl();
            notes.Add(ClearField(target));
        }
        var hasControlChars = text.Any(c => c is '\n' or '\t' or '{' or '}');
        if (text.Length >= 20 && !hasControlChars)
        {
            PasteText(text);
        }
        else
        {
            foreach (var ch in text)
            {
                Checkpoint();
                Win32.SendKeys(Win32.EscapeTextForSendKeys(ch.ToString()),
                    intervalMs: 40, waitMs: 0);
            }
        }
        if (clear || text.Length > 0)
        {
            var (note, landed) = ReadBack(target, text, clear, hasControlChars);
            notes.Add(note);
            if (!landed)
            {
                if (pressEnter) notes.Add("Enter was not pressed.");
                throw new InvalidOperationException(
                    string.Join(" ", notes.Where(n => n.Length > 0)));
            }
        }
        if (pressEnter)
        {
            Checkpoint();
            Win32.SendKeys("{Enter}", intervalMs: 10, waitMs: 0);
        }
        return string.Join(" ", notes.Where(n => n.Length > 0));
    }

    public ToolResult Type(JsonObject a)
    {
        var text = Args.ReqStr(a, "text");
        var clear = Args.BoolOr(a, "clear", false);
        var pressEnter = Args.BoolOr(a, "press_enter", false);
        var caret = Args.StrOr(a, "caret_position", "idle") ?? "idle";
        if (caret is not ("start" or "idle" or "end"))
            throw new ArgumentException(
                "caret_position must be one of: start, idle, end");
        RequireLocOrLabel(a);
        var (x, y) = ResolveTarget(a);
        var note = TypeInternal(x, y, text, caret, clear, pressEnter);
        var result = $"Typed {text} at ({x},{y}).";
        return ToolResult.Text(note.Length > 0 ? $"{result} {note}" : result);
    }

    // ---- Scroll / Move / Shortcut ----

    private void MoveInternal(int x, int y)
    {
        Win32.ValidateScreenPoint(x, y);
        Checkpoint();
        var (cx, cy) = Win32.CursorPos();
        var steps = Math.Max(1,
            Math.Min(80, Math.Max(Math.Abs(x - cx), Math.Abs(y - cy)) / 20));
        for (var step = 1; step <= steps; step++)
        {
            Checkpoint();
            Win32.SetCursorPosOrThrow(
                cx + FloorDiv((x - cx) * step, steps),
                cy + FloorDiv((y - cy) * step, steps));
            Thread.Sleep(3);
        }
    }

    private static int FloorDiv(int a, int b)
    {
        var q = a / b;
        if (a % b != 0 && (a < 0) != (b < 0)) q--;
        return q;
    }

    public ToolResult Scroll(JsonObject a)
    {
        var type = Args.StrOr(a, "type", "vertical") ?? "vertical";
        var direction = Args.StrOr(a, "direction", "down") ?? "down";
        var wheelTimes = Args.IntOr(a, "wheel_times", 1);
        (int X, int Y)? loc = null;
        if (LabelArg(a) is { } label) loc = SnapshotState.Resolve(label);
        else if (Has(a, "loc")) loc = Args.Loc(a, "loc");
        Checkpoint();
        var directions = new Dictionary<string, string[]>
        {
            ["vertical"] = new[] { "up", "down" },
            ["horizontal"] = new[] { "left", "right" },
        };
        if (!directions.TryGetValue(type, out var valid))
            throw new ArgumentException(
                "Invalid type. Use \"horizontal\" or \"vertical\".");
        if (!valid.Contains(direction))
            throw new ArgumentException(
                $"Invalid direction. Use \"{valid[0]}\" or \"{valid[1]}\".");
        if (wheelTimes < 1)
            throw new ArgumentException("wheel_times must be 1 or more");
        if (loc is { } point) MoveInternal(point.X, point.Y);
        if (type == "vertical")
        {
            for (var i = 0; i < wheelTimes; i++)
            {
                Checkpoint();
                Win32.WheelOnce(up: direction == "up");
            }
        }
        else
        {
            var pressed = false;
            try
            {
                InputLedger.PressKey(0x10); // VK_SHIFT
                pressed = true;
                Thread.Sleep(50);
                for (var i = 0; i < wheelTimes; i++)
                {
                    Checkpoint();
                    Win32.WheelOnce(up: direction == "left");
                }
            }
            finally
            {
                if (pressed) InputLedger.ReleaseKey(0x10);
            }
        }
        var where = loc is { } p
            ? $"({p.X},{p.Y})"
            : "the current mouse position";
        return ToolResult.Text(
            $"Scrolled {type} {direction} by {wheelTimes} wheel times at {where}.");
    }

    private static double? DurationArg(JsonObject a)
    {
        if (!Has(a, "duration")) return null;
        if (IsBoolNode(Args.Node(a, "duration")))
            throw new ArgumentException(
                "duration must be a finite number of seconds");
        double duration;
        try { duration = Args.DoubleOr(a, "duration", 0); }
        catch
        {
            throw new ArgumentException(
                "duration must be a finite number of seconds");
        }
        if (!double.IsFinite(duration))
            throw new ArgumentException(
                "duration must be a finite number of seconds");
        if (duration < 0 || duration > 10)
            throw new ArgumentException(
                "duration must be between 0 and 10 seconds");
        return duration;
    }

    public ToolResult Move(JsonObject a)
    {
        var drag = Args.BoolOr(a, "drag", false);
        RequireLocOrLabel(a);
        var (x, y) = ResolveTarget(a);
        (int X, int Y)? fromLoc = Has(a, "from_loc")
            ? Args.Loc(a, "from_loc")
            : null;
        var hasDuration = Has(a, "duration");
        if ((fromLoc != null || hasDuration) && !drag)
            throw new ArgumentException(
                "from_loc and duration require drag=True");
        if (!drag)
        {
            MoveInternal(x, y);
            return ToolResult.Text($"Moved the mouse pointer to ({x},{y}).");
        }
        var duration = DurationArg(a);
        if (fromLoc is { } from) Win32.ValidateScreenPoint(from.X, from.Y);
        Win32.ValidateScreenPoint(x, y);
        Checkpoint();
        var (cx, cy) = fromLoc ?? Win32.CursorPos();
        var pressed = false;
        try
        {
            Win32.SetCursorPosOrThrow(cx, cy);
            InputLedger.PressButton("left");
            pressed = true;
            Thread.Sleep(50);
            var steps = duration == null
                ? Math.Max(1, Math.Min(80,
                    Math.Max(Math.Abs(x - cx), Math.Abs(y - cy)) / 20))
                : Math.Max(1, Math.Min(200,
                    (int)Math.Ceiling(duration.Value / 0.01)));
            var interval = duration == null ? 0.01 : duration.Value / steps;
            for (var step = 1; step <= steps; step++)
            {
                Checkpoint();
                Win32.SetCursorPosOrThrow(
                    cx + (int)Math.Round((x - cx) * (double)step / steps),
                    cy + (int)Math.Round((y - cy) * (double)step / steps));
                if (interval > 0)
                    Thread.Sleep(TimeSpan.FromSeconds(interval));
            }
        }
        finally
        {
            if (pressed) InputLedger.ReleaseButton("left");
        }
        return ToolResult.Text(duration == null
            ? $"Dragged from ({cx},{cy}) to ({x},{y})."
            : $"Dragged from ({cx},{cy}) to ({x},{y}) over {duration.Value.ToString("F3", CultureInfo.InvariantCulture)} seconds.");
    }

    public ToolResult Shortcut(JsonObject a)
    {
        var shortcut = Args.ReqStr(a, "shortcut");
        _ = Win32.ShortcutVks(shortcut); // validate before any input
        Checkpoint();
        Win32.Shortcut(shortcut);
        return ToolResult.Text($"Pressed {shortcut}.");
    }

    // ---- MultiSelect / MultiEdit ----

    private static List<(int X, int Y)> ResolveLabelsForMulti(
        List<int> labels, string wrapPrefix)
    {
        if (!SnapshotState.HasState)
            throw new InvalidOperationException(
                "Desktop state is empty. Please call Snapshot first.");
        var result = new List<(int, int)>();
        foreach (var label in labels)
        {
            try { result.Add(SnapshotState.Resolve(label)); }
            catch
            {
                throw new InvalidOperationException(
                    $"{wrapPrefix}: Label {label} out of range");
            }
        }
        return result;
    }

    public ToolResult MultiSelect(JsonObject a)
    {
        if (!Has(a, "locs") && !Has(a, "labels"))
            throw new ArgumentException(
                "Either locs or labels must be provided.");
        var locItems = NodeArray(a, "locs");
        var points = new List<(int X, int Y)>();
        var rawPoints = new List<JsonNode?>();
        if (locItems != null) rawPoints.AddRange(locItems);
        if (Has(a, "labels"))
        {
            var labels = Args.IntList(a, "labels") ?? new List<int>();
            var resolved = ResolveLabelsForMulti(labels,
                $"Failed to resolve labels [{string.Join(", ", labels)}]");
            foreach (var (x, y) in resolved)
                rawPoints.Add(new JsonArray(x, y));
        }
        var pressCtrl = Args.BoolOr(a, "press_ctrl", true);
        Checkpoint();
        for (var i = 0; i < rawPoints.Count; i++)
            points.Add(PointFromNode(rawPoints[i], $"locs[{i}]"));
        foreach (var (x, y) in points) Win32.ValidateScreenPoint(x, y);
        var pressed = false;
        try
        {
            if (pressCtrl)
            {
                InputLedger.PressKey(0x11); // VK_CONTROL
                pressed = true;
                Thread.Sleep(50);
            }
            foreach (var (x, y) in points)
            {
                Checkpoint();
                Win32.ClickOnce(x, y, "left", waitMs: 0);
            }
        }
        finally
        {
            if (pressed) InputLedger.ReleaseKey(0x11);
        }
        var elements = string.Join("\n",
            points.Select(p => $"({p.X},{p.Y})"));
        return ToolResult.Text($"Multi-selected elements at:\n{elements}");
    }

    public ToolResult MultiEdit(JsonObject a)
    {
        if (!Has(a, "locs") && !Has(a, "labels"))
            throw new ArgumentException(
                "Either locs or labels must be provided.");
        var entries = new List<(int X, int Y, JsonNode? Text)>();
        var locItems = NodeArray(a, "locs");
        if (locItems != null)
        {
            foreach (var item in locItems)
            {
                if (item is not JsonArray arr || arr.Count != 3)
                    throw new ArgumentException(
                        $"Each loc item must be [x, y, text]. Invalid: {PyNodeRepr(item)}");
                var (x, y) = PointFromNode(
                    new JsonArray(arr[0]?.DeepClone(), arr[1]?.DeepClone()),
                    "loc");
                entries.Add((x, y, arr[2]));
            }
        }
        if (Has(a, "labels"))
        {
            if (!SnapshotState.HasState)
                throw new InvalidOperationException(
                    "Desktop state is empty. Please call Snapshot first.");
            var labelItems = NodeArray(a, "labels") ?? new JsonArray();
            var processed = new List<(int Label, JsonNode? Text)>();
            foreach (var item in labelItems)
            {
                if (item is not JsonArray arr || arr.Count != 2)
                    throw new ArgumentException(
                        $"Each label item must be [label, text]. Invalid: {PyNodeRepr(item)}");
                if (!TryLabelId(arr[0], out var labelId))
                    throw new ArgumentException(
                        $"Invalid label id in item: {PyNodeRepr(item)}");
                processed.Add((labelId, arr[1]));
            }
            var resolved = ResolveLabelsForMulti(
                processed.Select(p => p.Label).ToList(),
                "Failed to process labels");
            for (var i = 0; i < processed.Count; i++)
                entries.Add((resolved[i].X, resolved[i].Y, processed[i].Text));
        }

        // Validate every field before typing into any of them.
        var fields = new List<(int X, int Y, string Text)>();
        foreach (var (x, y, textNode) in entries)
        {
            if (textNode is not JsonValue value ||
                !value.TryGetValue<string>(out var text))
                throw new ArgumentException(
                    $"Text for the field at ({x},{y}) must be a string, not {PyNodeRepr(textNode)}");
            Win32.ValidateScreenPoint(x, y);
            Win32.RefuseIfBlocked(x, y);
            fields.Add((x, y, text));
        }
        var notes = new List<string>();
        foreach (var (x, y, text) in fields)
        {
            Checkpoint();
            var note = TypeInternal(x, y, text, "idle",
                clear: true, pressEnter: false);
            notes.Add(note.Replace("Warning:", $"Warning at ({x},{y}):"));
        }
        var elements = string.Join(", ",
            fields.Select(f => $"({f.X},{f.Y}) with text '{f.Text}'"));
        var warnings = notes.Where(n => n.StartsWith("Warning")).ToList();
        return ToolResult.Text(string.Join("\n",
            new[] { $"Multi-edited elements at: {elements}" }.Concat(warnings)));
    }

    private static bool TryLabelId(JsonNode? node, out int label)
    {
        label = 0;
        if (node is not JsonValue value) return false;
        if (value.TryGetValue<bool>(out var b)) { label = b ? 1 : 0; return true; }
        try { label = Args.ParseInt(node, "label"); return true; }
        catch (ArgumentException) { }
        if (value.TryGetValue<string>(out var s) &&
            int.TryParse(s.Trim(), out var parsed))
        {
            label = parsed;
            return true;
        }
        return false;
    }

    // ---- App ----

    private static (string Output, int Status) RunPowerShell(string command)
    {
        try
        {
            var shell = FindOnPath("pwsh.exe") ?? FindOnPath("pwsh") ??
                        Path.Combine(
                            Environment.GetEnvironmentVariable("SystemRoot") ??
                            @"C:\Windows",
                            @"System32\WindowsPowerShell\v1.0\powershell.exe");
            var utf8Command =
                "$OutputEncoding = [System.Text.Encoding]::UTF8; " +
                "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; " +
                command;
            var encoded = Convert.ToBase64String(
                Encoding.Unicode.GetBytes(utf8Command));
            var psi = new ProcessStartInfo
            {
                FileName = shell,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = Environment.GetFolderPath(
                    Environment.SpecialFolder.UserProfile),
            };
            psi.ArgumentList.Add("-NoProfile");
            if (Path.GetFileNameWithoutExtension(shell)
                    .Equals("powershell", StringComparison.OrdinalIgnoreCase))
            {
                psi.ArgumentList.Add("-OutputFormat");
                psi.ArgumentList.Add("Text");
            }
            psi.ArgumentList.Add("-EncodedCommand");
            psi.ArgumentList.Add(encoded);
            psi.Environment["NO_COLOR"] = "1";
            using var process = Process.Start(psi)!;
            process.StandardInput.Close();
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(10000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return ("Command execution timed out after 10.0s " +
                        "(timeout limit: 10s). No output was collected " +
                        "before the timeout.", -1);
            }
            var stdout = stdoutTask.GetAwaiter().GetResult();
            var stderr = stderrTask.GetAwaiter().GetResult();
            return (stdout.Length > 0 ? stdout : stderr, process.ExitCode);
        }
        catch (Exception ex)
        {
            return ($"Command execution failed: {ex.GetType().Name}: {ex.Message}",
                1);
        }
    }

    private static string? FindOnPath(string name)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(';'))
        {
            if (dir.Length == 0) continue;
            var candidate = Path.Combine(dir, name);
            if (File.Exists(candidate)) return candidate;
            if (!name.EndsWith(".exe") && File.Exists(candidate + ".exe"))
                return candidate + ".exe";
        }
        return null;
    }

    private static List<Dictionary<string, string>> ParseCsv(string text)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else inQuotes = false;
                }
                else field.Append(ch);
            }
            else if (ch == '"') inQuotes = true;
            else if (ch == ',')
            {
                row.Add(field.ToString());
                field.Clear();
            }
            else if (ch is '\n' or '\r')
            {
                if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                    i++;
                row.Add(field.ToString());
                field.Clear();
                rows.Add(row);
                row = new List<string>();
            }
            else field.Append(ch);
        }
        if (field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString());
            rows.Add(row);
        }
        if (rows.Count == 0) return new List<Dictionary<string, string>>();
        var headers = rows[0];
        return rows.Skip(1)
            .Where(r => r.Any(c => c.Length > 0))
            .Select(r => headers
                .Select((h, i) => (h, i < r.Count ? r[i] : ""))
                .ToDictionary(t => t.h, t => t.Item2))
            .ToList();
    }

    private static Dictionary<string, string> AppsFromStartMenu()
    {
        var apps = new Dictionary<string, string>();
        var (output, status) = RunPowerShell(
            "Get-StartApps | ConvertTo-Csv -NoTypeInformation");
        if (status == 0 && output.Trim().Length > 0)
        {
            try
            {
                foreach (var row in ParseCsv(output.Trim()))
                {
                    var name = row.GetValueOrDefault("Name", "");
                    var appId = row.GetValueOrDefault("AppID", "");
                    if (name.Length > 0 && appId.Length > 0)
                        apps[name.ToLowerInvariant()] = appId;
                }
            }
            catch { /* fall through to shortcut scan */ }
        }
        if (apps.Count == 0)
        {
            var bases = new[]
            {
                Path.Combine(
                    Environment.GetEnvironmentVariable("PROGRAMDATA") ??
                    @"C:\ProgramData",
                    @"Microsoft\Windows\Start Menu\Programs"),
                Path.Combine(
                    Environment.GetEnvironmentVariable("APPDATA") ?? "",
                    @"Microsoft\Windows\Start Menu\Programs"),
            };
            foreach (var basePath in bases)
            {
                if (!Directory.Exists(basePath)) continue;
                foreach (var lnk in Directory.EnumerateFiles(
                             basePath, "*.lnk", SearchOption.AllDirectories))
                {
                    var name = Path.GetFileNameWithoutExtension(lnk)
                        .ToLowerInvariant();
                    if (name.Length > 0) apps.TryAdd(name, lnk);
                }
            }
        }
        var (folderOutput, folderStatus) = RunPowerShell(
            "(New-Object -ComObject Shell.Application)." +
            "NameSpace('shell:::{4234d49b-0245-4df3-b780-3893943456e1}').Items() " +
            "| Select-Object Name,@{n='AppID';e={$_.Path}} | " +
            "ConvertTo-Csv -NoTypeInformation");
        if (folderStatus == 0 && folderOutput.Trim().Length > 0)
        {
            try
            {
                foreach (var row in ParseCsv(folderOutput.Trim()))
                {
                    var name = row.GetValueOrDefault("Name", "");
                    var appId = row.GetValueOrDefault("AppID", "");
                    if (name.Length > 0 && appId.Length > 0)
                        apps.TryAdd(name.ToLowerInvariant(), appId);
                }
            }
            catch { /* localized names are best-effort */ }
        }
        return apps;
    }

    private static bool CheckAppExists(string appId)
    {
        var command =
            "$folder = (New-Object -ComObject Shell.Application)." +
            "NameSpace('shell:AppsFolder'); " +
            $"if ($folder) {{ [bool]$folder.ParseName({Win32.PsQuote(appId)}) }} " +
            "else { $false }";
        var (response, status) = RunPowerShell(command);
        return status == 0 &&
               response.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
    }

    private static (string Response, int Status, int Pid) LaunchApp(string name)
    {
        var apps = AppsFromStartMenu();
        var matched = Win32.FuzzyExtractOne(name, apps.Keys, 70);
        if (matched == null)
            return ($"{Win32.TitleCase(name)} not found in start menu.", 1, 0);
        var appId = apps[matched.Value.Name];
        var pid = 0;
        string response;
        int status;
        if (File.Exists(appId) || appId.Contains('\\'))
        {
            var exePath = Win32.ResolveKnownFolderGuidPath(appId);
            (response, status) = RunPowerShell(
                $"Start-Process {Win32.PsQuote(exePath)} -PassThru | " +
                "Select-Object -ExpandProperty Id");
            if (status == 0 &&
                int.TryParse(response.Trim(), out var parsedPid))
                pid = parsedPid;
        }
        else
        {
            if (!CheckAppExists(appId))
                return ($"Invalid app identifier: {appId}", 1, 0);
            (response, status) = RunPowerShell(
                $"Start-Process {Win32.PsQuote($@"shell:AppsFolder\{appId}")}");
        }
        return (response, status, pid);
    }

    private static (UiTree.WindowEntry? Window, string Error) FindWindowByName(
        string name)
    {
        var (windows, _) = UiTree.GetWindows();
        if (windows.Count == 0)
            return (null, "No windows found on the desktop.");
        var byName = new Dictionary<string, UiTree.WindowEntry>();
        foreach (var window in windows) byName[window.Name] = window;
        var matched = Win32.FuzzyExtractOne(name, byName.Keys, 70);
        if (matched == null)
            return (null, $"Application {Win32.TitleCase(name)} not found.");
        return (byName[matched.Value.Name], "");
    }

    private static bool WaitUntilForeground(long handle, double timeout = 1.0)
    {
        var targetPid = Win32.WindowPid(new IntPtr(handle));
        var deadline = DateTime.UtcNow.AddSeconds(timeout);
        while (true)
        {
            var foreground = Win32.GetForegroundWindow();
            if (foreground.ToInt64() == handle) return true;
            if (foreground != IntPtr.Zero && targetPid != 0 &&
                Win32.WindowPid(foreground) == targetPid)
                return true;
            if (DateTime.UtcNow >= deadline) return false;
            Thread.Sleep(50);
        }
    }

    private static long? WaitForWindow(
        Func<UiTree.WindowEntry, bool> predicate, double seconds = 10)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            var (windows, _) = UiTree.GetWindows();
            var found = windows.FirstOrDefault(predicate);
            if (found != null) return found.Handle;
            // Also accept any visible top-level window of the process,
            // even one the window list filters out.
            long? handle = null;
            Win32.EnumWindows((hwnd, _) =>
            {
                if (Win32.IsWindowVisible(hwnd))
                {
                    var entry = new UiTree.WindowEntry(
                        Win32.WindowTitle(hwnd), 0, "", 0, 0,
                        hwnd.ToInt64(), Win32.WindowPid(hwnd), false,
                        Rectangle.Empty);
                    if (predicate(entry))
                    {
                        handle = hwnd.ToInt64();
                        return false;
                    }
                }
                return true;
            }, IntPtr.Zero);
            if (handle != null) return handle;
            if (DateTime.UtcNow >= deadline) return null;
            Thread.Sleep(100);
        }
    }

    public ToolResult App(JsonObject a)
    {
        var mode = Args.StrOr(a, "mode", "launch") ?? "launch";
        if (mode is not ("launch" or "launch_executable" or "resize" or "switch"))
            throw new ArgumentException(
                "mode must be one of: launch, launch_executable, resize, switch");
        if (mode != "launch_executable" &&
            (Has(a, "executable") || Has(a, "args") || Has(a, "cwd")))
            throw new ArgumentException(
                "executable, args, and cwd require mode=\"launch_executable\"");

        if (mode == "launch_executable")
            return LaunchExecutable(a);

        var windowLoc = IntPairArg(a, "window_loc");
        var windowSize = IntPairArg(a, "window_size");
        var name = Args.Str(a, "name");
        switch (mode)
        {
            case "launch":
            {
                if (name == null)
                    throw new ArgumentException(
                        "name is required for mode=\"launch\"");
                var (response, status, pid) = LaunchApp(name);
                if (status != 0) return ToolResult.Text(response);
                long? window = null;
                if (pid > 0)
                    window = WaitForWindow(w => w.Pid == pid);
                window ??= WaitForWindow(w => w.Name.Contains(
                    name, StringComparison.OrdinalIgnoreCase));
                if (window == null)
                    return ToolResult.Text(
                        $"Launching {Win32.TitleCase(name)} sent, but window not detected yet.");
                if (!WaitUntilForeground(window.Value))
                    return ToolResult.Text(
                        $"{Win32.TitleCase(name)} launched, but its window is not in the foreground. " +
                        $"Use App(mode=\"switch\", name=\"{name}\") before typing or clicking.");
                return ToolResult.Text($"{Win32.TitleCase(name)} launched.");
            }
            case "resize":
                return ToolResult.Text(ResizeApp(name, windowSize, windowLoc));
            case "switch":
            {
                if (name == null)
                    throw new ArgumentException(
                        "name is required for mode=\"switch\"");
                var (response, status) = SwitchApp(name);
                if (status != 0) throw new ArgumentException(response);
                return ToolResult.Text(response);
            }
            default:
                throw new ArgumentException($"unknown App mode: {mode}");
        }
    }

    private static (int X, int Y)? IntPairArg(JsonObject a, string key)
    {
        if (!Has(a, key)) return null;
        var values = Args.IntList(a, key);
        if (values == null || values.Count != 2)
            throw new ArgumentException(
                $"{key} must be a list of exactly 2 integers [x, y]");
        return (values[0], values[1]);
    }

    private static string ExpandUser(string path)
    {
        if (path == "~" || path.StartsWith("~/") || path.StartsWith("~\\"))
        {
            var home = Environment.GetFolderPath(
                Environment.SpecialFolder.UserProfile);
            return path.Length == 1 ? home : Path.Combine(home, path[2..]);
        }
        return path;
    }

    private ToolResult LaunchExecutable(JsonObject a)
    {
        var executable = Args.Str(a, "executable");
        if (executable == null)
            throw new ArgumentException(
                "executable is required for mode=\"launch_executable\"");
        if (Has(a, "name") || Has(a, "window_loc") || Has(a, "window_size"))
            throw new ArgumentException(
                "name, window_loc, and window_size are not supported for " +
                "mode=\"launch_executable\"");
        var resolvedExecutable = Path.GetFullPath(ExpandUser(executable));
        if (!File.Exists(resolvedExecutable))
            throw new ArgumentException(
                $"Executable does not exist: {resolvedExecutable}");
        string? resolvedCwd = null;
        if (Args.Str(a, "cwd") is { } cwd)
        {
            resolvedCwd = Path.GetFullPath(ExpandUser(cwd));
            if (!Directory.Exists(resolvedCwd))
                throw new ArgumentException(
                    $"Working directory does not exist: {resolvedCwd}");
        }
        var args = new List<string>();
        if (Has(a, "args"))
        {
            var node = Args.Node(a, "args");
            if (node is JsonValue value &&
                value.TryGetValue<string>(out var text))
            {
                try { node = JsonNode.Parse(text); }
                catch
                {
                    throw new ArgumentException(
                        "args must be a list of strings");
                }
            }
            if (node is not JsonArray arr ||
                arr.Any(item => item is not JsonValue v ||
                                !v.TryGetValue<string>(out _)))
                throw new ArgumentException("args must be a list of strings");
            args = arr.Select(item => item!.GetValue<string>()).ToList();
        }
        var psi = new ProcessStartInfo
        {
            FileName = resolvedExecutable,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        if (resolvedCwd != null) psi.WorkingDirectory = resolvedCwd;
        var process = Process.Start(psi)!;
        process.StandardInput.Close();
        process.OutputDataReceived += (_, _) => { };
        process.ErrorDataReceived += (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        var result = new JsonObject
        {
            ["pid"] = process.Id,
            ["executable"] = resolvedExecutable,
            ["args"] = new JsonArray(
                args.Select(arg => (JsonNode)JsonValue.Create(arg)).ToArray()),
            ["cwd"] = resolvedCwd == null
                ? null
                : JsonValue.Create(resolvedCwd),
        };
        return ToolResult.Text(result.ToJsonString(
            new JsonSerializerOptions { WriteIndented = true }));
    }

    private static string ResizeApp(
        string? name, (int X, int Y)? size, (int X, int Y)? loc)
    {
        UiTree.WindowEntry? target;
        if (name != null)
        {
            var (window, error) = FindWindowByName(name);
            if (window == null) return error;
            target = window;
        }
        else
        {
            target = UiTree.GetActiveWindow();
            if (target == null) return "No active window found";
        }
        if (target.Status == "Minimized")
            return $"{target.Name} is minimized";
        if (target.Status == "Maximized")
            return $"{target.Name} is maximized";
        var (x, y) = loc ?? (target.Bounds.Left, target.Bounds.Top);
        var (width, height) = size ?? (target.Bounds.Width, target.Bounds.Height);
        Win32.MoveWindow(new IntPtr(target.Handle), x, y, width, height, true);
        return $"{target.Name} resized to {width}x{height} at {x},{y}.";
    }

    private static (string Response, int Status) SwitchApp(string name)
    {
        try
        {
            var (window, error) = FindWindowByName(name);
            if (window == null) return (error, 1);
            var wasMinimized = Win32.IsIconic(new IntPtr(window.Handle));
            Win32.BringWindowToTopEx(new IntPtr(window.Handle));
            var deadline = DateTime.UtcNow.AddSeconds(1);
            while (Win32.GetForegroundWindow().ToInt64() != window.Handle)
            {
                if (DateTime.UtcNow >= deadline)
                    return ($"Failed to bring {window.Name} to the foreground " +
                            "within 1 second.", 1);
                Thread.Sleep(50);
            }
            return wasMinimized
                ? ($"Restored {Win32.TitleCase(window.Name)} from minimized " +
                   "and switched to it.", 0)
                : ($"Switched to {Win32.TitleCase(window.Name)} window.", 0);
        }
        catch (Exception ex)
        {
            return ($"Error switching app: {ex.Message}", 1);
        }
    }

    // ---- Snapshot / Screenshot ----

    private static List<int>? ParseDisplaySelection(JsonObject a)
    {
        if (!Has(a, "display")) return null;
        var node = Args.Node(a, "display");
        if (node is JsonValue value && value.TryGetValue<string>(out var text) &&
            text.Length == 0)
            return null;
        List<int> values;
        if (node is JsonValue single &&
            (single.TryGetValue<long>(out _) ||
             single.TryGetValue<double>(out _)))
        {
            values = new List<int> { Args.IntOr(a, "display", 0) };
        }
        else
        {
            values = Args.IntList(a, "display") ??
                     throw new ArgumentException(
                         "display must be a JSON array of zero-based active " +
                         "display indices, for example [0] or [0,1]");
        }
        var unique = new List<int>();
        foreach (var index in values)
        {
            if (index < 0)
                throw new ArgumentException(
                    "display must contain only zero-based active display indices");
            if (!unique.Contains(index)) unique.Add(index);
        }
        return unique.Count == 0 ? null : unique;
    }

    private static Rectangle? ParseRegion(JsonObject a)
    {
        if (!Has(a, "region")) return null;
        var node = Args.Node(a, "region");
        if (node is JsonValue value && value.TryGetValue<string>(out var text) &&
            text.Length == 0)
            return null;
        var values = Args.IntList(a, "region");
        if (values == null || values.Count != 4)
            throw new ArgumentException(
                "region must be a JSON array of 4 integers " +
                "[left, top, right, bottom]");
        var (left, top, right, bottom) =
            (values[0], values[1], values[2], values[3]);
        if (right <= left || bottom <= top)
            throw new ArgumentException(
                "region must satisfy right > left and bottom > top");
        var candidate = Rectangle.FromLTRB(left, top, right, bottom);
        var screen = Win32.VirtualScreenRect();
        var overlap = Rectangle.Intersect(candidate, screen);
        if (overlap.Width <= 0 || overlap.Height <= 0)
            throw new ArgumentException(
                $"region [{left}, {top}, {right}, {bottom}] does not overlap " +
                $"the virtual screen bounds ({screen.Left},{screen.Top}," +
                $"{screen.Right},{screen.Bottom})");
        return candidate;
    }

    private static Rectangle DisplayUnion(
        List<int> indices, List<DisplayRect> displays)
    {
        if (displays.Count == 0)
            throw new ArgumentException("No displays detected");
        var byIndex = displays.ToDictionary(d => d.Index);
        var invalid = indices.Where(i => !byIndex.ContainsKey(i)).ToList();
        if (invalid.Count > 0)
            throw new ArgumentException(
                $"Invalid display index {invalid[0]}. Available displays: " +
                string.Join(",", displays.Select(d => d.Index)));
        var selected = indices.Select(i => byIndex[i]).ToList();
        return Rectangle.FromLTRB(
            selected.Min(d => d.Left), selected.Min(d => d.Top),
            selected.Max(d => d.Right), selected.Max(d => d.Bottom));
    }

    private static string Tabulate(
        string[] headers, List<string[]> rows)
    {
        var widths = headers.Select((h, i) =>
            Math.Max(h.Length,
                rows.Count == 0 ? 0 : rows.Max(r => r[i].Length))).ToArray();
        var lines = new List<string>
        {
            string.Join("  ",
                headers.Select((h, i) => h.PadRight(widths[i]))).TrimEnd(),
            string.Join("  ",
                widths.Select(w => new string('-', w))).TrimEnd(),
        };
        foreach (var row in rows)
            lines.Add(string.Join("  ",
                row.Select((cell, i) => cell.PadRight(widths[i]))).TrimEnd());
        return string.Join("\n", lines);
    }

    private static string WindowsTable(List<UiTree.WindowEntry> windows) =>
        windows.Count == 0
            ? "No windows found"
            : Tabulate(
                new[] { "Name", "Depth", "Status", "Width", "Height", "Handle" },
                windows.Select(w => new[]
                {
                    w.Name, w.Depth.ToString(), w.Status,
                    w.Width.ToString(), w.Height.ToString(),
                    w.Handle.ToString(),
                }).ToList());

    private static string ActiveWindowTable(UiTree.WindowEntry? window) =>
        window == null
            ? "No active window found"
            : Tabulate(
                new[] { "Name", "Depth", "Status", "Width", "Height", "Handle" },
                new List<string[]>
                {
                    new[]
                    {
                        window.Name, window.Depth.ToString(), window.Status,
                        window.Width.ToString(), window.Height.ToString(),
                        window.Handle.ToString(),
                    },
                });

    private static string PyFloat(double value)
    {
        var rounded = Math.Round(value, 6);
        return rounded == Math.Truncate(rounded)
            ? rounded.ToString("0.0", CultureInfo.InvariantCulture)
            : rounded.ToString("0.######", CultureInfo.InvariantCulture);
    }

    private sealed class CaptureResult
    {
        public string Metadata = "";
        public string ActiveDesktop = "";
        public string AllDesktops = "";
        public string Windows = "";
        public string ActiveWindow = "";
        public string SemanticTree = "";
        public byte[]? ScreenshotBytes;
        public bool UseUiTree;
    }

    private CaptureResult CaptureDesktopState(
        bool useVision, bool useDom, bool useAnnotation, bool useUiTree,
        (int Columns, int Rows)? grid, List<int>? displayIndices,
        Rectangle? region, bool includeUiDetails, string? uiDetailNote,
        string? savedPathPlaceholder = null)
    {
        if (useDom && !useUiTree)
            throw new ArgumentException("use_dom=True requires use_ui_tree=True");
        var displays = DisplayInfo.Displays();
        var captureRect = region ??
                          (displayIndices != null
                              ? DisplayUnion(displayIndices, displays)
                              : null);
        var capture = UiTree.Capture(useDom, useUiTree, captureRect);
        var (currentDesktop, allDesktops) = Win32.VirtualDesktops();

        byte[]? screenshotBytes = null;
        (int Width, int Height)? originalSize = null;
        double? appliedScale = null;
        string? backend = null;
        if (useVision)
        {
            var (bitmap, usedBackend) =
                Screenshotter.CaptureBitmap(captureRect);
            backend = usedBackend;
            Bitmap image = bitmap;
            if (useAnnotation)
            {
                image = Screenshotter.Annotate(bitmap,
                    capture.Tree.Interactive, capture.Cursor, grid,
                    captureRect);
                bitmap.Dispose();
            }
            else if (grid is { } gridLines)
            {
                Screenshotter.DrawGridLines(image, gridLines);
            }
            var (scaled, scale, original) = Screenshotter.ApplyScale(image);
            using (scaled) screenshotBytes = Screenshotter.ToPng(scaled);
            appliedScale = scale;
            originalSize = original;
        }

        if (useUiTree)
        {
            SnapshotState.SetLabels(capture.Tree.Interactive
                .Concat(capture.Tree.Scrollable)
                .Select(node => node.Center)
                .ToList());
        }

        const string windowsNotListed =
            "Not listed: Screenshot skips window enumeration. " +
            "Call Snapshot for windows.";
        const string uiTreeNotListed =
            "Not listed: use_ui_tree=False skips the UI tree. " +
            "Call Snapshot with use_ui_tree=True for elements.";
        var semanticTree = useUiTree
            ? UiTree.SemanticTreeToString(capture.Tree)
            : uiTreeNotListed;
        var windows = useUiTree ? WindowsTable(capture.Windows) : windowsNotListed;
        var activeWindow = useUiTree
            ? ActiveWindowTable(capture.ActiveWindow)
            : windowsNotListed;

        var metadata = new StringBuilder();
        metadata.Append("Cursor Position: ");
        metadata.Append(capture.Cursor is { } cursor
            ? $"({cursor.X}, {cursor.Y})"
            : "None");
        metadata.Append('\n');
        if (originalSize is { } orig)
        {
            var scale = appliedScale ?? 1.0;
            var (originX, originY) = captureRect is { } rect
                ? (rect.Left, rect.Top)
                : displays.Count == 0
                    ? (0, 0)
                    : (displays.Min(d => d.Left), displays.Min(d => d.Top));
            if (scale < 1.0)
            {
                var coordScale = Math.Round(1.0 / scale, 6);
                var addOrigin = (originX, originY) != (0, 0)
                    ? $", then add ({originX},{originY}), the screen coordinate " +
                      "of image pixel (0, 0),"
                    : "";
                metadata.Append(
                    $"Screenshot Original Size: ({orig.Width},{orig.Height})\n");
                metadata.Append(
                    $"Screenshot Coordinate Scale: {PyFloat(coordScale)} " +
                    "— image pixels are downscaled; multiply every image pixel " +
                    $"coordinate by {PyFloat(coordScale)}{addOrigin} before passing " +
                    "to Click, Move, Scroll, or any loc= argument " +
                    $"(e.g. image pixel (200, 150) → screen coordinate " +
                    $"({originX + (int)Math.Round(200 * coordScale)}, " +
                    $"{originY + (int)Math.Round(150 * coordScale)}))\n");
            }
            else
            {
                metadata.Append(
                    $"Screenshot Size: ({orig.Width},{orig.Height})\n");
                if ((originX, originY) != (0, 0))
                    metadata.Append(
                        $"Screenshot Origin: ({originX},{originY}) — image pixel " +
                        $"(0, 0) is screen coordinate ({originX},{originY}); " +
                        $"add ({originX},{originY}) to every image pixel coordinate " +
                        "before passing to Click, Move, Scroll, or any loc= argument " +
                        $"(e.g. image pixel (200, 150) → screen coordinate " +
                        $"({originX + 200}, {originY + 150}))\n");
            }
        }
        if (displays.Count > 0)
        {
            metadata.Append("Visible Displays: ");
            metadata.Append(string.Join("; ", displays.Select(d =>
                $"{d.Index}:{d.Device} ({d.Left},{d.Top},{d.Right},{d.Bottom})" +
                (d.Primary ? " primary" : ""))));
            metadata.Append('\n');
        }
        if (displayIndices != null)
            metadata.Append(
                $"Selected Displays: {string.Join(",", displayIndices)}\n");
        if (captureRect is { } captureRegion)
        {
            metadata.Append(
                $"Screenshot Region: ({captureRegion.Left},{captureRegion.Top}," +
                $"{captureRegion.Right},{captureRegion.Bottom})\n");
            metadata.Append("Coordinate Space: Virtual desktop coordinates\n");
            if (includeUiDetails && useUiTree)
                metadata.Append(
                    "UI Tree Scope: Region-filtered. Windows and UI elements " +
                    "outside this region are omitted. Omit region and display " +
                    "to inspect the full desktop.\n");
        }
        if (backend != null)
            metadata.Append($"Screenshot Backend: {backend}\n");
        if (savedPathPlaceholder != null)
            metadata.Append($"Screenshot Saved To: {savedPathPlaceholder}\n");
        if (uiDetailNote != null)
            metadata.Append($"{uiDetailNote}\n");

        return new CaptureResult
        {
            Metadata = metadata.ToString(),
            ActiveDesktop = Win32.CleanSnapshotText(Tabulate(
                new[] { "Name" },
                new List<string[]> { new[] { currentDesktop } })),
            AllDesktops = Win32.CleanSnapshotText(Tabulate(
                new[] { "Name" },
                allDesktops.Select(name => new[] { name }).ToList())),
            Windows = Win32.RepairSurrogates(windows),
            ActiveWindow = Win32.RepairSurrogates(activeWindow),
            SemanticTree = Win32.CleanSnapshotText(semanticTree),
            ScreenshotBytes = screenshotBytes,
            UseUiTree = useUiTree,
        };
    }

    private static ToolResult BuildSnapshotResponse(
        CaptureResult capture, bool includeUiDetails, string? savedPath)
    {
        var metadata = capture.Metadata;
        if (savedPath != null)
        {
            // Saved-to line sits after the backend line, before any
            // UI-detail note; CaptureDesktopState cannot know it yet
            // (the file is written from the returned bytes), so splice
            // it in at the same position the Python builder puts it.
            var noteMarker = "UI Tree: Skipped";
            var noteIndex = metadata.IndexOf(noteMarker,
                StringComparison.Ordinal);
            var line = $"Screenshot Saved To: {savedPath}\n";
            metadata = noteIndex >= 0
                ? metadata[..noteIndex] + line + metadata[noteIndex..]
                : metadata + line;
        }
        var text = $"\n{metadata}\nActive Desktop:\n{capture.ActiveDesktop}\n\n" +
                   $"All Desktops:\n{capture.AllDesktops}\n\n" +
                   $"Focused Window:\n{capture.ActiveWindow}\n\n" +
                   $"Opened Windows:\n{capture.Windows}\n";
        if (includeUiDetails)
        {
            var tree = capture.SemanticTree.Length > 0
                ? capture.SemanticTree
                : "No elements found.";
            var split = tree.IndexOf("\n\n", StringComparison.Ordinal);
            var treePart = split >= 0 ? tree[..split] : tree;
            var notes = split >= 0 ? tree[(split + 2)..] : "";
            text += $"\n\nUI Tree:\n{treePart}";
            if (notes.Length > 0) text += $"\n\n{notes}";
        }
        var result = new ToolResult();
        result.Content.Add(ContentBlock.OfText(text));
        if (capture.ScreenshotBytes is { Length: > 0 } bytes)
            result.Content.Add(ContentBlock.OfImage(bytes));
        return result;
    }

    private static (int Columns, int Rows)? GridArg(JsonObject a)
    {
        var width = Has(a, "width_reference_line")
            ? Args.IntOr(a, "width_reference_line", 0)
            : 0;
        var height = Has(a, "height_reference_line")
            ? Args.IntOr(a, "height_reference_line", 0)
            : 0;
        return width != 0 && height != 0 ? (width, height) : null;
    }

    public ToolResult Snapshot(JsonObject a)
    {
        CaptureResult capture;
        string? savePath;
        try
        {
            savePath = Args.Str(a, "save_path");
            capture = CaptureDesktopState(
                useVision: Args.BoolOr(a, "use_vision", false) ||
                           !string.IsNullOrEmpty(savePath),
                useDom: Args.BoolOr(a, "use_dom", false),
                useAnnotation: Args.BoolOr(a, "use_annotation", true),
                useUiTree: Args.BoolOr(a, "use_ui_tree", true),
                grid: GridArg(a),
                displayIndices: ParseDisplaySelection(a),
                region: ParseRegion(a),
                includeUiDetails: true,
                uiDetailNote: null);
        }
        catch (Exception ex)
        {
            return ToolResult.Text(
                $"Error capturing desktop state: {ex.Message}. Please try again.");
        }
        string? savedPath = null;
        if (!string.IsNullOrEmpty(savePath))
        {
            try
            {
                savedPath = Screenshotter.SaveScreenshot(
                    capture.ScreenshotBytes, savePath);
            }
            catch (Exception ex)
            {
                return ToolResult.Text($"Error saving screenshot: {ex.Message}");
            }
        }
        return BuildSnapshotResponse(capture,
            includeUiDetails: true, savedPath);
    }

    public ToolResult Screenshot(JsonObject a)
    {
        var windowHwnd = Has(a, "window_hwnd") ? LongArgSafe(a, "window_hwnd") : null;
        var windowTitle = Args.Str(a, "window_title");
        var processName = Args.Str(a, "process_name");
        var pid = Has(a, "pid") ? LongArgSafe(a, "pid") : null;
        var hasSelector = Has(a, "window_hwnd") ||
                          !string.IsNullOrEmpty(windowTitle) ||
                          !string.IsNullOrEmpty(processName) ||
                          Has(a, "pid");
        if (hasSelector)
        {
            if (Has(a, "display") || Has(a, "region"))
                return ToolResult.Text(
                    "Error capturing screenshot: window capture cannot " +
                    "combine with display/region.");
            return ScreenshotWindow(a, windowHwnd, windowTitle, processName, pid);
        }
        CaptureResult capture;
        try
        {
            capture = CaptureDesktopState(
                useVision: true,
                useDom: false,
                useAnnotation: Args.BoolOr(a, "use_annotation", false),
                useUiTree: false,
                grid: GridArg(a),
                displayIndices: ParseDisplaySelection(a),
                region: ParseRegion(a),
                includeUiDetails: false,
                uiDetailNote:
                    "UI Tree: Skipped for fast screenshot-only capture. " +
                    "Call Snapshot when you need interactive or scrollable elements.");
        }
        catch (Exception ex)
        {
            return ToolResult.Text(
                $"Error capturing screenshot: {ex.Message}. Please try again.");
        }
        string? savedPath = null;
        var savePath = Args.Str(a, "save_path");
        if (!string.IsNullOrEmpty(savePath))
        {
            try
            {
                savedPath = Screenshotter.SaveScreenshot(
                    capture.ScreenshotBytes, savePath);
            }
            catch (Exception ex)
            {
                return ToolResult.Text($"Error saving screenshot: {ex.Message}");
            }
        }
        return BuildSnapshotResponse(capture,
            includeUiDetails: false, savedPath);
    }

    private static long? LongArgSafe(JsonObject a, string key)
    {
        try { return LongArg(a, key); }
        catch { return long.MinValue; }
    }

    private ToolResult ScreenshotWindow(
        JsonObject a, long? windowHwnd, string? windowTitle,
        string? processName, long? pid)
    {
        byte[] pngBytes;
        string metadata;
        try
        {
            if (windowHwnd == long.MinValue)
                throw new ArgumentException("window_hwnd must be an integer");
            if (pid == long.MinValue)
                throw new ArgumentException("pid must be an integer");
            var restoreMinimized =
                Args.BoolOr(a, "restore_minimized", false);
            var (image, info, restored) = WindowCapture.Capture(
                windowHwnd,
                string.IsNullOrEmpty(windowTitle) ? null : windowTitle,
                string.IsNullOrEmpty(processName) ? null : processName,
                pid, restoreMinimized);
            using (image)
            {
                var original = (image.Width, image.Height);
                var scale = Screenshotter.ScreenshotScale();
                if (Screenshotter.MaxImageSize() is { } cap)
                    scale = Math.Min(scale, Math.Min(
                        (double)cap.Width / image.Width,
                        Math.Min((double)cap.Height / image.Height, 1.0)));
                Bitmap final = image;
                if (scale < 1.0) final = Screenshotter.Resize(image, scale);
                try { pngBytes = Screenshotter.ToPng(final); }
                finally
                {
                    if (!ReferenceEquals(final, image)) final.Dispose();
                }
                metadata =
                    $"Window Capture: hwnd={info.Hwnd} pid={info.Pid} " +
                    $"process={WindowCapture.PyRepr(info.ProcessName)} " +
                    $"title={WindowCapture.PyRepr(info.Title)}\n" +
                    "Screenshot Backend: printwindow\n" +
                    $"Screenshot Original Size: {original.Width}x{original.Height}\n";
                if (scale < 1.0)
                    metadata += "Screenshot Coordinate Scale: " +
                                $"{PyFloat(Math.Round(1.0 / scale, 6))}\n";
                if (restored)
                    metadata += "Window was minimized and has been restored " +
                                "(restore_minimized=true); it stays restored.\n";
                metadata +=
                    "Note: this image is the window alone, captured even if " +
                    "other windows cover it. Image coordinates are " +
                    "window-relative, not screen coordinates.\n";
            }
        }
        catch (WindowCaptureError ex)
        {
            return ToolResult.Text($"Error capturing screenshot: {ex.Message}");
        }
        catch (Exception ex)
        {
            return ToolResult.Text(
                $"Error capturing screenshot: {ex.Message}. Please try again.");
        }
        var savePath = Args.Str(a, "save_path");
        if (!string.IsNullOrEmpty(savePath))
        {
            try
            {
                var savedPath = Screenshotter.SaveScreenshot(pngBytes, savePath);
                metadata += $"Screenshot Saved To: {savedPath}\n";
            }
            catch (Exception ex)
            {
                return ToolResult.Text($"Error saving screenshot: {ex.Message}");
            }
        }
        var result = new ToolResult();
        result.Content.Add(ContentBlock.OfText(metadata));
        result.Content.Add(ContentBlock.OfImage(pngBytes));
        return result;
    }
}

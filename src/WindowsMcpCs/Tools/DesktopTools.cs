using System.Diagnostics;
using System.Drawing;
using System.Text;
using System.Text.Json.Nodes;
using WindowsMcpCs.Desktop;
using WindowsMcpCs.Mcp;

namespace WindowsMcpCs.Tools;

internal sealed class DesktopTools
{
    private static (int X, int Y) Resolve(JsonObject a, string locKey = "loc",
        string labelKey = "label")
    {
        if (Args.Loc(a, locKey) is { } loc) return loc;
        var label = Args.Str(a, labelKey);
        if (!string.IsNullOrEmpty(label) && UiTree.FindLabel(label) is { } point)
            return point;
        throw new ArgumentException(
            $"need {locKey} coordinates or a {labelKey} that exists on screen");
    }

    public ToolResult App(JsonObject a)
    {
        var mode = Args.ReqStr(a, "mode");
        switch (mode)
        {
            case "launch":
            {
                var executable = Args.Str(a, "executable");
                var name = Args.Str(a, "name");
                var target = executable ?? name
                    ?? throw new ArgumentException("App launch needs name or executable");
                var psi = new ProcessStartInfo
                {
                    FileName = target,
                    UseShellExecute = true,
                    Arguments = Args.Str(a, "args") ?? "",
                };
                if (Args.Str(a, "cwd") is { } cwd) psi.WorkingDirectory = cwd;
                var proc = Process.Start(psi);
                return ToolResult.Text(
                    $"launched {target}" + (proc != null ? $" pid={proc.Id}" : ""));
            }
            case "switch":
            {
                var name = Args.ReqStr(a, "name");
                var win = Win32.VisibleWindows().FirstOrDefault(w =>
                    w.Title.Contains(name, StringComparison.OrdinalIgnoreCase) ||
                    ProcessName(w.Pid).Contains(name, StringComparison.OrdinalIgnoreCase));
                if (win == null) return ToolResult.Error($"window not found: {name}");
                if (Win32.IsIconic(win.Hwnd)) Win32.ShowWindow(win.Hwnd, Win32.SwRestore);
                Win32.SetForegroundWindow(win.Hwnd);
                return ToolResult.Text($"switched to '{win.Title}' hwnd={win.Hwnd}");
            }
            case "resize":
            {
                var name = Args.Str(a, "name");
                var win = name == null
                    ? Win32.VisibleWindows().FirstOrDefault(
                        w => w.Hwnd == Win32.GetForegroundWindow())
                    : Win32.VisibleWindows().FirstOrDefault(w =>
                        w.Title.Contains(name, StringComparison.OrdinalIgnoreCase));
                if (win == null) return ToolResult.Error("target window not found");
                var loc = Args.Loc(a, "window_loc") ??
                          (win.Bounds.Left, win.Bounds.Top);
                var size = Args.Loc(a, "window_size") ??
                           (win.Bounds.Right - win.Bounds.Left,
                            win.Bounds.Bottom - win.Bounds.Top);
                Win32.MoveWindow(win.Hwnd, loc.X, loc.Y, size.X, size.Y, true);
                return ToolResult.Text(
                    $"resized '{win.Title}' to ({loc.X},{loc.Y}) {size.X}x{size.Y}");
            }
            default:
                return ToolResult.Error($"unknown App mode: {mode}");
        }
    }

    private static string ProcessName(uint pid)
    {
        try { return Process.GetProcessById((int)pid).ProcessName; }
        catch { return ""; }
    }

    private static IntPtr? FindWindow(JsonObject a)
    {
        if (a["window_hwnd"] is JsonValue hv && hv.TryGetValue<double>(out var hwnd))
            return new IntPtr((long)hwnd);
        var title = Args.Str(a, "window_title");
        var process = Args.Str(a, "process_name");
        var pid = Args.Int(a, "pid", 0);
        var win = Win32.VisibleWindows().FirstOrDefault(w =>
            (title == null || w.Title.Contains(title, StringComparison.OrdinalIgnoreCase)) &&
            (process == null || ProcessName(w.Pid).Contains(
                process, StringComparison.OrdinalIgnoreCase)) &&
            (pid == 0 || w.Pid == pid) &&
            (title != null || process != null || pid != 0));
        return win?.Hwnd;
    }

    private static Rectangle? Region(JsonObject a)
    {
        if (a["region"] is not JsonArray arr || arr.Count < 4) return null;
        var v = arr.Select(n => (int)n!.GetValue<double>()).ToArray();
        return new Rectangle(v[0], v[1], v[2], v[3]);
    }

    public ToolResult Screenshot(JsonObject a)
    {
        var window = FindWindow(a);
        if (window is { } hwnd && Win32.IsIconic(hwnd))
        {
            if (!Args.Bool(a, "restore_minimized", true))
                return ToolResult.Error("window is minimized and restore_minimized=false");
            Win32.ShowWindow(hwnd, Win32.SwRestore);
            Thread.Sleep(300);
        }
        var display = a["display"] == null ? (int?)null : Args.Int(a, "display", 0);
        var (png, area) = Screenshotter.Capture(display, Region(a), window);
        if (Args.Str(a, "save_path") is { } save)
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(save));
            if (dir != null) Directory.CreateDirectory(dir);
            File.WriteAllBytes(save, png);
        }
        var result = new ToolResult();
        result.Content.Add(ContentBlock.OfText(
            $"screenshot {area.Width}x{area.Height} at ({area.X},{area.Y})"));
        result.Content.Add(ContentBlock.OfImage(png));
        return result;
    }

    public ToolResult Snapshot(JsonObject a)
    {
        var sb = new StringBuilder();
        var fg = Win32.GetForegroundWindow();
        sb.AppendLine($"foreground: '{Win32.WindowTitle(fg)}' hwnd={fg}");
        sb.AppendLine("windows:");
        foreach (var w in Win32.VisibleWindows())
            sb.AppendLine($"  hwnd={w.Hwnd} pid={w.Pid} '{w.Title}' " +
                          $"({w.Bounds.Left},{w.Bounds.Top})-" +
                          $"({w.Bounds.Right},{w.Bounds.Bottom})");
        if (Args.Bool(a, "use_ui_tree", true))
        {
            var (nodes, truncated) = UiTree.Walk(fg);
            sb.AppendLine("ui tree (foreground window):");
            foreach (var n in nodes)
                sb.AppendLine($"{new string(' ', n.Depth * 2)}{n.ControlType} " +
                              $"'{n.Name}' ({n.X},{n.Y}) {n.Width}x{n.Height}" +
                              (n.Enabled ? "" : " disabled"));
            if (truncated) sb.AppendLine("[ui tree truncated]");
        }
        var result = new ToolResult();
        result.Content.Add(ContentBlock.OfText(sb.ToString()));
        if (Args.Bool(a, "use_vision", true))
        {
            var display = a["display"] == null ? (int?)null : Args.Int(a, "display", 0);
            var (png, _) = Screenshotter.Capture(display, Region(a), null);
            if (Args.Str(a, "save_path") is { } save) File.WriteAllBytes(save, png);
            result.Content.Add(ContentBlock.OfImage(png));
        }
        return result;
    }

    public ToolResult Click(JsonObject a)
    {
        var (x, y) = Resolve(a);
        Win32.ClickAt(x, y, Args.Str(a, "button") ?? "left",
            Args.Int(a, "clicks", 1));
        return ToolResult.Text($"clicked ({x},{y})");
    }

    public ToolResult Type(JsonObject a)
    {
        if (Args.Loc(a) != null || Args.Str(a, "label") != null)
        {
            var (x, y) = Resolve(a);
            Win32.ClickAt(x, y, "left", 1);
            Thread.Sleep(80);
        }
        if (Args.Bool(a, "clear")) Win32.Shortcut("ctrl+a");
        var text = Args.ReqStr(a, "text");
        Win32.TypeText(text);
        if (Args.Str(a, "caret_position") == "start") Win32.Tap(0x24);
        else if (Args.Str(a, "caret_position") == "end") Win32.Tap(0x23);
        if (Args.Bool(a, "press_enter")) Win32.Tap(0x0D);
        return ToolResult.Text($"typed {text.Length} chars");
    }

    public ToolResult Scroll(JsonObject a)
    {
        var (x, y) = Resolve(a);
        Win32.SetCursorPos(x, y);
        var times = Math.Max(1, Args.Int(a, "wheel_times", 1));
        var direction = Args.Str(a, "direction") ?? "down";
        var type = Args.Str(a, "type") ?? "vertical";
        var delta = (uint)(120 * times);
        var flag = type == "horizontal" ? Win32.MouseHWheel : Win32.MouseWheel;
        if (direction is "down" or "left") delta = unchecked((uint)-(int)delta);
        Win32.mouse_event(flag, 0, 0, delta, IntPtr.Zero);
        return ToolResult.Text($"scrolled {direction} x{times} at ({x},{y})");
    }

    public ToolResult Move(JsonObject a)
    {
        var (x, y) = Resolve(a);
        if (Args.Bool(a, "drag"))
        {
            var from = Args.Loc(a, "from_loc") ?? (x, y);
            Win32.SetCursorPos(from.X, from.Y);
            Win32.mouse_event(Win32.MouseLeftDown, 0, 0, 0, IntPtr.Zero);
            var steps = 20;
            for (var i = 1; i <= steps; i++)
            {
                Win32.SetCursorPos(
                    from.X + (x - from.X) * i / steps,
                    from.Y + (y - from.Y) * i / steps);
                Thread.Sleep(15);
            }
            Win32.mouse_event(Win32.MouseLeftUp, 0, 0, 0, IntPtr.Zero);
            return ToolResult.Text($"dragged ({from.X},{from.Y}) -> ({x},{y})");
        }
        Win32.SetCursorPos(x, y);
        return ToolResult.Text($"moved to ({x},{y})");
    }

    public ToolResult Shortcut(JsonObject a)
    {
        var shortcut = Args.ReqStr(a, "shortcut");
        Win32.Shortcut(shortcut);
        return ToolResult.Text($"shortcut {shortcut}");
    }

    public ToolResult MultiSelect(JsonObject a)
    {
        var points = Points(a);
        var pressCtrl = Args.Bool(a, "press_ctrl", true);
        if (pressCtrl) Win32.Key(0x11, true);
        try
        {
            foreach (var (x, y) in points) Win32.ClickAt(x, y, "left", 1);
        }
        finally { if (pressCtrl) Win32.Key(0x11, false); }
        return ToolResult.Text($"selected {points.Count} points");
    }

    public ToolResult MultiEdit(JsonObject a)
    {
        // locs/labels come as alternating point/text pairs in the Python tool;
        // here each entry may be [x,y] or [x,y,"text"].
        var done = 0;
        if (a["locs"] is JsonArray arr)
            foreach (var item in arr)
            {
                if (item is not JsonArray pair || pair.Count < 2) continue;
                var x = (int)pair[0]!.GetValue<double>();
                var y = (int)pair[1]!.GetValue<double>();
                Win32.ClickAt(x, y, "left", 1);
                Thread.Sleep(80);
                if (pair.Count >= 3 && pair[2] is JsonValue v &&
                    v.TryGetValue<string>(out var text))
                {
                    Win32.Shortcut("ctrl+a");
                    Win32.TypeText(text);
                }
                done++;
            }
        foreach (var label in Args.StrList(a, "labels"))
            if (UiTree.FindLabel(label) is { } p)
            {
                Win32.ClickAt(p.X, p.Y, "left", 1);
                done++;
            }
        return ToolResult.Text($"edited {done} fields");
    }

    private static List<(int X, int Y)> Points(JsonObject a)
    {
        var points = Args.Locs(a, "locs");
        foreach (var label in Args.StrList(a, "labels"))
            if (UiTree.FindLabel(label) is { } p) points.Add(p);
        if (points.Count == 0)
            throw new ArgumentException("need locs or labels that exist on screen");
        return points;
    }
}

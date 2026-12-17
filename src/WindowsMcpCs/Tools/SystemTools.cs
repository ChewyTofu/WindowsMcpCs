using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using WindowsMcpCs.Authorization;
using WindowsMcpCs.Desktop;
using WindowsMcpCs.Mcp;

namespace WindowsMcpCs.Tools;

internal sealed class SystemTools(ServerConfig config, ControlState control)
{
    private readonly TerminalSessions _terminals = new();
    private static readonly HttpClient Http = new()
    { Timeout = TimeSpan.FromSeconds(30) };

    public ToolResult ControlStatus(JsonObject a)
    {
        if (Args.Bool(a, "release")) control.ForceRelease();
        var state = control.Held ? "ai" : "user";
        var since = control.Since?.ToString("o") ?? "null";
        return ToolResult.Text(
            $"{{\"state\":\"{state}\",\"held\":{control.Held.ToString().ToLowerInvariant()},\"since\":{(control.Since == null ? "null" : $"\"{since}\"")}}}");
    }

    public ToolResult DisplayInventory(JsonObject a)
    {
        var lines = Screenshotter.Displays().Select(d =>
            $"display {d.Index}: {d.Bounds.Width}x{d.Bounds.Height} at ({d.Bounds.X},{d.Bounds.Y})" +
            (d.Primary ? " primary" : ""));
        return ToolResult.Text(string.Join("\n", lines));
    }

    public async Task<ToolResult> PowerShell(JsonObject a)
    {
        var command = Args.ReqStr(a, "command");
        var timeout = Args.Num(a, "timeout", 60);
        var maxOutput = Args.Int(a, "max_output", 20000);
        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(
            "[Console]::OutputEncoding=[Text.Encoding]::UTF8; " + command);
        using var proc = Process.Start(psi)
                         ?? throw new InvalidOperationException("powershell start failed");
        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(
            TimeSpan.FromSeconds(Math.Max(1, timeout)));
        int exit;
        try
        {
            await proc.WaitForExitAsync(cts.Token);
            exit = proc.ExitCode;
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return ToolResult.Error(
                $"PowerShell timed out after {timeout}s and was killed.\n" +
                Truncate(await Safe(outTask), maxOutput));
        }
        var text = (await outTask) + (await errTask);
        return ToolResult.Text(
            $"Response: {Truncate(text, maxOutput)}\n\nStatus Code: {exit}");
    }

    private static async Task<string> Safe(Task<string> t)
    {
        try { return await t.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch { return ""; }
    }

    internal static string Truncate(string text, int max) =>
        max > 0 && text.Length > max
            ? text[..max] + $"\n[truncated: {text.Length} chars total, max_output={max}]"
            : text;

    public ToolResult FileSystem(JsonObject a)
    {
        var mode = Args.ReqStr(a, "mode");
        var path = Args.Str(a, "path") ?? "";
        switch (mode)
        {
            case "read":
            {
                if (!File.Exists(path))
                    return ToolResult.Text($"Error: Path not found: {path}");
                var text = File.ReadAllText(path, EncodingFor(a));
                var offset = Args.Int(a, "offset", 0);
                var limit = Args.Int(a, "limit", 0);
                if (offset > 0) text = offset >= text.Length ? "" : text[offset..];
                if (limit > 0 && text.Length > limit) text = text[..limit];
                return ToolResult.Text(text);
            }
            case "write":
            {
                var content = Args.Str(a, "content") ?? "";
                var dir = Path.GetDirectoryName(Path.GetFullPath(path));
                if (dir != null) Directory.CreateDirectory(dir);
                if (Args.Bool(a, "append"))
                    File.AppendAllText(path, content, EncodingFor(a));
                else
                {
                    if (File.Exists(path) && !Args.Bool(a, "overwrite", true))
                        return ToolResult.Error($"file exists and overwrite=false: {path}");
                    File.WriteAllText(path, content, EncodingFor(a));
                }
                return ToolResult.Text($"wrote {content.Length} chars to {path}");
            }
            case "copy":
            case "move":
            {
                var dest = Args.ReqStr(a, "destination");
                if (Directory.Exists(path))
                {
                    CopyTree(path, dest, Args.Bool(a, "overwrite"));
                    if (mode == "move") Directory.Delete(path, recursive: true);
                }
                else
                {
                    var dir = Path.GetDirectoryName(Path.GetFullPath(dest));
                    if (dir != null) Directory.CreateDirectory(dir);
                    if (mode == "copy") File.Copy(path, dest, Args.Bool(a, "overwrite"));
                    else File.Move(path, dest, Args.Bool(a, "overwrite"));
                }
                return ToolResult.Text($"{mode} {path} -> {dest}");
            }
            case "delete":
            {
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
                else if (File.Exists(path)) File.Delete(path);
                else return ToolResult.Text($"Error: Path not found: {path}");
                return ToolResult.Text($"deleted {path}");
            }
            case "list":
            {
                if (!Directory.Exists(path))
                    return ToolResult.Text($"Error: Path not found: {path}");
                var showHidden = Args.Bool(a, "show_hidden");
                var entries = Directory.EnumerateFileSystemEntries(path)
                    .Where(p => showHidden ||
                                (File.GetAttributes(p) & FileAttributes.Hidden) == 0)
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                    .Select(p => (Directory.Exists(p) ? "[dir]  " : "[file] ") +
                                 Path.GetFileName(p));
                return ToolResult.Text(string.Join("\n", entries));
            }
            case "search":
            {
                var pattern = Args.Str(a, "pattern") ?? "*";
                var opt = Args.Bool(a, "recursive", true)
                    ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
                var hits = Directory.EnumerateFileSystemEntries(path, pattern, opt)
                    .Take(1000).ToList();
                return ToolResult.Text(hits.Count == 0
                    ? "no matches"
                    : string.Join("\n", hits) +
                      (hits.Count == 1000 ? "\n[truncated at 1000 matches]" : ""));
            }
            case "info":
            {
                if (File.Exists(path))
                {
                    var fi = new FileInfo(path);
                    return ToolResult.Text(
                        $"file {path}\nsize: {fi.Length}\nmodified: {fi.LastWriteTime:o}");
                }
                if (Directory.Exists(path))
                {
                    var di = new DirectoryInfo(path);
                    return ToolResult.Text(
                        $"directory {path}\nmodified: {di.LastWriteTime:o}");
                }
                return ToolResult.Text($"Error: Path not found: {path}");
            }
            default:
                return ToolResult.Error($"unknown FileSystem mode: {mode}");
        }
    }

    private static Encoding EncodingFor(JsonObject a) =>
        (Args.Str(a, "encoding") ?? "utf-8").ToLowerInvariant() switch
        {
            "utf-16" or "unicode" => Encoding.Unicode,
            "ascii" => Encoding.ASCII,
            _ => new UTF8Encoding(false),
        };

    private static void CopyTree(string src, string dest, bool overwrite)
    {
        Directory.CreateDirectory(dest);
        foreach (var file in Directory.EnumerateFiles(src))
            File.Copy(file, Path.Combine(dest, Path.GetFileName(file)), overwrite);
        foreach (var dir in Directory.EnumerateDirectories(src))
            CopyTree(dir, Path.Combine(dest, Path.GetFileName(dir)), overwrite);
    }

    // Ported from the Python fork's tools/terminal.py: mode defaults to
    // list, name is the session_id, results are the original status dict
    // fields as JSON, send waits for output to go quiet (0.3s).
    public async Task<ToolResult> Terminal(JsonObject a)
    {
        var mode = (Args.Str(a, "mode") ?? "list").Trim().ToLowerInvariant();
        if (mode.Length == 0) mode = "list";
        switch (mode)
        {
            case "start":
            {
                var shell = Args.Str(a, "shell");
                if (string.IsNullOrEmpty(shell)) shell = config.DefaultShell;
                var s = _terminals.Start(shell, Args.Str(a, "cwd"),
                    Args.Str(a, "name"), Args.Bool(a, "visible"),
                    Args.Str(a, "window_mode") ?? "mirror");
                var status = TerminalStatus(s);
                if (s.Visible)
                    status["visible_note"] =
                        "visible mirror/interactive window is not reproduced " +
                        "in the C# server; session runs hidden";
                return ToolResult.Text(status.ToJsonString());
            }
            case "send":
            {
                var command = Args.Str(a, "command")
                    ?? throw new ArgumentException(
                        "command is required for mode 'send'");
                var s = _terminals.Get(Args.Str(a, "session_id"));
                var startOffset = s.TotalOffset;
                TerminalSessions.Write(s, command);
                var wait = Args.Num(a, "wait_seconds", 0);
                if (wait > 0)
                {
                    var deadline = DateTimeOffset.Now + TimeSpan.FromSeconds(wait);
                    while (DateTimeOffset.Now < deadline)
                    {
                        if (s.Proc.HasExited) break;
                        if (s.TotalOffset > startOffset &&
                            DateTimeOffset.Now - s.LastOutputAt >=
                                TimeSpan.FromSeconds(0.3))
                            break;
                        await Task.Delay(50);
                    }
                    await Task.Delay(50);
                }
                var (text, offset, truncated) = s.SliceFrom(startOffset);
                var result = TerminalStatus(s);
                result["output"] = text;
                result["offset"] = offset;
                result["next_offset"] = s.TotalOffset;
                result["truncated"] = truncated;
                return ToolResult.Text(result.ToJsonString());
            }
            case "read":
            {
                var s = _terminals.Get(Args.Str(a, "session_id"));
                var hasOffset = a["offset"] != null;
                var from = hasOffset ? Args.Int(a, "offset", 0) : s.ReadCursor;
                var (text, offset, truncated) = s.SliceFrom(from);
                var next = s.TotalOffset;
                if (!hasOffset) s.ReadCursor = next;
                var result = TerminalStatus(s);
                result["output"] = text;
                result["offset"] = offset;
                result["next_offset"] = next;
                result["truncated"] = truncated;
                return ToolResult.Text(result.ToJsonString());
            }
            case "status":
                return ToolResult.Text(
                    TerminalStatus(_terminals.Get(Args.Str(a, "session_id")))
                        .ToJsonString());
            case "list":
            {
                var sessions = new JsonArray();
                foreach (var s in _terminals.List()) sessions.Add(TerminalStatus(s));
                return ToolResult.Text(
                    new JsonObject { ["sessions"] = sessions }.ToJsonString());
            }
            case "close":
            {
                var result = TerminalStatus(_terminals.Close(Args.Str(a, "session_id")));
                result["closed"] = true;
                return ToolResult.Text(result.ToJsonString());
            }
            default:
                throw new ArgumentException(
                    $"unknown Terminal mode '{mode}'; use start/send/read/status/list/close");
        }
    }

    private static JsonObject TerminalStatus(TerminalSessions.Session s)
    {
        var exited = s.Proc.HasExited;
        return new JsonObject
        {
            ["session_id"] = s.Id,
            ["shell"] = s.Shell,
            ["cwd"] = s.Cwd,
            ["pid"] = s.Proc.Id,
            ["alive"] = !exited,
            ["exit_code"] = exited ? s.Proc.ExitCode : null,
            ["created_at"] = s.CreatedAt.ToUnixTimeMilliseconds() / 1000.0,
            ["visible"] = s.Visible,
            ["window_mode"] = s.WindowMode,
            ["viewer_pid"] = null,
            ["output_offset"] = s.TotalOffset,
            ["read_cursor"] = s.ReadCursor,
        };
    }

    public ToolResult ClipboardTool(JsonObject a)
    {
        var mode = Args.ReqStr(a, "mode");
        return mode switch
        {
            "get" => ToolResult.Text(Win32.RunSta(() =>
                Clipboard.ContainsText() ? Clipboard.GetText() : "")),
            "set" => SetClipboard(Args.Str(a, "text") ?? ""),
            _ => ToolResult.Error($"unknown Clipboard mode: {mode}"),
        };
    }

    private static ToolResult SetClipboard(string text)
    {
        Win32.RunSta(() => Clipboard.SetText(text));
        return ToolResult.Text($"clipboard set ({text.Length} chars)");
    }

    public ToolResult Notification(JsonObject a)
    {
        var title = Args.Str(a, "title") ?? "Windows-MCP";
        var message = Args.Str(a, "message") ?? "";
        Win32.RunSta(() =>
        {
            using var icon = new NotifyIcon
            {
                Icon = SystemIcons.Information,
                Visible = true,
                BalloonTipTitle = title,
                BalloonTipText = message,
            };
            icon.ShowBalloonTip(5000);
            Thread.Sleep(300);
        });
        return ToolResult.Text($"notification shown: {title}");
    }

    public async Task<ToolResult> Wait(JsonObject a)
    {
        var duration = Args.Num(a, "duration", 1);
        await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(duration, 0, 600)));
        return ToolResult.Text($"waited {duration}s");
    }

    // Ported from the Python fork's tools/input.py WaitFor: exactly the
    // five documented conditions (plus the original aliases), original
    // validation, defaults (timeout 10, interval 0.25), case-insensitive
    // substring matching, and the original result/error wording.
    public async Task<ToolResult> WaitFor(JsonObject a)
    {
        var condition = NormalizeWaitForCondition(
            Args.ReqStr(a, "condition"), Args.Str(a, "text"),
            Args.Str(a, "window_name"),
            Args.Num(a, "timeout", 10), Args.Num(a, "interval", 0.25));
        var timeout = Args.Num(a, "timeout", 10);
        var interval = Args.Num(a, "interval", 0.25);
        var started = DateTimeOffset.Now;
        var deadline = started + TimeSpan.FromSeconds(timeout);
        var attempts = 0;
        var detail = "condition was not evaluated";
        while (true)
        {
            attempts++;
            var (ok, d) = CheckWaitCondition(condition,
                Args.Str(a, "text"), Args.Str(a, "window_name"));
            detail = d;
            if (ok)
            {
                var elapsed = (DateTimeOffset.Now - started).TotalSeconds;
                return ToolResult.Text(
                    $"WaitFor condition '{condition}' satisfied after " +
                    $"{elapsed:F2}s and {attempts} attempt(s): {detail}.");
            }
            var remaining = deadline - DateTimeOffset.Now;
            if (remaining <= TimeSpan.Zero)
                return ToolResult.Error(
                    $"Timed out after {timeout:F2}s waiting for " +
                    $"'{condition}': {detail}.");
            await Task.Delay(TimeSpan.FromSeconds(
                Math.Min(interval, remaining.TotalSeconds)));
        }
    }

    internal static string NormalizeWaitForCondition(string condition,
        string? text, string? windowName, double timeout, double interval)
    {
        if (!double.IsFinite(timeout))
            throw new ArgumentException("timeout must be a finite number");
        if (!double.IsFinite(interval))
            throw new ArgumentException("interval must be a finite number");
        var normalized = condition.Trim().ToLowerInvariant().Replace('-', '_');
        normalized = normalized switch
        {
            "text" => "text_exists",
            "window" => "active_window",
            "element" => "element_exists",
            "enabled" => "element_enabled",
            "focused" => "focused_element",
            _ => normalized,
        };
        if (normalized is not ("text_exists" or "active_window" or
                "element_exists" or "element_enabled" or "focused_element"))
            throw new ArgumentException(
                "condition must be one of: text_exists, active_window, " +
                "element_exists, element_enabled, focused_element");
        if (timeout <= 0 || timeout > 120)
            throw new ArgumentException(
                "timeout must be greater than 0 and at most 120 seconds");
        if (interval <= 0 || interval > 5)
            throw new ArgumentException(
                "interval must be greater than 0 and at most 5 seconds");
        if (normalized == "text_exists" && string.IsNullOrEmpty(text))
            throw new ArgumentException(
                "text is required when condition is text_exists");
        if (normalized == "active_window" &&
            string.IsNullOrEmpty(text) && string.IsNullOrEmpty(windowName))
            throw new ArgumentException(
                "text or window_name is required when condition is active_window");
        if (normalized is "element_exists" or "element_enabled" &&
            string.IsNullOrEmpty(text) && string.IsNullOrEmpty(windowName))
            throw new ArgumentException(
                "text or window_name is required when condition is " +
                "element_exists or element_enabled");
        return normalized;
    }

    private static bool TextMatches(string? value, string? expected) =>
        expected == null || (value != null &&
            value.Contains(expected, StringComparison.OrdinalIgnoreCase));

    private static bool NodeMatches(UiTree.Node node, string? text,
        string? windowName) =>
        (TextMatches(node.Name, text) || TextMatches(node.ControlType, text)) &&
        TextMatches(node.WindowName, windowName);

    private static (bool, string) CheckWaitCondition(string condition,
        string? text, string? windowName)
    {
        if (condition == "active_window")
        {
            var expected = windowName ?? text;
            var fg = Win32.GetForegroundWindow();
            var activeName = fg == IntPtr.Zero ? "" : Win32.WindowTitle(fg);
            return TextMatches(activeName, expected)
                ? (true, $"active window matched '{activeName}'")
                : (false, $"active window was '{activeName}'");
        }
        var (nodes, _) = UiTree.Walk(null, maxDepth: 8, maxNodes: 2000);
        switch (condition)
        {
            case "text_exists":
            {
                var sources = Win32.VisibleWindows().Select(w => w.Title)
                    .Concat(nodes.SelectMany(n =>
                        new[] { n.Name, n.ControlType, n.WindowName }));
                return sources.Any(src => TextMatches(src, text))
                    ? (true, $"text '{text}' appeared")
                    : (false, $"text '{text}' was absent");
            }
            case "element_exists":
            case "element_enabled":
            {
                var matchedDisabled = false;
                foreach (var node in nodes)
                {
                    if (!NodeMatches(node, text, windowName)) continue;
                    if (condition == "element_enabled" && !node.Enabled)
                    {
                        matchedDisabled = true;
                        continue;
                    }
                    return (true, $"element matched '{node.Name}'");
                }
                return matchedDisabled
                    ? (false, "matching element was present but disabled")
                    : (false, "matching element was absent");
            }
            case "focused_element":
            {
                foreach (var node in nodes)
                    if (node.HasFocus && NodeMatches(node, text, windowName))
                        return (true, $"focused element matched '{node.Name}'");
                return (false, "matching focused element was absent");
            }
            default:
                throw new ArgumentException(
                    $"Unsupported WaitFor condition: {condition}");
        }
    }

    public async Task<ToolResult> Scrape(JsonObject a)
    {
        var url = Args.ReqStr(a, "url");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https"))
            return ToolResult.Error($"only http/https URLs can be scraped: {url}");
        var html = await Http.GetStringAsync(uri);
        var text = StripHtml(html);
        var query = Args.Str(a, "query");
        if (!string.IsNullOrEmpty(query))
        {
            var hits = text.Split('\n')
                .Where(l => l.Contains(query, StringComparison.OrdinalIgnoreCase))
                .ToList();
            text = hits.Count == 0 ? $"no lines match query: {query}"
                                   : string.Join("\n", hits);
        }
        return ToolResult.Text(Truncate(text, 20000));
    }

    internal static string StripHtml(string html)
    {
        var noScript = System.Text.RegularExpressions.Regex.Replace(
            html, @"<(script|style)[^>]*>.*?</\1>", " ",
            System.Text.RegularExpressions.RegexOptions.Singleline |
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var text = System.Text.RegularExpressions.Regex.Replace(
            noScript, @"<[^>]+>", "\n");
        text = WebUtility.HtmlDecode(text);
        var lines = text.Split('\n').Select(l => l.Trim())
            .Where(l => l.Length > 0);
        return string.Join("\n", lines);
    }

    public ToolResult HashId(JsonObject a)
    {
        var command = Args.ReqStr(a, "command");
        var registryRoot = Args.Str(a, "registry_root") ?? config.HashRegistryRoot
            ?? throw new ArgumentException(
                "registry_root argument or [hash_id] registry_root in config.toml is required");
        var argv = new List<string> { "--registry-root", registryRoot, command };
        argv.AddRange(Args.StrList(a, "args"));
        var (code, output) = global::HashId.HashIdCapture.Run(argv.ToArray());
        return code == 0 ? ToolResult.Text(output) : ToolResult.Error(output);
    }
}

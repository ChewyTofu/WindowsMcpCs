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

    public async Task<ToolResult> Terminal(JsonObject a)
    {
        var mode = Args.ReqStr(a, "mode");
        switch (mode)
        {
            case "start":
            {
                var shell = Args.Str(a, "shell");
                if (string.IsNullOrEmpty(shell)) shell = config.DefaultShell;
                var s = _terminals.Start(shell, Args.Str(a, "cwd"), Args.Str(a, "name"));
                var note = Args.Bool(a, "visible")
                    ? "\nvisible mirror is not reproduced in the C# server; session runs hidden"
                    : "";
                await Task.Delay(300);
                return ToolResult.Text(
                    $"session_id: {s.Id}\nname: {s.Name}\nshell: {shell}{note}\n" +
                    TerminalSessions.Read(s, 0));
            }
            case "send":
            {
                var s = _terminals.Get(Args.ReqStr(a, "session_id"));
                var before = TerminalSessions.Length(s);
                await s.Proc.StandardInput.WriteLineAsync(Args.ReqStr(a, "command"));
                await s.Proc.StandardInput.FlushAsync();
                var wait = Args.Num(a, "wait_seconds", 1);
                await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(wait, 0, 120)));
                return ToolResult.Text(TerminalSessions.Read(s, before));
            }
            case "read":
            {
                var s = _terminals.Get(Args.ReqStr(a, "session_id"));
                return ToolResult.Text(
                    TerminalSessions.Read(s, Args.Int(a, "offset", 0)));
            }
            case "status":
            {
                var s = _terminals.Get(Args.ReqStr(a, "session_id"));
                return ToolResult.Text(
                    $"session_id: {s.Id}\nname: {s.Name}\nrunning: {!s.Proc.HasExited}\n" +
                    $"output_chars: {TerminalSessions.Length(s)}\nstarted: {s.Started:o}");
            }
            case "list":
                return ToolResult.Text(string.Join("\n", _terminals.List().Select(s =>
                    $"{s.Id}\t{s.Name}\trunning={!s.Proc.HasExited}")));
            case "close":
            {
                var id = Args.ReqStr(a, "session_id");
                return ToolResult.Text(_terminals.Close(id)
                    ? $"closed {id}" : $"unknown session {id}");
            }
            default:
                return ToolResult.Error($"unknown Terminal mode: {mode}");
        }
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

    public async Task<ToolResult> WaitFor(JsonObject a)
    {
        var condition = Args.ReqStr(a, "condition");
        var timeout = Args.Num(a, "timeout", 30);
        var interval = Math.Max(0.1, Args.Num(a, "interval", 0.5));
        var deadline = DateTimeOffset.Now + TimeSpan.FromSeconds(timeout);
        while (true)
        {
            var (ok, detail) = CheckCondition(condition, a);
            if (ok) return ToolResult.Text($"condition met: {condition} ({detail})");
            if (DateTimeOffset.Now >= deadline)
                return ToolResult.Error(
                    $"condition not met within {timeout}s: {condition} ({detail})");
            await Task.Delay(TimeSpan.FromSeconds(interval));
        }
    }

    private static (bool, string) CheckCondition(string condition, JsonObject a)
    {
        var text = Args.Str(a, "text") ?? "";
        var windowName = Args.Str(a, "window_name") ?? "";
        var windows = Win32.VisibleWindows();
        return condition switch
        {
            "window_exists" => (windows.Any(w => w.Title.Contains(
                windowName, StringComparison.OrdinalIgnoreCase)), windowName),
            "window_gone" => (!windows.Any(w => w.Title.Contains(
                windowName, StringComparison.OrdinalIgnoreCase)), windowName),
            "text_exists" => (UiTree.AnyText(text), text),
            "text_gone" => (!UiTree.AnyText(text), text),
            "element_exists" => (UiTree.FindLabel(text) != null, text),
            "element_enabled" => ElementEnabled(text),
            _ => (false, $"unknown condition {condition}"),
        };
    }

    private static (bool, string) ElementEnabled(string label)
    {
        var (nodes, _) = UiTree.Walk(null, maxDepth: 8, maxNodes: 2000);
        var node = nodes.FirstOrDefault(n =>
            n.Name.Contains(label, StringComparison.OrdinalIgnoreCase));
        if (node == null) return (false, $"element not present: {label}");
        return node.Enabled
            ? (true, label)
            : (false, $"element present but disabled: {label}");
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

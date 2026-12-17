using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace WindowsMcpCs.Mcp;

/// <summary>
/// Human-readable server console logs (py tools/console_log.py): colour,
/// markers, and ASCII boxes around Batch / file-bundle runs. Every line
/// goes to stderr so stdout stays clean for the stdio protocol.
/// Colour is used only when stderr is a TTY; NO_COLOR (any value) or
/// TERM=dumb disables it, FORCE_COLOR forces it on.
/// </summary>
public static partial class ConsoleLog
{
    private static readonly object Gate = new();
    private static readonly AsyncLocal<(string Id, int Index, int Total)?>
        BatchContext = new();
    private static bool _vtEnabled;

    private const string Reset = "\x1b[0m";
    private const string Dim = "\x1b[2m";
    private const string Bold = "\x1b[1m";

    private static readonly Dictionary<string, string> CategoryColours =
        new(StringComparer.Ordinal)
        {
            ["batch"] = "\x1b[35m",    // magenta
            ["tool"] = "\x1b[36m",     // cyan
            ["terminal"] = "\x1b[33m", // yellow
            ["files"] = "\x1b[34m",    // blue
            ["screenshot"] = "\x1b[33m",
        };

    private static readonly Dictionary<string, string> LevelColours =
        new(StringComparer.Ordinal)
        {
            ["ok"] = "\x1b[32m",
            ["fail"] = "\x1b[31m",
            ["warn"] = "\x1b[33m",
            ["start"] = "\x1b[36m",
            ["info"] = "",
        };

    private static readonly Dictionary<string, string> Markers =
        new(StringComparer.Ordinal)
        {
            ["ok"] = "OK ",
            ["fail"] = "FAIL",
            ["warn"] = "WARN",
            ["start"] = ">> ",
            ["info"] = "-- ",
        };

    [GeneratedRegex(@"(secret|password|passwd|token|auth|credential|api[_-]?key)",
        RegexOptions.IgnoreCase)]
    private static partial Regex SecretKeyRe();

    [GeneratedRegex(@"\b(bearer)\s+\S+", RegexOptions.IgnoreCase)]
    private static partial Regex BearerRe();

    private static string Short(string value, int limit = 100)
    {
        var text = BearerRe().Replace(value, "$1 <redacted>")
            .Replace("\r", " ").Replace("\n", "\\n");
        return text.Length <= limit ? text : text[..limit] + "…";
    }

    private static string Value(string key, JsonNode? value)
    {
        if (SecretKeyRe().IsMatch(key)) return "<redacted>";
        return value switch
        {
            null => "null",
            JsonValue v when v.TryGetValue<bool>(out var b) =>
                b ? "true" : "false",
            JsonValue v when v.TryGetValue<string>(out var s) =>
                $"\"{Short(s)}\"",
            JsonArray arr => $"<{arr.Count} items>",
            JsonObject obj => $"<{obj.Count} items>",
            _ => Short(value.ToJsonString()),
        };
    }

    /// <summary>English one-line description; key="value" pairs split by " | ".</summary>
    public static string DescribeToolCall(string name, JsonObject? arguments)
    {
        var args = arguments ?? new JsonObject();
        JsonNode? Get(params string[] keys)
        {
            foreach (var k in keys)
            {
                var v = args[k];
                if (v != null &&
                    !(v is JsonValue jv && jv.TryGetValue<string>(out var s) &&
                      s.Length == 0))
                    return v;
            }
            return null;
        }
        string Pair(string key, JsonNode? value) => $"{key}={Value(key, value)}";

        switch (name)
        {
            case "Batch":
            {
                var calls = args["calls"] as JsonArray ?? [];
                var steps = new List<string>();
                for (var i = 0; i < Math.Min(calls.Count, 10); i++)
                {
                    if (calls[i] is JsonObject call)
                        steps.Add($"{i + 1}) {DescribeToolCall(
                            call["name"]?.GetValue<string>() ?? "?",
                            call["arguments"] as JsonObject)}");
                }
                var parts = new List<string>
                {
                    $"steps={calls.Count}",
                    Pair("stop_on_error", args["stop_on_error"] ?? true),
                };
                if (args["timeout_seconds"] is JsonValue tv &&
                    tv.TryGetValue<double>(out _))
                    parts.Add(Pair("timeout_seconds", args["timeout_seconds"]));
                if (steps.Count > 0)
                    parts.Add("calls=[" + string.Join("; ", steps) + "]");
                if (calls.Count > 10)
                    parts.Add($"more_steps={calls.Count - 10}");
                return "Batch | " + string.Join(" | ", parts);
            }
            case "PowerShell":
                return "PowerShell | " +
                       Pair("command", Get("command") ?? "");
            case "Terminal":
            {
                var parts = new List<string>
                    { Pair("mode", Get("mode") ?? "?") };
                foreach (var key in new[]
                         { "command", "session_id", "name", "shell", "cwd", "visible" })
                    if (Get(key) != null) parts.Add(Pair(key, Get(key)));
                return "Terminal | " + string.Join(" | ", parts);
            }
            case "Wait":
                return "Wait | " + Pair("duration_seconds", Get("duration"));
            case "DisplayInventory":
                return "DisplayInventory | action=\"list displays\"";
            case "FileSystem":
            {
                var parts = new List<string>
                    { Pair("mode", Get("mode") ?? "?") };
                foreach (var key in new[] { "path", "source", "destination", "target" })
                    if (Get(key) != null) parts.Add(Pair(key, Get(key)));
                return "FileSystem | " + string.Join(" | ", parts);
            }
            default:
            {
                if (args.Count == 0) return $"{name} | args=<none>";
                var parts = args.Take(8)
                    .Select(kv => Pair(kv.Key, kv.Value)).ToList();
                if (args.Count > 8) parts.Add($"more_args={args.Count - 8}");
                return $"{name} | " + string.Join(" | ", parts);
            }
        }
    }

    /// <summary>Label subsequent log lines in this context as one Batch step.</summary>
    public static IDisposable SetBatchStep(string batchId, int index, int total)
    {
        var previous = BatchContext.Value;
        BatchContext.Value = (batchId, index, total);
        return new Restore(previous);
    }

    private sealed class Restore((string, int, int)? previous) : IDisposable
    {
        public void Dispose() => BatchContext.Value = previous;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int nStdHandle);
    [DllImport("kernel32.dll")]
    private static extern bool GetConsoleMode(IntPtr handle, out uint mode);
    [DllImport("kernel32.dll")]
    private static extern bool SetConsoleMode(IntPtr handle, uint mode);

    private static void EnableWindowsVt()
    {
        if (_vtEnabled || !OperatingSystem.IsWindows()) return;
        _vtEnabled = true;
        try
        {
            foreach (var stdHandle in new[] { -11, -12 })
            {
                var handle = GetStdHandle(stdHandle);
                if (GetConsoleMode(handle, out var mode))
                    SetConsoleMode(handle, mode | 0x0004);
            }
        }
        catch { /* rendering only */ }
    }

    public static bool ColourEnabled()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FORCE_COLOR")))
            return true;
        if (Environment.GetEnvironmentVariable("NO_COLOR") != null ||
            Environment.GetEnvironmentVariable("TERM") == "dumb")
            return false;
        return !Console.IsErrorRedirected;
    }

    private static string Paint(string text, string colour, bool enabled) =>
        !enabled || colour.Length == 0 ? text : $"{colour}{text}{Reset}";

    public static string InferLevel(string message)
    {
        var text = message.Trim();
        var lowered = text.ToLowerInvariant();
        if (text.StartsWith("FAIL", StringComparison.Ordinal) ||
            lowered.Contains(" fail "))
            return "fail";
        if (lowered.Contains("timed_out") &&
            !lowered.Contains("timed_out=false"))
            return "warn";
        if (lowered.Contains("skipped") && !lowered.Contains("skipped=0"))
            return "warn";
        if (text.StartsWith("ok ", StringComparison.Ordinal) ||
            text.StartsWith("done", StringComparison.Ordinal) ||
            text.StartsWith("Batch done", StringComparison.Ordinal) ||
            lowered.Contains(" done ") || lowered.Contains(" ok="))
            return "ok";
        if (text.StartsWith(">", StringComparison.Ordinal) ||
            text.StartsWith("start", StringComparison.Ordinal) ||
            text.StartsWith("Batch start", StringComparison.Ordinal) ||
            lowered.Contains(" start "))
            return "start";
        if (lowered.Contains("warn")) return "warn";
        return "info";
    }

    private static bool IsBatchOpen(string category, string message)
    {
        if (category == "batch")
            return $" {message} ".Contains(" start ") ||
                   message.Contains("Batch start");
        return category == "files" &&
               message.StartsWith("batch #", StringComparison.Ordinal) &&
               $" {message} ".Contains(" start ") &&
               !message.Split(' ', 4)[2].Contains('/');
    }

    private static bool IsBatchClose(string category, string message)
    {
        if (category == "batch")
            return $" {message} ".Contains(" done ") ||
                   message.Contains("Batch done");
        return category == "files" &&
               message.StartsWith("batch #", StringComparison.Ordinal) &&
               $" {message} ".Contains(" done ") &&
               !message.Split(' ', 4)[2].Contains('/');
    }

    /// <summary>One formatted console line (no trailing newline).</summary>
    public static string FormatLine(string category, string message,
        string? level = null)
    {
        var enabled = ColourEnabled();
        if (enabled) EnableWindowsVt();
        level ??= InferLevel(message);
        var stamp = DateTime.Now.ToString("HH:mm:ss",
            CultureInfo.InvariantCulture);
        var ctx = BatchContext.Value;
        string label;
        string indent;
        if (ctx != null && category == "tool")
        {
            label = $"[batch #{ctx.Value.Id} {ctx.Value.Index + 1}/{ctx.Value.Total}]";
            indent = "  ";
        }
        else if (category == "batch" &&
                 message.StartsWith('#'))
        {
            var rest = message[1..];
            var split = rest.IndexOf(' ');
            var batchId = split >= 0 ? rest[..split] : rest;
            message = split >= 0 ? rest[(split + 1)..] : "";
            label = $"[batch #{batchId}]";
            indent = "";
        }
        else if (category == "files" &&
                 message.StartsWith("batch #", StringComparison.Ordinal))
        {
            var rest = message["batch #".Length..];
            var split = rest.IndexOf(' ');
            var batchId = split >= 0 ? rest[..split] : rest;
            rest = split >= 0 ? rest[(split + 1)..] : "";
            var stepSplit = rest.IndexOf(' ');
            var step = stepSplit >= 0 ? rest[..stepSplit] : rest;
            if (step.Contains('/'))
            {
                label = $"[files #{batchId} {step}]";
                message = stepSplit >= 0 ? rest[(stepSplit + 1)..] : "";
                indent = "  ";
            }
            else
            {
                label = $"[files #{batchId}]";
                message = rest;
                indent = "";
            }
        }
        else
        {
            label = $"[{category}]";
            indent = "";
        }
        var inBatch = ctx != null || category == "batch" ||
                      (category == "files" &&
                       label.StartsWith("[files #", StringComparison.Ordinal));
        var bar = inBatch ? "| " : "";
        var marker = Markers.GetValueOrDefault(level, "-- ");
        foreach (var prefix in new[] { "FAIL ", "ok ", "> " })
        {
            if (message.StartsWith(prefix, StringComparison.Ordinal))
            {
                message = message[prefix.Length..];
                break;
            }
        }
        return $"{bar}{Paint(stamp, Dim, enabled)} {indent}" +
               $"{Paint(label, CategoryColours.GetValueOrDefault(category, ""), enabled)} " +
               $"{Paint(marker, Bold + LevelColours.GetValueOrDefault(level, ""), enabled)} {message}";
    }

    private static string Border() =>
        Paint("+" + new string('=', 76) + "+",
            CategoryColours["batch"], ColourEnabled());

    public static void Log(string category, string message,
        string? level = null)
    {
        lock (Gate)
        {
            if (IsBatchOpen(category, message))
                Console.Error.WriteLine(Border());
            Console.Error.WriteLine(FormatLine(category, message, level));
            if (IsBatchClose(category, message))
                Console.Error.WriteLine(Border());
        }
    }

    public static string HumanBytes(long? count)
    {
        if (count == null) return "unknown size";
        var value = (double)count.Value;
        foreach (var unit in new[] { "B", "KiB", "MiB", "GiB" })
        {
            if (value < 1024 || unit == "GiB")
                return unit == "B"
                    ? $"{value:F0} {unit}"
                    : $"{value.ToString("F1", CultureInfo.InvariantCulture)} {unit}";
            value /= 1024;
        }
        return $"{count} B";
    }
}

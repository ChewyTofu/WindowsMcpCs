using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using WindowsMcpCs.Authorization;
using WindowsMcpCs.Desktop;
using WindowsMcpCs.Tools;

namespace WindowsMcpCs.Mcp;

/// <summary>
/// Routes tools/call to implementations, applying authorization and
/// desktop-control ownership. Batch runs steps sequentially, stops on
/// error/expect mismatch by default, marks later steps skipped, and
/// authorizes every step individually. No size limit is imposed unless
/// the caller passes max_text_chars_per_call / max_total_text_chars.
/// </summary>
public sealed class ToolDispatcher(ServerConfig config)
{
    private readonly AuthorizationGate _gate = new(config);
    private readonly ControlState _control = new();
    private SystemTools? _system;
    private readonly DesktopTools _desktop = new();
    private SystemTools System => _system ??= new SystemTools(config, _control);

    public static JsonArray ToolDefinitions()
    {
        var asm = typeof(ToolDispatcher).Assembly;
        var name = asm.GetManifestResourceNames()
            .First(n => n.EndsWith("tool-definitions.json", StringComparison.Ordinal));
        using var stream = asm.GetManifestResourceStream(name)!;
        var tools = JsonNode.Parse(stream)!.AsArray();
        return tools;
    }

    public JsonArray VisibleTools()
    {
        var excluded = config.Exclude;
        var visible = new JsonArray();
        foreach (var tool in ToolDefinitions())
            if (!excluded.Contains(tool!["name"]!.GetValue<string>()))
                visible.Add(tool.DeepClone());
        return visible;
    }

    public async Task<ToolResult> CallAsync(string tool, JsonObject args)
    {
        if (config.Exclude.Contains(tool))
            return ToolResult.Error($"tool is excluded by config: {tool}");
        if (tool == "Batch") return await BatchAsync(args);
        var decision = _gate.Authorize(tool, args);
        if (!decision.Allowed)
            return ToolResult.Error($"authorization denied: {decision.Reason}");
        using var hold = decision.NeedsControl ? _control.Acquire() : null;
        try
        {
            return tool switch
            {
                "ControlStatus" => System.ControlStatus(args),
                "DisplayInventory" => System.DisplayInventory(args),
                "PowerShell" => await System.PowerShell(args),
                "FileSystem" => System.FileSystem(args),
                "Terminal" => await System.Terminal(args),
                "Clipboard" => System.ClipboardTool(args),
                "Notification" => System.Notification(args),
                "Wait" => await System.Wait(args),
                "WaitFor" => await System.WaitFor(args),
                "Scrape" => await System.Scrape(args),
                "HashId" => System.HashId(args),
                "App" => _desktop.App(args),
                "Snapshot" => _desktop.Snapshot(args),
                "Screenshot" => _desktop.Screenshot(args),
                "Click" => _desktop.Click(args),
                "Type" => _desktop.Type(args),
                "Scroll" => _desktop.Scroll(args),
                "Move" => _desktop.Move(args),
                "Shortcut" => _desktop.Shortcut(args),
                "MultiSelect" => _desktop.MultiSelect(args),
                "MultiEdit" => _desktop.MultiEdit(args),
                _ => ToolResult.Error($"unknown tool: {tool}"),
            };
        }
        catch (Exception ex)
        {
            return ToolResult.Error($"{tool} failed: {ex.Message}");
        }
    }

    private async Task<ToolResult> BatchAsync(JsonObject args)
    {
        if (args["calls"] is not JsonArray calls)
            return ToolResult.Error("Batch needs a calls array");
        if (calls.Count > 50)
            return ToolResult.Error($"Batch is limited to 50 calls, got {calls.Count}");
        var stopOnError = args["stop_on_error"]?.GetValue<bool>() ?? true;
        var timeout = args["timeout_seconds"]?.GetValue<double>() ?? 0;
        var maxPer = args["max_text_chars_per_call"]?.GetValue<int>() ?? 0;
        var maxTotal = args["max_total_text_chars"]?.GetValue<int>() ?? 0;
        var includeBinary = args["include_binary_payloads"]?.GetValue<bool>() ?? false;
        var deadline = timeout > 0
            ? DateTimeOffset.Now + TimeSpan.FromSeconds(timeout) : (DateTimeOffset?)null;
        var results = new JsonArray();
        var totalChars = 0;
        var stopped = false;
        for (var i = 0; i < calls.Count; i++)
        {
            var call = calls[i] as JsonObject ?? new JsonObject();
            var name = call["name"]?.GetValue<string>() ?? "";
            if (stopped)
            {
                results.Add(Step(i, name, "skipped", null));
                continue;
            }
            if (deadline != null && DateTimeOffset.Now > deadline)
            {
                results.Add(Step(i, name, "timeout",
                    $"batch timeout of {timeout}s exceeded before step {i}"));
                stopped = stopOnError;
                continue;
            }
            if (name == "Batch")
            {
                results.Add(Step(i, name, "error", "nested Batch is not allowed"));
                stopped = stopOnError;
                continue;
            }
            var started = DateTimeOffset.Now;
            var stepArgs = call["arguments"] as JsonObject ?? new JsonObject();
            var result = await CallAsync(name, stepArgs);
            var text = result.PlainText();
            var expectError = CheckExpect(call["expect"] as JsonObject, text);
            var status = result.IsError ? "error"
                : expectError != null ? "expect_failed" : "ok";
            if (expectError != null) text += $"\n{expectError}";
            if (maxPer > 0 && text.Length > maxPer)
                text = text[..maxPer] + $"\n[truncated by max_text_chars_per_call={maxPer}]";
            if (maxTotal > 0 && totalChars + text.Length > maxTotal)
                text = text[..Math.Max(0, maxTotal - totalChars)] +
                       $"\n[truncated by max_total_text_chars={maxTotal}]";
            totalChars += text.Length;
            var step = Step(i, name, status, text);
            step["duration_ms"] = (int)(DateTimeOffset.Now - started).TotalMilliseconds;
            if (includeBinary)
            {
                var binaries = result.Content.Where(c => c.Type == "image")
                    .Select(c => (JsonNode)c.ToJson()).ToArray();
                if (binaries.Length > 0) step["binary"] = new JsonArray(binaries);
            }
            else
            {
                var images = result.Content.Count(c => c.Type == "image");
                if (images > 0) step["binary_summary"] = $"{images} image payload(s) omitted";
            }
            results.Add(step);
            if (status != "ok" && stopOnError) stopped = true;
        }
        var payload = new JsonObject { ["results"] = results };
        return ToolResult.Text(payload.ToJsonString(
            new JsonSerializerOptions { WriteIndented = false }));
    }

    private static JsonObject Step(int index, string tool, string status, string? text)
    {
        var step = new JsonObject
        {
            ["index"] = index, ["tool"] = tool, ["status"] = status,
        };
        if (text != null)
            step["result"] = new JsonObject { ["text"] = text };
        return step;
    }

    private static string? CheckExpect(JsonObject? expect, string text)
    {
        if (expect == null) return null;
        if (expect["contains"]?.GetValue<string>() is { } contains &&
            !text.Contains(contains, StringComparison.Ordinal))
            return $"expect failed: result does not contain '{contains}'";
        if (expect["notContains"]?.GetValue<string>() is { } notContains &&
            text.Contains(notContains, StringComparison.Ordinal))
            return $"expect failed: result contains '{notContains}'";
        if (expect["jsonField"] is JsonObject field)
        {
            var path = field["path"]?.GetValue<string>() ?? "";
            var equals = field["equals"]?.ToJsonString();
            try
            {
                JsonNode? node = JsonNode.Parse(text);
                foreach (var part in path.Split('.', StringSplitOptions.RemoveEmptyEntries))
                    node = node?[part];
                if (node?.ToJsonString() != equals)
                    return $"expect failed: jsonField {path} is {node?.ToJsonString() ?? "null"}, expected {equals}";
            }
            catch (Exception ex)
            {
                return $"expect failed: result is not JSON ({ex.Message})";
            }
        }
        return null;
    }
}

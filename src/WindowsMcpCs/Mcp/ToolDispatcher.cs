using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using WindowsMcpCs.Authorization;
using WindowsMcpCs.Desktop;
using WindowsMcpCs.Tools;

namespace WindowsMcpCs.Mcp;

/// <summary>
/// Routes tools/call to implementations, in the Python order: the
/// authorization/control gate (middleware) runs first, then FastMCP
/// argument validation against tool-definitions.json, then the tool.
/// Batch runs steps sequentially through this same path, stops on
/// error/expect mismatch by default, marks later steps skipped, holds
/// desktop ownership across its GUI steps, and bounds the whole batch
/// with timeout_seconds (cancelling the running step, killing
/// registered killable work, and waiting out an open approval prompt).
/// No size limit is imposed unless the caller passes
/// max_text_chars_per_call / max_total_text_chars.
/// </summary>
public sealed class ToolDispatcher
{
    private readonly ServerConfig _config;
    private readonly AuthorizationGate _gate;
    private readonly ControlState _control;
    private SystemTools? _system;
    private readonly DesktopTools _desktop;
    private readonly SemaphoreSlim _disabledControlLock = new(1, 1);
    private HashSet<string>? _explicitTools;
    private HashSet<string> _excludeTools;

    /// <summary>Desktop lease held across Batch steps, set while a
    /// Batch runs; the first control step's lease is stored here and
    /// released only when the Batch ends.</summary>
    private sealed class BatchHold
    {
        public IControlLease? Lease;
    }

    private static readonly AsyncLocal<BatchHold?> CurrentBatchHold = new();

    public ToolDispatcher(ServerConfig config)
    {
        _config = config;
        _gate = new AuthorizationGate(config);
        _control = new ControlState(config);
        _desktop = new DesktopTools(_control);
        _excludeTools = new HashSet<string>(config.Exclude,
            StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Server shutdown: close terminal sessions and their
    /// mirror windows.</summary>
    public void CloseTerminals() => _system?.CloseTerminals();

    public AuthorizationGate Gate => _gate;
    public ControlState Control => _control;
    private SystemTools System => _system ??= new SystemTools(_config, _control);

    private static readonly Lazy<JsonArray> Definitions = new(() =>
    {
        var asm = typeof(ToolDispatcher).Assembly;
        var name = asm.GetManifestResourceNames()
            .First(n => n.EndsWith("tool-definitions.json",
                StringComparison.Ordinal));
        using var stream = asm.GetManifestResourceStream(name)!;
        return JsonNode.Parse(stream)!.AsArray();
    });

    public static JsonArray ToolDefinitions() =>
        (JsonArray)Definitions.Value.DeepClone();

    public static List<string> AllToolNames() =>
        Definitions.Value.Select(t => t!["name"]!.GetValue<string>()).ToList();

    /// <summary>
    /// Apply --tools / --exclude-tools (py _apply_tool_filter): names
    /// match ignoring case, an unknown name is a startup error, an
    /// explicit allowlist wins over excludes, and ControlStatus can
    /// never be removed.
    /// </summary>
    public void SetToolFilter(IReadOnlyList<string>? explicitTools,
        IReadOnlyList<string>? excludeTools)
    {
        var registered = AllToolNames();
        var byName = registered.ToDictionary(n => n.ToLowerInvariant(),
            n => n, StringComparer.Ordinal);
        var requested = (explicitTools is { Count: > 0 }
            ? explicitTools
            : excludeTools) ?? [];
        var unknown = requested
            .Where(t => !byName.ContainsKey(t.ToLowerInvariant())).ToList();
        if (unknown.Count > 0)
            throw new ArgumentException(
                $"Unknown tools: {string.Join(", ", unknown)}. " +
                $"Allowed: {string.Join(", ", registered.OrderBy(n => n, StringComparer.Ordinal))}");
        if (explicitTools is { Count: > 0 })
        {
            _explicitTools = new HashSet<string>(
                explicitTools.Select(t => byName[t.ToLowerInvariant()]),
                StringComparer.OrdinalIgnoreCase)
            {
                "ControlStatus",
            };
            _excludeTools = new HashSet<string>(
                StringComparer.OrdinalIgnoreCase);
        }
        else if (excludeTools == null)
        {
            _explicitTools = null;
            _excludeTools = new HashSet<string>(_config.Exclude,
                StringComparer.OrdinalIgnoreCase);
            _excludeTools.Remove("ControlStatus");
        }
        else
        {
            _explicitTools = null;
            _excludeTools = new HashSet<string>(
                excludeTools.Select(t => byName[t.ToLowerInvariant()]),
                StringComparer.OrdinalIgnoreCase);
            _excludeTools.Remove("ControlStatus");
        }
    }

    public bool IsToolEnabled(string tool)
    {
        var canonical = AllToolNames().FirstOrDefault(n =>
            n.Equals(tool, StringComparison.OrdinalIgnoreCase));
        if (canonical == null) return false;
        if (canonical == "ControlStatus") return true;
        if (_explicitTools != null) return _explicitTools.Contains(canonical);
        return !_excludeTools.Contains(canonical);
    }

    public JsonArray VisibleTools()
    {
        var visible = new JsonArray();
        foreach (var tool in Definitions.Value)
        {
            var name = tool!["name"]!.GetValue<string>();
            if (IsToolEnabled(name)) visible.Add(tool.DeepClone());
        }
        return visible;
    }

    private static JsonObject? SchemaFor(string tool)
    {
        foreach (var definition in Definitions.Value)
            if (definition!["name"]!.GetValue<string>() == tool)
                return definition["inputSchema"] as JsonObject;
        return null;
    }

    public async Task<ToolResult> CallAsync(string tool, JsonObject args,
        CancellationToken ct = default)
    {
        var started = Stopwatch.StartNew();
        var toolMode = args["mode"] is JsonValue mv &&
                       mv.TryGetValue<string>(out var modeText)
            ? modeText
            : null;
        ConsoleLog.Log("tool",
            $"> run: {ConsoleLog.DescribeToolCall(tool, args)}");
        ToolResult result;
        try
        {
            result = await CallInnerAsync(tool, args, ct);
        }
        catch (OperationCanceledException)
        {
            LogDone(tool, toolMode, started, errorCode: "CancelledError");
            throw;
        }
        catch (Exception ex)
        {
            LogDone(tool, toolMode, started, errorCode: ErrorCodeOf(ex));
            throw;
        }
        LogDone(tool, toolMode, started,
            errorCode: result.IsError
                ? result.ErrorCode ?? "TOOL_ERROR"
                : null);
        return result;
    }

    private void LogDone(string tool, string? toolMode, Stopwatch started,
        string? errorCode)
    {
        var auth = _gate.LastAuthorization;
        var ms = started.ElapsedMilliseconds;
        var suffix = $"(mode={auth.ActiveMode ?? "-"} | " +
                     $"decision={auth.Decision} | " +
                     $"rule={auth.MatchedRule ?? "-"})";
        if (errorCode != null)
        {
            ConsoleLog.Log("tool",
                $"FAIL failed: {tool}{(toolMode != null ? "." + toolMode : "")} | error={errorCode} | {ms}ms {suffix}");
        }
        else
        {
            ConsoleLog.Log("tool",
                $"ok done: {tool}{(toolMode != null ? "." + toolMode : "")} ({ms}ms, mode={auth.ActiveMode ?? "-"} | decision={auth.Decision} | rule={auth.MatchedRule ?? "-"})");
        }
    }

    private static string ErrorCodeOf(Exception ex)
    {
        try
        {
            if (JsonNode.Parse(ex.Message) is JsonObject payload &&
                payload["code"] is JsonValue code &&
                code.TryGetValue<string>(out var text))
                return text;
        }
        catch { /* not JSON */ }
        return ex.GetType().Name;
    }

    private async Task<ToolResult> CallInnerAsync(string tool,
        JsonObject args, CancellationToken ct)
    {
        // 1. Authorization gate (middleware) before validation.
        var decision = await _gate.AuthorizeAsync(tool, args, ct);
        if (!decision.Allowed)
            return decision.ErrorResult ??
                   ToolResult.Error($"authorization denied: {decision.Reason}");

        // 2. Registry: excluded / not-allowlisted / unknown tools are
        // unknown to FastMCP.
        if (!IsToolEnabled(tool))
            return ToolResult.Error($"Unknown tool: {tool}");

        // 3. Schema validation + coercion + defaults.
        var normalized = (JsonObject)args.DeepClone();
        var validationError = ValidateArguments(tool, normalized);
        if (validationError != null)
            return ToolResult.Error(
                $"Error calling tool '{tool}': {validationError}");

        if (tool == "Batch")
            return await BatchAsync(normalized, ct);
        if (tool == "ControlStatus")
            return await InvokeToolAsync(tool, normalized, ct);

        // 4. Desktop ownership.
        if (!_config.ControlEnabled && tool != "Terminal")
        {
            // Explicit opt-out: keep calls serialized, without a lease.
            // Terminal is exempt so a long send/wait never blocks other
            // sessions or other tools; same-session sends serialize
            // inside TerminalSessions instead.
            await _disabledControlLock.WaitAsync(ct);
            try
            {
                return await InvokeToolAsync(tool, normalized, ct);
            }
            finally
            {
                _disabledControlLock.Release();
            }
        }
        if (!decision.NeedsControl)
            return await InvokeToolAsync(tool, normalized, ct);

        IControlLease lease;
        var holdForBatch = false;
        try
        {
            lease = await _control.AcquireAsync(true, ct);
            ControlState.SetCurrent(lease);
            // Inside a Batch, keep the first control lease until the
            // Batch ends; nested acquisitions are refcounted by the
            // control area and released per step.
            var hold = CurrentBatchHold.Value;
            if (hold != null && hold.Lease == null)
            {
                hold.Lease = lease;
                holdForBatch = true;
            }
        }
        catch (ControlDeniedException ex)
        {
            return ControlErrorResult(ex.Code, ex.Status);
        }
        using (holdForBatch ? null : lease)
        {
            try
            {
                ControlState.CheckpointCurrent();
                return await InvokeToolAsync(tool, normalized, ct);
            }
            catch (ControlDeniedException ex)
            {
                return ControlErrorResult(ex.Code, ex.Status);
            }
            catch (ControlPreemptedException ex)
            {
                var status = _control.StatusJson();
                status["executed_steps"] = ex.ExecutedSteps;
                return ControlErrorResult(ex.Code, status);
            }
        }
    }

    private static ToolResult ControlErrorResult(string code,
        JsonObject status)
    {
        var payload = new JsonObject
        {
            ["code"] = code,
            ["status"] = status.DeepClone(),
        };
        return new ToolResult
        {
            IsError = true,
            ErrorCode = code,
            Content =
            {
                ContentBlock.OfText(
                    ToolResult.PyJson(payload)),
            },
        };
    }

    private async Task<ToolResult> InvokeToolAsync(string tool,
        JsonObject args, CancellationToken ct)
    {
        try
        {
            return tool switch
            {
                "ControlStatus" => System.ControlStatus(args),
                "DisplayInventory" => System.DisplayInventory(args),
                "PowerShell" => await PowerShellWithProgressAsync(args, ct),
                "FileSystem" => System.FileSystem(args),
                "Process" => System.ProcessTool(args),
                "Registry" => await System.RegistryTool(args),
                "Terminal" => await System.Terminal(args),
                "Clipboard" => System.ClipboardTool(args),
                "Notification" => await System.Notification(args),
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
                _ => ToolResult.Error($"Unknown tool: {tool}"),
            };
        }
        catch (ControlDeniedException)
        {
            throw;
        }
        catch (ControlPreemptedException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // FastMCP wraps tool exceptions as an error result whose
            // text is the exception message (structured JSON errors
            // keep their code).
            var result = ToolResult.Error(ex.Message);
            result.ErrorCode = ErrorCodeOf(ex);
            if (result.ErrorCode == ex.GetType().Name)
                result.ErrorCode = null;
            return result;
        }
    }

    private async Task<ToolResult> PowerShellWithProgressAsync(
        JsonObject args, CancellationToken ct)
    {
        var reporter = Progress.Reporter;
        if (reporter == null)
            return await System.PowerShell(args);
        var timeout = Args.IntOr(args, "timeout", 30);
        var task = System.PowerShell(args);
        var started = Stopwatch.StartNew();
        var ticks = 0;
        while (true)
        {
            ticks++;
            var wait = TimeSpan.FromSeconds(
                           ticks * Progress.IntervalSeconds) -
                       started.Elapsed;
            var finished = await Task.WhenAny(task,
                Task.Delay(wait > TimeSpan.Zero ? wait : TimeSpan.Zero, ct));
            if (finished == task) return await task;
            var elapsed = started.Elapsed.TotalSeconds;
            try
            {
                await reporter(Math.Round(elapsed, 1),
                    $"PowerShell command running for {elapsed:F0}s " +
                    $"(timeout {timeout}s); no output yet.");
            }
            catch
            {
                // A failed notification does not affect the command.
            }
        }
    }

    // ---- schema validation (pydantic-lax subset) ----

    internal static string? ValidateArguments(string tool, JsonObject args)
    {
        var schema = SchemaFor(tool);
        if (schema == null) return null;
        var properties = schema["properties"] as JsonObject ?? new JsonObject();
        if (schema["additionalProperties"] is JsonValue addl &&
            addl.TryGetValue<bool>(out var allowed) && !allowed)
        {
            foreach (var key in args.Select(kv => kv.Key).ToList())
                if (!properties.ContainsKey(key))
                    return $"validation error: unexpected argument '{key}'";
        }
        if (schema["required"] is JsonArray required)
        {
            foreach (var item in required)
            {
                var name = item!.GetValue<string>();
                if (!args.TryGetPropertyValue(name, out var value) ||
                    value == null)
                    return $"validation error: missing required argument '{name}'";
            }
        }
        foreach (var (name, propSchemaNode) in properties)
        {
            if (propSchemaNode is not JsonObject propSchema) continue;
            if (!args.TryGetPropertyValue(name, out var value))
            {
                if (propSchema.TryGetPropertyValue("default", out var def))
                    args[name] = def?.DeepClone();
                continue;
            }
            if (value == null)
            {
                if (!AllowsNull(propSchema))
                    return $"validation error: argument '{name}' must not be null";
                continue;
            }
            var error = CoerceValue(name, propSchema, value,
                out var coerced);
            if (error != null) return error;
            if (coerced != null) args[name] = coerced;
        }
        return null;
    }

    private static bool AllowsNull(JsonObject schema)
    {
        if (schema["type"] is JsonValue t &&
            t.TryGetValue<string>(out var type) && type == "null")
            return true;
        if (schema["anyOf"] is JsonArray anyOf)
            return anyOf.Any(s => s is JsonObject o && AllowsNull(o));
        return false;
    }

    private static string? CoerceValue(string name, JsonObject schema,
        JsonNode value, out JsonNode? coerced)
    {
        coerced = null;
        if (schema["enum"] is JsonArray enumValues)
        {
            var match = enumValues.Any(e =>
                JsonNode.DeepEquals(e, value));
            if (!match)
                return $"validation error: argument '{name}' must be one of " +
                       string.Join(", ", enumValues.Select(e =>
                           e?.ToJsonString() ?? "null"));
        }
        if (schema["anyOf"] is JsonArray anyOf)
        {
            string? lastError = null;
            foreach (var option in anyOf)
            {
                if (option is not JsonObject optionSchema) continue;
                if (AllowsNull(optionSchema) &&
                    optionSchema.Count == 1)
                    continue;
                var error = CoerceValue(name, optionSchema, value,
                    out var optionCoerced);
                if (error == null)
                {
                    coerced = optionCoerced;
                    return null;
                }
                lastError = error;
            }
            return lastError ??
                   $"validation error: argument '{name}' has the wrong type";
        }
        var type = schema["type"] is JsonValue tv &&
                   tv.TryGetValue<string>(out var typeText)
            ? typeText
            : null;
        switch (type)
        {
            case null:
                return null;
            case "string":
                return value is JsonValue sv &&
                       sv.TryGetValue<string>(out _)
                    ? null
                    : $"validation error: argument '{name}' must be a string";
            case "boolean":
            {
                // pydantic lax bool: bool, "true"/"false"/"1"/"0"/
                // "yes"/"no"/"on"/"off", 1/0.
                if (value is JsonValue bv)
                {
                    if (bv.TryGetValue<bool>(out _)) return null;
                    if (bv.TryGetValue<string>(out var bs))
                    {
                        switch (bs.Trim().ToLowerInvariant())
                        {
                            case "true" or "1" or "yes" or "on":
                                coerced = true;
                                return null;
                            case "false" or "0" or "no" or "off":
                                coerced = false;
                                return null;
                        }
                    }
                    if (bv.TryGetValue<long>(out var bl) && bl is 0 or 1)
                    {
                        coerced = bl == 1;
                        return null;
                    }
                }
                return $"validation error: argument '{name}' must be a boolean";
            }
            case "integer":
            {
                try
                {
                    var parsed = Args.ParseLong(value, name);
                    coerced = parsed is >= int.MinValue and <= int.MaxValue
                        ? (int)parsed : parsed;
                    return CheckMinimum(name, schema, parsed);
                }
                catch (ArgumentException)
                {
                    return $"validation error: argument '{name}' must be an integer";
                }
            }
            case "number":
            {
                try
                {
                    var parsed = Args.ParseDouble(value, name);
                    if (!double.IsFinite(parsed))
                        return $"validation error: argument '{name}' must be a finite number";
                    coerced = parsed;
                    return CheckMinimum(name, schema, parsed);
                }
                catch (ArgumentException)
                {
                    return $"validation error: argument '{name}' must be a number";
                }
            }
            case "array":
            {
                if (value is not JsonArray arr)
                    return $"validation error: argument '{name}' must be an array";
                if (schema["items"] is JsonObject itemSchema &&
                    itemSchema.Count > 0)
                {
                    var rebuilt = new JsonArray();
                    foreach (var item in arr)
                    {
                        if (item == null)
                        {
                            rebuilt.Add(null);
                            continue;
                        }
                        var error = CoerceValue(name, itemSchema, item,
                            out var itemCoerced);
                        if (error != null) return error;
                        rebuilt.Add(itemCoerced ?? item.DeepClone());
                    }
                    coerced = rebuilt;
                }
                return null;
            }
            case "object":
                return value is JsonObject
                    ? null
                    : $"validation error: argument '{name}' must be an object";
            case "null":
                return $"validation error: argument '{name}' must be null";
            default:
                return null;
        }
    }

    private static string? CheckMinimum(string name, JsonObject schema,
        double value)
    {
        if (schema["minimum"] is JsonValue min &&
            min.TryGetValue<double>(out var minimum) && value < minimum)
            return $"validation error: argument '{name}' must be >= {minimum.ToString(CultureInfo.InvariantCulture)}";
        return null;
    }

    // ---- Batch (py tools/batch.py) ----

    private const int MaxBatchCalls = 50;

    private sealed class BatchTimeoutException(string message,
        bool started = true) : Exception(message)
    {
        public bool Started { get; } = started;
    }

    private static int? ValidateCharLimit(string name, JsonNode? value)
    {
        if (value == null) return null;
        int limit;
        try { limit = Args.ParseInt(value, name); }
        catch (ArgumentException)
        {
            throw new ArgumentException(
                $"{name} must be a positive integer number of characters");
        }
        if (limit <= 0)
            throw new ArgumentException(
                $"{name} must be a positive integer number of characters");
        return limit;
    }

    private static (string Text, bool Truncated) Truncate(string text,
        int? limit)
    {
        if (limit == null || text.Length <= limit.Value)
            return (text, false);
        return (text[..limit.Value] +
                $"…<truncated, {text.Length} chars total>", true);
    }

    private static int? Remaining(int? budget, int used) =>
        budget == null ? null : Math.Max(budget.Value - used, 0);

    private static (JsonArray Items, int Used) ContentSummary(
        List<ContentBlock> content, int? budget, bool includeBinary)
    {
        var items = new JsonArray();
        var used = 0;
        foreach (var block in content)
        {
            if (block.Type == "text")
            {
                var (text, truncated) = Truncate(block.Text ?? "",
                    Remaining(budget, used));
                used += text.Length;
                var item = new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = text,
                };
                if (truncated) item["truncated"] = true;
                items.Add(item);
            }
            else if (block.Type is "image" or "audio")
            {
                var data = block.Data ?? "";
                var item = new JsonObject
                {
                    ["type"] = block.Type,
                    ["mime_type"] = block.MimeType,
                    ["approx_bytes"] = data.Length * 3 / 4,
                };
                if (includeBinary)
                {
                    item["data"] = data;
                }
                else
                {
                    item["omitted"] = true;
                    item["note"] = "binary payload omitted in Batch; pass " +
                                   "include_binary_payloads=true or call the tool directly";
                }
                items.Add(item);
            }
            else
            {
                items.Add(new JsonObject
                {
                    ["type"] = block.Type,
                    ["omitted"] = true,
                });
            }
        }
        return (items, used);
    }

    private static (JsonObject Payload, int Used) ResultPayload(
        ToolResult result, int? budget, bool includeBinary)
    {
        var structured = result.Structured;
        var texts = result.Content.Where(c => c.Type == "text")
            .Select(c => c.Text ?? "").ToList();
        if (structured is JsonObject obj && obj.Count == 1 &&
            obj.TryGetPropertyValue("result", out var inner))
        {
            structured = inner;
            if (structured is JsonValue iv &&
                iv.TryGetValue<string>(out var innerText) &&
                texts.Count > 0 && innerText == texts[0])
                structured = null;
        }
        var payload = new JsonObject();
        var used = 0;
        if (structured != null)
        {
            var rendered = ToolResult.PyJson(structured);
            if (budget == null || rendered.Length <= budget.Value)
            {
                payload["structured"] = structured.DeepClone();
                used += rendered.Length;
            }
            else
            {
                var (text, _) = Truncate(rendered, budget);
                payload["structured_text"] = text;
                payload["truncated"] = true;
                used += text.Length;
            }
        }
        var nonText = result.Content.Where(c => c.Type != "text").ToList();
        if (structured == null && texts.Count > 0)
        {
            var joined = string.Join("\n", texts);
            var (text, truncated) = Truncate(joined, Remaining(budget, used));
            payload["text"] = text;
            used += text.Length;
            if (truncated) payload["truncated"] = true;
        }
        if (nonText.Count > 0)
        {
            var (items, extra) = ContentSummary(nonText,
                Remaining(budget, used), includeBinary);
            payload["content"] = items;
            used += extra;
        }
        return (payload, used);
    }

    private static (bool Found, JsonNode? Value) LookupPath(JsonNode? data,
        string path)
    {
        var current = data;
        foreach (var segment in path.Split('.'))
        {
            if (current is JsonObject obj &&
                obj.TryGetPropertyValue(segment, out var next))
            {
                current = next;
            }
            else if (current is JsonArray arr &&
                     int.TryParse(segment, out var index) &&
                     segment.All(char.IsDigit))
            {
                if (index >= arr.Count) return (false, null);
                current = arr[index];
            }
            else
            {
                return (false, null);
            }
        }
        return (true, current);
    }

    private static JsonNode? ExpectationData(ToolResult result)
    {
        var structured = result.Structured;
        if (structured is JsonObject obj && obj.Count == 1 &&
            obj.TryGetPropertyValue("result", out var inner))
            structured = inner;
        if (structured != null) return structured;
        var texts = result.Content.Where(c => c.Type == "text")
            .Select(c => c.Text ?? "").ToList();
        if (texts.Count == 1)
        {
            try { return JsonNode.Parse(texts[0]); }
            catch { return JsonValue.Create(texts[0]); }
        }
        return JsonValue.Create(string.Join("\n", texts));
    }

    private static string PyRepr(JsonNode? node) => node switch
    {
        null => "None",
        JsonValue v when v.TryGetValue<string>(out var s) =>
            $"'{s.Replace("\\", "\\\\").Replace("'", "\\'")}'",
        JsonValue v when v.TryGetValue<bool>(out var b) =>
            b ? "True" : "False",
        _ => node.ToJsonString(ToolResult.CompactJson),
    };

    internal static string? CheckExpectation(JsonNode? expect,
        ToolResult result)
    {
        if (expect == null) return null;
        var data = ExpectationData(result);
        var serialized = data is JsonValue dv &&
                         dv.TryGetValue<string>(out var dataText)
            ? dataText
            : ToolResult.PyJson(data);
        string? contains = null;
        JsonObject? fields = null;
        if (expect is JsonValue ev && ev.TryGetValue<string>(out var expectText))
        {
            contains = expectText;
        }
        else if (expect is JsonObject expectObj)
        {
            if (expectObj.ContainsKey("contains") ||
                expectObj.ContainsKey("fields"))
            {
                if (expectObj.TryGetPropertyValue("contains", out var c) &&
                    c != null)
                {
                    if (c is JsonValue cv &&
                        cv.TryGetValue<string>(out var containsText))
                        contains = containsText;
                    else
                        return "expect.contains must be a string";
                }
                if (expectObj.TryGetPropertyValue("fields", out var f) &&
                    f != null)
                {
                    if (f is JsonObject fieldsObj) fields = fieldsObj;
                    else
                        return "expect.fields must be an object of path -> expected value";
                }
            }
            else
            {
                fields = expectObj;
            }
        }
        else
        {
            return "expect must be a string or an object";
        }
        if (contains != null &&
            !serialized.Contains(contains, StringComparison.Ordinal))
        {
            var (excerpt, _) = Truncate(serialized, 500);
            return $"expected result to contain {PyRepr(JsonValue.Create(contains))}; got: {excerpt}";
        }
        if (fields != null)
        {
            foreach (var (path, expected) in fields)
            {
                var (found, actual) = LookupPath(data, path);
                if (!found)
                    return $"expected field '{path}' to be {PyRepr(expected)}; field is missing";
                if (!JsonEquals(actual, expected))
                    return $"expected field '{path}' to be {PyRepr(expected)}; got {PyRepr(actual)}";
            }
        }
        return null;
    }

    private static bool JsonEquals(JsonNode? actual, JsonNode? expected)
    {
        if (JsonNode.DeepEquals(actual, expected)) return true;
        // py 1 == 1.0 is True.
        return actual is JsonValue av && expected is JsonValue ev &&
               !av.TryGetValue<bool>(out _) && !ev.TryGetValue<bool>(out _) &&
               av.TryGetValue<double>(out var ad) &&
               ev.TryGetValue<double>(out var ed) && ad == ed;
    }

    private static JsonObject ErrorEntry(Exception ex, int? limit)
    {
        var message = ex.Message;
        // Match py exception type names in Batch error entries.
        var code = ex switch
        {
            ArgumentException => "ValueError",
            InvalidOperationException => "RuntimeError",
            _ => ex.GetType().Name,
        };
        try
        {
            if (JsonNode.Parse(message) is JsonObject parsed &&
                parsed["code"] is JsonValue codeValue &&
                codeValue.TryGetValue<string>(out var codeText) &&
                codeText.Length > 0)
                code = codeText;
        }
        catch { /* not JSON */ }
        var (text, truncated) = Truncate(message, limit);
        var entry = new JsonObject
        {
            ["code"] = code,
            ["message"] = text,
        };
        if (truncated) entry["truncated"] = true;
        return entry;
    }

    private async Task<ToolResult> BatchAsync(JsonObject args,
        CancellationToken ct)
    {
        // Validation errors raise like py run_batch ValueErrors: the
        // tool call itself errors.
        if (args["calls"] is not JsonArray calls || calls.Count == 0)
            return ToolResult.Error(
                "calls must be a non-empty list of {name, arguments?, expect?}");
        if (calls.Count > MaxBatchCalls)
            return ToolResult.Error(
                $"calls is limited to {MaxBatchCalls} per Batch; got {calls.Count}");
        double? timeout;
        int? perCallLimit;
        int? totalLimit;
        bool includeBinary;
        bool stopOnError;
        try
        {
            timeout = ValidateBatchTimeout(args["timeout_seconds"]);
            perCallLimit = ValidateCharLimit("max_text_chars_per_call",
                args["max_text_chars_per_call"]);
            totalLimit = ValidateCharLimit("max_total_text_chars",
                args["max_total_text_chars"]);
            if (args["include_binary_payloads"] is JsonValue ib &&
                !ib.TryGetValue<bool>(out _))
                throw new ArgumentException(
                    "include_binary_payloads must be a boolean");
            includeBinary = Args.Bool(args, "include_binary_payloads");
            stopOnError = Args.Bool(args, "stop_on_error", true);
        }
        catch (ArgumentException ex)
        {
            return ToolResult.Error(ex.Message);
        }

        var batchId = Convert.ToHexString(
            RandomNumberGenerator.GetBytes(2)).ToLowerInvariant();
        ConsoleLog.Log("batch",
            $"#{batchId} Batch start | " +
            ConsoleLog.DescribeToolCall("Batch", args));
        var batchStarted = Stopwatch.StartNew();
        var deadline = timeout != null
            ? DateTimeOffset.UtcNow + TimeSpan.FromSeconds(timeout.Value)
            : (DateTimeOffset?)null;

        var results = new JsonArray();
        int? stoppedAt = null;
        var timedOut = false;
        var totalUsed = 0;
        var hold = new BatchHold();
        var previousHold = CurrentBatchHold.Value;
        CurrentBatchHold.Value = hold;
        try
        {
            for (var index = 0; index < calls.Count; index++)
            {
                var call = calls[index] as JsonObject;
                var name = call?["name"] is JsonValue nv &&
                           nv.TryGetValue<string>(out var nameText)
                    ? nameText
                    : null;
                if (stoppedAt != null)
                {
                    ConsoleLog.Log("batch",
                        $"#{batchId} {index + 1}/{calls.Count} skipped | tool={name ?? "?"} | stopped_at_step={stoppedAt.Value + 1}");
                    results.Add(new JsonObject
                    {
                        ["index"] = index,
                        ["tool"] = name,
                        ["status"] = "skipped",
                        ["reason"] = timedOut
                            ? $"not executed: batch timed out at index {stoppedAt.Value}"
                            : $"not executed: batch stopped at index {stoppedAt.Value}",
                    });
                    continue;
                }

                var started = Stopwatch.StartNew();
                var entry = new JsonObject
                {
                    ["index"] = index,
                    ["tool"] = name,
                };
                using var stepScope = Killable.BeginStep();
                using var logScope = ConsoleLog.SetBatchStep(
                    batchId, index, calls.Count);
                try
                {
                    if (call == null || string.IsNullOrEmpty(name))
                        throw new ArgumentException(
                            "each call must be an object with a non-empty string 'name'");
                    if (name == "Batch")
                        throw new ArgumentException(
                            "Batch cannot call itself (recursive batch is not allowed)");
                    var arguments = call["arguments"] switch
                    {
                        null => new JsonObject(),
                        JsonObject obj => obj,
                        _ => throw new ArgumentException(
                            "'arguments' must be an object"),
                    };

                    if (hold.Lease != null)
                        ControlState.SetCurrent(hold.Lease);
                    var result = await RunBatchStepAsync(name, arguments,
                        deadline, timeout, index, ct);
                    if (result.IsError)
                    {
                        var texts = result.Content
                            .Where(c => c.Type == "text")
                            .Select(c => c.Text ?? "");
                        var message = string.Join("\n", texts);
                        throw new InvalidOperationException(
                            message.Length > 0
                                ? message
                                : $"{name} returned an error result");
                    }
                    var mismatch = CheckExpectation(call["expect"], result);
                    var budget = Remaining(totalLimit, totalUsed);
                    if (perCallLimit != null)
                        budget = budget == null
                            ? perCallLimit
                            : Math.Min(perCallLimit.Value, budget.Value);
                    var (resultPayload, used) = ResultPayload(result, budget,
                        includeBinary);
                    totalUsed += used;
                    if (mismatch != null)
                    {
                        entry["status"] = "error";
                        entry["error"] = new JsonObject
                        {
                            ["code"] = "EXPECT_MISMATCH",
                            ["message"] = mismatch,
                        };
                    }
                    else
                    {
                        entry["status"] = "ok";
                    }
                    entry["result"] = resultPayload;
                }
                catch (BatchTimeoutException ex)
                {
                    timedOut = true;
                    entry["status"] = "error";
                    entry["error"] = new JsonObject
                    {
                        ["code"] = "TIMEOUT",
                        ["message"] = ex.Message,
                    };
                    entry["termination"] = ex.Started
                        ? await Killable.TerminateAsync(stepScope.Works)
                        : new JsonObject
                        {
                            ["cancelled"] = false,
                            ["killed"] = false,
                            ["still_running"] = false,
                            ["killable_work"] = new JsonArray(),
                            ["note"] = "step was not started; nothing to cancel or kill",
                        };
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    entry["status"] = "error";
                    entry["error"] = ErrorEntry(ex, perCallLimit);
                }
                entry["duration_ms"] = started.ElapsedMilliseconds;
                results.Add(entry);
                if (entry["status"]?.GetValue<string>() == "error" &&
                    (stopOnError || timedOut))
                    stoppedAt = index;
            }
        }
        finally
        {
            CurrentBatchHold.Value = previousHold;
            ControlState.SetCurrent(null);
            hold.Lease?.Dispose();
        }

        var ok = results.Count(r =>
            r!["status"]?.GetValue<string>() == "ok");
        var failed = results.Count(r =>
            r!["status"]?.GetValue<string>() == "error");
        var skipped = results.Count(r =>
            r!["status"]?.GetValue<string>() == "skipped");
        ConsoleLog.Log("batch",
            $"#{batchId} Batch done | ok={ok} | failed={failed} | skipped={skipped}" +
            (stoppedAt != null ? $" | stopped_at_step={stoppedAt.Value + 1}" : "") +
            (timedOut ? " | timed_out=true" : "") +
            $" ({batchStarted.ElapsedMilliseconds}ms)");

        var payload = new JsonObject
        {
            ["results"] = results,
            ["stop_on_error"] = stopOnError,
            ["timeout_seconds"] = timeout,
            ["max_text_chars_per_call"] = perCallLimit,
            ["max_total_text_chars"] = totalLimit,
            ["include_binary_payloads"] = includeBinary,
            ["timed_out"] = timedOut,
            ["elapsed_ms"] = batchStarted.ElapsedMilliseconds,
            ["stopped_at"] = stoppedAt,
            ["completed"] = ok,
            ["failed"] = failed,
            ["skipped"] = skipped,
        };
        return ToolResult.StructuredResult(payload);
    }

    private static double? ValidateBatchTimeout(JsonNode? value)
    {
        if (value == null) return null;
        double timeout;
        try { timeout = Args.ParseDouble(value, "timeout_seconds"); }
        catch (ArgumentException)
        {
            throw new ArgumentException(
                "timeout_seconds must be a positive number of seconds");
        }
        if (!double.IsFinite(timeout) || timeout <= 0)
            throw new ArgumentException(
                "timeout_seconds must be a positive number of seconds");
        return timeout;
    }

    /// <summary>
    /// Run one Batch step under the whole-batch deadline. On expiry the
    /// step is cancelled; an open approval prompt is not closed by the
    /// timeout — the result returns only after the prompt resolves, and
    /// that sub-call is then not executed (the gate rethrows the
    /// cancellation after the prompt thread returns).
    /// </summary>
    private async Task<ToolResult> RunBatchStepAsync(string name,
        JsonObject arguments, DateTimeOffset? deadline, double? timeout,
        int index, CancellationToken ct)
    {
        if (deadline == null)
            return await CallAsync(name, arguments, ct);
        if (DateTimeOffset.UtcNow >= deadline.Value)
            throw new BatchTimeoutException(
                $"batch timeout of {timeout:g}s exceeded before step {index} started",
                started: false);
        using var stepCts =
            CancellationTokenSource.CreateLinkedTokenSource(ct);
        stepCts.CancelAfter(deadline.Value - DateTimeOffset.UtcNow);
        // Run on a worker so a blocking synchronous tool cannot hold
        // the Batch past its deadline; cancellation is delivered via
        // the token and the abandoned result is discarded (py cancels
        // the task while the worker thread may keep running).
        var stepTask = Task.Run(
            () => CallAsync(name, arguments, stepCts.Token));
        try
        {
            return await stepTask.WaitAsync(
                deadline.Value - DateTimeOffset.UtcNow, ct);
        }
        catch (TimeoutException)
        {
            _ = stepTask.ContinueWith(
                t => { _ = t.Exception; },
                TaskContinuationOptions.OnlyOnFaulted);
            if (_gate.PromptOpen)
            {
                // An open approval prompt is not closed by the timeout:
                // return only after it resolves; the sub-call is then
                // not executed.
                try { await stepTask; }
                catch { /* cancellation after prompt resolution */ }
            }
            throw new BatchTimeoutException(
                $"batch timeout of {timeout:g}s exceeded during step {index}");
        }
        catch (OperationCanceledException)
            when (!ct.IsCancellationRequested &&
                  DateTimeOffset.UtcNow >= deadline.Value)
        {
            throw new BatchTimeoutException(
                $"batch timeout of {timeout:g}s exceeded during step {index}");
        }
    }
}

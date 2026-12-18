using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

// WindowsMcpCs agent client. Platform-independent (net10.0).
// Endpoint, bearer token and timeout come from arguments, environment, or a
// JSON config file (--config). Nothing is hardcoded.
// Credential source: by default the token is read from the client config
// file (like the server reads auth_key from its config file), falling back
// to the environment token. Works for any agent.
// With --credential-source muse-connector the client instead asks the Muse
// connector auth socket for a surrogate value and sends it as the bearer
// token; the Muse runtime swaps in the real key on the way out, so this
// client never sees the real key. That mode only works inside Muse.
// Timeout: default 300 seconds per request; change with --timeout-seconds.
// The client never polls: one HTTP request is held by the server until the
// tool completes and this process event-waits on the socket response.
// Terminal run/result get an HTTP limit longer than the server completion
// timeout unless the caller explicitly set a shorter one (then it warns).
// A lost Terminal run response is recovered with Terminal result from the
// pre-run offset; the command is never re-sent. Independent calls can
// run concurrently in this one process with the parallel command;
// sequential work stays sequential calls or the server Batch tool.
// Results go to stdout by default; --result-file writes the full result
// atomically to a file and prints only a path/size/success summary.
// Long Terminal results are segmented: VM background commands were
// observed SIGTERM-killed at about 607 seconds (not a guaranteed
// limit), so one HTTP wait is kept to a changeable segment
// (--result-segment-seconds, default 240) and renewed with Terminal
// result from the same offset until the caller's total timeout. Renewal
// never re-executes the command. Output paging: when the caller did
// not set max_output_chars, a truncated Terminal run/result segment
// (has_more) is followed with result queries from next_offset and the
// segments are assembled into the full output. An explicit
// max_output_chars is the caller's own cap: it is respected, never
// paged past, and truncated/next_offset are reported as returned.
// Batch gets the same treatment: a Terminal run/result step whose
// timeout exceeds one segment is taken out of the server Batch and
// run through the segmented path above, the remaining steps run as
// server Batch chunks in the original order, and short Terminal
// steps inside a chunk are assembled from their has_more segments
// after the chunk returns. An explicit Batch timeout_seconds or
// max_text cap keeps the one-request server Batch semantics
// (including its timeout kill) and is not decomposed.
internal static class Program
{
    private const int DefaultTimeoutSeconds = 300;
    private const int DefaultResultSegmentSeconds = 240;

    private static async Task<int> Main(string[] args)
    {
        string? resolvedToken = null;
        try
        {
            var opt = Options.Parse(args);
            resolvedToken = await opt.ResolveTokenAsync();
            using var client = new McpClient(opt.Endpoint, resolvedToken, opt.TimeoutSeconds, opt.Proxy);
            if (opt.ResultFile is not null && File.Exists(opt.ResultFile) &&
                !opt.OverwriteResult)
                throw new ArgumentException(
                    $"result file already exists: {opt.ResultFile} " +
                    "(pass --overwrite-result to replace it)");
            switch (opt.Command)
            {
                case "list-tools":
                    await client.InitializeAsync();
                    await EmitResultAsync(opt,
                        (await client.SendAsync("tools/list", new JsonObject())).ToJsonString(),
                        success: true, resolvedToken);
                    return 0;
                case "call-tool":
                {
                    var name = opt.Required("name");
                    var arguments = await ReadJsonFileAsync(opt.Required("arguments-file")) as JsonObject
                        ?? throw new ArgumentException("arguments must be a JSON object");
                    await client.InitializeAsync();
                    var result = await CallToolAsync(client, opt, name, arguments);
                    await EmitResultAsync(opt, result.ToJsonString(),
                        !IsError(result), resolvedToken);
                    return IsError(result) ? 1 : 0;
                }
                case "batch":
                {
                    // Calls the server Batch tool: sequential steps, stop on error
                    // unless the calls file says otherwise.
                    var calls = await ReadJsonFileAsync(opt.Required("calls-file"))
                        ?? throw new ArgumentException("calls file is empty");
                    var arguments = calls is JsonArray
                        ? new JsonObject { ["calls"] = calls }
                        : calls as JsonObject ?? throw new ArgumentException("calls must be a JSON array or object");
                    await client.InitializeAsync();
                    var result = await CallBatchAsync(client, opt, arguments);
                    await EmitResultAsync(opt, result.ToJsonString(),
                        !IsError(result), resolvedToken);
                    return IsError(result) ? 1 : 0;
                }
                case "parallel":
                {
                    // Independent calls only: the caller declares by using
                    // this command that the calls do not depend on each
                    // other. They run concurrently in this one process;
                    // results keep submission order and a failure does
                    // not hide the other results.
                    var calls = await ReadJsonFileAsync(opt.Required("calls-file")) as JsonArray
                        ?? throw new ArgumentException(
                            "parallel calls file must be a JSON array of {name, arguments}");
                    if (calls.Count == 0)
                        throw new ArgumentException("parallel calls file must not be empty");
                    var parsed = new List<(string Name, JsonObject Arguments)>();
                    foreach (var entry in calls)
                    {
                        var obj = entry as JsonObject
                            ?? throw new ArgumentException(
                                "parallel call entry must be an object {name, arguments}");
                        var callName = obj["name"] is JsonValue nv &&
                            nv.TryGetValue<string>(out var cn) && cn.Length > 0
                            ? cn
                            : throw new ArgumentException(
                                "parallel call entry needs a non-empty string name");
                        var callArgs = obj["arguments"] switch
                        {
                            null => new JsonObject(),
                            JsonObject o => (JsonObject)o.DeepClone(),
                            _ => throw new ArgumentException(
                                "parallel call arguments must be a JSON object"),
                        };
                        parsed.Add((callName, callArgs));
                    }
                    await client.InitializeAsync();
                    var entries = await Task.WhenAll(parsed.Select(
                        async (call, index) =>
                        {
                            try
                            {
                                var result = await CallToolAsync(
                                    client, opt, call.Name,
                                    (JsonObject)call.Arguments.DeepClone());
                                return new JsonObject
                                {
                                    ["index"] = index,
                                    ["name"] = call.Name,
                                    ["status"] = IsError(result) ? "error" : "ok",
                                    ["result"] = result,
                                };
                            }
                            catch (Exception ex)
                            {
                                return new JsonObject
                                {
                                    ["index"] = index,
                                    ["name"] = call.Name,
                                    ["status"] = "error",
                                    ["error"] = Redact(ex.Message, resolvedToken),
                                };
                            }
                        }));
                    var failed = entries.Count(e =>
                        e["status"]!.GetValue<string>() == "error");
                    var combined = new JsonObject
                    {
                        ["results"] = new JsonArray(entries
                            .Select(e => (JsonNode)e).ToArray()),
                        ["completed"] = entries.Length - failed,
                        ["failed"] = failed,
                    };
                    await EmitResultAsync(opt, combined.ToJsonString(),
                        failed == 0, resolvedToken,
                        new JsonObject
                        {
                            ["completed"] = entries.Length - failed,
                            ["failed"] = failed,
                        });
                    return failed == 0 ? 0 : 1;
                }
                case "upload":
                    return await client.UploadAsync(opt.Required("local-path"), opt.Required("remote-path"), opt.Has("overwrite"));
                case "download":
                    return await client.DownloadAsync(opt.Required("remote-path"), opt.Required("local-path"));
                case "upload-many":
                    return await client.UploadManyAsync(opt.Required("manifest-file"), opt.Has("overwrite"));
                case "download-many":
                    return await client.DownloadManyAsync(opt.Required("manifest-file"));
                default:
                    Console.Error.WriteLine(Usage);
                    return 2;
            }
        }
        catch (Exception ex)
        {
            var chain = new List<string>();
            for (var e = ex; e is not null; e = e.InnerException) chain.Add(e.Message);
            Console.Error.WriteLine($"error: {Redact(string.Join(": ", chain), resolvedToken)}");
            return 1;
        }
    }

    internal static string Redact(string text, string? secret) =>
        string.IsNullOrEmpty(secret) ? text : text.Replace(secret, "<redacted>", StringComparison.Ordinal);

    private static bool IsError(JsonObject result) =>
        result["isError"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    // Full result to stdout by default. With --result-file the full
    // result is written atomically (temporary file beside the target,
    // moved over only when complete; existing files are refused unless
    // --overwrite-result) and stdout carries only the summary.
    private static async Task EmitResultAsync(Options opt, string resultJson,
        bool success, string? secret, JsonObject? summaryExtra = null)
    {
        var text = Redact(resultJson, secret);
        if (opt.ResultFile is null)
        {
            Console.WriteLine(text);
            return;
        }
        var full = Path.GetFullPath(opt.ResultFile);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var temp = full + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllTextAsync(temp, text + "\n",
                new UTF8Encoding(false));
            File.Move(temp, full, overwrite: opt.OverwriteResult);
        }
        catch (IOException) when (File.Exists(full) && !opt.OverwriteResult)
        {
            throw new ArgumentException(
                $"result file already exists: {opt.ResultFile} " +
                "(pass --overwrite-result to replace it)");
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
        var summary = new JsonObject
        {
            ["result_file"] = full,
            ["size"] = new FileInfo(full).Length,
            ["success"] = success,
        };
        if (summaryExtra is not null)
            foreach (var (key, value) in summaryExtra)
                summary[key] = value?.DeepClone();
        Console.WriteLine(summary.ToJsonString());
    }

    private static double? NumberArg(JsonObject args, string name) =>
        args[name] is JsonValue v
            ? v.TryGetValue<double>(out var d) ? d
                : v.TryGetValue<long>(out var l) ? l : null
            : null;

    private static bool IsTerminalResultCall(string name, JsonObject args,
        out string mode, out double serverTimeout)
    {
        mode = "";
        serverTimeout = 300;
        if (name != "Terminal") return false;
        mode = args["mode"] is JsonValue mv &&
            mv.TryGetValue<string>(out var m) ? m.Trim().ToLowerInvariant() : "";
        if (mode is not ("run" or "result")) return false;
        serverTimeout = NumberArg(args, "timeout_seconds")
            ?? NumberArg(args, "wait_seconds") ?? 300;
        return true;
    }

    private static int HttpTimeoutFor(Options opt, double serverTimeout,
        string what)
    {
        if (opt.TimeoutExplicit)
        {
            if (opt.TimeoutSeconds <= serverTimeout)
                Console.Error.WriteLine(
                    $"warning: explicit client timeout {opt.TimeoutSeconds}s " +
                    $"is not longer than the server {what} timeout " +
                    $"{serverTimeout}s; the response may be lost and " +
                    "recovery will use Terminal result without re-sending");
            return opt.TimeoutSeconds;
        }
        var needed = (long)Math.Ceiling(serverTimeout) + 30;
        return (int)Math.Clamp(Math.Max(opt.TimeoutSeconds, needed),
            1, int.MaxValue / 1000);
    }

    private static bool ResultCompleted(JsonObject result)
    {
        if (result["structuredContent"] is JsonObject structured &&
            structured["completed"] is JsonValue cv &&
            cv.TryGetValue<bool>(out var completed))
            return completed;
        if (result["content"] is JsonArray content)
            foreach (var block in content)
                if (block?["text"] is JsonValue tv &&
                    tv.TryGetValue<string>(out var text))
                {
                    try
                    {
                        if (JsonNode.Parse(text) is JsonObject parsed &&
                            parsed["completed"] is JsonValue pv &&
                            pv.TryGetValue<bool>(out var parsedCompleted))
                            return parsedCompleted;
                    }
                    catch { /* not JSON text */ }
                }
        return false;
    }

    // Segmented Terminal result: each HTTP request waits at most one
    // segment; renewal re-issues wait from the same offset (never the
    // command) until the total timeout. A transport failure between
    // segments retries the same wait while total time remains.
    private static async Task<JsonObject> SegmentedResultAsync(
        McpClient client, Options opt, string sessionId, int? offset,
        double totalTimeoutSeconds, string? commandId = null,
        JsonNode? maxOutputChars = null)
    {
        var deadline = DateTimeOffset.UtcNow +
            TimeSpan.FromSeconds(totalTimeoutSeconds);
        JsonObject? last = null;
        while (true)
        {
            var remaining = (deadline - DateTimeOffset.UtcNow).TotalSeconds;
            if (remaining <= 0)
            {
                if (last is not null) return last;
                remaining = Math.Min(opt.ResultSegmentSeconds,
                    totalTimeoutSeconds);
            }
            var segment = Math.Min(opt.ResultSegmentSeconds, remaining);
            try
            {
                last = await client.SendAsync("tools/call",
                    new JsonObject
                    {
                        ["name"] = "Terminal",
                        ["arguments"] = ResultArguments(sessionId,
                            offset, segment, commandId,
                            maxOutputChars),
                    },
                    timeoutSeconds: HttpTimeoutFor(opt, segment,
                        "Terminal result segment"));
            }
            catch (McpClient.TransportException ex)
            {
                if (DateTimeOffset.UtcNow >= deadline) throw;
                Console.Error.WriteLine(
                    $"warning: Terminal result connection lost " +
                    $"({ex.Message}); renewing result from offset {offset} " +
                    "without re-executing the command");
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(1,
                    Math.Max(0.01,
                        (deadline - DateTimeOffset.UtcNow).TotalSeconds))));
                continue;
            }
            if (ResultCompleted(last)) return last;
            if (DateTimeOffset.UtcNow >= deadline) return last;
        }
    }

    private static JsonObject ResultArguments(string sessionId,
        int? offset, double timeoutSeconds, string? commandId,
        JsonNode? maxOutputChars)
    {
        var args = new JsonObject
        {
            ["mode"] = "result",
            ["session_id"] = sessionId,
            ["timeout_seconds"] = timeoutSeconds,
        };
        if (offset is not null) args["offset"] = offset.Value;
        if (commandId is not null) args["command_id"] = commandId;
        if (maxOutputChars is not null)
            args["max_output_chars"] = maxOutputChars.DeepClone();
        return args;
    }

    private static JsonObject? StructuredOf(JsonObject result) =>
        result["structuredContent"] as JsonObject;

    private static bool BoolField(JsonObject obj, string name) =>
        obj[name] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    private static int? IntField(JsonObject obj, string name) =>
        obj[name] is JsonValue v && v.TryGetValue<int>(out var i)
            ? i : null;

    // Assemble paged Terminal output when the caller set no explicit
    // max_output_chars: follow next_offset with result queries until
    // has_more is false. A transport failure on a page retries the
    // same offset (the command is never re-executed). An explicit
    // caller cap is respected by the caller of this helper, which
    // simply does not invoke assembly in that case. Returns the
    // assembled output, or null when there was nothing to page.
    private static async Task<string?> AssembleStructuredAsync(
        McpClient client, Options opt, string sessionId,
        string? commandId, JsonObject structured)
    {
        if (!BoolField(structured, "has_more")) return null;
        var output = new StringBuilder(
            structured["output"]?.GetValue<string>() ?? "");
        var outputLost = BoolField(structured, "output_lost");
        while (BoolField(structured, "has_more"))
        {
            var next = IntField(structured, "next_offset")
                ?? throw new InvalidOperationException(
                    "Terminal result has_more without next_offset; " +
                    "cannot page the remaining output");
            var page = await SegmentedResultAsync(client, opt,
                sessionId, next,
                Math.Max(opt.ResultSegmentSeconds, 30), commandId);
            var pageStructured = StructuredOf(page)
                ?? throw new InvalidOperationException(
                    "Terminal result page carries no structuredContent");
            var pageNext = IntField(pageStructured, "next_offset");
            if (BoolField(pageStructured, "has_more") &&
                (pageNext is null || pageNext <= next))
                throw new InvalidOperationException(
                    "Terminal result paging did not advance " +
                    $"next_offset past {next}");
            output.Append(
                pageStructured["output"]?.GetValue<string>() ?? "");
            outputLost |= BoolField(pageStructured, "output_lost");
            foreach (var key in new[]
                     {
                         "next_offset", "has_more", "output_end_offset",
                         "completion_offset", "completed", "timed_out",
                         "running", "command_exit_code",
                         "command_state", "already_delivered",
                         "consume_cursor", "output_offset",
                     })
                if (pageStructured[key] is { } value)
                    structured[key] = value.DeepClone();
            structured["output"] = output.ToString();
            structured["truncated"] = outputLost;
            structured["output_lost"] = outputLost;
            structured["assembled_pages"] =
                (IntField(structured, "assembled_pages") ?? 1) + 1;
        }
        return output.ToString();
    }

    private static async Task<JsonObject> AssemblePagedOutputAsync(
        McpClient client, Options opt, string sessionId,
        string? commandId, JsonObject result)
    {
        var structured = StructuredOf(result);
        if (structured is null) return result;
        var output = await AssembleStructuredAsync(client, opt,
            sessionId, commandId, structured);
        if (output is null) return result;
        var outputLost = BoolField(structured, "output_lost");
        // Mirror the assembled output into the text content block,
        // which carries the same JSON result.
        if (result["content"] is JsonArray content)
            foreach (var block in content)
                if (block is JsonObject blockObj &&
                    blockObj["text"] is JsonValue tv &&
                    tv.TryGetValue<string>(out var text))
                {
                    try
                    {
                        if (JsonNode.Parse(text) is JsonObject parsed &&
                            parsed.ContainsKey("output"))
                        {
                            parsed["output"] = output;
                            parsed["next_offset"] =
                                structured["next_offset"]?.DeepClone();
                            parsed["has_more"] = false;
                            parsed["truncated"] = outputLost;
                            parsed["output_lost"] = outputLost;
                            blockObj["text"] = parsed.ToJsonString();
                        }
                    }
                    catch { /* not JSON text */ }
                }
        return result;
    }

    private static async Task<int> CaptureOffsetAsync(McpClient client,
        string sessionId)
    {
        var list = await client.SendAsync("tools/call",
            new JsonObject
            {
                ["name"] = "Terminal",
                ["arguments"] = new JsonObject { ["mode"] = "list" },
            });
        return ExtractOutputOffset(list, sessionId)
            ?? throw new InvalidOperationException(
                "list result carries no output_offset for the session");
    }

    private static async Task<JsonObject> CallToolAsync(McpClient client,
        Options opt, string name, JsonObject arguments)
    {
        // Batch through call-tool or parallel gets the same client
        // decomposition as the batch command.
        if (name == "Batch")
            return await CallBatchAsync(client, opt, arguments);
        var result = await CallToolCoreAsync(client, opt, name,
            arguments);
        // Explicit caller cap: respected, never paged past.
        if (arguments["max_output_chars"] is not null) return result;
        if (!IsTerminalResultCall(name, arguments, out _, out _))
            return result;
        string? sessionId = arguments["session_id"] is JsonValue sv &&
            sv.TryGetValue<string>(out var sid) ? sid : null;
        if (sessionId is null) return result;
        string? commandId = arguments["command_id"] is JsonValue cv &&
            cv.TryGetValue<string>(out var cid) && cid.Length > 0
            ? cid : StructuredOf(result)?["command_id"] is JsonValue rv &&
                rv.TryGetValue<string>(out var rid) ? rid : null;
        return await AssemblePagedOutputAsync(client, opt, sessionId,
            commandId, result);
    }

    private static async Task<JsonObject> CallToolCoreAsync(
        McpClient client, Options opt, string name,
        JsonObject arguments)
    {
        if (!IsTerminalResultCall(name, arguments, out var mode,
                out var serverTimeout) || serverTimeout <= 0)
            return await client.SendAsync("tools/call",
                new JsonObject { ["name"] = name, ["arguments"] = arguments });

        string? sessionId = arguments["session_id"] is JsonValue sv &&
            sv.TryGetValue<string>(out var sid) ? sid : null;
        var started = DateTimeOffset.UtcNow;

        if (mode == "result" && sessionId is not null &&
            serverTimeout > opt.ResultSegmentSeconds)
        {
            string? resultCommandId =
                arguments["command_id"] is JsonValue rcv &&
                rcv.TryGetValue<string>(out var rcid) && rcid.Length > 0
                    ? rcid : null;
            int? offset = NumberArg(arguments, "offset") is { } given
                ? (int)given
                : resultCommandId is not null
                    ? null
                    : await CaptureOffsetAsync(client, sessionId);
            return await SegmentedResultAsync(client, opt, sessionId,
                offset, serverTimeout, resultCommandId,
                arguments["max_output_chars"]);
        }

        var segmentedRun = mode == "run" && sessionId is not null &&
            serverTimeout > opt.ResultSegmentSeconds;
        var effectiveTimeout = segmentedRun
            ? opt.ResultSegmentSeconds : serverTimeout;
        var httpTimeout = HttpTimeoutFor(opt, effectiveTimeout,
            $"Terminal {mode}");
        int? preRunOffset = null;
        if (mode == "run" && sessionId is not null)
        {
            // Capture the offset before sending so a lost response can
            // be recovered with wait; if that is impossible, do not
            // send a command whose result could not be recovered.
            try
            {
                preRunOffset = await CaptureOffsetAsync(client, sessionId);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"cannot capture the pre-run offset for session " +
                    $"'{sessionId}' ({ex.Message}); the command was not sent");
            }
        }
        var runArguments = arguments;
        string? commandId = arguments["command_id"] is JsonValue cv &&
            cv.TryGetValue<string>(out var givenId) &&
            givenId.Length > 0 ? givenId : null;
        if (mode == "run" && sessionId is not null && commandId is null)
        {
            // Generate the id before sending so a lost response is
            // recovered by the same command_id, never by re-sending.
            commandId = Guid.NewGuid().ToString("N");
            runArguments = (JsonObject)arguments.DeepClone();
            runArguments["command_id"] = commandId;
        }
        if (segmentedRun)
        {
            if (ReferenceEquals(runArguments, arguments))
                runArguments = (JsonObject)arguments.DeepClone();
            runArguments["timeout_seconds"] = effectiveTimeout;
            runArguments.Remove("wait_seconds");
        }
        try
        {
            var result = await client.SendAsync("tools/call",
                new JsonObject
                {
                    ["name"] = name,
                    ["arguments"] = runArguments,
                },
                timeoutSeconds: httpTimeout);
            if (segmentedRun && preRunOffset is not null &&
                !ResultCompleted(result))
            {
                var remaining = serverTimeout -
                    (DateTimeOffset.UtcNow - started).TotalSeconds;
                if (remaining > 0)
                    return await SegmentedResultAsync(client, opt,
                        sessionId!, preRunOffset.Value, remaining,
                        commandId, arguments["max_output_chars"]);
            }
            return result;
        }
        catch (McpClient.TransportException ex)
            when (mode == "run" && preRunOffset is not null)
        {
            Console.Error.WriteLine(
                $"warning: Terminal run response lost ({ex.Message}); " +
                $"recovering with Terminal result from offset " +
                $"{preRunOffset} without re-sending the command");
            try
            {
                var remaining = Math.Max(1, serverTimeout -
                    (DateTimeOffset.UtcNow - started).TotalSeconds);
                return await SegmentedResultAsync(client, opt, sessionId!,
                    preRunOffset.Value, remaining, commandId,
                    arguments["max_output_chars"]);
            }
            catch (Exception waitEx)
            {
                throw new InvalidOperationException(
                    $"Terminal run response was lost and result recovery " +
                    $"failed ({waitEx.Message}); the command may still " +
                    $"be running in session '{sessionId}' and was not " +
                    $"re-sent; recover manually with Terminal result " +
                    $"session_id='{sessionId}' command_id='{commandId}' " +
                    $"(or offset={preRunOffset}). " +
                    "If the server itself restarted, the session buffer " +
                    "and completion records are gone, the result is " +
                    "unknown, and the command is not re-executed " +
                    "automatically");
            }
        }
    }

    private static int? ExtractOutputOffset(JsonObject result,
        string? sessionId = null)
    {
        if (result["structuredContent"] is JsonObject root &&
            root["sessions"] is JsonArray sessions)
            foreach (var entry in sessions)
                if (entry is JsonObject session &&
                    session["session_id"] is JsonValue idv &&
                    idv.TryGetValue<string>(out var id) &&
                    id == sessionId &&
                    session["output_offset"] is JsonValue sov &&
                    sov.TryGetValue<int>(out var sessionOffset))
                    return sessionOffset;
        if (result["structuredContent"] is JsonObject structured &&
            structured["output_offset"] is JsonValue ov &&
            ov.TryGetValue<int>(out var offset))
            return offset;
        if (result["content"] is JsonArray content)
            foreach (var block in content)
                if (block?["text"] is JsonValue tv &&
                    tv.TryGetValue<string>(out var text) &&
                    JsonNode.Parse(text) is JsonObject parsed &&
                    parsed["output_offset"] is JsonValue pv &&
                    pv.TryGetValue<int>(out var parsedOffset))
                    return parsedOffset;
        return null;
    }

    // ---- Batch with client segmentation/assembly ----
    //
    // The server Batch holds one HTTP request for the whole batch, so
    // a long Terminal run inside it could neither renew its wait in
    // segments nor assemble paged output. The client therefore plans
    // the batch into parts that run strictly in the original order:
    // a Terminal run/result step whose timeout exceeds one segment
    // runs on its own through CallToolAsync (segment renewal,
    // assembly, lost-response recovery), and the steps between such
    // steps run as server Batch chunks whose known wait bound fits
    // one segment. Short Terminal steps stay in their chunk; the
    // client injects a command_id before the chunk runs and, when
    // the returned step result has has_more and the caller set no
    // max_output_chars, pages the rest with result queries and
    // assembles it into that step's result. Results are merged back
    // under their original indices with the server Batch result
    // shape (results/stop_on_error/timed_out/stopped_at/completed/
    // failed/skipped), stop_on_error and expect keep their meaning,
    // and steps after a stopped failure are reported skipped.
    // Decomposition changes two server Batch properties, by design:
    // desktop control is released between parts instead of held
    // across the whole batch, and each part is authorized as its
    // own call (the same per-step rules apply). An explicit Batch
    // timeout_seconds or max_text cap is the caller's own bound:
    // such a batch is sent as one server Batch request unchanged,
    // keeping the server timeout kill and text-cap semantics, and
    // long Terminal work then belongs in call-tool or parallel.

    private sealed record BatchPart(List<int> Indices, bool Extracted);

    private static string? StringArg(JsonObject args, string name) =>
        args[name] is JsonValue v && v.TryGetValue<string>(out var s)
            ? s : null;

    // Known wait bound of one step, for chunk sizing only. Tools
    // without a caller bound count as zero; their duration is
    // whatever the tool takes, as in a plain server Batch.
    private static double StepBoundSeconds(string name, JsonObject args)
    {
        if (IsTerminalResultCall(name, args, out _, out var timeout))
            return StringArg(args, "session_id") is { Length: > 0 }
                ? Math.Max(0, timeout) : 0;
        return name switch
        {
            "PowerShell" => Math.Max(0,
                NumberArg(args, "timeout") ?? 30),
            "Wait" => Math.Max(0, NumberArg(args, "duration") ?? 0),
            _ => 0,
        };
    }

    private static bool TryPlanBatch(Options opt, JsonObject arguments,
        out List<BatchPart> parts, out bool stopOnError,
        out bool includeBinary)
    {
        parts = new List<BatchPart>();
        stopOnError = true;
        includeBinary = false;
        foreach (var key in arguments.Select(kv => kv.Key))
            if (key is not ("calls" or "stop_on_error" or
                    "timeout_seconds" or "max_text_chars_per_call" or
                    "max_total_text_chars" or
                    "include_binary_payloads"))
                return false;
        // Explicit caller bounds keep one-request server semantics.
        if (arguments["timeout_seconds"] is not null ||
            arguments["max_text_chars_per_call"] is not null ||
            arguments["max_total_text_chars"] is not null)
            return false;
        if (arguments["stop_on_error"] is { } stopNode)
        {
            if (stopNode is JsonValue sv &&
                sv.TryGetValue<bool>(out var stop))
                stopOnError = stop;
            else return false;
        }
        if (arguments["include_binary_payloads"] is { } binaryNode)
        {
            if (binaryNode is JsonValue bv &&
                bv.TryGetValue<bool>(out var binary))
                includeBinary = binary;
            else return false;
        }
        if (arguments["calls"] is not JsonArray calls ||
            calls.Count == 0 || calls.Count > 50)
            return false;
        var planned = new List<BatchPart>();
        var chunk = new List<int>();
        var chunkBound = 0.0;
        void Flush()
        {
            if (chunk.Count == 0) return;
            planned.Add(new BatchPart(new List<int>(chunk), false));
            chunk.Clear();
            chunkBound = 0;
        }
        for (var index = 0; index < calls.Count; index++)
        {
            if (calls[index] is not JsonObject step) return false;
            foreach (var key in step.Select(kv => kv.Key))
                if (key is not ("name" or "arguments" or "expect"))
                    return false;
            var name = StringArg(step, "name");
            if (string.IsNullOrEmpty(name) || name == "Batch")
                return false;
            var args = step["arguments"] switch
            {
                null => new JsonObject(),
                JsonObject obj => obj,
                _ => null,
            };
            if (args is null) return false;
            if (IsTerminalResultCall(name, args, out _, out var timeout) &&
                StringArg(args, "session_id") is { Length: > 0 } &&
                timeout > opt.ResultSegmentSeconds)
            {
                Flush();
                planned.Add(new BatchPart(
                    new List<int> { index }, true));
                continue;
            }
            var bound = StepBoundSeconds(name, args);
            if (chunk.Count > 0 &&
                chunkBound + bound > opt.ResultSegmentSeconds)
                Flush();
            chunk.Add(index);
            chunkBound += bound;
        }
        Flush();
        parts = planned;
        return parts.Count > 0;
    }

    private static string BatchErrorCode(Exception ex)
    {
        try
        {
            if (JsonNode.Parse(ex.Message) is JsonObject parsed &&
                StringArg(parsed, "code") is { Length: > 0 } code)
                return code;
        }
        catch { /* not JSON */ }
        return ex switch
        {
            ArgumentException => "ValueError",
            InvalidOperationException => "RuntimeError",
            _ => ex.GetType().Name,
        };
    }

    private static JsonObject BatchErrorEntry(int index, string? tool,
        string code, string message, long durationMs) => new()
    {
        ["index"] = index,
        ["tool"] = tool,
        ["status"] = "error",
        ["error"] = new JsonObject
        {
            ["code"] = code,
            ["message"] = message,
        },
        ["duration_ms"] = durationMs,
    };

    private static (bool Found, JsonNode? Value) LookupBatchPath(
        JsonNode? data, string path)
    {
        var current = data;
        foreach (var segment in path.Split('.'))
        {
            if (current is JsonObject obj &&
                obj.TryGetPropertyValue(segment, out var next))
                current = next;
            else if (current is JsonArray arr &&
                     int.TryParse(segment, out var index) &&
                     segment.All(char.IsDigit))
            {
                if (index >= arr.Count) return (false, null);
                current = arr[index];
            }
            else return (false, null);
        }
        return (true, current);
    }

    // Client mirror of the server Batch expect check, for a step
    // extracted from the batch. The serialized form is compact JSON
    // here where the server renders Python-style JSON, so a contains
    // check that depends on exact spacing can differ; field checks
    // and plain substring checks behave the same.
    private static string? CheckBatchExpect(JsonNode? expect,
        JsonObject result)
    {
        if (expect is null) return null;
        JsonNode? data = StructuredOf(result);
        if (data is JsonObject obj && obj.Count == 1 &&
            obj.TryGetPropertyValue("result", out var inner))
            data = inner;
        if (data is null)
        {
            var texts = new List<string>();
            if (result["content"] is JsonArray content)
                foreach (var block in content)
                    if (block?["text"] is JsonValue tv &&
                        tv.TryGetValue<string>(out var text))
                        texts.Add(text);
            if (texts.Count == 1)
            {
                try { data = JsonNode.Parse(texts[0]); }
                catch { data = JsonValue.Create(texts[0]); }
            }
            else data = JsonValue.Create(string.Join("\n", texts));
        }
        var serialized = data is JsonValue dv &&
                         dv.TryGetValue<string>(out var dataText)
            ? dataText : data?.ToJsonString() ?? "null";
        string? contains = null;
        JsonObject? fields = null;
        if (expect is JsonValue ev &&
            ev.TryGetValue<string>(out var expectText))
            contains = expectText;
        else if (expect is JsonObject expectObj)
        {
            if (expectObj.ContainsKey("contains") ||
                expectObj.ContainsKey("fields"))
            {
                if (expectObj.TryGetPropertyValue("contains", out var c) &&
                    c is not null)
                {
                    if (c is JsonValue cv &&
                        cv.TryGetValue<string>(out var containsText))
                        contains = containsText;
                    else return "expect.contains must be a string";
                }
                if (expectObj.TryGetPropertyValue("fields", out var f) &&
                    f is not null)
                {
                    if (f is JsonObject fieldsObj) fields = fieldsObj;
                    else
                        return "expect.fields must be an object of " +
                               "path -> expected value";
                }
            }
            else fields = expectObj;
        }
        else return "expect must be a string or an object";
        if (contains is not null &&
            !serialized.Contains(contains, StringComparison.Ordinal))
        {
            var excerpt = serialized.Length <= 500
                ? serialized : serialized[..500] + "…";
            return $"expected result to contain '{contains}'; " +
                   $"got: {excerpt}";
        }
        if (fields is not null)
            foreach (var (path, expected) in fields)
            {
                var (found, actual) = LookupBatchPath(data, path);
                if (!found)
                    return $"expected field '{path}' to be " +
                           $"{expected?.ToJsonString() ?? "null"}; " +
                           "field is missing";
                var equal = JsonNode.DeepEquals(actual, expected) ||
                    (actual is JsonValue av && expected is JsonValue ev2 &&
                     !av.TryGetValue<bool>(out _) &&
                     !ev2.TryGetValue<bool>(out _) &&
                     av.TryGetValue<double>(out var ad) &&
                     ev2.TryGetValue<double>(out var ed) && ad == ed);
                if (!equal)
                    return $"expected field '{path}' to be " +
                           $"{expected?.ToJsonString() ?? "null"}; " +
                           $"got {actual?.ToJsonString() ?? "null"}";
            }
        return null;
    }

    private static async Task<JsonObject> RunExtractedBatchStepAsync(
        McpClient client, Options opt, int index, JsonObject step)
    {
        var name = StringArg(step, "name")!;
        var args = step["arguments"] is JsonObject obj
            ? (JsonObject)obj.DeepClone() : new JsonObject();
        var started = DateTimeOffset.UtcNow;
        long Elapsed() => (long)(DateTimeOffset.UtcNow - started)
            .TotalMilliseconds;
        JsonObject result;
        try
        {
            result = await CallToolAsync(client, opt, name, args);
        }
        catch (Exception ex)
        {
            return BatchErrorEntry(index, name, BatchErrorCode(ex),
                ex.Message, Elapsed());
        }
        if (IsError(result))
        {
            var texts = new List<string>();
            if (result["content"] is JsonArray content)
                foreach (var block in content)
                    if (block?["text"] is JsonValue tv &&
                        tv.TryGetValue<string>(out var text))
                        texts.Add(text);
            var message = string.Join("\n", texts);
            return BatchErrorEntry(index, name, "RuntimeError",
                message.Length > 0
                    ? message : $"{name} returned an error result",
                Elapsed());
        }
        var payload = new JsonObject();
        if (StructuredOf(result) is { } structured)
            payload["structured"] = structured.DeepClone();
        else
        {
            var texts = new List<string>();
            if (result["content"] is JsonArray content)
                foreach (var block in content)
                    if (block?["text"] is JsonValue tv &&
                        tv.TryGetValue<string>(out var text))
                        texts.Add(text);
            payload["text"] = string.Join("\n", texts);
        }
        var mismatch = CheckBatchExpect(step["expect"], result);
        var entry = new JsonObject
        {
            ["index"] = index,
            ["tool"] = name,
            ["status"] = mismatch is null ? "ok" : "error",
        };
        if (mismatch is not null)
            entry["error"] = new JsonObject
            {
                ["code"] = "EXPECT_MISMATCH",
                ["message"] = mismatch,
            };
        entry["result"] = payload;
        entry["duration_ms"] = Elapsed();
        return entry;
    }

    // Assemble one chunk step's paged Terminal output in place.
    // Returns true when output was assembled. A paging failure turns
    // the step into an error entry that keeps its result payload;
    // the command itself already ran and is never re-executed.
    private static async Task<bool> AssembleBatchEntryAsync(
        McpClient client, Options opt, JsonObject step,
        JsonObject entry)
    {
        if (StringArg(entry, "status") != "ok") return false;
        var name = StringArg(step, "name") ?? "";
        var args = step["arguments"] as JsonObject ?? new JsonObject();
        if (!IsTerminalResultCall(name, args, out _, out var timeout) ||
            timeout == 0 || args["max_output_chars"] is not null)
            return false;
        var sessionId = StringArg(args, "session_id");
        if (string.IsNullOrEmpty(sessionId)) return false;
        if (entry["result"] is not JsonObject payload ||
            payload["structured"] is not JsonObject structured ||
            !BoolField(structured, "has_more"))
            return false;
        var commandId = StringArg(args, "command_id") is
                { Length: > 0 } given
            ? given : StringArg(structured, "command_id");
        try
        {
            return await AssembleStructuredAsync(client, opt,
                sessionId, commandId, structured) is not null;
        }
        catch (Exception ex)
        {
            entry["status"] = "error";
            entry["error"] = new JsonObject
            {
                ["code"] = "ASSEMBLY_FAILED",
                ["message"] =
                    $"Terminal output assembly failed ({ex.Message}); " +
                    "the step result is kept as returned and the " +
                    $"command was not re-executed; page the rest " +
                    $"with Terminal result session_id='{sessionId}'" +
                    (commandId is null
                        ? "" : $" command_id='{commandId}'") +
                    " from the result next_offset",
            };
            return false;
        }
    }

    private static async Task<JsonObject> CallBatchAsync(
        McpClient client, Options opt, JsonObject arguments)
    {
        if (!TryPlanBatch(opt, arguments, out var parts,
                out var stopOnError, out var includeBinary))
            return await CallBatchServerAsync(client, opt, arguments);
        var calls = (JsonArray)arguments["calls"]!;
        var entries = new JsonObject?[calls.Count];
        int? stoppedAt = null;
        var batchStarted = DateTimeOffset.UtcNow;
        JsonObject? singleChunkResult = null;
        var singleChunkAssembled = false;
        foreach (var part in parts)
        {
            if (stoppedAt is not null) break;
            if (part.Extracted)
            {
                var index = part.Indices[0];
                var entry = await RunExtractedBatchStepAsync(client,
                    opt, index, (JsonObject)calls[index]!);
                entries[index] = entry;
                if (stopOnError &&
                    StringArg(entry, "status") == "error")
                    stoppedAt = index;
                continue;
            }
            var subCalls = new JsonArray();
            var recoveryIds = new List<string>();
            var chunkBound = 0.0;
            foreach (var index in part.Indices)
            {
                var step = (JsonObject)calls[index]!.DeepClone();
                var name = StringArg(step, "name") ?? "";
                var args = step["arguments"] as JsonObject;
                if (args is not null)
                {
                    chunkBound += StepBoundSeconds(name, args);
                    // Inject the command identity before the chunk
                    // runs so paged output can be assembled and a
                    // lost chunk response can be recovered by id.
                    if (IsTerminalResultCall(name, args, out var mode,
                            out _) && mode == "run" &&
                        StringArg(args, "session_id") is
                            { Length: > 0 } sessionId &&
                        StringArg(args, "command_id") is not
                            { Length: > 0 })
                    {
                        var commandId = Guid.NewGuid().ToString("N");
                        args["command_id"] = commandId;
                        recoveryIds.Add(
                            $"session_id='{sessionId}' " +
                            $"command_id='{commandId}'");
                    }
                }
                subCalls.Add(step);
            }
            var subArguments = new JsonObject
            {
                ["calls"] = subCalls,
                ["stop_on_error"] = stopOnError,
                ["include_binary_payloads"] = includeBinary,
            };
            var httpTimeout = chunkBound > 0
                ? HttpTimeoutFor(opt, chunkBound, "Batch")
                : opt.TimeoutSeconds;
            JsonObject chunkResult;
            try
            {
                chunkResult = await client.SendAsync("tools/call",
                    new JsonObject
                    {
                        ["name"] = "Batch",
                        ["arguments"] = subArguments,
                    },
                    timeoutSeconds: httpTimeout);
            }
            catch (McpClient.TransportException ex)
                when (recoveryIds.Count > 0)
            {
                Console.Error.WriteLine(
                    $"warning: Batch chunk response lost " +
                    $"({ex.Message}); Terminal steps in the chunk " +
                    "were not re-sent; recover them with Terminal " +
                    "result " + string.Join(", ", recoveryIds));
                throw;
            }
            var chunkStructured = StructuredOf(chunkResult);
            if (chunkStructured?["results"] is not JsonArray
                    chunkEntries)
            {
                // A whole-Batch validation error from the server:
                // with one part, return it exactly as sent.
                if (parts.Count == 1) return chunkResult;
                var first = part.Indices[0];
                var texts = new List<string>();
                if (chunkResult["content"] is JsonArray content)
                    foreach (var block in content)
                        if (block?["text"] is JsonValue tv &&
                            tv.TryGetValue<string>(out var text))
                            texts.Add(text);
                entries[first] = BatchErrorEntry(first,
                    StringArg((JsonObject)calls[first]!, "name"),
                    "RuntimeError",
                    string.Join("\n", texts) is { Length: > 0 } msg
                        ? msg : "Batch chunk returned no results",
                    0);
                if (stopOnError) stoppedAt = first;
                continue;
            }
            if (parts.Count == 1) singleChunkResult = chunkResult;
            for (var i = 0; i < part.Indices.Count &&
                     i < chunkEntries.Count; i++)
            {
                var index = part.Indices[i];
                if (chunkEntries[i] is not JsonObject entry) continue;
                entry["index"] = index;
                entries[index] = entry;
                var assembled = await AssembleBatchEntryAsync(client,
                    opt, (JsonObject)subCalls[i]!, entry);
                if (assembled) singleChunkAssembled = true;
                if (stopOnError && stoppedAt is null &&
                    StringArg(entry, "status") == "error")
                    stoppedAt = index;
            }
        }
        for (var index = 0; index < calls.Count; index++)
            entries[index] ??= new JsonObject
            {
                ["index"] = index,
                ["tool"] = StringArg((JsonObject)calls[index]!, "name"),
                ["status"] = "skipped",
                ["reason"] =
                    $"not executed: batch stopped at index {stoppedAt}",
            };
        if (singleChunkResult is not null)
        {
            // One server Batch chunk: return its result as sent,
            // with assembled step output mirrored into the text
            // content block when assembly changed it.
            if (singleChunkAssembled &&
                StructuredOf(singleChunkResult) is { } structured &&
                singleChunkResult["content"] is JsonArray content)
                foreach (var block in content)
                    if (block is JsonObject blockObj &&
                        blockObj["text"] is JsonValue)
                    {
                        blockObj["text"] = structured.ToJsonString();
                        break;
                    }
            return singleChunkResult;
        }
        // Chunk entries still belong to their chunk result tree;
        // clone them into the merged payload.
        var results = new JsonArray(entries
            .Select(e => e!.DeepClone()).ToArray());
        var completed = entries.Count(e =>
            StringArg(e!, "status") == "ok");
        var failed = entries.Count(e =>
            StringArg(e!, "status") == "error");
        var skipped = entries.Count(e =>
            StringArg(e!, "status") == "skipped");
        var payload = new JsonObject
        {
            ["results"] = results,
            ["stop_on_error"] = stopOnError,
            ["timeout_seconds"] = null,
            ["max_text_chars_per_call"] = null,
            ["max_total_text_chars"] = null,
            ["include_binary_payloads"] = includeBinary,
            ["timed_out"] = false,
            ["elapsed_ms"] = (long)(DateTimeOffset.UtcNow -
                batchStarted).TotalMilliseconds,
            ["stopped_at"] = stoppedAt,
            ["completed"] = completed,
            ["failed"] = failed,
            ["skipped"] = skipped,
            ["client_decomposed"] = true,
        };
        return new JsonObject
        {
            ["content"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = payload.ToJsonString(),
                },
            },
            ["structuredContent"] = payload,
            ["isError"] = false,
        };
    }

    private static async Task<JsonObject> CallBatchServerAsync(
        McpClient client, Options opt, JsonObject arguments)
    {
        // Sequential steps: the HTTP limit must cover the whole Batch.
        // An explicit Batch timeout_seconds bounds it; otherwise the
        // Terminal run/result step timeouts add up.
        double serverBound;
        if (NumberArg(arguments, "timeout_seconds") is { } batchTimeout)
            serverBound = batchTimeout;
        else
        {
            serverBound = 0;
            if (arguments["calls"] is JsonArray calls)
                foreach (var call in calls)
                    if (call is JsonObject step &&
                        step["name"] is JsonValue nv &&
                        nv.TryGetValue<string>(out var stepName) &&
                        step["arguments"] is JsonObject stepArgs &&
                        IsTerminalResultCall(stepName, stepArgs, out _,
                            out var stepTimeout))
                        serverBound += Math.Max(0, stepTimeout);
        }
        var httpTimeout = serverBound > 0
            ? HttpTimeoutFor(opt, serverBound, "Batch")
            : opt.TimeoutSeconds;
        return await client.SendAsync("tools/call",
            new JsonObject { ["name"] = "Batch", ["arguments"] = arguments },
            timeoutSeconds: httpTimeout);
    }

    private static async Task<JsonNode?> ReadJsonFileAsync(string path)
    {
        try { return JsonNode.Parse(await File.ReadAllTextAsync(path)); }
        catch (JsonException ex)
        {
            throw new ArgumentException(
                $"file is not valid JSON: {path} (line {ex.LineNumber}, byte {ex.BytePositionInLine})");
        }
    }

    private const string Usage = """
        Usage: WindowsMcpClient [global options] <command> [command options]
        Global options:
          --endpoint <url>          MCP endpoint, e.g. https://host/mcp (or env WINDOWS_MCP_ENDPOINT)
          --token-env <name>        environment variable holding the bearer token (default WINDOWS_MCP_TOKEN)
          --credential-source <s>   config (default), env, or muse-connector (surrogate from the Muse connector)
          --muse-connector-name <n> connector name for muse-connector mode (default custom.windows-mcp)
          --muse-authd-socket <p>   auth socket path (default env JARVIS_AUTHD_SOCK, else /run/hatch/auth/authd.sock)
          --proxy <url>             HTTP proxy URL for reaching the endpoint (or env WINDOWS_MCP_PROXY)
          --timeout-seconds <n>     per-request timeout (default 300); Terminal run/result
                                    and Batch HTTP limits extend past the server timeout
                                    unless this is set explicitly (then a warning is printed)
          --result-file <file>      write the full result atomically to this file and print
                                    only a path/size/success summary (list-tools, call-tool,
                                    batch, parallel); existing files are refused
          --overwrite-result        allow --result-file to replace an existing file
          --result-segment-seconds <n> one HTTP Terminal result segment (default 240);
                                    long waits renew result from the same offset until
                                    the total timeout, never re-executing the command;
                                    applies to call-tool, parallel, and long Terminal
                                    run/result steps inside batch
          --config <file>           JSON config (default ~/.windows-mcp/client.json when present):
                                    {"endpoint": "...", "token": "...", "tokenEnv": "...", "timeoutSeconds": 300,
                                    "credentialSource": "config", "museConnectorName": "...",
                                    "museAuthdSocket": "...", "proxy": "...", "resultSegmentSeconds": 240}
        Commands:
          list-tools
          call-tool --name <tool> --arguments-file <json>
          batch --calls-file <json>            sequential Batch, order preserved; file is a calls array or
                                    Batch arguments object; long Terminal run/result steps are
                                    segmented and paged output assembled by the client, unless
                                    Batch timeout_seconds or a max_text cap is set (then one
                                    server Batch request runs unchanged)
          parallel --calls-file <json>         independent calls [{name, arguments}] run concurrently
                                    in this one process; results keep submission order
          upload --local-path <file> --remote-path <path> [--overwrite]
          download --remote-path <path> --local-path <file>
          upload-many --manifest-file <json> [--overwrite]
          download-many --manifest-file <json>
        Manifest: [{"local_path": "...", "remote_path": "..."}]
        """;

    private sealed class Options
    {
        public string Command = "";
        public string Endpoint = "";
        public string? Token;
        public string? ConfigToken;
        public string CredentialSource = "config";
        public string MuseConnectorName = "custom.windows-mcp";
        public string? MuseAuthdSocket;
        public string? Proxy;
        public int TimeoutSeconds = DefaultTimeoutSeconds;
        public bool TimeoutExplicit;
        public int ResultSegmentSeconds = DefaultResultSegmentSeconds;
        public string? ResultFile;
        public bool OverwriteResult;
        private readonly Dictionary<string, string> _values = new();
        private readonly HashSet<string> _flags = new();

        public string Required(string name) =>
            _values.TryGetValue(name, out var v) ? v : throw new ArgumentException($"--{name} is required");
        public bool Has(string name) => _flags.Contains(name);

        private static readonly HashSet<string> GlobalOptions = new()
        {
            "endpoint", "token-env", "credential-source", "muse-connector-name",
            "muse-authd-socket", "proxy", "timeout-seconds", "config",
            "result-segment-seconds",
            "result-file",
        };
        private static readonly Dictionary<string, string[]> CommandOptions = new()
        {
            ["list-tools"] = Array.Empty<string>(),
            ["call-tool"] = new[] { "name", "arguments-file" },
            ["batch"] = new[] { "calls-file" },
            ["parallel"] = new[] { "calls-file" },
            ["upload"] = new[] { "local-path", "remote-path" },
            ["download"] = new[] { "remote-path", "local-path" },
            ["upload-many"] = new[] { "manifest-file" },
            ["download-many"] = new[] { "manifest-file" },
        };

        public static Options Parse(string[] args)
        {
            var opt = new Options();
            string? configPath = null;
            string? tokenEnv = null;
            int? timeout = null;
            int? resultSegment = null;
            var seen = new HashSet<string>();
            for (var i = 0; i < args.Length; i++)
            {
                var a = args[i];
                if (!a.StartsWith("--"))
                {
                    if (opt.Command.Length > 0) throw new ArgumentException($"unexpected argument: {a}");
                    opt.Command = a;
                    continue;
                }
                var name = a[2..];
                if (!seen.Add(name)) throw new ArgumentException($"option --{name} is given more than once");
                if (name is "overwrite" or "overwrite-result")
                { opt._flags.Add(name); continue; }
                if (i + 1 >= args.Length || args[i + 1].StartsWith("--"))
                    throw new ArgumentException($"--{name} needs a value");
                var value = args[++i];
                switch (name)
                {
                    case "endpoint": opt.Endpoint = value; break;
                    case "token-env": tokenEnv = value; break;
                    case "credential-source": opt.CredentialSource = value; opt._values[name] = value; break;
                    case "muse-connector-name": opt.MuseConnectorName = value; opt._values[name] = value; break;
                    case "muse-authd-socket": opt.MuseAuthdSocket = value; opt._values[name] = value; break;
                    case "proxy": opt.Proxy = value; break;
                    case "timeout-seconds": timeout = ParseTimeout(value, "--timeout-seconds"); break;
                    case "result-segment-seconds": resultSegment = ParseTimeout(value, "--result-segment-seconds"); break;
                    case "config": configPath = value; break;
                    case "result-file": opt.ResultFile = value; break;
                    default: opt._values[name] = value; break;
                }
            }
            ValidateCommand(opt);
            var explicitConfig = configPath is not null;
            if (configPath is null)
            {
                var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (profile.Length > 0)
                    configPath = Path.Combine(profile, ".windows-mcp", "client.json");
            }
            if (configPath is not null && (explicitConfig || File.Exists(configPath)))
            {
                var cfg = ReadConfig(configPath);
                if (opt.Endpoint.Length == 0) opt.Endpoint = ConfigString(cfg, "endpoint") ?? "";
                tokenEnv ??= ConfigString(cfg, "tokenEnv");
                opt.ConfigToken = ConfigString(cfg, "token");
                if (!opt._values.ContainsKey("credential-source") &&
                    ConfigString(cfg, "credentialSource") is { } cs) opt.CredentialSource = cs;
                if (!opt._values.ContainsKey("muse-connector-name") &&
                    ConfigString(cfg, "museConnectorName") is { } cn) opt.MuseConnectorName = cn;
                if (!opt._values.ContainsKey("muse-authd-socket") &&
                    ConfigString(cfg, "museAuthdSocket") is { } ms) opt.MuseAuthdSocket = ms;
                if (ConfigString(cfg, "proxy") is { } px) opt.Proxy ??= px;
                if (resultSegment is null && cfg["resultSegmentSeconds"] is { } ws)
                    resultSegment = ws is JsonValue wv && wv.TryGetValue<int>(out var wsv)
                        ? CheckTimeout(wsv, "config resultSegmentSeconds")
                        : throw new ArgumentException("config resultSegmentSeconds must be an integer");
                if (timeout is null && cfg["timeoutSeconds"] is { } ts)
                    timeout = ts is JsonValue tv && tv.TryGetValue<int>(out var tsv)
                        ? CheckTimeout(tsv, "config timeoutSeconds")
                        : throw new ArgumentException("config timeoutSeconds must be an integer");
            }
            if (timeout is { } t)
            {
                opt.TimeoutSeconds = t;
                opt.TimeoutExplicit = true;
            }
            if (resultSegment is { } segment) opt.ResultSegmentSeconds = segment;
            opt.OverwriteResult = opt._flags.Contains("overwrite-result");
            tokenEnv ??= "WINDOWS_MCP_TOKEN";
            if (tokenEnv.Length == 0 || tokenEnv.Any(char.IsWhiteSpace) || tokenEnv.Contains('='))
                throw new ArgumentException("token environment variable name is invalid");
            if (opt.Endpoint.Length == 0)
                opt.Endpoint = Environment.GetEnvironmentVariable("WINDOWS_MCP_ENDPOINT") ?? "";
            if (opt.Endpoint.Length == 0)
                throw new ArgumentException("--endpoint, config endpoint, or WINDOWS_MCP_ENDPOINT is required");
            ValidateEndpoint(opt.Endpoint);
            opt.Proxy ??= Environment.GetEnvironmentVariable("WINDOWS_MCP_PROXY");
            if (!string.IsNullOrEmpty(opt.Proxy)) ValidateProxy(opt.Proxy);
            else opt.Proxy = null;
            if (opt.CredentialSource is not ("config" or "env" or "muse-connector"))
                throw new ArgumentException("--credential-source must be config, env, or muse-connector");
            if (opt.MuseConnectorName.Length == 0)
                throw new ArgumentException("--muse-connector-name must not be empty");
            if (opt.MuseAuthdSocket is { Length: 0 })
                throw new ArgumentException("--muse-authd-socket must not be empty");
            opt.Token = Environment.GetEnvironmentVariable(tokenEnv);
            return opt;
        }

        private static void ValidateCommand(Options opt)
        {
            if (!CommandOptions.TryGetValue(opt.Command, out var allowed))
                throw new ArgumentException(opt.Command.Length == 0
                    ? "a command is required (list-tools, call-tool, batch, parallel, upload, download, upload-many, download-many)"
                    : $"unknown command: {opt.Command}");
            foreach (var name in opt._values.Keys)
                if (!GlobalOptions.Contains(name) && !allowed.Contains(name))
                    throw new ArgumentException($"--{name} is not an option of {opt.Command}");
            foreach (var required in allowed)
                if (!opt._values.ContainsKey(required))
                    throw new ArgumentException($"--{required} is required for {opt.Command}");
            if (opt._flags.Contains("overwrite") && opt.Command is not ("upload" or "upload-many"))
                throw new ArgumentException($"--overwrite is not an option of {opt.Command}");
            var resultCommands = opt.Command is "list-tools" or "call-tool"
                or "batch" or "parallel";
            if (opt.ResultFile is not null && !resultCommands)
                throw new ArgumentException(
                    $"--result-file is not an option of {opt.Command}");
            if (opt._flags.Contains("overwrite-result") &&
                (opt.ResultFile is null || !resultCommands))
                throw new ArgumentException(
                    "--overwrite-result needs --result-file on list-tools, " +
                    "call-tool, batch, or parallel");
        }

        private static JsonObject ReadConfig(string path)
        {
            string text;
            try { text = File.ReadAllText(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new ArgumentException($"cannot read config file: {path} ({ex.GetType().Name})");
            }
            JsonNode? node;
            try { node = JsonNode.Parse(text); }
            catch (JsonException ex)
            {
                // Do not echo the parser message: it can contain a snippet of
                // the file, and the file may hold the token.
                throw new ArgumentException(
                    $"config file is not valid JSON: {path} (line {ex.LineNumber}, byte {ex.BytePositionInLine})");
            }
            var cfg = node as JsonObject
                ?? throw new ArgumentException($"config must be a JSON object: {path}");
            var known = new HashSet<string>
            {
                "endpoint", "token", "tokenEnv", "timeoutSeconds", "credentialSource",
                "museConnectorName", "museAuthdSocket", "proxy",
            };
            foreach (var key in cfg.Select(kv => kv.Key))
                if (!known.Contains(key))
                    throw new ArgumentException($"unknown config key: {key} in {path}");
            return cfg;
        }

        private static string? ConfigString(JsonObject cfg, string key)
        {
            if (cfg[key] is not { } node) return null;
            if (node is JsonValue v && v.TryGetValue<string>(out var s)) return s;
            throw new ArgumentException($"config {key} must be a string");
        }

        // CancellationTokenSource accepts at most int.MaxValue milliseconds.
        private const int MaxTimeoutSeconds = int.MaxValue / 1000;

        private static int ParseTimeout(string value, string source) =>
            int.TryParse(value, out var seconds)
                ? CheckTimeout(seconds, source)
                : throw new ArgumentException($"{source} must be an integer number of seconds: {value}");

        private static int CheckTimeout(int seconds, string source) =>
            seconds is > 0 and <= MaxTimeoutSeconds
                ? seconds
                : throw new ArgumentException(
                    $"{source} must be between 1 and {MaxTimeoutSeconds} seconds: {seconds}");

        private static void ValidateEndpoint(string endpoint)
        {
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("http" or "https") || uri.Host.Length == 0)
                throw new ArgumentException("endpoint must be an absolute http or https URL");
            if (uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
                throw new ArgumentException("endpoint must not contain user info, a query, or a fragment");
        }

        private static void ValidateProxy(string proxy)
        {
            if (!Uri.TryCreate(proxy, UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("http" or "https") || uri.Host.Length == 0)
                throw new ArgumentException("proxy must be an absolute http or https URL");
        }

        private static string? CleanToken(string? token, string source)
        {
            if (string.IsNullOrEmpty(token)) return null;
            if (token.Any(char.IsWhiteSpace) || token.Any(char.IsControl))
                throw new ArgumentException($"{source} token contains whitespace or control characters");
            return token;
        }

        public async Task<string?> ResolveTokenAsync()
        {
            // Priority: config file token first (default), environment token
            // as fallback. Explicit env source reads only the environment.
            // An empty token counts as absent.
            if (CredentialSource == "config")
                return CleanToken(ConfigToken, "config") ?? CleanToken(Token, "environment");
            if (CredentialSource == "env") return CleanToken(Token, "environment");
            var endpoint = new Uri(Endpoint);
            if (endpoint.Scheme != "https")
                throw new ArgumentException(
                    "muse-connector mode needs an https endpoint; the surrogate is only swapped in on https requests");
            var socketPath = MuseAuthdSocket
                ?? Environment.GetEnvironmentVariable("JARVIS_AUTHD_SOCK")
                ?? "/run/hatch/auth/authd.sock";
            if (socketPath.Length == 0)
                throw new ArgumentException("Muse auth socket path must not be empty");
            return await MuseSurrogate.FetchAsync(socketPath, MuseConnectorName, TimeoutSeconds);
        }
    }
}

internal sealed class McpClient : IDisposable
{
    /// <summary>The request may or may not have reached the server;
    /// the response was lost. Callers must not blindly re-send work
    /// with side effects (Terminal run recovers with wait instead).</summary>
    internal sealed class TransportException(string message, Exception? inner = null)
        : Exception(message, inner);

    private readonly HttpClient _http;
    private readonly int _defaultTimeoutSeconds;
    private readonly Uri _endpoint;
    private string? _session;
    private string _protocol = "2025-11-25";
    private int _sequence;
    private readonly string? _token;

    public McpClient(string endpoint, string? token, int timeoutSeconds, string? proxy = null)
    {
        _endpoint = new Uri(endpoint);
        // Only an explicitly configured proxy is used; environment proxy
        // variables must not silently reroute requests (or the credential).
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseProxy = !string.IsNullOrEmpty(proxy),
        };
        if (!string.IsNullOrEmpty(proxy))
            handler.Proxy = new WebProxy(proxy);
        // Per-request limits are enforced with a cancellation token so
        // Terminal run/result can use a longer HTTP limit than the
        // default; HttpClient.Timeout itself stays infinite and every
        // request path below supplies its own finite limit.
        _defaultTimeoutSeconds = timeoutSeconds;
        _http = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _token = token;
        if (!string.IsNullOrEmpty(token))
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    public void Dispose() => _http.Dispose();

    private Uri FilesUri(string pathAndQuery) => new(_endpoint, pathAndQuery);

    private async Task<HttpResponseMessage> SendHttpAsync(
        HttpRequestMessage request,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead)
    {
        using var cts = new CancellationTokenSource(
            TimeSpan.FromSeconds(_defaultTimeoutSeconds));
        return await _http.SendAsync(request, completion, cts.Token);
    }

    public async Task InitializeAsync()
    {
        var result = await SendAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = _protocol,
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "windows-mcp-cs-client", ["version"] = "1" },
        });
        if (result["protocolVersion"] is JsonValue pv && pv.TryGetValue<string>(out var pvs))
            _protocol = pvs;
        await SendAsync("notifications/initialized", new JsonObject(), notification: true);
    }

    public async Task<JsonObject> SendAsync(string method, JsonObject parameters,
        bool notification = false, int? timeoutSeconds = null)
    {
        var body = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters };
        var id = notification ? (int?)null : Interlocked.Increment(ref _sequence);
        if (id is not null) body["id"] = id.Value;
        using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", _protocol);
        if (_session is not null) request.Headers.TryAddWithoutValidation("Mcp-Session-Id", _session);
        using var cts = new CancellationTokenSource(
            TimeSpan.FromSeconds(timeoutSeconds ?? _defaultTimeoutSeconds));
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request,
                HttpCompletionOption.ResponseHeadersRead, cts.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or
            TaskCanceledException or IOException)
        {
            throw new TransportException(
                $"request response lost ({ex.GetType().Name}: {ex.Message})", ex);
        }
        using var responseGuard = response;
        if (response.Headers.TryGetValues("Mcp-Session-Id", out var sessions))
            _session = sessions.First();
        if (notification)
        {
            if ((int)response.StatusCode != 202)
                throw new InvalidOperationException($"notification rejected: HTTP {(int)response.StatusCode}");
            return new JsonObject();
        }
        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            if (status >= 500)
                throw new TransportException(
                    $"MCP returned HTTP {status}; the request may have run");
            throw new InvalidOperationException($"MCP returned HTTP {status}; not replayed");
        }
        var media = response.Content.Headers.ContentType?.MediaType;
        try
        {
        if (media == "application/json")
            return Decode(await response.Content.ReadAsStringAsync(cts.Token), id!.Value)
                   ?? throw new InvalidOperationException("MCP returned the wrong request ID");
        if (media != "text/event-stream")
            throw new InvalidOperationException($"unsupported content type: {media}");
        using var reader = new StreamReader(
            await response.Content.ReadAsStreamAsync(cts.Token));
        var data = new StringBuilder();
        while (await reader.ReadLineAsync(cts.Token) is { } line)
        {
            if (line.StartsWith("data:")) data.AppendLine(line[5..].TrimStart());
            else if (line.Length == 0 && data.Length > 0)
            {
                var result = Decode(data.ToString(), id!.Value);
                data.Clear();
                if (result is not null) return result;
            }
        }
        if (data.Length > 0)
        {
            var last = Decode(data.ToString(), id!.Value);
            if (last is not null) return last;
        }
        throw new TransportException(
            "event stream ended before the matching result");
        }
        catch (Exception ex) when (ex is HttpRequestException or
            TaskCanceledException or IOException)
        {
            throw new TransportException(
                $"request response lost ({ex.GetType().Name}: {ex.Message})", ex);
        }
    }

    private static JsonObject? Decode(string payload, int requestId)
    {
        JsonObject message;
        try
        {
            message = JsonNode.Parse(payload) as JsonObject
                ?? throw new InvalidOperationException("invalid JSON-RPC message");
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("invalid JSON-RPC message");
        }
        var idMatches = message["id"] is JsonValue idv &&
                        idv.TryGetValue<int>(out var mid) && mid == requestId;
        if (!idMatches && message["error"] is null) return null;
        if (message["error"] is { } error)
            throw new InvalidOperationException($"MCP error: {error.ToJsonString()}");
        if (!idMatches) return null;
        // Clone: the extracted node still has the envelope as parent,
        // and callers insert results into new objects (parallel).
        return (message["result"] as JsonObject)?.DeepClone() as JsonObject
            ?? throw new InvalidOperationException("MCP returned no result object");
    }

    private static async Task<string> Sha256Async(string path)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream));
    }

    public async Task<int> UploadAsync(string localPath, string remotePath, bool overwrite)
    {
        var query = $"/files?path={Uri.EscapeDataString(remotePath)}" + (overwrite ? "&overwrite=true" : "");
        if (!File.Exists(localPath))
            throw new ArgumentException($"local file not found: {localPath}");
        using var request = new HttpRequestMessage(HttpMethod.Put, FilesUri(query));
        var stream = File.OpenRead(localPath);
        request.Content = new StreamContent(stream);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Content.Headers.ContentLength = stream.Length;
        request.Headers.TryAddWithoutValidation("x-sha256", await Sha256Async(localPath));
        using var response = await SendHttpAsync(request);
        Console.WriteLine(Program.Redact(await response.Content.ReadAsStringAsync(), _token));
        return response.IsSuccessStatusCode ? 0 : 1;
    }

    public async Task<int> DownloadAsync(string remotePath, string localPath)
    {
        using var downloadRequest = new HttpRequestMessage(HttpMethod.Get,
            FilesUri($"/files?path={Uri.EscapeDataString(remotePath)}"));
        using var response = await SendHttpAsync(downloadRequest,
            HttpCompletionOption.ResponseHeadersRead);
        if (!response.IsSuccessStatusCode)
        {
            Console.Error.WriteLine(Program.Redact(await response.Content.ReadAsStringAsync(), _token));
            return 1;
        }
        var expectedSha = response.Headers.TryGetValues("x-sha256", out var shas)
            ? shas.FirstOrDefault() : null;
        var digest = await WriteAtomicallyAsync(localPath,
            async output => await response.Content.CopyToAsync(output), expectedSha);
        Console.WriteLine(new JsonObject
        {
            ["path"] = remotePath,
            ["size"] = new FileInfo(localPath).Length,
            ["sha256"] = digest,
        }.ToJsonString());
        return 0;
    }

    // Writes to a temporary file beside the target and moves it over the
    // target only after the copy (and caller checks) succeed, so a failed
    // download never destroys an existing local file.
    private static async Task<string> WriteAtomicallyAsync(
        string localPath, Func<Stream, Task> write, string? expectedSha256 = null)
    {
        var full = Path.GetFullPath(localPath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var temp = full + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var output = File.Create(temp)) await write(output);
            var digest = await Sha256Async(temp);
            if (expectedSha256 is not null && digest != expectedSha256)
                throw new InvalidOperationException($"sha256 mismatch: {localPath}");
            File.Move(temp, full, overwrite: true);
            return digest;
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private sealed record Pair(string Local, string Remote);

    private static async Task<List<Pair>> ReadManifestAsync(string manifestFile)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(await File.ReadAllTextAsync(manifestFile)); }
        catch (JsonException ex)
        {
            throw new ArgumentException(
                $"manifest is not valid JSON: {manifestFile} (line {ex.LineNumber}, byte {ex.BytePositionInLine})");
        }
        var entries = node as JsonArray
            ?? throw new ArgumentException("manifest must be a JSON array");
        if (entries.Count == 0) throw new ArgumentException("manifest must not be empty");
        var pairs = new List<Pair>();
        foreach (var entry in entries)
        {
            var obj = entry as JsonObject
                ?? throw new ArgumentException("manifest entry must be a JSON object");
            string Field(string name) =>
                obj[name] is JsonValue v && v.TryGetValue<string>(out var value) && value.Length > 0
                    ? value
                    : throw new ArgumentException($"manifest entry needs a non-empty string {name}");
            pairs.Add(new Pair(Field("local_path"), Field("remote_path")));
        }
        if (pairs.GroupBy(p => p.Local).Any(g => g.Count() > 1))
            throw new ArgumentException("manifest has duplicate local_path entries");
        if (pairs.GroupBy(p => p.Remote).Any(g => g.Count() > 1))
            throw new ArgumentException("manifest has duplicate remote_path entries");
        return pairs;
    }

    public async Task<int> UploadManyAsync(string manifestFile, bool overwrite)
    {
        var pairs = await ReadManifestAsync(manifestFile);
        var entries = new JsonArray();
        foreach (var pair in pairs)
        {
            if (!File.Exists(pair.Local))
                throw new ArgumentException($"local file not found: {pair.Local}");
            entries.Add(new JsonObject
            {
                ["path"] = pair.Remote,
                ["size"] = new FileInfo(pair.Local).Length,
                ["sha256"] = await Sha256Async(pair.Local),
            });
        }
        var manifestLine = Encoding.UTF8.GetBytes(new JsonObject { ["files"] = entries }.ToJsonString() + "\n");
        using var body = new MemoryStream();
        body.Write(manifestLine);
        foreach (var pair in pairs)
        {
            await using var stream = File.OpenRead(pair.Local);
            await stream.CopyToAsync(body);
        }
        body.Position = 0;
        using var request = new HttpRequestMessage(HttpMethod.Post,
            FilesUri("/files/batch/upload" + (overwrite ? "?overwrite=true" : "")))
        {
            Content = new StreamContent(body),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Content.Headers.ContentLength = body.Length;
        using var response = await SendHttpAsync(request);
        Console.WriteLine(Program.Redact(await response.Content.ReadAsStringAsync(), _token));
        return response.IsSuccessStatusCode ? 0 : 1;
    }

    public async Task<int> DownloadManyAsync(string manifestFile)
    {
        var pairs = await ReadManifestAsync(manifestFile);
        var requestBody = new JsonObject
        {
            ["paths"] = new JsonArray(pairs.Select(p => (JsonNode)p.Remote).ToArray()),
        };
        using var downloadManyRequest = new HttpRequestMessage(HttpMethod.Post,
            FilesUri("/files/batch/download"))
        {
            Content = new StringContent(requestBody.ToJsonString(),
                Encoding.UTF8, "application/json"),
        };
        using var response = await SendHttpAsync(downloadManyRequest,
            HttpCompletionOption.ResponseHeadersRead);
        if (!response.IsSuccessStatusCode)
        {
            Console.Error.WriteLine(Program.Redact(await response.Content.ReadAsStringAsync(), _token));
            return 1;
        }
        await using var stream = await response.Content.ReadAsStreamAsync();
        var manifest = await ReadLineJsonAsync(stream);
        var entries = manifest["files"] as JsonArray ?? throw new InvalidOperationException("bad manifest");
        if (entries.Count != pairs.Count) throw new InvalidOperationException("manifest count mismatch");
        var results = new JsonArray();
        for (var i = 0; i < pairs.Count; i++)
        {
            var size = entries[i]?["size"] is JsonValue sv && sv.TryGetValue<long>(out var sz) && sz >= 0
                ? sz
                : throw new InvalidOperationException("bad entry size");
            var expected = entries[i]?["sha256"] is JsonValue hv &&
                           hv.TryGetValue<string>(out var hs) && hs.Length > 0
                ? hs
                : throw new InvalidOperationException("bad entry sha256");
            var digest = await WriteAtomicallyAsync(pairs[i].Local, async output =>
            {
                var remaining = size;
                var buffer = new byte[1024 * 1024];
                while (remaining > 0)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)));
                    if (read == 0) throw new InvalidOperationException($"download truncated: {pairs[i].Remote}");
                    await output.WriteAsync(buffer.AsMemory(0, read));
                    remaining -= read;
                }
            }, expected);
            results.Add(new JsonObject
            {
                ["path"] = pairs[i].Remote, ["local_path"] = pairs[i].Local,
                ["size"] = size, ["sha256"] = digest,
            });
        }
        Console.WriteLine(new JsonObject { ["files"] = results }.ToJsonString());
        return 0;
    }

    private static async Task<JsonObject> ReadLineJsonAsync(Stream stream)
    {
        var bytes = new List<byte>();
        var one = new byte[1];
        while (await stream.ReadAsync(one) == 1)
        {
            if (one[0] == (byte)'\n') break;
            bytes.Add(one[0]);
        }
        try
        {
            return JsonNode.Parse(Encoding.UTF8.GetString(bytes.ToArray())) as JsonObject
                ?? throw new InvalidOperationException("bad manifest line");
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("bad manifest line");
        }
    }
}

// Fetches a credential surrogate from the Muse connector auth socket.
// The returned value is not the real key: the Muse runtime replaces it
// with the real credential only on an approved https request to the
// registered host. Never log or persist the surrogate.
internal static class MuseSurrogate
{
    public static async Task<string> FetchAsync(string socketPath, string connectorName, int timeoutSeconds)
    {
        if (!File.Exists(socketPath))
            throw new InvalidOperationException(
                $"Muse auth socket not found: {socketPath} (muse-connector mode only works inside Muse)");
        var payload = new JsonObject { ["name"] = connectorName }.ToJsonString();
        var request =
            "POST /v1/credentials/surrogate HTTP/1.1\r\n" +
            "Host: authd.local\r\n" +
            "Content-Type: application/json\r\n" +
            $"Content-Length: {Encoding.UTF8.GetByteCount(payload)}\r\n" +
            "Connection: close\r\n\r\n" + payload;
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cts.Token);
        await socket.SendAsync(Encoding.UTF8.GetBytes(request), SocketFlags.None, cts.Token);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await socket.ReceiveAsync(chunk, SocketFlags.None, cts.Token)) > 0)
            buffer.Write(chunk, 0, read);
        var raw = Encoding.UTF8.GetString(buffer.ToArray());
        var split = raw.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        if (split < 0)
            throw new InvalidOperationException("Muse auth socket returned a malformed HTTP response");
        var head = raw[..split];
        var statusLine = head.Split("\r\n")[0].Split(' ');
        if (statusLine.Length < 2 || !int.TryParse(statusLine[1], out var status))
            throw new InvalidOperationException("Muse auth socket returned a malformed status line");
        var body = raw[(split + 4)..];
        if (head.Contains("transfer-encoding: chunked", StringComparison.OrdinalIgnoreCase))
            body = DecodeChunked(body);
        if (status != 200)
            throw new InvalidOperationException($"Muse auth socket returned HTTP {status}");
        JsonObject? root;
        try { root = JsonNode.Parse(body) as JsonObject; }
        catch (JsonException)
        {
            throw new InvalidOperationException("Muse auth socket response is not valid JSON");
        }
        var entries = root?["credentials"] as JsonArray
            ?? throw new InvalidOperationException("Muse auth socket response has no credentials array");
        foreach (var entry in entries)
        {
            var entryName = entry?["name"] is JsonValue nv && nv.TryGetValue<string>(out var n) ? n : null;
            if (entryName != "access_token") continue;
            var placement = entry?["placement"] is JsonValue pv && pv.TryGetValue<string>(out var pl)
                ? pl : null;
            if (placement != "bearer_header")
                throw new InvalidOperationException(
                    $"unsupported credential placement for muse-connector mode: {placement ?? "<none>"} (only bearer_header)");
            var surrogate = entry?["surrogate"] is JsonValue sv && sv.TryGetValue<string>(out var sg)
                ? sg.Trim() : "";
            if (!surrogate.StartsWith("hsurr:", StringComparison.Ordinal))
                throw new InvalidOperationException("Muse auth socket returned a non-surrogate value");
            return surrogate;
        }
        throw new InvalidOperationException($"no access_token surrogate for connector {connectorName}");
    }

    private static string DecodeChunked(string body)
    {
        var result = new StringBuilder();
        var pos = 0;
        while (pos < body.Length)
        {
            var eol = body.IndexOf("\r\n", pos, StringComparison.Ordinal);
            if (eol < 0) break;
            var sizeText = body[pos..eol].Split(';')[0].Trim();
            if (!int.TryParse(sizeText, System.Globalization.NumberStyles.HexNumber, null, out var size))
                throw new InvalidOperationException("malformed chunked response from Muse auth socket");
            if (size == 0) break;
            if (size < 0 || eol + 2 + size > body.Length)
                throw new InvalidOperationException("malformed chunked response from Muse auth socket");
            result.Append(body.AsSpan(eol + 2, size));
            pos = eol + 2 + size + 2;
        }
        return result.ToString();
    }
}

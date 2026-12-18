using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;

// Black-box tests for WindowsMcpClient: run the built client against a stub
// HTTP server and a fake Muse auth socket. Prints PASS/FAIL per case;
// exit code = number of failures. No external packages.
var failures = 0;
var total = 0;
void Check(string name, bool condition, string detail = "")
{
    total++;
    Console.WriteLine($"{(condition ? "PASS" : "FAIL")} {name}{(condition ? "" : " :: " + detail)}");
    if (!condition) failures++;
}

var tmp = Directory.CreateDirectory(
    Path.Combine(Path.GetTempPath(), "windowsmcpclient-tests-" + Guid.NewGuid().ToString("N")));
var clientDll = Path.Combine(AppContext.BaseDirectory, "WindowsMcpClient.dll");
var emptyConfig = Path.Combine(tmp.FullName, "empty.json");
File.WriteAllText(emptyConfig, "{}");

// ---- stub HTTP server ----
var port = FreePort();
var requests = new List<(string Method, string Path, string? Auth, string Body)>();
var gate = new object();
var bodies = new System.Collections.Concurrent.ConcurrentDictionary<HttpListenerContext, string>();
Func<HttpListenerContext, Task>? handler = null;
using var listener = new HttpListener();
listener.Prefixes.Add($"http://127.0.0.1:{port}/");
listener.Start();
var serverTask = Task.Run(async () =>
{
    while (listener.IsListening)
    {
        HttpListenerContext ctx;
        try { ctx = await listener.GetContextAsync(); }
        catch { break; }
        _ = Task.Run(async () =>
        {
            try
            {
                string body;
                using (var reader = new StreamReader(ctx.Request.InputStream))
                    body = await reader.ReadToEndAsync();
                lock (gate)
                    requests.Add((ctx.Request.HttpMethod, ctx.Request.Url!.AbsolutePath,
                        ctx.Request.Headers["Authorization"], body));
                // Re-expose the captured body to handlers that need it.
                bodies[ctx] = body;
                if (handler is not null) await handler(ctx);
                else await Respond(ctx, 500, "no handler");
            }
            catch (Exception ex) { Console.Error.WriteLine("stub error: " + ex.Message); try { ctx.Response.Abort(); } catch { } }
        });
    }
});
var endpoint = $"http://127.0.0.1:{port}/mcp";

static async Task Respond(HttpListenerContext ctx, int status, string body,
    string contentType = "application/json", params (string, string)[] headers)
{
    ctx.Response.StatusCode = status;
    ctx.Response.ContentType = contentType;
    foreach (var (k, v) in headers) ctx.Response.Headers[k] = v;
    var bytes = Encoding.UTF8.GetBytes(body);
    ctx.Response.ContentLength64 = bytes.Length;
    await ctx.Response.OutputStream.WriteAsync(bytes);
    ctx.Response.Close();
}

static string RpcResult(int id, string resultJson) =>
    $$"""{"jsonrpc":"2.0","id":{{id}},"result":{{resultJson}}}""";

// Default MCP handler: initialize + notifications + tools/list + tools/call.
Func<HttpListenerContext, Task> McpHandler(string toolsCallResult = """{"content":[],"isError":false}""") =>
    async ctx =>
    {
        var body = bodies[ctx];
        var msg = JsonNode.Parse(body) as JsonObject;
        var method = msg?["method"]?.GetValue<string>();
        var id = msg?["id"]?.GetValue<int>() ?? 0;
        switch (method)
        {
            case "initialize":
                await Respond(ctx, 200, RpcResult(id, """{"protocolVersion":"2025-11-25"}"""),
                    headers: ("Mcp-Session-Id", "test-session"));
                break;
            case "notifications/initialized":
                await Respond(ctx, 202, "");
                break;
            case "tools/list":
                await Respond(ctx, 200, RpcResult(id, """{"tools":[{"name":"Batch"}]}"""));
                break;
            case "tools/call":
                await Respond(ctx, 200, RpcResult(id, toolsCallResult));
                break;
            default:
                await Respond(ctx, 200, new JsonObject
                {
                    ["jsonrpc"] = "2.0", ["id"] = id,
                    ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "no method" },
                }.ToJsonString());
                break;
        }
    };

async Task<(int Exit, string Out, string Err)> RunClient(
    string[] args, Dictionary<string, string>? env = null, bool withConfig = true)
{
    var all = new List<string>();
    if (withConfig) { all.Add("--config"); all.Add(emptyConfig); }
    all.AddRange(args);
    var psi = new ProcessStartInfo("dotnet", "\"" + clientDll + "\" " +
        string.Join(" ", all.Select(a => "\"" + a.Replace("\"", "\\\"") + "\"")))
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
    };
    psi.Environment.Remove("WINDOWS_MCP_TOKEN");
    psi.Environment.Remove("WINDOWS_MCP_ENDPOINT");
    psi.Environment.Remove("WINDOWS_MCP_PROXY");
    if (env is not null) foreach (var (k, v) in env) psi.Environment[k] = v;
    using var proc = Process.Start(psi)!;
    var outTask = proc.StandardOutput.ReadToEndAsync();
    var errTask = proc.StandardError.ReadToEndAsync();
    await proc.WaitForExitAsync();
    return (proc.ExitCode, await outTask, await errTask);
}

string WriteFile(string name, string content)
{
    var path = Path.Combine(tmp.FullName, name);
    File.WriteAllText(path, content);
    return path;
}

try
{
    // ---------- happy path + credential precedence ----------
    handler = McpHandler();
    lock (gate) requests.Clear();
    var cfgToken = WriteFile("cfg-token.json",
        $$"""{"endpoint":"{{endpoint}}","token":"config-token"}""");
    var r = await RunClient(new[] { "--config", cfgToken, "list-tools" },
        new() { ["WINDOWS_MCP_TOKEN"] = "env-token" }, withConfig: false);
    Check("list-tools config token wins over env", r.Exit == 0 &&
        requests.Any(q => q.Auth == "Bearer config-token"), r.Err);

    lock (gate) requests.Clear();
    r = await RunClient(new[] { "--endpoint", endpoint, "list-tools" },
        new() { ["WINDOWS_MCP_TOKEN"] = "env-token" });
    Check("list-tools env token fallback", r.Exit == 0 &&
        requests.Any(q => q.Auth == "Bearer env-token"), r.Err);

    var cfgEmptyToken = WriteFile("cfg-empty.json",
        $$"""{"endpoint":"{{endpoint}}","token":""}""");
    lock (gate) requests.Clear();
    r = await RunClient(new[] { "--config", cfgEmptyToken, "list-tools" },
        new() { ["WINDOWS_MCP_TOKEN"] = "env-token" }, withConfig: false);
    Check("empty config token falls back to env", r.Exit == 0 &&
        requests.Any(q => q.Auth == "Bearer env-token"), r.Err);

    lock (gate) requests.Clear();
    r = await RunClient(new[] { "--config", cfgToken, "--credential-source", "env", "list-tools" },
        new() { ["WINDOWS_MCP_TOKEN"] = "env-token" }, withConfig: false);
    Check("env source ignores config token", r.Exit == 0 &&
        requests.Any(q => q.Auth == "Bearer env-token") &&
        !requests.Any(q => q.Auth == "Bearer config-token"), r.Err);

    lock (gate) requests.Clear();
    r = await RunClient(new[] { "--endpoint", endpoint, "list-tools" });
    Check("no token sends no Authorization header", r.Exit == 0 &&
        requests.All(q => q.Auth is null), r.Err);

    var cfgSpace = WriteFile("cfg-space.json",
        $$"""{"endpoint":"{{endpoint}}","token":"has space"}""");
    r = await RunClient(new[] { "--config", cfgSpace, "list-tools" }, withConfig: false);
    Check("token with whitespace rejected without echoing it",
        r.Exit == 1 && !r.Err.Contains("has space"), r.Err);

    // CLI beats config for timeout and token-env.
    handler = async ctx =>
    {
        if (bodies[ctx].Contains("tools/list")) await Task.Delay(1500);
        await McpHandler()(ctx);
    };
    var cfgTimeout = WriteFile("cfg-timeout.json",
        $$"""{"endpoint":"{{endpoint}}","timeoutSeconds":1}""");
    r = await RunClient(new[] { "--config", cfgTimeout, "--timeout-seconds", "10", "list-tools" },
        withConfig: false);
    Check("CLI timeout beats config timeout", r.Exit == 0, r.Err);
    r = await RunClient(new[] { "--config", cfgTimeout, "list-tools" }, withConfig: false);
    Check("config timeout applies without CLI", r.Exit == 1, r.Err);

    handler = McpHandler();
    var cfgTokenEnv = WriteFile("cfg-tokenenv.json",
        $$"""{"endpoint":"{{endpoint}}","tokenEnv":"CFG_TOKEN"}""");
    lock (gate) requests.Clear();
    r = await RunClient(new[] { "--config", cfgTokenEnv, "--token-env", "CLI_TOKEN", "list-tools" },
        new() { ["CFG_TOKEN"] = "cfg", ["CLI_TOKEN"] = "cli" }, withConfig: false);
    Check("CLI token-env beats config tokenEnv", r.Exit == 0 &&
        requests.Any(q => q.Auth == "Bearer cli"), r.Err);

    // ---------- argument validation ----------
    foreach (var (name, caseArgs, needle) in new (string, string[], string)[]
    {
        ("unknown option", new[] { "--endpoint", endpoint, "--endpooint", "x", "list-tools" }, "not an option"),
        ("duplicate option", new[] { "--endpoint", endpoint, "--endpoint", endpoint, "list-tools" }, "more than once"),
        ("unknown command", new[] { "--endpoint", endpoint, "bogus" }, "unknown command"),
        ("missing command", new[] { "--endpoint", endpoint }, "command is required"),
        ("missing required option", new[] { "--endpoint", endpoint, "call-tool", "--name", "X" }, "--arguments-file is required"),
        ("overwrite on download", new[] { "--endpoint", endpoint, "download", "--remote-path", "x", "--local-path", "y", "--overwrite" }, "--overwrite is not an option"),
        ("timeout not a number", new[] { "--endpoint", endpoint, "--timeout-seconds", "abc", "list-tools" }, "integer"),
        ("timeout zero", new[] { "--endpoint", endpoint, "--timeout-seconds", "0", "list-tools" }, "between 1 and"),
        ("timeout negative", new[] { "--endpoint", endpoint, "--timeout-seconds", "-5", "list-tools" }, "between 1 and"),
        ("timeout huge", new[] { "--endpoint", endpoint, "--timeout-seconds", "99999999999", "list-tools" }, "integer"),
        ("ftp endpoint", new[] { "--endpoint", "ftp://127.0.0.1/mcp", "list-tools" }, "http or https"),
        ("relative endpoint", new[] { "--endpoint", "/mcp", "list-tools" }, "http or https"),
        ("endpoint userinfo", new[] { "--endpoint", "http://user:pass@127.0.0.1/mcp", "list-tools" }, "user info"),
        ("endpoint query", new[] { "--endpoint", endpoint + "?x=1", "list-tools" }, "query"),
        ("bad proxy", new[] { "--endpoint", endpoint, "--proxy", "not a url", "list-tools" }, "proxy must be"),
        ("empty token-env", new[] { "--endpoint", endpoint, "--token-env", "", "list-tools" }, "invalid"),
        ("bad credential source", new[] { "--endpoint", endpoint, "--credential-source", "Config", "list-tools" }, "must be config, env, or muse-connector"),
        ("option without value", new[] { "--endpoint", endpoint, "list-tools", "--proxy" }, "needs a value"),
        ("extra positional", new[] { "--endpoint", endpoint, "list-tools", "extra" }, "unexpected argument"),
    })
    {
        r = await RunClient(caseArgs);
        Check("args: " + name, r.Exit == 1 && r.Err.Contains(needle), r.Err.Trim());
    }

    // Unknown command must fail before any credential fetch.
    r = await RunClient(new[]
    {
        "--endpoint", "https://127.0.0.1:9/mcp", "--credential-source", "muse-connector",
        "--muse-authd-socket", "/nonexistent.sock", "bogus",
    });
    Check("unknown command fails before surrogate fetch",
        r.Exit == 1 && r.Err.Contains("unknown command"), r.Err);

    // ---------- config file validation ----------
    r = await RunClient(new[] { "--config", Path.Combine(tmp.FullName, "missing.json"), "list-tools" },
        withConfig: false);
    Check("explicit missing config", r.Exit == 1 && r.Err.Contains("cannot read config"), r.Err);

    var broken = WriteFile("broken.json", "{\"token\":\"SECRETVALUE\",");
    r = await RunClient(new[] { "--config", broken, "list-tools" }, withConfig: false);
    Check("broken config JSON, token not echoed",
        r.Exit == 1 && r.Err.Contains("not valid JSON") && !r.Err.Contains("SECRETVALUE"), r.Err);

    var wrongType = WriteFile("wrong.json", """{"endpoint":123}""");
    r = await RunClient(new[] { "--config", wrongType, "list-tools" }, withConfig: false);
    Check("config wrong type", r.Exit == 1 && r.Err.Contains("config endpoint must be a string"), r.Err);

    var unknownKey = WriteFile("unknown.json", """{"endpooint":"x"}""");
    r = await RunClient(new[] { "--config", unknownKey, "list-tools" }, withConfig: false);
    Check("config unknown key", r.Exit == 1 && r.Err.Contains("unknown config key"), r.Err);

    var cfgBadTimeout = WriteFile("badtimeout.json",
        $$"""{"endpoint":"{{endpoint}}","timeoutSeconds":"5"}""");
    r = await RunClient(new[] { "--config", cfgBadTimeout, "list-tools" }, withConfig: false);
    Check("config timeout wrong type", r.Exit == 1 && r.Err.Contains("must be an integer"), r.Err);

    // ---------- muse-connector mode ----------
    r = await RunClient(new[]
    {
        "--endpoint", endpoint, "--credential-source", "muse-connector", "list-tools",
    });
    Check("muse mode rejects http endpoint", r.Exit == 1 && r.Err.Contains("https"), r.Err);

    r = await RunClient(new[]
    {
        "--endpoint", "https://127.0.0.1:9/mcp", "--credential-source", "muse-connector",
        "--muse-authd-socket", Path.Combine(tmp.FullName, "no.sock"), "list-tools",
    });
    Check("muse mode missing socket", r.Exit == 1 && r.Err.Contains("socket not found"), r.Err);

    if (!OperatingSystem.IsWindows())
    {
        foreach (var (name, responseBody, needle, chunked) in new (string, string, string, bool)[]
        {
            ("placement object", """{"credentials":[{"name":"access_token","surrogate":"hsurr:x","placement":{"custom_header":"X-Key"}}]}""", "unsupported credential placement", false),
            ("non-surrogate", """{"credentials":[{"name":"access_token","surrogate":"real-key","placement":"bearer_header"}]}""", "non-surrogate", false),
            ("no access_token", """{"credentials":[]}""", "no access_token", false),
            ("bad json body", "not json", "not valid JSON", false),
        })
        {
            var sock = Path.Combine(tmp.FullName, Guid.NewGuid().ToString("N") + ".sock");
            var fake = FakeAuthSocket(sock, 200, responseBody, chunked);
            r = await RunClient(new[]
            {
                "--endpoint", "https://127.0.0.1:9/mcp", "--credential-source", "muse-connector",
                "--muse-authd-socket", sock, "list-tools",
            });
            await fake;
            Check("muse socket: " + name, r.Exit == 1 && r.Err.Contains(needle), r.Err.Trim());
        }

        var sock500 = Path.Combine(tmp.FullName, Guid.NewGuid().ToString("N") + ".sock");
        var fake500 = FakeAuthSocket(sock500, 500, "boom");
        r = await RunClient(new[]
        {
            "--endpoint", "https://127.0.0.1:9/mcp", "--credential-source", "muse-connector",
            "--muse-authd-socket", sock500, "list-tools",
        });
        await fake500;
        Check("muse socket: HTTP 500", r.Exit == 1 && r.Err.Contains("HTTP 500"), r.Err);

        // Valid surrogate (chunked): fetch succeeds, request then fails to
        // connect, and the surrogate must not appear in the error.
        var sockOk = Path.Combine(tmp.FullName, Guid.NewGuid().ToString("N") + ".sock");
        var fakeOk = FakeAuthSocket(sockOk, 200,
            """{"credentials":[{"name":"access_token","surrogate":"hsurr:SECRET","placement":"bearer_header"}]}""",
            chunked: true);
        r = await RunClient(new[]
        {
            "--endpoint", "https://127.0.0.1:9/mcp", "--credential-source", "muse-connector",
            "--muse-authd-socket", sockOk, "list-tools",
        });
        await fakeOk;
        Check("muse socket: chunked surrogate fetched, not leaked",
            r.Exit == 1 && !r.Err.Contains("hsurr:SECRET") && !r.Err.Contains("socket"), r.Err);
    }

    // ---------- call-tool / batch ----------
    handler = McpHandler();
    var argsFile = WriteFile("args.json", """{"x":1}""");
    r = await RunClient(new[] { "--endpoint", endpoint, "call-tool", "--name", "T", "--arguments-file", argsFile });
    Check("call-tool ok", r.Exit == 0, r.Err);

    handler = McpHandler("""{"content":[],"isError":true}""");
    r = await RunClient(new[] { "--endpoint", endpoint, "call-tool", "--name", "T", "--arguments-file", argsFile });
    Check("call-tool isError exit 1", r.Exit == 1, r.Out + r.Err);

    handler = McpHandler();
    lock (gate) requests.Clear();
    var argsArray = WriteFile("args-array.json", "[1,2]");
    r = await RunClient(new[] { "--endpoint", endpoint, "call-tool", "--name", "T", "--arguments-file", argsArray });
    Check("call-tool arguments array rejected before initialize",
        r.Exit == 1 && requests.Count == 0, r.Err);

    lock (gate) requests.Clear();
    r = await RunClient(new[]
    {
        "--endpoint", endpoint, "call-tool", "--name", "T",
        "--arguments-file", Path.Combine(tmp.FullName, "nope.json"),
    });
    Check("call-tool missing arguments file before initialize",
        r.Exit == 1 && requests.Count == 0, r.Err);

    var callsArray = WriteFile("calls.json", """[{"name":"T","arguments":{}}]""");
    r = await RunClient(new[] { "--endpoint", endpoint, "batch", "--calls-file", callsArray });
    Check("batch calls array", r.Exit == 0, r.Err);
    var callsObject = WriteFile("calls-obj.json", """{"calls":[{"name":"T","arguments":{}}]}""");
    r = await RunClient(new[] { "--endpoint", endpoint, "batch", "--calls-file", callsObject });
    Check("batch calls object", r.Exit == 0, r.Err);

    // ---------- server response shapes ----------
    handler = async ctx => await Respond(ctx, 401, "unauthorized");
    r = await RunClient(new[] { "--endpoint", endpoint, "list-tools" });
    Check("server 401", r.Exit == 1 && r.Err.Contains("HTTP 401"), r.Err);

    handler = async ctx => await Respond(ctx, 302, "", headers: ("Location", "http://127.0.0.1:9/elsewhere"));
    r = await RunClient(new[] { "--endpoint", endpoint, "list-tools" });
    Check("redirect not followed", r.Exit == 1 && r.Err.Contains("HTTP 302"), r.Err);

    // Token echoed by the server must be redacted from client output.
    handler = async ctx => await Respond(ctx, 500, "echo Bearer env-token here");
    r = await RunClient(new[] { "--endpoint", endpoint, "upload",
        "--local-path", argsFile, "--remote-path", "C:\\x" },
        new() { ["WINDOWS_MCP_TOKEN"] = "env-token" });
    Check("server echo of token redacted", r.Exit == 1 &&
        !r.Out.Contains("env-token") && r.Out.Contains("<redacted>"), r.Out);

    handler = async ctx =>
    {
        var body = bodies[ctx];
        var msg = JsonNode.Parse(body) as JsonObject;
        var method = msg?["method"]?.GetValue<string>();
        var id = msg?["id"]?.GetValue<int>() ?? 0;
        if (method == "initialize")
            await Respond(ctx, 200, RpcResult(id, """{"protocolVersion":"2025-11-25"}"""));
        else if (method == "notifications/initialized")
            await Respond(ctx, 202, "");
        else
            await Respond(ctx, 200,
                "data: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/progress\",\"params\":{}}\n\n" +
                $"data: {RpcResult(id, """{"tools":[]}""")}\n\n",
                "text/event-stream");
    };
    r = await RunClient(new[] { "--endpoint", endpoint, "list-tools" });
    Check("SSE notification then result", r.Exit == 0, r.Err);

    handler = async ctx =>
    {
        var body = bodies[ctx];
        var msg = JsonNode.Parse(body) as JsonObject;
        var method = msg?["method"]?.GetValue<string>();
        var id = msg?["id"]?.GetValue<int>() ?? 0;
        if (method == "initialize")
            await Respond(ctx, 200, RpcResult(id, """{"protocolVersion":"2025-11-25"}"""));
        else if (method == "notifications/initialized")
            await Respond(ctx, 202, "");
        else // no trailing blank line after the final event
            await Respond(ctx, 200, $"data: {RpcResult(id, """{"tools":[]}""")}\n",
                "text/event-stream");
    };
    r = await RunClient(new[] { "--endpoint", endpoint, "list-tools" });
    Check("SSE final event without blank line", r.Exit == 0, r.Err);

    handler = async ctx =>
    {
        var body = bodies[ctx];
        var msg = JsonNode.Parse(body) as JsonObject;
        var method = msg?["method"]?.GetValue<string>();
        var id = msg?["id"]?.GetValue<int>() ?? 0;
        if (method == "initialize")
            await Respond(ctx, 200, RpcResult(id, """{"protocolVersion":"2025-11-25"}"""));
        else if (method == "notifications/initialized")
            await Respond(ctx, 202, "");
        else
            await Respond(ctx, 200,
                """{"jsonrpc":"2.0","id":null,"error":{"code":-32000,"message":"boom"}}""");
    };
    r = await RunClient(new[] { "--endpoint", endpoint, "list-tools" });
    Check("MCP error with null id", r.Exit == 1 && r.Err.Contains("boom"), r.Err);

    // ---------- result file ----------
    handler = McpHandler("""{"content":[{"type":"text","text":"full-result"}],"isError":false}""");
    r = await RunClient(new[] { "--endpoint", endpoint, "call-tool",
        "--name", "T", "--arguments-file", argsFile });
    Check("result default stdout full", r.Exit == 0 &&
        r.Out.Contains("full-result"), r.Out + r.Err);
    var resultFile = Path.Combine(tmp.FullName, "result.json");
    r = await RunClient(new[] { "--endpoint", endpoint,
        "--result-file", resultFile, "call-tool",
        "--name", "T", "--arguments-file", argsFile });
    var summary = JsonNode.Parse(r.Out) as JsonObject;
    Check("result file summary only on stdout",
        r.Exit == 0 && summary?["success"]?.GetValue<bool>() == true &&
        summary["size"]!.GetValue<long>() ==
            new FileInfo(resultFile).Length &&
        !r.Out.Contains("full-result") &&
        File.ReadAllText(resultFile).Contains("full-result"),
        r.Out + r.Err);
    r = await RunClient(new[] { "--endpoint", endpoint,
        "--result-file", resultFile, "call-tool",
        "--name", "T", "--arguments-file", argsFile });
    Check("result file overwrite refused",
        r.Exit == 1 && r.Err.Contains("already exists"), r.Err);
    r = await RunClient(new[] { "--endpoint", endpoint,
        "--result-file", resultFile, "--overwrite-result", "call-tool",
        "--name", "T", "--arguments-file", argsFile });
    Check("result file overwrite explicit", r.Exit == 0, r.Err);

    // ---------- parallel: overlap, order, failure isolation ----------
    var spans = new System.Collections.Concurrent.ConcurrentDictionary<
        string, (long Start, long End)>();
    handler = async ctx =>
    {
        var msg = JsonNode.Parse(bodies[ctx]) as JsonObject;
        var method = msg?["method"]?.GetValue<string>();
        var id = msg?["id"]?.GetValue<int>() ?? 0;
        if (method == "initialize")
            await Respond(ctx, 200, RpcResult(id, """{"protocolVersion":"2025-11-25"}"""));
        else if (method == "notifications/initialized")
            await Respond(ctx, 202, "");
        else
        {
            var marker = msg?["params"]?["arguments"]?["marker"]
                ?.GetValue<string>() ?? "";
            var start = Environment.TickCount64;
            await Task.Delay(marker == "slow" ? 1500 : 100);
            spans[marker] = (start, Environment.TickCount64);
            if (marker == "fail")
                await Respond(ctx, 200, RpcResult(id,
                    """{"content":[],"isError":true}"""));
            else
                await Respond(ctx, 200, RpcResult(id,
                    "{\"content\":[{\"type\":\"text\",\"text\":\"" +
                    marker + "\"}],\"isError\":false}"));
        }
    };
    var parallelCalls = WriteFile("parallel.json",
        """[{"name":"T","arguments":{"marker":"slow"}},{"name":"T","arguments":{"marker":"fast"}},{"name":"T","arguments":{"marker":"fail"}}]""");
    var parallelResultFile = Path.Combine(tmp.FullName, "parallel-result.json");
    r = await RunClient(new[] { "--endpoint", endpoint,
        "--result-file", parallelResultFile,
        "parallel", "--calls-file", parallelCalls });
    var parallelSummary = JsonNode.Parse(r.Out) as JsonObject;
    var parallelDoc = JsonNode.Parse(
        File.ReadAllText(parallelResultFile)) as JsonObject;
    var parallelResults = parallelDoc?["results"] as JsonArray;
    Check("parallel overlap slow and fast",
        spans.TryGetValue("slow", out var slowSpan) &&
        spans.TryGetValue("fast", out var fastSpan) &&
        fastSpan.Start < slowSpan.End && fastSpan.End < slowSpan.End,
        string.Join(";", spans.Select(kv =>
            $"{kv.Key}:{kv.Value.Start}-{kv.Value.End}")));
    Check("parallel order and failure isolation",
        r.Exit == 1 &&
        parallelSummary?["completed"]?.GetValue<int>() == 2 &&
        parallelSummary["failed"]?.GetValue<int>() == 1 &&
        parallelResults is { Count: 3 } &&
        parallelResults[0]?["index"]?.GetValue<int>() == 0 &&
        parallelResults[0]?["status"]?.GetValue<string>() == "ok" &&
        parallelResults[1]?["index"]?.GetValue<int>() == 1 &&
        parallelResults[1]?["status"]?.GetValue<string>() == "ok" &&
        parallelResults[2]?["index"]?.GetValue<int>() == 2 &&
        parallelResults[2]?["status"]?.GetValue<string>() == "error",
        r.Out + r.Err + File.ReadAllText(parallelResultFile));

    // ---------- Terminal wait / timeout alignment / recovery ----------
    var terminalModes = new List<string>();
    var terminalBehavior = "disconnect";
    var waitCalls = 0;
    string? runCommandId = null;
    string? resultCommandId = null;
    handler = async ctx =>
    {
        var msg = JsonNode.Parse(bodies[ctx]) as JsonObject;
        var method = msg?["method"]?.GetValue<string>();
        var id = msg?["id"]?.GetValue<int>() ?? 0;
        if (method == "initialize")
        {
            await Respond(ctx, 200, RpcResult(id, """{"protocolVersion":"2025-11-25"}"""));
            return;
        }
        if (method == "notifications/initialized")
        {
            await Respond(ctx, 202, "");
            return;
        }
        var mode = msg?["params"]?["arguments"]?["mode"]
            ?.GetValue<string>() ?? "";
        lock (gate) terminalModes.Add(mode);
        if (mode == "run")
            runCommandId = msg?["params"]?["arguments"]?["command_id"]
                ?.GetValue<string>();
        if (mode == "result")
            resultCommandId = msg?["params"]?["arguments"]?["command_id"]
                ?.GetValue<string>() ?? resultCommandId;
        string Result(string structured) =>
            "{\"content\":[],\"isError\":false,\"structuredContent\":" +
            structured + "}";
        switch (mode)
        {
            case "list":
                await Respond(ctx, 200, RpcResult(id,
                    Result("""{"sessions":[{"session_id":"work","output_offset":42}]}""")));
                break;
            case "run" when terminalBehavior == "disconnect":
                ctx.Response.Abort();
                break;
            case "run" when terminalBehavior.StartsWith("paging"):
                await Respond(ctx, 200, RpcResult(id,
                    Result("{\"completed\":true,\"output\":\"part1-\"," +
                        "\"offset\":42,\"next_offset\":48," +
                        "\"output_end_offset\":54,\"has_more\":true," +
                        "\"truncated\":true,\"output_lost\":false," +
                        "\"command_id\":\"" + runCommandId + "\"}")));
                break;
            case "run" when terminalBehavior == "slow":
                await Task.Delay(2500);
                await Respond(ctx, 200, RpcResult(id,
                    Result("""{"completed":true,"output":"slow-send"}""")));
                break;
            case "result":
                var waitOffset = msg?["params"]?["arguments"]?["offset"]
                    ?.GetValue<int>() ?? -1;
                var call = Interlocked.Increment(ref waitCalls);
                if (terminalBehavior.StartsWith("paging"))
                {
                    if (terminalBehavior == "paging-disconnect" &&
                        call == 1)
                    {
                        ctx.Response.Abort();
                        break;
                    }
                    await Respond(ctx, 200, RpcResult(id,
                        Result("{\"completed\":true," +
                            "\"output\":\"part2\"," +
                            "\"offset\":" + waitOffset + "," +
                            "\"next_offset\":54," +
                            "\"output_end_offset\":54," +
                            "\"has_more\":false," +
                            "\"truncated\":false," +
                            "\"output_lost\":false}")));
                    break;
                }
                if (terminalBehavior.StartsWith("segment-"))
                {
                    var seg = msg?["params"]?["arguments"]?["timeout_seconds"]
                        ?.GetValue<double>() ?? 0;
                    await Task.Delay(TimeSpan.FromSeconds(seg));
                }
                if (terminalBehavior == "segment-disconnect" && call == 2)
                {
                    ctx.Response.Abort();
                    break;
                }
                var done = terminalBehavior switch
                {
                    "segment-complete" => call >= 3,
                    "segment-never" => false,
                    "segment-disconnect" => call >= 3,
                    _ => true,
                };
                await Respond(ctx, 200, RpcResult(id,
                    Result("{\"completed\":" +
                        (done ? "true" : "false") +
                        ",\"timed_out\":" + (done ? "false" : "true") +
                        ",\"output\":\"recovered-" + waitOffset + "\"}")));
                break;
            default:
                await Respond(ctx, 200, RpcResult(id, Result("{}")));
                break;
        }
    };
    var sendArgs = WriteFile("terminal-send.json",
        """{"mode":"run","session_id":"work","command":"echo hi","timeout_seconds":30}""");
    terminalBehavior = "disconnect";
    lock (gate) terminalModes.Clear();
    r = await RunClient(new[] { "--endpoint", endpoint, "call-tool",
        "--name", "Terminal", "--arguments-file", sendArgs });
    Check("terminal disconnect recovers with result, run once",
        r.Exit == 0 && r.Out.Contains("recovered-") &&
        terminalModes.Count(m => m == "run") == 1 &&
        terminalModes.Contains("list") &&
        terminalModes.Contains("result") &&
        runCommandId is { Length: > 0 } &&
        resultCommandId == runCommandId &&
        r.Err.Contains("without re-sending"),
        r.Out + r.Err + string.Join(",", terminalModes));
    // Explicit shorter client timeout: respected, warned, recovered.
    terminalBehavior = "slow";
    lock (gate) terminalModes.Clear();
    r = await RunClient(new[] { "--endpoint", endpoint,
        "--timeout-seconds", "1", "call-tool",
        "--name", "Terminal", "--arguments-file", sendArgs });
    Check("terminal explicit short timeout warns and recovers",
        r.Exit == 0 && r.Out.Contains("recovered-") &&
        resultCommandId == runCommandId &&
        r.Err.Contains("explicit client timeout") &&
        terminalModes.Count(m => m == "run") == 1,
        r.Out + r.Err + string.Join(",", terminalModes));
    // wait immediate return through the client.
    var waitArgs = WriteFile("terminal-wait.json",
        """{"mode":"result","session_id":"work","offset":42,"timeout_seconds":30}""");
    r = await RunClient(new[] { "--endpoint", endpoint, "call-tool",
        "--name", "Terminal", "--arguments-file", waitArgs });
    Check("terminal result immediate through client",
        r.Exit == 0 && r.Out.Contains("recovered-42"), r.Out + r.Err);

    // Segmented wait: renewal until completion, total bound, and a
    // disconnect between renewals. Segment 1s, totals a few seconds.
    var segmentWaitArgs = WriteFile("terminal-wait-segment.json",
        """{"mode":"result","session_id":"work","offset":42,"timeout_seconds":10}""");
    terminalBehavior = "segment-complete";
    waitCalls = 0;
    r = await RunClient(new[] { "--endpoint", endpoint,
        "--result-segment-seconds", "1", "call-tool",
        "--name", "Terminal", "--arguments-file", segmentWaitArgs });
    Check("terminal segmented result completes on renewal",
        r.Exit == 0 && r.Out.Contains("recovered-42") && waitCalls == 3,
        r.Out + r.Err + $" waitCalls={waitCalls}");
    var segmentTotalArgs = WriteFile("terminal-wait-total.json",
        """{"mode":"result","session_id":"work","offset":42,"timeout_seconds":2}""");
    terminalBehavior = "segment-never";
    waitCalls = 0;
    r = await RunClient(new[] { "--endpoint", endpoint,
        "--result-segment-seconds", "1", "call-tool",
        "--name", "Terminal", "--arguments-file", segmentTotalArgs });
    Check("terminal segmented result total bound",
        r.Exit == 0 && r.Out.Contains("\"timed_out\":true") &&
        waitCalls == 2,
        r.Out + r.Err + $" waitCalls={waitCalls}");
    terminalBehavior = "segment-disconnect";
    waitCalls = 0;
    r = await RunClient(new[] { "--endpoint", endpoint,
        "--result-segment-seconds", "1", "call-tool",
        "--name", "Terminal", "--arguments-file", segmentWaitArgs });
    Check("terminal segmented result disconnect between renewals",
        r.Exit == 0 && r.Out.Contains("recovered-42") && waitCalls == 3 &&
        r.Err.Contains("renewing result"),
        r.Out + r.Err + $" waitCalls={waitCalls}");

    // Output paging assembly: no explicit max_output_chars means
    // the client follows next_offset and assembles the full output;
    // an explicit cap is respected and never paged past; a
    // disconnect during paging retries the same offset.
    terminalBehavior = "paging";
    waitCalls = 0;
    lock (gate) terminalModes.Clear();
    r = await RunClient(new[] { "--endpoint", endpoint, "call-tool",
        "--name", "Terminal", "--arguments-file", sendArgs });
    Check("terminal default cap auto-assembles paged output",
        r.Exit == 0 && r.Out.Contains("part1-part2") &&
        r.Out.Contains("\"has_more\":false") && waitCalls == 1 &&
        terminalModes.Count(m => m == "run") == 1,
        r.Out + r.Err + $" waitCalls={waitCalls}");
    var explicitCapArgs = WriteFile("terminal-explicit-cap.json",
        """{"mode":"run","session_id":"work","command":"echo hi","timeout_seconds":30,"max_output_chars":6}""");
    terminalBehavior = "paging";
    waitCalls = 0;
    lock (gate) terminalModes.Clear();
    r = await RunClient(new[] { "--endpoint", endpoint, "call-tool",
        "--name", "Terminal", "--arguments-file", explicitCapArgs });
    Check("terminal explicit max_output_chars respected no paging",
        r.Exit == 0 && r.Out.Contains("part1-") &&
        !r.Out.Contains("part2") &&
        r.Out.Contains("\"truncated\":true") &&
        r.Out.Contains("\"next_offset\":48") && waitCalls == 0,
        r.Out + r.Err + $" waitCalls={waitCalls}");
    terminalBehavior = "paging-disconnect";
    waitCalls = 0;
    lock (gate) terminalModes.Clear();
    r = await RunClient(new[] { "--endpoint", endpoint, "call-tool",
        "--name", "Terminal", "--arguments-file", sendArgs });
    Check("terminal paging disconnect recovers same offset",
        r.Exit == 0 && r.Out.Contains("part1-part2") &&
        waitCalls == 2 &&
        terminalModes.Count(m => m == "run") == 1,
        r.Out + r.Err + $" waitCalls={waitCalls}");

    // ---------- Batch: long Terminal run segmentation/assembly ----------
    // The stub simulates server Batch chunks and direct Terminal
    // calls, recording execution order across both.
    var batchOrder = new List<string>();
    var batchBehavior = "long-complete";
    var batchRequests = 0;
    var batchRunCalls = 0;
    var batchResultCalls = 0;
    string? batchInjectedId = null;
    var batchResultIds = new List<string?>();
    void ResetBatchStub(string behavior)
    {
        batchBehavior = behavior;
        batchRequests = 0;
        batchRunCalls = 0;
        batchResultCalls = 0;
        batchInjectedId = null;
        lock (gate) { batchOrder.Clear(); batchResultIds.Clear(); }
    }
    handler = async ctx =>
    {
        var msg = JsonNode.Parse(bodies[ctx]) as JsonObject;
        var method = msg?["method"]?.GetValue<string>();
        var id = msg?["id"]?.GetValue<int>() ?? 0;
        if (method == "initialize")
        {
            await Respond(ctx, 200, RpcResult(id, """{"protocolVersion":"2025-11-25"}"""));
            return;
        }
        if (method == "notifications/initialized")
        {
            await Respond(ctx, 202, "");
            return;
        }
        var toolName = msg?["params"]?["name"]?.GetValue<string>() ?? "";
        var toolArgs = msg?["params"]?["arguments"] as JsonObject
            ?? new JsonObject();
        string Result(string structured) =>
            "{\"content\":[],\"isError\":false,\"structuredContent\":" +
            structured + "}";
        if (toolName == "Batch")
        {
            Interlocked.Increment(ref batchRequests);
            var steps = toolArgs["calls"] as JsonArray ?? new JsonArray();
            var stop = toolArgs["stop_on_error"]?.GetValue<bool>() ?? true;
            var entries = new JsonArray();
            var stopped = false;
            for (var i = 0; i < steps.Count; i++)
            {
                var step = steps[i] as JsonObject ?? new JsonObject();
                var stepName = step["name"]?.GetValue<string>() ?? "";
                var stepArgs = step["arguments"] as JsonObject
                    ?? new JsonObject();
                var marker = stepArgs["marker"]?.GetValue<string>()
                    ?? stepArgs["mode"]?.GetValue<string>() ?? stepName;
                if (stopped)
                {
                    entries.Add(new JsonObject
                    {
                        ["index"] = i, ["tool"] = stepName,
                        ["status"] = "skipped",
                        ["reason"] = "not executed: batch stopped",
                    });
                    continue;
                }
                lock (gate) batchOrder.Add("batch:" + marker);
                if (marker == "fail")
                {
                    entries.Add(new JsonObject
                    {
                        ["index"] = i, ["tool"] = stepName,
                        ["status"] = "error",
                        ["error"] = new JsonObject
                        {
                            ["code"] = "RuntimeError",
                            ["message"] = "marker fail",
                        },
                        ["duration_ms"] = 1,
                    });
                    if (stop) stopped = true;
                    continue;
                }
                JsonObject entryResult;
                if (stepName == "Terminal")
                {
                    batchInjectedId =
                        stepArgs["command_id"]?.GetValue<string>();
                    entryResult = new JsonObject
                    {
                        ["structured"] = JsonNode.Parse(
                            "{\"completed\":true,\"output\":\"part1-\"," +
                            "\"offset\":42,\"next_offset\":48," +
                            "\"output_end_offset\":54,\"has_more\":true," +
                            "\"truncated\":true,\"output_lost\":false}"),
                    };
                }
                else
                {
                    entryResult = new JsonObject
                    {
                        ["text"] = marker,
                    };
                }
                entries.Add(new JsonObject
                {
                    ["index"] = i, ["tool"] = stepName,
                    ["status"] = "ok", ["result"] = entryResult,
                    ["duration_ms"] = 1,
                });
            }
            var payload = new JsonObject
            {
                ["results"] = entries,
                ["stop_on_error"] = stop,
                ["timeout_seconds"] = null,
                ["max_text_chars_per_call"] = null,
                ["max_total_text_chars"] = null,
                ["include_binary_payloads"] = false,
                ["timed_out"] = false,
                ["elapsed_ms"] = 1,
                ["stopped_at"] = null,
                ["completed"] = entries.Count(e =>
                    e?["status"]?.GetValue<string>() == "ok"),
                ["failed"] = entries.Count(e =>
                    e?["status"]?.GetValue<string>() == "error"),
                ["skipped"] = entries.Count(e =>
                    e?["status"]?.GetValue<string>() == "skipped"),
            };
            await Respond(ctx, 200, RpcResult(id, new JsonObject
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
            }.ToJsonString()));
            return;
        }
        // Direct Terminal call.
        var mode = toolArgs["mode"]?.GetValue<string>() ?? "";
        lock (gate) batchOrder.Add("terminal:" + mode);
        switch (mode)
        {
            case "list":
                await Respond(ctx, 200, RpcResult(id,
                    Result("""{"sessions":[{"session_id":"work","output_offset":42}]}""")));
                break;
            case "run":
                Interlocked.Increment(ref batchRunCalls);
                if (batchBehavior == "disconnect")
                {
                    ctx.Response.Abort();
                    break;
                }
                await Respond(ctx, 200, RpcResult(id,
                    Result("{\"completed\":false,\"timed_out\":true," +
                        "\"running\":true,\"output\":\"\"," +
                        "\"offset\":42,\"next_offset\":42," +
                        "\"has_more\":false,\"command_id\":\"" +
                        (toolArgs["command_id"]?.GetValue<string>() ?? "") +
                        "\"}")));
                break;
            case "result":
                var call = Interlocked.Increment(ref batchResultCalls);
                var offset = toolArgs["offset"]?.GetValue<int>() ?? -1;
                lock (gate)
                    batchResultIds.Add(
                        toolArgs["command_id"]?.GetValue<string>());
                if (batchBehavior == "chunk-assembly" ||
                    batchBehavior == "explicit-cap")
                {
                    await Respond(ctx, 200, RpcResult(id,
                        Result("{\"completed\":true," +
                            "\"output\":\"part2\",\"offset\":" + offset +
                            ",\"next_offset\":54," +
                            "\"output_end_offset\":54," +
                            "\"has_more\":false,\"truncated\":false," +
                            "\"output_lost\":false}")));
                    break;
                }
                if (batchBehavior == "timeout-recover")
                    await Task.Delay(TimeSpan.FromSeconds(
                        toolArgs["timeout_seconds"]?.GetValue<double>()
                        ?? 0));
                var done = batchBehavior switch
                {
                    "long-complete" => offset >= 50 || call >= 2,
                    "timeout-recover" => call >= 3,
                    _ => true,
                };
                var output = batchBehavior switch
                {
                    "long-complete" when offset >= 50 => "done",
                    "long-complete" => "long-",
                    "timeout-recover" => "recovered-after-timeout",
                    "disconnect" => "recovered-disconnect",
                    _ => "extracted-done",
                };
                var hasMore = batchBehavior == "long-complete" &&
                    done && offset < 50;
                await Respond(ctx, 200, RpcResult(id,
                    Result("{\"completed\":" +
                        (done ? "true" : "false") +
                        ",\"timed_out\":" + (done ? "false" : "true") +
                        ",\"running\":" + (done ? "false" : "true") +
                        ",\"output\":\"" + output + "\"" +
                        ",\"offset\":" + offset +
                        ",\"next_offset\":" + (hasMore ? 50 : 54) +
                        ",\"output_end_offset\":54" +
                        ",\"has_more\":" + (hasMore ? "true" : "false") +
                        ",\"truncated\":" + (hasMore ? "true" : "false") +
                        ",\"output_lost\":false}")));
                break;
            default:
                await Respond(ctx, 200, RpcResult(id, Result("{}")));
                break;
        }
    };
    JsonArray? BatchEntries(string output) =>
        (JsonNode.Parse(output) as JsonObject)?["structuredContent"]
            ?["results"] as JsonArray;
    string BatchStatuses(string output) => string.Join(",",
        (BatchEntries(output) ?? new JsonArray()).Select(e =>
            $"{e?["index"]?.GetValue<int>()}:" +
            $"{e?["status"]?.GetValue<string>()}"));
    string BatchOrder() { lock (gate) return string.Join(",", batchOrder); }

    // Long run inside batch: segmented renewal, paged assembly of
    // the completed output, and original order around it.
    ResetBatchStub("long-complete");
    var batchLongCalls = WriteFile("batch-long.json",
        """[{"name":"T","arguments":{"marker":"first"}},{"name":"Terminal","arguments":{"mode":"run","session_id":"work","command":"long","timeout_seconds":10}},{"name":"T","arguments":{"marker":"last"}}]""");
    r = await RunClient(new[] { "--endpoint", endpoint,
        "--result-segment-seconds", "1", "batch",
        "--calls-file", batchLongCalls });
    Check("batch long terminal run segmented assembled order",
        r.Exit == 0 && r.Out.Contains("long-done") &&
        r.Out.Contains("\"client_decomposed\":true") &&
        BatchStatuses(r.Out) == "0:ok,1:ok,2:ok" &&
        batchRunCalls == 1 && batchRequests == 2 &&
        BatchOrder() ==
            "batch:first,terminal:list,terminal:run," +
            "terminal:result,terminal:result,terminal:result,batch:last",
        r.Out + r.Err + " order=" + BatchOrder());

    // Short run inside a chunk: has_more output is assembled by
    // paging result with the command_id injected before the chunk.
    ResetBatchStub("chunk-assembly");
    var batchChunkCalls = WriteFile("batch-chunk.json",
        """[{"name":"Terminal","arguments":{"mode":"run","session_id":"work","command":"echo","timeout_seconds":30}},{"name":"T","arguments":{"marker":"after"}}]""");
    r = await RunClient(new[] { "--endpoint", endpoint, "batch",
        "--calls-file", batchChunkCalls });
    Check("batch chunk terminal output auto-assembled",
        r.Exit == 0 && r.Out.Contains("part1-part2") &&
        r.Out.Contains("\"has_more\":false") &&
        BatchStatuses(r.Out) == "0:ok,1:ok" &&
        batchRequests == 1 && batchResultCalls == 1 &&
        batchInjectedId is { Length: > 0 } &&
        batchResultIds.Count == 1 &&
        batchResultIds[0] == batchInjectedId &&
        BatchOrder() == "batch:run,batch:after,terminal:result",
        r.Out + r.Err + " order=" + BatchOrder());

    // Explicit max_output_chars inside a chunk: respected, the
    // truncated segment is reported and never paged past.
    ResetBatchStub("explicit-cap");
    var batchCapCalls = WriteFile("batch-cap.json",
        """[{"name":"Terminal","arguments":{"mode":"run","session_id":"work","command":"echo","timeout_seconds":30,"max_output_chars":6}}]""");
    r = await RunClient(new[] { "--endpoint", endpoint, "batch",
        "--calls-file", batchCapCalls });
    Check("batch explicit max_output_chars respected no paging",
        r.Exit == 0 && r.Out.Contains("part1-") &&
        !r.Out.Contains("part2") && batchResultCalls == 0,
        r.Out + r.Err);

    // Run timeout expires inside batch; the later result step
    // recovers the completed output without re-running.
    ResetBatchStub("timeout-recover");
    var batchTimeoutCalls = WriteFile("batch-timeout.json",
        """[{"name":"Terminal","arguments":{"mode":"run","session_id":"work","command":"slow","timeout_seconds":2,"command_id":"cmd-timeout-1"}},{"name":"Terminal","arguments":{"mode":"result","session_id":"work","command_id":"cmd-timeout-1","timeout_seconds":10}}]""");
    r = await RunClient(new[] { "--endpoint", endpoint,
        "--result-segment-seconds", "1", "batch",
        "--calls-file", batchTimeoutCalls });
    Check("batch run timeout then result recovers",
        r.Exit == 0 && r.Out.Contains("\"timed_out\":true") &&
        r.Out.Contains("recovered-after-timeout") &&
        BatchStatuses(r.Out) == "0:ok,1:ok" &&
        batchRunCalls == 1 &&
        BatchOrder().StartsWith(
            "terminal:list,terminal:run,terminal:result"),
        r.Out + r.Err + " order=" + BatchOrder());

    // Lost run response inside batch: recovered with result, the
    // command is sent once, and later steps still run in order.
    ResetBatchStub("disconnect");
    r = await RunClient(new[] { "--endpoint", endpoint,
        "--result-segment-seconds", "1", "batch",
        "--calls-file", batchLongCalls });
    Check("batch lost run response recovers with result",
        r.Exit == 0 && r.Out.Contains("recovered-disconnect") &&
        BatchStatuses(r.Out) == "0:ok,1:ok,2:ok" &&
        batchRunCalls == 1 &&
        BatchOrder() ==
            "batch:first,terminal:list,terminal:run," +
            "terminal:result,batch:last",
        r.Out + r.Err + " order=" + BatchOrder());

    // Order and stop_on_error across parts: a failing chunk step
    // stops the batch and later steps are skipped, not executed.
    ResetBatchStub("order-stop");
    var batchStopCalls = WriteFile("batch-stop.json",
        """[{"name":"Terminal","arguments":{"mode":"run","session_id":"work","command":"long","timeout_seconds":10}},{"name":"T","arguments":{"marker":"fail"}},{"name":"T","arguments":{"marker":"never"}}]""");
    r = await RunClient(new[] { "--endpoint", endpoint,
        "--result-segment-seconds", "1", "batch",
        "--calls-file", batchStopCalls });
    Check("batch order preserved stop_on_error skips rest",
        r.Exit == 0 && BatchStatuses(r.Out) == "0:ok,1:error,2:skipped" &&
        r.Out.Contains("\"stopped_at\":1") &&
        !BatchOrder().Contains("never") &&
        BatchOrder().IndexOf("terminal:run", StringComparison.Ordinal) <
            BatchOrder().IndexOf("batch:fail", StringComparison.Ordinal),
        r.Out + r.Err + " order=" + BatchOrder());

    // expect on an extracted step: mismatch is an EXPECT_MISMATCH
    // error entry and stops the batch before later steps.
    ResetBatchStub("expect-mismatch");
    var batchExpectCalls = WriteFile("batch-expect.json",
        """[{"name":"Terminal","arguments":{"mode":"run","session_id":"work","command":"long","timeout_seconds":10},"expect":{"contains":"missing-marker"}},{"name":"T","arguments":{"marker":"never"}}]""");
    r = await RunClient(new[] { "--endpoint", endpoint,
        "--result-segment-seconds", "1", "batch",
        "--calls-file", batchExpectCalls });
    Check("batch extracted step expect mismatch stops",
        r.Exit == 0 &&
        BatchStatuses(r.Out) == "0:error,1:skipped" &&
        r.Out.Contains("EXPECT_MISMATCH") &&
        !BatchOrder().Contains("never"),
        r.Out + r.Err + " order=" + BatchOrder());

    // Explicit Batch timeout_seconds or max_text cap: one server
    // Batch request unchanged, no client decomposition.
    ResetBatchStub("opt-out");
    var batchOptOutCalls = WriteFile("batch-opt-out.json",
        """{"timeout_seconds":600,"calls":[{"name":"Terminal","arguments":{"mode":"run","session_id":"work","command":"long","timeout_seconds":10}}]}""");
    r = await RunClient(new[] { "--endpoint", endpoint,
        "--result-segment-seconds", "1", "batch",
        "--calls-file", batchOptOutCalls });
    Check("batch explicit timeout keeps server batch",
        r.Exit == 0 && batchRequests == 1 && batchRunCalls == 0 &&
        !r.Out.Contains("client_decomposed") &&
        BatchOrder() == "batch:run",
        r.Out + r.Err + " order=" + BatchOrder());
    ResetBatchStub("opt-out");
    var batchCapOptOutCalls = WriteFile("batch-cap-opt-out.json",
        """{"max_total_text_chars":1000,"calls":[{"name":"Terminal","arguments":{"mode":"run","session_id":"work","command":"long","timeout_seconds":10}}]}""");
    r = await RunClient(new[] { "--endpoint", endpoint,
        "--result-segment-seconds", "1", "batch",
        "--calls-file", batchCapOptOutCalls });
    Check("batch explicit text cap keeps server batch",
        r.Exit == 0 && batchRequests == 1 && batchRunCalls == 0 &&
        !r.Out.Contains("client_decomposed"),
        r.Out + r.Err + " order=" + BatchOrder());

    // ---------- file transfer ----------
    var uploadSource = WriteFile("up.bin", "hello-upload");
    string? uploadedBody = null;
    handler = async ctx =>
    {
        uploadedBody = bodies[ctx];
        await Respond(ctx, 200, """{"ok":true}""");
    };
    r = await RunClient(new[] { "--endpoint", endpoint, "upload",
        "--local-path", uploadSource, "--remote-path", "C:\\up.bin" });
    Check("upload ok", r.Exit == 0 && uploadedBody == "hello-upload", r.Err);

    r = await RunClient(new[] { "--endpoint", endpoint, "upload",
        "--local-path", Path.Combine(tmp.FullName, "nope.bin"), "--remote-path", "C:\\x" });
    Check("upload missing local file", r.Exit == 1 && r.Err.Contains("not found"), r.Err);

    var downloadTarget = Path.Combine(tmp.FullName, "down.bin");
    File.WriteAllText(downloadTarget, "original");
    handler = async ctx => await Respond(ctx, 500, "server error");
    r = await RunClient(new[] { "--endpoint", endpoint, "download",
        "--remote-path", "C:\\down.bin", "--local-path", downloadTarget });
    Check("failed download keeps existing file",
        r.Exit == 1 && File.ReadAllText(downloadTarget) == "original", r.Err);

    handler = async ctx => await Respond(ctx, 200, "downloaded",
        "application/octet-stream",
        ("x-sha256", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("downloaded")))));
    r = await RunClient(new[] { "--endpoint", endpoint, "download",
        "--remote-path", "C:\\down.bin", "--local-path", downloadTarget });
    Check("download ok with sha256 header",
        r.Exit == 0 && File.ReadAllText(downloadTarget) == "downloaded", r.Err);

    File.WriteAllText(downloadTarget, "original");
    handler = async ctx => await Respond(ctx, 200, "tampered",
        "application/octet-stream", ("x-sha256", new string('0', 64)));
    r = await RunClient(new[] { "--endpoint", endpoint, "download",
        "--remote-path", "C:\\down.bin", "--local-path", downloadTarget });
    Check("download sha256 mismatch keeps existing file",
        r.Exit == 1 && File.ReadAllText(downloadTarget) == "original", r.Err);

    // Manifest validation.
    foreach (var (name, manifest, needle) in new (string, string, string)[]
    {
        ("empty", "[]", "must not be empty"),
        ("not array", "{}", "must be a JSON array"),
        ("entry not object", "[1]", "must be a JSON object"),
        ("entry missing field", """[{"local_path":"a"}]""", "remote_path"),
        ("duplicate local", """[{"local_path":"a","remote_path":"x"},{"local_path":"a","remote_path":"y"}]""", "duplicate local_path"),
        ("duplicate remote", """[{"local_path":"a","remote_path":"x"},{"local_path":"b","remote_path":"x"}]""", "duplicate remote_path"),
    })
    {
        var mf = WriteFile("manifest-" + name.Replace(' ', '-') + ".json", manifest);
        r = await RunClient(new[] { "--endpoint", endpoint, "download-many", "--manifest-file", mf });
        Check("manifest: " + name, r.Exit == 1 && r.Err.Contains(needle), r.Err.Trim());
    }

    // upload-many / download-many round trip against the stub.
    var manySource = WriteFile("many.bin", "many-bytes");
    handler = async ctx => await Respond(ctx, 200, """{"ok":true}""");
    var upManifest = WriteFile("up-manifest.json",
        $$"""[{"local_path":{{JsonValue.Create(manySource)!.ToJsonString()}},"remote_path":"C:\\many.bin"}]""");
    r = await RunClient(new[] { "--endpoint", endpoint, "upload-many", "--manifest-file", upManifest });
    Check("upload-many ok", r.Exit == 0, r.Err);

    var manyTarget = Path.Combine(tmp.FullName, "many-down.bin");
    File.WriteAllText(manyTarget, "original");
    var payload = Encoding.UTF8.GetBytes("many-bytes");
    var manifestLine = new JsonObject
    {
        ["files"] = new JsonArray(new JsonObject
        {
            ["path"] = "C:\\many.bin",
            ["size"] = payload.Length,
            ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(payload)),
        }),
    }.ToJsonString();
    handler = async ctx =>
    {
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = "application/octet-stream";
        var head = Encoding.UTF8.GetBytes(manifestLine + "\n");
        ctx.Response.ContentLength64 = head.Length + payload.Length;
        await ctx.Response.OutputStream.WriteAsync(head);
        await ctx.Response.OutputStream.WriteAsync(payload);
        ctx.Response.Close();
    };
    var downManifest = WriteFile("down-manifest.json",
        $$"""[{"local_path":{{JsonValue.Create(manyTarget)!.ToJsonString()}},"remote_path":"C:\\many.bin"}]""");
    r = await RunClient(new[] { "--endpoint", endpoint, "download-many", "--manifest-file", downManifest });
    Check("download-many ok", r.Exit == 0 && File.ReadAllText(manyTarget) == "many-bytes", r.Err);

    // Truncated download-many keeps the existing file.
    File.WriteAllText(manyTarget, "original");
    handler = async ctx =>
    {
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = "application/octet-stream";
        var head = Encoding.UTF8.GetBytes(manifestLine + "\n");
        ctx.Response.ContentLength64 = head.Length + 3;
        await ctx.Response.OutputStream.WriteAsync(head);
        await ctx.Response.OutputStream.WriteAsync(payload.AsMemory(0, 3));
        ctx.Response.Close();
    };
    r = await RunClient(new[] { "--endpoint", endpoint, "download-many", "--manifest-file", downManifest });
    Check("truncated download-many keeps existing file",
        r.Exit == 1 && File.ReadAllText(manyTarget) == "original", r.Err);
}
finally
{
    listener.Stop();
    try { tmp.Delete(recursive: true); } catch { }
}

Console.WriteLine($"client tests: {total - failures}/{total} passed");
return failures;

static int FreePort()
{
    using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
    socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
    return ((IPEndPoint)socket.LocalEndPoint!).Port;
}

static async Task FakeAuthSocket(string path, int status, string body, bool chunked = false)
{
    using var server = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
    server.Bind(new UnixDomainSocketEndPoint(path));
    server.Listen(1);
    using var conn = await server.AcceptAsync();
    var buffer = new byte[8192];
    await conn.ReceiveAsync(buffer, SocketFlags.None);
    var bodyBytes = Encoding.UTF8.GetBytes(body);
    string response;
    if (chunked)
    {
        response = $"HTTP/1.1 {status} OK\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n" +
                   $"{bodyBytes.Length:x}\r\n{body}\r\n0\r\n\r\n";
    }
    else
    {
        response = $"HTTP/1.1 {status} X\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n{body}";
    }
    await conn.SendAsync(Encoding.UTF8.GetBytes(response), SocketFlags.None);
}

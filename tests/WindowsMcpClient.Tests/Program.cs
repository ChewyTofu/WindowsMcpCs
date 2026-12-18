using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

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

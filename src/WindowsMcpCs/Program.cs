using System.Security.Cryptography;
using System.Text.Json.Nodes;
using WindowsMcpCs.Authorization;
using WindowsMcpCs.Files;
using WindowsMcpCs.Mcp;

// WindowsMcpCs: C# replacement for the Python Windows-MCP fork.
//   windows-mcp-cs serve [--config <path>] [--port <n>] [--host <h>]
//   windows-mcp-cs auth [--config <path>] [--force]
// Defaults come from ~/.windows-mcp/config.toml (same file the Python
// server used); nothing is hardcoded beyond changeable defaults.
var command = args.Length > 0 ? args[0] : "serve";
string? Opt(string name)
{
    for (var i = 1; i + 1 < args.Length; i++)
        if (args[i] == name) return args[i + 1];
    return null;
}
var configPath = Opt("--config") ?? ServerConfig.DefaultPath();

if (command == "auth")
{
    var force = args.Contains("--force");
    var existing = File.Exists(configPath)
        ? ServerConfig.Load(configPath).AuthKey : null;
    if (existing != null && !force)
    {
        Console.WriteLine("auth_key already exists; use --force to reissue");
        return 0;
    }
    var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32))
        .ToLowerInvariant();
    Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
    var text = File.Exists(configPath) ? File.ReadAllText(configPath) : "";
    if (text.Contains("auth_key"))
        text = System.Text.RegularExpressions.Regex.Replace(
            text, @"auth_key\s*=\s*""[^""]*""", $"auth_key = \"{key}\"");
    else if (text.Contains("[server]"))
        text = text.Replace("[server]", $"[server]\nauth_key = \"{key}\"");
    else
        text = $"[server]\ntransport = \"streamable-http\"\nhost = \"0.0.0.0\"\n" +
               $"port = 8000\nauth_key = \"{key}\"\n" + text;
    File.WriteAllText(configPath, text);
    Console.WriteLine("auth_key written to config (value not printed); " +
                      "re-match the connector key through secure entry");
    return 0;
}

if (command != "serve")
{
    Console.Error.WriteLine("usage: windows-mcp-cs <serve|auth> [--config <path>] [--port <n>] [--host <h>]");
    return 2;
}

var config = ServerConfig.Load(configPath);
var host = Opt("--host") ?? config.Host;
var port = int.TryParse(Opt("--port"), out var p) ? p : config.Port;
var dispatcher = new ToolDispatcher(config);

var builder = WebApplication.CreateBuilder();
builder.WebHost.UseUrls($"http://{host}:{port}");
builder.Logging.SetMinimumLevel(LogLevel.Warning);
var app = builder.Build();

bool Authorized(HttpContext ctx)
{
    if (string.IsNullOrEmpty(config.AuthKey)) return true;
    var header = ctx.Request.Headers.Authorization.ToString();
    var presented = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
        ? header["Bearer ".Length..].Trim() : "";
    return presented.Length > 0 && CryptographicOperations.FixedTimeEquals(
        System.Text.Encoding.UTF8.GetBytes(presented),
        System.Text.Encoding.UTF8.GetBytes(config.AuthKey));
}

app.Use(async (ctx, next) =>
{
    if (!Authorized(ctx))
    {
        ctx.Response.StatusCode = 401;
        await ctx.Response.WriteAsync("unauthorized");
        return;
    }
    await next();
});

app.Map("/files", FilesEndpoint.Handle);
app.Map("/files/batch/upload", FilesEndpoint.Handle);
app.Map("/files/batch/download", FilesEndpoint.Handle);

app.MapPost("/mcp", async (HttpContext ctx) =>
{
    var request = await JsonNode.ParseAsync(ctx.Request.Body) as JsonObject;
    if (request == null)
    {
        ctx.Response.StatusCode = 400;
        return;
    }
    var method = request["method"]?.GetValue<string>() ?? "";
    var id = request["id"]?.DeepClone();
    if (id == null) // notification
    {
        ctx.Response.StatusCode = 202;
        return;
    }
    var parameters = request["params"] as JsonObject ?? new JsonObject();
    JsonObject result;
    try
    {
        result = method switch
        {
            "initialize" => new JsonObject
            {
                ["protocolVersion"] =
                    parameters["protocolVersion"]?.GetValue<string>() ?? "2025-06-18",
                ["capabilities"] = new JsonObject
                { ["tools"] = new JsonObject { ["listChanged"] = false } },
                ["serverInfo"] = new JsonObject
                { ["name"] = "WindowsMcpCs", ["version"] = "1.0.0" },
            },
            "ping" => new JsonObject(),
            "tools/list" => new JsonObject { ["tools"] = dispatcher.VisibleTools() },
            "tools/call" => (await dispatcher.CallAsync(
                parameters["name"]?.GetValue<string>() ?? "",
                parameters["arguments"] as JsonObject ?? new JsonObject())).ToJson(),
            _ => throw new InvalidOperationException($"unknown method: {method}"),
        };
    }
    catch (Exception ex)
    {
        await WriteRpc(ctx, id, null, new JsonObject
        { ["code"] = -32603, ["message"] = ex.Message });
        return;
    }
    ctx.Response.Headers["Mcp-Session-Id"] =
        ctx.Request.Headers["Mcp-Session-Id"].ToString() is { Length: > 0 } s
            ? s : Guid.NewGuid().ToString("N");
    await WriteRpc(ctx, id, result, null);
});

Console.WriteLine($"WindowsMcpCs serving MCP on http://{host}:{port}/mcp " +
                  $"(config: {configPath}, user: {Environment.UserName})");
await app.RunAsync();
return 0;

static async Task WriteRpc(HttpContext ctx, JsonNode id,
    JsonObject? result, JsonObject? error)
{
    var payload = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id };
    if (error != null) payload["error"] = error;
    else payload["result"] = result;
    ctx.Response.ContentType = "application/json";
    await ctx.Response.WriteAsync(payload.ToJsonString());
}

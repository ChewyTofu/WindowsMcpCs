using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

// WindowsMcpCs agent client. Platform-independent (net10.0).
// Endpoint, bearer token and timeout come from arguments, environment, or a
// JSON config file (--config). Nothing is hardcoded.
// Timeout: default 300 seconds per request; change with --timeout-seconds.
internal static class Program
{
    private const int DefaultTimeoutSeconds = 300;

    private static async Task<int> Main(string[] args)
    {
        try
        {
            var opt = Options.Parse(args);
            using var client = new McpClient(opt.Endpoint, opt.Token, opt.TimeoutSeconds);
            switch (opt.Command)
            {
                case "list-tools":
                    await client.InitializeAsync();
                    Console.WriteLine((await client.SendAsync("tools/list", new JsonObject())).ToJsonString());
                    return 0;
                case "call-tool":
                {
                    await client.InitializeAsync();
                    var arguments = JsonNode.Parse(await File.ReadAllTextAsync(opt.Required("arguments-file"))) as JsonObject
                        ?? throw new ArgumentException("arguments must be a JSON object");
                    var result = await client.SendAsync("tools/call",
                        new JsonObject { ["name"] = opt.Required("name"), ["arguments"] = arguments });
                    Console.WriteLine(result.ToJsonString());
                    return result["isError"]?.GetValue<bool>() == true ? 1 : 0;
                }
                case "batch":
                {
                    // Calls the server Batch tool: sequential steps, stop on error
                    // unless the calls file says otherwise.
                    await client.InitializeAsync();
                    var calls = JsonNode.Parse(await File.ReadAllTextAsync(opt.Required("calls-file")))
                        ?? throw new ArgumentException("calls file is empty");
                    var arguments = calls is JsonArray
                        ? new JsonObject { ["calls"] = calls }
                        : calls as JsonObject ?? throw new ArgumentException("calls must be a JSON array or object");
                    var result = await client.SendAsync("tools/call",
                        new JsonObject { ["name"] = "Batch", ["arguments"] = arguments });
                    Console.WriteLine(result.ToJsonString());
                    return result["isError"]?.GetValue<bool>() == true ? 1 : 0;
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
            Console.Error.WriteLine($"error: {ex.Message}");
            return 1;
        }
    }

    private const string Usage = """
        Usage: WindowsMcpClient [global options] <command> [command options]
        Global options:
          --endpoint <url>          MCP endpoint, e.g. https://host/mcp (or env WINDOWS_MCP_ENDPOINT)
          --token-env <name>        environment variable holding the bearer token (default WINDOWS_MCP_TOKEN)
          --timeout-seconds <n>     per-request timeout (default 300)
          --config <file>           JSON config: {"endpoint": "...", "tokenEnv": "...", "timeoutSeconds": 300}
        Commands:
          list-tools
          call-tool --name <tool> --arguments-file <json>
          batch --calls-file <json>            server Batch tool; file is a calls array or Batch arguments object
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
        public int TimeoutSeconds = DefaultTimeoutSeconds;
        private readonly Dictionary<string, string> _values = new();
        private readonly HashSet<string> _flags = new();

        public string Required(string name) =>
            _values.TryGetValue(name, out var v) ? v : throw new ArgumentException($"--{name} is required");
        public bool Has(string name) => _flags.Contains(name);

        public static Options Parse(string[] args)
        {
            var opt = new Options();
            string? configPath = null;
            string tokenEnv = "WINDOWS_MCP_TOKEN";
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
                if (name is "overwrite") { opt._flags.Add(name); continue; }
                if (i + 1 >= args.Length) throw new ArgumentException($"--{name} needs a value");
                var value = args[++i];
                switch (name)
                {
                    case "endpoint": opt.Endpoint = value; break;
                    case "token-env": tokenEnv = value; break;
                    case "timeout-seconds": opt.TimeoutSeconds = int.Parse(value); break;
                    case "config": configPath = value; break;
                    default: opt._values[name] = value; break;
                }
            }
            if (configPath is not null)
            {
                var cfg = JsonNode.Parse(File.ReadAllText(configPath)) as JsonObject
                    ?? throw new ArgumentException("config must be a JSON object");
                if (opt.Endpoint.Length == 0) opt.Endpoint = cfg["endpoint"]?.GetValue<string>() ?? "";
                if (cfg["tokenEnv"]?.GetValue<string>() is { } te) tokenEnv = te;
                if (cfg["timeoutSeconds"] is { } ts) opt.TimeoutSeconds = ts.GetValue<int>();
            }
            if (opt.Endpoint.Length == 0)
                opt.Endpoint = Environment.GetEnvironmentVariable("WINDOWS_MCP_ENDPOINT") ?? "";
            if (opt.Endpoint.Length == 0)
                throw new ArgumentException("--endpoint, config endpoint, or WINDOWS_MCP_ENDPOINT is required");
            if (opt.TimeoutSeconds <= 0)
                throw new ArgumentException("--timeout-seconds must be positive");
            opt.Token = Environment.GetEnvironmentVariable(tokenEnv);
            return opt;
        }
    }
}

internal sealed class McpClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly Uri _endpoint;
    private string? _session;
    private string _protocol = "2025-11-25";
    private int _sequence;

    public McpClient(string endpoint, string? token, int timeoutSeconds)
    {
        _endpoint = new Uri(endpoint);
        _http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(timeoutSeconds),
        };
        if (!string.IsNullOrEmpty(token))
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    public void Dispose() => _http.Dispose();

    private Uri FilesUri(string pathAndQuery) => new(_endpoint, pathAndQuery);

    public async Task InitializeAsync()
    {
        var result = await SendAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = _protocol,
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "windows-mcp-cs-client", ["version"] = "1" },
        });
        _protocol = result["protocolVersion"]?.GetValue<string>() ?? _protocol;
        await SendAsync("notifications/initialized", new JsonObject(), notification: true);
    }

    public async Task<JsonObject> SendAsync(string method, JsonObject parameters, bool notification = false)
    {
        var body = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters };
        var id = notification ? (int?)null : ++_sequence;
        if (id is not null) body["id"] = id.Value;
        using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", _protocol);
        if (_session is not null) request.Headers.TryAddWithoutValidation("Mcp-Session-Id", _session);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        if (response.Headers.TryGetValues("Mcp-Session-Id", out var sessions))
            _session = sessions.First();
        if (notification)
        {
            if ((int)response.StatusCode != 202)
                throw new InvalidOperationException($"notification rejected: HTTP {(int)response.StatusCode}");
            return new JsonObject();
        }
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"MCP returned HTTP {(int)response.StatusCode}; not replayed");
        var media = response.Content.Headers.ContentType?.MediaType;
        if (media == "application/json")
            return Decode(await response.Content.ReadAsStringAsync(), id!.Value)
                   ?? throw new InvalidOperationException("MCP returned the wrong request ID");
        if (media != "text/event-stream")
            throw new InvalidOperationException($"unsupported content type: {media}");
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        var data = new StringBuilder();
        while (await reader.ReadLineAsync() is { } line)
        {
            if (line.StartsWith("data:")) data.AppendLine(line[5..].TrimStart());
            else if (line.Length == 0 && data.Length > 0)
            {
                var result = Decode(data.ToString(), id!.Value);
                data.Clear();
                if (result is not null) return result;
            }
        }
        throw new InvalidOperationException("event stream ended before the matching result");
    }

    private static JsonObject? Decode(string payload, int requestId)
    {
        var message = JsonNode.Parse(payload) as JsonObject
            ?? throw new InvalidOperationException("invalid JSON-RPC message");
        if (message["id"]?.GetValue<int>() != requestId) return null;
        if (message["error"] is { } error)
            throw new InvalidOperationException($"MCP error: {error.ToJsonString()}");
        return message["result"] as JsonObject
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
        using var request = new HttpRequestMessage(HttpMethod.Put, FilesUri(query));
        var bytes = await File.ReadAllBytesAsync(localPath);
        request.Content = new ByteArrayContent(bytes);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Headers.TryAddWithoutValidation("x-sha256",
            Convert.ToHexStringLower(SHA256.HashData(bytes)));
        using var response = await _http.SendAsync(request);
        Console.WriteLine(await response.Content.ReadAsStringAsync());
        return response.IsSuccessStatusCode ? 0 : 1;
    }

    public async Task<int> DownloadAsync(string remotePath, string localPath)
    {
        using var response = await _http.GetAsync(
            FilesUri($"/files?path={Uri.EscapeDataString(remotePath)}"),
            HttpCompletionOption.ResponseHeadersRead);
        if (!response.IsSuccessStatusCode)
        {
            Console.Error.WriteLine(await response.Content.ReadAsStringAsync());
            return 1;
        }
        await using var output = File.Create(localPath);
        await response.Content.CopyToAsync(output);
        output.Close();
        Console.WriteLine(new JsonObject
        {
            ["path"] = remotePath,
            ["size"] = new FileInfo(localPath).Length,
            ["sha256"] = await Sha256Async(localPath),
        }.ToJsonString());
        return 0;
    }

    private sealed record Pair(string Local, string Remote);

    private static async Task<List<Pair>> ReadManifestAsync(string manifestFile)
    {
        var pairs = JsonNode.Parse(await File.ReadAllTextAsync(manifestFile)) as JsonArray
            ?? throw new ArgumentException("manifest must be a JSON array");
        return pairs.Select(p => new Pair(
            p?["local_path"]?.GetValue<string>() ?? throw new ArgumentException("manifest entry needs local_path"),
            p?["remote_path"]?.GetValue<string>() ?? throw new ArgumentException("manifest entry needs remote_path"))).ToList();
    }

    public async Task<int> UploadManyAsync(string manifestFile, bool overwrite)
    {
        var pairs = await ReadManifestAsync(manifestFile);
        var entries = new JsonArray();
        foreach (var pair in pairs)
            entries.Add(new JsonObject
            {
                ["path"] = pair.Remote,
                ["size"] = new FileInfo(pair.Local).Length,
                ["sha256"] = await Sha256Async(pair.Local),
            });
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
        using var response = await _http.SendAsync(request);
        Console.WriteLine(await response.Content.ReadAsStringAsync());
        return response.IsSuccessStatusCode ? 0 : 1;
    }

    public async Task<int> DownloadManyAsync(string manifestFile)
    {
        var pairs = await ReadManifestAsync(manifestFile);
        var requestBody = new JsonObject
        {
            ["paths"] = new JsonArray(pairs.Select(p => (JsonNode)p.Remote).ToArray()),
        };
        using var response = await _http.PostAsync(FilesUri("/files/batch/download"),
            new StringContent(requestBody.ToJsonString(), Encoding.UTF8, "application/json"));
        if (!response.IsSuccessStatusCode)
        {
            Console.Error.WriteLine(await response.Content.ReadAsStringAsync());
            return 1;
        }
        await using var stream = await response.Content.ReadAsStreamAsync();
        var manifest = await ReadLineJsonAsync(stream);
        var entries = manifest["files"] as JsonArray ?? throw new InvalidOperationException("bad manifest");
        if (entries.Count != pairs.Count) throw new InvalidOperationException("manifest count mismatch");
        var results = new JsonArray();
        for (var i = 0; i < pairs.Count; i++)
        {
            var size = entries[i]?["size"]?.GetValue<long>() ?? throw new InvalidOperationException("bad entry");
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(pairs[i].Local))!);
            await using (var output = File.Create(pairs[i].Local))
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
            }
            var digest = await Sha256Async(pairs[i].Local);
            if (digest != entries[i]?["sha256"]?.GetValue<string>())
                throw new InvalidOperationException($"sha256 mismatch: {pairs[i].Remote}");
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
        return JsonNode.Parse(Encoding.UTF8.GetString(bytes.ToArray())) as JsonObject
            ?? throw new InvalidOperationException("bad manifest line");
    }
}

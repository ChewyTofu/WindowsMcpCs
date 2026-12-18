using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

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
internal static class Program
{
    private const int DefaultTimeoutSeconds = 300;

    private static async Task<int> Main(string[] args)
    {
        string? resolvedToken = null;
        try
        {
            var opt = Options.Parse(args);
            resolvedToken = await opt.ResolveTokenAsync();
            using var client = new McpClient(opt.Endpoint, resolvedToken, opt.TimeoutSeconds, opt.Proxy);
            switch (opt.Command)
            {
                case "list-tools":
                    await client.InitializeAsync();
                    Console.WriteLine((await client.SendAsync("tools/list", new JsonObject())).ToJsonString());
                    return 0;
                case "call-tool":
                {
                    var name = opt.Required("name");
                    var arguments = await ReadJsonFileAsync(opt.Required("arguments-file")) as JsonObject
                        ?? throw new ArgumentException("arguments must be a JSON object");
                    await client.InitializeAsync();
                    var result = await client.SendAsync("tools/call",
                        new JsonObject { ["name"] = name, ["arguments"] = arguments });
                    Console.WriteLine(Redact(result.ToJsonString(), resolvedToken));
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
                    var result = await client.SendAsync("tools/call",
                        new JsonObject { ["name"] = "Batch", ["arguments"] = arguments });
                    Console.WriteLine(Redact(result.ToJsonString(), resolvedToken));
                    return IsError(result) ? 1 : 0;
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
          --timeout-seconds <n>     per-request timeout (default 300)
          --config <file>           JSON config (default ~/.windows-mcp/client.json when present):
                                    {"endpoint": "...", "token": "...", "tokenEnv": "...", "timeoutSeconds": 300,
                                    "credentialSource": "config", "museConnectorName": "...",
                                    "museAuthdSocket": "...", "proxy": "..."}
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
        public string? ConfigToken;
        public string CredentialSource = "config";
        public string MuseConnectorName = "custom.windows-mcp";
        public string? MuseAuthdSocket;
        public string? Proxy;
        public int TimeoutSeconds = DefaultTimeoutSeconds;
        private readonly Dictionary<string, string> _values = new();
        private readonly HashSet<string> _flags = new();

        public string Required(string name) =>
            _values.TryGetValue(name, out var v) ? v : throw new ArgumentException($"--{name} is required");
        public bool Has(string name) => _flags.Contains(name);

        private static readonly HashSet<string> GlobalOptions = new()
        {
            "endpoint", "token-env", "credential-source", "muse-connector-name",
            "muse-authd-socket", "proxy", "timeout-seconds", "config",
        };
        private static readonly Dictionary<string, string[]> CommandOptions = new()
        {
            ["list-tools"] = Array.Empty<string>(),
            ["call-tool"] = new[] { "name", "arguments-file" },
            ["batch"] = new[] { "calls-file" },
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
                if (name is "overwrite") { opt._flags.Add(name); continue; }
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
                    case "config": configPath = value; break;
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
                if (timeout is null && cfg["timeoutSeconds"] is { } ts)
                    timeout = ts is JsonValue tv && tv.TryGetValue<int>(out var tsv)
                        ? CheckTimeout(tsv, "config timeoutSeconds")
                        : throw new ArgumentException("config timeoutSeconds must be an integer");
            }
            if (timeout is { } t) opt.TimeoutSeconds = t;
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
                    ? "a command is required (list-tools, call-tool, batch, upload, download, upload-many, download-many)"
                    : $"unknown command: {opt.Command}");
            foreach (var name in opt._values.Keys)
                if (!GlobalOptions.Contains(name) && !allowed.Contains(name))
                    throw new ArgumentException($"--{name} is not an option of {opt.Command}");
            foreach (var required in allowed)
                if (!opt._values.ContainsKey(required))
                    throw new ArgumentException($"--{required} is required for {opt.Command}");
            if (opt._flags.Contains("overwrite") && opt.Command is not ("upload" or "upload-many"))
                throw new ArgumentException($"--overwrite is not an option of {opt.Command}");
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
    private readonly HttpClient _http;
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
        _http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(timeoutSeconds),
        };
        _token = token;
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
        if (result["protocolVersion"] is JsonValue pv && pv.TryGetValue<string>(out var pvs))
            _protocol = pvs;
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
        if (data.Length > 0)
        {
            var last = Decode(data.ToString(), id!.Value);
            if (last is not null) return last;
        }
        throw new InvalidOperationException("event stream ended before the matching result");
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
        if (!File.Exists(localPath))
            throw new ArgumentException($"local file not found: {localPath}");
        using var request = new HttpRequestMessage(HttpMethod.Put, FilesUri(query));
        var stream = File.OpenRead(localPath);
        request.Content = new StreamContent(stream);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Content.Headers.ContentLength = stream.Length;
        request.Headers.TryAddWithoutValidation("x-sha256", await Sha256Async(localPath));
        using var response = await _http.SendAsync(request);
        Console.WriteLine(Program.Redact(await response.Content.ReadAsStringAsync(), _token));
        return response.IsSuccessStatusCode ? 0 : 1;
    }

    public async Task<int> DownloadAsync(string remotePath, string localPath)
    {
        using var response = await _http.GetAsync(
            FilesUri($"/files?path={Uri.EscapeDataString(remotePath)}"),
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
        using var response = await _http.SendAsync(request);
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
        using var response = await _http.PostAsync(FilesUri("/files/batch/download"),
            new StringContent(requestBody.ToJsonString(), Encoding.UTF8, "application/json"));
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

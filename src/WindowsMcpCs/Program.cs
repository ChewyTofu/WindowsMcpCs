using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using WindowsMcpCs.Authorization;
using WindowsMcpCs.Files;
using WindowsMcpCs.Mcp;
using WindowsMcpCs.Tools;

namespace WindowsMcpCs;

/// <summary>
/// windows-mcp-cs CLI (ported from py __main__.py): serve / install / uninstall / auth.
/// serve merges CLI flags and environment over ~/.windows-mcp/config.toml
/// over defaults, refuses unauthenticated non-loopback HTTP binds, and
/// runs the stdio, SSE, or streamable-HTTP transport with the same
/// middleware order as the original: OPTIONS/CORS, TrustedHost, IP
/// allowlist, Bearer/OAuth auth.
/// </summary>
public static class Program
{
    private static bool _debug;

    public static async Task<int> Main(string[] args)
    {
        try
        {
            return await RunAsync(args);
        }
        catch (UsageException ex)
        {
            Console.Error.WriteLine(ex.Usage);
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 2;
        }
        catch (ClickException ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }

    private sealed class UsageException(string message, string usage)
        : Exception(message)
    {
        public string Usage { get; } = usage;
    }

    private sealed class ClickException(string message) : Exception(message);

    private static readonly string[] LegacyServeFlags =
    [
        "--transport", "--host", "--port", "--auth-key", "--stateless-http",
        "--ip-allowlist", "--cors-origins", "--ssl-certfile",
        "--ssl-keyfile", "--oauth-client-id", "--oauth-client-secret",
        "--tools", "--exclude-tools", "--allow-insecure-remote", "--debug",
        "--control", "--no-control", "--control-idle-timeout",
    ];

    private const string MainHelp =
        """
        Usage: windows-mcp-cs [OPTIONS] COMMAND [ARGS]...

          Windows-MCP: MCP server for Windows desktop automation.

        Options:
          --help  Show this message and exit.

        Commands:
          serve      Run the MCP server.
          install    Install windows-mcp-cs as a scheduled task that starts at login.
          uninstall  Remove the windows-mcp-cs scheduled task and stop the background server.
          auth       Generate an auth key (and optionally TLS certs) and save to ~/.windows-mcp/config.toml.
        """;

    private static async Task<int> RunAsync(string[] args)
    {
        if (args.Length == 0 || args[0] is "--help" or "-h" or "help")
        {
            Console.WriteLine(MainHelp);
            return 0;
        }
        var command = args[0];
        if (command is not ("serve" or "install" or "uninstall" or "auth"))
        {
            var flag = command.Split('=')[0];
            if (LegacyServeFlags.Contains(flag))
            {
                throw new UsageException(
                    "`windows-mcp-cs` is now a command group. Did you mean:\n" +
                    $"    windows-mcp-cs serve {string.Join(" ", args)}\n" +
                    "These flags belong on the `serve` subcommand. " +
                    "See `windows-mcp-cs serve --help`.",
                    "Usage: windows-mcp-cs [OPTIONS] COMMAND [ARGS]...");
            }
            throw new UsageException($"No such command '{command}'.",
                "Usage: windows-mcp-cs [OPTIONS] COMMAND [ARGS]...");
        }
        var rest = args[1..];
        return command switch
        {
            "serve" => await ServeAsync(rest),
            "install" => Install(rest),
            "uninstall" => Uninstall(rest),
            "auth" => Auth(rest),
            _ => 2,
        };
    }

    // ---- click-like option parsing ----

    private sealed class OptionSpec
    {
        public required string Name;
        public string? EnvVar;
        public bool IsFlag;
        public string? FlagPair; // e.g. --control/--no-control
        public string? Default;
        public string[]? Choices;
        public string Kind = "string"; // string|int|float|bool
        public string Help = "";
    }

    private sealed class ParsedOptions(
        Dictionary<string, string?> values, HashSet<string> explicitNames)
    {
        public string? Get(string name) => values.GetValueOrDefault(name);
        public bool Explicit(string name) => explicitNames.Contains(name);
        public bool Flag(string name) =>
            ParseBoolOption(Get(name) ?? "false") ?? false;
    }

    private static ParsedOptions ParseOptions(string command,
        string[] args, List<OptionSpec> specs, string help)
    {
        var byName = specs.ToDictionary(s => s.Name, StringComparer.Ordinal);
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        var explicitNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var spec in specs)
        {
            values[spec.Name] = spec.Default;
            if (spec.EnvVar != null)
            {
                var env = Environment.GetEnvironmentVariable(spec.EnvVar);
                if (env != null)
                {
                    values[spec.Name] = env;
                    explicitNames.Add(spec.Name);
                }
            }
        }
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg is "--help" or "-h")
            {
                Console.WriteLine(help);
                Environment.Exit(0);
            }
            var eq = arg.IndexOf('=');
            var name = eq >= 0 ? arg[..eq] : arg;
            var inlineValue = eq >= 0 ? arg[(eq + 1)..] : null;
            if (!byName.TryGetValue(name, out var spec))
            {
                if (name.StartsWith("--", StringComparison.Ordinal))
                    throw new UsageException($"No such option: {name}",
                        $"Usage: windows-mcp-cs {command} [OPTIONS]");
                throw new UsageException(
                    $"Got unexpected extra argument ({arg})",
                    $"Usage: windows-mcp-cs {command} [OPTIONS]");
            }
            explicitNames.Add(spec.Name);
            if (spec.FlagPair != null)
                explicitNames.Add(spec.FlagPair);
            if (spec.IsFlag)
            {
                if (inlineValue != null)
                    throw new UsageException(
                        $"Option '{name}' does not take a value.",
                        $"Usage: windows-mcp-cs {command} [OPTIONS]");
                values[spec.Name] =
                    spec.FlagPair != null && name == spec.FlagPair
                        ? "false"
                        : "true";
                continue;
            }
            var value = inlineValue;
            if (value == null)
            {
                if (i + 1 >= args.Length)
                    throw new UsageException(
                        $"Option '{name}' requires an argument.",
                        $"Usage: windows-mcp-cs {command} [OPTIONS]");
                value = args[++i];
            }
            ValidateOptionValue(command, spec, value);
            values[spec.Name] = value;
        }
        // Validate env/default values too (click validates env input).
        foreach (var spec in specs)
        {
            var value = values[spec.Name];
            if (value != null && !spec.IsFlag)
                ValidateOptionValue(command, spec, value);
        }
        return new ParsedOptions(values, explicitNames);
    }

    private static void ValidateOptionValue(string command,
        OptionSpec spec, string value)
    {
        var usage = $"Usage: windows-mcp-cs {command} [OPTIONS]";
        if (spec.Choices != null && !spec.Choices.Contains(value))
            throw new UsageException(
                $"Invalid value for '{spec.Name}': '{value}' is not one of " +
                string.Join(", ", spec.Choices.Select(c => $"'{c}'")) + ".",
                usage);
        switch (spec.Kind)
        {
            case "int" when !int.TryParse(value, out _):
                throw new UsageException(
                    $"Invalid value for '{spec.Name}': '{value}' is not a valid integer.",
                    usage);
            case "float" when !double.TryParse(value,
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out _):
                throw new UsageException(
                    $"Invalid value for '{spec.Name}': '{value}' is not a valid float.",
                    usage);
            case "bool" when ParseBoolOption(value) == null:
                throw new UsageException(
                    $"Invalid value for '{spec.Name}': '{value}' is not a valid boolean.",
                    usage);
        }
    }

    private static bool? ParseBoolOption(string value) =>
        value.Trim().ToLowerInvariant() switch
        {
            "true" or "1" or "yes" or "on" => true,
            "false" or "0" or "no" or "off" => false,
            _ => null,
        };

    private static T Choose<T>(ParsedOptions options, string name,
        T cliValue, T configValue)
    {
        // CLI/env explicit wins, then config, then the CLI default
        // (already folded into cliValue by the caller when config has
        // no value). Callers pass config value or default as configValue.
        return options.Explicit(name) ? cliValue : configValue;
    }

    // ---- serve ----

    private const string ServeHelp =
        """
        Usage: windows-mcp-cs serve [OPTIONS]

        Options:
          --transport [stdio|sse|streamable-http]
                                  The transport layer used by the MCP server.
          --host TEXT             Host to bind the SSE/Streamable HTTP server.  [default: localhost]
          --port INTEGER          Port to bind the SSE/Streamable HTTP server.  [default: 8000]
          --debug                 Enable debug mode to provide verbose logging for troubleshooting.  [default: False]
          --config FILE           Path to Windows-MCP config file (default: ~/.windows-mcp/config.toml).
          --auth-key TEXT         Bearer token required on all HTTP requests. Can also be set via WINDOWS_MCP_AUTH_KEY.
          --allow-insecure-remote
                                  Allow binding to non-loopback addresses without authentication (not recommended).  [default: False]
          --ip-allowlist TEXT     Comma-separated list of allowed client IPs or CIDR ranges (e.g. '10.0.0.0/8,192.168.1.5'). IPv4 and IPv6 supported.
          --tools TEXT            Comma-separated explicit list of tools to enable (e.g. 'Screenshot,Click,Snapshot'). Overrides --exclude-tools.
          --exclude-tools TEXT    Comma-separated list of tools to remove from the active set (e.g. 'PowerShell,Registry').
          --cors-origins TEXT     Comma-separated list of allowed CORS origins (e.g. 'https://my-client.example.com'). Defaults to none — no CORS headers are emitted, so browsers block cross-origin requests via Same-Origin Policy.
          --ssl-certfile TEXT     Path to TLS certificate file (.pem) for HTTPS. Requires --ssl-keyfile.
          --ssl-keyfile TEXT      Path to TLS private key file (.pem) for HTTPS. Requires --ssl-certfile.
          --oauth-client-id TEXT  OAuth client ID (pre-provisioned confidential client). Requires --oauth-client-secret.
          --oauth-client-secret TEXT
                                  OAuth client secret. Requires --oauth-client-id.
          --stateless-http        Run the streamable-http transport in stateless mode (no Mcp-Session-Id header).  [default: False]
          --control / --no-control
                                  Enable desktop ownership, input protection and control indicator. Restart required.  [default: control]
          --control-idle-timeout FLOAT
                                  Positive finite user idle wait in seconds before control resumes. Restart required.  [default: 0.1]
          --language TEXT         Language of the tool descriptions, server instructions and on-screen prompts: "en" keeps English, "auto" follows the Windows display language, or a tag such as "zh-CN". Missing translations fall back to English. Restart required.  [default: en]
          --help                  Show this message and exit.
        """;

    private static List<OptionSpec> ServeSpecs() =>
    [
        new() { Name = "--transport", Default = "stdio",
            Choices = ["stdio", "sse", "streamable-http"] },
        new() { Name = "--host", Default = "localhost" },
        new() { Name = "--port", Default = "8000", Kind = "int" },
        new() { Name = "--debug", IsFlag = true, Default = "false" },
        new() { Name = "--config" },
        new() { Name = "--auth-key", EnvVar = "WINDOWS_MCP_AUTH_KEY" },
        new() { Name = "--allow-insecure-remote", IsFlag = true,
            Default = "false" },
        new() { Name = "--ip-allowlist",
            EnvVar = "WINDOWS_MCP_IP_ALLOWLIST" },
        new() { Name = "--tools", EnvVar = "WINDOWS_MCP_TOOLS" },
        new() { Name = "--exclude-tools",
            EnvVar = "WINDOWS_MCP_EXCLUDE_TOOLS" },
        new() { Name = "--cors-origins",
            EnvVar = "WINDOWS_MCP_CORS_ORIGINS" },
        new() { Name = "--ssl-certfile",
            EnvVar = "WINDOWS_MCP_SSL_CERTFILE" },
        new() { Name = "--ssl-keyfile",
            EnvVar = "WINDOWS_MCP_SSL_KEYFILE" },
        new() { Name = "--oauth-client-id",
            EnvVar = "WINDOWS_MCP_OAUTH_CLIENT_ID" },
        new() { Name = "--oauth-client-secret",
            EnvVar = "WINDOWS_MCP_OAUTH_CLIENT_SECRET" },
        new() { Name = "--stateless-http", IsFlag = true, Default = "false",
            EnvVar = "WINDOWS_MCP_STATELESS_HTTP", Kind = "bool" },
        new() { Name = "--control", IsFlag = true, Default = "true",
            FlagPair = "--no-control", EnvVar = "WINDOWS_MCP_CONTROL",
            Kind = "bool" },
        new() { Name = "--no-control", IsFlag = true, FlagPair = "--control" },
        new() { Name = "--control-idle-timeout", Default = "0.1",
            Kind = "float", EnvVar = "WINDOWS_MCP_CONTROL_IDLE_TIMEOUT" },
        new() { Name = "--language", Default = "en",
            EnvVar = "WINDOWS_MCP_LANGUAGE" },
    ];

    private static async Task<int> ServeAsync(string[] args)
    {
        var options = ParseOptions("serve", args, ServeSpecs(), ServeHelp);
        // Callback-validated options (py _control_timeout_option,
        // _language_option) run during parsing.
        try
        {
            ServerConfig.ValidateIdleTimeout(double.Parse(
                options.Get("--control-idle-timeout")!,
                System.Globalization.CultureInfo.InvariantCulture));
            ServerConfig.ValidateLanguage(options.Get("--language"));
        }
        catch (ArgumentException ex)
        {
            throw new UsageException($"Invalid value: {ex.Message}",
                "Usage: windows-mcp-cs serve [OPTIONS]");
        }

        _debug = options.Flag("--debug") || IsDebugEnv();
        if (_debug)
            Environment.SetEnvironmentVariable("WINDOWS_MCP_DEBUG", "true");

        var configPath = ServerConfig.DiscoverConfigPath(
            options.Get("--config"));
        ServerConfig config;
        try
        {
            config = configPath != null
                ? ServerConfig.LoadExplicit(configPath)
                : ServerConfig.Load(ServerConfig.DefaultPath());
        }
        catch (Exception ex) when (ex is FileNotFoundException
                                       or ArgumentException)
        {
            throw new ClickException(ex.Message);
        }

        // Background guard: a server the user cannot see is dangerous,
        // so it needs explicit opt-in. Default allow_background=false.
        // There is deliberately no CLI/env override.
        if (!config.AllowBackground &&
            BackgroundGuard.IsBackgroundLaunch(out var backgroundReason))
        {
            throw new ClickException(
                "Refusing to start in the background: " +
                backgroundReason + ".\n" +
                "  Start it from a visible terminal, or allow " +
                "background execution in the config GUI " +
                "(Server tab, Background run) / set " +
                "[server] allow_background = true in " +
                (configPath ?? ServerConfig.DefaultPath()) + ".");
        }

        config.ControlEnabled = Choose(options, "--control",
            ParseBoolOption(options.Get("--control") ?? "true") ?? true,
            config.ControlEnabled);
        config.ControlIdleTimeoutSeconds = Choose(options,
            "--control-idle-timeout",
            double.Parse(options.Get("--control-idle-timeout")!,
                System.Globalization.CultureInfo.InvariantCulture),
            config.ControlIdleTimeoutSeconds);

        var language = Choose(options, "--language",
            options.Get("--language")!, config.Language);
        var transport = Choose(options, "--transport",
            options.Get("--transport")!, config.Transport);
        if (transport == "stdio")
        {
            // Only stdio needs colour suppressed (stdout carries the
            // protocol and child tools must not emit ANSI).
            if (Environment.GetEnvironmentVariable("NO_COLOR") == null)
                Environment.SetEnvironmentVariable("NO_COLOR", "1");
        }
        var host = Choose(options, "--host", options.Get("--host")!,
            config.Host);
        var port = Choose(options, "--port",
            int.Parse(options.Get("--port")!), config.Port);
        var authKey = Choose<string?>(options, "--auth-key",
            options.Get("--auth-key"), config.AuthKey);
        var statelessHttp = Choose(options, "--stateless-http",
            ParseBoolOption(options.Get("--stateless-http") ?? "false") ??
            false,
            config.StatelessHttp);
        var allowInsecureRemote = Choose(options, "--allow-insecure-remote",
            options.Flag("--allow-insecure-remote"),
            config.AllowInsecureRemote);
        var sslCertFile = Choose<string?>(options, "--ssl-certfile",
            options.Get("--ssl-certfile"), config.SslCertFile);
        var sslKeyFile = Choose<string?>(options, "--ssl-keyfile",
            options.Get("--ssl-keyfile"), config.SslKeyFile);
        var oauthClientId = Choose<string?>(options, "--oauth-client-id",
            options.Get("--oauth-client-id"), config.OAuthClientId);
        var oauthClientSecret = Choose<string?>(options,
            "--oauth-client-secret", options.Get("--oauth-client-secret"),
            config.OAuthClientSecret);

        var toolsText = options.Get("--tools");
        var cliTools = !string.IsNullOrEmpty(toolsText)
            ? toolsText.Split(',').Select(t => t.Trim())
                .Where(t => t.Length > 0).ToList()
            : [];
        var excludeText = options.Get("--exclude-tools");
        var cliExclude = options.Explicit("--exclude-tools") &&
                         !string.IsNullOrEmpty(excludeText)
            ? excludeText.Split(',').Select(t => t.Trim())
                .Where(t => t.Length > 0).ToList()
            : config.Exclude.ToList();
        var ipText = options.Get("--ip-allowlist");
        var cliAllowlist = !string.IsNullOrEmpty(ipText) &&
                           options.Explicit("--ip-allowlist")
            ? ipText.Split(',').Select(e => e.Trim()).ToList()
            : config.AllowedIps;
        var corsText = options.Get("--cors-origins");
        var cliCors = !string.IsNullOrEmpty(corsText) &&
                      options.Explicit("--cors-origins")
            ? corsText.Split(',').Select(o => o.Trim())
                .Where(o => o.Length > 0).ToList()
            : config.CorsOrigins;

        if (string.IsNullOrEmpty(sslCertFile) !=
            string.IsNullOrEmpty(sslKeyFile))
            throw new ClickException(
                "--ssl-certfile and --ssl-keyfile must be provided together.");
        if (string.IsNullOrEmpty(oauthClientId) !=
            string.IsNullOrEmpty(oauthClientSecret))
            throw new ClickException(
                "OAuth requires both --oauth-client-id and --oauth-client-secret.");

        List<(IPAddress Network, int Prefix)>? parsedAllowlist = null;
        if (cliAllowlist.Count > 0)
        {
            try
            {
                parsedAllowlist = ParseIpAllowlist(cliAllowlist);
            }
            catch (ArgumentException ex)
            {
                throw new ClickException($"Invalid ip_allowlist: {ex.Message}");
            }
        }

        var configuredOAuth = !string.IsNullOrEmpty(oauthClientId) &&
                              !string.IsNullOrEmpty(oauthClientSecret);
        if (transport != "stdio" && !IsLoopbackHost(host) &&
            string.IsNullOrEmpty(authKey) && !configuredOAuth &&
            !allowInsecureRemote)
        {
            throw new ClickException(
                $"Refusing to bind HTTP transport to '{host}' without authentication.\n" +
                "  Use --auth-key <token> or --oauth-client-id/--oauth-client-secret.\n" +
                "  Or pass --allow-insecure-remote to explicitly allow unauthenticated access (not recommended).");
        }
        if ((!string.IsNullOrEmpty(authKey) || cliAllowlist.Count > 0) &&
            transport == "stdio")
            ConsoleLog.Log("server",
                "WARN --auth-key / --ip-allowlist have no effect on stdio transport");

        List<string>? allowedHosts = null;
        if (transport != "stdio" && !allowInsecureRemote)
        {
            if (IsLoopbackHost(host))
                allowedHosts = ["localhost", "127.0.0.1", "[::1]"];
            else if (host is not ("0.0.0.0" or "::" or ""))
                allowedHosts = [host];
        }

        // Reflect merged values back for downstream consumers.
        config.Transport = transport;
        config.Host = host;
        config.Port = port;
        config.AuthKey = string.IsNullOrEmpty(authKey) ? null : authKey;
        config.StatelessHttp = statelessHttp;
        config.AllowInsecureRemote = allowInsecureRemote;
        config.SslCertFile = sslCertFile;
        config.SslKeyFile = sslKeyFile;
        config.OAuthClientId = oauthClientId;
        config.OAuthClientSecret = oauthClientSecret;
        config.AllowedIps = cliAllowlist;
        config.CorsOrigins = cliCors;
        config.TrustedHosts = allowedHosts ?? [];
        config.Language = language;

        // Remove mirror windows a previous server left behind
        // (restart or force-kill) before this server opens any
        // session of its own.
        var orphans = TerminalSessions.CleanupOrphanMirrors();
        if (orphans > 0)
            ConsoleLog.Log("server",
                $"removed {orphans} orphan terminal mirror window(s)");
        var dispatcher = new ToolDispatcher(config);
        try
        {
            dispatcher.SetToolFilter(
                cliTools.Count > 0 ? cliTools : null,
                cliExclude.Count > 0 ? cliExclude : null);
        }
        catch (ArgumentException ex)
        {
            throw new ClickException(ex.Message);
        }
        var host2 = new McpHost(dispatcher)
        {
            Stateless = transport == "streamable-http" && statelessHttp,
            SessionTtl = transport == "stdio"
                ? Timeout.InfiniteTimeSpan
                : TimeSpan.FromSeconds(60),
        };
        dispatcher.Control.StateChanged += host2.NotifyControlState;

        if (_debug)
        {
            var scheme = !string.IsNullOrEmpty(sslCertFile)
                ? "https"
                : "http";
            ConsoleLog.Log("server",
                $"Starting windows-mcp (transport={transport}, {scheme}, " +
                $"auth={(!string.IsNullOrEmpty(authKey) ? "on" : "off")}, " +
                $"oauth={(configuredOAuth ? "on" : "off")}, " +
                $"ip-allowlist={(cliAllowlist.Count > 0 ? string.Join(",", cliAllowlist) : "off")}, " +
                $"cors={(cliCors.Count > 0 ? string.Join(",", cliCors) : "off")}, " +
                $"tools={(cliTools.Count > 0 ? string.Join(",", cliTools) : "all")}, " +
                $"exclude={(cliExclude.Count > 0 ? string.Join(",", cliExclude) : "none")}, " +
                $"language={language})");
        }

        if (transport == "stdio")
        {
            try { await RunStdioAsync(host2); }
            finally { dispatcher.CloseTerminals(); }
            return 0;
        }

        OAuthEndpoints? oauth = null;
        OAuthStore? oauthStore = null;
        if (configuredOAuth)
        {
            oauthStore = new OAuthStore();
            var scheme = !string.IsNullOrEmpty(sslCertFile) &&
                         !string.IsNullOrEmpty(sslKeyFile)
                ? "https"
                : "http";
            oauth = new OAuthEndpoints(oauthStore,
                $"{scheme}://{host}:{port}", oauthClientId,
                oauthClientSecret);
            oauth.RegisterConfiguredClient();
        }

        var filesEnabled = cliTools.Count > 0
            ? cliTools.Any(t => t.Equals("FileSystem",
                StringComparison.OrdinalIgnoreCase))
            : !cliExclude.Any(t => t.Equals("FileSystem",
                StringComparison.OrdinalIgnoreCase));
        var files = new FilesEndpoint(dispatcher.Gate, filesEnabled);

        try
        {
        await RunHttpAsync(new HttpServerOptions(
            Transport: transport,
            Host: host,
            Port: port,
            AuthKey: string.IsNullOrEmpty(authKey) ? null : authKey,
            OAuth: oauth,
            OAuthStore: oauthStore,
            IpAllowlist: parsedAllowlist,
            CorsOrigins: cliCors,
            AllowedHosts: allowedHosts,
            SslCertFile: sslCertFile,
            SslKeyFile: sslKeyFile,
            Stateless: statelessHttp), host2, files);
        }
        finally { dispatcher.CloseTerminals(); }
        return 0;
    }

    private static bool IsDebugEnv() =>
        Environment.GetEnvironmentVariable("WINDOWS_MCP_DEBUG")
            ?.ToLowerInvariant() is "1" or "true" or "yes" or "on";

    internal static bool IsLoopbackHost(string host)
    {
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return true;
        return IPAddress.TryParse(host, out var ip) &&
               IPAddress.IsLoopback(ip);
    }

    internal static IPAddress NormalizeIp(IPAddress ip) =>
        ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;

    internal static List<(IPAddress Network, int Prefix)> ParseIpAllowlist(
        List<string> entries)
    {
        var parsed = new List<(IPAddress, int)>();
        var errors = new List<string>();
        foreach (var entry in entries)
        {
            var value = entry.Trim();
            if (value.Length == 0) continue;
            try
            {
                if (value.Contains('/'))
                {
                    var parts = value.Split('/');
                    var address = NormalizeIp(IPAddress.Parse(parts[0]));
                    var prefix = int.Parse(parts[1]);
                    var maxPrefix = address.AddressFamily ==
                                    System.Net.Sockets.AddressFamily.InterNetwork
                        ? 32
                        : 128;
                    // Unwrap IPv4-mapped IPv6 CIDRs within ::ffff:0:0/96.
                    if (address.AddressFamily ==
                            System.Net.Sockets.AddressFamily.InterNetwork &&
                        prefix >= 96 && parts[0].Contains(':'))
                        prefix -= 96;
                    if (prefix < 0 || prefix > maxPrefix)
                        throw new FormatException(
                            "prefix length out of range");
                    parsed.Add((MaskAddress(address, prefix), prefix));
                }
                else
                {
                    var address = NormalizeIp(IPAddress.Parse(value));
                    var prefix = address.AddressFamily ==
                                 System.Net.Sockets.AddressFamily.InterNetwork
                        ? 32
                        : 128;
                    parsed.Add((address, prefix));
                }
            }
            catch (Exception ex)
            {
                errors.Add($"'{entry}': {ex.Message}");
            }
        }
        if (errors.Count > 0)
            throw new ArgumentException(
                "Invalid IP allowlist entries: " + string.Join("; ", errors));
        return parsed;
    }

    private static IPAddress MaskAddress(IPAddress address, int prefix)
    {
        var bytes = address.GetAddressBytes();
        for (var i = 0; i < bytes.Length; i++)
        {
            var bits = prefix - i * 8;
            bytes[i] = bits >= 8 ? bytes[i]
                : bits <= 0 ? (byte)0
                : (byte)(bytes[i] & (0xFF << (8 - bits)));
        }
        return new IPAddress(bytes);
    }

    private static bool IpInAllowlist(IPAddress client,
        List<(IPAddress Network, int Prefix)> allowlist)
    {
        var normalized = NormalizeIp(client);
        return allowlist.Any(entry =>
            entry.Network.AddressFamily == normalized.AddressFamily &&
            MaskAddress(normalized, entry.Prefix).Equals(entry.Network));
    }

    // ---- stdio transport ----

    private static async Task RunStdioAsync(McpHost host)
    {
        var session = host.CreateSession();
        var writeLock = new SemaphoreSlim(1, 1);
        async Task Send(JsonObject message)
        {
            await writeLock.WaitAsync();
            try
            {
                await Console.Out.WriteLineAsync(
                    message.ToJsonString(ToolResult.CompactJson));
                await Console.Out.FlushAsync();
            }
            finally
            {
                writeLock.Release();
            }
        }
        session.Send = Send;
        var callGate = new SemaphoreSlim(1, 1);
        var pending = new List<Task>();
        string? line;
        while ((line = await Console.In.ReadLineAsync()) != null)
        {
            if (line.Trim().Length == 0) continue;
            JsonNode? parsed;
            try
            {
                parsed = JsonNode.Parse(line);
            }
            catch
            {
                await Send(McpHost.ParseError());
                continue;
            }
            if (parsed is not JsonObject message)
            {
                await Send(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = null,
                    ["error"] = new JsonObject
                    {
                        ["code"] = -32600,
                        ["message"] = "Invalid Request",
                    },
                });
                continue;
            }
            if (!message.ContainsKey("method"))
            {
                // Response to a server request (sampling).
                host.TryCompleteResponse(session, message);
                continue;
            }
            var captured = message;
            pending.Add(Task.Run(async () =>
            {
                await callGate.WaitAsync();
                try
                {
                    var response = await host.HandleAsync(captured,
                        session, Send);
                    if (response != null) await Send(response);
                }
                catch (Exception ex)
                {
                    ConsoleLog.Log("server",
                        $"FAIL stdio request failed: {ex.Message}");
                }
                finally
                {
                    callGate.Release();
                }
            }));
        }
        await Task.WhenAll(pending);
    }

    // ---- HTTP transports ----

    private sealed record HttpServerOptions(
        string Transport, string Host, int Port, string? AuthKey,
        OAuthEndpoints? OAuth, OAuthStore? OAuthStore,
        List<(IPAddress Network, int Prefix)>? IpAllowlist,
        List<string> CorsOrigins, List<string>? AllowedHosts,
        string? SslCertFile, string? SslKeyFile, bool Stateless);

    private static readonly HashSet<string> PublicPaths =
        new(StringComparer.Ordinal)
        {
            "/health", "/.well-known/oauth-authorization-server",
            "/oauth/register", "/oauth/authorize", "/oauth/token",
        };

    private static async Task RunHttpAsync(HttpServerOptions options,
        McpHost host, FilesEndpoint files)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.SetMinimumLevel(
            _debug ? LogLevel.Debug : LogLevel.Warning);
        X509Certificate2? certificate = null;
        if (!string.IsNullOrEmpty(options.SslCertFile) &&
            !string.IsNullOrEmpty(options.SslKeyFile))
        {
            try
            {
                certificate = X509Certificate2.CreateFromPemFile(
                    options.SslCertFile, options.SslKeyFile);
            }
            catch (Exception ex)
            {
                throw new ClickException(
                    $"failed to load TLS certificate: {ex.Message}");
            }
        }
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            void Listen(IPAddress address) =>
                kestrel.Listen(address, options.Port, listen =>
                {
                    if (certificate != null) listen.UseHttps(certificate);
                });
            switch (options.Host)
            {
                case "localhost":
                    kestrel.ListenLocalhost(options.Port, listen =>
                    {
                        if (certificate != null)
                            listen.UseHttps(certificate);
                    });
                    break;
                case "0.0.0.0" or "":
                    kestrel.ListenAnyIP(options.Port, listen =>
                    {
                        if (certificate != null)
                            listen.UseHttps(certificate);
                    });
                    break;
                case "::":
                    Listen(IPAddress.IPv6Any);
                    break;
                default:
                    if (IPAddress.TryParse(options.Host, out var ip))
                    {
                        Listen(ip);
                    }
                    else
                    {
                        var addresses = Dns.GetHostAddresses(options.Host);
                        if (addresses.Length == 0)
                            throw new ClickException(
                                $"cannot resolve host '{options.Host}'");
                        foreach (var address in addresses) Listen(address);
                    }
                    break;
            }
        });
        var app = builder.Build();

        app.Use(async (ctx, next) =>
        {
            // 1. OPTIONS preflight (OptionsMiddleware): always 200,
            // CORS headers only for an allowlisted Origin.
            if (ctx.Request.Method == "OPTIONS")
            {
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentLength = 0;
                var origin = ctx.Request.Headers.Origin.ToString();
                if (options.CorsOrigins.Count > 0 && origin.Length > 0 &&
                    options.CorsOrigins.Contains(origin))
                {
                    ctx.Response.Headers["Access-Control-Allow-Origin"] =
                        origin;
                    ctx.Response.Headers["Access-Control-Allow-Methods"] =
                        "GET, POST, OPTIONS";
                    ctx.Response.Headers["Access-Control-Allow-Headers"] =
                        "content-type, authorization, mcp-session-id";
                    ctx.Response.Headers["Vary"] = "Origin";
                }
                return;
            }
            // 2. TrustedHost (DNS rebinding protection).
            if (options.AllowedHosts is { Count: > 0 } &&
                !IsTrustedHost(ctx.Request.Host.Value,
                    options.AllowedHosts))
            {
                ctx.Response.StatusCode = 400;
                await ctx.Response.WriteAsync("Invalid host header");
                return;
            }
            // 3. CORS headers on actual responses.
            var requestOrigin = ctx.Request.Headers.Origin.ToString();
            if (options.CorsOrigins.Count > 0 && requestOrigin.Length > 0 &&
                options.CorsOrigins.Contains(requestOrigin))
            {
                ctx.Response.Headers["Access-Control-Allow-Origin"] =
                    requestOrigin;
                ctx.Response.Headers["Vary"] = "Origin";
            }
            var path = ctx.Request.Path.Value ?? "";
            // 4. IP allowlist (/health exempt).
            if (options.IpAllowlist is { Count: > 0 } && path != "/health")
            {
                var client = ctx.Connection.RemoteIpAddress;
                if (client == null)
                {
                    await JsonError(ctx, 403,
                        "Forbidden: missing client address");
                    return;
                }
                if (!IpInAllowlist(client, options.IpAllowlist))
                {
                    await JsonError(ctx, 403,
                        $"Forbidden: {NormalizeIp(client)} is not in the IP allowlist");
                    return;
                }
            }
            // 5. Bearer / OAuth auth (public paths exempt).
            if (!PublicPaths.Contains(path))
            {
                if (options.AuthKey != null)
                {
                    var header = ctx.Request.Headers.Authorization
                        .ToString();
                    if (!header.StartsWith("Bearer ",
                            StringComparison.Ordinal))
                    {
                        ctx.Response.Headers["WWW-Authenticate"] = "Bearer";
                        await JsonError(ctx, 401,
                            "Missing or invalid Authorization header. Expected: Bearer <token>");
                        return;
                    }
                    var token = header["Bearer ".Length..];
                    var valid = CryptographicOperations.FixedTimeEquals(
                        Encoding.UTF8.GetBytes(token),
                        Encoding.UTF8.GetBytes(options.AuthKey));
                    if (!valid && options.OAuthStore != null)
                        valid = options.OAuthStore.ValidateToken(token);
                    if (!valid)
                    {
                        ctx.Response.Headers["WWW-Authenticate"] = "Bearer";
                        await JsonError(ctx, 401,
                            "Invalid authentication token");
                        return;
                    }
                }
                else if (options.OAuthStore != null)
                {
                    var header = ctx.Request.Headers.Authorization
                        .ToString();
                    var valid = header.StartsWith("Bearer ",
                                    StringComparison.Ordinal) &&
                                options.OAuthStore.ValidateToken(
                                    header["Bearer ".Length..]);
                    if (!valid)
                    {
                        await JsonError(ctx, 401, "Unauthorized");
                        return;
                    }
                }
            }
            await next();
        });

        app.Run(async ctx =>
        {
            var path = ctx.Request.Path.Value ?? "";
            var method = ctx.Request.Method;
            try
            {
                switch (path)
                {
                    case "/health" when method == "GET":
                        ctx.Response.ContentType = "application/json";
                        await ctx.Response.WriteAsync(
                            "{\"status\":\"ok\"}");
                        return;
                    case "/.well-known/oauth-authorization-server"
                        when method == "GET" && options.OAuth != null:
                        await options.OAuth.Metadata(ctx);
                        return;
                    case "/oauth/register"
                        when method == "POST" && options.OAuth != null:
                        await options.OAuth.Register(ctx);
                        return;
                    case "/oauth/authorize"
                        when method == "GET" && options.OAuth != null:
                        await options.OAuth.Authorize(ctx);
                        return;
                    case "/oauth/token"
                        when method == "POST" && options.OAuth != null:
                        await options.OAuth.Token(ctx);
                        return;
                    case "/files" or "/files/batch/upload"
                        or "/files/batch/download":
                        await files.Handle(ctx);
                        return;
                    case "/mcp" or "/mcp/"
                        when options.Transport == "streamable-http":
                        await HandleStreamableHttp(ctx, options, host);
                        return;
                    case "/sse" when options.Transport == "sse" &&
                                     method == "GET":
                        await HandleSseStream(ctx, host);
                        return;
                    case "/messages" or "/messages/"
                        when options.Transport == "sse" &&
                             method == "POST":
                        await HandleSseMessage(ctx, host);
                        return;
                    default:
                        ctx.Response.StatusCode = 404;
                        await ctx.Response.WriteAsync("Not Found");
                        return;
                }
            }
            catch (OperationCanceledException)
            {
                // Client disconnected.
            }
            catch (Exception ex)
            {
                ConsoleLog.Log("server",
                    $"FAIL request {method} {path} failed: {ex.Message}");
                if (!ctx.Response.HasStarted)
                {
                    ctx.Response.StatusCode = 500;
                    await ctx.Response.WriteAsync("Internal Server Error");
                }
            }
        });

        var scheme = certificate != null ? "https" : "http";
        ConsoleLog.Log("server",
            $"windows-mcp serving {options.Transport} on {scheme}://{options.Host}:{options.Port} (user: {Environment.UserName})");
        await app.RunAsync();
    }

    private static bool IsTrustedHost(string? hostHeader,
        List<string> allowedHosts)
    {
        if (string.IsNullOrEmpty(hostHeader)) return false;
        var host = hostHeader.Trim();
        // Strip the port (but keep [::1] brackets as in the allowlist).
        string hostname;
        if (host.StartsWith('['))
        {
            var close = host.IndexOf(']');
            hostname = close >= 0 ? host[..(close + 1)] : host;
        }
        else
        {
            var colon = host.LastIndexOf(':');
            hostname = colon > 0 ? host[..colon] : host;
        }
        return allowedHosts.Any(allowed =>
            allowed.Equals(hostname, StringComparison.OrdinalIgnoreCase) ||
            allowed.Equals(host, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task JsonError(HttpContext ctx, int status,
        string error)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json";
        await ctx.Response.WriteAsync(new JsonObject
        {
            ["error"] = error,
        }.ToJsonString(ToolResult.CompactJson));
    }

    private sealed class SseWriter(HttpContext ctx)
    {
        private readonly SemaphoreSlim _lock = new(1, 1);

        public async Task SendEvent(string eventName, string data)
        {
            await _lock.WaitAsync();
            try
            {
                await ctx.Response.WriteAsync(
                    $"event: {eventName}\ndata: {data}\n\n",
                    ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            }
            finally
            {
                _lock.Release();
            }
        }

        public Task SendMessage(JsonObject message) =>
            SendEvent("message",
                message.ToJsonString(ToolResult.CompactJson));
    }

    private static void StartSseResponse(HttpContext ctx)
    {
        ctx.Response.ContentType = "text/event-stream";
        ctx.Response.Headers["Cache-Control"] = "no-cache";
        ctx.Response.Headers["X-Accel-Buffering"] = "no";
    }

    private static async Task HandleStreamableHttp(HttpContext ctx,
        HttpServerOptions options, McpHost host)
    {
        var sessionId = ctx.Request.Headers["Mcp-Session-Id"].ToString();
        switch (ctx.Request.Method)
        {
            case "GET":
            {
                if (options.Stateless)
                {
                    ctx.Response.StatusCode = 405;
                    await ctx.Response.WriteAsync("Method Not Allowed");
                    return;
                }
                var getSession = sessionId.Length > 0
                    ? host.GetSession(sessionId)
                    : null;
                if (getSession == null)
                {
                    ctx.Response.StatusCode = 404;
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.WriteAsync(new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = null,
                        ["error"] = new JsonObject
                        {
                            ["code"] = -32001,
                            ["message"] = "Session not found",
                        },
                    }.ToJsonString(ToolResult.CompactJson));
                    return;
                }
                host.Touch(getSession);
                StartSseResponse(ctx);
                ctx.Response.Headers["Mcp-Session-Id"] = getSession.Id;
                var writer = new SseWriter(ctx);
                Func<JsonObject, Task> send = writer.SendMessage;
                getSession.Send = send;
                try
                {
                    await ctx.Response.WriteAsync(": connected\n\n",
                        ctx.RequestAborted);
                    await ctx.Response.Body.FlushAsync(
                        ctx.RequestAborted);
                    await Task.Delay(Timeout.Infinite, ctx.RequestAborted);
                }
                catch (OperationCanceledException)
                {
                    // Stream closed by the client.
                }
                finally
                {
                    if (getSession.Send == send) getSession.Send = null;
                }
                return;
            }
            case "DELETE":
            {
                if (sessionId.Length > 0) host.RemoveSession(sessionId);
                ctx.Response.StatusCode = 200;
                return;
            }
            case "POST":
                break;
            default:
                ctx.Response.StatusCode = 405;
                await ctx.Response.WriteAsync("Method Not Allowed");
                return;
        }

        string body;
        using (var reader = new StreamReader(ctx.Request.Body,
                   Encoding.UTF8))
            body = await reader.ReadToEndAsync(ctx.RequestAborted);
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(body);
        }
        catch
        {
            ctx.Response.StatusCode = 400;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync(
                McpHost.ParseError().ToJsonString(ToolResult.CompactJson));
            return;
        }

        var messages = parsed switch
        {
            JsonObject single => new List<JsonObject> { single },
            JsonArray batch => batch.OfType<JsonObject>().ToList(),
            _ => null,
        };
        if (messages == null || messages.Count == 0)
        {
            ctx.Response.StatusCode = 400;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = null,
                ["error"] = new JsonObject
                {
                    ["code"] = -32600,
                    ["message"] = "Invalid Request",
                },
            }.ToJsonString(ToolResult.CompactJson));
            return;
        }

        var isInitialize = messages.Any(m =>
            m["method"]?.GetValue<string>() == "initialize");
        McpHost.Session session;
        if (options.Stateless)
        {
            session = host.CreateSession();
            // Stateless sessions still need capabilities for sampling
            // within the request; initialize in the same request sets
            // them, later requests carry no session state (original).
            if (!isInitialize)
                session.ClientCapabilities = new JsonObject
                    { ["sampling"] = new JsonObject() };
        }
        else if (isInitialize || sessionId.Length == 0)
        {
            session = host.CreateSession();
        }
        else
        {
            var existing = host.GetSession(sessionId);
            if (existing == null)
            {
                // A client response to a sampling request whose
                // session is gone, or a stale session id.
                ctx.Response.StatusCode = 404;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = null,
                    ["error"] = new JsonObject
                    {
                        ["code"] = -32001,
                        ["message"] = "Session not found",
                    },
                }.ToJsonString(ToolResult.CompactJson));
                return;
            }
            session = existing;
        }

        // Client responses to server requests (sampling) are accepted
        // with 202 and no body.
        if (messages.All(m => !m.ContainsKey("method")))
        {
            foreach (var message in messages)
                host.TryCompleteResponse(session, message);
            ctx.Response.StatusCode = 202;
            return;
        }

        // Notifications are accepted with 202 and no body, even when
        // the client accepts SSE for requests (FastMCP behavior).
        if (messages.All(m => !m.ContainsKey("id")))
        {
            foreach (var message in messages)
                await host.HandleAsync(message, session,
                    sendChannel: null, ctx.RequestAborted);
            ctx.Response.StatusCode = 202;
            return;
        }

        var accept = ctx.Request.Headers.Accept.ToString();
        var wantsSse = accept.Contains("text/event-stream",
            StringComparison.OrdinalIgnoreCase);
        if (!options.Stateless)
            ctx.Response.Headers["Mcp-Session-Id"] = session.Id;

        if (wantsSse)
        {
            StartSseResponse(ctx);
            var writer = new SseWriter(ctx);
            foreach (var message in messages)
            {
                var response = await host.HandleAsync(message, session,
                    writer.SendMessage, ctx.RequestAborted);
                if (response != null)
                    await writer.SendMessage(response);
            }
            return;
        }

        var responses = new List<JsonObject>();
        foreach (var message in messages)
        {
            var response = await host.HandleAsync(message, session,
                sendChannel: null, ctx.RequestAborted);
            if (response != null) responses.Add(response);
        }
        if (responses.Count == 0)
        {
            ctx.Response.StatusCode = 202;
            return;
        }
        ctx.Response.ContentType = "application/json";
        await ctx.Response.WriteAsync(responses.Count == 1
            ? responses[0].ToJsonString(ToolResult.CompactJson)
            : new JsonArray(responses.Select(r => (JsonNode)r).ToArray())
                .ToJsonString(ToolResult.CompactJson));
    }

    private static async Task HandleSseStream(HttpContext ctx,
        McpHost host)
    {
        var session = host.CreateSession();
        StartSseResponse(ctx);
        var writer = new SseWriter(ctx);
        session.Send = writer.SendMessage;
        try
        {
            await writer.SendEvent("endpoint",
                $"/messages/?session_id={session.Id}");
            await Task.Delay(Timeout.Infinite, ctx.RequestAborted);
        }
        catch (OperationCanceledException)
        {
            // Stream closed by the client.
        }
        finally
        {
            host.RemoveSession(session.Id);
        }
    }

    private static async Task HandleSseMessage(HttpContext ctx,
        McpHost host)
    {
        var sessionId = ctx.Request.Query["session_id"].ToString();
        var session = sessionId.Length > 0
            ? host.GetSession(sessionId)
            : null;
        if (session == null)
        {
            ctx.Response.StatusCode = 404;
            await ctx.Response.WriteAsync("Session not found");
            return;
        }
        string body;
        using (var reader = new StreamReader(ctx.Request.Body,
                   Encoding.UTF8))
            body = await reader.ReadToEndAsync(ctx.RequestAborted);
        JsonObject? message;
        try
        {
            message = JsonNode.Parse(body) as JsonObject;
        }
        catch
        {
            message = null;
        }
        if (message == null)
        {
            if (session.Send != null)
                await session.Send(McpHost.ParseError());
            ctx.Response.StatusCode = 202;
            return;
        }
        if (!message.ContainsKey("method"))
        {
            host.TryCompleteResponse(session, message);
            ctx.Response.StatusCode = 202;
            return;
        }
        ctx.Response.StatusCode = 202;
        await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
        var response = await host.HandleAsync(message, session,
            session.Send, ctx.RequestAborted);
        if (response != null && session.Send != null)
            await session.Send(response);
    }

    // ---- install / uninstall ----

    private const string TaskName = "windows-mcp-server";

    private static string StartScriptPath() => Path.Combine(
        ServerConfig.ConfigDir(), "start-server.cmd");

    private const string InstallHelp =
        """
        Usage: windows-mcp-cs install [OPTIONS]

          Install windows-mcp-cs as a scheduled task that starts at login.

        Options:
          --transport [sse|streamable-http]
                                  Transport for the background server (stdio not supported as a service).  [default: streamable-http]
          --host TEXT             Host to bind.  [default: 127.0.0.1]
          --port INTEGER          Port to bind.  [default: 8000]
          --force                 Reinstall even if already installed.
          --help                  Show this message and exit.
        """;

    private static string BuildStartScript(List<string> programArgs)
    {
        var logOut = Path.Combine(ServerConfig.ConfigDir(), "server.log");
        var logErr = Path.Combine(ServerConfig.ConfigDir(),
            "server.error.log");
        var command = string.Join(" ", programArgs.Select(QuoteCmdArg));
        return "@echo off\nchcp 65001 >nul\nsetlocal\n" +
               $"{command} 1>>\"{logOut}\" 2>>\"{logErr}\"\n";
    }

    private static string QuoteCmdArg(string arg) =>
        arg.Length == 0 || arg.Any(c => c is ' ' or '"' or '\t')
            ? "\"" + arg.Replace("\"", "\\\"") + "\""
            : arg;

    private static (int ExitCode, string Stdout, string Stderr)
        RunConsoleTool(string fileName, params string[] arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments) psi.ArgumentList.Add(argument);
        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, stdout, stderr);
    }

    private static int Install(string[] args)
    {
        var options = ParseOptions("install", args,
        [
            new() { Name = "--transport", Default = "streamable-http",
                Choices = ["sse", "streamable-http"] },
            new() { Name = "--host", Default = "127.0.0.1" },
            new() { Name = "--port", Default = "8000", Kind = "int" },
            new() { Name = "--force", IsFlag = true, Default = "false" },
        ], InstallHelp);
        var transport = options.Get("--transport")!;
        var host = options.Get("--host")!;
        var port = options.Get("--port")!;

        // install registers a headless background server, so it needs
        // the same explicit opt-in as a background serve.
        var installConfigPath = ServerConfig.DefaultPath();
        var installConfig = ServerConfig.Load(installConfigPath);
        if (!installConfig.AllowBackground)
            throw new ClickException(
                "Refusing to install a background server: " +
                "[server] allow_background is false (the default).\n" +
                "  Allow background execution in the config GUI " +
                "(Server tab, Background run) first.");

        var query = RunConsoleTool("schtasks", "/Query", "/TN", TaskName);
        if (query.ExitCode == 0 && !options.Flag("--force"))
        {
            Console.WriteLine(
                $"Scheduled task '{TaskName}' is already installed.");
            Console.WriteLine("Use --force to reinstall.");
            return 0;
        }

        Directory.CreateDirectory(ServerConfig.ConfigDir());
        var exe = Environment.ProcessPath ?? "windows-mcp-cs";
        var programArgs = new List<string>
        {
            exe, "serve", "--transport", transport, "--host", host,
            "--port", port,
        };
        File.WriteAllText(StartScriptPath(),
            BuildStartScript(programArgs), new UTF8Encoding(false));

        RunConsoleTool("schtasks", "/Delete", "/TN", TaskName, "/F");

        var scriptPath = StartScriptPath();
        var ps =
            "$action  = New-ScheduledTaskAction -Execute 'conhost.exe'" +
            $" -Argument '--headless cmd.exe /c \"{scriptPath}\"';" +
            "$trigger = New-ScheduledTaskTrigger -AtLogOn -User $env:USERNAME;" +
            "$set     = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries;" +
            $"Register-ScheduledTask -TaskName '{TaskName}' -Action $action" +
            " -Trigger $trigger -Settings $set -RunLevel Limited -Force";
        var result = RunConsoleTool("powershell", "-NoProfile",
            "-NonInteractive", "-Command", ps);
        if (result.ExitCode != 0)
            throw new ClickException(
                "Register-ScheduledTask failed:\n" +
                (result.Stderr.Trim().Length > 0
                    ? result.Stderr.Trim()
                    : result.Stdout.Trim()));

        var runResult = RunConsoleTool("schtasks", "/Run", "/TN", TaskName);
        if (runResult.ExitCode != 0)
            throw new ClickException(
                "schtasks /Run failed:\n" +
                (runResult.Stderr.Trim().Length > 0
                    ? runResult.Stderr.Trim()
                    : runResult.Stdout.Trim()));

        Console.WriteLine(
            "Scheduled task installed — server is starting now.");
        Console.WriteLine($"  Task      : {TaskName}");
        Console.WriteLine($"  Transport : {transport}");
        Console.WriteLine($"  Address   : {host}:{port}");
        Console.WriteLine(
            $"  Logs      : {Path.Combine(ServerConfig.ConfigDir(), "server.log")}");
        Console.WriteLine(
            "\nThe server will restart automatically at every login.");
        Console.WriteLine("Run `windows-mcp-cs uninstall` to remove it.");
        return 0;
    }

    private static int Uninstall(string[] args)
    {
        ParseOptions("uninstall", args, [],
            """
            Usage: windows-mcp-cs uninstall [OPTIONS]

              Remove the windows-mcp-cs scheduled task and stop the background server.

            Options:
              --help  Show this message and exit.
            """);
        var stopResult = RunConsoleTool("schtasks", "/End", "/TN", TaskName);
        if (stopResult.ExitCode == 0)
            Console.WriteLine("Stopped the running server.");
        var deleteResult = RunConsoleTool("schtasks", "/Delete", "/TN",
            TaskName, "/F");
        Console.WriteLine(deleteResult.ExitCode == 0
            ? $"Removed scheduled task '{TaskName}'."
            : "No scheduled task found.");
        if (File.Exists(StartScriptPath()))
        {
            File.Delete(StartScriptPath());
            Console.WriteLine($"Removed {StartScriptPath()}");
        }
        Console.WriteLine("windows-mcp-cs will no longer start at login.");
        return 0;
    }

    // ---- auth ----

    private const string AuthHelp =
        """
        Usage: windows-mcp-cs auth [OPTIONS]

          Generate an auth key (and optionally TLS certs) and save to ~/.windows-mcp/config.toml.

        Options:
          --transport [stdio|sse|streamable-http]
                                  Transport mode to configure. Saves the choice to config.toml.  [default: sse]
          --host TEXT             Host to bind the server to.  [default: 0.0.0.0]
          --port INTEGER          Port to bind the server to.  [default: 8000]
          --with-tls              Generate a self-signed TLS certificate and key.
          --force                 Overwrite existing credentials without prompting.
          --help                  Show this message and exit.
        """;

    private static string ClientHost(string host)
    {
        if (host is "0.0.0.0" or "") return "127.0.0.1";
        if (host == "::") return "[::1]";
        return host.Contains(':') && !host.StartsWith('[')
            ? $"[{host}]"
            : host;
    }

    private static void EchoSection(string title)
    {
        var bar = "───";
        try
        {
            _ = Console.OutputEncoding.GetBytes(bar);
            if (Console.OutputEncoding.CodePage is 1200 or 1201 or 65001)
            {
                // keep box-drawing
            }
            else
            {
                bar = "===";
            }
        }
        catch
        {
            bar = "===";
        }
        Console.WriteLine($"\n{bar} {title} {bar}");
    }

    private static string TokenUrlSafe(int bytes) =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(bytes))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static void GenTls(string host, string certPath, string keyPath)
    {
        var mkcert = RunConsoleTool("where", "mkcert").ExitCode == 0;
        if (mkcert)
        {
            Console.WriteLine(
                "mkcert detected — generating a locally-trusted certificate...");
            var install = RunConsoleTool("mkcert", "-install");
            if (install.ExitCode != 0)
                throw new ClickException(
                    $"mkcert -install failed:\n{install.Stderr.Trim()}");
            var sans = host is not ("0.0.0.0" or "::" or "")
                ? new[] { host }
                : ["localhost", "127.0.0.1", "::1"];
            var result = RunConsoleTool("mkcert",
                ["-cert-file", certPath, "-key-file", keyPath, .. sans]);
            if (result.ExitCode != 0)
                throw new ClickException(
                    $"mkcert failed:\n{result.Stderr.Trim()}");
            Console.WriteLine(
                "  Certificate is automatically trusted by Windows.");
        }
        else
        {
            Console.WriteLine(
                "mkcert not found — falling back to openssl (self-signed)...");
            Console.WriteLine(
                "  Tip: winget install FiloSottile.mkcert  for auto-trusted certs next time.");
            var result = RunConsoleTool("openssl", "req", "-x509",
                "-newkey", "rsa:4096", "-keyout", keyPath, "-out", certPath,
                "-days", "365", "-nodes", "-subj",
                $"/CN={(host.Length > 0 ? host : "windows-mcp")}");
            if (result.ExitCode != 0)
                throw new ClickException(
                    $"openssl failed:\n{result.Stderr.Trim()}");
            Console.WriteLine(
                "  To make Windows trust this cert, run in an elevated PowerShell:");
            Console.WriteLine(
                $"    Import-Certificate -FilePath \"{certPath}\" -CertStoreLocation Cert:\\LocalMachine\\Root");
        }
        Console.WriteLine($"  cert → {certPath}");
        Console.WriteLine($"  key  → {keyPath}");
    }

    private static int Auth(string[] args)
    {
        var options = ParseOptions("auth", args,
        [
            new() { Name = "--transport", Default = "sse",
                Choices = ["stdio", "sse", "streamable-http"] },
            new() { Name = "--host", Default = "0.0.0.0" },
            new() { Name = "--port", Default = "8000", Kind = "int" },
            new() { Name = "--with-tls", IsFlag = true, Default = "false" },
            new() { Name = "--force", IsFlag = true, Default = "false" },
        ], AuthHelp);
        var transport = options.Get("--transport")!;
        var host = options.Get("--host")!;
        var port = int.Parse(options.Get("--port")!);
        var withTls = options.Flag("--with-tls");

        var configPath = ServerConfig.DefaultPath();
        var config = File.Exists(configPath)
            ? ServerConfig.LoadExplicit(configPath)
            : ServerConfig.Load(configPath);

        if (!string.IsNullOrEmpty(config.AuthKey) &&
            !options.Flag("--force"))
        {
            Console.WriteLine(
                $"Auth key already set in {configPath}. Use --force to regenerate.");
            return 0;
        }

        Directory.CreateDirectory(ServerConfig.ConfigDir());
        var newKey = TokenUrlSafe(32);
        config.AuthKey = newKey;
        config.Transport = transport;
        config.Host = host;
        config.Port = port;
        Console.WriteLine($"Generated auth key: {newKey}");

        if (withTls)
        {
            if (transport == "stdio")
                throw new ClickException(
                    "TLS has no effect on stdio transport.");
            var certPath = Path.Combine(ServerConfig.ConfigDir(),
                "cert.pem");
            var keyPath = Path.Combine(ServerConfig.ConfigDir(), "key.pem");
            GenTls(host, certPath, keyPath);
            config.SslCertFile = certPath;
            config.SslKeyFile = keyPath;
        }

        config.WriteTo(configPath);
        Console.WriteLine($"\nSaved to {configPath}");

        if (transport == "stdio")
        {
            EchoSection("Claude Desktop config (stdio)");
            var exe = (Environment.ProcessPath ?? "windows-mcp-cs")
                .Replace("\\", "\\\\");
            Console.WriteLine(
                $$"""
                {
                  "mcpServers": {
                    "windows-mcp": {
                      "command": "{{exe}}",
                      "args": ["serve"]
                    }
                  }
                }
                """);
            return 0;
        }

        var scheme = withTls ? "https" : "http";
        var urlHost = ClientHost(host);
        var mcpUrl = $"{scheme}://{urlHost}:{port}/mcp/";
        var sseUrl = $"{scheme}://{urlHost}:{port}/sse";

        EchoSection("Start the server");
        Console.WriteLine("  windows-mcp-cs serve");

        if (transport == "sse")
        {
            EchoSection("Claude Desktop config (SSE)");
            Console.WriteLine(
                $$"""
                {
                  "mcpServers": {
                    "windows-mcp": {
                      "type": "sse",
                      "url": "{{sseUrl}}",
                      "headers": { "Authorization": "Bearer {{newKey}}" }
                    }
                  }
                }
                """);
        }
        else
        {
            EchoSection("Claude Desktop config (Streamable HTTP)");
            Console.WriteLine(
                $$"""
                {
                  "mcpServers": {
                    "windows-mcp": {
                      "type": "http",
                      "url": "{{mcpUrl}}",
                      "headers": { "Authorization": "Bearer {{newKey}}" }
                    }
                  }
                }
                """);
        }
        return 0;
    }
}

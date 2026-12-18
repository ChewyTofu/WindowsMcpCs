using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace WindowsMcpCs.Authorization;

/// <summary>
/// Reads ~/.windows-mcp/config.toml so the C# server is a drop-in
/// replacement for the Python fork (py infrastructure/config.py +
/// tools/authorization.py). Startup load validates strictly and throws
/// on an invalid file (the caller exits, like click.ClickException).
/// Reload() re-reads only the [authorization] table (plus the terminal
/// default shell) when the file content changed; an invalid or
/// disappeared file fails closed instead of silently dropping
/// authorization. Server/auth/exclude/control settings need a restart.
/// </summary>
public sealed partial class ServerConfig
{
    // [server]
    public string Transport { get; set; } = "stdio";
    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 8000;
    public bool AllowInsecureRemote { get; set; }
    // [server] allow_background: false (default) refuses to serve
    // when no console window is visible to the user (hidden or
    // detached launch). Config/GUI only; no CLI/env override, so a
    // caller cannot bypass it by adding a flag.
    public bool AllowBackground { get; set; }
    public string? AuthKey { get; set; }
    public string? SslCertFile { get; set; }
    public string? SslKeyFile { get; set; }
    public bool StatelessHttp { get; set; }
    public string Language { get; set; } = "en";

    // [security]
    public List<string> AllowedIps { get; set; } = [];
    public List<string> CorsOrigins { get; set; } = [];
    public List<string> TrustedHosts { get; set; } = [];
    public string? OAuthClientId { get; set; }
    public string? OAuthClientSecret { get; set; }
    public bool OAuthEnabled =>
        !string.IsNullOrEmpty(OAuthClientId) &&
        !string.IsNullOrEmpty(OAuthClientSecret);

    // [tools]
    public HashSet<string> Exclude { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    // [control]
    public bool ControlEnabled { get; set; } = true;
    public double ControlIdleTimeoutSeconds { get; set; } = 0.1;
    public double ControlConsentCountdownSeconds { get; set; } = 10;

    // [terminal] terminal-session settings. Buffer and response
    // caps are in characters, edited in the config GUI in units of
    // 10,000. Command records have no count cap: they live while
    // their output range stays in the retained buffer.
    public string DefaultShell { get; set; } = "cmd";
    public int TerminalBufferChars { get; set; } = 1_000_000;
    public int TerminalMaxOutputChars { get; set; } = 50_000;

    // [hash_id] (C#-only addition)
    public string? HashRegistryRoot { get; set; }

    // [authorization]
    public AuthorizationConfigData? Authorization { get; private set; }
    public bool AuthorizationPresent => Authorization != null;
    public bool AuthorizationEnabled => Authorization != null;
    public string? AuthorizationError { get; private set; }
    public string ActiveMode => Authorization?.ActiveMode ?? "Default";

    /// <summary>Legacy view of modes (name -> extends + leaf actions).</summary>
    public sealed class Mode
    {
        public string? Extends;
        public Dictionary<string, string> Tools =
            new(StringComparer.Ordinal);
    }

    public Dictionary<string, Mode> Modes
    {
        get
        {
            var modes = new Dictionary<string, Mode>(StringComparer.Ordinal);
            if (Authorization == null) return modes;
            foreach (var (name, mode) in Authorization.Modes)
            {
                modes[name] = new Mode
                {
                    Extends = mode.Extends,
                    Tools = mode.Tools.ToDictionary(
                        kv => kv.Key, kv => kv.Value.Action,
                        StringComparer.Ordinal),
                };
            }
            return modes;
        }
    }

    public string Path { get; }

    private string? _digest;
    private string? _loggedDigest;
    private readonly object _gate = new();

    private ServerConfig(string path) => Path = path;

    public static string DefaultPath() =>
        System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".windows-mcp", "config.toml");

    public static string ConfigDir() =>
        System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".windows-mcp");

    /// <summary>explicit &gt; ~/.windows-mcp/config.toml if it exists.</summary>
    public static string? DiscoverConfigPath(string? explicitPath)
    {
        if (!string.IsNullOrEmpty(explicitPath))
            return ExpandUser(explicitPath);
        var fallback = DefaultPath();
        return File.Exists(fallback) ? fallback : null;
    }

    public static string ExpandUser(string path)
    {
        if (path == "~")
            return Environment.GetFolderPath(
                Environment.SpecialFolder.UserProfile);
        if (path.StartsWith("~/", StringComparison.Ordinal) ||
            path.StartsWith("~\\", StringComparison.Ordinal))
            return System.IO.Path.Combine(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.UserProfile),
                path[2..]);
        return path;
    }

    /// <summary>Load defaults when the file does not exist; throw on an
    /// invalid file (startup must not silently drop auth).</summary>
    public static ServerConfig Load(string path)
    {
        var cfg = new ServerConfig(path);
        if (File.Exists(path))
        {
            cfg.ApplyFull(ReadAndParse(path), path);
            cfg._digest = cfg.ReadDigest();
        }
        return cfg;
    }

    /// <summary>Load an explicitly named file; missing file is an error
    /// (py load_config FileNotFoundError).</summary>
    public static ServerConfig LoadExplicit(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException(
                $"Config file not found: {path}", path);
        return Load(path);
    }

    private static Dictionary<string, object?> ReadAndParse(string path)
    {
        var text = File.ReadAllText(path, Encoding.UTF8);
        try
        {
            return Toml.Parse(text);
        }
        catch (FormatException ex)
        {
            throw new ArgumentException(ex.Message, ex);
        }
    }

    private string? ReadDigest()
    {
        try
        {
            return Convert.ToHexString(
                SHA256.HashData(File.ReadAllBytes(Path))).ToLowerInvariant();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Reload authorization if the config content changed since last
    /// call (py AuthorizationManager.refresh). Only [authorization] and
    /// [terminal] session settings are refreshed; removed keys reset.
    /// </summary>
    public void Reload()
    {
        lock (_gate)
        {
            var digest = ReadDigest();
            if (digest == _digest && AuthorizationError == null) return;
            if (digest == null)
            {
                // The file disappeared (or became unreadable) after
                // startup. If authorization was on — or a config file
                // existed at all — that must not silently turn it off.
                if (Authorization != null || _digest != null)
                {
                    AuthorizationError =
                        $"authorization config is unavailable: {Path}";
                    if (_loggedDigest != "missing")
                    {
                        Mcp.ConsoleLog.Log("authorization",
                            $"FAIL {AuthorizationError}");
                        _loggedDigest = "missing";
                    }
                }
                _digest = null;
                return;
            }
            if (digest == _digest && AuthorizationError != null)
                return; // Same broken content; still fail closed.
            _digest = digest;
            try
            {
                var data = ReadAndParse(Path);
                Authorization = AuthorizationModel.ParseAuthorization(
                    data.GetValueOrDefault("authorization"));
                DefaultShell = ParseDefaultShell(data);
                (TerminalBufferChars, TerminalMaxOutputChars) =
                    ParseTerminalLimits(data);
                AuthorizationError = null;
                _loggedDigest = null;
            }
            catch (Exception ex)
            {
                AuthorizationError =
                    $"invalid authorization config: {ex.Message}";
                if (_loggedDigest != digest)
                {
                    Mcp.ConsoleLog.Log("authorization",
                        $"FAIL {AuthorizationError} ({Path})");
                    _loggedDigest = digest;
                }
            }
        }
    }

    private static string ParseDefaultShell(
        Dictionary<string, object?> data)
    {
        var terminal = Section(data, "terminal");
        return terminal.TryGetValue("default_shell", out var raw)
            ? ValidateTerminalDefaultShell(raw)
            : "cmd";
    }

    private static (int Buffer, int MaxOutput)
        ParseTerminalLimits(Dictionary<string, object?> data)
    {
        var terminal = Section(data, "terminal");
        int buffer = terminal.TryGetValue("buffer_chars", out var b)
            ? ValidateTerminalChars(b, "terminal.buffer_chars") : 1_000_000;
        int maxOutput = terminal.TryGetValue("max_output_chars", out var m)
            ? ValidateTerminalChars(m, "terminal.max_output_chars") : 50_000;
        return (buffer, maxOutput);
    }

    public static int ValidateTerminalChars(object? raw, string key)
    {
        int value = StrictInt(raw, key);
        if (value <= 0 || value % 10_000 != 0)
            throw new ArgumentException(
                $"{key} must be a positive multiple of 10000 characters, got {value}");
        return value;
    }


    private void ApplyFull(Dictionary<string, object?> data, string path)
    {
        var server = Section(data, "server");
        var security = Section(data, "security");
        var tools = Section(data, "tools");
        var control = Section(data, "control");
        var terminal = Section(data, "terminal");
        var hashId = Section(data, "hash_id");

        if (server.TryGetValue("transport", out var transportRaw))
        {
            var t = StrictString(transportRaw, "server.transport");
            if (t is not ("stdio" or "sse" or "streamable-http"))
                throw new ArgumentException(
                    $"server.transport must be one of {{'stdio', 'sse', 'streamable-http'}}, got '{t}'");
            Transport = t;
        }
        if (server.TryGetValue("host", out var hostRaw))
            Host = StrictString(hostRaw, "server.host");
        if (server.TryGetValue("port", out var portRaw))
        {
            Port = StrictInt(portRaw, "server.port");
            if (Port is < 0 or > 65535)
                throw new ArgumentException(
                    "server.port must be between 0 and 65535");
        }
        if (server.TryGetValue("allow_insecure_remote", out var insecureRaw))
            AllowInsecureRemote = StrictBool(insecureRaw,
                "server.allow_insecure_remote");
        if (server.TryGetValue("allow_background", out var backgroundRaw))
            AllowBackground = StrictBool(backgroundRaw,
                "server.allow_background");
        if (server.TryGetValue("auth_key", out var authRaw))
            AuthKey = StrictString(authRaw, "server.auth_key") is
                { Length: > 0 } key ? key : null;
        if (server.TryGetValue("ssl_certfile", out var certRaw))
        {
            var raw = StrictString(certRaw, "server.ssl_certfile");
            if (raw.Length > 0)
                SslCertFile = System.IO.Path.GetFullPath(
                    System.IO.Path.Combine(
                        System.IO.Path.GetDirectoryName(path) ?? ".", raw));
        }
        if (server.TryGetValue("ssl_keyfile", out var keyRaw))
        {
            var raw = StrictString(keyRaw, "server.ssl_keyfile");
            if (raw.Length > 0)
                SslKeyFile = System.IO.Path.GetFullPath(
                    System.IO.Path.Combine(
                        System.IO.Path.GetDirectoryName(path) ?? ".", raw));
        }
        if (server.TryGetValue("stateless_http", out var statelessRaw))
            StatelessHttp = StrictBool(statelessRaw, "server.stateless_http");
        if (server.TryGetValue("language", out var languageRaw))
            Language = ValidateLanguage(languageRaw);

        if (security.TryGetValue("ip_allowlist", out var ipRaw))
            AllowedIps = ListOfStrings(ipRaw, "security.ip_allowlist");
        if (security.TryGetValue("cors_origins", out var corsRaw))
            CorsOrigins = ListOfStrings(corsRaw, "security.cors_origins");
        if (security.TryGetValue("oauth_client_id", out var oauthIdRaw))
            OAuthClientId = StrictString(oauthIdRaw,
                "security.oauth_client_id") is { Length: > 0 } id ? id : null;
        if (security.TryGetValue("oauth_client_secret", out var oauthSecretRaw))
            OAuthClientSecret = StrictString(oauthSecretRaw,
                "security.oauth_client_secret") is { Length: > 0 } secret
                ? secret
                : null;

        if (tools.TryGetValue("exclude", out var excludeRaw))
            Exclude = new HashSet<string>(
                ListOfStrings(excludeRaw, "tools.exclude"),
                StringComparer.OrdinalIgnoreCase);

        if (control.ContainsKey("policy"))
            Mcp.ConsoleLog.Log("config",
                "WARN Ignoring removed control.policy setting; use [authorization] +control rules");
        if (control.ContainsKey("auto_release_seconds"))
            Mcp.ConsoleLog.Log("config",
                "WARN Ignoring removed control.auto_release_seconds setting; desktop control now ends when the outer call ends");
        if (control.TryGetValue("enabled", out var enabledRaw))
            ControlEnabled = StrictBool(enabledRaw, "control.enabled");
        if (control.TryGetValue("idle_timeout_seconds", out var idleRaw))
            ControlIdleTimeoutSeconds = ValidateIdleTimeout(idleRaw);
        if (control.TryGetValue("consent_countdown_seconds",
                out var consentRaw))
        {
            var value = StrictInt(consentRaw,
                "control.consent_countdown_seconds");
            if (value is < 0 or > 60)
                throw new ArgumentException(
                    "control.consent_countdown_seconds must be between 0 and 60");
            ControlConsentCountdownSeconds = value;
        }

        if (terminal.TryGetValue("default_shell", out var shellRaw))
            DefaultShell = ValidateTerminalDefaultShell(shellRaw);
        (TerminalBufferChars, TerminalMaxOutputChars) =
            ParseTerminalLimits(data);

        if (hashId.TryGetValue("registry_root", out var registryRaw))
            HashRegistryRoot = StrictString(registryRaw,
                "hash_id.registry_root") is { Length: > 0 } root ? root : null;

        Authorization = AuthorizationModel.ParseAuthorization(
            data.GetValueOrDefault("authorization"));
    }

    private static Dictionary<string, object?> Section(
        Dictionary<string, object?> data, string name) =>
        data.TryGetValue(name, out var value)
            ? value as Dictionary<string, object?>
              ?? throw new ArgumentException(
                  $"{name} must be a TOML table, not {value?.GetType().Name ?? "NoneType"}")
            : new Dictionary<string, object?>();

    private static List<string> ListOfStrings(object? raw, string key)
    {
        if (raw == null) return [];
        if (raw is not List<object?> list ||
            list.Any(item => item is not string))
            throw new ArgumentException($"{key} must be an array of strings");
        return list.Cast<string>().ToList();
    }

    private static bool StrictBool(object? raw, string key) =>
        raw is bool b
            ? b
            : throw new ArgumentException(
                $"{key} must be a TOML boolean, not {TypeName(raw)}");

    private static string StrictString(object? raw, string key) =>
        raw as string ?? throw new ArgumentException(
            $"{key} must be a TOML string, not {TypeName(raw)}");

    private static int StrictInt(object? raw, string key)
    {
        if (raw is bool)
            throw new ArgumentException(
                $"{key} must be a TOML integer, not bool");
        if (raw is long l && l is >= int.MinValue and <= int.MaxValue)
            return (int)l;
        throw new ArgumentException(
            $"{key} must be a TOML integer, not {TypeName(raw)}");
    }

    private static string TypeName(object? raw) => raw switch
    {
        null => "NoneType",
        bool => "bool",
        long => "int",
        double => "float",
        string => "str",
        Dictionary<string, object?> => "dict",
        List<object?> => "list",
        TomlDateTime => "datetime",
        _ => raw.GetType().Name,
    };

    [GeneratedRegex(@"^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})*$")]
    private static partial Regex LanguageTagRe();

    public static string ValidateLanguage(object? raw)
    {
        if (raw is string s &&
            (s.Equals("auto", StringComparison.OrdinalIgnoreCase) ||
             LanguageTagRe().IsMatch(s)))
            return s;
        throw new ArgumentException(
            $"server.language must be \"auto\" or a language tag such as \"en\" or \"zh-CN\", got '{raw}'");
    }

    public static double ValidateIdleTimeout(object? raw)
    {
        double value = raw switch
        {
            long l => l,
            double d => d,
            _ => throw new ArgumentException(
                "control.idle_timeout_seconds must be a finite positive number"),
        };
        if (!double.IsFinite(value) || value <= 0)
            throw new ArgumentException(
                "control.idle_timeout_seconds must be a finite positive number");
        return value;
    }

    public static string ValidateTerminalDefaultShell(object? raw)
    {
        if (raw is string s && s.Trim().ToLowerInvariant() is "cmd" or "powershell")
            return s.Trim().ToLowerInvariant();
        throw new ArgumentException(
            $"terminal.default_shell must be \"cmd\" or \"powershell\", got '{raw}'");
    }

    /// <summary>Effective rule action for a leaf key, following extends;
    /// child wins. Legacy helper kept for existing callers/tests.</summary>
    public string? RuleFor(string leaf)
    {
        if (Authorization?.ActiveMode == null) return null;
        List<AuthorizationMode> chain;
        try { chain = Authorization.ModeChain(Authorization.ActiveMode); }
        catch { return null; }
        for (var i = chain.Count - 1; i >= 0; i--)
            if (chain[i].Tools.TryGetValue(leaf, out var rule))
                return rule.Action;
        return null;
    }

    // ---- write_config (py): only non-default values are written. ----

    public static string TomlString(string value)
    {
        var sb = new StringBuilder("\"");
        foreach (var c in value)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                default:
                    if ((c < 0x20 && c != '\t') || c == 0x7F)
                        sb.Append($"\\u{(int)c:X4}");
                    else
                        sb.Append(c);
                    break;
            }
        }
        return sb.Append('"').ToString();
    }

    /// <summary>Serialize to TOML at path, writing only non-default
    /// values (py write_config). Unknown keys in an existing file are
    /// not preserved, exactly as the original.</summary>
    public void WriteTo(string path)
    {
        var lines = new List<string>();
        var serverLines = new List<string>();
        if (Transport != "stdio")
            serverLines.Add($"transport = {TomlString(Transport)}");
        if (Host != "localhost")
            serverLines.Add($"host = {TomlString(Host)}");
        if (Port != 8000)
            serverLines.Add($"port = {Port}");
        if (AllowInsecureRemote)
            serverLines.Add("allow_insecure_remote = true");
        if (AllowBackground)
            serverLines.Add("allow_background = true");
        if (!string.IsNullOrEmpty(AuthKey))
            serverLines.Add($"auth_key = {TomlString(AuthKey)}");
        if (!string.IsNullOrEmpty(SslCertFile))
            serverLines.Add($"ssl_certfile = {TomlString(SslCertFile)}");
        if (!string.IsNullOrEmpty(SslKeyFile))
            serverLines.Add($"ssl_keyfile = {TomlString(SslKeyFile)}");
        if (StatelessHttp)
            serverLines.Add("stateless_http = true");
        if (Language != "en")
            serverLines.Add($"language = {TomlString(Language)}");
        if (serverLines.Count > 0)
        {
            lines.Add("[server]");
            lines.AddRange(serverLines);
            lines.Add("");
        }

        var secLines = new List<string>();
        if (AllowedIps.Count > 0)
            secLines.Add("ip_allowlist = [" +
                         string.Join(", ", AllowedIps.Select(TomlString)) + "]");
        if (CorsOrigins.Count > 0)
            secLines.Add("cors_origins = [" +
                         string.Join(", ", CorsOrigins.Select(TomlString)) + "]");
        if (!string.IsNullOrEmpty(OAuthClientId))
            secLines.Add($"oauth_client_id = {TomlString(OAuthClientId)}");
        if (!string.IsNullOrEmpty(OAuthClientSecret))
            secLines.Add(
                $"oauth_client_secret = {TomlString(OAuthClientSecret)}");
        if (secLines.Count > 0)
        {
            lines.Add("[security]");
            lines.AddRange(secLines);
            lines.Add("");
        }

        if (Exclude.Count > 0)
        {
            lines.Add("[tools]");
            lines.Add("exclude = [" +
                      string.Join(", ", Exclude.Select(TomlString)) + "]");
            lines.Add("");
        }

        var controlLines = new List<string>();
        if (ControlConsentCountdownSeconds != 10)
            controlLines.Add(
                $"consent_countdown_seconds = {(long)ControlConsentCountdownSeconds}");
        if (!ControlEnabled)
            controlLines.Add("enabled = false");
        if (ControlIdleTimeoutSeconds != 0.1)
            controlLines.Add("idle_timeout_seconds = " +
                             ControlIdleTimeoutSeconds.ToString("R",
                                 CultureInfo.InvariantCulture));
        if (controlLines.Count > 0)
        {
            lines.Add("[control]");
            lines.AddRange(controlLines);
            lines.Add("");
        }

        var terminalLines = new List<string>();
        if (DefaultShell != "cmd")
            terminalLines.Add($"default_shell = {TomlString(DefaultShell)}");
        if (TerminalBufferChars != 1_000_000)
            terminalLines.Add($"buffer_chars = {TerminalBufferChars}");
        if (TerminalMaxOutputChars != 50_000)
            terminalLines.Add($"max_output_chars = {TerminalMaxOutputChars}");
        if (terminalLines.Count > 0)
        {
            lines.Add("[terminal]");
            lines.AddRange(terminalLines);
            lines.Add("");
        }

        if (!string.IsNullOrEmpty(HashRegistryRoot))
        {
            lines.Add("[hash_id]");
            lines.Add($"registry_root = {TomlString(HashRegistryRoot)}");
            lines.Add("");
        }

        lines.AddRange(AuthorizationModel.AuthorizationTomlLines(
            Authorization, TomlString));

        File.WriteAllText(path, string.Join("\n", lines),
            new UTF8Encoding(false));
    }
}

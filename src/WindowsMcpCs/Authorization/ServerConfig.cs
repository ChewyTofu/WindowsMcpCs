using System.Text.RegularExpressions;

namespace WindowsMcpCs.Authorization;

/// <summary>
/// Reads the existing ~/.windows-mcp/config.toml so the C# server is a
/// drop-in replacement: same transport/host/port/auth_key, tool excludes,
/// authorization modes and control settings. Only the TOML subset that
/// file uses is parsed (sections, strings, numbers, booleans, string
/// arrays). The file is re-read for authorization on every call, matching
/// the Python server's reload-per-call behaviour; server settings need a
/// restart. An unreadable/invalid file fails closed for authorization.
/// </summary>
public sealed partial class ServerConfig
{
    public string Transport { get; private set; } = "streamable-http";
    public string Host { get; private set; } = "127.0.0.1";
    public int Port { get; private set; } = 8000;
    public string? AuthKey { get; private set; }
    public HashSet<string> Exclude { get; private set; } = new(StringComparer.Ordinal);
    public string DefaultShell { get; private set; } = "cmd";
    public string? HashRegistryRoot { get; private set; }
    public bool AuthorizationEnabled { get; private set; }
    public string ActiveMode { get; private set; } = "Default";
    public Dictionary<string, Mode> Modes { get; private set; } = new(StringComparer.Ordinal);
    public double ApprovalTimeoutSeconds { get; private set; } = 20;
    public double ApprovalDelaySeconds { get; private set; }
    public string Path { get; }

    public sealed class Mode
    {
        public string? Extends;
        public Dictionary<string, string> Tools = new(StringComparer.Ordinal);
    }

    private ServerConfig(string path) => Path = path;

    public static string DefaultPath() =>
        System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".windows-mcp", "config.toml");

    public static ServerConfig Load(string path)
    {
        var cfg = new ServerConfig(path);
        cfg.Reload();
        return cfg;
    }

    [GeneratedRegex(@"^\[(.+)\]\s*$")] private static partial Regex SectionRe();
    [GeneratedRegex(@"^(""(?:[^""]+)""|[A-Za-z0-9_-]+)\s*=\s*(.+)$")] private static partial Regex KvRe();
    [GeneratedRegex(@"""([^""]*)""")] private static partial Regex StrRe();

    public void Reload()
    {
        // Reset to fail-closed defaults first.
        AuthorizationEnabled = false;
        Modes = new(StringComparer.Ordinal);
        Exclude = new HashSet<string>(StringComparer.Ordinal);
        if (!File.Exists(Path)) return;
        var section = "";
        foreach (var raw in File.ReadAllLines(Path))
        {
            var line = StripComment(raw).Trim();
            if (line.Length == 0) continue;
            var sm = SectionRe().Match(line);
            if (sm.Success) { section = sm.Groups[1].Value.Trim(); continue; }
            var km = KvRe().Match(line);
            if (!km.Success) continue;
            var key = km.Groups[1].Value.Trim('"');
            var val = km.Groups[2].Value.Trim();
            Apply(section, key, val);
        }
        AuthorizationEnabled = Modes.Count > 0;
    }

    private static string StripComment(string line)
    {
        var inStr = false;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '"') inStr = !inStr;
            else if (line[i] == '#' && !inStr) return line[..i];
        }
        return line;
    }

    private void Apply(string section, string key, string val)
    {
        string Str() => StrRe().Match(val).Groups[1].Value;
        switch (section)
        {
            case "server":
                if (key == "transport") Transport = Str();
                else if (key == "host") Host = Str();
                else if (key == "port" && int.TryParse(val, out var p)) Port = p;
                else if (key == "auth_key") AuthKey = Str();
                break;
            case "tools":
                if (key == "exclude")
                    Exclude = StrRe().Matches(val).Select(m => m.Groups[1].Value)
                        .ToHashSet(StringComparer.Ordinal);
                break;
            case "terminal":
                if (key == "default_shell") DefaultShell = Str();
                break;
            case "hash_id":
                if (key == "registry_root") HashRegistryRoot = Str();
                break;
            case "authorization":
                if (key == "active_mode") ActiveMode = Str();
                else if (key == "approval_timeout_seconds" &&
                         double.TryParse(val, out var t)) ApprovalTimeoutSeconds = t;
                else if (key == "approval_delay_seconds" &&
                         double.TryParse(val, out var d)) ApprovalDelaySeconds = d;
                break;
            default:
                const string prefix = "authorization.modes.";
                if (!section.StartsWith(prefix, StringComparison.Ordinal)) break;
                var rest = section[prefix.Length..];
                var isTools = rest.EndsWith(".tools", StringComparison.Ordinal);
                var name = isTools ? rest[..^".tools".Length] : rest;
                if (!Modes.TryGetValue(name, out var mode))
                    Modes[name] = mode = new Mode();
                if (isTools) mode.Tools[key] = Str();
                else if (key == "extends") mode.Extends = Str();
                break;
        }
    }

    /// <summary>Effective rule for a leaf key, following extends; child wins.</summary>
    public string? RuleFor(string leaf)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var name = ActiveMode;
        while (name != null && seen.Add(name) && Modes.TryGetValue(name, out var mode))
        {
            if (mode.Tools.TryGetValue(leaf, out var rule)) return rule;
            name = mode.Extends;
        }
        return null;
    }
}

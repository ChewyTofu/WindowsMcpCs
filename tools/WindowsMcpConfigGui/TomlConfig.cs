using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace WindowsMcpConfigGui;

internal static class TomlConfig
{
    private static readonly Regex HeaderRegex = new(@"^\s*\[([^\]]+)\]\s*(?:#.*)?$", RegexOptions.Compiled);

    public static AuthorizationConfig Parse(string text, out List<string> warnings)
    {
        warnings = [];
        var config = new AuthorizationConfig { ActiveMode = "" };
        bool sawAuthorization = false;
        string? section = null;
        ModeConfig? currentMode = null;
        bool inTools = false;

        foreach (string rawLine in SplitLines(text))
        {
            string line = rawLine.Trim();
            var header = HeaderRegex.Match(rawLine);
            if (header.Success)
            {
                section = header.Groups[1].Value.Trim();
                currentMode = null;
                inTools = false;
                var parts = SplitSection(section);
                if (parts.Count > 0 && Eq(parts[0], "authorization"))
                {
                    sawAuthorization = true;
                    if (parts.Count >= 3 && Eq(parts[1], "modes"))
                    {
                        currentMode = GetOrAddMode(config, parts[2]);
                        inTools = parts.Count >= 4 && Eq(parts[3], "tools");
                        if (parts.Count > 4 || (parts.Count == 4 && !inTools))
                            warnings.Add($"Unsupported authorization section [{section}] will be preserved only as unknown lines if possible.");
                    }
                    else if (parts.Count != 1)
                    {
                        warnings.Add($"Unsupported authorization section [{section}]. Its lines may not be preserved.");
                    }
                }
                continue;
            }

            if (section is null || line.Length == 0 || line.StartsWith('#'))
                continue;
            var parts2 = SplitSection(section);
            if (parts2.Count == 0 || !Eq(parts2[0], "authorization"))
                continue;
            if (!TrySplitKeyValue(rawLine, out string key, out string valueText))
            {
                warnings.Add($"Could not parse authorization line: {line}");
                continue;
            }
            key = UnquoteKey(key.Trim());
            string value = StripComment(valueText).Trim();

            if (parts2.Count == 1)
            {
                switch (key)
                {
                    case "enabled": warnings.Add("authorization.enabled is unsupported and will be removed on save; the presence of [authorization] enables it."); break;
                    case "active_mode": config.ActiveMode = ParseString(value); break;
                    default: config.UnknownRootLines.Add(rawLine.Trim()); break;
                }
            }
            else if (currentMode is not null && inTools)
            {
                var rule = ParseRule(value, warnings, currentMode.Name, key);
                if (!rule.IsEmpty)
                    currentMode.Tools[key] = rule;
            }
            else if (currentMode is not null)
            {
                switch (key)
                {
                    case "extends": currentMode.Extends = NullIfEmpty(ParseString(value)); break;
                    case "default":
                    case "delay_seconds":
                    case "approval_timeout_seconds":
                    case "on_timeout":
                    case "desktop_policy":
                    case "require_desktop_control":
                        warnings.Add($"Mode '{currentMode.Name}': {key} is unsupported and will be removed on save; " +
                            "there is no mode default, and delay/timeout are per-tool settings.");
                        break;
                    default: currentMode.UnknownLines.Add(rawLine.Trim()); break;
                }
            }
        }

        if (!sawAuthorization)
        {
            warnings.Add("No [authorization] section found; a new one will be appended on save.");
            return AuthorizationConfig.CreateDefault();
        }
        ExpandParentRules(config, warnings);
        MigrateCommandRules(config, warnings);
        if (config.Modes.Count == 0)
        {
            warnings.Add("No authorization modes found; the safe Default mode was created in the editor.");
            config.Modes.Add(DefaultPreset.CreateMode());
            if (string.IsNullOrWhiteSpace(config.ActiveMode))
                config.ActiveMode = DefaultPreset.ModeName;
        }
        else
        {
            string? existingDefaultName = config.FindMode(DefaultPreset.ModeName)?.Name;
            if (config.EnsureDefaultMode())
            {
                warnings.Add("Default mode was missing; the safe Default preset was added automatically and will be written on save.");
            }
            else if (existingDefaultName is not null &&
                     !string.Equals(existingDefaultName, DefaultPreset.ModeName, StringComparison.Ordinal))
            {
                warnings.Add($"Mode '{existingDefaultName}' was renamed to '{DefaultPreset.ModeName}' because Default is mandatory.");
            }
        }
        if (config.EnsureDevelopmentMode())
        {
            warnings.Add("Development mode was missing; it was added automatically " +
                "(extends Default, every FileSystem.* leaf, Terminal.open/run, and PowerShell = \"allow\") and will be written on save. " +
                "The active mode was not changed.");
        }
        if (string.IsNullOrWhiteSpace(config.ActiveMode))
            config.ActiveMode = config.Modes[0].Name;
        return config;
    }

    private static RuleConfig CloneRule(RuleConfig rule) => new()
    {
        Action = rule.Action,
        DelaySeconds = rule.DelaySeconds,
        ApprovalTimeoutSeconds = rule.ApprovalTimeoutSeconds,
        OnTimeout = rule.OnTimeout,
    };

    /// <summary>
    /// Legacy parent rules (App, FileSystem, Clipboard, Process,
    /// Registry) are expanded to Tool.mode leaf rules. An explicit leaf
    /// in the same mode keeps its action and only inherits missing
    /// timing fields from the parent rule.
    /// </summary>
    private static void ExpandParentRules(
        AuthorizationConfig config, List<string>? warnings)
    {
        foreach (var mode in config.Modes)
        {
            foreach (string parent in mode.Tools.Keys
                         .Where(KnownEntries.IsParentEntry).ToList())
            {
                var parentRule = mode.Tools[parent];
                mode.Tools.Remove(parent);
                foreach (string leaf in KnownEntries.LeafEntries(parent))
                {
                    if (!mode.Tools.TryGetValue(leaf, out var existing))
                    {
                        mode.Tools[leaf] = CloneRule(parentRule);
                    }
                    else
                    {
                        existing.DelaySeconds ??= parentRule.DelaySeconds;
                        existing.ApprovalTimeoutSeconds ??=
                            parentRule.ApprovalTimeoutSeconds;
                        existing.OnTimeout ??= parentRule.OnTimeout;
                    }
                }
                warnings?.Add(
                    $"Mode '{mode.Name}', {parent}: parent tool rule converted " +
                    "to leaf rules and will be saved as Tool.mode entries.");
            }
        }
    }


    /// <summary>
    /// Removed Terminal mode names in old configs migrate to their
    /// current leaf rule (start-&gt;open, send-&gt;run, read/wait-&gt;result,
    /// status-&gt;list) on load, so saved TOML carries only current
    /// keys. An explicit current rule wins over a migrated one.
    /// </summary>
    private static void MigrateCommandRules(
        AuthorizationConfig config, List<string>? warnings)
    {
        foreach (var mode in config.Modes)
        {
            foreach (var (legacy, current) in KnownEntries.LegacyRuleKeys)
            {
                if (!mode.Tools.TryGetValue(legacy, out var rule))
                    continue;
                mode.Tools.Remove(legacy);
                if (!mode.Tools.ContainsKey(current))
                {
                    mode.Tools[current] = CloneRule(rule);
                    warnings?.Add(
                        $"Mode '{mode.Name}': {legacy} rule moved to " +
                        $"{current}; the old Terminal mode name was removed.");
                }
                else
                {
                    warnings?.Add(
                        $"Mode '{mode.Name}': {legacy} rule removed; " +
                        $"the explicit {current} rule governs.");
                }
            }
        }
    }

    public static string GenerateAuthorization(AuthorizationConfig config)
    {
        // Save always writes Default, even if the in-memory config was
        // somehow constructed without it. Legacy parent rules are
        // expanded so saved TOML contains leaf rules only.
        ExpandParentRules(config, null);
        MigrateCommandRules(config, null);
        config.EnsureDefaultMode();
        var sb = new StringBuilder();
        sb.AppendLine("[authorization]");
        sb.AppendLine($"active_mode = {Quote(config.ActiveMode)}");
        foreach (string line in config.UnknownRootLines)
            sb.AppendLine(line);

        foreach (var mode in config.Modes)
        {
            sb.AppendLine();
            sb.AppendLine($"[authorization.modes.{mode.Name}]");
            if (!string.IsNullOrWhiteSpace(mode.Extends))
                sb.AppendLine($"extends = {Quote(mode.Extends)}");
            foreach (string line in mode.UnknownLines)
                sb.AppendLine(line);

            var rules = mode.Tools.Where(kv => !kv.Value.IsEmpty)
                .OrderBy(kv => EntryOrder(kv.Key)).ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (rules.Count > 0 || mode.UnknownToolLines.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"[authorization.modes.{mode.Name}.tools]");
                foreach (var (entry, rule) in rules)
                    sb.AppendLine($"{QuoteKey(entry)} = {FormatRule(rule)}");
                foreach (string line in mode.UnknownToolLines)
                    sb.AppendLine(line);
            }
        }
        return sb.ToString().TrimEnd() + Environment.NewLine;
    }

    /// <summary>
    /// Replace only [authorization...] sections, preserving all other text.
    /// </summary>
    public static string Merge(string originalText, AuthorizationConfig config)
    {
        string generated = GenerateAuthorization(config);
        if (string.IsNullOrWhiteSpace(originalText))
            return generated;

        var lines = SplitLines(originalText);
        var kept = new List<string>();
        int insertAt = -1;
        bool skipping = false;
        foreach (string line in lines)
        {
            var header = HeaderRegex.Match(line);
            if (header.Success)
            {
                var parts = SplitSection(header.Groups[1].Value.Trim());
                skipping = parts.Count > 0 && Eq(parts[0], "authorization");
                if (skipping)
                {
                    if (insertAt < 0) insertAt = kept.Count;
                    continue;
                }
            }
            if (!skipping)
                kept.Add(line);
        }

        string newline = originalText.Contains("\r\n") ? "\r\n" : "\n";
        string generatedNormalized = generated.Replace("\r\n", "\n").Replace("\n", newline);
        if (insertAt < 0)
        {
            string body = string.Join(newline, kept).TrimEnd();
            return body + newline + newline + generatedNormalized;
        }
        var before = string.Join(newline, kept.Take(insertAt)).TrimEnd();
        var after = string.Join(newline, kept.Skip(insertAt)).TrimStart('\r', '\n');
        var result = new StringBuilder();
        if (before.Length > 0) result.Append(before).Append(newline).Append(newline);
        result.Append(generatedNormalized.TrimEnd());
        if (after.Length > 0) result.Append(newline).Append(newline).Append(after.TrimEnd());
        result.Append(newline);
        return result.ToString();
    }


    /// <summary>
    /// Parse [server] / [tools] / [control]. Known keys become editable
    /// settings; every other line in those sections (unknown keys and
    /// comments) is kept raw for write-back. The auth_key value is loaded
    /// exactly and never included in warnings or logs.
    /// </summary>
    public static ServerSettings ParseServer(string text, out List<string> warnings)
    {
        warnings = [];
        var settings = new ServerSettings();
        string? section = null;
        foreach (string rawLine in SplitLines(text))
        {
            string line = rawLine.Trim();
            var header = HeaderRegex.Match(rawLine);
            if (header.Success)
            {
                var parts = SplitSection(header.Groups[1].Value.Trim());
                section = parts.Count == 1 && Eq(parts[0], "server") ? "server"
                    : parts.Count == 1 && Eq(parts[0], "tools") ? "tools"
                    : parts.Count == 1 && Eq(parts[0], "control") ? "control"
                    : parts.Count == 1 && Eq(parts[0], "terminal") ? "terminal"
                    : null;
                continue;
            }
            if (section is null || line.Length == 0) continue;
            var unknown = section switch
            {
                "server" => settings.UnknownServerLines,
                "tools" => settings.UnknownToolsLines,
                "terminal" => settings.UnknownTerminalLines,
                _ => settings.UnknownControlLines,
            };
            if (line.StartsWith('#') || !TrySplitKeyValue(rawLine, out string key, out string valueText))
            {
                unknown.Add(line);
                continue;
            }
            key = UnquoteKey(key.Trim());
            string value = StripComment(valueText).Trim();
            try
            {
                switch (section, key)
                {
                    case ("server", "transport"): settings.Transport = ParseString(value); break;
                    case ("server", "host"): settings.Host = ParseString(value); break;
                    case ("server", "port"): settings.Port = ParseInt(value, "server.port"); break;
                    case ("server", "allow_background"): settings.AllowBackground = ParseBool(value, "server.allow_background"); break;
                    case ("server", "auth_key"):
                        string authKey = ParseString(value);
                        settings.AuthKey = authKey.Length == 0 ? null : authKey;
                        break;
                    case ("tools", "exclude"): settings.Exclude = ParseStringArray(value); break;
                    case ("control", "enabled"): settings.ControlEnabled = ParseBool(value, "control.enabled"); break;
                    case ("control", "policy"):
                        warnings.Add("control.policy is unsupported and will be removed on save; " +
                                     "authorization modes define per-tool permissions.");
                        break;
                    case ("terminal", "default_shell"):
                        settings.TerminalDefaultShell = ParseString(value);
                        break;
                    case ("terminal", "buffer_chars"):
                        settings.TerminalBufferChars = ParseInt(value, "terminal.buffer_chars");
                        break;
                    case ("terminal", "max_output_chars"):
                        settings.TerminalMaxOutputChars = ParseInt(value, "terminal.max_output_chars");
                        break;
                    case ("control", "idle_timeout_seconds"):
                        settings.IdleTimeoutSeconds = ParseDouble(value, "control.idle_timeout_seconds");
                        break;
                    case ("control", "auto_release_seconds"):
                        warnings.Add("control.auto_release_seconds is unsupported and will be " +
                                     "removed on save; desktop control ends when the outer " +
                                     "call ends.");
                        break;
                    default: unknown.Add(line); break;
                }
            }
            catch (FormatException ex)
            {
                // Never echo the raw line: it may be the auth_key line.
                warnings.Add($"[{section}] {key}: {ex.Message} The line is preserved as-is on save.");
                unknown.Add(line);
            }
        }
        settings.Normalize();
        return settings;
    }

    private static List<string> ParseStringArray(string value)
    {
        value = value.Trim();
        if (!value.StartsWith('[') || !value.EndsWith(']'))
            throw new FormatException("must be an array of strings.");
        string inner = value[1..^1].Trim();
        if (inner.Length == 0) return [];
        return SplitTopLevel(inner, ',')
            .Select(item => ParseString(item.Trim()))
            .Where(item => item.Length > 0)
            .ToList();
    }

    /// <summary>Generated [server] / [tools] / [control] section texts.</summary>
    public static Dictionary<string, string> GenerateServerSections(ServerSettings settings)
    {
        settings.Normalize();
        var server = new StringBuilder();
        server.AppendLine("[server]");
        server.AppendLine($"transport = {Quote(settings.Transport)}");
        server.AppendLine($"host = {Quote(settings.Host)}");
        server.AppendLine($"port = {settings.Port.ToString(CultureInfo.InvariantCulture)}");
        server.AppendLine($"allow_background = {(settings.AllowBackground ? "true" : "false")}");
        if (!string.IsNullOrEmpty(settings.AuthKey))
            server.AppendLine($"auth_key = {Quote(settings.AuthKey)}");
        foreach (string line in settings.UnknownServerLines)
            server.AppendLine(line);

        var tools = new StringBuilder();
        tools.AppendLine("[tools]");
        tools.AppendLine("exclude = [" +
            string.Join(", ", settings.Exclude.Select(Quote)) + "]");
        foreach (string line in settings.UnknownToolsLines)
            tools.AppendLine(line);

        var control = new StringBuilder();
        control.AppendLine("[control]");
        control.AppendLine($"enabled = {(settings.ControlEnabled ? "true" : "false")}");
        control.AppendLine($"idle_timeout_seconds = {FormatNumber(settings.IdleTimeoutSeconds)}");
        foreach (string line in settings.UnknownControlLines)
            control.AppendLine(line);

        var terminal = new StringBuilder();
        terminal.AppendLine("[terminal]");
        terminal.AppendLine($"default_shell = {Quote(settings.TerminalDefaultShell)}");
        terminal.AppendLine($"buffer_chars = {settings.TerminalBufferChars.ToString(CultureInfo.InvariantCulture)}");
        terminal.AppendLine($"max_output_chars = {settings.TerminalMaxOutputChars.ToString(CultureInfo.InvariantCulture)}");
        foreach (string line in settings.UnknownTerminalLines)
            terminal.AppendLine(line);

        return new Dictionary<string, string>
        {
            ["server"] = server.ToString().TrimEnd(),
            ["tools"] = tools.ToString().TrimEnd(),
            ["control"] = control.ToString().TrimEnd(),
            ["terminal"] = terminal.ToString().TrimEnd(),
        };
    }

    /// <summary>
    /// Replace [authorization...], [server], [tools], and [control] with the
    /// edited values, preserving every other section and line (including
    /// [security] and unknown sections) and the relative position of each
    /// replaced section. Sections that were absent are appended.
    /// </summary>
    public static string MergeAll(string originalText, AuthorizationConfig config,
        ServerSettings settings)
    {
        var blocks = GenerateServerSections(settings);
        blocks["authorization"] = GenerateAuthorization(config).TrimEnd();
        string newline = originalText.Contains("\r\n") ? "\r\n" : "\n";
        if (string.IsNullOrWhiteSpace(originalText))
            return string.Join(newline + newline,
                new[] { "server", "tools", "control", "terminal", "authorization" }
                    .Select(name => blocks[name].Replace("\r\n", "\n").Replace("\n", newline)))
                + newline;

        var kept = new List<string>();
        var inserted = new HashSet<string>();
        string? skipping = null;
        foreach (string line in SplitLines(originalText))
        {
            var header = HeaderRegex.Match(line);
            if (header.Success)
            {
                var parts = SplitSection(header.Groups[1].Value.Trim());
                string? name = parts.Count > 0 && Eq(parts[0], "authorization") ? "authorization"
                    : parts.Count == 1 && blocks.ContainsKey(parts[0].ToLowerInvariant())
                        ? parts[0].ToLowerInvariant()
                        : null;
                skipping = name;
                if (name is not null)
                {
                    if (inserted.Add(name))
                        kept.Add("\0" + name);
                    continue;
                }
            }
            if (skipping is null)
                kept.Add(line);
        }
        foreach (string name in new[] { "server", "tools", "control", "terminal", "authorization" })
            if (inserted.Add(name))
                kept.Add("\0" + name);

        var output = new List<string>();
        foreach (string line in kept)
        {
            if (line.StartsWith('\0'))
            {
                string block = blocks[line[1..]].Replace("\r\n", "\n").Replace("\n", newline);
                if (output.Count > 0 && output[^1].Trim().Length > 0)
                    output.Add("");
                output.AddRange(SplitLines(block));
                output.Add("");
            }
            else
            {
                output.Add(line);
            }
        }
        return string.Join(newline, output).TrimEnd() + newline;
    }

    public static string SaveAtomic(string path, string content)
    {
        string fullPath = Path.GetFullPath(path);
        string directory = Path.GetDirectoryName(fullPath) ?? ".";
        Directory.CreateDirectory(directory);
        string temp = Path.Combine(directory,
            $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        string backup = "";
        try
        {
            File.WriteAllText(temp, content, new UTF8Encoding(false));
            if (File.Exists(fullPath))
            {
                backup = fullPath + "." + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".bak";
                if (File.Exists(backup))
                    backup = fullPath + "." + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture) + ".bak";
                File.Replace(temp, fullPath, backup, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(temp, fullPath);
            }
            return backup;
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); } catch { /* best effort */ }
            }
        }
    }

    private static int EntryOrder(string entry)
    {
        int index = Array.FindIndex(KnownEntries.All,
            e => string.Equals(e, entry, StringComparison.OrdinalIgnoreCase));
        return index < 0 ? int.MaxValue : index;
    }

    private static ModeConfig GetOrAddMode(AuthorizationConfig config, string name)
    {
        var mode = config.FindMode(name);
        if (mode is null)
        {
            mode = new ModeConfig { Name = name };
            config.Modes.Add(mode);
        }
        return mode;
    }

    private static RuleConfig ParseRule(string value, List<string> warnings, string modeName, string entry)
    {
        if (string.Equals(entry, "ControlStatus", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(entry, "Batch", StringComparison.OrdinalIgnoreCase))
        {
            // Both are always allowed in the core (Batch is a container;
            // each sub-call is authorized separately) and the server
            // rejects a rule for either, so drop it on load.
            warnings.Add($"Mode '{modeName}', {entry}: always allowed; its rule will be removed on save.");
            return new RuleConfig();
        }
        value = value.Trim();
        if (value.StartsWith('{') && value.EndsWith('}'))
        {
            var rule = new RuleConfig();
            var dropped = new List<string>();
            foreach (string part in SplitTopLevel(value[1..^1], ','))
            {
                if (!TrySplitKeyValue(part, out string k, out string v)) continue;
                k = UnquoteKey(k.Trim());
                v = StripComment(v).Trim();
                switch (k)
                {
                    case "action": rule.Action = StripControl(ParseString(v), warnings, modeName, entry); break;
                    case "delay_seconds": rule.DelaySeconds = ParseDouble(v, k); break;
                    case "approval_timeout_seconds": rule.ApprovalTimeoutSeconds = ParseDouble(v, k); break;
                    case "on_timeout": rule.OnTimeout = ParseString(v); break;
                    default: dropped.Add(k); break;
                }
            }
            if (dropped.Count > 0)
                warnings.Add($"Mode '{modeName}', {entry}: inline rule keys ({string.Join(", ", dropped)}) " +
                    "are unsupported and will be removed on save.");
            return rule;
        }
        return new RuleConfig { Action = StripControl(ParseString(value), warnings, modeName, entry) };
    }

    private static string? StripControl(string? action, List<string> warnings, string modeName, string entry)
    {
        // +control is kept for GUI tools; elsewhere (including the App
        // leaf rule) it is stripped with a warning.
        if (action is not ("allow+control" or "ask+control") || KnownEntries.CanUseControl(entry))
            return action;
        string stripped = action[..^"+control".Length];
        warnings.Add($"Mode '{modeName}', {entry}: +control is only for GUI tools; " +
            $"stripped to '{stripped}'.");
        return stripped;
    }

    private static string FormatRule(RuleConfig rule)
    {
        if (!rule.HasOverrides)
            return Quote(rule.Action ?? "deny");
        var parts = new List<string>();
        if (rule.Action is not null)
            parts.Add($"action = {Quote(rule.Action)}");
        if (rule.DelaySeconds is not null)
            parts.Add($"delay_seconds = {FormatNumber(rule.DelaySeconds.Value)}");
        if (rule.ApprovalTimeoutSeconds is not null)
            parts.Add($"approval_timeout_seconds = {FormatNumber(rule.ApprovalTimeoutSeconds.Value)}");
        if (rule.OnTimeout is not null)
            parts.Add($"on_timeout = {Quote(rule.OnTimeout)}");
        return "{ " + string.Join(", ", parts) + " }";
    }

    private static List<string> SplitSection(string section)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        bool inQuote = false;
        char quote = '\0';
        for (int i = 0; i < section.Length; i++)
        {
            char c = section[i];
            if (inQuote)
            {
                if (c == '\\' && quote == '"' && i + 1 < section.Length)
                {
                    current.Append(section[++i]);
                }
                else if (c == quote) inQuote = false;
                else current.Append(c);
            }
            else if (c == '"' || c == '\'')
            {
                inQuote = true;
                quote = c;
            }
            else if (c == '.')
            {
                parts.Add(current.ToString().Trim());
                current.Clear();
            }
            else current.Append(c);
        }
        parts.Add(current.ToString().Trim());
        return parts;
    }

    private static bool TrySplitKeyValue(string text, out string key, out string value)
    {
        key = "";
        value = "";
        bool inQuote = false;
        char quote = '\0';
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (inQuote)
            {
                if (c == '\\' && quote == '"') i++;
                else if (c == quote) inQuote = false;
            }
            else if (c == '"' || c == '\'')
            {
                inQuote = true;
                quote = c;
            }
            else if (c == '=')
            {
                key = text[..i];
                value = text[(i + 1)..];
                return key.Trim().Length > 0;
            }
        }
        return false;
    }

    private static IEnumerable<string> SplitTopLevel(string text, char separator)
    {
        var current = new StringBuilder();
        bool inQuote = false;
        char quote = '\0';
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (inQuote)
            {
                current.Append(c);
                if (c == '\\' && quote == '"' && i + 1 < text.Length)
                    current.Append(text[++i]);
                else if (c == quote) inQuote = false;
            }
            else if (c == '"' || c == '\'')
            {
                inQuote = true;
                quote = c;
                current.Append(c);
            }
            else if (c == separator)
            {
                yield return current.ToString();
                current.Clear();
            }
            else current.Append(c);
        }
        if (current.Length > 0)
            yield return current.ToString();
    }

    private static string StripComment(string value)
    {
        bool inQuote = false;
        char quote = '\0';
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (inQuote)
            {
                if (c == '\\' && quote == '"') i++;
                else if (c == quote) inQuote = false;
            }
            else if (c == '"' || c == '\'')
            {
                inQuote = true;
                quote = c;
            }
            else if (c == '#')
            {
                return value[..i];
            }
        }
        return value;
    }

    private static List<string> SplitLines(string text) =>
        text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').ToList();

    private static bool Eq(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static string? NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static bool ParseBool(string value, string key) =>
        bool.TryParse(value.Trim(), out bool result)
            ? result
            : throw new FormatException($"{key} must be true or false, got '{value}'.");

    private static int ParseInt(string value, string key) =>
        int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int result)
            ? result
            : throw new FormatException($"{key} must be an integer, got '{value}'.");

    private static double ParseDouble(string value, string key) =>
        double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double result)
            ? result
            : throw new FormatException($"{key} must be a number, got '{value}'.");

    private static string ParseString(string value)
    {
        value = value.Trim();
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
        {
            var sb = new StringBuilder();
            for (int i = 1; i < value.Length - 1; i++)
            {
                if (value[i] == '\\' && i + 1 < value.Length - 1)
                {
                    char next = value[++i];
                    sb.Append(next switch
                    {
                        'n' => '\n', 'r' => '\r', 't' => '\t', '"' => '"', '\\' => '\\', _ => next,
                    });
                }
                else sb.Append(value[i]);
            }
            return sb.ToString();
        }
        if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'')
            return value[1..^1];
        return value;
    }

    private static string UnquoteKey(string key) => ParseString(key.Trim());

    private static string Quote(string value) =>
        "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"")
            .Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t") + "\"";

    private static string QuoteKey(string key) =>
        Regex.IsMatch(key, "^[A-Za-z0-9_-]+$") ? key : Quote(key);

    private static string FormatNumber(double value) =>
        value.ToString("0.###", CultureInfo.InvariantCulture);
}

internal static class SelfTest
{
    public static void Run(string outputPath)
    {
        // Delay/timeout editing accepts only unsigned decimal text while
        // typing (blank = inherit); float values remain supported.
        foreach (string text in new[] { "", ".", "0", "1.", ".5", "12.5" })
            if (!DecimalSecondsInput.IsValidPartial(text))
                throw new InvalidOperationException($"Decimal input '{text}' should be accepted while typing.");
        foreach (string text in new[] { "-1", "+1", "1e3", "1a", "1.2.3", "1,5", " 1" })
            if (DecimalSecondsInput.IsValidPartial(text))
                throw new InvalidOperationException($"Decimal input '{text}' should be rejected while typing.");
        if (!DecimalSecondsInput.TryParseOptional("", out double? blank) || blank is not null ||
            !DecimalSecondsInput.TryParseOptional(".5", out double? half) || half != 0.5 ||
            !DecimalSecondsInput.TryParseOptional("12.5", out double? timeout) || timeout != 12.5 ||
            DecimalSecondsInput.TryParseOptional(".", out _) ||
            DecimalSecondsInput.TryParseOptional("-1", out _) ||
            DecimalSecondsInput.TryParseOptional("1e3", out _))
            throw new InvalidOperationException("Decimal seconds parsing changed unexpectedly.");

        // Safe Default preset resolves exactly as documented.
        var presetConfig = new AuthorizationConfig { ActiveMode = DefaultPreset.ModeName };
        presetConfig.Modes.Add(DefaultPreset.CreateMode());
        var expectedPreset = new Dictionary<string, string>
        {
            ["App.launch"] = "allow",
            ["App.launch_executable"] = "allow",
            ["App.resize"] = "allow+control", ["App.switch"] = "allow+control",
            ["Click"] = "allow+control", ["Type"] = "allow+control",
            ["Scroll"] = "allow+control", ["Move"] = "allow+control",
            ["Shortcut"] = "allow+control", ["MultiSelect"] = "allow+control",
            ["MultiEdit"] = "allow+control",
            ["Snapshot"] = "allow", ["Screenshot"] = "allow", ["Scrape"] = "allow",
            ["DisplayInventory"] = "allow", ["Wait"] = "allow", ["WaitFor"] = "allow",
            ["FileSystem.read"] = "allow", ["FileSystem.list"] = "allow",
            ["FileSystem.search"] = "allow", ["FileSystem.info"] = "allow",
            ["FileSystem.write"] = "ask", ["FileSystem.copy"] = "ask",
            ["FileSystem.move"] = "ask", ["FileSystem.delete"] = "ask",
            ["PowerShell"] = "ask", ["Process.list"] = "allow", ["Process.kill"] = "ask",
            ["Registry.get"] = "deny", ["Registry.set"] = "deny",
            ["Registry.delete"] = "deny", ["Registry.list"] = "deny",
            ["Clipboard.get"] = "allow", ["Clipboard.set"] = "ask",
            ["Notification"] = "allow",
        };
        foreach (var (entry, permission) in expectedPreset)
            if (Policy.Resolve(presetConfig, DefaultPreset.ModeName, entry).Permission != permission)
                throw new InvalidOperationException($"Default preset {entry} should resolve to {permission}.");
        if (Policy.Validate(presetConfig).Count != 0)
            throw new InvalidOperationException("Default preset should validate cleanly.");
        // Leaf rules only: no parent entries in the preset, and every
        // modal leaf is explicit.
        var presetMode = presetConfig.FindMode(DefaultPreset.ModeName)!;
        foreach (string parent in KnownEntries.ParentToolModes.Keys)
            if (presetMode.Tools.ContainsKey(parent) ||
                KnownEntries.All.Contains(parent))
                throw new InvalidOperationException(
                    $"Parent entry {parent} must not be a preset rule or grid row.");
        foreach (string leaf in new[]
                 {
                     "App.launch", "App.launch_executable",
                     "FileSystem.write", "FileSystem.copy",
                     "FileSystem.move", "FileSystem.delete",
                     "Process.kill",
                     "Registry.get", "Registry.set", "Registry.delete", "Registry.list",
                     "Clipboard.set",
                 })
            if (!presetMode.Tools.ContainsKey(leaf))
                throw new InvalidOperationException(
                    $"Default preset {leaf} should be an explicit leaf rule.");
        // Command execution rows are explicit leaf rules: terminal
        // session open/run first, then one-shot PowerShell. No grid
        // row or preset rule may carry a removed Terminal mode name.
        string[] commandRows = KnownEntries.Groups
            .Single(g => g.Name == "Command execution").Entries;
        if (!commandRows.SequenceEqual(
                ["Terminal.open", "Terminal.run", "PowerShell"]) ||
            KnownEntries.LegacyRuleKeys.Keys.Any(legacyKey =>
                presetMode.Tools.ContainsKey(legacyKey) ||
                KnownEntries.All.Contains(legacyKey)))
            throw new InvalidOperationException(
                "Command execution must be explicit Terminal.open/run " +
                "and PowerShell rows with no legacy Terminal modes.");
        if (!KnownEntries.IsKnownEntry("PowerShell") ||
            KnownEntries.GroupName("PowerShell") != "Command execution" ||
            KnownEntries.IsKnownEntry("NoSuchTool"))
            throw new InvalidOperationException(
                "Known entries must resolve to their group.");
        // Development shows terminal run as explicitly allowed.
        var developmentMode = AuthorizationConfig.CreateNew()
            .FindMode(AuthorizationConfig.DevelopmentModeName)!;
        if (developmentMode.Tools.GetValueOrDefault("Terminal.open")?.Action != "allow" ||
            developmentMode.Tools.GetValueOrDefault("Terminal.run")?.Action != "allow" ||
            developmentMode.Tools.GetValueOrDefault("PowerShell")?.Action != "allow")
            throw new InvalidOperationException(
                "Development must explicitly allow Terminal.open/run " +
                "and PowerShell.");
        string[] groupNames = KnownEntries.Groups.Select(g => g.Name).ToArray();
        foreach (string expected in new[]
                 {
                     "GUI control \u2014 App", "App launch", "Command execution",
                     "System \u2014 Terminal session", "System \u2014 Process",
                     "System \u2014 Registry", "System \u2014 Clipboard",
                 })
            if (!groupNames.Contains(expected))
                throw new InvalidOperationException($"Missing tool group {expected}.");
        var legacy = TomlConfig.Parse(
            "[authorization]\nactive_mode = \"Default\"\n" +
            "[authorization.modes.Default.tools]\n" +
            "\"Terminal.start\" = \"allow\"\n\"Terminal.send\" = \"deny\"\n" +
            "\"Terminal.read\" = \"allow\"\n\"Terminal.status\" = \"ask\"\n" +
            "\"Terminal.wait\" = \"deny\"\n\"Terminal.result\" = \"ask\"\n",
            out var legacyWarnings);
        var legacyMode = legacy.FindMode(DefaultPreset.ModeName)!;
        if (legacyMode.Tools.GetValueOrDefault("Terminal.open")?.Action != "allow" ||
            legacyMode.Tools.GetValueOrDefault("Terminal.run")?.Action != "deny" ||
            legacyMode.Tools.GetValueOrDefault("Terminal.list")?.Action != "ask" ||
            // Explicit Terminal.result wins over migrated read/wait.
            legacyMode.Tools.GetValueOrDefault("Terminal.result")?.Action != "ask" ||
            KnownEntries.LegacyRuleKeys.Keys.Any(
                legacyKey => legacyMode.Tools.ContainsKey(legacyKey)) ||
            !legacyWarnings.Any(w => w.Contains("Terminal.read")))
            throw new InvalidOperationException(
                "Legacy Terminal modes must migrate to current leaf rules.");
        var explicitRead = Policy.Resolve(
            presetConfig, DefaultPreset.ModeName, "FileSystem.read");
        if (explicitRead.Source != "Default: FileSystem.read")
            throw new InvalidOperationException(
                $"Leaf rule source is unclear: {explicitRead}");

        // Default is mandatory: new configs include it plus an active
        // Development mode, loading a config without either adds it with a
        // warning without changing the existing active mode, generation
        // always writes Default, and Default cannot be renamed or deleted.
        var fresh = AuthorizationConfig.CreateNew();
        var freshDevelopment = fresh.FindMode(AuthorizationConfig.DevelopmentModeName);
        if (fresh.ActiveMode != AuthorizationConfig.DevelopmentModeName ||
            fresh.Modes.Count != 2 ||
            fresh.FindMode(DefaultPreset.ModeName) is null ||
            freshDevelopment is null ||
            freshDevelopment.Extends != DefaultPreset.ModeName ||
            freshDevelopment.Tools.Count != 11 ||
            freshDevelopment.Tools.ContainsKey("FileSystem") ||
            KnownEntries.LeafEntries("FileSystem").Any(entry =>
                !freshDevelopment.Tools.TryGetValue(entry, out var rule) ||
                rule.Action != "allow") ||
            fresh.FindMode("base") is not null ||
            fresh.FindMode("daily") is not null ||
            Policy.Validate(fresh).Count != 0)
            throw new InvalidOperationException(
                "New config must contain Default plus active Development extending it.");
        // Default preset is unchanged in a new config; Development only
        // relaxes FileSystem and command execution (terminal allowed).
        foreach (var (entry, permission) in new Dictionary<string, string>
                 {
                     ["FileSystem.write"] = "ask",
                     ["FileSystem.delete"] = "ask", ["FileSystem.read"] = "allow",
                 })
            if (Policy.Resolve(fresh, DefaultPreset.ModeName, entry).Permission != permission)
                throw new InvalidOperationException(
                    $"New config Default {entry} should stay {permission}.");
        foreach (string entry in new[]
                 {
                     "FileSystem.read", "FileSystem.write",
                     "FileSystem.copy", "FileSystem.move", "FileSystem.delete",
                     "FileSystem.list", "FileSystem.search", "FileSystem.info",
                 })
            if (Policy.Resolve(fresh, AuthorizationConfig.DevelopmentModeName, entry)
                    .Permission != "allow")
                throw new InvalidOperationException(
                    $"Development {entry} should resolve to allow.");
        if (Policy.Resolve(fresh, AuthorizationConfig.DevelopmentModeName, "PowerShell")
                .Permission != "allow" ||
            Policy.Resolve(fresh, AuthorizationConfig.DevelopmentModeName, "Registry.get")
                .Permission != "deny")
            throw new InvalidOperationException(
                "Development must allow command execution (terminal) by default " +
                "and inherit the rest from Default.");
        // Loading an existing config adds Development when missing, but
        // does not make it active.
        var loadedNoAuth = TomlConfig.Parse("[server]\nport = 8000\n", out _);
        var loadedDevelopment = loadedNoAuth.FindMode(AuthorizationConfig.DevelopmentModeName);
        if (loadedDevelopment is null ||
            loadedDevelopment.Extends != DefaultPreset.ModeName ||
            loadedDevelopment.Tools.Count != 11 ||
            loadedDevelopment.Tools.ContainsKey("FileSystem") ||
            KnownEntries.LeafEntries("FileSystem").Any(entry =>
                !loadedDevelopment.Tools.TryGetValue(entry, out var rule) ||
                rule.Action != "allow") ||
            loadedNoAuth.ActiveMode != DefaultPreset.ModeName)
            throw new InvalidOperationException(
                "Loading an existing config must add Development without activating it.");
        var missingDefault = TomlConfig.Parse("""
            [authorization]
            active_mode = "daily"

            [authorization.modes.daily.tools]
            PowerShell = "ask"
            """, out var missingWarnings);
        if (missingDefault.FindMode(DefaultPreset.ModeName) is null ||
            missingDefault.FindMode(AuthorizationConfig.DevelopmentModeName) is null ||
            missingDefault.FindMode("daily") is null ||
            missingDefault.ActiveMode != "daily" ||
            !missingWarnings.Any(w => w.Contains("Default mode was missing")) ||
            !missingWarnings.Any(w => w.Contains("Development mode was missing")) ||
            Policy.Resolve(missingDefault, DefaultPreset.ModeName, "Registry.get").Permission != "deny" ||
            !TomlConfig.GenerateAuthorization(missingDefault)
                .Contains("[authorization.modes.Default]"))
            throw new InvalidOperationException("Loading without Default must add and generate the safe preset.");
        var noModes = TomlConfig.Parse("[authorization]\n", out var noModeWarnings);
        if (noModes.ActiveMode != DefaultPreset.ModeName ||
            noModes.FindMode(DefaultPreset.ModeName) is null ||
            noModes.FindMode(AuthorizationConfig.DevelopmentModeName) is null ||
            !noModeWarnings.Any(w => w.Contains("safe Default mode was created")) ||
            !noModeWarnings.Any(w => w.Contains("Development mode was missing")))
            throw new InvalidOperationException(
                "Loading with no modes must create Default and Development.");
        // An existing Development mode is preserved exactly, including a
        // custom extends target and rules, and remains non-active.
        var existingDevelopment = TomlConfig.Parse("""
            [authorization]
            active_mode = "daily"

            [authorization.modes.Default.tools]
            PowerShell = "ask"

            [authorization.modes.daily]
            extends = "Default"

            [authorization.modes.Development]
            extends = "daily"

            [authorization.modes.Development.tools]
            FileSystem = "deny"
            PowerShell = "allow"
            """, out var existingDevelopmentWarnings);
        var preservedDevelopment =
            existingDevelopment.FindMode(AuthorizationConfig.DevelopmentModeName);
        if (preservedDevelopment is null ||
            preservedDevelopment.Extends != "daily" ||
            preservedDevelopment.Tools.Count != 9 ||
            preservedDevelopment.Tools.ContainsKey("FileSystem") ||
            preservedDevelopment.Tools["FileSystem.delete"].Action != "deny" ||
            preservedDevelopment.Tools["PowerShell"].Action != "allow" ||
            existingDevelopment.ActiveMode != "daily" ||
            existingDevelopmentWarnings.Any(w => w.Contains("Development mode was missing")))
            throw new InvalidOperationException(
                "Loading must preserve an existing Development mode and active mode.");
        var guardConfig = AuthorizationConfig.CreateDefault();
        var defaultMode = guardConfig.FindMode(DefaultPreset.ModeName)!;
        var dailyMode = new ModeConfig
        {
            Name = "daily",
            Extends = DefaultPreset.ModeName,
        };
        dailyMode.Tools["PowerShell"] = new RuleConfig { Action = "allow" };
        guardConfig.Modes.Add(dailyMode);
        guardConfig.ActiveMode = dailyMode.Name;
        defaultMode.Tools["PowerShell"].Action = "allow";
        if (!guardConfig.ResetModeToDefaultPreset(dailyMode.Name) ||
            guardConfig.ResetModeToDefaultPreset("missing"))
            throw new InvalidOperationException("Set as default must reset an existing selected mode only.");
        dailyMode = guardConfig.FindMode("daily")!;
        if (dailyMode.Extends is not null ||
            Policy.Resolve(guardConfig, "daily", "PowerShell").Permission != "ask" ||
            Policy.Resolve(guardConfig, "daily", "Registry.get").Permission != "deny" ||
            guardConfig.ActiveMode != "daily" ||
            defaultMode.Tools["PowerShell"].Action != "allow")
            throw new InvalidOperationException(
                "Set as default must apply preset values to the selected mode without changing Default or active mode.");
        if (guardConfig.TryRenameMode(defaultMode, "renamed", out _) ||
            defaultMode.Name != DefaultPreset.ModeName ||
            guardConfig.TryDeleteMode(defaultMode, out _) ||
            guardConfig.FindMode(DefaultPreset.ModeName) is null)
            throw new InvalidOperationException("Default mode must not be renameable or deletable.");
        if (!guardConfig.TryRenameMode(dailyMode, "work", out _) ||
            guardConfig.ActiveMode != "work" ||
            !guardConfig.TryDeleteMode(dailyMode, out _) ||
            guardConfig.FindMode("work") is not null ||
            guardConfig.FindMode(DefaultPreset.ModeName) is null)
            throw new InvalidOperationException("Non-Default modes should remain renameable and deletable.");
        var generatedWithoutDefault = new AuthorizationConfig { ActiveMode = "only" };
        generatedWithoutDefault.Modes.Add(new ModeConfig { Name = "only" });
        if (!TomlConfig.GenerateAuthorization(generatedWithoutDefault)
                .Contains("[authorization.modes.Default]"))
            throw new InvalidOperationException("Generation must always write Default.");

        // Last config path is remembered per user under %APPDATA%; startup
        // prefers it when it exists and otherwise falls back.
        string settingsDir = Path.Combine(Path.GetTempPath(),
            "WindowsMcpConfigGui-selftest-" + Guid.NewGuid().ToString("N"));
        try
        {
            string settingsPath = Path.Combine(settingsDir, "settings.txt");
            string remembered = Path.Combine(settingsDir, "remembered.toml");
            string fallback = Path.Combine(settingsDir, "fallback.toml");
            if (!AppSettings.TrySaveLastConfigPath(settingsPath, remembered) ||
                AppSettings.LoadLastConfigPath(settingsPath) != remembered)
                throw new InvalidOperationException("Last config path settings round-trip failed.");
            if (AppSettings.ChooseStartupConfigPath(remembered, fallback, p => p == remembered) != remembered ||
                AppSettings.ChooseStartupConfigPath(remembered, fallback, p => p == fallback) != fallback ||
                AppSettings.ChooseStartupConfigPath(null, fallback, _ => false) != fallback ||
                AppSettings.ChooseStartupConfigPath(remembered, fallback, _ => false) != remembered)
                throw new InvalidOperationException("Startup config path choice is wrong.");
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (!AppSettings.DefaultSettingsPath().StartsWith(appData, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Settings path must be under %APPDATA%.");
        }
        finally
        {
            try { Directory.Delete(settingsDir, recursive: true); } catch { /* best effort */ }
        }

        // Grouped model: every known entry belongs to exactly one group,
        // and GUI control entries are exactly the ones that may carry
        // +control.
        if (!KnownEntries.Groups.Select(g => g.Name).SequenceEqual(
                new[]
                {
                    "GUI control \u2014 App", "GUI control", "App launch",
                    "Observation", "Files",
                    "Binary files", "HashId", "Command execution",
                    "System \u2014 Terminal session",
                    "System \u2014 Process", "System \u2014 Registry",
                    "System \u2014 Clipboard", "System \u2014 Other",
                }))
            throw new InvalidOperationException("Tool groups changed unexpectedly.");
        if (KnownEntries.All.Length != KnownEntries.All.Distinct(StringComparer.OrdinalIgnoreCase).Count())
            throw new InvalidOperationException("A tool entry appears in more than one group.");
        foreach (string entry in new[]
                 {
                     "Click", "Type", "Scroll", "Move", "Shortcut", "MultiSelect", "MultiEdit",
                     "App.resize", "App.switch",
                 })
            if (!KnownEntries.CanUseControl(entry))
                throw new InvalidOperationException($"{entry} should be a GUI control entry.");
        foreach (string entry in new[] { "App", "App.launch", "App.launch_executable", "PowerShell", "FileSystem.delete", "Clipboard.set", "Snapshot" })
            if (KnownEntries.CanUseControl(entry))
                throw new InvalidOperationException($"{entry} should not be a GUI control entry.");
        if (!KnownEntries.Groups.Single(g => g.Name == "App launch").Entries
                .SequenceEqual(new[] { "App.launch", "App.launch_executable" }) ||
            !KnownEntries.Groups.Single(g => g.Name == "GUI control \u2014 App").Entries
                .SequenceEqual(new[] { "App.resize", "App.switch" }))
            throw new InvalidOperationException(
                "App.launch/App.launch_executable must stay out of the GUI control groups.");
        // Toggle buttons restyle on every Checked flip, not only at
        // theme time: Allow starts unchecked and Enabled checked, and
        // both must swap BackColor/hover colors with the state.
        foreach (bool startChecked in new[] { false, true })
        {
            var toggle = new CheckBox
            {
                Text = "Allow", Appearance = Appearance.Button,
                Checked = startChecked,
            };
            using var host = new Panel();
            host.Controls.Add(toggle);
            MainForm.ApplyDarkTheme(host);
            toggle.Checked = !startChecked;
            var expectedHover = toggle.Checked
                ? Color.FromArgb(88, 132, 214) : Color.FromArgb(54, 61, 76);
            var expectedBack = toggle.Checked
                ? Color.FromArgb(72, 116, 196) : Color.FromArgb(43, 49, 62);
            if (toggle.UseVisualStyleBackColor ||
                toggle.FlatAppearance.MouseOverBackColor != expectedHover ||
                toggle.BackColor != expectedBack)
                throw new InvalidOperationException(
                    $"Toggle hover/back color did not follow Checked={toggle.Checked}.");
        }
        if (KnownEntries.Canonical("Files download") != "FileSystem.read" ||
            KnownEntries.Canonical("Files upload") != "FileSystem.write" ||
            KnownEntries.Canonical(
                "HashId write (update/define/substitute/assign/convert)") !=
                "FileSystem.write" ||
            KnownEntries.All.Contains("Files download") ||
            KnownEntries.All.Contains("Files upload"))
            throw new InvalidOperationException("Binary files aliases must map to FileSystem rules only.");

        string original = """
            # keep this comment
            [server]
            host = "127.0.0.1"

            [authorization]
            enabled = true
            active_mode = "daily"

            [authorization.modes.base]
            desktop_policy = "balanced"
            default = "allow+control"
            delay_seconds = 9
            approval_timeout_seconds = 9
            on_timeout = "allow"

            [authorization.modes.base.tools]
            Click = "ask+control"
            App = "ask+control"
            PowerShell = { action = "ask+control", delay_seconds = 1.25, approval_timeout_seconds = 12.5, on_timeout = "allow" }
            FileSystem = { delay_seconds = 0.5 }
            "FileSystem.delete" = "deny"
            ControlStatus = "deny"
            Batch = "deny"

            [control]
            policy = "relaxed"
            """;

        var config = TomlConfig.Parse(original, out var warnings);
        foreach (string needle in new[]
                 {
                     "authorization.enabled is unsupported", "desktop_policy is unsupported",
                     "default is unsupported", "delay_seconds is unsupported",
                     "+control is only for GUI tools", "ControlStatus: always allowed",
                     "Batch: always allowed",
                     "Default mode was missing",
                 })
            if (!warnings.Any(w => w.Contains(needle)))
                throw new InvalidOperationException($"Expected a warning containing '{needle}': " +
                    string.Join("; ", warnings));
        var baseMode = config.FindMode("base")
            ?? throw new InvalidOperationException("base mode missing after parse.");
        // +control is kept for GUI tools and stripped elsewhere; per-tool
        // float delay/timeout and on-timeout are kept.
        var shellRule = baseMode.Tools["PowerShell"];
        if (baseMode.Tools["Click"].Action != "ask+control" ||
            baseMode.Tools.ContainsKey("App") ||
            baseMode.Tools["App.launch"].Action != "ask" ||
            baseMode.Tools["App.resize"].Action != "ask" ||
            shellRule.Action != "ask" || shellRule.DelaySeconds != 1.25 ||
            shellRule.ApprovalTimeoutSeconds != 12.5 || shellRule.OnTimeout != "allow")
            throw new InvalidOperationException("Legacy +control conversion or per-tool timing parse wrong.");

        // daily extends base and explicitly allows every FileSystem leaf;
        // the same leaf in the child mode wins over base. Its PowerShell
        // delay override must not replace base's action/timeout: fields
        // resolve independently through extends.
        var daily = new ModeConfig { Name = "daily", Extends = "base" };
        foreach (string entry in KnownEntries.LeafEntries("FileSystem"))
            daily.Tools[entry] = new RuleConfig { Action = "allow" };
        daily.Tools["PowerShell"] = new RuleConfig { DelaySeconds = 2.5 };
        config.Modes.Add(daily);
        config.Modes.Add(new ModeConfig { Name = "plain" });
        var errors = Policy.Validate(config);
        if (errors.Count > 0)
            throw new InvalidOperationException("Validation failed: " + string.Join("; ", errors));

        var delete = Policy.Resolve(config, "daily", "FileSystem.delete");
        if (delete.Permission != "allow" || delete.Source != "daily: FileSystem.delete" ||
            delete.DelaySeconds != 0.5)
            throw new InvalidOperationException($"FileSystem.delete resolved incorrectly: {delete}");
        var shell = Policy.Resolve(config, "daily", "PowerShell");
        if (shell.Permission != "ask" || shell.DelaySeconds != 2.5 ||
            shell.ApprovalTimeoutSeconds != 12.5 || shell.OnTimeout != "allow" ||
            shell.Source != "base: PowerShell")
            throw new InvalidOperationException($"PowerShell resolved incorrectly: {shell}");
        // Blank timing placeholders show the inherited value, not the
        // built-in: daily PowerShell timeout comes from base (12.5),
        // FileSystem.delete delay from base (0.5); plain falls back 0/20.
        if (Policy.TimingPlaceholder(config, "daily", "PowerShell", delay: false) != "12.5" ||
            Policy.TimingPlaceholder(config, "daily", "FileSystem.delete", delay: true) != "0.5" ||
            Policy.TimingPlaceholder(config, "plain", "PowerShell", delay: true) != "0" ||
            Policy.TimingPlaceholder(config, "plain", "PowerShell", delay: false) != "20")
            throw new InvalidOperationException("Timing placeholder does not show inherited value.");
        var click = Policy.Resolve(config, "daily", "Click");
        if (click.Permission != "ask+control")
            throw new InvalidOperationException($"Click final wrong: {click}");
        // No mode default: an entry with no rule anywhere is denied, with
        // built-in timing 0/20/deny. ControlStatus is always allowed.
        var noRule = Policy.Resolve(config, "plain", "PowerShell");
        var status = Policy.Resolve(config, "plain", "ControlStatus");
        if (Policy.BuiltInDelaySeconds != 0 || Policy.BuiltInApprovalTimeoutSeconds != 20)
            throw new InvalidOperationException("built-in delay/timeout defaults changed");
        if (noRule.Permission != "deny" || noRule.DelaySeconds != 0 ||
            noRule.ApprovalTimeoutSeconds != 20 || noRule.OnTimeout != "deny" ||
            status.Permission != "allow")
            throw new InvalidOperationException(
                $"No-rule/ControlStatus resolution wrong: {noRule} / {status}");

        // Pending active behavior: merely selecting/editing another mode
        // does not change active_mode; only Set as active does.
        string mergedBeforeSetActive = TomlConfig.Merge(original, config);
        if (config.ActiveMode != "daily" ||
            !mergedBeforeSetActive.Contains("active_mode = \"daily\""))
            throw new InvalidOperationException("Selecting another mode changed pending active_mode.");
        config.SetPendingActiveMode("plain");
        string merged = TomlConfig.Merge(original, config);
        if (!merged.Contains("active_mode = \"plain\""))
            throw new InvalidOperationException("Saved active_mode is not the pending active mode.");
        if (merged.Contains("Files download") || merged.Contains("Files upload"))
            throw new InvalidOperationException("Binary files aliases must not create TOML keys.");
        if (!merged.Contains("# keep this comment") ||
            !merged.Contains("[server]") ||
            !merged.Contains("[control]") ||
            !merged.Contains("[authorization.modes.Default]"))
            throw new InvalidOperationException("Non-authorization sections were not preserved.");
        foreach (string banned in new[]
                 {
                     "enabled =", "desktop_policy", "require_desktop_control",
                     "default =", "ControlStatus =", "Batch =",
                 })
            if (merged.Contains(banned))
                throw new InvalidOperationException($"Generated TOML must not contain '{banned}':\n" + merged);
        // Inline tables only when overrides exist; plain rules stay strings.
        if (!merged.Contains("Click = \"ask+control\"") ||
            !merged.Contains("PowerShell = { action = \"ask\", delay_seconds = 1.25, " +
                              "approval_timeout_seconds = 12.5, on_timeout = \"allow\" }") ||
            merged.Contains("FileSystem =") ||
            !merged.Contains("\"FileSystem.delete\" = { action = \"deny\", delay_seconds = 0.5 }") ||
            !merged.Contains("PowerShell = { delay_seconds = 2.5 }"))
            throw new InvalidOperationException("Per-tool inline/string rule generation wrong:\n" + merged);


        // Server settings: dummy auth key round-trips exactly, unknown keys
        // in [server]/[tools]/[control] and unknown sections survive, and
        // saving authorization does not drop server settings (or vice versa).
        string serverOriginal = """
            [server]
            transport = "streamable-http"
            host = "0.0.0.0"
            allow_background = true
            auth_key = "dummy-auth-key-123"
            language = "ko"
            allow_insecure_remote = true

            [security]
            ip_allowlist = ["127.0.0.1"]

            [tools]
            exclude = ["Registry", "Process"]

            [terminal]
            default_shell = "powershell"
            buffer_chars = 200000
            max_output_chars = 100000
            future_terminal_key = true

            [control]
            policy = "balanced"
            idle_timeout_seconds = 0.1
            consent_countdown_seconds = 0

            [authorization]
            active_mode = "Default"

            [authorization.modes.Default.tools]
            PowerShell = "ask"
            """;
        var server = TomlConfig.ParseServer(serverOriginal, out var serverWarnings);
        if (!serverWarnings.Any(w => w.Contains("control.policy is unsupported")) ||
            server.Transport != "streamable-http" || server.Host != "0.0.0.0" ||
            server.Port != 8000 || !server.AllowBackground ||
            server.AuthKey != "dummy-auth-key-123" ||
            !server.Exclude.SequenceEqual(new[] { "Registry", "Process" }) ||
            !server.ControlEnabled ||
            server.IdleTimeoutSeconds != 0.1 ||
            server.TerminalDefaultShell != "powershell" ||
            server.TerminalBufferChars != 200000 ||
            server.TerminalMaxOutputChars != 100000 ||
            server.Validate().Count != 0)
            throw new InvalidOperationException("Server settings parse wrong.");
        var authOnly = TomlConfig.Parse(serverOriginal, out _);
        string mergedAll = TomlConfig.MergeAll(serverOriginal, authOnly, server);
        foreach (string needle in new[]
                 {
                     "transport = \"streamable-http\"", "host = \"0.0.0.0\"",
                     "port = 8000", "allow_background = true",
                     "auth_key = \"dummy-auth-key-123\"",
                     "language = \"ko\"", "allow_insecure_remote = true",
                     "[security]", "ip_allowlist = [\"127.0.0.1\"]",
                     "exclude = [\"Registry\", \"Process\"]",
                     "idle_timeout_seconds = 0.1",
                     "[terminal]", "default_shell = \"powershell\"",
                     "buffer_chars = 200000", "max_output_chars = 100000",
                     "future_terminal_key = true",
                     "consent_countdown_seconds = 0",
                     "active_mode = \"Default\"", "PowerShell = \"ask\"",
                 })
            if (!mergedAll.Contains(needle))
                throw new InvalidOperationException($"MergeAll dropped '{needle}':\n" + mergedAll);
        var serverRoundTrip = TomlConfig.ParseServer(mergedAll, out var serverWarnings2);
        if (serverWarnings2.Count > 0 || serverRoundTrip.AuthKey != "dummy-auth-key-123" ||
            !serverRoundTrip.AllowBackground ||
            serverRoundTrip.Transport != "streamable-http" ||
            serverRoundTrip.TerminalBufferChars != 200000 ||
            serverRoundTrip.TerminalMaxOutputChars != 100000)
            throw new InvalidOperationException("Server settings round-trip changed values.");
        // Edited server values save while authorization survives.
        server.Port = 9000;
        server.TerminalDefaultShell = "cmd";
        server.TerminalBufferChars = 300000;
        server.TerminalMaxOutputChars = 20000;
        server.Exclude = ["Registry"];
        string edited = TomlConfig.MergeAll(mergedAll, authOnly, server);
        if (!edited.Contains("port = 9000") || !edited.Contains("exclude = [\"Registry\"]") ||
            edited.Contains("policy =") ||
            !edited.Contains("auth_key = \"dummy-auth-key-123\"") ||
            !edited.Contains("default_shell = \"cmd\"") ||
            !edited.Contains("buffer_chars = 300000") ||
            !edited.Contains("max_output_chars = 20000") ||
            !edited.Contains("future_terminal_key = true") ||
            !edited.Contains("PowerShell = \"ask\""))
            throw new InvalidOperationException("Edited server settings merge wrong:\n" + edited);
        // Fresh configs exclude Registry and Process by default; parsing
        // an existing config without exclusions stays unchanged.
        var freshServer = ServerSettings.CreateDefault();
        string freshText = TomlConfig.MergeAll("", AuthorizationConfig.CreateNew(), freshServer);
        if (freshServer.Transport != "streamable-http" ||
            freshServer.Host != "0.0.0.0" || freshServer.Port != 8000 ||
            !freshText.Contains("transport = \"streamable-http\"") ||
            !freshText.Contains("host = \"0.0.0.0\"") ||
            !freshText.Contains("port = 8000") ||
            freshServer.AllowBackground ||
            !freshText.Contains("allow_background = false") ||
            freshServer.IdleTimeoutSeconds != 0.1 ||
            !freshText.Contains("active_mode = \"Development\"") ||
            !freshText.Contains("[authorization.modes.Default]") ||
            !freshText.Contains("[authorization.modes.Development]") ||
            !freshText.Contains("extends = \"Default\"") ||
            freshText.Contains("FileSystem = \"allow\"") ||
            !freshText.Contains("\"FileSystem.delete\" = \"allow\"") ||
            freshText.Contains("[authorization.modes.base]") ||
            freshText.Contains("[authorization.modes.daily]") ||
            !freshText.Contains("idle_timeout_seconds = 0.1") ||
            freshServer.TerminalDefaultShell != "cmd" ||
            !freshText.Contains("default_shell = \"cmd\"") ||
            !freshServer.Exclude.SequenceEqual(new[] { "Registry", "Process" }) ||
            !freshText.Contains("exclude = [\"Registry\", \"Process\"]") ||
            TomlConfig.ParseServer("", out _).Exclude.Count != 0 ||
            TomlConfig.ParseServer("[tools]\nexclude = []", out _).Exclude.Count != 0 ||
            TomlConfig.ParseServer("[server]\nport = 8000", out _).AllowBackground)
            throw new InvalidOperationException("Fresh config default exclusions wrong.");
        // Checkbox model: unchecked known tools become the exclude list,
        // unknown excluded names from the config are preserved.
        var builtExclude = KnownEntries.BuildExclude(
            KnownEntries.Tools.Where(t => t != "Registry" && t != "Process"),
            ["Registry", "FutureTool"]);
        if (!builtExclude.SequenceEqual(new[] { "Process", "Registry", "FutureTool" }))
            throw new InvalidOperationException(
                "BuildExclude wrong: " + string.Join(",", builtExclude));
        if (KnownEntries.BuildExclude(KnownEntries.Tools, ["FutureTool"])
                .SequenceEqual(new[] { "FutureTool" }) == false)
            throw new InvalidOperationException("BuildExclude must keep unknown names.");
        // Surrounding quotes in transport/host are stripped on load and
        // on save, so a quoted host never reaches the server verbatim.
        var quoted = TomlConfig.ParseServer(
            "[server]\ntransport = \"\\\"streamable-http\\\"\"\n" +
            "host = \"\\\"0.0.0.0\\\"\"\nport = 8000\n", out _);
        if (quoted.Transport != "streamable-http" || quoted.Host != "0.0.0.0" ||
            quoted.Validate().Count != 0 ||
            ServerSettings.StripSurroundingQuotes("  '127.0.0.1' ") != "127.0.0.1" ||
            ServerSettings.StripSurroundingQuotes("\"streamable-http\"") != "streamable-http")
            throw new InvalidOperationException("Quoted transport/host not stripped.");
        quoted.Host = "\"0.0.0.0\"";
        string quotedSaved = TomlConfig.MergeAll("", AuthorizationConfig.CreateNew(), quoted);
        if (!quotedSaved.Contains("host = \"0.0.0.0\"") ||
            quotedSaved.Contains("\\\"0.0.0.0"))
            throw new InvalidOperationException("Quoted host saved verbatim:\n" + quotedSaved);
        // Validation rejects bad transport/host/port/idle.
        var invalid = new ServerSettings
        {
            Transport = "carrier-pigeon", Host = "bad host", Port = 70000,
            IdleTimeoutSeconds = 0, TerminalDefaultShell = "fish",
            TerminalBufferChars = 12345, TerminalMaxOutputChars = 0,
        };
        if (invalid.Validate().Count < 7)
            throw new InvalidOperationException("Server validation must reject invalid values.");

        TomlConfig.SaveAtomic(outputPath, merged);
        var roundTrip = TomlConfig.Parse(File.ReadAllText(outputPath), out var warnings2);
        if (warnings2.Count > 0)
            throw new InvalidOperationException("Round-trip warnings: " + string.Join("; ", warnings2));
        var delete2 = Policy.Resolve(roundTrip, "daily", "FileSystem.delete");
        var shell2 = Policy.Resolve(roundTrip, "daily", "PowerShell");
        var click2 = Policy.Resolve(roundTrip, "daily", "Click");
        if (roundTrip.ActiveMode != "plain" ||
            delete2.Permission != "allow" || delete2.Source != "daily: FileSystem.delete" ||
            shell2.Permission != "ask" || shell2.DelaySeconds != 2.5 ||
            shell2.ApprovalTimeoutSeconds != 12.5 || shell2.OnTimeout != "allow" ||
            click2.Permission != "ask+control")
            throw new InvalidOperationException("Round-trip changed resolved permissions or timing.");
    }
}

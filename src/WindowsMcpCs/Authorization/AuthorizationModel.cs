using System.Globalization;
using System.Text.Json.Nodes;
using WindowsMcpCs.Mcp;
using System.Text.RegularExpressions;

namespace WindowsMcpCs.Authorization;

/// <summary>
/// Per-call authorization policy model (py infrastructure/authorization.py):
/// config schema, validation, resolution, and argument sanitizing.
/// Actions are allow, allow+control, ask, ask+control, deny. The
/// +control suffix requires desktop ownership and is only allowed for
/// GUI calls. A tool rule may set its own delay, approval timeout, and
/// timeout action. No matching rule means deny. ControlStatus and Batch
/// cannot be given rules.
/// HashId is the C#-only addition: it is a known tool with one leaf per
/// command; its read commands are allowed by default in the gate.
/// </summary>
public sealed class AuthorizationRule
{
    public required string Action;
    public double? DelaySeconds;
    public double? ApprovalTimeoutSeconds;
    public string? OnTimeout;

    public AuthorizationRule Clone() => new()
    {
        Action = Action,
        DelaySeconds = DelaySeconds,
        ApprovalTimeoutSeconds = ApprovalTimeoutSeconds,
        OnTimeout = OnTimeout,
    };
}

public sealed class AuthorizationMode
{
    public required string Name;
    public string? Extends;
    public Dictionary<string, AuthorizationRule> Tools =
        new(StringComparer.Ordinal);
}

public sealed class AuthorizationConfigData
{
    public string? ActiveMode;
    public Dictionary<string, AuthorizationMode> Modes =
        new(StringComparer.Ordinal);

    /// <summary>Modes from the root ancestor down to <paramref name="name"/>.</summary>
    public List<AuthorizationMode> ModeChain(string name)
    {
        var chain = new List<AuthorizationMode>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? current = name;
        while (current != null)
        {
            if (!seen.Add(current))
                throw new ArgumentException(
                    "authorization mode inheritance cycle: " +
                    string.Join(" -> ", seen.Append(current)));
            if (!Modes.TryGetValue(current, out var mode))
                throw new ArgumentException(
                    $"authorization mode '{current}' does not exist");
            chain.Add(mode);
            current = mode.Extends;
        }
        chain.Reverse();
        return chain;
    }
}

public sealed record AuthorizationResolution(
    string Action,
    string Permission,
    string? ActiveMode,
    string Tool,
    string? ToolMode,
    string? MatchedRule,
    double DelaySeconds,
    double ApprovalTimeoutSeconds,
    string OnTimeout,
    bool RequireDesktopControl,
    string Reason);

public static partial class AuthorizationModel
{
    public static readonly HashSet<string> Actions = new(StringComparer.Ordinal)
        { "allow", "allow+control", "ask", "ask+control", "deny" };
    public static readonly HashSet<string> TimeoutActions =
        new(StringComparer.Ordinal) { "allow", "deny" };

    public static readonly Dictionary<string, HashSet<string>> ToolModes =
        new(StringComparer.Ordinal)
        {
            ["App"] = ["launch", "launch_executable", "resize", "switch"],
            ["Clipboard"] = ["get", "set"],
            ["FileSystem"] =
                ["read", "write", "copy", "move", "delete", "list", "search", "info"],
            ["Process"] = ["list", "kill"],
            ["Registry"] = ["get", "set", "delete", "list"],
            ["Terminal"] = ["open", "list", "run", "result", "close"],
            // C#-only HashId tool: commands are modes for validation;
            // write commands authorize as FileSystem.write (below).
            ["HashId"] =
            [
                "update", "check", "new-id", "get", "define", "expand",
                "substitute", "assign", "convert", "render",
            ],
        };

    public static readonly HashSet<string> KnownTools =
        new(StringComparer.Ordinal)
        {
            "App", "Batch", "Click", "Clipboard", "ControlStatus",
            "DisplayInventory", "FileSystem", "Move", "MultiEdit",
            "MultiSelect", "Notification", "PowerShell", "Process",
            "Registry", "Screenshot", "Scroll", "Scrape", "Shortcut",
            "Snapshot", "Terminal", "Type", "Wait", "WaitFor", "HashId",
        };

    public static readonly Dictionary<string, string> DefaultToolMode =
        new(StringComparer.Ordinal)
        {
            ["App"] = "launch",
            ["Terminal"] = "list",
        };

    public static readonly HashSet<string> GuiTools =
        new(StringComparer.Ordinal)
        {
            "Click", "Type", "Scroll", "Move", "Shortcut", "MultiSelect",
            "MultiEdit",
        };

    public static readonly HashSet<(string, string)> GuiToolModes =
        [("App", "resize"), ("App", "switch")];

    /// <summary>Rule aliases: an explicit Terminal.open/run leaf rule
    /// wins; without one, command execution follows the PowerShell
    /// rule (see py). HashId write commands are file writes, so they
    /// follow the FileSystem.write rule instead of a separate
    /// HashId.* leaf. HashId read commands need no rule (gate
    /// exemption).</summary>
    public static readonly Dictionary<string, string> RuleAliases =
        new(StringComparer.Ordinal)
        {
            ["Terminal.open"] = "PowerShell",
            ["Terminal.run"] = "PowerShell",
            ["HashId.update"] = "FileSystem.write",
            ["HashId.define"] = "FileSystem.write",
            ["HashId.substitute"] = "FileSystem.write",
            ["HashId.assign"] = "FileSystem.write",
            ["HashId.convert"] = "FileSystem.write",
        };

    /// <summary>Removed Terminal mode names in old configs, mapped to
    /// their current leaf rule. Parsing migrates them in memory so an
    /// old config still starts; an explicit current rule wins over a
    /// migrated legacy rule for the same leaf.</summary>
    public static readonly Dictionary<string, string> LegacyRuleKeys =
        new(StringComparer.Ordinal)
        {
            ["Terminal.start"] = "Terminal.open",
            ["Terminal.send"] = "Terminal.run",
            ["Terminal.read"] = "Terminal.result",
            ["Terminal.wait"] = "Terminal.result",
            ["Terminal.status"] = "Terminal.list",
        };

    public const string RequiredMode = "Default";
    private const double MaxSeconds = 86400.0;

    [GeneratedRegex(@"^[A-Za-z0-9_-]+$")]
    private static partial Regex ModeNameRe();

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

    private static Dictionary<string, object?> Table(object? raw, string key) =>
        raw as Dictionary<string, object?>
        ?? throw new ArgumentException(
            $"{key} must be a TOML table, not {TypeName(raw)}");

    private static void RejectUnknown(Dictionary<string, object?> raw,
        HashSet<string> allowed, string key)
    {
        var unknown = raw.Keys.Where(k => !allowed.Contains(k))
            .OrderBy(k => k, StringComparer.Ordinal).ToList();
        if (unknown.Count > 0)
            throw new ArgumentException(
                $"{key} has unknown key(s): {string.Join(", ", unknown)}");
    }

    private static string Str(object? raw, string key) =>
        raw as string ?? throw new ArgumentException(
            $"{key} must be a TOML string, not {TypeName(raw)}");

    private static string Choice(object? raw, string key,
        HashSet<string> choices)
    {
        var value = Str(raw, key);
        if (!choices.Contains(value))
            throw new ArgumentException(
                $"{key} must be one of [{string.Join(", ", choices.OrderBy(c => c, StringComparer.Ordinal).Select(c => $"'{c}'"))}], got '{value}'");
        return value;
    }

    private static double Seconds(object? raw, string key)
    {
        double value = raw switch
        {
            long l => l,
            double d => d,
            _ => throw new ArgumentException(
                $"{key} must be a number of seconds"),
        };
        if (!double.IsFinite(value) || value < 0 || value > MaxSeconds)
            throw new ArgumentException(
                $"{key} must be between 0 and {MaxSeconds:g} seconds");
        return value;
    }

    private static bool IsGuiRule(string ruleKey)
    {
        var dot = ruleKey.IndexOf('.');
        var tool = dot < 0 ? ruleKey : ruleKey[..dot];
        var mode = dot < 0 ? "" : ruleKey[(dot + 1)..];
        return GuiTools.Contains(tool) || GuiToolModes.Contains((tool, mode));
    }

    private static AuthorizationRule ParseRule(object? raw, string key,
        string ruleKey)
    {
        if (raw is string)
        {
            var action = Choice(raw, key, Actions);
            if (action.EndsWith("+control", StringComparison.Ordinal) &&
                !IsGuiRule(ruleKey))
                throw new ArgumentException(
                    $"{key} may not use '{action}': +control is only allowed for GUI tools");
            if (action == "deny+control")
                throw new ArgumentException(
                    $"{key} may not use 'deny+control'");
            return new AuthorizationRule { Action = action };
        }
        var table = Table(raw, key);
        RejectUnknown(table,
            ["action", "delay_seconds", "approval_timeout_seconds", "on_timeout"],
            key);
        if (!table.TryGetValue("action", out var actionRaw))
            throw new ArgumentException($"{key}.action is required");
        var act = Choice(actionRaw, $"{key}.action", Actions);
        if (act.EndsWith("+control", StringComparison.Ordinal) &&
            !IsGuiRule(ruleKey))
            throw new ArgumentException(
                $"{key}.action may not use '{act}': +control is only allowed for GUI tools");
        var rule = new AuthorizationRule { Action = act };
        if (table.TryGetValue("delay_seconds", out var delay))
            rule.DelaySeconds = Seconds(delay, $"{key}.delay_seconds");
        if (table.TryGetValue("approval_timeout_seconds", out var timeout))
            rule.ApprovalTimeoutSeconds =
                Seconds(timeout, $"{key}.approval_timeout_seconds");
        if (table.TryGetValue("on_timeout", out var onTimeout))
            rule.OnTimeout =
                Choice(onTimeout, $"{key}.on_timeout", TimeoutActions);
        return rule;
    }

    private static void ValidateRuleKey(string key, string where)
    {
        var parts = key.Split('.');
        string tool;
        string? toolMode;
        if (parts.Length == 1) { tool = parts[0]; toolMode = null; }
        else if (parts.Length == 2) { tool = parts[0]; toolMode = parts[1]; }
        else
            throw new ArgumentException(
                $"{where} rule '{key}' must be Tool or Tool.mode");
        if (!KnownTools.Contains(tool))
            throw new ArgumentException(
                $"{where} rule '{key}' names unknown tool '{tool}'");
        if (tool == "ControlStatus")
            throw new ArgumentException(
                $"{where} rule '{key}' is not allowed: ControlStatus is always allowed so desktop ownership can be inspected and released");
        if (tool == "HashId")
            throw new ArgumentException(
                $"{where} rule '{key}' is not allowed: HashId write " +
                "commands follow the FileSystem.write rule and read " +
                "commands need no permission setting");
        if (tool == "Batch")
            throw new ArgumentException(
                $"{where} rule '{key}' is not allowed: Batch itself is always allowed and every sub-call is authorized by its own rule; remove Batch with [tools] exclude to disable it entirely");
        if (toolMode != null &&
            !(ToolModes.TryGetValue(tool, out var modes) &&
              modes.Contains(toolMode)))
            throw new ArgumentException(
                $"{where} rule '{key}' names unknown mode '{toolMode}' for {tool}");
    }

    /// <summary>
    /// Parse [authorization]; absence (null) means legacy behaviour,
    /// presence enables it.
    /// </summary>
    public static AuthorizationConfigData? ParseAuthorization(object? raw)
    {
        if (raw == null) return null;
        var table = Table(raw, "authorization");
        RejectUnknown(table, ["active_mode", "modes"], "authorization");

        var cfg = new AuthorizationConfigData();
        if (table.TryGetValue("active_mode", out var activeRaw))
        {
            cfg.ActiveMode = Str(activeRaw, "authorization.active_mode");
            if (!ModeNameRe().IsMatch(cfg.ActiveMode))
                throw new ArgumentException(
                    "authorization.active_mode must match [A-Za-z0-9_-]+");
        }

        var modesRaw = table.TryGetValue("modes", out var modesValue)
            ? Table(modesValue, "authorization.modes")
            : new Dictionary<string, object?>();
        foreach (var (name, modeRaw) in modesRaw)
        {
            if (!ModeNameRe().IsMatch(name))
                throw new ArgumentException(
                    $"authorization mode name '{name}' must match [A-Za-z0-9_-]+");
            var where = $"authorization.modes.{name}";
            var modeTable = Table(modeRaw, where);
            RejectUnknown(modeTable, ["extends", "tools"], where);
            var mode = new AuthorizationMode { Name = name };
            if (modeTable.TryGetValue("extends", out var extendsRaw))
                mode.Extends = Str(extendsRaw, $"{where}.extends");
            var toolsRaw = modeTable.TryGetValue("tools", out var toolsValue)
                ? Table(toolsValue, $"{where}.tools")
                : new Dictionary<string, object?>();
            var parsed = new Dictionary<string, AuthorizationRule>(
                StringComparer.Ordinal);
            // Current rule keys first, then migrated legacy keys, so
            // an explicit current rule wins over a legacy rule for
            // the same leaf.
            foreach (var (ruleKey, ruleRaw) in toolsRaw
                         .OrderBy(e => LegacyRuleKeys.ContainsKey(e.Key)))
            {
                var mapped = LegacyRuleKeys.GetValueOrDefault(ruleKey)
                    ?? ruleKey;
                ValidateRuleKey(mapped, where);
                if (!parsed.ContainsKey(mapped))
                    parsed[mapped] = ParseRule(ruleRaw,
                        $"{where}.tools.{ruleKey}", mapped);
            }
            // Legacy parent rule for a modal tool expands to leaf rules;
            // explicit leaves keep their action and inherit missing
            // timing fields from the parent.
            foreach (var (ruleKey, rule) in parsed)
                if (!ToolModes.ContainsKey(ruleKey))
                    mode.Tools[ruleKey] = rule;
            foreach (var (parent, rule) in parsed)
            {
                if (!ToolModes.TryGetValue(parent, out var modes)) continue;
                foreach (var toolMode in modes.OrderBy(m => m,
                             StringComparer.Ordinal))
                {
                    var leaf = $"{parent}.{toolMode}";
                    if (!mode.Tools.TryGetValue(leaf, out var existing))
                    {
                        mode.Tools[leaf] = rule.Clone();
                    }
                    else
                    {
                        existing.DelaySeconds ??= rule.DelaySeconds;
                        existing.ApprovalTimeoutSeconds ??=
                            rule.ApprovalTimeoutSeconds;
                        existing.OnTimeout ??= rule.OnTimeout;
                    }
                }
            }
            cfg.Modes[name] = mode;
        }

        foreach (var name in cfg.Modes.Keys) cfg.ModeChain(name);
        if (cfg.ActiveMode != null && !cfg.Modes.ContainsKey(cfg.ActiveMode))
            throw new ArgumentException(
                $"authorization.active_mode '{cfg.ActiveMode}' does not exist");
        if (!cfg.Modes.ContainsKey(RequiredMode))
            throw new ArgumentException(
                $"authorization.modes must define the required '{RequiredMode}' mode");
        if (cfg.ActiveMode == null)
            throw new ArgumentException(
                "authorization.active_mode is required");
        return cfg;
    }

    /// <summary>The call's mode argument, applying the tool's default.
    /// HashId's mode is its command argument.</summary>
    public static string? ToolModeOf(string tool, JsonObject? arguments)
    {
        if (tool == "HashId")
            return arguments?["command"] is JsonValue cv &&
                   cv.TryGetValue<string>(out var command)
                ? command
                : null;
        if (!ToolModes.ContainsKey(tool)) return null;
        var node = arguments != null &&
                   arguments.TryGetPropertyValue("mode", out var modeNode)
            ? modeNode
            : null;
        if (node == null)
            return DefaultToolMode.GetValueOrDefault(tool);
        return node is JsonValue v && v.TryGetValue<string>(out var mode)
            ? mode
            : null;
    }

    public static AuthorizationResolution Resolve(
        AuthorizationConfigData cfg, string tool, JsonObject? arguments)
    {
        var chain = cfg.ActiveMode != null
            ? cfg.ModeChain(cfg.ActiveMode)
            : [];
        var toolMode = ToolModeOf(tool, arguments);
        var isGui = GuiTools.Contains(tool) ||
                    (toolMode != null &&
                     GuiToolModes.Contains((tool, toolMode)));

        AuthorizationResolution Deny(string reason, bool control,
            string? matched = null) => new(
            "deny", "deny", cfg.ActiveMode, tool, toolMode, matched,
            0.0, 20.0, "deny", control, reason);

        if (!KnownTools.Contains(tool))
            return Deny(
                $"unknown tool '{tool}' is denied while authorization is configured",
                control: true);
        if (ToolModes.TryGetValue(tool, out var modes) &&
            (toolMode == null || !modes.Contains(toolMode)))
            return Deny(
                $"invalid or missing mode for {tool}: " +
                (toolMode == null ? "None" : $"'{toolMode}'"),
                control: true);

        var key = toolMode != null ? $"{tool}.{toolMode}" : tool;

        List<(string Key, AuthorizationMode Mode, AuthorizationRule Rule)>
            Collect(string ruleKey)
        {
            var found =
                new List<(string, AuthorizationMode, AuthorizationRule)>();
            for (var i = chain.Count - 1; i >= 0; i--)
                if (chain[i].Tools.TryGetValue(ruleKey, out var rule))
                    found.Add((ruleKey, chain[i], rule));
            return found;
        }

        var alias = RuleAliases.GetValueOrDefault(key);
        List<(string Key, AuthorizationMode Mode, AuthorizationRule Rule)>
            candidates;
        if (alias != null && tool == "Terminal")
        {
            // Explicit Terminal.open/run leaf wins within each mode,
            // nearest mode first; the PowerShell rule is the
            // fallback in the same mode before moving to its parent.
            candidates = [];
            for (var i = chain.Count - 1; i >= 0; i--)
            {
                if (chain[i].Tools.TryGetValue(key, out var leaf))
                    candidates.Add((key, chain[i], leaf));
                if (chain[i].Tools.TryGetValue(alias, out var shared))
                    candidates.Add((alias, chain[i], shared));
            }
        }
        else
        {
            candidates = Collect(alias ?? key);
        }

        if (candidates.Count == 0)
            return Deny(
                $"no rule for {tool} in mode '{cfg.ActiveMode}'",
                control: false);

        var (matched, matchedMode, matchedRule) = candidates[0];
        var permission = matchedRule.Action;
        var plus = permission.IndexOf('+');
        var action = plus < 0 ? permission : permission[..plus];

        T Field<T>(Func<AuthorizationRule, T?> get, T fallback)
            where T : struct
        {
            foreach (var (_, _, rule) in candidates)
                if (get(rule) is { } value) return value;
            return fallback;
        }
        string FieldStr(Func<AuthorizationRule, string?> get, string fallback)
        {
            foreach (var (_, _, rule) in candidates)
                if (get(rule) is { } value) return value;
            return fallback;
        }

        return new AuthorizationResolution(
            action,
            permission,
            cfg.ActiveMode,
            tool,
            toolMode,
            matched,
            Field(r => r.DelaySeconds, 0.0),
            Field(r => r.ApprovalTimeoutSeconds, 20.0),
            FieldStr(r => r.OnTimeout, "deny"),
            plus >= 0 && isGui,
            $"rule '{matched}' in mode '{matchedMode.Name}'");
    }

    [GeneratedRegex(
        @"(password|passwd|secret|token|auth|credential|api[_-]?key|cookie|private[_-]?key)",
        RegexOptions.IgnoreCase)]
    private static partial Regex SecretKeyRe();

    [GeneratedRegex(@"\b(bearer|basic)\s+\S+", RegexOptions.IgnoreCase)]
    private static partial Regex BearerRe();

    /// <summary>Render arguments for the approval prompt without leaking
    /// obvious secrets (py sanitize_arguments).</summary>
    public static string SanitizeArguments(JsonNode? arguments,
        int maxChars = 2000)
    {
        JsonNode? Clean(JsonNode? value, string key = "")
        {
            if (key.Length > 0 && SecretKeyRe().IsMatch(key))
                return "<redacted>";
            switch (value)
            {
                case JsonObject obj:
                {
                    var cleaned = new JsonObject();
                    foreach (var (k, v) in obj.Take(50))
                        cleaned[k] = Clean(v, k);
                    return cleaned;
                }
                case JsonArray arr:
                {
                    var cleaned = new JsonArray();
                    foreach (var item in arr.Take(50))
                        cleaned.Add(Clean(item));
                    return cleaned;
                }
                case JsonValue v when v.TryGetValue<string>(out var s):
                {
                    var text = BearerRe().Replace(s, "$1 <redacted>");
                    return text.Length <= 300
                        ? text
                        : text[..300] + "…<truncated>";
                }
                case null:
                    return null;
                case JsonValue:
                    return value.DeepClone();
                default:
                    return $"<{value.GetType().Name}>";
            }
        }

        string rendered;
        try
        {
            rendered = (Clean(arguments ?? new JsonObject()) ??
                        new JsonObject())
                .ToJsonString(ToolResult.IndentedJson);
        }
        catch
        {
            rendered = "<unrenderable arguments>";
        }
        if (rendered.Length > maxChars)
            rendered = rendered[..maxChars] + "\n…<truncated>";
        return rendered;
    }

    private static string Number(double value) =>
        value == Math.Truncate(value)
            ? ((long)value).ToString(CultureInfo.InvariantCulture)
            : value.ToString("R", CultureInfo.InvariantCulture);

    /// <summary>Serialize the authorization table (py
    /// authorization_toml_lines); quote renders a TOML string.</summary>
    public static List<string> AuthorizationTomlLines(
        AuthorizationConfigData? cfg, Func<string, string> quote)
    {
        if (cfg == null) return [];
        var lines = new List<string> { "[authorization]" };
        if (cfg.ActiveMode != null)
            lines.Add($"active_mode = {quote(cfg.ActiveMode)}");
        lines.Add("");
        foreach (var mode in cfg.Modes.Values)
        {
            lines.Add($"[authorization.modes.{mode.Name}]");
            if (mode.Extends != null)
                lines.Add($"extends = {quote(mode.Extends)}");
            if (mode.Tools.Count > 0)
            {
                lines.Add("");
                lines.Add($"[authorization.modes.{mode.Name}.tools]");
                foreach (var (key, rule) in mode.Tools)
                {
                    var renderedKey = key.Contains('.') ? quote(key) : key;
                    if (rule.DelaySeconds == null &&
                        rule.ApprovalTimeoutSeconds == null &&
                        rule.OnTimeout == null)
                    {
                        lines.Add($"{renderedKey} = {quote(rule.Action)}");
                    }
                    else
                    {
                        var parts = new List<string>
                            { $"action = {quote(rule.Action)}" };
                        if (rule.DelaySeconds != null)
                            parts.Add(
                                $"delay_seconds = {Number(rule.DelaySeconds.Value)}");
                        if (rule.ApprovalTimeoutSeconds != null)
                            parts.Add(
                                $"approval_timeout_seconds = {Number(rule.ApprovalTimeoutSeconds.Value)}");
                        if (rule.OnTimeout != null)
                            parts.Add($"on_timeout = {quote(rule.OnTimeout)}");
                        lines.Add(
                            $"{renderedKey} = {{ {string.Join(", ", parts)} }}");
                    }
                }
            }
            lines.Add("");
        }
        return lines;
    }
}

using System.Globalization;
using System.Text.RegularExpressions;

namespace WindowsMcpConfigGui;

internal sealed class AuthorizationConfig
{
    public string ActiveMode { get; set; } = DefaultPreset.ModeName;
    public List<ModeConfig> Modes { get; } = [];
    public List<string> UnknownRootLines { get; } = [];

    public ModeConfig? FindMode(string? name) =>
        Modes.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));

    // ActiveMode is the pending active mode: it is loaded from active_mode,
    // shown as read-only text, and only changed by "Set as active" (or by
    // renaming/deleting the active mode). Selecting/editing another mode
    // does not change it. Save writes it back as active_mode.
    public void SetPendingActiveMode(string? modeName)
    {
        var mode = FindMode(modeName);
        if (mode is not null)
            ActiveMode = mode.Name;
    }

    public static bool IsDefaultMode(ModeConfig? mode) =>
        mode is not null &&
        string.Equals(mode.Name, DefaultPreset.ModeName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Default is mandatory. Adds the safe preset when missing and
    /// normalizes an existing differently-cased name to "Default".
    /// Returns true only when a new Default mode was added.
    /// </summary>
    public bool EnsureDefaultMode()
    {
        var existing = FindMode(DefaultPreset.ModeName);
        if (existing is not null)
        {
            if (!string.Equals(existing.Name, DefaultPreset.ModeName, StringComparison.Ordinal))
            {
                string old = existing.Name;
                existing.Name = DefaultPreset.ModeName;
                if (string.Equals(ActiveMode, old, StringComparison.OrdinalIgnoreCase))
                    ActiveMode = DefaultPreset.ModeName;
                foreach (var other in Modes.Where(m =>
                             string.Equals(m.Extends, old, StringComparison.OrdinalIgnoreCase)))
                    other.Extends = DefaultPreset.ModeName;
            }
            return false;
        }
        Modes.Insert(0, DefaultPreset.CreateMode());
        return true;
    }

    /// <summary>
    /// Replaces the named mode's rules and extends setting with the safe
    /// default preset values, preserving its name and the active mode.
    /// </summary>
    public bool ResetModeToDefaultPreset(string? modeName)
    {
        var existing = FindMode(modeName);
        if (existing is null) return false;
        int index = Modes.IndexOf(existing);
        Modes[index] = DefaultPreset.CreateMode(existing.Name);
        return true;
    }

    public bool TryRenameMode(ModeConfig mode, string newName, out string error)
    {
        error = "";
        if (IsDefaultMode(mode))
        {
            error = "The Default mode cannot be renamed.";
            return false;
        }
        newName = newName.Trim();
        if (!Policy.IsValidModeName(newName) ||
            (FindMode(newName) is not null &&
             !string.Equals(newName, mode.Name, StringComparison.OrdinalIgnoreCase)))
        {
            error = "Mode name is invalid or already exists.";
            return false;
        }
        string old = mode.Name;
        mode.Name = newName;
        if (string.Equals(ActiveMode, old, StringComparison.OrdinalIgnoreCase))
            ActiveMode = newName;
        foreach (var other in Modes.Where(m =>
                     string.Equals(m.Extends, old, StringComparison.OrdinalIgnoreCase)))
            other.Extends = newName;
        return true;
    }

    public bool TryDeleteMode(ModeConfig mode, out string error)
    {
        error = "";
        if (IsDefaultMode(mode))
        {
            error = "The Default mode cannot be deleted.";
            return false;
        }
        if (Modes.Count <= 1)
        {
            error = "At least one mode is required.";
            return false;
        }
        if (!Modes.Remove(mode))
        {
            error = "Mode no longer exists.";
            return false;
        }
        foreach (var other in Modes.Where(m =>
                     string.Equals(m.Extends, mode.Name, StringComparison.OrdinalIgnoreCase)))
            other.Extends = null;
        if (string.Equals(ActiveMode, mode.Name, StringComparison.OrdinalIgnoreCase))
            ActiveMode = Modes[0].Name;
        return true;
    }

    public const string DevelopmentModeName = "Development";

    private static ModeConfig CreateDevelopmentMode()
    {
        // Development extends the safe Default preset and explicitly
        // allows every FileSystem leaf rule plus command execution.
        // Terminal.open/run are explicit leaf rules (shown as their
        // own rows) so the allowed state is visible; one-shot
        // PowerShell is allowed alongside them.
        var development = new ModeConfig
        {
            Name = DevelopmentModeName,
            Extends = DefaultPreset.ModeName,
        };
        foreach (string entry in KnownEntries.LeafEntries("FileSystem"))
            development.Tools[entry] = new RuleConfig { Action = "allow" };
        development.Tools["Terminal.open"] = new RuleConfig { Action = "allow" };
        development.Tools["Terminal.run"] = new RuleConfig { Action = "allow" };
        development.Tools["PowerShell"] = new RuleConfig { Action = "allow" };
        return development;
    }

    public bool EnsureDevelopmentMode()
    {
        if (FindMode(DevelopmentModeName) is not null)
            return false;
        Modes.Add(CreateDevelopmentMode());
        return true;
    }

    public static AuthorizationConfig CreateDefault()
    {
        // Fallback for loading an existing config without authorization.
        // Development is present for editing, but Default remains active;
        // ensuring Development never changes an existing active mode.
        var config = new AuthorizationConfig { ActiveMode = DefaultPreset.ModeName };
        config.Modes.Add(DefaultPreset.CreateMode());
        config.EnsureDevelopmentMode();
        return config;
    }

    public static AuthorizationConfig CreateNew()
    {
        // A brand-new config keeps the safe Default preset unchanged and
        // makes Development, which extends it, the active mode.
        var config = CreateDefault();
        config.ActiveMode = DevelopmentModeName;
        return config;
    }
}

internal sealed class ModeConfig
{
    public string Name { get; set; } = "";
    public string? Extends { get; set; }
    public Dictionary<string, RuleConfig> Tools { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> UnknownLines { get; } = [];
    public List<string> UnknownToolLines { get; } = [];

    public ModeConfig CloneShallow(string name) => new()
    {
        Name = name,
        Extends = Extends,
    };
}

internal sealed class RuleConfig
{
    // Per-tool rule: a permission plus optional timing overrides. A null
    // field inherits through extends, then built-in. +control additionally
    // takes desktop control and is only valid for GUI tools.
    public string? Action { get; set; }
    public double? DelaySeconds { get; set; }
    public double? ApprovalTimeoutSeconds { get; set; }
    public string? OnTimeout { get; set; }
    public bool IsEmpty =>
        Action is null && DelaySeconds is null &&
        ApprovalTimeoutSeconds is null && OnTimeout is null;
    public bool HasOverrides =>
        DelaySeconds is not null || ApprovalTimeoutSeconds is not null || OnTimeout is not null;
}

internal sealed record EffectiveRule(
    string Permission,
    double DelaySeconds,
    double ApprovalTimeoutSeconds,
    string OnTimeout,
    string Source);

internal sealed record ToolGroup(string Name, string[] Entries);

internal static class KnownEntries
{
    public static readonly ToolGroup[] Groups =
    [
        new("GUI control \u2014 App",
        [
            "App.resize", "App.switch",
        ]),
        new("GUI control",
        [
            "Click", "Type", "Scroll", "Move", "Shortcut", "MultiSelect", "MultiEdit",
        ]),
        // Launching an app is not desktop control: these leaves cannot
        // carry +control, so they stay out of the GUI control groups.
        new("App launch",
        [
            "App.launch", "App.launch_executable",
        ]),
        new("Observation",
        [
            "Snapshot", "Screenshot", "Scrape", "DisplayInventory", "Wait", "WaitFor",
            "ControlStatus",
        ]),
        new("Files",
        [
            "FileSystem.read", "FileSystem.write", "FileSystem.copy",
            "FileSystem.move", "FileSystem.delete", "FileSystem.list", "FileSystem.search",
            "FileSystem.info",
        ]),
        new("Binary files",
        [
            "Files download", "Files upload",
        ]),
        // HashId write commands are file writes: they share the
        // FileSystem.write rule (no separate TOML key), like the
        // binary /files aliases above. Read commands need no rule.
        new("HashId",
        [
            "HashId write (update/define/substitute/assign/convert)",
        ]),
        // Command execution rows are explicit leaf rules, normal
        // path first: terminal-session open/run, then the one-shot
        // PowerShell exception path. On the server an explicit
        // Terminal.open/run rule wins; without one, open/run follow
        // the PowerShell rule.
        new("Command execution",
        [
            "Terminal.open", "Terminal.run", "PowerShell",
        ]),
        new("System \u2014 Terminal session",
        [
            "Terminal.result", "Terminal.list", "Terminal.close",
        ]),
        new("System \u2014 Process",
        [
            "Process.list", "Process.kill",
        ]),
        new("System \u2014 Registry",
        [
            "Registry.get", "Registry.set", "Registry.delete", "Registry.list",
        ]),
        new("System \u2014 Clipboard",
        [
            "Clipboard.get", "Clipboard.set",
        ]),
        new("System \u2014 Other",
        [
            "Notification",
        ]),
    ];

    // Display aliases for the binary /files endpoint. They edit the
    // same underlying FileSystem rules; no separate TOML keys exist.
    public static string Canonical(string entry) => entry switch
    {
        "Files download" => "FileSystem.read",
        "Files upload" => "FileSystem.write",
        "HashId write (update/define/substitute/assign/convert)" =>
            "FileSystem.write",
        _ => entry,
    };

    public static bool IsAlias(string entry) =>
        !string.Equals(Canonical(entry), entry, StringComparison.Ordinal);

    // Removed Terminal mode names in old configs, mapped to their
    // current leaf rule. Loading migrates them; saving writes only
    // the current keys. An explicit current rule wins.
    public static readonly IReadOnlyDictionary<string, string> LegacyRuleKeys =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Terminal.start"] = "Terminal.open",
            ["Terminal.send"] = "Terminal.run",
            ["Terminal.read"] = "Terminal.result",
            ["Terminal.wait"] = "Terminal.result",
            ["Terminal.status"] = "Terminal.list",
        };

    // Modal tools have leaf rules only (Tool.mode). A legacy parent
    // rule such as FileSystem = "allow" is expanded to these leaves
    // on load and is never shown or saved as a parent row.
    public static readonly IReadOnlyDictionary<string, string[]> ParentToolModes =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["App"] = ["launch", "launch_executable", "resize", "switch"],
            ["Clipboard"] = ["get", "set"],
            ["FileSystem"] =
                ["read", "write", "copy", "move", "delete", "list", "search", "info"],
            ["Process"] = ["list", "kill"],
            ["Registry"] = ["get", "set", "delete", "list"],
            ["Terminal"] = ["open", "list", "run", "result", "close"],
        };

    public static bool IsParentEntry(string entry) =>
        ParentToolModes.ContainsKey(entry);

    public static string[] LeafEntries(string parent) =>
        ParentToolModes.TryGetValue(parent, out string[]? modes)
            ? modes.Select(mode => $"{parent}.{mode}").ToArray()
            : [parent];

    public static readonly string[] All = Groups
        .SelectMany(g => g.Entries)
        .Where(e => !IsAlias(e))
        .ToArray();

    // Top-level MCP tools that [tools] exclude can remove from
    // tools/list. Tool modes (FileSystem.read etc.) are not separate
    // tools and cannot be excluded individually.
    public static readonly string[] Tools =
    [
        "ControlStatus", "Batch", "App", "DisplayInventory", "PowerShell", "Terminal", "FileSystem",
        "Snapshot", "Screenshot", "Click", "Type", "Scroll", "Move", "Shortcut",
        "Wait", "WaitFor", "Scrape", "MultiSelect", "MultiEdit", "Clipboard",
        "Process", "Notification", "Registry", "HashId",
    ];

    public static bool IsKnownTool(string name) =>
        Tools.Contains(name, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Build the exclude list from checkbox state: unchecked known tools
    /// plus any unknown names already in the config, preserved as-is.
    /// </summary>
    public static List<string> BuildExclude(
        IEnumerable<string> enabledTools, IEnumerable<string> previousExclude)
    {
        var enabled = new HashSet<string>(enabledTools, StringComparer.OrdinalIgnoreCase);
        var result = Tools.Where(t => !enabled.Contains(t)).ToList();
        foreach (string name in previousExclude)
            if (!IsKnownTool(name) &&
                !result.Contains(name, StringComparer.OrdinalIgnoreCase))
                result.Add(name);
        return result;
    }

    // Entries whose permission may carry +control. Only
    // App.resize/App.switch among App leaves may carry it.
    private static readonly HashSet<string> GuiControlEntries = new(StringComparer.OrdinalIgnoreCase)
    {
        "Click", "Type", "Scroll", "Move", "Shortcut", "MultiSelect", "MultiEdit",
        "App.resize", "App.switch",
    };

    public static bool CanUseControl(string entry) => GuiControlEntries.Contains(entry);

    // A config rule key is known when a grid row edits it: either the
    // row entry itself or the canonical key behind a display alias
    // (FileSystem.read behind "Files download"). Without the
    // canonical keys, such rules reappear as duplicate "Other" rows.
    public static bool IsKnownEntry(string entry) =>
        Groups.SelectMany(g => g.Entries)
            .Any(e => string.Equals(e, entry, StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(Canonical(e), entry, StringComparison.OrdinalIgnoreCase));

    public static string GroupName(string entry) =>
        Groups.FirstOrDefault(g => g.Entries.Any(e =>
            string.Equals(e, entry, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Canonical(e), entry, StringComparison.OrdinalIgnoreCase)))?.Name
        ?? "Other";
}

internal static class Policy
{
    public const double BuiltInDelaySeconds = 0;
    public const double BuiltInApprovalTimeoutSeconds = 20;

    public static readonly string[] Permissions = ["allow", "allow+control", "ask", "ask+control", "deny"];
    public static readonly string[] PlainPermissions = ["allow", "ask", "deny"];
    public static readonly string[] TimeoutActions = ["deny", "allow"];
    private static readonly Regex ModeNameRegex = new("^[A-Za-z0-9][A-Za-z0-9_-]*$", RegexOptions.Compiled);

    public static bool IsValidModeName(string name) => ModeNameRegex.IsMatch(name);

    public static List<string> Validate(AuthorizationConfig config)
    {
        var errors = new List<string>();
        if (config.Modes.Count == 0)
            errors.Add("At least one mode is required.");
        if (config.FindMode(DefaultPreset.ModeName) is null)
            errors.Add("The Default mode is required.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mode in config.Modes)
        {
            if (!IsValidModeName(mode.Name))
                errors.Add($"Mode name '{mode.Name}' must use letters, digits, '-' or '_' and start with a letter or digit.");
            if (!names.Add(mode.Name))
                errors.Add($"Duplicate mode name '{mode.Name}'.");
            if (!string.IsNullOrWhiteSpace(mode.Extends))
            {
                if (string.Equals(mode.Extends, mode.Name, StringComparison.OrdinalIgnoreCase))
                    errors.Add($"Mode '{mode.Name}' cannot extend itself.");
                else if (config.FindMode(mode.Extends) is null)
                    errors.Add($"Mode '{mode.Name}' extends missing mode '{mode.Extends}'.");
            }
            foreach (var (entry, rule) in mode.Tools)
            {
                if (string.IsNullOrWhiteSpace(entry))
                    errors.Add($"Mode '{mode.Name}' has an empty tool entry.");
                if (string.Equals(entry, "ControlStatus", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(entry, "Batch", StringComparison.OrdinalIgnoreCase))
                    errors.Add($"Mode '{mode.Name}', {entry}: always allowed; do not configure a rule.");
                if (KnownEntries.IsParentEntry(entry))
                    errors.Add($"Mode '{mode.Name}', {entry}: parent tool rules are not supported; use leaf rules such as {entry}.mode.");
                if (rule.Action is not null && !Permissions.Contains(rule.Action))
                    errors.Add($"Mode '{mode.Name}', {entry}: permission must be allow, allow+control, ask, ask+control, or deny.");
                else if (rule.Action is not null && rule.Action.EndsWith("+control", StringComparison.Ordinal) &&
                         !KnownEntries.CanUseControl(entry))
                    errors.Add($"Mode '{mode.Name}', {entry}: +control is only for GUI tools.");
                if (rule.OnTimeout is not null && !TimeoutActions.Contains(rule.OnTimeout))
                    errors.Add($"Mode '{mode.Name}', {entry}: on_timeout must be deny or allow.");
                CheckDelay(errors, $"Mode '{mode.Name}', {entry} delay_seconds", rule.DelaySeconds);
                CheckTimeout(errors, $"Mode '{mode.Name}', {entry} approval_timeout_seconds", rule.ApprovalTimeoutSeconds);
            }
        }
        if (config.FindMode(config.ActiveMode) is null)
            errors.Add($"Active mode '{config.ActiveMode}' does not exist.");
        foreach (var mode in config.Modes)
        {
            try { _ = Chain(config, mode.Name); }
            catch (InvalidOperationException ex) { errors.Add(ex.Message); }
        }
        return errors.Distinct().ToList();
    }

    private static void CheckDelay(List<string> errors, string label, double? value)
    {
        if (value is < 0 or > 3600 || (value is not null && !double.IsFinite(value.Value)))
            errors.Add($"{label} must be between 0 and 3600.");
    }

    private static void CheckTimeout(List<string> errors, string label, double? value)
    {
        if (value is < 0 or > 86400 || (value is not null && !double.IsFinite(value.Value)))
            errors.Add($"{label} must be between 0 (indefinite) and 86400.");
    }

    /// <summary>Nearest mode first, then its parents.</summary>
    public static List<ModeConfig> Chain(AuthorizationConfig config, string modeName)
    {
        var result = new List<ModeConfig>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? current = modeName;
        while (!string.IsNullOrWhiteSpace(current))
        {
            if (!seen.Add(current))
                throw new InvalidOperationException($"Mode inheritance cycle involving '{current}'.");
            var mode = config.FindMode(current)
                ?? throw new InvalidOperationException($"Mode '{current}' does not exist.");
            result.Add(mode);
            current = mode.Extends;
        }
        return result;
    }

    public static EffectiveRule Resolve(AuthorizationConfig config, string modeName, string entry)
    {
        if (string.Equals(entry, "ControlStatus", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(entry, "Batch", StringComparison.OrdinalIgnoreCase))
            return new EffectiveRule("allow", BuiltInDelaySeconds, BuiltInApprovalTimeoutSeconds, "deny", "built-in (always allowed)");

        List<ModeConfig> chain;
        try { chain = Chain(config, modeName); }
        catch { return new EffectiveRule("deny", BuiltInDelaySeconds, BuiltInApprovalTimeoutSeconds, "deny", "invalid mode chain"); }

        // Leaf rules only: the same entry resolves through the extends
        // chain, child mode first. There is no mode default permission:
        // no rule means deny. Each field (permission, delay, timeout,
        // on-timeout) resolves independently, falling back to built-in
        // 0/20/deny.
        string? permission = null;
        string source = "no rule (deny)";
        double? delay = null;
        double? timeout = null;
        string? onTimeout = null;
        foreach (var mode in chain)
        {
            if (!mode.Tools.TryGetValue(entry, out var rule))
                continue;
            if (permission is null && rule.Action is not null)
            {
                permission = rule.Action;
                source = $"{mode.Name}: {entry}";
            }
            delay ??= rule.DelaySeconds;
            timeout ??= rule.ApprovalTimeoutSeconds;
            onTimeout ??= rule.OnTimeout;
        }
        permission ??= "deny";

        return new EffectiveRule(permission, delay ?? BuiltInDelaySeconds, timeout ?? BuiltInApprovalTimeoutSeconds, onTimeout ?? "deny", source);
    }

    // Muted text for a blank timing cell: the value that will actually
    // apply after extends inheritance, or the built-in
    // fallback. Display only; a blank cell writes nothing to TOML.
    public static string TimingPlaceholder(
        AuthorizationConfig config, string modeName, string entry, bool delay)
    {
        var resolved = Resolve(config, modeName, entry);
        return FormatDelay(delay ? resolved.DelaySeconds : resolved.ApprovalTimeoutSeconds);
    }

    public static string FormatDelay(double value) =>
        value.ToString("0.###", CultureInfo.InvariantCulture);
}


/// <summary>
/// Editable [server] / [tools] / [control] settings. Unknown keys in those
/// sections are kept as raw lines so saving never drops settings this
/// editor does not know about (ssl files, language, consent countdown,
/// mouse takeover, ...). AuthKey is the exact loaded value; it is never
/// logged and is written back verbatim when untouched.
/// </summary>
internal sealed class ServerSettings
{
    public string Transport { get; set; } = "stdio";
    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 8000;
    public string? AuthKey { get; set; }
    // [server] allow_background; false (default) makes the server
    // refuse a launch with no visible console window.
    public bool AllowBackground { get; set; }
    public List<string> Exclude { get; set; } = [];
    public bool ControlEnabled { get; set; } = true;
    public double IdleTimeoutSeconds { get; set; } = 0.1;
    public string TerminalDefaultShell { get; set; } = "cmd";
    // [terminal] buffer_chars / max_output_chars: retained clean
    // output per terminal session and the default one-response
    // cap, in characters. Edited in units of 10,000 in the GUI.
    // Command records have no count setting: they expire with
    // their output range in the retained buffer.
    public int TerminalBufferChars { get; set; } = 1_000_000;
    public int TerminalMaxOutputChars { get; set; } = 50_000;
    public List<string> UnknownServerLines { get; } = [];
    public List<string> UnknownToolsLines { get; } = [];
    public List<string> UnknownControlLines { get; } = [];
    public List<string> UnknownTerminalLines { get; } = [];

    public static readonly string[] Transports = ["stdio", "sse", "streamable-http"];
    public static readonly string[] TerminalShells = ["cmd", "powershell"];

    // Fresh configs are reachable over HTTP by default and start with
    // the dangerous tools removed from tools/list. Parsing an existing
    // config does not use this factory, so its server values and exclude
    // list are loaded exactly as written.
    public static ServerSettings CreateDefault() => new()
    {
        Transport = "streamable-http",
        Host = "0.0.0.0",
        Port = 8000,
        Exclude = ["Registry", "Process"],
        AllowBackground = false,
    };

    /// <summary>
    /// Remove surrounding single/double quotes typed or saved into a
    /// value, e.g. host = "\"0.0.0.0\"" in TOML or "0.0.0.0" typed
    /// into the Host box. Without this the server tries to resolve a
    /// host name that literally includes the quote characters.
    /// </summary>
    public static string StripSurroundingQuotes(string? value)
    {
        string result = (value ?? "").Trim();
        while (result.Length >= 2 &&
               (result[0] == '"' || result[0] == '\'') &&
               result[^1] == result[0])
            result = result[1..^1].Trim();
        return result;
    }

    public void Normalize()
    {
        Transport = StripSurroundingQuotes(Transport);
        Host = StripSurroundingQuotes(Host);
        TerminalDefaultShell = StripSurroundingQuotes(TerminalDefaultShell)
            .ToLowerInvariant();
    }

    public List<string> Validate()
    {
        var errors = new List<string>();
        if (!Transports.Contains(Transport))
            errors.Add($"server.transport must be one of {string.Join(", ", Transports)}.");
        if (string.IsNullOrWhiteSpace(Host) || Host.Any(char.IsWhiteSpace) ||
            Host.Contains('"') || Host.Contains('\''))
            errors.Add("server.host must be a non-empty host name or address without spaces or quotes.");
        if (Port is < 0 or > 65535)
            errors.Add("server.port must be between 0 and 65535.");
        if (!TerminalShells.Contains(TerminalDefaultShell))
            errors.Add(
                $"terminal.default_shell must be one of {string.Join(", ", TerminalShells)}.");
        if (TerminalBufferChars <= 0 || TerminalBufferChars % 10_000 != 0)
            errors.Add(
                "terminal.buffer_chars must be a positive multiple of 10000 characters.");
        if (TerminalMaxOutputChars <= 0 || TerminalMaxOutputChars % 10_000 != 0)
            errors.Add(
                "terminal.max_output_chars must be a positive multiple of 10000 characters.");
        if (!double.IsFinite(IdleTimeoutSeconds) || IdleTimeoutSeconds <= 0)
            errors.Add("control.idle_timeout_seconds must be a finite positive number.");
        foreach (string tool in Exclude)
            if (string.IsNullOrWhiteSpace(tool))
                errors.Add("tools.exclude entries must be non-empty tool names.");
        return errors;
    }
}

internal static class DefaultPreset
{
    public const string ModeName = "Default";

    // Safe starting point: GUI manipulation takes desktop control,
    // observation and read-only file access are allowed, mutations ask,
    // and Registry is denied outright. Rules are leaf rules only; modal
    // tools have no parent row, so every Tool.mode is explicit here.
    public static ModeConfig CreateMode(string name = ModeName)
    {
        var mode = new ModeConfig { Name = name };
        void Set(string action, params string[] entries)
        {
            foreach (string entry in entries)
                mode.Tools[entry] = new RuleConfig { Action = action };
        }

        Set("allow",
            "App.launch", "App.launch_executable",
            "Snapshot", "Screenshot", "Scrape", "DisplayInventory", "Wait", "WaitFor",
            "FileSystem.read", "FileSystem.list", "FileSystem.search", "FileSystem.info",
            "Process.list", "Clipboard.get", "Notification",
            "Terminal.result", "Terminal.list");
        Set("allow+control",
            "App.resize", "App.switch",
            "Click", "Type", "Scroll", "Move", "Shortcut", "MultiSelect", "MultiEdit");
        Set("ask",
            "FileSystem.write", "FileSystem.copy", "FileSystem.move", "FileSystem.delete",
            "Terminal.open", "Terminal.run",
            "PowerShell", "Process.kill", "Clipboard.set",
            "Terminal.close");
        Set("deny",
            "Registry.get", "Registry.set", "Registry.delete", "Registry.list");
        return mode;
    }
}

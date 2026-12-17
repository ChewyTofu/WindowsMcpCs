using System.Text.Json.Nodes;

namespace WindowsMcpCs.Authorization;

public sealed record AuthDecision(bool Allowed, bool NeedsControl, string? Reason);

/// <summary>
/// Per-tool authorization identical in shape to the Python fork:
/// leaf keys (e.g. FileSystem.write, Terminal.read), values
/// allow / allow+control / ask / ask+control / deny, no rule = deny,
/// ControlStatus and the Batch container are exempt (Batch steps are
/// authorized individually), Terminal.start/send follow the PowerShell
/// rule (command execution is one permission), HashId read commands are
/// allow-by-default only when no rule exists is NOT assumed: HashId uses
/// leaf HashId.&lt;command&gt; and falls back to deny like everything else,
/// except it is exempt when authorization is disabled entirely.
/// ask shows a local approval dialog; timeout is not approval.
/// </summary>
public sealed class AuthorizationGate(ServerConfig config)
{
    private static readonly HashSet<string> HashReadCommands =
        new(StringComparer.Ordinal) { "check", "get", "expand", "new-id" };

    public static string LeafFor(string tool, JsonObject args)
    {
        string Mode() => args["mode"]?.GetValue<string>() ?? "";
        return tool switch
        {
            "FileSystem" => "FileSystem." + Mode(),
            "Clipboard" => "Clipboard." + Mode(),
            "App" => Mode() switch
            {
                "launch" => args["executable"] != null ? "App.launch_executable" : "App.launch",
                "resize" => "App.resize",
                "switch" => "App.switch",
                var m => "App." + m,
            },
            "Terminal" => Mode() switch
            {
                "start" or "send" => "PowerShell",
                var m => "Terminal." + m,
            },
            "HashId" => "HashId." + (args["command"]?.GetValue<string>() ?? ""),
            _ => tool,
        };
    }

    public AuthDecision Authorize(string tool, JsonObject args)
    {
        if (tool is "ControlStatus" or "Batch")
            return new AuthDecision(true, false, null);
        try { config.Reload(); }
        catch (Exception ex)
        {
            return new AuthDecision(false, false,
                $"authorization config unreadable, failing closed: {ex.Message}");
        }
        if (!config.AuthorizationEnabled)
            return new AuthDecision(true, NeedsControlByDefault(tool), null);
        var leaf = LeafFor(tool, args);
        var rule = config.RuleFor(leaf);
        // HashId read-only commands need no permission setting (user decision
        // 2026-12-17): allowed unless an explicit rule says otherwise.
        if (rule == null && tool == "HashId" &&
            HashReadCommands.Contains(args["command"]?.GetValue<string>() ?? ""))
            rule = "allow";
        if (rule == null)
            return new AuthDecision(false, false,
                $"no authorization rule for {leaf} in mode {config.ActiveMode}; denied");
        var control = rule.EndsWith("+control", StringComparison.Ordinal);
        var baseRule = control ? rule[..^"+control".Length] : rule;
        return baseRule switch
        {
            "allow" => new AuthDecision(true, control, null),
            "deny" => new AuthDecision(false, false, $"{leaf} is denied in mode {config.ActiveMode}"),
            "ask" => Ask(leaf, control),
            _ => new AuthDecision(false, false, $"unknown authorization rule '{rule}' for {leaf}; denied"),
        };
    }

    private static bool NeedsControlByDefault(string tool) => tool is
        "Click" or "Type" or "Scroll" or "Move" or "Shortcut" or
        "MultiSelect" or "MultiEdit";

    private AuthDecision Ask(string leaf, bool control)
    {
        if (config.ApprovalDelaySeconds > 0)
            Thread.Sleep(TimeSpan.FromSeconds(config.ApprovalDelaySeconds));
        var approved = ApprovalPrompt.Show(leaf, config.ApprovalTimeoutSeconds);
        return approved
            ? new AuthDecision(true, control, null)
            : new AuthDecision(false, false,
                $"{leaf} was not approved (denied or approval timed out)");
    }
}

/// <summary>Local approval dialog. Timeout counts as not approved.</summary>
internal static class ApprovalPrompt
{
    public static bool Show(string leaf, double timeoutSeconds)
    {
        var result = false;
        var thread = new Thread(() =>
        {
            using var form = new Form
            {
                Text = "Windows-MCP approval",
                Width = 460, Height = 190,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false, MinimizeBox = false,
                StartPosition = FormStartPosition.CenterScreen,
                TopMost = true,
            };
            var label = new Label
            {
                Text = $"Allow this tool call?\n\n{leaf}",
                Dock = DockStyle.Top, Height = 80, Padding = new Padding(12),
            };
            var yes = new Button { Text = "Allow", DialogResult = DialogResult.Yes, Left = 250, Top = 105, Width = 85 };
            var no = new Button { Text = "Deny", DialogResult = DialogResult.No, Left = 345, Top = 105, Width = 85 };
            form.Controls.AddRange([label, yes, no]);
            form.AcceptButton = yes;
            form.CancelButton = no;
            if (timeoutSeconds > 0)
            {
                var timer = new System.Windows.Forms.Timer
                { Interval = (int)(timeoutSeconds * 1000) };
                timer.Tick += (_, _) => { timer.Stop(); form.DialogResult = DialogResult.No; form.Close(); };
                timer.Start();
            }
            result = form.ShowDialog() == DialogResult.Yes;
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return result;
    }
}

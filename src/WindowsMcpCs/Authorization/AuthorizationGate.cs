using System.Text.Json.Nodes;
using WindowsMcpCs.Mcp;

namespace WindowsMcpCs.Authorization;

/// <summary>
/// Outcome of one authorization evaluation. When not allowed,
/// ErrorResult carries the structured denial JSON exactly as the
/// Python gate raises it (code/tool/tool_mode/active_mode/
/// matched_rule/reason).
/// </summary>
public sealed record AuthDecision(bool Allowed, bool NeedsControl,
    string Reason, ToolResult? ErrorResult)
{
    public AuthDecision(bool allowed, bool needsControl, string? reason)
        : this(allowed, needsControl, reason ?? "", null) { }
}

/// <summary>
/// Per-tool authorization identical to the Python fork
/// (tools/control_notifications.py ControlToolGate._authorize):
/// leaf rules, allow/ask/deny, +control only for GUI calls, no rule =
/// deny, ControlStatus and the Batch container always allowed (Batch
/// steps are authorized individually), Terminal.start/send follow the
/// PowerShell rule, ask shows a local approval prompt (click-only,
/// close = deny, timeout per on_timeout), delay runs after approval,
/// and while a prompt is open every other call except ControlStatus
/// is denied immediately (AUTHORIZATION_PROMPT_OPEN). Without
/// [authorization], desktop ownership follows the built-in direct-tool
/// classification. HashId read commands need no rule and write
/// commands follow FileSystem.write (C# addition).
/// </summary>
public sealed class AuthorizationGate(ServerConfig config)
{
    private static readonly HashSet<string> HashReadCommands =
        new(StringComparer.Ordinal) { "check", "get", "expand", "new-id", "render" };

    private readonly object _promptGuard = new();
    private bool _promptOpen;

    /// <summary>True while an approval prompt is open.</summary>
    public bool PromptOpen
    {
        get { lock (_promptGuard) return _promptOpen; }
    }

    /// <summary>Last evaluation, for console logging (py
    /// _last_authorization context var).</summary>
    public (string? ActiveMode, string Decision, string? MatchedRule)
        LastAuthorization { get; private set; } = (null, "-", null);

    public static string LeafFor(string tool, JsonObject args)
    {
        var mode = AuthorizationModel.ToolModeOf(tool, args);
        if (tool is "Terminal" && mode is "start" or "send")
            return "PowerShell";
        if (tool is "HashId" && mode is "update" or "define" or
            "substitute" or "assign" or "convert")
            return "FileSystem.write";
        return mode != null ? $"{tool}.{mode}" : tool;
    }

    private static ToolResult DeniedResult(string code, string tool,
        string? toolMode, string? activeMode, string? matchedRule,
        string reason)
    {
        var payload = new JsonObject
        {
            ["code"] = code,
            ["tool"] = tool,
            ["tool_mode"] = toolMode,
            ["active_mode"] = activeMode,
            ["matched_rule"] = matchedRule,
            ["reason"] = reason,
        };
        return new ToolResult
        {
            IsError = true,
            ErrorCode = code,
            Content =
            {
                ContentBlock.OfText(
                    ToolResult.PyJson(payload)),
            },
        };
    }

    private AuthDecision PromptOpenDenied(string tool) => new(
        false, false, "an authorization prompt is already open",
        new ToolResult
        {
            IsError = true,
            ErrorCode = "AUTHORIZATION_PROMPT_OPEN",
            Content =
            {
                ContentBlock.OfText(ToolResult.PyJson(new JsonObject
                {
                    ["code"] = "AUTHORIZATION_PROMPT_OPEN",
                    ["tool"] = tool,
                    ["reason"] = "an authorization prompt is already open",
                })),
            },
        });

    private bool ClaimPrompt()
    {
        lock (_promptGuard)
        {
            if (_promptOpen) return false;
            _promptOpen = true;
            return true;
        }
    }

    private void ClearPrompt()
    {
        lock (_promptGuard) _promptOpen = false;
    }

    /// <summary>Built-in desktop classification when [authorization] is
    /// absent (py infrastructure/desktop_control.py): only direct GUI
    /// calls require ownership; unknown tools/modes conservatively do.</summary>
    public static bool RequiresControlByDefault(string tool,
        JsonObject? args)
    {
        if (tool == "ControlStatus") return false;
        return DesktopCategory(tool, args) == "direct";
    }

    public static string DesktopCategory(string tool, JsonObject? args)
    {
        switch (tool)
        {
            case "Click" or "Type" or "Scroll" or "Move" or "Shortcut"
                or "MultiSelect" or "MultiEdit":
                return "direct";
            case "PowerShell" or "Terminal" or "Notification":
                return "possible";
            case "FileSystem" or "Registry" or "Snapshot" or "Screenshot"
                or "Scrape" or "Wait" or "WaitFor" or "DisplayInventory"
                or "Batch" or "HashId":
                return "other";
            case "App":
            {
                var mode = AuthorizationModel.ToolModeOf(tool, args);
                return mode switch
                {
                    "launch" or "launch_executable" => "possible",
                    "resize" or "switch" => "direct",
                    _ => "direct",
                };
            }
            case "Process":
            {
                var mode = AuthorizationModel.ToolModeOf(tool, args);
                return mode switch
                {
                    "list" => "other",
                    "kill" => "possible",
                    _ => "direct",
                };
            }
            case "Clipboard":
            {
                var mode = AuthorizationModel.ToolModeOf(tool, args);
                return mode switch
                {
                    "get" => "other",
                    "set" => "possible",
                    _ => "direct",
                };
            }
            default:
                return "direct";
        }
    }

    public async Task<AuthDecision> AuthorizeAsync(string tool,
        JsonObject args, CancellationToken ct = default)
    {
        if (tool != "ControlStatus" && PromptOpen)
        {
            LastAuthorization = (config.ActiveMode, "deny", null);
            return PromptOpenDenied(tool);
        }
        config.Reload();

        if (tool == "Batch")
        {
            LastAuthorization = (config.Authorization?.ActiveMode,
                "allow", "Batch");
            return new AuthDecision(true, false, "");
        }
        if (tool == "ControlStatus")
        {
            LastAuthorization = (config.Authorization?.ActiveMode,
                "allow", "ControlStatus");
            return new AuthDecision(true, false, "");
        }

        if (config.AuthorizationError != null)
        {
            // Fail closed for every tool except ControlStatus until the
            // file is fixed (py AuthorizationManager.decide).
            LastAuthorization = (config.Authorization?.ActiveMode,
                "deny", null);
            var reason = config.AuthorizationError;
            return new AuthDecision(false, true, reason,
                DeniedResult("AUTHORIZATION_DENIED", tool, null,
                    config.Authorization?.ActiveMode, null, reason));
        }

        if (config.Authorization == null)
        {
            LastAuthorization = (null, "default", null);
            return new AuthDecision(true,
                config.ControlEnabled &&
                RequiresControlByDefault(tool, args), "");
        }

        var decision = AuthorizationModel.Resolve(
            config.Authorization, tool, args);

        // HashId read-only commands need no permission setting: allowed
        // unless an explicit rule says otherwise.
        if (tool == "HashId" && decision.MatchedRule == null &&
            decision.ToolMode != null &&
            HashReadCommands.Contains(decision.ToolMode))
        {
            LastAuthorization = (decision.ActiveMode, "allow",
                $"HashId.{decision.ToolMode}");
            return new AuthDecision(true, false, "");
        }

        LastAuthorization = (decision.ActiveMode, decision.Permission,
            decision.MatchedRule);

        if (decision.Action == "deny")
        {
            return new AuthDecision(false,
                decision.RequireDesktopControl, decision.Reason,
                DeniedResult("AUTHORIZATION_DENIED", decision.Tool,
                    decision.ToolMode, decision.ActiveMode,
                    decision.MatchedRule, decision.Reason));
        }

        if (decision.Action == "ask")
        {
            if (!ClaimPrompt())
            {
                return new AuthDecision(false, false,
                    "an authorization prompt is already open",
                    DeniedResult("AUTHORIZATION_PROMPT_OPEN", decision.Tool,
                        decision.ToolMode, decision.ActiveMode,
                        decision.MatchedRule, decision.Reason));
            }
            string answer;
            try
            {
                var request = new ApprovalRequest(
                    decision.Tool,
                    decision.ToolMode,
                    decision.ActiveMode,
                    decision.MatchedRule,
                    AuthorizationModel.SanitizeArguments(args),
                    decision.ApprovalTimeoutSeconds,
                    decision.OnTimeout,
                    decision.DelaySeconds,
                    decision.RequireDesktopControl);
                // Cancelling the MCP call does not close the prompt:
                // keep every other tool denied until it actually
                // returns, then rethrow the cancellation.
                var worker = Task.Run(() => ApprovalPrompt.Show(request));
                try
                {
                    answer = await worker.WaitAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    while (!worker.IsCompleted)
                    {
                        try { await worker; }
                        catch { break; }
                    }
                    throw;
                }
                catch (Exception ex)
                {
                    ConsoleLog.Log("authorization",
                        $"FAIL approval prompt failed: {ex.Message}");
                    answer = "error";
                }
            }
            finally
            {
                ClearPrompt();
            }

            if (answer == "timeout" && decision.OnTimeout == "allow")
            {
                ConsoleLog.Log("tool",
                    $"prompt timeout {decision.Tool} on_timeout=allow (mode={decision.ActiveMode ?? "-"} rule={decision.MatchedRule ?? "-"})");
                answer = "allow";
            }
            else if (answer == "timeout")
            {
                ConsoleLog.Log("tool",
                    $"prompt timeout {decision.Tool} on_timeout=deny (mode={decision.ActiveMode ?? "-"} rule={decision.MatchedRule ?? "-"})");
            }
            if (answer != "allow")
            {
                var code = answer switch
                {
                    "timeout" => "AUTHORIZATION_TIMEOUT",
                    "deny" => "AUTHORIZATION_DENIED",
                    _ => "AUTHORIZATION_UNAVAILABLE",
                };
                return new AuthDecision(false, false, decision.Reason,
                    DeniedResult(code, decision.Tool, decision.ToolMode,
                        decision.ActiveMode, decision.MatchedRule,
                        decision.Reason));
            }
        }

        if (decision.DelaySeconds > 0)
        {
            await Task.Delay(
                TimeSpan.FromSeconds(decision.DelaySeconds), ct);
            // A prompt may have opened while this approved call waited.
            if (PromptOpen) return PromptOpenDenied(tool);
        }

        return new AuthDecision(true,
            config.ControlEnabled && decision.RequireDesktopControl, "");
    }

    /// <summary>Authorize a /files transfer like a FileSystem tool call:
    /// reads decide as FileSystem.read, writes as FileSystem.write,
    /// with the same prompt/delay/prompt-open gate.</summary>
    public Task<AuthDecision> AuthorizeFileAsync(bool write, string path,
        bool overwrite = false, CancellationToken ct = default)
    {
        var args = new JsonObject
        {
            ["mode"] = write ? "write" : "read",
            ["path"] = path,
        };
        if (write) args["overwrite"] = overwrite;
        return AuthorizeAsync("FileSystem", args, ct);
    }

    /// <summary>Sync wrapper kept for existing callers.</summary>
    public AuthDecision Authorize(string tool, JsonObject args) =>
        AuthorizeAsync(tool, args).GetAwaiter().GetResult();
}

public sealed record ApprovalRequest(
    string Tool,
    string? ToolMode,
    string? ActiveMode,
    string? MatchedRule,
    string Arguments,
    double ApprovalTimeoutSeconds,
    string OnTimeout,
    double DelaySeconds,
    bool RequireDesktopControl);

/// <summary>
/// Local approval dialog (py desktop/authorization_prompt.py): only
/// pressing Allow approves — Enter does not (no AcceptButton, buttons
/// do not take focus), closing denies, and a timeout is reported to
/// the caller, which applies on_timeout. approval_timeout_seconds = 0
/// waits indefinitely. Returns allow/deny/timeout/error.
/// </summary>
internal static class ApprovalPrompt
{
    public static string Show(ApprovalRequest request)
    {
        var answer = "deny";
        var thread = new Thread(() =>
        {
            try
            {
                answer = ShowOnStaThread(request);
            }
            catch
            {
                answer = "error";
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join();
        return answer;
    }

    private static string ShowOnStaThread(ApprovalRequest request)
    {
        var timeout = request.ApprovalTimeoutSeconds;
        var delay = request.DelaySeconds;
        var titleTool = request.ToolMode != null
            ? $"{request.Tool}.{request.ToolMode}"
            : request.Tool;

        var answer = "deny";
        using var form = new Form
        {
            Text = "Windows-MCP authorization",
            TopMost = true,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            StartPosition = FormStartPosition.CenterScreen,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(28, 22, 28, 22),
            // No AcceptButton: Enter must never approve.
            AcceptButton = null,
            CancelButton = null,
            KeyPreview = true,
        };
        // Swallow Enter/Escape activation keys entirely.
        form.KeyDown += (_, e) =>
        {
            if (e.KeyCode is Keys.Enter or Keys.Return or Keys.Escape)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
        };

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            AutoSize = true,
        };
        layout.Controls.Add(new Label
        {
            Text = $"Allow this {titleTool} call?",
            Font = new Font("Segoe UI", 14, FontStyle.Bold),
            AutoSize = true,
        });
        var details = new List<string>
        {
            $"Mode: {request.ActiveMode ?? "-"}",
            $"Rule: {request.MatchedRule ?? "mode default"}",
        };
        if (delay > 0)
            details.Add($"Runs {delay:g} s after approval.");
        if (timeout > 0)
            details.Add($"No answer in {timeout:g} s: {request.OnTimeout}.");
        else
            details.Add("Waits until you answer.");
        layout.Controls.Add(new Label
        {
            Text = string.Join("\n", details),
            Font = new Font("Segoe UI", 10),
            AutoSize = true,
            Margin = new Padding(0, 8, 0, 8),
        });
        layout.Controls.Add(new TextBox
        {
            Text = request.Arguments,
            Font = new Font("Consolas", 9),
            Multiline = true,
            ReadOnly = true,
            WordWrap = true,
            ScrollBars = ScrollBars.Vertical,
            Width = 640,
            Height = 200,
            TabStop = false,
        });
        var countdown = new Label
        {
            Font = new Font("Segoe UI", 10),
            ForeColor = Color.FromArgb(0x55, 0x55, 0x55),
            AutoSize = true,
            Margin = new Padding(0, 8, 0, 2),
        };
        layout.Controls.Add(countdown);

        var buttons = new FlowLayoutPanel
        {
            AutoSize = true,
            Anchor = AnchorStyles.None,
        };
        foreach (var (label, value) in new[]
                 { ("Allow", "allow"), ("Deny", "deny") })
        {
            var button = new Button
            {
                Text = label,
                Width = 110,
                Height = 32,
                Font = new Font("Segoe UI", 10),
                TabStop = false, // takefocus=0 in the original
                Margin = new Padding(8, 0, 8, 0),
            };
            var captured = value;
            button.Click += (_, _) =>
            {
                answer = captured;
                form.Close();
            };
            buttons.Controls.Add(button);
        }
        layout.Controls.Add(buttons);
        form.Controls.Add(layout);
        form.FormClosing += (_, _) =>
        {
            // Closing the window denies (answer stays "deny" unless a
            // button set it).
        };

        if (timeout > 0)
        {
            var left = timeout;
            countdown.Text = $"{left:g} s left";
            var timer = new System.Windows.Forms.Timer { Interval = 250 };
            timer.Tick += (_, _) =>
            {
                left -= 0.25;
                if (left <= 0)
                {
                    timer.Stop();
                    answer = "timeout";
                    form.Close();
                    return;
                }
                countdown.Text = $"{left:g} s left";
            };
            timer.Start();
        }

        form.ShowDialog();
        return answer;
    }
}

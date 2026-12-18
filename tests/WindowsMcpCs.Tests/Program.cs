using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using WindowsMcpCs.Authorization;
using WindowsMcpCs.Mcp;
using WindowsMcpCs.Tools;
using WindowsMcpCs.Tests;

// Minimal test runner (no external packages): prints PASS/FAIL per case,
// exit code = number of failures.
var failures = 0;
void Check(string name, bool condition, string detail = "")
{
    Console.WriteLine($"{(condition ? "PASS" : "FAIL")} {name} {detail}");
    if (!condition) failures++;
}

var tmp = Directory.CreateDirectory(
    Path.Combine(Path.GetTempPath(), "windowsmcpcs-tests-" + Guid.NewGuid().ToString("N")));
try
{
    // Config parsing + authorization inheritance
    var configPath = Path.Combine(tmp.FullName, "config.toml");
    File.WriteAllText(configPath, """
        [server]
        transport = "streamable-http"
        host = "0.0.0.0"
        port = 8123
        auth_key = "test-key"

        [tools]
        exclude = ["Process", "Registry"]

        [authorization]
        active_mode = "Development"

        [authorization.modes.Default.tools]
        PowerShell = "ask"
        Click = "allow+control"
        "FileSystem.read" = "allow"
        "Registry.get" = "deny"

        [authorization.modes.Development]
        extends = "Default"

        [authorization.modes.Development.tools]
        PowerShell = "allow"
        WaitFor = "allow"
        "Terminal.result" = "allow"
        "Terminal.list" = "allow"
        """);
    var config = ServerConfig.Load(configPath);
    Check("config port", config.Port == 8123);
    Check("config exclude", config.Exclude.Contains("Registry"));
    Check("auth child wins", config.RuleFor("PowerShell") == "allow");
    Check("auth inherited", config.RuleFor("FileSystem.read") == "allow");
    Check("auth unknown leaf null", config.RuleFor("Nope") == null);

    var gate = new AuthorizationGate(config);
    Check("gate allow", gate.Authorize("PowerShell", new JsonObject()).Allowed);
    Check("gate control flag",
        gate.Authorize("Click", new JsonObject()) is { Allowed: true, NeedsControl: true });
    Check("gate no-rule deny", !gate.Authorize("Scrape", new JsonObject()).Allowed);
    Check("gate terminal follows powershell",
        gate.Authorize("Terminal", new JsonObject { ["mode"] = "open" }).Allowed);
    Check("gate hashid read exempt",
        gate.Authorize("HashId", new JsonObject { ["command"] = "check" }).Allowed);
    Check("gate hashid write denied without FileSystem.write",
        !gate.Authorize("HashId", new JsonObject { ["command"] = "update" }).Allowed);
    Check("leaf hashid write is filesystem write",
        AuthorizationGate.LeafFor("HashId",
            new JsonObject { ["command"] = "update" }) == "FileSystem.write");
    Check("gate terminal result allowed by its rule",
        gate.Authorize("Terminal", new JsonObject { ["mode"] = "result" }).Allowed);
    Check("leaf filesystem", AuthorizationGate.LeafFor("FileSystem",
        new JsonObject { ["mode"] = "write" }) == "FileSystem.write");

    // Tool definitions cover the Python tool set plus HashId
    var dispatcher = new ToolDispatcher(config);
    var names = dispatcher.VisibleTools()
        .Select(t => t!["name"]!.GetValue<string>()).ToHashSet();
    foreach (var expected in new[]
             {
                 "ControlStatus", "Batch", "App", "DisplayInventory", "PowerShell",
                 "FileSystem", "Snapshot", "Screenshot", "Click", "Type", "Scroll",
                 "Move", "Shortcut", "Wait", "WaitFor", "Scrape", "MultiSelect",
                 "MultiEdit", "Clipboard", "Notification", "Terminal", "HashId",
             })
        Check($"tool present {expected}", names.Contains(expected));
    var allNames = ToolDispatcher.ToolDefinitions()
        .Select(t => t!["name"]!.GetValue<string>()).ToHashSet();
    Check("tool definitions include Process and Registry",
        allNames.Contains("Process") && allNames.Contains("Registry"));
    Check("excluded tools hidden case-insensitively",
        !names.Contains("Process") && !names.Contains("Registry"));

    // FileSystem round trip + missing path body convention
    var file = Path.Combine(tmp.FullName, "a.txt");
    var write = await dispatcher.CallAsync("FileSystem", new JsonObject
    { ["mode"] = "write", ["path"] = file, ["content"] = "hello" });
    // FileSystem.write has no rule in this config: must be denied.
    Check("filesystem write denied without rule", write.IsError, write.PlainText());
    File.WriteAllText(file, "hello world");
    var read = await dispatcher.CallAsync("FileSystem", new JsonObject
    { ["mode"] = "read", ["path"] = file });
    Check("filesystem read", read.PlainText().Contains("hello world") && read.PlainText().Contains("File:"), read.PlainText());
    var missing = await dispatcher.CallAsync("FileSystem", new JsonObject
    { ["mode"] = "read", ["path"] = Path.Combine(tmp.FullName, "nope.txt") });
    Check("filesystem missing body",
        missing.PlainText().StartsWith("Error: File not found:"), missing.PlainText());

    // PowerShell execution
    var ps = await dispatcher.CallAsync("PowerShell", new JsonObject
    { ["command"] = "Write-Output 42" });
    Check("powershell output", ps.PlainText().Contains("42"), ps.PlainText());
    Check("powershell status", ps.PlainText().Contains("Status Code: 0"));

    // Batch: sequential, expect, skipped after failure
    var batch = await dispatcher.CallAsync("Batch", new JsonObject
    {
        ["calls"] = new JsonArray
        {
            new JsonObject
            {
                ["name"] = "PowerShell",
                ["arguments"] = new JsonObject { ["command"] = "Write-Output ok" },
                ["expect"] = new JsonObject { ["contains"] = "ok" },
            },
            new JsonObject
            {
                ["name"] = "PowerShell",
                ["arguments"] = new JsonObject { ["command"] = "Write-Output nope" },
                ["expect"] = new JsonObject { ["contains"] = "missing" },
            },
            new JsonObject
            {
                ["name"] = "PowerShell",
                ["arguments"] = new JsonObject { ["command"] = "Write-Output later" },
            },
        },
    });
    var results = JsonNode.Parse(batch.PlainText())!["results"]!.AsArray();
    Check("batch step0 ok", results[0]!["status"]!.GetValue<string>() == "ok");
    Check("batch step1 expect mismatch is error",
        results[1]!["status"]!.GetValue<string>() == "error" &&
        results[1]!["error"]!["code"]!.GetValue<string>() ==
        "EXPECT_MISMATCH");
    Check("batch step2 skipped",
        results[2]!["status"]!.GetValue<string>() == "skipped");

    // Terminal session keeps state; name IS the session_id, and open
    // reuses a running session by default instead of piling up.
    var start = await dispatcher.CallAsync("Terminal", new JsonObject
    { ["mode"] = "open", ["shell"] = "cmd", ["name"] = "cs-test",
      ["visible"] = false });
    var sessionId = JsonNode.Parse(start.PlainText())!["session_id"]!
        .GetValue<string>();
    Check("terminal name is session_id", sessionId == "cs-test", start.PlainText());
    var dup = await dispatcher.CallAsync("Terminal", new JsonObject
    { ["mode"] = "open", ["shell"] = "cmd", ["name"] = "cs-test",
      ["visible"] = false });
    Check("terminal duplicate name reuses",
        !dup.IsError && dup.PlainText().Contains("\"reused\": true"),
        dup.PlainText());
    var dupNoReuse = await dispatcher.CallAsync("Terminal", new JsonObject
    { ["mode"] = "open", ["shell"] = "cmd", ["name"] = "cs-test",
      ["visible"] = false, ["reuse"] = false });
    Check("terminal duplicate name reuse=false error",
        dupNoReuse.IsError &&
        dupNoReuse.PlainText().Contains("already running"),
        dupNoReuse.PlainText());
    var unknown = await dispatcher.CallAsync("Terminal", new JsonObject
    { ["mode"] = "result", ["session_id"] = "no-such",
      ["timeout_seconds"] = 0.0 });
    Check("terminal unknown session error",
        unknown.IsError && unknown.PlainText().Contains("no terminal session"),
        unknown.PlainText());
    await dispatcher.CallAsync("Terminal", new JsonObject
    {
        ["mode"] = "run", ["session_id"] = sessionId,
        ["command"] = "set WMCS_TEST=alive", ["wait_seconds"] = 0.5,
    });
    var echo = await dispatcher.CallAsync("Terminal", new JsonObject
    {
        ["mode"] = "run", ["session_id"] = sessionId,
        ["command"] = "echo %WMCS_TEST%", ["wait_seconds"] = 0.5,
    });
    Check("terminal state kept", echo.PlainText().Contains("alive"), echo.PlainText());
    var unnamed = await dispatcher.CallAsync("Terminal", new JsonObject
    { ["mode"] = "open", ["shell"] = "cmd", ["visible"] = false,
      ["owner"] = "unnamed-check" });
    var unnamedId = JsonNode.Parse(unnamed.PlainText())!["session_id"]!
        .GetValue<string>();
    Check("terminal unnamed id is 12 hex",
        System.Text.RegularExpressions.Regex.IsMatch(unnamedId, "^[0-9a-f]{12}$"),
        unnamed.PlainText());

    // Interactive sessions were removed (breaking change): the old
    // window_mode='interactive' is a clear error, the default window
    // is the visible one-way mirror, and status carries no helper
    // fields. These replace the removed interactive/helper cases.
    var interactiveRejected = await dispatcher.CallAsync("Terminal",
        new JsonObject
        {
            ["mode"] = "open", ["shell"] = "cmd",
            ["name"] = "cs-interactive-rejected",
            ["window_mode"] = "interactive",
        });
    Check("terminal interactive window_mode removed",
        interactiveRejected.IsError &&
        interactiveRejected.PlainText().Contains("interactive") &&
        interactiveRejected.PlainText().Contains("removed"),
        interactiveRejected.PlainText());
    var defaultStart = await dispatcher.CallAsync("Terminal", new JsonObject
    {
        ["mode"] = "open", ["shell"] = "cmd", ["name"] = "cs-default-mirror",
    });
    var defaultStatus = JsonNode.Parse(defaultStart.PlainText())!;
    Check("terminal default visible mirror, no helper fields",
        defaultStatus["visible"]!.GetValue<bool>() &&
        defaultStatus["viewer_pid"] != null &&
        defaultStatus["window_mode"] == null &&
        defaultStatus["helper_pid"] == null &&
        defaultStatus["helper_alive"] == null,
        defaultStart.PlainText());
    await dispatcher.CallAsync("Terminal", new JsonObject
    { ["mode"] = "close", ["session_id"] = "cs-default-mirror" });
    var mirrorStart = await dispatcher.CallAsync("Terminal", new JsonObject
    {
        ["mode"] = "open", ["shell"] = "cmd", ["name"] = "cs-mirror-check",
        ["visible"] = false, ["window_mode"] = "mirror",
    });
    var mirrorStatus = JsonNode.Parse(mirrorStart.PlainText())!;
    Check("terminal mirror compat arg, visible=false hidden",
        mirrorStatus["visible"]!.GetValue<bool>() == false,
        mirrorStart.PlainText());

    // A long send on one session blocks neither another session nor
    // another tool; the other calls finish first.
    var parallelStart = await dispatcher.CallAsync("Terminal", new JsonObject
    {
        ["mode"] = "open", ["shell"] = "cmd", ["name"] = "cs-parallel",
        ["visible"] = false,
    });
    Check("terminal parallel session open", !parallelStart.IsError,
        parallelStart.PlainText());
    var longSendTask = dispatcher.CallAsync("Terminal", new JsonObject
    {
        ["mode"] = "run", ["session_id"] = sessionId,
        ["command"] = "ping -n 4 127.0.0.1 >nul & echo dispatcher-long-done",
        ["timeout_seconds"] = 30.0,
    });
    var otherSend = await dispatcher.CallAsync("Terminal", new JsonObject
    {
        ["mode"] = "run", ["session_id"] = "cs-parallel",
        ["command"] = "echo dispatcher-other-done",
        ["timeout_seconds"] = 30.0,
    });
    var otherTool = await dispatcher.CallAsync("FileSystem", new JsonObject
    { ["mode"] = "read", ["path"] = file });
    Check("terminal long send blocks neither session nor tool",
        !otherSend.IsError &&
        otherSend.PlainText().Contains("dispatcher-other-done") &&
        !otherTool.IsError && !longSendTask.IsCompleted,
        otherSend.PlainText());
    var longSend = await longSendTask;
    Check("terminal long send eventually completes",
        !longSend.IsError &&
        longSend.PlainText().Contains("dispatcher-long-done"),
        longSend.PlainText());
    // wait mode through the dispatcher recovers a past completion.
    var waitResult = await dispatcher.CallAsync("Terminal", new JsonObject
    {
        ["mode"] = "result", ["session_id"] = sessionId,
        ["offset"] = 0, ["timeout_seconds"] = 0.0,
    });
    Check("terminal result mode through dispatcher",
        !waitResult.IsError &&
        waitResult.PlainText().Contains("\"completed\": true"),
        waitResult.PlainText());
    await dispatcher.CallAsync("Terminal", new JsonObject
    { ["mode"] = "close", ["session_id"] = "cs-parallel" });
    await dispatcher.CallAsync("Terminal", new JsonObject
    { ["mode"] = "close", ["session_id"] = "cs-mirror-check" });

    // WaitFor: original five conditions, aliases, validation wording.
    Check("waitfor alias focused",
        SystemTools.NormalizeWaitForCondition("focused", null, null, 10, 0.25)
            == "focused_element");
    var badCond = await dispatcher.CallAsync("WaitFor", new JsonObject
    { ["condition"] = "window_exists", ["text"] = "x", ["timeout"] = 1 });
    Check("waitfor invented condition rejected",
        badCond.IsError && badCond.PlainText().Contains("condition must be one of"),
        badCond.PlainText());
    var activeMiss = await dispatcher.CallAsync("WaitFor", new JsonObject
    {
        ["condition"] = "active_window",
        ["text"] = "no-such-window-xyz", ["timeout"] = 0.5, ["interval"] = 0.25,
    });
    Check("waitfor active_window implemented",
        activeMiss.IsError && activeMiss.PlainText().Contains("active window was"),
        activeMiss.PlainText());
    var focusedMiss = await dispatcher.CallAsync("WaitFor", new JsonObject
    {
        ["condition"] = "focused_element",
        ["text"] = "no-such-element-xyz", ["timeout"] = 0.5, ["interval"] = 0.25,
    });
    Check("waitfor focused_element implemented",
        focusedMiss.IsError &&
        focusedMiss.PlainText().Contains("matching focused element was absent"),
        focusedMiss.PlainText());
    // Terminal.close has no rule here; close through a fresh dispatcher would
    // still deny, so just verify denial is reported, session dies with process.
    var close = await dispatcher.CallAsync("Terminal", new JsonObject
    { ["mode"] = "close", ["session_id"] = sessionId });
    Check("terminal close denied without rule", close.IsError);

    // HashId module through the tool (read command, empty registry)
    var registry = Path.Combine(tmp.FullName, "hash-registry");
    Directory.CreateDirectory(registry);
    File.WriteAllText(Path.Combine(registry, "config.json"),
        "{\"repositories\":{}}");
    var hash = await dispatcher.CallAsync("HashId", new JsonObject
    {
        ["command"] = "new-id", ["registry_root"] = registry,
        ["args"] = new JsonArray(),
    });
    Check("hashid new-id", !hash.IsError &&
          System.Text.RegularExpressions.Regex.IsMatch(
              hash.PlainText().Trim(), "^[0-9a-f]{6}$"), hash.PlainText());

    // HTML stripping for Scrape
    Check("strip html", SystemTools.StripHtml(
        "<html><script>x</script><p>Hello &amp; bye</p></html>").Contains("Hello & bye"));
}
finally
{
    try { tmp.Delete(recursive: true); } catch { }
}

failures += HashIdTests.Run();
failures += CoreTests.Run();
failures += SystemTests.Run();
failures += DesktopTests.Run();
failures += ControlTests.Run();

Console.WriteLine(failures == 0 ? "ALL TESTS PASSED" : $"{failures} FAILURES");
return failures;

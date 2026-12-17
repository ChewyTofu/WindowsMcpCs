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
        "Terminal.status" = "allow"
        "Terminal.read" = "allow"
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
        gate.Authorize("Terminal", new JsonObject { ["mode"] = "start" }).Allowed);
    Check("gate hashid read exempt",
        gate.Authorize("HashId", new JsonObject { ["command"] = "check" }).Allowed);
    Check("gate hashid write denied without FileSystem.write",
        !gate.Authorize("HashId", new JsonObject { ["command"] = "update" }).Allowed);
    Check("leaf hashid write is filesystem write",
        AuthorizationGate.LeafFor("HashId",
            new JsonObject { ["command"] = "update" }) == "FileSystem.write");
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

    // Terminal session keeps state; name IS the session_id (original
    // Python tools/terminal.py semantics), duplicate running name errors.
    var start = await dispatcher.CallAsync("Terminal", new JsonObject
    { ["mode"] = "start", ["shell"] = "cmd", ["name"] = "cs-test" });
    var sessionId = JsonNode.Parse(start.PlainText())!["session_id"]!
        .GetValue<string>();
    Check("terminal name is session_id", sessionId == "cs-test", start.PlainText());
    var dup = await dispatcher.CallAsync("Terminal", new JsonObject
    { ["mode"] = "start", ["shell"] = "cmd", ["name"] = "cs-test" });
    Check("terminal duplicate name error",
        dup.IsError && dup.PlainText().Contains("already running"), dup.PlainText());
    var unknown = await dispatcher.CallAsync("Terminal", new JsonObject
    { ["mode"] = "status", ["session_id"] = "no-such" });
    Check("terminal unknown session error",
        unknown.IsError && unknown.PlainText().Contains("no terminal session"),
        unknown.PlainText());
    await dispatcher.CallAsync("Terminal", new JsonObject
    {
        ["mode"] = "send", ["session_id"] = sessionId,
        ["command"] = "set WMCS_TEST=alive", ["wait_seconds"] = 0.5,
    });
    var echo = await dispatcher.CallAsync("Terminal", new JsonObject
    {
        ["mode"] = "send", ["session_id"] = sessionId,
        ["command"] = "echo %WMCS_TEST%", ["wait_seconds"] = 0.5,
    });
    Check("terminal state kept", echo.PlainText().Contains("alive"), echo.PlainText());
    var unnamed = await dispatcher.CallAsync("Terminal", new JsonObject
    { ["mode"] = "start", ["shell"] = "cmd" });
    var unnamedId = JsonNode.Parse(unnamed.PlainText())!["session_id"]!
        .GetValue<string>();
    Check("terminal unnamed id is 12 hex",
        System.Text.RegularExpressions.Regex.IsMatch(unnamedId, "^[0-9a-f]{12}$"),
        unnamed.PlainText());

    // window_mode='interactive' alone implies visible=true; explicit
    // visible=false + interactive conflicts. Resolution is checked
    // directly so no real console window opens in tests.
    var conflict = await dispatcher.CallAsync("Terminal", new JsonObject
    {
        ["mode"] = "start", ["shell"] = "cmd", ["name"] = "cs-conflict",
        ["visible"] = false, ["window_mode"] = "interactive",
    });
    Check("terminal interactive + visible=false conflicts",
        conflict.IsError && conflict.PlainText().Contains("conflicts with visible=false"),
        conflict.PlainText());
    Check("terminal interactive implies visible",
        TerminalSessions.ResolveVisible("interactive", null));
    Check("terminal mirror omitted visible stays hidden",
        !TerminalSessions.ResolveVisible("mirror", null));
    Check("terminal mirror visible=true stays visible",
        TerminalSessions.ResolveVisible("mirror", true));
    var mirrorStart = await dispatcher.CallAsync("Terminal", new JsonObject
    {
        ["mode"] = "start", ["shell"] = "cmd", ["name"] = "cs-mirror-check",
        ["window_mode"] = "mirror",
    });
    var mirrorStatus = JsonNode.Parse(mirrorStart.PlainText())!;
    Check("terminal mirror without visible stays hidden",
        mirrorStatus["visible"]!.GetValue<bool>() == false &&
        mirrorStatus["window_mode"]!.GetValue<string>() == "mirror",
        mirrorStart.PlainText());
    await dispatcher.CallAsync("Terminal", new JsonObject
    { ["mode"] = "close", ["session_id"] = "cs-mirror-check" });

    // Interactive session: send must reach the shell through the console
    // helper (regression: helper died at startup, send got
    // 'The pipe is being closed.').
    var interactiveStart = await dispatcher.CallAsync("Terminal", new JsonObject
    {
        ["mode"] = "start", ["shell"] = "cmd", ["name"] = "cs-interactive-check",
        ["window_mode"] = "interactive",
    });
    Check("terminal interactive start ok", !interactiveStart.IsError,
        interactiveStart.PlainText());
    await Task.Delay(1500);
    var interactiveSend = await dispatcher.CallAsync("Terminal", new JsonObject
    {
        ["mode"] = "send", ["session_id"] = "cs-interactive-check",
        ["command"] = "echo INTERACTIVE_ALIVE", ["wait_seconds"] = 3.0,
    });
    Check("terminal interactive send reaches shell",
        !interactiveSend.IsError &&
        interactiveSend.PlainText().Contains("INTERACTIVE_ALIVE"),
        interactiveSend.PlainText());

    // Simulate the person typing "df" on the prompt without Enter,
    // then send: every injection flushes queued keys and clears the
    // prompt line first, so the command must not become "dfecho".
    var shellPid = JsonNode.Parse(interactiveStart.PlainText())!["pid"]!
        .GetValue<int>();
    var typeScript = $$"""
        $src = @'
        using System;
        using System.Runtime.InteropServices;
        public static class Typer
        {
            [DllImport("kernel32.dll")] static extern bool FreeConsole();
            [DllImport("kernel32.dll", SetLastError = true)]
            static extern bool AttachConsole(uint pid);
            [DllImport("kernel32.dll", CharSet = CharSet.Unicode,
                SetLastError = true)]
            static extern IntPtr CreateFileW(string name, uint access,
                uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);
            [StructLayout(LayoutKind.Explicit)]
            struct InputRecord
            {
                [FieldOffset(0)] public ushort EventType;
                [FieldOffset(4)] public int KeyDown;
                [FieldOffset(8)] public ushort Repeat;
                [FieldOffset(10)] public ushort Vk;
                [FieldOffset(12)] public ushort Scan;
                [FieldOffset(14)] public char UnicodeChar;
                [FieldOffset(16)] public uint Control;
            }
            [DllImport("kernel32.dll", SetLastError = true)]
            static extern bool WriteConsoleInputW(IntPtr handle,
                InputRecord[] records, uint len, out uint written);
            public static int Run(int pid, string text)
            {
                FreeConsole();
                if (!AttachConsole((uint)pid)) return 1;
                var hin = CreateFileW("CONIN$", 0xC0000000, 3,
                    IntPtr.Zero, 3, 0, IntPtr.Zero);
                var records = new InputRecord[text.Length * 2];
                var i = 0;
                foreach (var ch in text)
                    foreach (var down in new[] { true, false })
                        records[i++] = new InputRecord
                        {
                            EventType = 1, KeyDown = down ? 1 : 0,
                            Repeat = 1, UnicodeChar = ch,
                        };
                uint written;
                return WriteConsoleInputW(hin, records,
                    (uint)records.Length, out written) ? 0 : 2;
            }
        }
        '@
        Add-Type -TypeDefinition $src
        exit [Typer]::Run({{shellPid}}, 'df')
        """;
    var typer = Process.Start(new ProcessStartInfo(
        Path.Combine(Environment.GetEnvironmentVariable("SystemRoot")
            ?? @"C:\Windows", "System32", "WindowsPowerShell", "v1.0",
            "powershell.exe"),
        "-NoProfile -EncodedCommand " + Convert.ToBase64String(
            Encoding.Unicode.GetBytes(typeScript)))
    { UseShellExecute = false, CreateNoWindow = true })!;
    await typer.WaitForExitAsync();
    await Task.Delay(800);
    var cleanSend = await dispatcher.CallAsync("Terminal", new JsonObject
    {
        ["mode"] = "send", ["session_id"] = "cs-interactive-check",
        ["command"] = "echo CLEAN_AFTER_TYPING", ["wait_seconds"] = 3.0,
    });
    Check("terminal interactive send clears typed input",
        typer.ExitCode == 0 && !cleanSend.IsError &&
        cleanSend.PlainText().Contains("CLEAN_AFTER_TYPING") &&
        !cleanSend.PlainText().Contains("dfecho") &&
        !cleanSend.PlainText().Contains("not recognized"),
        $"typer={typer.ExitCode} " + cleanSend.PlainText());
    await dispatcher.CallAsync("Terminal", new JsonObject
    { ["mode"] = "close", ["session_id"] = "cs-interactive-check" });

    // Dead interactive helper: the shell can outlive its console helper,
    // and then send cannot reach it. Status must not report such a
    // session as alive, and the errors must name the recovery (close,
    // then start again). Direct TerminalSessions use so close is not
    // blocked by this config's missing Terminal.close rule.
    var deadHelperSessions = new TerminalSessions();
    var deadHelper = deadHelperSessions.Start(
        "cmd", null, "cs-dead-helper", windowMode: "interactive");
    await Task.Delay(1500);
    var helperPid = TerminalSessions.Status(deadHelper)["helper_pid"]!
        .GetValue<int>();
    using (var helperProc = Process.GetProcessById(helperPid))
    {
        helperProc.Kill();
        await helperProc.WaitForExitAsync();
    }
    await Task.Delay(300);
    var deadStatus = TerminalSessions.Status(deadHelper);
    Check("terminal dead helper not alive",
        deadStatus["alive"]!.GetValue<bool>() == false &&
        deadStatus["helper_alive"]!.GetValue<bool>() == false,
        deadStatus.ToJsonString());
    var deadSendError = "";
    try { TerminalSessions.Write(deadHelper, "echo nope"); }
    catch (ArgumentException ex) { deadSendError = ex.Message; }
    Check("terminal dead helper send names recovery",
        deadSendError.Contains("helper") && deadSendError.Contains("close"),
        deadSendError);
    var deadDupError = "";
    try
    {
        deadHelperSessions.Start(
            "cmd", null, "cs-dead-helper", windowMode: "interactive");
    }
    catch (ArgumentException ex) { deadDupError = ex.Message; }
    Check("terminal dead helper duplicate start names recovery",
        deadDupError.Contains("helper") && deadDupError.Contains("close"),
        deadDupError);
    deadHelperSessions.Close("cs-dead-helper");
    var revived = deadHelperSessions.Start(
        "cmd", null, "cs-dead-helper", windowMode: "interactive");
    await Task.Delay(1500);
    var revivedStatus = TerminalSessions.Status(revived);
    Check("terminal dead helper close then start revives",
        revivedStatus["alive"]!.GetValue<bool>() &&
        revivedStatus["helper_alive"]!.GetValue<bool>(),
        revivedStatus.ToJsonString());
    deadHelperSessions.Close("cs-dead-helper");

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

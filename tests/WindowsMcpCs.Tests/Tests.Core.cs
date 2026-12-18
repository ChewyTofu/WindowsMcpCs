using System.Text.Json.Nodes;
using WindowsMcpCs;
using WindowsMcpCs.Authorization;
using WindowsMcpCs.Files;
using WindowsMcpCs.Mcp;
using WindowsMcpCs.Tools;

/// <summary>
/// Core-area tests: TOML parsing/validation, authorization model and
/// gate, Args coercions, ToolResult shape, Killable termination,
/// schema validation, tool filtering, and Batch semantics. No
/// interactive desktop required (no ask prompts are triggered).
/// </summary>
public static class CoreTests
{
    private static int _failures;

    private static void Check(string name, bool condition,
        string detail = "")
    {
        Console.WriteLine($"{(condition ? "PASS" : "FAIL")} core: {name} {detail}");
        if (!condition) _failures++;
    }

    private static void Throws(string name, Action action,
        string? messageContains = null)
    {
        try
        {
            action();
            Check(name, false, "did not throw");
        }
        catch (Exception ex)
        {
            Check(name,
                messageContains == null ||
                ex.Message.Contains(messageContains),
                ex.Message);
        }
    }

    public static int Run()
    {
        _failures = 0;
        var tmp = Directory.CreateDirectory(Path.Combine(
            Path.GetTempPath(),
            "windowsmcpcs-core-tests-" + Guid.NewGuid().ToString("N")));
        try
        {
            TomlTests();
            ConfigTests(tmp.FullName);
            AuthorizationTests(tmp.FullName);
            ArgsTests();
            ToolResultTests();
            KillableTests().GetAwaiter().GetResult();
            DispatcherTests(tmp.FullName).GetAwaiter().GetResult();
            Check("files normalize path",
                FilesEndpoint.NormalizePath("C:/a/b/") ==
                "C:" + Path.DirectorySeparatorChar + "a" +
                Path.DirectorySeparatorChar + "b");
        }
        finally
        {
            try { tmp.Delete(recursive: true); } catch { }
        }
        return _failures;
    }

    private static void TomlTests()
    {
        var doc = Toml.Parse("""
            # comment
            title = "a \"quoted\" \\ path"
            literal = 'C:\Users\test'
            count = 1_000
            hex = 0xFF
            ratio = 1.5e3
            flag = true
            when = 1979-05-27T07:32:00Z
            list = [
              "one", # trailing comment
              'two',
            ]
            [server]
            host = "0.0.0.0"
            [authorization.modes.Default.tools]
            "FileSystem.read" = { action = "ask", delay_seconds = 2, on_timeout = "allow" }
            dotted.key = "value"
            """);
        Check("toml basic string escapes",
            doc["title"] as string == "a \"quoted\" \\ path");
        Check("toml literal string",
            doc["literal"] as string == @"C:\Users\test");
        Check("toml underscore int", doc["count"] is 1000L);
        Check("toml hex int", doc["hex"] is 255L);
        Check("toml float", doc["ratio"] is 1500.0);
        Check("toml bool", doc["flag"] is true);
        Check("toml datetime", doc["when"] is TomlDateTime);
        Check("toml multiline array",
            doc["list"] is List<object?> { Count: 2 });
        var tools = (Dictionary<string, object?>)
            ((Dictionary<string, object?>)
                ((Dictionary<string, object?>)
                    ((Dictionary<string, object?>)doc["authorization"]!)
                    ["modes"]!)["Default"]!)["tools"]!;
        var rule = (Dictionary<string, object?>)tools["FileSystem.read"]!;
        Check("toml inline table", rule["action"] as string == "ask" &&
                                   rule["delay_seconds"] is 2L);
        Check("toml dotted key",
            ((Dictionary<string, object?>)tools["dotted"]!)["key"]
                as string == "value");
        Throws("toml duplicate key rejected",
            () => Toml.Parse("a = 1\na = 2"), "duplicate");
        Throws("toml duplicate table rejected",
            () => Toml.Parse("[a]\nb = 1\n[a]\nc = 2"), "duplicate");
        Throws("toml invalid value rejected",
            () => Toml.Parse("a = nope"), "invalid value");
        Throws("toml unterminated string rejected",
            () => Toml.Parse("a = \"oops"), "unterminated");
        var multiline = Toml.Parse("a = \"\"\"\nline1\nline2\"\"\"");
        Check("toml multiline string",
            multiline["a"] as string == "line1\nline2");
    }

    private static string WriteConfig(string dir, string name, string text)
    {
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, text);
        return path;
    }

    private static void ConfigTests(string dir)
    {
        var defaults = ServerConfig.Load(Path.Combine(dir, "missing.toml"));
        Check("config defaults stdio/localhost/8000",
            defaults.Transport == "stdio" && defaults.Host == "localhost" &&
            defaults.Port == 8000 && !defaults.AuthorizationPresent &&
            defaults.ControlEnabled &&
            defaults.ControlIdleTimeoutSeconds == 0.1 &&
            defaults.DefaultShell == "cmd" &&
            !defaults.AllowBackground);
        Check("config allow_background loaded",
            ServerConfig.Load(WriteConfig(dir, "bg.toml",
                "[server]\nallow_background = true\n"))
                .AllowBackground);
        Throws("config allow_background type rejected", () =>
            ServerConfig.Load(WriteConfig(dir, "badbg.toml",
                "[server]\nallow_background = \"yes\"\n")),
            "server.allow_background");
        Check("background: no console is background",
            BackgroundGuard.IsBackground(false, false, false, false, false));
        Check("background: visible console is foreground",
            !BackgroundGuard.IsBackground(true, true, false, true, true));
        Check("background: hidden classic console is background",
            BackgroundGuard.IsBackground(true, false, false, true, true));
        Check("background: Windows Terminal pseudo console is foreground",
            !BackgroundGuard.IsBackground(true, false, true, true, false));
        Check("background: pseudo console without console stdio is background",
            BackgroundGuard.IsBackground(true, false, true, false, false));

        Throws("config invalid transport rejected", () =>
            ServerConfig.Load(WriteConfig(dir, "bad1.toml",
                "[server]\ntransport = \"carrier-pigeon\"\n")),
            "server.transport");
        Throws("config port type rejected", () =>
            ServerConfig.Load(WriteConfig(dir, "bad2.toml",
                "[server]\nport = \"8000\"\n")), "server.port");
        Throws("config bool-as-int rejected", () =>
            ServerConfig.Load(WriteConfig(dir, "bad3.toml",
                "[server]\nport = true\n")), "not bool");
        Throws("config invalid toml rejected", () =>
            ServerConfig.Load(WriteConfig(dir, "bad4.toml",
                "[server\nhost = \n")));
        Throws("config auth without Default rejected", () =>
            ServerConfig.Load(WriteConfig(dir, "bad5.toml", """
                [authorization]
                active_mode = "Dev"
                [authorization.modes.Dev.tools]
                Wait = "allow"
                """)), "Default");
        Throws("config auth without active_mode rejected", () =>
            ServerConfig.Load(WriteConfig(dir, "bad6.toml", """
                [authorization.modes.Default.tools]
                Wait = "allow"
                """)), "active_mode is required");
        Throws("config unknown tool rule rejected", () =>
            ServerConfig.Load(WriteConfig(dir, "bad7.toml", """
                [authorization]
                active_mode = "Default"
                [authorization.modes.Default.tools]
                Nope = "allow"
                """)), "unknown tool");
        Throws("config ControlStatus rule rejected", () =>
            ServerConfig.Load(WriteConfig(dir, "bad8.toml", """
                [authorization]
                active_mode = "Default"
                [authorization.modes.Default.tools]
                ControlStatus = "allow"
                """)), "always allowed");
        Throws("config Batch rule rejected", () =>
            ServerConfig.Load(WriteConfig(dir, "bad9.toml", """
                [authorization]
                active_mode = "Default"
                [authorization.modes.Default.tools]
                Batch = "allow"
                """)), "always allowed");
        Throws("config +control non-GUI rejected", () =>
            ServerConfig.Load(WriteConfig(dir, "bad10.toml", """
                [authorization]
                active_mode = "Default"
                [authorization.modes.Default.tools]
                PowerShell = "allow+control"
                """)), "+control is only allowed");
        Throws("config extends cycle rejected", () =>
            ServerConfig.Load(WriteConfig(dir, "bad11.toml", """
                [authorization]
                active_mode = "Default"
                [authorization.modes.Default]
                extends = "Other"
                [authorization.modes.Other]
                extends = "Default"
                """)), "cycle");
        Throws("config bad timing rejected", () =>
            ServerConfig.Load(WriteConfig(dir, "bad12.toml", """
                [authorization]
                active_mode = "Default"
                [authorization.modes.Default.tools]
                Wait = { action = "allow", delay_seconds = -1 }
                """)), "between 0 and 86400");

        // Reload: authorization + default_shell only; disappearance and
        // invalid content fail closed; removed table turns auth off.
        var path = WriteConfig(dir, "reload.toml", """
            [terminal]
            default_shell = "powershell"
            [authorization]
            active_mode = "Default"
            [authorization.modes.Default.tools]
            Wait = "allow"
            """);
        var config = ServerConfig.Load(path);
        Check("config shell loaded", config.DefaultShell == "powershell");
        File.WriteAllText(path, """
            [authorization]
            active_mode = "Default"
            [authorization.modes.Default.tools]
            Wait = "deny"
            """);
        config.Reload();
        Check("reload shell reset when removed",
            config.DefaultShell == "cmd");
        Check("reload rule updated", config.RuleFor("Wait") == "deny");
        File.WriteAllText(path, "[authorization\nbroken");
        config.Reload();
        Check("reload invalid fails closed",
            config.AuthorizationError != null);
        File.WriteAllText(path, "[server]\nport = 9000\n");
        config.Reload();
        Check("reload removed authorization turns off",
            config.AuthorizationError == null &&
            !config.AuthorizationPresent);
        Check("reload server settings need restart", config.Port == 8000);
        File.Delete(path);
        config.Reload();
        Check("reload disappeared file fails closed",
            config.AuthorizationError != null &&
            config.AuthorizationError.Contains("unavailable"));
    }

    private static ServerConfig AuthConfig(string dir, string name,
        string tools, string extraModes = "")
    {
        return ServerConfig.Load(WriteConfig(dir, name, $"""
            [authorization]
            active_mode = "Default"
            [authorization.modes.Default.tools]
            {tools}
            {extraModes}
            """));
    }

    private static void AuthorizationTests(string dir)
    {
        // Parent expansion + timing inheritance per field.
        var config = AuthConfig(dir, "auth1.toml", """
            FileSystem = { action = "allow", delay_seconds = 3, approval_timeout_seconds = 9 }
            "FileSystem.write" = "deny"
            "App.resize" = "allow+control"
            PowerShell = "ask"
            """);
        var read = AuthorizationModel.Resolve(config.Authorization!,
            "FileSystem", new JsonObject { ["mode"] = "read" });
        Check("auth parent expands to leaf",
            read.Action == "allow" && read.MatchedRule == "FileSystem.read" &&
            read.DelaySeconds == 3 && read.ApprovalTimeoutSeconds == 9);
        var write = AuthorizationModel.Resolve(config.Authorization!,
            "FileSystem", new JsonObject { ["mode"] = "write" });
        Check("auth explicit leaf wins, timing inherited",
            write.Action == "deny" && write.DelaySeconds == 3);
        var resize = AuthorizationModel.Resolve(config.Authorization!,
            "App", new JsonObject { ["mode"] = "resize" });
        Check("auth App.resize +control",
            resize.RequireDesktopControl);
        var appDefault = AuthorizationModel.Resolve(config.Authorization!,
            "App", new JsonObject());
        Check("auth App default mode launch denied without rule",
            appDefault.ToolMode == "launch" && appDefault.Action == "deny");
        var terminalDefault = AuthorizationModel.Resolve(
            config.Authorization!, "Terminal", new JsonObject());
        Check("auth Terminal default mode list",
            terminalDefault.ToolMode == "list");
        var terminalStart = AuthorizationModel.Resolve(
            config.Authorization!, "Terminal",
            new JsonObject { ["mode"] = "open" });
        Check("auth Terminal.open follows PowerShell",
            terminalStart.Action == "ask" &&
            terminalStart.MatchedRule == "PowerShell");
        var badMode = AuthorizationModel.Resolve(config.Authorization!,
            "FileSystem", new JsonObject { ["mode"] = 42 });
        Check("auth non-string mode denied", badMode.Action == "deny" &&
            badMode.Reason.Contains("invalid or missing mode"));
        var unknown = AuthorizationModel.Resolve(config.Authorization!,
            "Nope", new JsonObject());
        Check("auth unknown tool denied with control",
            unknown.Action == "deny" && unknown.RequireDesktopControl);

        // Explicit Terminal.open leaf wins over the PowerShell rule.
        var legacy = AuthConfig(dir, "auth2.toml", """
            "Terminal.open" = "allow"
            PowerShell = "deny"
            """);
        Check("auth explicit Terminal.open wins over PowerShell",
            AuthorizationModel.Resolve(legacy.Authorization!, "Terminal",
                new JsonObject { ["mode"] = "open" }).Action == "allow");

        // Removed Terminal mode names in an old config migrate to
        // current leaves instead of failing validation; an explicit
        // current rule wins over a migrated legacy rule.
        var migrated = AuthConfig(dir, "auth-legacy.toml", """
            "Terminal.start" = "allow"
            "Terminal.send" = "deny"
            "Terminal.read" = "allow"
            "Terminal.wait" = "deny"
            "Terminal.status" = "ask"
            "Terminal.result" = "ask"
            """);
        Check("auth legacy Terminal.start migrates to open",
            AuthorizationModel.Resolve(migrated.Authorization!, "Terminal",
                new JsonObject { ["mode"] = "open" }).Action == "allow");
        Check("auth legacy Terminal.send migrates to run",
            AuthorizationModel.Resolve(migrated.Authorization!, "Terminal",
                new JsonObject { ["mode"] = "run" }).Action == "deny");
        Check("auth explicit result wins over legacy read/wait",
            AuthorizationModel.Resolve(migrated.Authorization!, "Terminal",
                new JsonObject { ["mode"] = "result" }).Action == "ask");
        Check("auth legacy Terminal.status migrates to list",
            AuthorizationModel.Resolve(migrated.Authorization!, "Terminal",
                new JsonObject { ["mode"] = "list" }).Action == "ask");

        // Gate: structured denial, delay after allow, HashId reads.
        var gateConfig = AuthConfig(dir, "auth3.toml", """
            Wait = { action = "allow", delay_seconds = 0.05 }
            """);
        var gate = new AuthorizationGate(gateConfig);
        var denied = gate.Authorize("Scrape",
            new JsonObject { ["url"] = "https://example.com" });
        Check("gate denial structured", !denied.Allowed &&
            denied.ErrorResult?.ErrorCode == "AUTHORIZATION_DENIED" &&
            denied.ErrorResult.PlainText().Contains("\"matched_rule\": null"));
        var started = DateTimeOffset.UtcNow;
        var allowed = gate.Authorize("Wait",
            new JsonObject { ["duration"] = 0 });
        Check("gate delay applied for allow rule", allowed.Allowed &&
            DateTimeOffset.UtcNow - started >= TimeSpan.FromMilliseconds(40));
        Check("gate HashId read exempt",
            gate.Authorize("HashId",
                new JsonObject { ["command"] = "get" }).Allowed);
        Check("gate HashId write denied without FileSystem.write",
            !gate.Authorize("HashId",
                new JsonObject { ["command"] = "update" }).Allowed);
        var hashWriteConfig = AuthConfig(dir, "auth-hash.toml", """
            "FileSystem.write" = "allow"
            """);
        var hashGate = new AuthorizationGate(hashWriteConfig);
        Check("gate HashId write follows FileSystem.write",
            hashGate.Authorize("HashId",
                new JsonObject { ["command"] = "update" }).Allowed &&
            hashGate.Authorize("HashId",
                new JsonObject { ["command"] = "assign" }).Allowed);
        Throws("auth HashId rule key rejected", () =>
            AuthConfig(dir, "auth-hash-bad.toml", """
                "HashId.update" = "allow"
                """), "FileSystem.write");
        Check("gate ControlStatus always allowed",
            gate.Authorize("ControlStatus", new JsonObject()).Allowed);
        Check("gate Batch container allowed",
            gate.Authorize("Batch", new JsonObject()).Allowed);
        Check("gate prompt not open initially", !gate.PromptOpen);

        // No authorization: direct GUI needs control, others do not.
        var open = ServerConfig.Load(Path.Combine(dir, "none.toml"));
        var openGate = new AuthorizationGate(open);
        Check("no-auth Click needs control",
            openGate.Authorize("Click", new JsonObject()).NeedsControl);
        Check("no-auth App.resize needs control",
            openGate.Authorize("App",
                new JsonObject { ["mode"] = "resize" }).NeedsControl);
        Check("no-auth App.launch no control",
            !openGate.Authorize("App", new JsonObject()).NeedsControl);
        Check("no-auth PowerShell no control",
            !openGate.Authorize("PowerShell", new JsonObject()).NeedsControl);
        Check("no-auth unknown tool conservatively control",
            openGate.Authorize("Nope", new JsonObject()).NeedsControl);

        var sanitized = AuthorizationModel.SanitizeArguments(
            new JsonObject
            {
                ["password"] = "hunter2",
                ["command"] = "curl -H 'Authorization: Bearer abc123'",
            });
        Check("sanitize masks secrets",
            !sanitized.Contains("hunter2") &&
            !sanitized.Contains("abc123") &&
            sanitized.Contains("<redacted>"), sanitized);
    }

    private static void ArgsTests()
    {
        var args = new JsonObject
        {
            ["flag"] = " True ",
            ["count"] = "42",
            ["ratio"] = "1.5",
            ["loc"] = "[3, 4]",
            ["names"] = "[\"a\", \"b\"]",
            ["ids"] = new JsonArray(1, 2.0, "3"),
        };
        Check("args bool string", Args.Bool(args, "flag"));
        Check("args int string", Args.IntOr(args, "count", 0) == 42);
        Check("args double string", Args.DoubleOr(args, "ratio", 0) == 1.5);
        Check("args loc json string", Args.Loc(args) == (3, 4));
        Check("args str list json string",
            Args.StrList(args, "names") is ["a", "b"]);
        Check("args int list mixed", Args.IntList(args, "ids") is [1, 2, 3]);
        Check("args missing list null", Args.StrList(args, "nope") == null);
        Throws("args bool invalid throws",
            () => Args.Bool(new JsonObject { ["x"] = "yes" }, "x"),
            "x must be true or false");
        Throws("args loc wrong shape throws",
            () => Args.Loc(new JsonObject
                { ["loc"] = new JsonArray(1, 2, 3) }),
            "exactly 2");
        Throws("args int fractional throws",
            () => Args.IntOr(new JsonObject { ["x"] = 1.5 }, "x", 0),
            "must be an integer");
    }

    private static void ToolResultTests()
    {
        var structured = ToolResult.StructuredResult(new JsonObject
        {
            ["state"] = "ready",
            ["generation"] = 3,
        });
        var json = structured.ToJson();
        Check("result structuredContent present",
            json["structuredContent"]?["state"]?.GetValue<string>() ==
            "ready");
        Check("result structured text is indented JSON",
            structured.PlainText().Contains("\n  \"state\""));
        var error = ToolResult.ErrorCodeResult("SOME_CODE", "boom",
            new JsonObject { ["tool"] = "Wait" });
        Check("result error code shape", error.IsError &&
            error.ErrorCode == "SOME_CODE" &&
            error.PlainText() ==
            "{\"code\": \"SOME_CODE\", \"message\": \"boom\", \"tool\": \"Wait\"}");
        var audio = ContentBlock.OfAudio([1, 2, 3], "audio/wav");
        Check("result audio block", audio.Type == "audio" &&
            audio.MimeType == "audio/wav" && audio.Data == "AQID");
    }

    private static async Task KillableTests()
    {
        using (var scope = Killable.BeginStep())
        {
            var killed = false;
            using var registration = Killable.Register(
                "terminal_session", "terminal session abc",
                () =>
                {
                    killed = true;
                    return Task.FromResult(true);
                },
                isRunning: () => !killed,
                sessionId: "abc");
            var report = await Killable.TerminateAsync(scope.Works);
            Check("killable killed and confirmed",
                report["killed"]?.GetValue<bool>() == true &&
                report["still_running"]?.GetValue<bool>() == false &&
                report["note"]?.GetValue<string>()?.Contains(
                    "terminal session was closed") == true,
                report.ToJsonString());
        }
        using (var scope = Killable.BeginStep())
        {
            var report = await Killable.TerminateAsync(scope.Works);
            Check("killable empty still_running",
                report["killed"]?.GetValue<bool>() == false &&
                report["still_running"]?.GetValue<bool>() == true &&
                report["note"]?.GetValue<string>()?.Contains(
                    "no killable") == true);
        }
    }

    private static async Task DispatcherTests(string dir)
    {
        var config = AuthConfig(dir, "dispatch.toml", """
            Wait = "allow"
            DisplayInventory = "allow"
            PowerShell = "allow"
            """);
        var dispatcher = new ToolDispatcher(config);

        // Tool filtering: case-insensitive, ControlStatus protected,
        // unknown names are a startup error, allowlist wins.
        dispatcher.SetToolFilter(null, ["process", "ControlStatus"]);
        Check("filter exclude case-insensitive",
            !dispatcher.IsToolEnabled("Process") &&
            dispatcher.IsToolEnabled("ControlStatus"));
        Throws("filter unknown tool rejected",
            () => dispatcher.SetToolFilter(null, ["Nope"]),
            "Unknown tools: Nope");
        dispatcher.SetToolFilter(["wait"], ["Wait"]);
        Check("filter allowlist wins over exclude",
            dispatcher.IsToolEnabled("Wait") &&
            !dispatcher.IsToolEnabled("PowerShell") &&
            dispatcher.IsToolEnabled("ControlStatus"));
        dispatcher.SetToolFilter(null, null);

        // Schema validation: unknown argument, enum, required,
        // coercions, defaults.
        var unknownArg = await dispatcher.CallAsync("Wait", new JsonObject
        {
            ["duration"] = 0,
            ["bogus"] = 1,
        });
        Check("schema unknown argument rejected", unknownArg.IsError &&
            unknownArg.PlainText().Contains("unexpected argument 'bogus'"),
            unknownArg.PlainText());
        var missing = await dispatcher.CallAsync("Wait", new JsonObject());
        Check("schema required enforced", missing.IsError &&
            missing.PlainText().Contains("missing required argument"));
        var coerced = await dispatcher.CallAsync("Wait", new JsonObject
        {
            ["duration"] = "0",
        });
        Check("schema numeric string coerced", !coerced.IsError,
            coerced.PlainText());
        var excluded = await dispatcher.CallAsync("Registry",
            new JsonObject { ["mode"] = "get", ["path"] = "HKCU" });
        Check("auth runs before registry lookup",
            excluded.IsError &&
            excluded.PlainText().Contains("AUTHORIZATION_DENIED"),
            excluded.PlainText());

        // Batch: expect forms, payload shape, truncation, skipped.
        var batch = await dispatcher.CallAsync("Batch", new JsonObject
        {
            ["calls"] = new JsonArray
            {
                new JsonObject
                {
                    ["name"] = "Wait",
                    ["arguments"] = new JsonObject { ["duration"] = 0 },
                    ["expect"] = "Waited",
                },
                new JsonObject
                {
                    ["name"] = "Wait",
                    ["arguments"] = new JsonObject { ["duration"] = 0 },
                    ["expect"] = new JsonObject
                    {
                        ["fields"] = new JsonObject
                        {
                            ["nope"] = 1,
                        },
                    },
                },
                new JsonObject
                {
                    ["name"] = "Wait",
                    ["arguments"] = new JsonObject { ["duration"] = 0 },
                },
            },
        });
        Check("batch structured result", batch.Structured != null &&
            !batch.IsError, batch.PlainText());
        var results = batch.Structured!["results"]!.AsArray();
        Check("batch expect string ok",
            results[0]!["status"]?.GetValue<string>() == "ok");
        Check("batch expect fields mismatch",
            results[1]!["status"]?.GetValue<string>() == "error" &&
            results[1]!["error"]?["code"]?.GetValue<string>() ==
            "EXPECT_MISMATCH");
        Check("batch skipped after failure",
            results[2]!["status"]?.GetValue<string>() == "skipped" &&
            results[2]!["reason"]?.GetValue<string>() ==
            "not executed: batch stopped at index 1");
        Check("batch stopped_at/completed counts",
            batch.Structured["stopped_at"]?.GetValue<int>() == 1 &&
            batch.Structured["completed"]?.GetValue<int>() == 1 &&
            batch.Structured["failed"]?.GetValue<int>() == 1 &&
            batch.Structured["skipped"]?.GetValue<int>() == 1);

        var truncated = await dispatcher.CallAsync("Batch", new JsonObject
        {
            ["max_text_chars_per_call"] = 5,
            ["calls"] = new JsonArray
            {
                new JsonObject
                {
                    ["name"] = "Wait",
                    ["arguments"] = new JsonObject { ["duration"] = 0 },
                },
            },
        });
        Check("batch truncated structured", truncated.Structured != null,
            truncated.PlainText());
        var truncatedText = truncated.Structured!["results"]![0]!["result"]
            ?["text"]?.GetValue<string>() ?? "";
        Check("batch truncation marker",
            truncatedText.StartsWith("Waite…<truncated,") &&
            truncated.Structured["results"]![0]!["result"]
                ?["truncated"]?.GetValue<bool>() == true,
            truncatedText);

        var invalidBatch = await dispatcher.CallAsync("Batch",
            new JsonObject { ["calls"] = new JsonArray() });
        Check("batch empty calls rejected", invalidBatch.IsError &&
            invalidBatch.PlainText().Contains("non-empty list"));
        var nested = await dispatcher.CallAsync("Batch", new JsonObject
        {
            ["calls"] = new JsonArray
            {
                new JsonObject { ["name"] = "Batch" },
            },
        });
        Check("batch nested rejected",
            nested.Structured!["results"]![0]!["error"]?["message"]
                ?.GetValue<string>()?.Contains("recursive") == true);

        // Batch timeout: in-process Wait cannot be killed.
        var timedOut = await dispatcher.CallAsync("Batch", new JsonObject
        {
            ["timeout_seconds"] = 0.2,
            ["stop_on_error"] = false,
            ["calls"] = new JsonArray
            {
                new JsonObject
                {
                    ["name"] = "Wait",
                    ["arguments"] = new JsonObject { ["duration"] = 5 },
                },
                new JsonObject
                {
                    ["name"] = "Wait",
                    ["arguments"] = new JsonObject { ["duration"] = 0 },
                },
            },
        });
        var timeoutResults = timedOut.Structured!["results"]!.AsArray();
        Check("batch timeout reported",
            timedOut.Structured["timed_out"]?.GetValue<bool>() == true &&
            timeoutResults[0]!["error"]?["code"]?.GetValue<string>() ==
            "TIMEOUT" &&
            timeoutResults[0]!["termination"]?["still_running"]
                ?.GetValue<bool>() == true &&
            timeoutResults[1]!["status"]?.GetValue<string>() == "skipped",
            timedOut.PlainText());
    }
}

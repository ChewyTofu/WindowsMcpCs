using System.Net;
using WindowsMcpCs.Tools;

namespace WindowsMcpCs.Tests;

/// <summary>System-area semantics ported from the Python original.
/// Pure-logic and temp-directory tests; no interactive desktop needed.</summary>
public static class SystemTests
{
    public static int Run()
    {
        var failures = 0;
        void Check(string name, bool condition, string detail = "")
        {
            Console.WriteLine(
                $"{(condition ? "PASS" : "FAIL")} system:{name} {detail}");
            if (!condition) failures++;
        }
        void Eq(string name, object? actual, object? expected) =>
            Check(name, Equals(actual, expected),
                $"expected [{expected}] got [{actual}]");

        // cap_output: head 2/5 + tail 3/5 with the original marker
        Eq("cap under", PowerShellRunner.CapOutput("abc", 10), "abc");
        Eq("cap zero disables",
            PowerShellRunner.CapOutput(new string('x', 100), 0).Length, 100);
        Eq("cap tiny", PowerShellRunner.CapOutput("abcdef", 3), "abc");
        var capped = PowerShellRunner.CapOutput(new string('a', 5000) +
            new string('b', 5000), 1000);
        Check("cap length", capped.Length <= 1000, capped.Length.ToString());
        Check("cap marker", capped.Contains(
            "[Output truncated: 9,") && capped.Contains("characters omitted"));
        Check("cap keeps head and tail",
            capped.StartsWith("aaa") && capped.EndsWith("bbb"));

        // CLIXML decoding keeps string records, drops progress records
        var clixml = "#< CLIXML\r\n<Objs Version=\"1.1.0.1\" " +
            "xmlns=\"http://schemas.microsoft.com/powershell/2004/04\">" +
            "<S S=\"Error\">boom_x000D__x000A_</S>" +
            "<Obj S=\"progress\"><MS><I64 N=\"Record\">1</I64></MS></Obj>" +
            "<S S=\"Warning\">careful</S></Objs>";
        Eq("clixml", PowerShellRunner.DecodeClixml(clixml),
            "boom\r\ncareful");
        Eq("clixml plain", PowerShellRunner.DecodeClixml("plain"), "plain");
        Eq("clixml native text kept",
            PowerShellRunner.DecodeClixml("native\n" + clixml),
            "native\nboom\r\ncareful");

        // ps_quote doubles ASCII and typographic single quotes
        Eq("ps_quote", PowerShellRunner.PsQuote("a'b\u2019c"),
            "'a''b\u2019\u2019c'");
        Eq("ps_quote_xml", PowerShellRunner.PsQuoteForXml("<a & 'b'>"),
            "'&lt;a &amp; &apos;b&apos;&gt;'");

        // PATH dedup is case-insensitive, keeps first spelling
        Eq("dedup path",
            PowerShellRunner.DedupPath(@"C:\A;C:\B", @"c:\a\;C:\C"),
            @"C:\A;C:\B;C:\C");

        // Progress tail: last 5 complete lines, CLIXML stderr skipped
        var tail = new PowerShellRunner.OutputTail();
        tail.Feed("stdout", "one\ntwo\r\nthree"u8.ToArray());
        tail.Feed("stderr", "#< CLIXML\r\n<Objs>junk"u8.ToArray());
        Eq("progress tail", string.Join(",", tail.Lines()), "one,two");
        Eq("progress message",
            PowerShellRunner.FormatProgressMessage(31.4, 60, ["x"]),
            "PowerShell command running for 31s (timeout 60s). " +
            "Last output:\nx");
        Eq("progress message empty",
            PowerShellRunner.FormatProgressMessage(15, 30, []),
            "PowerShell command running for 15s (timeout 30s); " +
            "no output yet.");

        // FileSystem path resolution: ~ only alone or before a separator
        Eq("resolve tilde",
            FileSystemService.ResolvePathArg("~/x.txt", @"C:\Desk"),
            Path.Combine(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.UserProfile), "x.txt"));
        Eq("resolve tilde-name is relative",
            FileSystemService.ResolvePathArg("~$lock.docx", @"C:\Desk"),
            @"C:\Desk\~$lock.docx");
        Eq("resolve relative",
            FileSystemService.ResolvePathArg("a/b.txt", @"C:\Desk"),
            @"C:\Desk\a/b.txt");

        // Glob matching
        Check("fnmatch case", FileSystemService.FnMatch("Foo.TXT", "*.txt"));
        Check("fnmatch class", FileSystemService.FnMatch("a1", "a[0-9]"));
        Check("fnmatch neg class",
            !FileSystemService.FnMatch("a1", "a[!0-9]"));
        Check("path glob star segment",
            FileSystemService.PathGlobMatch(@"src\a.txt",
                FileSystemService.PatternSegments("src/*.txt")));
        Check("path glob star no cross",
            !FileSystemService.PathGlobMatch(@"src\sub\a.txt",
                FileSystemService.PatternSegments("src/*.txt")));
        Check("path glob doublestar zero",
            FileSystemService.PathGlobMatch("a.txt",
                FileSystemService.PatternSegments("**/*.txt")));
        Check("path glob doublestar deep",
            FileSystemService.PathGlobMatch(@"x\y\a.txt",
                FileSystemService.PatternSegments("**/*.txt")));

        // FormatSize rounding edge from views.py
        Eq("size bytes", FileSystemService.FormatSize(512), "512 B");
        Eq("size kb", FileSystemService.FormatSize(1536), "1.5 KB");
        Eq("size mb edge", FileSystemService.FormatSize(1048575), "1.0 MB");
        Eq("size gb", FileSystemService.FormatSize(3L << 30), "3.0 GB");

        // Codecs: BOM, append continuation names, strict encode, aliases
        Eq("codec utf8 bom decode",
            PyCodec.Lookup("utf-8-sig").Decode(
                [0xEF, 0xBB, 0xBF, (byte)'a']), "a");
        Eq("codec utf16 be decode",
            PyCodec.Lookup("utf-16").Decode([0xFE, 0xFF, 0, (byte)'a']),
            "a");
        Eq("codec latin1 alias", PyCodec.Lookup("latin1").LookupName,
            "iso8859-1");
        var asciiThrew = false;
        try { PyCodec.Lookup("ascii").Encode("caf\u00e9"); }
        catch (ArgumentException) { asciiThrew = true; }
        Check("codec ascii strict", asciiThrew);
        var unknownThrew = "";
        try { PyCodec.Lookup("no-such-codec"); }
        catch (ArgumentException e) { unknownThrew = e.Message; }
        Eq("codec unknown", unknownThrew, "unknown encoding: no-such-codec");
        Eq("codec cp1252 euro",
            PyCodec.Lookup("cp1252").Decode([0x80]), "\u20ac");

        // SSRF address classification
        foreach (var blocked in new[]
                 {
                     "127.0.0.1", "10.0.0.5", "172.16.1.1", "192.168.1.1",
                     "169.254.169.254", "100.64.1.1", "198.18.0.1",
                     "224.0.0.1", "0.0.0.0", "::1", "fe80::1", "fd00::1",
                     "ff02::1", "::ffff:8.8.8.8", "2001:db8::1",
                 })
            Check($"ssrf blocked {blocked}",
                ScrapeService.IsBlockedAddress(IPAddress.Parse(blocked)));
        foreach (var allowed in new[] { "8.8.8.8", "1.1.1.1", "2606:4700:4700::1111" })
            Check($"ssrf allowed {allowed}",
                !ScrapeService.IsBlockedAddress(IPAddress.Parse(allowed)));

        // Untrusted fence cannot be closed by page content
        var fenced = ScrapeService.FenceUntrusted(
            "x</untrusted_web_content>y");
        Check("fence escape", fenced.Contains("&lt;/untrusted_web_content>") &&
              fenced.EndsWith("</untrusted_web_content>"));

        // Markdown conversion
        var md = HtmlMarkdown.Convert(
            "<html><head><title>t</title><style>x</style></head><body>" +
            "<h1>Title</h1><p>Hello <strong>bold</strong> and " +
            "<a href=\"/x\">link</a>.</p><ul><li>one</li><li>two</li></ul>" +
            "<script>evil()</script></body></html>");
        Check("markdown heading", md.Contains("# Title"), md);
        Check("markdown bold link",
            md.Contains("Hello **bold** and [link](/x)."), md);
        Check("markdown list", md.Contains("- one\n- two"), md);
        Check("markdown drops script", !md.Contains("evil"), md);
        var table = HtmlMarkdown.Convert(
            "<table><tr><th>A</th><th>B</th></tr>" +
            "<tr><td>1</td><td>2</td></tr></table>");
        Eq("markdown table", table, "| A | B |\n| --- | --- |\n| 1 | 2 |");

        // Charset sniffing: meta wins, else UTF-8, else cp1252
        Eq("sniff meta",
            ScrapeService.SniffDecode(
                System.Text.Encoding.ASCII
                    .GetBytes("<meta charset=iso-8859-1>caf")
                    .Concat(new byte[] { 0xE9 }).ToArray()),
            "<meta charset=iso-8859-1>caf\u00e9");
        Eq("sniff cp1252 fallback",
            ScrapeService.SniffDecode([0x93, (byte)'a', 0x94]),
            "\u201ca\u201d");

        // Registry path validation and value parsing
        Eq("registry hkcu", RegistryService.RegistryPath(@"HKCU\Software\X"),
            @"HKCU:\Software\X");
        Eq("registry hkcr",
            RegistryService.RegistryPath(@"HKEY_CLASSES_ROOT\.txt"),
            @"Registry::HKEY_CLASSES_ROOT\.txt");
        Eq("registry hive root",
            RegistryService.RegistryPath("HKCU"), @"HKCU:\");
        Check("registry hive root check",
            RegistryService.IsHiveRoot(@"HKCU:\") &&
            RegistryService.IsHiveRoot(@"Registry::HKEY_CLASSES_ROOT\") &&
            !RegistryService.IsHiveRoot(@"HKCU:\Software"));
        Eq("registry relative refused",
            RegistryService.RegistryPath(@"Software\X"), null);
        Eq("registry dot segment refused",
            RegistryService.RegistryPath(@"HKCU:\Software\.."), null);
        Eq("registry binary parse",
            string.Join(",", RegistryService.ParseBinary("hex:01,02,ff")),
            "1,2,255");
        Eq("registry binary parse decimal",
            string.Join(",", RegistryService.ParseBinary("1, 2, 0xff")),
            "1,2,255");
        Eq("registry multistring expr",
            RegistryService.ValueExpression("a\nb", "MultiString"),
            "([string[]]@('a','b'))");
        Eq("registry splitlines trailing",
            string.Join(",", RegistryService.SplitLines("a\n")), "a");

        // Process fuzzy fallback
        Check("fuzzy exact substring",
            ProcessService.FuzzyPartialRatio("chrome", "chrome.exe") == 100);
        Check("fuzzy typo",
            ProcessService.FuzzyPartialRatio("notpad", "notepad.exe") > 60);
        Check("fuzzy unrelated",
            ProcessService.FuzzyPartialRatio("zzzz", "chrome.exe") <= 60);
        Eq("tabulate",
            ProcessService.TabulateSimple(["PID", "Name"],
                [["1", "a"], ["22", "bb"]]),
            "PID  Name\n---  ----\n  1  a\n 22  bb");

        // WaitFor validation wording
        Eq("waitfor alias",
            SystemTools.NormalizeWaitForCondition("focused", null, null, 10,
                0.25),
            "focused_element");
        var waitError = "";
        try
        {
            SystemTools.NormalizeWaitForCondition("text_exists", null, null,
                10, 0.25);
        }
        catch (ArgumentException e) { waitError = e.Message; }
        Eq("waitfor text required", waitError,
            "text is required when condition is text_exists");

        // Terminal slice boundaries
        var (sliceText, sliceStart, sliceTrunc) =
            TerminalSessions.Slice("hello", 10, 3);
        Check("terminal slice clamp",
            sliceText == "hello" && sliceStart == 10 && sliceTrunc);
        var (pastText, pastStart, pastTrunc) =
            TerminalSessions.Slice("hello", 0, 99);
        Check("terminal slice past end",
            pastText == "" && pastStart == 99 && !pastTrunc);
        var big = new string('x', TerminalSessions.MaxReturnChars + 5);
        var (bigText, bigStart, bigTrunc) =
            TerminalSessions.Slice(big, 0, 0);
        Check("terminal slice cap",
            bigText.Length == TerminalSessions.MaxReturnChars &&
            bigStart == 5 && bigTrunc);

        // Terminal send completion: OSC 133 shell integration (pure)
        Check("terminal osc parse with code",
            TerminalSessions.TryParseOscCompletion(
                "out\u001b]133;D;5\u001b\\PS> ", out var oscCode) &&
            oscCode == 5);
        Check("terminal osc parse cmd no code",
            TerminalSessions.TryParseOscCompletion(
                "out\u001b]133;D\u001b\\C:\\>", out var cmdCode) &&
            cmdCode == null);
        Check("terminal osc prompt start is not completion",
            !TerminalSessions.TryParseOscCompletion(
                "\u001b]133;A\u001b\\PS> ", out _));
        Eq("terminal strip osc",
            TerminalSessions.StripOsc(
                "a\u001b]133;D;0\u001b\\b"), "ab");
        Check("terminal powershell prompt function",
            TerminalSessions.PowerShellPromptFunction("C:\\tmp\\e.txt")
                .Contains("133;D;"));
        Eq("terminal cmd prompt command",
            TerminalSessions.CmdPromptCommand,
            "prompt $E]133;D$E\\$E]133;A$E\\$P$G");

        // Terminal send completion: live hidden sessions
        TerminalSendTests(Check, Eq).GetAwaiter().GetResult();

        // FileSystem round trips in a temp directory
        var tmp = Directory.CreateDirectory(Path.Combine(
            Path.GetTempPath(),
            "windowsmcpcs-system-tests-" + Guid.NewGuid().ToString("N")));
        try
        {
            var file = Path.Combine(tmp.FullName, "a.txt");
            Eq("fs write",
                FileSystemService.WriteFile(file, "one\ntwo\nthree\n",
                    false, "utf-8"),
                $"Written to {file} (17 bytes)");
            Eq("fs read", FileSystemService.ReadFile(file, null, null,
                "utf-8"), $"File: {file}\none\ntwo\nthree\n");
            Eq("fs read range",
                FileSystemService.ReadFile(file, 2, 1, "utf-8"),
                $"File: {file}\nLines 2-2 of 3:\ntwo\n");
            Eq("fs read offset past",
                FileSystemService.ReadFile(file, 9, null, "utf-8"),
                $"File: {file}\nLines 9-3 of 3:\n");
            Eq("fs read limit invalid",
                FileSystemService.ReadFile(file, null, 0, "utf-8"),
                "Error: limit must be at least 1.");
            // Append continues a UTF-16 BOM file in UTF-16.
            var utf16 = Path.Combine(tmp.FullName, "u.txt");
            File.WriteAllBytes(utf16,
                [0xFF, 0xFE, (byte)'a', 0, (byte)'\n', 0]);
            FileSystemService.WriteFile(utf16, "b\n", true, "utf-8");
            Eq("fs append utf16 bom",
                FileSystemService.ReadFile(utf16, null, null, "utf-8"),
                $"File: {utf16}\na\nb\n");
            // Copy/move/delete/info/list/search wording
            var copy = Path.Combine(tmp.FullName, "b.txt");
            Eq("fs copy", FileSystemService.CopyPath(file, copy, false),
                $"Copied file: {file} -> {copy}");
            Eq("fs copy exists",
                FileSystemService.CopyPath(file, copy, false),
                $"Error: Destination already exists: {copy}. Set " +
                "overwrite=True to replace.");
            var dir = Directory.CreateDirectory(
                Path.Combine(tmp.FullName, "sub")).FullName;
            Check("fs copy file onto dir refused",
                FileSystemService.CopyPath(file, dir, true)
                    .StartsWith("Error: Destination is a directory:"));
            Check("fs overlap refused",
                FileSystemService.CopyPath(tmp.FullName,
                    Path.Combine(tmp.FullName, "sub", "inner"), false) ==
                "Error: Source and destination paths overlap.");
            File.WriteAllText(Path.Combine(dir, "deep.log"), "x");
            File.WriteAllText(Path.Combine(tmp.FullName, ".hidden"), "x");
            var list = FileSystemService.ListDirectory(
                tmp.FullName, null, false, false);
            Check("fs list hides dotfile", !list.Contains(".hidden"), list);
            Check("fs list header",
                list.StartsWith($"Directory: {tmp.FullName}\n"), list);
            var search = FileSystemService.SearchFiles(
                tmp.FullName, "*.log", false);
            Check("fs search non-recursive default",
                search.Contains("No matches found"), search);
            var searchRec = FileSystemService.SearchFiles(
                tmp.FullName, "*.log", true);
            Check("fs search recursive",
                searchRec.Contains(@"sub\deep.log"), searchRec);
            var info = FileSystemService.GetFileInfo(file);
            Check("fs info fields",
                info.Contains("Type: File") &&
                info.Contains("Extension: .txt") &&
                info.Contains("Read-only: False"), info);
            Eq("fs delete nonempty refused",
                FileSystemService.DeletePath(dir, false),
                $"Error: Directory is not empty: {dir}. Set " +
                "recursive=True to delete non-empty directories.");
            Eq("fs delete recursive",
                FileSystemService.DeletePath(dir, true),
                $"Deleted directory: {dir}");
            Eq("fs delete missing",
                FileSystemService.DeletePath(
                    Path.Combine(tmp.FullName, "nope"), false),
                $"Error: Path not found: {Path.Combine(tmp.FullName, "nope")}");
            var moved = Path.Combine(tmp.FullName, "c.txt");
            Eq("fs move", FileSystemService.MovePath(copy, moved, false),
                $"Moved: {copy} -> {moved}");
        }
        finally
        {
            try { tmp.Delete(recursive: true); } catch { }
        }

        return failures;
    }

    private static async Task TerminalSendTests(
        Action<string, bool, string> check,
        Action<string, object?, object?> eq)
    {
        var terminals = new TerminalSessions();
        var cmd = terminals.Start("cmd", null, "test-send-cmd");
        try
        {
            var fast = await terminals.Send(cmd.Id, "echo hello-send");
            check("terminal send fast completes",
                (bool)fast["completed"]! &&
                fast["command_exit_code"] == null &&
                fast["output"]!.GetValue<string>().Contains("hello-send") &&
                !fast["output"]!.GetValue<string>().Contains("133;D"),
                fast.ToJsonString());
            var fail = await terminals.Send(cmd.Id, "cmd /c exit 7");
            // cmd prompt strings carry no exit code: completion is
            // signalled, command_exit_code stays null.
            check("terminal send cmd failure completes no code",
                (bool)fail["completed"]! &&
                fail["command_exit_code"] == null,
                fail.ToJsonString());
            await terminals.Send(cmd.Id, "set WMCP_SEND_TEST=kept");
            var kept = await terminals.Send(cmd.Id, "echo %WMCP_SEND_TEST%");
            check("terminal send state persists",
                kept["output"]!.GetValue<string>().Contains("kept"),
                kept.ToJsonString());
            // Slow command with a silent middle: completion, not
            // quietness, decides the return.
            var slow = await terminals.Send(cmd.Id,
                "ping -n 3 127.0.0.1 >nul & echo slow-done", 30);
            check("terminal send slow completes",
                (bool)slow["completed"]! &&
                slow["output"]!.GetValue<string>().Contains("slow-done"),
                slow.ToJsonString());
            // Timeout: returns output so far, command keeps running,
            // later read sees the rest.
            var timed = await terminals.Send(cmd.Id,
                "ping -n 4 127.0.0.1 >nul & echo late-done", 1);
            check("terminal send timeout reports running",
                !(bool)timed["completed"]! && (bool)timed["timed_out"]! &&
                (bool)timed["running"]!,
                timed.ToJsonString());
            var deadline = DateTimeOffset.Now.AddSeconds(15);
            var seenLate = false;
            while (DateTimeOffset.Now < deadline && !seenLate)
            {
                await Task.Delay(500);
                seenLate = terminals.Read(cmd.Id, 0)["output"]!
                    .GetValue<string>().Contains("late-done");
            }
            check("terminal send timeout output arrives later", seenLate, "");
            // Input-only explicit 0 returns at once.
            var inputOnly = await terminals.Send(cmd.Id,
                "echo input-only-line", 0);
            check("terminal send input-only",
                !(bool)inputOnly["completed"]! &&
                !(bool)inputOnly["timed_out"]!,
                inputOnly.ToJsonString());
            var negError = "";
            try { await terminals.Send(cmd.Id, "echo x", -1); }
            catch (ArgumentException e) { negError = e.Message; }
            check("terminal send negative timeout rejected",
                negError.Contains("timeout_seconds"), negError);
        }
        finally { terminals.Close(cmd.Id); }

        var ps = terminals.Start("powershell", null, "test-send-ps");
        try
        {
            var ok = await terminals.Send(ps.Id,
                "Write-Output ps-hello", 30);
            check("terminal send powershell completes",
                (bool)ok["completed"]! &&
                (int)ok["command_exit_code"]! == 0 &&
                ok["output"]!.GetValue<string>().Contains("ps-hello"),
                ok.ToJsonString());
            var bad = await terminals.Send(ps.Id,
                "cmd /c exit 5", 30);
            check("terminal send powershell failure exit code",
                (bool)bad["completed"]! &&
                (int)bad["command_exit_code"]! == 5,
                bad.ToJsonString());
        }
        finally { terminals.Close(ps.Id); }

        // Interactive console and mirror sessions complete the same way.
        var interactive = terminals.Start("cmd", null,
            "test-send-interactive", null, "interactive");
        try
        {
            var done = await terminals.Send(interactive.Id,
                "echo interactive-done", 30);
            check("terminal send interactive completes",
                (bool)done["completed"]! &&
                done["output"]!.GetValue<string>()
                    .Contains("interactive-done") &&
                !done["output"]!.GetValue<string>()
                    .Contains("133;D"),
                done.ToJsonString());
        }
        finally { terminals.Close(interactive.Id); }
        var mirror = terminals.Start("cmd", null,
            "test-send-mirror", true, "mirror");
        try
        {
            var done = await terminals.Send(mirror.Id,
                "echo mirror-done", 30);
            check("terminal send mirror completes",
                (bool)done["completed"]! &&
                done["output"]!.GetValue<string>().Contains("mirror-done"),
                done.ToJsonString());
        }
        finally { terminals.Close(mirror.Id); }

        // Command ending the shell completes with the shell exit code.
        var dying = terminals.Start("cmd", null, "test-send-exit");
        var exited = await terminals.Send(dying.Id, "exit 3", 30);
        check("terminal send shell exit completes",
            (bool)exited["completed"]! &&
            (int)exited["command_exit_code"]! == 3,
            exited.ToJsonString());
        terminals.Close(dying.Id);
    }
}

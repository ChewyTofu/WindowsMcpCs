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
        var clampSlice = TerminalSessions.Slice("hello", 10, 3);
        Check("terminal slice clamp output lost",
            clampSlice.Text == "hello" && clampSlice.Start == 10 &&
            clampSlice.Truncated && clampSlice.OutputLost &&
            clampSlice.LostFromOffset == 3 &&
            clampSlice.LostToOffset == 10 && !clampSlice.HasMore);
        var pastSlice = TerminalSessions.Slice("hello", 0, 99);
        Check("terminal slice past end",
            pastSlice.Text == "" && pastSlice.Start == 99 &&
            !pastSlice.Truncated && !pastSlice.OutputLost);
        var big = new string('x',
            TerminalSessions.DefaultMaxOutputChars + 5);
        var bigSlice = TerminalSessions.Slice(big, 0, 0);
        Check("terminal slice default cap pages from start",
            bigSlice.Text.Length ==
                TerminalSessions.DefaultMaxOutputChars &&
            bigSlice.Start == 0 &&
            bigSlice.NextOffset ==
                TerminalSessions.DefaultMaxOutputChars &&
            bigSlice.Truncated && bigSlice.HasMore &&
            !bigSlice.OutputLost);
        var bigRest = TerminalSessions.Slice(big, 0,
            bigSlice.NextOffset);
        Check("terminal slice paging reconstructs whole range",
            bigSlice.Text + bigRest.Text == big &&
            !bigRest.HasMore && !bigRest.Truncated);
        var smallCap = TerminalSessions.Slice("0123456789", 0, 0,
            maxOutputChars: 4);
        Check("terminal slice caller cap",
            smallCap.Text == "0123" && smallCap.NextOffset == 4 &&
            smallCap.HasMore && smallCap.Truncated);
        var capError = "";
        try { TerminalSessions.Slice("x", 0, 0, maxOutputChars: 0); }
        catch (ArgumentException e) { capError = e.Message; }
        Check("terminal slice invalid cap rejected",
            capError.Contains("max_output_chars"), capError);

        // Terminal completion: incremental OSC 133 parser (pure).
        // The parser must find the completion signal no matter where
        // the pipe chunk boundary falls, for both terminators.
        (string Text, List<long?> Codes) ParseChunks(params string[] chunks)
        {
            var parser = new Osc133Parser();
            var text = new System.Text.StringBuilder();
            var codes = new List<long?>();
            foreach (var chunk in chunks)
                parser.Feed(chunk, t => text.Append(t), c => codes.Add(c));
            return (text.ToString(), codes);
        }
        var signalSt = "out\u001b]133;D;5\u001b\\PS> ";
        var splitOk = true;
        for (var cut = 0; cut <= signalSt.Length; cut++)
        {
            var (t, codes) = ParseChunks(signalSt[..cut], signalSt[cut..]);
            if (t != "outPS> " || codes.Count != 1 || codes[0] != 5)
                splitOk = false;
        }
        Check("terminal osc split at every position (ST)", splitOk);
        var signalBel = "out\u001b]133;D\u0007C:\\>";
        splitOk = true;
        for (var cut = 0; cut <= signalBel.Length; cut++)
        {
            var (t, codes) = ParseChunks(signalBel[..cut], signalBel[cut..]);
            if (t != "outC:\\>" || codes.Count != 1 || codes[0] != null)
                splitOk = false;
        }
        Check("terminal osc split at every position (BEL, cmd no code)",
            splitOk);
        var bytewise = ParseChunks(signalSt.Select(c => c.ToString()).ToArray());
        Check("terminal osc bytewise chunks",
            bytewise.Text == "outPS> " && bytewise.Codes.Count == 1 &&
            bytewise.Codes[0] == 5);
        Check("terminal osc prompt start is not completion",
            ParseChunks("\u001b]133;A\u001b\\PS> ").Codes.Count == 0);
        Check("terminal osc exit code zero",
            ParseChunks("\u001b]133;D;0\u0007").Codes is [0]);
        Check("terminal osc exit code large",
            ParseChunks("\u001b]133;D;3000000000\u0007").Codes is [3000000000L]);
        Check("terminal osc malformed code no completion",
            ParseChunks("a\u001b]133;D;garbage\u0007b") is
                { Text: "ab", Codes.Count: 0 });
        Check("terminal osc other sequence passes through",
            ParseChunks("a\u001b]0;title\u0007b").Text ==
                "a\u001b]0;title\u0007b");
        Check("terminal osc color sequence passes through",
            ParseChunks("a\u001b[31mred\u001b[0mb").Text ==
                "a\u001b[31mred\u001b[0mb");
        var longOsc133 = "a\u001b]133;D;" + new string('9', 5000) +
            "\u0007b\u001b]133;D;7\u0007c";
        var longParsed = ParseChunks(longOsc133);
        Check("terminal osc overlong 133 discarded, next still parsed",
            longParsed.Text == "abc" && longParsed.Codes is [7]);
        var longOther = "a\u001b]8;;" + new string('u', 5000) + "\u0007b";
        Check("terminal osc overlong other passes through",
            ParseChunks(longOther).Text == longOther);
        Check("terminal powershell prompt function",
            TerminalSessions.PowerShellPromptFunction().Contains("133;D;"));
        Eq("terminal cmd prompt command",
            TerminalSessions.CmdPromptCommand,
            "prompt $E]133;D$E\\$E]133;A$E\\$P$G");
        // Offsets are clean-buffer offsets: the parser strips the
        // OSC 133 signal as it consumes the stream, so the completion
        // position counts only clean text, never raw control bytes.
        var cleanParser = new Osc133Parser();
        var cleanText = new System.Text.StringBuilder();
        var cleanCompletionAt = -1;
        cleanParser.Feed("ab\u001b]133;D;0\u0007cd",
            t => cleanText.Append(t),
            _ => cleanCompletionAt = cleanText.Length);
        Check("terminal completion offset is clean-buffer based",
            cleanText.ToString() == "abcd" && cleanCompletionAt == 2,
            $"text={cleanText} at={cleanCompletionAt}");
        Check("terminal visible default is mirror",
            TerminalSessions.ResolveVisible(null) &&
            !TerminalSessions.ResolveVisible(false));

        // Terminal run completion: live hidden sessions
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
        // A session launched from another terminal session inherits
        // its OSC 133 PROMPT; the child must still tell the install
        // prompt apart from the first command completion.
        var inheritedPrompt = Environment.GetEnvironmentVariable("PROMPT");
        Environment.SetEnvironmentVariable("PROMPT",
            "$E]133;D$E\\$E]133;A$E\\$P$G");
        TerminalSessions.Session cmd;
        try { cmd = terminals.Open("cmd", null, "test-run-cmd", false); }
        finally
        {
            Environment.SetEnvironmentVariable("PROMPT", inheritedPrompt);
        }
        try
        {
            check("terminal hidden session has no window",
                TerminalSessions.Status(cmd)["visible"]!.GetValue<bool>() == false &&
                TerminalSessions.Status(cmd)["viewer_pid"] == null, "");
            var fast = await terminals.Run(cmd.Id, "echo hello-send");
            check("terminal run fast completes (first prompt not mistaken)",
                (bool)fast["completed"]! &&
                fast["command_exit_code"] == null &&
                fast["output"]!.GetValue<string>().Contains("hello-send") &&
                !fast["output"]!.GetValue<string>().Contains("133;D"),
                fast.ToJsonString());
            // wait with a past offset returns the same completion at once.
            var waited = await terminals.Result(cmd.Id,
                (int)fast["offset"]!, 0);
            check("terminal result past completion immediate",
                (bool)waited["completed"]! &&
                waited["output"]!.GetValue<string>().Contains("hello-send") &&
                (int)waited["completion_offset"]! ==
                    (int)fast["completion_offset"]!,
                waited.ToJsonString());
            // Consume cursor: completion advanced it, a default wait
            // does not re-emit the consumed range, and an explicit
            // offset wait re-queries it from the retained buffer.
            check("terminal consume cursor advanced on send",
                (int)fast["consume_cursor"]! ==
                    (int)fast["completion_offset"]!,
                fast.ToJsonString());
            var defaultWait = await terminals.Result(cmd.Id, null, 0);
            check("terminal default result does not repeat consumed",
                !(bool)defaultWait["completed"]!,
                defaultWait.ToJsonString());
            var requery = await terminals.Result(cmd.Id,
                (int)fast["offset"]!, 0);
            check("terminal explicit offset result re-queries consumed",
                (bool)requery["completed"]! &&
                requery["output"]!.GetValue<string>()
                    .Contains("hello-send"),
                requery.ToJsonString());
            check("terminal slice old range output lost",
                TerminalSessions.Slice("abc", 100, 0).OutputLost, "");
            // command_id: exact record recovery, duplicate rejection,
            // unknown/expired id error.
            var byId = await terminals.Run(cmd.Id,
                "echo by-id-line", 30, "cmd-1");
            var byIdWait = await terminals.Result(cmd.Id, null, 0, "cmd-1");
            check("terminal command_id result recovers exact record",
                (bool)byId["completed"]! &&
                byId["command_state"]!.GetValue<string>() == "delivered" &&
                !(bool)byId["already_delivered"]! &&
                (bool)byIdWait["completed"]! &&
                (bool)byIdWait["already_delivered"]! &&
                byIdWait["command_state"]!.GetValue<string>() ==
                    "delivered" &&
                byIdWait["output"]!.GetValue<string>()
                    .Contains("by-id-line") &&
                byIdWait["command_id"]!.GetValue<string>() == "cmd-1",
                byIdWait.ToJsonString());
            var dupError = "";
            try
            {
                await terminals.Run(cmd.Id, "echo dup", 30, "cmd-1");
            }
            catch (ArgumentException e) { dupError = e.Message; }
            check("terminal command_id duplicate rejected",
                dupError.Contains("already used"), dupError);
            var unknownError = "";
            try { await terminals.Result(cmd.Id, null, 0, "no-such-id"); }
            catch (ArgumentException e) { unknownError = e.Message; }
            check("terminal command_id unknown or expired error",
                unknownError.Contains("unknown or expired") &&
                unknownError.Contains("buffer"), unknownError);
            var timedById = await terminals.Run(cmd.Id,
                "ping -n 3 127.0.0.1 >nul & echo id-late", 1, "cmd-2");
            var recoveredById = await terminals.Result(cmd.Id, null, 30,
                "cmd-2");
            check("terminal command_id timeout then result recovery",
                !(bool)timedById["completed"]! &&
                (bool)recoveredById["completed"]! &&
                recoveredById["output"]!.GetValue<string>()
                    .Contains("id-late"),
                recoveredById.ToJsonString());
            // Parallel result during a run waits on the same
            // completion event; both return the output (duplicate
            // delivery is possible by design, see tool description).
            var parallelRun = terminals.Run(cmd.Id,
                "ping -n 3 127.0.0.1 >nul & echo parallel-result", 30,
                "cmd-3");
            var parallelResult = terminals.Result(cmd.Id, null, 30,
                "cmd-3");
            var both = await Task.WhenAll(parallelRun, parallelResult);
            check("terminal result parallel with run same completion",
                both.All(r => (bool)r["completed"]! &&
                    r["output"]!.GetValue<string>()
                        .Contains("parallel-result")),
                both[0].ToJsonString() + both[1].ToJsonString());
            // Lost-response assumption: re-query after delivery still
            // returns the output, marked already_delivered.
            var requeryDelivered = await terminals.Result(cmd.Id, null,
                0, "cmd-3");
            check("terminal result requery after delivered",
                (bool)requeryDelivered["already_delivered"]! &&
                requeryDelivered["output"]!.GetValue<string>()
                    .Contains("parallel-result"),
                requeryDelivered.ToJsonString());
            var fail = await terminals.Run(cmd.Id, "cmd /c exit 7");
            // cmd prompt strings carry no exit code: completion is
            // signalled, command_exit_code stays null.
            check("terminal run cmd failure completes no code",
                (bool)fail["completed"]! &&
                fail["command_exit_code"] == null,
                fail.ToJsonString());
            await terminals.Run(cmd.Id, "set WMCP_SEND_TEST=kept");
            var kept = await terminals.Run(cmd.Id, "echo %WMCP_SEND_TEST%");
            check("terminal run state persists",
                kept["output"]!.GetValue<string>().Contains("kept"),
                kept.ToJsonString());
            await terminals.Run(cmd.Id, "cd \\");
            var pwd = await terminals.Run(cmd.Id, "cd");
            check("terminal run cd persists",
                pwd["output"]!.GetValue<string>().Contains(":\\"),
                pwd.ToJsonString());
            // Consecutive commands each complete on their own signal.
            var consecutiveOk = true;
            for (var i = 0; i < 5; i++)
            {
                var one = await terminals.Run(cmd.Id, $"echo seq-{i}");
                consecutiveOk &= (bool)one["completed"]! &&
                    one["output"]!.GetValue<string>().Contains($"seq-{i}") &&
                    (i == 0 || !one["output"]!.GetValue<string>()
                        .Contains($"seq-{i - 1}"));
            }
            check("terminal run consecutive commands", consecutiveOk, "");
            // Long output: completion still detected, return capped.
            var longOut = await terminals.Run(cmd.Id,
                "for /L %i in (1,1,3000) do @echo long-line-%i-0123456789",
                60);
            check("terminal run long output completes capped",
                (bool)longOut["completed"]! && (bool)longOut["truncated"]! &&
                (bool)longOut["has_more"]! &&
                !(bool)longOut["output_lost"]! &&
                longOut["output"]!.GetValue<string>().Length ==
                    TerminalSessions.DefaultMaxOutputChars &&
                (int)longOut["next_offset"]! ==
                    (int)longOut["offset"]! +
                    TerminalSessions.DefaultMaxOutputChars,
                longOut["output"]!.GetValue<string>().Length.ToString());
            // Paging result from next_offset reconstructs the whole
            // long output; the first segment holds the first lines,
            // not the newest tail.
            var assembled = longOut["output"]!.GetValue<string>();
            var pageOffset = (int)longOut["next_offset"]!;
            var pageGuard = 0;
            while (pageGuard++ < 20)
            {
                var page = await terminals.Result(cmd.Id, pageOffset, 0);
                assembled += page["output"]!.GetValue<string>();
                if (!(bool)page["has_more"]!) break;
                pageOffset = (int)page["next_offset"]!;
            }
            check("terminal result paging reconstructs long output",
                assembled.Contains("long-line-1-") &&
                assembled.Contains("long-line-3000-") &&
                assembled.Length > TerminalSessions.DefaultMaxOutputChars,
                assembled.Length.ToString());
            // Caller-changed cap: small explicit cap, then page rest.
            var smallRun = await terminals.Run(cmd.Id,
                "echo 0123456789abcdef", 30, "cap-1", 5);
            var smallRest = await terminals.Result(cmd.Id,
                (int)smallRun["next_offset"]!, 0, "cap-1", 100);
            check("terminal run caller max_output_chars",
                smallRun["output"]!.GetValue<string>().Length == 5 &&
                (bool)smallRun["has_more"]! &&
                (smallRun["output"]!.GetValue<string>() +
                    smallRest["output"]!.GetValue<string>())
                    .Contains("0123456789abcdef"),
                smallRun.ToJsonString() + smallRest.ToJsonString());
            var badCapError = "";
            try
            {
                await terminals.Run(cmd.Id, "echo x", 30, null, 0);
            }
            catch (ArgumentException e) { badCapError = e.Message; }
            var badResultCapError = "";
            try
            {
                await terminals.Result(cmd.Id, null, 0, null, -1);
            }
            catch (ArgumentException e) { badResultCapError = e.Message; }
            check("terminal invalid max_output_chars rejected",
                badCapError.Contains("max_output_chars") &&
                badResultCapError.Contains("max_output_chars"),
                badCapError + badResultCapError);
            // Slow command with a silent middle: completion, not
            // quietness, decides the return.
            var slow = await terminals.Run(cmd.Id,
                "ping -n 3 127.0.0.1 >nul & echo slow-done", 30);
            check("terminal run slow completes",
                (bool)slow["completed"]! &&
                slow["output"]!.GetValue<string>().Contains("slow-done"),
                slow.ToJsonString());
            // Timeout: returns output so far, command keeps running;
            // wait from the run offset recovers the completion and
            // read sees the rest, without re-sending.
            var timed = await terminals.Run(cmd.Id,
                "ping -n 4 127.0.0.1 >nul & echo late-done", 1);
            check("terminal run timeout reports running",
                !(bool)timed["completed"]! && (bool)timed["timed_out"]! &&
                (bool)timed["running"]!,
                timed.ToJsonString());
            var recovered = await terminals.Result(cmd.Id,
                (int)timed["offset"]!, 30);
            check("terminal result after timeout recovers completion",
                (bool)recovered["completed"]! &&
                recovered["output"]!.GetValue<string>().Contains("late-done"),
                recovered.ToJsonString());
            check("terminal result peek sees output",
                (await terminals.Result(cmd.Id,
                    (int)timed["offset"]!, 0))["output"]!
                    .GetValue<string>().Contains("late-done"), "");
            // Input-only explicit 0 returns at once; wait then collects.
            var inputStart = TerminalSessions.Status(cmd)["output_offset"]!
                .GetValue<int>();
            var inputOnly = await terminals.Run(cmd.Id,
                "echo input-only-line", 0);
            check("terminal run input-only",
                !(bool)inputOnly["completed"]! &&
                !(bool)inputOnly["timed_out"]!,
                inputOnly.ToJsonString());
            var inputWaited = await terminals.Result(cmd.Id, inputStart, 30);
            check("terminal result after input-only",
                (bool)inputWaited["completed"]! &&
                inputWaited["output"]!.GetValue<string>()
                    .Contains("input-only-line"),
                inputWaited.ToJsonString());
            // One-command lag regressions: a multi-line run, a
            // timed-out run, and an input-only send each left a
            // completion that the next run returned as its own
            // output, shifting every later result by one command.
            var multi = await terminals.Run(cmd.Id,
                "echo multi-A\r\necho multi-B", 30, "lag-multi");
            var afterMulti = await terminals.Run(cmd.Id,
                "echo multi-C", 30, "lag-multi-next");
            check("terminal run multi-line returns whole command",
                (bool)multi["completed"]! &&
                multi["output"]!.GetValue<string>().Contains("multi-A") &&
                multi["output"]!.GetValue<string>().Contains("multi-B") &&
                (bool)afterMulti["completed"]! &&
                afterMulti["output"]!.GetValue<string>()
                    .Contains("multi-C") &&
                !afterMulti["output"]!.GetValue<string>()
                    .Contains("multi-B"),
                multi.ToJsonString() + afterMulti.ToJsonString());
            var lagTimed = await terminals.Run(cmd.Id,
                "ping -n 3 127.0.0.1 >nul & echo lag-slow", 1,
                "lag-timeout");
            var afterTimeout = await terminals.Run(cmd.Id,
                "echo lag-next", 30, "lag-timeout-next");
            check("terminal run after timeout returns own output",
                !(bool)lagTimed["completed"]! &&
                (bool)afterTimeout["completed"]! &&
                afterTimeout["output"]!.GetValue<string>()
                    .Contains("lag-next") &&
                !afterTimeout["output"]!.GetValue<string>()
                    .Contains("lag-slow"),
                afterTimeout.ToJsonString());
            await terminals.Run(cmd.Id, "echo lag-input", 0,
                "lag-input-only");
            var afterInput = await terminals.Run(cmd.Id,
                "echo lag-after-input", 30, "lag-input-next");
            check("terminal run after input-only returns own output",
                (bool)afterInput["completed"]! &&
                afterInput["output"]!.GetValue<string>()
                    .Contains("lag-after-input") &&
                !afterInput["output"]!.GetValue<string>()
                    .Contains("lag-input\r"),
                afterInput.ToJsonString());
            var negError = "";
            try { await terminals.Run(cmd.Id, "echo x", -1); }
            catch (ArgumentException e) { negError = e.Message; }
            check("terminal run negative timeout rejected",
                negError.Contains("timeout_seconds"), negError);
            var waitNegError = "";
            try { await terminals.Result(cmd.Id, -1, 1); }
            catch (ArgumentException e) { waitNegError = e.Message; }
            check("terminal result negative offset rejected",
                waitNegError.Contains("offset"), waitNegError);
            var missingError = "";
            try { await terminals.Result("no-such-session", 0, 1); }
            catch (ArgumentException e) { missingError = e.Message; }
            check("terminal result missing session names restart unknown",
                missingError.Contains("unknown") &&
                missingError.Contains("not re-executed"), missingError);

            // Retained-buffer loss is distinguished from paging:
            // feeding past the 1M cap drops the oldest range and a
            // result from offset 0 reports output_lost with the lost
            // range, not merely truncated.
            var lossSession = terminals.Open("cmd", null,
                "test-run-loss", false);
            try
            {
                var lossBase = TerminalSessions.Status(lossSession)
                    ["output_offset"]!.GetValue<int>();
                lossSession.Append(new string('y',
                    TerminalSessions.MaxBufferChars + 100));
                var loss = await terminals.Result(lossSession.Id,
                    lossBase, 0, null, 10);
                check("terminal buffer loss marked output_lost",
                    (bool)loss["output_lost"]! &&
                    (bool)loss["truncated"]! &&
                    (int)loss["lost_from_offset"]! == lossBase &&
                    (int)loss["lost_to_offset"]! > lossBase &&
                    loss["output"]!.GetValue<string>().Length == 10,
                    loss.ToJsonString()[..Math.Min(400,
                        loss.ToJsonString().Length)]);
            }
            finally { terminals.Close(lossSession.Id); }

            // No command-record count cap: over 1000 small commands
            // keep the oldest record recoverable while its range is
            // in the buffer; once output pushes that range out past
            // a shrunken buffer cap, the record expires explicitly.
            var emptyRun = await terminals.Run(cmd.Id, "rem", 30,
                "empty-output");
            check("terminal run output-less command completes",
                (bool)emptyRun["completed"]! &&
                !(bool)emptyRun["timed_out"]!,
                emptyRun.ToJsonString());
            // Simulated completions through the same parser/record
            // path: 1005 real shell runs would dominate suite time
            // without testing anything more about retention.
            for (int i = 0; i < 1005; i++)
            {
                TerminalSessions.RegisterCommand(cmd, $"many-{i}",
                    cmd.TotalOffset);
                cmd.Append($"x{i}\r\n\u001b]133;D\u001b\\");
            }
            await terminals.Result(cmd.Id, null, 0, "many-1004");
            var oldest = await terminals.Result(cmd.Id, null, 0,
                "many-0");
            check("terminal records over 1000 oldest recoverable",
                (bool)oldest["completed"]!, oldest.ToJsonString());
            terminals.ApplySettings(10_000, 50_000);
            cmd.Append(new string('z', 30_000));
            var expiredError = "";
            try
            {
                await terminals.Result(cmd.Id, null, 0, "many-0");
            }
            catch (ArgumentException e) { expiredError = e.Message; }
            check("terminal record expires with buffer range",
                expiredError.Contains("unknown or expired") &&
                expiredError.Contains("buffer"), expiredError);
            terminals.ApplySettings(
                TerminalSessions.MaxBufferChars,
                TerminalSessions.DefaultMaxOutputChars);

            // [terminal] buffer/response config: multiples of
            // 10000 load, other values are explicit errors.
            var cfgDir = Directory.CreateDirectory(Path.Combine(
                Path.GetTempPath(),
                "wmcp-terminal-config-" + Guid.NewGuid().ToString("N")));
            try
            {
                var cfgPath = Path.Combine(cfgDir.FullName, "config.toml");
                File.WriteAllText(cfgPath,
                    "[terminal]\nbuffer_chars = 200000\n" +
                    "max_output_chars = 100000\n");
                var loaded = WindowsMcpCs.Authorization.ServerConfig
                    .Load(cfgPath);
                check("terminal config buffer and cap load",
                    loaded.TerminalBufferChars == 200_000 &&
                    loaded.TerminalMaxOutputChars == 100_000, "");
                File.WriteAllText(cfgPath,
                    "[terminal]\nbuffer_chars = 12345\n");
                var cfgError = "";
                try
                {
                    WindowsMcpCs.Authorization.ServerConfig.Load(cfgPath);
                }
                catch (ArgumentException e) { cfgError = e.Message; }
                check("terminal config non-multiple rejected",
                    cfgError.Contains("buffer_chars") &&
                    cfgError.Contains("10000"), cfgError);
            }
            finally { cfgDir.Delete(recursive: true); }

            // Same-session concurrent sends serialize in order: the
            // second command is written only after the first completes.
            var firstTask = terminals.Run(cmd.Id,
                "ping -n 3 127.0.0.1 >nul & echo first-done", 30);
            var secondTask = terminals.Run(cmd.Id, "echo second-done", 30);
            var first = await firstTask;
            var second = await secondTask;
            check("terminal same-session sends serialized",
                (bool)first["completed"]! && (bool)second["completed"]! &&
                first["output"]!.GetValue<string>().Contains("first-done") &&
                second["output"]!.GetValue<string>().Contains("second-done") &&
                !second["output"]!.GetValue<string>().Contains("first-done"),
                first.ToJsonString() + second.ToJsonString());
        }
        finally { terminals.Close(cmd.Id); }

        var ps = terminals.Open("powershell", null, "test-run-ps", false);
        try
        {
            var ok = await terminals.Run(ps.Id,
                "Write-Output ps-hello", 30);
            check("terminal run powershell completes",
                (bool)ok["completed"]! &&
                (long)ok["command_exit_code"]! == 0 &&
                ok["output"]!.GetValue<string>().Contains("ps-hello"),
                ok.ToJsonString());
            var psMulti = await terminals.Run(ps.Id,
                "$lagPs = 'ps-kept'\nWrite-Output ps-multi-A\n" +
                "Write-Output ps-multi-B", 30, "lag-ps-multi");
            var psAfter = await terminals.Run(ps.Id,
                "Write-Output $lagPs", 30, "lag-ps-next");
            check("terminal run powershell multi-line whole command",
                (bool)psMulti["completed"]! &&
                psMulti["output"]!.GetValue<string>()
                    .Contains("ps-multi-A") &&
                psMulti["output"]!.GetValue<string>()
                    .Contains("ps-multi-B") &&
                psAfter["output"]!.GetValue<string>()
                    .Contains("ps-kept") &&
                !psAfter["output"]!.GetValue<string>()
                    .Contains("ps-multi-B"),
                psMulti.ToJsonString() + psAfter.ToJsonString());
            var bad = await terminals.Run(ps.Id,
                "cmd /c exit 5", 30);
            check("terminal run powershell failure exit code",
                (bool)bad["completed"]! &&
                (long)bad["command_exit_code"]! == 5,
                bad.ToJsonString());
        }
        finally { terminals.Close(ps.Id); }

        // Mirror visible session completes the same way.
        var mirror = terminals.Open("cmd", null,
            "test-run-mirror", true);
        try
        {
            var done = await terminals.Run(mirror.Id,
                "echo mirror-done", 30);
            check("terminal run mirror completes",
                (bool)done["completed"]! &&
                TerminalSessions.Status(mirror)["visible"]!
                    .GetValue<bool>() &&
                done["output"]!.GetValue<string>().Contains("mirror-done"),
                done.ToJsonString());
        }
        finally { terminals.Close(mirror.Id); }

        // Parallel sessions + disconnect recovery: a long command on
        // one session does not block another session, and losing the
        // run response (never awaiting it) does not kill or re-run
        // the command; wait from the pre-run offset recovers it and
        // the counter file proves exactly one execution.
        var counter = Path.Combine(Path.GetTempPath(),
            "windowsmcpcs-counter-" + Guid.NewGuid().ToString("N") + ".txt");
        var longSession = terminals.Open("cmd", null,
            "test-run-long", false);
        var otherSession = terminals.Open("cmd", null,
            "test-run-other", false);
        try
        {
            var preOffset = TerminalSessions.Status(longSession)
                ["output_offset"]!.GetValue<int>();
            var longTask = terminals.Run(longSession.Id,
                $"ping -n 4 127.0.0.1 >nul & echo ran>>\"{counter}\" " +
                "& echo long-done", 30);
            var other = await terminals.Run(otherSession.Id,
                "echo other-done", 30);
            check("terminal other session parallel during long send",
                (bool)other["completed"]! && !longTask.IsCompleted &&
                other["output"]!.GetValue<string>().Contains("other-done"),
                other.ToJsonString());
            var recovered = await terminals.Result(longSession.Id,
                preOffset, 30);
            var longResult = await longTask;
            var runs = File.Exists(counter)
                ? File.ReadAllLines(counter).Length : 0;
            check("terminal disconnect result recovers exactly once",
                (bool)recovered["completed"]! &&
                recovered["output"]!.GetValue<string>()
                    .Contains("long-done") &&
                (bool)longResult["completed"]! && runs == 1,
                $"runs={runs} " + recovered.ToJsonString());
        }
        finally
        {
            terminals.Close(longSession.Id);
            terminals.Close(otherSession.Id);
            try { File.Delete(counter); } catch { }
        }

        // Open reuses by default: named and unnamed same shell/cwd/
        // owner return the live session instead of piling up mirror
        // windows; distinct owner keeps a separate session, and
        // reuse=false with a running name is an error.
        {
            var first = terminals.Open("cmd", null, "test-reuse",
                false, owner: "agent-a");
            var again = terminals.Open("cmd", null, "test-reuse",
                false, owner: "agent-a");
            check("terminal open named reuse",
                ReferenceEquals(first, again) &&
                TerminalSessions.Status(again)["reused"]!
                    .GetValue<bool>() &&
                TerminalSessions.Status(again)["owner"]!
                    .GetValue<string>() == "agent-a", "");
            var unnamed = terminals.Open("cmd", null, null, false,
                owner: "agent-a");
            check("terminal open unnamed reuse same owner",
                ReferenceEquals(first, unnamed), "");
            var separate = terminals.Open("cmd", null, null, false,
                owner: "agent-b");
            check("terminal open distinct owner separate",
                !ReferenceEquals(first, separate), "");
            var reuseRefused = false;
            try
            {
                terminals.Open("cmd", null, "test-reuse", false,
                    reuse: false, owner: "agent-a");
            }
            catch (ArgumentException) { reuseRefused = true; }
            check("terminal open reuse=false running name error",
                reuseRefused, "");
            var title = TerminalSessions.WindowTitle(first);
            check("terminal mirror title has id shell cwd owner",
                title.Contains("test-reuse") && title.Contains("[cmd]") &&
                title.Contains("owner=agent-a") &&
                title.Contains("(mirror)"), title);
            terminals.Close(first.Id);
            terminals.Close(separate.Id);
        }

        // Command ending the shell completes with the shell exit code,
        // and its mirror window closes with the shell.
        var dying = terminals.Open("cmd", null, "test-run-exit", true);
        check("terminal mirror viewer before exit",
            TerminalSessions.Status(dying)["viewer_pid"] != null, "");
        var exited = await terminals.Run(dying.Id, "exit 3", 30);
        check("terminal run shell exit completes",
            (bool)exited["completed"]! &&
            (long)exited["command_exit_code"]! == 3,
            exited.ToJsonString());
        var mirrorGone = false;
        for (var i = 0; i < 50 && !mirrorGone; i++)
        {
            mirrorGone =
                TerminalSessions.Status(dying)["viewer_pid"] == null;
            if (!mirrorGone) await Task.Delay(100);
        }
        check("terminal mirror closes on shell exit", mirrorGone, "");
        terminals.Close(dying.Id);

        // Orphan mirror cleanup: a viewer is an orphan only when
        // its creating server is gone. The batch file name and the
        // embedded server PID are parsed from the command line and
        // the encoded follower script.
        {
            var script = "$serverPid = 4242\nwhile ($true) {}\n";
            var encoded = Convert.ToBase64String(
                System.Text.Encoding.Unicode.GetBytes(script));
            var bat = "@echo off\r\ntitle x\r\n" +
                $"powershell.exe -NoProfile -EncodedCommand {encoded}\r\n";
            var cmdLine = "cmd.exe /k windows-mcp-terminal-" +
                "abc123-0123456789abcdef.log.bat";
            check("terminal orphan mirror bat name parsed",
                TerminalSessions.MirrorBatFileName(cmdLine) ==
                "windows-mcp-terminal-abc123-0123456789abcdef.log.bat",
                "");
            check("terminal orphan mirror server pid parsed",
                TerminalSessions.MirrorServerPid(bat) == 4242, "");
            check("terminal orphan mirror dead server is orphan",
                TerminalSessions.IsOrphanMirror(
                    cmdLine, bat, _ => false), "");
            check("terminal orphan mirror live server kept",
                !TerminalSessions.IsOrphanMirror(
                    cmdLine, bat, _ => true), "");
            check("terminal orphan mirror missing bat is orphan",
                TerminalSessions.IsOrphanMirror(
                    cmdLine, null, _ => true), "");
            check("terminal orphan mirror unrelated cmd kept",
                !TerminalSessions.IsOrphanMirror(
                    "cmd.exe /k echo hi", bat, _ => false), "");
        }

        // Closing a session ends the viewer process itself, not
        // just its status field: the /c console exits with the
        // follower instead of lingering as an orphan window.
        {
            var watched = terminals.Open("cmd", null,
                "test-mirror-close", true);
            var viewerPid = TerminalSessions.Status(watched)
                ["viewer_pid"]!.GetValue<int>();
            terminals.Close(watched.Id);
            var viewerGone = false;
            for (var i = 0; i < 50 && !viewerGone; i++)
            {
                try
                {
                    using var proc = System.Diagnostics.Process
                        .GetProcessById(viewerPid);
                    viewerGone = proc.HasExited;
                }
                catch { viewerGone = true; }
                if (!viewerGone) await Task.Delay(100);
            }
            check("terminal mirror viewer process exits on close",
                viewerGone, $"viewer pid {viewerPid}");
        }
    }
}

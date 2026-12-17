using System.Drawing;
using System.Text.Json.Nodes;
using WindowsMcpCs.Desktop;
using WindowsMcpCs.Tools;

namespace WindowsMcpCs.Tests;

/// <summary>
/// Desktop/input area tests: pure logic and argument validation that do
/// not need an interactive desktop (no real clicks/typing/captures).
/// </summary>
public static class DesktopTests
{
    public static int Run()
    {
        var failures = 0;
        void Check(string name, bool condition, string detail = "")
        {
            Console.WriteLine(
                $"{(condition ? "PASS" : "FAIL")} desktop {name} {detail}");
            if (!condition) failures++;
        }
        void Throws(string name, Action action, string contains)
        {
            try
            {
                action();
                Check(name, false, "(no exception)");
            }
            catch (Exception ex)
            {
                Check(name, ex.Message.Contains(contains),
                    $"({ex.Message})");
            }
        }

        // SnapshotState label semantics
        SnapshotState.Clear();
        Check("labels empty state", !SnapshotState.HasState);
        Throws("labels resolve empty",
            () => SnapshotState.Resolve(0),
            "Desktop state is empty. Please call Snapshot first.");
        SnapshotState.SetLabels(new[] { (10, 20), (30, 40) });
        Check("labels resolve", SnapshotState.Resolve(1) == (30, 40));
        Throws("labels out of range",
            () => SnapshotState.Resolve(2),
            "Failed to find element with label 2: Label 2 out of range");
        Throws("labels negative",
            () => SnapshotState.Resolve(-1), "Label -1 out of range");

        var tools = new DesktopTools();

        // Click validation (no input sent on these paths)
        Throws("click needs loc or label",
            () => tools.Click(new JsonObject()),
            "Either loc or label must be provided.");
        Throws("click negative clicks",
            () => tools.Click(new JsonObject
            {
                ["loc"] = new JsonArray(10, 10),
                ["clicks"] = -1,
            }),
            "clicks must be 0 or more");
        Throws("click bad button",
            () => tools.Click(new JsonObject
            {
                ["loc"] = new JsonArray(10, 10),
                ["button"] = "side",
            }),
            "button must be one of");
        Throws("click label out of range wins over loc",
            () => tools.Click(new JsonObject
            {
                ["loc"] = new JsonArray(10, 10),
                ["label"] = 9,
            }),
            "Failed to find element with label 9");

        // Type validation
        Throws("type needs target",
            () => tools.Type(new JsonObject { ["text"] = "hi" }),
            "Either loc or label must be provided.");
        Throws("type string bool rejected",
            () => tools.Type(new JsonObject
            {
                ["text"] = "hi",
                ["label"] = 0,
                ["clear"] = "yes",
            }),
            "clear must be true or false");
        Throws("type bad caret",
            () => tools.Type(new JsonObject
            {
                ["text"] = "hi",
                ["label"] = 0,
                ["caret_position"] = "middle",
            }),
            "caret_position must be one of");

        // Scroll validation happens before the pointer moves
        Throws("scroll direction mismatch",
            () => tools.Scroll(new JsonObject
            {
                ["type"] = "vertical",
                ["direction"] = "left",
            }),
            "Invalid direction. Use \"up\" or \"down\".");
        Throws("scroll wheel_times",
            () => tools.Scroll(new JsonObject { ["wheel_times"] = 0 }),
            "wheel_times must be 1 or more");
        Throws("scroll bad type",
            () => tools.Scroll(new JsonObject { ["type"] = "diagonal" }),
            "Invalid type");

        // Move validation
        Throws("move from_loc requires drag",
            () => tools.Move(new JsonObject
            {
                ["loc"] = new JsonArray(1, 2),
                ["from_loc"] = new JsonArray(0, 0),
            }),
            "from_loc and duration require drag=True");
        Throws("move duration range",
            () => tools.Move(new JsonObject
            {
                ["loc"] = new JsonArray(1, 2),
                ["drag"] = true,
                ["duration"] = 11,
            }),
            "duration must be between 0 and 10 seconds");
        Throws("move duration bool",
            () => tools.Move(new JsonObject
            {
                ["loc"] = new JsonArray(1, 2),
                ["drag"] = "true",
                ["duration"] = true,
            }),
            "duration must be a finite number");

        // Shortcut key table / aliases / implicit modifiers
        Check("shortcut ctrl+shift+comma",
            Win32.ShortcutVks("ctrl+shift+comma")
                .SequenceEqual(new[] { 0x11, 0x10, 0xBC }));
        Check("shortcut plus is equals key",
            Win32.ShortcutVks("ctrl+plus").SequenceEqual(new[] { 0x11, 0xBB }));
        Check("shortcut win+r",
            Win32.ShortcutVks("win+r").SequenceEqual(new[] { 0x5B, 0x52 }));
        Check("shortcut backspace alias",
            Win32.ShortcutVks("backspace").SequenceEqual(new[] { 0x08 }));
        Check("shortcut capslock alias",
            Win32.ShortcutVks("capslock").SequenceEqual(new[] { 0x14 }));
        Check("shortcut implicit shift",
            Win32.ShortcutVks("ctrl+(")
                .SequenceEqual(new[] { 0x11, 0x10, 0x39 }));
        Check("shortcut f13",
            Win32.ShortcutVks("f13").SequenceEqual(new[] { 0x7C }));
        Throws("shortcut empty part",
            () => Win32.ShortcutVks("ctrl++"), "empty key name");
        Throws("shortcut unknown",
            () => Win32.ShortcutVks("ctrl+banana"), "unknown key name");

        // SendKeys escaping
        Check("sendkeys escape",
            Win32.EscapeTextForSendKeys("a{b}\nc\td\re") ==
            "a{{}b{}}{Enter}c{Tab}de");

        // Multi validation
        Throws("multiselect needs locs or labels",
            () => tools.MultiSelect(new JsonObject()),
            "Either locs or labels must be provided.");
        Throws("multiedit label item shape",
            () => tools.MultiEdit(new JsonObject
            {
                ["labels"] = new JsonArray(new JsonArray(0)),
            }),
            "Each label item must be [label, text]");
        Throws("multiedit label resolve prevalidated",
            () => tools.MultiEdit(new JsonObject
            {
                ["labels"] = new JsonArray(
                    new JsonArray(0, "x"), new JsonArray(9, "y")),
            }),
            "Failed to process labels: Label 9 out of range");
        Throws("multiedit text must be string",
            () => tools.MultiEdit(new JsonObject
            {
                ["labels"] = new JsonArray(new JsonArray(0, 42)),
            }),
            "must be a string, not 42");

        // App launch_executable validation
        Throws("app executable required",
            () => tools.App(new JsonObject
            {
                ["mode"] = "launch_executable",
            }),
            "executable is required");
        Throws("app executable rejects name",
            () => tools.App(new JsonObject
            {
                ["mode"] = "launch_executable",
                ["executable"] = @"C:\Windows\notepad.exe",
                ["name"] = "Notepad",
            }),
            "not supported for mode=\"launch_executable\"");
        Throws("app executable missing file",
            () => tools.App(new JsonObject
            {
                ["mode"] = "launch_executable",
                ["executable"] = @"C:\definitely\missing\nope.exe",
            }),
            "Executable does not exist");
        Throws("app args rejected outside launch_executable",
            () => tools.App(new JsonObject
            {
                ["mode"] = "launch",
                ["name"] = "Notepad",
                ["args"] = new JsonArray("x"),
            }),
            "require mode=\"launch_executable\"");

        // Snapshot/Screenshot error-text paths (no capture taken)
        var domError = tools.Snapshot(new JsonObject
        {
            ["use_dom"] = true,
            ["use_ui_tree"] = false,
        });
        Check("snapshot use_dom requires ui tree",
            domError.PlainText().Contains(
                "use_dom=True requires use_ui_tree=True"),
            domError.PlainText());
        var regionError = tools.Snapshot(new JsonObject
        {
            ["region"] = new JsonArray(0, 0, 0, 10),
            ["use_ui_tree"] = false,
        });
        Check("snapshot region xyxy",
            regionError.PlainText().Contains(
                "region must satisfy right > left and bottom > top"),
            regionError.PlainText());
        var comboError = tools.Screenshot(new JsonObject
        {
            ["window_title"] = "Notepad",
            ["display"] = new JsonArray(0),
        });
        Check("screenshot window+display combo",
            comboError.PlainText().Contains(
                "window capture cannot combine with display/region"),
            comboError.PlainText());
        // Integer selectors must parse: pid as a C# int-backed JsonValue
        // and window_hwnd above Int32 range (regression:
        // 'pid must be an integer' for a plain integer argument).
        var shotPid = tools.Screenshot(new JsonObject { ["pid"] = 999999 });
        Check("screenshot pid int parses",
            !shotPid.PlainText().Contains("must be an integer"),
            shotPid.PlainText());
        var shotHwnd = tools.Screenshot(new JsonObject
        { ["window_hwnd"] = 5000000000L });
        Check("screenshot window_hwnd large int parses",
            !shotHwnd.PlainText().Contains("must be an integer"),
            shotHwnd.PlainText());
        var shotHwndText = tools.Screenshot(new JsonObject
        { ["window_hwnd"] = "5000000000" });
        Check("screenshot window_hwnd text parses",
            !shotHwndText.PlainText().Contains("must be an integer"),
            shotHwndText.PlainText());

        // Fuzzy + title case (Start Menu / window matching)
        Check("fuzzy extract",
            Win32.FuzzyExtractOne("notepad",
                new[] { "Calculator", "Notepad" })?.Name == "Notepad");
        Check("fuzzy cutoff",
            Win32.FuzzyExtractOne("zzzzzz",
                new[] { "Calculator", "Notepad" }) == null);
        Check("title case",
            Win32.TitleCase("microsoft edge") == "Microsoft Edge");

        // Screenshot scale/cap environment handling
        var oldScale = Environment.GetEnvironmentVariable(
            "WINDOWS_MCP_SCREENSHOT_SCALE");
        var oldCap = Environment.GetEnvironmentVariable(
            "WINDOWS_MCP_MAX_IMAGE_SIZE");
        try
        {
            Environment.SetEnvironmentVariable(
                "WINDOWS_MCP_SCREENSHOT_SCALE", "2");
            Check("scale clamped high", Screenshotter.ScreenshotScale() == 1.0);
            Environment.SetEnvironmentVariable(
                "WINDOWS_MCP_SCREENSHOT_SCALE", "0.05");
            Check("scale clamped low", Screenshotter.ScreenshotScale() == 0.1);
            Environment.SetEnvironmentVariable(
                "WINDOWS_MCP_SCREENSHOT_SCALE", "banana");
            Check("scale invalid", Screenshotter.ScreenshotScale() == 1.0);
            Environment.SetEnvironmentVariable(
                "WINDOWS_MCP_MAX_IMAGE_SIZE", "none");
            Check("cap none", Screenshotter.MaxImageSize() == null);
            Environment.SetEnvironmentVariable(
                "WINDOWS_MCP_MAX_IMAGE_SIZE", "800x600");
            Check("cap parsed",
                Screenshotter.MaxImageSize() == (800, 600));
            Environment.SetEnvironmentVariable(
                "WINDOWS_MCP_MAX_IMAGE_SIZE", "junk");
            Check("cap invalid default",
                Screenshotter.MaxImageSize() == (1920, 1080));
        }
        finally
        {
            Environment.SetEnvironmentVariable(
                "WINDOWS_MCP_SCREENSHOT_SCALE", oldScale);
            Environment.SetEnvironmentVariable(
                "WINDOWS_MCP_MAX_IMAGE_SIZE", oldCap);
        }

        // save_path rules
        var tmp = Directory.CreateDirectory(Path.Combine(
            Path.GetTempPath(),
            "windowsmcpcs-desktop-tests-" + Guid.NewGuid().ToString("N")));
        try
        {
            var png = new byte[] { 1, 2, 3 };
            var saved = Screenshotter.SaveScreenshot(
                png, Path.Combine(tmp.FullName, "shot"));
            Check("save appends png", saved.EndsWith("shot.png") &&
                                       File.Exists(saved));
            Throws("save never overwrites",
                () => Screenshotter.SaveScreenshot(
                    png, Path.Combine(tmp.FullName, "shot.png")),
                "File exists");
            var inDir = Screenshotter.SaveScreenshot(png, tmp.FullName);
            Check("save directory timestamped",
                Path.GetFileName(inDir).StartsWith("screenshot-") &&
                inDir.EndsWith(".png"));
            Throws("save relative rejected",
                () => Screenshotter.SaveScreenshot(png, "relative.png"),
                "save_path must be an absolute path");
        }
        finally
        {
            try { tmp.Delete(recursive: true); } catch { }
        }

        // Semantic tree rendering + label numbering
        var interactive = new UiTree.ElementNode
        {
            Name = "OK",
            ControlType = "Button",
            WindowName = "Dlg",
            Bounds = new Rectangle(0, 0, 100, 40),
            Center = (50, 20),
            Metadata = new() { ["is_enabled"] = true },
        };
        var scrollable = new UiTree.ElementNode
        {
            Name = "List",
            ControlType = "List",
            WindowName = "Dlg",
            Bounds = new Rectangle(0, 50, 100, 100),
            Center = (50, 100),
            Metadata = new()
            {
                ["vertical_scrollable"] = true,
                ["vertical_scroll_percent"] = 25.0,
            },
            IsScrollable = true,
        };
        var root = new UiTree.SemanticNode
        {
            ControlType = "Desktop",
            ElementType = "desktop",
            Name = "Desktop",
        };
        var windowNode = new UiTree.SemanticNode
        {
            ControlType = "Window",
            ElementType = "window",
            Name = "Dlg",
            WindowName = "Dlg",
        };
        windowNode.Children.Add(new UiTree.SemanticNode
        {
            ControlType = "Button",
            ElementType = "interactive",
            Name = "OK",
            WindowName = "Dlg",
            Center = (50, 20),
            Element = interactive,
        });
        windowNode.Children.Add(new UiTree.SemanticNode
        {
            ControlType = "List",
            ElementType = "scrollable",
            Name = "List",
            WindowName = "Dlg",
            Center = (50, 100),
            Metadata = scrollable.Metadata,
            Element = scrollable,
        });
        root.Children.Add(windowNode);
        var treeText = UiTree.SemanticTreeToString(new UiTree.TreeCapture
        {
            Interactive = new() { interactive },
            Scrollable = new() { scrollable },
            SemanticRoot = root,
            ElementLimit = 500,
        });
        Check("semantic tree labels",
            treeText.Contains("[#0] (50,20) button \"OK\"") &&
            treeText.Contains("[#1] (50,100) list \"List\"") &&
            treeText.Contains("[v:25%]"),
            treeText);

        // Display inventory shape (skipped without a desktop)
        try
        {
            var inventory = DisplayInfo.Inventory();
            if (inventory.Count > 0)
            {
                var first = inventory[0]!.AsObject();
                Check("display inventory fields",
                    first.ContainsKey("index") &&
                    first.ContainsKey("device") &&
                    first.ContainsKey("bounds") &&
                    first.ContainsKey("work_area") &&
                    first.ContainsKey("effective_dpi") &&
                    first.ContainsKey("scale"));
            }
            else
            {
                Console.WriteLine(
                    "SKIP desktop display inventory (no displays)");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine(
                $"SKIP desktop display inventory ({ex.Message})");
        }

        SnapshotState.Clear();
        return failures;
    }
}

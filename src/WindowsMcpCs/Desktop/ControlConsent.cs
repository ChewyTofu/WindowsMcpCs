using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows.Forms;

namespace WindowsMcpCs.Desktop;

/// <summary>
/// Countdown prompt shown before AI starts a new desktop control period
/// (port of py desktop/control_consent.py).
///
/// The dialog runs in its own process — the same executable re-launched
/// with <see cref="ChildArgument"/> — so a crash or hang there cannot take
/// the MCP server with it, and the child never writes to a stream shared
/// with the stdio transport. The answer travels as the exit code
/// (allow=10, deny=11, timeout=12; anything else is an error).
///
/// Entry point: Program.cs belongs to the core area, so the child mode is
/// intercepted by a module initializer, which runs before Main in the
/// re-launched process. No Program.cs change is needed; the only contract
/// is that the argument stays reserved for this use.
/// </summary>
internal static class ControlConsent
{
    public const string ChildArgument = "--windows-mcp-consent";

    private static readonly object Gate = new();
    private static Process? _process;

    // Distinct from 0/1, which a crashed process can also return.
    private static readonly Dictionary<string, int> ExitCodes = new()
    {
        ["allow"] = 10,
        ["deny"] = 11,
        ["timeout"] = 12,
    };

    [ModuleInitializer]
    internal static void InterceptChildProcess()
    {
        var args = Environment.GetCommandLineArgs();
        var index = Array.IndexOf(args, ChildArgument);
        if (index < 0) return;
        var seconds = index + 1 < args.Length && int.TryParse(args[index + 1], out var parsed)
            ? parsed
            : 10;
        var tag = index + 2 < args.Length ? args[index + 2] : "";
        string answer;
        try
        {
            answer = ShowDialog(seconds, tag);
        }
        catch
        {
            Environment.Exit(1);
            return;
        }
        Environment.Exit(ExitCodes[answer]);
    }

    /// <summary>Show the prompt and return allow, deny, timeout or error.</summary>
    public static string Ask(int seconds, string languageTag = "")
    {
        Process process;
        lock (Gate)
        {
            if (_process is { HasExited: false } previous)
            {
                try { previous.Kill(); } catch { /* A cancelled request left its prompt open. */ }
            }
            var start = new ProcessStartInfo
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                // stdio transport: never share the MCP pipes.
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            var processPath = Environment.ProcessPath
                ?? Process.GetCurrentProcess().MainModule?.FileName
                ?? throw new InvalidOperationException("cannot locate own executable");
            start.FileName = processPath;
            if (string.Equals(
                    Path.GetFileNameWithoutExtension(processPath), "dotnet",
                    StringComparison.OrdinalIgnoreCase))
            {
                // Running as `dotnet app.dll`: re-launch the same assembly.
                var entry = Assembly.GetEntryAssembly()?.Location;
                if (string.IsNullOrEmpty(entry))
                    throw new InvalidOperationException("cannot locate entry assembly");
                start.ArgumentList.Add(entry);
            }
            start.ArgumentList.Add(ChildArgument);
            start.ArgumentList.Add(seconds.ToString());
            start.ArgumentList.Add(languageTag);
            process = _process = Process.Start(start)
                ?? throw new InvalidOperationException("consent prompt did not start");
            process.StandardInput.Close();
        }
        if (!process.WaitForExit((seconds + 15) * 1000))
        {
            try { process.Kill(); } catch { }
            process.WaitForExit();
            return "error";
        }
        return ExitCodes.FirstOrDefault(pair => pair.Value == process.ExitCode).Key ?? "error";
    }

    private static string ShowDialog(int seconds, string tag)
    {
        // Sharp text on scaled displays; failure only costs crispness.
        try { Application.SetHighDpiMode(HighDpiMode.PerMonitorV2); } catch { }
        var family = tag switch
        {
            "zh-CN" => "Microsoft YaHei",
            "zh-TW" => "Microsoft JhengHei",
            "ja" => "Yu Gothic UI",
            "ko" => "Malgun Gothic",
            _ => "Segoe UI",
        };

        var answer = "timeout";
        using var form = new Form
        {
            Text = "Windows-MCP",
            TopMost = true,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            ShowInTaskbar = false,
            StartPosition = FormStartPosition.Manual,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(28, 22, 28, 22),
            // Click-only: no AcceptButton/CancelButton, so Enter/Escape
            // cannot answer and no key is still held when control begins.
            AcceptButton = null,
            CancelButton = null,
        };

        var layout = new TableLayoutPanel
        {
            ColumnCount = 1,
            RowCount = 4,
            AutoSize = true,
            Dock = DockStyle.Fill,
        };
        var title = new Label
        {
            Text = "AI is about to take control of this computer",
            Font = new Font(family, 14, FontStyle.Bold),
            AutoSize = true,
            Anchor = AnchorStyles.None,
        };
        var countdown = new Label
        {
            Font = new Font(family, 11),
            AutoSize = true,
            Anchor = AnchorStyles.None,
            Margin = new Padding(0, 8, 0, 2),
        };
        var note = new Label
        {
            Text = "If you keep using the computer without answering, you stay in control.",
            Font = new Font(family, 9),
            ForeColor = Color.FromArgb(0x55, 0x55, 0x55),
            AutoSize = true,
            Anchor = AnchorStyles.None,
            Margin = new Padding(0, 0, 0, 14),
        };
        var buttons = new FlowLayoutPanel
        {
            AutoSize = true,
            Anchor = AnchorStyles.None,
            FlowDirection = FlowDirection.LeftToRight,
        };

        var finishing = false;
        void Finish(string value)
        {
            answer = value;
            finishing = true;
            form.Close();
        }

        foreach (var (label, value) in new[] { ("Allow now", "allow"), ("Deny", "deny") })
        {
            var button = new Button
            {
                Text = label,
                Font = new Font(family, 10),
                AutoSize = true,
                MinimumSize = new Size(110, 34),
                Margin = new Padding(8, 0, 8, 0),
                TabStop = false, // Answer by click only.
            };
            var captured = value;
            button.Click += (_, _) => Finish(captured);
            buttons.Controls.Add(button);
        }

        layout.Controls.Add(title);
        layout.Controls.Add(countdown);
        layout.Controls.Add(note);
        layout.Controls.Add(buttons);
        form.Controls.Add(layout);

        form.FormClosing += (_, e) =>
        {
            // The window's own close button is a Deny; Finish() closes
            // (Allow/Deny/timeout) already carry their answer.
            if (!finishing && e.CloseReason == CloseReason.UserClosing)
                answer = "deny";
        };

        var left = seconds;
        var timer = new System.Windows.Forms.Timer { Interval = 1000 };
        void Tick()
        {
            if (left <= 0)
            {
                timer.Stop();
                Finish("timeout");
                return;
            }
            countdown.Text = $"Starting in {left} s";
            left--;
        }
        timer.Tick += (_, _) => Tick();
        form.Shown += (_, _) =>
        {
            var screen = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1024, 768);
            form.Location = new Point(
                screen.X + (screen.Width - form.Width) / 2,
                screen.Y + (screen.Height - form.Height) / 3);
            form.Activate();
        };
        Tick();
        timer.Start();
        Application.Run(form);
        timer.Stop();
        return answer;
    }
}

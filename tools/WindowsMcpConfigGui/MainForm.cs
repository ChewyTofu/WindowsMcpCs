using System.Globalization;

namespace WindowsMcpConfigGui;

internal sealed class MainForm : Form
{
    private const int ToolToggleColumns = 6;
    private const int ToolToggleColumnWidth = 158;
    private const int ToolToggleRowHeight = 30;
    private AuthorizationConfig _config = AuthorizationConfig.CreateDefault();
    private ServerSettings _server = ServerSettings.CreateDefault();
    private readonly DarkComboBox _transportBox = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 180 };
    private readonly TextBox _hostBox = new() { Width = 200 };
    private readonly TextBox _portBox = new() { Width = 90 };
    private readonly TextBox _authKeyBox = new() { Width = 420, UseSystemPasswordChar = true };
    private readonly CheckBox _showAuthKeyBox = new() { Text = "Show key", Appearance = Appearance.Button, Width = 96, Height = 28, Margin = new Padding(8, 3, 0, 3), TextAlign = ContentAlignment.MiddleCenter };
    private readonly Dictionary<string, CheckBox> _toolBoxes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Label _unknownExcludedLabel = new() { AutoSize = true };
    private readonly CheckBox _allowBackgroundBox = new() { Text = "Allow", Appearance = Appearance.Button, Width = 96, Height = 28, Margin = new Padding(0, 3, 0, 3), TextAlign = ContentAlignment.MiddleCenter };
    private readonly CheckBox _controlEnabledBox = new() { Text = "Enabled", Appearance = Appearance.Button, Width = 96, Height = 28, Margin = new Padding(0, 3, 0, 3), TextAlign = ContentAlignment.MiddleCenter };
    private readonly TextBox _idleTimeoutBox = new() { Width = 90 };
    private readonly DarkComboBox _terminalShellBox = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 180 };
    // Values are in units of 10,000 characters (100 = 1,000,000).
    private readonly NumericUpDown _terminalBufferBox = new()
    {
        Width = 120, Minimum = 1, Maximum = 100_000, Increment = 1,
        ThousandsSeparator = true,
    };
    private readonly NumericUpDown _terminalMaxOutputBox = new()
    {
        Width = 120, Minimum = 1, Maximum = 100_000, Increment = 1,
        ThousandsSeparator = true,
    };
    private string _originalText = "";
    private bool _loading;
    private bool _dirty;

    private readonly TextBox _pathBox = new();
    private readonly ListBox _modeList = new() { Dock = DockStyle.Fill, IntegralHeight = false, Margin = new Padding(0, 2, 0, 8) };
    private readonly Label _activeModeLabel = new() { AutoSize = true, Font = new Font("Segoe UI", 9, FontStyle.Bold) };
    private readonly DarkComboBox _extendsBox = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill, Height = 32, DropDownWidth = 240, Margin = new Padding(0, 2, 0, 6) };
    private readonly DataGridView _grid = new();
    private readonly TextBox _statusLog = new()
    {
        Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
        Height = 80, BorderStyle = BorderStyle.FixedSingle,
    };
    private readonly Button _saveButton = new() { Text = "Save", Width = 96, Height = 32, Tag = "accent" };
    private Button _renameModeButton = new();
    private Button _deleteModeButton = new();
    private string _lastValidationSignature = "\0";
    private string _lastValidDecimalText = "";
    private bool _revertingDecimalText;

    private ModeConfig? SelectedMode =>
        _modeList.SelectedItem is string item ? _config.FindMode(item) : null;

    public MainForm()
    {
        Text = "Windows-MCP Authorization Config";
        var workingArea = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1400, 850);
        Width = Math.Min(1400, Math.Max(1024, workingArea.Width - 80));
        Height = Math.Min(850, Math.Max(640, workingArea.Height - 80));
        MinimumSize = new Size(1024, 640);
        Font = new Font("Segoe UI", 10);
        StartPosition = FormStartPosition.CenterScreen;
        BuildLayout();
        RefreshServerControls();
        ApplyDarkTheme(this);
        WireEvents();

        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string fallbackPath = Path.Combine(profile, ".windows-mcp", "config.toml");
        string? rememberedPath = AppSettings.LoadLastConfigPath();
        _pathBox.Text = AppSettings.ChooseStartupConfigPath(
            rememberedPath, fallbackPath, File.Exists);
        if (File.Exists(_pathBox.Text))
        {
            try { LoadFromPath(_pathBox.Text, showWarnings: false); }
            catch (Exception ex) { SetStatus($"Could not load existing config: {ex.Message}"); RefreshAll(); }
        }
        else
        {
            RefreshAll();
            SetStatus("No config at the remembered or suggested path yet. Use New to create one, or Open an existing config.toml.");
        }
    }

    private void BuildLayout()
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            Padding = new Padding(14),
        };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Controls.Add(root);

        var pathRow = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 5, RowCount = 1,
            Padding = new Padding(0, 0, 0, 8),
        };
        pathRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        pathRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        pathRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        pathRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        pathRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        pathRow.Controls.Add(new Label { Text = "Config path", AutoSize = true, Margin = new Padding(0, 8, 10, 0) }, 0, 0);
        _pathBox.Dock = DockStyle.Fill;
        _pathBox.Height = 34;
        _pathBox.Margin = new Padding(0, 4, 8, 4);
        pathRow.Controls.Add(_pathBox, 1, 0);
        pathRow.Controls.Add(MakeButton("Open", OpenConfig, 96), 2, 0);
        pathRow.Controls.Add(MakeButton("New", NewConfig, 96), 3, 0);
        _saveButton.Click += (_, _) => Save();
        pathRow.Controls.Add(_saveButton, 4, 0);
        root.Controls.Add(pathRow, 0, 0);

        var topRow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(0, 2, 0, 10),
        };
        topRow.Controls.Add(new Label
        {
            Text = "Edit the selected mode. GUI tools may also use +control to take desktop control. No rule means deny. Final shows the result after inheritance.",
            AutoSize = true,
            Margin = new Padding(22, 3, 0, 0),
        });
        root.Controls.Add(topRow, 0, 1);

        var middle = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
        middle.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 264));
        middle.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        // Custom fixed-size tab header instead of TabControl: the native
        // control paints a light header/border and enlarges the selected
        // tab, which breaks the dark theme and shifts the layout.
        var tabHost = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2,
            Margin = new Padding(0), Padding = new Padding(0),
        };
        tabHost.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        tabHost.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var tabHeader = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, WrapContents = false,
            Margin = new Padding(0), Padding = new Padding(0),
        };
        var authorizationPage = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0) };
        authorizationPage.Controls.Add(middle);
        var serverPage = BuildServerTab();
        serverPage.Visible = false;
        var authorizationTabButton = MakeTabButton("Authorization");
        var serverTabButton = MakeTabButton("Server");
        void SelectTab(bool authorization)
        {
            authorizationPage.Visible = authorization;
            serverPage.Visible = !authorization;
            StyleTabButton(authorizationTabButton, authorization);
            StyleTabButton(serverTabButton, !authorization);
        }
        authorizationTabButton.Click += (_, _) => SelectTab(true);
        serverTabButton.Click += (_, _) => SelectTab(false);
        tabHeader.Controls.Add(authorizationTabButton);
        tabHeader.Controls.Add(serverTabButton);
        tabHost.Controls.Add(tabHeader, 0, 0);
        var tabPages = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0) };
        tabPages.Controls.Add(serverPage);
        tabPages.Controls.Add(authorizationPage);
        tabHost.Controls.Add(tabPages, 0, 1);
        SelectTab(true);
        root.Controls.Add(tabHost, 0, 2);

        // Modes is a fixed sidebar, not a scrolling column: the list
        // absorbs spare height while every action stays visible, so
        // no scrollbar ever separates it from the grid.
        var modePanel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 9,
            Padding = new Padding(10), Margin = new Padding(0, 0, 10, 0), Tag = "panel",
        };
        modePanel.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // Modes
        modePanel.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // active mode
        modePanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); // list
        modePanel.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // set active
        modePanel.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // preset
        modePanel.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // add/rename/delete
        modePanel.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // Extends label
        modePanel.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // Extends box
        modePanel.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // note
        var modesLabel = SectionLabel("Modes");
        modesLabel.Margin = new Padding(0, 0, 0, 4);
        modePanel.Controls.Add(modesLabel, 0, 0);
        _activeModeLabel.Margin = new Padding(0, 0, 0, 8);
        modePanel.Controls.Add(_activeModeLabel, 0, 1);
        modePanel.Controls.Add(_modeList, 0, 2);
        modePanel.Controls.Add(MakeModeButton("Set as active", SetAsActive), 0, 3);
        modePanel.Controls.Add(MakeModeButton("Set as default", SetSelectedModeAsDefault), 0, 4);
        var modeActions = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 3, RowCount = 1,
            Margin = new Padding(0), Padding = new Padding(0), Tag = "panel",
        };
        for (int i = 0; i < 3; i++)
            modeActions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / 3));
        modeActions.Controls.Add(MakeModeButton("Add", AddMode, compact: true), 0, 0);
        _renameModeButton = MakeModeButton("Rename", RenameMode, compact: true);
        _deleteModeButton = MakeModeButton("Delete", DeleteMode, compact: true);
        _deleteModeButton.Margin = new Padding(0, 4, 0, 4);
        modeActions.Controls.Add(_renameModeButton, 1, 0);
        modeActions.Controls.Add(_deleteModeButton, 2, 0);
        modePanel.Controls.Add(modeActions, 0, 5);
        modePanel.Controls.Add(new Label
        {
            Text = "Extends", AutoSize = true,
            Font = new Font("Segoe UI", 10, FontStyle.Bold),
            Margin = new Padding(0, 12, 0, 2),
        }, 0, 6);
        modePanel.Controls.Add(_extendsBox, 0, 7);
        modePanel.Controls.Add(new Label
        {
            Text = "Blank / inherit is omitted\nfrom TOML. No rule = deny.",
            AutoSize = false, Dock = DockStyle.Fill, Height = 48,
            Font = new Font("Segoe UI", 8.5f), Margin = new Padding(0),
        }, 0, 8);
        middle.Controls.Add(modePanel, 0, 0);

        ConfigureGrid();
        middle.Controls.Add(_grid, 1, 0);

        var logPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, AutoSize = true,
            Padding = new Padding(12, 8, 12, 12), Margin = new Padding(0, 10, 0, 0), Tag = "panel",
        };
        logPanel.Controls.Add(SectionLabel("Log"));
        _statusLog.Dock = DockStyle.Fill;
        _statusLog.Text =
            "Security: after saving, make this config read-only to the restricted muse account " +
            "(human account writes, muse only reads). This editor does not change ACLs.";
        logPanel.Controls.Add(_statusLog);
        root.Controls.Add(logPanel, 0, 3);
    }

    private static Label SectionLabel(string text) => new()
    {
        Text = text, AutoSize = true, Font = new Font("Segoe UI", 12, FontStyle.Bold),
        Margin = new Padding(0, 0, 0, 10),
    };

    private static Button MakeButton(string text, Action action, int width = 170)
    {
        var button = new Button { Text = text, Width = width, Height = 32, Margin = new Padding(0, 4, 8, 4) };
        button.Click += (_, _) => action();
        return button;
    }

    private static Button MakeModeButton(string text, Action action, bool compact = false)
    {
        var button = new Button
        {
            Text = text, Dock = DockStyle.Fill, Height = 30,
            Font = new Font("Segoe UI", compact ? 8.5f : 10, FontStyle.Bold),
            Margin = compact ? new Padding(0, 4, 4, 4) : new Padding(0, 4, 0, 4),
        };
        if (compact) button.Margin = new Padding(0, 4, 4, 4);
        button.Click += (_, _) => action();
        return button;
    }

    private static Button MakeTabButton(string text) => new()
    {
        Text = text, Width = 150, Height = 34, Font = new Font("Segoe UI", 10, FontStyle.Bold),
        MinimumSize = new Size(150, 34), MaximumSize = new Size(150, 34),
        Margin = new Padding(0, 0, 6, 2), Tag = "tab",
    };

    private static void StyleTabButton(Button button, bool selected)
    {
        button.BackColor = selected ? Color.FromArgb(47, 75, 122) : Color.FromArgb(43, 49, 62);
        button.ForeColor = TextColor;
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderColor = selected ? AccentColor : BorderColor;
        button.FlatAppearance.BorderSize = 1;
        button.FlatAppearance.MouseOverBackColor = Color.FromArgb(54, 61, 76);
        button.FlatAppearance.MouseDownBackColor = Color.FromArgb(38, 44, 56);
    }

    // width > 0: fixed compact width, left-aligned (inputs/toggles must
    // not stretch across the tab). width == 0: fill the column.
    // height > 0: multi-row control (Enabled tools grid). It must not
    // use DockStyle.Left: left docking stretches the control to the
    // cell height, and the AutoSize row is sized from the label
    // (~38px), which clipped the 120px tool grid to its first row.
    // Anchoring top-left with an explicit min/max height makes the
    // AutoSize row grow to the full grid height instead.
    private static void AddSetting(TableLayoutPanel panel, int row, string label, Control control, int width = 0, int height = 0)
    {
        panel.Controls.Add(new Label
        {
            Text = label, AutoSize = false, Width = 170, Height = 32, Font = new Font("Segoe UI", 10, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(0, 3, 10, 3),
        }, 0, row);
        control.Margin = new Padding(0, 3, 0, 3);
        if (width > 0 && height > 0)
        {
            control.Dock = DockStyle.None;
            control.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            control.Size = new Size(width, height);
            control.MinimumSize = new Size(width, height);
            control.MaximumSize = new Size(width, height);
        }
        else if (width > 0)
        {
            control.Dock = DockStyle.Left;
            control.Width = width;
            control.MinimumSize = new Size(width, 0);
            control.MaximumSize = new Size(width, 0);
        }
        else
        {
            control.MinimumSize = new Size(0, 32);
            control.Dock = DockStyle.Fill;
        }
        panel.Controls.Add(control, 1, row);
    }


    private Panel BuildServerTab()
    {
        var tab = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0) };
        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        var panel = new TableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, RowCount = 17,
            Padding = new Padding(14), Tag = "panel",
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
        };
        for (int i = 0; i < 17; i++)
            panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        // Span the scroll viewport so the panel background uses the
        // full tab width instead of clustering at the left.
        scroll.Resize += (_, _) => panel.Width = scroll.ClientSize.Width;
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 180));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        panel.Controls.Add(SectionLabel("Server"), 0, 0);
        _transportBox.Items.AddRange(ServerSettings.Transports);
        AddSetting(panel, 1, "Transport", _transportBox, 220);
        AddSetting(panel, 2, "Host", _hostBox, 260);
        AddSetting(panel, 3, "Port", _portBox, 90);
        AddSetting(panel, 4, "Background run", _allowBackgroundBox, 96);
        // Fixed width + panel tag: a Fill flow panel paints a
        // full-width background strip behind the key box.
        var authRow = new FlowLayoutPanel
        {
            AutoSize = false, WrapContents = false, Height = 34, Tag = "panel",
            Margin = new Padding(0),
        };
        _authKeyBox.Margin = new Padding(0, 3, 0, 3);
        authRow.Controls.Add(_authKeyBox);
        authRow.Controls.Add(_showAuthKeyBox);
        AddSetting(panel, 5, "Auth key", authRow, 420 + 8 + 96);
        var toolGrid = BuildToolCheckboxes();
        AddSetting(panel, 6, "Enabled tools", toolGrid, toolGrid.Width, toolGrid.Height);
        panel.Controls.Add(_unknownExcludedLabel, 1, 7);
        panel.Controls.Add(SectionLabel("Desktop control"), 0, 8);
        AddSetting(panel, 9, "Control", _controlEnabledBox, 96);
        AddSetting(panel, 10, "Idle timeout sec", _idleTimeoutBox, 90);
        panel.Controls.Add(SectionLabel("Terminal session"), 0, 11);
        _terminalShellBox.Items.AddRange(ServerSettings.TerminalShells);
        AddSetting(panel, 12, "Default shell", _terminalShellBox, 220);
        AddSetting(panel, 13, "Output buffer x10k", _terminalBufferBox, 140);
        AddSetting(panel, 14, "Response cap x10k", _terminalMaxOutputBox, 140);
        var terminalNote = new Label
        {
            Text = "Values are in units of 10,000 characters. Buffer keeps " +
                   "that much clean output per terminal session; " +
                   "command records expire when their output leaves the buffer " +
                   "(no separate record count). Response cap is the default " +
                   "max_output_chars; a caller value still wins. Both apply " +
                   "without a server restart.",
            AutoSize = false, Dock = DockStyle.Fill, Height = 44,
            Margin = new Padding(0, 4, 0, 0),
        };
        panel.Controls.Add(terminalNote, 1, 15);
        var note = new Label
        {
            Text = "Server, tools, and control settings are saved together with " +
                   "authorization. Unknown keys in those sections and unknown " +
                   "sections (such as [security]) are preserved. The auth key " +
                   "is masked, never logged, and written back exactly as loaded " +
                   "unless you edit it. Unchecked tools are written to " +
                   "[tools] exclude and disappear from tools/list; transport, " +
                   "host, port, and tool changes need a server restart. The terminal-session " +
                   "default shell applies to the next terminal session without " +
                   "a restart. Background run is off by default: with it off, " +
                   "the server refuses to start when no console window is " +
                   "visible (hidden or detached launch).",
            AutoSize = false, Dock = DockStyle.Fill, Height = 72, Margin = new Padding(0, 10, 0, 0),
        };
        panel.Controls.Add(note, 0, 16);
        panel.SetColumnSpan(note, 2);
        scroll.Controls.Add(panel);
        tab.Controls.Add(scroll);
        return tab;
    }

    private TableLayoutPanel BuildToolCheckboxes()
    {
        // Fixed compact columns with a fixed total width: without it
        // AddSetting docks the grid Fill and TableLayoutPanel gives
        // all leftover width to the last column, stretching it.
        // Percent columns stretched each toggle
        // to fill the whole Server tab width, making them oversized.
        int rows = (KnownEntries.Tools.Length + ToolToggleColumns - 1) / ToolToggleColumns;
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Left, AutoSize = false, ColumnCount = ToolToggleColumns,
            RowCount = rows, Tag = "panel",
            Width = ToolToggleColumns * ToolToggleColumnWidth,
            // Explicit height: without it the grid keeps its default
            // height and rows below the first are hidden under the
            // next section.
            Height = rows * ToolToggleRowHeight,
            Margin = new Padding(0, 3, 0, 3),
        };
        for (int i = 0; i < ToolToggleColumns; i++)
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, ToolToggleColumnWidth));
        for (int i = 0; i < rows; i++)
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, ToolToggleRowHeight));
        int index = 0;
        foreach (string tool in KnownEntries.Tools)
        {
            var box = new CheckBox
            {
                Text = tool, Appearance = Appearance.Button, AutoSize = false,
                Dock = DockStyle.Fill, Height = 26, MinimumSize = new Size(0, 26),
                Font = new Font("Segoe UI", 9),
                TextAlign = ContentAlignment.MiddleCenter,
                Checked = true, Margin = new Padding(0, 2, 6, 2), Tag = "toolToggle",
            };
            StyleToggleButton(box);
            _toolBoxes[tool] = box;
            grid.Controls.Add(box, index % ToolToggleColumns, index / ToolToggleColumns);
            index++;
        }
        return grid;
    }

    // Every toggle button (tool boxes, Allow, Enabled, Show key) must
    // restyle when Checked flips: BackColor and the hover/down colors
    // depend on the checked state, so styling only once at theme time
    // leaves the hover color of the previous state behind (a checked
    // button fading to the unchecked hover color, or vice versa).
    private static void ToggleCheckedChanged(object? sender, EventArgs e)
    {
        if (sender is CheckBox box) StyleToggleButton(box);
    }

    private static void StyleToggleButton(CheckBox box)
    {
        box.UseVisualStyleBackColor = false;
        box.FlatStyle = FlatStyle.Flat;
        box.BackColor = box.Checked ? AccentColor : Color.FromArgb(43, 49, 62);
        box.ForeColor = TextColor;
        box.FlatAppearance.BorderColor = box.Checked ? AccentColor : BorderColor;
        box.FlatAppearance.BorderSize = 1;
        box.FlatAppearance.CheckedBackColor = AccentColor;
        box.FlatAppearance.MouseOverBackColor = box.Checked
            ? Color.FromArgb(88, 132, 214) : Color.FromArgb(54, 61, 76);
        box.FlatAppearance.MouseDownBackColor = box.Checked
            ? Color.FromArgb(58, 98, 170) : Color.FromArgb(38, 44, 56);
    }

    private void RefreshServerControls()
    {
        _loading = true;
        try
        {
            _server.Normalize();
            _transportBox.SelectedItem = _server.Transport;
            _hostBox.Text = _server.Host;
            _portBox.Text = _server.Port.ToString(CultureInfo.InvariantCulture);
            _authKeyBox.Text = _server.AuthKey ?? "";
            _showAuthKeyBox.Checked = false;
            _authKeyBox.UseSystemPasswordChar = true;
            foreach (var (tool, box) in _toolBoxes)
                box.Checked = !_server.Exclude.Contains(tool, StringComparer.OrdinalIgnoreCase);
            var unknown = _server.Exclude.Where(t => !KnownEntries.IsKnownTool(t)).ToList();
            _unknownExcludedLabel.Text = unknown.Count == 0
                ? ""
                : $"Also excluded (unknown, preserved): {string.Join(", ", unknown)}";
            _allowBackgroundBox.Checked = _server.AllowBackground;
            _controlEnabledBox.Checked = _server.ControlEnabled;
            _idleTimeoutBox.Text = _server.IdleTimeoutSeconds.ToString("0.###", CultureInfo.InvariantCulture);
            _terminalShellBox.SelectedItem = _server.TerminalDefaultShell;
            _terminalBufferBox.Value = Math.Clamp(
                _server.TerminalBufferChars / 10_000,
                (int)_terminalBufferBox.Minimum, (int)_terminalBufferBox.Maximum);
            _terminalMaxOutputBox.Value = Math.Clamp(
                _server.TerminalMaxOutputChars / 10_000,
                (int)_terminalMaxOutputBox.Minimum, (int)_terminalMaxOutputBox.Maximum);
        }
        finally { _loading = false; }
    }

    /// <summary>Read server controls into the model; returns input errors.</summary>
    private List<string> ReadServerControls()
    {
        var errors = new List<string>();
        _server.Transport = ServerSettings.StripSurroundingQuotes(
            _transportBox.SelectedItem as string ?? _transportBox.Text);
        _server.Host = ServerSettings.StripSurroundingQuotes(_hostBox.Text);
        _hostBox.Text = _server.Host;
        if (_transportBox.Items.Contains(_server.Transport))
            _transportBox.SelectedItem = _server.Transport;
        if (int.TryParse(_portBox.Text.Trim(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out int port))
            _server.Port = port;
        else
            errors.Add("server.port must be an integer between 0 and 65535.");
        string authKey = _authKeyBox.Text;
        _server.AuthKey = authKey.Length == 0 ? null : authKey;
        _server.Exclude = KnownEntries.BuildExclude(
            _toolBoxes.Where(kv => kv.Value.Checked).Select(kv => kv.Key),
            _server.Exclude);
        _server.AllowBackground = _allowBackgroundBox.Checked;
        _server.ControlEnabled = _controlEnabledBox.Checked;
        if (double.TryParse(_idleTimeoutBox.Text.Trim(), NumberStyles.Float,
                CultureInfo.InvariantCulture, out double idle))
            _server.IdleTimeoutSeconds = idle;
        else
            errors.Add("control.idle_timeout_seconds must be a finite positive number.");
        _server.TerminalDefaultShell =
            _terminalShellBox.SelectedItem as string ?? _server.TerminalDefaultShell;
        _server.TerminalBufferChars = (int)_terminalBufferBox.Value * 10_000;
        _server.TerminalMaxOutputChars = (int)_terminalMaxOutputBox.Value * 10_000;
        errors.AddRange(_server.Validate());
        return errors.Distinct().ToList();
    }

    private void ConfigureGrid()
    {
        _grid.Dock = DockStyle.Fill;
        _grid.AllowUserToAddRows = false;
        _grid.AllowUserToDeleteRows = false;
        _grid.RowHeadersVisible = false;
        _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        _grid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.None;
        _grid.SelectionMode = DataGridViewSelectionMode.CellSelect;
        _grid.BorderStyle = BorderStyle.None;
        _grid.EnableHeadersVisualStyles = false;
        _grid.ColumnHeadersHeight = 36;
        _grid.RowTemplate.Height = 29;
        _grid.EditingControlShowing += (_, e) =>
        {
            e.Control.BackColor = InputColor;
            e.Control.ForeColor = TextColor;
            e.Control.Font = new Font("Segoe UI", 10);
            if (e.Control is ComboBox editingCombo)
            {
                editingCombo.FlatStyle = FlatStyle.Flat;
                editingCombo.DrawMode = DrawMode.OwnerDrawFixed;
                editingCombo.ItemHeight = 26;
                editingCombo.DrawItem -= DrawDarkComboItem;
                editingCombo.DrawItem += DrawDarkComboItem;
            }
            if (e.Control is TextBox textBox)
            {
                textBox.KeyPress -= DecimalSecondsKeyPress;
                textBox.TextChanged -= DecimalSecondsTextChanged;
                string? column = _grid.CurrentCell is null
                    ? null : _grid.Columns[_grid.CurrentCell.ColumnIndex].Name;
                if (column is "Delay" or "Timeout")
                {
                    _lastValidDecimalText = DecimalSecondsInput.IsValidPartial(textBox.Text)
                        ? textBox.Text : "";
                    textBox.KeyPress += DecimalSecondsKeyPress;
                    textBox.TextChanged += DecimalSecondsTextChanged;
                }
            }
        };

        _grid.Columns.Add(new DataGridViewTextBoxColumn
            { Name = "Entry", HeaderText = "Tool", ReadOnly = true, FillWeight = 105, MinimumWidth = 132 });
        _grid.Columns.Add(new DataGridViewComboBoxColumn
        {
            Name = "Permission", HeaderText = "Permission", FillWeight = 78, MinimumWidth = 98,
            Items = { "inherit", "allow", "allow+control", "ask", "ask+control", "deny" },
        });
        _grid.Columns.Add(new DataGridViewTextBoxColumn
            { Name = "Delay", HeaderText = "Delay", ToolTipText = "Delay in seconds", FillWeight = 56, MinimumWidth = 76 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn
            { Name = "Timeout", HeaderText = "Timeout", ToolTipText = "Approval timeout in seconds", FillWeight = 62, MinimumWidth = 84 });
        _grid.Columns.Add(new DataGridViewComboBoxColumn
        {
            Name = "OnTimeout", HeaderText = "On timeout", FillWeight = 66, MinimumWidth = 86,
            Items = { "inherit", "deny", "allow" },
        });
        _grid.Columns.Add(new DataGridViewTextBoxColumn
            { Name = "Final", HeaderText = "Final", ReadOnly = true, FillWeight = 78, MinimumWidth = 96 });
        var sourceColumn = new DataGridViewTextBoxColumn
        {
            Name = "Source", HeaderText = "Rule source", ReadOnly = true,
            FillWeight = 178, MinimumWidth = 170,
        };
        // Keep every tool row the same compact height. Long source text
        // is shown on one line with an ellipsis; the full text is in the
        // cell tooltip (set in RefreshFinalPreview).
        sourceColumn.DefaultCellStyle.WrapMode = DataGridViewTriState.False;
        _grid.Columns.Add(sourceColumn);
    }

    private void WireEvents()
    {
        _pathBox.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            string path = _pathBox.Text.Trim();
            if (File.Exists(path))
                OpenPath(path);
            else
                SetStatus($"Config file does not exist: {path}. Use New to create one, or Open an existing config.toml.");
        };
        _modeList.SelectedIndexChanged += (_, _) =>
        {
            if (!_loading) RefreshSelectedMode();
        };
        _extendsBox.SelectedIndexChanged += (_, _) => UpdateSelectedMode(m =>
            m.Extends = _extendsBox.SelectedItem as string is "(none)" or null
                ? null : _extendsBox.SelectedItem as string);
        _showAuthKeyBox.CheckedChanged += (_, _) =>
            _authKeyBox.UseSystemPasswordChar = !_showAuthKeyBox.Checked;
        foreach (Control control in new Control[]
                 {
                     _transportBox, _hostBox, _portBox, _authKeyBox,
                     _allowBackgroundBox,
                     _controlEnabledBox, _idleTimeoutBox,
                     _terminalShellBox, _terminalBufferBox,
                     _terminalMaxOutputBox,
                 })
        {
            control.TextChanged += (_, _) => { if (!_loading) { MarkDirty(); RefreshValidation(); } };
            if (control is ComboBox combo)
                combo.SelectedIndexChanged += (_, _) => { if (!_loading) { MarkDirty(); RefreshValidation(); } };
            if (control is CheckBox check)
                check.CheckedChanged += (_, _) => { if (!_loading) { MarkDirty(); RefreshValidation(); } };
            if (control is NumericUpDown numeric)
                numeric.ValueChanged += (_, _) => { if (!_loading) { MarkDirty(); RefreshValidation(); } };
        }
        foreach (var box in _toolBoxes.Values)
            box.CheckedChanged += (_, _) => { if (!_loading) { MarkDirty(); RefreshValidation(); } };
        _grid.CellValueChanged += GridCellValueChanged;
        _grid.CellPainting += GridCellPainting;
        _grid.CurrentCellDirtyStateChanged += (_, _) =>
        {
            // Combo boxes commit immediately so a selection applies at
            // once. Text cells (Delay / Timeout) must not: committing on
            // every keystroke would end the edit after the first digit
            // (typing "20" would commit "2") and refresh the grid under
            // the editor. They commit on Enter or when leaving the cell,
            // and Escape cancels, per DataGridView defaults.
            if (!_grid.IsCurrentCellDirty || _grid.CurrentCell is null) return;
            string column = _grid.Columns[_grid.CurrentCell.ColumnIndex].Name;
            if (column is "Permission" or "OnTimeout")
                _grid.CommitEdit(DataGridViewDataErrorContexts.Commit);
        };
        FormClosing += (_, e) =>
        {
            if (!_dirty) return;
            var answer = MessageBox.Show(this, "Discard unsaved changes?", "Unsaved changes",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (answer != DialogResult.Yes) e.Cancel = true;
        };
    }

    private void UpdateSelectedMode(Action<ModeConfig> update)
    {
        if (_loading || SelectedMode is null) return;
        update(SelectedMode);
        MarkDirty();
        RefreshValidation();
        RefreshFinalPreview();
    }

    private void GridCellPainting(object? sender, DataGridViewCellPaintingEventArgs e)
    {
        if (e.RowIndex < 0 || e.ColumnIndex < 0 || e.Graphics is null) return;
        string column = _grid.Columns[e.ColumnIndex].Name;
        if (column is not ("Delay" or "Timeout")) return;
        var row = _grid.Rows[e.RowIndex];
        if (row.Tag is not string entry) return; // group header row
        if (SelectedMode is null) return;
        string text = Convert.ToString(e.Value)?.Trim() ?? "";
        if (text.Length != 0) return;

        // Placeholder only: the cell value stays blank (inherit), so
        // nothing is written to TOML for it. Editing starts from blank.
        // The muted number is the resolved inherited value (extends
        // chain), or the built-in 0/20 fallback.
        e.PaintBackground(e.CellBounds, true);
        string placeholder = Policy.TimingPlaceholder(
            _config, SelectedMode.Name, KnownEntries.Canonical(entry), column == "Delay");
        var bounds = e.CellBounds;
        bounds.Inflate(-4, 0);
        TextRenderer.DrawText(e.Graphics, placeholder, e.CellStyle?.Font ?? _grid.Font, bounds,
            Color.FromArgb(120, 130, 145),
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        e.Paint(e.CellBounds, DataGridViewPaintParts.Border);
        e.Handled = true;
    }
    private void GridCellValueChanged(object? sender, DataGridViewCellEventArgs e)
    {
        if (_loading || e.RowIndex < 0 || SelectedMode is null) return;
        var row = _grid.Rows[e.RowIndex];
        if (row.Tag is not string entry) return; // group header row
        if (string.Equals(entry, "ControlStatus", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(entry, "Batch", StringComparison.OrdinalIgnoreCase)) return;
        string column = _grid.Columns[e.ColumnIndex].Name;
        string text = Convert.ToString(row.Cells[e.ColumnIndex].Value)?.Trim() ?? "";

        string canonical = KnownEntries.Canonical(entry);
        SelectedMode.Tools.TryGetValue(canonical, out var existing);
        var rule = existing ?? new RuleConfig();
        bool valid = true;
        switch (column)
        {
            case "Permission":
                rule.Action = text is "inherit" or "" ? null : text;
                break;
            case "Delay":
                if (TryParseOptionalDouble(text, out double? delay)) rule.DelaySeconds = delay;
                else valid = false;
                break;
            case "Timeout":
                if (TryParseOptionalDouble(text, out double? timeout)) rule.ApprovalTimeoutSeconds = timeout;
                else valid = false;
                break;
            case "OnTimeout":
                rule.OnTimeout = text is "inherit" or "" ? null : text;
                break;
            default:
                return;
        }
        if (!valid)
        {
            ShowInputError(column == "Delay"
                ? "Delay must be a decimal number of seconds or blank (inherit)."
                : "Approval timeout must be a number of seconds (0 = indefinite) or blank (inherit).");
            BeginInvoke(RefreshGrid);
            return;
        }
        if (rule.IsEmpty)
            SelectedMode.Tools.Remove(canonical);
        else
            SelectedMode.Tools[canonical] = rule;
        MarkDirty();
        RefreshValidation();
        RefreshFinalPreview();
        // Repaint once the combo editor has closed as well, so child
        // rows inheriting through extends (Final, Rule
        // source, and blank timing placeholders) visibly update at once.
        BeginInvoke(() =>
        {
            RefreshFinalPreview();
            _grid.Invalidate();
        });
        // Keep alias and canonical rows in sync both ways.
        if (KnownEntries.IsAlias(entry) ||
            canonical is "FileSystem.read" or "FileSystem.write" or "PowerShell")
            BeginInvoke(RefreshGrid);
    }

    private void RefreshAll(string? selectMode = null)
    {
        _loading = true;
        try
        {
            // On load this selects the config's active_mode. Afterwards
            // selection only chooses what to edit/preview; the pending
            // active mode changes only via Set as active.
            RefreshModeList(selectMode ?? _config.ActiveMode);
            RefreshActiveModeLabel();
        }
        finally { _loading = false; }
        RefreshSelectedMode();
        RefreshValidation();
    }

    private void RefreshActiveModeLabel() =>
        _activeModeLabel.Text = $"Active mode: {_config.ActiveMode}";

    private void SetAsActive()
    {
        if (SelectedMode is null) return;
        _config.SetPendingActiveMode(SelectedMode.Name);
        RefreshActiveModeLabel();
        MarkDirty();
        RefreshValidation();
    }

    private void RefreshModeList(string? selectMode)
    {
        bool wasLoading = _loading;
        _loading = true;
        try
        {
            _modeList.Items.Clear();
            foreach (var mode in _config.Modes)
                _modeList.Items.Add(mode.Name);
            var selected = _config.FindMode(selectMode) ?? _config.Modes.FirstOrDefault();
            _modeList.SelectedItem = selected?.Name;
        }
        finally { _loading = wasLoading; }
    }

    private void RefreshModeButtons()
    {
        bool canRenameOrDelete = SelectedMode is not null &&
                                 !AuthorizationConfig.IsDefaultMode(SelectedMode);
        _renameModeButton.Enabled = canRenameOrDelete;
        _deleteModeButton.Enabled = canRenameOrDelete;
    }

    private void RefreshSelectedMode()
    {
        RefreshModeButtons();
        _loading = true;
        try
        {
            var mode = SelectedMode;
            _extendsBox.Items.Clear();
            _extendsBox.Items.Add("(none)");
            foreach (var other in _config.Modes.Where(m => !ReferenceEquals(m, mode)))
                _extendsBox.Items.Add(other.Name);
            _extendsBox.SelectedItem = mode?.Extends ?? "(none)";

        }
        finally { _loading = false; }
        RefreshGrid();
    }

    private void RefreshGrid()
    {
        // Rebuilding rows resets scroll and selection; capture them so
        // an edit-triggered refresh (alias sync, invalid input) does not
        // jump back to the top of the grid.
        int firstDisplayedRow = _grid.Rows.Count == 0
            ? -1 : _grid.FirstDisplayedScrollingRowIndex;
        int currentRow = _grid.CurrentCell?.RowIndex ?? -1;
        int currentColumn = _grid.CurrentCell?.ColumnIndex ?? -1;
        int horizontalOffset = _grid.HorizontalScrollingOffset;
        _loading = true;
        try
        {
            _grid.Rows.Clear();
            var mode = SelectedMode;
            var unknown = _config.Modes.SelectMany(m => m.Tools.Keys)
                .Where(e => !KnownEntries.IsKnownEntry(e))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(e => e, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            foreach (var group in KnownEntries.Groups)
                AddGroupRows(group.Name, group.Entries, mode);
            if (unknown.Length > 0)
                AddGroupRows("Other", unknown, mode);
        }
        finally { _loading = false; }
        RefreshFinalPreview();
        if (_grid.Rows.Count == 0) return;
        if (currentRow >= 0 && currentColumn >= 0)
        {
            int row = Math.Min(currentRow, _grid.Rows.Count - 1);
            int column = Math.Min(currentColumn, _grid.Columns.Count - 1);
            _grid.CurrentCell = _grid.Rows[row].Cells[column];
        }
        if (firstDisplayedRow >= 0)
            _grid.FirstDisplayedScrollingRowIndex =
                Math.Min(firstDisplayedRow, _grid.Rows.Count - 1);
        _grid.HorizontalScrollingOffset = horizontalOffset;
    }

    private void AddGroupRows(string groupName, IEnumerable<string> entries, ModeConfig? mode)
    {
        int headerIndex = _grid.Rows.Add(groupName, "", "", "", "", "", "");
        var header = _grid.Rows[headerIndex];
        header.Tag = null;
        header.ReadOnly = true;
        header.Height = 29;
        foreach (DataGridViewCell cell in header.Cells)
        {
            cell.ReadOnly = true;
            cell.Style.BackColor = Color.FromArgb(39, 47, 64);
            cell.Style.ForeColor = Color.FromArgb(157, 190, 235);
            cell.Style.Font = new Font("Segoe UI", 10, FontStyle.Bold);
            cell.Style.SelectionBackColor = Color.FromArgb(39, 47, 64);
            cell.Style.SelectionForeColor = Color.FromArgb(157, 190, 235);
        }

        foreach (string entry in entries)
        {
            RuleConfig? rule = null;
            mode?.Tools.TryGetValue(KnownEntries.Canonical(entry), out rule);
            int index = _grid.Rows.Add(
                entry,
                rule?.Action ?? "inherit",
                rule?.DelaySeconds is null ? "" : Policy.FormatDelay(rule.DelaySeconds.Value),
                rule?.ApprovalTimeoutSeconds is null ? "" : Policy.FormatDelay(rule.ApprovalTimeoutSeconds.Value),
                rule?.OnTimeout ?? "inherit",
                "", "");
            var row = _grid.Rows[index];
            row.Height = 29;
            row.Tag = entry;
            if (entry.Contains('.'))
                row.Cells["Entry"].Style.Padding = new Padding(18, 0, 0, 0);
            // +control is only offered for GUI tool rows.
            if (row.Cells["Permission"] is DataGridViewComboBoxCell permissionCell)
            {
                permissionCell.Items.Clear();
                permissionCell.Items.Add("inherit");
                foreach (string permission in KnownEntries.CanUseControl(KnownEntries.Canonical(entry))
                             ? Policy.Permissions
                             : Policy.PlainPermissions)
                    permissionCell.Items.Add(permission);
                permissionCell.Value = rule?.Action ?? "inherit";
            }
            if (string.Equals(entry, "ControlStatus", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(entry, "Batch", StringComparison.OrdinalIgnoreCase))
            {
                // Always allowed in the core; not configurable.
                foreach (string name in new[] { "Permission", "Delay", "Timeout", "OnTimeout" })
                    row.Cells[name].ReadOnly = true;
            }
        }
    }

    private void RefreshFinalPreview()
    {
        string? preview = SelectedMode?.Name;
        if (preview is null) return;
        _loading = true;
        try
        {
            foreach (DataGridViewRow row in _grid.Rows)
            {
                if (row.Tag is not string entry) continue; // group header row
                string canonical = KnownEntries.Canonical(entry);
                var finalRule = Policy.Resolve(_config, preview, canonical);
                row.Cells["Final"].Value = finalRule.Permission;
                RuleConfig? ownRule = null; SelectedMode?.Tools.TryGetValue(canonical, out ownRule);
                string source = ownRule?.OnTimeout is null
                    ? $"{finalRule.Source}; timeout: {finalRule.OnTimeout} (inh.)"
                    : finalRule.Source;
                string tooltip = ownRule?.OnTimeout is null
                    ? $"{finalRule.Source}; on timeout: {finalRule.OnTimeout} (inherited)"
                    : finalRule.Source;
                row.Cells["Source"].Value = source;
                row.Cells["Source"].ToolTipText = tooltip;
            }
        }
        finally { _loading = false; }
        // Inherited timing placeholders depend on other modes, so repaint after any edit or extends change.
        _grid.Invalidate();
    }

    private void RefreshValidation()
    {
        var errors = Policy.Validate(_config);
        errors.AddRange(ReadServerControls());
        _saveButton.Enabled = errors.Count == 0;
        string signature = string.Join("\n", errors);
        if (signature == _lastValidationSignature) return;
        _lastValidationSignature = signature;
        if (errors.Count == 0)
            SetStatus("Ready to save.");
        else
            SetStatus("Cannot save yet:" + Environment.NewLine +
                      string.Join(Environment.NewLine, errors.Select(error => "- " + error)));
    }

    private void OpenConfig()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "Open Windows-MCP config",
            Filter = "TOML config (*.toml)|*.toml|All files (*.*)|*.*",
            FileName = Path.GetFileName(_pathBox.Text),
            InitialDirectory = Directory.Exists(Path.GetDirectoryName(_pathBox.Text))
                ? Path.GetDirectoryName(_pathBox.Text) : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        };
        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            // Selecting a file in Open loads it immediately.
            _pathBox.Text = dialog.FileName;
            OpenPath(dialog.FileName);
        }
    }

    private void OpenPath(string path)
    {
        try { LoadFromPath(path, showWarnings: true); }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Open failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void LoadFromPath(string path, bool showWarnings)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException("Config file does not exist. Use New to create one.", path);
        _originalText = File.ReadAllText(path);
        _config = TomlConfig.Parse(_originalText, out var warnings);
        _server = TomlConfig.ParseServer(_originalText, out var serverWarnings);
        warnings.AddRange(serverWarnings);
        RefreshServerControls();
        _pathBox.Text = path;
        _dirty = false;
        RefreshAll();
        string message = warnings.Count == 0
            ? $"Loaded {path}. Unknown keys and sections will be preserved on save."
            : "Loaded with warnings: " + string.Join(" ", warnings);
        if (!AppSettings.TrySaveLastConfigPath(path))
            message += " Could not remember this config path in %APPDATA%.";
        SetStatus(message);
        if (showWarnings && warnings.Count > 0)
            MessageBox.Show(this, string.Join(Environment.NewLine, warnings), "Load warnings",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private void NewConfig()
    {
        string currentPath = _pathBox.Text.Trim();
        string? currentDirectory = Path.GetDirectoryName(currentPath);
        string currentFileName = Path.GetFileName(currentPath);
        using var dialog = new SaveFileDialog
        {
            Title = "New Windows-MCP config",
            Filter = "TOML config (*.toml)|*.toml|All files (*.*)|*.*",
            DefaultExt = "toml",
            AddExtension = true,
            // The confirmation below explains the fresh-config overwrite and
            // backup, so do not stack the dialog's overwrite prompt.
            OverwritePrompt = false,
            FileName = currentFileName.Length > 0 ? currentFileName : "config.toml",
            InitialDirectory = Directory.Exists(currentDirectory)
                ? currentDirectory
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        };
        // Cancel does nothing: no file, editor, or path change.
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        string path = dialog.FileName;

        try
        {
            if (File.Exists(path))
            {
                var answer = MessageBox.Show(this,
                    "New will replace this file with a fresh config (default server " +
                    "settings plus authorization). " +
                    "Other sections will not be preserved, and a timestamped .bak backup " +
                    "of the existing file will be created first. Continue?",
                    "New config", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                if (answer != DialogResult.Yes) return;
            }

            var config = AuthorizationConfig.CreateNew();
            var errors = Policy.Validate(config);
            if (errors.Count > 0)
                throw new InvalidOperationException(string.Join(Environment.NewLine, errors));
            string text = TomlConfig.MergeAll("", config, ServerSettings.CreateDefault());
            string backup = TomlConfig.SaveAtomic(path, text);
            LoadFromPath(path, showWarnings: false);
            SetStatus(backup.Length > 0
                ? $"Created new config {path}. Backup: {backup}. Now make the config read-only to the muse account."
                : $"Created new config {path}. Now make the config read-only to the muse account.");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "New failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void Save()
    {
        string currentPath = _pathBox.Text.Trim();
        string? currentDirectory = Path.GetDirectoryName(currentPath);
        string currentFileName = Path.GetFileName(currentPath);
        using var dialog = new SaveFileDialog
        {
            Title = "Save Windows-MCP config",
            Filter = "TOML config (*.toml)|*.toml|All files (*.*)|*.*",
            DefaultExt = "toml",
            AddExtension = true,
            // The merge/backup confirmation below explains what happens to an
            // existing config, so do not stack the dialog's overwrite prompt.
            OverwritePrompt = false,
            FileName = currentFileName.Length > 0 ? currentFileName : "config.toml",
            InitialDirectory = Directory.Exists(currentDirectory)
                ? currentDirectory
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        };
        // Cancel does nothing: no validation, merge, backup, or path change.
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        string path = dialog.FileName;

        // Commit any in-progress grid edit first.
        _grid.EndEdit();
        if (_config.EnsureDefaultMode())
        {
            RefreshAll(SelectedMode?.Name);
            SetStatus("Default mode was missing; the safe Default preset was added automatically.");
        }
        RefreshActiveModeLabel();
        RefreshValidation();
        var errors = Policy.Validate(_config);
        errors.AddRange(ReadServerControls());
        if (errors.Count > 0)
        {
            MessageBox.Show(this, string.Join(Environment.NewLine, errors), "Validation failed",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        try
        {
            bool exists = File.Exists(path);
            string originalText = "";
            if (exists)
            {
                var answer = MessageBox.Show(this,
                    "Save will write the [server], [tools], [control], and [authorization] " +
                    "sections, preserve unknown keys and other sections, " +
                    "and create a timestamped .bak backup first. Continue?",
                    "Save config", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (answer != DialogResult.Yes) return;
                originalText = File.ReadAllText(path);
            }
            string merged = TomlConfig.MergeAll(originalText, _config, _server);
            string backup = TomlConfig.SaveAtomic(path, merged);
            _originalText = merged;
            _pathBox.Text = path;
            _dirty = false;
            string message = backup.Length > 0
                ? $"Saved {path}. Backup: {backup}. Now make the config read-only to the muse account."
                : $"Created {path}. Now make the config read-only to the muse account.";
            if (!AppSettings.TrySaveLastConfigPath(path))
                message += " Could not remember this config path in %APPDATA%.";
            SetStatus(message);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Save failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void SetSelectedModeAsDefault()
    {
        _config.EnsureDefaultMode();
        var selected = SelectedMode;
        if (selected is null) return;
        var answer = MessageBox.Show(this,
            $"Replace selected mode '{selected.Name}' with the default preset values? " +
            "Its current rules and extends setting will be removed. " +
            "The active mode will not change.",
            "Set as default", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (answer != DialogResult.Yes) return;
        if (!_config.ResetModeToDefaultPreset(selected.Name)) return;
        MarkDirty();
        RefreshAll(selected.Name);
        SetStatus($"Set selected mode '{selected.Name}' to the default preset values. " +
            "Active mode is unchanged; use Set as active to activate it.");
    }

    private void AddMode()
    {
        string? name = Prompt("Add mode", "Mode name:", "new-mode");
        if (name is null) return;
        name = name.Trim();
        if (!Policy.IsValidModeName(name) || _config.FindMode(name) is not null)
        {
            ShowInputError("Mode name is invalid or already exists.");
            return;
        }
        _config.Modes.Add(new ModeConfig
        {
            Name = name,
            Extends = SelectedMode?.Name,
        });
        MarkDirty();
        RefreshAll(name);
    }

    private void RenameMode()
    {
        var mode = SelectedMode;
        if (mode is null) return;
        if (AuthorizationConfig.IsDefaultMode(mode))
        {
            ShowInputError("The Default mode cannot be renamed.");
            RefreshModeButtons();
            return;
        }
        string? name = Prompt("Rename mode", "Mode name:", mode.Name);
        if (name is null) return;
        if (!_config.TryRenameMode(mode, name, out string error))
        {
            ShowInputError(error);
            return;
        }
        MarkDirty();
        RefreshAll(mode.Name);
    }

    private void DeleteMode()
    {
        var mode = SelectedMode;
        if (mode is null) return;
        if (AuthorizationConfig.IsDefaultMode(mode))
        {
            ShowInputError("The Default mode cannot be deleted.");
            RefreshModeButtons();
            return;
        }
        if (_config.Modes.Count <= 1)
        {
            ShowInputError("At least one mode is required.");
            return;
        }
        var answer = MessageBox.Show(this, $"Delete mode '{mode.Name}'?", "Delete mode",
            MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (answer != DialogResult.Yes) return;
        if (!_config.TryDeleteMode(mode, out string error))
        {
            ShowInputError(error);
            return;
        }
        MarkDirty();
        RefreshAll(_config.Modes[0].Name);
    }

    private string? Prompt(string title, string label, string initial)
    {
        using var form = new Form
        {
            Text = title, Width = 420, Height = 190, Font = new Font("Segoe UI", 10),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent,
            MaximizeBox = false, MinimizeBox = false,
        };
        var text = new TextBox { Text = initial, Dock = DockStyle.Top, Height = 34 };
        var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Width = 96, Height = 34, Tag = "accent" };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Width = 96, Height = 34 };
        form.Controls.Add(text);
        form.Controls.Add(new Label { Text = label, Dock = DockStyle.Top });
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft };
        buttons.Controls.Add(ok);
        buttons.Controls.Add(cancel);
        form.Controls.Add(buttons);
        form.AcceptButton = ok;
        form.CancelButton = cancel;
        ApplyDarkTheme(form);
        return form.ShowDialog(this) == DialogResult.OK ? text.Text : null;
    }

    private void DecimalSecondsKeyPress(object? sender, KeyPressEventArgs e)
    {
        if (sender is not TextBox textBox || char.IsControl(e.KeyChar)) return;
        string proposed = textBox.Text
            .Remove(textBox.SelectionStart, textBox.SelectionLength)
            .Insert(textBox.SelectionStart, e.KeyChar.ToString());
        e.Handled = !DecimalSecondsInput.IsValidPartial(proposed);
    }

    private void DecimalSecondsTextChanged(object? sender, EventArgs e)
    {
        if (_revertingDecimalText || sender is not TextBox textBox) return;
        if (DecimalSecondsInput.IsValidPartial(textBox.Text))
        {
            _lastValidDecimalText = textBox.Text;
            return;
        }
        // Paste and drag-drop bypass KeyPress; restore the last valid text.
        _revertingDecimalText = true;
        try
        {
            textBox.Text = _lastValidDecimalText;
            textBox.SelectionStart = textBox.TextLength;
        }
        finally
        {
            _revertingDecimalText = false;
        }
    }

    private static bool TryParseOptionalDouble(string text, out double? value) =>
        DecimalSecondsInput.TryParseOptional(text, out value);

    private void MarkDirty()
    {
        _dirty = true;
        RefreshValidation();
    }

    private void ShowInputError(string message) =>
        MessageBox.Show(this, message, "Invalid input", MessageBoxButtons.OK, MessageBoxIcon.Warning);

    private void SetStatus(string message)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        _statusLog.AppendText((_statusLog.TextLength == 0 ? "" : Environment.NewLine) + line);
        _statusLog.SelectionStart = _statusLog.TextLength;
        _statusLog.ScrollToCaret();
    }

    private static readonly Color BackgroundColor = Color.FromArgb(23, 26, 33);
    private static readonly Color PanelColor = Color.FromArgb(32, 36, 46);
    private static readonly Color InputColor = Color.FromArgb(17, 20, 26);
    private static readonly Color BorderColor = Color.FromArgb(58, 66, 82);
    private static readonly Color TextColor = Color.FromArgb(232, 236, 243);
    private static readonly Color MutedColor = Color.FromArgb(170, 180, 196);
    private static readonly Color AccentColor = Color.FromArgb(72, 116, 196);
    private static readonly Color SelectionColor = Color.FromArgb(47, 75, 122);

    private static void DrawDarkComboItem(object? sender, DrawItemEventArgs e)
    {
        if (sender is not ComboBox combo || e.Index < 0) return;
        bool selected = (e.State & DrawItemState.Selected) != 0;
        using var back = new SolidBrush(selected ? SelectionColor : InputColor);
        using var fore = new SolidBrush(TextColor);
        e.Graphics.FillRectangle(back, e.Bounds);
        e.Graphics.DrawString(combo.Items[e.Index]?.ToString() ?? "", combo.Font, fore,
            new Rectangle(e.Bounds.X + 6, e.Bounds.Y, e.Bounds.Width - 6, e.Bounds.Height),
            new StringFormat { LineAlignment = StringAlignment.Center });
    }

    internal static void ApplyDarkTheme(Control root)
    {
        root.BackColor = BackgroundColor;
        root.ForeColor = TextColor;
        foreach (Control control in root.Controls)
            ApplyDarkTheme(control);

        switch (root)
        {
            case Panel panel:
                panel.BackColor = panel.Tag as string == "panel" ? PanelColor : BackgroundColor;
                break;
            case Label label:
                label.Font = label.Font.Size >= 12
                    ? new Font("Segoe UI", 12, FontStyle.Bold)
                    : new Font("Segoe UI", label.Font.Size < 10 ? 9 : 10, label.Font.Bold ? FontStyle.Bold : FontStyle.Regular);
                label.ForeColor = label.Font.Bold ? TextColor : MutedColor;
                label.BackColor = Color.Transparent;
                break;
            case CheckBox checkBox:
                checkBox.Font = checkBox.Tag as string == "toolToggle"
                    ? new Font("Segoe UI", 9, FontStyle.Bold)
                    : new Font("Segoe UI", 10, FontStyle.Bold);
                checkBox.CheckedChanged -= ToggleCheckedChanged;
                checkBox.CheckedChanged += ToggleCheckedChanged;
                StyleToggleButton(checkBox);
                break;
            case TextBox textBox:
                textBox.Font = new Font("Segoe UI", 10);
                textBox.BackColor = InputColor;
                textBox.ForeColor = TextColor;
                textBox.BorderStyle = BorderStyle.FixedSingle;
                break;
            case ComboBox comboBox:
                comboBox.Font = new Font("Segoe UI", 10);
                comboBox.BackColor = InputColor;
                comboBox.ForeColor = TextColor;
                comboBox.FlatStyle = FlatStyle.Flat;
                comboBox.DrawMode = DrawMode.OwnerDrawFixed;
                comboBox.ItemHeight = 26;
                comboBox.DrawItem -= DrawDarkComboItem;
                comboBox.DrawItem += DrawDarkComboItem;
                break;
            case ListBox listBox:
                listBox.Font = new Font("Segoe UI", 10);
                listBox.BackColor = InputColor;
                listBox.ForeColor = TextColor;
                listBox.BorderStyle = BorderStyle.FixedSingle;
                listBox.ItemHeight = 25;
                break;
            case Button button when button.Tag as string == "tab":
                break;
            case Button button:
                button.Font = new Font("Segoe UI", button.Font.Size < 10 ? button.Font.Size : 10, FontStyle.Bold);
                bool accent = button.Tag as string == "accent";
                button.BackColor = accent ? AccentColor : Color.FromArgb(43, 49, 62);
                button.ForeColor = TextColor;
                button.FlatStyle = FlatStyle.Flat;
                button.FlatAppearance.BorderColor = accent ? AccentColor : BorderColor;
                button.FlatAppearance.BorderSize = 1;
                button.FlatAppearance.MouseOverBackColor = accent
                    ? Color.FromArgb(88, 132, 214) : Color.FromArgb(54, 61, 76);
                button.FlatAppearance.MouseDownBackColor = accent
                    ? Color.FromArgb(58, 98, 170) : Color.FromArgb(38, 44, 56);
                break;
            case DataGridView grid:
                grid.BackgroundColor = PanelColor;
                grid.GridColor = BorderColor;
                grid.ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle
                {
                    BackColor = Color.FromArgb(27, 31, 40),
                    ForeColor = TextColor,
                    Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
                    Alignment = DataGridViewContentAlignment.MiddleLeft,
                    WrapMode = DataGridViewTriState.True,
                    Padding = new Padding(5, 3, 5, 3),
                };
                grid.DefaultCellStyle = new DataGridViewCellStyle
                {
                    BackColor = Color.FromArgb(25, 29, 38),
                    ForeColor = TextColor,
                    SelectionBackColor = SelectionColor,
                    SelectionForeColor = Color.White,
                    Font = new Font("Segoe UI", 9.5f),
                    Padding = new Padding(5, 2, 5, 2),
                };
                grid.AlternatingRowsDefaultCellStyle = new DataGridViewCellStyle
                {
                    BackColor = Color.FromArgb(31, 36, 47),
                    ForeColor = TextColor,
                    SelectionBackColor = SelectionColor,
                    SelectionForeColor = Color.White,
                };
                foreach (DataGridViewColumn column in grid.Columns)
                {
                    if (column is DataGridViewComboBoxColumn combo)
                        combo.FlatStyle = FlatStyle.Flat;
                    if (column.ReadOnly)
                    {
                        column.DefaultCellStyle.BackColor = Color.FromArgb(36, 42, 54);
                        column.DefaultCellStyle.ForeColor = Color.FromArgb(205, 216, 232);
                    }
                }
                break;
        }
    }
}

// ComboBox with a dark dropdown button: FlatStyle.Flat still leaves
// the native white arrow area, so repaint it after the base paint.
internal sealed class DarkComboBox : ComboBox
{
    private const int WmPaint = 0x000F;

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (m.Msg != WmPaint || !IsHandleCreated) return;
        int buttonWidth = SystemInformation.VerticalScrollBarWidth;
        var rect = new Rectangle(Width - buttonWidth, 0, buttonWidth, Height);
        using var g = CreateGraphics();
        using var back = new SolidBrush(Color.FromArgb(43, 49, 62));
        using var border = new Pen(Color.FromArgb(58, 66, 82));
        using var glyph = new SolidBrush(Color.FromArgb(232, 236, 243));
        g.FillRectangle(back, rect);
        g.DrawRectangle(border, rect.X, rect.Y, rect.Width - 1, rect.Height - 1);
        int cx = rect.X + rect.Width / 2;
        int cy = rect.Y + rect.Height / 2;
        g.FillPolygon(glyph, new[]
        {
            new Point(cx - 4, cy - 2), new Point(cx + 4, cy - 2), new Point(cx, cy + 3),
        });
    }
}

internal static class DecimalSecondsInput
{
    // While editing, blank and a lone decimal point are allowed so the
    // user can type values such as ".5" and "1." naturally. Signs,
    // exponents, letters, spaces, and multiple decimal points are not.
    public static bool IsValidPartial(string text)
    {
        int decimalPoints = 0;
        foreach (char c in text)
        {
            if (c is >= '0' and <= '9') continue;
            if (c == '.' && ++decimalPoints == 1) continue;
            return false;
        }
        return true;
    }

    public static bool TryParseOptional(string text, out double? value)
    {
        value = null;
        text = text.Trim();
        if (text.Length == 0) return true;
        if (!IsValidPartial(text) || !text.Any(c => c is >= '0' and <= '9'))
            return false;
        if (!double.TryParse(text, NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out double parsed))
            return false;
        value = parsed;
        return true;
    }
}

<!-- h:080c2c -->
# Windows-MCP Authorization Config GUI

[한국어](windows-mcp-config-gui.ko.md)

> This project was built 100% by AI.

> Audience: this document is for users.

WinForms tool for editing the `[authorization]`, `[server]`, `[tools]`, `[control]`, and `[terminal]` sections of a Windows-MCP `config.toml`.
The code lives in `tools/WindowsMcpConfigGui/` in this repository.
The server itself is in `src/WindowsMcpCs/`.
The `HashId` hash tool itself has no GUI screen.
Its write-command authorization row in the tool table shares the `FileSystem.write` rule.
Read commands need no permission setting.
The `[hash_id]` section is not edited by the GUI and is preserved as an unknown section on save.

The Authorization tab sets modes and per-tool permissions.

![Config GUI Authorization tab](../images/config-gui-authorization.png)

The Server tab sets transport, host, port, background-run permission, auth key, tool enablement, desktop control, and the terminal default shell.
The auth key is masked by default.

![Config GUI Server tab](../images/config-gui-server.png)

- Target: `net10.0-windows` (no NuGet packages).
  Dark theme; validation errors and status messages appear only in the bottom Log area.
- **Open** opens the Windows file dialog and loads the selected config immediately.
  Typing a path and pressing Enter also loads it if it exists.
  **New** opens the Windows save dialog to choose the folder and filename for a fresh default authorization config.
  It writes the config atomically and loads it.
  Cancelling changes nothing.
  If New targets an existing file, it first warns that the file will be replaced.
  The replacement is a fresh config with default server settings.
  Other sections are not preserved.
  A timestamped .bak backup will be created.
  **Save** always opens the Windows save dialog.
  It starts in the folder and with the filename from the path box.
  The destination folder and filename are therefore chosen explicitly.
  Cancelling the dialog changes nothing.
  After the dialog is confirmed, saving writes five sections of the chosen file.
  They are `[server]`, `[tools]`, `[control]`, `[terminal]`, and `[authorization...]`.
  It preserves unknown keys and the file's other sections.
  It writes atomically.
  When that file already exists, it creates a timestamped `.bak` backup.
  It also updates the path box to the chosen path.
  The last opened/saved config path is remembered per user under `%APPDATA%\WindowsMcpConfigGui\settings.txt`.
  On startup, the remembered path is loaded if it exists.
  Otherwise, `%USERPROFILE%\.windows-mcp\config.toml` is loaded if it exists.
  Open, New, and Save update the remembered path.
- The mode list selects the mode to edit and preview.
  The pending active mode is shown as read-only text (`Active mode: <name>`) above the list.
  There is no active-mode or preview-mode selector.
  On load, both the text and the selection come from the config's `active_mode`.
  Selecting or editing another mode does not change the active text.
  Press **Set as active** to make the selected mode the pending active mode.
  Save writes that mode as `active_mode`.
  Renaming the active mode updates the text; deleting it makes the remaining first mode active.
  The `Default` mode is mandatory.
  It cannot be renamed or deleted.
  The buttons are disabled while it is selected.
  Loading a config without it adds the safe preset automatically and logs that.
  Save always writes it.
  A config created with **New** contains the safe `Default` preset.
  It also contains an active `Development` mode that extends `Default`.
  That mode explicitly allows every `FileSystem.*` leaf rule and command execution (terminal).
  Loading an existing config without `Development` adds that mode automatically and logs it.
  It does not change the existing active mode.
  An existing `Development` mode, user-created modes, and other modes already present in a loaded config are preserved.
  They can be renamed and deleted normally.

<!-- h:5453b3 -->
## Permission model

A mode only has `extends` plus per-tool rules.
There is no mode default permission and no mode-level delay/timeout.
An entry with no rule anywhere in the inheritance chain is **denied**.
Each tool rule is a plain permission: `allow`, `ask`, or `deny`.
GUI tools may also use `allow+control` / `ask+control`.
Each rule may also have optional per-tool overrides.
They are `delay_seconds`, `approval_timeout_seconds`, and `on_timeout`.
`delay_seconds` uses decimal seconds.
For `approval_timeout_seconds`, `0` means indefinite.
`on_timeout` is `deny` or `allow`.
Blank/inherit fields are omitted from TOML.
A rule is written as a plain string when it has no overrides.
It is written as an inline table when it does:

```toml
[authorization]
active_mode = "work"

[authorization.modes.Default.tools]
Click = "allow+control"
PowerShell = { action = "ask", delay_seconds = 1.25, approval_timeout_seconds = 12.5, on_timeout = "allow" }
"FileSystem.delete" = "deny"

[authorization.modes.work]
extends = "Default"
```

`+control` additionally takes desktop control (the AI holds the physical desktop until the outer call ends, then releases it at once).
It is only offered for GUI tools.
Those tools are `Click`, `Type`, `Scroll`, `Move`, `Shortcut`, `MultiSelect`, `MultiEdit`, `App.resize`, and `App.switch`.
Modal tools have leaf `Tool.mode` rules only; there are no parent rows such as `App` or `FileSystem`.
`ControlStatus` is always allowed and cannot be configured.
It appears in the grid as a read-only row in the **Observation** group.
`Batch` is also always allowed and has no permission row.
Disable either through the Server tab tool checkboxes, which write `[tools] exclude`.

The tool grid is grouped as follows.
**GUI control — App** (`App.resize` and `App.switch` only), **GUI control**, **App launch** (`App.launch`, `App.launch_executable`), **Observation**, **Files**, **Binary files**, **Command execution**, **System — Terminal**, **System — Process**, **System — Registry**, **System — Clipboard**, and **System — Other**.
Command execution rows in the **Command execution** group are the explicit leaves `Terminal.open`, `Terminal.run`, and `PowerShell`.
On the server an explicit `Terminal.open`/`Terminal.run` rule wins; without one, they follow the `PowerShell` rule.
Its columns are Tool, Permission, Delay, Timeout, On timeout, Final, and Rule source.
`extends` is edited in the Modes panel.
Delay and Timeout accept only unsigned decimal input while editing.
That means digits and one decimal point.
Blank means inherit.
This also applies to pasted text.
Float values such as `1.25` are supported.
Signs and exponent notation are rejected.
Blank Delay / Timeout cells show the resolved inherited value (`extends` chain) as muted placeholder text.
They fall back to the built-in defaults (`0` and `20`) only when nothing is inherited.
The placeholder is display-only.
Editing starts from blank.
Blank cells write nothing to TOML.
Numeric cells commit only on Enter or when leaving the cell.
Escape cancels.
Grid refreshes preserve the scroll position and selected cell.
An inherited **On timeout** value is shown in the Rule source column.
The **Binary files** rows (`Files download` / `Files upload`) are aliases for the `FileSystem.read` / `FileSystem.write` rules.
Those rules are used by the binary `/files` endpoint.
Editing either row edits the same underlying rule.
No separate TOML keys are written.

**Set as default** asks for confirmation.
It then replaces the currently selected mode's rules and `extends` setting with the safe default preset values.
The mode name is preserved.
It does not change the active mode; use **Set as active** to activate the selected mode.
The preset allows GUI tools with `allow+control`.
App launch modes (`App.launch`, `App.launch_executable`) are not desktop control, so they sit in their own **App launch** group with plain `allow` and cannot carry `+control`.
It allows observation, read-only FileSystem modes, `Process.list`, `Clipboard.get`, and `Notification`.
It also allows `Terminal.result` and `Terminal.list`.
It asks for FileSystem write/copy/move/delete, `Terminal.open`, `Terminal.run`, `PowerShell`, `Process.kill`, `Clipboard.set`, and `Terminal.close`.
The Development mode explicitly allows `Terminal.open`, `Terminal.run`, and `PowerShell`.
It denies every Registry leaf mode.

Final resolution: the same leaf rule is looked up through the `extends` chain, child mode first.
If the child mode has no rule for that `Tool.mode`, it inherits the parent mode's same leaf rule.
Legacy parent rules such as `FileSystem = "allow"` are expanded to leaf rules on load.
Saving writes leaf rules only.
Legacy `Terminal.start`/`send`/`read`/`wait`/`status` rules migrate to `Terminal.open`/`run`/`result`/`result`/`list`.
An explicit current rule wins and the legacy rule is removed.
Permission, delay, approval timeout, and on-timeout each resolve independently the same way.
They fall back to deny / 0 / 20 / deny when nothing sets them.

The presence of `[authorization]` enables authorization; there is no `enabled` key.
Legacy configs are converted on load with warnings.
An old `authorization.enabled`, `desktop_policy`, and mode `default` are dropped.
Mode-level delay/timeout/on-timeout settings are also dropped.
An `allow+control` / `ask+control` action on a non-GUI tool is stripped to `allow` / `ask`.
Legacy parent tool rules are expanded to leaf rules.
A `ControlStatus` or `Batch` rule is dropped.
The server rejects both rules.

This editor does not change ACLs.

<!-- h:8f03ae -->
## Build

```cmd
dotnet build -c Release
```

<!-- h:9c9f2f -->
## Self-test

It generates a sample config.
It checks the grouped model, legacy conversion, and decimal-only delay/timeout input.
It checks mandatory Default creation/guards and remembered last-config-path settings.
It checks Set as default, the single command-execution row and legacy Terminal rule folding, per-tool float delay/timeout, inheritance, and no-default deny.
It checks server settings with a dummy auth key round-trip and the `[terminal] default_shell` round-trip.
It also checks preservation of unknown keys/sections, atomic save, and TOML round-trip:

```cmd
dotnet run -c Release -- --self-test
```

<!-- h:1aa10b -->
## Server settings

The **Server** tab edits `[server]` transport (`stdio` / `sse` / `streamable-http`), host, port, and auth key.
Background run (`[server] allow_background`) is off (`false`) by default.
While it is off, a server launched hidden or detached, with no console window visible to the user, refuses to start.
To run it in the background, turn it on here, save, and restart the server.
It edits `[tools]` enabled tools as per-tool checkboxes.
Checked means enabled.
Unchecked means written to `[tools] exclude` and removed from `tools/list`.
Unknown excluded names already in the config are preserved.
It also edits `[control]` enabled and idle timeout.
It also sets `[terminal] default_shell` (`cmd` or `powershell`).
A `Terminal` session opened without naming a shell uses this value, from the next session and without a restart.
A legacy `control.policy` (`relaxed` / `balanced` / `strict`) is unsupported.
It is warned about on load and removed on save.
Authorization modes define per-tool permissions instead.
The auth key is loaded exactly.
It is masked by default, with a **Show** toggle.
It is never written to the Log.
It is saved back verbatim unless edited.
Clearing it removes `auth_key`.
It preserves unknown keys in those sections.
Examples are `language`, `allow_insecure_remote`, and `consent_countdown_seconds`.
It also preserves unknown sections such as `[security]`.
Transport, host, port, and the default shell value are validated.
Changing transport, host, port, Background run, or the enabled-tool checkboxes requires a server restart to take effect.
Changing `[terminal] default_shell` applies from the next `Terminal` session without a restart.
New configs start with `streamable-http`, host `0.0.0.0`, port 8000, and Background run off.
They have no auth key.
`Registry` and `Process` are excluded.
Control is enabled with a 0.1 second idle timeout.
`[terminal] default_shell` is `cmd`.
Do not put quotes around the host.
The GUI does not issue auth keys.
Use `windows-mcp-cs auth` to issue one.
Use `windows-mcp-cs auth --force` to reissue it.
After changing the key, update the agent-side connection key through the secure entry as well.

The window opens at a size fitted to the working area.
The minimum size is 1024x640.
The path row, fixed-size custom tabs, mode/settings panels, grid, Server tool checkboxes, and Log resize with the window.
The Server tab scrolls when space is tight.

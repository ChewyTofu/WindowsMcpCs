# WindowsMcpCs

[한국어](README.ko.md)

> This project was built 100% by AI.

> Audience: this document is for users.

A C# replacement for the Python Windows-MCP fork.
It reads the existing `~/.windows-mcp/config.toml`, so transport, host, port, auth key, tool excludes, and authorization modes carry over unchanged.
For the connection setup, refer to [local-connection-log.md](https://github.com/ChewyTofu/muse-local-setup-log/blob/main/GenDocs/local-connection-log.md).
This document does not repeat that procedure.
Per-tool arguments and calling conventions are not copied into this document.
Their source is the tool description and `inputSchema` the server returns from `tools/list`.

## The whole picture

Muse runs in its own VM and sends tool calls over Tailscale to the WindowsMcpCs server on this PC.
The server runs under the restricted Windows account `muse`, so files and commands stay within what that account can reach.
Before a call actually runs, the authorization layer inside the server decides from the mode rules whether to allow it, ask, or deny it.
Desktop-control tools additionally pass the desktop ownership check.

```mermaid
flowchart LR
    Muse["Muse agent<br/>(own VM)"] -->|"Tailscale"| Auth
    subgraph Win["WindowsMcpCs server (restricted muse account)"]
        Auth["Authorization layer<br/>per-mode allow·ask·deny"] --> Tools["Tool execution"]
    end
    Tools --> Desk["Desktop<br/>screen view and control"]
    Tools --> Cmd["Commands<br/>PowerShell·Terminal·Batch"]
    Tools --> Files["Files<br/>FileSystem and /files transfer"]
    GUI["Config GUI"] -->|"saves modes and permissions"| Auth
    User["User"] -->|"ask approval, desktop reclaim"| Auth
```

| Aspect          | At a glance                                                                     |
|-----------------|---------------------------------------------------------------------------------|
| Where it runs   | The server runs on the Windows PC under the restricted `muse` account.          |
| Connection      | The Muse VM sends tool calls over Tailscale.                                    |
| Safety boundary | Folder ACLs are the outer boundary, and the authorization layer sits inside it. |
| Permissions     | Each tool and mode gets `allow`, `ask`, or `deny`.                              |
| Desktop control | A `+control` rule also requires desktop ownership.                              |
| File transfer   | `/files` streams raw bytes.                                                     |
| Bundled work    | `Batch` and `Terminal` bundle calls and sessions.                               |
| Configuration   | Modes and permissions are set and saved in the config GUI.                      |

## Run

```cmd
dotnet build WindowsMcpCs.slnx -c Release
src\WindowsMcpCs\bin\Release\net10.0-windows\windows-mcp-cs.exe serve
```

- `serve [--config <path>] [--port <n>] [--host <h>]`: run the MCP
  server; defaults come from the config file. Transports follow the
  config/CLI (`stdio`, `sse`, `streamable-http`); TLS, stateless mode,
  OAuth, IP allowlist, CORS, and TrustedHost settings mean the same as
  in the Python fork. Binding a non-loopback address without auth is
  refused unless `--allow-insecure-remote` is given.
  Background execution (hidden or detached launch with no console
  window visible to the user) is refused by default
  (`allow_background = false`). To allow it, turn on Background run
  in the config GUI Server tab or set `[server] allow_background =
  true` in the config. There is no CLI/environment override.
  `install` (registering a background start at login) needs the same
  opt-in.
- `auth [--force]`: issue the auth key the same way the Python fork
  does, printing the key and client config JSON. It rewrites the
  server settings in the config, so check before running it.
- `install`/`uninstall`: client registration commands, as in the fork.

HTTP endpoints: `/mcp` (Streamable HTTP/SSE JSON-RPC) and binary
transfer `/files`, `/files/batch/upload`, `/files/batch/download`,
wire-compatible with the existing VM client. `/files` is authorized
per file as `FileSystem.read`/`FileSystem.write`.

## Why it changed

The existing structure could only enable or exclude whole tools.
Within the same tool, it could not separate a safe call such as reading from a dangerous one such as deleting or running a command.
Desktop-control consent was also a different problem from per-call approval.
The `relaxed`/`balanced`/`strict` policy levels conflated the two.
Editing config as text became error-prone once modes and inheritance were added.
Large binary files do not belong inside MCP JSON.

The Python fork therefore changed the following, and this C# replacement carries that behavior over exactly:

- **Per-call authorization**: each tool and tool mode gets `allow`, `allow+control`, `ask`, `ask+control`, or `deny`.
  `+control` is only for GUI manipulation tools and also requires desktop ownership, including the blue indicator and user takeover.
- **Modes and inheritance**: modes represent situations and inherit through `extends`.
  Modal tools use `Tool.mode` leaf rules only, and a call with no rule anywhere in the inheritance chain is denied.
  A `Default` mode is mandatory and cannot be deleted.
  A fresh config contains the safe `Default` preset and an active `Development` mode extending it, with every `FileSystem.*` leaf and command execution allowed.
  The detailed config-model decisions are in the [config GUI document](GenDocs/windows-mcp-config-gui.md).
- **Per-tool timing and approval prompt**: delay, approval timeout, and timeout behavior are set per tool.
  The defaults are 0 seconds delay, 20 seconds approval timeout, and deny on timeout.
  An `ask` prompt shows the tool, mode, matched rule, and argument summary; execution requires pressing Allow, and closing the prompt denies.
- **Binary file transfer**: `/files` on the same server streams raw file bytes.
  It follows the `FileSystem.read` and `FileSystem.write` authorization rules instead of having a separate policy.
  Replacing an existing file and hash verification happen only when explicitly requested, and a multi-file bundle is authorized per file and replaces destinations only after every file is verified.
  This endpoint is not an MCP tool, so `tools/list` carries no description for it and its calling form stays here.
  A single file uses `GET /files?path=...` to download and `PUT /files?path=...` to upload; replacement is explicit with `overwrite=true` and hash verification with an `x-sha256` header.
  Several files (1 to 200) use `POST /files/batch/download` and `POST /files/batch/upload`, with a body of one JSON manifest line (path, size, SHA-256) followed by the file bytes in order.
  The download request body is `{"paths": [...]}` JSON, and upload manifest paths must not repeat.
- **Batch execution `Batch`**: several tool calls run in order in one request and return one combined result.
  Every sub-call goes through the same authorization, delay, and desktop-control checks as a separate call.
  `Batch` itself is always allowed and takes no rule; put it in `[tools] exclude` to disable it.
  Text results have no size cap by default, and a cap applies only when the caller passes one.
- **Persistent terminal sessions `Terminal`**: a cmd/PowerShell process stays alive inside the server, so `cd`, environment variables, and long-running programs survive into later calls.
  When no shell is named, the config value `[terminal] default_shell` (default `cmd`) applies, and changing it in the config GUI's Server tab takes effect from the next session without a restart.
  The cmd window opened with `visible=true` is chosen by `window_mode`.
  `mirror` (default) is a one-way display window; `interactive` opens the shell's own real console window (the actual cmd.exe/PowerShell UI) so the person types into the same shell and agent commands run in that window too, with output and errors in the window and the session buffer alike.
  Closing an interactive window ends the shell; closing a mirror window only stops watching.
  Command execution is one permission, so `Terminal.start` and `Terminal.send` have no rule of their own and follow the `PowerShell` rule.
  Both run the same commands under the same account, so separate rules would let a deny on one be bypassed through the other.
- **Occluded-window capture `Screenshot`**: a named window is captured even while other windows cover it.
  A minimized window is never silently restored without an explicit request, and authorization follows the existing `Screenshot` rule.
- **Desktop-control auto-release**: ownership ends as soon as the outer call ends.
  Inside a `Batch` it is held across the steps and released when the `Batch` call ends.
  The only user takeover is `Ctrl+Alt+Shift+Backspace`; mouse movement does not release it.
  Fixed sleeps inside the GUI tools are also gone.
  The screen is looked at again after a click before judging, so a fixed wait would only duplicate that.
  The 2026-12-17 live check confirmed the new tool descriptions, `Batch`, and release as soon as the outer call ends.
  The `Terminal` visible window was also checked live the same day.
  `mirror` shows commands, output, and errors one-way in a cmd window, while `interactive` opens the real cmd.exe window so the person can type directly, with agent commands and errors appearing in both the window and the session buffer.
  Running `whoami` in the session confirmed it runs as the restricted `muse` account.
  Even when the start folder is `C:\Windows\System32`, that account has read and execute only: creating a file was denied, and it has no permission to modify or delete existing system files.
- **Console logs**: tool calls, Batch steps, Terminal sessions, and file transfers are logged to the server console.
  Secret values are redacted.

## Tools

All existing tools (ControlStatus, Batch, App, DisplayInventory,
PowerShell, FileSystem, Snapshot, Screenshot, Click, Type, Scroll, Move,
Shortcut, Wait, WaitFor, Scrape, MultiSelect, MultiEdit, Clipboard,
Notification, Terminal, Process, Registry) plus the hash tool `HashId`
as a separate module (`src/HashId`). Process/Registry are excluded in
the current config, so they do not appear; un-excluding them works.
The hash tool is not in any GUI.

Tool semantics, defaults, return wording, and error codes follow the
Python fork original exactly: Terminal's `name` is the `session_id`,
WaitFor accepts only the five documented conditions (text_exists,
active_window, element_exists, element_enabled, focused_element),
Click/Type `label` is the integer id from the last Snapshot, and
Snapshot/Screenshot `region` is `[left, top, right, bottom]` with
`display` as an index array. Batch `expect`/truncation/timeout
termination reports, FileSystem line-based reads and Desktop-relative
paths, and Scrape SSRF blocking with the untrusted-content fence also
match the original.

The hash registry location comes from `[hash_id] registry_root` in the
config or the `registry_root` call argument. Read commands
(check/get/expand/new-id) need no permission setting; write commands
follow `HashId.<command>` authorization rules.

## Authorization

Same shape as the Python fork: leaf keys (e.g. `FileSystem.write`),
`allow`/`allow+control`/`ask`/`ask+control`/`deny`, no rule means deny,
parent rules expand to leaves, and per-rule `delay_seconds`/
`approval_timeout_seconds`/`on_timeout` are supported.
`Terminal.start/send` follow the `PowerShell` rule when present, and
every Batch step is authorized individually. While an `ask` approval
dialog is open, every call except ControlStatus is refused; the dialog
shows masked arguments and Enter does not approve. The authorization
config is re-read on every call and fails closed when the file
disappears or breaks.

Desktop-control ownership also matches the original: the state machine
(disabled/unavailable/user/ready/ai/takeover_pending), consent
countdown (10 s by default), physical-input suppression with
Ctrl+Alt+Shift+Backspace takeover, the input ledger, overlay
indication, ownership held across a Batch, and the `[control]` settings
(enabled/idle_timeout_seconds/consent_countdown_seconds).

## Creating the config file with the GUI

The C# GUI in `tools/WindowsMcpConfigGui` in the this repository is the source of the configuration.
Modes and per-tool permissions are set and saved there, and the server runs from that config.
Authorization changes are reloaded before the next call, so they need no server restart.
Server-tab changes are read at startup and require a restart.
The exception is `[terminal] default_shell`, which applies from the next `Terminal` session without a restart.
See [Windows-MCP Authorization Config GUI](GenDocs/windows-mcp-config-gui.md) for details.

Below is the Authorization tab with a real config open.
Pick a mode on the left and check each tool's permission and final value in the table on the right.

![Config GUI Authorization tab](GenDocs/images/config-gui-authorization.png)

## Known differences from the Python fork

- The config GUI lives in this solution at
  `tools/WindowsMcpConfigGui`; the config format is identical, so it
  also works with the Python fork.
- Overlay/capture-flash rendering is simpler than the original; the
  behavioral semantics (state, consent, suppression, takeover) match.
- The Firefox IA2 DOM fallback is not reproduced; Chromium DOM and the
  UIA tree are provided.
- Fuzzy matching (App launch/switch, Process list) is an approximation
  whose scores may not exactly match the original library.
- `HashId` is an intentional addition not present in the Python fork.

## Document list

- For users: [Windows-MCP Authorization Config GUI](GenDocs/windows-mcp-config-gui.md): how to use the config GUI.
- For agents: [Port verification](GenDocs/port-verification.md): verification after reflecting the Python original or changing structure.
- For agents: [Verification checklist](GenDocs/verification-checklist.md): this repository's pre-commit checks.
- For agents: [Upstream log](GenDocs/upstream-log.md): whether upstream commits were applied, and why.
- For agents: [Troubleshooting](GenDocs/troubleshooting/windows-mcp.md): confirmed problems and workarounds.
- For agents: [AGENTS.md](AGENTS.md): agent rules and this repository's structure and boundaries.

## Tests

```cmd
dotnet run --project tests\WindowsMcpCs.Tests -c Release
```

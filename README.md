# WindowsMcpCs

[한국어](README.ko.md)

> Audience: user-facing document.
> This project was made 100% by AI.

A C# replacement for the Python Windows-MCP fork. It reads the existing
`~/.windows-mcp/config.toml`, so transport, host, port, auth key, tool
excludes, and authorization modes carry over unchanged.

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

## Tests

```cmd
dotnet run --project tests\WindowsMcpCs.Tests -c Release
```

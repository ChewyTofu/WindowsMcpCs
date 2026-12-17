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
  server; defaults come from the config file.
- `auth [--force]`: issue/reissue the auth key; the value is never printed.

Endpoints: `POST /mcp` (Streamable HTTP JSON-RPC) and binary transfer
`/files`, `/files/batch/upload`, `/files/batch/download`, wire-compatible
with the existing VM client.

## Tools

The existing 21 tools (ControlStatus, Batch, App, DisplayInventory,
PowerShell, FileSystem, Snapshot, Screenshot, Click, Type, Scroll, Move,
Shortcut, Wait, WaitFor, Scrape, MultiSelect, MultiEdit, Clipboard,
Notification, Terminal) plus the hash tool `HashId` as a separate module
(`src/HashId`). The hash tool is not in any GUI.

Tool semantics follow the Python fork original: for example, Terminal's
`name` is the `session_id`, and WaitFor accepts only the five documented
conditions (text_exists, active_window, element_exists, element_enabled,
focused_element).

The hash registry location comes from `[hash_id] registry_root` in the
config or the `registry_root` call argument. Read commands
(check/get/expand/new-id) need no permission setting; write commands
follow `HashId.<command>` authorization rules.

## Authorization

Same shape as the Python fork: leaf keys (e.g. `FileSystem.write`),
`allow`/`allow+control`/`ask`/`ask+control`/`deny`, no rule means deny,
`Terminal.start/send` follow the `PowerShell` rule, and every Batch step
is authorized individually. `ask` shows a local approval dialog; timeout
is not approval. The config is re-read on every call and fails closed
when unreadable.

## Known differences from the Python fork

- Desktop-control consent overlay/countdown and virtual-desktop (VDM)
  handling are not reproduced. Control is released immediately when the
  outer call ends.
- Terminal visible mirror/interactive windows are not reproduced;
  `visible=true` states in the result that the session runs hidden.
- Snapshot annotation images and DOM collection are not reproduced; the
  UI tree and screenshot are provided.
- The config GUI is still the existing Windows-MCP
  `tools/WindowsMcpConfigGui`; the config format is identical, so it
  keeps working.
- Registry/Process tools are excluded in the current config and are not
  implemented; un-excluding them still yields unknown-tool errors.

## Tests

```cmd
dotnet run --project tests\WindowsMcpCs.Tests -c Release
```

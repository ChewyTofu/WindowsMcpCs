<!-- h:c3a398 -->
# WindowsMcpCs

[한국어](README.ko.md)

> This project was built 100% by AI.

> Audience: this document is for users.

This project is an MCP server that ports the Python implementation of its upstream, [CursorTouch/Windows-MCP](https://github.com/CursorTouch/Windows-MCP), to C# and carries it forward.
It keeps the original project's tools and behavior while providing PC desktop tools and command execution.
It reads the existing `%USERPROFILE%\.windows-mcp\config.toml`, so transport, host, port, auth key, tool excludes, and authorization modes carry over unchanged.
For the connection setup, refer to [local-connection-log.md](https://github.com/ChewyTofu/muse-local-setup-log/blob/main/GenDocs/Agent/local-connection-log.md).
This document does not repeat that procedure.
Per-tool arguments and calling conventions are not copied into this document.
Their source is the tool description and `inputSchema` the server returns from `tools/list`.

<!-- h:757e67 -->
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
    Tools --> Cmd["Commands<br/>Terminal session·Batch"]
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

<!-- h:10b31e -->
## Run

The server, config GUI, and tests target `net10.0-windows`; the client and the HashId module target `net10.0`.
Building needs a .NET SDK that can target `net10.0` (10 or newer).
In the 2026-12-18 check, this PC's SDK was 11.0.101.
The executables are framework-dependent, so running them needs the .NET 10 runtime, and the server also needs the ASP.NET Core and WindowsDesktop 10 runtimes.

```cmd
dotnet build WindowsMcpCs.slnx -c Release
src\WindowsMcpCs\bin\Release\net10.0-windows\windows-mcp-cs.exe serve
```

- `serve [--config <path>] [--port <n>] [--host <h>]`: run the MCP
  server; defaults come from the config file. Transports follow the
  config/CLI (`stdio`, `sse`, `streamable-http`); TLS, stateless mode,
  OAuth, IP allowlist, CORS, and TrustedHost settings are supported. Binding a non-loopback address without auth is
  refused unless `--allow-insecure-remote` is given.
  Background execution (hidden or detached launch with no console
  window visible to the user) is refused by default
  (`allow_background = false`). To allow it, turn on Background run
  in the config GUI Server tab or set `[server] allow_background =
  true` in the config. There is no CLI/environment override.
  `install` (registering a background start at login) needs the same
  opt-in.
- `auth [--force]`: issue the auth key, printing the key and client config JSON. It rewrites the
  server settings in the config, so check before running it.
- `install`/`uninstall`: client registration commands.

HTTP endpoints: `/mcp` (Streamable HTTP/SSE JSON-RPC) and binary
transfer `/files`, `/files/batch/upload`, `/files/batch/download`,
wire-compatible with the existing VM client. `/files` is authorized
per file as `FileSystem.read`/`FileSystem.write`.

<!-- h:38a8e1 -->
## Config keys, CLI options, and environment variables

The server config file is `~/.windows-mcp/config.toml` by default; `serve --config <path>` selects another file.
When the same setting appears in several places, a CLI option wins over an environment variable, an environment variable wins over the config file, and the config file wins over the code default.
The exception is `[server] allow_background`, which has no CLI/environment override and is set only in the config file (or the config GUI).
Secret values (`auth_key`, `oauth_client_secret`) are named here only; never write their values in documents.
The TrustedHost list is not a separate key; it is derived automatically from the bound host.

The keys the config file reads, with their code defaults, are:

| Section | Keys | Default |
| --- | --- | --- |
| `[server]` | `transport` (`stdio`/`sse`/`streamable-http`), `host`, `port` | `stdio`, `localhost`, `8000` |
| `[server]` | `allow_insecure_remote`, `allow_background`, `stateless_http` | all `false` |
| `[server]` | `auth_key`, `ssl_certfile`, `ssl_keyfile` | none (TLS needs certificate and key together) |
| `[server]` | `language` | `en` (`auto` or a tag such as `zh-CN` also works) |
| `[security]` | `ip_allowlist`, `cors_origins` | empty lists (no restriction, no CORS headers) |
| `[security]` | `oauth_client_id`, `oauth_client_secret` | none (OAuth is on only when both are set) |
| `[tools]` | `exclude` | empty list |
| `[control]` | `enabled`, `idle_timeout_seconds`, `consent_countdown_seconds` | `true`, `0.1`, `10` |
| `[terminal]` | `default_shell` (`cmd`/`powershell`) | `cmd` |
| `[hash_id]` | `registry_root` | none (also settable per call as `registry_root`) |
| `[authorization]` | `active_mode` and per-mode rules (`extends`, `delay_seconds`, `approval_timeout_seconds`, `on_timeout`, etc.) | see the [config GUI document](GenDocs/User/windows-mcp-config-gui.md) |

The `serve` CLI options are `--transport`, `--host`, `--port`, `--debug`, `--config`, `--auth-key`, `--allow-insecure-remote`, `--ip-allowlist`, `--tools`, `--exclude-tools`, `--cors-origins`, `--ssl-certfile`, `--ssl-keyfile`, `--oauth-client-id`, `--oauth-client-secret`, `--stateless-http`, `--control`/`--no-control`, `--control-idle-timeout`, `--language`, and `--help`.
`--tools` is an explicit list of tools to enable and wins over `--exclude-tools`.
The `install` options are `--transport` (default `streamable-http`), `--host` (default `127.0.0.1`), `--port` (default `8000`), and `--force`; the `auth` options are `--transport` (default `sse`), `--host` (default `0.0.0.0`), `--port` (default `8000`), `--with-tls`, and `--force`.
`uninstall` takes only `--help`.
The config GUI New defaults (`streamable-http`, `0.0.0.0`, `8000`) differ from the code defaults above and apply only when creating a new config.

Environment variables that stand in for `serve` options are `WINDOWS_MCP_AUTH_KEY`, `WINDOWS_MCP_IP_ALLOWLIST`, `WINDOWS_MCP_TOOLS`, `WINDOWS_MCP_EXCLUDE_TOOLS`, `WINDOWS_MCP_CORS_ORIGINS`, `WINDOWS_MCP_SSL_CERTFILE`, `WINDOWS_MCP_SSL_KEYFILE`, `WINDOWS_MCP_OAUTH_CLIENT_ID`, `WINDOWS_MCP_OAUTH_CLIENT_SECRET`, `WINDOWS_MCP_STATELESS_HTTP`, `WINDOWS_MCP_CONTROL`, `WINDOWS_MCP_CONTROL_IDLE_TIMEOUT`, and `WINDOWS_MCP_LANGUAGE`.
Setting `WINDOWS_MCP_DEBUG` to `1`/`true`/`yes`/`on` enables the same verbose logging as `--debug`.

Some behavior tuning is environment-only.
`WINDOWS_MCP_DISABLE_FLASH` and `WINDOWS_MCP_WATCHDOG` turn the capture flash off and the control watchdog on, respectively; both are off by default.
`WINDOWS_MCP_SCREENSHOT_BACKEND` (default `auto`), `WINDOWS_MCP_SCREENSHOT_SCALE` (default `1.0`), and `WINDOWS_MCP_MAX_IMAGE_SIZE` (default `1920x1080`; `none`/`off`/`0` means no cap) tune screenshots.
`WINDOWS_MCP_MAX_TREE_ELEMENTS` (default `500`), `WINDOWS_MCP_EXCLUDE_PROCESSES` (comma-separated process names), and `WINDOWS_MCP_MERGE_WORD_NODES` (off by default) tune UI-tree capture.
`WINDOWS_MCP_UIA_TRANSACTION_TIMEOUT_MS` is read by the code but not applied in the current .NET implementation, so changing it does not change behavior.

The hash tool CLI options are `--registry-root <folder>` (before the command), `define`'s `--repo <repository>`, `--audience <agent|user>` (default `agent`), and `--id <hash>`, `expand`/`substitute`'s `--write`, and `convert`/`assign`'s `--pair <file>` and `--substitute`.

<!-- h:306ca0 -->
## Client

`client/` holds `WindowsMcpClient`, the agent client that calls this server.
It targets `net10.0`, is platform-independent, and builds separately from the server.

```cmd
dotnet build client\WindowsMcpClient.csproj -c Release
client\bin\Release\net10.0\WindowsMcpClient.exe --endpoint https://<host>/mcp list-tools
```

- Give the endpoint with `--endpoint`, the `WINDOWS_MCP_ENDPOINT` environment variable,
  or a `--config <file>` JSON object (`endpoint`, `token`, `tokenEnv`, `timeoutSeconds`,
  `credentialSource`, `museConnectorName`, `museAuthdSocket`, `proxy`).
  Without `--config`, `~/.windows-mcp/client.json` is read when it exists.
  Do not hardcode the address or port in code or documents; take them from the actual
  config and connection state.
  From the same PC the form is `http://127.0.0.1:<port from config>/mcp`.
- The default credential path mirrors the server reading `auth_key` from its
  config file: the `token` entry of the client config file.
  Priority is config-file token first, then the environment token.
  The environment variable defaults to `WINDOWS_MCP_TOKEN`; change it with `--token-env <name>`.
  Explicit `--credential-source env` reads only the environment.
  Never put the token value in an argument or a document, and never commit a
  config file holding a token (`.gitignore` blocks `client.json`,
  `windows-mcp-client.json`, and `.windows-mcp/`).
  With no token, or a mismatched one, the server returns HTTP 401.
- An additional path is `--credential-source muse-connector`.
  It works only inside Muse: the client fetches a surrogate value from the
  connector auth socket and sends it as the Bearer header. The client never
  sees the real key; the Muse runtime swaps it in on the https request to
  the registered host. The surrogate is fetched fresh on every run, never
  cached to a file, and never logged.
  Change the connector name with `--muse-connector-name` (default
  `custom.windows-mcp`) and the socket path with `--muse-authd-socket`
  (default env `JARVIS_AUTHD_SOCK`, else `/run/hatch/auth/authd.sock`).
  A missing socket or a non-Bearer credential placement fails with a clear error.
  Where a proxy is required, pass `--proxy <url>` (or env `WINDOWS_MCP_PROXY`).
- The timeout defaults to 300 seconds per request; change it with `--timeout-seconds <seconds>`.
  The client never polls.
  The server holds one request until completion and the client process event-waits on the socket response.
  For `Terminal` `run` and `result`, and for `Batch`, the HTTP limit is extended past the server completion timeout automatically.
  An explicitly shorter caller limit is respected and a warning is printed.
  If a `run` response is lost, the command is not re-sent; the client recovers with `result` by the command_id generated before the `run` captured by a status call before the `run`.
  Work that needs order uses sequential calls or the server `Batch` tool.
  Only independent calls go through `parallel --calls-file <json>`, sent concurrently from one client process, with results in submission order and failures distinguished from the other results.
  Results return on stdout immediately by default.
  For large results, `--result-file <file>` writes the full result atomically to a file and prints only a path, size, and success summary.
  An existing result file is not overwritten by default; only an explicit `--overwrite-result` replaces it.
  VM background commands were repeatedly observed SIGTERM-killed at about 607 seconds.
  That is not a guaranteed limit, but long waits are split into segments and `result` is renewed until the total timeout.
  The segment defaults to 240 seconds and changes with `--result-segment-seconds`; renewal recovers from the same offset and never re-executes the command.
  A long `Terminal` `run`/`result` step inside `batch` gets the same segment renewal and paged-output assembly.
  The client takes a step whose timeout exceeds one segment out of the server `Batch` and runs it through the segmented path, runs the remaining steps as server `Batch` chunks in the original order, and merges the results under their original indices.
  A short `Terminal` step inside a chunk is also assembled from its paged segments when its output was cut.
  Order, `stop_on_error`, and `expect` keep their meaning, and steps after a stopped failure are reported `skipped` without running.
  In exchange, desktop control is released between parts instead of held across the whole `Batch`, and each part is authorized as its own call.
  An explicit `Batch` `timeout_seconds` or `max_text_chars_per_call`/`max_total_text_chars` cap is respected as the caller's own bound: the batch then runs as one unchanged server `Batch` request, with no segment renewal or assembly and with the server timeout-kill meaning intact.
  Send long `Terminal` work through `call-tool` or `parallel` in that case.
  The caller sets the total bound with `timeout_seconds`; there is no infinite wait.
- Defined behavior (fixed by the 2026-12-18 audit, pinned by `tests/WindowsMcpClient.Tests`):
  unknown commands or options, duplicate options, and options that do not belong to the
  command (such as `--overwrite` on `download`) are rejected before any network or
  credential access. CLI options win over the config file for the same item.
  A broken config file, unknown key, or wrong type is rejected with the location only;
  file contents, which may hold the token, are never echoed.
  An empty token counts as absent and falls through to the next path; a token containing
  whitespace is rejected.
  Endpoint and proxy must be absolute http/https URLs without user info, query, or fragment.
  Environment proxy variables are not used implicitly; only `--proxy` or
  `WINDOWS_MCP_PROXY` applies. Redirects are not followed.
  Local input files (arguments, calls, manifest) are read and validated before connecting.
  A manifest that is empty or duplicates `local_path`/`remote_path` is rejected.
  Downloads land in a temporary file and replace the existing file only after the sha256
  check, so a failed or truncated download never destroys the existing file.
  If the server echoes the token in an error body, client output redacts it.
  Run the client tests with `dotnet run --project tests\WindowsMcpClient.Tests -c Release`.

```cmd
client\bin\Release\net10.0\WindowsMcpClient.exe --endpoint https://<host>/mcp call-tool --name <tool> --arguments-file <arguments.json>
client\bin\Release\net10.0\WindowsMcpClient.exe --endpoint https://<host>/mcp batch --calls-file <calls.json>
client\bin\Release\net10.0\WindowsMcpClient.exe --endpoint https://<host>/mcp parallel --calls-file <independent-calls.json>
client\bin\Release\net10.0\WindowsMcpClient.exe --endpoint https://<host>/mcp upload --local-path <file> --remote-path <path> [--overwrite]
client\bin\Release\net10.0\WindowsMcpClient.exe --endpoint https://<host>/mcp download --remote-path <path> --local-path <file>
client\bin\Release\net10.0\WindowsMcpClient.exe --endpoint https://<host>/mcp upload-many --manifest-file <manifest.json> [--overwrite]
client\bin\Release\net10.0\WindowsMcpClient.exe --endpoint https://<host>/mcp download-many --manifest-file <manifest.json>
```

`batch` calls the server's `Batch` tool.
The calls file is a calls array or a `Batch` arguments object.
A bundle-transfer manifest is `[{"local_path": "...", "remote_path": "..."}]`.
The source for per-tool arguments is the tool descriptions and `inputSchema` from `list-tools`.

Authenticated operation was verified on 2026-12-18 against a separate test
instance of the real server binary, started with a throwaway config and a
dummy key.
`list-tools`, `--config` JSON, `call-tool`, `batch`, `upload`, `download`,
`upload-many`, and `download-many` all succeeded, and transferred files
matched by sha256.
`list-tools` with no token or a wrong token, and `upload` with no token,
were rejected.
The combination of the running server and the real token is outside that
verified scope; checking it requires the user to set the real token in the
config file or the environment variable.
Separately, on 2026-12-18 this client (`net10.0`) was built in the Muse VM
with SDK 11.0.101 and connected to the running server with
`--credential-source muse-connector`: `list-tools` returned 22 tools,
`batch` (ControlStatus and HashId check) succeeded, and file upload/download
matched by sha256. Dummy config-file and environment tokens were rejected
with HTTP 401.

A fresh-clone build was verified on 2026-12-18 by cloning the local
repository into a temporary folder.
The clone had no `bin`, `obj`, or executable files, and both the solution
build from the run section above and the client build from this section
succeeded, producing the executables at the documented paths.
In the same clone, all 404 test-runner tests passed, the config GUI
self-test succeeded, and the clone's git working tree stayed clean after
the builds.
A tokenless client `list-tools` was rejected by the running local server
with HTTP 401.

<!-- h:a21647 -->
## Why it changed

The existing structure could only enable or exclude whole tools.
Within the same tool, it could not separate a safe call such as reading from a dangerous one such as deleting or running a command.
Desktop-control consent was also a different problem from per-call approval.
The `relaxed`/`balanced`/`strict` policy levels conflated the two.
Editing config as text became error-prone once modes and inheritance were added.
Large binary files do not belong inside MCP JSON.

So the following was changed:

- **Per-call authorization**: each tool and tool mode gets `allow`, `allow+control`, `ask`, `ask+control`, or `deny`.
  `+control` is only for GUI manipulation tools and also requires desktop ownership, including the blue indicator and user takeover.
- **Modes and inheritance**: modes represent situations and inherit through `extends`.
  A call with no rule anywhere in the inheritance chain is denied.
  The source for the config model, including leaf rules and presets, is the [config GUI document](GenDocs/User/windows-mcp-config-gui.md).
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
- **Persistent terminal sessions `Terminal`**: a cmd/PowerShell process stays alive inside the server, so `cd`, environment variables, and long-running programs survive into later calls.
  Sessions open a one-way mirror window by default so the person can watch, and `visible=false` opens no window.
  A subagent closes its own session when its work ends so no mirror window remains, while the main or user-check session stays open for reuse.
  The mirror title shows the session id, shell, cwd, and owner, and the window closes with the session on `close`, shell exit, and server shutdown.
  If a force-killed server leaves mirror windows behind, the next server start removes those orphan windows automatically.
  Always `list` first and reuse a live session: `open` reuses by default (`reuse=true`), returning the live session with that name, or, unnamed, a live session with the same shell, cwd, owner, and visibility, so sessions and mirror windows do not pile up.
  Parallel agents pass distinct names or `owner` values to keep separate sessions, or `reuse=false` for a guaranteed fresh session.
  The interactive mode that shared a real console window was removed.
  Passing `window_mode="interactive"` returns a removed-feature error, and status results no longer carry `window_mode` or helper fields.
  `run` returns the output and `completed` when shell integration installed at session open (OSC 133 prompt signalling: a PowerShell prompt function, a cmd `PROMPT` string) reports completion.
  The exit code `command_exit_code` comes only from PowerShell; cmd prompt strings carry no exit code, so it stays `null` there.
  Changing the prompt inside the session breaks completion signalling.
  `timeout_seconds` bounds that completion wait and defaults to 300 seconds.
  `wait_seconds` is the legacy name for the same bound; it no longer means waiting for output to go quiet.
  If the bound passes first, `run` returns the output so far with `completed=false`, `timed_out=true`, and `running=true`, and the command keeps running in the session.
  The normal flow is only `open`, `list`, `run`, and `close`.
  `result` is not part of the normal agent flow; it is the client's internal recovery and segment-renewal path.
  The mode itself is kept for manual recovery when the client died.
  The `result` mode sends nothing and queries a command result by `command_id` (or offset): an already-completed result returns at once, `timeout_seconds` waits for completion up to that bound, and explicit 0 returns the current state at once (peek).
  Offsets count positions in the clean output buffer with control strings stripped, not raw stream byte positions.
  `run` and the default `result` consume their command range: on completion the consume cursor (`consume_cursor`) advances to the completion point, so the next `run` and default `result` do not re-emit the consumed range.
  The retained buffer itself is kept up to its cap, so an explicit-offset `result` can re-query a consumed range.
  Ranges actually dropped past the retained cap (`[terminal] buffer_chars`, default 1,000,000 chars per session, editable in the config GUI in units of 10,000 chars) are reported with `output_lost=true` and `lost_from_offset`/`lost_to_offset`, distinct from a merely paged `truncated=true` return.
  One `run`/`result` response is capped by `max_output_chars`, changeable by the caller; when the caller sets none, `[terminal] max_output_chars` (default 50000, editable in the config GUI in units of 10,000 chars) is the default.
  Both settings must be positive multiples of 10000 or they are explicit errors, and both apply from the next terminal-session call without a server restart.
  A truncated response carries `offset`, `next_offset`, `output_end_offset`, and `has_more`; paging `result` with `offset=next_offset` reconstructs the whole output.
  The client assembles those segments automatically only when the caller set no `max_output_chars`, including for a `Terminal` step inside `batch`.
  An explicit caller cap is respected, never paged past, and `truncated` with the next offset is reported as returned.
  `run` and `result` both read that same clean buffer.
  After a `run` timeout or a lost response, calling `result` with the `command_id` is the primary recovery path.
  `run` accepts a caller-chosen `command_id`, and the client generates one before sending so a lost response is recovered by the same id.
  A duplicate `command_id` in one session is rejected.
  Command records have no count cap.
  A record lives while its output range remains in the retained buffer and expires when that range is pushed out and lost; an expired or unknown id is an explicit error.
  Offset-based `result` remains as the auxiliary path.
  Command record states are `running`, `completed`, and `delivered`, and the `result` response carries `already_delivered`.
  The server cannot know whether the client received a response, so complete duplicate suppression is impossible.
  Within retention, already-delivered output can still be re-queried for lost-response recovery.
  A `result` call parallel to a running `run` waits on the same completion event, and duplicate delivery is possible.
  A dropped connection does not kill the shell command; the session buffer and completion records keep the output.
  If the server itself restarted and the session buffer is gone, the result is unknown and the command is not re-executed automatically.
  Completion-waiting runs on the same session are serialized in arrival order, while other sessions and other tool requests run in parallel during a long `run`.
  When subagents work in parallel, each agent runs its own client and sessions are assigned per agent.
  Sharing one session guarantees neither command order nor output attribution.
  An explicit `timeout_seconds=0` is input-only and returns immediately.
  A multi-line command runs as one unit and returns after the whole command, and a later `run` first drains a previous timed-out or input-only command's completion instead of returning that output as its own.
  If the timeout budget is spent draining, the new command is not sent and returns `sent=false`.
  An explicit terminal-session leaf rule (`Terminal.open`/`Terminal.run`) wins; without one, `open`/`run` follow the `PowerShell` rule.
  The Development preset explicitly allows `Terminal.open`, `Terminal.run`, and `PowerShell`.
  Legacy config rules `Terminal.start`/`send`/`read`/`wait`/`status` migrate to `open`/`run`/`result`/`result`/`list`.
- **One-shot `PowerShell` tool**: the exception path, distinct from a terminal session.
  Each call spawns a PowerShell process, runs one command, and exits, so no session state remains.
  Terminal sessions are the normal command path; the one-shot tool is only for cases that need no state, such as checking a session problem's cause.
- **Occluded-window capture `Screenshot`**: a named window is captured even while other windows cover it.
  A minimized window is never silently restored without an explicit request, and authorization follows the existing `Screenshot` rule.
- **Desktop-control auto-release**: ownership ends as soon as the outer call ends.
  Inside a `Batch` it is held across the steps and released when the `Batch` call ends.
  The only user takeover is `Ctrl+Alt+Shift+Backspace`.
  Mouse movement, buttons, and wheel input, and general keyboard input, do not release it, mark the user state, or block the next acquisition.
  Approving while typing during the consent countdown does not block acquisition either.
- **Console logs**: tool calls, Batch steps, Terminal sessions, and file transfers are logged to the server console.
  Secret values are redacted.

<!-- h:08b257 -->
## Tools

All existing tools (desktop view and control, command execution, files, clipboard, and more) plus the hash tool `HashId` as a separate module (`src/HashId`).
Process/Registry disappear from the list when put in `[tools] exclude` in the config; un-excluding them works.
The hash tool itself has no GUI screen.
The source for the tool list and for tool semantics, defaults, return wording, and error codes is the tool descriptions the server returns from `tools/list`, together with this repository's tool definitions and tests.

The hash tool's original document is JSON (`order` plus `sections`
keyed by hash), and the markdown output with `render` also shows each
section hash as a `<!-- h:hash -->` comment on the line before its heading,
with body references `[[h:hash]]` shown as-is.
The hash registry location comes from `[hash_id] registry_root` in the
config or the `registry_root` call argument. Read commands
(check/get/expand/new-id/render) need no permission setting; write
commands follow the `FileSystem.write` authorization rule.
There is no separate `HashId.*` rule.

<!-- h:288099 -->
## Authorization

Each tool and tool mode gets one of `allow`/`allow+control`/`ask`/`ask+control`/`deny`, and no rule means deny.
`Terminal.open/run` follow the `PowerShell` rule, and every Batch step is authorized individually.
While an `ask` approval dialog is open, every call except ControlStatus is refused; the dialog shows masked arguments and Enter does not approve.
The authorization config is re-read on every call and fails closed when the file disappears or breaks.
The source for the config model, including leaf rules, inheritance, presets, and final-value resolution, is the [config GUI document](GenDocs/User/windows-mcp-config-gui.md).

Desktop-control ownership goes through a consent countdown (10 s by default) with an overlay indication, is held across a `Batch`, and is taken back by the user with Ctrl+Alt+Shift+Backspace.
The overlay is a glow that fades inward from the screen edges and breathes in brightness; state is distinguished by color.
Blue means AI is controlling, amber means consent or takeover is pending, and the capture flash is a separate orange-red glow.

<!-- h:e5b7c4 -->
## Creating the config file with the GUI

The C# GUI in `tools/WindowsMcpConfigGui` in this repository is the source of the configuration.
Modes and per-tool permissions are set and saved there, and the server runs from that config.
Authorization changes are reloaded before the next call, so they need no server restart.
Server-tab changes are read at startup and require a restart.
The exception is `[terminal] default_shell`, which applies from the next `Terminal` session without a restart.
See [Windows-MCP Authorization Config GUI](GenDocs/User/windows-mcp-config-gui.md) for details.

Below is the Authorization tab with a real config open.
Pick a mode on the left and check each tool's permission and final value in the table on the right.

![Config GUI Authorization tab](GenDocs/images/config-gui-authorization.png)

<!-- h:f8881a -->
## Known limitations

- The Firefox IA2 DOM fallback is not reproduced; Chromium DOM and the
  UIA tree are provided.
- Fuzzy matching (App launch/switch, Process list) is an approximation and may differ at the boundaries.

<!-- h:6a3365 -->
## Document list

- For users: [Windows-MCP Authorization Config GUI](GenDocs/User/windows-mcp-config-gui.md): how to use the config GUI.
- For agents: [Port verification](GenDocs/Agent/port-verification.md): verification after tool or structure changes.
- For agents: [Verification checklist](GenDocs/Agent/verification-checklist.md): this repository's pre-commit checks.
- For agents: [Upstream log](GenDocs/Agent/upstream-log.md): whether upstream commits were applied, and why.
- For agents: [Troubleshooting](GenDocs/Agent/troubleshooting/windows-mcp.md): confirmed problems and workarounds.
- For agents: [AGENTS.md](AGENTS.md): agent rules and this repository's structure and boundaries.

<!-- h:9969ad -->
## Tests

```cmd
dotnet run --project tests\WindowsMcpCs.Tests -c Release
```

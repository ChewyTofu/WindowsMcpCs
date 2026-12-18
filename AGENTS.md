<!-- h:a6aae7 -->
# AGENTS.md

[한국어](AGENTS.ko.md)

> This project was built 100% by AI.

> Audience: this document is for agents.

<!-- h:bcccc6 -->
## Common rules

- The top-level work rules are the [work rules](https://github.com/ChewyTofu/muse-local-setup-log/blob/main/GenDocs/Agent/work-rules.md).
- Common document rules and common git rules are in [muse-local-setup-log AGENTS.md](https://github.com/ChewyTofu/muse-local-setup-log/blob/main/AGENTS.md).
  The git rules are that document's Git section.
- This repository follows the top-level rules; below are only this repository's own additional rules.
  If an own rule conflicts with a top-level rule, the top-level rule wins.
- Do not copy common rules into this document.
- Before working, actually read muse-local-setup-log's `AGENTS.ko.md`, `GenDocs/Agent/work-rules.ko.md`, and this document.

<!-- h:39f9db -->
## Structure of this project

- This repository is the C# MCP server providing PC desktop tools and command execution.
  It ports the Python implementation of its upstream, CursorTouch/Windows-MCP, to C# and carries it forward.
  The source of tool semantics is this repository's tool definitions (`src/WindowsMcpCs/Mcp/tool-definitions.json`) and tests.
  Never invent modes, conditions, or return fields while reimplementing; compare against the original.
- `src/WindowsMcpCs`: the MCP server itself.
  It is split by module and folder into `Mcp/` (dispatcher, Batch, tool definitions), `Tools/` (tool implementations), `Authorization/` (config and authorization), `Desktop/` (Win32, screenshot, UIA), and `Files/` (`/files` transfer).
- `src/HashId`: the hash tool module.
  The original document is JSON (`order` plus `sections` keyed by hash), and the markdown output with `render` also shows each section hash as a `<!-- h:hash -->` comment on the line before its heading.
  Body string replacement is written `[[h:hash]]` and is output as-is in the markdown.
  Keep it a separate project so its code does not mix with the server.
  The hash tool itself has no GUI screen.
  Write commands follow the `FileSystem.write` rule; read commands need no permission setting.
- `client/WindowsMcpClient.csproj`: the agent client that calls the server.
  It is platform-independent `net10.0` and builds separately with
  `dotnet build client\WindowsMcpClient.csproj -c Release`.
  Commands are `list-tools`, `call-tool`, `batch`, `upload`, `download`, `upload-many`, and `download-many`.
  The endpoint comes from `--endpoint`, `WINDOWS_MCP_ENDPOINT`, or a `--config` JSON file.
  The default credential path is the `token` entry of the client config file
  (`--config`, or `~/.windows-mcp/client.json` when omitted); the environment
  token (default `WINDOWS_MCP_TOKEN`, changed with `--token-env`) is the fallback.
  The additional `--credential-source muse-connector` path works only inside
  Muse, fetching a connector surrogate fresh on every run for the Bearer
  header. The client never sees the real key and never caches or logs the surrogate.
  The timeout defaults to 300 seconds per request; change it with `--timeout-seconds`.
  Run examples live in the [README client section](README.md#client).
  Client behavior cases are pinned by `tests/WindowsMcpClient.Tests` (net10.0,
  black-box tests running the client against a stub HTTP server and a fake auth
  socket). When changing the client, run these tests and update the cases with it.
  A `list-tools` call to the local server without a token returning HTTP 401 is the
  expected auth-boundary check; do not work around it by extracting the key from the config.
  All commands with authentication were verified against a test instance with a
  throwaway config and a dummy key; the record and its scope are in the
  [README client section](README.md#client).
- Terminal sessions (`Terminal`) are the normal command path and are pipe-only.
  The one-shot `PowerShell` tool is the exception path, distinct from a session, used only when no state is needed such as checking a session problem's cause.
  The interactive real-console mode was removed; the default window is the one-way mirror, and `visible=false` opens no window.
  `run` returns with the output on the OSC 133 completion signal, so `result` is normally unnecessary.
  On a lost response, do not re-send; recover with `result` by command_id.
  If a server restart lost the session buffer, the result is unknown and is not re-executed automatically.
  Runs on the same session are serialized; other sessions and other tools run in parallel.
  Client parallelism is concurrent requests inside one process, and the result-file option is for large results.
  In subagent parallelism, assign sessions per agent; sharing a session guarantees no order.
  Always `list` first and reuse a live session: `open` defaults to `reuse=true`, returning the live session with that name or the same shell/cwd/owner/visibility; keep per-agent separation with distinct names or `owner` values.
  The mirror title shows session id, shell, cwd, and owner, and the window closes with the session.
  Orphan mirror windows from a force-killed server are removed at the next serve startup.
  Long waits are segmented, because VM background commands were observed killed at about 607 seconds.
  A long `Terminal` `run`/`result` step inside the client `batch` also gets segment renewal and paged-output assembly, with order preserved.
  A batch with an explicit `Batch` `timeout_seconds` or `max_text` cap keeps the one-request server `Batch` semantics and is not decomposed.
  A subagent closes its own session when its work ends so no mirror window remains, while the main or user-check session stays open.
- `tools/WindowsMcpConfigGui`: the config GUI.
- `tests/WindowsMcpCs.Tests`: the test runner with no external packages.
- The user document original is the root `README.ko.md`; `README.md` is the English edition.
- Generated and topic documents go in `GenDocs/`; troubleshooting documents go in `GenDocs/Agent/troubleshooting/`.
- The source for the document list is the [README document list](README.md#document-list); it is not repeated here.
- Documents and projects are registered in `WindowsMcpCs.slnx`.
- Register a new Markdown document in both the README document list and `WindowsMcpCs.slnx`.
  In the solution, put it under the folder matching its real path (for example `/GenDocs/`).
  Only root documents go in `/Solution Items/`.
- The source of tool descriptions and schemas is `src/WindowsMcpCs/Mcp/tool-definitions.json`.
  When changing a tool, rewrite its description with examples so it is usable with no prior knowledge.
- Do not hardcode paths.
  Config path, port, and hash registry location come from arguments or config.

<!-- h:de0169 -->
## Work boundaries

- The server is assumed to run under the restricted Windows account `muse`.
- Never rewrite the real config wholesale.
- Change only the keys you were told to change and preserve every other section and key.
- Never print the auth key value or write it in a document.
- Background execution defaults to not allowed (`false`).
  Do not add a CLI or environment override.
- Replacing and restarting the server is the user's step.
  If the running server locks the exe, report the Release build copy failure separately from compile errors.
- The user pushes.
- The real config is not made read-only for the restricted `muse` account.
  The config GUI runs as `muse` and must save the config, so read-only would block GUI saves.
- The hash registry location is set in `[hash_id] registry_root` in the config.
- Desktop control is released only immediately when the outer call ends, or by `Ctrl+Alt+Shift+Backspace`.
  Do not record mouse movement, button, or wheel input, or general keyboard input, as user activity that releases control or blocks the next acquisition.

<!-- h:0eee40 -->
## Upstream commit procedure

Handle upstream commits one at a time in chronological order, without skipping steps.
Review the upstream diff, then implement the approved behavior here in C#.

1. **Code review and report**: read the commit diff directly and report necessity, overlap or conflict risk with the fork structure, and expected effect.
   Do the security review in this step too.
   Check for malicious code, data exfiltration (network and file transfer), arbitrary execution (shell, process, dynamic code), privilege escalation (auth, ACL, tool exposure changes), and dependency changes (new packages, install scripts, binaries).
2. **Approval**: wait until the user approves after the report.
   Do not attempt a cherry-pick before report and approval.
3. **Apply**: implement only approved commits, one at a time, with the same behavior in this repository.
  Do not cherry-pick.
4. **Tests and compatibility**: for each commit, run the related tests and check that fork features (auth, `Batch`, `Terminal`, binary and bundled file transfer, window capture, console log, config GUI) are not broken.
   If applying or verifying after approval fails, stop there and report.
5. **Record**: record applied or skipped, the reason, and test results in `GenDocs/Agent/upstream-log.ko.md` and the English `upstream-log.md`.

<!-- h:75505e -->
## Port verification

After reflecting an upstream change or changing tools, modes, authorization, or config structure, check the whole [port verification](GenDocs/Agent/port-verification.md) procedure.
Do not judge success from related tests alone.

<!-- h:dc4aa8 -->
## Verification checklist

Pre-commit checks follow the [verification checklist](GenDocs/Agent/verification-checklist.md).
The items live only in that document; do not duplicate them here.

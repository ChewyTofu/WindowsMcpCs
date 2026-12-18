<!-- h:d6635f -->
# Porting Verification

[한국어](port-verification.ko.md)

> This project was built 100% by AI.

> Audience: this document is for agents.

This document is the standard for judging whether this server's structure is broken, even without an agent's memory.
The source of truth for tool semantics is this repository's tool definitions and tests; do not invent modes, conditions, or return fields when implementing something new.
Check everything after incorporating upstream changes, adding tools or modes, or changing the authorization or config structure.
If even one item cannot be checked, do not report it as passing; record the unchecked item and the reason.
The source of truth for tool arguments and calling conventions is the tool descriptions and `inputSchema` from `tools/list`.
This document does not copy those descriptions; it records only the behavior that must not break and the verification procedure.

<!-- h:5976a0 -->
## Invariants

- Every tool call passes through the authorization gate.
  Without `[authorization]`, behavior is legacy; with it, authorization is always on, with no `enabled` key.
- Tools with modes use only `Tool.mode` leaf rules.
  For the same leaf, a child mode overrides its parent mode; otherwise the `extends` chain is inherited.
  If no rule exists anywhere in the inheritance chain, the call is denied.
- The `Default` mode is mandatory and cannot be deleted or renamed.
  The source for the preset composition is the permission model in the [config GUI document](../User/windows-mcp-config-gui.md).
  If the real config differs from the preset, treat it as user intent, preserve it, and do not revert it arbitrarily.
- Actions are only `allow`, `allow+control`, `ask`, `ask+control`, and `deny`.
  `+control` is allowed only for the GUI-control leaves enumerated in the [config GUI document](../User/windows-mcp-config-gui.md).
- `ask` runs only after the Allow button is pressed.
  Closing the approval prompt or hitting the timeout default denies the call.
  While an approval prompt is open, other calls except `ControlStatus` are denied immediately.
  If an approval prompt opens during a delay, the call is rechecked before execution.
- Secret values are redacted in approval argument summaries and console logs.
- An invalid authorization config is fail-closed, denying every call except `ControlStatus`.
  Authorization changes are re-read before the next call, while server, tools, and control changes require a restart.
- `ControlStatus` and `Batch` are always allowed and cannot be configured by rule.
  To turn them off, put them in `[tools] exclude`.
  The server rejects leftover `ControlStatus` and `Batch` rules in the config, so the GUI removes them on load with a warning and does not leave them in the saved file.
- `Batch` runs up to 50 calls in order.
  Each sub-call goes through the same authorization, delay, and desktop-control checks as a separately sent call, and recursive `Batch` is rejected.
  The default is to stop at the first failure (`skipped`, `stopped_at`); continuing requires explicitly setting `stop_on_error=false`.
  A mismatch in an `expect` string, field path, or `{contains, fields}` check is `EXPECT_MISMATCH`.
  `timeout_seconds` bounds the whole batch, including approval waits, delays, and desktop-control waits.
  On expiry, killable work (a `PowerShell` process, a `Terminal.run` session) is actually terminated and confirmed before reporting.
  In-process work that cannot be terminated is stated in `termination` as `killed=false`, `still_running=true`.
  An open approval prompt is not closed by the timeout, and that sub-call is not executed.
  Text results have no default size limit; they are truncated and marked `truncated` only when `max_text_chars_per_call` or `max_total_text_chars` is given.
  Image and audio payloads include the data only when `include_binary_payloads=true` is given.
- Command execution is a single permission.
  `Terminal.open` and `Terminal.run` have no separate rule and follow the `PowerShell` rule.
  Legacy `Terminal.open`/`Terminal.run` rules apply only when there is no `PowerShell` rule, and in the GUI they are merged into the `PowerShell` rule.
  In the safe preset, `Terminal.result`, `Terminal.result`, `Terminal.list`, and `Terminal.list` are `allow`, and `Terminal.close` is `ask`.
- A `Terminal` session keeps `cd` and environment variables into the next call.
  Without an explicit shell, it uses `[terminal] default_shell` (default `cmd`), which can be changed in the GUI Server tab and applies from the next session without a restart.
  Sessions open a one-way mirror window by default, and `visible=false` opens no window.
  Input into the window is not passed to the session, closing the window does not end the session, and `close` ends the session and the mirror window together.
  The interactive real-console mode was removed and `window_mode="interactive"` is an error.
  `run` returns with the output on the completion signal, and `wait` recovers a completion from an offset without re-executing.
  Sends on the same session are serialized, while other sessions and other tools run in parallel during a long `run`.
- `/files` GET follows the `FileSystem.read` permission and PUT follows `FileSystem.write`.
  Overwrite is refused unless explicit, a SHA-256 mismatch fails, and a missing parent folder is not created.
  Bundle transfer covers 1 to 200 files; the source for the calling form is the [README](../../README.md).
  Each file goes through an authorization check, upload manifest paths must not be duplicated, and destination files are replaced only after everything is verified.
- The `Screenshot` window selector arguments `window_hwnd`, `window_title`, `process_name`, `pid`, and `restore_minimized` remain in the schema.
  A minimized window is not silently restored without an explicit request.
  Win32 handles are declared with pointer-sized types, so a handle above 2^31 raises no overflow error.
- Console log sentences are in English, and arguments are `key="value"` pairs separated by ` | `.
  Secret values are redacted.
  Color is on only when stderr is a terminal; `NO_COLOR` or `TERM=dumb` turns it off, and `FORCE_COLOR` forces it on.
  `Batch` and `/files` bundles are shown with a box border, a bundle ID, and step numbers.
- The source for the GUI authorization tab group composition is the [config GUI document](../User/windows-mcp-config-gui.md).
  Command execution is the single `PowerShell / Terminal.open/run` row, there is no `Batch` row, and the `ControlStatus` row is read-only.
- GUI saving preserves unknown sections, keys, and the auth key, backs up the existing file, and then replaces it atomically.
  It does not rewrite the real config wholesale; it changes only the keys it was told to change.
- Background execution defaults to `false`.
  A hidden or detached launch without a console window visible to the user is refused at startup, and allowing it is done only through the config GUI or `[server] allow_background` in the config.
  There is no CLI or environment-variable bypass.
- The `HashId` hash tool is a separate module (`src/HashId`).
  The hash tool's own screen is not put in the GUI.
  Read commands need no permission setting; write commands follow the `FileSystem.write` authorization rule.
- The source for new config defaults is the server settings in the [config GUI document](../User/windows-mcp-config-gui.md).
- Desktop-control ownership goes through the state machine (disabled/unavailable/user/ready/ai/takeover_pending), the consent countdown (10 s by default), physical-input suppression with Ctrl+Alt+Shift+Backspace takeover, the input ledger, and overlay indication.
  The `[control]` settings are enabled/idle_timeout_seconds/consent_countdown_seconds.
  Desktop control is released as soon as the outer call ends, and inside a `Batch` it is not released between steps.

<!-- h:66f9b2 -->
## Tests

Run the test runner and the GUI self-test from the repository root.
If the running server has `windows-mcp-cs.exe` locked, the Release build fails at the copy step.
In that case, report it separately from a compile error; stopping the server and rebuilding is done by the user.

```cmd
dotnet build WindowsMcpCs.slnx -c Release
dotnet run --project tests\WindowsMcpCs.Tests -c Release
dotnet run --project tools\WindowsMcpConfigGui -c Release -- --self-test
```

If upstream changes were incorporated, add the behavior those changes require as a test runner case and verify it.

<!-- h:562508 -->
## Live Checks

Restart the server with the new code, then check.

- Check that `tools/list` contains only the intended tools and not the excluded `Registry` and `Process`.
  Also check that `Batch`, `Terminal`, and `HashId` are in the list.
- Check `Batch` ordered execution, stopping at the first failure, stopping on an `expect` mismatch, and the termination report when the overall timeout expires.
- Check `Terminal` session `cd` and environment-variable persistence, the default shell, the default mirror window and `visible=false` hiding, `run` completion return, `wait` recovery, and `close`.
- Check that the `Screenshot` schema has the window selector arguments.
  Also check occluded-window capture and the minimized-window error.
- Check the control state and idle timeout with `ControlStatus`.
- Check the real config's transport, host, port, auth key presence, exclude list, and active mode, without exposing values.
- Change one authorization rule, check that it applies to the next call without a restart, and restore it.
- Check the `ask` approval prompt and `/files` single and bundle upload/download hash matches.
- Check the console log's English sentences, argument separators, boxes, color, and `NO_COLOR`.
- Check that the config ACL lets the restricted `muse` account read and write the config.
  It is not made read-only because the config GUI must save it as `muse`.

<!-- h:26670f -->
## Adding a Tool or Mode

When adding a new tool or a new mode of an existing tool, update the following together.

- The authorization leaf list and `+control` eligibility
- The GUI tool table, groups, Default preset, and Server tab tool checkboxes
- The tool descriptions and schema (`src/WindowsMcpCs/Mcp/tool-definitions.json`) and the console log description
- The feature introduction (name and one-line purpose) in `README.ko.md` and `README.md`, and the config model in the GUI document
  Tool usage and argument descriptions stay only in `tools/list`.
- The tests and this document

A new tool with no rule is denied by default.
Do not leave it invisible in the GUI, or with the documentation and schema out of agreement.

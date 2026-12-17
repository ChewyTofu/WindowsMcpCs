# Port Verification

[한국어](port-verification.ko.md)

> This project was built 100% by AI.

> Audience: this document is for agents.

This document is the standard for judging, without agent memory, whether this C# replacement is still intact.
It follows the Python fork original exactly; modes, conditions, and return fields are never invented while reimplementing.
Check everything here after reflecting original changes or changing tools, modes, authorization, or config structure.
If any item cannot be checked, do not report success; record the unchecked item and the reason.
The source for tool arguments and calling conventions is the tool description and `inputSchema` from `tools/list`.
This document does not copy those descriptions; it records only behavior that must not break and how to check it.

## Invariants

- Every tool call passes through the authorization gate.
  Without `[authorization]` behavior is legacy; with it, authorization is always on and there is no `enabled` key.
- Modal tools use `Tool.mode` leaf rules only.
  For the same leaf the child mode wins, otherwise the `extends` chain is inherited.
  No rule anywhere means deny.
- `Default` is mandatory and cannot be deleted or renamed.
  A fresh config activates `Development`, extending `Default`.
  `Development` additionally allows every `FileSystem.*` leaf and command execution (`PowerShell`).
  If the real config differs from the preset, treat it as user intent and preserve it.
- Actions are only `allow`, `allow+control`, `ask`, `ask+control`, and `deny`.
  `+control` is allowed only for `Click`, `Type`, `Scroll`, `Move`, `Shortcut`, `MultiSelect`, `MultiEdit`, `App.resize`, and `App.switch`.
- `ask` runs only after Allow is pressed.
  Closing the prompt or the default timeout denies.
  While a prompt is open, other calls except `ControlStatus` are denied immediately.
  If a prompt opens during a delay, recheck before execution.
- Secrets are redacted in approval summaries and console logs.
- An invalid authorization config fails closed for every call except `ControlStatus`.
  Authorization changes reload before the next call; server, tools, and control changes need a restart.
- `ControlStatus` and `Batch` are always allowed and cannot be configured.
  Remove them through `[tools] exclude` instead.
  The server rejects a leftover `ControlStatus` or `Batch` rule in the config, so the GUI drops it on load with a warning and does not write it back on save.
- `Batch` runs up to 50 calls in order.
  Every sub-call goes through the same authorization, delay, and desktop-control checks as a separate call, and recursive `Batch` is rejected.
  The default stops at the first failure (`skipped`, `stopped_at`); continuing requires an explicit `stop_on_error=false`.
  An `expect` string, field-path, or `{contains, fields}` mismatch is `EXPECT_MISMATCH`.
  `timeout_seconds` bounds the whole batch, including approval waits, delays, and desktop-control waits.
  On expiry, killable work (a `PowerShell` process, a `Terminal.send` session) is actually killed and confirmed dead before reporting.
  In-process work that cannot be killed is stated in `termination` as `killed=false`, `still_running=true`.
  An open approval prompt is not closed by the timeout, and that sub-call is not executed.
  Text results have no size cap by default; they are truncated and marked `truncated` only when `max_text_chars_per_call` or `max_total_text_chars` is passed.
  Image/audio payload data is included only when `include_binary_payloads=true` is passed.
- Command execution is one permission.
  `Terminal.start` and `Terminal.send` have no rule of their own and follow the `PowerShell` rule.
  Legacy `Terminal.start`/`Terminal.send` rules apply only when no `PowerShell` rule exists, and the GUI folds them into the `PowerShell` rule.
  In the safe preset, `Terminal.read`, `Terminal.status`, and `Terminal.list` are `allow`, and `Terminal.close` is `ask`.
- A `Terminal` session keeps `cd` and environment variables into later calls.
  Without an explicit shell it uses `[terminal] default_shell` (default `cmd`).
  It is editable in the GUI Server tab and applies from the next session without a restart.
  The `visible=true` mirror window is one-way.
  Typing into it does not reach the session, closing it does not end the session, and `close` ends both.
  `window_mode="interactive"` is the shell's own real console window, so the person can type into the same shell and agent commands, output, and errors appear in both the window and the session buffer.
  Closing an interactive window ends the shell; closing a mirror window only stops watching.
- `/files` GET follows `FileSystem.read` and PUT follows `FileSystem.write`.
  Overwrite is refused unless explicit, SHA-256 mismatch fails, and a missing parent folder is not created.
  Bundle transfer through `POST /files/batch/download` and `POST /files/batch/upload` moves 1 to 200 files as one manifest line followed by the file bytes.
  Authorization is checked per file, upload manifest paths must be unique, and destinations are replaced only after every file is verified.
- `Screenshot` schema keeps `window_hwnd`, `window_title`, `process_name`, `pid`, and `restore_minimized`.
  A minimized window is not silently restored without an explicit request.
  Win32 handles use pointer-sized types, so a handle above 2^31 raises no `overflow error`.
- Console log sentences are in English, with `key="value"` argument pairs separated by ` | `.
  Secret values are redacted.
  Color is on only when stderr is a terminal; `NO_COLOR` or `TERM=dumb` disables it and `FORCE_COLOR` forces it.
  `Batch` and `/files` bundles show a box border with the bundle id and step numbers.
- GUI authorization-tab groups are `GUI control — App` (`App.resize`, `App.switch` only), `GUI control`, `App launch` (`App.launch`, `App.launch_executable`), `Observation`, `Files`, `Binary files`, `Command execution`, `System — Terminal`, `System — Process`, `System — Registry`, `System — Clipboard`, and `System — Other`.
  Command execution is the single `PowerShell / Terminal.start/send` row, there is no `Batch` row, and the `ControlStatus` row is read-only.
- GUI save preserves unknown sections, keys, and the auth key, backs up the existing file, and replaces it atomically.
  Never rewrite the real config wholesale; change only the requested keys.
- Background execution defaults to `false`.
  A hidden or detached launch with no console window visible to the user is refused; allowing it is done only in the config GUI or with `[server] allow_background` in the config.
  There is no CLI or environment override.
- The `HashId` hash tool is a separate module (`src/HashId`) and is not in the GUI.
  Read commands need no permission setting; write commands follow `HashId.<command>` authorization rules.
- Fresh config defaults are `streamable-http`, host `0.0.0.0` without quotes, port 8000, `Registry` and `Process` excluded, and idle timeout 0.1 seconds.
  Desktop control is released as soon as the outer call ends, and inside a `Batch` it is not released between steps.

## Tests

Run the fork core tests from the repository root.
If the venv path differs, find the real Python path and run the same test files.

```cmd
python -m pytest tests/test_authorization.py tests/test_batch.py tests/test_terminal.py tests/test_console_log.py tests/test_files_endpoint.py tests/test_window_capture.py tests/test_config_validation.py tests/test_tool_filter.py tests/test_language.py -q
```

Also run the tests matching the upstream changed files.
For example Registry uses `tests/test_registry.py` and Shortcut uses `tests/test_shortcut_keys.py`.
PowerShell output uses `tests/test_powershell_clixml.py`, and watchdog uses `tests/test_watchdog_backoff.py`.

Build and self-test the GUI from `tools/WindowsMcpConfigGui/` in the WindowsMcpCs repository.

```cmd
dotnet build -c Release
dotnet run -c Release -- --self-test
```

## Live checks

Restart the server on the new code, then check:

- `tools/list` contains only the intended tools, without excluded `Registry` and `Process`.
  Confirm `Batch` and `Terminal` are listed too.
- `Batch` ordering, stop at first failure, `expect` mismatch stop, and the whole-batch timeout termination report.
- `Terminal` session `cd`/environment persistence, default shell, `visible` mirror window, `window_mode="interactive"` real shell window, and `close`.
- `Screenshot` schema contains the window selector arguments.
  Also check occluded-window capture and the minimized-window error.
- `ControlStatus` shows the control state and idle timeout.
- The real config transport, host, port, auth key presence, exclude list, and active mode, without exposing values.
- One authorization rule change applies to the next call without restart, then restore it.
- The `ask` prompt and `/files` single and bundle upload/download hash match.
- Console log English sentences, argument separators, boxes, color, and `NO_COLOR`.
- The config ACL lets the restricted `muse` account read only.
  If not, do not report completion.

## Adding a tool or mode

When upstream adds a tool or a new mode of an existing tool, update together:

- the authorization leaf list and `+control` eligibility
- the GUI tool table, groups, Default preset, and Server tab tool checkboxes
- language JSON descriptions and the console log description (`describe_tool_call`)
- the feature introduction (name and one-line purpose) in `README.ko.md` and `README.md`, and the config model in the GUI document
  Tool usage and argument descriptions stay only in `tools/list`.
- tests and this document

A new tool without a rule is denied by default.
Do not leave it invisible in the GUI or inconsistent between docs and schema.

<!-- h:8ace0b -->
# Troubleshooting

[한국어](windows-mcp.ko.md)

> This project was built 100% by AI.

> Audience: this document is for agents.

This records only confirmed problems, their causes, and workarounds.
Verification procedure is in [Port verification](../port-verification.md).

<!-- h:e63662 -->
## Window capture

When several windows share a title, do not pick the capture target by title alone.
Specify `Screenshot`'s `window_hwnd` and `pid` together.
A minimized window is not silently restored; it errors unless `restore_minimized` is explicit.

Fixed on 2026-12-18: passing `pid` as an integer to `Screenshot` returned `pid must be an integer`, and an integer `window_hwnd` failed the same way.
The cause was a JSON value backed by a C# `int` not answering a `long` conversion, and validation also rejected `window_hwnd` values above the Int32 range.
`window_hwnd` is now read as `IntPtr` and `pid` as `int`, and handles above the Int32 range are accepted.
The running server does not have this fix until it is restarted.

<!-- h:3a08eb -->
## Server does not start

If the port set in the config is already in use, startup is refused with an error of the form `Failed to bind to address http://[::]:<configured port>: address already in use`.
With the default port unchanged, `<configured port>` is 8000.
Two servers cannot share one port.
Stop the existing server, then start again.

A hidden or detached launch with no visible console window is refused as a background run.
The default is `allow_background = false`.
To run in the background, turn on Background run in the config GUI Server tab, save, and restart.

<!-- h:ebe9ce -->
## Server restart and Release build copy failure

While the server is running, `windows-mcp-cs.exe`, `HashId.dll`, and related files are locked, and the Release build fails at the copy step (MSB3026, MSB3027).
That is not a compile error.
Replacing and restarting the server is the user's step.
The agent reports that a restart is needed, with the evidence, and does not restart it on its own.

The restart order is:

1. Press Ctrl+C in the visible console window where the server is running to stop it.
2. Build Release from the repository root.

   ```cmd
   dotnet build WindowsMcpCs.slnx -c Release
   ```

3. Start the server again in a visible terminal.
   If the Release output folder is registered in the `muse` account `Path`, use the short command.

   ```cmd
   windows-mcp-cs serve
   ```

   If it is not registered, run it by repository-root-relative path.

   ```cmd
   src\WindowsMcpCs\bin\Release\net10.0-windows\windows-mcp-cs.exe serve
   ```

4. The agent verifies the new build is running through the connection and a tool call.

<!-- h:2b0bbb -->
## Terminal window focus and command contamination

Confirmed 2026-12-18: opening an interactive session stole the user's keyboard focus, and keys typed at that moment merged into the first command (`lecho`, `34543echo`; reproduced 1 in 10).
The cause is that interactive commands are injected as key events into the real console input queue, shared with the physical keyboard.
Interactive and mirror windows now open without activation so focus stays put.
Before every `send` injection the input queue is flushed and the current prompt line is cleared.
Downside: input the person typed but had not submitted yet is deleted before the agent command runs.
The fix does not apply to a running server until it is restarted.

<!-- h:2a33d4 -->
## Interactive session helper died and send fails

Confirmed 2026-12-18: the interactive session `client-build` showed `alive=true` in the list, but `send` failed with an error that the interactive console helper had exited (exit code 2).
An interactive session is two processes: the shell, and a helper attached to its console that injects key input.
If only the helper dies, the shell window remains but agent commands cannot reach it.
The cause was status reporting only shell survival as `alive`, with no helper state.
A dead-helper interactive session now reports `alive=false`, `helper_alive=false`, and `helper_exit_code`, and the `send` and duplicate-`start` errors name the recovery.
Recovery is to `close` that session and `start` it again under the same name.
Shell state (cwd, environment variables) does not carry into the new session, so set the folder and environment again.
The fix does not apply to a running server until it is restarted; before that, identify the state from the `send` error wording and use the same recovery.

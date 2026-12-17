# Troubleshooting

[한국어](windows-mcp.ko.md)

> This project was built 100% by AI.

> Audience: this document is for agents.

This records only confirmed problems, their causes, and workarounds.
Verification procedure is in [Port verification](../port-verification.md).

## Window capture

When several windows share a title, do not pick the capture target by title alone.
Specify `Screenshot`'s `window_hwnd` and `pid` together.
A minimized window is not silently restored; it errors unless `restore_minimized` is explicit.

Fixed on 2026-12-18: passing `pid` as an integer to `Screenshot` returned `pid must be an integer`, and an integer `window_hwnd` failed the same way.
The cause was a JSON value backed by a C# `int` not answering a `long` conversion, and validation also rejected `window_hwnd` values above the Int32 range.
`window_hwnd` is now read as `IntPtr` and `pid` as `int`, and handles above the Int32 range are accepted.
The running server does not have this fix until it is restarted.

## Server does not start

If port 8000 is already in use, startup is refused with `Failed to bind to address http://[::]:8000: address already in use`.
Two servers cannot share one port.
Stop the existing server, then start again.

A hidden or detached launch with no visible console window is refused as a background run.
The default is `allow_background = false`.
To run in the background, turn on Background run in the config GUI Server tab, save, and restart.

## Release build copy failure

While the server is running, `windows-mcp-cs.exe` is locked and the Release build fails at the copy step (MSB3026).
That is not a compile error.
Stop the server and build again.
Replacing and restarting the server is the user's step.

## Terminal window focus and command contamination

Confirmed 2026-12-18: opening an interactive session stole the user's keyboard focus, and keys typed at that moment merged into the first command (`lecho`, `34543echo`; reproduced 1 in 10).
The cause is that interactive commands are injected as key events into the real console input queue, shared with the physical keyboard.
Interactive and mirror windows now open without activation so focus stays put.
Before every `send` injection the input queue is flushed and the current prompt line is cleared.
Downside: input the person typed but had not submitted yet is deleted before the agent command runs.
The fix does not apply to a running server until it is restarted.

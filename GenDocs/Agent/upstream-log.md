<!-- h:9bf709 -->
# Upstream log

[한국어](upstream-log.ko.md)

> This project was built 100% by AI.

> Audience: this document is for agents.

This records upstream (CursorTouch/Windows-MCP) commits that were reviewed, applied, or skipped.
An upstream change is reviewed as a diff, and the approved behavior is implemented here directly in C#.
The procedure is in [AGENTS.md](../../AGENTS.md).
This document records only whether each commit was applied and why.

<!-- h:76d4a4 -->
## Porting baseline

- The six upstream commits already applied to the Python fork at porting time (2026-12-18) are listed below, and their behavior is included in this repository.
- Later upstream commits have not been reviewed yet.

<!-- h:3f4d0b -->
## Applied

| Upstream commit | Change                            | Status                              |
|-----------------|-----------------------------------|-------------------------------------|
| `10ec341`       | Registry hive path handling fix   | Applied, 166 related tests passed   |
| `8d1ad9e`       | Reject Type blocked by a modal    | Applied, 17 related tests passed    |
| `81f7d27`       | IME composition state notice      | Applied, 32 related tests passed    |
| `b4145f2`       | Shortcut input-block detection    | Applied, 25 related tests passed    |
| `2dd5c05`       | PowerShell CLIXML encoding fix    | Applied, 14 related tests passed    |
| `b4733e6`       | Watchdog retry wait fix           | Applied, 19 related tests passed    |

The test counts above are from when they were applied to the Python fork.
In this repository the same behavior is verified by the full test runner passing.

<!-- h:2f6725 -->
## Not yet applied

None.

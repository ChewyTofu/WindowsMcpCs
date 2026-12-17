# AGENTS.md

[한국어](AGENTS.ko.md)

> This project was built 100% by AI.

> Audience: this document is for agents.

## Common rules

- The top-level work rules are the [work rules](https://github.com/ChewyTofu/muse-local-setup-log/blob/main/GenDocs/work-rules.md).
- Common document rules and common git rules are in [muse-local-setup-log AGENTS.md](https://github.com/ChewyTofu/muse-local-setup-log/blob/main/AGENTS.md).
  The git rules are that document's Git section.
- This repository follows the top-level rules; below are only this repository's own additional rules.
  If an own rule conflicts with a top-level rule, the top-level rule wins.
- Do not copy common rules into this document.
- Before working, actually read muse-local-setup-log's `AGENTS.ko.md`, `GenDocs/work-rules.ko.md`, and this document.

## Structure of this project

- This repository is the C# MCP server providing PC desktop tools and command execution.
  The old Python Windows-MCP repository will be deleted, and this repository replaces it.
  The source of tool semantics is this repository's tool definitions (`src/WindowsMcpCs/Mcp/tool-definitions.json`) and tests.
  Never invent modes, conditions, or return fields while reimplementing; compare against the original.
  For example, Terminal's `name` is the `session_id`, and WaitFor accepts only the five documented conditions.
- `src/WindowsMcpCs`: the MCP server itself.
  It is split by module and folder into `Mcp/` (dispatcher, Batch, tool definitions), `Tools/` (tool implementations), `Authorization/` (config and authorization), `Desktop/` (Win32, screenshot, UIA), and `Files/` (`/files` transfer).
- `src/HashId`: the hash tool module.
  Keep it a separate project so its code does not mix with the server.
  The hash tool itself has no GUI screen, and its write-command authorization rows are not in the GUI tool table, so those rules are changed by editing the config file directly.
- `tools/WindowsMcpConfigGui`: the config GUI.
  Do not put the hash tool in it.
- `tests/WindowsMcpCs.Tests`: the test runner with no external packages.
- The user document original is the root `README.ko.md`; `README.md` is the English edition.
- Generated and topic documents go in `GenDocs/`; troubleshooting documents go in `GenDocs/troubleshooting/`.
- GUI documents are `GenDocs/windows-mcp-config-gui.ko.md` and `windows-mcp-config-gui.md`.
- Port verification procedure is in `GenDocs/port-verification.ko.md` and `port-verification.md`.
- The upstream log is `GenDocs/upstream-log.ko.md` and `upstream-log.md`.
- Confirmed problems and workarounds are in `GenDocs/troubleshooting/windows-mcp.ko.md` and `windows-mcp.md`.
- This repository's pre-commit checks are in `GenDocs/verification-checklist.ko.md` and `verification-checklist.md`.
- Documents and projects are registered in `WindowsMcpCs.slnx`.
- Register a new Markdown document in both the README document list and `WindowsMcpCs.slnx`.
  In the solution, put it under the folder matching its real path (for example `/GenDocs/`).
  Only root documents go in `/Solution Items/`.
- The source of tool descriptions and schemas is `src/WindowsMcpCs/Mcp/tool-definitions.json`.
  When changing a tool, rewrite its description with examples so it is usable with no prior knowledge.
- Do not hardcode paths.
  Config path, port, and hash registry location come from arguments or config.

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
5. **Record**: record applied or skipped, the reason, and test results in `GenDocs/upstream-log.ko.md` and the English `upstream-log.md`.

## Port verification

After reflecting an upstream change or changing tools, modes, authorization, or config structure, check the whole [port verification](GenDocs/port-verification.md) procedure.
Do not judge success from related tests alone.

## Verification checklist

Pre-commit checks follow the [verification checklist](GenDocs/verification-checklist.md).
The items live only in that document; do not duplicate them here.

## Open items

- Whether to make `C:\Users\Muse\.windows-mcp\config.toml` read-only for the restricted `muse` account is still undecided.
  It currently has inherited FullControl, so `muse` can edit the file.
  Before a decision, do not change the ACL arbitrarily and do not report the verification document's read-only item as passing.
- Whether to put `[hash_id] registry_root` in the config is still undecided.
  Before a decision, do not add it to the live config arbitrarily; pass `registry_root` as a call argument.

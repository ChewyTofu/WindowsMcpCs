# AGENTS

[한국어](AGENTS.ko.md)

> Audience: agent-facing document.
> This project was made 100% by AI.

## Common rules

Before working, actually read muse-local-setup-log `AGENTS.ko.md`,
`GenDocs/work-rules.ko.md`, and this document. The common document and
work rules live there.

## This repository

- `src/WindowsMcpCs`: the MCP server. Modules and folders are split into
  `Mcp/` (dispatcher, Batch, tool definitions), `Tools/` (tool
  implementations), `Authorization/` (config and authorization),
  `Desktop/` (Win32, screenshot, UIA), and `Files/` (/files transfer).
- `src/HashId`: the hash tool module. Keep it a separate project so its
  code never mixes with the server, and keep it out of any GUI.
- `tools/WindowsMcpConfigGui`: the config GUI. Keep the hash tool out.
- `tests/WindowsMcpCs.Tests`: test runner with no external packages.
- Tool descriptions and schemas live in
  `src/WindowsMcpCs/Mcp/tool-definitions.json`, taken from the Python
  server's tools/list. When changing a tool, keep its description usable
  with no prior knowledge, examples included.
- Never hardcode paths. Config path, port, and hash registry location
  come from arguments or the config file.
- The existing Python Windows-MCP repository is kept and maintained;
  this repository is its replacement. Switching and restarting the
  server is the user's step.
- The user pushes.
- Tool semantics come from the Python fork's `src/windows_mcp/tools/`.
  Do not invent modes, conditions, or return fields while
  reimplementing; check against the original. (E.g. Terminal `name`
  is the `session_id`; WaitFor has five conditions.)

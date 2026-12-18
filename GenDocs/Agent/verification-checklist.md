<!-- h:05c29e -->
# Verification Checklist

[한국어](verification-checklist.ko.md)

> This project was built 100% by AI.

> Audience: this document is for agents.

This document lists only the checks to run before committing in this repository.
The common checks are in the [muse-local-setup-log verification checklist](https://github.com/ChewyTofu/muse-local-setup-log/blob/main/GenDocs/Agent/verification-checklist.md) and are not copied here.

- [ ] The common verification checklist has been checked.
- [ ] If a feature changed, the feature introduction (name and one-line purpose) in `README.ko.md` and the English README matches the current behavior, and no tool usage or argument descriptions were copied into documents.
- [ ] If the GUI changed, the GUI document and its self-test description match the current behavior.
- [ ] If a tool, mode, authorization, or config structure changed, the whole [port verification](port-verification.md) procedure has been checked.
- [ ] If an upstream commit was applied or skipped, the [upstream log](upstream-log.md) records whether and why.
- [ ] If tool semantics changed, the tool definitions and tests were updated together, with no invented modes, conditions, or return fields.
- [ ] No real config auth key value or other secret is in the documents or the commit.
- [ ] Each new Markdown document is linked from `README.ko.md` and `README.md` and registered in `WindowsMcpCs.slnx` under its real folder.

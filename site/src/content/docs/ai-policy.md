---
title: AI Policy
pageTitle: AI Contribution Policy
description: "How Fuse accepts AI-assisted contributions: human responsibility, Developer Certificate of Origin sign-off, Assisted-by commit trailers, and review gates."
section: Contribute
intro: "Coding agents are both what Fuse is built for and part of how Fuse is built, so AI-assisted contributions are welcome. One rule governs every pull request: a person stands behind every line as if they wrote it themselves."
audienceFor: contributors using AI tools or coding agents to submit code, tests, documentation, or issue reports to Fuse.
audienceAfter: you know the sign-off, disclosure, and verification rules every contribution follows before review.
dateModified: "2026-12-28"
---

## A Person Is Responsible

- A human submits every pull request, has read every changed line, and can explain and adjust it during review.
- Every pull request must pass the repository gates listed in [Contributing](https://github.com/Litenova-Solutions/Fuse/blob/main/CONTRIBUTING.md) (`dotnet build Fuse.slnx -c Release`, `dotnet test`, `dotnet format --verify-no-changes`, and `npm --prefix site run build && npm --prefix site run verify` when touching docs). New tests must run and increase the test count.
- Keep pull requests focused on one change. Split unrelated edits generated along the way.

## Sign-Off (DCO)

The `Signed-off-by:` trailer certifies the [Developer Certificate of Origin](https://github.com/Litenova-Solutions/Fuse/blob/main/DCO.txt) under Apache-2.0. Only a person may sign off (`git commit -s`); never sign off in an agent's name, and verify that generated code does not copy incompatible licenses.

## Disclosure

- Describe which AI tools you used and what they contributed in the pull request description.
- Add an `Assisted-by:` trailer to commits written with AI assistance:

```text
Assisted-by: Claude Code (model-name)
```

## Autonomous Agents

Do not let an unattended agent open issues, pull requests, or review comments without human review first. Maintainers close unreviewed automated submissions without review.

Similarly, Fuse's MCP server (`fuse mcp`) splits its 12 tools cleanly by side effect so hosts can auto-approve the 6 read-only tools (`fuse_check`, `fuse_inspect`, `fuse_refactor_preview`, `fuse_status`, `fuse_judge`, `fuse_plan`) while keeping approval gates on the 6 mutating tools (`fuse_test`, `fuse_build`, `fuse_refactor_apply`, `fuse_session`, `fuse_gate`, `fuse_swarm`).

## Issues and Security Reports

Reproduce bugs yourself and include `fuse --version` plus exact terminal output before opening an issue. Never submit unverified AI-generated security reports; follow [Security](https://github.com/Litenova-Solutions/Fuse/blob/main/SECURITY.md) for verified vulnerabilities.

## Agents Working in This Repository

[AGENTS.md](https://github.com/Litenova-Solutions/Fuse/blob/main/AGENTS.md) documents Fuse's project layout, build/test commands, vocabulary, and architecture rules for contributors and agents alike. Maintainers follow this same policy.

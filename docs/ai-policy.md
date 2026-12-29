---
title: AI Policy
pageTitle: AI Contribution Policy
description: "How Fuse accepts AI-assisted contributions: human responsibility, Developer Certificate of Origin sign-off, Assisted-by commit trailers, and review gates."
section: Contribute
intro: "AI-assisted contributions are welcome in Fuse. One rule governs every pull request: you stand behind every line you submit."
audienceFor: contributors using AI tools or coding agents to submit code, tests, documentation, or issue reports to Fuse.
audienceAfter: you know the sign-off, disclosure, and verification rules every contribution follows before review.
dateModified: "2026-12-28"
---

## Human Responsibility

> [!IMPORTANT]
> A person submits every pull request, reads every changed line, and can explain and change it during review.

- Pass the repository gates in [Contributing](https://github.com/Litenova-Solutions/Fuse/blob/main/CONTRIBUTING.md): `dotnet build Fuse.slnx -c Release`, `dotnet test`, and `dotnet format --verify-no-changes`.
- When you edit docs, also run `npm --prefix site run build && npm --prefix site run verify`.
- Confirm new tests run and increase the test count.
- Keep each pull request focused on one change. Split unrelated edits generated along the way.

## Sign-Off (DCO)

The `Signed-off-by:` trailer certifies the [Developer Certificate of Origin](https://github.com/Litenova-Solutions/Fuse/blob/main/DCO.txt) under Apache-2.0. Only a person may sign off (`git commit -s`).

Never sign off in an agent's name. Verify that generated code does not copy code under incompatible licenses.

## Disclosure

- Name the AI tools you used and what they contributed in the pull request description.
- Add an `Assisted-by:` trailer to commits written with AI assistance:

```text
Assisted-by: Claude Code (model-name)
```

## Autonomous Agents

Do not let an unattended agent open issues, pull requests, or review comments without human review. Maintainers close unreviewed automated submissions without review.

Fuse follows the same boundary in `fuse mcp`. Six read-only tools can run without prompts, while six mutating tools stay behind host approval gates ([Commands](/docs/commands#fuse-mcp)).

## Issues and Security Reports

Reproduce bugs yourself before opening an issue. Include `fuse --version` and exact terminal output.

Never submit unverified AI-generated security reports. Follow [Security](https://github.com/Litenova-Solutions/Fuse/blob/main/SECURITY.md) for verified vulnerabilities.

## Agents Working in This Repository

[AGENTS.md](https://github.com/Litenova-Solutions/Fuse/blob/main/AGENTS.md) lists Fuse's layout, build and test commands, vocabulary, and architecture rules. Contributors, agents, and maintainers follow the same policy.

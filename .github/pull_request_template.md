<!--
SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
SPDX-License-Identifier: MIT
-->

# Pull request

## Summary

Summarize the change and link any related issue (for example, `Closes #123`).

## Motivation

Explain why this change is needed.

## Changes

Group changes by subsystem (CLI, DSL, Driver, Cache/REAPI, MicroVM, PluginHost,
Docs, Tests).

## Edge Cases & Compatibility

Note any breaking changes, platform-specific behavior (Linux/Windows/macOS), or
security considerations.

## Verification

- [ ] `dotnet build Tazel.slnx -c Release` passes with zero warnings.
- [ ] Relevant tests in `Progmasoft.Tazel.Tests` pass.
- [ ] Documentation (`docs/` and `tazel help`) is updated when user-visible
  behavior changes.
- [ ] Formatting, SPDX headers, and `git diff --check` are clean.

Commands and results:

```text

```

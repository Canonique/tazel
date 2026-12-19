---
name: Bug report
about: Report a reproducible problem in Progmasoft Tazel
title: "[Bug] "
---

<!--
SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
SPDX-License-Identifier: MIT
-->

Before filing, check the latest commit on `main` and the
[documentation](https://github.com/Canonique/tazel/tree/main/docs).
Please do not post tokens, private keys, or private build data.
Report security vulnerabilities privately through GitHub's private vulnerability
reporting (the Security tab, "Report a vulnerability") or to `contact@canonique.co`.

## Affected surface

- [ ] CLI, flags, or configuration files (`tazel_options.txt`,
  `tazel_custom.txt`, `tazel_envs.txt`)
- [ ] DSL (`MODULE.csx`, `BUILD.csx`, toolchains, platforms)
- [ ] Build planning, execution, or Cadre Celeste graph
- [ ] Remote cache, remote execution (REAPI v2), or signing/sealing
- [ ] MicroVM sandbox or plugin host
- [ ] Documentation or packaging

## What happened?

Describe the observed behavior and include the exact error code (`error[EXXXX]`)
and message.

## What did you expect?

Describe the expected behavior and the documentation or command contract that
supports it.

## Minimal reproduction

Provide a small `MODULE.csx`, `BUILD.csx`, source file, and the exact `tazel`
command used to reproduce the issue.

## Environment

- Tazel version or commit (`tazel version`):
- OS and architecture:
- .NET SDK version (`dotnet --version`):
- Compiler/toolchain and version (Clang, GCC, MSVC, or Zig):
- Relevant flags or configuration files:

## Additional context

Attach sanitized logs or `tazel log why` / `tazel doctor` output if they help.
State whether the problem reproduces after `tazel clean --expunge`.

---
name: Feature request
about: Propose an improvement to Progmasoft Tazel
title: "[Feature] "
---

<!--
SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
SPDX-License-Identifier: MIT
-->

Read the [documentation](https://github.com/Progmasoft/tazel/tree/main/docs)
before proposing a change so the proposal fits Tazel's CLI, DSL, and
architecture conventions.

## Problem and use case

What build, test, or dependency workflow is difficult today? Include a concrete
example from a real project.

## Proposed behavior

Describe the user-facing CLI command, flag, or `MODULE.csx`/`BUILD.csx` API,
with a short example if useful. Explain how errors should be reported.

## Scope and compatibility

- Which subsystem does this affect (CLI, DSL, Cadre Celeste, remote
  cache/execution, MicroVM, plugins, or docs)?
- Does it change existing command-line flags, project-file syntax, or
  cache/lockfile formats?
- Does it require a new external dependency or platform-specific behavior?

## Alternatives and validation

What workaround exists today? What focused test would verify the proposed
behavior?

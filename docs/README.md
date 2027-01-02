<!-- SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com> -->
<!-- SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co> -->
<!-- SPDX-License-Identifier: CC-BY-4.0 AND 0BSD -->

# Tazel documentation

[Français](README_fr-FR.md)

| Document | What it covers |
| --- | --- |
| [Project files](project-files.md) | `MODULE.csx`, `BUILD.csx` and toolchains, with every setting |
| [Plugins](plugins.md) | making, packing and loading plugins, and their build steps |
| [Packaging](packaging.md) | Canonique.Tazel.Packaging: reading and writing packages, SPDX license expressions |
| [Remote cache](remote-cache.md) | sharing the results of actions between machines through a cache that speaks Bazel's HTTP protocol |
| [Ferme de Compilation](ferme.md) | `tazel ferme`: Tazel's own remote cache server, its settings and its tokens |
| [MicroVM](microvm.md) | the sandbox: what tazel custom runs in, what it needs, and building its image |
| [Commands](commands.md) | the commands of `tazel`, their options, and `tazel_options.txt`, `tazel_custom.txt` and `tazel_envs.txt` |
| [Messages for Programs](messages.md) | what `--message-format=jsonl` and `xml` print, for IDEs and CI systems |
| [Tazel for IDEs](ide.md) | `tazel ide`: the model of a module, compile commands and what project files are compiled with |
| [Architecture](architecture.md) | the projects of the solution and how a build runs |
| [Development](development.md) | building, testing, fuzzing and benchmarking Tazel, and its CI |
| [Reference](reference/index.md) | the C# types of the project files, made with DocFX |

The [README](../README.md) says what Tazel is.

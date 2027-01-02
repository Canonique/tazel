<!-- SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co> -->
<!-- SPDX-License-Identifier: CC-BY-4.0 AND 0BSD -->

# Tazel for IDEs

[Français](ide_fr-FR.md)

An IDE or a language server asks Tazel for three documents. None of these commands builds anything.

| Command | What it gives |
| --- | --- |
| `tazel ide workspace [labels] [-o <file>]` | the targets with their files, commands and places, in one JSON document |
| `tazel ide compdb [labels] [-o <file>]` | `compile_commands.json`, for clangd and other tools that know that format |
| `tazel ide script-options <file> [-o <file>]` | what a `MODULE.csx` or `BUILD.csx` is compiled with |

Labels select targets; without them it is `//...`, for which `workspace` also takes the targets with the tag `manual` and those of
other platforms. `workspace` and `script-options` print their document, or write it to the file of
`-o`, whose directory is made when it is not there. The options of a build, such as `--mode` and `--platform`, hold for
`workspace` and `compdb`.

What happens in a build, such as errors with their place and tests while they run, comes as
[messages](messages.md).

## The Model of a Module

```sh
tazel ide workspace
```

```json
{
  "version": "0.1",
  "tazel": "0.9.0",
  "root": "/home/me/hello",
  "module": { "group": "com.example", "name": "hello", "version": "1.0.0" },
  "configuration": { "mode": "debug", "platform": "linux-amd64", "outputs": ".tazel/out/…" },
  "targets": [
    {
      "label": "//app:hello", "kind": "CC.Executable", "file": "app/BUILD.csx", "line": 2, "column": 15,
      "tags": [], "depends": ["//lib:greet"], "runnable": true, "test": false,
      "sources": ["app/main.c"], "headers": [], "includeDirectories": [".", "lib/include"], "defines": [],
      "compile": [{ "file": "app/main.c", "arguments": ["/usr/bin/clang", "…"] }],
      "toolchain": { "name": "clang on PATH", "c": "/usr/bin/clang", "cpp": "/usr/bin/clang++" },
      "outputs": [".tazel/…/hello"], "executable": ".tazel/…/hello"
    }
  ],
  "watch": ["/home/me/hello/MODULE.csx", "…"]
}
```

- **Paths** are relative to `root`, except those of `watch`, which are full. Commands run in `root`.
- **`line` and `column`** are the place of the target's name, from 1. Where the name is put together in code, the column is the
  beginning of the line.
- **`includeDirectories` and `defines`** are those its compilations get, with what comes from the targets it depends on. Every
  option is in `compile`.
- **`executable`** is the file a debugger starts. It is there after a build of the same configuration;
  `tazel run --print-command` builds it and says how to start it.
- **`incompatible`** says why a target does not build for the platform, and **`error`** why it cannot be planned, for a source that
  is not there yet, for example. Such a target has no files and commands, and the others are not touched by it.
- **`watch`** has the project files and settings that were read, and the places where settings would be read. When one of them
  changes, appears or goes away, ask again. Ask again as well when a directory gets a new `BUILD.csx`, or when a file appears or
  goes away in a package that uses `Glob`.

When a project file itself has an error, there is no document: the command ends with 1, and with `--message-format=jsonl` each
error is a `diagnostic` message with its place.

## Project Files in a Language Server

```sh
tazel ide script-options app/BUILD.csx
```

The document has the `globals` type, whose members a project file sees, the `imports`, which are the namespaces it sees without a
`using`, and the `references`, which are the full paths of the assemblies. A `BUILD.csx` also has those of the plugins of its
module, for which Tazel starts the plugins. `language` is `csharp-script/latest`.

## Versions

`version` belongs to the documents of `workspace` and `script-options`, and not to Tazel. With `0.x` a field can still change or go
away, and the second number goes up then. From `1.0` on, new fields leave the first number alone, and it goes up when a field
goes away or means something else. Skip fields that you do not know. `compile_commands.json` has the format of Clang.

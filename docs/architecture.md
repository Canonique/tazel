<!-- SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com> -->
<!-- SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co> -->
<!-- SPDX-License-Identifier: CC-BY-4.0 AND 0BSD -->

# Architecture

## Projects

| Project | What it is |
| --- | --- |
| `src/Canonique.Tazel.Dsl` | the types project files are written against; scripts reference this assembly alone |
| `src/Canonique.Tazel` | the `tazel` command |
| `src/Canonique.Tazel.Client` | what a user starts as `tazel`, in C11: it hands `build`, `test` and `query` to a running daemon, and starts `tazel-net`, the program of `src/Canonique.Tazel`, for everything else |
| `src/Canonique.Tazel.PluginApi` | the API of plugins and their build steps (NuGet `Canonique.Tazel.PluginApi`) |
| `src/Canonique.Tazel.PluginSdk` | the MSBuild project SDK of plugins and the task that packs them |
| `src/Canonique.Tazel.PluginTemplates` | `dotnet new tazel-plugin` |
| `src/Canonique.Tazel.FermeDeCompilation` | the Ferme de Compilation, Tazel's own remote cache and execution server: the program `tazel-ferme`, which `tazel ferme` starts, so that only it needs ASP.NET Core |
| `src/Canonique.Tazel.Reapi` | the messages, clients and service bases of the Remote Execution API, for Tazel's client and the Ferme, and of the protocol between a Ferme and its workers |
| `src/Canonique.Tazel.Guest` | `tazel-guest`, the first process of the MicroVM's Linux guest |
| `microvm/` | the guest kernel's options and `build.cs`, which builds the guest image |
| `src/Shared` | the reproducible archive writer, compiled into tazel and the SDK task |
| `tests/Canonique.Tazel.Tests` | xUnit tests, with CsCheck for properties and Snapshooter for snapshots |
| `benchmarks/Canonique.Tazel.Benchmarks` | BenchmarkDotNet measurements of the readers |
| `fuzz/Canonique.Tazel.Fuzz` | SharpFuzz targets for libFuzzer |

## Namespaces of tazel

| Namespace | What it does |
| --- | --- |
| `Canonique.Tazel.Cli` | reads the command line into typed commands, selects targets, carries commands out |
| `Canonique.Tazel.Label` | reads labels and package patterns |
| `Canonique.Tazel.Project` | finds the module and its packages, runs the project files, checks targets and what they depend on |
| `Canonique.Tazel.Driver` | chooses toolchains, plans actions, runs them with the action cache, runs tests |
| `Canonique.Tazel.Archive` | writes and unpacks `.tazel.tar.xz` archives and reads `.sha256sums` |
| `Canonique.Tazel.Output` | prints through Spectre.Console |
| `Canonique.Tazel.Dsl.Custom`, `.Lexer`, `.Parser` | `tazel_custom.txt` |
| `Canonique.Tazel.Dsl.Options` | `tazel_options.txt`, with the lexer of `tazel_custom.txt` |
| `Canonique.Tazel.Dsl.Envs` | `tazel_envs.txt` and the values `GetEnvironment.From` reads, with the same lexer |

## A build

1. `CommandLine` reads the arguments into a `BuildCommand`, `TestCommand` or `RunCommand`; nothing later looks at the
   text again.
2. `Workspace` finds the nearest `MODULE.csx`, runs it, unpacks and loads the archives it depends on, and runs every
   `BUILD.csx` of each module at once. A project file declares its targets and toolchains through the static methods of
   the preludes, which record them for the file that is running.
3. `Workspace` checks each target: its settings, what it depends on, visibility, and that no targets depend on each
   other.
4. `Selector` turns the labels into targets, leaving out of patterns what is `manual` or does not build for the
   platform.
5. `ToolchainChooser` picks the toolchain of each family; `Planner` turns each target into actions: one compilation
   per file, then the archive or the link, or one zig command.
6. `Executor` runs the actions as soon as what they read is made, at most `--jobs` at once, skipping each one the
   `ActionCache` finds current. The records it compares against are rows of `.tazel/state.sqlite3`, the module's
   `ActionStore`: one per action, keyed by its ActionId (the SHA-256 of its target's label, its kind and the path of its
   first output), with the digest of every input, discovered header and output. Before it starts, `OutputChecks`
   refuses a graph in which two actions write one file, two outputs differ only in case, or an output lies inside
   another. `OutputLayout` puts the outputs below `.tazel/out/<platform>-<mode>/<configuration fingerprint>/`, and after
   a successful build `ConfigurationAlias` points that platform and mode's `current` link there. Walks below `.tazel/`
   go through `FileTree`, which never follows a link, so they do not see the outputs twice through `current`. A
   compilation carries an `Identity`, the logical path of its object; its ActionId names its private directory
   `.tazel/build/<platform>-<mode>/actions/<id>/` (`out/`, `deps/`, `logs/`), where the executor also keeps the output
   of its last run. Before the action cache, the executor asks `ActionGraph`, the actions as a Cadre Celeste graph
   kept in `.tazel/graph/`: a node per action depends on its key (an input), the actions it reads and the files it
   read and wrote (inputs checked by stamp, then content). A green action is skipped without reading a file; an action
   that was made, or that the action cache found current, is recorded, with the digests of its outputs as its value.
7. `TestRunner` runs the tests that were built, in their runfiles directories, and the reporter prints the summary.
   Their logs and recorded passes live in `testlogs/` of the configuration directory, keyed by `OutputLayout.TestKey`
   of the canonical label.

## The client and the daemon

`tazel` is a small program in C11 (`src/Canonique.Tazel.Client`). It knows three commands by name:
`build`, `test` and `query`. For these it connects to the daemon's Unix socket and sends the words as they were typed, the
working directory, the environment and the size of the terminal. It then prints what comes back and ends with the exit
status of the command. It does not read the words any further: the only parser is `CommandLine`, in C#.

For every other command, and when no daemon runs or the daemon does not take the command, the client starts `tazel-net` in
its own place. That is Tazel itself, the .NET program, in the same directory. Windows has no way to put one program in the place of
another, so there the client starts `tazel-net.exe`, waits for it and ends with its exit status.

What differs between the systems is behind `Tazel.Platform.h`, with `Tazel.Platform.Posix.c` for Linux and macOS and
`Tazel.Platform.Windows.c`. Everything that passes through it is UTF-8; on Windows that file turns it into UTF-16 and back.

The client in C never starts the daemon. `tazel-net` does, in `DaemonStart`, after it found none: whether a command may start one
depends on the user's options, and only C# reads them. A file that one process has open keeps two commands from starting one each.

`DaemonRunRequest` describes the request and `DaemonFrames` the answer. A client and a daemon of different builds do not work
together: both compare the size, the time and the header of `tazel.dll`, and the daemon declines when they differ.

Between commands the daemon keeps two things for each of the modules used last (`WarmGraphs`): the graph of actions, and the
plans of targets (`PlanGraph`). The module itself is loaded for every command. `PlanInputs` writes down all that a plan is made
from, and a plan stays while that text is the same. So whatever a planner begins to read has to be in `PlanInputs` too. A plan with
code of the module or a plugin would keep that whole module in memory, so it is dropped, and so is one that the last eight commands did
not ask for.

### Why the client is written in C

**Why not C#:** a client is a new process for every command, and .NET takes longer to start than a build with nothing to do
takes in the daemon. With 1,000 sources on a laptop, such a build took 335 ms with the client in C# and 237 ms with this one. The
work itself stays in C#, in a process that has already started.

**Why not C++:** the client opens a socket, sends a few strings, copies bytes and starts another program. Nothing in it needs
what C++ adds. It has one buffer that grows, no types with rules to protect, no templates and no exceptions. Without C++ it also
needs no C++ runtime, and the program for Linux is 40 KB with no shared library.

This holds while the client stays small. What needs more than C offers belongs into the daemon.

## The archive of a module

`$group.$module-$version.tazel.tar.xz` holds the files of the module below one directory of that name: sorted, owned
by no one, dated at the epoch, `0644` or `0755`, compressed by Lzma.Net with one thread. Two archives of the same files
are the same bytes. Unpacking refuses links, devices, absolute paths, `..`, more than one top directory, more than
100,000 entries and more than 1 GiB.

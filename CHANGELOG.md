<!-- SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com> -->
<!-- SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co> -->
<!-- SPDX-License-Identifier: MIT -->

# Changelog

## Unreleased

- A line with hundreds of spaces in a `tazel_registries.txt` is an error with its place again. Tazel ended with an unhandled exception.
- **A program that reads the output of `tazel` no longer waits for the daemon.** The command that started the daemon could hand it more than its
  own streams: from Git Bash on Windows, `tazel build | more` ended only with the daemon, and so did a shell with `3>&1` on Linux and macOS.
- **On Windows, Tazel builds C and C++ in any terminal.** Clang found the headers and libraries of Visual Studio only in a developer
  prompt, as Tazel did not hand it the variable that leads to them. The first build after the update compiles everything once there.
- **A library of headers alone builds on macOS.** Tazel made an empty archive of it, which the `ar` of macOS refuses. No system gets such an
  archive any more, and a program that uses the library links one file less.
- **The daemon can compile when a file is saved**, so the result is often there when `tazel build` is typed:
  `tazel settings edit Daemon --properties=CompileOnSave=True --user`. It repeats what the last `build` or `test` built, without output and without
  running tests, with half of the jobs, and not on battery. A command that is typed meanwhile takes over the compilers that run
  for it and does not wait for anything else. It is off unless it is turned on.
- **`tazel prompt` takes the commands of Tazel one after another**, without the word `tazel`, with `;`, `&&`, `||`, the redirections of a shell
  and quotes that are the same on every platform. `:cd`, `:pwd`, `:help` and `:quit` are its own. It has
  lines of several rows, a history and completion with Tab, and reads commands from a pipe too. The editor stays there while a command
  runs: Enter sends beside it what cannot conflict, and Alt+Enter sends what is to wait.
- **`tazel test` ends with 3 when everything was built and a test failed**, as Bazel does, and with 1 when something was not built. Both were 1.
  `tazel coverage` does the same.
- **Programs hear of tests while they run:** `test-plan` has their number, `test-started` comes when one begins, and `test` when it ends, not
  after all of them. `test` has the JUnit XML files that the framework wrote, with the cases.
- **`tazel ide workspace` gives an IDE the model of a module in one JSON document:** its targets with the place of their declaration, files,
  include directories, defines, compile commands, toolchain and the files they make, and what to watch. It builds nothing, and a target
  that cannot be planned does not spoil the rest. `tazel ide script-options <file>` says what a project file is compiled with, for a language
  server. Both documents have a version of their own, `0.1` for now. See `docs/ide.md`.
- `tazel ide compdb -o <file>` makes the directory of the file. It was an error when it was not there.
- **`#load` and `#r` in a project file are an error.** With a full path they worked, and a change of the other file went unseen: Tazel
  kept the result of the old one. Write the code in the project file, or make a plugin of it.
- **Programs get each problem of a compiler, assembler or linker with its place:** a `diagnostic` message with the file, line, column, severity,
  the tool's own code and the target, for GCC, Clang, Zig, MSVC, GNU as, GNU ld, LLD and mold. Errors in project files give one for each
  place. The whole text comes as before. `action` and `action-failed` name their target, and with several platforms `test-output` has the same
  label as `test`.
- **`ShardCount` and `--test-filter` work with Catch3.** Tests get `BAZEL_TEST=1`, without which Catch3 ignores both, so every shard ran all
  cases. They get `XML_OUTPUT_FILE` too, where GoogleTest and Catch3 write their cases.
- **`tazel run --print-command` builds a program and says how to start it, without starting it:** its file, arguments, directory and the
  variables it gets besides those of Tazel. An IDE can start it in its debugger or its own console.
- **The messages of `--message-format=jsonl` and `xml` have a version.** `jsonl` begins with `{"kind":"start","protocol":1,"tazel":"…"}`, and `<tazel>`
  has the same as attributes. `docs/messages.md` lists every kind with its fields and says what may change. A JSON document that a command
  prints is an `output` message with `"format":"json"`.
- `--test-output=streamed` with `--message-format=script-friendly-stdio` prints the lines of the tests. It crashed.
- **`--since <commit>` takes only the targets that a change can affect**, for `build`, `test`, `coverage` and `query`:
  `tazel test //... --since main`. It follows includes without compiling, and takes more when it cannot tell.
- **On Windows, too, `tazel` is a small program in C** that hands `build`, `test` and `query` to a running daemon without starting .NET.
  The .NET program is `tazel-net.exe` beside it. Output goes to the console as UTF-16, whatever its code page is.
- **The Ferme names the blobs of an action that it lacks**, as the Remote Execution API asks for, so a client such as Bazel uploads them again
  instead of failing the build. Tazel does so too, once, with any executor that names them; the action ran on this machine before.
- A module or plugin that could come from the Tazel Portal alone is an error that says that the portal is not open yet, and what to use
  instead. It was a network error, and Tazel asks the portal nothing now.
- **A `BUILD.csx` reads build settings of every module it may name, whichever loads first.** It failed when a dependency read a setting
  of its own dependency, and `tazel fetch` with targets failed for a setting of any dependency. A module of a registry whose setting is
  read is fetched for that.
- **A `BUILD.csx` reads build settings of other packages whichever file runs first.** It failed with `E0500` when the other package had
  not run yet, which changed from run to run. Packages that read settings of each other are an error that names both.
- **`PublicKey` and `DecryptionKey` of a remote cache take several keys**, so a key can be replaced without losing what the last one
  signed or sealed. One key is written as before. A sealed result names the pair it is for, and those of an older Tazel are not taken.
- **`tazel push` puts a module into a registry that is a directory.** It checks what `MODULE.csx` says, the lockfile and that
  every file is committed, builds and tests the unpacked archive in release, and writes the archive, a CycloneDX SBOM and the
  manifest. `--dry-run`, `--noverify` and `--allow-dirty` are its options.
- **`tazel yank` takes a version of a module back.** Nobody chooses it any more who does not have it in `LOCK.sqlite3`, and
  those who do are warned with the reason when Tazel reads the registry. `--undo` takes the mark away.
- `tazel update` leaves a yanked version when another one fits. It stayed with the one of `LOCK.sqlite3` before.
- `Module.Define` takes `LicenseFile`, `Homepage` and `GitRepository`. A `License` that is not on the SPDX License List no longer
  stops a module from loading; `tazel push` warns when there is no `LicenseFile`.
- `tazel package` refuses compiled files, and files that Git has in no commit: `--allow-dirty` was taken and did nothing.
- **Registry authentication (`tazel login --registry` / `tazel logout --registry`) and priority-based default registry.**
  - Tokens are stored in the OS keyring (Linux libsecret / `secret-tool`, macOS Keychain `Security.framework`, Windows Credential Manager) keyed by registry name and canonical mirror set so address changes never reuse old tokens.
  - `TAZEL_REGISTRY_<NAME>_TOKEN` always takes precedence over the keyring; headless environments without a keyring refuse to write plaintext files and name the environment variable instead; directory registries report that no token is needed; credential keys in `tazel_registries.txt` are rejected.
  - Default `--registry` selects the enabled registry with the highest `Priority > 0` (never `Priority=0` or `Enabled=False`).
  - When the keyring does not answer, a registry that says 404 stops the command: it may have the module, and the next registry could have another one of that name.
- **`tazel_settings.txt`, `ferme_settings.txt`, `tazel settings`, and `tazel ferme settings`.**
  - Introduces INI-based `tazel_settings.txt` replacing `tazel_options.txt` and `tazel_envs.txt`, with `[Sandbox]`, `[Compilation]`, `[Compilation.LocalResources]`, `[Customize]`, and user-only `[DotNET]`, `[Daemon]`, `[Trash]`, and `[SetShellOutputs*]` sections plus `[SetEnvironment]` (Tazel script values for `GetEnvironment.From(...)`, not OS/shell environment variables).
  - Pre-reads `[DotNET]` from `$TAZEL_HOME/User/tazel_settings.txt` in the native C11 client (`Tazel.Client.c`) before CLR startup so `GCHeapHardLimit` and GC/ThreadPool limits apply cleanly.
  - Introduces unified `ferme_settings.txt` (`[Ferme]`, `[Ferme.TLS]`, `[Ferme.Anonymous]`, `[Ferme.Storage]`, `[Worker]`, `[Worker.MicroVM]`, `[Worker.Storage]`, `[Worker.Properties]`) with repeated `Listen=` and combined serve+internal-worker mode, which stops and says why when its worker cannot run.
  - Adds `tazel settings` and `tazel ferme settings` `validate|what-is|get|edit|delete` commands (keeping legacy `tazel options`/`tazel envs` readable until 1.0.0).
  - `tazel git add` stages `tazel_settings.txt` too.
  - No other file takes the place of either. `tazel ferme --options-file` does nothing but warn, and is removed in 1.0.0.
  - `;` begins a comment at the start of a line, and after a value belongs to it; `#` begins one after a value too.
  - `[Customize]` says how Tazel prints when the command line does not: `Color`, `Progress` and `Quiet` as the options of those names,
    and `Verbose` as that of `tazel version`.
  - An old file and a new one count in one order: a project's `tazel_options.txt` or `tazel_envs.txt`
    wins over the user's `tazel_settings.txt`.
  - A size without a suffix is in bytes, as `TAZEL_DAEMON_MAX_HEAP` was. `trash-max-size` was in MiB: `10240` becomes `MaxSize=10240M`,
    and less than `1M` is refused.
- **The daemon answers its own user only.** It refuses a command from a process of another user, and its directory is open to its
  user only, on Windows too.
- **`tazel mod`, `tazel plugin`, and simplified `.tazelignore` / `tazel ignore`.**
  - `tazel modules` is renamed to `tazel mod` and `tazel plugins` is renamed to `tazel plugin`; the old names keep working with a deprecation warning until Tazel 1.0.0.
  - `.tazelignore` drops `include:`, `import:`, and `pragma:` directives (and `$TAZEL_HOME/Include/Ignore/`), failing with a clear diagnostic when present; gitignore rules plus `regex:` and `!regex:` stay.
  - `tazel ignore` verbs are aligned to `validate [<file>]`, `why <path>`, `new --from=<path>`, `add <pattern>`, and `delete <pattern>` (`create-from` and `del` warn until Tazel 1.0.0).
- **Unified registry protocol (`Canonique.Tazel.Portal.RegistryProtocol`).** Replaces the separate `ModulesProtocol` and
  `PluginsProtocol` NuGet packages with a single contract targeting `https://registry.tazel.net` and
  the schemas `https://schemas.tazel.net/registry/2026/12/index.json` and `manifest.json` beside it, which `schemas/` holds. Every `index.json` and `manifest.json` now carries `"kind": "module" | "plugin"`,
  manifests support both `license` and `licenseFile` under the SPDX recommendation policy, and HTTP redirects are disabled
  on registry clients so bearer tokens are never forwarded across origins.
- **`tazel_registries.txt` now uses `Canonique.Tazel.INI`, `portal-registry`, `Mirror`/`MirrorList`, `Doc`, case-sensitive `True`/`False`, and `tazel registries`.**
  - `[portal-registry]` (`https://registry.tazel.net`) replaces `[portal-modules]`.
  - `Mirror=` (single address) or `MirrorList=` (local FIFO mirror list file with `#`/`;` start-of-line comments) replaces `URI=`.
  - Optional `Doc=` describes a registry; `Enabled=` takes case-sensitive `True` or `False`; `Priority=0` keeps a registry from being asked unless a module names it; `Groups=com.example.*` claims exclusive group ownership.
  - Cache and keyring keys hash the normalized registry name with the canonical sorted mirror set SHA-256.
  - `LOCK.sqlite3` schema v3 omits `tazel_version` from `meta` (avoiding noisy diffs across Tazel patch versions) and adds a `plugins` table.
  - New CLI commands: `tazel registries validate|what-is|new|edit|rename|delete` and `tazel registries mirrorlist validate|new` (`--user` supported).
  - `tazel+https://`, `tazel+ssh://`, and `tazel://` remain refused.
- **A module registry can be a directory:** `Mirror=file:///home/user/registry`, or `Mirror=../registry` from the directory of the file. It
  is read where it is, so it works without a network and with `--offline`.
- **A registry has another layout,** the same behind HTTPS and in a directory: `<group>/<name>/index.json` lists the versions, and
  `versions/<version>/manifest.json` names the files of one with their SHA-256. Tazel no longer reads
  `<group>/<name>/<group>.<name>-manifest.json` and the `.sha256sums` files.
- **`vendor/` has that layout too.** Run `tazel vendor` again and remove the archives that lie in it directly; Tazel does not look at
  them any more.
- **`--offline` and `--frozen` keep to it.** `build`, `run`, `test`, `coverage` and `dist` took them and asked registries all the same,
  and `tazel fetch --offline` said that all was well without looking. Nothing goes over a network now, the remote cache and the
  executor are left out, and what is missing is named. `--frozen` in CI with a remote cache becomes `--locked`.
- **The daemon starts by itself.** The first `build`, `test` or `query` starts it and says so once. On a laptop a build with nothing
  to do took 18 ms instead of 494, and the one that started the daemon 708. It is not started in CI, and
  `tazel options update start-daemon false --user --create` turns that off. With it:
  - A command in another module, or a `query`, no longer waits for the one the daemon runs; it runs by itself.
  - `sudo tazel` and `nice tazel` do not use the daemon, which has another user or priority.
  - `--io-priority` no longer holds for the commands after it in the daemon.
  - The same version of Tazel installed again gets a new daemon. The old one declined every command until it was idle for three hours.

## 0.8.8 - 2027-01-02

- **A file that is saved while it is compiled is compiled again by the next build.** Tazel recorded the new text with the object of the old one,
  so the edit was missing from the program until the next change of the file, and a remote cache could get that object too. This
  holds for headers and for every other action as well, and the build says which file it was.
  Run `tazel build --recompile` once if you think that a module is affected: it replaces what an older Tazel recorded.
- **On Windows, `tazel` ends when the daemon has died during a command.** Now and then it waited for ever, as Windows does not always end
  a read on a Unix socket when the other side closes it. The daemon notices in the same way that a client has gone.

## 0.8.7 - 2027-01-01

- **Security: `tazel ferme token revoke` stops a worker that is connected.** It went on getting leases and bringing results for as long
  as its connection lasted.
- **Security: Tazel follows no redirect of an HTTP remote cache.** With a client certificate, a proxy or `--remote-max-connections` it did,
  and took the headers of `--remote-header` and the certificate to the other host.
- **A compiler, archiver or linker that changed in place builds again.** After an update of Clang or GCC by the system, Tazel took the
  results of the one before, and a program could link objects of two compilers. The first build with 0.8.7 compiles everything once,
  and entries of a remote cache are made anew.
- The daemon goes on after an error of one connection. On Windows it could end when a thread of it did.

## 0.8.6 - 2026-12-28

- **Security: an archive of a module has to be the one `LOCK.sqlite3` names.** Tazel wrote its SHA-256 into the lock and compared a
  download only with the `.sha256sums` of the same registry, or of `vendor/`, so a version that was replaced after it had been locked
  was built without a word. It is an error now that names both digests. `tazel vendor` replaces an archive that is not the locked one.
- A module that is unpacked already is no longer downloaded by every command.
- **A changed comment compiles nothing.** Tazel looks at the code of the module's C, C++ and Objective-C files and no longer at their
  bytes, so an edited comment in a header leaves the files that include it alone, and so does one added at its end. A comment that
  moves code to another line or column still counts, because `__LINE__`, assertions and debug information say where code is. With
  coverage every edit compiles as before. A file that compilers might read in two ways is compared by its bytes.
- **Debug information of Clang no longer holds a digest of each source,** so that an edited comment compiles nothing in the mode
  `debug` either. A debugger such as LLDB then cannot tell that a source is not the one of the program; all else in it is the same.
  `source-digests: true;` in `tazel_options.txt`, or `--source-digests`, has the digests back. Tazel tries once whether a Clang can
  leave them out, and changes nothing where it cannot.
- **Programs and shared libraries on Linux are linked with LLD where it is installed,** so their bytes differ from before. Linking
  takes a fraction of the time. Tazel tries it once with each GCC or Clang and the linker options given, and leaves the linker to
  the compiler as before when that fails, for link-time optimization, with linker or version scripts, with archives that the build
  does not make, for a toolchain of an archive or with a system root, and for another platform than this machine's.
  `--linker-options=-fuse-ld=bfd`, or the same in `LinkerOptions`, takes GNU ld again.

## 0.8.5 - 2026-12-27

- A build, a test run or `tazel dist` that Ctrl+C stops says that it was stopped and ends with 130, as every other stopped command
  does. It said "0 actions failed" and ended with 1.
- The daemon keeps the plans of targets between commands. A target is planned again when something its plan is made from changed: its
  settings, the files its patterns match, its dependencies, the environment, or the compiler that is found on `PATH`. Plans that run
  code of the module or of a plugin are made for every command, as before.
- Checking the files of a module with many sources takes the daemon and a single command less time: a header that a thousand
  compilations read is asked for once.
- On macOS, the client `tazel` is built for macOS 14 and later, as .NET 10 is. That of 0.8.4 was built for macOS 15.

## 0.8.4 - 2026-12-27

- The .NET daemon runs `build`, `test` and `query`. Until now it started and answered `tazel log daemon`, but ran no command,
  and `TAZEL_DAEMON` did nothing. With 1,000 sources, a build with nothing to do takes about a tenth of the time it took with
  0.8.3. The output and the exit status are the same, Ctrl+C cancels the command in the daemon, and it sees the environment
  and directory of its client. `tazel dotnet daemon start` starts it, and so does every such command with `TAZEL_DAEMON=start`.
- The daemon keeps the graph of the modules it built last in memory; before, every command read it from the disk again. With and without
  the daemon, a build in which nothing changed no longer writes the graph. The daemon also knows that nothing changed without
  comparing the graph with its file, which took a tenth of the time of such a build with 1,000 sources.
- After a build, only the parts of the graph that changed are written to its file. One edited source used to write every node
  again. Once a day the graph is written whole, without what nothing has asked for in 30 days.
- A command reaches the daemon sooner. The client sent its request as JSON, and setting that up took it longer than all else
  before the command began.
- On Linux and macOS `tazel` is now a small program in C that hands `build`, `test` and `query` to a running daemon without
  starting .NET first. For everything else it starts Tazel itself, `tazel-net` in the same directory.
- The third Ctrl+C ends `tazel` at once. Before, it waited for good when the daemon, or a tool, did not answer the first.
- Looking for `tazel_options.txt` and the other configuration files is much cheaper: a place without one no longer costs an
  exception, of which every command had dozens.
- A pipe on the output of `tazel dotnet daemon start` ends with that command, no longer with the daemon, and Ctrl+C in the
  terminal that started the daemon does not end it.
- `tazel ferme worker` runs the actions of a Ferme de Compilation on another machine, and `execution: true` lets
  `tazel ferme serve` give them to its workers. Every action runs in a MicroVM of its own, without a network. Tokens have
  two more scopes: `execute` to have actions run, and `worker` to run them.
- Actions whose compiler comes from a `Toolchain.Archive` run remotely, on a Ferme de Compilation or another REAPI
  executor. The archive goes with them as inputs, so its paths on this machine are not sent. Only actions that brought
  their own program did before, and so no compilation. A worker lays an archive out once and gives it to every action
  read-only; its `max-size` counts it. Small files come to a worker in batches.
- The dependency file of a remote run no longer names headers of the server's machine, such as its `/usr/include`. A build
  stopped when this machine did not have them.
- A toolchain archive may have hard links, as those of installed GCCs do; each becomes a copy of the file it names.
- Several Tazels may fetch the MicroVM's files at the same time; one used to fail.
- A call to a REAPI server that is cancelled, as Ctrl+C does, ends as a cancellation and no longer as a failed call.

## 0.8.3 - 2026-12-24

- `tazel ferme serve` offers zstd: blobs too large for a batch travel compressed (`compressed-blobs/zstd/`) between it and
  a client that asks for that, as Tazel does unless `--noremote-cache-compression` is given.
- An upload to a REAPI server that answers before it has everything, as servers do that hold the blob already, no longer
  fails with "ByteStream.Write: Ok", and no longer waits for good on a connection the server has reset. The answer counts.
- A module with plugins has its build settings. One declared in a `BUILD.csx` was lost on the way from
  `tazel-plugin-host`: the command line could not set it, and another package could not read it.
- A toolchain archive with a symbolic link that leads outside it through another of its links is refused: its target was
  checked as text, where a `..` after a link starts somewhere else on disk. So are links that go round in a loop and a
  link without a target, which stopped Tazel with an unhandled exception.
- On Windows, a link of a toolchain archive to a directory through a link that comes later in the archive leads there,
  and so does a link whose target is written with `/`.
- A REAPI server that sends a blob zstd-compressed can no longer make Tazel set aside up to 128 MiB to decompress a
  small one: a compressed blob that asks for more than 8 MiB, and more than its size rounded up to a power of two, is
  refused.

## 0.8.2 - 2026-12-23

- An action that read a file before another action of the same build wrote it, such as a program that includes a step's
  header without depending on the step, is run again by the next build. The build graph took it for current from then on.
  The first build of a module with this version starts a new graph, and says so, so that a program that is stale already is
  made again.
- `tazel dist --allow-partial` goes on with the other targets after one failed, as it says.
- A build no longer waits forever for an `s3://` cache that does not answer: a call ends after 5 minutes, or after
  `--remote-timeout`, which stopped Tazel with an unhandled exception. The build then goes on without the cache.
- A toolchain archive with a link to a directory unpacks on Windows, where Tazel stopped with an unhandled exception.
- A list of trusted plugins that cannot be written is an error that names the file, instead of an unhandled exception.
- A module with plugins can declare toolchains, platforms in `TargetConstraints`, and platforms, CPUs and constraints of
  its own. Its build stopped at a value that `tazel-plugin-host` could not send, or said that the platform is not declared.
- A name of `tazel_envs.txt` that ends its file without a value is error E0405, a name without its value, instead of E0404,
  something that is not a value.
- A target can depend through `OnPlatform` or `Exec` on one whose `TargetConstraints` leave out the platform of the
  command, such as firmware for a board. Its build was refused because the dependency did not build for that platform.
- `tazel cquery` and `tazel aquery` give such a dependency the platform and mode it is built for, instead of those of the
  command.

## 0.8.1 - 2026-12-23

- Resolving dependencies without the Z3 library on the system is an error that says which package to install, instead of an
  unhandled exception.
- Z3 is found where only its full version is in the file name, such as `libz3.so.4.16` on Fedora or `libz3.so.5.4` on Alpine.
- The Linux, macOS and `win-arm64` archives no longer contain the `libz3.dll` of Windows x64, 16 MB that nothing there
  could load.
- `tazel ferme serve` on macOS says that the file at the path of its socket is no socket, as on Linux, instead of only
  "Socket operation on non-socket".
- `tazel ferme serve` no longer deletes a file at the path of its socket that another program has locked.

## 0.8.0 - 2026-12-23

- `tazel ferme serve`: the Ferme de Compilation, Tazel's own remote cache server over the Remote Execution API, with TLS,
  tokens (`tazel ferme token create|list|revoke`), a size limit and the settings file `ferme_options.txt`. It runs in a
  program of its own, `tazel-ferme`, which needs the ASP.NET Core runtime; Tazel does not.
- `tazel log what-ran` lists the actions of the last build besides the test runs, and says how long each action and test
  waited for a job, for its `Resources` or for the machine's load; an action whose outputs came from the remote cache is
  `CACHED`. `tazel log what-failed` lists the actions that failed, not those another failure stopped. The trace of a build
  keeps all this and when the build started.
- `tazel clean` in a module that was never built no longer ends with an unhandled exception.
- A toolchain store whose marker does not name the top directory of its own archive is not used: the archive is fetched and
  checked against its SHA-256 again.
- **Breaking:** Tazel's namespaces, assemblies and NuGet packages are named `Canonique.Tazel.*` instead of
  `Progmasoft.Tazel.*`. The packages continue the version sequence. Project files with the old name keep working through
  0.8.x and 0.9.x with a warning, and `tazel limited-time C#` rewrites them; the old name is removed in 1.0.0. A plugin
  has to be built again with `Canonique.Tazel.PluginSdk`, and one that was not is refused with a message that says so.
- **Breaking:** a plugin runs only after you trust it: `tazel plugins trust <archive>`, with `--allow-programs` when its
  steps start programs. Trust holds for that exact file, by its SHA-256; `untrust` and `trusted` undo and list it. Plugins
  no longer run inside Tazel but in `tazel-plugin-host`, a process of its own. That process is not a sandbox: outside the
  MicroVM a plugin still has your permissions.
- **Breaking:** `portalModules = PortalModules.Define(...)` in MODULE.csx is `moduleArchive = ModuleArchive.Define(...)`;
  `tazel limited-time C#` rewrites it.
- Security: unpacking a toolchain or a module refuses links and Windows drive letters that lead out of its directory, and
  counts the bytes it really writes against the limits. A `tazel-toolchain:` reference written by hand is checked like
  one of `Toolchain.Archive`.
- Security: the shell of `s(...)` starts by its full path (`/bin/sh`, `%SystemRoot%\System32\cmd.exe`), so a `sh` or
  `cmd.exe` earlier in `PATH` is not run instead.
- Security: an HTTP remote cache's redirects are not followed, so its token and headers go to no other server, and what a
  remote cache may send is limited in size.
- The MicroVM is given its whole minute to start, and is stopped when it does not become ready; output of a command in it
  no longer breaks the connection when two streams write at once.
- `tazel dist` builds release archives (`.tar.xz`, `.zip` for Windows) with their `.sha256sums` and CycloneDX 1.6 SBOMs,
  for the targets and platforms given or those of `Release.Define` in MODULE.csx; `--check-reproducible` packs twice and
  compares, `--sign` signs.
- `--platform` and `--mode` take lists (`--platform=linux-amd64,windows-x64 --mode=debug,release`), and one command builds
  every combination. In `Depends`, `Exec("//tools:gen")` builds a target for this machine and
  `OnPlatform("//firmware:image", "board")` for another platform. A test that cannot run here is reported as built, not
  tested.
- Build settings: `Setting.Bool`, `String`, `Int` and `List` declare a setting in BUILD.csx, `Build.Get` reads it, and
  `--//pkg:name=value` sets it on the command line.
- Toolchains by download: `Toolchain.Archive(url, sha256)`, and `Toolchain.Fetch(ToolchainKind.Zig, version)`, whose
  archive is pinned in `LOCK.sqlite3`. `tazel toolchain fetch` gets them all, so that builds need no network for them.
- Large blobs travel zstd-compressed to and from a REAPI server that offers it; `--noremote-cache-compression` turns it
  off.
- `tazel exec '<line>'` and `tazel exec -- <args>` run one command as `s(...)` would, in the MicroVM when it is on.
- `tazel doc [<subject>]` prints this documentation as Markdown, without a network.
- `--message-language` and `message-language` in `tazel_options.txt` choose the language of the headings of messages;
  the default is the system's.
- `tazel login`, `tazel logout` and `tazel plugins push|yank|unyank`, for Tazel Portal, which is not open yet. In CI the
  token comes from `TAZEL_PAT_KEY`. The NuGet packages `Canonique.Tazel.Portal.ModulesProtocol` and `PluginsProtocol` are
  its clients for .NET.
- `--working-set <path>[,...]` (or `auto`) and `--working-set-strict`, also as `working-set` and `working-set-strict` in
  `tazel_options.txt`, for Focus Celeste. They are read and checked, and change nothing until the daemon keeps the graph
  in memory between commands.
- `--cpu-load-scheduling` and `--memory-load-scheduling`: local actions start by the machine's measured load, under
  the `CPU` and `Memory` of `--local-resources` (Linux and Windows).
- `--io-priority normal|low|idle` for the disk work of Tazel and of what it starts (Linux `ioprio_set`, macOS
  `setiopolicy_np`, Windows priority class).
- `--remote-retries`, `--[no]remote-local-fallback`, `--remote-default-exec-properties`, `--remote-max-connections`,
  `--remote-proxy` (`http://` or `unix:/path`) and `--remote-print-execution-messages`.
- Remote caches in S3 (`s3://<bucket>/<prefix>`, with `Region` and `Endpoint` for S3-compatible stores, credentials from
  the AWS chain) and in Redis (`redis://`, `rediss://`, with `TimeToLive` and `MaxBlobSize`), spoken directly through
  AWSSDK.S3 and StackExchange.Redis. `tazel license` now lists Google.Protobuf, Grpc.Net.Client and the two new
  libraries, and gives Lzma.Net's license (0BSD) and project correctly.
- `--remote-instance-name`, `--remote-header`, `--remote-cache-header`, `--remote-exec-header`, `--remote-timeout`,
  `--[no]remote-accept-cached` and `--[no]remote-upload-local-results` over MODULE.csx's remotes; the last two never turn on
  what MODULE.csx turns off.
- A test's `Resources = new() { Cpus = 2, Memory = 512L.Mebibytes(), Custom = new() { ["GPU"] = 1 } }` takes that much
  from the pool of `--local-resources` while it runs; one that needs more than a whole limit is an error before the build.
- `--local-resources Name=Value[,...]` and `local-resources` in `tazel_options.txt`: `CPU`, `Memory` and declared
  resources, with `host-cpus`, `host-cores` and `host-ram` read from the cgroup quota or Job Object limit. No more than
  `CPU` local actions run at once; `tazel dump --executor` shows the limits and where each came from.
- `tazel machine-readable cli [--format proto|json] [--output <file>]` describes every command, option and value for
  tools, as the message `tazel.cli.v1.Cli` of `cli.proto`, shipped in the source tree.
- `--nouser-options`, `--noproject-options` and `--nooptions` leave the user's, the other or every layer of
  `tazel_options.txt` unread, for any command.
- Renamed options, after Bazel's spelling of negations (`--no<name>`): `--no-cache` is `--nocache`, `--no-remote` is
  `--noremote`, `--no-feature <name>` is `--nofeature <name>`, and `--remote-download` is `--remote-download-outputs`.
  The old names keep working through 0.8.x and 0.9.x with a warning, and are removed in 1.0.0.
- New options for `test` and `coverage`: `--test-arg`, `--test-env`, `--test-filter` (given to each test as
  `TESTBRIDGE_TEST_ONLY`), `--test-timeout` (one limit, or four by size) and `--local-test-jobs`. They are part of a
  test's cache key, so a test passed with other options runs again.
- `--runs-per-test <n>` runs each test n times; a test whose runs disagree is reported flaky and fails.
  `--flaky-test-attempts <n>` sets how many attempts each test gets, as Bazel's `--flaky_test_attempts`.
- `--test-output summary|errors|all|streamed`, `--test-summary short|terse|detailed|none`,
  `--test-keep-going`/`--notest-keep-going` and `--cache-test-results auto|yes|no`/`--nocache-test-results` for `test`
  and `coverage`.
- `--test-failed-first` and `--test-only-failed` choose and order tests by whether their last run failed;
  `--test-tag-filters` and `--test-size-filters` choose them by tag and size, as Bazel's options of those names.
- Test results move into `.tazel/state.sqlite3` (schema 2, table `tests`): the recorded passes, which were files in
  `testlogs/.passed/`, and whether each test's last run failed. The index of an earlier Tazel is replaced once, so every
  action and test runs once after the upgrade; `tazel cache repair` deletes the old `testlogs/.passed/` files.

## 0.7.0 - 2026-12-07

- Remote execution and remote caches over the Remote Execution API v2. A `Remote.From` address with `grpcs://`
  (TLS), `grpc://` (plaintext, local networks only, no token or client certificate) or `grpc+unix://` is a REAPI
  server such as bazel-remote, Buildbarn, NativeLink or BuildBuddy:
  - as a cache, results go to its ActionCache under the digest of their `Action`, contents to its CAS (batched up to
    the server's limit, ByteStream for large files); a server without a SHA-256 cache, or that refuses action cache
    writes, is said once and the build goes on without it;
  - as an executor (`Execution.Remote` in MODULE.csx, or `--remote-executor`), a hermetic action runs on the server:
    its inputs are uploaded, the outputs are checked against their digests before they replace local files, and a
    transient failure is retried twice and then runs here. An action that reads host tools, names host paths or has a
    secret-looking environment variable stays local, and `log what-ran` says why.
  - Built on Grpc.Net.Client and Google.Protobuf, with the REAPI `.proto` files vendored unmodified.
- New options for `build`, `run`, `test` and `coverage`: `--remote-cache <url>`, `--remote-executor <url>`,
  `--no-remote`, `--remote-download all|toplevel`, `--remote-jobs <n>` (64 by default) and `--remote-required`
  (nothing runs on this machine; an action that would is `error[E0512]`).
- `tazel cache keygen` and the cache keys add `ml-dsa-87` (FIPS 204) and `ecdsa-p384`; `ecdsa-p256` keys are refused
  with a message saying so. `tazel cache validate --remote` asks a REAPI server for its capabilities and checks the
  remote executor.
- Platforms are constraint values. A platform is a value for each setting: `Os`, `Cpu`, `Abi` (`Gnu`, `Musl`, `Msvc`,
  `Mingw`, `None`) and the settings a module adds with `Constraint.Setting` and `Constraint.Value`. Its identity is its
  values, so two names for the same values share outputs and caches.
  - A module declares its own CPUs (`Cpu.Define`, with pointer size, endianness, clang and zig triples and default
    options) and platforms (`Platform.Define`, with `ExecProperties` for remote execution) in a BUILD.csx, as targets
    with labels; `platforms = Platforms.Define(("board", "//platforms:board"))` in MODULE.csx gives short names, and
    `--platform` takes built-in names, labels and short names.
  - `TargetConstraints` take constraint values as well as platforms, and conditions ask `Build.Platform.Has(value)`.
  - New built-in platforms: `linux-musl-amd64`, `linux-musl-aarch64`, `windows-gnu-x64`, `windows-gnu-arm64` (MinGW
    names static libraries `lib<name>.a` and import libraries `lib<name>.dll.a`).
  - A declared platform's setting values and `ExecProperties` are REAPI platform properties.
- **Breaking:** `Platform` is a class, no longer an enum. Project files that name `Platform.LinuxAmd64` and the other
  built-in platforms are unchanged; code that switched over the enum or cast it to a number does not compile. The
  configuration fingerprint now holds the platform's values, so outputs move to new action directories once.
- `tazel toolchain list|which|doctor`: the toolchains MODULE.csx registers; the toolchain each language family would
  take for `--platform` and why; this machine's own compilers and tools with their versions. A toolchain fits when its
  execution platform is this machine's and its target platform has every value of the platform built for.

## 0.6.0 - 2026-12-05

- `tazel fetch` takes target patterns, as `bazel fetch` does: `tazel fetch //...` or `tazel fetch //app:server` fetches
  only the modules of Tazel Portal Modules that those targets, the targets they depend on and the registered
  toolchains are in, and names the ones it left. Without patterns it fetches everything the module depends on, as
  before. Local modules are on disk already and load whole.

- Sealed remote cache results. `EncryptionKey` and `DecryptionKey` of `Remote.From` (`ml-kem-768:`), made by
  `tazel cache keygen --algorithm ml-kem-768`. A writer seals each result for the holders of the DecryptionKey:
  - a fresh ML-KEM-768 (FIPS 203) secret per result, and an AES-256 key derived from it with HKDF-SHA-256, bound to the
    action's key;
  - every file sealed with AES-256-GCM in 64 KiB chunks, each bound to its file, its place and the end of the file;
  - the encapsulation stored as `@tazel/encryption`, which the signature covers.

  A reader with a DecryptionKey takes only results sealed for it, and a reader without one takes none; either is said
  once. The cache sees paths and sizes, not contents or discovered inputs. `tazel cache validate --remote` checks the
  pair.

- Remote cache signing moves toward post-quantum algorithms. `tazel cache keygen` now makes an `ed25519+ml-dsa-65` pair
  by default, where it made `ed25519` before. A result signed this way is taken only when both its Ed25519 and its
  ML-DSA-65 (FIPS 204) signatures verify. Each half signs the message after a fixed label, so a hybrid signature cannot
  be cut down to one algorithm. `--algorithm` takes `ed25519+ml-dsa-65`, `ml-dsa` (or `ml-dsa-65`) and `ed25519`.
- **Breaking:** RSA-4096 is removed. `rsa-4096:` keys in `Remote.From` stop the build with E0505, which says to make a
  new pair. Results that a cache holds under an RSA signature are no longer taken.

- On macOS, `tazel tool launch` skipped the working directory in `PATH` only when it was written exactly as the system
  reports it; `/var/...` and `/private/var/...` now count as one directory, as every name of a directory does.
- A heap limit of `--dotnet-settings` that the GC ignores without a word (the GC of macOS sets its limit only when a
  process starts) is now error E0506, which names the `DOTNET_` variable to set instead; before, the command went on
  without the limit.

- The HTTP remote cache asks for HTTP/2, so one TLS connection carries many requests at once; a server that does
  not offer HTTP/2 is still reached over HTTP/1.1. Another connection opens only when a server's limit of
  concurrent streams is reached.

- `tazel dump --cadre-celeste=<view>` shows the module's Cadre Celeste graph as the last build saved it, instead of a
  placeholder: its file, revision, node count, the green, red and pruned counts of the last command, the counts by kind,
  the dependencies, reverse dependencies and hashes, narrowed by `--filter`; in JSON too. `funcgraph` and the
  `active-dirs` views say that the graph of builds keeps no such nodes yet. A node recorded after work outside the
  engine, such as an action that ran, now counts as red.

- The Cadre Celeste graph is saved incrementally: in one transaction over the file it was loaded from, only the nodes
  that changed are written, and the dependency lists only of nodes whose dependencies changed; pruned nodes are deleted.
  The store's schema is 3 (nodes keyed by kind and name). Each save gives the file a new generation, and an incremental
  save happens only when the file still has the generation it was loaded with; otherwise, and for a new graph, the file
  is written whole and renamed into place. A graph of schema 2 is replaced.

- File stamps of the Cadre Celeste graph take the change time and the file's identity on Linux (`statx`: device and
  inode) and Windows (volume and file index), beside size and modification time, so a change that keeps those two
  (`cp -p`, `touch -r`, a file replaced by another) is noticed without reading every file. macOS and the BSDs keep
  size and modification time. Old stamps differ in form, so the first build after upgrading reads each file once.

- The Cadre Celeste graph forgets an action that no command asked for in 30 days, with its key and the files only it
  depended on, when it is saved. It keeps the revision and time at which each recent command started for that, in the
  store's meta table, which now carries entries of its owner beside the engine's counters.

- Cadre Celeste decides first whether an action is current. The actions of a module are kept as a graph in
  `.tazel/graph/graph.sqlite3`: each depends on its command line, directory and environment, the actions it reads, and
  the files it read (with the headers from its depfile) and wrote. Files are checked by size and modification time and
  read only when those moved (files changed less than two seconds before a check are read again next time), so a build
  in which nothing changed reads no file; the build says how many actions the graph found current. An action that runs
  again and writes the same bytes leaves the actions above it alone. The action records in `.tazel/state.sqlite3` still
  decide whatever the graph does not know. `--no-cache` and a module without a local cache skip the graph; `tazel
  clean` removes it.
- The Cadre Celeste engine: a node restored from the store, or whose value `--discard-analysis-cache` dropped, takes
  part in the green walk again, so pruning survives a restart; an input never seen before is resolved instead of
  failing; dependencies awaited together are all recorded; an input set to the value it had while unknown is no
  change; inputs keep a stamp that their resolver can use to skip reading them. New `IsGreenAsync`, `RecordAsync` and
  `RefreshInputAsync` for work done outside the engine. The store's schema is 2 (a graph of schema 1 is discarded),
  and it opens SQLite without connection pooling, which kept a replaced file open.

- Each compilation has a private directory, `.tazel/build/<platform>-<mode>/actions/<action-id>/`: the object file in
  `out/`, the depfile in `deps/`, and the command line, exit status and output of its last run in `logs/output.txt`.
  The ActionId hashes the target's label, the kind and the object's logical path, so it stays put while sources change.
  `.tazel/out/` keeps only final artifacts. `tazel clean` removes `.tazel/build/` too.
- Test logs and recorded passes move from `.tazel/testlogs/` into `testlogs/` of the configuration directory, and the
  coverage report from `.tazel/coverage/` into `coverage/` there
  (`.tazel/out/<platform>-<mode>-coverage/current/coverage/coverage.lcov`). A test's directory is the label made
  readable plus 16 hexadecimal digits of the SHA-256 of the label, with a `label` file; before, `//a_b:c` and
  `//a:b_c` shared one recorded pass. `tazel log what-ran` and `what-failed` now read these, show the label and the
  configuration, and find passes where `TestRunner` records them. `tazel cache validate` checks the passes of every
  configuration.

- Outputs move from `.tazel/out/<platform>-<mode>/` to `.tazel/out/<platform>-<mode>/<fingerprint>/`, where the
  fingerprint is 16 hexadecimal digits of the SHA-256 of the platform, mode, coverage, features (as sets) and option
  lists (in order) of the command line; `--jobs`, `--keep-going`, `--recompile` and `--no-cache` do not change it. A
  build with other features or options no longer writes over the last one. `.tazel/out/<platform>-<mode>/current`
  points to the configuration of the last successful build: a symbolic link on Unix, renamed into place atomically, and
  a directory junction on Windows; a directory that is not a link is never replaced. No action may read or write
  through it. Scripts that used `.tazel/out/<platform>-<mode>/<file>` should use `.../current/<file>`. The first build
  after upgrading runs every action once, since the outputs have new paths.
- Before any action runs, a build refuses two actions that write the same file, two outputs that differ only in case
  (checked on every host), and an output inside another output, naming both actions.
- `tazel cache validate`, `tazel clean --dry-run`, `tazel log` sizes and the Trash fingerprint no longer follow links
  when they walk `.tazel/`.

- Action records move from a `<first output>.action` file beside each output into one SQLite index,
  `.tazel/state.sqlite3` (WAL, schema 1 in `user_version`), keyed by an ActionId: the SHA-256 of the target's label, the
  action's kind and the path of its first output, so it separates configurations and survives content changes. Each
  file of a record carries its role (input, discovered from the depfile, or output). An index of another schema, or one
  that is not a database, is replaced by an empty one with a status line, and every action runs once. The first build
  after upgrading runs every action once; `tazel cache validate` lists the old `*.action` files as leftovers and
  `tazel cache repair` removes them.
- `tazel clean --expunge` moves `.tazel/` to `$TAZEL_HOME/Projects/<key>/Trash/.tazel-<fingerprint>`, named by the
  SHA-256 of its contents, instead of deleting it; an entry is never overwritten, and a move across file systems is
  copied, checked and only then deleted. New `tazel trash list|size|restore <fingerprint>|empty [--older-than <days>]
  [--dry-run]` and error code `E0511`.
- Files copied by Tazel (test data now, cache outputs later) are cloned where the file system allows: `ioctl(FICLONE)`
  on Linux (Btrfs, XFS, bcachefs) and `clonefile` on macOS (APFS), for files of 64 KiB and more; elsewhere they are
  copied as before. Windows uses `FSCTL_DUPLICATE_EXTENTS_TO_FILE` (ReFS, Dev Drive). A clone keeps the source's Unix
  mode or Windows attributes, as an ordinary copy does.
- Automatic Trash GC after a successful `build`, `run`, `test`, `coverage`, `fetch` or `vendor`, at most once a day under
  a lock: entries older than `trash-max-age` days (default 30), then the oldest above `trash-max-size` MiB (default
  10240). Both options are read only from `$TAZEL_HOME/User/tazel_options.txt`.
- The Cadre Celeste graph keeps its metadata in SQLite and restores it when the graph is loaded.
  `Progmasoft.Tazel.CadreCeleste` gains ABI fingerprints of C, C++ and Objective-C headers (their tokens) and libraries
  (their exported symbols), for an early cutoff that builds do not use yet.
- `tazel log why <label>`: every build records why each action ran (its first cause: changed, removed or new input with
  old and new digests, changed command, changed output, no record, or forced) in `.tazel/logs/why.json`, and the
  command prints the chain from the first changed source through each rebuild to the target's actions.
- `tazel trace [--output <file>]`: every build keeps the times of the actions that ran in `.tazel/logs/trace.json`
  (Chrome Trace Event format, lanes for parallel actions, the actions each waited for); the command prints the critical
  path with each action's time and its share of the wall time, and `--output` exports the timeline for Perfetto.
- Commands that write `.tazel/` (`build`, `test`, `coverage`, `run` until the program starts, `clean`, `fetch`, `vendor`,
  `package`, `cache repair`) hold an OS lock on the module, `$TAZEL_HOME/Locks/state-<key>.lock`; a second one says
  which process holds it and waits, and Ctrl+C stops the wait. The system releases the lock when a process ends.
- The Z3 resolver reads dependency versions as NuGet does: a bare `1.2.0` is now `>= 1.2.0`, not exactly 1.2.0, and
  floating `1.*` / `1.2.*` keep to their major or minor version. `tazel modules merge` combines both sides' requests of
  one module into the intersection of their ranges (a conflict only when it is empty, or aliases or registries differ)
  instead of failing on the second request.
- Builds resolve modules of Tazel Portal Modules with Z3 only (USER: no MVS). The resolver reads each module's manifest,
  `$group/$module/$group.$module-manifest.json` (no longer `index.json`), so `tazel modules resolve` and `tazel update`
  see the registry's versions instead of only the lock's. A build keeps `LOCK.sqlite3` while it matches `MODULE.csx` and
  otherwise resolves and writes it, with manifest and archive SHA-256s; `tazel update` moves to the newest allowed
  versions. Local modules carry their own Portal requests into the resolution. Manifest dependencies have no `test`
  field. `tazel vendor` stores manifests.
- Resolution asks the registries of `tazel_registries.txt` in priority order: only a 404 for a module's manifest moves
  to the next registry, any other failure is an error naming the registry (401/403 with a `tazel login` hint, 5xx and
  timeouts after two retries). `Registry =` pins one registry; the lock records each module's registry; tokens come
  from `TAZEL_REGISTRY_<NAME>_TOKEN`. Manifests are cached in `$TAZEL_HOME/Cache/registries/<key>/` with ETags and
  revalidated with `If-None-Match`; `--offline` reads the cache.

## 0.5.0 - 2026-12-03

- Renamed the evaluation engine from `Progmasoft.Tazel.CedreCeleste` (`--cedre-celeste`) to `Progmasoft.Tazel.CadreCeleste` (`--cadre-celeste`, JSON key `cadreCeleste`).
- Added `tazel modules` (`graph`, `deps`, `explain`, `tidy`, `resolve`, `diff`, `merge`, `export`, `verify`), `tazel update`, `--locked`/`--frozen`/`--offline` lockfile enforcement on builds and fetches, `ModuleCoordinates.Registry`, and shell-completion registry-name escaping across Bash, Zsh, Fish, and PowerShell.
- Added `Z3ModuleResolver` (`Microsoft.Z3`) for order-independent lexicographic dependency resolution with unreachable-module elimination, yanked-version handling, cycle detection, and subset-minimal UNSAT conflict cores.
- Added `Progmasoft.Tazel.Lock` (`LOCK.sqlite3`) deterministic SQLite lockfile reader, writer (`VACUUM INTO`, fixed page size, sorted inserts), JSON exporter, semantic diff/Markdown formatter, and verifier.
- Added `tazel_registries.txt` lexer and parser (`Progmasoft.Tazel.Dsl.Registries`), error code `E0510`, fuzz target
  `registries`, and structured priority/URL reporting in `tazel log registries`.

## 0.4.0 - 2026-12-02

- Added `tazel dump` (reads the running daemon and Cedre Celeste state with `--cedre-celeste`, `--daemon`, `--watcher`,
  `--scripts`, `--executor`, `--memory`, `--filter`, `--label`, and `-o text|json`) and `tazel ide compdb [labels]`
  (generates deterministic `compile_commands.json`).

- Added `tazel doctor` for read-only environment diagnostics (.NET runtime, C/C++ compiler, Zig, git, Linux KVM/MicroVM,
  and live daemon status) without requiring a workspace.

- Added `Progmasoft.Tazel.CedreCeleste`, Tazel's internal demand-driven, revision-based incremental evaluation engine
  with interned keys, ordered dynamic dependencies, 128-bit content-hash change pruning, async evaluation without
  restarts, cycle detection, error-as-value caching, and graph introspection snapshots.

- Added `tazel dotnet daemon start|restart|terminate|kill` (replacing `start-daemon|restart-daemon|stop-daemon`) with a
  persistent .NET daemon over a user-private Unix domain socket (`TAZEL_DAEMON`, `TAZEL_DAEMON_IDLE_MINUTES`,
  `TAZEL_DAEMON_MAX_HEAP`, `TAZEL_DAEMON_DIR`) and live status reporting in `tazel log daemon`.

- Removed `tazel portal-modules search` and `tazel portal-modules info` (and their `-e`/`--exact` flag); dependency
  resolution and `tazel vendor` continue to read Tazel Portal Modules.

- `query`, `cquery`, and `aquery` now support `--output` types `label`, `labelkind`, `build`, `package`, `location`,
  `graph`, `xml`, `proto`, `streamedproto`, `streamed-jsonproto`, `csx`/`C#`, `minrank`, and `maxrank` (no underscores;
  `label_kind` suggests `labelkind`, `starlark` suggests `csx`).

- `tazel log cache|workspace|what-ran|what-failed|what-up|snoop|daemon|registries` adds read-only inspection commands
  for workspace root, cache sizes, recent runs, daemon status, and effective registries (never printing tokens).

- `tazel new <name> [--force]` and `tazel init [--force]` interactively create `MODULE.csx` (with SPDX license
  validation), `.gitignore` (`/.tazel`), and a local Git repository.
- `tazel git add` stages the module's files with system `git`, respecting `.gitignore`.

- `tazel version` now supports `-V`/`--verbose` and `-o`/`--output text|json`.
- `tazel clean` now supports `--dry-run` (lists directories and byte sizes without deleting).
- `tazel package` now supports `--list`, `--allow-dirty`, and `-o`/`--output-dir <dir>`.

- `tazel explain <code>` now supports `--short` (brief one-line summary) alongside the medium default and `--long` (full).
- `tazel shell-completion bash|zsh|fish|powershell` emits shell completion scripts to standard output without requiring a
  module (PowerShell requires 5.1 or later; e.g. `source <(tazel shell-completion zsh)`), with built-in Oh My Zsh
  (`tazel.plugin.zsh`) and Fisher (`completions/tazel.fish`) plugin support.
- `tazel help [command]` now supports `--short` (brief) alongside the medium default and `--long` (full).
- `tazel license [--output|-o text|md|markdown|rst]` prints Tazel's MIT license, the Progmasoft Patent Grant 1.1, and
  the licenses of the libraries Tazel ships with to standard output.

## 0.3.0 - 2026-11-30

- `tazel cache validate [--remote]` checks the action records, test results and compiled project files of `.tazel`
  (valid, stale, broken), and with `--remote` the remote cache and its keys; `tazel cache repair [--remote]` removes
  what is broken, and stores again in the remote cache what it lacks. Error `E0508`.

- Progmasoft.Tazel.Packaging, a new NuGet package, reads and writes Tazel packages as NuGet.Packaging does for NuGet:
  package identities, reproducible `.tazel.tar.xz` archives and safe unpacking, `.sha256sums` files, the plugin
  manifest, and SPDX license expressions with the SPDX License List 3.29.0. Tazel and the plugin SDK use it.

- `License` in `MODULE.csx` is checked as an SPDX license expression against that list (`spdx/`, updated by
  `dotnet run spdx/update.cs -- <version>`). A misspelt identifier is refused with the closest ones, a deprecated one
  with what replaces it, a malformed expression with what is wrong: `error[E0509]`. The check is a fuzz target.

- `.tazelignore`: gitignore rules, `regex:` and `!regex:`, `pragma:once`, `import:` and `include:`, nested per
  directory, for package discovery, patterns, source globs and module archives; explicit paths and labels are never
  ignored. `tazel ignore create-from|validate|add|delete|del`. Error `E0013`.

- The same sources give the same objects and programs on Windows: clang compiles with
  `-mno-incremental-linker-compatible` and links with `/Brepro` (MinGW: `--no-insert-timestamp`), and every action runs
  with `SOURCE_DATE_EPOCH` (0 unless set). Before, each compilation stamped the time into the object, so the archive,
  the program and its cached test ran again after any recompilation.

- `--recompile` and `--no-cache` for `build`, `run`, `test` and `coverage`: every compilation runs, or every action and
  test runs with no cache read or written. zig compiles again with an empty cache of its own.

- `tazel tool launch <name>` runs `TAZEL_TOOL_EXECUTABLE`, or the first `tazel-<name>` of `PATH` this user may run,
  with its arguments as written, and passes its exit status on; `tazel tool create-wrapper <name> [-o dir]` writes a
  `tazel-<name>` that runs `<name>`. Error `E0507`.

- Configuration in layers: `$TAZEL_HOME/User/`, the directories above, `$TAZEL_HOME/Projects/<key>/` and the current
  directory, for `tazel_options.txt`, `tazel_custom.txt` and the main module's `tazel_envs.txt`. The project key is
  Agenceland's. New commands `tazel options validate|get|what-is|update`, `tazel custom-cmds validate` and
  `tazel envs validate`, with `--user`, `--project`, `--local` and `--create`.

- `--dotnet-settings Name=Value[,...]` and `dotnet-settings: [ ... ];` in `tazel_options.txt` set the .NET runtime of
  the Tazel process: the GC heap hard limits (in bytes or percent, whole or per object heap), the GC latency mode, and
  the thread pool's minimum and maximum threads. `tazel dotnet get <setting>` reads them; `tazel dotnet what-is <term>`
  explains fourteen terms of .NET offline. Errors `E0213` and `E0506`.

- `tazel_options.txt`, `tazel_custom.txt` and `tazel_envs.txt` take directives: `.include "file"` and
  `.include <file>` (below `$TAZEL_HOME/Include/`), `.import`, `.pragma once`, and `.if`, `.elif`, `.else`, `.end` on
  conditions over `host_system`, `target_system`, `defined("NAME")` and `env("NAME")`. `tazel_options.txt` chooses the
  platform before it reads what depends on it. A line that starts with a dot and a letter is a directive; a name that
  starts with a dot goes in quotes. Errors `E0006` to `E0012`.

- Breaking: a package's project file is `BUILD.csx` and nothing else; a directory with `BUILD.tzl`, `BUILD.tazel`,
  `BUILD` or `Tazel.build` stops the build with a message. `Depends` takes labels only, such as `"//:math"`; the value a
  declaration returns is no longer taken. `tazel limited-time C#`, until 1.0.0, renames those files and writes the
  targets `Depends` named by their variables as labels, without running any project file.

## 0.2.0 - 2026-11-27

- `IncludeDirectories = ["."]` names the package's own directory, as `includes = ["."]` does in Bazel; it was refused.

- Building for DragonFly BSD with zig says that zig brings no libc for it, instead of zig's own error, and what does
  build for it. Tests build Zig, C and C++ for FreeBSD and OpenBSD with zig and check that the files are theirs.

- `--message-format rich-stdio|script-friendly-stdio|jsonl|xml`: the rich terminal output as before, plain lines that
  start with a fixed word for scripts and logs, one JSON object per message per line, or one XML document. Errors of
  the command line come in the format it asks for.

- A build reads each file once: a header that every compilation includes is looked at once, not once per
  compilation.

- Project files are compiled once: the compiled `MODULE.csx` and `BUILD.csx` files are kept in `.tazel/scripts/`,
  so a command whose project files did not change does not start the C# compiler (a build with nothing to do on a
  module of a dozen packages: about 3 s before, under half a second now). `tazel clean` removes them. An exception a
  project file throws names its line. The release archives are compiled ahead of time for their platform
  (ReadyToRun), so commands start faster.

- The last entry of `tazel_envs.txt`, `tazel_custom.txt` and `tazel_options.txt` may end the file without its `;`;
  between two entries the `;` is needed, and its absence is still `error[E0406]` and `error[E0305]`.

- Signed remote cache results: `PublicKey` and `SigningKey` of `Remote.From`, written as `ed25519:`, `rsa-4096:` or
  `ml-dsa-65:` and the key in base64. Writers sign each result; readers take only results signed with their key's
  algorithm and verified by it. `tazel cache keygen [--algorithm ed25519|rsa-4096|ml-dsa]` makes a pair; a key Tazel
  cannot read is `error[E0505]`.

- A remote cache: `Cache.Remote` takes results of actions from a cache that speaks Bazel's HTTP protocol, such as
  bazel-remote, and gives it the results of actions run here. Keys do not depend on where the module is; headers a
  compiler found are checked by digest before a result is taken, and every file by its SHA-256. A cache that cannot
  be reached is said once, and the build goes on.
- Project files reach the whole base class library of .NET; each namespace is named with `using`, and none is
  imported for them.

## 0.1.0 - 2026-11-20

The first release of Tazel, written in C# for .NET 10. Archives for Linux, macOS and Windows,
and the NuGet packages of the plugin API, the plugin SDK and its templates.

- Project files are C# scripts: `MODULE.csx` at the root of a module, `BUILD.csx` in each package, run with the C#
  scripting of Roslyn.
- Targets of the families `CC`, `ObjectiveC` and `Zig`, labels as in Bazel (`//dir:x`), visibility per target, and
  `TargetConstraints` that `//...` follows.
- Toolchains as in Bazel, with features of flags per action, registered in `MODULE.csx`; this machine's clang, gcc or
  zig without one.
- `tazel build`, `test`, `run`, `clean`, `package`, `custom`, `version` and `help`, with `--platform`, `--mode`,
  `--feature`, `--no-feature` and the options for the compilers and the linker.
- An action cache by content, depfiles for headers, parallel actions, runfiles, sharded and flaky tests.
- Reproducible `.tazel.tar.xz` archives of modules, and dependencies on them checked by SHA-256.
- `tazel_options.txt` (with `platform:`), `tazel_custom.txt`, and `tazel_envs.txt` with `GetEnvironment.From`.
- Errors with codes (`error[E0406]:`), the line and a mark under the problem, help, and `tazel explain <code>`
  with `--long`.
- `tazel coverage` (LLVM source-based, an LCOV report), `tazel query`, `cquery` and `aquery`, `tazel fetch`,
  `tazel vendor`, and `tazel portal-modules search` and `info`; `tazel help --long`.
- Modules of Tazel Portal Modules as dependencies: each at the highest version asked for, checked by SHA-256,
  from `vendor/` first.
- The MicroVM: with `sandboxing-with-microvm`, `tazel custom` runs in a Linux guest under Cloud Hypervisor on KVM
  that sees the module and the host's `/usr`, read-only, and nothing else; its agent `tazel-guest`, and
  `microvm/build.cs`, which builds the guest image.
- A test that passed is not run again while its program, the shared libraries beside it, its data, arguments,
  environment, shards, timeout and retries are the same; `no-cache` runs it every time.
- Plugins: `Progmasoft.Tazel.PluginApi`, the project SDK `Progmasoft.Tazel.PluginSdk` that packs a plugin with
  `dotnet pack`, the template `dotnet new tazel-plugin`, local plugins loaded each into its own load context, and build
  steps that plugins and `BUILD.csx` files declare.

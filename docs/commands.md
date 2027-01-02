<!-- SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com> -->
<!-- SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co> -->
<!-- SPDX-License-Identifier: CC-BY-4.0 AND 0BSD -->

# Commands

| Command | What it does |
| --- | --- |
| `tazel build [labels]` | builds the targets of the labels; without a label, those of the package of the current directory |
| `tazel test [labels]` | builds the tests of the labels and runs them; exit status 3 when everything was built and a test failed, 1 when something was not built |
| `tazel run <label> [-- arguments]` | builds one executable or test and runs it |
| `tazel coverage [labels]` | runs the tests with LLVM coverage and writes `coverage/coverage.lcov` in the coverage configuration |
| `tazel query <expression>` | answers about the targets and what they depend on |
| `tazel cquery <expression>` | the same, for the platform and mode of the command |
| `tazel aquery <expression>` | prints the actions of the targets |
| `tazel new <name> [--force]` | interactively creates a new module in `<name>/` (`MODULE.csx`, `.gitignore`, `git init`) |
| `tazel init [--force]` | interactively initializes a module in the current directory |
| `tazel git add` | stages the module's files with system `git`, respecting `.gitignore` |
| `tazel log cache\|workspace\|what-ran\|what-failed\|what-up\|snoop\|daemon\|registries` | read-only inspection of cache, module root, recent runs, daemon status, and effective registries |
| `tazel log why <label>` | why the target's actions ran in the last build: for each, the first cause (a changed, removed or newly read input with its old and new SHA-256 prefix, a changed command, an output changed behind the build's back, no earlier record, or `--nocache`/`--recompile`) and the chain of rebuilds from that cause to the action; it reads `.tazel/logs/why.json`, which every build rewrites, and loads no `BUILD.csx` |
| `tazel trace [--output <file>]` | the critical path of the last build: the chain of actions, each waiting for the one before it, that decided its wall time, with each action's time and the path's share of the wall time; `--output` writes the timeline (Chrome Trace Event JSON, one row per lane of parallel actions) for Perfetto or `chrome://tracing`; every build keeps it in `.tazel/logs/trace.json` |
| `tazel doctor` | checks local compilers, runtime, git, Linux KVM/MicroVM, and daemon status without requiring a workspace |
| `tazel dump [--cadre-celeste=...] [-o text\|json]` | inspects the running .NET daemon and Cadre Celeste state without starting a daemon |
| `tazel ide workspace [labels] [-o <file>]` | the model of the module for an IDE, in one JSON document ([Tazel for IDEs](ide.md)) |
| `tazel ide compdb [labels] [-o <file>]` | writes a deterministic `compile_commands.json` for C/C++/ObjC targets (default `//...`) |
| `tazel ide script-options <file> [-o <file>]` | what a `MODULE.csx` or `BUILD.csx` is compiled with, for a language server |
| `tazel fetch [<target-pattern>...]` | downloads and checks the modules and plugins the module depends on, without building; with patterns, only the modules of registries that those targets need |
| `tazel vendor` | copies the modules of registries and their manifests into `vendor/` |
| `tazel clean [--expunge] [--dry-run]` | removes the outputs, the test logs, zig's cache and the compiled project files; `--expunge` moves all of `.tazel` to the Trash (see `tazel trash`); `--dry-run` lists what would be removed or moved, and changes nothing |
| `tazel doc [<subject> [<subtopic>...]] [--short\|--long]` | the documentation as pure Markdown on standard output, offline: the index, `cli [<command>...]` (the help of the commands) or a subject of these docs; an unknown subject is `error[E0100]` with a suggestion |
| `tazel machine-readable cli [--format proto\|json] [--output <file>]` | every command, option and value of the command line, from the model the parser and `tazel help` use, as the message `tazel.cli.v1.Cli` of [`cli.proto`](../src/Canonique.Tazel/Cli/Protos/tazel/cli/v1/cli.proto) (schema 1): protobuf by default, or its JSON mapping. Binary protobuf goes to `--output` or to a redirected standard output and is refused on a terminal |
| `tazel plugin trust [--allow-programs] <archive>\|untrust <group.name\|sha256>\|trusted` | the plugins you trust to run, by the SHA-256 of their archive ([Plugins](plugins.md#trust)) |
| `tazel toolchain list\|which\|doctor\|fetch [--platform <name>]` | `list` shows the toolchains MODULE.csx registers and what each runs on and builds for; `which` shows the toolchain of each language family a build for the platform would take, and why; `doctor` lists this machine's own compilers and tools with their versions; `fetch` downloads the archives of the registered toolchains into `$TAZEL_HOME/Toolchains/` for offline builds |
| `tazel ferme serve\|token create <name>\|token list\|token revoke <name>` | Tazel's own remote cache server and its tokens ([Ferme de Compilation](ferme.md)) |
| `tazel trash list\|size\|restore <fingerprint>\|empty [--older-than <days>] [--dry-run]` | the caches `clean --expunge` moved to `$TAZEL_HOME/Projects/<key>/Trash/`: lists them (newest first), sums their size, moves one back to its module's `.tazel/` (refused while one exists; a fingerprint is given by at least 8 digits), or removes them, all or those older than `--older-than` days |
| `tazel cache keygen [--algorithm ed25519+ml-dsa-65\|ml-dsa\|ml-dsa-65\|ml-dsa-87\|ed25519\|ecdsa-p384\|ml-kem-768]` | prints a key pair for signing the results of a remote cache ([Remote cache](remote-cache.md)) |
| `tazel cache validate [--remote]` | checks the records of `.tazel`, and with `--remote` the remote cache, the remote executor and their keys; changes nothing |
| `tazel cache repair [--remote]` | removes broken records; with `--remote`, stores again what the remote cache lacks |
| `tazel package [--list] [--allow-dirty] [--output-dir <dir>]` | writes `.tazel/package/$group.$module-$version.tazel.tar.xz` and its `.sha256sums` (`--list` previews files and sizes without writing); compiled files are refused, and files that Git has in no commit unless `--allow-dirty` is given |
| `tazel push [--registry <name>] [--allow-dirty] [--noverify] [--dry-run]` | puts the module into a registry that is a directory, once the archive builds and passes its tests by itself: [Pushing a module](#pushing-a-module) |
| `tazel yank [--registry <name>] (--reason <text> \| --undo) <group>:<name>@<version>` | takes a version of a module back, or undoes that: [Taking a version back](#taking-a-version-back) |
| `tazel custom <name> [arguments]` | runs a command of the `tazel_custom.txt` of the current directory |
| `tazel prompt [--nopath]` | takes commands one after another, without the word `tazel`: [The prompt](#the-prompt) |
| `tazel version [-V\|--verbose] [-o\|--output text\|json]`, `tazel help [command] [--short\|--long]` | print the version (optionally verbose or JSON), or what Tazel or one command does (medium by default, `--short` brief, `--long` full) |
| `tazel explain <code> [--short\|--long]` | explains an error code (`--short` one-line summary, medium by default, `--long` full with examples and related codes) |
| `tazel license [--output\|-o text\|md\|markdown\|rst]` | prints Tazel's MIT license, the Progmasoft Patent Grant 1.1, and the licenses of shipped libraries to stdout |
| `tazel shell-completion bash\|zsh\|fish\|powershell` | prints a shell completion script to stdout (PowerShell requires 5.1 or later; e.g. `source <(tazel shell-completion zsh)`) |

## Shell completion

`tazel shell-completion` writes a completion script to standard output and works outside any module.

```sh
# Bash
source <(tazel shell-completion bash)

# Zsh
source <(tazel shell-completion zsh)

# Fish
tazel shell-completion fish > ~/.config/fish/completions/tazel.fish
```

```powershell
# PowerShell 5.1 or later
tazel shell-completion powershell | Out-String | Invoke-Expression
```

Plugin managers are supported directly from this repository:

- **Oh My Zsh:** clone into `$ZSH_CUSTOM/plugins/tazel` and add `tazel` to `plugins=(...)` in `~/.zshrc`:
  ```sh
  git clone https://github.com/Canonique/tazel.git "${ZSH_CUSTOM:-$HOME/.oh-my-zsh/custom}/plugins/tazel"
  ```
- **Fisher (Fish):**
  ```fish
  fisher install Canonique/tazel
  ```

## The prompt

`tazel prompt` takes the commands of Tazel one after another, without the word `tazel`, and keeps the directory that they run in:

```text
$ tazel prompt
Tazel, version 0.9.0
Copyright (c) 2026 Canonique

/home/user/example> build //app:hello && test
…

/home/user/example> :cd app
/home/user/example/app> query //... > targets.txt
```

| Written | Means |
| --- | --- |
| `a ; b` | `b` runs after `a` |
| `a && b`, `a \|\| b` | `b` runs when the last command that ran succeeded, or when it failed |
| `> file`, `>> file` | standard output goes into a new file, or to the end of a file |
| `2> file`, `2>> file` | the same for standard error |
| `&> file`, `&>> file` | the same for both |
| `2>&1`, `1>&2` | one of them goes where the other goes at this point; redirections are read from the left |
| `"…"`, `'…'`, `` `…` `` | spaces and operators in a word; there are no escapes, so a path of Windows needs none |
| `# …` | a comment, at the start of a line or after a space |
| `:cd <path>`, `:pwd`, `:help`, `:quit` | the prompt's own commands; `~` is your home |

This is the same on every platform. A file that cannot be opened keeps its command from running. There is no `|`, `<` or `&` in the background,
and there are no variables and patterns: `exec '…'` gives a line to the shell of the platform.

| Key | Does |
| --- | --- |
| Enter | sends the entry, also beside commands that run; when it is incomplete, wrong or in conflict with them, it says so below and leaves the entry there |
| Shift+Enter, Ctrl+J | begins a new line, which separates commands as `;` does, except after `&&` and `\|\|` and in quotes |
| Left, Right, Home, End | move in the entry |
| Up, Down | move between its lines, and from the first and the last one through the history |
| Tab | completes commands, options, their values and paths, and shows the choices |
| Alt+Enter | sends the entry for when all that was sent before is done; Up in an empty entry takes the last one that waits back |
| Ctrl+C | stops everything that runs, and drops what waits; otherwise clears the entry |
| Ctrl+D, `:quit` | leave |

Terminals with the [kitty keyboard protocol](https://sw.kovidgoyal.net/kitty/keyboard-protocol/) tell Shift+Enter from Enter; Ctrl+J works in every
one. Pasted lines wait in the entry until Enter. `--nopath` shows `>` instead of the directory.

The editor stays below the messages while commands run, and as soon as two entries run, each line has the number of its entry. Two entries conflict
when both write the state of one module (`build`, `test`, `fetch`, `clean`), when both write one file, when one changes what belongs to the
installation (`trash empty`, `plugin`, `settings`) and the other does more than read, or when one needs the terminal for itself (`run`, `exec`, `custom`,
`new`, `login`). Nothing can be sent while such a command has the terminal. Commands that only read, such as `help` and `query`, conflict with nothing.

The history is `$TAZEL_HOME/User/prompt_history`, with at most 1,000 entries, which only you can read. An entry with a header of a remote cache or
executor, or with something that is called a token, a key or a password, is not written there. Other secrets cannot be told from text.

Each command runs in a process of its own. When standard input is no terminal, `tazel prompt` reads line by line until the first line that
fails, and ends with its exit status; the commands get no input then:

```sh
printf 'build\ntest > test.log\n' | tazel prompt
```

## Options

Long options take their value after whitespace, `=` or `:`: `--platform linux-aarch64`, `--platform=linux-aarch64`,
`--platform:linux-aarch64`. A list goes after `=` or `:`, separated by commas without spaces, and `\,` is a comma of a
value; a value after whitespace is one value. A list and a repeated option keep their order:
`--compiler-options=-O2,-g` is `--compiler-options -O2 --compiler-options -g`. Options may stand anywhere before `--`.
A misspelt command, option or value gets a hint that keeps how it was written: `--color:awlyas` suggests
`--color:always`.

| Option | Commands | |
| --- | --- | --- |
| `--color always\|auto\|never` | all | colors |
| `--progress always\|auto\|never` | all | the `[done/total]` counter of a build |
| `--quiet` | all | only problems and the output of what was run |
| `--message-format rich-stdio\|script-friendly-stdio\|jsonl\|xml` | all | how messages are printed; `rich-stdio` is the default |
| `--message-language auto\|en-us\|fr-fr\|pt-br\|de-de\|ko-kr\|zu-za\|en-au\|ru-ru` | all | the language of `rich-stdio`; `auto`, the default, takes that of the system, or `en-us`. So far it translates the words "error", "warning", "help" and "success" alone, and the messages are English |
| `--dotnet-settings Name=Value[,...]` | all | the .NET runtime of this Tazel process ([below](#the-net-runtime-of-tazel)) |
| `--nouser-options` | all | the user's `tazel_options.txt`, in `$TAZEL_HOME/User/`, is not read |
| `--noproject-options` | all | the other layers of `tazel_options.txt` are not read: the directories above, this machine's for the project in `$TAZEL_HOME/Projects/<key>/`, and the current directory's |
| `--nooptions` | all | no `tazel_options.txt` is read, as Bazel's `--ignore_all_rc_files`; every option keeps its default |
| `--help`, `-h` | all | the help of the command |
| `--mode debug\|release` | build, run, test | `debug` is the default |
| `--platform <name>` | build, run, test, toolchain which | the platform to build for: a built-in name, the label of a platform the module declares (`//platforms:board`), or a short name MODULE.csx gives one |
| `--jobs <n>` | build, run, test | how many actions run at once |
| `--io-priority normal\|low\|idle` | build, run, test, coverage | the I/O priority of Tazel and of the compilers, linkers and tests it starts, in place of Bazel's Linux-only `--io_nice_level`: on Linux `ioprio_set` (`low` is best-effort 7, `idle` the idle class) on every thread of Tazel, which a program inherits from the thread that starts it; on macOS `setiopolicy_np` (utility, throttled); on Windows the priority class (below normal, idle), which a child inherits. Where it cannot be set, the build says why and goes on |
| `--local-resources Name=Value[,...]` | build, run, test, coverage, dump | what local actions may use at once, read as `--dotnet-settings` is (`=`, `:` or whitespace before it, comma-separated, may repeat, `\,` for a comma, the last of a name winning, after `local-resources` of `tazel_options.txt`). Names are case-sensitive: `CPU`, `Memory`, or a resource a target declares (`GPU`, `License.IntelCompiler`). A value is a number (a size with `B`, `K`, `M`, `G` or `T` for `Memory`), or `host-cpus`, `host-cores` (physical) or `host-ram`, optionally followed by `-<number>` or `*<number>`, rounded down; less than 1 is an error. These read what Tazel is given: the cgroup quota on Linux, the Job Object limit on Windows. Defaults: `CPU=host-cpus`, `Memory=host-ram*0.67`; a resource not given is unlimited. Each local action takes one `CPU`, so no more than `CPU` actions run at once, and `--jobs` still caps them. A test takes what its `Resources` declares (one `CPU` by default) and starts only when all of it is free; a test that needs more than a whole limit is an error before anything is built. `tazel dump --executor` shows each limit and where it came from |
| `--working-set <path>[,...]` | build, run, test, coverage | what you work on: paths below the module root, or `auto` for the packages the command asks for. Focus Celeste then keeps only the part of the graph in memory that edits there can change. It may be repeated, after `working-set` of `tazel_options.txt`; an empty value (`--working-set=`) takes back everything before it. No effect yet: the daemon keeps the whole graph in memory |
| `--working-set-strict` | build, run, test, coverage | with `--working-set`: an edit outside it that the pruned part depends on fails the build instead of loading the graph again |
| `--source-digests`, `--nosource-digests` | build, run, test, coverage | whether Clang writes a digest of each source into debug information, after `source-digests` of `tazel_options.txt`; default: no. A debugger sees by it that a source is not the one of the program, and with it an edited comment compiles its files again. Where Clang cannot leave it out, which Tazel tries once, it stays. GCC writes none |
| `--cpu-load-scheduling` | build, run, test, coverage | a local action starts when the machine's measured processor load leaves room for it under `CPU` of `--local-resources`: the busy processors averaged over five seconds, sampled four times a second, plus the actions started in the last second, which the load does not show yet. With nothing running, one always starts. Measured on Linux (`/proc/stat`) and Windows; elsewhere the build says it does nothing. `--jobs` still caps the count |
| `--memory-load-scheduling` | build, run, test, coverage | the same by the memory in use on the machine (MemTotal less MemAvailable on Linux), under `Memory` of `--local-resources` |
| `--keep-going` | build, run, test | go on with what does not depend on a failed action |
| `--recompile` | build, run, test, coverage | compile every source again ([below](#recompile-and-nocache)) |
| `--nocache` | build, run, test, coverage | run every action and test, and read and write no cache |
| `--feature <name>`, `--nofeature <name>` | build, run, test | turn a toolchain feature on or off for every target |
| `--compiler-options <option>` | build, run, test | every C, C++, Objective-C and Objective-C++ file |
| `--c-compiler-options <option>` | build, run, test | .c and .m files |
| `--cpp-compiler-options <option>` | build, run, test | .cpp, .cc, .cxx and .mm files |
| `--linker-options <option>` | build, run, test | every link |
| `--zig-compiler-options <option>` | build, run, test | every zig command |
| `--//pkg:name=value`, `--//pkg:name:value`, `--//pkg:name`, `--no//pkg:name`, `--@dep//pkg:name=value` | build, run, test, coverage, cquery, aquery, ide, toolchain which | build setting declared in a `BUILD.csx` ([Project files](project-files.md#build-settings)); never takes a whitespace-separated value |
| `--remote-cache <url>` | build, run, test, coverage | the remote cache of this command, in place of `MODULE.csx`'s ([Remote cache](remote-cache.md)) |
| `--remote-executor <url>` | build, run, test, coverage | the REAPI executor of this command, in place of `MODULE.csx`'s |
| `--noremote` | build, run, test, coverage | neither a remote cache nor a remote executor |
| `--remote-download-outputs all\|toplevel` | build, run, test, coverage | which outputs of remote actions come to this machine; `toplevel` is the default |
| `--remote-jobs <n>` | build, run, test, coverage | how many actions run remotely at once; 64 by default |
| `--test-arg <argument>` | test, coverage | an argument after each test's own `Arguments`; may repeat |
| `--test-env NAME=value`, `--test-env NAME` | test, coverage | a variable for every test, set after the target's own `EnvironmentVariables`; `NAME` alone passes Tazel's own value, and nothing when Tazel has none. The variables Tazel sets for a test (`TEST_TMPDIR`, `HOME`, the shard variables and the others) are refused |
| `--test-filter <pattern>` | test, coverage | given to each test as `TESTBRIDGE_TEST_ONLY`, as Bazel does; runners that read it (GoogleTest, Catch3) run only the matching cases |
| `--test-timeout <seconds>` | test, coverage | one time limit for every test, its own `Timeout` included; or four, separated by commas, for small, medium, large and enormous tests without a `Timeout`, with `-1` for the default of a size |
| `--local-test-jobs <n>` | test, coverage | how many tests run at once on this machine, apart from `--jobs`, which counts build actions; a test tagged `exclusive` still runs alone |
| `--runs-per-test <n>` | test, coverage | each test runs `n` times (1 to 1000), and none comes from the cache; a test whose runs disagree is reported `FLAKY (runs disagree)` and fails, with each run's result in its log |
| `--since <commit>` | build, test, coverage, query | only the targets that a change since the commit can affect; see [Only What Changed](#only-what-changed) |
| `--print-command` | run | builds the program and says how to start it, without starting it |
| `--flaky-test-attempts <n>\|default` | test, coverage | how many attempts each test gets before it fails (1 to 10), as Bazel's `--flaky_test_attempts`; `default` gives three to a test marked `Flaky` and one to the rest. A test that passes on a later attempt is reported `FLAKY` and passes |
| `--test-output summary\|errors\|all\|streamed` | test, coverage | which test logs are printed: none, those of the tests that failed (the default), every one, or each line as it comes, with the tests run one at a time |
| `--test-summary short\|terse\|detailed\|none` | test, coverage | the table after the tests: a row for every test (the default), rows only for the tests that did not pass, every row with the file that keeps its log, or no table |
| `--test-keep-going`, `--notest-keep-going` | test, coverage | whether tests still start after one fails; the default keeps going. Under `--notest-keep-going` the tests not started are reported `NOT RUN`; the last of the two options wins |
| `--cache-test-results auto\|yes\|no`, `--nocache-test-results` | test, coverage | when an earlier pass stands for a run: `auto` (the default) unless the test is tagged `no-cache` or `--runs-per-test` asks for runs; `yes` for repeated runs too; `no` never, keeping the recorded passes as `--nocache` does. `--nocache-test-results` is `no`; the last of the two wins |
| `--test-failed-first` | test, coverage | the tests whose last run in this configuration failed start first, the rest after |
| `--test-only-failed` | test, coverage | only the tests whose last run in this configuration failed; a test that passes again leaves the list. The list is kept in `.tazel/state.sqlite3`, with the recorded passes |
| `--test-tag-filters <tags>` | test, coverage | tags separated by commas, as Bazel's `--test_tag_filters`: a test runs when it has one of the tags given without `-` (or any, when none is), and none of those given with `-` |
| `--test-size-filters <sizes>` | test, coverage | `small`, `medium`, `large`, `enormous`, separated by commas, as Bazel's `--test_size_filters`: a test runs when its `TestSize` is one given without `-` (or any, when none is), and none given with `-` |
| `--remote-required` | build, run, test, coverage | nothing runs on this machine: an action that would is `error[E0512]` |
| `--remote-instance-name <name>` | build, run, test, coverage | the REAPI instance name of the cache and the executor, in place of `Instance` of MODULE.csx |
| `--remote-header Name=Value` | build, run, test, coverage | a header sent to the remote cache and the executor; may repeat. `--remote-cache-header` sends one to the cache alone, `--remote-exec-header` to the executor alone. Names are letters, digits, `-`, `_` and `.`, sent in lower case; `authorization` (the `Token` of MODULE.csx), `grpc-*`, `*-bin` and the headers Tazel sets are refused |
| `--remote-timeout <seconds>` | build, run, test, coverage | the time limit of one call, 1 to 86400 seconds (`30` or `30s`); without it, 60 seconds for a REAPI or Redis call and 5 minutes for an HTTP request or an S3 call |
| `--remote-accept-cached`, `--noremote-accept-cached` | build, run, test, coverage | whether results are read from the remote cache; the last of the two wins. They never turn on what MODULE.csx's `Read = false` turns off |
| `--remote-upload-local-results`, `--noremote-upload-local-results` | build, run, test, coverage | whether results are written to the remote cache; the last of the two wins. They never turn on what MODULE.csx leaves off (`Write` is false by default) |
| `--remote-retries <n>` | build, run, test, coverage | how many more times a remote run that failed for the server's sake (unavailable, out of resources, a result that is not what was asked) is tried, 0 to 10; default 2. The waits grow from half a second fourfold, at most ten seconds |
| `--remote-local-fallback`, `--noremote-local-fallback` | build, run, test, coverage | whether an action whose remote runs all failed runs here; the default does. Under `--noremote-local-fallback` it fails, as a local action that failed would. `--remote-required` still refuses every local run |
| `--remote-cache-compression`, `--noremote-cache-compression` | build, run, test, coverage | whether blobs too large for a batch travel zstd-compressed (`compressed-blobs/zstd/`) when the REAPI server offers zstd; the default does, and the last of the two wins. Batched blobs, HTTP, S3 and Redis caches always travel as they are. Digests are always of the uncompressed bytes, and every download's SHA-256 is still checked |
| `--remote-default-exec-properties name=value` | build, run, test, coverage | a platform property of every remote action, under those the platform sets (its constraints, `ExecProperties`, `OSFamily`, `ISA`); may repeat |
| `--remote-max-connections <n>` | build, run, test, coverage | connections to one remote server at most, 1 to 1024 |
| `--remote-proxy <url>` | build, run, test, coverage | an `http://` or `https://` proxy for the remote cache and the executor, or `unix:/path`, the socket of a proxy on this machine that every connection goes through (not for `s3://`); Redis takes no proxy |
| `--remote-print-execution-messages failure\|success\|all` | build, run, test, coverage | which runs' messages from the executor are printed; `failure` by default, as Bazel |

Before 0.8.0 four of these options had other names: `--no-cache` (now `--nocache`), `--no-remote` (`--noremote`),
`--no-feature` (`--nofeature`) and `--remote-download` (`--remote-download-outputs`). The old names still work, with a
warning, until they are removed in Tazel 1.0.0.

The options for the compilers and the linker come after the target's own settings, so the command line wins where
the compiler takes the last flag, and they are part of the key of each action.

The platform comes from `--platform`, else from `tazel_options.txt`, else it is this machine's. `--jobs` and
`--keep-going` win over `Execution` of `MODULE.csx`.

## Checking the caches

`tazel cache validate` sorts the action records of `.tazel/state.sqlite3` into valid, stale and broken. A stale record
names an input that changed: that is how builds find what to run, not a fault. A broken one does not name its own
output, or that output is gone or changed while every input is as recorded, which means something touched the file
behind Tazel's back. The whole index is broken when it does not open as SQLite or has a schema this Tazel does not
read. A test result without its log and a compiled project file whose metadata does not read are broken too; each is
an `error[E0508]`, and the command exits 1. `tazel cache repair` removes what is broken, the files writes left half
done, the `*.action` files of Tazel 0.5.0 and earlier and the `testlogs/.passed/` files of 0.7.0 and earlier, and the
next build redoes them; it keeps stale records and
outputs.

A build that finds an index of another schema, or a file that is not a database, replaces it with an empty one and says
so: every action runs once, and nothing else in `.tazel` is touched. `--nocache` neither reads nor writes the index. It takes the module's state lock,
so it waits for a build that is running.

### The state lock

Commands that write a module's `.tazel/` hold an OS lock on it: `build`, `test`, `coverage`, `run` (until the program
starts), `clean` (not `--dry-run`), `fetch`, `vendor`, `package` and `cache repair`. A second one on the same module
says which process holds the lock (`another tazel (pid 4242, tazel build, since ...) is writing .../.tazel; waiting for
it to finish`) and waits; Ctrl+C stops the wait. The lock is `$TAZEL_HOME/Locks/state-<key>.lock`, where `<key>` is the
first 16 hexadecimal digits of the SHA-256 of the module root's canonical path. It is an OS lock (`flock` on Unix, a
share mode on Windows), released by the system when the process ends, so a crashed Tazel never leaves it held. Reading
commands (`query`, `log`, `trace`, `cache validate`, `trash list`) take no lock.

With `--remote` both read `MODULE.csx`. `validate` asks the remote cache for a key no action has: a 404 means it is
reached and lets this machine in, an error or no answer exits 1. A REAPI cache (`grpcs://`, `grpc://`,
`grpc+unix://`) is asked its capabilities first and must take SHA-256 digests, and action cache writes when `Write` is
true; the line it prints names the API versions, compression and whether it executes. A remote executor of
`Execution.Remote` must run actions with SHA-256 digests. A `SigningKey` with a `PublicKey` must sign what the
`PublicKey` verifies. `repair --remote`, for a cache that takes writes, plans `//...` for this machine's platform in
debug and stores again every result whose local record is valid and that the cache lacks or holds without a signature
the `PublicKey` takes; HTTP caches have no delete, so nothing is removed there.

## Recompile and nocache

| | default | `--recompile` | `--nocache` |
| --- | --- | --- | --- |
| compiling (C family), compiling and linking (zig) | when something changed | always | always |
| linking, archiving | when something changed | when an object came out different | always |
| plugin and custom build steps | when something changed | when something changed | always |
| local and remote action cache reads | as configured | none for compilations | none |
| action cache writes | as configured | as configured | none |
| test results | as configured | as configured | not read, not written |

Neither flag deletes a cache, changes `--jobs` or changes a key: a record written before is kept, and the next build
checks it against the files, as it checks every record. With both, `--nocache` holds. A test that fails under
`--nocache` keeps the pass recorded before it, since `--nocache` neither writes nor deletes cache records. The tag `no-cache` of a test keeps its meaning. Fetched modules are
fetched as always.

zig keeps what it compiled in a cache of its own: a forced zig action runs with an empty one in `.tazel/forced/`,
removed after, so it does compile; zig's global cache, of its standard library and of libc, is kept. A compiler that
caches by itself, such as ccache behind `cc`, is not bypassed.

## Message formats

`--message-format` chooses how Tazel prints its messages. `--color` and `--progress` change `rich-stdio` alone;
`--quiet` leaves out the status lines (`status` and `success`) in every format. What a command prints as its result,
such as the labels of `tazel query`, is an `output` message.

- `rich-stdio`: colours, tables and pictures of problems, drawn with Spectre.Console for a terminal.
- `script-friendly-stdio`: plain lines for scripts and logs. A message is one line that starts with a fixed word,
  and the lines it carries (a compiler's output, a test log, and the `command:`, `help:` and `here:` lines of the
  table below) follow it indented by two spaces. No colours, boxes or
  emoji, and nothing is wrapped. An `output` message is printed as it is; a table is tab-separated, its header first.

  | Message | Line |
  | --- | --- |
  | `status` | `INFO <text>` |
  | `action` | `DONE <description>` |
  | `action-failed` | `FAILED <description>`, then `command: <command line>` |
  | `error` | `error[<code>]: <message>`, then `help: <help>` |
  | `diagnostic` | `error[<code>]: <file>:<line>:<column>: <message>`, then `here: <label>` and `help: <help>` |
  | `warning` | `warning: <message>` |
  | `success` | `SUCCESS <message>` |
  | `test-plan` | `INFO tests to run or to look up: <number>` |
  | `test-started` | `STARTED <label>` |
  | `program` | `directory: <directory>`, `environment: <NAME=value>` for each variable, `command: <command line>` |
  | `test` | `PASSED`, `CACHED`, `FAILED`, `TIMED-OUT`, `FLAKY`, `FLAKY-FAILED`, `NOT-BUILT`, `BUILT-NOT-TESTED` or `NOT-RUN`, then `<label> <seconds> s` |
  | `test-summary` | `TESTS <passed> passed, <failed> failed, <total> in all` |
  | `test-log` | `LOG <label>` |
  | `explanation` | `<code> <title> (<file>)` |

- `jsonl` and `xml`: for programs. [Messages for Programs](messages.md) has every kind of message with its fields, and what may change.

## Builds, tests and runs

Each action is a command started directly, without a shell, in the root of the module, with a small environment:
`PATH`, the temporary directory, `HOME`, the SDK variables of macOS and Windows, and `LC_ALL=C`. Each action has a
record in `.tazel/state.sqlite3`; it runs again only when its command line, its environment, an input or an output
changed by content. The headers a compilation read come from its depfile. When a file is saved while an action reads it, the
build says so and keeps no record of that action, so the next build runs it again.

The programs count as well: the compiler, the archiver, and the linker that a compiler starts. Another version under the same
path, as a package manager installs it, compiles and links again. A program is told from another version of itself by its file
and by what it answers to `--version`, so the same version installed again changes nothing. A program that loads another build of
a library under the same version is not noticed; `tazel clean` helps there.

Outputs go to `.tazel/out/<platform>-<mode>/<fingerprint>/`. The fingerprint is 16 hexadecimal digits of the SHA-256
of what on the command line changes outputs: the platform, the mode, coverage, the features turned on and off, and the
option lists (`--compiler-options` and the others). `--jobs`, `--keep-going`, `--recompile` and `--nocache` leave it
alone. A build with other features or options therefore writes beside the last one instead of over it, and switching
back finds the old outputs current. `.tazel/out/<platform>-<mode>/current` points to the configuration of the last
successful build of that platform and mode: a symbolic link on Unix, replaced atomically, and a directory junction on
Windows. It is for people and scripts, such as `.tazel/out/linux-amd64-debug/current/app`. An action that reads or
writes a path through it is an error, and where the file system makes no links the build prints the real directory
instead. `tazel clean` removes every configuration.

Only the final artifacts are there: programs, libraries, the outputs of steps, and the runfiles, test logs and coverage
report of the configuration. Each compilation has a private directory of its own,
`.tazel/build/<platform>-<mode>/actions/<action-id>/`, with the object file in `out/`, the depfile in `deps/` and, in
`logs/output.txt`, the command line, exit status and output of its last run. The ActionId is the SHA-256 of the
target's label, the action's kind and the object's logical path in the configuration, so it stays the same while
sources change and differs between configurations. Nothing outside Tazel reads these directories, and an action reads
another's object only through the link or archive that declares it.

Between commands Tazel keeps the actions of the module as a Cadre Celeste graph in `.tazel/graph/graph.sqlite3`. An
action depends there on its command line, directory and environment, on the actions it reads, and on every file it read
(its inputs and the headers its depfile names) or wrote, and on the programs that made its outputs. A file is checked by its stamp, and read only when the stamp
moved: size and modification time everywhere, and on Linux and Windows also its change time and its identity (device
and inode, volume and file index), so `cp -p`, `touch -r` or a file replaced by another is noticed too. A file
changed in the two seconds before it was checked is read the next time whatever its stamp says. An action whose dependencies are all unchanged is current without a file being read, and the build says
how many were. An action that runs again and writes the same bytes changes nothing above it, so a link after an
identical object does not run. Where the graph does not know an action, the record in `.tazel/state.sqlite3` decides
as before. `--nocache` and a module without a local cache neither read nor write the graph, and `tazel clean`
removes it. A graph of another Tazel, or one that does not open, is replaced by an empty one with a status line. An
action that no command asked for in 30 days leaves the graph when it is saved, with its key and the files only it
depended on, so the actions of other configurations and of removed targets do not pile up. `tazel dump
--cadre-celeste=summary|count|deps|rdeps|value` shows this graph as the last build saved it, narrowed by `--filter` to
the node keys the expression matches (`action:`, `actionkey:`, `file:`); `funcgraph` and the `active-dirs` views say
that the graph of builds does not keep such nodes yet.

Before any action runs, the build checks its outputs. Two actions that write the same file, two outputs whose paths
differ only in case (on every host, so a module builds alike everywhere), and an output inside another output are each
an error that names both actions, and nothing runs.

A test runs in its runfiles directory, `<program>.runfiles`, where its `RuntimeData` is at its path in the module. Its
environment is `PATH`, its `InheritedEnvironmentVariables`, `TEST_TMPDIR`, `TEST_SRCDIR`, `TEST_TARGET`, the shard
variables, `XML_OUTPUT_FILE`, `BAZEL_TEST=1` and its `EnvironmentVariables`. The last two are the names that frameworks know
from Bazel: GoogleTest and Catch3 write their cases to that file, as JUnit XML, and run only their shard. Its log is `testlogs/<key>/test.log` in the configuration directory, beside
a `label` file; the key is the label made readable followed by 16 hexadecimal digits of the SHA-256 of the label, so
`//a_b:c` and `//a:b_c` never share one. `tazel log what-ran` lists the runs of every configuration, and the
actions of the last build, newest first. `waited` says how long one was ready and waited: an action for one of `--jobs` or
for the load under `--cpu-load-scheduling` and `--memory-load-scheduling`, a test for one of `--local-test-jobs` and its
`Resources`. A test tagged
`exclusive` runs alone.

A test that passed is not run again while what it runs with is the same: its program and the shared libraries
beside it by content, its data, arguments and environment, its shards, timeout and retries, and the platform and mode.
It shows as `PASSED (cached)` with the log of its last run. A test tagged `no-cache` runs every time, a flaky pass is
not remembered, and `tazel coverage` runs every test.

`tazel run` runs the program in its runfiles directory with Tazel's environment and the program's
`EnvironmentVariables`, its `Arguments` and what follows `--`, and returns its exit status. With `--print-command` it
builds the program and prints its directory, its command and the variables it gets besides those of Tazel, so that an IDE
can start it in its debugger. With `--message-format=jsonl` that is one [`program` message](messages.md#kinds-and-fields).

## tazel_settings.txt

`tazel_settings.txt` replaces both `tazel_options.txt` and `tazel_envs.txt` using Tazel's INI settings syntax (`Canonique.Tazel.INI`): case-sensitive `True`/`False` booleans, comments, and explicit sections. A comment begins with `#`, or with `;` at the start of a line; after a value, `;` belongs to it:

```ini
[Sandbox]
Enabled=False
Network=False

[Compilation]
Platform=linux-amd64
SourceDigests=False
WorkingSet=src/app

[Compilation.LocalResources]
CPU=host-cpus-1
Memory=host-ram*0.67

[Customize]
MessageLanguage=Auto
Color=Auto
Progress=Auto
Verbose=False
Quiet=False

[DotNET]                # user layer ($TAZEL_HOME/User/tazel_settings.txt) only
GCHeapHardLimit=512M
GCSettings.LatencyMode=Interactive

[Daemon]                # user layer only
AutoStart=True
CompileOnSave=False
IdleMinutes=180
MaxHeap=2G

[Trash]                 # user layer only
MaxAge=30
MaxSize=10240M

[SetShellOutputs]       # user layer only; also .OnlyUnix, .OnlyLinux, .OnlyMacOS, .OnlyWindows
GitRev="git rev-parse --short HEAD"

[SetEnvironment]
ExampleVersion="0.1.0"
ExampleRev.GetShellOutput=GitRev
```

- **Important — `[SetEnvironment]` is NOT OS/shell environment variables:** entries in `[SetEnvironment]` define Tazel script values read exclusively by `GetEnvironment.From("<Name>")` inside `MODULE.csx` and `BUILD.csx`. They are **never** exported as operating-system or shell environment variables (`Environment.GetEnvironmentVariable`, `getenv`, `$VAR` in shells, compilers, tests, or child processes). To pass real OS environment variables to a test or run target, use `EnvironmentVariables` in `BUILD.csx` or `--test-env`.
- **User-only sections:** `[DotNET]`, `[Daemon]`, `[Trash]`, and `[SetShellOutputs*]` are permitted only in `$TAZEL_HOME/User/tazel_settings.txt` and are refused in project or directory layers so untrusted repositories cannot alter runtime/daemon limits or execute host shell commands.
- **Layering:** lowest to highest: `$TAZEL_HOME/User/tazel_settings.txt`, parent directories, `$TAZEL_HOME/Projects/<key>/tazel_settings.txt`, and the current directory. `[Sandbox] Enabled=True` in any layer cannot be disabled by a higher layer. `[DotNET]` settings are pre-read by the native client before CLR startup so `GCHeapHardLimit` takes effect cleanly.
- **Sizes:** `B`, `K`, `M`, `G` or `T` follow the number (KiB and up), and a number without one is in bytes. `trash-max-size`
  was in MiB, so `trash-max-size: 10240` becomes `MaxSize=10240M`; `[Trash] MaxSize` is `0` or at least `1M`.
- **CLI management:**

```text
tazel settings validate [<file>] [--user | --project | --local]
tazel settings what-is <section | Section.Key>
tazel settings get [<section | Section.Key>] [--user | --project | --local]
tazel settings edit <section> --properties=Key=Value[,+Key=Value,-Key,-Key=Value] [--user | --project]
tazel settings delete <section | Section.Key> [--user | --project]
```

## tazel_options.txt (legacy)

```text
# comment
<# comment #>
sandboxing-with-microvm: false;
microvm-network: false;
microvm-memory: 2048;     # MiB, or "auto"
microvm-cpus: "auto";
platform: linux-amd64;
dotnet-settings: [ "GCHeapHardLimit=512M" 'GCSettings.LatencyMode=Interactive' ];
local-resources: [ "CPU=host-cpus-1" "Memory=48G" ];
source-digests: false;    # true: a debugger sees that a source has changed
start-daemon: true;       # only in $TAZEL_HOME/User/tazel_options.txt
trash-max-age: 30;        # days; only in $TAZEL_HOME/User/tazel_options.txt
trash-max-size: 10240;    # MiB; only in $TAZEL_HOME/User/tazel_options.txt
```

`trash-max-age` and `trash-max-size` steer the automatic Trash GC. After a successful `build`, `run`, `test`,
`coverage`, `fetch` or `vendor`, at most once a day and only when no other Tazel is collecting, Tazel removes Trash
entries older than `trash-max-age` days, then the oldest while the Trash holds more than `trash-max-size` MiB. The GC
never changes the command's result. Only the user's own file may set these two; a project that sets them is refused.

Configuration comes in layers, lowest first: the user's (`$TAZEL_HOME/User/`), every directory above the current one,
the farthest first, this machine's settings of the project (`$TAZEL_HOME/Projects/<key>/`, outside the module), and the
current directory; the command line is above them all. Each option comes from the highest layer that sets it, an
explicit `false` or `auto` as much as any value; `dotnet-settings` and `local-resources` merge name by name; a sandbox asked for in any layer
stays asked for. The project key is the module root's canonical path made readable (`-home-ada-src--app`) with the
first 16 hexadecimal digits of its SHA-256 after it, so every directory of a module shares one, and `identity.txt` in
its directory holds that root; a directory there of another root is refused.

`tazel_custom.txt` takes the same layers, a command of a higher layer replacing the one of the same name.
`tazel_envs.txt` too, for the main module only, around its root; a module it depends on takes its own file alone.

```text
tazel options validate [--user | --project | --local]
tazel options get <setting> [--user | --project | --local]
tazel options what-is <setting>
tazel options update <setting> <value> [--user | --project] [--create]
tazel custom-cmds validate [--user | --project | --local]
tazel envs validate [--user | --project | --local]
```

`validate` reads each layer, or the one a flag names, and runs nothing. `get` prints the value that holds and the file
it came from. `update` replaces the value where it stands, or adds the entry, and keeps the rest of the file,
comments too; it writes beside the file and moves it into place under a lock, needs `--create` for a file that is not
there, and leaves an option set inside `.if` or in an included file for you to edit.

With `sandboxing-with-microvm: true`, `tazel custom` runs in the [MicroVM](microvm.md). The other commands that would run what a
project brings, such as `build`, `run`, `test` and `package`, cannot do so yet, and stop rather than run it on this machine.

## The .NET runtime of Tazel

`--dotnet-settings` and `dotnet-settings: [ ... ];` of `tazel_options.txt` set the .NET runtime of the Tazel process
that runs the command, and nothing else: not what it builds, tests or starts, and not `--jobs`. A setting not given
is left to .NET; nothing is kept for a later command.

```text
tazel build //... --dotnet-settings=GCHeapHardLimit=512M,GCSettings.LatencyMode=Interactive
tazel build //... --dotnet-settings GCHeapHardLimit=512M --dotnet-settings:ThreadPool.MinWorkerThreads=8
tazel dotnet get GCHeapHardLimit
tazel dotnet what-is CLI
```

| Setting | Value |
| --- | --- |
| `GCHeapHardLimit`, `GCHeapHardLimitSOH`, `GCHeapHardLimitLOH`, `GCHeapHardLimitPOH` | bytes, with `B`, `K`, `M`, `G` or `T` (KiB and up) |
| `GCHeapHardLimitPercent`, `GCHeapHardLimitSOHPercent`, `GCHeapHardLimitLOHPercent`, `GCHeapHardLimitPOHPercent` | a whole percentage |
| `GCSettings.LatencyMode` | `Batch`, `Interactive`, `LowLatency` or `SustainedLowLatency` |
| `ThreadPool.MinWorkerThreads`, `ThreadPool.MaxWorkerThreads`, `ThreadPool.MinCompletionPortThreads`, `ThreadPool.MaxCompletionPortThreads` | a whole number |

- An entry is split at its first `=`. The option takes `=`, `:` or a space before its value, a comma-separated list
  in each form, and repeats; `\,` is a comma of a value. The file's settings come first and the command line's after
  them, and the last of a name wins.
- The whole set is checked before any of it is applied. Two ways of saying one limit are refused rather than one of
  them ignored: `GCHeapHardLimit` with `GCHeapHardLimitPercent`, a limit of the whole heap with limits per object heap,
  or limits per object heap in bytes and in percent. Limits per object heap need SOH and LOH (POH may be left out);
  their percentages are each below 100, and so is their sum. A minimum of threads is at most their maximum.
- Heap limits go to `AppContext.SetData`, then `GC.RefreshMemoryLimit()` once; a limit below what the process has
  committed is refused by .NET, and that is `error[E0506]`, as is a latency mode or thread count .NET does not take.
- `tazel dotnet get <setting>` prints what the process has: the GC's own report, or `default` where it reports none,
  and for heap limits the memory available to the GC. `tazel dotnet what-is <term>` explains GCHeapHardLimit, RyuJIT,
  .NET, CLI (the Common Language Infrastructure), CIL, CLR, C++/CLI, C#, WorkstationGC, BackgroundGC, daemon, CTS,
  VES and ECMA-335, offline.
- `tazel dotnet daemon start|restart|terminate|kill` manages the persistent .NET daemon of this installation and user.
  `terminate` lets the running command finish (waiting up to 60 seconds); `kill` stops immediately.

  `build`, `test` and `query` run in the daemon, which keeps what the last ones learned of the module in memory, and the first of
  them starts it. That one takes a little longer, and the next ones start much faster. Their output and exit status
  are the same, Ctrl+C cancels them (the third press does not wait for the daemon), and they see the environment and the
  directory of the terminal they are typed in.

  These run in a process of their own, as every other command does:

  - a `query`, or a command in another module, while the daemon is at work. A `build` or `test` of the same module says that it waits.
  - a command with `--dotnet-settings` or `--io-priority`, and all in a module whose `tazel_options.txt` has `dotnet-settings`.
  - a command under `sudo` or `nice`: the daemon has the user and the priority it was started with. Its tools have its other limits
    too (`ulimit`, `umask`, control group), and not those of the terminal.

  The daemon is not started where the variable `CI` is set to anything but `0` or `false`, since a job runs few commands. `start-daemon: false;` in
  `$TAZEL_HOME/User/tazel_options.txt` keeps commands from starting it for good:

  ```text
  tazel options update start-daemon false --user --create
  ```

  When it does not start, the command says why and runs without it, and none is started until a day later. `tazel doctor` and
  `tazel log daemon` tell how it is. A daemon of another version of Tazel is replaced, and one whose Tazel is removed ends.

  **Compile on save:** with `CompileOnSave=True` in `[Daemon]`, the daemon compiles when a file is saved, so the result is often there
  when you type `tazel build`. It builds what the last `build` or `test` built, with the same options, 300 ms after the last save.

  ```text
  tazel settings edit Daemon --properties=CompileOnSave=True --user
  ```

  - A command does not wait for it. It takes over the compilers that already run for it, and ends those it does not need.
  - It prints nothing and runs no tests. What fails is tried again by the next command, which shows the errors.
  - It has half of the jobs of a normal build, and does nothing on battery.
  - It starts after the first `build` or `test`, and not after one with `--nocache` or `--recompile`. `tazel log daemon` says what is watched.

  | Variable | Default | |
  | --- | --- | --- |
  | `TAZEL_DAEMON` | `auto` | `auto` is as said above, `start` starts one in CI and against `start-daemon` too, `off` never uses one |
  | `TAZEL_DAEMON_IDLE_MINUTES` | `180` | when an idle daemon ends; `0` is never |
  | `TAZEL_DAEMON_MAX_HEAP` | `2g` | its limit for managed memory |
  | `TAZEL_DAEMON_DIR` | `$TAZEL_HOME/Daemon` | where its socket is; only the user may enter it |

## .tazelignore

```gitignore
*.tmp
**/generated/
!important.log
regex:^src/.*\.generated\.cpp$
!regex:^src/required\.generated\.cpp$
```

A `.tazelignore` holds gitignore rules: comments, `*`, `**`, `?`, `[...]`, anchoring with `/`, a trailing `/` for
directories, `\` escapes, `!` negation, trailing spaces dropped unless escaped, the last matching rule deciding, and
nothing inside an ignored directory brought back. A file applies to its directory and below, after the files above
it. `regex:` and `!regex:` take a .NET regular expression over the path relative to the file's directory, with `/`
between its parts; it must compile and finish within a second on a path. `include:`, `import:`, and `pragma:` directives
were removed in Tazel 0.9.0 and fail with a diagnostic when present. A gitignore rule that starts with one of these
prefixes takes a backslash: `\regex:name` or `\include:name`. A `.gitignore` is not read.

The rules apply to package discovery, `//...` and the other patterns, source globs and module archives. A path or a
label named explicitly is never ignored: a package that `Depends` or the command line names is loaded from its own
directory, without searching ignored ones, and patterns still leave it out. Hidden directories, `.tazel` among them,
are left out before any rule.

```text
tazel ignore validate [<file>]          # every .tazelignore of the module (or an explicit file)
tazel ignore why build/app.o            # the rule, file, and line that ignores or keeps a path
tazel ignore new --from=.gitignore      # ./.tazelignore from a gitignore file, never over one
tazel ignore add '*.log'                # appended to ./.tazelignore unless it is there already
tazel ignore delete '*.log'             # every line that is the pattern as written
```

## External tools

```text
tazel tool launch <name> [arguments]
TAZEL_TOOL_EXECUTABLE=bin/formatter tazel tool launch formatter --check src/
tazel tool create-wrapper <name> [-o <dir> | --output-dir <dir>]
```

`tazel tool launch` runs the program `TAZEL_TOOL_EXECUTABLE` names when it is set, absolute or from the current
directory, and nothing else then: an empty value, a missing file or one this user may not run is an error. Otherwise
it runs the first `tazel-<name>` of `PATH` this user may run (on Unix by `access(X_OK)`, on Windows by `PATHEXT`),
skipping empty entries, `.`, relative entries and the current directory, and searching nowhere else. Every argument
after the name reaches the tool as written, empty ones, `--` and `--help` too. The tool runs as a process of its own,
in this directory, with this environment and terminal, and its exit status is Tazel's; with
`sandboxing-with-microvm` it does not run. On Windows a batch file runs through `cmd.exe` with each argument quoted;
an argument holding `"`, `%` or a line break is refused, since `cmd.exe` would change it.

`tazel tool create-wrapper` writes `tazel-<name>` (`tazel-<name>.bat` on Windows) into an existing directory, the
current one by default. It runs `<name>` with its arguments, `exec <name> "$@"` or `<name> %*`; Tazel never overwrites
a file, runs the wrapper or changes `PATH`. A name is a letter or digit, then letters, digits, `.`, `_` and `-`.

## Directives of the text files

`tazel_options.txt`, `tazel_custom.txt` and `tazel_envs.txt` share one grammar: besides their entries they take
directives, lines that start with a dot and need no `;`.

```text
.pragma once
.import <security.options.txt>
.include "config/build.options.txt"
platform: linux-amd64;
.if target_system.os == "linux" && !defined("CI")
    microvm-memory: 4096;
.elif host_system.os == "macos"
    microvm-memory: 2048;
.else
    microvm-memory: auto;
.end
```

- `.include "file"` reads a file in this place, as if its text stood here; the path is relative to the directory of the
  file that names it. `.include <file>` reads one below `$TAZEL_HOME/Include/Options/` (`Custom/`, `Envs/` for the
  other two files), and may not leave it, through `..` or a link. `TAZEL_HOME` is `$HOME/.Tazel`, or
  `%APPDATA%\Tazel` on Windows, when it is not set; set, it must be an absolute path.
- `.import` does the same, once: a file already read is not read again, and an imported file is not included again
  either. `.pragma once`, first in a file, says the same of the file itself. A file that includes itself otherwise is
  an error that shows the chain.
- Paths are taken as written: no wildcards, no URLs, no environment variables; a quoted path is not absolute. The
  name of a file does not matter; `.options.txt`, `.custom.txt` and `.envs.txt` are the custom.
- `.if`, `.elif`, `.else` and `.end` choose the first branch whose condition holds. A branch not taken is read, so its
  mistakes are found, but its includes are not opened. A condition takes `true`, `false`, strings in any of the three
  quotes, `==`, `!=`, `!`, `&&`, `||` and parentheses, and:

  | Name | Value |
  | --- | --- |
  | `host_system.os`, `target_system.os` | `linux`, `windows`, `macos`, `freebsd`, `openbsd`, `dragonfly` |
  | `host_system.arch`, `target_system.arch` | `amd64` or `aarch64`, on every system |
  | `host_system.abi`, `target_system.abi` | `gnu`, `musl`, `msvc` or `default` |
  | `host_system.platform`, `target_system.platform` | the platform's name, as `--platform` takes it |
  | `defined("NAME")` | whether the environment variable is set |
  | `env("NAME")` | its value, `""` when it is not set |

  A condition runs nothing; the environment is read once for the whole command.
- `tazel_options.txt` is read twice. First, without the branches that depend on `target_system`, which choose the
  platform: `--platform`, else the file's `platform`, else this machine's. Then everything is read for that platform.
  A `platform` inside a condition on `target_system`, or in a file such a branch includes, is an error.
- Includes nest 64 deep, `.if` blocks 64 deep, and one configuration reads at most 4,096 files and 1,000,000 tokens.
  The last entry of each file may leave out its `;`. An error in an included file is shown in that file.

## tazel_custom.txt

```text
build-no-cache: ("tazel" 'build' `--nocache`);
fetch:
    ("cargo" "fetch")
    ("tazel" "fetch");
npm-dev-sh: s('npm dev');
build with: ("tazel" "build" <1> <2>);
```

A command is a name of one or more words, a colon, and steps that run in order until one fails. `("program" "arg")`
starts a program directly; `s("line")` gives one line to the shell (CMD on Windows, `sh` elsewhere). Strings take
double quotes, single quotes or backticks and have no escapes. `<N>` is the Nth argument after the name, `<*>` all of
them. The longest name that fits the command line wins, and `--` ends the name. Each command ends with `;`, which the
last one in the file may leave out, as may the last option of `tazel_options.txt` and the last value of
`tazel_envs.txt`.

## Only What Changed

```sh
tazel test //... --since main
```

Of the targets that the labels name, this takes those that a change can affect. A change is what differs between the commit that `main` and
`HEAD` have in common and the files as they are now, committed or not. It helps most in CI, where a fresh machine has no cache.
`tazel query //... --since main` prints the same targets.

| What changed | What is taken |
| --- | --- |
| a file that a target lists, or that one of its files leads to by `#include`, `@import` or the like | the target and all that depend on it |
| `BUILD.csx`, or a file that is gone | all targets of the package and what depends on them |
| `MODULE.csx`, `LOCK.sqlite3`, a settings, registries or ignore file, `vendor/`, a file that `MODULE.csx` names, a submodule | everything |
| `BUILD.csx` of a package with toolchains, platforms or build settings | everything |
| anything else, such as a `README.md` | nothing |

Nothing is compiled to find this out, so Tazel takes more when it cannot tell: every file that a name could stand for, each
target with an `#include` of a macro, and each package whose `BUILD.csx` reads files itself. Tazel says how many targets it
took, and why when it took all. With none, the command ends with 0. What is not in Git is not seen: an ignored file, a
compiler that was updated, a variable of the environment.

A shallow clone may not reach the commit in common, which is an error. `actions/checkout` gets the whole history with
`fetch-depth: 0`.

## Queries

`tazel query` reads the project files alone: target patterns, `deps(x)`, `deps(x, depth)`, `rdeps(u, x)`,
`rdeps(u, x, depth)`, `kind(k, x)` (the kind is `CC.StaticLibrary`, `Zig.Test`, and so on), `tests(x)`, and `+`, `-`,
`^` or `union`, `except`, `intersect`, with parentheses. An operator stands apart, with spaces around it, as a label
may hold `-` and `+`. `--output label_kind` prints the kind before each label.

```text
tazel query 'deps(//app:greeter)'
tazel query 'rdeps(//..., //core:core)' --output label_kind
tazel cquery '//...' --platform linux-aarch64
tazel aquery //core:core
```

`tazel cquery` leaves out what does not build for the platform of the command and prints each target with its
configuration, such as `//:app (linux-amd64-debug)`. A dependency that `Exec` or `OnPlatform` moves to another
configuration is printed with that one, so a target is listed once for each configuration it has in the graph of the
targets the expression names. `tazel aquery` prints each action of the targets: what it runs, reads and writes; nothing
runs.

## Coverage

`tazel coverage` builds the tests and what they use with `-fprofile-instr-generate -fcoverage-mapping` into
`.tazel/out/<platform>-<mode>-coverage/<fingerprint>/`, runs them with `LLVM_PROFILE_FILE` in their log directory, merges the
profiles with llvm-profdata and writes `coverage/coverage.lcov` in the configuration directory with llvm-cov, with a
summary; `.tazel/out/<platform>-<mode>-coverage/current/coverage/coverage.lcov` reaches the last one. It needs clang;
llvm-profdata and llvm-cov are taken beside clang, else from PATH. Zig tests run without coverage.

## Tazel Portal Registry

**The Tazel Portal is not open yet; it comes after 1.0.** Until then a dependency comes from a registry of
[`tazel_registries.txt`](#tazel_registriestxt) or is a `LocalModule`, and a plugin is a `LocalPlugin`. Tazel asks nothing of the
portal, and stops with an error that says so when a module could come from it alone.

A dependency `Module.From(new() { Group, Name, Version, Alias })` comes from Tazel Portal Registry, at
`https://registry.tazel.net` (or another configured registry in `tazel_registries.txt`). Its `Version` is a NuGet version or range
([Project files](project-files.md)). The Z3 resolver is the only one: it reads the manifest of every module the
requests reach, `<group>/<name>/versions/<version>/manifest.json`, and chooses as few modules as possible, then the highest
version of each in `group:module` order, among the versions every request and every chosen version's dependencies
allow; a yanked version takes part only when `LOCK.sqlite3` already holds it. A build uses `LOCK.sqlite3` as it is
while it matches `MODULE.csx`, reading no manifest; otherwise it resolves and writes it, with the SHA-256 of each
manifest and archive. `--locked` and `--frozen` refuse a lock that does not match instead, `tazel mod resolve`
writes it the same way, and `tazel update` resolves again to the newest versions the requests allow. Each archive is
checked against the SHA-256 in its manifest and in the lock, and unpacked once below `.tazel/external`; one that is not
the locked one is an error, from a registry and from `vendor/` alike. `tazel vendor` copies the versions
that are used into `vendor/`, which has the layout of a registry, and resolution and fetching read `vendor/` first, so a module with it builds offline.

The registries are those of [`tazel_registries.txt`](#tazel_registriestxt) by their priority (the module's, else the user's,
else the built-in `portal-registry`). A module comes from the highest-priority registry that has its index; only an index
that is not there (across all mirrors of that registry) sends Tazel to the next one. Any other answer is an error naming the registry, never a fallback to a lower registry: 401 and
403 ask for credentials, other 4xx answers stop, and a timeout or a 5xx is retried twice with backoff before moving to the next mirror or stopping
(connecting may take 10 s, a request 30 s). `Registry =` in `Module.From` asks that registry alone, and two different
pins of one module are refused. The lock records each module's registry name. A registry's token is read from
`TAZEL_REGISTRY_<NAME>_TOKEN` first, or else from the system keyring (`tazel login [--registry <name>]` / `tazel logout [--registry <name>]`,
keyed by registry name and canonical mirror set so changing an address never reuses an old token; without `--registry`, the enabled registry
with the highest `Priority > 0` is chosen; directory registries need no token; headless sessions without a keyring refuse to write a
plaintext file and name `TAZEL_REGISTRY_<NAME>_TOKEN`; when a keyring is there and does not answer, a 404 stops the command, since the
registry may have the module for those who sign in), and sent as a bearer token (never forwarded across redirects). Credentials are
forbidden in `tazel_registries.txt`. Indexes and manifests from HTTPS are kept in
`$TAZEL_HOME/Cache/registries/<key>/` (keyed by the registry name and canonical sorted mirror set), an index with its ETag, which is revalidated with `If-None-Match` on each resolution, and
read without asking under `--offline`.

## tazel_registries.txt

Where modules and plugins come from. The file stands beside `MODULE.csx`, or in `$TAZEL_HOME/User/` for all projects of a user; the first
one found counts alone.

```ini
[ours]
Mirror=https://registry.example.com
Doc="Internal company registry"
Priority=100
Groups=com.example.*
Groups=org.example.*

[replicated]
MirrorList=registries/replicated.list
Priority=50

[trial]
Mirror="https://trial.example.com"
Priority=0        # asked only when a module names it

[portal-registry] # built in; without the section it is as here
Enabled=True
Priority=1
```

- **`Mirror`** or **`MirrorList`** is required (mutually exclusive), except for `portal-registry`, which has neither.
  - **`Mirror`** takes one address (cannot be repeated):
    - `https://`, without a query, a fragment or a password.
    - `file:///home/user/registry`, or `file:///C:/registry`, a directory of this machine. An address with a host, such as
      `file://server/share`, is refused, since opening one can send a user's credentials to that server.
    - `../registry`, `./registry`, or `registries/local`, relative to the directory of the file. In a module's own file that is the better one, because an
      absolute path is right on one computer only.
  - **`MirrorList`** names a local file (recommended: `registries/<name>.list`, resolved from the directory of `tazel_registries.txt`) containing one mirror address per line in FIFO priority order. `#` and `;` start comments at the beginning of a line only; trailing text after an address is an error.
- **`Doc`** is an optional single-line description printed by `tazel registries what-is <table>`.
- **`Priority`** is a number from 0 to 100, and required. The registry with the highest one is asked first, and no two enabled registries have the
  same. One with 0 is never chosen by itself, only when `Module.From` names it with `Registry =`; more than one may have 0.
- **`Enabled`** is case-sensitive `True` or `False`, and `True` when it is left out.
- **`Groups`** names groups that come from this registry and from no other, even when a module is missing there. So nobody can
  put a module of the same name into a registry that is asked later. `com.example.*` is `com.example` and all below it,
  `com.example` that group alone, and the closest entry counts. It may be repeated. A registry that is off keeps its groups.
- A value may stand in single or double quotes (`"..."` supports `\"` and `\\`, `'...'` is raw), and spaces around `=` do not matter. `#` starts a comment at the start of a
  line or after a space.

Manage `tazel_registries.txt` and mirror lists directly from the CLI without losing comments or ordering:

```sh
tazel registries validate [<file>] [--user]
tazel registries what-is <property|table> [--user]
tazel registries new ours --properties=Priority=50,Mirror=https://registry.example.com [--user]
tazel registries edit ours --properties=Priority=100,-Mirror,+MirrorList=registries/ours.list [--user]
tazel registries rename ours team [--user]
tazel registries delete team [--user]
tazel registries mirrorlist validate registries/ours.list
tazel registries mirrorlist new registries/ours.list --mirrors=https://eu.example.com,https://us.example.com
```

A registry has the same files behind HTTPS and in a directory, so a directory can be copied to a web server as it is. The names
of the archives come from the manifest:

```text
com.example/json/index.json
com.example/json/versions/1.4.2/manifest.json
com.example/json/versions/1.4.2/com.example.json-1.4.2.tazel.tar.xz
```

A directory is read where it is, also with `--offline`, and nothing of it is kept in the cache. When it is not there, or a file in
it is a symbolic link or cannot be read, that is an error, and Tazel does not go on to the next registry.

`tazel log registries` shows what counts. Tazel 0.8 and older wrote this file as a numbered list; Tazel shows such a file in the
new form.

## Pushing a module

`tazel push` puts the module of the current directory into a [registry](#tazel_registriestxt) that is a directory. A registry
behind HTTPS is such a directory on a web server: push where the directory is, and copy it there.

```sh
tazel push --registry ours              # check, build, test and push
tazel push --registry ours --dry-run    # everything but writing into the registry
```

Without `--registry` it is the registry whose `Groups` have the group of the module, else the enabled one with the highest
`Priority` above 0. Tazel names the registry and its directory before it does anything. When the registry can only be read,
it stops and names those that can be written, and never goes on to another by itself.

`MODULE.csx` has to say that the module may be pushed, and what it is:

```csharp
module = Module.Define(new() {
    Group = "com.example",
    Name = "json",
    Version = "1.2.0",
    Description = "Reads and writes JSON.",
    Authors = ["Jane Doe"],
    License = "MIT",                                  // or LicenseFile = "LICENSE"
    Homepage = "https://example.com/json",            // optional
    GitRepository = "https://example.com/json.git"    // optional
});

moduleArchive = ModuleArchive.Define(new() { Push = true });
```

These checks come first, in this order. The first that fails ends the command, and nothing is written.

1. **The module:** everything that is missing in `MODULE.csx` is named at once. A module with a `LocalModule` cannot be
   pushed, since nobody else has that archive. Neither can a version that the registry has: a pushed version never changes.
2. **The lockfile:** `LOCK.sqlite3` is there and fits `MODULE.csx`.
3. **The files:** the archive holds no compiled file, and in a Git repository every file of it is committed as it is.
   `--allow-dirty` lets others through, and the SBOM then names no commit.
4. **The archive:** it is unpacked into an empty directory, and `tazel build //...` and `tazel test //...` run there in release.
   That finds a file that `Exclude` leaves out by mistake. `--noverify` leaves this step out, for a CI that has just done it.

Then the version is written: the archive, its CycloneDX SBOM and `manifest.json`, and last its line in `index.json`. A push that
breaks off shows nobody a version that is not whole.

### Taking a version back

A pushed version never changes and is never removed, since builds that use it would break. A broken one is marked instead:

```sh
tazel yank com.example:json@1.4.2 --reason "Crashes on start"
tazel yank com.example:json@1.4.2 --undo
```

Tazel no longer chooses the version, except for a module that has it in `LOCK.sqlite3` already. Such a build goes on. It warns
with the reason when Tazel reads the registry, which is when it resolves or fetches modules; a build that has everything asks no
registry and says nothing. `tazel update` takes another version, when one fits. The registry is chosen as for `tazel push`.

The files stay in the registry. A secret that got into an archive has to be replaced where it is used: taking the version back
does not take back the copies.

## Working without a network

`--offline` keeps `build`, `run`, `test`, `coverage`, `dist`, `fetch`, `modules` and `update` from using a network. `--frozen` is
`--locked` and `--offline` together.

- **Modules** come from `vendor/`, from registries that are a directory, and from what is unpacked in `.tazel/external`. Indexes and
  manifests of other registries are read from the cache.
- **Toolchain archives and the MicroVM's image** have to be there already.
- **The remote cache and the executor are left out,** as with `--noremote`. `--remote-cache`, `--remote-executor` and
  `--remote-required` are an error beside it.
- What is missing is an error that names it. A build in CI that must not change the lock, and does use a remote cache, takes
  `--locked`.

`tazel fetch` gets the modules and plugins, and `tazel fetch --offline` says whether they are there. `tazel toolchain fetch` gets the
toolchain archives. What a program does that `run` or `test` starts is not Tazel's to say; the sandbox decides that.

## tazel_envs.txt

```text
# comment
<# comment #>

example-version: '0.1.0';
example-output: ("rustc" "--help");
shell-expansion: s(`$HOME`);
```

`tazel_envs.txt` sits beside the `MODULE.csx` of a module and names values that its `MODULE.csx` and `BUILD.csx`
files read:

```cs
using Canonique.Tazel.Dsl.Environment;

var exampleVersion = GetEnvironment.From("example-version"); // "0.1.0"; null for a name the file does not have
```

- It is read with the lexer of `tazel_custom.txt`: the same comments and strings; every value ends with `;`, which
  the last one in the file may leave out.
- A string is the value as written. `("program" "argument")` starts a program directly, each string one argument;
  `s("line")` gives one line to `/bin/sh` on Linux, macOS and the BSDs and to `cmd.exe` on Windows. Their value is
  what they print, less the line endings at its end. A program runs when its value is first asked for, once per
  command, in the root of the module with Tazel's environment; one that fails stops the project file that asked.
- A value is not an environment variable: it reaches no shell, no program Tazel runs and not Tazel itself; only
  `GetEnvironment.From` reads it.

## Errors

Every error has a code, `E` and four digits, written as `error[E0406]:`. An error in `tazel_envs.txt`,
`tazel_custom.txt` or `tazel_options.txt` shows where it is, the line, a mark under the problem, how to fix it, where
to read more, and a light line:

```text
✖ error[E0406]: expected ';' after the value of example-version
  ╭─[ tazel_envs.txt:1:25 ]
  │
1 │ example-version: '0.1.0'
  │                         ┬
  │                         ╰── a ';' goes here
  │
  ├─ 💡 help: end every value with ';': example-version: '0.1.0';
  ├─ 📖 more: tazel explain E0406
  ╰─ 🎭 Semicolons are small, but they hold this whole file together.
```

A terminal without Unicode gets the same picture in ASCII. Other errors say what went wrong, how to fix it where
there is a way, where to read more, and a light line too; the same problem always gets the same line.

`tazel explain E0406` prints what a code means with a fixed example; `tazel explain E0406 --long` says why and shows
the wrong text and the right one side by side. The first two digits say where an error comes from:

| Codes | From |
| --- | --- |
| `E00xx` | the text files: their comments, strings and placeholders |
| `E01xx` | the command line |
| `E02xx` | `tazel_options.txt` |
| `E03xx` | `tazel_custom.txt` |
| `E04xx` | `tazel_envs.txt` |
| `E05xx` | `MODULE.csx`, `BUILD.csx` and builds |
| `E06xx` | labels |

A code, once given, keeps its meaning.

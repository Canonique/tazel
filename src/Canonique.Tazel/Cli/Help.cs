// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Linq;

namespace Canonique.Tazel.Cli;

/// <summary>What <c>tazel help</c> prints: the general help or one command's, short or with <c>--long</c>.</summary>
internal static class Help
{
    private const string BuildOptions = """
        Options of build, run, test, coverage, cquery and aquery:
          --mode debug|release[,...]    debug (the default), release, or a comma-separated matrix list
          --platform <name>[,...]       the platform(s) to build for: built-in name(s), platform label(s) of the
                                        module, or MODULE.csx short name(s); default: tazel_options.txt, else
                                        this machine's
          --jobs <n>                    how many actions run at once; default: MODULE.csx, else the processors
          --io-priority normal|low|idle the I/O priority of Tazel and what it starts; default: normal
          --cpu-load-scheduling         start local actions by the machine's measured processor load
          --memory-load-scheduling      start local actions by the machine's measured memory in use
          --local-resources Name=Value  what local actions may use at once: CPU, Memory or a declared resource;
                                        CPU=host-cpus-1, Memory=host-ram*0.5, GPU=2 (tazel_options.txt too)
          --working-set <path>[,...]    what you work on, or auto for the packages asked for: Focus Celeste keeps only what
                                        its edits can change in memory; empty (--working-set=) takes back what was given
                                        before (no effect until the daemon keeps the graph between commands)
          --working-set-strict          fail on an edit outside the working set instead of loading the graph again
          --since <commit>              build, test and coverage: only the targets that a change since then can affect
          --source-digests              let Clang write a digest of each source into debug information, by which a debugger
                                        sees that a source has changed; then an edited comment compiles its file again
          --keep-going                  go on with what does not depend on a failed action
          --recompile                   compile every source again; links follow from what changed
          --nocache                     run every action and test; read and write no cache
          --feature <name>              turn a toolchain feature on for every target
          --nofeature <name>            turn a toolchain feature off for every target
          --compiler-options <option>   for every C, C++, Objective-C and Objective-C++ file
          --c-compiler-options <option> for .c and .m files
          --cpp-compiler-options <opt>  for .cpp, .cc, .cxx and .mm files
          --linker-options <option>     for every link
          --zig-compiler-options <opt>  for every zig command
          --//pkg:name=value            set a build setting declared in a BUILD.csx (also :value, bare Bool,
                                        --no//pkg:name, and --@dep//pkg:name=value; never whitespace-separated)
        A list of values goes after = or : without spaces (--feature=asan,lto); \, is a comma of a value.
        Remote options of build, run, test and coverage:
          --remote-cache <url>          the remote cache of this command: https:// (HTTP), grpcs:// (REAPI),
                                        s3://<bucket>[/<prefix>], redis:// or rediss://
          --remote-executor <url>       the REAPI executor of this command: grpcs://, grpc:// or grpc+unix://
          --noremote                    neither a remote cache nor a remote executor
          --remote-download-outputs all|toplevel
                                        which outputs of remote actions come here; default: toplevel
          --remote-jobs <n>             how many actions run remotely at once; default: 64
          --remote-required             nothing runs on this machine; an action that would is an error (E0512)
          --remote-instance-name <name> the REAPI instance name in place of MODULE.csx's Instance
          --remote-header Name=Value    a header sent to the cache and the executor; may repeat
          --remote-cache-header N=V     a header sent to the cache alone; --remote-exec-header to the executor alone
          --remote-timeout <seconds>    the time limit of one call; default: 60 (REAPI), 300 (HTTP)
          --noremote-accept-cached      read no result from the remote cache
          --noremote-upload-local-results
                                        write no result to the remote cache; neither turns on what MODULE.csx turns off
          --remote-retries <n>          more tries of a remote run that failed for the server's sake; default: 2
          --noremote-local-fallback     an action whose remote runs all failed fails instead of running here
          --noremote-cache-compression  blobs travel uncompressed even when the REAPI server offers zstd
          --remote-default-exec-properties name=value
                                        platform properties under the platform's own; may repeat
          --remote-max-connections <n>  connections to one server at most
          --remote-proxy <url>          http://host:port, or unix:/path, the socket of a local proxy
          --remote-print-execution-messages failure|success|all
                                        which runs' messages from the executor are printed; default: failure
        """;

    private const string Labels = """
        Labels: //dir:name, //:name, :name (in the current package), @dependency//dir:name, //dir/... (a package and
        those below it), //... (the whole module). Without a label, the package of the current directory.
        """;

    private sealed record Topic(string Short, string Long);

    private static readonly Dictionary<string, Topic> Topics = new(System.StringComparer.Ordinal)
    {
        ["build"] = new("tazel build [labels] [options]: builds the targets of the labels.", $"""
            tazel build [labels] [options]

            Builds the targets of the labels. //... leaves out targets tagged manual and those that do not build for
            the platform, and says how many it left out. Each action runs again only when its command, an input or an
            output changed by content; outputs go to .tazel/out/<platform>-<mode>/<fingerprint>/, and current beside it
            points to the last successful build.

            {Labels}

            {BuildOptions}

            Examples:
              tazel build //...
              tazel build //app:greeter --mode release
              tazel build //... --platform linux-aarch64 --feature=lto
            """),
        ["test"] = new("tazel test [labels] [options]: builds the tests of the labels and runs them.", $"""
            tazel test [labels] [options]

            Builds the tests of the labels and runs each in its runfiles directory, with its own TEST_TMPDIR, the
            shard variables, and a timeout from its TestSize (1, 5, 15, 60 minutes) or its Timeout; a test marked Flaky
            gets up to three attempts, and a test tagged exclusive runs alone. A test that passed is not run again while its
            program, data, arguments and environment are the same; it shows as PASSED (cached), and a test tagged
            no-cache runs every time. Logs go to testlogs/ in the configuration directory, below .tazel/out/; the output
            of a test that failed is printed, then a table of every test.

            {Labels}

            Test options of test and coverage:
              --test-arg <argument>         an argument after each test's own; may repeat
              --test-env NAME=value|NAME    a variable for every test, after its own; NAME alone passes Tazel's value
              --test-filter <pattern>       given to each test as TESTBRIDGE_TEST_ONLY, for runners that read it
              --test-timeout <s>|<s,s,s,s>  one time limit for every test, or by size (small, medium, large,
                                            enormous) for tests without a Timeout; -1 keeps the default
              --local-test-jobs <n>         how many tests run at once; default: --jobs
              --runs-per-test <n>           each test runs n times; runs that disagree fail it as flaky
              --flaky-test-attempts <n>     attempts before a test fails; default: 3 if Flaky, else 1
              --test-output <mode>          summary, errors (default), all, or streamed (one test at a time)
              --test-summary <mode>         short (default), terse (only tests that did not pass), detailed, none
              --notest-keep-going           no test starts after one fails; --test-keep-going is the default
              --cache-test-results <mode>   auto (default), yes (repeated runs too), or no; --nocache-test-results
              --test-failed-first           the tests that failed in their last run start first
              --test-only-failed            only the tests that failed in their last run
              --test-tag-filters <tags>     tags separated by commas: a test needs one, and none with -
              --test-size-filters <sizes>   small, medium, large, enormous; with - to leave one out

            {BuildOptions}
            """),
        ["coverage"] = new("tazel coverage [labels] [options]: runs the tests with coverage and writes its report.", $"""
            tazel coverage [labels] [options]

            Builds the tests of the labels and what they use with LLVM source-based coverage (clang:
            -fprofile-instr-generate -fcoverage-mapping), runs them as tazel test does, merges their profiles with
            llvm-profdata, and writes coverage/coverage.lcov in the configuration directory with llvm-cov, with a
            summary. The outputs go to .tazel/out/<platform>-<mode>-coverage/<fingerprint>/, apart from those of tazel
            build. Zig tests run without coverage.

            {Labels}

            Test options of test and coverage:
              --test-arg <argument>         an argument after each test's own; may repeat
              --test-env NAME=value|NAME    a variable for every test, after its own; NAME alone passes Tazel's value
              --test-filter <pattern>       given to each test as TESTBRIDGE_TEST_ONLY, for runners that read it
              --test-timeout <s>|<s,s,s,s>  one time limit for every test, or by size (small, medium, large,
                                            enormous) for tests without a Timeout; -1 keeps the default
              --local-test-jobs <n>         how many tests run at once; default: --jobs
              --runs-per-test <n>           each test runs n times; runs that disagree fail it as flaky
              --flaky-test-attempts <n>     attempts before a test fails; default: 3 if Flaky, else 1
              --test-output <mode>          summary, errors (default), all, or streamed (one test at a time)
              --test-summary <mode>         short (default), terse (only tests that did not pass), detailed, none
              --notest-keep-going           no test starts after one fails; --test-keep-going is the default
              --cache-test-results <mode>   auto (default), yes (repeated runs too), or no; --nocache-test-results
              --test-failed-first           the tests that failed in their last run start first
              --test-only-failed            only the tests that failed in their last run
              --test-tag-filters <tags>     tags separated by commas: a test needs one, and none with -
              --test-size-filters <sizes>   small, medium, large, enormous; with - to leave one out

            {BuildOptions}
            """),
        ["run"] = new("tazel run <label> [options] [-- arguments]: builds one program and runs it.", $"""
            tazel run <label> [options] [-- arguments]

            Builds one executable or test and runs it in its runfiles directory, where its RuntimeData is, with
            Tazel's environment and the program's EnvironmentVariables. Its Arguments and what follows -- are passed
            to it, and its exit status is tazel's.

              --print-command               build the program and say how to start it, without starting it

            {BuildOptions}
            """),
        ["query"] = new("tazel query <expression>: answers about the targets and what they depend on.", """
            tazel query <expression> [--output label|labelkind|build|package|location|graph|xml|proto|streamedproto|streamed-jsonproto|csx|C#|minrank|maxrank]

            Answers about the target graph from the project files alone.
              //dir:name, //dir/..., //...    targets and target patterns
              deps(x), deps(x, depth)          x and what it depends on
              rdeps(u, x), rdeps(u, x, depth)  what in u depends on x
              kind(k, x)                       the targets of x whose kind (CC.StaticLibrary, Zig.Test...) holds k
              tests(x)                         the tests of x
              x + y, x - y, x ^ y              union, difference, intersection; also union, except, intersect
            An operator stands apart, with spaces around it.

              --since <commit>                 only the targets that a change since then can affect

            Examples:
              tazel query 'deps(//app:greeter)'
              tazel query 'rdeps(//..., //core:core)' --output labelkind
              tazel query '//... - tests(//...)' --output graph
            """),
        ["cquery"] = new("tazel cquery <expression>: query for the platform and mode of the command.", $"""
            tazel cquery <expression> [--output label|labelkind|build|package|location|graph|xml|proto|streamedproto|streamed-jsonproto|csx|C#|minrank|maxrank] [options]

            Answers as tazel query does, for the platform and mode of the command: what does not build for the
            platform is left out, and each target is printed with its configuration, such as (linux-amd64-debug).

            {BuildOptions}
            """),
        ["aquery"] = new("tazel aquery <expression>: prints the actions of the targets.", $"""
            tazel aquery <expression> [options]

            Prints the actions of the targets of the expression, for the platform and mode of the command: what each
            runs, reads and writes. Nothing runs.

            {BuildOptions}
            """),
        ["fetch"] = new("tazel fetch: downloads and checks what the module depends on.", """
            tazel fetch [<target-pattern>...] [--locked] [--frozen] [--offline]

            Downloads and checks the modules of registries and the plugins the module depends on, and unpacks
            its local modules and plugins, without building. With target patterns, such as //... or //app:server, it
            fetches only the modules of registries those targets, the targets they depend on and the
            registered toolchains are in; without, everything the module depends on.
            """),
        ["mod"] = new("tazel mod <action>: manages dependency resolution and LOCK.sqlite3.", """
            tazel mod graph [--locked] [--all-features] [-d|--duplicates] [-i|--invert <module>] [--depth <n>]
            tazel mod deps <group>:<module>[:<version>]...
            tazel mod explain <group>:<module>[:<version>]
            tazel mod tidy
            tazel mod resolve [--locked] [--frozen] [--offline]
            tazel mod diff <lockfile> [<lockfile>] [--format text|markdown]
            tazel mod merge <base> <ours> <theirs>
            tazel mod export [--path <file>]
            tazel mod verify

            Resolves dependencies with Microsoft.Z3, manages deterministic LOCK.sqlite3 files, diffs/merges/exports
            lockfiles, and tidies unused MODULE.csx dependencies via Roslyn syntax analysis.
            `tazel modules` remains a deprecated alias until Tazel 1.0.0.
            """),
        ["update"] = new("tazel update: updates project and system dependencies.", """
            tazel update [--locked] [--frozen] [--offline]

            Refreshes project dependencies and writes an updated LOCK.sqlite3. Refuses to modify LOCK.sqlite3 when
            --locked or --frozen is set.
            """),
        ["vendor"] = new("tazel vendor: copies the modules of registries into vendor/.", """
            tazel vendor

            Copies every module of a registry the module depends on into vendor/, with its .sha256sums.
            Builds take an archive from vendor/ before they download it, so a module with vendor/ builds offline.
            """),
        ["clean"] = new("tazel clean [--expunge]: removes what builds made.", """
            tazel clean [--expunge]

            Removes the outputs of every platform and mode, the test logs, the coverage report, zig's cache, the
            archives of tazel package and the compiled project files; --expunge removes all of .tazel, the unpacked
            dependencies and plugins too.
            """),
        ["dist"] = new("tazel dist: builds release archives, checksums, and CycloneDX SBOMs.", """
            tazel dist [<label>...] [options]

            Builds the selected targets (or Release.Define in MODULE.csx) in release mode
            across the requested platform matrix and writes reproducible distribution
            archives (.tar.xz, or .zip on Windows) together with .sha256sums and CycloneDX
            1.6 .cdx.json SBOMs.

            Options:
              --output-dir=<dir>            Directory to write archives to (default: .tazel/dist)
              --bundle=<name>               Pack all targets into one archive per platform
              --allow-partial               Write succeeded platforms and exit 1 on partial failure
              --allow-missing-license-text  Allow modules with License set but no license file
              --keep-symbols                Keep debug symbols in release binaries
              --check-reproducible          Repackage and verify byte-identical archives
              --sign=<key-file>             Sign each archive with a Tazel signing key (.sig)
            """),
        ["package"] = new("tazel package: writes the archive of the module.", """
            tazel package [--list] [--allow-dirty] [--output-dir <dir>]

            Writes .tazel/package/$group.$module-$version.tazel.tar.xz and its .sha256sums. The archive is the same
            bytes for the same files: sorted, owned by no one, dated at the epoch. Files starting with a dot, the
            directories of other modules and what ModuleArchive's Exclude names are left out. A file that Git has in no
            commit is an error unless --allow-dirty is given, and so is a compiled one: an archive holds sources.
            """),
        ["push"] = new("tazel push: puts the module into a registry.", """
            tazel push [--registry <name>] [--allow-dirty] [--noverify] [--dry-run]

            Puts the module into a registry that is a directory. Without --registry it is the one whose Groups have the
            group of the module, else the one with the highest Priority. A version that is there already never changes.

            Before anything is written it checks, in this order:
              1. what MODULE.csx says: Push = true, Description, Authors, License or LicenseFile, Readme, no LocalModule
              2. that LOCK.sqlite3 is there and fits MODULE.csx
              3. that every file of the archive is in a commit, in a Git repository
              4. that the archive builds and its tests pass in release, unpacked into an empty directory

            --allow-dirty   push files that are in no commit; the SBOM then names no revision
            --noverify      leave out step 4, for a CI that has just done it
            --dry-run       do everything but write into the registry
            """),
        ["yank"] = new("tazel yank: takes a version of a module back.", """
            tazel yank [--registry <name>] --reason <text> <group>:<name>@<version>
            tazel yank [--registry <name>] --undo <group>:<name>@<version>

            Marks the version in a registry that is a directory, so that nobody chooses it any more who does not have it
            in LOCK.sqlite3 already. Those who do go on, and are warned with the reason when Tazel reads the registry;
            tazel update takes another version. Without --registry it is the registry tazel push would choose.

            The files stay, since builds need them that have the version. So a secret that got into an archive has to be
            replaced where it is used: taking a version back does not take back the copies.
            """),
        ["custom"] = new("tazel custom <name> [arguments]: runs a command of tazel_custom.txt.", """
            tazel custom <name> [arguments]

            Runs a command of the tazel_custom.txt of the current directory. The longest name that fits wins; -- ends
            the name, and what follows is arguments, which <1>, <2>... and <*> take. Everything after custom belongs to
            the command, its options too.
            """),
        ["exec"] = new("tazel exec <line> | tazel exec -- <args...>: runs a command through the platform shell.", """
            tazel exec <line>
            tazel exec -- <arg> [arg...]

            Runs a command through the platform shell (/bin/sh -c on POSIX, %SystemRoot%\System32\cmd.exe /d /s /c on
            Windows) in the current directory with Tazel's environment attached, following the same rules as s(...) in
            tazel_custom.txt. Without --, pass the entire command line as one quoted argument (for example:
            tazel exec 'tazel build'). After --, each argument is quoted for the platform shell before joining. When
            sandboxing-with-microvm is enabled, the command runs inside the MicroVM's /bin/sh.
            """),
        ["limited-time"] = new("tazel limited-time C#: moves project files to BUILD.csx, labels in Depends and Canonique.Tazel; removed in 1.0.0.", """
            tazel limited-time C#

            Until Tazel 1.0.0, and removed in 1.0.0. Below the working directory, renames every project file named
            BUILD.tzl, BUILD.tazel, BUILD or Tazel.build to BUILD.csx, and in every BUILD.csx writes the targets that
            Depends names by a variable as their labels: Depends = [math] becomes Depends = ["//:math"]. A variable
            nothing else uses is left out, its declaration kept. In these and in MODULE.csx, Progmasoft.Tazel, the name
            of Tazel's namespaces before 0.8.0, becomes Canonique.Tazel. The files are read, never run. Everything is checked
            first: two project files in one directory, or a target Depends names in a way that is not a variable of a
            declaration of the same file, changes nothing. "C#" is written as here, case and all.
            """),
        ["explain"] = new("tazel explain <code> [--short|--long]: what an error code means and how to fix it.", """
            tazel explain <code> [--short|--long]

            Every error of Tazel has a code, E and four digits, as in error[E0406]. --short prints a single summary
            line; the default medium form prints what the code means and a fixed example; --long says why, and shows
            the wrong text and the right one side by side.
            The first two digits say where an error comes from:
              00  the text files (their comments, strings, placeholders and directives)
              01  the command line
              02  tazel_options.txt
              03  tazel_custom.txt
              04  tazel_envs.txt
              05  MODULE.csx, BUILD.csx and builds
              06  labels

            Examples:
              tazel explain E0406 --short
              tazel explain E0406
              tazel explain E0406 --long
            """),
        ["version"] = new("tazel version [-V|--verbose] [-o|--output text|json]: prints the version of Tazel.", """
            tazel version [-V|--verbose] [-o|--output text|json]

            Prints the version of Tazel, the .NET runtime it runs on and the platform of this machine.
              -V, --verbose             adds the commit and release kind
              -o, --output text|json    output format; default: text
            """),
        ["help"] = new("tazel help [command] [--short|--long]: prints help.", """
            tazel help [command] [--short|--long]

            Prints what Tazel can do, or what one command does; --short is brief, default is medium, --long says more.
            """),
        ["cache"] = new("tazel cache keygen|validate|repair: keys of a remote cache, and checks of the caches.", """
            tazel cache keygen [--algorithm ed25519+ml-dsa-65|ml-dsa|ml-dsa-65|ml-dsa-87|ed25519|ecdsa-p384|ml-kem-768]
            tazel cache validate [--remote]
            tazel cache repair [--remote]

            validate reads the records of .tazel and changes nothing: action records are valid, stale (an input changed;
            the next build runs the action) or broken (unreadable, or the output gone or changed while its inputs are as
            recorded); test results are broken without their log; compiled project files when their metadata does not
            read. With --remote it reads MODULE.csx, asks the remote cache for a key no action has, and checks that the
            SigningKey signs what the PublicKey verifies; a REAPI cache or executor (grpcs://) is asked its capabilities:
            SHA-256, action cache writes, compression and execution. repair removes what is broken and what writes left half done,
            never a stale record or an output; with --remote, and a cache that takes writes, it stores again the results
            of this machine's valid records, for its platform in debug, that the cache lacks or holds unsigned. repair
            takes the module's state lock, so it waits for a build that is running.


            Prints a PublicKey and a SigningKey for Remote.From in MODULE.csx, each written as its algorithm and the key
            in base64. The machines that write to the cache sign with the SigningKey; every machine that reads checks with
            the PublicKey and takes only results signed by it. Keep the SigningKey secret, as a secret of your CI.

              --algorithm <name>  the algorithm; default: ed25519+ml-dsa-65, which needs both Ed25519 and ML-DSA-65
                                  (FIPS 204) to verify. ml-dsa is ML-DSA-65 alone; ml-dsa-87 is ML-DSA-87,
                                  its highest category; ed25519 is Ed25519 alone; ecdsa-p384 is ECDSA on
                                  P-384 with SHA-384 (FIPS 186-5).
                                  ml-kem-768 prints an EncryptionKey and a DecryptionKey instead: writers seal
                                  results with ML-KEM-768 (FIPS 203) and AES-256-GCM, and only the holders of the
                                  DecryptionKey read them.
            """),
        ["ignore"] = new("tazel ignore validate|why|new|add|delete: the .tazelignore of this directory.", """
            tazel ignore validate [<file>]
            tazel ignore why <path>
            tazel ignore new --from=<path>
            tazel ignore add <pattern>
            tazel ignore delete <pattern>

            A .tazelignore holds gitignore rules, and regex:EXPRESSION or !regex:EXPRESSION for a .NET regular
            expression over the path relative to its directory. It applies to its directory and below, to
            package discovery, //..., source globs and the archives of modules; a path or label named explicitly is
            never ignored. A .gitignore is not read. include:, import:, and pragma: directives were removed in 0.9.0.

            validate checks every .tazelignore of the module (or an explicit file) and runs nothing. why names the rule,
            file, and line that ignores or keeps a path. new --from=<path> writes ./.tazelignore from a gitignore file,
            never over one, escaping reserved prefixes with a backslash. add appends a rule to ./.tazelignore, which must
            exist, unless it is there already; delete removes every line matching the pattern as written.
            `create-from` and `del` remain deprecated aliases until Tazel 1.0.0.
            """),
        ["registries"] = new("tazel registries validate|what-is|new|edit|rename|delete|mirrorlist: manage tazel_registries.txt and mirror lists.", """
            tazel registries validate [<file>] [--user]
            tazel registries what-is <property|table> [--user]
            tazel registries new <name> --properties=Priority=50,Mirror=https://registry.example.com [--user]
            tazel registries edit <name> --properties=Priority=100,-Mirror,+MirrorList=registries/ours.list [--user]
            tazel registries rename <old> <new> [--user]
            tazel registries delete <name> [--user]
            tazel registries mirrorlist validate <file>
            tazel registries mirrorlist new <file> --mirrors=https://eu.example.com,https://us.example.com

            Manages tazel_registries.txt and local mirror list files without losing comments or ordering.
            edit applies all --properties changes atomically and validates the whole file (including referenced
            mirror lists) before writing. Use --user to operate on $TAZEL_HOME/User/tazel_registries.txt.
            """),
        ["tool"] = new("tazel tool launch|create-wrapper: runs tazel-<name> tools, or writes a wrapper for a program.", """
            tazel tool launch <name> [arguments]
            tazel tool create-wrapper <name> [-o <dir> | --output-dir <dir>]

            launch runs the program TAZEL_TOOL_EXECUTABLE names, when it is set, with no search after it; otherwise
            the first tazel-<name> of PATH this user may run, skipping empty entries, '.' and the current directory,
            and searching nowhere else. Every argument after the name goes to the tool as written, -- and --help
            too. The tool runs as a process of its own in this directory, with this environment and terminal, and
            its exit status is Tazel's. With sandboxing-with-microvm it does not run. On Windows a batch file runs
            through cmd.exe; an argument with ", % or a line break is refused, as cmd.exe would change it.

            create-wrapper writes tazel-<name> (tazel-<name>.bat on Windows) into the directory, the current one by
            default, which must exist; it runs <name> with the arguments it gets. An existing file is never
            overwritten, and neither PATH nor the wrapper is touched after.
            """),
        ["settings"] = new("tazel settings validate|what-is|get|edit|delete: manage tazel_settings.txt, layer by layer.", """
            tazel settings validate [<file>] [--user | --project | --local]
            tazel settings what-is <section | Section.Key>
            tazel settings get [<section | Section.Key>] [--user | --project | --local]
            tazel settings edit <section> --properties=Key=Value[,+Key=Value,-Key,-Key=Value] [--user | --project]
            tazel settings delete <section | Section.Key> [--user | --project]

            Manages tazel_settings.txt (INI settings syntax) across layers: the user's ($TAZEL_HOME/User/), parent
            directories, this machine's project layer ($TAZEL_HOME/Projects/<key>/), and the current directory.
            User-only sections ([DotNET], [Daemon], [Trash], [SetShellOutputs*]) are permitted only in $TAZEL_HOME/User/.
            Replaces legacy tazel_options.txt and tazel_envs.txt.
            """),
        ["options"] = new("tazel options validate|get|what-is|update: the options of tazel_options.txt, layer by layer.", """
            tazel options validate [--user | --project | --local]
            tazel options get <setting> [--user | --project | --local]
            tazel options what-is <setting>
            tazel options update <setting> <value> [--user | --project] [--create]

            The layers of tazel_options.txt, lowest first: the user's ($TAZEL_HOME/User/), the directories above this one,
            farthest first, this machine's for the project ($TAZEL_HOME/Projects/<key>/), and this directory; the
            command line is above them all. Each option comes from the highest layer that sets it; a sandbox asked
            for anywhere stays asked for. validate reads every layer, or the one a flag names, and runs nothing. get
            prints the value that holds and the file it came from, or with a flag the value of that layer alone.
            what-is says what an option takes and means. update sets an option in ./tazel_options.txt, or the user's
            or the project's file: it replaces the value where it stands or adds the entry, keeps the rest of the file,
            and needs --create for a file that is not there yet. An option set inside .if or in an included file is
            left for you to edit.
            """),
        ["custom-cmds"] = new("tazel custom-cmds validate: checks the layers of tazel_custom.txt.", """
            tazel custom-cmds validate [--user | --project | --local]

            Reads every layer of tazel_custom.txt, or the one a flag names, as tazel custom would, and runs nothing.
            A command of a higher layer replaces the one of the same name below it.
            """),
        ["envs"] = new("tazel envs validate: checks the layers of tazel_envs.txt.", """
            tazel envs validate [--user | --project | --local]

            Reads every layer of tazel_envs.txt, or the one a flag names, and runs none of its programs or shell lines.
            The main module takes the layers around its root, a value of a higher layer replacing the one of the same
            name, and runs every value in its root; a module it depends on takes its own file alone.
            """),
        ["dotnet"] = new("tazel dotnet get|what-is|daemon: the .NET runtime, terms, and daemon.", """
            tazel dotnet get <setting>
            tazel dotnet what-is <term>
            tazel dotnet daemon start|restart|terminate|kill

            get prints what this process has for one of the settings below, as .NET reports it, and default where it
            reports none; --dotnet-settings of another command does not reach a later one. what-is explains a term of
            .NET, offline: GCHeapHardLimit, RyuJIT, .NET, CLI (the Common Language Infrastructure, never a command
            line), CIL, CLR, C++/CLI, C#, WorkstationGC, BackgroundGC, daemon, CTS, VES, ECMA-335.

            daemon manages the persistent .NET daemon for this installation and user. The first build, test or query
            starts it, except in CI; start-daemon: false; in the user's tazel_options.txt keeps them from that.
              start       starts the daemon (does not duplicate an existing one)
              restart     terminates and restarts the daemon
              terminate   waits up to 60 seconds for running commands, then stops gracefully
              kill        stops the daemon process immediately
            Environment variables: TAZEL_DAEMON (auto|start|off), TAZEL_DAEMON_IDLE_MINUTES (180, 0 never),
            TAZEL_DAEMON_MAX_HEAP (2g), TAZEL_DAEMON_DIR.

            --dotnet-settings Name=Value[,Name=Value] sets, for the .NET runtime of this Tazel process alone, any of:
              GCHeapHardLimit, GCHeapHardLimitSOH, GCHeapHardLimitLOH, GCHeapHardLimitPOH   bytes: 512M, 2G, 1048576
              GCHeapHardLimitPercent, GCHeapHardLimitSOHPercent, GCHeapHardLimitLOHPercent,
              GCHeapHardLimitPOHPercent                                                     whole percentages
              GCSettings.LatencyMode            Batch, Interactive, LowLatency, SustainedLowLatency
              ThreadPool.MinWorkerThreads, ThreadPool.MaxWorkerThreads,
              ThreadPool.MinCompletionPortThreads, ThreadPool.MaxCompletionPortThreads      whole numbers
            Sizes take B, K, M, G or T (KiB and up). The option may repeat and mix =, : and a space; \, is a comma of
            a value; a name given twice keeps its last value. dotnet-settings: [ "Name=Value" ... ]; in
            tazel_options.txt comes first and the command line after it. A setting not given is left to .NET. Nothing
            reaches what Tazel builds or starts, and --jobs is untouched.
            """),
        ["prompt"] = new("tazel prompt [--nopath]: takes commands one after another, without the word tazel.", """
            tazel prompt [--nopath]

            Takes the commands of Tazel one after another, without the word tazel, and keeps the directory they run in.
            Commands can stand between ;, && and ||, and lead their output into files with >, >>, 2>, 2>>, &>, &>>, 2>&1
            and 1>&2, on every platform. Quotes ("…", '…' or `…`) keep spaces and operators in a word and have no escapes;
            # begins a comment. There is no |, < and & in the background, and there are no variables: exec '…' gives a line
            to a shell. The prompt's own commands are :cd <path>, :pwd, :help and :quit.

            When standard input is no terminal, it reads line by line until the first line that fails and ends with its exit
            status; the commands get no input then.
              --nopath   show > instead of the directory
            """),
        ["license"] = new("tazel license [--output|-o text|md|markdown|rst]: prints Tazel's license and shipped library notices.", """
            tazel license [--output|-o text|md|markdown|rst]

            Prints Tazel's MIT license, the Progmasoft Patent Grant 1.1, and the licenses of the third-party libraries
            Tazel ships with, always to standard output.
              --output, -o text|md|markdown|rst   output format; default: text
            """),
        ["machine-readable"] = new("tazel machine-readable cli [--format proto|json] [--output <file>]: describes the command line for tools.", """
            tazel machine-readable cli [--format proto|json] [--output <file>]

            Writes every command, every option and the values an option takes, from the model the command line and
            tazel help use, as the message tazel.cli.v1.Cli of cli.proto (schema 1), in protobuf or in its JSON mapping.
            Binary protobuf goes to --output or to a redirected standard output, never to a terminal.
              --format proto|json   protobuf (the default) or JSON
              --output <file>       the file to write; default: standard output
            """),
        ["shell-completion"] = new("tazel shell-completion bash|zsh|fish|powershell: prints a shell completion script.", """
            tazel shell-completion bash|zsh|fish|powershell

            Prints a completion script for the given shell to standard output. Works outside any module.
            PowerShell completion requires PowerShell 5.1 or later.

            Examples:
              source <(tazel shell-completion bash)
              source <(tazel shell-completion zsh)
              tazel shell-completion fish > ~/.config/fish/completions/tazel.fish
              tazel shell-completion powershell | Out-String | Invoke-Expression
            """),
        ["new"] = new("tazel new <name> [--force]: interactively creates a new module in a new directory.", """
            tazel new <name> [--force]

            Creates <name>/, asks for MODULE.csx fields interactively, writes MODULE.csx and .gitignore (with /.tazel),
            and initializes a local Git repository with system git. Requires an interactive terminal.
              --force   allow an existing non-empty directory and replace MODULE.csx
            """),
        ["init"] = new("tazel init [--force]: interactively initializes a module in the current directory.", """
            tazel init [--force]

            Asks for MODULE.csx fields interactively, writes MODULE.csx and .gitignore (with /.tazel), and initializes
            a local Git repository if none exists. Requires an interactive terminal.
              --force   replace an existing MODULE.csx and keep existing .gitignore/.git
            """),
        ["git"] = new("tazel git add: stages the module's files with system git.", """
            tazel git add

            Stages MODULE.csx, reachable BUILD.csx files, target sources/headers/data, configuration files, LOCK.sqlite3,
            .tazelignore and .gitignore using system git add -- <paths>, respecting .gitignore.
            """),
        ["trace"] = new("tazel trace [--output <file>]: the critical path of the last build.", """
            tazel trace [--output <file>]

            Prints the critical path of the last build, run, test or coverage: the chain of actions, each waiting for the
            one before it, that decided how long the build took, with each action's time and the share of the build's
            wall time the path took. Actions that were current took no time and are left out, but an action that waited
            for one of them waited for what that one waited for.
            --output writes the timeline in the Chrome Trace Event format, which Perfetto (ui.perfetto.dev) and
            chrome://tracing open; one row per lane of actions that ran side by side. Every build keeps it in
            .tazel/logs/trace.json.
            """),
        ["doc"] = new("tazel doc [<subject> [<subtopic>...]] [--short|--long]: the documentation, as Markdown.", """
            tazel doc [<subject> [<subtopic>...]] [--short|--long]

            Prints Tazel's documentation as pure Markdown on standard output, offline: no network and no module.
              tazel doc                 the index of the subjects
              tazel doc cli [<command>] the commands, from the same text as tazel help (tazel doc cli dotnet daemon)
              tazel doc <subject>       a document of Tazel: architecture, commands, microvm, packaging, plugins,
                                        project-files, remote-cache, ...
            --short prints the title and a summary, --long the whole document; not both. An unknown subject exits 1
            with a suggestion on standard error and prints nothing.
            """),
        ["login"] = new("tazel login: sign in to a module registry or Tazel Portal.", """
            tazel login [--registry <name> | --api <url>]

            Signs in to a configured module registry (storing the token in the system keyring, keyed by registry name
            and mirror addresses so an address change never reuses an old token). Without --registry or --api, chooses
            the enabled registry with the highest Priority (> 0) in tazel_registries.txt. Directory registries need no
            token. When no system keyring is available (headless CI), Tazel refuses to write a plaintext file and names
            TAZEL_REGISTRY_<NAME>_TOKEN instead; the environment variable always wins over the keyring.

            With --api <url>, reads a Tazel Portal Personal Access Token (tazel_pat_...) from a masked prompt (* per
            character) or standard input, and keeps it in $TAZEL_HOME/User/credentials. TAZEL_PAT_KEY wins over it.

            A token comes from standard input too (`echo "$TOKEN" | tazel login --registry ours`), and never from the
            command line.
            """),
        ["logout"] = new("tazel logout: remove a stored registry token or Tazel Portal Personal Access Token.", """
            tazel logout [--registry <name> | --api <url>]

            Removes the token stored in the system keyring for the selected module registry (default: the enabled
            registry with the highest Priority > 0), or with --api <url> removes the stored Tazel Portal PAT.
            """),
        ["plugin"] = new("tazel plugin trust|untrust|trusted|push|yank|unyank: manage trusted plugins and publish to Tazel Portal.", """
            tazel plugin trust [--allow-programs] <archive>
            tazel plugin untrust <group.name|sha256>
            tazel plugin trusted
            tazel plugin push [--api <url>] [--manifest <file>] [--sbom <file>] <archive.tazel.tar.xz>
            tazel plugin yank [--api <url>] --reason <text> <group>.<name>@<version>
            tazel plugin unyank [--api <url>] <group>.<name>@<version>

              trust     trusts the plugin archive at the path, by the SHA-256 of that exact file: another build of it
                        is another plugin; --allow-programs lets its steps run programs through Tazel
              untrust   stops trusting a plugin, named by its group and name or its SHA-256
              trusted   lists the trusted plugins: id, version, SHA-256 and what each may do
              push      publishes a plugin archive to Tazel Portal Registry using your PAT (TAZEL_PAT_KEY / tazel login --api);
                        use `-- --name.tazel.tar.xz` for filenames starting with `--`
              yank      withdraws a published plugin version with a mandatory --reason
              unyank    restores a yanked plugin version
            A plugin MODULE.csx names runs only once it is trusted. Trust lives in $TAZEL_HOME/User/trusted-plugins.txt.
            Plugins run in tazel-plugin-host, a process of their own; without a sandbox, a plugin runs with your
            permissions. `tazel plugins` remains a deprecated alias until Tazel 1.0.0.
            """),
        ["toolchain"] = new("tazel toolchain list|which|doctor|fetch: the toolchains a build takes, and why.", """
            tazel toolchain list
            tazel toolchain which [--platform <name>] [--mode debug|release]
            tazel toolchain doctor
            tazel toolchain fetch

            Nothing is built, and only fetch downloads anything.
              list     the toolchains MODULE.csx registers, in the order they are tried: the platform each runs on and
                       the one it builds for, with their constraint values, its Sysroot, and whether it runs here
              which    for each family (C and C++, Objective-C, Zig), the toolchain a build for the platform would take
                       and why: each registered toolchain it skips, with the constraint value that does not hold, then
                       the one it takes, or this machine's own tools when the platform is this machine's
              doctor   the programs of this machine a build without a registered toolchain looks for (clang, gcc,
                       zig and their archivers), with their versions; in a module, also the tools and the Sysroot of
                       every registered toolchain, exiting 1 when one is missing
              fetch    downloads the archives of the registered toolchains (Toolchain.Archive(url, sha256)) into
                       $TAZEL_HOME/Toolchains/, checked against their SHA-256, so builds need no network for them
            A toolchain matches when every constraint value of its ExecutionPlatform holds for this machine and every
            one of its TargetPlatform holds for the platform. Tazel fetches no GCC, MSVC or Xcode.
            """),
        ["ferme"] = new("tazel ferme serve|worker|token|settings: the Ferme de Compilation, Tazel's own server for remote caching and execution.", """
            tazel ferme serve --listen <address> [--certificate <file> --certificate-key <file>] [--directory <directory>]
                              [--anonymous <scopes>] [--instance <name>] [--max-size <size>] [--max-blob-size <size>]
                              [--execution true]
            tazel ferme worker --server <address> --token-file <file> [--name <name>] [--slots <count>]
                               [--microvm-memory <MiB>] [--microvm-cpus <count>] [--properties <name=value,...>]
                               [--directory <directory>] [--instance <name>] [--max-size <size>] [--min-free <size>]
            tazel ferme token create <name> [--scopes <scope>[,<scope>...]]
            tazel ferme token list
            tazel ferme token revoke <name>
            tazel ferme settings validate|what-is|get|edit|delete [<target>] [--properties=...]

              serve          keeps the results of actions for other machines, over the Remote Execution API
                             (Remote.From("grpcs://...")), until it is stopped
              worker         runs the actions of a Ferme on this machine, each in a MicroVM of its own without a network;
                             x86_64 Linux with KVM and virtiofsd
              token create   prints a new token, once; the Ferme keeps only its SHA-256. Scopes: cache-read (the default),
                             cache-write, execute to have actions run, worker to run them
              token list     the names, scopes and times of the tokens
              token revoke   a token stops working at once, while the server runs

              --listen <address>        grpcs://<IP>:<port> with a certificate; grpc+unix:///<path>, a socket only you can
                                        use; or grpc://<IP>:<port> without TLS, for a network you trust: clients send no
                                        token there, so --anonymous has to say what everybody may do
              --certificate <file>, --certificate-key <file>
                                        PEM files; the first also holds the certificates between it and the root
              --directory <directory>   where blobs, results and tokens are; default: $TAZEL_HOME/Ferme
              --anonymous <scopes>      what a client without a token may do: none (the default), cache-read, or
                                        cache-read,cache-write
              --instance <name>         the instance name clients have to give; default: none
              --max-size <size>         the most the directory holds, such as 500M or 1T; default: 10G. What was not used
                                        for longest goes first
              --max-blob-size <size>    the largest file it takes; default: 4G
              --execution true          clients with the scope execute may have actions run by its workers; default: false

              Of a worker:
              --server <address>        its Ferme, grpcs://<host>:<port> or grpc+unix:///<path>
              --token-file <file>       the file with its token, which only you may read
              --name <name>             what it is called; default: the name of the machine
              --slots <count>           how many actions run at once; default: as many as the machine has room for
              --microvm-memory <MiB>, --microvm-cpus <count>
                                        what each action gets; default: 2048 and 1
              --properties <name=value,...>
                                        what it offers besides OSFamily=linux and ISA=x86-64; an action runs only where
                                        every property it asks for is offered
              --directory <directory>   where inputs are kept and actions run; default: $TAZEL_HOME/FermeWorker
              --max-size <size>         how much of the inputs it keeps between actions; default: 10G
              --min-free <size>         actions stop when the disk has less than this left; default: 1G

              The settings stand in $TAZEL_HOME/User/ferme_settings.txt, and the command line wins over it. No other file
              takes its place: --options-file does nothing and is removed in Tazel 1.0.0.

            The server needs the ASP.NET Core runtime 10; the worker and the rest of Tazel do not.
            """),
        ["trash"] = new("tazel trash list|size|restore|empty: caches moved by tazel clean --expunge.", """
            tazel trash list
            tazel trash size
            tazel trash restore <fingerprint>
            tazel trash empty [--older-than <days>] [--dry-run]

            tazel clean --expunge moves .tazel/ to $TAZEL_HOME/Projects/<key>/Trash/.tazel-<fingerprint>, named by the
            SHA-256 of its contents, instead of deleting it.
              list     every entry of every project, newest first: fingerprint, date, size, module
              size     the total size of the Trash
              restore  moves an entry back to its module's .tazel/; refused while that .tazel/ exists
              empty    removes entries, all of them or those older than --older-than days; --dry-run only lists them
            A fingerprint is given by at least 8 of its digits.
            """),
        ["log"] = new("tazel log cache|workspace|what-ran|what-failed|what-up|snoop|daemon|registries|why <label>: inspects workspace and cache state.", """
            tazel log cache|workspace|what-ran|what-failed|what-up|snoop|daemon|registries|why <label>

            Read-only inspection commands:
              cache        state and size of local .tazel caches
              workspace    root directory of the current module
              what-ran     the actions of the last build and the recorded test runs, newest first, with how long each waited
                           for a job, for its Resources or for the machine's load; CACHED came from the remote cache
              why <label>  why the target's actions ran in the last build: the first changed input, then each rebuild it caused
              what-failed  those of what-ran that failed; an action another's failure stopped is HALTED
              what-up      operations currently in progress on the daemon
              snoop        watch operations in progress on the daemon
              daemon       whether the daemon is running, version and memory (never starts a daemon)
              registries   effective module repository list and source file (never prints tokens)
            """),
        ["doctor"] = new("tazel doctor: checks local tools, runtime, KVM/MicroVM, and daemon status.", """
            tazel doctor

            Checks the local environment (.NET runtime, C/C++ compiler, Zig, git, Linux KVM/MicroVM availability, and
            whether the .NET daemon is running) and prints a summary table with actionable hints. Runs without a
            workspace and never starts a daemon.
            """),
        ["dump"] = new("tazel dump [--cadre-celeste=...] [-o text|json]: inspects the running daemon.", """
            tazel dump [--cadre-celeste=false|summary|count|value|deps|rdeps|funcgraph|active-dirs|active-dirs-frontier-deps]
                       [--daemon=false] [--watcher=false] [--scripts=false] [--executor=false] [--memory=false]
                       [--filter=<regex>] [--label=<label>] [-o|--output text|json]

            Reads the running .NET daemon's internal state and Cadre Celeste evaluation graph. Never starts a daemon.
            """),
        ["ide"] = new("tazel ide workspace|compdb|script-options: what IDEs and language servers ask of a module.", """
            tazel ide workspace [labels] [-o|--output <file>]
            tazel ide compdb [labels] [-o|--output <file>]
            tazel ide script-options <file> [-o|--output <file>]

            workspace prints the model of the module as one JSON document: the targets (default //...) with the places of
            their declarations, files, compile commands and outputs, and the files to watch. It builds nothing.

            script-options prints what a MODULE.csx or BUILD.csx is compiled with: references, imports and globals.

            compdb plans the selected C, C++, Objective-C and Objective-C++ targets (default //...) and writes a deterministic
            compile_commands.json for clangd and other IDE tools.
            """),
    };

    private const string GlobalOptions = """
        Options of every command:
          --color always|auto|never     colors; default: auto
          --progress always|auto|never  the [done/total] counter; default: auto
          --quiet                       only problems and the program's own output
          --dotnet-settings Name=Value  the .NET runtime of this process (tazel help dotnet --long)
          --nouser-options              do not read the user's tazel_options.txt ($TAZEL_HOME/User/)
          --noproject-options           do not read the other tazel_options.txt files (above, project, here)
          --nooptions                   read no tazel_options.txt
          --message-format rich-stdio|script-friendly-stdio|jsonl|xml
                                        how messages are printed; default: rich-stdio
          --message-language auto|en-us|fr-fr|pt-br|de-de|ko-kr|zu-za|en-au|ru-ru
                                        language of messages; default: auto (system locale, fallback en-us)
          --help, -h                    the help of the command
        """;

    /// <summary>The help of <paramref name="topic"/>, or the general help; <paramref name="long"/> says more.</summary>
    public static string Text(string? topic, bool @long) =>
        Text(topic, @long ? HelpLength.Long : HelpLength.Medium);

    /// <summary>The help of <paramref name="topic"/>, or the general help, in <paramref name="length"/>.</summary>
    public static string Text(string? topic, HelpLength length = HelpLength.Medium)
    {
        if (topic is not null)
        {
            var resolvedTopic = CommandLine.RenamedCommandNames.TryGetValue(topic, out var canonical) ? canonical : topic;
            if (!Topics.TryGetValue(resolvedTopic, out var text))
            {
                throw new CommandLineException(
                    $"'{topic}' is not a command of tazel{(Suggestions.Nearest(topic, Topics.Keys) is { } near ? $"; did you mean {near}?" : "")}");
            }

            return length switch
            {
                HelpLength.Short => text.Short.TrimEnd(),
                HelpLength.Long => text.Long.TrimEnd(),
                _ => (text.Short + $"\nMore: tazel help {resolvedTopic} --long").TrimEnd(),
            };
        }

        var commands = string.Join('\n', Topics.Select(entry => $"  {entry.Key,-15} {Summary(entry.Value.Short)}"));
        if (length == HelpLength.Short)
        {
            return $"""
                tazel <command> [arguments]

                Commands:
                {commands}

                tazel help <command> prints one command's help; --long says more.
                """.TrimEnd();
        }

        var general = $"""
            Tazel builds C, C++, Objective-C, Objective-C++ and Zig. A module has a MODULE.csx at its root and a
            BUILD.csx in each package; targets are named by labels such as //app:greeter.

            Commands:
            {commands}

            {GlobalOptions}
            tazel help <command> prints the help of one command; --short says less, --long says more.
            """;
        if (length != HelpLength.Long)
        {
            return general.TrimEnd();
        }

        return $"""
            {general.TrimEnd()}

            {Labels}

            {BuildOptions}

            Files Tazel reads:
              MODULE.csx          the module: its name, version, dependencies, plugins, toolchains (a C# script)
              BUILD.csx           the targets of one package (a C# script)
              tazel_options.txt   the options of this machine: the platform, the MicroVM sandbox
              tazel_custom.txt    the commands of tazel custom

            Exit status: 0 when the command did what it was asked, 1 when it failed, 2 for a command line it cannot take.
            """.TrimEnd();
    }

    /// <summary>The line <c>tazel help</c> gives <paramref name="command"/>, or null for a command without one.</summary>
    internal static string? SummaryOf(string command) =>
        Topics.TryGetValue(command, out var topic) ? Summary(topic.Short) : null;

    private static string Summary(string text)
    {
        var colon = text.IndexOf(": ", System.StringComparison.Ordinal);
        return colon < 0 ? text : text[(colon + 2)..].TrimEnd('.');
    }
}

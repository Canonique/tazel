// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Canonique.Tazel.Cli;

/// <summary>The shells <c>tazel shell-completion</c> can emit scripts for.</summary>
internal enum ShellKind
{
    Bash,
    Zsh,
    Fish,
    PowerShell,
}

/// <summary>Generates shell completion scripts for <c>tazel</c>.</summary>
internal static class ShellCompletion
{
    /// <summary>The accepted shell names, case-sensitive.</summary>
    public static IReadOnlyList<string> Names { get; } = ["bash", "zsh", "fish", "powershell"];

    internal static readonly string[] GlobalFlags =
    [
        "--color",
        "--progress",
        "--quiet",
        "--dotnet-settings",
        "--nouser-options",
        "--noproject-options",
        "--nooptions",
        "--message-format",
        "--message-language",
        "--help",
        "-h",
    ];

    internal static readonly string[] BuildFlags =
    [
        "--mode",
        "--platform",
        "--jobs",
        "--local-resources",
        "--working-set",
        "--working-set-strict",
        "--since",
        "--print-command",
        "--source-digests",
        "--nosource-digests",
        "--io-priority",
        "--cpu-load-scheduling",
        "--memory-load-scheduling",
        "--keep-going",
        "--recompile",
        "--nocache",
        "--remote-cache",
        "--remote-executor",
        "--noremote",
        "--remote-download-outputs",
        "--remote-jobs",
        "--remote-required",
        "--remote-instance-name",
        "--remote-header",
        "--remote-cache-header",
        "--remote-exec-header",
        "--remote-timeout",
        "--remote-accept-cached",
        "--noremote-accept-cached",
        "--remote-upload-local-results",
        "--noremote-upload-local-results",
        "--remote-retries",
        "--remote-local-fallback",
        "--noremote-local-fallback",
        "--remote-cache-compression",
        "--noremote-cache-compression",
        "--remote-default-exec-properties",
        "--remote-max-connections",
        "--remote-proxy",
        "--remote-print-execution-messages",
        "--locked",
        "--frozen",
        "--offline",
        "--feature",
        "--nofeature",
        "--compiler-options",
        "--c-compiler-options",
        "--cpp-compiler-options",
        "--linker-options",
        "--zig-compiler-options",
        "--//",
        "--@",
    ];

    internal static readonly (string Command, string Description)[] CommandDescriptions =
    [
        ("build", "Build targets"),
        ("run", "Build and run one target"),
        ("test", "Build and run tests"),
        ("coverage", "Run tests with LLVM coverage"),
        ("query", "Query the target graph"),
        ("cquery", "Query targets for a platform and mode"),
        ("aquery", "Print actions of targets"),
        ("new", "Create a new Tazel module"),
        ("init", "Initialize a Tazel module in the current directory"),
        ("git", "Stage module files with git"),
        ("log", "Inspect workspace, cache, runs, daemon, and registries"),
        ("doctor", "Check local tools, runtime, KVM/MicroVM, and daemon status"),
        ("dump", "Inspect the running daemon and Cadre Celeste state"),
        ("ide", "Tell IDEs and language servers about the module"),
        ("mod", "Resolve dependencies and inspect, diff, merge, export, or verify LOCK.sqlite3"),
        ("update", "Update project and system dependencies"),
        ("fetch", "Download and verify dependencies"),
        ("vendor", "Copy dependencies into vendor/"),
        ("clean", "Remove build outputs"),
        ("trash", "List, measure, restore or empty caches moved by clean --expunge"),
        ("trace", "Print the last build's critical path and export its timeline"),
        ("dist", "Build reproducible release archives and SBOMs"),
        ("package", "Create a module archive"),
        ("push", "Put the module into a registry"),
        ("yank", "Take a version of a module back"),
        ("custom", "Run a custom command from tazel_custom.txt"),
        ("exec", "Run a command through the platform shell"),
        ("prompt", "Take commands one after another, without the word tazel"),
        ("cache", "Manage remote cache keys and validate or repair caches"),
        ("explain", "Explain an error code"),
        ("version", "Print the Tazel version"),
        ("help", "Print help"),
        ("license", "Print Tazel and third-party licenses"),
        ("shell-completion", "Print a shell completion script"),
        ("dotnet", "Inspect .NET runtime settings and terms"),
        ("limited-time", "Temporary migration helper"),
        ("settings", "Inspect, validate, or edit tazel_settings.txt"),
        ("options", "Inspect or update tazel_options.txt"),
        ("custom-cmds", "Validate tazel_custom.txt"),
        ("envs", "Validate tazel_envs.txt"),
        ("tool", "Launch or wrap external tazel tools"),
        ("ignore", "Manage .tazelignore"),
        ("registries", "Manage tazel_registries.txt and mirror lists"),
        ("toolchain", "List toolchains, show which one a platform takes, and check this machine's"),
        ("ferme", "Serve a remote cache, run its actions, and manage its tokens"),
        ("plugin", "Trust, untrust, list, push, and yank plugins"),
        ("login", "Sign in to a module registry or Tazel Portal"),
        ("logout", "Remove a stored registry or Tazel Portal token"),
        ("doc", "Print the documentation as Markdown, offline"),
        ("machine-readable", "Describe the command line for tools"),
    ];

    /// <summary>The words that may follow a command that has such, as the scripts offer them.</summary>
    internal static readonly Dictionary<string, string[]> Subcommands = new(StringComparer.Ordinal)
    {
        ["git"] = ["add"],
        ["log"] = ["cache", "workspace", "what-ran", "what-failed", "what-up", "snoop", "daemon", "registries", "why"],
        ["mod"] = ["graph", "deps", "explain", "tidy", "resolve", "diff", "merge", "export", "verify"],
        ["cache"] = ["keygen", "validate", "repair"],
        ["dotnet"] = ["get", "what-is", "daemon"],
        ["settings"] = ["validate", "what-is", "get", "edit", "delete"],
        ["options"] = ["validate", "get", "what-is", "update"],
        ["custom-cmds"] = ["validate"],
        ["envs"] = ["validate"],
        ["tool"] = ["launch", "create-wrapper"],
        ["ignore"] = ["validate", "why", "new", "add", "delete"],
        ["toolchain"] = ["list", "which", "doctor", "fetch"],
        ["ferme"] = ["serve", "worker", "token"],
        ["plugin"] = ["trust", "untrust", "trusted", "push", "yank", "unyank"],
        ["limited-time"] = ["C#"],
    };

    /// <summary>Parses a shell name, case-sensitively.</summary>
    public static bool TryParse(string value, out ShellKind shell)
    {
        switch (value)
        {
            case "bash":
                shell = ShellKind.Bash;
                return true;
            case "zsh":
                shell = ShellKind.Zsh;
                return true;
            case "fish":
                shell = ShellKind.Fish;
                return true;
            case "powershell":
                shell = ShellKind.PowerShell;
                return true;
            default:
                shell = default;
                return false;
        }
    }

    /// <summary>The subjects of tazel doc, for completion: cli and the embedded documents.</summary>
    internal static string DocSubjects => string.Join(' ', [Documentation.CliSubject, .. Documentation.Subjects]);

    /// <summary>Returns the completion script for <paramref name="shell"/>.</summary>
    public static string Generate(ShellKind shell) => shell switch
    {
        ShellKind.Bash => Bash(),
        ShellKind.Zsh => Zsh(),
        ShellKind.Fish => FishPowerShellCompletions.Fish(),
        ShellKind.PowerShell => FishPowerShellCompletions.PowerShell(),
        _ => throw new ArgumentOutOfRangeException(nameof(shell), shell, "Unknown shell."),
    };

    private static string Bash()
    {
        var commands = string.Join(' ', CommandLine.Commands);
        var globals = string.Join(' ', GlobalFlags);
        var buildFlags = string.Join(' ', BuildFlags);
        var shells = string.Join(' ', Names);
        return $$"""
            # Tazel shell completion for Bash.
            # Load in the current shell: source <(tazel shell-completion bash)

            _tazel_completions() {
                local cur prev cmd
                cur="${COMP_WORDS[COMP_CWORD]}"
                prev=""
                if (( COMP_CWORD > 0 )); then
                    prev="${COMP_WORDS[COMP_CWORD-1]}"
                fi

                case "$cur" in
                    --color=*|--color:*|--progress=*|--progress:*)
                        local prefix="${cur%%[:=]*}"
                        local sep="${cur:${#prefix}:1}"
                        COMPREPLY=( $(compgen -P "${prefix}${sep}" -W "always auto never" -- "${cur#*[:=]}") )
                        return 0
                        ;;
                    --message-format=*|--message-format:*)
                        local prefix="${cur%%[:=]*}"
                        local sep="${cur:${#prefix}:1}"
                        COMPREPLY=( $(compgen -P "${prefix}${sep}" -W "rich-stdio script-friendly-stdio jsonl xml" -- "${cur#*[:=]}") )
                        return 0
                        ;;
                    --message-language=*|--message-language:*)
                        local prefix="${cur%%[:=]*}"
                        local sep="${cur:${#prefix}:1}"
                        COMPREPLY=( $(compgen -P "${prefix}${sep}" -W "auto en-us fr-fr pt-br de-de ko-kr zu-za en-au ru-ru" -- "${cur#*[:=]}") )
                        return 0
                        ;;
                    --mode=*|--mode:*)
                        local prefix="${cur%%[:=]*}"
                        local sep="${cur:${#prefix}:1}"
                        COMPREPLY=( $(compgen -P "${prefix}${sep}" -W "debug release" -- "${cur#*[:=]}") )
                        return 0
                        ;;
                    --algorithm=*|--algorithm:*)
                        local prefix="${cur%%[:=]*}"
                        local sep="${cur:${#prefix}:1}"
                        COMPREPLY=( $(compgen -P "${prefix}${sep}" -W "ed25519+ml-dsa-65 ml-dsa ml-dsa-65 ml-dsa-87 ed25519 ecdsa-p384 ml-kem-768" -- "${cur#*[:=]}") )
                        return 0
                        ;;
                    --output=*|--output:*)
                        local prefix="${cur%%[:=]*}"
                        local sep="${cur:${#prefix}:1}"
                        if [[ "${COMP_WORDS[1]}" == "license" ]]; then
                            COMPREPLY=( $(compgen -P "${prefix}${sep}" -W "text md markdown rst" -- "${cur#*[:=]}") )
                            return 0
                        elif [[ "${COMP_WORDS[1]}" == "query" || "${COMP_WORDS[1]}" == "cquery" || "${COMP_WORDS[1]}" == "aquery" ]]; then
                            COMPREPLY=( $(compgen -P "${prefix}${sep}" -W "label label_kind" -- "${cur#*[:=]}") )
                            return 0
                        fi
                        ;;
                esac

                case "$prev" in
                    --color|--progress)
                        COMPREPLY=( $(compgen -W "always auto never" -- "$cur") )
                        return 0
                        ;;
                    --message-format)
                        COMPREPLY=( $(compgen -W "rich-stdio script-friendly-stdio jsonl xml" -- "$cur") )
                        return 0
                        ;;
                    --message-language)
                        COMPREPLY=( $(compgen -W "auto en-us fr-fr pt-br de-de ko-kr zu-za en-au ru-ru" -- "$cur") )
                        return 0
                        ;;
                    --mode)
                        COMPREPLY=( $(compgen -W "debug release" -- "$cur") )
                        return 0
                        ;;
                    --algorithm)
                        COMPREPLY=( $(compgen -W "ed25519+ml-dsa-65 ml-dsa ml-dsa-65 ml-dsa-87 ed25519 ecdsa-p384 ml-kem-768" -- "$cur") )
                        return 0
                        ;;
                    --output|-o)
                        if [[ "${COMP_WORDS[1]}" == "license" ]]; then
                            COMPREPLY=( $(compgen -W "text md markdown rst" -- "$cur") )
                            return 0
                        elif [[ "${COMP_WORDS[1]}" == "query" || "${COMP_WORDS[1]}" == "cquery" || "${COMP_WORDS[1]}" == "aquery" ]]; then
                            COMPREPLY=( $(compgen -W "label label_kind" -- "$cur") )
                            return 0
                        fi
                        ;;
                esac

                cmd=""
                local subcmd=""
                local i
                for (( i = 1; i < COMP_CWORD; i++ )); do
                    case "${COMP_WORDS[i]}" in
                        --color|--progress|--dotnet-settings|--message-format|--message-language|--mode|--platform|--jobs|--feature|--nofeature|--compiler-options|--c-compiler-options|--cpp-compiler-options|--linker-options|--zig-compiler-options|--remote-cache|--remote-executor|--remote-download-outputs|--remote-jobs|--output|--output-dir|-o|--algorithm)
                            (( i++ ))
                            ;;
                        -*) ;;
                        *)
                            if [[ -z "$cmd" ]]; then
                                cmd="${COMP_WORDS[i]}"
                            elif [[ -z "$subcmd" ]]; then
                                subcmd="${COMP_WORDS[i]}"
                            fi
                            ;;
                    esac
                done

                if [[ -z "$cmd" ]]; then
                    COMPREPLY=( $(compgen -W "{{commands}} {{globals}}" -- "$cur") )
                    return 0
                fi

                local words="{{globals}}"
                case "$cmd" in
                    build|run|test|coverage)
                        words="$words {{buildFlags}}"
                        ;;
                    query)
                        words="$words --output"
                        ;;
                    cquery|aquery)
                        words="$words --output {{buildFlags}}"
                        ;;
                    clean)
                        words="$words --expunge --dry-run"
                        ;;
                    new|init)
                        words="$words --force"
                        ;;
                    git)
                        if [[ -z "$subcmd" ]]; then words="$words add"; fi
                        ;;
                    log)
                        if [[ -z "$subcmd" ]]; then words="$words cache workspace what-ran what-failed what-up snoop daemon registries why"; fi
                        ;;
                    mod)
                        words="$words --locked --frozen --offline --all-features --duplicates -d --invert -i --depth --path --format"
                        if [[ -z "$subcmd" ]]; then words="$words graph deps explain tidy resolve diff merge export verify"; fi
                        ;;
                    update|fetch)
                        words="$words --locked --frozen --offline"
                        ;;
                    help)
                        words="$words --short --long"
                        if [[ -z "$subcmd" ]]; then words="$words {{commands}}"; fi
                        ;;
                    explain)
                        words="$words --short --long"
                        ;;
                    license)
                        words="$words --output -o"
                        ;;
                    shell-completion)
                        if [[ -z "$subcmd" ]]; then words="$words {{shells}}"; fi
                        ;;
                    cache)
                        words="$words --algorithm --remote"
                        if [[ -z "$subcmd" ]]; then words="$words keygen validate repair"; fi
                        ;;
                    dotnet)
                        if [[ -z "$subcmd" ]]; then
                            words="$words get what-is daemon"
                        elif [[ "$subcmd" == "daemon" ]]; then
                            words="$words start restart terminate kill"
                        fi
                        ;;
                    settings)
                        words="$words --user --project --local --properties"
                        if [[ -z "$subcmd" ]]; then words="$words validate what-is get edit delete"; fi
                        ;;
                    options)
                        words="$words --user --project --local --create"
                        if [[ -z "$subcmd" ]]; then words="$words validate get what-is update"; fi
                        ;;
                    custom-cmds|envs)
                        words="$words --user --project --local"
                        if [[ -z "$subcmd" ]]; then words="$words validate"; fi
                        ;;
                    tool)
                        words="$words --output-dir -o"
                        if [[ -z "$subcmd" ]]; then words="$words launch create-wrapper"; fi
                        ;;
                    ignore)
                        if [[ -z "$subcmd" ]]; then words="$words validate why new add delete"; elif [[ "$subcmd" == "new" ]]; then words="$words --from"; fi
                        ;;
                    toolchain)
                        if [[ -z "$subcmd" ]]; then words="$words list which doctor fetch"; elif [[ "$subcmd" == "which" ]]; then words="$words --platform --mode"; fi
                        ;;
                    ferme)
                        words="$words --directory"
                        if [[ -z "$subcmd" ]]; then words="$words serve worker token"; elif [[ "$subcmd" == "serve" ]]; then words="$words --listen --certificate --certificate-key --anonymous --instance --max-size --max-blob-size --execution"; elif [[ "$subcmd" == "worker" ]]; then words="$words --server --token-file --instance --name --slots --microvm-memory --microvm-cpus --properties --max-size --min-free"; else words="$words create list revoke --scopes"; fi
                        ;;
                    plugin)
                        if [[ -z "$subcmd" ]]; then words="$words trust untrust trusted push yank unyank"; elif [[ "$subcmd" == "trust" ]]; then words="$words --allow-programs"; fi
                        ;;
                    doc)
                        words="$words --short --long"
                        if [[ -z "$subcmd" ]]; then words="$words {{DocSubjects}}"; elif [[ "$subcmd" == "cli" ]]; then words="$words {{commands}}"; fi
                        ;;
                    limited-time)
                        if [[ -z "$subcmd" ]]; then words="$words C#"; fi
                        ;;
                esac

                COMPREPLY=( $(compgen -W "$words" -- "$cur") )
                if (( ${#COMPREPLY[@]} == 1 )); then
                    case "${COMPREPLY[0]}" in
                        --color|--progress|--dotnet-settings|--message-format|--message-language|--mode|--platform|--jobs|--feature|--nofeature|--compiler-options|--c-compiler-options|--cpp-compiler-options|--linker-options|--zig-compiler-options|--output|--output-dir|--algorithm)
                            compopt -o nospace 2>/dev/null || true
                            ;;
                    esac
                fi
                return 0
            }

            complete -F _tazel_completions tazel
            """;
    }

    private static string Zsh()
    {
        var sb = new StringBuilder();
        sb.AppendLine("#compdef tazel");
        sb.AppendLine("# Tazel shell completion for Zsh.");
        sb.AppendLine("# Load in the current shell: source <(tazel shell-completion zsh)");
        sb.AppendLine();
        sb.AppendLine("_tazel() {");
        sb.AppendLine("    local -a commands");
        sb.AppendLine("    commands=(");
        foreach (var (cmd, desc) in CommandDescriptions)
        {
            sb.Append("        '").Append(cmd).Append(':').Append(desc.Replace("'", "'\\''", StringComparison.Ordinal)).AppendLine("'");
        }

        sb.AppendLine("    )");
        sb.AppendLine();
        sb.AppendLine("    local -a global_opts");
        sb.AppendLine("    global_opts=(");
        sb.AppendLine("        '--color[Color output]:when:(always auto never)'");
        sb.AppendLine("        '--progress[Progress output]:when:(always auto never)'");
        sb.AppendLine("        '--quiet[Suppress status output]'");
        sb.AppendLine("        '--dotnet-settings[Set .NET runtime settings]:settings:'");
        sb.AppendLine("        '--nouser-options[Do not read the user tazel_options.txt]'");
        sb.AppendLine("        '--noproject-options[Do not read the project tazel_options.txt files]'");
        sb.AppendLine("        '--nooptions[Read no tazel_options.txt]'");
        sb.AppendLine("        '--message-format[Message output format]:format:(rich-stdio script-friendly-stdio jsonl xml)'");
        sb.AppendLine("        '--message-language[Message language]:language:(auto en-us fr-fr pt-br de-de ko-kr zu-za en-au ru-ru)'");
        sb.AppendLine("        '(-h --help)'{-h,--help}'[Show help]'");
        sb.AppendLine("    )");
        sb.AppendLine();
        sb.AppendLine("    _arguments -C \\");
        sb.AppendLine("        $global_opts \\");
        sb.AppendLine("        '1:command:->command' \\");
        sb.AppendLine("        '*::arg:->args'");
        sb.AppendLine();
        sb.AppendLine("    case \"$state\" in");
        sb.AppendLine("        command)");
        sb.AppendLine("            _describe -t commands 'tazel command' commands");
        sb.AppendLine("            ;;");
        sb.AppendLine("        args)");
        sb.AppendLine("            case \"$words[1]\" in");
        sb.AppendLine("                build|run|test|coverage)");
        sb.AppendLine("                    _arguments $global_opts \\");
        sb.AppendLine("                        '--mode[Build mode]:mode:(debug release)' \\");
        sb.AppendLine("                        '--platform[Target platform]:platform:' \\");
        sb.AppendLine("                        '--jobs[Parallel jobs]:jobs:' \\");
        sb.AppendLine("                        '--keep-going[Continue after failures]' \\");
        sb.AppendLine("                        '--recompile[Recompile all sources]' \\");
        sb.AppendLine("                        '--nocache[Bypass cache reads and writes]' \\");
        sb.AppendLine("                        '*--feature[Enable toolchain feature]:feature:' \\");
        sb.AppendLine("                        '*--nofeature[Disable toolchain feature]:feature:' \\");
        sb.AppendLine("                        '*--compiler-options[C-family compiler options]:options:' \\");
        sb.AppendLine("                        '*--c-compiler-options[C/ObjC compiler options]:options:' \\");
        sb.AppendLine("                        '*--cpp-compiler-options[C++/ObjC++ compiler options]:options:' \\");
        sb.AppendLine("                        '*--linker-options[Linker options]:options:' \\");
        sb.AppendLine("                        '*--zig-compiler-options[Zig compiler options]:options:'");
        sb.AppendLine("                    ;;");
        sb.AppendLine("                query|cquery|aquery)");
        sb.AppendLine("                    _arguments $global_opts '--output[Output format]:format:(label label_kind)'");
        sb.AppendLine("                    ;;");
        sb.AppendLine("                clean)");
        sb.AppendLine("                    _arguments $global_opts '--expunge[Remove all of .tazel]'");
        sb.AppendLine("                    ;;");
        sb.AppendLine("                help)");
        sb.AppendLine("                    _arguments $global_opts '--short[Short help]' '--long[Detailed help]' '1:command:->subcmd'");
        sb.AppendLine("                    if [[ \"$state\" == \"subcmd\" ]]; then _describe -t commands 'tazel command' commands; fi");
        sb.AppendLine("                    ;;");
        sb.AppendLine("                explain)");
        sb.AppendLine("                    _arguments $global_opts '--short[Short explanation]' '--long[Detailed explanation]' '1:code:'");
        sb.AppendLine("                    ;;");
        sb.AppendLine("                license)");
        sb.AppendLine("                    _arguments $global_opts '(-o --output)'{-o,--output}'[Output format]:format:(text md markdown rst)'");
        sb.AppendLine("                    ;;");
        sb.AppendLine("                shell-completion)");
        sb.AppendLine("                    _arguments $global_opts '1:shell:(bash zsh fish powershell)'");
        sb.AppendLine("                    ;;");
        sb.AppendLine("                cache)");
        sb.AppendLine("                    _arguments $global_opts '1:action:(keygen validate repair)' '--algorithm[Signing algorithm]:algorithm:(ed25519+ml-dsa-65 ml-dsa ml-dsa-65 ml-dsa-87 ed25519 ecdsa-p384 ml-kem-768)' '--remote[Include remote cache]'");
        sb.AppendLine("                    ;;");
        sb.AppendLine("                dotnet)");
        sb.AppendLine("                    _arguments $global_opts '1:action:(get what-is daemon)' '2:subaction:(start restart terminate kill)'");
        sb.AppendLine("                    ;;");
        sb.AppendLine("                settings)");
        sb.AppendLine("                    _arguments $global_opts '1:action:(validate what-is get edit delete)' '--user' '--project' '--local' '--properties[Properties to edit]:properties:'");
        sb.AppendLine("                    ;;");
        sb.AppendLine("                options)");
        sb.AppendLine("                    _arguments $global_opts '1:action:(validate get what-is update)' '--user' '--project' '--local' '--create'");
        sb.AppendLine("                    ;;");
        sb.AppendLine("                custom-cmds|envs)");
        sb.AppendLine("                    _arguments $global_opts '1:action:(validate)' '--user' '--project' '--local'");
        sb.AppendLine("                    ;;");
        sb.AppendLine("                tool)");
        sb.AppendLine("                    _arguments $global_opts '1:action:(launch create-wrapper)' '(-o --output-dir)'{-o,--output-dir}'[Output directory]:dir:_files -/'");
        sb.AppendLine("                    ;;");
        sb.AppendLine("                ignore)");
        sb.AppendLine("                    _arguments $global_opts '1:action:(validate why new add delete)' '--from[Source gitignore file]:file:_files'");
        sb.AppendLine("                    ;;");
        sb.AppendLine("                doc)");
        sb.AppendLine($"                    _arguments $global_opts '--short[Title and summary]' '--long[The whole document]' '1:subject:({DocSubjects})' '*:command:({string.Join(' ', CommandLine.Commands)})'");
        sb.AppendLine("                    ;;");
        sb.AppendLine("                plugin)");
        sb.AppendLine("                    _arguments $global_opts '1:action:(trust untrust trusted push yank unyank)' '--allow-programs[Let its steps run programs]' '2:archive:_files'");
        sb.AppendLine("                    ;;");
        sb.AppendLine("                ferme)");
        sb.AppendLine("                    _arguments $global_opts '1:action:(serve worker token)' '2:token action:(create list revoke)' '3:name:' '--listen[Address to listen at]:address:' '--certificate[Certificate, PEM]:file:_files' '--certificate-key[Its key, PEM]:file:_files' '--directory[Directory of the store]:directory:_directories' '--anonymous[Scopes without a token]:scopes:(none cache-read cache-read,cache-write)' '--instance[Instance name]:name:' '--max-size[Size of the store]:size:' '--max-blob-size[Largest file]:size:' '--execution[Have actions run]:execution:(true false)' '--server[Address of the Ferme]:address:' '--token-file[File with the token]:file:_files' '--name[Name of the worker]:name:' '--slots[Actions at once]:count:' '--microvm-memory[MiB of an action]:MiB:' '--microvm-cpus[Processors of an action]:count:' '--properties[What the worker offers besides]:name=value:' '--min-free[Space left on the disk]:size:' '--scopes[Scopes of the token]:scopes:(cache-read cache-write cache-read,cache-write execute worker)'");
        sb.AppendLine("                    ;;");
        sb.AppendLine("                toolchain)");
        sb.AppendLine("                    _arguments $global_opts '1:action:(list which doctor fetch)' '--platform[Target platform]:platform:' '--mode[Build mode]:mode:(debug release)'");
        sb.AppendLine("                    ;;");
        sb.AppendLine("                limited-time)");
        sb.AppendLine("                    _arguments $global_opts '1:migration:(C#)'");
        sb.AppendLine("                    ;;");
        sb.AppendLine("                mod)");
        sb.AppendLine("                    _arguments $global_opts '1:action:(graph deps explain tidy resolve diff merge export verify)' '--locked' '--frozen' '--offline' '--all-features' '(-d --duplicates)'{-d,--duplicates} '(-i --invert)'{-i,--invert}':module:' '--depth:depth:' '--path:file:_files' '--format:format:(text markdown)'");
        sb.AppendLine("                    ;;");
        sb.AppendLine("                update|fetch)");
        sb.AppendLine("                    _arguments $global_opts '--locked' '--frozen' '--offline'");
        sb.AppendLine("                    ;;");
        sb.AppendLine("            esac");
        sb.AppendLine("            ;;");
        sb.AppendLine("    esac");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("if (( $+functions[compdef] )); then");
        sb.AppendLine("    compdef _tazel tazel");
        sb.AppendLine("fi");
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Escapes an arbitrary registry name (including spaces, quotes, shell metacharacters, or Unicode) for safe
    /// insertion as a single shell argument in <paramref name="shell"/>.
    /// </summary>
    public static string EscapeRegistryValue(ShellKind shell, string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length == 0)
        {
            return "''";
        }

        var safeBare = value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.' or '/');
        if (safeBare)
        {
            return value;
        }

        return shell switch
        {
            ShellKind.Bash or ShellKind.Zsh => $"'{value.Replace("'", "'\\''", StringComparison.Ordinal)}'",
            ShellKind.Fish => $"'{value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal)}'",
            ShellKind.PowerShell => $"'{value.Replace("'", "''", StringComparison.Ordinal)}'",
            _ => value,
        };
    }
}

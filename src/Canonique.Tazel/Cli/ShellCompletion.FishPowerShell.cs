// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Text;

namespace Canonique.Tazel.Cli;

internal static class FishPowerShellCompletions
{
    internal static string Fish()
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Tazel shell completion for Fish.");
        sb.AppendLine("# Install: tazel shell-completion fish > ~/.config/fish/completions/tazel.fish");
        sb.AppendLine();
        sb.AppendLine("complete -c tazel -e");
        sb.AppendLine();
        sb.AppendLine("function __tazel_complete_colon_opt");
        sb.AppendLine("    set -l tok (commandline -ct)");
        sb.AppendLine("    set -l opt $argv[1]");
        sb.AppendLine("    if string match -q -- \"$opt:*\" \"$tok\"");
        sb.AppendLine("        for v in $argv[2..-1]");
        sb.AppendLine("            echo \"$opt:$v\"");
        sb.AppendLine("        end");
        sb.AppendLine("    end");
        sb.AppendLine("end");
        sb.AppendLine();
        sb.AppendLine("function __tazel_needs_subcmd");
        sb.AppendLine("    set -l cmd $argv[1]");
        sb.AppendLine("    set -l tokens (commandline -opc)");
        sb.AppendLine("    set -l seen 0");
        sb.AppendLine("    set -l skip 0");
        sb.AppendLine("    for i in (seq 2 (count $tokens))");
        sb.AppendLine("        set -l t $tokens[$i]");
        sb.AppendLine("        if test $skip -eq 1");
        sb.AppendLine("            set skip 0");
        sb.AppendLine("            continue");
        sb.AppendLine("        end");
        sb.AppendLine("        switch $t");
        sb.AppendLine("            case --color --progress --dotnet-settings --message-format --message-language --mode --platform --jobs --feature --nofeature --compiler-options --c-compiler-options --cpp-compiler-options --linker-options --zig-compiler-options --output --output-dir -o --algorithm");
        sb.AppendLine("                set skip 1");
        sb.AppendLine("                continue");
        sb.AppendLine("            case '-*'");
        sb.AppendLine("                continue");
        sb.AppendLine("        end");
        sb.AppendLine("        if test $seen -eq 0");
        sb.AppendLine("            if test \"$t\" = \"$cmd\"");
        sb.AppendLine("                set seen 1");
        sb.AppendLine("            else");
        sb.AppendLine("                return 1");
        sb.AppendLine("            end");
        sb.AppendLine("        else");
        sb.AppendLine("            return 1");
        sb.AppendLine("        end");
        sb.AppendLine("    end");
        sb.AppendLine("    test $seen -eq 1");
        sb.AppendLine("end");
        sb.AppendLine();
        sb.AppendLine("complete -c tazel -f");
        sb.AppendLine();
        sb.AppendLine("# Global options");
        AppendFishValueOption(sb, null, "color", "always auto never", "Color output");
        AppendFishValueOption(sb, null, "progress", "always auto never", "Progress output");
        sb.AppendLine("complete -c tazel -l quiet -d 'Suppress status output'");
        AppendFishValueOption(sb, null, "dotnet-settings", null, "Set .NET runtime settings");
        sb.AppendLine("complete -c tazel -l nouser-options -d 'Do not read the user tazel_options.txt'");
        sb.AppendLine("complete -c tazel -l noproject-options -d 'Do not read the project tazel_options.txt files'");
        sb.AppendLine("complete -c tazel -l nooptions -d 'Read no tazel_options.txt'");
        AppendFishValueOption(sb, null, "message-format", "rich-stdio script-friendly-stdio jsonl xml", "Message output format");
        AppendFishValueOption(sb, null, "message-language", "auto en-us fr-fr pt-br de-de ko-kr zu-za en-au ru-ru", "Message language");
        sb.AppendLine("complete -c tazel -s h -l help -d 'Show help'");
        sb.AppendLine();
        sb.AppendLine("# Commands");
        foreach (var (cmd, desc) in ShellCompletion.CommandDescriptions)
        {
            sb.Append("complete -c tazel -n '__fish_use_subcommand' -a '").Append(cmd)
                .Append("' -d '").Append(desc.Replace("'", "\\'", StringComparison.Ordinal)).AppendLine("'");
        }

        sb.AppendLine();
        sb.AppendLine("# Command-specific completions");
        const string buildSubcmds = "__fish_seen_subcommand_from build run test coverage cquery aquery";
        AppendFishValueOption(sb, buildSubcmds, "mode", "debug release", "Build mode");
        AppendFishValueOption(sb, buildSubcmds, "platform", null, "Target platform");
        AppendFishValueOption(sb, buildSubcmds, "jobs", null, "Parallel jobs");
        AppendFishValueOption(sb, buildSubcmds, "feature", null, "Enable toolchain feature");
        AppendFishValueOption(sb, buildSubcmds, "nofeature", null, "Disable toolchain feature");
        AppendFishValueOption(sb, buildSubcmds, "compiler-options", null, "C-family compiler options");
        AppendFishValueOption(sb, buildSubcmds, "c-compiler-options", null, "C/ObjC compiler options");
        AppendFishValueOption(sb, buildSubcmds, "cpp-compiler-options", null, "C++/ObjC++ compiler options");
        AppendFishValueOption(sb, buildSubcmds, "linker-options", null, "Linker options");
        AppendFishValueOption(sb, buildSubcmds, "zig-compiler-options", null, "Zig compiler options");
        sb.AppendLine($"complete -c tazel -n '{buildSubcmds}' -l keep-going -d 'Continue after failures'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from build run test coverage' -l recompile -d 'Recompile all sources'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from build run test coverage' -l nocache -d 'Bypass cache'");
        AppendFishValueOption(sb, "__fish_seen_subcommand_from query cquery aquery", "output", "label label_kind", "Output format");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from clean' -l expunge -d 'Remove all of .tazel'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from clean' -l dry-run -d 'Preview removals without deleting'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from new init' -l force -d 'Overwrite existing MODULE.csx'");
        sb.AppendLine("complete -c tazel -n '__tazel_needs_subcmd git' -a 'add'");
        sb.AppendLine("complete -c tazel -n '__tazel_needs_subcmd log' -a 'cache workspace what-ran what-failed what-up snoop daemon registries why'");
        sb.AppendLine("complete -c tazel -n '__tazel_needs_subcmd mod' -a 'graph deps explain tidy resolve diff merge export verify'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from mod update fetch' -l locked -d 'Require LOCK.sqlite3 to match MODULE.csx'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from mod update fetch' -l frozen -d 'Require --locked and --offline'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from mod update fetch' -l offline -d 'Forbid network access'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from mod' -l all-features -d 'Include all features'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from mod' -s d -l duplicates -d 'Show duplicate branches'");
        AppendFishValueOption(sb, "__fish_seen_subcommand_from mod", "format", "text markdown", "Diff output format");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from help' -l short -d 'Short help'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from help' -l long -d 'Detailed help'");
        sb.AppendLine($"complete -c tazel -n '__tazel_needs_subcmd help' -a '{string.Join(' ', CommandLine.Commands)}'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from explain' -l short -d 'Short explanation'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from explain' -l long -d 'Detailed explanation'");
        AppendFishValueOption(sb, "__fish_seen_subcommand_from license", "output", "text md markdown rst", "License format", shortOpt: "o");
        sb.AppendLine("complete -c tazel -n '__tazel_needs_subcmd shell-completion' -a 'bash zsh fish powershell'");
        sb.AppendLine("complete -c tazel -n '__tazel_needs_subcmd cache' -a 'keygen validate repair'");
        AppendFishValueOption(sb, "__fish_seen_subcommand_from cache", "algorithm", "ed25519+ml-dsa-65 ml-dsa ml-dsa-65 ml-dsa-87 ed25519 ecdsa-p384 ml-kem-768", "Signing algorithm");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from cache' -l remote -d 'Include remote cache'");
        sb.AppendLine("complete -c tazel -n '__tazel_needs_subcmd dotnet' -a 'get what-is daemon'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from dotnet; and __fish_seen_subcommand_from daemon; and not __fish_seen_subcommand_from start restart terminate kill' -a 'start restart terminate kill'");
        sb.AppendLine("complete -c tazel -n '__tazel_needs_subcmd settings' -a 'validate what-is get edit delete'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from settings options custom-cmds envs' -l user -d 'User layer'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from settings options custom-cmds envs' -l project -d 'Project layer'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from settings options custom-cmds envs' -l local -d 'Local layer'");
        AppendFishValueOption(sb, "__fish_seen_subcommand_from settings", "properties", null, "Properties to edit");
        sb.AppendLine("complete -c tazel -n '__tazel_needs_subcmd options' -a 'validate get what-is update'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from options' -l create -d 'Create file if missing'");
        sb.AppendLine("complete -c tazel -n '__tazel_needs_subcmd custom-cmds' -a 'validate'");
        sb.AppendLine("complete -c tazel -n '__tazel_needs_subcmd envs' -a 'validate'");
        sb.AppendLine("complete -c tazel -n '__tazel_needs_subcmd tool' -a 'launch create-wrapper'");
        AppendFishValueOption(sb, "__fish_seen_subcommand_from tool", "output-dir", null, "Output directory", shortOpt: "o", requireFiles: true);
        sb.AppendLine("complete -c tazel -n '__tazel_needs_subcmd ignore' -a 'validate why new add delete'");
        AppendFishValueOption(sb, "__fish_seen_subcommand_from ignore; and __fish_seen_subcommand_from new", "from", null, "Source gitignore file", requireFiles: true);
        sb.AppendLine($"complete -c tazel -n '__tazel_needs_subcmd doc' -a '{ShellCompletion.DocSubjects}'");
        sb.AppendLine($"complete -c tazel -n '__fish_seen_subcommand_from doc; and __fish_seen_subcommand_from cli' -a '{string.Join(' ', CommandLine.Commands)}'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from doc' -l short -d 'Title and summary'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from doc' -l long -d 'The whole document'");
        sb.AppendLine("complete -c tazel -n '__tazel_needs_subcmd plugin' -a 'trust untrust trusted push yank unyank'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from plugin; and __fish_seen_subcommand_from trust' -l allow-programs -d 'Let its steps run programs'");
        sb.AppendLine("complete -c tazel -n '__tazel_needs_subcmd ferme' -a 'serve worker token'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from ferme; and __fish_seen_subcommand_from token' -a 'create list revoke'");
        const string serve = "__fish_seen_subcommand_from ferme; and __fish_seen_subcommand_from serve";
        AppendFishValueOption(sb, serve, "listen", null, "Address to listen at");
        AppendFishValueOption(sb, serve, "certificate", null, "Certificate, PEM", requireFiles: true);
        AppendFishValueOption(sb, serve, "certificate-key", null, "Its key, PEM", requireFiles: true);
        AppendFishValueOption(sb, serve, "anonymous", "none cache-read cache-read,cache-write", "Scopes without a token");
        AppendFishValueOption(sb, serve, "instance", null, "Instance name");
        AppendFishValueOption(sb, serve, "max-size", null, "Size of the store");
        AppendFishValueOption(sb, serve, "max-blob-size", null, "Largest file");
        AppendFishValueOption(sb, serve, "execution", "true false", "Have actions run");
        const string worker = "__fish_seen_subcommand_from ferme; and __fish_seen_subcommand_from worker";
        AppendFishValueOption(sb, worker, "server", null, "Address of the Ferme");
        AppendFishValueOption(sb, worker, "token-file", null, "File with the token", requireFiles: true);
        AppendFishValueOption(sb, worker, "instance", null, "Instance name");
        AppendFishValueOption(sb, worker, "name", null, "Name of the worker");
        AppendFishValueOption(sb, worker, "slots", null, "Actions at once");
        AppendFishValueOption(sb, worker, "microvm-memory", null, "MiB of an action");
        AppendFishValueOption(sb, worker, "microvm-cpus", null, "Processors of an action");
        AppendFishValueOption(sb, worker, "properties", null, "What the worker offers besides");
        AppendFishValueOption(sb, worker, "max-size", null, "Size of the kept inputs");
        AppendFishValueOption(sb, worker, "min-free", null, "Space left on the disk");
        AppendFishValueOption(sb, "__fish_seen_subcommand_from ferme", "directory", null, "Directory of the store", requireFiles: true);
        AppendFishValueOption(sb, "__fish_seen_subcommand_from ferme", "options-file", null, "Settings file", requireFiles: true);
        AppendFishValueOption(sb, "__fish_seen_subcommand_from ferme; and __fish_seen_subcommand_from create", "scopes", "cache-read cache-write cache-read,cache-write execute worker", "Scopes of the token");
        sb.AppendLine("complete -c tazel -n '__tazel_needs_subcmd toolchain' -a 'list which doctor fetch'");
        AppendFishValueOption(sb, "__fish_seen_subcommand_from toolchain; and __fish_seen_subcommand_from which", "platform", null, "Target platform");
        AppendFishValueOption(sb, "__fish_seen_subcommand_from toolchain; and __fish_seen_subcommand_from which", "mode", "debug release", "Build mode");
        sb.AppendLine("complete -c tazel -n '__tazel_needs_subcmd limited-time' -a 'C#'");
        return sb.ToString().TrimEnd();
    }

    private static void AppendFishValueOption(
        StringBuilder sb, string? condition, string longOpt, string? values, string description,
        string? shortOpt = null, bool requireFiles = false)
    {
        var cond = condition is null ? "" : $" -n '{condition}'";
        var shortPart = shortOpt is null ? "" : $" -s {shortOpt}";
        var mode = requireFiles ? "-r" : "-x";
        var valuesArg = values is null ? "" : $" -a '{values}'";
        sb.AppendLine($"complete -c tazel{cond}{shortPart} -l {longOpt} {mode}{valuesArg} -d '{description}'");
        if (values is not null)
        {
            sb.AppendLine($"complete -c tazel{cond} -a '(__tazel_complete_colon_opt --{longOpt} {values})' -d '{description}'");
        }
    }

    internal static string PowerShell()
    {
        var docSubjects = string.Join(", ", ShellCompletion.DocSubjects.Split(' ').Select(subject => $"'{subject}'"));
        var psCommands = string.Join(", ", CommandLine.Commands.Select(command => $"'{command}'"));
        // Strictly compatible with Windows PowerShell 5.1 and later (no PowerShell 7-only syntax).
        var commandList = string.Join(", ", CommandLine.Commands.Select(c => $"'{c}'"));
        var globalList = string.Join(", ", ShellCompletion.GlobalFlags.Select(f => $"'{f}'"));
        var buildList = string.Join(", ", ShellCompletion.BuildFlags.Select(f => $"'{f}'"));
        return $$"""
            # Tazel shell completion for PowerShell (requires PowerShell 5.1 or later).
            # Load in the current shell: tazel shell-completion powershell | Out-String | Invoke-Expression

            Register-ArgumentCompleter -Native -CommandName 'tazel' -ScriptBlock {
                param($wordToComplete, $commandAst, $cursorPosition)

                $commands = @({{commandList}})
                $globalOptions = @({{globalList}})
                $buildOptions = @({{buildList}})

                $elements = @()
                foreach ($el in $commandAst.CommandElements) {
                    $elements += $el.Extent.Text
                }

                $valueOpts = @('--color', '--progress', '--dotnet-settings', '--message-format', '--message-language', '--mode', '--platform', '--jobs', '--feature', '--nofeature', '--compiler-options', '--c-compiler-options', '--cpp-compiler-options', '--linker-options', '--zig-compiler-options', '--output', '--output-dir', '-o', '--algorithm')
                $cmd = $null
                $subcmd = $null
                $skipNext = $false
                for ($i = 1; $i -lt $elements.Count; $i++) {
                    $token = $elements[$i]
                    if ($token -eq $wordToComplete -and $i -eq ($elements.Count - 1)) {
                        continue
                    }
                    if ($skipNext) {
                        $skipNext = $false
                        continue
                    }
                    if ($valueOpts -contains $token) {
                        $skipNext = $true
                        continue
                    }
                    if ($token.StartsWith('-')) {
                        continue
                    }
                    if ($null -eq $cmd) {
                        $cmd = $token
                    } elseif ($null -eq $subcmd) {
                        $subcmd = $token
                    }
                }

                $prev = ''
                if ($elements.Count -ge 2) {
                    if ([string]::IsNullOrEmpty($wordToComplete)) {
                        $prev = $elements[$elements.Count - 1]
                    } elseif ($elements.Count -ge 3) {
                        $prev = $elements[$elements.Count - 2]
                    }
                }

                $candidates = @()
                if ($prev -eq '--color' -or $prev -eq '--progress') {
                    $candidates = @('always', 'auto', 'never')
                } elseif ($prev -eq '--message-format') {
                    $candidates = @('rich-stdio', 'script-friendly-stdio', 'jsonl', 'xml')
                } elseif ($prev -eq '--message-language') {
                    $candidates = @('auto', 'en-us', 'fr-fr', 'pt-br', 'de-de', 'ko-kr', 'zu-za', 'en-au', 'ru-ru')
                } elseif ($prev -eq '--mode') {
                    $candidates = @('debug', 'release')
                } elseif ($prev -eq '--algorithm') {
                    $candidates = @('ed25519+ml-dsa-65', 'ml-dsa', 'ml-dsa-65', 'ml-dsa-87', 'ed25519', 'ecdsa-p384', 'ml-kem-768')
                } elseif (($prev -eq '--output' -or $prev -eq '-o') -and $cmd -eq 'license') {
                    $candidates = @('text', 'md', 'markdown', 'rst')
                } elseif ($prev -eq '--output' -and ($cmd -eq 'query' -or $cmd -eq 'cquery' -or $cmd -eq 'aquery')) {
                    $candidates = @('label', 'label_kind')
                } elseif ($null -eq $cmd) {
                    $candidates = $commands + $globalOptions
                } else {
                    $candidates = $globalOptions
                    switch ($cmd) {
                        'build'            { $candidates += $buildOptions }
                        'run'              { $candidates += $buildOptions }
                        'test'             { $candidates += $buildOptions }
                        'coverage'         { $candidates += $buildOptions }
                        'query'            { $candidates += @('--output') }
                        'cquery'           { $candidates += @('--output') + $buildOptions }
                        'aquery'           { $candidates += @('--output') + $buildOptions }
                        'clean'            { $candidates += @('--expunge') }
                        'help'             { $candidates += @('--short', '--long'); if ($null -eq $subcmd) { $candidates += $commands } }
                        'explain'          { $candidates += @('--short', '--long') }
                        'license'          { $candidates += @('--output', '-o') }
                        'shell-completion' { if ($null -eq $subcmd) { $candidates += @('bash', 'zsh', 'fish', 'powershell') } }
                        'cache'            { $candidates += @('--algorithm', '--remote'); if ($null -eq $subcmd) { $candidates += @('keygen', 'validate', 'repair') } }
                        'dotnet'           { if ($null -eq $subcmd) { $candidates += @('get', 'what-is', 'daemon') } elseif ($subcmd -eq 'daemon') { $candidates += @('start', 'restart', 'terminate', 'kill') } }
                        'settings'         { $candidates += @('--user', '--project', '--local', '--properties'); if ($null -eq $subcmd) { $candidates += @('validate', 'what-is', 'get', 'edit', 'delete') } }
                        'options'          { $candidates += @('--user', '--project', '--local', '--create'); if ($null -eq $subcmd) { $candidates += @('validate', 'get', 'what-is', 'update') } }
                        'custom-cmds'      { $candidates += @('--user', '--project', '--local'); if ($null -eq $subcmd) { $candidates += @('validate') } }
                        'envs'             { $candidates += @('--user', '--project', '--local'); if ($null -eq $subcmd) { $candidates += @('validate') } }
                        'tool'             { $candidates += @('--output-dir', '-o'); if ($null -eq $subcmd) { $candidates += @('launch', 'create-wrapper') } }
                        'ignore'           { if ($null -eq $subcmd) { $candidates += @('validate', 'why', 'new', 'add', 'delete') } elseif ($subcmd -eq 'new') { $candidates += @('--from') } }
                        'toolchain'        { if ($null -eq $subcmd) { $candidates += @('list', 'which', 'doctor', 'fetch') } elseif ($subcmd -eq 'which') { $candidates += @('--platform', '--mode') } }
                        'ferme'            { $candidates += @('--directory', '--options-file'); if ($null -eq $subcmd) { $candidates += @('serve', 'worker', 'token') } elseif ($subcmd -eq 'serve') { $candidates += @('--listen', '--certificate', '--certificate-key', '--anonymous', '--instance', '--max-size', '--max-blob-size', '--execution') } elseif ($subcmd -eq 'worker') { $candidates += @('--server', '--token-file', '--instance', '--name', '--slots', '--microvm-memory', '--microvm-cpus', '--properties', '--max-size', '--min-free') } else { $candidates += @('create', 'list', 'revoke', '--scopes') } }
                        'plugin'           { if ($null -eq $subcmd) { $candidates += @('trust', 'untrust', 'trusted', 'push', 'yank', 'unyank') } elseif ($subcmd -eq 'trust') { $candidates += @('--allow-programs') } }
                        'doc'              { $candidates += @('--short', '--long'); if ($null -eq $subcmd) { $candidates += @({{docSubjects}}) } elseif ($subcmd -eq 'cli') { $candidates += @({{psCommands}}) } }
                        'mod'              { $candidates += @('--locked', '--frozen', '--offline', '--all-features', '--duplicates', '-d', '--invert', '-i', '--depth', '--path', '--format'); if ($null -eq $subcmd) { $candidates += @('graph', 'deps', 'explain', 'tidy', 'resolve', 'diff', 'merge', 'export', 'verify') } }
                        'update'           { $candidates += @('--locked', '--frozen', '--offline') }
                        'fetch'            { $candidates += @('--locked', '--frozen', '--offline') }
                        'limited-time'     { if ($null -eq $subcmd) { $candidates += @('C#') } }
                    }
                }

                $candidates | Where-Object { $_ -like "$wordToComplete*" } | ForEach-Object {
                    [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterValue', $_)
                }
            }
            """;
    }
}

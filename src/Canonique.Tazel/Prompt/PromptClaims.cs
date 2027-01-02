// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Prompt;

/// <summary>What a command changes, which decides what may run beside it.</summary>
internal enum PromptReach
{
    /// <summary>Nothing that another command could miss.</summary>
    Reads,

    /// <summary>The state or the files of its module.</summary>
    Module,

    /// <summary>What belongs to the installation: settings of the user, plugins, tokens, registries, the Trash.</summary>
    Installation,

    /// <summary>It gives the terminal to a program, or asks questions there.</summary>
    Terminal,
}

/// <summary>What the commands of an entry claim for themselves.</summary>
/// <param name="Modules">The modules whose state they write.</param>
/// <param name="Files">The files their output goes into.</param>
/// <param name="Changes">Whether they do more than read.</param>
/// <param name="Installation">The command that changes the installation, if one does.</param>
/// <param name="Terminal">The command that needs the terminal for itself, if one does.</param>
/// <param name="Leaves">Whether the entry leaves the prompt.</param>
internal sealed record PromptClaims(
    IReadOnlySet<string> Modules, IReadOnlySet<string> Files, bool Changes, string? Installation, string? Terminal, bool Leaves)
{
    // Every command takes a side; a test finds one that does not.
    private static readonly Dictionary<Type, PromptReach> Reaches = new()
    {
        [typeof(HelpCommand)] = PromptReach.Reads,
        [typeof(ExplainCommand)] = PromptReach.Reads,
        [typeof(VersionCommand)] = PromptReach.Reads,
        [typeof(LicenseCommand)] = PromptReach.Reads,
        [typeof(DocCommand)] = PromptReach.Reads,
        [typeof(MachineReadableCliCommand)] = PromptReach.Reads,
        [typeof(ShellCompletionCommand)] = PromptReach.Reads,
        [typeof(DotnetGetCommand)] = PromptReach.Reads,
        [typeof(DotnetWhatIsCommand)] = PromptReach.Reads,
        [typeof(DoctorCommand)] = PromptReach.Reads,
        [typeof(DumpCommand)] = PromptReach.Reads,
        [typeof(LogCommand)] = PromptReach.Reads,
        [typeof(TraceCommand)] = PromptReach.Reads,
        [typeof(QueryCommand)] = PromptReach.Reads,
        [typeof(IdeCompdbCommand)] = PromptReach.Reads,
        [typeof(IdeWorkspaceCommand)] = PromptReach.Reads,
        [typeof(IdeScriptOptionsCommand)] = PromptReach.Reads,
        [typeof(CacheKeygenCommand)] = PromptReach.Reads,
        [typeof(ValidateCommand)] = PromptReach.Reads,
        [typeof(BuildCommand)] = PromptReach.Module,
        [typeof(TestCommand)] = PromptReach.Module,
        [typeof(CoverageCommand)] = PromptReach.Module,
        [typeof(DistCommand)] = PromptReach.Module,
        [typeof(FetchCommand)] = PromptReach.Module,
        [typeof(ModulesCommand)] = PromptReach.Module,
        [typeof(UpdateCommand)] = PromptReach.Module,
        [typeof(VendorCommand)] = PromptReach.Module,
        [typeof(CleanCommand)] = PromptReach.Module,
        [typeof(PackageCommand)] = PromptReach.Module,
        [typeof(PushCommand)] = PromptReach.Module,
        [typeof(GitAddCommand)] = PromptReach.Module,
        [typeof(IgnoreCommand)] = PromptReach.Module,
        [typeof(MigrateCommand)] = PromptReach.Module,
        [typeof(CacheCheckCommand)] = PromptReach.Module,
        [typeof(ToolWrapperCommand)] = PromptReach.Module,
        [typeof(YankCommand)] = PromptReach.Installation,
        [typeof(TrashCommand)] = PromptReach.Installation,
        [typeof(SettingsCommand)] = PromptReach.Installation,
        [typeof(FermeSettingsCommand)] = PromptReach.Installation,
        [typeof(OptionsCommand)] = PromptReach.Installation,
        [typeof(RegistriesCommand)] = PromptReach.Installation,
        [typeof(ToolchainCommand)] = PromptReach.Installation,
        [typeof(PluginsCommand)] = PromptReach.Installation,
        [typeof(DaemonCommand)] = PromptReach.Installation,
        [typeof(LogoutCommand)] = PromptReach.Installation,
        [typeof(LoginCommand)] = PromptReach.Terminal,
        [typeof(FermeCommand)] = PromptReach.Terminal,
        [typeof(NewCommand)] = PromptReach.Terminal,
        [typeof(InitCommand)] = PromptReach.Terminal,
        [typeof(RunCommand)] = PromptReach.Terminal,
        [typeof(ExecCommand)] = PromptReach.Terminal,
        [typeof(CustomCommandLine)] = PromptReach.Terminal,
        [typeof(ToolLaunchCommand)] = PromptReach.Terminal,
        [typeof(PromptCommand)] = PromptReach.Reads,
    };

    /// <summary>What a command reaches, or null for one in no list.</summary>
    internal static PromptReach? ReachOf(Command command) => command switch
    {
        CacheCheckCommand { Repair: false } => PromptReach.Reads,
        TrashCommand { Action: TrashAction.List or TrashAction.Size } => PromptReach.Reads,
        ToolchainCommand { Action: not ToolchainAction.Fetch } => PromptReach.Reads,
        _ => Reaches.TryGetValue(command.GetType(), out var reach) ? reach : null,
    };

    /// <summary>What <paramref name="commands"/> claim when they begin in <paramref name="directory"/>.</summary>
    public static PromptClaims Of(IReadOnlyList<PromptCommandLine> commands, string directory)
    {
        ArgumentNullException.ThrowIfNull(commands);
        var modules = new HashSet<string>(StringComparer.Ordinal);
        var files = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var (changes, leaves) = (false, false);
        string? installation = null;
        string? terminal = null;
        foreach (var command in commands)
        {
            files.UnionWith(command.Redirections.Where(one => one.To is PromptTarget.File or PromptTarget.EndOfFile)
                .Select(one => Path.GetFullPath(one.File, directory)));
            if (command.IsOwn)
            {
                leaves |= command.Words is [":quit"];
                directory = command.Words is [":cd", var path] ? PromptPaths.Of(path, directory) : directory;
                continue;
            }

            var reach = ReachOf(command.Words);
            changes |= reach != PromptReach.Reads;
            installation ??= reach == PromptReach.Installation ? command.Words[0] : null;
            terminal ??= reach == PromptReach.Terminal ? command.Words[0] : null;
            if (reach == PromptReach.Module)
            {
                modules.Add(ModuleFiles.RootOf(directory) ?? directory);
            }
        }

        return new PromptClaims(modules, files, changes, installation, terminal, leaves);
    }

    // One in no list could do anything, and one that cannot be read only says so.
    private static PromptReach ReachOf(IReadOnlyList<string> words)
    {
        try
        {
            return ReachOf(CommandLine.Parse([.. words])) ?? PromptReach.Terminal;
        }
        catch (CommandLineException)
        {
            return PromptReach.Reads;
        }
    }

    /// <summary>Why this may not run beside <paramref name="other"/>, which was sent before; null when nothing speaks against it.</summary>
    public string? ConflictWith(PromptClaims other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Leaves ? "commands still run"
            : Terminal is not null ? $"{Terminal} needs the terminal for itself"
            : other.Terminal is not null ? $"{other.Terminal} will need the terminal for itself"
            : Files.FirstOrDefault(other.Files.Contains) is { } file ? $"both write {file}"
            : Modules.FirstOrDefault(other.Modules.Contains) is { } module ? $"both write the state of {module}"
            : Installation is not null && other.Changes ? $"{Installation} can change what the other depends on"
            : other.Installation is not null && Changes ? $"{other.Installation} can change what this depends on"
            : null;
    }
}

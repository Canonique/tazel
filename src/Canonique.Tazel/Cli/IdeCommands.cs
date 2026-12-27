// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Output;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Cli;

/// <summary>Implements <c>tazel ide compdb</c>: generates deterministic <c>compile_commands.json</c> for C/C++/ObjC tools.</summary>
internal sealed class IdeCommands(Reporter reporter, string workingDirectory, Version tazelVersion)
{
    private static readonly HashSet<string> SourceExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".c", ".cc", ".cpp", ".cxx", ".m", ".mm",
    };

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>Plans the selected targets and writes <c>compile_commands.json</c>.</summary>
    public async Task<int> CompdbAsync(IdeCompdbCommand command)
    {
        var mode = command.Flags.Mode ?? BuildMode.Debug;
        var platform = await PlatformChoice.ResolveAsync(command.Flags, null, workingDirectory, mode, tazelVersion)
            .ConfigureAwait(false);
        var settingsRegistry = new BuildSettingsRegistry(command.Flags.BuildSettings);
        var workspace = await Workspace.LoadAsync(
            workingDirectory, new BuildContext(mode, platform, settingsRegistry), tazelVersion, reporter.Status).ConfigureAwait(false);
        var selector = new Selector(workspace, platform);
        var patterns = command.Labels.Count == 0 ? (IReadOnlyList<string>)["//..."] : command.Labels;
        var selected = selector.Select(patterns, workingDirectory, _ => true, "a target");

        var buildOptions = new BuildOptions
        {
            Mode = mode,
            Platform = platform,
            FeaturesOn = command.Flags.FeaturesOn,
            FeaturesOff = command.Flags.FeaturesOff,
            CompilerOptions = command.Flags.CompilerOptions,
            CCompilerOptions = command.Flags.CCompilerOptions,
            CppCompilerOptions = command.Flags.CppCompilerOptions,
            LinkerOptions = command.Flags.LinkerOptions,
            ZigCompilerOptions = command.Flags.ZigCompilerOptions,
            BuildSettings = workspace.NonDefaultBuildSettings,
            SourceDigests = command.Flags.SourceDigests ?? Dsl.Options.TazelOptionsFile.Effective(workingDirectory).Options.SourceDigests,
        };
        var planner = new Planner(workspace, buildOptions, new ToolchainChooser(workspace, platform));
        var entries = CollectEntries(workspace.Main.Root, selected, selector, planner);

        var destination = string.IsNullOrWhiteSpace(command.OutputPath)
            ? Path.Combine(workspace.Main.Root, "compile_commands.json")
            : Path.GetFullPath(command.OutputPath, workingDirectory);
        var parent = Path.GetDirectoryName(destination);
        if (!string.IsNullOrWhiteSpace(parent) && !Directory.Exists(parent))
        {
            throw new ProjectException($"output directory '{parent}' does not exist");
        }

        await File.WriteAllTextAsync(destination, JsonSerializer.Serialize(entries, JsonOptions) + Environment.NewLine)
            .ConfigureAwait(false);
        reporter.Success($"wrote {entries.Count} compile command{(entries.Count == 1 ? "" : "s")} to {destination}");
        return 0;
    }

    private static List<CompileCommandEntry> CollectEntries(
        string root, IReadOnlyList<ProjectTarget> targets, Selector selector, Planner planner)
    {
        var seen = new HashSet<BuildAction>();
        var entries = new List<CompileCommandEntry>();
        foreach (var target in targets.Where(t => selector.Incompatibility(t) is null))
        {
            if (planner.Plan(target).Main is not { } main)
            {
                continue;
            }

            VisitAction(main, root, seen, entries);
        }

        return entries
            .OrderBy(e => e.File, StringComparer.Ordinal)
            .ThenBy(e => e.Output, StringComparer.Ordinal)
            .ToList();
    }

    private static void VisitAction(
        BuildAction action, string root, HashSet<BuildAction> seen, List<CompileCommandEntry> entries)
    {
        if (!seen.Add(action))
        {
            return;
        }

        foreach (var dep in action.Prerequisites)
        {
            VisitAction(dep, root, seen, entries);
        }

        if (TryBuildEntry(action, root) is { } entry)
        {
            entries.Add(entry);
        }
    }

    private static CompileCommandEntry? TryBuildEntry(BuildAction action, string root)
    {
        if (action.Work is not null || action.Command.Count == 0)
        {
            return null;
        }

        var isCompile = action.Command.Any(arg => arg is "-c" or "/c");
        if (!isCompile)
        {
            return null;
        }

        var source = action.Inputs.FirstOrDefault(path => SourceExtensions.Contains(Path.GetExtension(path)));
        if (source is null)
        {
            return null;
        }

        var output = action.Outputs.Count > 0 ? action.Outputs[0] : "";
        return new CompileCommandEntry(root, source, action.Command, output);
    }

    private sealed record CompileCommandEntry(
        string Directory,
        string File,
        IReadOnlyList<string> Arguments,
        string Output);
}

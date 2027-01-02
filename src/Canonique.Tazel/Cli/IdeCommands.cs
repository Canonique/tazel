// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Output;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Cli;

/// <summary>Implements <c>tazel ide</c>: what IDEs and language servers ask of a module.</summary>
internal sealed class IdeCommands(Reporter reporter, string workingDirectory, Version tazelVersion)
{
    private static readonly HashSet<string> SourceExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".c", ".cc", ".cpp", ".cxx", ".m", ".mm",
    };

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    // Absent fields are left out, and text stays as it is: the documents are read as JSON, never placed in HTML.
    private static readonly JsonSerializerOptions DocumentOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Prints or writes the model of the module, without building anything.</summary>
    public async Task<int> WorkspaceAsync(IdeWorkspaceCommand command)
    {
        var (workspace, selected, selector, planner) = await PrepareAsync(command.Flags, command.Labels, looksOnly: true).ConfigureAwait(false);
        return await WriteAsync(IdeWorkspace.Of(workspace, selected, selector, planner, workingDirectory), command.OutputPath).ConfigureAwait(false);
    }

    /// <summary>Prints or writes what a project file is compiled with.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "ExecutionScope owns and disposes the PluginHostSession returned by SessionAsync.")]
    public async Task<int> ScriptOptionsAsync(IdeScriptOptionsCommand command, CancellationToken cancel)
    {
        var file = Path.GetFullPath(command.File, workingDirectory);
        var isModule = Path.GetFileName(file) == ModuleFiles.ModuleFile;
        if (!isModule && Path.GetFileName(file) != ModuleFiles.BuildFile)
        {
            throw new CommandLineException($"tazel ide script-options takes a {ModuleFiles.ModuleFile} or a {ModuleFiles.BuildFile}, not '{command.File}'");
        }

        var (references, imports) = ScriptHost.CompiledWith;
        if (!isModule)
        {
            var directory = Path.GetDirectoryName(file)!;
            var module = await Workspace.LoadMainModuleAsync(directory, tazelVersion).ConfigureAwait(false);
            var plugins = PluginPackages.Prepare(module.Root, module);
            if (plugins.Count > 0)
            {
                var context = new BuildContext(BuildMode.Debug, Host.Platform, new BuildSettingsRegistry([]));
                var worker = await ExecutionScope.Current.SessionAsync(plugins, module.Root, context, reporter.Status, cancel).ConfigureAwait(false);
                references = [.. references, .. worker.References];
                imports = [.. imports, .. worker.Imports];
            }
        }

        return await WriteAsync(new IdeScriptOptions(IdeWorkspace.CurrentVersion, file, "csharp-script/latest",
            (isModule ? typeof(Dsl.Module.Prelude.ModuleGlobals) : typeof(BuildGlobals)).FullName!, imports, references), command.OutputPath).ConfigureAwait(false);
    }

    private async Task<int> WriteAsync<T>(T document, string? outputPath)
    {
        var json = JsonSerializer.Serialize(document, DocumentOptions);
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            reporter.Json(json);
            return 0;
        }

        var destination = Destination(outputPath);
        await File.WriteAllTextAsync(destination, json + Environment.NewLine).ConfigureAwait(false);
        reporter.Success($"wrote {destination}");
        return 0;
    }

    // The file to write, whose directory is made: an IDE names one of its own, which may not be there yet.
    private string Destination(string outputPath)
    {
        var destination = Path.GetFullPath(outputPath, workingDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        return destination;
    }

    private async Task<(Workspace Workspace, IReadOnlyList<ProjectTarget> Selected, Selector Selector, Planner Planner)> PrepareAsync(
        BuildFlags flags, IReadOnlyList<string> labels, bool looksOnly)
    {
        var mode = flags.Mode ?? BuildMode.Debug;
        var platform = await PlatformChoice.ResolveAsync(flags, null, workingDirectory, mode, tazelVersion)
            .ConfigureAwait(false);
        var settingsRegistry = new BuildSettingsRegistry(flags.BuildSettings);
        var workspace = await Workspace.LoadAsync(
            workingDirectory, new BuildContext(mode, platform, settingsRegistry), tazelVersion, reporter.Status).ConfigureAwait(false);
        var selector = new Selector(workspace, platform) { LooksOnly = looksOnly };
        var patterns = labels.Count == 0 ? (IReadOnlyList<string>)["//..."] : labels;
        // A module that somebody has just begun has no package yet, which is an empty model and no error.
        var selected = looksOnly && labels.Count == 0 && workspace.Packages.Count == 0
            ? []
            : selector.Select(patterns, workingDirectory, _ => true, "a target");

        var buildOptions = new BuildOptions
        {
            Mode = mode,
            Platform = platform,
            FeaturesOn = flags.FeaturesOn,
            FeaturesOff = flags.FeaturesOff,
            CompilerOptions = flags.CompilerOptions,
            CCompilerOptions = flags.CCompilerOptions,
            CppCompilerOptions = flags.CppCompilerOptions,
            LinkerOptions = flags.LinkerOptions,
            ZigCompilerOptions = flags.ZigCompilerOptions,
            BuildSettings = workspace.NonDefaultBuildSettings,
            SourceDigests = Commands.SourceDigestsOf(flags, workingDirectory, platform),
        };
        return (workspace, selected, selector, new Planner(workspace, buildOptions, new ToolchainChooser(workspace, platform)));
    }

    /// <summary>Plans the selected targets and writes <c>compile_commands.json</c>.</summary>
    public async Task<int> CompdbAsync(IdeCompdbCommand command)
    {
        var (workspace, selected, selector, planner) = await PrepareAsync(command.Flags, command.Labels, looksOnly: false).ConfigureAwait(false);
        var entries = CollectEntries(workspace.Main.Root, selected, selector, planner);

        var destination = string.IsNullOrWhiteSpace(command.OutputPath)
            ? Path.Combine(workspace.Main.Root, "compile_commands.json")
            : Destination(command.OutputPath);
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

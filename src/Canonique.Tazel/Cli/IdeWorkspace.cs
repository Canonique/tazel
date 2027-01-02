// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Configuration;
using Canonique.Tazel.Dsl.Options;
using Canonique.Tazel.Dsl.Settings;
using Canonique.Tazel.PluginApi.Steps;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Cli;

/// <summary>The document of <c>tazel ide workspace</c>: what an IDE has to know of a module, in one answer.</summary>
/// <param name="Version">The version of the document; <c>docs/ide.md</c> says what it promises.</param>
/// <param name="Tazel">The version of Tazel that wrote it.</param>
/// <param name="Root">The directory of the module, which the other paths are relative to.</param>
/// <param name="Module">Its group, name and version.</param>
/// <param name="Configuration">The mode and the platform it was made for.</param>
/// <param name="Targets">The targets that the labels select, in the order of the selection.</param>
/// <param name="Watch">Every path whose change, appearance or removal can change this document.</param>
internal sealed record IdeWorkspace(
    string Version, string Tazel, string Root, IdeModule Module, IdeConfiguration Configuration, IReadOnlyList<IdeTarget> Targets,
    IReadOnlyList<string> Watch)
{
    public const string CurrentVersion = "0.1";

    /// <summary>The document for <paramref name="selected"/> targets of <paramref name="workspace"/>.</summary>
    public static IdeWorkspace Of(
        Workspace workspace, IReadOnlyList<ProjectTarget> selected, Selector selector, Planner planner, string workingDirectory)
    {
        var main = workspace.Main;
        var lines = new Dictionary<string, string[]>(StringComparer.Ordinal);
        return new IdeWorkspace(
            CurrentVersion, Commands.TazelVersion.ToString(3), main.Root,
            new IdeModule(main.Info.Group, main.Info.Name, main.Info.Version.ToString()),
            new IdeConfiguration(planner.Options.Mode.ToString().ToLowerInvariant(), planner.Options.Platform.Name(), planner.Layout.OutRoot),
            [.. selected.Select(target => TargetOf(target, selector, planner, lines))], WatchOf(workspace, workingDirectory));
    }

    private static IdeTarget TargetOf(ProjectTarget target, Selector selector, Planner planner, Dictionary<string, string[]> lines)
    {
        var (file, line) = PlaceOf(target.Place);
        var found = new IdeTarget(
            target.Label.ToString(), target.Kind == TargetKind.Step ? "Step" : $"{target.Family}.{target.Kind}", file, line,
            ColumnOf(Path.Combine(target.Module.Root, file), line, target.Label.Name, lines))
        {
            Tags = target.Settings.Tags,
            Depends = [.. target.Dependencies.Select(dependency => dependency.Label.ToString())],
            Runnable = target.IsRunnable,
            Test = target.Kind == TargetKind.Test,
        };
        if (selector.Incompatibility(target) is { } incompatible)
        {
            return found with { Incompatible = incompatible };
        }

        try
        {
            return Planned(found, target, planner);
        }
        catch (Exception error) when (error is ProjectException or ToolException)
        {
            // One target that cannot be planned, for a source that is not there yet, leaves the others to the IDE.
            return found with { Error = error.Message };
        }
    }

    private static IdeTarget Planned(IdeTarget found, ProjectTarget target, Planner planner)
    {
        var files = planner.PlannedFiles(target).ToList();
        var (sources, headers) = target.Settings switch
        {
            CCSettings => (files[0].Concat(files[4]), files[1].Concat(files[2])),
            ZigCompiledSettings => (files[0].Concat(files[1]), Enumerable.Empty<string>()),
            ZigModuleSettings or StepSettings => (files[0], []),
            _ => ([], []),
        };
        var products = planner.Plan(target);
        var compiles = new List<BuildAction>();
        var seen = new HashSet<BuildAction>();
        Visit(products.Main);
        return found with
        {
            Sources = [.. sources.Distinct(StringComparer.Ordinal)],
            Headers = [.. headers.Distinct(StringComparer.Ordinal)],
            IncludeDirectories = Options("-I"),
            Defines = Options("-D"),
            Compile = [.. compiles.Select(action => new IdeCompile(action.Inputs[0], action.Command)).OrderBy(entry => entry.File, StringComparer.Ordinal)],
            Toolchain = products.UsedCCToolchains is [var used, ..] ? new IdeToolchain(used.Name, used.C.ToString(), used.Cpp.ToString()) : null,
            Outputs = [.. (products.Main?.Outputs ?? []).Concat(new[] { products.Executable, products.Library }.OfType<string>())
                .Distinct(StringComparer.Ordinal)],
            Executable = products.Executable,
        };

        void Visit(BuildAction? action)
        {
            // The actions of what it depends on belong to those targets.
            if (action is null || !string.Equals(action.Target, found.Label, StringComparison.Ordinal) || !seen.Add(action))
            {
                return;
            }

            if (action.Kind == ActionKind.Compile)
            {
                compiles.Add(action);
            }

            action.Prerequisites.ForEach(Visit);
        }

        // As the compiler gets them, with those of the targets it depends on.
        List<string> Options(string option) => [.. compiles.SelectMany(action => action.Command)
            .Where(argument => argument.Length > 2 && argument.StartsWith(option, StringComparison.Ordinal))
            .Select(argument => argument[2..]).Distinct(StringComparer.Ordinal)];
    }

    // file:line, where the file of another module begins with @repository//.
    private static (string File, int Line) PlaceOf(string place)
    {
        var colon = place.LastIndexOf(':');
        var file = place[..colon];
        var inside = file.IndexOf("//", StringComparison.Ordinal);
        return (inside < 0 ? file : file[(inside + 2)..], int.Parse(place[(colon + 1)..], CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// The column of the name of a target in the line of its declaration. C# tells a call its line and not its column, so the
    /// name is looked for; one that is put together in code is not there, and then it is where the line begins.
    /// </summary>
    private static int ColumnOf(string file, int line, string name, Dictionary<string, string[]> read)
    {
        if (!read.TryGetValue(file, out var lines))
        {
            read[file] = lines = File.ReadAllLines(file);
        }

        if (line > lines.Length)
        {
            return 1;
        }

        var text = lines[line - 1];
        var quoted = text.IndexOf($"\"{name}\"", StringComparison.Ordinal);
        return (quoted >= 0 ? quoted : text.Length - text.TrimStart().Length) + 1;
    }

    private static List<string> WatchOf(Workspace workspace, string workingDirectory)
    {
        var files = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var module in workspace.External.Values.Prepend(workspace.Main))
        {
            files.UnionWith(new[] { ModuleFiles.ModuleFile, TazelSettings.FileName, Dsl.Envs.TazelEnvsFile.FileName, Project.Ignore.IgnoreFile.FileName }
                .Select(name => Path.Combine(module.Root, name)));
            foreach (var package in workspace.Packages.Where(package => package.Repository == module.Repository))
            {
                files.Add(Path.Combine(module.Root, package.Path, ModuleFiles.BuildFile));
                AddIgnoreFiles(files, module.Root, package.Path);
            }
        }

        foreach (var name in new[] { TazelSettings.FileName, TazelOptions.FileName })
        {
            files.UnionWith(ConfigurationLayers.For(name, workingDirectory).Select(layer => layer.File));
            files.UnionWith(new[] { LayerKind.User, LayerKind.Project, LayerKind.Local }
                .Select(kind => ConfigurationLayers.FileOf(kind, name, workingDirectory)));
        }

        // The path of a package has forward slashes on Windows too; an IDE compares these with the paths it is told.
        return [.. files.Select(Path.GetFullPath).Distinct(StringComparer.Ordinal)];
    }

    // Each directory down to a package can have a .tazelignore.
    private static void AddIgnoreFiles(SortedSet<string> files, string root, string package)
    {
        for (var at = package; !string.IsNullOrEmpty(at); at = Path.GetDirectoryName(at))
        {
            files.Add(Path.Combine(root, at, Project.Ignore.IgnoreFile.FileName));
        }
    }
}

/// <summary>The module of the document.</summary>
internal sealed record IdeModule(string Group, string Name, string Version);

/// <summary>What the document was made for: the mode, the platform and the directory of the outputs.</summary>
internal sealed record IdeConfiguration(string Mode, string Platform, string Outputs);

/// <summary>A target, with the place of its declaration.</summary>
internal sealed record IdeTarget(string Label, string Kind, string File, int Line, int Column)
{
    public IReadOnlyList<string> Tags { get; init; } = [];

    public IReadOnlyList<string> Depends { get; init; } = [];

    public bool Runnable { get; init; }

    public bool Test { get; init; }

    /// <summary>Why it does not build for the platform; then it has no files and commands.</summary>
    public string? Incompatible { get; init; }

    /// <summary>Why it cannot be planned; then it has no files and commands.</summary>
    public string? Error { get; init; }

    public IReadOnlyList<string> Sources { get; init; } = [];

    public IReadOnlyList<string> Headers { get; init; } = [];

    public IReadOnlyList<string> IncludeDirectories { get; init; } = [];

    public IReadOnlyList<string> Defines { get; init; } = [];

    /// <summary>The command that compiles each of its sources, run in the directory of the module.</summary>
    public IReadOnlyList<IdeCompile> Compile { get; init; } = [];

    public IdeToolchain? Toolchain { get; init; }

    /// <summary>The files that a build of it makes, for dependents and users.</summary>
    public IReadOnlyList<string> Outputs { get; init; } = [];

    /// <summary>The program among them, which a debugger starts.</summary>
    public string? Executable { get; init; }
}

internal sealed record IdeCompile(string File, IReadOnlyList<string> Arguments);

internal sealed record IdeToolchain(string Name, string C, string Cpp);

/// <summary>The document of <c>tazel ide script-options</c>: what a project file is compiled with, for a language server.</summary>
internal sealed record IdeScriptOptions(
    string Version, string File, string Language, string Globals, IReadOnlyList<string> Imports, IReadOnlyList<string> References);

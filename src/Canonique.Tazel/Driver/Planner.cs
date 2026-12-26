// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using Canonique.Tazel.CadreCeleste;
using Canonique.Tazel.Dsl;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.PluginApi.Steps;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Driver;

/// <summary>What a planned target makes, and what its dependents take from it.</summary>
internal sealed class TargetProducts : IContentHashable
{
    /// <summary>The action that makes the target's main file: the archive, the link or the zig command.</summary>
    public BuildAction? Main { get; set; }

    /// <summary>The file dependents link: a static library, a shared library or its import library.</summary>
    public string? Library { get; set; }

    public bool IsShared { get; set; }

    public bool AlwaysLink { get; set; }

    /// <summary>The program, for executables and tests.</summary>
    public string? Executable { get; set; }

    /// <summary>The directories of the shared libraries a program loads, for rpath and PATH.</summary>
    public List<string> SharedLibraryDirectories { get; } = [];

    /// <summary>Include directories for this target's dependents.</summary>
    public List<string> PublicIncludes { get; } = [];

    /// <summary>Macros for this target's dependents.</summary>
    public List<string> PublicDefines { get; } = [];

    /// <summary>Headers dependents may include, for the inputs of their compilations.</summary>
    public List<string> PublicHeaders { get; } = [];

    /// <summary>Actions whose outputs dependents' compilations read, such as headers zig emits.</summary>
    public List<BuildAction> HeaderActions { get; } = [];

    /// <summary>Linker options, frameworks and libraries that go to whatever links this library.</summary>
    public List<string> LinkTail { get; } = [];

    /// <summary>C/C++ toolchains used while planning this target, retained across Cadre Celeste green hits.</summary>
    public List<CCToolchain> UsedCCToolchains { get; } = [];

    /// <summary>
    /// Deterministic content hash of this target's planned products and reachable action DAG, used by Cadre Celeste
    /// for change pruning across dependent targets.
    /// </summary>
    public ContentHash ContentHash
    {
        get
        {
            var sb = new StringBuilder();
            sb.Append("lib=").Append(Library ?? "").Append('\0');
            sb.Append("shared=").Append(IsShared ? '1' : '0').Append('\0');
            sb.Append("always=").Append(AlwaysLink ? '1' : '0').Append('\0');
            sb.Append("exe=").Append(Executable ?? "").Append('\0');
            AppendList(sb, "rpath", SharedLibraryDirectories);
            AppendList(sb, "inc", PublicIncludes);
            AppendList(sb, "def", PublicDefines);
            AppendList(sb, "hdr", PublicHeaders);
            AppendList(sb, "tail", LinkTail);

            var visited = new HashSet<BuildAction>(ReferenceEqualityComparer.Instance);
            if (Main is not null)
            {
                sb.Append("main=");
                AppendAction(sb, Main, visited);
            }

            foreach (var headerAction in HeaderActions)
            {
                sb.Append("hdract=");
                AppendAction(sb, headerAction, visited);
            }

            return ContentHash.FromString(sb.ToString());
        }
    }

    private static void AppendList(StringBuilder sb, string tag, IReadOnlyList<string> items)
    {
        sb.Append(tag).Append('=');
        foreach (var item in items)
        {
            sb.Append(item).Append('\u001f');
        }

        sb.Append('\0');
    }

    private static void AppendAction(StringBuilder sb, BuildAction action, HashSet<BuildAction> visited)
    {
        var id = ActionStore.IdOf(action);
        sb.Append(id).Append('\u001e');
        if (!visited.Add(action))
        {
            return;
        }

        sb.Append((int)action.Kind).Append('\u001f');
        sb.Append(action.Key).Append('\u001f');
        sb.Append(action.Depfile ?? "").Append('\u001f');
        sb.Append(action.Identity ?? "").Append('\u001f');
        sb.Append(action.LogFile ?? "").Append('\u001f');
        if (action.Work is { } work)
        {
            // The key names a step, not its code: a step planned again is another one to what holds the old action.
            sb.Append(PlanInputs.IdentityOf(work)).Append('\u001f');
        }

        AppendList(sb, "in", action.Inputs);
        AppendList(sb, "out", action.Outputs);
        foreach (var prerequisite in action.Prerequisites)
        {
            AppendAction(sb, prerequisite, visited);
        }

        sb.Append('\0');
    }
}

/// <summary>Turns targets into the actions that build them.</summary>
internal sealed partial class Planner
{
    private readonly Dictionary<ProjectTarget, TargetProducts> _planned = [];
    private readonly Dictionary<(ProjectTarget Target, Files Files), IReadOnlyList<string>> _files = [];
    private readonly Dictionary<ProjectTarget, Files> _defaultZigSources = [];
    private readonly Dictionary<(Platform Platform, BuildMode Mode), Planner> _configurations;

    public Planner(Workspace workspace, BuildOptions options, ToolchainChooser toolchains)
        : this(workspace, options, toolchains, new Dictionary<(Platform Platform, BuildMode Mode), Planner>())
    {
    }

    private Planner(
        Workspace workspace,
        BuildOptions options,
        ToolchainChooser toolchains,
        Dictionary<(Platform Platform, BuildMode Mode), Planner> configurations)
    {
        Workspace = workspace;
        Options = options;
        Toolchains = toolchains;
        Layout = new OutputLayout(workspace.Main.Root, options);
        ActionEnvironment = Processes.ForActions().AsReadOnly();
        _configurations = configurations;
        _configurations[(options.Platform, options.Mode)] = this;
    }

    public Workspace Workspace { get; }

    public BuildOptions Options { get; }

    public ToolchainChooser Toolchains { get; }

    public OutputLayout Layout { get; }

    public ReadOnlyDictionary<string, string> ActionEnvironment { get; }

    /// <summary>All C/C++ toolchains used by this planner and any transitioned sub-planners.</summary>
    public IEnumerable<CCToolchain> AllUsedCCToolchains =>
        _configurations.Values
            .SelectMany(planner => planner.Toolchains.UsedCC.Concat(planner._planned.Values.SelectMany(products => products.UsedCCToolchains)))
            .Distinct();

    /// <summary>Returns the planner for <c>(platform, mode)</c>, creating it once per configuration in this graph.</summary>
    public Planner ForConfiguration(Platform platform, BuildMode mode)
    {
        if (_configurations.TryGetValue((platform, mode), out var existing))
        {
            return existing;
        }

        var nextOptions = Options with { Platform = platform, Mode = mode };
        var nextChooser = new ToolchainChooser(Workspace, platform);
        return new Planner(Workspace, nextOptions, nextChooser, _configurations);
    }

    /// <summary>
    /// Every set of files planning <paramref name="target"/> resolves, for <see cref="PlanInputs"/>: a file that a pattern
    /// begins or ceases to match changes the plan without changing a project file. What only running reads, such as
    /// RuntimeData, is not among them.
    /// </summary>
    internal IEnumerable<IReadOnlyList<string>> PlannedFiles(ProjectTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        IEnumerable<Files> sets = target.Settings switch
        {
            CCSettings settings =>
            [
                settings.Sources, settings.Headers, settings.TextualHeaders, LinkerInputsOf(settings),
                (settings as IObjectiveCSettings)?.NonAutomaticReferenceCountingSources ?? Files.None,
            ],
            ZigCompiledSettings settings => [ZigSourcesOf(target, settings), settings.CSources],
            ZigModuleSettings settings => [ZigSourcesOf(target, settings)],
            StepSettings settings => [settings.Inputs],
            _ => [],
        };
        return sets.Select(files => FilesOf(target, files));
    }

    /// <summary>The single paths planning <paramref name="target"/> requires to exist, in its package.</summary>
    internal static IEnumerable<string> PlannedPaths(ProjectTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return target.Settings switch
        {
            CCSettings settings => (settings as IObjectiveCSettings)?.ModuleMap is { } map
                ? settings.IncludeDirectories.Append(map)
                : settings.IncludeDirectories,
            ZigModuleSettings settings => [settings.RootSourceFile],
            _ => [],
        };
    }

    // The files of a target's set, resolved once in a build.
    private IReadOnlyList<string> FilesOf(ProjectTarget target, Files files)
    {
        if (!_files.TryGetValue((target, files), out var resolved))
        {
            resolved = FileSets.Resolve(files, target.PackageDirectory, Layout.MainRoot, target.Place);
            _files[(target, files)] = resolved;
        }

        return resolved;
    }

    /// <summary>Resolves the owner planner and target for a dependency edge without planning it yet.</summary>
    internal (Planner Owner, ProjectTarget Target) ResolveDependency(TargetDependency edge, ProjectTarget dependent)
    {
        if (edge.Transition.Kind == DependencyTransitionKind.None)
        {
            return (this, edge.Target);
        }

        var (platform, mode) = Workspace.ResolveTransition(edge.Transition, Options.Platform, Options.Mode, dependent.Place);
        return (ForConfiguration(platform, mode), edge.Target);
    }

    /// <summary>Seeds a previously planned result (for example, from Cadre Celeste) into this planner's local map.</summary>
    internal void SeedPlanned(ProjectTarget target, TargetProducts products) => _planned[target] = products;

    /// <summary>Plans a dependency edge, switching to the transitioned configuration when requested.</summary>
    public (TargetProducts Products, Planner Owner) PlanDependency(TargetDependency edge, ProjectTarget dependent)
    {
        var (owner, target) = ResolveDependency(edge, dependent);
        return (owner.Plan(target), owner);
    }

    /// <summary>What <paramref name="target"/> makes, planning it and what it depends on once.</summary>
    public TargetProducts Plan(ProjectTarget target)
    {
        if (_planned.TryGetValue(target, out var known))
        {
            return known;
        }

        var products = target.Family switch
        {
            Family.Zig => PlanZig(target),
            Family.Plugin => PlanStep(target),
            _ => PlanCC(target),
        };
        foreach (var toolchain in Toolchains.UsedCC)
        {
            if (!products.UsedCCToolchains.Contains(toolchain))
            {
                products.UsedCCToolchains.Add(toolchain);
            }
        }

        if (target.Family != Family.Plugin && products.Main is { } main)
        {
            foreach (var edge in target.DependencyEdges)
            {
                if (edge.Transition.Kind == DependencyTransitionKind.None)
                {
                    continue;
                }

                var (depProducts, _) = PlanDependency(edge, target);
                if (depProducts.Main is { } depMain && !main.Prerequisites.Contains(depMain))
                {
                    main.Prerequisites.Add(depMain);
                }
            }
        }

        _planned[target] = products;
        return products;
    }

    /// <summary>Checks the features the command line names against the toolchains the build used.</summary>
    public void CheckCommandLineFeatures(IEnumerable<CCToolchain> used)
    {
        var known = used.SelectMany(toolchain => toolchain.Features).Select(feature => feature.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var name in Options.FeaturesOn.Concat(Options.FeaturesOff))
        {
            if (!known.Contains(name))
            {
                var near = Cli.Suggestions.Nearest(name, known);
                throw new ProjectException(
                    $"no toolchain of this build has the feature '{name}'{(near is null ? "" : $"; did you mean '{near}'?")}");
            }
        }
    }

    /// <summary>The libraries a link takes for <paramref name="target"/>'s dependencies, each before what it needs.</summary>
    private List<(ProjectTarget Target, TargetProducts Products)> LinkOrder(ProjectTarget target)
    {
        var post = new List<(ProjectTarget Target, TargetProducts Products)>();
        var seen = new HashSet<(ProjectTarget, bool)>();
        foreach (var edge in target.DependencyEdges)
        {
            if (edge.Transition.Kind == DependencyTransitionKind.None)
            {
                Visit(edge.Target, belowShared: false);
            }
        }

        // Reversed, each library comes before the libraries it needs; a library reached twice keeps its last place.
        post.Reverse();
        var placed = new HashSet<ProjectTarget>();
        return post.Where(entry => placed.Add(entry.Target)).ToList();

        void Visit(ProjectTarget library, bool belowShared)
        {
            if (!seen.Add((library, belowShared)))
            {
                return;
            }

            var products = Plan(library);
            // What a shared library links statically is inside it; only its shared libraries still have to be found.
            foreach (var next in library.DependencyEdges)
            {
                if (next.Transition.Kind == DependencyTransitionKind.None)
                {
                    Visit(next.Target, belowShared || products.IsShared);
                }
            }

            if (!belowShared || products.IsShared)
            {
                post.Add((library, products));
            }
        }
    }

    /// <summary>A library on the link line; one linked whole is wrapped so that none of its objects is dropped.</summary>
    private static string[] LibraryArguments(string library, bool whole, OS os) =>
        !whole ? [library]
        : os == OS.MacOS ? [$"-Wl,-force_load,{library}"]
        : ["-Wl,--whole-archive", library, "-Wl,--no-whole-archive"];

    /// <summary>Where a program finds a shared library at run time, relative to itself; Windows has no run path.</summary>
    private static string[] RunPath(string outputDirectory, string directory, OS os)
    {
        var relative = Path.GetRelativePath(outputDirectory, directory).Replace('\\', '/');
        var suffix = relative == "." ? "" : "/" + relative;
        return os switch
        {
            OS.MacOS => [$"-Wl,-rpath,@loader_path{suffix}"],
            OS.Windows => [],
            _ => [$"-Wl,-rpath,$ORIGIN{suffix}"],
        };
    }

    /// <summary>The linker arguments for the libraries of <paramref name="target"/>, and the actions that make them.</summary>
    private (List<string> Arguments, List<string> Inputs, List<BuildAction> Actions, List<string> SharedDirectories)
        LinkLibraries(ProjectTarget target, string outputDirectory, bool forZig = false)
    {
        var arguments = new List<string>();
        var inputs = new List<string>();
        var actions = new List<BuildAction>();
        var sharedDirectories = new List<string>();
        var tail = new List<string>();
        var os = Options.Platform.GetOS();
        foreach (var (_, products) in LinkOrder(target))
        {
            if (products.Main is { } main)
            {
                actions.Add(main);
            }

            if (products.Library is { } library)
            {
                inputs.Add(library);
                arguments.AddRange(LibraryArguments(library, products.AlwaysLink && !products.IsShared && !forZig, os));
                var directory = Path.GetDirectoryName(library)!.Replace('\\', '/');
                if (products.IsShared && !sharedDirectories.Contains(directory))
                {
                    sharedDirectories.Add(directory);
                }
            }

            tail.AddRange(products.LinkTail);
        }

        if (!forZig)
        {
            arguments.AddRange(sharedDirectories.SelectMany(directory => RunPath(outputDirectory, directory, os)));
        }

        arguments.AddRange(tail);
        return (arguments, inputs, actions, sharedDirectories);
    }

    private static string Sanitized(string text) => new(text.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_').ToArray());

    /// <summary>
    /// The file names of libraries and programs on the platform of the build: on Windows with MinGW, static libraries
    /// are named as on the other systems.
    /// </summary>
    private string StaticLibraryName(string name) =>
        Options.Platform.GetOS() == OS.Windows && !IsMinGW ? $"{name}.lib" : $"lib{name}.a";

    /// <summary>Whether the platform of the build is Windows with MinGW rather than the Microsoft C runtime.</summary>
    private bool IsMinGW => Options.Platform.GetOS() == OS.Windows && Options.Platform.Abi == Abi.Mingw;

    private string ExecutableName(string name) => Options.Platform.GetOS() == OS.Windows ? $"{name}.exe" : name;

    /// <summary>The file a shared library is written to, the file its dependents link, and its soname.</summary>
    private (string File, string LinkWith, string? Soname) SharedLibraryNames(string directory, string name, Version? version)
    {
        switch (Options.Platform.GetOS())
        {
            case OS.Windows:
                // MinGW links a DLL through its import library lib<name>.dll.a, the Microsoft tools through <name>.lib.
                return ($"{directory}/{name}.dll", IsMinGW ? $"{directory}/lib{name}.dll.a" : $"{directory}/{name}.lib", null);
            case OS.MacOS:
                var mac = version is null ? $"lib{name}.dylib" : $"lib{name}.{version.Major}.dylib";
                return ($"{directory}/{mac}", $"{directory}/{mac}", mac);
            default:
                if (version is null)
                {
                    return ($"{directory}/lib{name}.so", $"{directory}/lib{name}.so", $"lib{name}.so");
                }

                var full = $"lib{name}.so.{version.ToString(Math.Min(3, FieldCount(version)))}";
                return ($"{directory}/{full}", $"{directory}/{full}", $"lib{name}.so.{version.Major}");
        }
    }

    private static int FieldCount(Version version) => version.Build >= 0 ? 3 : version.Minor >= 0 ? 2 : 1;

    /// <summary>Makes <c>libx.so.1</c> and <c>libx.so</c> point at <c>libx.so.1.2.0</c>.</summary>
    private Action? SonameLinks(string file, string? soname, string name)
    {
        if (Options.Platform.GetOS() is OS.Windows or OS.MacOS || soname is null || Path.GetFileName(file) == soname)
        {
            return null;
        }

        var directory = Layout.Full(Path.GetDirectoryName(file)!);
        var target = Path.GetFileName(file);
        return () =>
        {
            foreach (var link in new[] { soname, $"lib{name}.so" })
            {
                var path = Path.Combine(directory, link);
                File.Delete(path);
                File.CreateSymbolicLink(path, target);
            }
        };
    }
}

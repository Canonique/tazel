// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NuGet.Versioning;
using Canonique.Tazel.Dsl;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Module.Prelude;
using Canonique.Tazel.Label;

namespace Canonique.Tazel.Project;

/// <summary>What a module says about itself, checked.</summary>
internal sealed record ModuleInfo(string Group, string Name, NuGetVersion Version, ModuleDefinition Definition);

/// <summary>A module whose MODULE.csx ran: the main one, or a dependency by the name its labels use.</summary>
internal sealed class LoadedModule(
    string root, string? repository, ModuleGlobals globals, ModuleInfo info, Dsl.Environment.IEnvironmentValues? environment)
{
    /// <summary>The values of its <c>tazel_settings.txt</c> (<c>[SetEnvironment]</c>) or <c>tazel_envs.txt</c>, or null when it has none.</summary>
    public Dsl.Environment.IEnvironmentValues? Environment { get; } = environment;

    public string Root { get; } = root;

    public string? Repository { get; } = repository;

    public ModuleGlobals Globals { get; } = globals;

    public ModuleInfo Info { get; } = info;

    /// <summary>Whether its MODULE.csx uses the names of <see cref="OldNames"/>.</summary>
    public bool UsesOldNames { get; init; }

    /// <summary>How messages name a file of this module.</summary>
    public string Shown(string relative) => Repository is null ? relative : $"@{Repository}//{relative}";
}

/// <summary>One resolved dependency edge of a target, carrying its optional configuration transition.</summary>
internal sealed record TargetDependency(ProjectTarget Target, DependencyTransition Transition);

/// <summary>A target, with what it depends on found.</summary>
internal sealed class ProjectTarget
{
    public required TargetLabel Label { get; init; }

    public required Family Family { get; init; }

    public required TargetKind Kind { get; init; }

    public required TargetSettings Settings { get; init; }

    /// <summary>Where it is declared, <c>file:line</c>.</summary>
    public required string Place { get; init; }

    public required string PackageDirectory { get; init; }

    public required LoadedModule Module { get; init; }

    /// <summary>Where it builds: its TargetConstraints, with every label replaced by what it names once the workspace is loaded.</summary>
    public required IReadOnlyList<TargetConstraint> Constraints { get; set; }

    public List<ProjectTarget> Dependencies { get; } = [];

    /// <summary>Resolved dependency edges with their configuration transitions, in declaration order.</summary>
    public List<TargetDependency> DependencyEdges { get; } = [];

    /// <summary>For Zig targets: the modules they import, by the name <c>@import</c> uses.</summary>
    public Dictionary<string, ProjectTarget> ZigImports { get; } = new(StringComparer.Ordinal);

    public bool IsManual => Settings.Tags.Contains("manual", StringComparer.Ordinal);

    public bool IsLibrary => Kind is TargetKind.StaticLibrary or TargetKind.SharedLibrary;

    public bool IsRunnable => Kind is TargetKind.Executable or TargetKind.Test;

    public bool BuildsFor(Platform platform) => TargetConstraints.Admit(Constraints, platform);

    public override string ToString() => Label.ToString();
}

/// <summary>A toolchain a project file declared.</summary>
internal sealed record ProjectToolchain(TargetLabel Label, Family Family, object Settings, string Place);

/// <summary>
/// A platform, CPU, constraint setting or constraint value a project file declared; <paramref name="Value"/> is the
/// object its declaration returned.
/// </summary>
internal sealed record ProjectDefinition(TargetLabel Label, object Value, string Place);

/// <summary>The modules of a command, their packages, targets and toolchains.</summary>
internal sealed class Workspace
{
    private Workspace(LoadedModule main)
    {
        Main = main;
    }

    public LoadedModule Main { get; }

    public Dictionary<string, LoadedModule> External { get; } = new(StringComparer.Ordinal);

    public Dictionary<TargetLabel, ProjectTarget> Targets { get; } = [];

    public Dictionary<TargetLabel, ProjectToolchain> Toolchains { get; } = [];

    /// <summary>The platforms, CPUs and constraints the project files declare, by label.</summary>
    public Dictionary<TargetLabel, ProjectDefinition> Definitions { get; } = [];

    /// <summary>The packages of every module.</summary>
    public List<PackageId> Packages { get; } = [];

    /// <summary>
    /// The packages a .tazelignore leaves out of discovery that a label named, so they were loaded: patterns such as
    /// <c>//...</c> do not cover them.
    /// </summary>
    public HashSet<PackageId> IgnoredPackages { get; } = [];

    /// <summary>The toolchains the main module registers, in its order.</summary>
    public List<ProjectToolchain> Registered { get; } = [];

    /// <summary>
    /// The project files of the main module that use the names of <see cref="OldNames"/>. Those of other modules are for
    /// their authors to change.
    /// </summary>
    public List<string> FilesWithOldNames { get; } = [];

    /// <summary>A sentence for each version of a module that was chosen or fetched now and that its registry marks as yanked.</summary>
    public List<string> YankedModules { get; } = [];

    /// <summary>The build settings declared across loaded modules and their effective values.</summary>
    public BuildSettingsRegistry SettingsRegistry { get; private set; } = BuildSettingsRegistry.Empty;

    /// <summary>Non-default effective build settings sorted by canonical label as <c>label=value</c>.</summary>
    public IReadOnlyList<string> NonDefaultBuildSettings => SettingsRegistry.NonDefaultWireEntries();

    /// <summary>
    /// Resolves a platform name or label (built-in name, MODULE.csx short name, or BUILD.csx platform label) within
    /// this loaded workspace.
    /// </summary>
    public Platform ResolvePlatform(string nameOrLabel, string place)
    {
        ArgumentNullException.ThrowIfNull(nameOrLabel);
        if (Platforms.TryParse(nameOrLabel, out var builtIn))
        {
            return builtIn;
        }

        var labelText = Main.Globals.platforms?.LabelOf(nameOrLabel) ?? nameOrLabel;
        if (labelText.Contains("//", StringComparison.Ordinal))
        {
            var label = Labels.Target(labelText, PackageId.Root);
            if (Definitions.TryGetValue(label, out var defined) && defined.Value is Platform platform)
            {
                return platform;
            }
        }

        var given = Main.Globals.platforms?.Entries.Select(entry => entry.Name).ToList() ?? [];
        var near = Cli.Suggestions.Nearest(nameOrLabel, Platforms.Names.Concat(given).ToList());
        throw new ProjectException(
            $"{place}: unknown platform '{nameOrLabel}'{(near is null ? "" : $"; did you mean {near}?")}");
    }

    /// <summary>Resolves a dependency transition into its effective <c>(Platform, BuildMode)</c>.</summary>
    public (Platform Platform, BuildMode Mode) ResolveTransition(
        DependencyTransition transition, Platform currentPlatform, BuildMode currentMode, string place)
    {
        ArgumentNullException.ThrowIfNull(transition);
        return transition.Kind switch
        {
            DependencyTransitionKind.Exec => (Driver.Host.Platform, transition.Mode ?? currentMode),
            DependencyTransitionKind.OnPlatform => (ResolvePlatform(transition.Platform!, place), transition.Mode ?? currentMode),
            _ => (currentPlatform, transition.Mode ?? currentMode),
        };
    }

    /// <summary>Loads the module that <paramref name="directory"/> is in, with the modules it depends on.</summary>
    public static Task<Workspace> LoadAsync(
        string directory, BuildContext build, Version tazelVersion, Action<string>? status = null) =>
        LoadAsync(directory, build, tazelVersion, status, []);

    /// <summary>
    /// <see cref="LoadAsync(string, BuildContext, Version, Action{string})"/>, with the labels of the command line, so a
    /// package they name loads even where a .tazelignore leaves it out of discovery.
    /// </summary>
    public static async Task<Workspace> LoadAsync(
        string directory, BuildContext build, Version tazelVersion, Action<string>? status, IReadOnlyList<string> labels)
    {
        var root = ModuleFiles.FindRoot(directory);
        var main = await LoadModuleAsync(root, null, tazelVersion, root, build.Platform).ConfigureAwait(false);
        var workspace = new Workspace(main) { _target = build.Platform, SettingsRegistry = build.SettingsRegistry };
        if (main.UsesOldNames)
        {
            workspace.FilesWithOldNames.Add(ModuleFiles.ModuleFile);
        }

        await workspace.LoadDependenciesAsync(main, tazelVersion).ConfigureAwait(false);
        await workspace.LoadPortalModulesAsync(tazelVersion).ConfigureAwait(false);
        await workspace.LoadModulesAsync(build, status ?? (_ => { })).ConfigureAwait(false);

        var here = Path.GetRelativePath(root, Path.GetFullPath(directory)).Replace('\\', '/');
        await workspace.LoadNamedPackagesAsync(build, labels, new PackageId(null, here == "." ? "" : here)).ConfigureAwait(false);
        try
        {
            build.SettingsRegistry.ValidateAllOverrides();
        }
        catch (BuildSettingCliException error)
        {
            throw new Cli.CommandLineException(error.Message, error);
        }

        workspace.Resolve();
        return workspace;
    }

    /// <summary>
    /// The platform <paramref name="text"/> names when it is not a built-in one: a short name the main module's
    /// MODULE.csx gives with <c>Platforms.Define</c>, or the label of a platform a BUILD.csx of the main module
    /// declares. Only the BUILD.csx of that platform's package runs, for this machine's platform, so the platform is
    /// known before the other files run for it.
    /// </summary>
    public static async Task<Platform> LoadPlatformAsync(string directory, string text, BuildMode mode, Version tazelVersion)
    {
        ArgumentNullException.ThrowIfNull(text);
        var root = ModuleFiles.FindRoot(directory);
        var host = Driver.Host.Platform;
        var main = await LoadModuleAsync(root, null, tazelVersion, root, host).ConfigureAwait(false);
        var labelText = main.Globals.platforms?.LabelOf(text) ?? text;
        if (!labelText.Contains("//", StringComparison.Ordinal))
        {
            var given = main.Globals.platforms?.Entries.Select(entry => entry.Name).ToList() ?? [];
            var near = Cli.Suggestions.Nearest(text, Platforms.Names.Concat(given).ToList());
            throw new ProjectException(
                $"'{text}' is not a platform{(near is null ? "" : $"; did you mean {near}?")} A platform is a built-in one " +
                $"({string.Join(", ", Platforms.Names)}), the label of one a BUILD.csx declares, or a name MODULE.csx " +
                "gives it with Platforms.Define");
        }

        TargetLabel label;
        try
        {
            label = Labels.Target(labelText, PackageId.Root);
        }
        catch (LabelException error)
        {
            throw new ProjectException($"the platform {labelText}: {error.Message}", error);
        }

        if (label.Package.Repository is not null)
        {
            throw new ProjectException(
                $"the platform {label} is in another module; --platform takes the platforms of this module, so declare it here");
        }

        var package = ModuleFiles.PackageAt(root, label.Package.Path)
            ?? throw new ProjectException($"the platform {label} is not declared: //{label.Package.Path} has no {ModuleFiles.BuildFile}");
        var workspace = new Workspace(main) { _target = host };
        var build = new BuildContext(mode, host);
        await workspace.LoadPackagesAsync(main, build, _ => { }, [package]).ConfigureAwait(false);
        return workspace.Definitions.GetValueOrDefault(label)?.Value switch
        {
            Platform platform => platform,
            null => throw new ProjectException($"the platform {label} is not declared{workspace.SuggestDefinition(label)}"),
            _ => throw new ProjectException($"{label} is not a platform; Platform.Define declares one"),
        };
    }

    private string SuggestDefinition(TargetLabel label)
    {
        var near = Definitions.Values.Where(definition => definition.Label.Package == label.Package)
            .Select(definition => definition.Label.Name).OrderBy(name => Cli.Suggestions.Distance(name, label.Name)).FirstOrDefault();
        return near is not null && Cli.Suggestions.Distance(near, label.Name) <= 2 ? $"; did you mean :{near}?" : "";
    }

    /// <summary>Runs only the MODULE.csx of the module <paramref name="directory"/> is in.</summary>
    public static Task<LoadedModule> LoadMainModuleAsync(string directory, Version tazelVersion)
    {
        var root = ModuleFiles.FindRoot(directory);
        return LoadModuleAsync(root, null, tazelVersion, root);
    }

    // The platform the modules are loaded for: what the conditions of their tazel_envs.txt see.
    private Platform? _target;

    private static async Task<LoadedModule> LoadModuleAsync(
        string root, string? repository, Version tazelVersion, string mainRoot, Platform? target = null)
    {
        var file = Path.Combine(root, ModuleFiles.ModuleFile);
        var shown = repository is null ? ModuleFiles.ModuleFile : $"@{repository}//{ModuleFiles.ModuleFile}";
        var code = await File.ReadAllTextAsync(file).ConfigureAwait(false);
        var globals = new ModuleGlobals();
        var environment = EnvironmentOf(root, repository, target);
        using (Dsl.Environment.EnvironmentValues.Enter(environment))
        {
            await ScriptHost.RunAsync(code, shown, globals, mainRoot).ConfigureAwait(false);
        }

        var definition = globals.module?.Definition
            ?? throw new ProjectException($"{shown} sets no module: module = Module.Define(new() {{ ... }});");
        var version = Checked(definition, shown, tazelVersion);
        return new LoadedModule(root, repository, globals, new ModuleInfo(definition.Group, definition.Name, version, definition),
            environment)
        {
            UsesOldNames = OldNames.In(code),
        };
    }

    /// <summary>The values of the module's <c>tazel_settings.txt</c> (<c>[SetEnvironment]</c>) and/or <c>tazel_envs.txt</c>, or null when it has neither.</summary>
    private static Dsl.Environment.IEnvironmentValues? EnvironmentOf(string root, string? repository, Platform? target)
    {
        var inherit = repository is null;
        Dsl.Settings.SettingsEnvironment? settingsEnv;
        try
        {
            settingsEnv = Dsl.Settings.SettingsEnvironment.Load(root, inherit);
        }
        catch (Dsl.Settings.TazelSettingsException error)
        {
            throw new ProjectException(error.Message, error);
        }

        var shown = repository is null ? Dsl.Envs.TazelEnvsFile.FileName : $"@{repository}//{Dsl.Envs.TazelEnvsFile.FileName}";
        Dsl.Envs.ModuleEnvironment? legacyEnv;
        try
        {
            legacyEnv = Dsl.Envs.ModuleEnvironment.Load(root, shown, target, inherit);
        }
        catch (Dsl.Custom.CustomCommandsException error)
        {
            throw new ProjectException(error.Message, error);
        }

        return (settingsEnv, legacyEnv) switch
        {
            (not null, null) => settingsEnv,
            (null, not null) => legacyEnv,
            (not null, not null) => new LayeredEnvironmentValues(settingsEnv, legacyEnv),
            _ => null,
        };
    }

    // The values of tazel_settings.txt and of tazel_envs.txt together. The file of the higher layer wins, so a project's old
    // file wins over the user's new one; in one directory the new file wins.
    internal sealed class LayeredEnvironmentValues(
        Dsl.Settings.SettingsEnvironment settings,
        Dsl.Envs.ModuleEnvironment old) : Dsl.Environment.IEnvironmentValues
    {
        public Dsl.Settings.SettingsEnvironment Settings => settings;

        public string? Get(string name) =>
            old.LayerOf(name) is { } layer && settings.LayerOf(name) is { } other && layer.Outranks(other)
                ? old.Get(name)
                : settings.Get(name) ?? old.Get(name);
    }

    /// <summary>The version of a module, once its name, group, version and Tazel compatibility are checked.</summary>
    private static NuGetVersion Checked(ModuleDefinition definition, string shown, Version tazelVersion)
    {
        if (!Labels.IsName(definition.Name))
        {
            throw new ProjectException($"{shown}: the module name '{definition.Name}' must be letters, digits and _ + . -");
        }

        if (!IsGroup(definition.Group))
        {
            throw new ProjectException(
                $"{shown}: the group '{definition.Group}' must be names joined by dots, such as com.example");
        }

        if (!NuGetVersion.TryParseStrict(definition.Version, out var version))
        {
            throw new ProjectException($"{shown}: '{definition.Version}' is not a SemVer version such as 1.2.0");
        }

        if (definition.License is { } license)
        {
            // A license of one's own is allowed; tazel push says what to do with it.
            SpdxLicenses.Check(license, shown, allowUnlisted: true);
        }

        if (definition.Compatibility is { } compatibility && !compatibility.Admits(tazelVersion))
        {
            throw new ProjectException(
                $"{shown} builds with Tazel {compatibility}; this is Tazel {tazelVersion.ToString(3)}");
        }

        return version;
    }

    private static bool IsGroup(string group) =>
        group.Length > 0 && group.Split('.').All(part =>
            part.Length > 0 && part.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'));

    private async Task LoadDependenciesAsync(LoadedModule module, Version tazelVersion)
    {
        foreach (var dependency in module.Globals.dependencies?.Items ?? [])
        {
            if (dependency.Portal is { } portal)
            {
                // Modules of Tazel Portal are resolved together, once every local module is loaded.
                PortalRequests.Add((portal.Group, portal.Name, portal.Version, portal.Alias, module.Shown(ModuleFiles.ModuleFile)));
                continue;
            }

            var local = dependency.Local!;
            var place = module.Shown(ModuleFiles.ModuleFile);
            if (!Labels.IsName(local.Name))
            {
                throw new ProjectException($"{place}: the local module name '{local.Name}' must be letters, digits and _ + . -");
            }

            if (External.ContainsKey(local.Name))
            {
                throw new ProjectException($"{place}: two dependencies are named '{local.Name}'");
            }

            var unpacked = LocalModules.Unpack(Main.Root, module.Root, local, place);
            var loaded = await LoadModuleAsync(unpacked, local.Name, tazelVersion, Main.Root, _target).ConfigureAwait(false);
            External[local.Name] = loaded;
            await LoadDependenciesAsync(loaded, tazelVersion).ConfigureAwait(false);
        }
    }

    /// <summary>The modules of Tazel Portal Modules the project files ask for, before resolution.</summary>
    private List<(string Group, string Module, string Version, string? Alias, string Place)> PortalRequests { get; } = [];

    /// <summary>The modules of Tazel Portal Modules the build uses, at the versions the resolution chose.</summary>
    public List<ResolvedModule> PortalModules { get; } = [];

    /// <summary>Resolves the modules of Tazel Portal Modules, then fetches and loads each.</summary>
    private async Task LoadPortalModulesAsync(Version tazelVersion)
    {
        if (PortalRequests.Count == 0)
        {
            return;
        }

        using var registries = Portal.Registries.For(
            Main.Root, System.IO.Path.Combine(Main.Root, PortalDependencies.VendorDirectory), Network.IsForbidden);
        var document = await LockedOrResolvedAsync(tazelVersion, registries, System.Threading.CancellationToken.None).ConfigureAwait(false);
        foreach (var module in PortalOf(document))
        {
            await FetchPortalModuleAsync(module, registries, tazelVersion).ConfigureAwait(false);
        }

        YankedModules.AddRange(registries.Yanked);
    }

    /// <summary>The modules of Tazel Portal Modules a resolution chose, none of which may take a local module's name.</summary>
    private List<ResolvedModule> PortalOf(Lock.LockDocument document)
    {
        var modules = ModuleResolution.Portal(document);
        var clash = modules.FirstOrDefault(module => External.ContainsKey(module.Repository));
        return clash is null
            ? modules
            : throw new ProjectException($"{clash.Key} would be @{clash.Repository}, the name of a local module; give it an Alias");
    }

    /// <summary>Fetches <paramref name="module"/> and runs its MODULE.csx.</summary>
    private async Task<LoadedModule> FetchPortalModuleAsync(
        ResolvedModule module, Portal.Registries registries, Version tazelVersion)
    {
        var root = await PortalDependencies.FetchAsync(Main.Root, module, registries, System.Threading.CancellationToken.None).ConfigureAwait(false);
        var loaded = await LoadModuleAsync(root, module.Repository, tazelVersion, Main.Root, _target).ConfigureAwait(false);
        External[module.Repository] = loaded;
        PortalModules.Add(module);
        return loaded;
    }

    /// <summary>
    /// Loads the module that <paramref name="directory"/> is in for <c>tazel fetch</c> with target patterns: as
    /// <see cref="LoadAsync(string, BuildContext, Version, Action{string}, IReadOnlyList{string})"/>, except that a
    /// module of Tazel Portal Modules is fetched only when the targets <paramref name="select"/> picks, a target they
    /// depend on, or a toolchain the module registers, is in it. Local modules are loaded whole, since they are
    /// already on disk. The targets are not checked as a build checks them; the build does that.
    /// </summary>
    /// <returns>The workspace, the targets selected, and the modules of Tazel Portal Modules left unfetched.</returns>
    public static async Task<(Workspace Workspace, IReadOnlyList<ProjectTarget> Selected, IReadOnlyList<ResolvedModule> Unneeded)> LoadForFetchAsync(
        string directory, BuildContext build, Version tazelVersion, Action<string>? status, IReadOnlyList<string> labels,
        Func<Workspace, List<ProjectTarget>> select)
    {
        ArgumentNullException.ThrowIfNull(labels);
        ArgumentNullException.ThrowIfNull(select);
        var report = status ?? (_ => { });
        var root = ModuleFiles.FindRoot(directory);
        var main = await LoadModuleAsync(root, null, tazelVersion, root, build.Platform).ConfigureAwait(false);
        var workspace = new Workspace(main) { _target = build.Platform };
        await workspace.LoadDependenciesAsync(main, tazelVersion).ConfigureAwait(false);
        var below = Path.GetRelativePath(root, Path.GetFullPath(directory)).Replace('\\', '/');
        var here = new PackageId(null, below == "." ? "" : below);
        if (workspace.PortalRequests.Count == 0)
        {
            await workspace.LoadModulesAsync(build, report).ConfigureAwait(false);
            await workspace.LoadNamedPackagesAsync(build, labels, here).ConfigureAwait(false);
            return (workspace, select(workspace), []);
        }

        using var registries = Portal.Registries.For(main.Root, Path.Combine(main.Root, PortalDependencies.VendorDirectory), Network.IsForbidden);
        var document = await workspace.LockedOrResolvedAsync(tazelVersion, registries, System.Threading.CancellationToken.None)
            .ConfigureAwait(false);
        var modules = workspace.PortalOf(document);
        foreach (var module in modules)
        {
            workspace._notLoaded[module.Repository] = async () =>
            {
                report($"fetching {module.Key} {module.Version}");
                var loaded = await workspace.FetchPortalModuleAsync(module, registries, tazelVersion).ConfigureAwait(false);
                await workspace.LoadPackagesAsync(loaded, build, report).ConfigureAwait(false);
            };
        }

        Task NeedAsync(string? repository) => repository is null ? Task.CompletedTask : workspace.BringInAsync(repository);

        await workspace.LoadModulesAsync(build, report).ConfigureAwait(false);

        // The repositories the command line and the registered toolchains name come first, so their patterns select.
        foreach (var text in labels.Concat(main.Globals.toolchains?.Labels ?? []))
        {
            await NeedAsync(RepositoryOf(text, here, null)).ConfigureAwait(false);
        }

        await workspace.LoadNamedPackagesAsync(build, labels, here).ConfigureAwait(false);
        var selected = select(workspace);
        await workspace.WalkAsync(selected, NeedAsync, () => workspace.LoadNamedPackagesAsync(build, labels, here)).ConfigureAwait(false);
        workspace.YankedModules.AddRange(registries.Yanked);
        return (workspace, selected, modules.Where(module => workspace._notLoaded.ContainsKey(module.Repository))
            .OrderBy(module => module.Key, StringComparer.Ordinal).ToList());
    }

    // The other modules whose BUILD.csx files have not run yet, and what runs them: tazel fetch may leave some out.
    private readonly Dictionary<string, Func<Task>> _notLoaded = new(StringComparer.Ordinal);

    // Those whose files have all run. One that is neither here nor there is running.
    private readonly HashSet<string> _loaded = new(StringComparer.Ordinal);

    /// <summary>
    /// Loads the packages of the modules in <see cref="External"/> and then those of the main module, which may name them
    /// and read their build settings. A module whose setting one of them reads is loaded before its turn.
    /// </summary>
    private async Task LoadModulesAsync(BuildContext build, Action<string> report)
    {
        foreach (var (repository, module) in External)
        {
            _notLoaded[repository] = () => LoadPackagesAsync(module, build, report);
        }

        foreach (var repository in External.Keys.ToList())
        {
            await BringInAsync(repository).ConfigureAwait(false);
        }

        await LoadPackagesAsync(Main, build, report).ConfigureAwait(false);
    }

    private async Task BringInAsync(string repository)
    {
        if (_notLoaded.Remove(repository, out var load))
        {
            await load().ConfigureAwait(false);
            _loaded.Add(repository);
        }
    }

    // Loads what declares a setting of another module: the module, and the package if a .tazelignore leaves it out.
    private async Task BringInAsync(string repository, string path, BuildContext build)
    {
        await BringInAsync(repository).ConfigureAwait(false);
        var id = new PackageId(repository, path);
        if (_loaded.Contains(repository) && !Packages.Contains(id) && ModuleFiles.PackageAt(External[repository].Root, path) is { } package)
        {
            IgnoredPackages.Add(id);
            await LoadPackageListAsync(External[repository], [package], build).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Walks from <paramref name="selected"/> through what each target depends on, calling <paramref name="need"/>
    /// with the repository of each dependency before it is looked up, and <paramref name="loadNamed"/> after.
    /// </summary>
    private async Task WalkAsync(IReadOnlyList<ProjectTarget> selected, Func<string?, Task> need, Func<Task> loadNamed)
    {
        var queue = new Queue<ProjectTarget>(selected);
        var seen = new HashSet<ProjectTarget>(selected);
        while (queue.TryDequeue(out var target))
        {
            var texts = target.Settings.Depends.Items.Select(reference => reference.Label)
                .Concat(target.Settings is ZigModuleSettings zig ? zig.ModuleImports.Values : []).ToList();
            foreach (var text in texts)
            {
                await need(RepositoryOf(text, target.Label.Package, target.Module.Repository)).ConfigureAwait(false);
            }

            await loadNamed().ConfigureAwait(false);
            foreach (var next in texts.Select(text => TargetOf(text, target)).OfType<TargetLabel>()
                .Select(label => Targets.GetValueOrDefault(label)).OfType<ProjectTarget>().Where(seen.Add))
            {
                queue.Enqueue(next);
            }
        }
    }

    // The repository a label names, or null for the main module and for text that is no single target's label.
    private static string? RepositoryOf(string text, PackageId from, string? repository)
    {
        try
        {
            return Labels.Target(text, from).Package.Repository ?? repository;
        }
        catch (LabelException)
        {
            // A pattern of the main module, or text the build will refuse with its own message.
            return text.StartsWith('@') && text.IndexOf("//", StringComparison.Ordinal) is > 1 and var slash ? text[1..slash] : null;
        }
    }

    // The target a dependency of `from` names, with its repository when the label has none; null when it does not parse.
    private static TargetLabel? TargetOf(string text, ProjectTarget from)
    {
        try
        {
            var label = Labels.Target(text, from.Label.Package);
            return label.Package.Repository is null && from.Module.Repository is not null
                ? label with { Package = label.Package with { Repository = from.Module.Repository } }
                : label;
        }
        catch (LabelException)
        {
            return null;
        }
    }

    /// <summary>
    /// The resolution a build uses: <c>LOCK.sqlite3</c> as it is while it matches <c>MODULE.csx</c>, which reads no
    /// manifest; otherwise Z3 over the registry's manifests, written to <c>LOCK.sqlite3</c> (as Cargo writes its lock).
    /// <c>--locked</c> and <c>--frozen</c> refuse a stale lock before this runs.
    /// </summary>
    private async Task<Lock.LockDocument> LockedOrResolvedAsync(
        Version tazelVersion, Portal.Registries registries, System.Threading.CancellationToken cancel, bool refresh = false)
    {
        var path = System.IO.Path.Combine(Main.Root, Lock.Lockfile.FileName);
        var existing = System.IO.File.Exists(path) ? Lock.Lockfile.Read(path) : null;
        var requests = ModuleResolution.Requests(Main);
        if (!refresh && existing is not null && Lock.Lockfile.Verify(existing, requests).Count == 0)
        {
            return existing;
        }

        // The local modules loaded so far, each with the requests of its own MODULE.csx.
        var locals = External.ToDictionary(entry => entry.Key,
            entry => (IReadOnlyList<Lock.LockRequest>)ModuleResolution.Requests(entry.Value), StringComparer.Ordinal);
        var document = await ModuleResolution.ResolveAsync(Main, requests, locals, existing, registries, tazelVersion, cancel, refresh)
            .ConfigureAwait(false);
        Lock.Lockfile.Write(path, document);
        return document;
    }

    /// <summary>
    /// <c>LOCK.sqlite3</c> of <paramref name="directory"/>'s module after resolution: kept while it matches
    /// <c>MODULE.csx</c>, unless <paramref name="refresh"/> asks for the newest versions the requests allow
    /// (<c>tazel update</c>); otherwise resolved again and written.
    /// </summary>
    public static async Task<Lock.LockDocument> ResolveLockAsync(
        string directory, Version tazelVersion, Portal.Registries registries, bool refresh, System.Threading.CancellationToken cancel)
    {
        var main = await LoadMainModuleAsync(directory, tazelVersion).ConfigureAwait(false);
        var workspace = new Workspace(main);
        await workspace.LoadDependenciesAsync(main, tazelVersion).ConfigureAwait(false);
        return await workspace.LockedOrResolvedAsync(tazelVersion, registries, cancel, refresh).ConfigureAwait(false);
    }

    /// <summary>The modules of Tazel Portal Modules that <paramref name="directory"/>'s module needs, resolved but not fetched.</summary>
    public static async Task<(LoadedModule Main, IReadOnlyList<ResolvedModule> Modules)> ResolvePortalAsync(
        string directory, Version tazelVersion, Portal.Registries registries)
    {
        var main = await LoadMainModuleAsync(directory, tazelVersion).ConfigureAwait(false);
        var workspace = new Workspace(main);
        await workspace.LoadDependenciesAsync(main, tazelVersion).ConfigureAwait(false);
        if (workspace.PortalRequests.Count == 0)
        {
            return (main, []);
        }

        var document = await workspace.LockedOrResolvedAsync(tazelVersion, registries, System.Threading.CancellationToken.None)
            .ConfigureAwait(false);
        return (main, ModuleResolution.Portal(document));
    }

    /// <summary>The plugins each module uses, checked, trusted and unpacked, by its repository ("" for the main module).</summary>
    public Dictionary<string, IReadOnlyList<PluginHost.PreparedPlugin>> PluginsOf { get; } = new(StringComparer.Ordinal);

    // Where each module's BUILD.csx files run: tazel-plugin-host when the module has plugins or the sandbox is on, else
    // null, and they run in Tazel as the user's own code (Next.md §13; MicroVM.md: without the MicroVM, plugins are not
    // isolated, and the worker is a separate process for crashes and unloading, not a sandbox).
    private readonly Dictionary<string, PluginHost.IScriptWorker?> _workers = new(StringComparer.Ordinal);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "ExecutionScope owns and disposes the PluginHostSession returned by SessionAsync.")]
    private async Task LoadPackagesAsync(
        LoadedModule module, BuildContext build, Action<string> status, IReadOnlyList<(string Path, string File)>? only = null)
    {
        var key = module.Repository ?? "";
        var plugins = PluginPackages.Prepare(Main.Root, module);
        PluginsOf[key] = plugins;
        var scope = Driver.ExecutionScope.Current;
        _workers[key] = plugins.Count > 0
            ? await scope.SessionAsync(plugins, module.Root, build, status, System.Threading.CancellationToken.None).ConfigureAwait(false)
            : await scope.ScriptWorkerAsync(build, System.Threading.CancellationToken.None).ConfigureAwait(false);
        await LoadPackageListAsync(module, only ?? ModuleFiles.Packages(module.Root), build).ConfigureAwait(false);
    }

    /// <summary>
    /// Loads the packages that labels name directly and discovery left out because a .tazelignore ignores them: those
    /// of Depends, of ModuleImports, of the registered toolchains and of the command line, until none is missing. No
    /// ignored directory is searched; only the named package's own directory is looked at.
    /// </summary>
    private async Task LoadNamedPackagesAsync(BuildContext build, IReadOnlyList<string> labels, PackageId here)
    {
        while (true)
        {
            var wanted = new HashSet<PackageId>();
            foreach (var target in Targets.Values)
            {
                var texts = target.Settings.Depends.Items.Select(reference => reference.Label)
                    .Concat(target.Settings is ZigModuleSettings zig ? zig.ModuleImports.Values : [])
                    .Concat(target.Settings.TargetConstraints.OfType<LabeledConstraint>().Select(constraint => constraint.Label));
                foreach (var text in texts)
                {
                    AddPackage(wanted, text, target.Label.Package, target.Module.Repository);
                }
            }

            foreach (var text in (Main.Globals.toolchains?.Labels ?? []).Concat(labels))
            {
                AddPackage(wanted, text, here, null);
            }

            var missing = wanted.Where(id => !Packages.Contains(id))
                .Select(id => (Id: id, Module: id.Repository is null ? Main : External.GetValueOrDefault(id.Repository)))
                .Where(entry => entry.Module is not null)
                .Select(entry => (entry.Module!, Package: ModuleFiles.PackageAt(entry.Module!.Root, entry.Id.Path)))
                .Where(entry => entry.Package is not null)
                .GroupBy(entry => entry.Item1)
                .ToList();
            if (missing.Count == 0)
            {
                return;
            }

            foreach (var group in missing)
            {
                foreach (var entry in group)
                {
                    IgnoredPackages.Add(new PackageId(group.Key.Repository, entry.Package!.Value.Path));
                }

                await LoadPackageListAsync(group.Key, group.Select(entry => entry.Package!.Value).ToList(), build).ConfigureAwait(false);
            }
        }
    }

    // The package of a label, when it is a label of one target; patterns and malformed text are left to the selector.
    private static void AddPackage(HashSet<PackageId> wanted, string text, PackageId from, string? repository)
    {
        try
        {
            var label = Labels.Target(text, from);
            wanted.Add(label.Package.Repository is null && repository is not null
                ? label.Package with { Repository = repository }
                : label.Package);
        }
        catch (LabelException)
        {
            // Not one target's label: //..., :all and the like select from what discovery found.
        }
    }

    /// <summary>
    /// Runs the BUILD.csx files of <paramref name="packages"/>, those of a round at once. A file sees the build settings of
    /// the packages that are done, and one that reads a setting of another package runs again when that one is. So
    /// the order does not decide what a file sees, and files that wait for each other are an error each time.
    /// </summary>
    private async Task LoadPackageListAsync(LoadedModule module, IReadOnlyList<(string Path, string File)> packages, BuildContext build)
    {
        // The package at the root first, since most settings are there: the others read them without running twice.
        var root = packages.Where(package => package.Path.Length == 0).ToList();
        var listed = packages.Select(package => package.Path).ToHashSet(StringComparer.Ordinal);
        await LoadRoundsAsync(module, root, listed, build).ConfigureAwait(false);
        await LoadRoundsAsync(module, packages, listed, build).ConfigureAwait(false);
    }

    private async Task LoadRoundsAsync(
        LoadedModule module, IReadOnlyList<(string Path, string File)> packages, HashSet<string> listed, BuildContext build)
    {
        bool IsLoaded(string path) => Packages.Contains(new PackageId(module.Repository, path));
        var pending = packages.Where(package => !IsLoaded(package.Path)).ToList();
        while (pending.Count > 0)
        {
            var results = await Task.WhenAll(pending.Select(package => Task.Run(() => RunBuildFileAsync(module, package, build)))).ConfigureAwait(false);
            var waiting = new Dictionary<string, (string File, string Setting, string For)>(StringComparer.Ordinal);
            var again = new HashSet<string>(StringComparer.Ordinal);
            foreach (var result in results)
            {
                if (result.Waits is { } setting)
                {
                    var (repository, path) = BuildSettingsRegistry.PackageOf(setting);
                    if (repository is not null && repository != module.Repository)
                    {
                        again.Add(result.Package.Path);
                        await BringInAsync(repository, path, build).ConfigureAwait(false);
                        continue;
                    }

                    waiting[result.Package.Path] = (result.Scope.File, setting, path);
                    continue;
                }

                build.SettingsRegistry.Take(result.Settings);
                AddPackage(module, result.Package, result.Scope, result.OldNames);
            }

            var next = pending.Where(package => waiting.ContainsKey(package.Path) || again.Contains(package.Path)).ToList();
            foreach (var path in waiting.Values.Select(wait => wait.For).Distinct(StringComparer.Ordinal).ToList())
            {
                if (!IsLoaded(path) && !waiting.ContainsKey(path))
                {
                    next.Add(ModuleFiles.PackageAt(module.Root, path)!.Value);
                    if (!listed.Contains(path))
                    {
                        IgnoredPackages.Add(new PackageId(module.Repository, path));
                    }
                }
            }

            if (next.Count == waiting.Count && waiting.Count == pending.Count)
            {
                throw new ProjectException(Circle(waiting));
            }

            pending = next;
        }
    }

    // Each of them waits for another one of them, so a walk from any comes to one it has seen.
    private static string Circle(Dictionary<string, (string File, string Setting, string For)> waiting)
    {
        var walk = new List<string>();
        var at = waiting.Keys.Order(StringComparer.Ordinal).First();
        while (!walk.Contains(at, StringComparer.Ordinal))
        {
            walk.Add(at);
            at = waiting[at].For;
        }

        var circle = walk.Skip(walk.IndexOf(at)).Select(path => $"{waiting[path].File} reads {waiting[path].Setting}");
        return $"build settings wait for each other: {string.Join(", ", circle)}; declare them in a package that reads none of the others";
    }

    /// <summary>Whether <paramref name="setting"/>, which a file of <paramref name="from"/> read, may still be declared by a package that has not run.</summary>
    private bool MayCome(string setting, PackageId from)
    {
        var (repository, path) = BuildSettingsRegistry.PackageOf(setting);
        var id = new PackageId(repository, path);
        if (repository is not null && _notLoaded.ContainsKey(repository))
        {
            return true;
        }

        var root = repository == from.Repository
            ? repository is null ? Main.Root : External[repository].Root
            : repository is not null && _loaded.Contains(repository) ? External[repository].Root : null;
        return root is not null && id != from && !Packages.Contains(id) && ModuleFiles.PackageAt(root, path) is not null;
    }

    private static string SettingsCacheKey(BuildSettingsRegistry registry) =>
        registry.Overrides.Count == 0
            ? ""
            : string.Join('\n', registry.Overrides.Select(o => $"{o.Label}={(o.IsNegated ? "!false" : o.RawValue ?? "!true")}"));

    private sealed record BuildFileRun(
        (string Path, string File) Package, DeclarationScope Scope, BuildSettingsRegistry Settings, bool OldNames, string? Waits);

    private async Task<BuildFileRun> RunBuildFileAsync(LoadedModule module, (string Path, string File) package, BuildContext whole)
    {
        var worker = _workers.GetValueOrDefault(module.Repository ?? "");
        var settingsKey = SettingsCacheKey(whole.SettingsRegistry);
        var settings = whole.SettingsRegistry.ForPackage();
        var build = new BuildContext(whole.Mode, whole.Platform, settings);
        var shown = module.Shown(FileSets.ToRoot(package.File, module.Root));
        var scope = new DeclarationScope(package.Path, shown, module.Repository);
        var code = await File.ReadAllTextAsync(package.File).ConfigureAwait(false);
        try
        {
            if (worker is not null)
            {
                // Tazel compiles against the plugins' assemblies without loading them; the worker runs the image.
                var image = ScriptHost.CompileForWorker(code, shown, typeof(BuildGlobals), worker.References, worker.Imports,
                    worker.Identity, Main.Root, settingsKey);
                await worker.RunBuildAsync(shown, scope, image, build, module.Environment, System.Threading.CancellationToken.None)
                    .ConfigureAwait(false);
            }
            else
            {
                using (Declarations.Enter(scope))
                using (settings.Enter())
                using (Dsl.Environment.EnvironmentValues.Enter(module.Environment))
                {
                    await ScriptHost.RunAsync(code, shown, new BuildGlobals(build), Main.Root, settingsKey: settingsKey)
                        .ConfigureAwait(false);
                }
            }
        }
        catch (PluginHost.PluginHostException error)
        {
            throw new ProjectException(error.Message, error);
        }
        catch (BuildSettingCliException error)
        {
            throw new Cli.CommandLineException(error.Message, error);
        }
        catch (ProjectException) when (WaitsFor() is not null)
        {
            // Said below. Whatever else went wrong comes again when the setting is there.
        }

        return new BuildFileRun(package, scope, settings, OldNames.In(code), WaitsFor());

        // Also when the file caught the error and went on without the setting: it would declare something else with it.
        string? WaitsFor() => settings.Missing.FirstOrDefault(setting => MayCome(setting, new PackageId(module.Repository, package.Path)));
    }

    private void AddPackage(LoadedModule module, (string Path, string File) package, DeclarationScope scope, bool oldNames)
    {
        if (oldNames && module.Repository is null)
        {
            FilesWithOldNames.Add(module.Shown(FileSets.ToRoot(package.File, module.Root)));
        }

        var id = new PackageId(module.Repository, package.Path);
        Packages.Add(id);
        var directory = Path.GetDirectoryName(package.File)!;
        foreach (var declared in scope.Targets)
        {
            var label = new TargetLabel(id, declared.Name);
            var settings = (TargetSettings)declared.Settings;
            var constraints = settings.TargetConstraints.Count == 0 && declared.Family == Family.ObjectiveC
                ? ObjectiveCDefaults.Platforms
                : settings.TargetConstraints;
            Targets[label] = new ProjectTarget
            {
                Label = label,
                Family = declared.Family,
                Kind = declared.Kind,
                Settings = settings,
                Place = $"{declared.File}:{declared.Line}",
                PackageDirectory = directory,
                Module = module,
                Constraints = constraints,
            };
        }

        foreach (var declared in scope.Toolchains)
        {
            var label = new TargetLabel(id, declared.Name);
            Toolchains[label] = new ProjectToolchain(label, declared.Family, declared.Settings, $"{declared.File}:{declared.Line}");
        }

        foreach (var declared in scope.Definitions)
        {
            var label = new TargetLabel(id, declared.Name);
            Definitions[label] = new ProjectDefinition(label, declared.Value, $"{declared.File}:{declared.Line}");
        }
    }

    private void Resolve()
    {
        foreach (var target in Targets.Values)
        {
            TargetChecks.Check(target);
            target.Constraints = target.Constraints.Select(constraint => constraint is LabeledConstraint labeled
                ? ConstraintOf(labeled, target)
                : constraint).ToList();
            foreach (var reference in target.Settings.Depends.Items)
            {
                var found = Find(reference.Label, target);
                var hasTransition = reference.Transition.Kind != DependencyTransitionKind.None;
                // A step or a transitioned dependency (Exec / OnPlatform) may need an executable; plain C/C++/Zig deps link libraries.
                if ((found.Kind == TargetKind.Test && target.Family != Family.Plugin) ||
                    (found.Kind == TargetKind.Executable && target.Family != Family.Plugin && !hasTransition))
                {
                    throw new ProjectException($"{target.Place}: {found.Label} is a {Describe(found)}; only libraries are linked");
                }

                if (found.Kind == TargetKind.Module)
                {
                    throw new ProjectException($"{target.Place}: {found.Label} is a Zig module; name it in ModuleImports");
                }

                target.Dependencies.Add(found);
                target.DependencyEdges.Add(new TargetDependency(found, reference.Transition));
            }

            if (target.Settings is ZigModuleSettings zig)
            {
                foreach (var (name, labelText) in zig.ModuleImports)
                {
                    var found = Find(labelText, target);
                    if (found.Kind != TargetKind.Module)
                    {
                        throw new ProjectException($"{target.Place}: ModuleImports[\"{name}\"] names {found.Label}, which is not a Zig module");
                    }

                    target.ZigImports[name] = found;
                }
            }
        }

        CheckCycles();
        foreach (var labelText in Main.Globals.toolchains?.Labels ?? [])
        {
            TargetLabel label;
            try
            {
                label = Labels.Target(labelText, PackageId.Root);
            }
            catch (LabelException error)
            {
                throw new ProjectException($"{ModuleFiles.ModuleFile}: {error.Message}", error);
            }

            Registered.Add(Toolchains.TryGetValue(label, out var toolchain)
                ? toolchain
                : throw new ProjectException($"{ModuleFiles.ModuleFile}: no toolchain {label} is declared"));
        }
    }

    /// <summary>The platform or constraint value a label in the TargetConstraints of <paramref name="from"/> names.</summary>
    private TargetConstraint ConstraintOf(LabeledConstraint labeled, ProjectTarget from)
    {
        TargetLabel label;
        try
        {
            label = Labels.Target(labeled.Label, from.Label.Package);
        }
        catch (LabelException error)
        {
            throw new ProjectException($"{from.Place}: {error.Message}", error);
        }

        if (label.Package.Repository is null && from.Module.Repository is not null)
        {
            label = label with { Package = label.Package with { Repository = from.Module.Repository } };
        }

        return Definitions.GetValueOrDefault(label)?.Value switch
        {
            Platform platform => platform,
            ConstraintValue value => value,
            ConstraintSetting setting => throw new ProjectException(
                $"{from.Place}: the TargetConstraints of {from.Label} name the constraint setting {setting}; name one of its values"),
            null => throw new ProjectException(
                $"{from.Place}: the TargetConstraints of {from.Label} name {label}, which is not declared{SuggestDefinition(label)}"),
            _ => throw new ProjectException(
                $"{from.Place}: the TargetConstraints of {from.Label} name {label}, which is neither a platform nor a constraint value"),
        };
    }

    private ProjectTarget Find(string text, ProjectTarget from)
    {
        TargetLabel label;
        try
        {
            label = Labels.Target(text, from.Label.Package);
        }
        catch (LabelException error)
        {
            throw new ProjectException($"{from.Place}: {error.Message}", error);
        }

        if (label.Package.Repository is null && from.Module.Repository is not null)
        {
            label = label with { Package = label.Package with { Repository = from.Module.Repository } };
        }

        if (!Targets.TryGetValue(label, out var found))
        {
            var hint = Suggest(label);
            throw new ProjectException($"{from.Place}: {from.Label} depends on {label}, which is not declared{hint}");
        }

        var visible = found.Settings.Visibility switch
        {
            Visibility.Public => true,
            Visibility.Module => found.Module == from.Module,
            _ => found.Label.Package == from.Label.Package,
        };
        if (!visible)
        {
            throw new ProjectException(
                $"{from.Place}: {found.Label} is {found.Settings.Visibility.ToString().ToLowerInvariant()}, " +
                $"so {from.Label} may not depend on it; set Visibility on {found.Label}");
        }

        return found;
    }

    private string Suggest(TargetLabel label)
    {
        var near = Targets.Keys.Where(k => k.Package == label.Package)
            .Select(k => k.Name).OrderBy(n => Cli.Suggestions.Distance(n, label.Name)).FirstOrDefault();
        return near is not null && Cli.Suggestions.Distance(near, label.Name) <= 2 ? $"; did you mean :{near}?" : "";
    }

    private static string Describe(ProjectTarget target) => target.Kind switch
    {
        TargetKind.Executable => "executable",
        TargetKind.Test => "test",
        _ => target.Kind.ToString(),
    };

    private void CheckCycles()
    {
        var state = new Dictionary<ProjectTarget, int>();
        var path = new List<ProjectTarget>();
        foreach (var target in Targets.Values.OrderBy(t => t.Label.ToString(), StringComparer.Ordinal))
        {
            Visit(target);
        }

        void Visit(ProjectTarget target)
        {
            if (state.TryGetValue(target, out var seen))
            {
                if (seen == 1)
                {
                    var start = path.IndexOf(target);
                    var cycle = string.Join(" -> ", path.Skip(start).Append(target).Select(t => t.Label));
                    throw new ProjectException($"{target.Place}: the targets depend on each other: {cycle}");
                }

                return;
            }

            state[target] = 1;
            path.Add(target);
            foreach (var next in target.Dependencies.Concat(target.ZigImports.Values))
            {
                Visit(next);
            }

            path.RemoveAt(path.Count - 1);
            state[target] = 2;
        }
    }
}

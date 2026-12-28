// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Archive;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Options;
using Canonique.Tazel.Label;
using Canonique.Tazel.Output;
using Canonique.Tazel.Portal;
using Canonique.Tazel.Project;
using Spectre.Console;

namespace Canonique.Tazel.Cli;

/// <summary>The queries, fetching and vendoring, and Tazel Portal Modules.</summary>
internal sealed partial class Commands
{
    private async Task<int> QueryAsync(QueryCommand query)
    {
        RefuseWithoutSandbox();
        var (options, _) = TazelOptionsFile.Effective(workingDirectory);
        var matrix = await PlatformChoice.ResolveMatrixAsync(query.Flags, options.Platform, workingDirectory, TazelVersion)
            .ConfigureAwait(false);
        if (query.Kind == QueryKind.CQuery && matrix.Count > 1)
        {
            foreach (var (matrixPlatform, matrixMode) in matrix)
            {
                var matrixSettings = new Dsl.Build.Prelude.BuildSettingsRegistry(query.Flags.BuildSettings);
                var matrixWorkspace = await Workspace.LoadAsync(workingDirectory, new BuildContext(matrixMode, matrixPlatform, matrixSettings),
                    TazelVersion, reporter.Status, [query.Expression]).ConfigureAwait(false);
                var matrixQuery = new Query(matrixWorkspace, CurrentPackage(matrixWorkspace));
                var matrixTargets = matrixQuery.Evaluate(query.Expression);
                QueryOutput.WriteTargets(reporter,
                    Configured(matrixWorkspace, matrixQuery, matrixTargets, matrixPlatform, matrixMode)
                        .Select(entry => new QueryOutput.Result(entry.Target, entry.Name)).ToList(),
                    query.Format);
            }

            return 0;
        }

        var (platform, mode) = matrix[0];
        var settingsRegistry = new Dsl.Build.Prelude.BuildSettingsRegistry(query.Flags.BuildSettings);
        var workspace = await Workspace.LoadAsync(workingDirectory, new BuildContext(mode, platform, settingsRegistry), TazelVersion,
            reporter.Status, [query.Expression]).ConfigureAwait(false);
        var evaluation = new Query(workspace, CurrentPackage(workspace));
        var targets = evaluation.Evaluate(query.Expression);
        switch (query.Kind)
        {
            case QueryKind.Query:
                QueryOutput.WriteTargets(reporter, targets.Select(target => new QueryOutput.Result(target, null)).ToList(), query.Format);
                return 0;
            case QueryKind.CQuery:
                QueryOutput.WriteTargets(reporter,
                    Configured(workspace, evaluation, targets, platform, mode)
                        .Select(entry => new QueryOutput.Result(entry.Target, entry.Name)).ToList(),
                    query.Format);
                return 0;
            default:
                var buildOptions = new BuildOptions
                {
                    Mode = mode,
                    Platform = platform,
                    FeaturesOn = query.Flags.FeaturesOn,
                    FeaturesOff = query.Flags.FeaturesOff,
                    CompilerOptions = query.Flags.CompilerOptions,
                    CCompilerOptions = query.Flags.CCompilerOptions,
                    CppCompilerOptions = query.Flags.CppCompilerOptions,
                    LinkerOptions = query.Flags.LinkerOptions,
                    ZigCompilerOptions = query.Flags.ZigCompilerOptions,
                    BuildSettings = workspace.NonDefaultBuildSettings,
                    SourceDigests = SourceDigestsOf(query.Flags, workingDirectory, platform),
                };
                var planner = new Planner(workspace, buildOptions, new ToolchainChooser(workspace, platform));
                var seen = new HashSet<BuildAction>();
                foreach (var (target, on, built, name) in Configured(workspace, evaluation, targets, platform, mode))
                {
                    var owner = planner.ForConfiguration(on, built);
                    if (owner.Plan(target).Main is not { } main)
                    {
                        continue;
                    }

                    foreach (var action in Owned(main, target, owner).Where(seen.Add))
                    {
                        QueryOutput.WriteAction(reporter, action, target, name, query.Format);
                    }
                }

                return 0;
        }
    }

    /// <summary>
    /// Each target of <paramref name="targets"/> in each configuration it has in the graph of the query and builds in,
    /// with the name of the configuration.
    /// </summary>
    private static List<(ProjectTarget Target, Platform Platform, BuildMode Mode, string Name)> Configured(
        Workspace workspace, Query query, IReadOnlyList<ProjectTarget> targets, Platform platform, BuildMode mode)
    {
        var settings = workspace.NonDefaultBuildSettings.Count == 0 ? "" : " " + string.Join(", ", workspace.NonDefaultBuildSettings);
        var configurations = query.Configurations(platform, mode);
        var selector = new Selector(workspace, platform);
        return targets.SelectMany(target => configurations[target]
            .Where(entry => selector.Incompatibility(target, entry.Platform) is null)
            .Select(entry => (target, entry.Platform, entry.Mode,
                Name: $"{entry.Platform.DirectoryName}-{entry.Mode.ToString().ToLowerInvariant()}{settings}"))
            .OrderBy(entry => entry.Name, StringComparer.Ordinal)).ToList();
    }

    /// <summary>The actions of <paramref name="target"/> itself, not those of what it depends on, in the order they run.</summary>
    private static List<BuildAction> Owned(BuildAction main, ProjectTarget target, Planner planner)
    {
        var others = new HashSet<BuildAction>(target.DependencyEdges.Select(edge => planner.PlanDependency(edge, target).Products)
            .Concat(target.ZigImports.Values.Select(planner.Plan)).SelectMany(products => products.HeaderActions.Append(products.Main))
            .OfType<BuildAction>());
        var order = new List<BuildAction>();
        Visit(main);
        return order;

        void Visit(BuildAction action)
        {
            if (others.Contains(action) || order.Contains(action))
            {
                return;
            }

            foreach (var prerequisite in action.Prerequisites)
            {
                Visit(prerequisite);
            }

            order.Add(action);
        }
    }

    private PackageId CurrentPackage(Workspace workspace)
    {
        var relative = FileSets.ToRoot(Path.GetFullPath(workingDirectory), workspace.Main.Root);
        var path = relative == "." ? "" : relative;
        while (path.Length > 0 && !workspace.Packages.Contains(new PackageId(null, path)))
        {
            var slash = path.LastIndexOf('/');
            path = slash < 0 ? "" : path[..slash];
        }

        return new PackageId(null, path);
    }

    /// <summary>What an error code means; --short is one line, default adds the first sentence and example, --long shows all.</summary>
    private void Explain(ExplainCommand command)
    {
        var entry = ErrorCodes.Find(command.Code)!;
        if (!reporter.Rich)
        {
            reporter.Explanation(entry, command.Length, Related(entry));
            return;
        }

        var fancy = reporter.Console.Profile.Capabilities.Unicode;
        reporter.Console.MarkupLine(
            $"[red bold]{(fancy ? "✖ " : "")}{Markup.Escape(entry.Code)}[/]: [bold]{Markup.Escape(entry.Title)}[/]  [grey]({Markup.Escape(entry.Where)})[/]");
        switch (command.Length)
        {
            case HelpLength.Short:
                break;
            case HelpLength.Long:
                ExplainLong(entry, fancy);
                break;
            default:
                ExplainMedium(entry, fancy);
                break;
        }
    }

    /// <summary>The first sentence of the explanation and the fixed text.</summary>
    private void ExplainMedium(ErrorCode entry, bool fancy)
    {
        var console = reporter.Console;
        var first = entry.Explanation.IndexOf(". ", StringComparison.Ordinal);
        console.WriteLine(first < 0 ? entry.Explanation : entry.Explanation[..(first + 1)]);
        if (entry.Right is not null)
        {
            console.MarkupLine($"[green]{(fancy ? "✔ " : "")}for example:[/] {Markup.Escape(entry.Right.Replace("\n", " ", StringComparison.Ordinal))}");
        }

        console.MarkupLine($"[grey]More: tazel explain {entry.Code} --long[/]");
    }

    /// <summary>The whole explanation, the wrong and right text side by side, and the other codes of the same file.</summary>
    private void ExplainLong(ErrorCode entry, bool fancy)
    {
        var console = reporter.Console;
        console.WriteLine();
        console.WriteLine(entry.Explanation);
        if (entry.Wrong is not null && entry.Right is not null)
        {
            console.WriteLine();
            console.Write(new Columns(Example(entry.Wrong, "wrong", "✖", Color.Red, fancy), Example(entry.Right, "right", "✔", Color.Green, fancy))
            {
                Expand = false,
            });
        }

        var related = Related(entry);
        if (related.Count > 0)
        {
            console.WriteLine();
            console.MarkupLine($"[grey]The other errors of {Markup.Escape(entry.Where)}: {string.Join(", ", related)}[/]");
        }
    }

    private static List<string> Related(ErrorCode entry) =>
        ErrorCodes.Codes.Where(other => other.Where == entry.Where && other.Code != entry.Code).Select(other => other.Code).ToList();

    private static Panel Example(string text, string title, string mark, Color color, bool fancy) =>
        new Panel(new Text(text))
        {
            Header = new PanelHeader(fancy ? $" {mark} {title} " : $" {title} "),
            BorderStyle = new Style(color),
            Border = fancy ? BoxBorder.Rounded : BoxBorder.Ascii,
        };

    /// <summary>
    /// Runs the steps of a custom command inside a MicroVM that sees the module, or the directory of the command when
    /// it is in no module, and the host's /usr read-only; a shell step goes to the guest's /bin/sh.
    /// </summary>
    private async Task<int> CustomInMicroVMAsync(
        Dsl.Custom.CustomCommand command, IReadOnlyList<string> arguments, TazelOptions options, string sandboxFile,
        CancellationToken cancel)
    {
        if (options.MicroVMNetwork)
        {
            throw new MicroVM.MicroVMException(
                $"{sandboxFile} asks for microvm-network, and this Tazel's MicroVM has no network, so nothing ran; " +
                "set microvm-network: false;");
        }

        if (!OperatingSystem.IsLinux())
        {
            throw new MicroVM.MicroVMException(
                $"{sandboxFile} asks for sandboxing-with-microvm, and this Tazel starts its MicroVM on Linux only");
        }

        string shared;
        try
        {
            shared = ModuleFiles.FindRoot(workingDirectory);
        }
        catch (ProjectException)
        {
            shared = Path.GetFullPath(workingDirectory);
        }

        var files = await MicroVM.MicroVMFiles.FindAsync(TazelVersion, reporter.Status, cancel).ConfigureAwait(false);
        var size = new MicroVM.MicroVMSize(
            options.MicroVMMemory.Amount ?? 1024, options.MicroVMCpus.Amount ?? Math.Clamp(Environment.ProcessorCount / 2, 1, 4));
        reporter.Status($"starting the MicroVM ({size.MemoryMiB} MiB, {size.Processors} processor{(size.Processors == 1 ? "" : "s")})");
        var sandbox = await MicroVM.Sandbox.StartAsync(files, [new MicroVM.SharedDirectory(shared, ReadOnly: false)], size, cancel)
            .ConfigureAwait(false);
        await using (sandbox.ConfigureAwait(false))
        {
            using var output = Console.OpenStandardOutput();
            using var errors = Console.OpenStandardError();
            foreach (var step in command.Steps)
            {
                var started = step switch
                {
                    Dsl.Custom.CustomStep.Program program => program.Expanded(arguments),
                    Dsl.Custom.CustomStep.Shell shell => shell.Started(windows: false),
                    _ => throw new InvalidOperationException("a step of no kind"),
                };
                var status = await sandbox.RunAsync(started, Path.GetFullPath(workingDirectory), output, errors, cancel)
                    .ConfigureAwait(false);
                if (status != 0)
                {
                    return status;
                }
            }
        }

        return 0;
    }

    private async Task<int> FetchAsync(FetchCommand command)
    {
        RefuseWithoutSandbox();
        if (command.Locked || command.Frozen)
        {
            var lockErrors = await ModulesCommands.CheckLockedAsync(workingDirectory, TazelVersion).ConfigureAwait(false);
            if (lockErrors.Count > 0)
            {
                foreach (var problem in lockErrors)
                {
                    reporter.Error(ErrorCodes.Project, problem);
                }

                return 1;
            }
        }

        if (command.Offline || command.Frozen)
        {
            reporter.Success("offline fetch check passed (no network requests made)");
            return 0;
        }

        var (options, _) = TazelOptionsFile.Effective(workingDirectory);
        var platform = options.Platform ?? Host.Platform;
        var build = new BuildContext(BuildMode.Debug, platform);
        if (command.Patterns.Count == 0)
        {
            var whole = await Workspace.LoadAsync(workingDirectory, build, TazelVersion, reporter.Status).ConfigureAwait(false);
            reporter.Success(Fetched(whole));
            return 0;
        }

        var (workspace, selected, unneeded) = await Workspace.LoadForFetchAsync(workingDirectory, build, TazelVersion,
            reporter.Status, command.Patterns,
            loaded => new Selector(loaded, platform).Select(command.Patterns, workingDirectory, _ => true, "a target"))
            .ConfigureAwait(false);
        var left = unneeded.Count == 0
            ? ""
            : $"; {unneeded.Count} module{(unneeded.Count == 1 ? "" : "s")} of Tazel Portal Modules not needed by them " +
              $"({string.Join(", ", unneeded.Select(module => module.Key))})";
        reporter.Success($"{Fetched(workspace)} for {selected.Count} target{(selected.Count == 1 ? "" : "s")}{left}");
        return 0;
    }

    private static string Fetched(Workspace workspace)
    {
        var plugins = workspace.PluginsOf.Values.Sum(list => list.Count);
        return $"fetched {workspace.External.Count} module{(workspace.External.Count == 1 ? "" : "s")} " +
            $"({workspace.PortalModules.Count} of Tazel Portal Modules) and {plugins} plugin{(plugins == 1 ? "" : "s")}";
    }

    private async Task<int> VendorAsync(CancellationToken cancel)
    {
        RefuseWithoutSandbox();
        using var registries = Portal.Registries.For(ModuleFiles.FindRoot(workingDirectory), vendor: null, offline: false);
        var (main, modules) = await Workspace.ResolvePortalAsync(workingDirectory, TazelVersion, registries).ConfigureAwait(false);
        var vendor = Path.Combine(main.Root, PortalDependencies.VendorDirectory);
        foreach (var module in modules)
        {
            // The manifest too, so that a build with vendor/ resolves without the network.
            var client = registries.ClientOf(module.Group, module.Module, module.Registry);
            var manifest = await client.ManifestTextAsync(module.Group, module.Module, cancel).ConfigureAwait(false);
            var manifestPath = Path.Combine(vendor, PortalModulesClient.ManifestPath(module.Group, module.Module));
            Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);
            await File.WriteAllTextAsync(manifestPath, manifest, cancel).ConfigureAwait(false);
            var name = module.BaseName + ModuleArchive.Extension;
            var archive = Path.Combine(vendor, name);
            if (File.Exists(archive) && (module.LockedSha256.Length == 0 || Archive.Sha256Sums.Sha256(archive) == module.LockedSha256))
            {
                // A build compares the two, so the sum has to be there and right.
                if (module.LockedSha256.Length > 0)
                {
                    await File.WriteAllTextAsync(archive + ".sha256sums", $"{module.LockedSha256}  {name}\n", cancel).ConfigureAwait(false);
                }

                continue;
            }

            await PortalDependencies.DownloadAsync(client, module, vendor, cancel).ConfigureAwait(false);
            reporter.Status($"vendored {module.Key} {module.Version}");
        }

        reporter.Success(modules.Count == 0
            ? "the module depends on no module of Tazel Portal Modules; its local modules and plugins are in it already"
            : $"vendor/ holds the {modules.Count} module{(modules.Count == 1 ? "" : "s")} of Tazel Portal Modules the module needs");
        return 0;
    }
}

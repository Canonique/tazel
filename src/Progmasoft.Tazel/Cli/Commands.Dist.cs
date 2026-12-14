// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Progmasoft.Tazel.Archive;
using Progmasoft.Tazel.Cache;
using Progmasoft.Tazel.Driver;
using Progmasoft.Tazel.Dsl.Build.Prelude;
using Progmasoft.Tazel.Dsl.Common;
using Progmasoft.Tazel.Dsl.Options;
using Progmasoft.Tazel.Output;
using Progmasoft.Tazel.Project;

namespace Progmasoft.Tazel.Cli;

internal sealed partial class Commands
{
    private static readonly string[] LicenseFileNames =
    [
        "LICENSE",
        "LICENSE.txt",
        "LICENSE.md",
        "COPYING",
        "COPYING.txt",
        "COPYING.md",
        "UNLICENSE",
    ];

    private static readonly string[] NoticeFileNames =
    [
        "NOTICE",
        "NOTICE.txt",
        "NOTICE.md",
    ];

    private async Task<int> DistAsync(DistCommand command, CancellationToken cancel)
    {
        RefuseWithoutSandbox();
        if (command.Flags.Locked || command.Flags.Frozen)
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

        var mainModule = await Workspace.LoadMainModuleAsync(workingDirectory, TazelVersion).ConfigureAwait(false);
        var releaseSettings = mainModule.Globals.release?.Settings;
        var labels = command.Labels.Count > 0
            ? command.Labels
            : releaseSettings is { Targets.Count: > 0 }
                ? releaseSettings.Targets
                : [];
        if (labels.Count == 0)
        {
            throw new ProjectException(
                "tazel dist needs at least one target label on the command line or Release.Define(new() { Targets = [...] }) in MODULE.csx");
        }

        var signingKey = await LoadDistSigningKeyAsync(command.SignKey, cancel).ConfigureAwait(false);
        var effectiveFlags = await ResolveDistFlagsAsync(command.Flags, releaseSettings).ConfigureAwait(false);
        var (options, _) = TazelOptionsFile.Effective(workingDirectory);
        var matrix = await PlatformChoice.ResolveMatrixAsync(effectiveFlags, options.Platform, workingDirectory, TazelVersion)
            .ConfigureAwait(false);

        var (slices, distinctGoals) = await PlanMatrixSlicesAsync(labels, effectiveFlags, BuildKind.Build, matrix)
            .ConfigureAwait(false);
        var buildFlags = command.AllowPartial ? effectiveFlags with { KeepGoing = true } : effectiveFlags;
        var executor = await RunDistBuildAsync(slices, distinctGoals, buildFlags, cancel).ConfigureAwait(false);

        var succeededSlices = new List<MatrixSlice>();
        var failedSlices = new List<MatrixSlice>();
        foreach (var slice in slices)
        {
            var sliceGoals = slice.Planned.Select(entry => entry.Products.Main).OfType<BuildAction>().Distinct().ToList();
            if (sliceGoals.All(executor.Succeeded))
            {
                succeededSlices.Add(slice);
            }
            else
            {
                failedSlices.Add(slice);
            }
        }

        if (failedSlices.Count > 0 && !command.AllowPartial)
        {
            var failedList = string.Join(", ", failedSlices.Select(s => $"{s.Platform.Name()}/{s.Mode.ToString().ToLowerInvariant()}"));
            reporter.Error(ErrorCodes.ActionsFailed,
                $"tazel dist stopped because {failedSlices.Count} configuration{(failedSlices.Count == 1 ? "" : "s")} failed ({failedList}); no archives were written (pass --allow-partial to emit successful configurations)");
            return 1;
        }

        var outputDir = command.OutputDir is null
            ? Path.Combine(mainModule.Root, ModuleFiles.StateDirectory, "dist")
            : Path.GetFullPath(command.OutputDir, workingDirectory);
        Directory.CreateDirectory(outputDir);
        var timestamp = DistArchive.ResolveTimestamp();
        var written = 0;

        foreach (var slice in succeededSlices)
        {
            written += await WriteSliceDistArchivesAsync(
                slice, outputDir, command, signingKey, timestamp, cancel).ConfigureAwait(false);
        }

        if (failedSlices.Count > 0)
        {
            var missing = string.Join(", ", failedSlices.Select(s => $"{s.Platform.Name()}/{s.Mode.ToString().ToLowerInvariant()}"));
            reporter.Warning($"wrote {written} archive{(written == 1 ? "" : "s")} with --allow-partial; missing configurations: {missing}");
            return 1;
        }

        reporter.Success($"wrote {written} distribution archive{(written == 1 ? "" : "s")} to {DisplayDistPath(outputDir, mainModule.Root)}");
        return 0;
    }

    private static async Task<CacheKey?> LoadDistSigningKeyAsync(string? signKeyPath, CancellationToken cancel)
    {
        if (string.IsNullOrWhiteSpace(signKeyPath))
        {
            return null;
        }

        if (!File.Exists(signKeyPath))
        {
            throw new ProjectException($"--sign key file does not exist: {signKeyPath}");
        }

        var text = (await File.ReadAllTextAsync(signKeyPath, cancel).ConfigureAwait(false)).Trim();
        return CacheKey.ParseSigning(text, "--sign key");
    }

    private static Task<BuildFlags> ResolveDistFlagsAsync(BuildFlags flags, Dsl.Module.Prelude.ReleaseSettings? release)
    {
        var modes = flags.Modes.Count > 0
            ? flags.Modes
            : flags.Mode is { } singleMode
                ? [singleMode]
                : release is { Modes.Count: > 0 }
                    ? release.Modes
                    : [BuildMode.Release];

        var platforms = flags.Platforms;
        if (platforms.Count == 0 && flags.Platform is null && flags.PlatformName is null && release is { Platforms.Count: > 0 })
        {
            var resolved = new List<(Platform? BuiltIn, string? Name)>(release.Platforms.Count);
            foreach (var name in release.Platforms)
            {
                resolved.Add(Dsl.Common.Platforms.TryParse(name, out var builtIn) ? (builtIn, null) : (null, name));
            }

            platforms = resolved;
        }

        return Task.FromResult(flags with
        {
            Mode = modes[0],
            Modes = modes,
            Platforms = platforms,
        });
    }

    private async Task<Executor> RunDistBuildAsync(
        List<MatrixSlice> slices,
        List<BuildAction> distinctGoals,
        BuildFlags flags,
        CancellationToken cancel)
    {
        var first = slices[0];
        var cacheSettings = first.Workspace.Main.Globals.cache?.Settings;
        var digests = new Digests();
        var cacheRemote = RemoteOf(flags.NoRemote, flags.RemoteCache, cacheSettings?.Remote, "--remote-cache", flags.Remote);
        var executorRemote = RemoteOf(flags.NoRemote, flags.RemoteExecutor, first.Workspace.Main.Globals.execution?.Settings.Remote,
            "--remote-executor", flags.Remote);
        using var remoteCache = cacheRemote is null ? null : RemoteServices.OpenStore(cacheRemote, flags.Remote, reporter.Warning);
        var remoteActions = remoteCache is null ? null : RemoteActionsOf(remoteCache, cacheRemote!.Settings, digests);
        using var executorClient = executorRemote is null
            ? null
            : RemoteServices.OpenReapi(executorRemote, flags.Remote.ExecHeaders, flags.Remote.Timeout, flags.Remote);
        var execution = executorClient is null
            ? null
            : new RemoteExecution(executorClient, digests, reporter.Warning, flags.RemoteRequired, Host.Platform, flags.Remote,
                reporter.Status);
        var reasons = new RebuildReasonLog();
        var timeline = new BuildTimeline();
        using var store = ActionStore.Open(first.Planner.Layout.Full(ModuleFiles.StateDirectory), reporter.Status);
        var localCache = cacheSettings?.Local ?? true;
        var graph = localCache && first.Options.CachePolicy != CachePolicy.NoCache
            ? ActionGraph.Open(first.Planner.Layout.Full(ModuleFiles.StateDirectory), digests, reporter.Status)
            : null;
        var actionCache = new ActionCache(digests, store, enabled: localCache);
        if (flags.RemoteRequired)
        {
            CheckRemoteRequired(distinctGoals, execution, actionCache);
        }

        using var load = LoadMonitorOf(flags);
        var executor = new Executor(first.Options.Jobs, first.Options.KeepGoing,
            actionCache, reporter, remoteActions, first.Options.CachePolicy,
            first.Planner.Layout.Full($"{ModuleFiles.StateDirectory}/forced"), reasons, timeline, graph, execution,
            flags.RemoteJobs ?? 64, LoadGateOf(flags, first.Options, load));
        try
        {
            await executor.RunAsync(distinctGoals, cancel).ConfigureAwait(false);
        }
        finally
        {
            WriteReasons(first.Planner.Layout.Full(ModuleFiles.StateDirectory), reasons, timeline);
            SaveGraph(graph);
        }

        return executor;
    }

    private async Task<int> WriteSliceDistArchivesAsync(
        MatrixSlice slice,
        string outputDir,
        DistCommand command,
        CacheKey? signingKey,
        DateTimeOffset timestamp,
        CancellationToken cancel)
    {
        var groups = command.Bundle is { } bundleName
            ? [(Name: bundleName, Targets: slice.Planned)]
            : slice.Planned.Select(entry => (Name: entry.Target.Label.Name, Targets: new List<(ProjectTarget Target, TargetProducts Products)> { entry })).ToList();

        var count = 0;
        foreach (var (artifactName, targets) in groups)
        {
            await WriteOneDistArtifactAsync(
                slice, artifactName, targets, outputDir, command, signingKey, timestamp, cancel).ConfigureAwait(false);
            count++;
        }

        return count;
    }

    private async Task WriteOneDistArtifactAsync(
        MatrixSlice slice,
        string artifactName,
        IReadOnlyList<(ProjectTarget Target, TargetProducts Products)> targets,
        string outputDir,
        DistCommand command,
        CacheKey? signingKey,
        DateTimeOffset timestamp,
        CancellationToken cancel)
    {
        var info = slice.Workspace.Main.Info;
        var version = info.Version.ToNormalizedString();
        var platformName = slice.Platform.Name();
        var isWindows = slice.Platform.Os == Os.Windows;
        var baseName = $"{artifactName}-{version}-{platformName}";
        var extension = isWindows ? ".zip" : ".tar.xz";
        var archivePath = Path.Combine(outputDir, baseName + extension);

        var (entries, modules, bundledLibs, missingLicenseAllowed) =
            await CollectDistEntriesAsync(slice, targets, isWindows, command.AllowMissingLicenseText, cancel).ConfigureAwait(false);

        WriteDistArchiveFile(archivePath, baseName, entries, isWindows, timestamp);

        if (command.CheckReproducible)
        {
            var verifyPath = Path.Combine(outputDir, $".{baseName}.repro-{Guid.NewGuid():N}{extension}");
            try
            {
                WriteDistArchiveFile(verifyPath, baseName, entries, isWindows, timestamp);
                var firstHash = ComputeFileSha256(archivePath);
                var secondHash = ComputeFileSha256(verifyPath);
                if (!string.Equals(firstHash, secondHash, StringComparison.Ordinal))
                {
                    throw new ProjectException(
                        $"reproducibility check failed for {baseName + extension}: {firstHash} != {secondHash}");
                }
            }
            finally
            {
                if (File.Exists(verifyPath))
                {
                    File.Delete(verifyPath);
                }
            }
        }

        var archiveSha256 = ComputeFileSha256(archivePath);
        await File.WriteAllTextAsync(archivePath + ".sha256sums", Sha256Sums.SumsLine(archivePath), cancel).ConfigureAwait(false);

        var sbom = BuildDistSbom(
            slice, artifactName, version, Path.GetFileName(archivePath), archiveSha256,
            modules, bundledLibs, missingLicenseAllowed);
        await File.WriteAllTextAsync(archivePath + ".cdx.json", DistSbom.Render(sbom), cancel).ConfigureAwait(false);

        if (signingKey is not null)
        {
            var archiveBytes = await File.ReadAllBytesAsync(archivePath, cancel).ConfigureAwait(false);
            var sigBytes = signingKey.Sign(archiveBytes);
            var sigText = $"{CacheKey.NameOf(signingKey.Algorithm)}:{Convert.ToBase64String(sigBytes)}\n";
            await File.WriteAllTextAsync(archivePath + ".sig", sigText, cancel).ConfigureAwait(false);
        }

        reporter.Status($"packaged {DisplayDistPath(archivePath, slice.Workspace.Main.Root)} ({entries.Count} files)");
    }

    private static void WriteDistArchiveFile(
        string archivePath, string baseName, IReadOnlyList<DistEntry> entries, bool isWindows, DateTimeOffset timestamp)
    {
        try
        {
            if (isWindows)
            {
                DistArchive.WriteZip(archivePath, baseName, entries, timestamp);
            }
            else
            {
                DistArchive.WriteTarXz(archivePath, baseName, entries, timestamp);
            }
        }
        catch (InvalidOperationException error)
        {
            throw new ProjectException(error.Message, error);
        }
    }

    private static async Task<(
        List<DistEntry> Entries,
        List<LoadedModule> Modules,
        List<(string Name, string FilePath)> BundledLibraries,
        bool MissingLicenseAllowed)> CollectDistEntriesAsync(
        MatrixSlice slice,
        IReadOnlyList<(ProjectTarget Target, TargetProducts Products)> targets,
        bool isWindows,
        bool allowMissingLicenseText,
        CancellationToken cancel)
    {
        var entries = new List<DistEntry>();
        var seenPaths = new HashSet<string>(StringComparer.Ordinal);
        var bundledLibs = new List<(string Name, string FilePath)>();
        var modules = new List<LoadedModule>();
        var seenModules = new HashSet<string>(StringComparer.Ordinal);
        var visitedTargets = new HashSet<ProjectTarget>();

        void AddEntry(DistEntry entry)
        {
            if (!seenPaths.Add(entry.ArchivePath))
            {
                throw new ProjectException(
                    $"two targets write the same path '{entry.ArchivePath}' in the distribution archive");
            }

            entries.Add(entry);
        }

        void CollectModule(LoadedModule mod)
        {
            var key = $"{mod.Info.Group}.{mod.Info.Name}@{mod.Info.Version.ToNormalizedString()}";
            if (seenModules.Add(key))
            {
                modules.Add(mod);
            }
        }

        void CollectTransitive(ProjectTarget current)
        {
            if (!visitedTargets.Add(current))
            {
                return;
            }

            CollectModule(current.Module);
            foreach (var dep in current.Dependencies)
            {
                CollectTransitive(dep);
                var depProducts = slice.Planner.Plan(dep);
                if (depProducts.IsShared && depProducts.Library is { } libRel)
                {
                    var libFull = slice.Planner.Layout.Full(libRel);
                    if (File.Exists(libFull))
                    {
                        var libFileName = Path.GetFileName(libFull);
                        var dest = isWindows ? $"bin/{libFileName}" : $"lib/{libFileName}";
                        if (seenPaths.Add(dest))
                        {
                            entries.Add(DistEntry.FromFile(dest, libFull, isExecutable: !isWindows));
                            bundledLibs.Add((libFileName, libFull));
                        }
                    }
                }
            }
        }

        CollectModule(slice.Workspace.Main);

        foreach (var (target, products) in targets)
        {
            CollectTransitive(target);

            if (products.Executable is { } exeRel)
            {
                var exeFull = slice.Planner.Layout.Full(exeRel);
                AddEntry(DistEntry.FromFile($"bin/{Path.GetFileName(exeFull)}", exeFull, isExecutable: true));
            }
            else if (products.Library is { } libRel)
            {
                var libFull = slice.Planner.Layout.Full(libRel);
                var libDir = isWindows && products.IsShared ? "bin" : "lib";
                AddEntry(DistEntry.FromFile($"{libDir}/{Path.GetFileName(libFull)}", libFull, isExecutable: products.IsShared && !isWindows));
            }

            var runtimeData = target.Settings is IRunSettings runSettings
                ? runSettings.RuntimeData
                : Files.None;
            foreach (var dataRel in FileSets.Resolve(runtimeData, target.PackageDirectory, target.Module.Root, target.Place))
            {
                var dataFull = Path.Combine(target.Module.Root, dataRel);
                var relToPkg = Path.GetRelativePath(target.PackageDirectory, dataFull).Replace('\\', '/');
                AddEntry(DistEntry.FromFile($"share/{target.Label.Name}/{relToPkg}", dataFull, isExecutable: false));
            }
        }

        var missingLicenseAllowed = false;
        var notices = new StringBuilder();
        notices.AppendLine("THIRD-PARTY-NOTICES");
        notices.AppendLine("===================");

        foreach (var mod in modules.OrderBy(m => $"{m.Info.Group}.{m.Info.Name}", StringComparer.Ordinal))
        {
            var modId = $"{mod.Info.Group}.{mod.Info.Name}";
            var licenseExpr = mod.Info.Definition.License;
            var licenseFile = FindFirstExisting(mod.Root, LicenseFileNames);
            if (licenseFile is not null)
            {
                var archiveRel = $"licenses/{modId}/{Path.GetFileName(licenseFile)}";
                if (seenPaths.Add(archiveRel))
                {
                    entries.Add(DistEntry.FromFile(archiveRel, licenseFile, isExecutable: false));
                }
            }
            else if (!string.IsNullOrWhiteSpace(licenseExpr))
            {
                if (!allowMissingLicenseText)
                {
                    throw new ProjectException(
                        $"module {modId} declares License = \"{licenseExpr}\" but has no license file in {mod.Root} (pass --allow-missing-license-text to override)");
                }

                missingLicenseAllowed = true;
            }

            notices.AppendLine();
            notices.AppendLine(CultureInfo.InvariantCulture, $"Module: {modId} ({mod.Info.Version.ToNormalizedString()})");
            notices.AppendLine(CultureInfo.InvariantCulture, $"License: {licenseExpr ?? "UNSPECIFIED"}");
            var noticeFile = FindFirstExisting(mod.Root, NoticeFileNames);
            if (noticeFile is not null)
            {
                var noticeText = await File.ReadAllTextAsync(noticeFile, cancel).ConfigureAwait(false);
                notices.AppendLine(noticeText.TrimEnd());
            }
        }

        AddEntry(DistEntry.FromBytes("THIRD-PARTY-NOTICES", Encoding.UTF8.GetBytes(notices.ToString())));
        return (entries, modules, bundledLibs, missingLicenseAllowed);
    }

    private static DistSbomInput BuildDistSbom(
        MatrixSlice slice,
        string artifactName,
        string version,
        string archiveFileName,
        string archiveSha256,
        IReadOnlyList<LoadedModule> modules,
        IReadOnlyList<(string Name, string FilePath)> bundledLibs,
        bool missingLicenseAllowed)
    {
        var components = new List<DistSbomComponent>();
        foreach (var mod in modules.OrderBy(m => $"{m.Info.Group}.{m.Info.Name}", StringComparer.Ordinal))
        {
            var modVer = mod.Info.Version.ToNormalizedString();
            components.Add(new DistSbomComponent(
                "library",
                mod.Info.Group,
                mod.Info.Name,
                modVer,
                mod.Info.Definition.License,
                null,
                $"pkg:generic/{mod.Info.Group}/{mod.Info.Name}@{modVer}"));
        }

        foreach (var (libName, libPath) in bundledLibs.OrderBy(l => l.Name, StringComparer.Ordinal))
        {
            components.Add(new DistSbomComponent(
                "library",
                null,
                libName,
                version,
                null,
                ComputeFileSha256(libPath),
                null));
        }

        var toolchains = slice.Planner.AllUsedCCToolchains
            .Select(cc => new DistSbomToolchain(cc.Name, "detected", cc.C.Program))
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToList();

        return new DistSbomInput(
            artifactName,
            slice.Workspace.Main.Info.Group,
            version,
            archiveFileName,
            archiveSha256,
            slice.Platform.Name(),
            slice.Mode.ToString().ToLowerInvariant(),
            slice.Workspace.Main.Info.Definition.License,
            TazelVersion.ToString(3),
            missingLicenseAllowed,
            components,
            toolchains);
    }

    private static string? FindFirstExisting(string directory, IReadOnlyList<string> candidates)
    {
        foreach (var name in candidates)
        {
            var path = Path.Combine(directory, name);
            if (File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }

    private static string ComputeFileSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static string DisplayDistPath(string fullPath, string moduleRoot) =>
        fullPath.StartsWith(moduleRoot, StringComparison.Ordinal)
            ? FileSets.ToRoot(fullPath, moduleRoot)
            : fullPath;
}

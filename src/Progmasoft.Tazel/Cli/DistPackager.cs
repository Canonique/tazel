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
using Progmasoft.Tazel.Dsl.Module.Prelude;
using Progmasoft.Tazel.Output;
using Progmasoft.Tazel.Project;

namespace Progmasoft.Tazel.Cli;

/// <summary>Packages built targets into reproducible distribution archives, checksums, SBOMs, and optional signatures.</summary>
internal static class DistPackager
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

    internal static IReadOnlyList<string> ResolveLabels(DistCommand command, ReleaseSettings? releaseSettings)
    {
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

        return labels;
    }

    internal static async Task<CacheKey?> LoadSigningKeyAsync(string? signKeyPath, CancellationToken cancel)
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

    internal static BuildFlags ResolveFlags(BuildFlags flags, ReleaseSettings? release)
    {
        var modes = ResolveModes(flags, release);
        var platforms = ResolvePlatforms(flags, release);
        return flags with
        {
            Mode = modes[0],
            Modes = modes,
            Platforms = platforms,
        };
    }

    internal static (List<Commands.MatrixSlice> Succeeded, List<Commands.MatrixSlice> Failed) PartitionSlices(
        List<Commands.MatrixSlice> slices, Executor executor)
    {
        var succeeded = new List<Commands.MatrixSlice>();
        var failed = new List<Commands.MatrixSlice>();
        foreach (var slice in slices)
        {
            var goals = slice.Planned.Select(entry => entry.Products.Main).OfType<BuildAction>().Distinct();
            if (goals.All(executor.Succeeded))
            {
                succeeded.Add(slice);
            }
            else
            {
                failed.Add(slice);
            }
        }

        return (succeeded, failed);
    }

    internal static async Task<int> WriteSliceArchivesAsync(
        Commands.MatrixSlice slice,
        string outputDir,
        DistCommand command,
        CacheKey? signingKey,
        DateTimeOffset timestamp,
        Reporter reporter,
        Version tazelVersion,
        CancellationToken cancel)
    {
        var groups = command.Bundle is { } bundleName
            ? [(Name: bundleName, Targets: slice.Planned)]
            : slice.Planned.Select(entry => (Name: entry.Target.Label.Name, Targets: new List<(ProjectTarget Target, TargetProducts Products)> { entry })).ToList();

        var context = new DistRunContext(outputDir, command, signingKey, timestamp, reporter, tazelVersion);
        var count = 0;
        foreach (var (artifactName, targets) in groups)
        {
            await WriteOneArtifactAsync(slice, artifactName, targets, context, cancel).ConfigureAwait(false);
            count++;
        }

        return count;
    }

    internal static string DisplayPath(string fullPath, string moduleRoot) =>
        fullPath.StartsWith(moduleRoot, StringComparison.Ordinal)
            ? FileSets.ToRoot(fullPath, moduleRoot)
            : fullPath;

    internal static string FormatSliceList(IReadOnlyList<Commands.MatrixSlice> slices) =>
        string.Join(", ", slices.Select(s => $"{s.Platform.Name()}/{s.Mode.ToString().ToLowerInvariant()}"));

    private static IReadOnlyList<BuildMode> ResolveModes(BuildFlags flags, ReleaseSettings? release)
    {
        if (flags.Modes.Count > 0)
        {
            return flags.Modes;
        }

        if (flags.Mode is { } singleMode)
        {
            return [singleMode];
        }

        return release is { Modes.Count: > 0 } ? release.Modes : [BuildMode.Release];
    }

    private static IReadOnlyList<(Platform? BuiltIn, string? Name)> ResolvePlatforms(BuildFlags flags, ReleaseSettings? release)
    {
        if (flags.Platforms.Count > 0 || flags.Platform is not null || flags.PlatformName is not null || release is not { Platforms.Count: > 0 })
        {
            return flags.Platforms;
        }

        var resolved = new List<(Platform? BuiltIn, string? Name)>(release.Platforms.Count);
        foreach (var name in release.Platforms)
        {
            resolved.Add(Platforms.TryParse(name, out var builtIn) ? (builtIn, null) : (null, name));
        }

        return resolved;
    }

    private sealed record DistRunContext(
        string OutputDir,
        DistCommand Command,
        CacheKey? SigningKey,
        DateTimeOffset Timestamp,
        Reporter Reporter,
        Version TazelVersion);

    private sealed record CollectedDist(
        List<DistEntry> Entries,
        List<LoadedModule> Modules,
        List<(string Name, string FilePath)> BundledLibraries,
        bool MissingLicenseAllowed);

    private static async Task WriteOneArtifactAsync(
        Commands.MatrixSlice slice,
        string artifactName,
        IReadOnlyList<(ProjectTarget Target, TargetProducts Products)> targets,
        DistRunContext context,
        CancellationToken cancel)
    {
        var version = slice.Workspace.Main.Info.Version.ToNormalizedString();
        var isWindows = slice.Platform.Os == Os.Windows;
        var baseName = $"{artifactName}-{version}-{slice.Platform.Name()}";
        var extension = isWindows ? ".zip" : ".tar.xz";
        var archivePath = Path.Combine(context.OutputDir, baseName + extension);

        var collected = await CollectEntriesAsync(slice, targets, isWindows, context.Command.AllowMissingLicenseText, cancel)
            .ConfigureAwait(false);

        WriteArchiveFile(archivePath, baseName, collected.Entries, isWindows, context.Timestamp);
        if (context.Command.CheckReproducible)
        {
            VerifyReproducible(context.OutputDir, baseName, extension, archivePath, collected.Entries, isWindows, context.Timestamp);
        }

        var archiveSha256 = ComputeFileSha256(archivePath);
        await File.WriteAllTextAsync(archivePath + ".sha256sums", Sha256Sums.SumsLine(archivePath), cancel).ConfigureAwait(false);

        var sbom = BuildSbom(slice, artifactName, version, Path.GetFileName(archivePath), archiveSha256, collected, context.TazelVersion);
        await File.WriteAllTextAsync(archivePath + ".cdx.json", DistSbom.Render(sbom), cancel).ConfigureAwait(false);

        if (context.SigningKey is not null)
        {
            await WriteSignatureAsync(archivePath, context.SigningKey, cancel).ConfigureAwait(false);
        }

        context.Reporter.Status($"packaged {DisplayPath(archivePath, slice.Workspace.Main.Root)} ({collected.Entries.Count} files)");
    }

    private static void VerifyReproducible(
        string outputDir,
        string baseName,
        string extension,
        string archivePath,
        IReadOnlyList<DistEntry> entries,
        bool isWindows,
        DateTimeOffset timestamp)
    {
        var verifyPath = Path.Combine(outputDir, $".{baseName}.repro-{Guid.NewGuid():N}{extension}");
        try
        {
            WriteArchiveFile(verifyPath, baseName, entries, isWindows, timestamp);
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

    private static async Task WriteSignatureAsync(string archivePath, CacheKey signingKey, CancellationToken cancel)
    {
        var archiveBytes = await File.ReadAllBytesAsync(archivePath, cancel).ConfigureAwait(false);
        var sigBytes = signingKey.Sign(archiveBytes);
        var sigText = $"{CacheKey.NameOf(signingKey.Algorithm)}:{Convert.ToBase64String(sigBytes)}\n";
        await File.WriteAllTextAsync(archivePath + ".sig", sigText, cancel).ConfigureAwait(false);
    }

    private static void WriteArchiveFile(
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

    private static async Task<CollectedDist> CollectEntriesAsync(
        Commands.MatrixSlice slice,
        IReadOnlyList<(ProjectTarget Target, TargetProducts Products)> targets,
        bool isWindows,
        bool allowMissingLicenseText,
        CancellationToken cancel)
    {
        var state = new EntryCollector(slice, isWindows);
        state.CollectModule(slice.Workspace.Main);
        foreach (var (target, products) in targets)
        {
            state.AddTarget(target, products);
        }

        var missingLicenseAllowed = await state.AddLicensesAndNoticesAsync(allowMissingLicenseText, cancel).ConfigureAwait(false);
        return new CollectedDist(state.Entries, state.Modules, state.BundledLibraries, missingLicenseAllowed);
    }

    private static DistSbomInput BuildSbom(
        Commands.MatrixSlice slice,
        string artifactName,
        string version,
        string archiveFileName,
        string archiveSha256,
        CollectedDist collected,
        Version tazelVersion)
    {
        var components = new List<DistSbomComponent>();
        foreach (var mod in collected.Modules.OrderBy(m => $"{m.Info.Group}.{m.Info.Name}", StringComparer.Ordinal))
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

        foreach (var (libName, libPath) in collected.BundledLibraries.OrderBy(l => l.Name, StringComparer.Ordinal))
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
            tazelVersion.ToString(3),
            collected.MissingLicenseAllowed,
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

    private sealed class EntryCollector(Commands.MatrixSlice slice, bool isWindows)
    {
        private readonly HashSet<string> _seenPaths = new(StringComparer.Ordinal);
        private readonly HashSet<string> _seenModules = new(StringComparer.Ordinal);
        private readonly HashSet<ProjectTarget> _visitedTargets = [];

        public List<DistEntry> Entries { get; } = [];

        public List<LoadedModule> Modules { get; } = [];

        public List<(string Name, string FilePath)> BundledLibraries { get; } = [];

        public void CollectModule(LoadedModule mod)
        {
            var key = $"{mod.Info.Group}.{mod.Info.Name}@{mod.Info.Version.ToNormalizedString()}";
            if (_seenModules.Add(key))
            {
                Modules.Add(mod);
            }
        }

        public void AddTarget(ProjectTarget target, TargetProducts products)
        {
            CollectTransitive(target);
            AddPrimaryProduct(products);
            AddRuntimeData(target);
        }

        public async Task<bool> AddLicensesAndNoticesAsync(bool allowMissingLicenseText, CancellationToken cancel)
        {
            var missingLicenseAllowed = false;
            var notices = new StringBuilder();
            notices.AppendLine("THIRD-PARTY-NOTICES");
            notices.AppendLine("===================");

            foreach (var mod in Modules.OrderBy(m => $"{m.Info.Group}.{m.Info.Name}", StringComparer.Ordinal))
            {
                missingLicenseAllowed |= await AppendModuleLicenseAsync(mod, notices, allowMissingLicenseText, cancel).ConfigureAwait(false);
            }

            AddUniqueEntry(DistEntry.FromBytes("THIRD-PARTY-NOTICES", Encoding.UTF8.GetBytes(notices.ToString())));
            return missingLicenseAllowed;
        }

        private void AddUniqueEntry(DistEntry entry)
        {
            if (!_seenPaths.Add(entry.ArchivePath))
            {
                throw new ProjectException(
                    $"two targets write the same path '{entry.ArchivePath}' in the distribution archive");
            }

            Entries.Add(entry);
        }

        private void CollectTransitive(ProjectTarget current)
        {
            if (!_visitedTargets.Add(current))
            {
                return;
            }

            CollectModule(current.Module);
            foreach (var dep in current.Dependencies)
            {
                CollectTransitive(dep);
                TryBundleSharedLibrary(dep);
            }
        }

        private void TryBundleSharedLibrary(ProjectTarget dep)
        {
            var depProducts = slice.Planner.Plan(dep);
            if (!depProducts.IsShared || depProducts.Library is not { } libRel)
            {
                return;
            }

            var libFull = slice.Planner.Layout.Full(libRel);
            if (!File.Exists(libFull))
            {
                return;
            }

            var libFileName = Path.GetFileName(libFull);
            var dest = isWindows ? $"bin/{libFileName}" : $"lib/{libFileName}";
            if (_seenPaths.Add(dest))
            {
                Entries.Add(DistEntry.FromFile(dest, libFull, isExecutable: !isWindows));
                BundledLibraries.Add((libFileName, libFull));
            }
        }

        private void AddPrimaryProduct(TargetProducts products)
        {
            if (products.Executable is { } exeRel)
            {
                var exeFull = slice.Planner.Layout.Full(exeRel);
                AddUniqueEntry(DistEntry.FromFile($"bin/{Path.GetFileName(exeFull)}", exeFull, isExecutable: true));
            }
            else if (products.Library is { } libRel)
            {
                var libFull = slice.Planner.Layout.Full(libRel);
                var libDir = isWindows && products.IsShared ? "bin" : "lib";
                AddUniqueEntry(DistEntry.FromFile($"{libDir}/{Path.GetFileName(libFull)}", libFull, isExecutable: products.IsShared && !isWindows));
            }
        }

        private void AddRuntimeData(ProjectTarget target)
        {
            var runtimeData = target.Settings is IRunSettings runSettings ? runSettings.RuntimeData : Files.None;
            foreach (var dataRel in FileSets.Resolve(runtimeData, target.PackageDirectory, target.Module.Root, target.Place))
            {
                var dataFull = Path.Combine(target.Module.Root, dataRel);
                var relToPkg = Path.GetRelativePath(target.PackageDirectory, dataFull).Replace('\\', '/');
                AddUniqueEntry(DistEntry.FromFile($"share/{target.Label.Name}/{relToPkg}", dataFull, isExecutable: false));
            }
        }

        private async Task<bool> AppendModuleLicenseAsync(
            LoadedModule mod, StringBuilder notices, bool allowMissingLicenseText, CancellationToken cancel)
        {
            var modId = $"{mod.Info.Group}.{mod.Info.Name}";
            var licenseExpr = mod.Info.Definition.License;
            var missingAllowed = false;
            var licenseFile = FindFirstExisting(mod.Root, LicenseFileNames);
            if (licenseFile is not null)
            {
                var archiveRel = $"licenses/{modId}/{Path.GetFileName(licenseFile)}";
                if (_seenPaths.Add(archiveRel))
                {
                    Entries.Add(DistEntry.FromFile(archiveRel, licenseFile, isExecutable: false));
                }
            }
            else if (!string.IsNullOrWhiteSpace(licenseExpr))
            {
                if (!allowMissingLicenseText)
                {
                    throw new ProjectException(
                        $"module {modId} declares License = \"{licenseExpr}\" but has no license file in {mod.Root} (pass --allow-missing-license-text to override)");
                }

                missingAllowed = true;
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

            return missingAllowed;
        }
    }
}

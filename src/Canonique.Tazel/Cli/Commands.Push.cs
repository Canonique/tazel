// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Archive;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Module.Prelude;
using Canonique.Tazel.Dsl.Registries;
using Canonique.Tazel.Lock;
using Canonique.Tazel.Output;
using Canonique.Tazel.Portal;
using Canonique.Tazel.Portal.RegistryProtocol;
using Canonique.Tazel.Project;
using ModuleArchive = Canonique.Tazel.Archive.ModuleArchive;

namespace Canonique.Tazel.Cli;

/// <summary><c>tazel push</c>: a module goes into a registry once everything that can be checked before is right.</summary>
internal sealed partial class Commands
{
    private const int MostShown = 10;

    private async Task<int> PushAsync(PushCommand command, CancellationToken cancel)
    {
        RefuseWithoutSandbox();
        var module = await Workspace.LoadMainModuleAsync(workingDirectory, TazelVersion).ConfigureAwait(false);
        var info = module.Info;
        var version = info.Version.ToNormalizedString();
        var files = ModuleArchive.Files(module);
        if (PushChecks.Problems(module, files) is { Count: > 0 } problems)
        {
            throw new ProjectException($"{info.Group}:{info.Name} is not ready to be pushed:{Lines(problems)}");
        }

        foreach (var warning in PushChecks.Warnings(module))
        {
            reporter.Warning(warning);
        }

        // Named before anything is done, so that a push to the wrong place is seen in time.
        var registries = TazelRegistriesFile.Load(module.Root);
        var (registry, directory) = WritableRegistry(registries, command.Registry, info.Group);
        reporter.Status($"pushing {info.Group}:{info.Name} {version} to the registry {registry}, {directory}");
        var writer = new RegistryWriter(registry, directory);
        await writer.RefuseTakenAsync(info.Group, info.Name, info.Version, cancel).ConfigureAwait(false);

        if (await ModulesCommands.CheckLockedAsync(module.Root, TazelVersion).ConfigureAwait(false) is { Count: > 0 } unlocked)
        {
            throw new ProjectException($"{Lockfile.FileName} does not fit {ModuleFiles.ModuleFile}:{Lines(unlocked)}");
        }

        RefuseCompiled(module, files);
        var revision = await RefuseUncommittedAsync(module, files, command.AllowDirty, cancel).ConfigureAwait(false);

        var temporary = Directory.CreateTempSubdirectory("tazel-push-").FullName;
        try
        {
            var baseName = ModuleArchive.BaseName(info.Group, info.Name, version);
            var archive = Path.Combine(temporary, baseName + ModuleArchive.Extension);
            ModuleArchive.Write(module.Root, baseName, archive, files);
            if (command.NoVerify)
            {
                reporter.Warning("the archive was neither built nor tested (--noverify)");
            }
            else if (await VerifyArchiveAsync(archive, Path.Combine(temporary, "unpacked"), registries, command.Output, cancel).ConfigureAwait(false) is var status and not 0)
            {
                reporter.Error(ErrorCodes.Project, "the archive does not build and pass its tests by itself, so nothing was pushed",
                    "a file that moduleArchive excludes may be needed, or one that lies outside the module");
                return status;
            }

            var (manifest, contents) = await DescribeAsync(module, archive, revision, temporary, cancel).ConfigureAwait(false);
            if (command.DryRun)
            {
                reporter.Success($"{info.Group}:{info.Name} {version} is ready for the registry {registry}; nothing was written (--dry-run)");
                return 0;
            }

            await writer.AddAsync(manifest, contents, DateTimeOffset.UtcNow, cancel).ConfigureAwait(false);
        }
        finally
        {
            // The build in there has links, which Directory.Delete cannot remove on Windows.
            FileTree.DeleteDirectory(temporary);
        }

        reporter.Success($"pushed {info.Group}:{info.Name} {version} to the registry {registry}");
        return 0;
    }

    private async Task<int> YankAsync(YankCommand command, CancellationToken cancel)
    {
        var (registry, directory) = WritableRegistry(TazelRegistriesFile.Load(workingDirectory), command.Registry, command.Group);
        var shown = $"{command.Group}:{command.Name} {command.Version.ToNormalizedString()}";
        var changed = await new RegistryWriter(registry, directory)
            .YankAsync(command.Group, command.Name, command.Version, command.Reason, DateTimeOffset.UtcNow, cancel).ConfigureAwait(false);
        if (!changed)
        {
            reporter.Status(command.Reason is null ? $"{shown} is not yanked in the registry {registry}" : $"{shown} is yanked in the registry {registry} already");
        }
        else
        {
            reporter.Success(command.Reason is null
                ? $"{shown} can be chosen again from the registry {registry}"
                : $"yanked {shown} in the registry {registry}: who does not have it yet no longer gets it");
        }

        return 0;
    }

    // A registry behind https is such a directory on a web server, so it is written where that directory is.
    private static (string Name, string Directory) WritableRegistry(ResolvedRegistries registries, string? name, string group)
    {
        var chosen = registries.ResolveTarget(name, group);
        if (chosen.Mirrors is [{ IsFile: true } only])
        {
            return (chosen.Name, only.LocalPath);
        }

        string[] writable = [.. registries.Entries.Where(entry => entry is { Enabled: true, Mirrors: [{ IsFile: true }] }).Select(entry => entry.Name)];
        throw new ProjectException(
            $"the registry {chosen.Name} at {chosen.Address} can only be read: Tazel writes into a registry that is a directory; " +
            (writable.Length > 0
                ? $"pass --registry with {string.Join(" or ", writable)}"
                : $"add one to {TazelRegistriesFile.FileName}, with Mirror=<directory>"));
    }

    private static void RefuseCompiled(LoadedModule module, IReadOnlyList<string> files)
    {
        if (ModuleArchive.Compiled(module.Root, files) is { Count: > 0 } compiled)
        {
            throw new ProjectException(
                $"an archive holds sources, and these files are compiled; remove them, or leave them out with Exclude of moduleArchive:{Lines(compiled)}");
        }
    }

    // The commit the files are of, or null when there is none for all of them.
    private static async Task<string?> RefuseUncommittedAsync(LoadedModule module, IReadOnlyList<string> files, bool allowed, CancellationToken cancel)
    {
        if (await GitState.OfAsync(module.Root, files, cancel).ConfigureAwait(false) is not { } state)
        {
            return null;
        }

        return state.Uncommitted.Count == 0 ? state.Revision
            : allowed ? null
            : throw new ProjectException($"these files of the archive are not committed as they are; commit them, or pass --allow-dirty:{Lines(state.Uncommitted)}");
    }

    // Builds and tests the module as somebody gets it who depends on it.
    private async Task<int> VerifyArchiveAsync(string archive, string destination, ResolvedRegistries registries, OutputOptions output, CancellationToken cancel)
    {
        var unpacked = ModuleArchive.Unpack(archive, destination);
        if (registries.Entries.Any(entry => entry.IsRelative))
        {
            // An address such as ../registry counts from the module, and the copy is somewhere else. Nobody who depends on the
            // module reads this file, and the archive keeps the one of the module.
            await File.WriteAllTextAsync(Path.Combine(unpacked, TazelRegistriesFile.FileName), TazelRegistriesFile.Render(registries.Entries, destination), cancel).ConfigureAwait(false);
        }

        var copy = new Commands(reporter, unpacked);
        var flags = new BuildFlags { Mode = BuildMode.Release, Modes = [BuildMode.Release], Locked = true };
        reporter.Status("building and testing the unpacked archive in release");
        var status = await copy.RunAsync(new BuildCommand(output, ["//..."], flags), cancel).ConfigureAwait(false);
        return status != 0 ? status : await copy.RunAsync(new TestCommand(output, ["//..."], flags), cancel).ConfigureAwait(false);
    }

    private static async Task<(RegistryManifest Manifest, IReadOnlyDictionary<string, string> Files)> DescribeAsync(
        LoadedModule module, string archive, string? revision, string temporary, CancellationToken cancel)
    {
        var definition = module.Info.Definition;
        RegistryDependency[] dependencies =
        [
            .. (module.Globals.dependencies?.Items ?? []).Select(dependency => dependency.Portal).OfType<ModuleCoordinates>()
                .Select(needed => new RegistryDependency(needed.Group, needed.Name, needed.Version)),
        ];
        var entry = EntryOf(RegistryProtocolConstants.ArchiveFileRole, archive);
        var sbom = Path.Combine(temporary, Path.GetFileName(archive) + ".cdx.json");
        await File.WriteAllTextAsync(sbom, ModuleSbom.Render(module, entry, revision, dependencies, TazelVersion), cancel).ConfigureAwait(false);
        var manifest = new RegistryManifest(
            RegistryProtocolConstants.ManifestSchema, RegistryProtocolConstants.CurrentSchemaVersion, RegistryProtocolConstants.ModuleKind,
            module.Info.Group, module.Info.Name, module.Info.Version.ToNormalizedString(),
            definition.Description!, NullWhenEmpty(definition.License), definition.Authors, definition.Homepage, definition.GitRepository,
            definition.Compatibility is { } compatibility ? RangeOf(compatibility) : null,
            dependencies, [entry, EntryOf(RegistryProtocolConstants.SbomFileRole, sbom)], NullWhenEmpty(definition.LicenseFile));
        return (manifest, new Dictionary<string, string>(StringComparer.Ordinal) { [Path.GetFileName(archive)] = archive, [Path.GetFileName(sbom)] = sbom });
    }

    private static string? NullWhenEmpty(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;

    private static RegistryFileEntry EntryOf(string role, string file) => new(role, Path.GetFileName(file), new FileInfo(file).Length, Sha256Sums.Sha256(file));

    /// <summary>The versions as NuGet writes a range.</summary>
    internal static string RangeOf(TazelVersion versions) => versions.Comparison switch
    {
        VersionComparison.Exactly => $"[{versions.Lower}]",
        VersionComparison.AtLeast => $"[{versions.Lower}, )",
        VersionComparison.GreaterThan => $"({versions.Lower}, )",
        VersionComparison.AtMost => $"(, {versions.Lower}]",
        VersionComparison.LessThan => $"(, {versions.Lower})",
        _ => $"[{versions.Lower}, {versions.Upper}]",
    };

    private static string Lines(IReadOnlyList<string> items)
    {
        var text = new StringBuilder();
        foreach (var item in items.Take(MostShown))
        {
            text.Append("\n  - ").Append(item);
        }

        return items.Count > MostShown ? text.Append(null, $"\n  and {items.Count - MostShown} more").ToString() : text.ToString();
    }
}

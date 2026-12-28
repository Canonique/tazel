// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NuGet.Versioning;
using Canonique.Tazel.Archive;
using Canonique.Tazel.Portal;

namespace Canonique.Tazel.Project;

/// <summary>A module of Tazel Portal Modules a build uses, at the version the resolution chose.</summary>
/// <param name="Repository">The name its labels use: the alias, or the module's name.</param>
/// <param name="Group">Its group.</param>
/// <param name="Module">Its name.</param>
/// <param name="Version">The version chosen.</param>
internal sealed record ResolvedModule(string Repository, string Group, string Module, NuGetVersion Version)
{
    /// <summary>The registry it was resolved from, as the lock records it; null for the first one.</summary>
    public string? Registry { get; init; }

    /// <summary>The SHA-256 of its archive in the lock; empty when the lock has none.</summary>
    public string LockedSha256 { get; init; } = "";

    /// <summary>
    /// Refuses an archive that is not the one the lock has, also when it fits the sum beside it: whoever can change the one
    /// can change the other. <paramref name="where"/> says where it came from.
    /// </summary>
    public void CheckLocked(string sha256, string where)
    {
        if (LockedSha256.Length > 0 && !string.Equals(sha256, LockedSha256, StringComparison.Ordinal))
        {
            throw new ProjectException($"the archive of {Key} {Version} from {where} is not the one {Lock.Lockfile.FileName} has: its SHA-256 is " +
                $"{sha256}, and the lock says {LockedSha256}. A version never changes once it is pushed, so ask whoever pushed it before you use it");
        }
    }

    public string Key => $"{Group}:{Module}";

    public string BaseName => ModuleArchive.BaseName(Group, Module, Version.ToNormalizedString());
}

/// <summary>
/// Fetching the modules of registries that a resolution chose (<see cref="ModuleResolution"/>): from <c>vendor/</c> when they
/// are there, else from their registry, and in either case the archive the lock has.
/// </summary>
internal static class PortalDependencies
{
    /// <summary>The directory below the main module that is asked before any registry; it has the layout of one.</summary>
    public const string VendorDirectory = "vendor";

    /// <summary>The root of <paramref name="module"/>, unpacked once below the state directory.</summary>
    public static async Task<string> FetchAsync(string mainRoot, ResolvedModule module, Registries registries, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(registries);
        if (module.LockedSha256.Length > 0 && ModuleArchive.FromMarker(DestinationOf(mainRoot, module, module.LockedSha256)) is { } present)
        {
            return present;
        }

        var (manifest, path, from) = await registries.ManifestAsync(module.Group, module.Module, module.Version, module.Registry, cancel)
            .ConfigureAwait(false);
        var file = RegistryClient.ArchiveOf(manifest);
        module.CheckLocked(file.Sha256, from.Shown);
        var destination = DestinationOf(mainRoot, module, file.Sha256);
        if (ModuleArchive.FromMarker(destination) is { } unpacked)
        {
            return unpacked;
        }

        // A name of its own, since another command may fetch the same module.
        var downloads = Directory.CreateDirectory(Path.Combine(mainRoot, ModuleFiles.StateDirectory, "downloads")).FullName;
        var archive = Path.Combine(downloads, $"{Guid.NewGuid():N}{ModuleArchive.Extension}");
        try
        {
            await from.CopyAsync(path, file, archive, check: null, cancel).ConfigureAwait(false);
            if (Directory.Exists(destination))
            {
                Directory.Delete(destination, recursive: true);
            }

            var root = ModuleArchive.Unpack(archive, destination);
            ModuleArchive.WriteMarker(destination, root);
            return root;
        }
        finally
        {
            File.Delete(archive);
        }
    }

    /// <summary>
    /// Puts <paramref name="module"/> into <paramref name="vendor"/> as its registry has it: the files of its version, then its
    /// manifest, and the index last. Files that are right already stay; returns whether one was written.
    /// </summary>
    public static async Task<bool> VendorAsync(string vendor, ResolvedModule module, Registries registries, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(registries);
        var (manifest, path, from) = await registries.ManifestAsync(module.Group, module.Module, module.Version, module.Registry, cancel)
            .ConfigureAwait(false);
        module.CheckLocked(RegistryClient.ArchiveOf(manifest).Sha256, from.Shown);
        var written = false;
        foreach (var file in manifest.Files)
        {
            var destination = InVendor(vendor, RegistryClient.PathOf(path, file));
            if (!File.Exists(destination) || Sha256Sums.Sha256(destination) != file.Sha256)
            {
                await from.CopyAsync(path, file, destination, check: null, cancel).ConfigureAwait(false);
                written = true;
            }
        }

        // A version never changes, so what is read again here is the same.
        var (_, manifestPath, text) = (await from.ManifestAsync(module.Group, module.Module, module.Version, cancel).ConfigureAwait(false))!.Value;
        await File.WriteAllTextAsync(InVendor(vendor, manifestPath), text, cancel).ConfigureAwait(false);
        var (_, index) = (await from.IndexAsync(module.Group, module.Module, cancel).ConfigureAwait(false))!.Value;
        await File.WriteAllTextAsync(InVendor(vendor, RegistryClient.IndexPath(module.Group, module.Module)), index, cancel).ConfigureAwait(false);
        return written;
    }

    // Where path is in vendor/. A project from elsewhere could have a link there, or in its place, and the files would be
    // written where it leads.
    private static string InVendor(string vendor, string path)
    {
        _ = DirectoryRegistryFiles.Walk("vendor", Path.GetDirectoryName(vendor)!, $"{Path.GetFileName(vendor)}/{path}");
        return Path.Combine(vendor, path);
    }

    // Two archives with the same 16 digits at the front are quickly found, and then one could stand for the other; with 32
    // they are not, and the paths stay short enough for Windows.
    private static string DestinationOf(string mainRoot, ResolvedModule module, string sha256) =>
        Path.Combine(mainRoot, ModuleFiles.StateDirectory, "external", $"{module.BaseName}-{sha256[..32]}");
}

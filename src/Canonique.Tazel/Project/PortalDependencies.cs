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
/// Fetching the modules of Tazel Portal Modules a resolution chose (<see cref="ModuleResolution"/>): from vendor/ when
/// their archives are there, else from the portal, each checked against its <c>.sha256sums</c>.
/// </summary>
internal static class PortalDependencies
{
    /// <summary>The directory below the main module whose archives a build takes before it downloads.</summary>
    public const string VendorDirectory = "vendor";

    /// <summary>
    /// The root of <paramref name="module"/>, unpacked once below the state directory: from <c>vendor/</c> when its
    /// archive is there, or downloaded, and in either case the archive the lock has.
    /// </summary>
    public static async Task<string> FetchAsync(
        string mainRoot, ResolvedModule module, Func<PortalModulesClient>? client, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(module);
        if (module.LockedSha256.Length > 0 && ModuleArchive.FromMarker(DestinationOf(mainRoot, module, module.LockedSha256)) is { } present)
        {
            return present;
        }

        var name = module.BaseName + ModuleArchive.Extension;
        var vendored = Path.Combine(mainRoot, VendorDirectory, name);
        string archive;
        string sha;
        if (File.Exists(vendored))
        {
            var sums = vendored + ".sha256sums";
            var expected = File.Exists(sums)
                ? Sha256Sums.SumFor(await File.ReadAllTextAsync(sums, cancel).ConfigureAwait(false), name, $"vendor/{name}.sha256sums")
                : null;
            sha = Sha256Sums.Sha256(vendored);
            if (expected is null || !string.Equals(expected, sha, StringComparison.Ordinal))
            {
                throw new ProjectException($"vendor/{name} does not match its .sha256sums; run tazel vendor again");
            }

            module.CheckLocked(sha, "vendor/");
            archive = vendored;
        }
        else
        {
            if (client is null)
            {
                throw new ProjectException($"{module.Key} {module.Version} is not in vendor/ and nothing may be downloaded");
            }

            (archive, sha) = await DownloadAsync(client(), module, Path.Combine(mainRoot, ModuleFiles.StateDirectory, "downloads"), cancel)
                .ConfigureAwait(false);
        }

        var destination = DestinationOf(mainRoot, module, sha);
        if (ModuleArchive.FromMarker(destination) is { } unpacked)
        {
            return unpacked;
        }

        if (Directory.Exists(destination))
        {
            Directory.Delete(destination, recursive: true);
        }

        var root = ModuleArchive.Unpack(archive, destination);
        ModuleArchive.WriteMarker(destination, root);
        return root;
    }

    /// <summary>Downloads the archive of <paramref name="module"/> into <paramref name="directory"/> when it is the one the lock has.</summary>
    public static Task<(string Archive, string Sha256)> DownloadAsync(
        PortalModulesClient client, ResolvedModule module, string directory, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(module);
        return client.DownloadAsync(module.Group, module.Module, module.Version.ToNormalizedString(), directory,
            sha256 => module.CheckLocked(sha256, $"the registry {client.Name}"), cancel);
    }

    // Two archives with the same 16 digits at the front are quickly found, and then one could stand for the other; with 32
    // they are not, and the paths stay short enough for Windows.
    private static string DestinationOf(string mainRoot, ResolvedModule module, string sha256) =>
        Path.Combine(mainRoot, ModuleFiles.StateDirectory, "external", $"{module.BaseName}-{sha256[..32]}");
}

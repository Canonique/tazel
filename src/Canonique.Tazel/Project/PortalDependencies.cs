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
    /// archive is there, checked against its <c>.sha256sums</c>, or downloaded.
    /// </summary>
    public static async Task<string> FetchAsync(
        string mainRoot, ResolvedModule module, PortalModulesClient? client, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(module);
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

            archive = vendored;
        }
        else
        {
            if (client is null)
            {
                throw new ProjectException($"{module.Key} {module.Version} is not in vendor/ and nothing may be downloaded");
            }

            (archive, sha) = await client.DownloadAsync(module.Group, module.Module, module.Version.ToNormalizedString(),
                Path.Combine(mainRoot, ModuleFiles.StateDirectory, "downloads"), cancel).ConfigureAwait(false);
        }

        var destination = Path.Combine(mainRoot, ModuleFiles.StateDirectory, "external", $"{module.BaseName}-{sha[..16]}");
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
}

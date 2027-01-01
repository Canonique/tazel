// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Archive;
using Canonique.Tazel.Portal.RegistryProtocol;
using Canonique.Tazel.Project;
using Canonique.Tazel.Runtime;
using NuGet.Versioning;

namespace Canonique.Tazel.Portal;

/// <summary>
/// Adds versions to a registry that is a directory. The files of a version are written first and its line in
/// <c>index.json</c> last, so a push that breaks off shows nobody a version that is not whole.
/// </summary>
/// <param name="name">The name of the registry, for messages.</param>
/// <param name="root">Its directory, which has to be there.</param>
internal sealed class RegistryWriter(string name, string root)
{
    // In the registry itself, for everybody who may write there.
    private const string LockFile = ".push.lock";

    private static readonly TimeSpan LockPatience = TimeSpan.FromMinutes(1);

    /// <summary>The directory of a version below its module.</summary>
    public static string VersionDirectory(string version) => $"versions/{version}";

    /// <summary>Refuses a version that is there already, since a version that was pushed never changes.</summary>
    /// <exception cref="ProjectException">It is there, or the registry cannot be read.</exception>
    public async Task RefuseTakenAsync(string group, string module, NuGetVersion version, CancellationToken cancel) =>
        _ = await IndexWithoutAsync(group, module, version, cancel).ConfigureAwait(false);

    /// <summary>Adds the version that <paramref name="manifest"/> describes.</summary>
    /// <param name="manifest">Its manifest, whose files are <paramref name="files"/>.</param>
    /// <param name="files">Where each file of the manifest is now, by its path in the manifest.</param>
    /// <param name="pushed">When it is pushed.</param>
    /// <param name="cancel">Stops before the version is shown, and never after.</param>
    /// <exception cref="ProjectException">The version is there already, or the registry cannot be written.</exception>
    public async Task AddAsync(
        RegistryManifest manifest, IReadOnlyDictionary<string, string> files, DateTimeOffset pushed, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(files);
        try
        {
            RegistryProtocolValidation.ValidateManifest(manifest, manifest.Group, manifest.Name, manifest.Version, RegistryProtocolConstants.ModuleKind);
        }
        catch (RegistryProtocolException error)
        {
            throw new ProjectException(error.Message, error);
        }

        var package = Path.Combine(root, manifest.Group, manifest.Name);
        await WithLockAsync(package, async () =>
        {
            OwnPaths.RejectLinks(Path.Combine(package, "versions", manifest.Version, "manifest.json"), root);
            var others = await IndexWithoutAsync(manifest.Group, manifest.Name, NuGetVersion.Parse(manifest.Version), cancel).ConfigureAwait(false);
            var digest = await WriteFilesAsync(package, manifest, files, cancel).ConfigureAwait(false);
            WriteIndex(package, manifest.Group, manifest.Name, others.Append(new RegistryIndexVersion(
                manifest.Version, pushed, Yanked: false, YankedAt: null, YankReason: null, manifest.Dependencies,
                new RegistryManifestReference(VersionDirectory(manifest.Version) + "/manifest.json", digest))));
            return true;
        }, cancel).ConfigureAwait(false);
    }

    /// <summary>
    /// Marks a version so that nobody chooses it any more who does not have it already, or takes the mark away. Its files stay.
    /// </summary>
    /// <param name="group">The group of the module.</param>
    /// <param name="module">Its name.</param>
    /// <param name="version">The version.</param>
    /// <param name="reason">Why, for everybody to read, or null to take the mark away.</param>
    /// <param name="now">When it is marked.</param>
    /// <param name="cancel">Stops before the index is written.</param>
    /// <returns>Whether the version was not so already.</returns>
    /// <exception cref="ProjectException">The registry does not have the version, or cannot be written.</exception>
    public Task<bool> YankAsync(string group, string module, NuGetVersion version, string? reason, DateTimeOffset now, CancellationToken cancel)
    {
        var package = Path.Combine(root, group, module);
        return WithLockAsync(package, async () =>
        {
            var versions = await VersionsAsync(group, module, cancel).ConfigureAwait(false);
            var old = versions.FirstOrDefault(entry => NuGetVersion.Parse(entry.Version) == version) ?? throw new ProjectException(
                $"the registry {name} has no {group}:{module} {version.ToNormalizedString()}" +
                (versions.Count > 0 ? $"; it has {string.Join(", ", versions.Select(entry => entry.Version))}" : ""));
            if (reason is null ? !old.Yanked : old.Yanked && old.YankReason == reason)
            {
                return false;
            }

            var changed = old with { Yanked = reason is not null, YankedAt = reason is null ? null : now, YankReason = reason };
            WriteIndex(package, group, module, versions.Select(entry => ReferenceEquals(entry, old) ? changed : entry));
            return true;
        }, cancel);
    }

    private async Task<bool> WithLockAsync(string package, Func<Task<bool>> write, CancellationToken cancel)
    {
        try
        {
            // A drive that is not mounted is no empty registry.
            if (!Directory.Exists(root))
            {
                throw new ProjectException($"the registry {name}: there is no directory {root}");
            }

            var held = await PathLock.TakeAsync(Path.Combine(root, LockFile), LockPatience, cancel).ConfigureAwait(false);
            await using (held.ConfigureAwait(false))
            {
                // Before anything is written or removed: a link could lead out of the registry.
                OwnPaths.RejectLinks(Path.Combine(package, "index.json"), root);
                return await write().ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new ProjectException($"the registry {name} could not be written: {error.Message}", error);
        }
    }

    private static void WriteIndex(string package, string group, string module, IEnumerable<RegistryIndexVersion> versions) =>
        WriteJson(Path.Combine(package, "index.json"), new RegistryIndex(
            RegistryProtocolConstants.IndexSchema, RegistryProtocolConstants.CurrentSchemaVersion, RegistryProtocolConstants.ModuleKind,
            group, module, [.. versions.OrderBy(entry => NuGetVersion.Parse(entry.Version))]));

    private async Task<IReadOnlyList<RegistryIndexVersion>> VersionsAsync(string group, string module, CancellationToken cancel)
    {
        using var client = new RegistryClient(name, new Uri(Path.GetFullPath(root)), new DirectoryRegistryFiles(name, root));
        return await client.IndexAsync(group, module, cancel).ConfigureAwait(false) is var (index, _) ? index.Versions : [];
    }

    // The versions that are there, of which the given one must not be one.
    private async Task<IReadOnlyList<RegistryIndexVersion>> IndexWithoutAsync(string group, string module, NuGetVersion version, CancellationToken cancel)
    {
        var versions = await VersionsAsync(group, module, cancel).ConfigureAwait(false);
        return versions.Any(entry => NuGetVersion.Parse(entry.Version) == version)
            ? throw new ProjectException(
                $"the registry {name} has {group}:{module} {version.ToNormalizedString()} already, and a version that was pushed never changes; push another version")
            : versions;
    }

    // Writes the files of a version beside the others under a name of their own, and then gives them their place at once.
    private static async Task<string> WriteFilesAsync(
        string package, RegistryManifest manifest, IReadOnlyDictionary<string, string> files, CancellationToken cancel)
    {
        var place = Path.Combine(package, "versions", manifest.Version);
        var partial = Path.Combine(package, "versions", $".{Guid.NewGuid():N}.partial");
        Directory.CreateDirectory(partial);
        try
        {
            foreach (var file in manifest.Files)
            {
                var target = Path.Combine(partial, file.Path);
                var source = File.OpenRead(files[file.Path]);
                await using (source.ConfigureAwait(false))
                {
                    var written = File.Create(target);
                    await using (written.ConfigureAwait(false))
                    {
                        await source.CopyToAsync(written, cancel).ConfigureAwait(false);
                    }
                }

                // What is in the registry is what the manifest says, whatever happened on the way.
                if (Sha256Sums.Sha256(target) != file.Sha256)
                {
                    throw new IOException($"{file.Path} changed while it was copied");
                }
            }

            WriteJson(Path.Combine(partial, "manifest.json"), manifest);
            var digest = Sha256Sums.Sha256(Path.Combine(partial, "manifest.json"));
            // What a push left that broke off: the index does not name it, so nobody has seen it.
            if (Directory.Exists(place))
            {
                Directory.Delete(place, recursive: true);
            }

            Directory.Move(partial, place);
            return digest;
        }
        finally
        {
            if (Directory.Exists(partial))
            {
                Directory.Delete(partial, recursive: true);
            }
        }
    }

    private static void WriteJson<T>(string file, T value)
    {
        var partial = $"{file}.{Guid.NewGuid():N}.partial";
        File.WriteAllText(partial, JsonSerializer.Serialize(value, RegistryProtocolJson.Options) + "\n");
        File.Move(partial, file, overwrite: true);
    }
}

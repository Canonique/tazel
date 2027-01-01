// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Archive;
using Canonique.Tazel.Portal.RegistryProtocol;
using Canonique.Tazel.Project;
using NuGet.Versioning;

namespace Canonique.Tazel.Portal;

/// <summary>
/// Reads the modules of one registry, whatever holds its files (Modules.md): <c>$group/$name/index.json</c> lists the versions
/// of a module and names the manifest of each with its SHA-256, and a manifest names the files of its version with theirs.
/// So no name is put together here but that of the index.
/// </summary>
/// <param name="name">Its name in <c>tazel_registries.txt</c>.</param>
/// <param name="address">Its address, for messages.</param>
/// <param name="files">Its files.</param>
/// <param name="offline">Whether nothing may be asked over a network.</param>
/// <param name="cache">
/// The directory of its metadata cache (Resolution.md §6): an index is asked for again with <c>If-None-Match</c>, a manifest
/// never changes. A registry on this machine has none.
/// </param>
/// <param name="isVendor">Whether it is a <c>vendor/</c>, which has the whole index of a module and only the versions that were vendored.</param>
internal sealed class RegistryClient(
    string name, Uri address, IRegistryFiles files, bool offline = false, string? cache = null, bool isVendor = false) : IDisposable
{
    private readonly string? _cache = files.AreLocal ? null : cache;

    /// <summary>The registry's name.</summary>
    public string Name { get; } = name;

    /// <summary>Where the registry is.</summary>
    public Uri Address { get; } = address;

    /// <summary>What a message calls it.</summary>
    public string Shown => isVendor ? Name : $"the registry {Name}";

    /// <summary>Is told when the manifest of a version is read that the index marks as yanked.</summary>
    public Action<string, RegistryIndexVersion>? OnYanked { get; set; }

    /// <summary>The path of a module's index below a registry.</summary>
    public static string IndexPath(string group, string module) => $"{group}/{module}/index.json";

    public void Dispose() => (files as IDisposable)?.Dispose();

    /// <summary>The index of <paramref name="group"/>:<paramref name="module"/> and its text, or null when the registry has no such module.</summary>
    public async Task<(RegistryIndex Index, string Text)?> IndexAsync(string group, string module, CancellationToken cancel)
    {
        var path = Checked(() =>
        {
            RegistryProtocolValidation.ValidateGroup(group);
            RegistryProtocolValidation.ValidateName(module);
            return IndexPath(group, module);
        });
        if (await IndexBytesAsync(path, cancel).ConfigureAwait(false) is not { } bytes)
        {
            return null;
        }

        var index = Read<RegistryIndex>(bytes, path);
        Checked(() =>
        {
            RegistryProtocolValidation.ValidateIndex(index, group, module, RegistryProtocolConstants.ModuleKind);
            return true;
        }, path);
        return (index, Encoding.UTF8.GetString(bytes));
    }

    /// <summary>The manifest of <paramref name="version"/>, its path below the registry and its text; null when the registry does not have the version.</summary>
    public async Task<(RegistryManifest Manifest, string Path, string Text)?> ManifestAsync(
        string group, string module, NuGetVersion version, CancellationToken cancel)
    {
        if (await IndexAsync(group, module, cancel).ConfigureAwait(false) is not var (index, _) ||
            index.Versions.FirstOrDefault(entry => NuGetVersion.Parse(entry.Version) == version) is not { } entry)
        {
            return null;
        }

        var path = $"{group}/{module}/" + RegistryProtocolValidation.ValidateRelativePath(entry.Manifest.Path, "manifest.path");
        if (await ManifestBytesAsync(path, entry.Manifest.Sha256, cancel).ConfigureAwait(false) is not { } bytes)
        {
            return null;
        }

        if (entry.Yanked)
        {
            OnYanked?.Invoke($"{group}:{module}", entry);
        }

        var manifest = Read<RegistryManifest>(bytes, path);
        Checked(() =>
        {
            RegistryProtocolValidation.ValidateManifest(manifest, group, module, entry.Version, RegistryProtocolConstants.ModuleKind);
            return true;
        }, path);
        return (manifest, path, Encoding.UTF8.GetString(bytes));
    }

    /// <summary>The archive a manifest names.</summary>
    public static RegistryFileEntry ArchiveOf(RegistryManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.Files.Single(file => file.Role == RegistryProtocolConstants.ArchiveFileRole);
    }

    /// <summary>
    /// Writes <paramref name="file"/>, which the manifest at <paramref name="manifestPath"/> names, to
    /// <paramref name="destination"/>. It takes the place of what is there only when it is what the manifest says and
    /// <paramref name="check"/> does not refuse its SHA-256 with an exception.
    /// </summary>
    public async Task CopyAsync(string manifestPath, RegistryFileEntry file, string destination, Action<string>? check, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(file);
        var path = PathOf(manifestPath, file);
        // What the manifest says is enough to refuse it, before anything is downloaded.
        check?.Invoke(file.Sha256);
        if (offline && !files.AreLocal)
        {
            throw Offline(path);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var partial = $"{destination}.{Guid.NewGuid():N}.partial";
        try
        {
            await files.CopyAsync(path, partial, file.Size, cancel).ConfigureAwait(false);
            var sha256 = Sha256Sums.Sha256(partial);
            if (sha256 != file.Sha256 || new FileInfo(partial).Length != file.Size)
            {
                throw new ProjectException($"{files.Show(path)} has {new FileInfo(partial).Length} bytes and the SHA-256 {sha256}, " +
                    $"and its manifest says {file.Size} and {file.Sha256}");
            }

            File.Move(partial, destination, overwrite: true);
        }
        finally
        {
            File.Delete(partial);
        }
    }

    /// <summary>The path below the registry of <paramref name="file"/>, which stands beside the manifest that names it or below.</summary>
    public static string PathOf(string manifestPath, RegistryFileEntry file)
    {
        ArgumentNullException.ThrowIfNull(manifestPath);
        ArgumentNullException.ThrowIfNull(file);
        return RegistryProtocolValidation.ResolveContainedPath(manifestPath[..manifestPath.LastIndexOf('/')], file.Path, "manifest.files");
    }

    private async Task<byte[]?> IndexBytesAsync(string path, CancellationToken cancel)
    {
        if (_cache is null)
        {
            return offline && !files.AreLocal ? throw Offline(path) : (await files.ReadAsync(path, null, cancel).ConfigureAwait(false)).Bytes;
        }

        var cached = Path.Combine(_cache, path);
        if (offline)
        {
            return File.Exists(cached) ? await File.ReadAllBytesAsync(cached, cancel).ConfigureAwait(false) : throw Offline(path);
        }

        var tag = cached + ".etag";
        var known = File.Exists(cached) && File.Exists(tag) ? (await File.ReadAllTextAsync(tag, cancel).ConfigureAwait(false)).Trim() : null;
        var answer = await files.ReadAsync(path, known, cancel).ConfigureAwait(false);
        if (answer.Unchanged)
        {
            return await File.ReadAllBytesAsync(cached, cancel).ConfigureAwait(false);
        }

        if (answer.Bytes is null)
        {
            // It is gone, for a command that is offline too.
            if (File.Exists(cached))
            {
                File.Delete(tag);
                File.Delete(cached);
            }

            return null;
        }

        // Without its tag first, so that a break between the two never pairs a tag with another index.
        Directory.CreateDirectory(Path.GetDirectoryName(tag)!);
        File.Delete(tag);
        await KeepAsync(cached, answer.Bytes, cancel).ConfigureAwait(false);
        if (answer.ETag is { } etag)
        {
            await File.WriteAllTextAsync(tag, etag, cancel).ConfigureAwait(false);
        }

        return answer.Bytes;
    }

    private async Task<byte[]?> ManifestBytesAsync(string path, string sha256, CancellationToken cancel)
    {
        var cached = _cache is null ? null : Path.Combine(_cache, path);
        if (cached is not null && File.Exists(cached))
        {
            var kept = await File.ReadAllBytesAsync(cached, cancel).ConfigureAwait(false);
            if (Sha256Of(kept) == sha256)
            {
                return kept;
            }
        }

        if (offline && !files.AreLocal)
        {
            throw Offline(path);
        }

        if ((await files.ReadAsync(path, null, cancel).ConfigureAwait(false)).Bytes is not { } bytes)
        {
            return isVendor ? null : throw new ProjectException($"{Shown}: {files.Show(path)} is not there, and the index of the module names it");
        }

        if (Sha256Of(bytes) is var actual && actual != sha256)
        {
            throw new ProjectException($"{Shown}: {files.Show(path)} has the SHA-256 {actual}, and the index of the module says {sha256}");
        }

        if (cached is not null)
        {
            await KeepAsync(cached, bytes, cancel).ConfigureAwait(false);
        }

        return bytes;
    }

    private static async Task KeepAsync(string file, byte[] bytes, CancellationToken cancel)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var partial = $"{file}.{Guid.NewGuid():N}.partial";
        await File.WriteAllBytesAsync(partial, bytes, cancel).ConfigureAwait(false);
        File.Move(partial, file, overwrite: true);
    }

    private static string Sha256Of(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private T Read<T>(byte[] bytes, string path)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(bytes, RegistryProtocolJson.Options) ?? throw new ProjectException($"{files.Show(path)} is empty");
        }
        catch (JsonException error)
        {
            throw new ProjectException($"{files.Show(path)} is not what a registry of modules has there: {error.Message}", error);
        }
    }

    // The protocol's own checks as errors of the build.
    private T Checked<T>(Func<T> check, string? path = null)
    {
        try
        {
            return check();
        }
        catch (RegistryProtocolException error)
        {
            throw new ProjectException(path is null ? error.Message : $"{Shown}: {files.Show(path)}: {error.Message}", error);
        }
    }

    private ProjectException Offline(string path) => new(
        $"{files.Show(path)} is needed, it is in neither {PortalDependencies.VendorDirectory}/ nor the cache, and this command is offline");
}

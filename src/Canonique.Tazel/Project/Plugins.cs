// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Canonique.Tazel.Archive;
using Canonique.Tazel.Dsl.Module.Prelude;
using ModuleArchive = Canonique.Tazel.Archive.ModuleArchive;
using Canonique.Tazel.Packaging;
using Canonique.Tazel.PluginApi;
using Canonique.Tazel.PluginHost;

namespace Canonique.Tazel.Project;

/// <summary>
/// The plugins a MODULE.csx names, made ready for <c>tazel-plugin-host</c>. Each is a <c>.tazel.tar.xz</c> of the
/// module with <c>tazel-plugin.json</c> at its top. Tazel checks its manifest and plugin API, asks the trust policy
/// whether exactly this archive may run, unpacks it once below <c>.tazel/plugins/&lt;sha256&gt;</c> and verifies what is
/// unpacked every time it is used. Tazel never loads a plugin's assemblies: it reads them only to compile the project
/// files that use them, and the worker loads them.
/// </summary>
internal static class PluginPackages
{
    /// <summary>The name of a plugin's manifest.</summary>
    public static string ManifestFile => TazelPluginManifest.FileName;

    /// <summary>The assemblies Tazel and the worker provide, which a plugin's own copies never replace.</summary>
    public static readonly string[] SharedAssemblies = ["Canonique.Tazel.PluginApi", "Canonique.Tazel.Dsl"];

    // Beside the unpacked directory: every file of it and its SHA-256, written when it was unpacked.
    private const string FileList = ".files";

    /// <summary>The version of Canonique.Tazel.PluginApi this Tazel has.</summary>
    public static Version ApiVersion { get; } = typeof(ITazelPlugin).Assembly.GetName().Version ?? new Version(0, 1, 0);

    /// <summary>The plugins of <paramref name="module"/>, checked, trusted and unpacked, in the order MODULE.csx names them.</summary>
    public static IReadOnlyList<PreparedPlugin> Prepare(string mainRoot, LoadedModule module)
    {
        ArgumentNullException.ThrowIfNull(module);
        var place = module.Shown(ModuleFiles.ModuleFile);
        var prepared = new List<PreparedPlugin>();
        foreach (var reference in module.Globals.plugins?.Items ?? [])
        {
            if (reference.Path is null)
            {
                throw new ProjectException(
                    $"{place}: {reference.Group}.{reference.Name} is a plugin of Tazel Portal, and this Tazel fetches no " +
                    "plugins; use LocalPlugin.From with its archive");
            }

            var plugin = PrepareOne(mainRoot, module, reference, place);
            if (prepared.Any(other => other.Id == plugin.Id))
            {
                throw new ProjectException($"{place}: the plugin {plugin.Id} is named twice");
            }

            prepared.Add(plugin);
        }

        return prepared;
    }

    /// <summary>
    /// The plugin API a plugin was built against must be this Tazel's: before 1.0.0 a new MINOR may change the API, so
    /// the MAJOR and MINOR must be the same; from 1.0.0 the MAJOR, and a MINOR no newer.
    /// </summary>
    public static void CheckApi(TazelPluginManifest manifest, string shown)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (!Version.TryParse(manifest.PluginApi ?? "", out var api))
        {
            throw new ProjectException($"{shown}: '{manifest.PluginApi}' is not the version of a plugin API");
        }

        var compatible = ApiVersion.Major == 0
            ? api.Major == 0 && api.Minor == ApiVersion.Minor
            : api.Major == ApiVersion.Major && api.Minor <= ApiVersion.Minor;
        if (!compatible)
        {
            // The packages of the plugin API are named Canonique.Tazel since 0.8.0.
            var package = api < new Version(0, 8) ? "Progmasoft.Tazel.PluginApi" : "Canonique.Tazel.PluginApi";
            throw new ProjectException(
                $"{shown} was built against {package} {api.ToString(3)}, and this Tazel has Canonique.Tazel.PluginApi " +
                $"{ApiVersion.ToString(3)}; build it again with Canonique.Tazel.PluginSdk {ApiVersion.ToString(3)}");
        }
    }

    /// <summary>The manifest and SHA-256 of a plugin archive, read without running anything; for <c>tazel plugins trust</c>.</summary>
    public static (TazelPluginManifest Manifest, string Sha256) Inspect(string archive, string shown)
    {
        var sha = Archive.Sha256Sums.Sha256(archive);
        var staging = Path.Combine(Path.GetTempPath(), $"tazel-plugin-{Guid.NewGuid():N}");
        try
        {
            var directory = ModuleArchive.Unpack(archive, staging, ManifestFile);
            var manifest = ReadManifest(Path.Combine(directory, ManifestFile), shown);
            CheckApi(manifest, shown);
            return (manifest, sha);
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                Directory.Delete(staging, recursive: true);
            }
        }
    }

    private static PreparedPlugin PrepareOne(string mainRoot, LoadedModule module, PluginReference reference, string place)
    {
        var path = reference.Path!;
        if (path.Length == 0 || Path.IsPathRooted(path) || !path.EndsWith(ModuleArchive.Extension, StringComparison.Ordinal))
        {
            throw new ProjectException($"{place}: '{path}' is not a {ModuleArchive.Extension} of this module");
        }

        var archive = Path.Combine(module.Root, path);
        var full = Path.GetFullPath(archive);
        if (!full.StartsWith(Path.GetFullPath(module.Root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            !File.Exists(archive) || new FileInfo(archive).LinkTarget is not null)
        {
            throw new ProjectException($"{place}: the plugin '{path}' is not a file of this module");
        }

        var sha = Archive.Sha256Sums.Sha256(archive);
        var (directory, files) = Unpacked(mainRoot, archive, sha);
        var manifest = ReadManifest(Path.Combine(directory, ManifestFile), path);
        CheckApi(manifest, path);
        if (!files.Any(file => file.Path == manifest.EntryAssembly))
        {
            throw new ProjectException($"{path}: its manifest names the entry assembly {manifest.EntryAssembly}, which it does not hold");
        }

        PluginCapabilities capabilities;
        try
        {
            capabilities = PluginTrust.Check(manifest, sha, module.Shown(path));
        }
        catch (PluginTrustException error)
        {
            throw new ProjectException($"{place}: {error.Message}", error);
        }

        return new PreparedPlugin(manifest, module.Shown(path), sha, directory, files, capabilities);
    }

    /// <summary>
    /// The unpacked directory of the archive whose SHA-256 is <paramref name="sha"/>, and its files: unpacked once, and
    /// verified against the list of files written then each time; a directory that does not match is unpacked again.
    /// </summary>
    private static (string Directory, IReadOnlyList<PluginFile> Files) Unpacked(string mainRoot, string archive, string sha)
    {
        var destination = Path.Combine(mainRoot, ModuleFiles.StateDirectory, "plugins", sha);
        if (Directory.Exists(destination))
        {
            try
            {
                if (ModuleArchive.FromMarker(destination) is { } kept && File.Exists(Path.Combine(destination, FileList)))
                {
                    var files = Hashed(kept);
                    if (Render(files) == File.ReadAllText(Path.Combine(destination, FileList)))
                    {
                        return (kept, files);
                    }
                }
            }
            catch (ProjectException)
            {
                // A damaged marker: unpacked again below.
            }

            Directory.Delete(destination, recursive: true);
        }

        var directory = ModuleArchive.Unpack(archive, destination, ManifestFile);
        var unpacked = Hashed(directory);
        File.WriteAllText(Path.Combine(destination, FileList), Render(unpacked));
        ModuleArchive.WriteMarker(destination, directory);
        return (directory, unpacked);
    }

    /// <summary>Every regular file below <paramref name="directory"/> and its SHA-256; a link makes the directory damaged.</summary>
    private static List<PluginFile> Hashed(string directory)
    {
        var files = new List<PluginFile>();
        foreach (var file in Directory.EnumerateFileSystemEntries(directory, "*", new EnumerationOptions
                 {
                     RecurseSubdirectories = true, AttributesToSkip = FileAttributes.None, ReturnSpecialDirectories = false,
                 }).Order(StringComparer.Ordinal))
        {
            var info = new FileInfo(file);
            if (info.LinkTarget is not null)
            {
                throw new ProjectException($"{directory} holds the link {file}; remove it and run the command again");
            }

            if (info.Exists)
            {
                files.Add(new PluginFile(Path.GetRelativePath(directory, file).Replace(Path.DirectorySeparatorChar, '/'), Archive.Sha256Sums.Sha256(file)));
            }
        }

        return files;
    }

    private static string Render(IReadOnlyList<PluginFile> files)
    {
        var text = new StringBuilder();
        foreach (var file in files)
        {
            text.Append(file.Sha256).Append("  ").Append(file.Path).Append('\n');
        }

        return text.ToString();
    }

    private static TazelPluginManifest ReadManifest(string file, string shown)
    {
        try
        {
            return TazelPluginManifest.Read(File.ReadAllText(file), shown);
        }
        catch (TazelPackageException error)
        {
            throw new ProjectException(error.Message, error);
        }
    }
}

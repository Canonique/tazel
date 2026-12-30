// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Canonique.Tazel.Archive;
using Canonique.Tazel.Portal.RegistryProtocol;

namespace Canonique.Tazel.Tests;

/// <summary>Writes modules into a directory as a registry has them.</summary>
internal static class RegistryLayout
{
    /// <summary>The archive of a version below <paramref name="registry"/>.</summary>
    public static string ArchivePath(string registry, string group, string module, string version) =>
        Path.Combine(registry, group, module, "versions", version, ModuleArchive.BaseName(group, module, version) + ModuleArchive.Extension);

    private static string IndexPath(string registry, string group, string module) => Path.Combine(registry, group, module, "index.json");

    /// <summary>Adds a version with a library of <paramref name="build"/>, or puts another in its place.</summary>
    public static void Push(
        string registry, string group, string module, string version, string build, params (string Group, string Module, string Version)[] dependencies)
    {
        var source = Directory.CreateTempSubdirectory("tazel-pushed-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(source, "MODULE.csx"), $$"""
                using Canonique.Tazel.Dsl.Module.Prelude;
                module = Module.Define(new() { Group = "{{group}}", Name = "{{module}}", Version = "{{version}}" });
                """);
            File.WriteAllText(Path.Combine(source, "BUILD.csx"), build);
            var archive = ArchivePath(registry, group, module, version);
            ModuleArchive.Write(source, ModuleArchive.BaseName(group, module, version), archive, ["BUILD.csx", "MODULE.csx"]);
            Describe(registry, group, module, version, archive, dependencies);
        }
        finally
        {
            Directory.Delete(source, recursive: true);
        }
    }

    /// <summary>Writes the manifest of a version whose <paramref name="archive"/> is in its place, and names it in the index.</summary>
    public static void Describe(
        string registry, string group, string module, string version, string archive, params (string Group, string Module, string Version)[] dependencies)
    {
        RegistryDependency[] needs = [.. dependencies.Select(entry => new RegistryDependency(entry.Group, entry.Module, entry.Version))];
        var directory = Path.GetDirectoryName(archive)!;
        var manifest = Path.Combine(directory, "manifest.json");
        File.WriteAllText(manifest, JsonSerializer.Serialize(
            new RegistryManifest(null, 1, RegistryProtocolConstants.ModuleKind, group, module, version, "A module.", "MIT", ["Jane Doe"], null, null, null, needs,
                [new RegistryFileEntry("archive", Path.GetFileName(archive), new FileInfo(archive).Length, Sha256Sums.Sha256(archive))]),
            RegistryProtocolJson.Options));

        var index = IndexPath(registry, group, module);
        List<RegistryIndexVersion> versions = File.Exists(index)
            ? [.. JsonSerializer.Deserialize<RegistryIndex>(File.ReadAllText(index), RegistryProtocolJson.Options)!.Versions.Where(entry => entry.Version != version)]
            : [];
        versions.Add(new RegistryIndexVersion(version, DateTimeOffset.UnixEpoch, false, null, null, needs,
            new RegistryManifestReference($"versions/{version}/manifest.json", Sha256Sums.Sha256(manifest))));
        File.WriteAllText(index, JsonSerializer.Serialize(new RegistryIndex(null, 1, RegistryProtocolConstants.ModuleKind, group, module, versions), RegistryProtocolJson.Options));
    }
}

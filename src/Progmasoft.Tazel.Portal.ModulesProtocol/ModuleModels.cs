// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Progmasoft.Tazel.Portal.ModulesProtocol;

/// <summary>Well-known addresses, schema identifiers, roles, and limits of Tazel Portal Modules.</summary>
public static class ModuleProtocolConstants
{
    /// <summary>The default repository address of Tazel Portal Modules.</summary>
    public static Uri DefaultRepositoryAddress { get; } = new("https://modules.tazel.net");

    /// <summary>The default authenticated API address of Tazel Portal.</summary>
    public static Uri DefaultApiAddress { get; } = new("https://tazel.canoniqueapis.com");

    /// <summary>The JSON Schema identifier for a module's <c>index.json</c>.</summary>
    public static string IndexSchema => "https://schemastore.progmasoft.com/tazel-module-index.json";

    /// <summary>The JSON Schema identifier for a module version's <c>manifest.json</c>.</summary>
    public static string ManifestSchema => "https://schemastore.progmasoft.com/tazel-module-manifest.json";

    /// <summary>The current schema version of module indexes and manifests.</summary>
    public static int CurrentSchemaVersion => 1;

    /// <summary>Maximum allowed compressed archive size on Tazel Portal Modules (30 MiB).</summary>
    public static long MaxArchiveSizeBytes => 30L * 1024 * 1024;

    /// <summary>The manifest file role identifying the module source archive.</summary>
    public static string ArchiveFileRole => "archive";

    /// <summary>The manifest file role identifying the CycloneDX SBOM.</summary>
    public static string SbomFileRole => "sbom";

    /// <summary>The required file extension for a module archive.</summary>
    public static string ArchiveExtension => ".tazel.tar.xz";
}

/// <summary>A module dependency declared by a module version.</summary>
/// <param name="Group">The dependency's reverse-DNS group, such as <c>com.example</c>.</param>
/// <param name="Name">The dependency's module name.</param>
/// <param name="Version">A NuGet version, range, or floating version.</param>
public sealed record ModuleDependency(
    [property: JsonPropertyName("group")] string Group,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("version")] string Version);

/// <summary>A pointer from a module's <c>index.json</c> to one version's <c>manifest.json</c>.</summary>
/// <param name="Path">Relative path below <c>&lt;group&gt;/&lt;name&gt;/</c>, such as <c>versions/0.1.0/manifest.json</c>.</param>
/// <param name="Sha256">Expected 64-character lowercase hexadecimal SHA-256 of the manifest JSON bytes.</param>
public sealed record ModuleManifestReference(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("sha256")] string Sha256);

/// <summary>One published version entry inside a module's <c>index.json</c>.</summary>
/// <param name="Version">The normalized NuGet version.</param>
/// <param name="Pushed">When the version was published, in UTC.</param>
/// <param name="Yanked">Whether the version is yanked from new resolution.</param>
/// <param name="YankedAt">When the version was yanked, if yanked.</param>
/// <param name="YankReason">Public explanation for yanking the version, if yanked.</param>
/// <param name="Dependencies">The module dependencies declared by this version.</param>
/// <param name="Manifest">Reference to this version's manifest file and its SHA-256.</param>
public sealed record ModuleIndexVersion(
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("pushed")] DateTimeOffset Pushed,
    [property: JsonPropertyName("yanked")] bool Yanked,
    [property: JsonPropertyName("yankedAt")] DateTimeOffset? YankedAt,
    [property: JsonPropertyName("yankReason")] string? YankReason,
    [property: JsonPropertyName("dependencies")] IReadOnlyList<ModuleDependency> Dependencies,
    [property: JsonPropertyName("manifest")] ModuleManifestReference Manifest);

/// <summary>A module's <c>index.json</c>, served at <c>&lt;repository&gt;/&lt;group&gt;/&lt;name&gt;/index.json</c>.</summary>
/// <param name="Schema">Optional JSON Schema URI (<see cref="ModuleProtocolConstants.IndexSchema"/>).</param>
/// <param name="SchemaVersion">Schema version number (<see cref="ModuleProtocolConstants.CurrentSchemaVersion"/>).</param>
/// <param name="Group">The module's reverse-DNS group.</param>
/// <param name="Name">The module's name.</param>
/// <param name="Versions">Published versions of this module.</param>
public sealed record ModuleIndex(
    [property: JsonPropertyName("$schema")] string? Schema,
    [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
    [property: JsonPropertyName("group")] string Group,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("versions")] IReadOnlyList<ModuleIndexVersion> Versions);

/// <summary>One downloadable file listed in a module version's <c>manifest.json</c>.</summary>
/// <param name="Role">File role: <c>archive</c> or <c>sbom</c>.</param>
/// <param name="Path">Relative path inside the manifest's directory or below it.</param>
/// <param name="Size">Exact byte length of the file.</param>
/// <param name="Sha256">64-character lowercase hexadecimal SHA-256 of the file.</param>
public sealed record ModuleFileEntry(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("sha256")] string Sha256);

/// <summary>A module version's <c>manifest.json</c>.</summary>
/// <param name="Schema">Optional JSON Schema URI (<see cref="ModuleProtocolConstants.ManifestSchema"/>).</param>
/// <param name="SchemaVersion">Schema version number (<see cref="ModuleProtocolConstants.CurrentSchemaVersion"/>).</param>
/// <param name="Group">The module's reverse-DNS group.</param>
/// <param name="Name">The module's name.</param>
/// <param name="Version">The normalized NuGet version.</param>
/// <param name="Description">Short human-readable description of the module.</param>
/// <param name="License">SPDX license expression validated against the SPDX License List.</param>
/// <param name="Authors">One or more module authors.</param>
/// <param name="Homepage">Optional HTTPS homepage URL.</param>
/// <param name="GitRepository">Optional HTTPS Git repository URL without embedded credentials.</param>
/// <param name="Tazel">Optional NuGet version range of compatible Tazel versions.</param>
/// <param name="Dependencies">The module dependencies declared by this version.</param>
/// <param name="Files">Files belonging to this version (exactly one <c>archive</c>, at most one <c>sbom</c>).</param>
public sealed record ModuleManifest(
    [property: JsonPropertyName("$schema")] string? Schema,
    [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
    [property: JsonPropertyName("group")] string Group,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("license")] string License,
    [property: JsonPropertyName("authors")] IReadOnlyList<string> Authors,
    [property: JsonPropertyName("homepage")] string? Homepage,
    [property: JsonPropertyName("gitRepository")] string? GitRepository,
    [property: JsonPropertyName("tazel")] string? Tazel,
    [property: JsonPropertyName("dependencies")] IReadOnlyList<ModuleDependency> Dependencies,
    [property: JsonPropertyName("files")] IReadOnlyList<ModuleFileEntry> Files);

/// <summary>Result of fetching a module's <c>index.json</c>, supporting ETag revalidation.</summary>
/// <param name="Index">The parsed index, or <see langword="null"/> when <paramref name="NotModified"/> is true.</param>
/// <param name="RawJson">The raw UTF-8 JSON text, or <see langword="null"/> when <paramref name="NotModified"/> is true.</param>
/// <param name="Sha256">Lowercase hex SHA-256 of <paramref name="RawJson"/>, or <see langword="null"/> when not modified.</param>
/// <param name="ETag">The ETag header returned by the server, if any.</param>
/// <param name="NotModified">True when the server returned <c>304 Not Modified</c>.</param>
public sealed record ModuleIndexFetchResult(
    ModuleIndex? Index,
    string? RawJson,
    string? Sha256,
    string? ETag,
    bool NotModified);

/// <summary>Result of fetching and hash-verifying a module version's <c>manifest.json</c>.</summary>
/// <param name="Manifest">The validated manifest.</param>
/// <param name="RawJson">The raw UTF-8 JSON text whose SHA-256 matched the index reference.</param>
/// <param name="Sha256">The verified 64-character lowercase hex SHA-256.</param>
public sealed record ModuleManifestFetchResult(
    ModuleManifest Manifest,
    string RawJson,
    string Sha256);

/// <summary>Result of downloading and hash-verifying a module archive.</summary>
/// <param name="FilePath">Local path to the verified archive file.</param>
/// <param name="Sha256">Verified 64-character lowercase hex SHA-256.</param>
/// <param name="Size">Verified byte length.</param>
public sealed record ModuleDownloadResult(
    string FilePath,
    string Sha256,
    long Size);

/// <summary>Body of <c>POST /v1/portal/modules/yank</c>: the version to yank and why.</summary>
/// <param name="Group">The module's group.</param>
/// <param name="Name">The module's name.</param>
/// <param name="Version">The version to yank.</param>
/// <param name="Reason">Required public reason explaining why the version is being yanked.</param>
public sealed record ModuleYankRequest(
    [property: JsonPropertyName("group")] string Group,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("reason")] string Reason);

/// <summary>Body of <c>POST /v1/portal/modules/unyank</c>: the version whose yank is reversed.</summary>
/// <param name="Group">The module's group.</param>
/// <param name="Name">The module's name.</param>
/// <param name="Version">The version to restore.</param>
public sealed record ModuleUnyankRequest(
    [property: JsonPropertyName("group")] string Group,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("version")] string Version);

/// <summary>Response from the read-only namespace authorization check before pushing.</summary>
/// <param name="Group">The namespace group that was checked.</param>
/// <param name="Allowed">Whether the authenticated token may push to this group.</param>
/// <param name="Reason">Optional explanation when <paramref name="Allowed"/> is false.</param>
public sealed record ModuleNamespaceStatus(
    [property: JsonPropertyName("group")] string Group,
    [property: JsonPropertyName("allowed")] bool Allowed,
    [property: JsonPropertyName("reason")] string? Reason);

/// <summary>Shared JSON serialization options for <c>Progmasoft.Tazel.Portal.ModulesProtocol</c>.</summary>
public static class ModuleProtocolJson
{
    /// <summary>Default <see cref="JsonSerializerOptions"/> matching Tazel Portal Modules JSON contracts.</summary>
    public static JsonSerializerOptions Options { get; } = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = false,
        WriteIndented = false,
    };
}

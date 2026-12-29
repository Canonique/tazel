// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Canonique.Tazel.Portal.RegistryProtocol;

/// <summary>Well-known addresses, schema identifiers, kinds, roles, and limits of Tazel Portal Registry.</summary>
public static class RegistryProtocolConstants
{
    /// <summary>The default repository address of Tazel Portal Registry.</summary>
    public static Uri DefaultRepositoryAddress { get; } = new("https://registry.tazel.net");

    /// <summary>The default authenticated API address of Tazel Portal.</summary>
    public static Uri DefaultApiAddress { get; } = new("https://tazel.canoniqueapis.com");

    /// <summary>The JSON Schema identifier for a package's <c>index.json</c>.</summary>
    public static string IndexSchema => "https://schemas.canonique.co/tazel-registry-index.json";

    /// <summary>The JSON Schema identifier for a version's <c>manifest.json</c>.</summary>
    public static string ManifestSchema => "https://schemas.canonique.co/tazel-registry-manifest.json";

    /// <summary>The package kind value for a Tazel source module.</summary>
    public static string ModuleKind => "module";

    /// <summary>The package kind value for a Tazel plugin.</summary>
    public static string PluginKind => "plugin";

    /// <summary>The current schema version of registry indexes and manifests.</summary>
    public static int CurrentSchemaVersion => 1;

    /// <summary>Maximum allowed compressed archive size on Tazel Portal Registry (30 MiB).</summary>
    public static long MaxArchiveSizeBytes => 30L * 1024 * 1024;

    /// <summary>Maximum allowed CycloneDX SBOM size on Tazel Portal Registry (16 MiB).</summary>
    public static long MaxSbomSizeBytes => 16L * 1024 * 1024;

    /// <summary>The manifest file role identifying the package archive.</summary>
    public static string ArchiveFileRole => "archive";

    /// <summary>The manifest file role identifying the CycloneDX SBOM.</summary>
    public static string SbomFileRole => "sbom";

    /// <summary>The required file extension for a module or plugin archive.</summary>
    public static string ArchiveExtension => ".tazel.tar.xz";
}

/// <summary>A dependency declared by a published module or plugin version.</summary>
/// <param name="Group">The dependency's reverse-DNS group, such as <c>com.example</c>.</param>
/// <param name="Name">The dependency's package name.</param>
/// <param name="Version">A NuGet version, range, or floating version.</param>
public sealed record RegistryDependency(
    [property: JsonPropertyName("group")] string Group,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("version")] string Version);

/// <summary>A pointer from a package's <c>index.json</c> to one version's <c>manifest.json</c>.</summary>
/// <param name="Path">Relative path below <c>&lt;group&gt;/&lt;name&gt;/</c>, such as <c>versions/0.1.0/manifest.json</c>.</param>
/// <param name="Sha256">Expected 64-character lowercase hexadecimal SHA-256 of the manifest JSON bytes.</param>
public sealed record RegistryManifestReference(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("sha256")] string Sha256);

/// <summary>One published version entry inside a package's <c>index.json</c>.</summary>
/// <param name="Version">The normalized NuGet version.</param>
/// <param name="Pushed">When the version was published, in UTC.</param>
/// <param name="Yanked">Whether the version is yanked from new resolution.</param>
/// <param name="YankedAt">When the version was yanked, if yanked.</param>
/// <param name="YankReason">Public explanation for yanking the version, if yanked.</param>
/// <param name="Dependencies">The dependencies declared by this version.</param>
/// <param name="Manifest">Reference to this version's manifest file and its SHA-256.</param>
public sealed record RegistryIndexVersion(
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("pushed")] DateTimeOffset Pushed,
    [property: JsonPropertyName("yanked")] bool Yanked,
    [property: JsonPropertyName("yankedAt")] DateTimeOffset? YankedAt,
    [property: JsonPropertyName("yankReason")] string? YankReason,
    [property: JsonPropertyName("dependencies")] IReadOnlyList<RegistryDependency> Dependencies,
    [property: JsonPropertyName("manifest")] RegistryManifestReference Manifest);

/// <summary>A package's <c>index.json</c>, served at <c>&lt;repository&gt;/&lt;group&gt;/&lt;name&gt;/index.json</c>.</summary>
/// <param name="Schema">Optional JSON Schema URI (<see cref="RegistryProtocolConstants.IndexSchema"/>).</param>
/// <param name="SchemaVersion">Schema version number (<see cref="RegistryProtocolConstants.CurrentSchemaVersion"/>).</param>
/// <param name="Kind">Package kind: <c>module</c> or <c>plugin</c>.</param>
/// <param name="Group">The package's reverse-DNS group.</param>
/// <param name="Name">The package's name.</param>
/// <param name="Versions">Published versions of this package.</param>
public sealed record RegistryIndex(
    [property: JsonPropertyName("$schema")] string? Schema,
    [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("group")] string Group,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("versions")] IReadOnlyList<RegistryIndexVersion> Versions);

/// <summary>One downloadable file listed in a version's <c>manifest.json</c>.</summary>
/// <param name="Role">File role: <c>archive</c> or <c>sbom</c>.</param>
/// <param name="Path">Relative path inside the manifest's directory or below it.</param>
/// <param name="Size">Exact byte length of the file.</param>
/// <param name="Sha256">64-character lowercase hexadecimal SHA-256 of the file.</param>
public sealed record RegistryFileEntry(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("sha256")] string Sha256);

/// <summary>A published module or plugin version's <c>manifest.json</c>.</summary>
/// <param name="Schema">Optional JSON Schema URI (<see cref="RegistryProtocolConstants.ManifestSchema"/>).</param>
/// <param name="SchemaVersion">Schema version number (<see cref="RegistryProtocolConstants.CurrentSchemaVersion"/>).</param>
/// <param name="Kind">Package kind: <c>module</c> or <c>plugin</c>.</param>
/// <param name="Group">The package's reverse-DNS group.</param>
/// <param name="Name">The package's name.</param>
/// <param name="Version">The normalized NuGet version.</param>
/// <param name="Description">Short human-readable description of the package.</param>
/// <param name="License">Optional SPDX license expression (recommended for SPDX License List licenses).</param>
/// <param name="Authors">One or more package authors.</param>
/// <param name="Homepage">Optional HTTPS homepage URL.</param>
/// <param name="GitRepository">Optional HTTPS Git repository URL without embedded credentials.</param>
/// <param name="Tazel">Optional NuGet version range of compatible Tazel versions.</param>
/// <param name="Dependencies">The dependencies declared by this version.</param>
/// <param name="Files">Files belonging to this version (exactly one <c>archive</c>, at most one <c>sbom</c>).</param>
/// <param name="LicenseFile">Optional relative path to a license file inside the archive (recommended for non-SPDX licenses).</param>
/// <param name="PluginApi">Required for <c>plugin</c> manifests: NuGet version range of compatible <c>Canonique.Tazel.PluginApi</c> versions.</param>
/// <param name="RunsPrograms">Plugin-only flag indicating whether the plugin requests permission to start external programs.</param>
public sealed record RegistryManifest(
    [property: JsonPropertyName("$schema")] string? Schema,
    [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("group")] string Group,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("license")] string? License,
    [property: JsonPropertyName("authors")] IReadOnlyList<string> Authors,
    [property: JsonPropertyName("homepage")] string? Homepage,
    [property: JsonPropertyName("gitRepository")] string? GitRepository,
    [property: JsonPropertyName("tazel")] string? Tazel,
    [property: JsonPropertyName("dependencies")] IReadOnlyList<RegistryDependency> Dependencies,
    [property: JsonPropertyName("files")] IReadOnlyList<RegistryFileEntry> Files,
    [property: JsonPropertyName("licenseFile")] string? LicenseFile = null,
    [property: JsonPropertyName("pluginApi")] string? PluginApi = null,
    [property: JsonPropertyName("runsPrograms")] bool? RunsPrograms = null);

/// <summary>Result of fetching a package's <c>index.json</c>, supporting ETag revalidation.</summary>
/// <param name="Index">The parsed index, or <see langword="null"/> when <paramref name="NotModified"/> is true.</param>
/// <param name="RawJson">The raw UTF-8 JSON text, or <see langword="null"/> when <paramref name="NotModified"/> is true.</param>
/// <param name="Sha256">Lowercase hex SHA-256 of <paramref name="RawJson"/>, or <see langword="null"/> when not modified.</param>
/// <param name="ETag">The ETag header returned by the server, if any.</param>
/// <param name="NotModified">True when the server returned <c>304 Not Modified</c>.</param>
public sealed record RegistryIndexFetchResult(
    RegistryIndex? Index,
    string? RawJson,
    string? Sha256,
    string? ETag,
    bool NotModified);

/// <summary>Result of fetching and hash-verifying a version's <c>manifest.json</c>.</summary>
/// <param name="Manifest">The validated manifest.</param>
/// <param name="RawJson">The raw UTF-8 JSON text whose SHA-256 matched the index reference.</param>
/// <param name="Sha256">The verified 64-character lowercase hex SHA-256.</param>
public sealed record RegistryManifestFetchResult(
    RegistryManifest Manifest,
    string RawJson,
    string Sha256);

/// <summary>Result of downloading and hash-verifying a package archive.</summary>
/// <param name="FilePath">Local path to the verified archive file.</param>
/// <param name="Sha256">Verified 64-character lowercase hex SHA-256.</param>
/// <param name="Size">Verified byte length.</param>
public sealed record RegistryDownloadResult(
    string FilePath,
    string Sha256,
    long Size);

/// <summary>Body of <c>POST /v1/portal/registry/yank</c>: the package version to yank and why.</summary>
/// <param name="Kind">Package kind (<c>module</c> or <c>plugin</c>).</param>
/// <param name="Group">The package's group.</param>
/// <param name="Name">The package's name.</param>
/// <param name="Version">The version to yank.</param>
/// <param name="Reason">Required public reason explaining why the version is being yanked.</param>
public sealed record RegistryYankRequest(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("group")] string Group,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("reason")] string Reason);

/// <summary>Body of <c>POST /v1/portal/registry/unyank</c>: the package version whose yank is reversed.</summary>
/// <param name="Kind">Package kind (<c>module</c> or <c>plugin</c>).</param>
/// <param name="Group">The package's group.</param>
/// <param name="Name">The package's name.</param>
/// <param name="Version">The version to restore.</param>
public sealed record RegistryUnyankRequest(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("group")] string Group,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("version")] string Version);

/// <summary>Response from the read-only namespace authorization check before pushing.</summary>
/// <param name="Group">The namespace group that was checked.</param>
/// <param name="Authorized">Whether the authenticated PAT may push to this group.</param>
/// <param name="Owner">Optional public owner display label.</param>
/// <param name="Reason">Optional explanation when <paramref name="Authorized"/> is false.</param>
public sealed record RegistryNamespaceStatus(
    [property: JsonPropertyName("group")] string Group,
    [property: JsonPropertyName("authorized")] bool Authorized,
    [property: JsonPropertyName("owner")] string? Owner,
    [property: JsonPropertyName("reason")] string? Reason);

/// <summary>Source-generated JSON serialization options for Tazel Portal Registry protocol contracts.</summary>
public static class RegistryProtocolJson
{
    /// <summary>Trim-safe, reflection-free JSON serializer options using source generation.</summary>
    public static JsonSerializerOptions Options => RegistryProtocolJsonContext.Default.Options;
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true)]
[JsonSerializable(typeof(RegistryIndex))]
[JsonSerializable(typeof(RegistryManifest))]
[JsonSerializable(typeof(RegistryYankRequest))]
[JsonSerializable(typeof(RegistryUnyankRequest))]
[JsonSerializable(typeof(RegistryNamespaceStatus))]
internal sealed partial class RegistryProtocolJsonContext : JsonSerializerContext
{
}

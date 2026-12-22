// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Progmasoft.Tazel.Portal.PluginsProtocol;

/// <summary>Well-known addresses, schema identifiers, roles, and limits of Tazel Portal Plugins.</summary>
public static class PluginProtocolConstants
{
    /// <summary>The default repository address of Tazel Portal Plugins.</summary>
    public static Uri DefaultRepositoryAddress { get; } = new("https://plugins.tazel.net");

    /// <summary>The default authenticated API address of Tazel Portal.</summary>
    public static Uri DefaultApiAddress { get; } = new("https://tazel.canoniqueapis.com");

    /// <summary>The JSON Schema identifier for a plugin's <c>index.json</c>.</summary>
    public static string IndexSchema => "https://schemastore.progmasoft.com/tazel-plugin-index.json";

    /// <summary>The JSON Schema identifier for a plugin version's <c>manifest.json</c>.</summary>
    public static string ManifestSchema => "https://schemastore.progmasoft.com/tazel-plugin-manifest.json";

    /// <summary>The current schema version of plugin indexes and manifests.</summary>
    public static int CurrentSchemaVersion => 1;

    /// <summary>Maximum allowed compressed archive size on Tazel Portal Plugins (30 MiB).</summary>
    public static long MaxArchiveSizeBytes => 30L * 1024 * 1024;

    /// <summary>The manifest file role identifying the plugin archive.</summary>
    public static string ArchiveFileRole => "archive";

    /// <summary>The manifest file role identifying the CycloneDX SBOM.</summary>
    public static string SbomFileRole => "sbom";

    /// <summary>The required file extension for a plugin archive.</summary>
    public static string ArchiveExtension => ".tazel.tar.xz";
}

/// <summary>A plugin dependency declared by a plugin version.</summary>
/// <param name="Group">The dependency's reverse-DNS group, such as <c>com.example.plugins</c>.</param>
/// <param name="Name">The dependency's plugin name.</param>
/// <param name="Version">A NuGet version, range, or floating version.</param>
public sealed record PluginDependency(
    [property: JsonPropertyName("group")] string Group,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("version")] string Version);

/// <summary>A pointer from a plugin's <c>index.json</c> to one version's <c>manifest.json</c>.</summary>
/// <param name="Path">Relative path below <c>&lt;group&gt;/&lt;name&gt;/</c>, such as <c>versions/0.1.0/manifest.json</c>.</param>
/// <param name="Sha256">Expected 64-character lowercase hexadecimal SHA-256 of the manifest JSON bytes.</param>
public sealed record PluginManifestReference(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("sha256")] string Sha256);

/// <summary>One published version entry inside a plugin's <c>index.json</c>.</summary>
/// <param name="Version">The normalized NuGet version.</param>
/// <param name="Pushed">When the version was published, in UTC.</param>
/// <param name="Yanked">Whether the version is yanked from new resolution.</param>
/// <param name="YankedAt">When the version was yanked, if yanked.</param>
/// <param name="YankReason">Public explanation for yanking the version, if yanked.</param>
/// <param name="Dependencies">The plugin dependencies declared by this version.</param>
/// <param name="Manifest">Reference to this version's manifest file and its SHA-256.</param>
public sealed record PluginIndexVersion(
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("pushed")] DateTimeOffset Pushed,
    [property: JsonPropertyName("yanked")] bool Yanked,
    [property: JsonPropertyName("yankedAt")] DateTimeOffset? YankedAt,
    [property: JsonPropertyName("yankReason")] string? YankReason,
    [property: JsonPropertyName("dependencies")] IReadOnlyList<PluginDependency> Dependencies,
    [property: JsonPropertyName("manifest")] PluginManifestReference Manifest);

/// <summary>A plugin's <c>index.json</c>, served at <c>&lt;repository&gt;/&lt;group&gt;/&lt;name&gt;/index.json</c>.</summary>
/// <param name="Schema">Optional JSON Schema URI (<see cref="PluginProtocolConstants.IndexSchema"/>).</param>
/// <param name="SchemaVersion">Schema version number (<see cref="PluginProtocolConstants.CurrentSchemaVersion"/>).</param>
/// <param name="Group">The plugin's reverse-DNS group.</param>
/// <param name="Name">The plugin's name.</param>
/// <param name="Versions">Published versions of this plugin.</param>
public sealed record PluginIndex(
    [property: JsonPropertyName("$schema")] string? Schema,
    [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
    [property: JsonPropertyName("group")] string Group,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("versions")] IReadOnlyList<PluginIndexVersion> Versions);

/// <summary>One downloadable file listed in a plugin version's <c>manifest.json</c>.</summary>
/// <param name="Role">File role: <c>archive</c> or <c>sbom</c>.</param>
/// <param name="Path">Relative path inside the manifest's directory or below it.</param>
/// <param name="Size">Exact byte length of the file.</param>
/// <param name="Sha256">64-character lowercase hexadecimal SHA-256 of the file.</param>
public sealed record PluginFileEntry(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("sha256")] string Sha256);

/// <summary>A plugin version's <c>manifest.json</c>.</summary>
/// <param name="Schema">Optional JSON Schema URI (<see cref="PluginProtocolConstants.ManifestSchema"/>).</param>
/// <param name="SchemaVersion">Schema version number (<see cref="PluginProtocolConstants.CurrentSchemaVersion"/>).</param>
/// <param name="Group">The plugin's reverse-DNS group.</param>
/// <param name="Name">The plugin's name.</param>
/// <param name="Version">The normalized NuGet version.</param>
/// <param name="Description">Short human-readable description of the plugin.</param>
/// <param name="License">SPDX license expression validated against the SPDX License List.</param>
/// <param name="Authors">One or more plugin authors.</param>
/// <param name="Homepage">Optional HTTPS homepage URL.</param>
/// <param name="GitRepository">Optional HTTPS Git repository URL without embedded credentials.</param>
/// <param name="Tazel">Optional NuGet version range of compatible Tazel versions.</param>
/// <param name="PluginApi">Required NuGet version range of compatible <c>Progmasoft.Tazel.PluginApi</c> versions.</param>
/// <param name="RunsPrograms">Whether this plugin requests permission to start external programs.</param>
/// <param name="Dependencies">The plugin dependencies declared by this version.</param>
/// <param name="Files">Files belonging to this version (exactly one <c>archive</c>, at most one <c>sbom</c>).</param>
public sealed record PluginManifest(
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
    [property: JsonPropertyName("pluginApi")] string PluginApi,
    [property: JsonPropertyName("runsPrograms")] bool RunsPrograms,
    [property: JsonPropertyName("dependencies")] IReadOnlyList<PluginDependency> Dependencies,
    [property: JsonPropertyName("files")] IReadOnlyList<PluginFileEntry> Files);

/// <summary>Result of fetching a plugin's <c>index.json</c>, supporting ETag revalidation.</summary>
/// <param name="Index">The parsed index, or <see langword="null"/> when <paramref name="NotModified"/> is true.</param>
/// <param name="RawJson">The raw UTF-8 JSON text, or <see langword="null"/> when <paramref name="NotModified"/> is true.</param>
/// <param name="Sha256">Lowercase hex SHA-256 of <paramref name="RawJson"/>, or <see langword="null"/> when not modified.</param>
/// <param name="ETag">The ETag header returned by the server, if any.</param>
/// <param name="NotModified">True when the server returned <c>304 Not Modified</c>.</param>
public sealed record PluginIndexFetchResult(
    PluginIndex? Index,
    string? RawJson,
    string? Sha256,
    string? ETag,
    bool NotModified);

/// <summary>Result of fetching and hash-verifying a plugin version's <c>manifest.json</c>.</summary>
/// <param name="Manifest">The validated manifest.</param>
/// <param name="RawJson">The raw UTF-8 JSON text whose SHA-256 matched the index reference.</param>
/// <param name="Sha256">The verified 64-character lowercase hex SHA-256.</param>
public sealed record PluginManifestFetchResult(
    PluginManifest Manifest,
    string RawJson,
    string Sha256);

/// <summary>Result of downloading and hash-verifying a plugin archive.</summary>
/// <param name="FilePath">Local path to the verified archive file.</param>
/// <param name="Sha256">Verified 64-character lowercase hex SHA-256.</param>
/// <param name="Size">Verified byte length.</param>
public sealed record PluginDownloadResult(
    string FilePath,
    string Sha256,
    long Size);

/// <summary>Body of <c>POST /v1/portal/plugins/yank</c>: the version to yank and why.</summary>
/// <param name="Group">The plugin's group.</param>
/// <param name="Name">The plugin's name.</param>
/// <param name="Version">The version to yank.</param>
/// <param name="Reason">Required public reason explaining why the version is being yanked.</param>
public sealed record PluginYankRequest(
    [property: JsonPropertyName("group")] string Group,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("reason")] string Reason);

/// <summary>Body of <c>POST /v1/portal/plugins/unyank</c>: the version whose yank is reversed.</summary>
/// <param name="Group">The plugin's group.</param>
/// <param name="Name">The plugin's name.</param>
/// <param name="Version">The version to restore.</param>
public sealed record PluginUnyankRequest(
    [property: JsonPropertyName("group")] string Group,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("version")] string Version);

/// <summary>Response from the read-only namespace authorization check before pushing.</summary>
/// <param name="Group">The namespace group that was checked.</param>
/// <param name="Allowed">Whether the authenticated token may push to this group.</param>
/// <param name="Reason">Optional explanation when <paramref name="Allowed"/> is false.</param>
public sealed record PluginNamespaceStatus(
    [property: JsonPropertyName("group")] string Group,
    [property: JsonPropertyName("allowed")] bool Allowed,
    [property: JsonPropertyName("reason")] string? Reason);

/// <summary>Shared JSON serialization options for <c>Progmasoft.Tazel.Portal.PluginsProtocol</c>.</summary>
public static class PluginProtocolJson
{
    /// <summary>Default <see cref="JsonSerializerOptions"/> matching Tazel Portal Plugins JSON contracts.</summary>
    public static JsonSerializerOptions Options { get; } = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = false,
        WriteIndented = false,
    };
}

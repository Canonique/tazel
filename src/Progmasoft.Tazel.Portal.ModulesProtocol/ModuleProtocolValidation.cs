// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using NuGet.Versioning;
using Progmasoft.Tazel.Packaging.Spdx;

namespace Progmasoft.Tazel.Portal.ModulesProtocol;

/// <summary>Validation, path containment, and version selection rules for Tazel Portal Modules.</summary>
public static class ModuleProtocolValidation
{
    /// <summary>Validates a reverse-DNS module group such as <c>com.example</c>.</summary>
    /// <param name="group">The group to validate.</param>
    /// <exception cref="ModuleProtocolException">The group is null or invalid.</exception>
    public static void ValidateGroup(string group)
    {
        if (!IsValidGroup(group))
        {
            throw new ModuleProtocolException(
                $"'{group}' is not a valid module group: lower-case segments joined by dots, such as com.example.");
        }
    }

    /// <summary>Validates a module name.</summary>
    /// <param name="name">The module name to validate.</param>
    /// <exception cref="ModuleProtocolException">The name is null, empty, a dot-segment, or has invalid characters.</exception>
    public static void ValidateName(string name)
    {
        if (string.IsNullOrEmpty(name) || name is "." or ".." || !IsValidName(name))
        {
            throw new ModuleProtocolException(
                $"'{name}' is not a valid module name: letters, digits, and _ + . - only.");
        }
    }

    /// <summary>Validates a normalized NuGet version string.</summary>
    /// <param name="version">The version string to validate.</param>
    /// <exception cref="ModuleProtocolException">The version is not a valid NuGet version.</exception>
    public static void ValidateVersion(string version)
    {
        if (string.IsNullOrEmpty(version) || !NuGetVersion.TryParseStrict(version, out _))
        {
            throw new ModuleProtocolException($"'{version}' is not a valid NuGet version.");
        }
    }

    /// <summary>Validates a 64-character lowercase hexadecimal SHA-256 digest.</summary>
    /// <param name="sha256">The hex digest to validate.</param>
    /// <param name="context">Human-readable field name for diagnostics.</param>
    /// <exception cref="ModuleProtocolException">The digest is not 64 lowercase hexadecimal digits.</exception>
    public static void ValidateSha256(string sha256, string context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!IsLowerHex64(sha256))
        {
            throw new ModuleProtocolException($"{context}: '{sha256}' is not a 64-character lowercase SHA-256 hex digest.");
        }
    }

    /// <summary>
    /// Validates and normalizes a relative path so it cannot carry a scheme, host, query, fragment, backslash,
    /// leading slash, or <c>..</c> traversal that escapes its root directory.
    /// </summary>
    /// <param name="relativePath">The relative path to validate.</param>
    /// <param name="context">Human-readable field name for diagnostics.</param>
    /// <returns>The normalized slash-separated relative path.</returns>
    /// <exception cref="ModuleProtocolException">The path is invalid or escapes its directory.</exception>
    public static string ValidateRelativePath(string relativePath, string context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new ModuleProtocolException($"{context}: path must not be empty.");
        }

        if (HasForbiddenPathCharacters(relativePath))
        {
            throw new ModuleProtocolException($"{context}: '{relativePath}' must be a relative path without scheme, query, fragment, or leading slash.");
        }

        return NormalizeRelativeSegments(relativePath, context);
    }

    private static bool HasForbiddenPathCharacters(string path) =>
        path.StartsWith('/') ||
        path.Contains('\\', StringComparison.Ordinal) ||
        path.Contains('?', StringComparison.Ordinal) ||
        path.Contains('#', StringComparison.Ordinal) ||
        path.Contains(':', StringComparison.Ordinal);

    private static string NormalizeRelativeSegments(string relativePath, string context)
    {
        var parts = new List<string>();
        foreach (var segment in relativePath.Split('/'))
        {
            if (segment.Length == 0 || segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (parts.Count == 0)
                {
                    throw new ModuleProtocolException($"{context}: '{relativePath}' escapes its parent directory.");
                }

                parts.RemoveAt(parts.Count - 1);
                continue;
            }

            parts.Add(segment);
        }

        if (parts.Count == 0)
        {
            throw new ModuleProtocolException($"{context}: '{relativePath}' does not name a file.");
        }

        return string.Join('/', parts);
    }

    /// <summary>
    /// Resolves <paramref name="relativePath"/> inside <paramref name="baseDirectory"/>, ensuring it never leaves
    /// <paramref name="baseDirectory"/>.
    /// </summary>
    /// <param name="baseDirectory">Normalized directory relative to the module root (may be empty).</param>
    /// <param name="relativePath">Relative file path declared inside the manifest.</param>
    /// <param name="context">Human-readable field name for diagnostics.</param>
    /// <returns>The combined normalized path relative to the module root.</returns>
    public static string ResolveContainedPath(string baseDirectory, string relativePath, string context)
    {
        var normalized = ValidateRelativePath(relativePath, context);
        if (string.IsNullOrEmpty(baseDirectory))
        {
            return normalized;
        }

        var normalizedBase = baseDirectory.Trim('/');
        return normalizedBase.Length == 0 ? normalized : $"{normalizedBase}/{normalized}";
    }

    /// <summary>Validates a parsed <see cref="ModuleIndex"/> against the expected group and module name.</summary>
    /// <param name="index">The index to validate.</param>
    /// <param name="expectedGroup">The group requested by the caller.</param>
    /// <param name="expectedName">The module name requested by the caller.</param>
    /// <exception cref="ModuleProtocolException">The index violates the schema or identity rules.</exception>
    public static void ValidateIndex(ModuleIndex index, string expectedGroup, string expectedName)
    {
        ArgumentNullException.ThrowIfNull(index);
        ValidateGroup(expectedGroup);
        ValidateName(expectedName);

        if (index.SchemaVersion != ModuleProtocolConstants.CurrentSchemaVersion)
        {
            throw new ModuleProtocolException(
                $"Unsupported module index schemaVersion {index.SchemaVersion}; expected {ModuleProtocolConstants.CurrentSchemaVersion}.");
        }

        if (!string.Equals(index.Group, expectedGroup, StringComparison.Ordinal) ||
            !string.Equals(index.Name, expectedName, StringComparison.Ordinal))
        {
            throw new ModuleProtocolException(
                $"Module index identity '{index.Group}:{index.Name}' does not match requested '{expectedGroup}:{expectedName}'.");
        }

        if (index.Versions is null)
        {
            throw new ModuleProtocolException("Module index 'versions' array is required.");
        }

        var seenVersions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in index.Versions)
        {
            ValidateVersion(entry.Version);
            if (!seenVersions.Add(entry.Version))
            {
                throw new ModuleProtocolException($"Module index lists version '{entry.Version}' more than once.");
            }

            if (entry.Manifest is null)
            {
                throw new ModuleProtocolException($"Module index version '{entry.Version}' is missing its manifest reference.");
            }

            _ = ValidateRelativePath(entry.Manifest.Path, $"index[{entry.Version}].manifest.path");
            ValidateSha256(entry.Manifest.Sha256, $"index[{entry.Version}].manifest.sha256");

            if (entry.Dependencies is not null)
            {
                ValidateDependencies(entry.Dependencies, $"index[{entry.Version}].dependencies");
            }
        }
    }

    /// <summary>Validates a parsed <see cref="ModuleManifest"/> against the expected coordinates and schema rules.</summary>
    /// <param name="manifest">The manifest to validate.</param>
    /// <param name="expectedGroup">Expected group.</param>
    /// <param name="expectedName">Expected module name.</param>
    /// <param name="expectedVersion">Expected version.</param>
    /// <exception cref="ModuleProtocolException">The manifest violates schema, SPDX, URL, or file rules.</exception>
    public static void ValidateManifest(
        ModuleManifest manifest,
        string expectedGroup,
        string expectedName,
        string expectedVersion)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ValidateGroup(expectedGroup);
        ValidateName(expectedName);
        ValidateVersion(expectedVersion);

        ValidateManifestIdentity(manifest, expectedGroup, expectedName, expectedVersion);
        ValidateManifestMetadata(manifest);

        if (manifest.Dependencies is not null)
        {
            ValidateDependencies(manifest.Dependencies, "manifest.dependencies");
        }

        ValidateFiles(manifest.Files);
    }

    private static void ValidateManifestIdentity(
        ModuleManifest manifest,
        string expectedGroup,
        string expectedName,
        string expectedVersion)
    {
        if (manifest.SchemaVersion != ModuleProtocolConstants.CurrentSchemaVersion)
        {
            throw new ModuleProtocolException(
                $"Unsupported module manifest schemaVersion {manifest.SchemaVersion}; expected {ModuleProtocolConstants.CurrentSchemaVersion}.");
        }

        if (!string.Equals(manifest.Group, expectedGroup, StringComparison.Ordinal) ||
            !string.Equals(manifest.Name, expectedName, StringComparison.Ordinal) ||
            !string.Equals(manifest.Version, expectedVersion, StringComparison.Ordinal))
        {
            throw new ModuleProtocolException(
                $"Module manifest identity '{manifest.Group}:{manifest.Name}@{manifest.Version}' does not match '{expectedGroup}:{expectedName}@{expectedVersion}'.");
        }
    }

    private static void ValidateManifestMetadata(ModuleManifest manifest)
    {
        if (string.IsNullOrWhiteSpace(manifest.Description))
        {
            throw new ModuleProtocolException("Module manifest 'description' is required.");
        }

        ValidateSpdxLicense(manifest.License);

        if (manifest.Authors is null || manifest.Authors.Count == 0 || manifest.Authors.Any(string.IsNullOrWhiteSpace))
        {
            throw new ModuleProtocolException("Module manifest 'authors' must contain at least one non-empty author.");
        }

        ValidateOptionalHttpsUrl(manifest.Homepage, "manifest.homepage");
        ValidateOptionalHttpsUrl(manifest.GitRepository, "manifest.gitRepository");

        if (manifest.Tazel is not null && !VersionRange.TryParse(manifest.Tazel, out _))
        {
            throw new ModuleProtocolException($"manifest.tazel: '{manifest.Tazel}' is not a valid NuGet version range.");
        }
    }

    /// <summary>
    /// Selects the highest non-yanked version from <paramref name="index"/> using NuGet version ordering,
    /// preferring stable releases over pre-releases.
    /// </summary>
    /// <param name="index">The module index.</param>
    /// <returns>The highest usable version entry, or <see langword="null"/> if none exists.</returns>
    public static ModuleIndexVersion? SelectHighestVersion(ModuleIndex index)
    {
        ArgumentNullException.ThrowIfNull(index);
        var usable = index.Versions
            .Where(v => !v.Yanked && NuGetVersion.TryParseStrict(v.Version, out _))
            .Select(v => (Entry: v, Version: NuGetVersion.Parse(v.Version)))
            .ToList();
        var releases = usable.Where(v => !v.Version.IsPrerelease).ToList();
        return (releases.Count > 0 ? releases : usable)
            .OrderByDescending(v => v.Version)
            .Select(v => v.Entry)
            .FirstOrDefault();
    }

    private static void ValidateDependencies(IReadOnlyList<ModuleDependency> dependencies, string context)
    {
        foreach (var dep in dependencies)
        {
            ValidateGroup(dep.Group);
            ValidateName(dep.Name);
            if (string.IsNullOrWhiteSpace(dep.Version) || !VersionRange.TryParse(dep.Version, out _))
            {
                throw new ModuleProtocolException(
                    $"{context}: dependency '{dep.Group}:{dep.Name}' has invalid NuGet version range '{dep.Version}'.");
            }
        }
    }

    private static void ValidateSpdxLicense(string license)
    {
        if (string.IsNullOrWhiteSpace(license))
        {
            throw new ModuleProtocolException("Module manifest 'license' is required.");
        }

        SpdxExpression parsed;
        try
        {
            parsed = SpdxExpressionParser.Parse(license);
        }
        catch (SpdxExpressionException ex)
        {
            throw new ModuleProtocolException($"Module manifest 'license' is not a valid SPDX expression: {ex.Message}", ex);
        }

        var problems = SpdxLicenseList.Current.Check(parsed);
        if (problems.Count > 0)
        {
            var first = problems[0];
            var suggestion = first.Suggestions.Count > 0
                ? $" (did you mean: {string.Join(", ", first.Suggestions)}?)"
                : "";
            throw new ModuleProtocolException(
                $"Module manifest 'license' problem ({first.Kind}): '{first.Id}'{suggestion}.");
        }
    }

    private static void ValidateOptionalHttpsUrl(string? value, string context)
    {
        if (value is null)
        {
            return;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new ModuleProtocolException($"{context}: '{value}' must be an https:// URL without embedded credentials.");
        }
    }

    private static void ValidateFiles(IReadOnlyList<ModuleFileEntry> files)
    {
        if (files is null || files.Count == 0)
        {
            throw new ModuleProtocolException("Module manifest 'files' must contain an archive entry.");
        }

        var archiveCount = 0;
        var sbomCount = 0;
        foreach (var file in files)
        {
            var path = ValidateRelativePath(file.Path, $"manifest.files[{file.Role}]");
            ValidateSha256(file.Sha256, $"manifest.files[{file.Role}].sha256");
            if (file.Size <= 0)
            {
                throw new ModuleProtocolException($"manifest.files[{file.Role}]: file size must be positive.");
            }

            if (string.Equals(file.Role, ModuleProtocolConstants.ArchiveFileRole, StringComparison.Ordinal))
            {
                archiveCount++;
                if (!path.EndsWith(ModuleProtocolConstants.ArchiveExtension, StringComparison.Ordinal))
                {
                    throw new ModuleProtocolException(
                        $"Module archive path '{path}' must end with '{ModuleProtocolConstants.ArchiveExtension}'.");
                }

                if (file.Size > ModuleProtocolConstants.MaxArchiveSizeBytes)
                {
                    throw new ModuleProtocolException(
                        $"Module archive size {file.Size} exceeds the {ModuleProtocolConstants.MaxArchiveSizeBytes}-byte limit.");
                }
            }
            else if (string.Equals(file.Role, ModuleProtocolConstants.SbomFileRole, StringComparison.Ordinal))
            {
                sbomCount++;
            }
            else
            {
                throw new ModuleProtocolException($"Unknown module manifest file role '{file.Role}'.");
            }
        }

        if (archiveCount != 1)
        {
            throw new ModuleProtocolException($"Module manifest must contain exactly one 'archive' file entry (found {archiveCount}).");
        }

        if (sbomCount > 1)
        {
            throw new ModuleProtocolException($"Module manifest may contain at most one 'sbom' file entry (found {sbomCount}).");
        }
    }

    private static bool IsValidGroup(string? group)
    {
        if (string.IsNullOrEmpty(group))
        {
            return false;
        }

        var startOfSegment = true;
        foreach (var ch in group)
        {
            if (ch == '.')
            {
                if (startOfSegment)
                {
                    return false;
                }

                startOfSegment = true;
                continue;
            }

            var valid = startOfSegment
                ? ch is >= 'a' and <= 'z'
                : ch is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_';
            if (!valid)
            {
                return false;
            }

            startOfSegment = false;
        }

        return !startOfSegment;
    }

    private static bool IsValidName(string name)
    {
        foreach (var ch in name)
        {
            var valid = ch is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '+' or '.' or '-';
            if (!valid)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsLowerHex64(string? sha256)
    {
        if (sha256 is null || sha256.Length != 64)
        {
            return false;
        }

        foreach (var ch in sha256)
        {
            if (ch is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
            {
                return false;
            }
        }

        return true;
    }
}

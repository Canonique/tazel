// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using Canonique.Tazel.Packaging.Spdx;
using NuGet.Versioning;

namespace Canonique.Tazel.Portal.RegistryProtocol;

/// <summary>Validation, path containment, license policy, and version selection rules for Tazel Portal Registry.</summary>
public static class RegistryProtocolValidation
{
    /// <summary>Validates that <paramref name="kind"/> is <c>module</c> or <c>plugin</c>.</summary>
    /// <param name="kind">The package kind to validate.</param>
    /// <exception cref="RegistryProtocolException">The kind is null or neither <c>module</c> nor <c>plugin</c>.</exception>
    public static void ValidateKind(string kind)
    {
        if (!string.Equals(kind, RegistryProtocolConstants.ModuleKind, StringComparison.Ordinal) &&
            !string.Equals(kind, RegistryProtocolConstants.PluginKind, StringComparison.Ordinal))
        {
            throw new RegistryProtocolException(
                $"'{kind}' is not a valid package kind: expected '{RegistryProtocolConstants.ModuleKind}' or '{RegistryProtocolConstants.PluginKind}'.");
        }
    }

    /// <summary>Validates a reverse-DNS group such as <c>com.example</c>.</summary>
    /// <param name="group">The group to validate.</param>
    /// <exception cref="RegistryProtocolException">The group is null or invalid.</exception>
    public static void ValidateGroup(string group)
    {
        if (!IsValidGroup(group))
        {
            throw new RegistryProtocolException(
                $"'{group}' is not a valid group: lower-case segments joined by dots, such as com.example.");
        }
    }

    /// <summary>Validates a module or plugin name.</summary>
    /// <param name="name">The package name to validate.</param>
    /// <exception cref="RegistryProtocolException">The name is null, empty, a dot-segment, or has invalid characters.</exception>
    public static void ValidateName(string name)
    {
        if (string.IsNullOrEmpty(name) || name is "." or ".." || !IsValidName(name))
        {
            throw new RegistryProtocolException(
                $"'{name}' is not a valid package name: letters, digits, and _ + . - only.");
        }
    }

    /// <summary>Validates a normalized NuGet version string.</summary>
    /// <param name="version">The version string to validate.</param>
    /// <exception cref="RegistryProtocolException">The version is not a valid NuGet version.</exception>
    public static void ValidateVersion(string version)
    {
        if (string.IsNullOrEmpty(version) || !NuGetVersion.TryParseStrict(version, out _))
        {
            throw new RegistryProtocolException($"'{version}' is not a valid NuGet version.");
        }
    }

    /// <summary>Validates a 64-character lowercase hexadecimal SHA-256 digest.</summary>
    /// <param name="sha256">The hex digest to validate.</param>
    /// <param name="context">Human-readable field name for diagnostics.</param>
    /// <exception cref="RegistryProtocolException">The digest is not 64 lowercase hexadecimal digits.</exception>
    public static void ValidateSha256(string sha256, string context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!IsLowerHex64(sha256))
        {
            throw new RegistryProtocolException($"{context}: '{sha256}' is not a 64-character lowercase SHA-256 hex digest.");
        }
    }

    /// <summary>
    /// Validates and normalizes a relative path so it cannot carry a scheme, host, query, fragment, backslash,
    /// leading slash, or <c>..</c> traversal that escapes its root directory.
    /// </summary>
    /// <param name="relativePath">The relative path to validate.</param>
    /// <param name="context">Human-readable field name for diagnostics.</param>
    /// <returns>The normalized slash-separated relative path.</returns>
    /// <exception cref="RegistryProtocolException">The path is invalid or escapes its directory.</exception>
    public static string ValidateRelativePath(string relativePath, string context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new RegistryProtocolException($"{context}: path must not be empty.");
        }

        if (HasForbiddenPathCharacters(relativePath))
        {
            throw new RegistryProtocolException($"{context}: '{relativePath}' must be a relative path without scheme, query, fragment, or leading slash.");
        }

        return NormalizeRelativeSegments(relativePath, context);
    }

    /// <summary>
    /// Resolves <paramref name="relativePath"/> inside <paramref name="baseDirectory"/>, ensuring it never leaves
    /// <paramref name="baseDirectory"/>.
    /// </summary>
    /// <param name="baseDirectory">Normalized directory relative to the package root (may be empty).</param>
    /// <param name="relativePath">Relative file path declared inside the manifest.</param>
    /// <param name="context">Human-readable field name for diagnostics.</param>
    /// <returns>The combined normalized path relative to the package root.</returns>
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

    /// <summary>
    /// Checks <paramref name="license"/> and <paramref name="licenseFile"/> according to Tazel's license policy:
    /// at least one must be provided; deprecated SPDX identifiers are refused; non-SPDX identifiers in
    /// <paramref name="license"/> alone produce a warning recommending <c>licenseFile</c>; and SPDX licenses
    /// given only via <paramref name="licenseFile"/> (when <paramref name="licenseFileIsSpdx"/> is true) produce
    /// a warning recommending <c>license</c>.
    /// </summary>
    /// <param name="license">Optional license expression or identifier.</param>
    /// <param name="licenseFile">Optional relative path to a license file inside the archive.</param>
    /// <param name="licenseFileIsSpdx">True when the caller has identified that <paramref name="licenseFile"/> holds a standard SPDX License List text.</param>
    /// <returns>Zero or more non-fatal policy warnings.</returns>
    /// <exception cref="RegistryProtocolException">Both fields are empty, <paramref name="licenseFile"/> is invalid, or <paramref name="license"/> uses a deprecated SPDX identifier.</exception>
    public static IReadOnlyList<string> CheckLicense(string? license, string? licenseFile, bool licenseFileIsSpdx = false)
    {
        var hasLicense = !string.IsNullOrWhiteSpace(license);
        var hasLicenseFile = !string.IsNullOrWhiteSpace(licenseFile);
        if (!hasLicense && !hasLicenseFile)
        {
            throw new RegistryProtocolException("Manifest must specify 'license', 'licenseFile', or both.");
        }

        if (hasLicenseFile)
        {
            _ = ValidateRelativePath(licenseFile!, "manifest.licenseFile");
        }

        var warnings = new List<string>();
        if (hasLicense)
        {
            EvaluateLicenseExpression(license!, hasLicenseFile, warnings);
        }
        else if (licenseFileIsSpdx)
        {
            warnings.Add("For SPDX License List licenses, 'license' is recommended alongside or instead of 'licenseFile'.");
        }

        return warnings;
    }

    /// <summary>Validates a parsed <see cref="RegistryIndex"/> against the expected coordinates and optional kind.</summary>
    /// <param name="index">The index to validate.</param>
    /// <param name="expectedGroup">The group requested by the caller.</param>
    /// <param name="expectedName">The package name requested by the caller.</param>
    /// <param name="expectedKind">Optional expected kind (<c>module</c> or <c>plugin</c>).</param>
    /// <exception cref="RegistryProtocolException">The index violates schema, kind, or identity rules.</exception>
    public static void ValidateIndex(RegistryIndex index, string expectedGroup, string expectedName, string? expectedKind = null)
    {
        ArgumentNullException.ThrowIfNull(index);
        ValidateGroup(expectedGroup);
        ValidateName(expectedName);
        if (expectedKind is not null)
        {
            ValidateKind(expectedKind);
        }

        if (index.SchemaVersion != RegistryProtocolConstants.CurrentSchemaVersion)
        {
            throw new RegistryProtocolException(
                $"Unsupported registry index schemaVersion {index.SchemaVersion}; expected {RegistryProtocolConstants.CurrentSchemaVersion}.");
        }

        ValidateKind(index.Kind);
        if (expectedKind is not null && !string.Equals(index.Kind, expectedKind, StringComparison.Ordinal))
        {
            throw new RegistryProtocolException(
                $"Registry index '{expectedGroup}:{expectedName}' has kind '{index.Kind}', expected '{expectedKind}'.");
        }

        if (!string.Equals(index.Group, expectedGroup, StringComparison.Ordinal) ||
            !string.Equals(index.Name, expectedName, StringComparison.Ordinal))
        {
            throw new RegistryProtocolException(
                $"Registry index identity '{index.Group}:{index.Name}' does not match requested '{expectedGroup}:{expectedName}'.");
        }

        if (index.Versions is null)
        {
            throw new RegistryProtocolException("Registry index 'versions' array is required.");
        }

        var seenVersions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in index.Versions)
        {
            if (entry is null)
            {
                throw new RegistryProtocolException("Registry index 'versions' array cannot contain null entries.");
            }

            ValidateVersion(entry.Version);
            if (!seenVersions.Add(entry.Version))
            {
                throw new RegistryProtocolException($"Registry index lists version '{entry.Version}' more than once.");
            }

            if (entry.Manifest is null)
            {
                throw new RegistryProtocolException($"Registry index version '{entry.Version}' is missing its manifest reference.");
            }

            _ = ValidateRelativePath(entry.Manifest.Path, $"index[{entry.Version}].manifest.path");
            ValidateSha256(entry.Manifest.Sha256, $"index[{entry.Version}].manifest.sha256");

            if (entry.Dependencies is not null)
            {
                ValidateDependencies(entry.Dependencies, $"index[{entry.Version}].dependencies");
            }
        }
    }

    /// <summary>Validates a parsed <see cref="RegistryManifest"/> against the expected coordinates, kind, and schema rules.</summary>
    /// <param name="manifest">The manifest to validate.</param>
    /// <param name="expectedGroup">Expected group.</param>
    /// <param name="expectedName">Expected package name.</param>
    /// <param name="expectedVersion">Expected version.</param>
    /// <param name="expectedKind">Optional expected kind (<c>module</c> or <c>plugin</c>).</param>
    /// <exception cref="RegistryProtocolException">The manifest violates schema, kind, license, URL, or file rules.</exception>
    public static void ValidateManifest(
        RegistryManifest manifest,
        string expectedGroup,
        string expectedName,
        string expectedVersion,
        string? expectedKind = null)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ValidateGroup(expectedGroup);
        ValidateName(expectedName);
        ValidateVersion(expectedVersion);
        if (expectedKind is not null)
        {
            ValidateKind(expectedKind);
        }

        ValidateManifestIdentity(manifest, expectedGroup, expectedName, expectedVersion, expectedKind);
        ValidateManifestMetadata(manifest);

        if (manifest.Dependencies is not null)
        {
            ValidateDependencies(manifest.Dependencies, "manifest.dependencies");
        }

        ValidateFiles(manifest.Files);
    }

    /// <summary>
    /// Checks whether <paramref name="manifest"/>'s <c>pluginApi</c> version range satisfies the running
    /// <paramref name="hostPluginApiVersion"/>.
    /// </summary>
    /// <param name="manifest">The validated plugin manifest.</param>
    /// <param name="hostPluginApiVersion">The host's <c>Canonique.Tazel.PluginApi</c> version.</param>
    public static bool IsCompatibleWithPluginApi(RegistryManifest manifest, NuGetVersion hostPluginApiVersion)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(hostPluginApiVersion);
        if (!string.Equals(manifest.Kind, RegistryProtocolConstants.PluginKind, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(manifest.PluginApi) ||
            !VersionRange.TryParse(manifest.PluginApi, out var range))
        {
            return false;
        }

        return range.Satisfies(hostPluginApiVersion);
    }

    /// <summary>
    /// Selects the highest non-yanked version from <paramref name="index"/> using NuGet version ordering,
    /// preferring stable releases over pre-releases.
    /// </summary>
    /// <param name="index">The package index.</param>
    /// <returns>The highest usable version entry, or <see langword="null"/> if none exists.</returns>
    public static RegistryIndexVersion? SelectHighestVersion(RegistryIndex index)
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

    private static void EvaluateLicenseExpression(string license, bool hasLicenseFile, List<string> warnings)
    {
        SpdxExpression parsed;
        try
        {
            parsed = SpdxExpressionParser.Parse(license);
        }
        catch (SpdxExpressionException)
        {
            if (!hasLicenseFile)
            {
                warnings.Add($"License '{license}' is not on the SPDX License List; specify 'licenseFile' for non-SPDX licenses.");
            }

            return;
        }

        var problems = SpdxLicenseList.Current.Check(parsed);
        foreach (var problem in problems)
        {
            if (problem.Kind is SpdxProblemKind.DeprecatedLicense or SpdxProblemKind.DeprecatedException)
            {
                var suggestion = problem.Suggestions.Count > 0
                    ? $" (use: {string.Join(", ", problem.Suggestions)})"
                    : "";
                throw new RegistryProtocolException(
                    $"Manifest 'license' uses deprecated SPDX identifier '{problem.Id}'{suggestion}.");
            }
        }

        if (problems.Count > 0 && !hasLicenseFile)
        {
            var first = problems[0];
            var suggestion = first.Suggestions.Count > 0
                ? $" (did you mean: {string.Join(", ", first.Suggestions)}?)"
                : "";
            warnings.Add($"License '{first.Id}' is not on the SPDX License List{suggestion}; specify 'licenseFile' for non-SPDX licenses.");
        }
    }

    private static void ValidateManifestIdentity(
        RegistryManifest manifest,
        string expectedGroup,
        string expectedName,
        string expectedVersion,
        string? expectedKind)
    {
        if (manifest.SchemaVersion != RegistryProtocolConstants.CurrentSchemaVersion)
        {
            throw new RegistryProtocolException(
                $"Unsupported registry manifest schemaVersion {manifest.SchemaVersion}; expected {RegistryProtocolConstants.CurrentSchemaVersion}.");
        }

        ValidateKind(manifest.Kind);
        if (expectedKind is not null && !string.Equals(manifest.Kind, expectedKind, StringComparison.Ordinal))
        {
            throw new RegistryProtocolException(
                $"Registry manifest '{expectedGroup}:{expectedName}@{expectedVersion}' has kind '{manifest.Kind}', expected '{expectedKind}'.");
        }

        if (!string.Equals(manifest.Group, expectedGroup, StringComparison.Ordinal) ||
            !string.Equals(manifest.Name, expectedName, StringComparison.Ordinal) ||
            !string.Equals(manifest.Version, expectedVersion, StringComparison.Ordinal))
        {
            throw new RegistryProtocolException(
                $"Registry manifest identity '{manifest.Group}:{manifest.Name}@{manifest.Version}' does not match '{expectedGroup}:{expectedName}@{expectedVersion}'.");
        }
    }

    private static void ValidateManifestMetadata(RegistryManifest manifest)
    {
        if (string.IsNullOrWhiteSpace(manifest.Description))
        {
            throw new RegistryProtocolException("Registry manifest 'description' is required.");
        }

        _ = CheckLicense(manifest.License, manifest.LicenseFile);

        if (manifest.Authors is null || manifest.Authors.Count == 0 || manifest.Authors.Any(string.IsNullOrWhiteSpace))
        {
            throw new RegistryProtocolException("Registry manifest 'authors' must contain at least one non-empty author.");
        }

        ValidateOptionalHttpsUrl(manifest.Homepage, "manifest.homepage");
        ValidateOptionalHttpsUrl(manifest.GitRepository, "manifest.gitRepository");

        if (manifest.Tazel is not null && !VersionRange.TryParse(manifest.Tazel, out _))
        {
            throw new RegistryProtocolException($"manifest.tazel: '{manifest.Tazel}' is not a valid NuGet version range.");
        }

        if (string.Equals(manifest.Kind, RegistryProtocolConstants.PluginKind, StringComparison.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(manifest.PluginApi) || !VersionRange.TryParse(manifest.PluginApi, out _))
            {
                throw new RegistryProtocolException($"manifest.pluginApi: '{manifest.PluginApi}' must be a valid NuGet version range.");
            }
        }
        else if (manifest.PluginApi is not null || manifest.RunsPrograms is not null)
        {
            throw new RegistryProtocolException("Module manifests cannot specify plugin-only fields ('pluginApi' or 'runsPrograms').");
        }
    }

    private static void ValidateDependencies(IReadOnlyList<RegistryDependency> dependencies, string context)
    {
        foreach (var dep in dependencies)
        {
            if (dep is null)
            {
                throw new RegistryProtocolException($"{context}: dependency entries cannot be null.");
            }

            ValidateGroup(dep.Group);
            ValidateName(dep.Name);
            if (string.IsNullOrWhiteSpace(dep.Version) || !VersionRange.TryParse(dep.Version, out _))
            {
                throw new RegistryProtocolException(
                    $"{context}: dependency '{dep.Group}:{dep.Name}' has invalid NuGet version range '{dep.Version}'.");
            }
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
            throw new RegistryProtocolException($"{context}: '{value}' must be an https:// URL without embedded credentials.");
        }
    }

    private static void ValidateFiles(IReadOnlyList<RegistryFileEntry> files)
    {
        if (files is null || files.Count == 0)
        {
            throw new RegistryProtocolException("Registry manifest 'files' must contain an archive entry.");
        }

        var archiveCount = 0;
        var sbomCount = 0;
        foreach (var file in files)
        {
            if (file is null)
            {
                throw new RegistryProtocolException("Registry manifest 'files' array cannot contain null entries.");
            }

            var path = ValidateRelativePath(file.Path, $"manifest.files[{file.Role}]");
            ValidateSha256(file.Sha256, $"manifest.files[{file.Role}].sha256");
            if (file.Size <= 0)
            {
                throw new RegistryProtocolException($"manifest.files[{file.Role}]: file size must be positive.");
            }

            if (string.Equals(file.Role, RegistryProtocolConstants.ArchiveFileRole, StringComparison.Ordinal))
            {
                archiveCount++;
                if (!path.EndsWith(RegistryProtocolConstants.ArchiveExtension, StringComparison.Ordinal))
                {
                    throw new RegistryProtocolException(
                        $"Package archive path '{path}' must end with '{RegistryProtocolConstants.ArchiveExtension}'.");
                }

                if (file.Size > RegistryProtocolConstants.MaxArchiveSizeBytes)
                {
                    throw new RegistryProtocolException(
                        $"Package archive size {file.Size} exceeds the {RegistryProtocolConstants.MaxArchiveSizeBytes}-byte limit.");
                }
            }
            else if (string.Equals(file.Role, RegistryProtocolConstants.SbomFileRole, StringComparison.Ordinal))
            {
                sbomCount++;
                if (file.Size > RegistryProtocolConstants.MaxSbomSizeBytes)
                {
                    throw new RegistryProtocolException(
                        $"Package SBOM size {file.Size} exceeds the {RegistryProtocolConstants.MaxSbomSizeBytes}-byte limit.");
                }
            }
            else
            {
                throw new RegistryProtocolException($"Unknown registry manifest file role '{file.Role}'.");
            }
        }

        if (archiveCount != 1)
        {
            throw new RegistryProtocolException($"Registry manifest must contain exactly one 'archive' file entry (found {archiveCount}).");
        }

        if (sbomCount > 1)
        {
            throw new RegistryProtocolException($"Registry manifest may contain at most one 'sbom' file entry (found {sbomCount}).");
        }
    }

    private static bool HasForbiddenPathCharacters(string path) =>
        path.StartsWith('/') ||
        path.Contains('\\', StringComparison.Ordinal) ||
        path.Contains('?', StringComparison.Ordinal) ||
        path.Contains('#', StringComparison.Ordinal) ||
        path.Contains(':', StringComparison.Ordinal) ||
        path.Contains('%', StringComparison.Ordinal);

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
                    throw new RegistryProtocolException($"{context}: '{relativePath}' escapes its parent directory.");
                }

                parts.RemoveAt(parts.Count - 1);
                continue;
            }

            parts.Add(segment);
        }

        if (parts.Count == 0)
        {
            throw new RegistryProtocolException($"{context}: '{relativePath}' does not name a file.");
        }

        return string.Join('/', parts);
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

// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Progmasoft.Tazel.Output;
using Progmasoft.Tazel.Packaging;
using Progmasoft.Tazel.PluginHost;
using Progmasoft.Tazel.Portal;
using Progmasoft.Tazel.Portal.PluginsProtocol;
using Progmasoft.Tazel.Project;

namespace Progmasoft.Tazel.Cli;

/// <summary>
/// Implements <c>tazel plugins trust|untrust|trusted</c> (local trust policy) and
/// <c>tazel plugins push|yank|unyank</c> (authenticated Tazel Portal Plugins publishing).
/// Nothing here executes a plugin.
/// </summary>
internal sealed class PluginsCommands(
    Reporter reporter,
    string workingDirectory,
    string tazelVersion = "0.8.0",
    HttpMessageHandler? httpHandler = null)
{
    /// <summary>Runs <paramref name="command"/>; the result is the exit status of tazel.</summary>
    public async Task<int> RunAsync(PluginsCommand command, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(command);
        try
        {
            return command.Action switch
            {
                "trust" => Trust(command.Argument!, command.AllowPrograms),
                "untrust" => Untrust(command.Argument!),
                "push" => await PushAsync(command, cancel).ConfigureAwait(false),
                "yank" => await YankAsync(command, cancel).ConfigureAwait(false),
                "unyank" => await UnyankAsync(command, cancel).ConfigureAwait(false),
                _ => Trusted(),
            };
        }
        catch (Exception error) when (error is PluginTrustException or ProjectException or PluginProtocolException or InvalidOperationException)
        {
            reporter.Error(ErrorCodes.Project, error.Message);
            return 1;
        }
    }

    private int Trust(string path, bool allowPrograms)
    {
        var archive = ResolveArchivePath(path);
        if (archive is null)
        {
            return 1;
        }

        var (manifest, sha256) = PluginPackages.Inspect(archive, path);
        var capabilities = allowPrograms ? PluginCapabilities.RunPrograms : PluginCapabilities.None;
        var id = $"{manifest.Group}.{manifest.Name}";
        PluginTrust.Trust(new TrustedPlugin(sha256, id, manifest.Version, capabilities));
        reporter.Success($"trusted {id} {manifest.Version} ({sha256[..16]}), which may {(allowPrograms
            ? "run programs through Tazel"
            : "declare steps and write their files, and run no programs")}; without the MicroVM a plugin is not isolated " +
            "and runs with your permissions");
        return 0;
    }

    private int Untrust(string idOrSha256)
    {
        var removed = PluginTrust.Untrust(idOrSha256);
        if (removed.Count == 0)
        {
            reporter.Error(ErrorCodes.Project, $"no trusted plugin is {idOrSha256}");
            return 1;
        }

        foreach (var entry in removed)
        {
            reporter.Success($"stopped trusting {entry.Id} {entry.Version} ({entry.Sha256[..16]})");
        }

        return 0;
    }

    private int Trusted()
    {
        var entries = PluginTrust.List();
        if (entries.Count == 0)
        {
            reporter.Status("no plugin is trusted; tazel plugins trust <archive> trusts one");
            return 0;
        }

        foreach (var entry in entries.OrderBy(entry => entry.Id, StringComparer.Ordinal))
        {
            reporter.Plain($"{entry.Id} {entry.Version} {entry.Sha256} {PluginTrust.Describe(entry.Capabilities)}");
        }

        return 0;
    }

    private async Task<int> PushAsync(PluginsCommand command, CancellationToken cancel)
    {
        var archive = ResolveArchivePath(command.Argument!);
        if (archive is null)
        {
            return 1;
        }

        var api = command.ApiAddress ?? PluginProtocolConstants.DefaultApiAddress;
        var token = RequireToken(api);
        var (pkgManifest, sha256) = PluginPackages.Inspect(archive, command.Argument!);
        var sbomJson = ReadOptionalSbom(command.SbomPath);
        var portalManifest = LoadOrBuildManifest(command.ManifestPath, pkgManifest, archive, sha256, sbomJson);

        using var client = CreateClient(api, token);
        await client.PushAsync(portalManifest, archive, sbomJson, cancel).ConfigureAwait(false);
        reporter.Success(
            $"published {portalManifest.Group}.{portalManifest.Name} {portalManifest.Version} to {api.GetLeftPart(UriPartial.Path).TrimEnd('/')}");
        return 0;
    }

    private async Task<int> YankAsync(PluginsCommand command, CancellationToken cancel)
    {
        var (group, name, version) = ParsePluginTarget(command.Argument!, command.Version);
        var api = command.ApiAddress ?? PluginProtocolConstants.DefaultApiAddress;
        var token = RequireToken(api);
        using var client = CreateClient(api, token);
        await client.YankAsync(group, name, version, command.Reason!, cancel).ConfigureAwait(false);
        reporter.Success($"yanked {group}.{name} {version} on {api.GetLeftPart(UriPartial.Path).TrimEnd('/')}");
        return 0;
    }

    private async Task<int> UnyankAsync(PluginsCommand command, CancellationToken cancel)
    {
        var (group, name, version) = ParsePluginTarget(command.Argument!, command.Version);
        var api = command.ApiAddress ?? PluginProtocolConstants.DefaultApiAddress;
        var token = RequireToken(api);
        using var client = CreateClient(api, token);
        await client.UnyankAsync(group, name, version, cancel).ConfigureAwait(false);
        reporter.Success($"unyanked {group}.{name} {version} on {api.GetLeftPart(UriPartial.Path).TrimEnd('/')}");
        return 0;
    }

    private string? ResolveArchivePath(string path)
    {
        var full = Path.GetFullPath(Path.Combine(workingDirectory, path));
        if (!File.Exists(full))
        {
            reporter.Error(ErrorCodes.Project, $"{path} is not a file");
            return null;
        }

        return full;
    }

    private static string RequireToken(Uri api)
    {
        var token = PortalCredentials.Resolve(api);
        if (string.IsNullOrEmpty(token))
        {
            throw new InvalidOperationException(
                $"not signed in to {api.GetLeftPart(UriPartial.Path).TrimEnd('/')}; run `tazel login` or set {PortalCredentials.EnvironmentVariable}");
        }

        return token;
    }

    private PluginsPortalClient CreateClient(Uri api, string token) =>
        new(null, api, httpHandler, token, $"tazel/{tazelVersion}");

    private string? ReadOptionalSbom(string? sbomPath)
    {
        if (string.IsNullOrWhiteSpace(sbomPath))
        {
            return null;
        }

        var full = Path.GetFullPath(Path.Combine(workingDirectory, sbomPath));
        if (!File.Exists(full))
        {
            throw new ProjectException($"{sbomPath} is not a file");
        }

        return File.ReadAllText(full, Encoding.UTF8);
    }

    private PluginManifest LoadOrBuildManifest(
        string? manifestPath,
        TazelPluginManifest pkg,
        string archivePath,
        string archiveSha256,
        string? sbomJson)
    {
        if (!string.IsNullOrWhiteSpace(manifestPath))
        {
            var full = Path.GetFullPath(Path.Combine(workingDirectory, manifestPath));
            if (!File.Exists(full))
            {
                throw new ProjectException($"{manifestPath} is not a file");
            }

            var raw = File.ReadAllText(full, Encoding.UTF8);
            return JsonSerializer.Deserialize<PluginManifest>(raw, PluginProtocolJson.Options)
                ?? throw new PluginProtocolException($"{manifestPath} is not a valid plugin manifest");
        }

        var archiveName = Path.GetFileName(archivePath);
        var archiveSize = new FileInfo(archivePath).Length;
        var files = sbomJson is null
            ? new[] { new PluginFileEntry(PluginProtocolConstants.ArchiveFileRole, archiveName, archiveSize, archiveSha256) }
            :
            [
                new PluginFileEntry(PluginProtocolConstants.ArchiveFileRole, archiveName, archiveSize, archiveSha256),
                new PluginFileEntry(
                    PluginProtocolConstants.SbomFileRole,
                    $"{pkg.Group}.{pkg.Name}-{pkg.Version}.cdx.json",
                    Encoding.UTF8.GetByteCount(sbomJson),
                    Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sbomJson)))),
            ];

        return new PluginManifest(
            PluginProtocolConstants.ManifestSchema,
            PluginProtocolConstants.CurrentSchemaVersion,
            pkg.Group,
            pkg.Name,
            pkg.Version,
            $"{pkg.Group}.{pkg.Name} plugin for Tazel.",
            "MIT",
            [pkg.Group],
            null,
            null,
            $"[{tazelVersion}, )",
            $"[{pkg.PluginApi}, )",
            RunsPrograms: false,
            [],
            files);
    }

    internal static (string Group, string Name, string Version) ParsePluginTarget(string idSpec, string? separateVersion)
    {
        var at = idSpec.IndexOf('@');
        string id;
        string version;
        if (at >= 0)
        {
            if (separateVersion is not null)
            {
                throw new PluginProtocolException("specify the version either with <group>.<name>@<version> or as a separate argument, not both");
            }

            id = idSpec[..at];
            version = idSpec[(at + 1)..];
        }
        else
        {
            id = idSpec;
            version = separateVersion ?? throw new PluginProtocolException("plugin version is required: <group>.<name>@<version> or <group>.<name> <version>");
        }

        var dot = id.LastIndexOf('.');
        if (dot <= 0 || dot == id.Length - 1)
        {
            throw new PluginProtocolException($"'{id}' must be <group>.<name> (for example com.example.plugins.sample)");
        }

        var group = id[..dot];
        var name = id[(dot + 1)..];
        PluginProtocolValidation.ValidateGroup(group);
        PluginProtocolValidation.ValidateName(name);
        PluginProtocolValidation.ValidateVersion(version);
        return (group, name, version);
    }
}

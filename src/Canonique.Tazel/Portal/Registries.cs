// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Dsl.Configuration;
using Canonique.Tazel.Dsl.Registries;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Portal;

/// <summary>
/// The module registries of <c>tazel_registries.txt</c>, in priority order, as resolution asks them (Resolution.md §2):
/// a module comes from the highest-priority registry that has its manifest, and only a 404 for that manifest sends
/// Tazel to the next one. Any other failure is an error naming the registry, never a fallback, since falling through on
/// an error is how a dependency-confusion attack wins. A request with <c>Registry =</c> asks that registry alone.
/// </summary>
internal sealed class Registries : IDisposable
{
    private readonly List<PortalModulesClient> _clients;

    private Registries(List<PortalModulesClient> clients) => _clients = clients;

    /// <summary>Registries made of <paramref name="clients"/>, in that order; for tests.</summary>
    internal static Registries Of(params PortalModulesClient[] clients) => new([.. clients]);

    /// <summary>The registries in priority order.</summary>
    public IReadOnlyList<PortalModulesClient> Clients => _clients;

    /// <summary>
    /// The registries of the module at <paramref name="moduleRoot"/>: its <c>tazel_registries.txt</c>, the user's, or
    /// the built-in <c>portal-modules</c>, whose address <c>TAZEL_PORTAL_MODULES_URL</c> may replace. Each reads
    /// <paramref name="vendor"/> first, keeps its manifests in <c>$TAZEL_HOME/Cache/registries/&lt;key&gt;/</c>, and sends
    /// the token of <c>TAZEL_REGISTRY_&lt;NAME&gt;_TOKEN</c> when it is set.
    /// </summary>
    public static Registries For(string moduleRoot, string? vendor, bool offline)
    {
        ArgumentNullException.ThrowIfNull(moduleRoot);
        var entries = TazelRegistriesFile.Load(moduleRoot).Entries.OrderBy(entry => entry.Priority).ToList();
        string? cacheRoot;
        try
        {
            cacheRoot = Path.Combine(TazelHome.Directory(), "Cache", "registries");
        }
        catch (ConfigurationHomeException)
        {
            // Without a usable TAZEL_HOME nothing is cached, and every manifest is asked for.
            cacheRoot = null;
        }

        var clients = entries.Select(entry => new PortalModulesClient(
            AddressOf(entry), vendor: vendor, offline: offline, name: entry.Name,
            token: entry.TokenEnvironmentVariable is { } variable ? Environment.GetEnvironmentVariable(variable) : null,
            cache: cacheRoot is null ? null : Path.Combine(cacheRoot, entry.CacheKey))).ToList();
        return new Registries(clients);
    }

    /// <summary>The registry named <paramref name="name"/>, or null.</summary>
    public PortalModulesClient? Find(string? name) =>
        name is null ? null : _clients.FirstOrDefault(client => client.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The manifest of <paramref name="group"/>:<paramref name="module"/> from the first registry that has it, with the
    /// registry; from <paramref name="pinned"/> alone when it is given. Null when no registry has the module.
    /// </summary>
    public async Task<(ModuleManifest Manifest, string Sha256, PortalModulesClient From)?> ManifestAsync(
        string group, string module, string? pinned, CancellationToken cancel)
    {
        IEnumerable<PortalModulesClient> asked = _clients;
        if (pinned is not null)
        {
            asked = [Find(pinned) ?? throw new ProjectException(
                $"{group}:{module} asks for the registry {pinned}, which tazel_registries.txt does not name; it names " +
                string.Join(", ", _clients.Select(client => client.Name)))];
        }

        foreach (var client in asked)
        {
            if (await client.ManifestAsync(group, module, cancel).ConfigureAwait(false) is { } found)
            {
                return (found.Manifest, found.Sha256, client);
            }
        }

        return null;
    }

    public void Dispose()
    {
        foreach (var client in _clients)
        {
            client.Dispose();
        }
    }

    // tazel+https:// is https carrying the Tazel protocol's layout, which is the one this client reads; tazel+ssh:// and
    // tazel:// need the Tazel protocol itself, which this Tazel does not speak yet.
    private static Uri AddressOf(RegistryEntry entry)
    {
        if (entry.IsBuiltIn && Environment.GetEnvironmentVariable("TAZEL_PORTAL_MODULES_URL") is { Length: > 0 } set)
        {
            return new Uri(set.TrimEnd('/'));
        }

        return entry.Address.Scheme switch
        {
            "https" => entry.Address,
            "tazel+https" => new UriBuilder(entry.Address) { Scheme = Uri.UriSchemeHttps, Port = entry.Address.IsDefaultPort ? -1 : entry.Address.Port }.Uri,
            _ => throw new ProjectException(
                $"the registry {entry.Name} is at {entry.Address}; this Tazel reaches registries over https:// and " +
                "tazel+https:// only, and tazel+ssh:// and tazel:// come with the Tazel protocol"),
        };
    }
}

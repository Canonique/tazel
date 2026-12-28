// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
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

/// <summary>A registry with a client that asks it.</summary>
internal sealed record RegistrySource(RegistryEntry Entry, PortalModulesClient Client);

/// <summary>
/// The module registries of <c>tazel_registries.txt</c>, as resolution asks them (Resolution.md §2): a module comes from the
/// registry with the highest priority that has its manifest, and only a 404 for that manifest sends Tazel to the next one.
/// Any other failure is an error naming the registry, never a fallback, since falling through on an error is how a
/// dependency-confusion attack wins. A request with <c>Registry =</c> asks that registry alone, and a module whose group
/// belongs to a registry comes from there or from nowhere.
/// </summary>
internal sealed class Registries : IDisposable
{
    private readonly List<RegistrySource> _sources;

    private Registries(List<RegistrySource> sources) => _sources = sources;

    /// <summary>Registries made of <paramref name="clients"/>, asked in that order; for tests.</summary>
    internal static Registries Of(params PortalModulesClient[] clients) => Of(
        [.. clients.Select((client, at) => new RegistrySource(new RegistryEntry(100 - at, client.Name, client.Address, IsBuiltIn: false, Line: 0), client))]);

    /// <summary>Registries made of <paramref name="sources"/>, which stand in the order they are asked in; for tests.</summary>
    internal static Registries Of(params RegistrySource[] sources) => new([.. sources]);

    /// <summary>The registries that are on, the one asked first at the front.</summary>
    public IReadOnlyList<PortalModulesClient> Clients => [.. _sources.Where(source => source.Entry.Enabled).Select(source => source.Client)];

    /// <summary>
    /// The registries of the module at <paramref name="moduleRoot"/>: its <c>tazel_registries.txt</c>, the user's, or
    /// the built-in <c>portal-modules</c>, whose address <c>TAZEL_PORTAL_MODULES_URL</c> may replace. Each reads
    /// <paramref name="vendor"/> first, keeps its manifests in <c>$TAZEL_HOME/Cache/registries/&lt;key&gt;/</c>, and sends
    /// the token of <c>TAZEL_REGISTRY_&lt;NAME&gt;_TOKEN</c> when it is set.
    /// </summary>
    public static Registries For(string moduleRoot, string? vendor, bool offline)
    {
        ArgumentNullException.ThrowIfNull(moduleRoot);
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

        return new Registries([.. TazelRegistriesFile.Load(moduleRoot).Entries.Select(entry => new RegistrySource(entry, new PortalModulesClient(
            AddressOf(entry), vendor: vendor, offline: offline, name: entry.Name,
            token: entry.TokenEnvironmentVariable is { } variable ? Environment.GetEnvironmentVariable(variable) : null,
            cache: cacheRoot is null ? null : Path.Combine(cacheRoot, entry.CacheKey))))]);
    }

    /// <summary>The registry named <paramref name="name"/> when it is on, or null.</summary>
    public PortalModulesClient? Find(string? name) =>
        name is null ? null : Clients.FirstOrDefault(client => client.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The registry <paramref name="group"/>:<paramref name="module"/> was locked to, or the first one asked for it when the
    /// lock names none. One that is gone, off, or no longer the one the group belongs to is an error.
    /// </summary>
    public PortalModulesClient ClientOf(string group, string module, string? registry) => registry is null
        ? AskedOf(group).FirstOrDefault()?.Client ?? throw new ProjectException($"{group}:{module} comes from no registry: {AskedFor(group)}")
        : Named(group, $"{group}:{module} is locked to the registry {registry}", registry, "; run tazel update to resolve it again");

    /// <summary>The names of the registries asked for a module of <paramref name="group"/> that names none.</summary>
    public string AskedFor(string group) => AskedOf(group) is { Count: > 0 } asked
        ? string.Join(", ", asked.Select(source => source.Client.Name))
        : "none, since each has Priority=0 or Enabled=false";

    /// <summary>
    /// The manifest of <paramref name="group"/>:<paramref name="module"/> from the first registry that has it, with the
    /// registry; from <paramref name="pinned"/> alone when it is given. Null when no registry has the module.
    /// </summary>
    public async Task<(ModuleManifest Manifest, string Sha256, PortalModulesClient From)?> ManifestAsync(
        string group, string module, string? pinned, CancellationToken cancel)
    {
        var asked = pinned is null ? AskedOf(group).Select(source => source.Client) : [Named(group, $"{group}:{module} asks for the registry {pinned}", pinned, "")];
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
        foreach (var source in _sources)
        {
            source.Client.Dispose();
        }
    }

    private static bool IsChosenByItself(RegistrySource source) => source.Entry is { Enabled: true, Priority: > 0 };

    private List<RegistrySource> AskedOf(string group) => OwnerOf(group) is { } owner ? [owner] : _sources.FindAll(IsChosenByItself);

    // The registry called name, which must be on and not leave out the group.
    private PortalModulesClient Named(string group, string says, string name, string hint)
    {
        var client = Find(name) ?? throw new ProjectException(
            _sources.Exists(source => source.Client.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                ? $"{says}, which has Enabled=false in {TazelRegistriesFile.FileName}{hint}"
                : $"{says}, which {TazelRegistriesFile.FileName} does not name; it names {string.Join(", ", Clients.Select(other => other.Name))}{hint}");
        return OwnerOf(group) is { } owner && owner.Client != client
            ? throw new ProjectException($"{says}, but Groups in {TazelRegistriesFile.FileName} says that {group} comes from {owner.Client.Name} alone{hint}")
            : client;
    }

    // The registry with the closest entry for the group. One that is off keeps its groups, so that turning it off never sends
    // Tazel elsewhere for them.
    private RegistrySource? OwnerOf(string group)
    {
        var owner = _sources
            .SelectMany(source => source.Entry.Groups.Select(pattern => (Source: source, Pattern: pattern)))
            .Where(entry => Covers(entry.Pattern, group))
            .OrderByDescending(entry => entry.Pattern.Length - (entry.Pattern.EndsWith(".*", StringComparison.Ordinal) ? 2 : 0))
            .ThenBy(entry => entry.Pattern.Length)
            .Select(entry => entry.Source)
            .FirstOrDefault();
        return owner is not { Entry.Enabled: false }
            ? owner
            : throw new ProjectException($"{group} comes from the registry {owner.Client.Name} alone, which has Enabled=false in " +
                TazelRegistriesFile.FileName);
    }

    private static bool Covers(string pattern, string group) => pattern.EndsWith(".*", StringComparison.Ordinal)
        ? group.StartsWith(pattern[..^2], StringComparison.Ordinal) && (group.Length == pattern.Length - 2 || group[pattern.Length - 2] == '.')
        : group == pattern;

    private static Uri AddressOf(RegistryEntry entry) =>
        entry.IsBuiltIn && Environment.GetEnvironmentVariable("TAZEL_PORTAL_MODULES_URL") is { Length: > 0 } set
            ? new Uri(set.TrimEnd('/'))
            : entry.Address;
}

// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Dsl.Configuration;
using Canonique.Tazel.Dsl.Registries;
using Canonique.Tazel.Portal.RegistryProtocol;
using Canonique.Tazel.Project;
using NuGet.Versioning;

namespace Canonique.Tazel.Portal;

/// <summary>A registry with a client that asks it.</summary>
internal sealed record RegistrySource(RegistryEntry Entry, RegistryClient Client);

/// <summary>
/// The module registries of <c>tazel_registries.txt</c>, as resolution asks them (Resolution.md §2): a module comes from the
/// registry with the highest priority that has its index, and only an index that is not there sends Tazel to the next one.
/// Any other failure is an error naming the registry, never a fallback, since falling through on an error is how a
/// dependency-confusion attack wins. A request with <c>Registry =</c> asks that registry alone, and a module whose group
/// belongs to a registry comes from there or from nowhere.
/// </summary>
internal sealed class Registries : IDisposable
{
    private readonly ConcurrentDictionary<string, bool> _yanked = new(StringComparer.Ordinal);

    private readonly List<RegistrySource> _sources;

    // The versions the module brings along, which are taken before any registry is asked.
    private readonly RegistryClient? _vendor;

    private Registries(List<RegistrySource> sources, string? vendor)
    {
        _sources = sources;
        _vendor = vendor is not null && Directory.Exists(vendor) ? Vendor(vendor) : null;
        foreach (var client in sources.Select(source => source.Client).Concat(_vendor is null ? [] : [_vendor]))
        {
            client.OnYanked = SayYanked;
        }
    }

    /// <summary>A sentence for each version that is in use and that its registry marks as yanked.</summary>
    public IReadOnlyCollection<string> Yanked => [.. _yanked.Keys.Order(StringComparer.Ordinal)];

    /// <summary>Remembers that <paramref name="version"/> of <paramref name="module"/> is in use and yanked.</summary>
    public void SayYanked(string module, RegistryIndexVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);
        _yanked[$"{module} {version.Version} was yanked{(string.IsNullOrWhiteSpace(version.YankReason) ? "" : $": {version.YankReason}")}; " +
            "tazel update takes another version when there is one"] = true;
    }

    /// <summary>Registries made of <paramref name="clients"/>, asked in that order; for tests.</summary>
    internal static Registries Of(params RegistryClient[] clients) => Of(
        [.. clients.Select((client, at) => new RegistrySource(new RegistryEntry(100 - at, client.Name, [client.Address], IsBuiltIn: false, Line: 0), client))]);

    /// <summary>Registries made of <paramref name="sources"/>, which stand in the order they are asked in; for tests.</summary>
    internal static Registries Of(params RegistrySource[] sources) => new([.. sources], null);

    /// <summary>The registries that are on, the one asked first at the front.</summary>
    public IReadOnlyList<RegistryClient> Clients => [.. _sources.Where(source => source.Entry.Enabled).Select(source => source.Client)];

    /// <summary>
    /// The registries of the module at <paramref name="moduleRoot"/>: its <c>tazel_registries.txt</c>, the user's, or
    /// the built-in <c>portal-registry</c>, and before them
    /// what <paramref name="vendor"/> holds. One behind HTTPS keeps its indexes and manifests in
    /// <c>$TAZEL_HOME/Cache/registries/&lt;key&gt;/</c> and sends the token of <c>TAZEL_REGISTRY_&lt;NAME&gt;_TOKEN</c> when it is set.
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

        var sources = TazelRegistriesFile.Load(moduleRoot).Entries.Select(entry =>
        {
            var mirrors = MirrorsOf(entry);
            // Looked up at the first request: most builds ask no registry, and a locked keyring asks for a password.
            // Asked once for all its mirrors, and again when the first time was stopped.
            var gate = new System.Threading.Lock();
            (string? Token, string? Problem)? known = null;
            (string? Token, string? Problem) Token(CancellationToken cancel)
            {
                lock (gate)
                {
                    return known ??= RegistryCredentials.ResolveToken(entry, cancel);
                }
            }

            IRegistryFiles BuildMirror(Uri address) => address.IsFile
                ? new DirectoryRegistryFiles(entry.Name, address.LocalPath)
                : new HttpRegistryFiles(entry.Name, address, token: Token);
            IRegistryFiles files = IsClosed(entry)
                ? new ClosedPortalFiles()
                : mirrors.Count == 1
                ? BuildMirror(mirrors[0])
                : new MirrorListRegistryFiles([.. mirrors.Select(BuildMirror)]);
            return new RegistrySource(entry, new RegistryClient(entry.Name, mirrors[0], files, offline,
                cacheRoot is null ? null : Path.Combine(cacheRoot, entry.CacheKey)));
        }).ToList();
        return new Registries(sources, vendor);
    }

    /// <summary>The registry a <c>vendor/</c> is.</summary>
    internal static RegistryClient Vendor(string directory)
    {
        const string Name = PortalDependencies.VendorDirectory + "/";
        return new RegistryClient(Name, new Uri(Path.GetFullPath(directory)), new DirectoryRegistryFiles(Name, Path.GetFullPath(directory)), isVendor: true);
    }

    /// <summary>The registry named <paramref name="name"/> when it is on, or null.</summary>
    public RegistryClient? Find(string? name)
    {
        if (name is null)
        {
            return null;
        }

        var normalized = NormalizeLegacyName(name);
        return Clients.FirstOrDefault(client => client.Name.Equals(normalized, StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizeLegacyName(string name) =>
        name.Equals("tazel-portal", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("portal", StringComparison.OrdinalIgnoreCase)
            ? ModuleResolution.PortalRegistry
            : name;

    /// <summary>
    /// The registry <paramref name="group"/>:<paramref name="module"/> was locked to, or the first one asked for it when the
    /// lock names none. One that is gone, off, or no longer the one the group belongs to is an error.
    /// </summary>
    public RegistryClient ClientOf(string group, string module, string? registry) => registry is null
        ? AskedOf(group).FirstOrDefault()?.Client ?? throw new ProjectException($"{group}:{module} comes from no registry: {AskedFor(group)}")
        : Named(group, $"{group}:{module} is locked to the registry {registry}", registry, "; run tazel update to resolve it again");

    /// <summary>The names of the registries asked for a module of <paramref name="group"/> that names none.</summary>
    public string AskedFor(string group) => AskedOf(group) is { Count: > 0 } asked
        ? string.Join(", ", asked.Select(source => source.Client.Name))
        : "none, since each has Priority=0 or Enabled=False";

    /// <summary>
    /// The index of <paramref name="group"/>:<paramref name="module"/> from <c>vendor/</c>, else from the first registry that
    /// has it, with that registry; from <paramref name="pinned"/> alone when it is given. Null when no registry has the module.
    /// What is in <c>vendor/</c> came from <paramref name="locked"/>, the registry the lock names for the module.
    /// </summary>
    public async Task<(RegistryIndex Index, RegistryClient From)?> IndexAsync(
        string group, string module, string? pinned, string? locked, CancellationToken cancel)
    {
        List<RegistryClient> asked = pinned is null
            ? [.. AskedOf(group).Select(source => source.Client)]
            : [Named(group, $"{group}:{module} asks for the registry {pinned}", pinned, "")];
        if (_vendor is not null && asked.Count > 0 && await _vendor.IndexAsync(group, module, cancel).ConfigureAwait(false) is var (vendored, _))
        {
            var normalizedLocked = locked is null ? null : NormalizeLegacyName(locked);
            return (vendored, asked.Find(client => client.Name.Equals(normalizedLocked, StringComparison.OrdinalIgnoreCase)) ?? asked[0]);
        }

        var without = new List<string>();
        foreach (var client in asked)
        {
            if (_sources.Exists(source => source.Client == client && IsClosed(source.Entry)))
            {
                throw new ProjectException(ClosedPortalFiles.Says($"{group}:{module}", string.Join(", ", without)));
            }

            without.Add(client.Name);
            if (await client.IndexAsync(group, module, cancel).ConfigureAwait(false) is var (index, _))
            {
                return (index, client);
            }
        }

        return null;
    }

    /// <summary>
    /// The manifest of one version, from <c>vendor/</c> or else from <paramref name="registry"/>, the one it is locked to, with
    /// its path there and who has it.
    /// </summary>
    public async Task<(RegistryManifest Manifest, string Path, RegistryClient From)> ManifestAsync(
        string group, string module, NuGetVersion version, string? registry, CancellationToken cancel)
    {
        if (_vendor is not null && await _vendor.ManifestAsync(group, module, version, cancel).ConfigureAwait(false) is var (vendored, there, _))
        {
            return (vendored, there, _vendor);
        }

        var client = ClientOf(group, module, registry);
        return await client.ManifestAsync(group, module, version, cancel).ConfigureAwait(false) is var (manifest, path, _)
            ? (manifest, path, client)
            : throw new ProjectException($"{client.Shown} has no version {version} of {group}:{module}");
    }

    public void Dispose()
    {
        foreach (var source in _sources)
        {
            source.Client.Dispose();
        }

        _vendor?.Dispose();
    }

    private static bool IsChosenByItself(RegistrySource source) => source.Entry is { Enabled: true, Priority: > 0 };

    private List<RegistrySource> AskedOf(string group) => OwnerOf(group) is { } owner ? [owner] : _sources.FindAll(IsChosenByItself);

    // The registry called name, which must be on and not leave out the group.
    private RegistryClient Named(string group, string says, string name, string hint)
    {
        var normalized = NormalizeLegacyName(name);
        var client = Find(normalized) ?? throw new ProjectException(
            _sources.Exists(source => source.Client.Name.Equals(normalized, StringComparison.OrdinalIgnoreCase))
                ? $"{says}, which has Enabled=False in {TazelRegistriesFile.FileName}{hint}"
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
            : throw new ProjectException($"{group} comes from the registry {owner.Client.Name} alone, which has Enabled=False in " +
                TazelRegistriesFile.FileName);
    }

    private static bool Covers(string pattern, string group) => pattern.EndsWith(".*", StringComparison.Ordinal)
        ? group.StartsWith(pattern[..^2], StringComparison.Ordinal) && (group.Length == pattern.Length - 2 || group[pattern.Length - 2] == '.')
        : group == pattern;

    private static readonly AsyncLocal<Uri?> PortalTestOverride = new();

    /// <summary>
    /// Test-only hook redirecting the built-in <c>portal-registry</c> to a local loopback server without exposing an
    /// environment-variable override to production builds.
    /// </summary>
    internal static IDisposable OverridePortalForTests(string address)
    {
        var previous = PortalTestOverride.Value;
        PortalTestOverride.Value = new Uri(address.TrimEnd('/'));
        return new PortalOverrideScope(previous);
    }

    private sealed class PortalOverrideScope(Uri? previous) : IDisposable
    {
        public void Dispose() => PortalTestOverride.Value = previous;
    }

    private static bool IsClosed(RegistryEntry entry) => entry.IsBuiltIn && PortalTestOverride.Value is null;

    private static IReadOnlyList<Uri> MirrorsOf(RegistryEntry entry) =>
        entry.IsBuiltIn && PortalTestOverride.Value is { } testUri
            ? [testUri]
            : entry.Mirrors;
}

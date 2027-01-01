// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using NuGet.Versioning;
using Canonique.Tazel.Lock;
using Canonique.Tazel.Portal;
using Canonique.Tazel.Portal.RegistryProtocol;

namespace Canonique.Tazel.Project;

/// <summary>
/// The one resolution of a module's dependencies, for builds and <c>tazel modules resolve</c> alike: Z3 over a catalog
/// read from the registry's manifests, the existing <c>LOCK.sqlite3</c> and the local modules (Resolution.md §1, §6).
/// There is no other resolver (USER, 2026-12-03: no MVS).
/// </summary>
internal static class ModuleResolution
{
    /// <summary>The registry name the lock records for Tazel Portal Registry.</summary>
    public const string PortalRegistry = "portal-registry";

    /// <summary>The group the lock gives local modules.</summary>
    public const string LocalGroup = "local";

    // An archive SHA-256 not read yet: filled for the chosen versions only, after the solve.
    private const string Unread = "";

    /// <summary>The requests of a module's <c>MODULE.csx</c>, as the lock records them.</summary>
    public static List<LockRequest> Requests(LoadedModule module)
    {
        ArgumentNullException.ThrowIfNull(module);
        var list = new List<LockRequest>();
        foreach (var dependency in module.Globals.dependencies?.Items ?? [])
        {
            if (dependency.Portal is { } portal)
            {
                list.Add(new LockRequest(portal.Group, portal.Name, portal.Version, portal.Alias, portal.Registry));
            }
            else if (dependency.Local is { } local)
            {
                list.Add(new LockRequest(LocalGroup, local.Name, "0.0.0", local.Name, null));
            }
        }

        return list;
    }

    /// <summary>
    /// Resolves <paramref name="requests"/> of the root module: the indexes of every module they reach are read
    /// (from vendor/ first, then from the registries in priority order: <see cref="Registries"/>), each version a candidate with its dependencies as
    /// implications; the versions of <paramref name="existing"/> stay candidates, yanked or not; local modules carry the
    /// requests of their own <c>MODULE.csx</c> (<paramref name="locals"/>). Z3 chooses, and the archive SHA-256 of each
    /// chosen registry version is read from its manifest. With <paramref name="refresh"/> a yanked version of
    /// <paramref name="existing"/> is left for another one where that is possible.
    /// </summary>
    public static async Task<LockDocument> ResolveAsync(
        LoadedModule root,
        IReadOnlyList<LockRequest> requests,
        IReadOnlyDictionary<string, IReadOnlyList<LockRequest>> locals,
        LockDocument? existing,
        Registries registries,
        Version tazelVersion,
        CancellationToken cancel,
        bool refresh = false)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(requests);
        ArgumentNullException.ThrowIfNull(locals);
        ArgumentNullException.ThrowIfNull(registries);
        CheckAliases(requests);
        var catalog = new Dictionary<string, Dictionary<NuGetVersion, CandidateModuleVersion>>(StringComparer.Ordinal);
        if (existing is not null)
        {
            foreach (var module in existing.Modules)
            {
                if (NuGetVersion.TryParse(module.Version, out var version))
                {
                    var edges = existing.Edges.Where(e => e.FromGroup == module.Group && e.FromModule == module.Module).ToList();
                    Add(catalog, new CandidateModuleVersion(module.Group, module.Module, version, false, edges, module.SourceKind,
                        module.Registry, module.ArchiveSha256, module.ManifestSha256, module.LocalPath));
                }
            }
        }

        AddLocals(root, locals, catalog);
        var yanked = new Dictionary<string, RegistryIndexVersion>(StringComparer.Ordinal);
        await AddManifestsAsync(requests.Concat(locals.Values.SelectMany(list => list)), registries, catalog, yanked, cancel).ConfigureAwait(false);

        var definition = root.Globals.module!.Definition;
        var lockedKeys = existing?.Modules.Select(m => $"{m.Key}@{m.Version}").ToHashSet(StringComparer.Ordinal)
            ?? new HashSet<string>(StringComparer.Ordinal);
        var candidates = catalog.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<CandidateModuleVersion>)[.. kv.Value.Values], StringComparer.Ordinal);
        LockDocument Solve(IReadOnlySet<string> kept) => Z3ModuleResolver.Resolve(
            tazelVersion.ToString(3), definition.Group, definition.Name, definition.Version, requests, candidates, kept,
            Z3ModuleResolver.DefaultResourceLimit, Z3ModuleResolver.DefaultTimeoutMilliseconds);
        LockDocument document;
        try
        {
            try
            {
                document = Solve(refresh ? new HashSet<string>(StringComparer.Ordinal) : lockedKeys);
            }
            catch (ResolutionException) when (refresh && yanked.Count > 0)
            {
                // One of them has to stay, and only those that have to.
                document = Solve(lockedKeys);
                var kept = lockedKeys.Where(yanked.ContainsKey).ToHashSet(StringComparer.Ordinal);
                foreach (var key in kept.Order(StringComparer.Ordinal).ToList())
                {
                    kept.Remove(key);
                    try
                    {
                        document = Solve(kept);
                    }
                    catch (ResolutionException)
                    {
                        kept.Add(key);
                    }
                }
            }
        }
        catch (ResolutionException error)
        {
            throw new ProjectException($"the dependencies of {definition.Group}:{definition.Name} cannot be resolved: {error.Message}", error);
        }

        var modules = new List<LockModule>(document.Modules.Count);
        foreach (var module in document.Modules)
        {
            if (yanked.TryGetValue($"{module.Key}@{module.Version}", out var entry))
            {
                registries.SayYanked(module.Key, entry);
            }

            modules.Add(module.SourceKind == "registry" && string.IsNullOrEmpty(module.ArchiveSha256)
                ? module with { ArchiveSha256 = RegistryClient.ArchiveOf((await registries.ManifestAsync(
                    module.Group, module.Module, NuGetVersion.Parse(module.Version), module.Registry, cancel).ConfigureAwait(false)).Manifest).Sha256 }
                : module);
        }

        return document with { Modules = modules };
    }

    /// <summary>
    /// The registry modules of <paramref name="document"/> as a build loads them: each under its alias, or its name.
    /// Two modules that would share a name are refused.
    /// </summary>
    public static List<ResolvedModule> Portal(LockDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var resolved = document.Modules.Where(m => m.SourceKind == "registry")
            .Select(m => new ResolvedModule(m.Alias ?? m.Module, m.Group, m.Module, NuGetVersion.Parse(m.Version))
            {
                Registry = m.Registry,
                LockedSha256 = m.ArchiveSha256,
            })
            .OrderBy(m => m.Key, StringComparer.Ordinal).ToList();
        var clash = resolved.GroupBy(m => m.Repository, StringComparer.Ordinal).FirstOrDefault(group => group.Count() > 1);
        return clash is null
            ? resolved
            : throw new ProjectException(
                $"{string.Join(" and ", clash.Select(m => m.Key))} would both be @{clash.Key}; give one of them an Alias");
    }

    private static void CheckAliases(IReadOnlyList<LockRequest> requests)
    {
        foreach (var group in requests.GroupBy(r => r.Key, StringComparer.Ordinal))
        {
            var names = group.Select(r => r.Alias ?? r.Module).Distinct(StringComparer.Ordinal).ToList();
            if (names.Count > 1)
            {
                throw new ProjectException($"{group.Key} is named twice, as @{names[0]} and @{names[1]}");
            }

            // Only the root pins registries (manifests carry none), so two pins of one module cannot both hold.
            var pins = group.Select(r => r.Registry).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (pins.Count > 1)
            {
                throw new ProjectException($"{group.Key} is pinned to two registries, {pins[0]} and {pins[1]}; keep one Registry");
            }
        }
    }

    private static void AddLocals(
        LoadedModule root, IReadOnlyDictionary<string, IReadOnlyList<LockRequest>> locals,
        Dictionary<string, Dictionary<NuGetVersion, CandidateModuleVersion>> catalog)
    {
        var declared = (root.Globals.dependencies?.Items ?? []).Select(d => d.Local).OfType<Dsl.Module.Prelude.LocalModuleSettings>()
            .ToDictionary(l => l.Name, StringComparer.Ordinal);
        foreach (var (name, own) in locals)
        {
            var sha = declared.TryGetValue(name, out var local)
                ? Sha256Of(Path.GetFullPath(local.Include, root.Root)) ?? local.Sha256 ?? new string('0', 64)
                : new string('0', 64);
            var edges = own.Select(r => new LockEdge(LocalGroup, name, r.Group, r.Module, r.VersionRange)).ToList();
            Add(catalog, new CandidateModuleVersion(LocalGroup, name, new NuGetVersion(0, 0, 0), false, edges, "local", null, sha, sha,
                local?.Include));
        }
    }

    // Breadth first from the requests: every version of every module reached, with its dependencies.
    private static async Task AddManifestsAsync(
        IEnumerable<LockRequest> requests, Registries registries,
        Dictionary<string, Dictionary<NuGetVersion, CandidateModuleVersion>> catalog, Dictionary<string, RegistryIndexVersion> yanked,
        CancellationToken cancel)
    {
        var pending = new Queue<(string Group, string Module, string Why)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pinned = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var request in requests.Where(r => r.Group != LocalGroup))
        {
            if (request.Registry is { } registry)
            {
                pinned[request.Key] = registry;
            }

            if (seen.Add(request.Key))
            {
                pending.Enqueue((request.Group, request.Module, "MODULE.csx"));
            }
        }

        while (pending.TryDequeue(out var next))
        {
            var key = $"{next.Group}:{next.Module}";
            var pin = pinned.GetValueOrDefault(key);
            var read = await registries.IndexAsync(
                next.Group, next.Module, pin, catalog.GetValueOrDefault(key)?.Values.FirstOrDefault()?.Registry, cancel).ConfigureAwait(false)
                ?? throw new ProjectException(pin is null
                    ? $"{next.Why}: no registry has the module {key} (asked: {registries.AskedFor(next.Group)})"
                    : $"{next.Why}: the registry {pin} has no module {key}");
            foreach (var entry in read.Index.Versions)
            {
                var version = NuGetVersion.Parse(entry.Version);
                if (entry.Yanked)
                {
                    yanked[$"{key}@{version.ToNormalizedString()}"] = entry;
                }

                var edges = new List<LockEdge>();
                foreach (var dependency in entry.Dependencies ?? [])
                {
                    edges.Add(new LockEdge(next.Group, next.Module, dependency.Group, dependency.Name, dependency.Version));
                    if (seen.Add($"{dependency.Group}:{dependency.Name}"))
                    {
                        pending.Enqueue((dependency.Group, dependency.Name, $"{key} {entry.Version}"));
                    }
                }

                // The index is authoritative over the lock (Resolution.md §6), but a locked version keeps its archive sum.
                var archive = catalog.TryGetValue(key, out var known) && known.TryGetValue(version, out var locked)
                    ? locked.ArchiveSha256
                    : Unread;
                Add(catalog, new CandidateModuleVersion(next.Group, next.Module, version, entry.Yanked, edges, "registry",
                    read.From.Name, archive, entry.Manifest.Sha256, null), replace: true);
            }
        }
    }

    private static void Add(
        Dictionary<string, Dictionary<NuGetVersion, CandidateModuleVersion>> catalog, CandidateModuleVersion candidate, bool replace = false)
    {
        if (!catalog.TryGetValue(candidate.Key, out var versions))
        {
            versions = [];
            catalog[candidate.Key] = versions;
        }

        if (replace || !versions.ContainsKey(candidate.Version))
        {
            versions[candidate.Version] = candidate;
        }
    }

    private static string? Sha256Of(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }
}

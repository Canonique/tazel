// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace Canonique.Tazel.CadreCeleste.FocusCeleste;

/// <summary>
/// Performs Focus Celeste in-place graph pruning using a transient compressed-sparse-row (CSR) reverse graph so no
/// reverse edges are retained in memory between builds.
/// </summary>
internal static class FocusPruner
{
    private const string FileKind = "file";
    private const string CodeKind = "code";

    /// <summary>
    /// Partitions <paramref name="nodes"/> into working set, active reverse closure, frontier, and pruned set;
    /// seals frontier nodes; evicts pruned nodes; extracts the compact <see cref="VerificationSet"/>; and compacts
    /// <paramref name="interner"/> when dead interned keys exceed 50% of total interned IDs.
    /// <para>
    /// A sealed node stands for everything behind it, so: only a node that is current is sealed, and one that is not is
    /// evicted, to be evaluated again; an input is never sealed, since it has nothing to drop and must see its changes; the
    /// files of <paramref name="tracked"/>, from earlier passes, stay in the verification set; and
    /// <paramref name="sealedHashes"/> gets the hash of every current node a sealed one may have read, by
    /// <see cref="SealedKeyOf"/>.
    /// </para>
    /// </summary>
    public static (FocusPlan Plan, VerificationSet VerificationSet) Prune(
        Dictionary<int, GraphEngine.NodeRecord> nodes,
        KeyInterner interner,
        WorkingSet workingSet,
        string? moduleRoot,
        VerificationSet tracked,
        Dictionary<ContentHash, ContentHash> sealedHashes)
    {
        var stopwatch = Stopwatch.StartNew();
        var paths = new FocusPaths(moduleRoot);
        if (!workingSet.IsActive || nodes.Count == 0)
        {
            stopwatch.Stop();
            var emptyPlan = new FocusPlan(
                workingSet,
                ActiveCount: nodes.Count,
                FrontierCount: 0,
                PrunedCount: 0,
                VerificationSetCount: 0,
                ActiveDirectories: [],
                FrontierDependencies: new Dictionary<NodeKey, IReadOnlyList<NodeKey>>(),
                Elapsed: stopwatch.Elapsed,
                CompactedInterner: false);
            return (emptyPlan, VerificationSet.Empty);
        }

        var idBound = interner.Count;
        var (offsets, rdeps) = BuildTransientCsr(nodes, idBound);
        var active = FindActiveSet(nodes, interner, workingSet, paths, offsets, rdeps);
        var outdated = FindOutdated(nodes, offsets, rdeps);
        var (frontier, frontierDepsById, activeCount, activeDirs) = DiscoverFrontier(nodes, interner, moduleRoot, idBound, active);
        var toRemove = SealFrontier(nodes, active, frontier, outdated);
        var verificationSet = Track(nodes, interner, workingSet, paths, tracked);
        // What a sealed node may have read: the evicted nodes, and the inputs at the frontier, which stay.
        foreach (var (id, node) in nodes.Where(entry => !active[entry.Key] && !entry.Value.IsFrontier && !outdated[entry.Key]))
        {
            sealedHashes[SealedKeyOf(interner.GetKey(id))] = node.Hash;
        }

        foreach (var prunedId in toRemove)
        {
            frontierDepsById.Remove(prunedId);
            nodes.Remove(prunedId);
        }

        var frontierDependencies = MaterializeFrontierDependencies(interner, frontierDepsById);

        // Compact KeyInterner when dead interned keys exceed 50% of total interned IDs.
        var compacted = false;
        var deadKeys = interner.Count - nodes.Count;
        if (interner.Count > 0 && deadKeys * 2 > interner.Count)
        {
            CompactEngine(nodes, interner);
            compacted = true;
        }

        stopwatch.Stop();
        var plan = new FocusPlan(
            workingSet,
            ActiveCount: activeCount,
            FrontierCount: frontierDependencies.Count,
            PrunedCount: toRemove.Count,
            VerificationSetCount: verificationSet.Count,
            ActiveDirectories: [.. activeDirs],
            FrontierDependencies: frontierDependencies,
            Elapsed: stopwatch.Elapsed,
            CompactedInterner: compacted);
        return (plan, verificationSet);
    }

    private static BitArray FindActiveSet(
        Dictionary<int, GraphEngine.NodeRecord> nodes,
        KeyInterner interner,
        WorkingSet workingSet,
        FocusPaths paths,
        int[] offsets,
        int[] rdeps) =>
        WithDependents(
            nodes.Where(entry => entry.Value.IsInput && FileNamesOf(interner.GetKey(entry.Key), paths).Any(workingSet.ContainsName))
                .Select(entry => entry.Key),
            offsets,
            rdeps);

    // The nodes that are not known to be current: an input that is unknown, a node with a dependency that changed since or
    // is not in the graph, and what depends on them.
    private static BitArray FindOutdated(Dictionary<int, GraphEngine.NodeRecord> nodes, int[] offsets, int[] rdeps) =>
        WithDependents(
            nodes.Values.Where(node => IsOutdated(nodes, node)).Select(node => node.Id),
            offsets,
            rdeps);

    private static bool IsOutdated(Dictionary<int, GraphEngine.NodeRecord> nodes, GraphEngine.NodeRecord node)
    {
        foreach (var id in node.Dependencies)
        {
            if (!nodes.TryGetValue(id, out var dependency) || dependency.ChangedAt > node.VerifiedAt)
            {
                return true;
            }
        }

        return node.Unknown;
    }

    private static BitArray WithDependents(IEnumerable<int> seeds, int[] offsets, int[] rdeps)
    {
        var active = new BitArray(offsets.Length - 1);
        var queue = new Queue<int>();
        foreach (var id in seeds)
        {
            active[id] = true;
            queue.Enqueue(id);
        }

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            var start = offsets[current];
            var end = offsets[current + 1];
            for (var i = start; i < end; i++)
            {
                var parentId = rdeps[i];
                if (!active[parentId])
                {
                    active[parentId] = true;
                    queue.Enqueue(parentId);
                }
            }
        }

        return active;
    }

    private static (BitArray Frontier, Dictionary<int, List<int>> FrontierDepsById, int ActiveCount, SortedSet<string> ActiveDirs)
        DiscoverFrontier(
            Dictionary<int, GraphEngine.NodeRecord> nodes,
            KeyInterner interner,
            string? moduleRoot,
            int idBound,
            BitArray active)
    {
        var frontier = new BitArray(idBound);
        var frontierDepsById = new Dictionary<int, List<int>>();
        var activeCount = 0;
        var activeDirs = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var (id, node) in nodes)
        {
            if (!active[id])
            {
                continue;
            }

            activeCount++;
            if (TryDirectoryOf(interner.GetKey(id), moduleRoot) is { } dir)
            {
                activeDirs.Add(dir);
            }

            RecordFrontierEdges(nodes, idBound, active, frontier, frontierDepsById, id, node.Dependencies);
        }

        return (frontier, frontierDepsById, activeCount, activeDirs);
    }

    private static void RecordFrontierEdges(
        Dictionary<int, GraphEngine.NodeRecord> nodes,
        int idBound,
        BitArray active,
        BitArray frontier,
        Dictionary<int, List<int>> frontierDepsById,
        int parentId,
        int[] dependencies)
    {
        foreach (var depId in dependencies)
        {
            if (depId < idBound && !active[depId] && nodes.ContainsKey(depId))
            {
                frontier[depId] = true;
                if (!frontierDepsById.TryGetValue(depId, out var callers))
                {
                    callers = [];
                    frontierDepsById[depId] = callers;
                }

                callers.Add(parentId);
            }
        }
    }

    // Seals the current evaluated nodes of the frontier, and returns the nodes to evict.
    private static List<int> SealFrontier(
        Dictionary<int, GraphEngine.NodeRecord> nodes, BitArray active, BitArray frontier, BitArray outdated)
    {
        var toRemove = new List<int>();
        foreach (var (id, node) in nodes)
        {
            if (active[id] || (frontier[id] && node.IsInput))
            {
                continue;
            }

            if (frontier[id] && !outdated[id])
            {
                node.IsFrontier = true;
                node.Dependencies = [];
                continue;
            }

            toRemove.Add(id);
        }

        return toRemove;
    }

    /// <summary>
    /// <paramref name="tracked"/> with every name of a file of the graph by which an event must not pass unnoticed: all but
    /// the name in the working set that the file's own node goes by, whose events update that node.
    /// </summary>
    public static VerificationSet Track(
        Dictionary<int, GraphEngine.NodeRecord> nodes, KeyInterner interner, WorkingSet workingSet, FocusPaths paths,
        VerificationSet tracked)
    {
        var found = new List<string>(tracked.Paths);
        foreach (var id in nodes.Where(entry => entry.Value.IsInput).Select(entry => entry.Key))
        {
            var names = FileNamesOf(interner.GetKey(id), paths);
            found.AddRange(names.Where((name, index) => index > 0 || !workingSet.ContainsName(name)));
        }

        return VerificationSet.Create(found);
    }

    private static IReadOnlyList<string> FileNamesOf(NodeKey key, FocusPaths paths) =>
        IsFile(key) ? paths.NamesOf(key.Name) : [];

    // The nodes named by a file, whose bytes or whose code they stand for.
    private static bool IsFile(NodeKey key) => key.Kind is FileKind or CodeKind;

    /// <summary>The name <paramref name="key"/> has among the hashes of evicted nodes, which hold no strings.</summary>
    public static ContentHash SealedKeyOf(NodeKey key) => ContentHash.FromString($"{key.Kind}\0{key.Name}");

    private static Dictionary<NodeKey, IReadOnlyList<NodeKey>> MaterializeFrontierDependencies(
        KeyInterner interner,
        Dictionary<int, List<int>> frontierDepsById)
    {
        var result = new Dictionary<NodeKey, IReadOnlyList<NodeKey>>(frontierDepsById.Count);
        foreach (var (frontierId, callerIds) in frontierDepsById)
        {
            var frontierKey = interner.GetKey(frontierId);
            result[frontierKey] = callerIds
                .Select(interner.GetKey)
                .OrderBy(key => key.ToString(), StringComparer.Ordinal)
                .ToArray();
        }

        return result;
    }

    private static (int[] Offsets, int[] RDeps) BuildTransientCsr(Dictionary<int, GraphEngine.NodeRecord> nodes, int idBound)
    {
        var counts = new int[idBound];
        var totalEdges = 0;
        foreach (var node in nodes.Values)
        {
            foreach (var depId in node.Dependencies)
            {
                if (depId < idBound)
                {
                    counts[depId]++;
                    totalEdges++;
                }
            }
        }

        var offsets = new int[idBound + 1];
        for (var i = 0; i < idBound; i++)
        {
            offsets[i + 1] = offsets[i] + counts[i];
        }

        var rdeps = new int[totalEdges];
        var writeCursor = new int[idBound];
        Array.Copy(offsets, writeCursor, idBound);
        foreach (var (parentId, node) in nodes)
        {
            foreach (var depId in node.Dependencies)
            {
                if (depId < idBound)
                {
                    rdeps[writeCursor[depId]++] = parentId;
                }
            }
        }

        return (offsets, rdeps);
    }

    private static void CompactEngine(Dictionary<int, GraphEngine.NodeRecord> nodes, KeyInterner interner)
    {
        var liveIds = new HashSet<int>(nodes.Keys);
        foreach (var node in nodes.Values)
        {
            foreach (var depId in node.Dependencies)
            {
                liveIds.Add(depId);
            }
        }

        var remap = interner.Compact(liveIds);
        var rebuilt = new List<GraphEngine.NodeRecord>(nodes.Count);
        foreach (var node in nodes.Values)
        {
            var newId = remap[node.Id];
            var newDeps = node.Dependencies.Length == 0 ? [] : new int[node.Dependencies.Length];
            for (var i = 0; i < node.Dependencies.Length; i++)
            {
                newDeps[i] = remap[node.Dependencies[i]];
            }

            rebuilt.Add(new GraphEngine.NodeRecord
            {
                Id = newId,
                IsInput = node.IsInput,
                Unknown = node.Unknown,
                Value = node.Value,
                ValuePresent = node.ValuePresent,
                Error = node.Error,
                Hash = node.Hash,
                ChangedAt = node.ChangedAt,
                VerifiedAt = node.VerifiedAt,
                Dependencies = newDeps,
                Stamp = node.Stamp,
                Evaluated = node.Evaluated,
                IsFrontier = node.IsFrontier,
            });
        }

        nodes.Clear();
        foreach (var record in rebuilt)
        {
            nodes[record.Id] = record;
        }
    }

    private static string? TryDirectoryOf(NodeKey key, string? moduleRoot)
    {
        if (!IsFile(key))
        {
            return null;
        }

        var normalized = WorkingSet.TryNormalizeRelative(key.Name, moduleRoot);
        if (normalized is null)
        {
            return null;
        }

        var slash = normalized.LastIndexOf('/');
        return slash < 0 ? "." : normalized[..slash];
    }
}

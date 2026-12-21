// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace Progmasoft.Tazel.CadreCeleste.FocusCeleste;

/// <summary>
/// Performs Focus Celeste in-place graph pruning using a transient compressed-sparse-row (CSR) reverse graph so no
/// reverse edges are retained in memory between builds.
/// </summary>
internal static class FocusPruner
{
    private const string FileKind = "file";

    /// <summary>
    /// Partitions <paramref name="nodes"/> into working set, active reverse closure, frontier, and pruned set;
    /// seals frontier nodes; evicts pruned nodes; extracts the compact <see cref="VerificationSet"/>; and compacts
    /// <paramref name="interner"/> when dead interned keys exceed 50% of total interned IDs.
    /// </summary>
    public static (FocusPlan Plan, VerificationSet VerificationSet) Prune(
        Dictionary<int, GraphEngine.NodeRecord> nodes,
        KeyInterner interner,
        WorkingSet workingSet,
        string? moduleRoot)
    {
        var stopwatch = Stopwatch.StartNew();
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
        var active = FindActiveSet(nodes, interner, workingSet, moduleRoot, idBound, offsets, rdeps);
        var (frontier, frontierDepsById, activeCount, activeDirs) = DiscoverFrontier(nodes, interner, moduleRoot, idBound, active);
        var (frontierCount, toRemove, verificationPaths) = SealFrontierAndCollectPruned(nodes, interner, moduleRoot, active, frontier);
        var frontierDependencies = MaterializeFrontierDependencies(interner, frontierDepsById);

        foreach (var prunedId in toRemove)
        {
            nodes.Remove(prunedId);
        }

        // Compact KeyInterner when dead interned keys exceed 50% of total interned IDs.
        var compacted = false;
        var deadKeys = interner.Count - nodes.Count;
        if (interner.Count > 0 && deadKeys * 2 > interner.Count)
        {
            CompactEngine(nodes, interner);
            compacted = true;
        }

        var verificationSet = VerificationSet.Create(verificationPaths);
        stopwatch.Stop();
        var plan = new FocusPlan(
            workingSet,
            ActiveCount: activeCount,
            FrontierCount: frontierCount,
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
        string? moduleRoot,
        int idBound,
        int[] offsets,
        int[] rdeps)
    {
        var active = new BitArray(idBound);
        var queue = new Queue<int>();
        foreach (var (id, node) in nodes)
        {
            if (node.IsInput && IsWorkingSetInput(interner.GetKey(id), workingSet, moduleRoot))
            {
                active[id] = true;
                queue.Enqueue(id);
            }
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

    private static (int FrontierCount, List<int> ToRemove, List<string> VerificationPaths) SealFrontierAndCollectPruned(
        Dictionary<int, GraphEngine.NodeRecord> nodes,
        KeyInterner interner,
        string? moduleRoot,
        BitArray active,
        BitArray frontier)
    {
        var verificationPaths = new List<string>();
        var toRemove = new List<int>();
        var frontierCount = 0;
        foreach (var (id, node) in nodes)
        {
            if (active[id])
            {
                continue;
            }

            if (frontier[id])
            {
                frontierCount++;
                node.IsFrontier = true;
                node.Dependencies = [];
                continue;
            }

            toRemove.Add(id);
            if (node.IsInput && TryCanonicalFilePath(interner.GetKey(id), moduleRoot) is { } canonical)
            {
                verificationPaths.Add(canonical);
            }
        }

        return (frontierCount, toRemove, verificationPaths);
    }

    private static string? TryCanonicalFilePath(NodeKey key, string? moduleRoot) =>
        string.Equals(key.Kind, FileKind, StringComparison.Ordinal)
            ? WorkingSet.TryNormalizeRelative(key.Name, moduleRoot)
            : null;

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

    private static bool IsWorkingSetInput(NodeKey key, WorkingSet workingSet, string? moduleRoot) =>
        string.Equals(key.Kind, FileKind, StringComparison.Ordinal) && workingSet.ContainsPath(key.Name, moduleRoot);

    private static string? TryDirectoryOf(NodeKey key, string? moduleRoot)
    {
        if (!string.Equals(key.Kind, FileKind, StringComparison.Ordinal))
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

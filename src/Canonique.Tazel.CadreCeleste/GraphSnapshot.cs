// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Canonique.Tazel.CadreCeleste.FocusCeleste;

namespace Canonique.Tazel.CadreCeleste;

/// <summary>Snapshot of a single node in the Cadre Celeste graph.</summary>
public sealed record GraphNodeSnapshot(
    NodeKey Key,
    bool IsInput,
    long ChangedAt,
    long VerifiedAt,
    ContentHash Hash,
    bool HasValue,
    string? ErrorMessage,
    IReadOnlyList<NodeKey> Dependencies,
    string? Stamp = null)
{
    /// <summary>
    /// Whether Focus Celeste sealed the node: its dependencies were dropped, so <see cref="Dependencies"/> is empty without
    /// saying that it has none. Such a node is never stored or restored.
    /// </summary>
    public bool IsFrontier { get; init; }
}

/// <summary>Point-in-time introspection snapshot of a <see cref="GraphEngine"/>.</summary>
public sealed record GraphSnapshot(
    long Revision,
    long GreenHits,
    long RedEvaluations,
    long PrunedEvaluations,
    IReadOnlyList<GraphNodeSnapshot> Nodes)
{
    /// <summary>
    /// What the owner of the graph keeps with it, such as when each command started; saved and loaded as text, and not
    /// read by the engine.
    /// </summary>
    public IReadOnlyDictionary<string, string> Extra { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>
    /// The generation of the store file this snapshot was loaded from, new with every save; zero for one not loaded. An
    /// incremental save over a baseline needs the file to still be of the baseline's generation.
    /// </summary>
    public long Generation { get; init; }

    /// <summary>Active Focus Celeste plan at the time of the snapshot, or null when unfocused.</summary>
    public FocusPlan? Focus { get; init; }

    /// <summary>Formats the snapshot according to a <c>tazel dump --cadre-celeste=&lt;view&gt;</c> mode.</summary>
    public string Format(string view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return view.ToLowerInvariant() switch
        {
            "summary" => FormatSummary(),
            "count" => FormatCounts(),
            "deps" => FormatDeps(),
            "rdeps" => FormatReverseDeps(),
            "value" => FormatValues(),
            "active-dirs" => FormatActiveDirs(),
            "active-dirs-frontier-deps" => FormatActiveDirsFrontierDeps(),
            _ => FormatSummary(),
        };
    }

    private string FormatSummary()
    {
        var baseSummary =
            $"revision: {Revision}\nnodes:    {Nodes.Count}\ngreen:    {GreenHits} (in the last command)\nred:      {RedEvaluations} (in the last command)\npruned:   {PrunedEvaluations} (in the last command)";
        if (Focus is not { WorkingSet.IsActive: true } focus)
        {
            return baseSummary;
        }

        var mode = focus.WorkingSet.Mode.ToString().ToLowerInvariant();
        var strict = focus.WorkingSet.Strict ? " strict" : "";
        return baseSummary +
            $"\nfocus:    mode={mode}{strict} active={focus.ActiveCount} frontier={focus.FrontierCount} pruned={focus.PrunedCount} verification={focus.VerificationSetCount}";
    }

    private string FormatActiveDirs()
    {
        if (Focus is not { WorkingSet.IsActive: true } focus)
        {
            return "focus celeste: inactive";
        }

        var sb = new StringBuilder();
        var mode = focus.WorkingSet.Mode.ToString().ToLowerInvariant();
        var strict = focus.WorkingSet.Strict ? " strict" : "";
        sb.AppendLine(CultureInfo.InvariantCulture, $"focus celeste: mode={mode}{strict}");
        sb.AppendLine("working-set:");
        foreach (var entry in focus.WorkingSet.Entries)
        {
            sb.AppendLine($"  {entry}");
        }

        sb.AppendLine("active-dirs:");
        foreach (var dir in focus.ActiveDirectories)
        {
            sb.AppendLine($"  {dir}");
        }

        return sb.ToString().TrimEnd();
    }

    private string FormatActiveDirsFrontierDeps()
    {
        if (Focus is not { WorkingSet.IsActive: true } focus)
        {
            return "focus celeste: inactive";
        }

        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"active={focus.ActiveCount} frontier={focus.FrontierCount} pruned={focus.PrunedCount} verification={focus.VerificationSetCount}");
        foreach (var (frontierKey, callers) in focus.FrontierDependencies.OrderBy(pair => pair.Key.ToString(), StringComparer.Ordinal))
        {
            sb.AppendLine($"{frontierKey} <- [{string.Join(", ", callers)}]");
        }

        return sb.ToString().TrimEnd();
    }

    private string FormatCounts()
    {
        var sb = new StringBuilder();
        foreach (var group in Nodes.GroupBy(n => n.Key.Kind, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"{group.Key}: {group.Count()}");
        }

        return sb.ToString().TrimEnd();
    }

    private string FormatDeps()
    {
        var sb = new StringBuilder();
        foreach (var node in Nodes.OrderBy(n => n.Key.ToString(), StringComparer.Ordinal))
        {
            sb.AppendLine($"{node.Key} -> [{string.Join(", ", node.Dependencies)}]");
        }

        return sb.ToString().TrimEnd();
    }

    private string FormatReverseDeps()
    {
        var reverse = new Dictionary<NodeKey, List<NodeKey>>();
        foreach (var node in Nodes)
        {
            reverse.TryAdd(node.Key, []);
            foreach (var dep in node.Dependencies)
            {
                if (!reverse.TryGetValue(dep, out var list))
                {
                    list = [];
                    reverse[dep] = list;
                }

                list.Add(node.Key);
            }
        }

        var sb = new StringBuilder();
        foreach (var (key, callers) in reverse.OrderBy(pair => pair.Key.ToString(), StringComparer.Ordinal))
        {
            sb.AppendLine($"{key} <- [{string.Join(", ", callers.OrderBy(c => c.ToString(), StringComparer.Ordinal))}]");
        }

        return sb.ToString().TrimEnd();
    }

    private string FormatValues()
    {
        var sb = new StringBuilder();
        foreach (var node in Nodes.OrderBy(n => n.Key.ToString(), StringComparer.Ordinal))
        {
            var state = node.ErrorMessage is not null ? $"error({node.ErrorMessage})" : node.HasValue ? $"hash={node.Hash}" : $"evicted(hash={node.Hash})";
            sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"{node.Key}: changed@{node.ChangedAt} verified@{node.VerifiedAt} {state}");
        }

        return sb.ToString().TrimEnd();
    }
}

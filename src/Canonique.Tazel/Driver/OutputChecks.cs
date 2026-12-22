// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Canonique.Tazel.Driver;

/// <summary>
/// The checks of the outputs of a build, made before any action runs (Next.md §14.1.1): no two actions write the same
/// file, no two outputs differ only in case, no output lies inside another output, and nothing is read or written
/// through the <see cref="OutputLayout.Alias"/>.
/// </summary>
internal static class OutputChecks
{
    /// <summary>
    /// What is wrong with the outputs of <paramref name="goals"/> and the actions they need, one sentence each, naming
    /// the actions; empty when nothing is.
    /// </summary>
    public static IReadOnlyList<string> Problems(IEnumerable<BuildAction> goals, OutputLayout layout)
    {
        ArgumentNullException.ThrowIfNull(goals);
        ArgumentNullException.ThrowIfNull(layout);
        var actions = Closure(goals);
        var problems = new List<string>();

        // Case is compared everywhere, not only on file systems that ignore it, so a module builds alike on every host.
        var exact = new Dictionary<string, BuildAction>(StringComparer.Ordinal);
        var folded = new Dictionary<string, (string Path, BuildAction Action)>(StringComparer.OrdinalIgnoreCase);
        foreach (var action in actions)
        {
            foreach (var output in action.Outputs.Select(action.Full))
            {
                if (exact.TryGetValue(output, out var other))
                {
                    if (!ReferenceEquals(other, action))
                    {
                        problems.Add($"{Name(other)} and {Name(action)} both write {Show(layout, output)}");
                    }

                    continue;
                }

                exact[output] = action;
                if (folded.TryGetValue(output, out var twin))
                {
                    problems.Add($"{Name(twin.Action)} writes {Show(layout, twin.Path)} and {Name(action)} writes " +
                        $"{Show(layout, output)}, which differ only in case");
                    continue;
                }

                folded[output] = (output, action);
            }
        }

        foreach (var (output, action) in exact)
        {
            for (var parent = Path.GetDirectoryName(output); parent is not null; parent = Path.GetDirectoryName(parent))
            {
                if (folded.TryGetValue(parent, out var outer))
                {
                    problems.Add($"{Name(action)} writes {Show(layout, output)} inside {Show(layout, outer.Path)}, " +
                        $"an output of {Name(outer.Action)}");
                    break;
                }
            }
        }

        var alias = layout.Full(layout.Alias);
        foreach (var action in actions)
        {
            foreach (var (path, verb) in action.Inputs.Select(input => (input, "reads"))
                .Concat(action.Outputs.Select(output => (output, "writes"))))
            {
                var full = action.Full(path);
                if (full.Equals(alias, StringComparison.OrdinalIgnoreCase)
                    || full.StartsWith(alias + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    problems.Add($"{Name(action)} {verb} {Show(layout, full)} through {OutputLayout.AliasName}, which " +
                        $"is for people and scripts only; name {Show(layout, layout.Full(layout.OutRoot))} instead");
                }
            }
        }

        return problems;
    }

    /// <summary><paramref name="goals"/> and every action they need, each once.</summary>
    private static List<BuildAction> Closure(IEnumerable<BuildAction> goals)
    {
        var seen = new HashSet<BuildAction>(ReferenceEqualityComparer.Instance);
        var order = new List<BuildAction>();
        var pending = new Stack<BuildAction>(goals);
        while (pending.TryPop(out var action))
        {
            if (!seen.Add(action))
            {
                continue;
            }

            order.Add(action);
            foreach (var prerequisite in action.Prerequisites)
            {
                pending.Push(prerequisite);
            }
        }

        return order;
    }

    private static string Name(BuildAction action) => $"\"{action.Description}\"";

    private static string Show(OutputLayout layout, string full) =>
        Path.GetRelativePath(layout.MainRoot, full).Replace('\\', '/');
}

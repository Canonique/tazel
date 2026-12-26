// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;

namespace Canonique.Tazel.Driver;

/// <summary>
/// The graphs the daemon keeps between commands, by their file, so that a command does not read a whole graph from the
/// disk first. Off in a process that runs one command.
/// </summary>
internal static class WarmGraphs
{
    /// <summary>How many graphs are kept: one for each module somebody works on, and not every module there is.</summary>
    internal const int Capacity = 4;

    private static readonly System.Threading.Lock Gate = new();

    // The one used last is at the end.
    private static readonly List<(string Path, ActionGraph Graph)> Kept = [];
    private static bool _on;

    /// <summary>Whether graphs are kept; turning it off forgets them.</summary>
    public static bool On
    {
        get
        {
            lock (Gate)
            {
                return _on;
            }
        }

        set
        {
            lock (Gate)
            {
                _on = value;
                Kept.Clear();
            }
        }
    }

    /// <summary>
    /// Takes the graph of <paramref name="path"/> out, or returns null. The command gives it back when it has saved it, so
    /// one that failed in the middle leaves nothing behind.
    /// </summary>
    public static ActionGraph? Take(string path)
    {
        lock (Gate)
        {
            var at = Kept.FindIndex(entry => string.Equals(entry.Path, path, StringComparison.Ordinal));
            if (at < 0)
            {
                return null;
            }

            var graph = Kept[at].Graph;
            Kept.RemoveAt(at);
            return graph;
        }
    }

    /// <summary>Keeps <paramref name="graph"/> for the next command, in place of the one used longest ago.</summary>
    public static void Give(string path, ActionGraph graph)
    {
        lock (Gate)
        {
            if (!_on)
            {
                return;
            }

            Kept.RemoveAll(entry => string.Equals(entry.Path, path, StringComparison.Ordinal));
            Kept.Add((path, graph));
            if (Kept.Count > Capacity)
            {
                Kept.RemoveAt(0);
            }
        }
    }
}

// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;

namespace Canonique.Tazel.Runtime;

/// <summary>Keeps Tazel from writing through a symbolic link that somebody else put in its way.</summary>
internal static class OwnPaths
{
    /// <summary>
    /// Refuses <paramref name="path"/> when it is a symbolic link or a junction, or when a directory between it and the
    /// nearest of <paramref name="roots"/> is one: a cloned project could lead a file of its own elsewhere. What lies above
    /// a root is the user's own affair. <c>/home</c> is a link on some systems, and <c>/var</c> on macOS.
    /// </summary>
    /// <exception cref="IOException">There is such a link.</exception>
    public static void RejectLinks(string path, params string[] roots)
    {
        var full = Path.GetFullPath(path);
        // Of the roots above the file the nearest has the longest path. Without any, only the file itself counts.
        var nearest = roots.Select(Path.GetFullPath).Where(root => IsBelow(full, root)).MaxBy(root => root.Length)
            ?? Path.GetFullPath(Path.Combine(full, ".."));
        var current = nearest;
        foreach (var part in Path.GetRelativePath(nearest, full).Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, part);
            // By the target and not by the attribute: on Windows a Unix socket is a reparse point as well.
            if (new FileInfo(current).LinkTarget is not null)
            {
                throw new IOException($"refusing to use '{full}', because '{current}' is a symbolic link");
            }
        }
    }

    private static bool IsBelow(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative != "." && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
            !Path.IsPathRooted(relative);
    }
}

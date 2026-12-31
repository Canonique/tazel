// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;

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
    public static void RejectLinks(string path, params ReadOnlySpan<string> roots)
    {
        var full = Path.GetFullPath(path);
        var nearest = Path.GetDirectoryName(full) ?? full;
        var found = false;
        foreach (var root in roots)
        {
            var candidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            if (IsBelow(full, candidate) && (!found || candidate.Length > nearest.Length))
            {
                (nearest, found) = (candidate, true);
            }
        }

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

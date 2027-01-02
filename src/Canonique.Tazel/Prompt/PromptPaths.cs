// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;

namespace Canonique.Tazel.Prompt;

/// <summary>The paths that <c>:cd</c> takes.</summary>
internal static class PromptPaths
{
    /// <summary>The full path of <paramref name="path"/> seen from <paramref name="directory"/>, where <c>~</c> is the home; empty for an empty one.</summary>
    public static string Of(string path, string directory)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Length == 0)
        {
            return "";
        }

        var isInHome = path[0] == '~' && (path.Length == 1 || path[1] == '/' || path[1] == Path.DirectorySeparatorChar);
        var to = isInHome ? Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[1..]) : path;
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(to, directory));
    }
}

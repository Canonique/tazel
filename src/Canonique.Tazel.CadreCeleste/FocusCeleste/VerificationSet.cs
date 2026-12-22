// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;

namespace Canonique.Tazel.CadreCeleste.FocusCeleste;

/// <summary>
/// Compact set of canonical module-relative file paths and watched directory prefixes belonging to the pruned
/// subgraph or to its boundary, enabling fast external-edit intersection checks without retaining pruned nodes or
/// edges. A file outside the module is named by its absolute path (see <see cref="FocusPaths"/>).
/// </summary>
public sealed class VerificationSet
{
    /// <summary>An empty verification set.</summary>
    public static VerificationSet Empty { get; } = new(
        new HashSet<string>(StringComparer.Ordinal),
        new HashSet<string>(StringComparer.Ordinal));

    private readonly HashSet<string> _paths;
    private readonly HashSet<string> _directories;

    private VerificationSet(HashSet<string> paths, HashSet<string> directories)
    {
        _paths = paths;
        _directories = directories;
    }

    /// <summary>Number of file paths tracked in this verification set.</summary>
    public int Count => _paths.Count;

    /// <summary>Canonical module-relative file paths in the pruned subgraph.</summary>
    public IReadOnlyCollection<string> Paths => _paths;

    /// <summary>Ancestor directory prefixes of all tracked file paths.</summary>
    public IReadOnlyCollection<string> DirectoryPrefixes => _directories;

    /// <summary>Builds an immutable <see cref="VerificationSet"/> from canonical module-relative file paths.</summary>
    public static VerificationSet Create(IEnumerable<string> canonicalPaths)
    {
        ArgumentNullException.ThrowIfNull(canonicalPaths);
        var paths = new HashSet<string>(StringComparer.Ordinal);
        var directories = new HashSet<string>(StringComparer.Ordinal);

        foreach (var path in canonicalPaths)
        {
            if (string.IsNullOrEmpty(path) || !paths.Add(path))
            {
                continue;
            }

            var slash = path.LastIndexOf('/');
            while (slash > 0)
            {
                var dir = path[..slash];
                if (!directories.Add(dir))
                {
                    break;
                }

                slash = dir.LastIndexOf('/');
            }

            directories.Add("");
        }

        return paths.Count == 0 ? Empty : new VerificationSet(paths, directories);
    }

    /// <summary>Whether <paramref name="canonicalPath"/> matches a pruned file or an ancestor directory of one.</summary>
    public bool IntersectsPath(string canonicalPath)
    {
        if (_paths.Count == 0 || canonicalPath is null)
        {
            return false;
        }

        return _paths.Contains(canonicalPath) || _directories.Contains(canonicalPath);
    }

    /// <summary>Whether any pruned file resides inside <paramref name="canonicalDirectory"/>.</summary>
    public bool IntersectsDirectory(string canonicalDirectory)
    {
        if (_paths.Count == 0 || canonicalDirectory is null)
        {
            return false;
        }

        return canonicalDirectory.Length == 0 || _directories.Contains(canonicalDirectory);
    }
}

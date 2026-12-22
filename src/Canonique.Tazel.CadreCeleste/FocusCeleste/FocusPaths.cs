// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;

namespace Canonique.Tazel.CadreCeleste.FocusCeleste;

/// <summary>
/// The names of files for Focus Celeste, the same for a node of the graph and for an event of the watcher: relative to
/// the module root with <c>/</c>, or absolute for a file outside the module. A path that leads through symbolic links has
/// two names, as it is written and where it leads, because a watcher may report either. Everything is looked up once per
/// instance, so an instance serves one pass or one batch of events and is not kept.
/// </summary>
internal sealed class FocusPaths
{
    // As many links as Linux follows in one path before it calls them a loop.
    private const int MostLinks = 40;

    private readonly string? _root;
    private readonly string? _resolvedRoot;
    private readonly Dictionary<string, (string Path, bool Exists)> _directories = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<string>> _names = new(StringComparer.Ordinal);

    public FocusPaths(string? moduleRoot)
    {
        if (moduleRoot is not null)
        {
            _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(moduleRoot));
            _resolvedRoot = Resolve(_root, MostLinks);
        }
    }

    /// <summary>
    /// The names of <paramref name="path"/>, the one it is written by first. Without a module root nothing is looked up:
    /// the only name is the relative path itself.
    /// </summary>
    public IReadOnlyList<string> NamesOf(string path)
    {
        if (!_names.TryGetValue(path, out var names))
        {
            names = Find(path);
            _names[path] = names;
        }

        return names;
    }

    private string[] Find(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return [];
        }

        if (_root is null)
        {
            return WorkingSet.TryNormalizeRelative(path) is { } relative ? [relative] : [];
        }

        var full = Path.GetFullPath(Path.Combine(_root, path.Trim()));
        var written = NameOf(full, _root);
        var leadsTo = NameOf(Resolve(full, MostLinks), _resolvedRoot!);
        return written == leadsTo ? [written] : [written, leadsTo];
    }

    // Both are full paths without . or .. parts.
    private static string NameOf(string full, string root)
    {
        // Only the root of a file system ends with a separator.
        var below = Path.EndsInDirectorySeparator(root) ? root.Length : root.Length + 1;
        var inside = full.StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) &&
            (full.Length < below || full[below - 1] == Path.DirectorySeparatorChar);
        return (inside ? full[Math.Min(below, full.Length)..] : full).Replace('\\', '/');
    }

    private string Resolve(string full, int links)
    {
        var parent = Path.GetDirectoryName(full);
        if (parent is null)
        {
            return full;
        }

        var (directory, exists) = ResolveDirectory(parent, links);
        var here = directory == parent ? full : Path.Join(directory, Path.GetFileName(full));
        return exists && links > 0 && new FileInfo(here).LinkTarget is { } target
            ? Resolve(Path.GetFullPath(Path.Combine(directory, target)), links - 1)
            : here;
    }

    private (string Path, bool Exists) ResolveDirectory(string directory, int links)
    {
        if (!_directories.TryGetValue(directory, out var resolved))
        {
            var path = Resolve(directory, links);
            resolved = (path, Directory.Exists(path));
            _directories[directory] = resolved;
        }

        return resolved;
    }
}

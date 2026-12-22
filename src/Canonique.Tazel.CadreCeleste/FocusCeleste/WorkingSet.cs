// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Canonique.Tazel.CadreCeleste.FocusCeleste;

/// <summary>How a <see cref="WorkingSet"/> was specified.</summary>
public enum WorkingSetMode
{
    /// <summary>Focus Celeste is disabled; the full graph is retained.</summary>
    Disabled,

    /// <summary>Explicit module-relative paths were supplied.</summary>
    Explicit,

    /// <summary>Working-set directories were derived automatically from requested target packages.</summary>
    Auto,

    /// <summary>Auto-derived target packages combined with explicit module-relative paths.</summary>
    Union,
}

/// <summary>
/// Immutable, normalized working-set specification for Focus Celeste (<c>--working-set</c>).
/// </summary>
public sealed class WorkingSet
{
    /// <summary>An empty, disabled working set.</summary>
    public static WorkingSet Empty { get; } = new(WorkingSetMode.Disabled, [], strict: false, coversWholeModule: false);

    private WorkingSet(WorkingSetMode mode, IReadOnlyList<string> entries, bool strict, bool coversWholeModule)
    {
        Mode = mode;
        Entries = entries;
        Strict = strict;
        CoversWholeModule = coversWholeModule;
    }

    /// <summary>How the working set was constructed.</summary>
    public WorkingSetMode Mode { get; }

    /// <summary>Sorted, deduplicated canonical module-relative paths (with <c>/</c> separators and no trailing slash).</summary>
    public IReadOnlyList<string> Entries { get; }

    /// <summary>Whether edits outside the working set that intersect the verification set fail the build immediately.</summary>
    public bool Strict { get; }

    /// <summary>Whether the resolved working set covers the entire module root (degrading pruning to a no-op).</summary>
    public bool CoversWholeModule { get; }

    /// <summary>Whether Focus Celeste should actively prune the graph for this working set.</summary>
    public bool IsActive => Mode != WorkingSetMode.Disabled && !CoversWholeModule && Entries.Count > 0;

    /// <summary>
    /// Parses one or more <c>--working-set</c> option values (comma-separated entries), optionally deriving directories
    /// from <paramref name="targetPackages"/> when the case-sensitive <c>auto</c> token is present.
    /// </summary>
    public static WorkingSet Parse(
        IEnumerable<string> rawEntries,
        IEnumerable<string>? targetPackages = null,
        bool strict = false)
    {
        ArgumentNullException.ThrowIfNull(rawEntries);

        var entries = new SortedSet<string>(StringComparer.Ordinal);
        var (hasAuto, hasExplicit, coversWholeModule) = ParseRawTokens(rawEntries, entries);

        if (!hasAuto && !hasExplicit)
        {
            return strict
                ? throw new ArgumentException("--working-set-strict requires a non-empty --working-set", nameof(strict))
                : Empty;
        }

        if (hasAuto && targetPackages is not null && AddDerivedTargetPackages(targetPackages, entries))
        {
            coversWholeModule = true;
        }

        var mode = (hasAuto, hasExplicit) switch
        {
            (true, true) => WorkingSetMode.Union,
            (true, false) => WorkingSetMode.Auto,
            _ => WorkingSetMode.Explicit,
        };

        return new WorkingSet(mode, coversWholeModule ? [] : [.. entries], strict, coversWholeModule);
    }

    private static (bool HasAuto, bool HasExplicit, bool CoversWholeModule) ParseRawTokens(
        IEnumerable<string> rawEntries, SortedSet<string> entries)
    {
        var hasAuto = false;
        var hasExplicit = false;
        var coversWholeModule = false;

        foreach (var raw in rawEntries)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            foreach (var part in raw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                if (string.Equals(part, "auto", StringComparison.Ordinal))
                {
                    hasAuto = true;
                    continue;
                }

                hasExplicit = true;
                var normalized = NormalizePath(part);
                if (normalized.Length == 0)
                {
                    coversWholeModule = true;
                }
                else
                {
                    entries.Add(normalized);
                }
            }
        }

        return (hasAuto, hasExplicit, coversWholeModule);
    }

    private static bool AddDerivedTargetPackages(IEnumerable<string> targetPackages, SortedSet<string> entries)
    {
        var coversWholeModule = false;
        foreach (var target in targetPackages)
        {
            var derived = DerivePackageDirectory(target);
            if (derived.Length == 0)
            {
                coversWholeModule = true;
            }
            else
            {
                entries.Add(derived);
            }
        }

        return coversWholeModule;
    }

    /// <summary>
    /// Normalizes a module-relative working-set path, stripping leading <c>//</c> or <c>./</c> and trailing slashes,
    /// and rejecting absolute paths or <c>..</c> segments that escape the module root.
    /// </summary>
    public static string NormalizePath(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new ArgumentException("working-set path must not be empty", nameof(raw));
        }

        var trimmed = raw.Trim().Replace('\\', '/');
        if (trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            trimmed = trimmed[2..];
        }
        else if (trimmed.StartsWith('/') || IsDriveRooted(trimmed))
        {
            throw new ArgumentException($"working-set path must be relative to the module root: '{raw}'", nameof(raw));
        }

        var segments = new List<string>();
        foreach (var segment in trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (segments.Count == 0)
                {
                    throw new ArgumentException($"working-set path escapes the module root: '{raw}'", nameof(raw));
                }

                segments.RemoveAt(segments.Count - 1);
                continue;
            }

            segments.Add(segment);
        }

        return string.Join('/', segments);
    }

    /// <summary>
    /// Normalizes <paramref name="path"/> relative to <paramref name="moduleRoot"/> when rooted, returning null if it
    /// lies outside <paramref name="moduleRoot"/> or cannot be normalized.
    /// </summary>
    public static string? TryNormalizeRelative(string path, string? moduleRoot = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var candidate = path.Trim();
        if (moduleRoot is not null && (Path.IsPathRooted(candidate) || IsDriveRooted(candidate.Replace('\\', '/'))))
        {
            var fullRoot = Path.GetFullPath(moduleRoot);
            var fullPath = Path.GetFullPath(candidate);
            candidate = Path.GetRelativePath(fullRoot, fullPath);
            if (Path.IsPathRooted(candidate))
            {
                return null;
            }
        }

        try
        {
            return NormalizePath(candidate);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Whether <paramref name="path"/> equals or lies under any entry of this working set.</summary>
    public bool ContainsPath(string path, string? moduleRoot = null)
    {
        if (!IsActive)
        {
            return CoversWholeModule;
        }

        return TryNormalizeRelative(path, moduleRoot) is { } normalized && ContainsName(normalized);
    }

    /// <summary><see cref="ContainsPath"/> of an active working set, for a name that is already canonical.</summary>
    internal bool ContainsName(string name)
    {
        foreach (var entry in Entries)
        {
            if (name.StartsWith(entry, StringComparison.Ordinal) && (name.Length == entry.Length || name[entry.Length] == '/'))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether every path covered by this working set is also covered by <paramref name="other"/>.</summary>
    public bool IsSubsetOf(WorkingSet other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (other.CoversWholeModule)
        {
            return true;
        }

        if (CoversWholeModule)
        {
            return false;
        }

        return Entries.All(entry => other.ContainsPath(entry));
    }

    private static string DerivePackageDirectory(string target)
    {
        var text = target.Trim().Replace('\\', '/');
        if (text.StartsWith("//", StringComparison.Ordinal))
        {
            text = text[2..];
        }

        var colon = text.IndexOf(':', StringComparison.Ordinal);
        if (colon >= 0)
        {
            text = text[..colon];
        }

        if (text is "..." or "" or ".")
        {
            return "";
        }

        if (text.EndsWith("/...", StringComparison.Ordinal))
        {
            text = text[..^4];
        }

        return NormalizePath(text);
    }

    private static bool IsDriveRooted(string slashNormalized) =>
        slashNormalized.Length >= 2 && char.IsAsciiLetter(slashNormalized[0]) && slashNormalized[1] == ':';
}

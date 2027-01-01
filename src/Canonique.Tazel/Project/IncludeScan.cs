// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Canonique.Tazel.Project;

/// <summary>
/// Which files the files of a build lead to by what they include, import or embed. No compiler is asked: a name that could
/// be several files is taken for all of them, so this finds too much and not too little.
/// </summary>
internal sealed partial class IncludeScan
{
    private readonly ILookup<string, string> _byName;
    private readonly HashSet<string> _leading;
    private readonly HashSet<string> _clean = new(StringComparer.Ordinal);

    /// <summary>A scan for what leads to <paramref name="changed"/>; <paramref name="files"/> are all that a name can stand for.</summary>
    public IncludeScan(IEnumerable<string> files, IEnumerable<string> changed)
    {
        _byName = files.ToLookup(file => Path.GetFileName(file), StringComparer.OrdinalIgnoreCase);
        _leading = new HashSet<string>(changed, StringComparer.Ordinal);
    }

    /// <summary>The files one file names, and whether it has an include whose name only a preprocessor knows.</summary>
    private sealed record Found(IReadOnlyList<string> Files, bool IsComputed);

    // include, include_next, __has_include, import, embed, .incbin and @import, @embedFile and @cInclude of Zig, each with its name.
    [GeneratedRegex("""(?:include(?:_next)?|import|embed(?:File)?|incbin)(?:\s|\(|/\*.*?\*/)*(?:"(?<quoted>[^"\r\n]+)"|<(?<angled>[^>\r\n]+)>)""",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex Named();

    // #include NAME, and the @import of Objective-C, whose module can stand for any header.
    [GeneratedRegex("""(?:\#\s*(?:include(?:_next)?|import|embed)|@import)(?:\s|/\*.*?\*/)+[A-Za-z_]""", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Computed();

    [GeneratedRegex("""\\\r?\n""", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Continued();

    /// <summary>Whether <paramref name="file"/> has changed, leads to a file that has, or to one of which nobody can say.</summary>
    public bool Leads(string file)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { file };
        var pending = new Stack<string>(seen);
        while (pending.TryPop(out var current))
        {
            if (_clean.Contains(current))
            {
                continue;
            }

            if (_leading.Contains(current) || Read(current) is not { IsComputed: false } found)
            {
                _leading.Add(current);
                _leading.Add(file);
                return true;
            }

            foreach (var next in found.Files.Where(seen.Add))
            {
                pending.Push(next);
            }
        }

        // Nothing that was looked at leads anywhere, so nobody has to read it again.
        _clean.UnionWith(seen);
        return false;
    }

    private static string TextOf(string file) => Continued().Replace(File.ReadAllText(file), "");

    private Found Read(string file)
    {
        string text;
        try
        {
            text = TextOf(file);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // One that is gone is among the changes. Of another that cannot be read, nobody can say.
            return new Found([], File.Exists(file));
        }

        var files = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in Named().Matches(text))
        {
            var quoted = match.Groups["quoted"];
            files.UnionWith(StandsFor(file, quoted.Success ? quoted.Value : match.Groups["angled"].Value, quoted.Success));
        }

        if (new FileInfo(file).ResolveLinkTarget(returnFinalTarget: true) is { } target)
        {
            files.Add(target.FullName);
        }

        return new Found([.. files], Computed().IsMatch(text));
    }

    private IEnumerable<string> StandsFor(string from, string name, bool isQuoted)
    {
        var parts = name.Split(['/', '\\']).Where(part => part is not ("." or "")).ToArray();
        if (parts.Length == 0 || name.Contains('\0', StringComparison.Ordinal))
        {
            return [];
        }

        // With quotation marks every compiler looks beside the file first.
        if (isQuoted)
        {
            var beside = Path.GetFullPath(Path.Combine([Path.GetDirectoryName(from)!, .. parts]));
            if (File.Exists(beside))
            {
                return [beside];
            }
        }

        // Else below a directory that only the command of the compiler names: every file whose path ends so.
        var end = Path.DirectorySeparatorChar + Path.Combine([.. parts.SkipWhile(part => part == "..")]);
        return parts[^1] == ".." ? [] : _byName[parts[^1]].Where(file => file.EndsWith(end, StringComparison.OrdinalIgnoreCase));
    }
}

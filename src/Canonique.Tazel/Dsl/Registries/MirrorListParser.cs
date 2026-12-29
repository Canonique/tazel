// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using Canonique.Tazel.Dsl.Custom;
using Canonique.Tazel.INI;

namespace Canonique.Tazel.Dsl.Registries;

/// <summary>One validated mirror entry parsed from a <c>Mirror=</c> or <c>MirrorList=</c> file.</summary>
/// <param name="Address">The normalized mirror URI (<c>https://</c> or <c>file://</c>).</param>
/// <param name="IsRelative">Whether the mirror was written as a relative filesystem path.</param>
public sealed record ParsedMirror(Uri Address, bool IsRelative);

/// <summary>
/// Parses mirror list files referenced by <c>MirrorList=</c> in <c>tazel_registries.txt</c>.
/// One address per line, tried in file order (FIFO). <c>#</c> and <c>;</c> start comments at the
/// beginning of a line only; trailing text after an address is an error naming the file and line.
/// </summary>
public static class MirrorListParser
{
    /// <summary>Parses a mirror list file from <paramref name="text"/>.</summary>
    /// <param name="text">The mirror list file contents.</param>
    /// <param name="file">The mirror list file path, used for diagnostics and resolving relative mirror paths.</param>
    /// <param name="tokenVariableHint">Optional token environment variable name for embedded-credential error hints.</param>
    public static IReadOnlyList<ParsedMirror> Parse(string text, string file, string? tokenVariableHint = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(file);

        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var lines = normalized.Split('\n');
        var baseDirectory = Path.GetDirectoryName(Path.GetFullPath(file)) ?? ".";
        var mirrors = new List<ParsedMirror>();

        for (var index = 0; index < lines.Length; index++)
        {
            var number = index + 1;
            var line = lines[index];
            var start = 0;
            while (start < line.Length && char.IsWhiteSpace(line[start]))
            {
                start++;
            }

            if (start == line.Length || line[start] is '#' or ';')
            {
                continue;
            }

            var trimmed = line[start..].TrimEnd();
            if (ContainsWhitespace(trimmed))
            {
                throw Fail(text, file, number, start + 1,
                    "unexpected text after mirror address (comments are allowed only at the start of a line)",
                    "put one address on each line, and place # or ; comments on their own lines");
            }

            mirrors.Add(ParseAddress(trimmed, baseDirectory, text, file, number, start + 1, tokenVariableHint));
        }

        if (mirrors.Count == 0)
        {
            throw Fail(text, file, 1, 1,
                "mirror list contains no mirror addresses",
                "add at least one https://, file://, or relative directory address");
        }

        return mirrors;
    }

    /// <summary>Validates and resolves a single mirror address from <c>Mirror=</c> or a mirror list line.</summary>
    internal static ParsedMirror ParseAddress(
        string raw,
        string baseDirectory,
        string sourceText,
        string file,
        int line,
        int column,
        string? tokenVariableHint)
    {
        if (IsRelativeMirrorPath(raw))
        {
            var resolved = IniValues.ResolveRelativePath(raw, baseDirectory);
            return new ParsedMirror(new Uri(resolved), IsRelative: true);
        }

        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || !raw.Contains(':', StringComparison.Ordinal))
        {
            throw Fail(sourceText, file, line, column, $"'{raw}' is no address",
                "write one such as https://registry.example.com, file:///home/user/registry or ../registry");
        }

        if (uri.IsFile)
        {
            return new ParsedMirror(DirectoryOf(raw, uri, sourceText, file, line, column), IsRelative: false);
        }

        if (uri.Scheme != Uri.UriSchemeHttps)
        {
            throw Fail(sourceText, file, line, column, $"a registry cannot be at {uri.Scheme}://", uri.Scheme switch
            {
                "http" or "tazel" => "that is not encrypted; use https://",
                "tazels" => "this Tazel does not speak the TazelS Protocol yet; use https://",
                _ => "use https://, or file:// for a directory",
            });
        }

        if (uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            throw Fail(sourceText, file, line, column, "the address of a registry has no query and no fragment",
                "leave out what follows ? or #");
        }

        if (uri.UserInfo.Length > 0)
        {
            throw Fail(sourceText, file, line, column, "the address of a registry has no user and no password",
                $"this file is in Git; put the token into {tokenVariableHint ?? "a variable"}");
        }

        return new ParsedMirror(new Uri(uri.AbsoluteUri.TrimEnd('/')), IsRelative: false);
    }

    /// <summary>
    /// A mirror relative path must be a relative filesystem path containing a forward slash
    /// (such as <c>registries/local</c>, <c>./local</c>, or <c>../registry</c>) so bare typo words
    /// like <c>modules</c> or backslash paths are still caught as invalid addresses.
    /// </summary>
    internal static bool IsRelativeMirrorPath(string raw) =>
        IniValues.IsRelativePath(raw) &&
        !raw.Contains('\\', StringComparison.Ordinal) &&
        raw.Contains('/', StringComparison.Ordinal);

    // Opening \\server\share can send the user's credentials to that server, so an address with a host is no directory.
    private static Uri DirectoryOf(string raw, Uri uri, string sourceText, string file, int line, int column)
    {
        if (uri.IsUnc || uri.Host.Length > 0)
        {
            throw Fail(sourceText, file, line, column, $"'{raw}' names a host, and a directory of this machine has none",
                "write three slashes before the path, as in file:///home/user/registry");
        }

        return uri.Query.Length == 0 && uri.Fragment.Length == 0 && Path.IsPathFullyQualified(uri.LocalPath)
            ? new Uri(Path.TrimEndingDirectorySeparator(Path.GetFullPath(uri.LocalPath)))
            : throw Fail(sourceText, file, line, column, $"'{raw}' is no directory of this machine",
                "write its whole path, with %23 for # and %3F for ?");
    }

    private static bool ContainsWhitespace(string value)
    {
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch))
            {
                return true;
            }
        }

        return false;
    }

    private static CustomCommandsException Fail(string text, string file, int line, int column, string message, string help) =>
        new(Diagnostic.At(Output.ErrorCodes.RegistriesInvalid, text, file, new Place(line, column, 1), message, "here", help,
            "a mirror list has one https://, file://, or relative directory address per line; # and ; start comments at the start of a line only."));
}

// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Canonique.Tazel.INI;

/// <summary>
/// Parses Tazel's settings syntax shared by <c>tazel_settings.txt</c>, <c>ferme_settings.txt</c>, and
/// <c>tazel_registries.txt</c>.
/// </summary>
internal static class IniParser
{
    /// <summary>Maximum accepted file size in UTF-16 characters (16 MiB bound for untrusted inputs).</summary>
    internal const int MaxTextLength = 16 * 1024 * 1024;

    /// <summary>Maximum accepted line count in a single settings file.</summary>
    internal const int MaxLineCount = 100_000;

    /// <summary>Parses <paramref name="text"/> using default strict options.</summary>
    public static IniDocument Parse(string text, string fileName = "settings.txt") =>
        Parse(text, fileName, IniParseOptions.Default);

    /// <summary>Parses <paramref name="text"/> into an <see cref="IniDocument"/>.</summary>
    public static IniDocument Parse(string text, string fileName, IniParseOptions options)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(fileName);
        ArgumentNullException.ThrowIfNull(options);

        if (text.Length > MaxTextLength)
        {
            throw new IniException(fileName, 1, 1, 1, $"file exceeds the {MaxTextLength / (1024 * 1024)} MiB size limit");
        }

        var lineEnding = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var rawLines = SplitLines(normalized);
        if (rawLines.Length > MaxLineCount)
        {
            throw new IniException(fileName, MaxLineCount + 1, 1, 1, $"file exceeds the {MaxLineCount} line limit");
        }

        var sections = new List<IniSection>();
        var seenSections = new Dictionary<string, int>(options.EffectiveSectionComparer);
        string? currentName = null;
        var currentLine = 0;
        List<IniEntry>? currentEntries = null;

        void FlushSection()
        {
            if (currentName is not null && currentEntries is not null)
            {
                sections.Add(new IniSection(currentName, currentLine, currentEntries));
            }
        }

        for (var index = 0; index < rawLines.Length; index++)
        {
            var number = index + 1;
            var line = rawLines[index];
            var start = FirstNonWhitespace(line);
            // A ';' begins a comment only as the first character of a line; elsewhere it belongs to the value.
            if (start == line.Length || line[start] is '#' or ';')
            {
                continue;
            }

            if (line[start] == '[')
            {
                FlushSection();
                currentName = ParseSectionHeader(line, start, number, fileName);
                currentLine = number;
                if (!options.AllowDuplicateSections && !seenSections.TryAdd(currentName, number))
                {
                    throw new IniException(
                        fileName,
                        number,
                        start + 1,
                        currentName.Length + 2,
                        $"section [{currentName}] appears more than once, first on line {seenSections[currentName]}",
                        "combine its entries into one section");
                }

                currentEntries = [];
                continue;
            }

            if (currentEntries is null)
            {
                throw new IniException(
                    fileName,
                    number,
                    start + 1,
                    1,
                    "a key stands before the first section",
                    "start with a section header such as [Section]");
            }

            currentEntries.Add(ParseEntry(line, start, number, fileName, options));
        }

        FlushSection();
        return new IniDocument(fileName, sections, rawLines, lineEnding, options.EffectiveSectionComparer);
    }

    private static string[] SplitLines(string normalized)
    {
        if (normalized.Length == 0)
        {
            return [];
        }

        var trimmed = normalized.EndsWith('\n') ? normalized[..^1] : normalized;
        return trimmed.Split('\n');
    }

    private static int FirstNonWhitespace(string line)
    {
        var index = 0;
        while (index < line.Length && char.IsWhiteSpace(line[index]))
        {
            index++;
        }

        return index;
    }

    private static string ParseSectionHeader(string line, int start, int number, string fileName)
    {
        var close = line.IndexOf(']', start + 1);
        if (close < 0)
        {
            throw new IniException(fileName, number, start + 1, line.Length - start, "section header has no closing ]", "write [Section]");
        }

        var trailing = line[(close + 1)..];
        if (!IsTrailingCommentOrEmpty(trailing))
        {
            throw new IniException(
                fileName,
                number,
                close + 2,
                trailing.TrimEnd().Length,
                "unexpected text after section header",
                "put entries on their own lines or begin a comment with #");
        }

        var name = line[(start + 1)..close].Trim().Normalize(NormalizationForm.FormC);
        ValidateSectionName(name, fileName, number, start + 1);
        return name;
    }

    internal static void ValidateSectionName(string name, string fileName, int line, int column)
    {
        if (name.Length == 0)
        {
            throw new IniException(fileName, line, column, 2, "section header has no name", "write [Section]");
        }

        foreach (var ch in name)
        {
            if (char.IsControl(ch) || ch is '[' or ']' or '=')
            {
                throw new IniException(
                    fileName,
                    line,
                    column,
                    name.Length,
                    "section names cannot contain control characters, [, ], or =",
                    "use printable characters without [, ], or =");
            }
        }
    }

    private static IniEntry ParseEntry(string line, int start, int number, string fileName, IniParseOptions options)
    {
        var equals = line.IndexOf('=', start);
        if (equals < 0)
        {
            throw new IniException(
                fileName,
                number,
                start + 1,
                line.Length - start,
                "line is neither a section header nor Key=Value",
                "write [Section] or Key=Value");
        }

        var key = line[start..equals].TrimEnd();
        ValidateKey(key, fileName, number, start + 1);
        var value = ParseValue(line, equals + 1, number, key, fileName, options);
        return new IniEntry(key, value, number, start + 1);
    }

    internal static void ValidateKey(string key, string fileName, int line, int column)
    {
        if (key.Length == 0)
        {
            throw new IniException(fileName, line, column, 1, "missing key name before '='", "write Key=Value");
        }

        foreach (var ch in key)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch) || ch is '[' or ']' or '=' or '#' or ';')
            {
                throw new IniException(
                    fileName,
                    line,
                    column,
                    key.Length,
                    $"invalid key '{key}'",
                    "keys cannot contain whitespace, control characters, [, ], =, #, or ;");
            }
        }
    }

    private static IniValue ParseValue(string line, int start, int number, string key, string fileName, IniParseOptions options)
    {
        while (start < line.Length && char.IsWhiteSpace(line[start]))
        {
            start++;
        }

        if (start >= line.Length)
        {
            throw new IniException(fileName, number, line.Length + 1, 1, $"{key} has no value", $"write {key}=..., or remove the line");
        }

        if (line[start] == '"')
        {
            return ParseDoubleQuotedValue(line, start, number, key, fileName, options);
        }

        if (line[start] == '\'')
        {
            return ParseSingleQuotedValue(line, start, number, key, fileName, options);
        }

        return ParseUnquotedValue(line, start, number, key, fileName);
    }

    private static IniValue ParseDoubleQuotedValue(
        string line, int start, int number, string key, string fileName, IniParseOptions options)
    {
        var sb = new StringBuilder();
        var index = start + 1;
        while (index < line.Length)
        {
            var ch = line[index];
            if (ch == '\\')
            {
                if (index + 1 >= line.Length)
                {
                    throw new IniException(fileName, number, index + 1, 1, $"unterminated escape in {key}", "use \\\\ for a literal backslash or single quotes '...' for raw text");
                }

                var next = line[index + 1];
                if (next is '"' or '\\')
                {
                    sb.Append(next);
                    index += 2;
                    continue;
                }

                throw new IniException(
                    fileName,
                    number,
                    index + 1,
                    2,
                    $"unsupported escape '\\{next}' in {key}",
                    "double quotes support \\\" and \\\\ only; use single quotes '...' for raw text");
            }

            if (ch == '"')
            {
                CheckTrailingAfterQuote(line, index + 1, number, key, fileName);
                var decoded = sb.ToString();
                if (decoded.Length == 0 && !options.AllowEmptyQuotedValues)
                {
                    throw new IniException(fileName, number, start + 1, 2, $"{key} has an empty value", $"give {key} a non-empty value");
                }

                return new IniValue(decoded, WasQuoted: true, '"', number, start + 1, index - start + 1);
            }

            sb.Append(ch);
            index++;
        }

        throw new IniException(fileName, number, start + 1, line.Length - start, $"the value of {key} has no closing \"", "close it on the same line");
    }

    private static IniValue ParseSingleQuotedValue(
        string line, int start, int number, string key, string fileName, IniParseOptions options)
    {
        var end = line.IndexOf('\'', start + 1);
        if (end < 0)
        {
            throw new IniException(fileName, number, start + 1, line.Length - start, $"the value of {key} has no closing '", "close it on the same line");
        }

        CheckTrailingAfterQuote(line, end + 1, number, key, fileName);
        var text = line[(start + 1)..end];
        if (text.Length == 0 && !options.AllowEmptyQuotedValues)
        {
            throw new IniException(fileName, number, start + 1, 2, $"{key} has an empty value", $"give {key} a non-empty value");
        }

        return new IniValue(text, WasQuoted: true, '\'', number, start + 1, end - start + 1);
    }

    private static void CheckTrailingAfterQuote(string line, int afterQuote, int number, string key, string fileName)
    {
        var trailing = line[afterQuote..];
        if (!IsTrailingCommentOrEmpty(trailing))
        {
            throw new IniException(
                fileName,
                number,
                afterQuote + 1,
                trailing.TrimEnd().Length,
                $"unexpected text after the value of {key}",
                "put it on its own line or begin a comment with #");
        }
    }

    private static IniValue ParseUnquotedValue(string line, int start, int number, string key, string fileName)
    {
        var end = start;
        while (end < line.Length)
        {
            if (line[end] == '#' && (end == start || char.IsWhiteSpace(line[end - 1])))
            {
                break;
            }

            end++;
        }

        var text = line[start..end].TrimEnd();
        if (text.Length == 0)
        {
            throw new IniException(fileName, number, start + 1, 1, $"{key} has no value", $"write {key}=..., or remove the line");
        }

        return new IniValue(text, WasQuoted: false, '\0', number, start + 1, text.Length);
    }

    private static bool IsTrailingCommentOrEmpty(string text)
    {
        var trimmed = text.TrimStart();
        return trimmed.Length == 0 || trimmed[0] == '#';
    }
}

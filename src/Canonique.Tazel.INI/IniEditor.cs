// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Canonique.Tazel.INI;

/// <summary>
/// Lossless line-preserving editor for Tazel's settings syntax. Preserves comments, blank lines,
/// and surrounding ordering when setting, adding, removing, renaming, or deleting sections and keys.
/// </summary>
internal sealed class IniEditor
{
    private readonly List<string> _lines;
    private readonly string _fileName;
    private readonly string _lineEnding;
    private readonly IniParseOptions _parseOptions;

    private IniEditor(IniDocument document, IniParseOptions parseOptions)
    {
        _lines = [.. document.RawLines];
        _fileName = document.FileName;
        _lineEnding = document.LineEnding;
        _parseOptions = parseOptions;
    }

    /// <summary>Creates an editor initialized from <paramref name="document"/>.</summary>
    public static IniEditor From(IniDocument document, IniParseOptions? parseOptions = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        return new IniEditor(document, parseOptions ?? IniParseOptions.Default);
    }

    /// <summary>Creates an empty editor for a brand-new file.</summary>
    public static IniEditor Empty(string fileName, IniParseOptions? parseOptions = null)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        return new IniEditor(new IniDocument(fileName, [], [], "\n"), parseOptions ?? IniParseOptions.Default);
    }

    /// <summary>Formats <paramref name="rawValue"/> safely for Tazel's settings syntax.</summary>
    public static string FormatValue(string rawValue)
    {
        ArgumentNullException.ThrowIfNull(rawValue);
        if (NeedsQuoting(rawValue))
        {
            var sb = new StringBuilder(rawValue.Length + 2);
            sb.Append('"');
            foreach (var ch in rawValue)
            {
                if (ch is '"' or '\\')
                {
                    sb.Append('\\');
                }

                sb.Append(ch);
            }

            sb.Append('"');
            return sb.ToString();
        }

        return rawValue;
    }

    /// <summary>
    /// Sets <paramref name="key"/> in <paramref name="sectionName"/> to a single value, replacing any existing
    /// occurrences while preserving an inline comment on the first occurrence. Creates the section if absent.
    /// </summary>
    public IniEditor Set(string sectionName, string key, string rawValue)
    {
        ArgumentNullException.ThrowIfNull(sectionName);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(rawValue);

        var formatted = FormatValue(rawValue);
        var doc = Reparse();
        var section = FindSection(doc, sectionName);
        if (section is null)
        {
            AppendNewSection(sectionName, $"{key}={formatted}");
            return this;
        }

        var existing = section.GetAll(key);
        if (existing.Count == 0)
        {
            InsertAtSectionEnd(doc, section, $"{key}={formatted}");
            return this;
        }

        var firstIndex = existing[0].Line - 1;
        var comment = ExtractTrailingComment(_lines[firstIndex]);
        _lines[firstIndex] = comment is null ? $"{key}={formatted}" : $"{key}={formatted}{comment}";

        for (var i = existing.Count - 1; i >= 1; i--)
        {
            _lines.RemoveAt(existing[i].Line - 1);
        }

        return this;
    }

    /// <summary>Appends one entry <c>key=value</c> to <paramref name="sectionName"/> (for repeatable keys).</summary>
    public IniEditor Add(string sectionName, string key, string rawValue)
    {
        ArgumentNullException.ThrowIfNull(sectionName);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(rawValue);

        var formatted = FormatValue(rawValue);
        var doc = Reparse();
        var section = FindSection(doc, sectionName);
        if (section is null)
        {
            AppendNewSection(sectionName, $"{key}={formatted}");
            return this;
        }

        var existing = section.GetAll(key);
        if (existing.Count > 0)
        {
            var insertAt = existing[^1].Line;
            _lines.Insert(insertAt, $"{key}={formatted}");
            return this;
        }

        InsertAtSectionEnd(doc, section, $"{key}={formatted}");
        return this;
    }

    /// <summary>
    /// Removes all entries for <paramref name="key"/> in <paramref name="sectionName"/>, or only entries matching
    /// <paramref name="matchingValue"/> when specified. Returns whether any entry was removed.
    /// </summary>
    public bool Remove(string sectionName, string key, string? matchingValue = null)
    {
        ArgumentNullException.ThrowIfNull(sectionName);
        ArgumentNullException.ThrowIfNull(key);

        var doc = Reparse();
        var section = FindSection(doc, sectionName);
        if (section is null)
        {
            return false;
        }

        var toRemove = section.GetAll(key)
            .Where(entry => matchingValue is null || entry.Value.Text == matchingValue)
            .OrderByDescending(entry => entry.Line)
            .ToList();

        foreach (var entry in toRemove)
        {
            _lines.RemoveAt(entry.Line - 1);
        }

        return toRemove.Count > 0;
    }

    /// <summary>Renames <paramref name="oldSectionName"/> to <paramref name="newSectionName"/> in place.</summary>
    public bool RenameSection(string oldSectionName, string newSectionName)
    {
        ArgumentNullException.ThrowIfNull(oldSectionName);
        ArgumentNullException.ThrowIfNull(newSectionName);
        IniParser.ValidateSectionName(newSectionName, _fileName, 1, 1);

        var doc = Reparse();
        var section = FindSection(doc, oldSectionName);
        if (section is null)
        {
            return false;
        }

        var headerIndex = section.Line - 1;
        var line = _lines[headerIndex];
        var close = line.IndexOf(']');
        var suffix = close >= 0 ? line[(close + 1)..] : "";
        _lines[headerIndex] = $"[{newSectionName}]{suffix}";
        return true;
    }

    /// <summary>Deletes <paramref name="sectionName"/> and its entries (leaving unrelated comments and sections intact).</summary>
    public bool DeleteSection(string sectionName)
    {
        ArgumentNullException.ThrowIfNull(sectionName);

        var doc = Reparse();
        var section = FindSection(doc, sectionName);
        if (section is null)
        {
            return false;
        }

        var startIndex = section.Line - 1;
        var endExclusive = SectionEndLineExclusive(doc, section);
        _lines.RemoveRange(startIndex, endExclusive - startIndex);
        TrimLeadingBlankLines();
        return true;
    }

    /// <summary>Renders the edited document text with a trailing newline (or empty string if no lines remain).</summary>
    public string Render()
    {
        if (_lines.Count == 0)
        {
            return "";
        }

        return string.Join(_lineEnding, _lines) + _lineEnding;
    }

    private IniDocument Reparse() => IniParser.Parse(Render(), _fileName, _parseOptions);

    private IniSection? FindSection(IniDocument doc, string name) =>
        doc.Sections.FirstOrDefault(section => _parseOptions.EffectiveSectionComparer.Equals(section.Name, name));

    private void AppendNewSection(string sectionName, string entryLine)
    {
        IniParser.ValidateSectionName(sectionName, _fileName, _lines.Count + 1, 1);
        if (_lines.Count > 0 && _lines[^1].Trim().Length > 0)
        {
            _lines.Add("");
        }

        _lines.Add($"[{sectionName}]");
        _lines.Add(entryLine);
    }

    private void InsertAtSectionEnd(IniDocument doc, IniSection section, string entryLine)
    {
        var insertAt = section.Entries.Count > 0
            ? section.Entries[^1].Line
            : section.Line;
        _lines.Insert(Math.Min(insertAt, _lines.Count), entryLine);
        _ = doc;
    }

    private int SectionEndLineExclusive(IniDocument doc, IniSection section)
    {
        var sectionIdx = -1;
        for (var i = 0; i < doc.Sections.Count; i++)
        {
            if (ReferenceEquals(doc.Sections[i], section))
            {
                sectionIdx = i;
                break;
            }
        }

        var nextStart = sectionIdx + 1 < doc.Sections.Count
            ? doc.Sections[sectionIdx + 1].Line - 1
            : _lines.Count;

        // Keep blank lines and comment lines that immediately precede the next section as belonging to the next section.
        var end = nextStart;
        if (sectionIdx + 1 < doc.Sections.Count)
        {
            while (end > section.Line && IsBlankOrComment(_lines[end - 1]))
            {
                end--;
            }
        }

        // Remove one trailing blank separator line after the deleted section if present.
        if (end < _lines.Count && _lines[end].Trim().Length == 0)
        {
            end++;
        }

        return end;
    }

    private void TrimLeadingBlankLines()
    {
        while (_lines.Count > 0 && _lines[0].Trim().Length == 0)
        {
            _lines.RemoveAt(0);
        }
    }

    private static bool IsBlankOrComment(string line)
    {
        var trimmed = line.TrimStart();
        return trimmed.Length == 0 || trimmed[0] == '#';
    }

    private static bool NeedsQuoting(string value)
    {
        if (value.Length == 0 || char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1]))
        {
            return true;
        }

        if (value[0] is '"' or '\'' or '#')
        {
            return true;
        }

        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (ch is '"' or '\\' || (ch == '#' && i > 0 && char.IsWhiteSpace(value[i - 1])))
            {
                return true;
            }
        }

        return false;
    }

    private static string? ExtractTrailingComment(string line)
    {
        var equals = line.IndexOf('=');
        if (equals < 0)
        {
            return null;
        }

        var inQuote = '\0';
        for (var i = equals + 1; i < line.Length; i++)
        {
            var ch = line[i];
            if (inQuote != '\0')
            {
                if (inQuote == '"' && ch == '\\' && i + 1 < line.Length)
                {
                    i++;
                }
                else if (ch == inQuote)
                {
                    inQuote = '\0';
                }

                continue;
            }

            if (ch is '"' or '\'')
            {
                inQuote = ch;
            }
            else if (ch == '#' && i > equals + 1 && char.IsWhiteSpace(line[i - 1]))
            {
                var commentStart = i;
                while (commentStart > equals + 1 && char.IsWhiteSpace(line[commentStart - 1]))
                {
                    commentStart--;
                }

                return line[commentStart..];
            }
        }

        return null;
    }
}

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

    /// <summary>Creates an editor initialized from <paramref name="document"/> and <paramref name="parseOptions"/>.</summary>
    internal IniEditor(IniDocument document, IniParseOptions? parseOptions = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        _lines = [.. document.RawLines];
        _fileName = document.FileName;
        _lineEnding = document.LineEnding;
        _parseOptions = parseOptions ?? new IniParseOptions(SectionNameComparer: document.EffectiveSectionComparer);
    }

    /// <summary>Creates an editor initialized from <paramref name="document"/>.</summary>
    public static IniEditor From(IniDocument document, IniParseOptions? parseOptions = null) =>
        new(document, parseOptions);

    /// <summary>Creates an empty editor for a brand-new file.</summary>
    public static IniEditor Empty(string fileName, IniParseOptions? parseOptions = null)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        var options = parseOptions ?? IniParseOptions.Default;
        return new IniEditor(new IniDocument(fileName, [], [], "\n", options.EffectiveSectionComparer), options);
    }

    /// <summary>Formats <paramref name="rawValue"/> safely for Tazel's settings syntax, rejecting control characters.</summary>
    public static string FormatValue(string rawValue)
    {
        ArgumentNullException.ThrowIfNull(rawValue);
        if (rawValue.Any(char.IsControl))
        {
            throw new ArgumentException("values cannot contain control characters or line breaks", nameof(rawValue));
        }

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
    /// occurrences across all matching sections while preserving any trailing comment on the first occurrence.
    /// Creates the section if absent.
    /// </summary>
    public IniEditor Set(string sectionName, string key, string rawValue)
    {
        var (normalizedSection, formatted, doc, matches) = PrepareMutation(sectionName, key, rawValue);
        if (matches.Count == 0)
        {
            AppendNewSection(normalizedSection, $"{key}={formatted}");
            return this;
        }

        var existing = matches.SelectMany(section => section.GetAll(key)).ToList();
        if (existing.Count == 0)
        {
            InsertAtSectionEnd(matches[0], $"{key}={formatted}");
            return this;
        }

        var first = existing[0];
        var firstIndex = first.Line - 1;
        var trailing = TrailingCommentAfter(first, _lines[firstIndex]);
        var trailingSeparator = trailing.Length > 0 && trailing[0] == '#' && !formatted.StartsWith('"') ? " " : "";
        _lines[firstIndex] = trailing.Length == 0
            ? $"{key}={formatted}"
            : $"{key}={formatted}{trailingSeparator}{trailing}";

        for (var i = existing.Count - 1; i >= 1; i--)
        {
            _lines.RemoveAt(existing[i].Line - 1);
        }

        _ = doc;
        return this;
    }

    /// <summary>Appends one entry <c>key=value</c> to <paramref name="sectionName"/> (for repeatable keys).</summary>
    public IniEditor Add(string sectionName, string key, string rawValue)
    {
        var (normalizedSection, formatted, _, matches) = PrepareMutation(sectionName, key, rawValue);
        if (matches.Count == 0)
        {
            AppendNewSection(normalizedSection, $"{key}={formatted}");
            return this;
        }

        var target = matches[^1];
        var existing = target.GetAll(key);
        if (existing.Count > 0)
        {
            _lines.Insert(existing[^1].Line, $"{key}={formatted}");
            return this;
        }

        InsertAtSectionEnd(target, $"{key}={formatted}");
        return this;
    }

    /// <summary>
    /// Removes all entries for <paramref name="key"/> across matching <paramref name="sectionName"/> blocks, or only
    /// entries matching <paramref name="matchingValue"/> when specified. Returns whether any entry was removed.
    /// </summary>
    public bool Remove(string sectionName, string key, string? matchingValue = null)
    {
        ArgumentNullException.ThrowIfNull(sectionName);
        ArgumentNullException.ThrowIfNull(key);

        var doc = Reparse();
        var matches = FindSections(doc, NormalizeSection(sectionName));
        if (matches.Count == 0)
        {
            return false;
        }

        var toRemove = matches
            .SelectMany(section => section.GetAll(key))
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

        var normalizedOld = NormalizeSection(oldSectionName);
        var normalizedNew = NormalizeSection(newSectionName);
        IniParser.ValidateSectionName(normalizedNew, _fileName, 1, 1);

        var doc = Reparse();
        var matches = FindSections(doc, normalizedOld);
        if (matches.Count == 0)
        {
            return false;
        }

        if (!_parseOptions.AllowDuplicateSections &&
            !_parseOptions.EffectiveSectionComparer.Equals(normalizedOld, normalizedNew) &&
            FindSections(doc, normalizedNew).Count > 0)
        {
            throw new IniException(
                _fileName,
                matches[0].Line,
                1,
                normalizedNew.Length + 2,
                $"section [{normalizedNew}] already exists",
                "choose another section name");
        }

        foreach (var section in matches)
        {
            var headerIndex = section.Line - 1;
            var line = _lines[headerIndex];
            var close = line.IndexOf(']');
            var suffix = close >= 0 ? line[(close + 1)..] : "";
            _lines[headerIndex] = $"[{normalizedNew}]{suffix}";
        }

        return true;
    }

    /// <summary>Deletes <paramref name="sectionName"/> and its entries (leaving unrelated comments and sections intact).</summary>
    public bool DeleteSection(string sectionName)
    {
        ArgumentNullException.ThrowIfNull(sectionName);

        var doc = Reparse();
        var matches = FindSections(doc, NormalizeSection(sectionName));
        if (matches.Count == 0)
        {
            return false;
        }

        for (var i = matches.Count - 1; i >= 0; i--)
        {
            var section = matches[i];
            var startIndex = section.Line - 1;
            var endExclusive = SectionEndLineExclusive(doc, section);
            _lines.RemoveRange(startIndex, endExclusive - startIndex);
        }

        TrimLeadingBlankLines();
        return true;
    }

    /// <summary>Renders the edited document text with a trailing newline (or empty string if no lines remain).</summary>
    public string Render() => _lines.Count == 0 ? "" : string.Join(_lineEnding, _lines) + _lineEnding;

    private (string SectionName, string FormattedValue, IniDocument Doc, List<IniSection> Matches) PrepareMutation(
        string sectionName, string key, string rawValue)
    {
        ArgumentNullException.ThrowIfNull(sectionName);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(rawValue);

        var normalizedSection = NormalizeSection(sectionName);
        IniParser.ValidateSectionName(normalizedSection, _fileName, 1, 1);
        IniParser.ValidateKey(key, _fileName, 1, 1);
        var formatted = FormatValue(rawValue);
        var doc = Reparse();
        var matches = FindSections(doc, normalizedSection);
        return (normalizedSection, formatted, doc, matches);
    }

    private IniDocument Reparse() => IniParser.Parse(Render(), _fileName, _parseOptions);

    private List<IniSection> FindSections(IniDocument doc, string normalizedName) =>
        [.. doc.Sections.Where(section => _parseOptions.EffectiveSectionComparer.Equals(section.Name, normalizedName))];

    private static string NormalizeSection(string name) => name.Trim().Normalize(NormalizationForm.FormC);

    private void AppendNewSection(string normalizedSectionName, string entryLine)
    {
        if (_lines.Count > 0 && _lines[^1].Trim().Length > 0)
        {
            _lines.Add("");
        }

        _lines.Add($"[{normalizedSectionName}]");
        _lines.Add(entryLine);
    }

    private void InsertAtSectionEnd(IniSection section, string entryLine)
    {
        var insertAt = section.Entries.Count > 0
            ? section.Entries[^1].Line
            : section.Line;
        _lines.Insert(Math.Min(insertAt, _lines.Count), entryLine);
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

        var end = nextStart;
        if (sectionIdx + 1 < doc.Sections.Count)
        {
            while (end > section.Line && IsBlankOrComment(_lines[end - 1]))
            {
                end--;
            }
        }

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
        return trimmed.Length == 0 || trimmed[0] is '#' or ';';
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

    // Reuses the parser's exact value token span so inline comments after quoted or unquoted values are preserved identically.
    private static string TrailingCommentAfter(IniEntry entry, string line)
    {
        var afterValue = entry.Value.Column - 1 + entry.Value.RawLength;
        return afterValue < line.Length ? line[afterValue..] : "";
    }
}

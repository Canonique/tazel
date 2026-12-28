// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;

namespace Canonique.Tazel.INI;

/// <summary>Options controlling <see cref="IniParser"/> behavior.</summary>
/// <param name="AllowDuplicateSections">Whether the same section name may appear more than once.</param>
/// <param name="SectionNameComparer">Comparer used to detect duplicate section names and look up sections.</param>
/// <param name="AllowEmptyQuotedValues">Whether <c>""</c> or <c>''</c> is accepted as an empty value.</param>
internal sealed record IniParseOptions(
    bool AllowDuplicateSections = false,
    StringComparer? SectionNameComparer = null,
    bool AllowEmptyQuotedValues = true)
{
    /// <summary>Default strict options (unique ordinal sections, empty quoted values permitted).</summary>
    public static IniParseOptions Default { get; } = new();

    /// <summary>Effective section-name comparer.</summary>
    public StringComparer EffectiveSectionComparer => SectionNameComparer ?? StringComparer.Ordinal;
}

/// <summary>A parsed value on the right-hand side of <c>Key=Value</c>.</summary>
/// <param name="Text">The decoded value text (without surrounding quotes; double-quoted escapes unescaped).</param>
/// <param name="WasQuoted">Whether the value was written inside single or double quotes.</param>
/// <param name="QuoteChar">The quote character (<c>"</c> or <c>'</c>), or <c>'\0'</c> when unquoted.</param>
/// <param name="Line">1-based line number.</param>
/// <param name="Column">1-based column number where the value starts.</param>
/// <param name="RawLength">Character length of the value token in the source line.</param>
internal sealed record IniValue(
    string Text,
    bool WasQuoted,
    char QuoteChar,
    int Line,
    int Column,
    int RawLength);

/// <summary>One <c>Key=Value</c> entry inside an <see cref="IniSection"/>.</summary>
/// <param name="Key">The key name (case-sensitive, may contain dots such as <c>GCSettings.LatencyMode</c>).</param>
/// <param name="Value">The parsed value and its source position.</param>
/// <param name="Line">1-based line number.</param>
/// <param name="KeyColumn">1-based column number where the key starts.</param>
internal sealed record IniEntry(string Key, IniValue Value, int Line, int KeyColumn);

/// <summary>One <c>[Section]</c> block and its ordered entries.</summary>
/// <param name="Name">NFC-normalized trimmed section name (may contain dots or spaces, never <c>[</c>, <c>]</c>, or <c>=</c>).</param>
/// <param name="Line">1-based line number of the section header.</param>
/// <param name="Entries">Key-value entries belonging to this section in file order.</param>
internal sealed record IniSection(string Name, int Line, IReadOnlyList<IniEntry> Entries)
{
    /// <summary>Returns all entries matching <paramref name="key"/> using ordinal comparison.</summary>
    public IReadOnlyList<IniEntry> GetAll(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return [.. Entries.Where(entry => entry.Key == key)];
    }

    /// <summary>
    /// Returns the single entry for <paramref name="key"/>, or <see langword="null"/> when absent.
    /// Throws <see cref="IniException"/> when <paramref name="key"/> appears more than once.
    /// </summary>
    public IniEntry? GetSingle(string key, string file)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(file);
        IniEntry? found = null;
        foreach (var entry in Entries)
        {
            if (entry.Key != key)
            {
                continue;
            }

            if (found is not null)
            {
                throw new IniException(
                    file,
                    entry.Line,
                    entry.KeyColumn,
                    key.Length,
                    $"{key} is given twice, first on line {found.Line}",
                    "keep one of them");
            }

            found = entry;
        }

        return found;
    }
}

/// <summary>A parsed document in Tazel's settings syntax together with its raw lines for lossless editing.</summary>
/// <param name="FileName">The path or display name of the source file.</param>
/// <param name="Sections">Parsed sections in file order.</param>
/// <param name="RawLines">Original lines (without line terminators) used by <see cref="IniEditor"/>.</param>
/// <param name="LineEnding">Detected line ending (<c>"\r\n"</c> or <c>"\n"</c>).</param>
/// <param name="SectionNameComparer">The comparer used when this document was parsed.</param>
internal sealed record IniDocument(
    string FileName,
    IReadOnlyList<IniSection> Sections,
    IReadOnlyList<string> RawLines,
    string LineEnding,
    StringComparer? SectionNameComparer = null)
{
    /// <summary>Effective comparer for section-name lookups.</summary>
    public StringComparer EffectiveSectionComparer => SectionNameComparer ?? StringComparer.Ordinal;

    /// <summary>Finds the first section matching <paramref name="name"/> using this document's comparer, or <see langword="null"/>.</summary>
    public IniSection? FindSection(string name) => FindSection(name, EffectiveSectionComparer);

    /// <summary>Finds the first section matching <paramref name="name"/> using <paramref name="comparer"/>, or <see langword="null"/>.</summary>
    public IniSection? FindSection(string name, StringComparer comparer)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(comparer);
        var normalized = name.Trim().Normalize(System.Text.NormalizationForm.FormC);
        return Sections.FirstOrDefault(section => comparer.Equals(section.Name, normalized));
    }
}

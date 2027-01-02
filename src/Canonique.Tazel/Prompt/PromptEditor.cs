// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Spectre.Console.Rendering;

namespace Canonique.Tazel.Prompt;

/// <summary>The entry that is being written: its text, its cursor, and a note under it until the next key.</summary>
/// <param name="history">The entries that were sent before.</param>
internal sealed class PromptEditor(PromptHistory history)
{
    private const string NextLine = "... ";

    private string _text = "";
    private int _at;
    private IReadOnlyList<string> _note = [];
    private bool _isInColumns;

    public string Text => _text;

    /// <summary>Puts <paramref name="text"/> in the place of what is there.</summary>
    public void Begin(string text)
    {
        (_text, _at) = (text, text.Length);
        Note("");
        history.Begin();
    }

    /// <summary>Says something under the entry until the next key.</summary>
    public void Note(string text) => (_note, _isInColumns) = (text.Length == 0 ? [] : [text], false);

    /// <summary>Takes a key that is about the text; <paramref name="directory"/> is where paths are completed.</summary>
    public void Take(PromptKey key, string directory)
    {
        Note("");
        switch (key.Kind)
        {
            case PromptKeyKind.Text:
                Insert(key.Text);
                break;
            case PromptKeyKind.NewLine:
                Insert("\n");
                break;
            case PromptKeyKind.Left:
                _at = Before(_at);
                break;
            case PromptKeyKind.Right:
                _at = After(_at);
                break;
            case PromptKeyKind.Home:
                _at = LineStart(_at);
                break;
            case PromptKeyKind.End:
                _at = LineEnd(_at);
                break;
            case PromptKeyKind.Up when LineStart(_at) is > 0 and var start:
                GoTo(LineStart(start - 1), _at - start);
                break;
            case PromptKeyKind.Up:
                Show(history.Older(_text));
                break;
            case PromptKeyKind.Down when LineEnd(_at) is var end && end < _text.Length:
                GoTo(end + 1, _at - LineStart(_at));
                break;
            case PromptKeyKind.Down:
                Show(history.Newer());
                break;
            case PromptKeyKind.Backspace:
                Remove(Before(_at), _at);
                break;
            case PromptKeyKind.Delete or PromptKeyKind.EndOfInput:
                Remove(_at, After(_at));
                break;
            case PromptKeyKind.Tab:
                Complete(directory);
                break;
            case PromptKeyKind.Interrupt:
                var isEmpty = _text.Length == 0;
                Begin("");
                Note(isEmpty ? ":quit or Ctrl+D leaves" : "");
                break;
            default:
                // A key that means nothing here.
                break;
        }
    }

    private void Insert(string text)
    {
        _text = _text.Insert(_at, text);
        _at += text.Length;
    }

    private void Remove(int from, int to)
    {
        _text = _text.Remove(from, to - from);
        _at = from;
    }

    private void Show(string? entry)
    {
        if (entry is not null)
        {
            (_text, _at) = (entry, entry.Length);
        }
    }

    private void Complete(string directory)
    {
        var completion = PromptCompletion.Of(_text, _at, directory);
        // The choices are there to read when the key could add nothing.
        (_note, _isInColumns) = (completion.Text == _text ? completion.Choices : [], true);
        (_text, _at) = (completion.Text, completion.At);
    }

    // A letter can be more than one char, and more than one code point.
    private int Before(int at)
    {
        var starts = StringInfo.ParseCombiningCharacters(_text);
        return starts.LastOrDefault(start => start < at);
    }

    private int After(int at) => at == _text.Length ? at : at + StringInfo.GetNextTextElementLength(_text, at);

    private int LineStart(int at) => at == 0 ? 0 : _text.LastIndexOf('\n', at - 1) + 1;

    private int LineEnd(int at) => _text.IndexOf('\n', at) is >= 0 and var end ? end : _text.Length;

    // The same place in another line, or its end when it is shorter; never inside a letter.
    private void GoTo(int start, int column)
    {
        var at = Math.Min(start + column, LineEnd(start));
        _at = at == start ? at : After(Before(at));
    }

    private static int WidthOf(string text) => new Segment(text).CellCount();

    // At most six rows of choices, in columns.
    private static List<string> Columns(IReadOnlyList<string> choices, int width)
    {
        const int most = 6;
        var cell = choices.Count == 0 ? 1 : Math.Min(choices.Max(WidthOf) + 2, width);
        var rows = choices.Chunk(Math.Max(1, width / cell)).Select(row => string.Concat(row.Select(one => one.PadRight(cell))).TrimEnd()).ToList();
        return rows.Count <= most ? rows : [.. rows.Take(most - 1), $"… and {rows.Count - most + 1} rows more"];
    }

    /// <summary>The entry in rows of at most <paramref name="width"/> cells, and where its cursor is in them.</summary>
    internal static (List<string> Rows, int Row, int Column) Layout(string sign, string text, int at, int width)
    {
        var rows = new List<string>();
        var row = new StringBuilder();
        var (used, cursor) = (0, (Row: 0, Column: 0));
        foreach (var letter in Letters(sign))
        {
            Put(letter);
        }

        var index = 0;
        foreach (var letter in Letters(text))
        {
            if (index == at)
            {
                cursor = (rows.Count, used);
            }

            index += letter.Length;
            if (letter is "\n")
            {
                End();
                Put(NextLine);
            }
            else
            {
                // A tab has no width of its own, and a terminal would jump.
                Put(letter is "\t" ? " " : letter);
            }
        }

        if (at == text.Length)
        {
            cursor = (rows.Count, used);
        }

        End();
        return (rows, cursor.Row, cursor.Column);

        void Put(string some)
        {
            var wide = WidthOf(some);
            if (used + wide > width && used > 0)
            {
                End();
            }

            row.Append(some);
            used += wide;
        }

        void End()
        {
            rows.Add(row.ToString());
            row.Clear();
            used = 0;
        }

        static IEnumerable<string> Letters(string some)
        {
            for (var each = StringInfo.GetTextElementEnumerator(some); each.MoveNext();)
            {
                yield return each.GetTextElement();
            }
        }
    }

    /// <summary>What to draw in a terminal of this size: <paramref name="above"/>, the entry behind <paramref name="sign"/>, and the note.</summary>
    public PromptView View(string sign, IReadOnlyList<string> above, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(above);
        // The last cell stays free, as terminals differ in where the cursor is behind it.
        var usable = Math.Max(width - 1, NextLine.Length + 2);
        var (rows, row, column) = Layout(sign, _text, _at, usable);
        var note = _isInColumns ? Columns(_note, usable) : [.. _note.SelectMany(line => Layout("", line, 0, usable).Rows)];

        // Rows that have left the screen cannot be drawn again, so a long entry shows the part around the cursor.
        var most = Math.Max(1, height - 1 - note.Count - above.Count);
        var first = Math.Clamp(row - most + 1, 0, Math.Max(0, rows.Count - 1));
        return new PromptView([.. above.Select(Faint), .. rows.Skip(first).Take(most), .. note.Select(Faint)], above.Count + row - first, column);

        string Faint(string line) => $"\e[2m{(WidthOf(line) <= usable ? line : string.Concat(line.Take(usable - 1)) + "…")}\e[22m";
    }
}

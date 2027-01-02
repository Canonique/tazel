// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace Canonique.Tazel.Prompt;

/// <summary>Where the entries of the prompt come from.</summary>
internal interface IPromptEntries
{
    /// <summary>The next entry, or null at the end of the input.</summary>
    /// <param name="sign">What stands before it.</param>
    /// <param name="directory">The directory it will run in.</param>
    /// <param name="cancel">Ends the wait.</param>
    Task<string?> NextAsync(string sign, string directory, CancellationToken cancel);

    /// <summary>Ctrl+C came while no command ran.</summary>
    void Interrupt();
}

/// <summary>
/// The line editor of the prompt. It draws the entry below what is there, over as many rows as it needs, and a note under it;
/// each key draws it again from its first row.
/// </summary>
/// <param name="input">Where the keys come from.</param>
/// <param name="output">The terminal.</param>
/// <param name="size">Its width and height now.</param>
/// <param name="history">The entries that were sent before.</param>
/// <param name="editing">Is told when it begins and ends to take the keys, Ctrl+C among them.</param>
internal sealed class PromptEditor(
    IAnsiConsoleInput input, TextWriter output, Func<(int Width, int Height)> size, PromptHistory history, Action<bool> editing) : IPromptEntries
{
    private const string NextLine = "... ";

    private readonly PromptKeys _keys = new(input);
    private string _sign = "";
    private string _directory = "";
    private string _text = "";
    private int _at;

    // What stands under the entry until the next key, and the row of the cursor below the first that is drawn.
    private IReadOnlyList<string> _note = [];
    private int _row;

    public void Interrupt()
    {
        // It gets Ctrl+C as a key.
    }

    public async Task<string?> NextAsync(string sign, string directory, CancellationToken cancel)
    {
        (_sign, _directory, _text, _at, _note, _row) = (sign, directory, "", 0, [], 0);
        history.Begin();
        editing(true);
        await output.WriteAsync(PromptKeys.On).ConfigureAwait(false);
        try
        {
            while (true)
            {
                Draw();
                var key = await _keys.ReadAsync(cancel).ConfigureAwait(false);
                _note = [];
                if (key is null || (key.Value.Kind == PromptKeyKind.EndOfInput && _text.Length == 0))
                {
                    return null;
                }

                if (key.Value.Kind is PromptKeyKind.Send or PromptKeyKind.SendLater && IsWhole())
                {
                    history.Add(_text);
                    return _text;
                }

                Take(key.Value);
            }
        }
        finally
        {
            // What was sent stays above the messages of its command.
            _at = _text.Length;
            Draw();
            await output.WriteAsync(PromptKeys.Off + "\r\n").ConfigureAwait(false);
            await output.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            editing(false);
        }
    }

    // An entry that cannot run stays in the editor, with what is wrong under it.
    private bool IsWhole()
    {
        try
        {
            PromptLanguage.Parse(_text);
            return true;
        }
        catch (PromptException error)
        {
            _note = [error.Message];
            return false;
        }
    }

    private void Take(PromptKey key)
    {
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
                Complete();
                break;
            case PromptKeyKind.Interrupt:
                _note = _text.Length == 0 ? [":quit or Ctrl+D leaves"] : [];
                (_text, _at) = ("", 0);
                history.Begin();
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

    private void Complete()
    {
        var completion = PromptCompletion.Of(_text, _at, _directory);
        // The choices are there to read when the key could add nothing.
        _note = completion.Text == _text ? Columns(completion.Choices) : [];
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

    private List<string> Columns(IReadOnlyList<string> choices)
    {
        const int most = 6;
        var width = Math.Max(1, size().Width - 1);
        var cell = choices.Count == 0 ? 1 : Math.Min(choices.Max(WidthOf) + 2, width);
        var rows = choices.Chunk(Math.Max(1, width / cell)).Select(row => string.Concat(row.Select(one => one.PadRight(cell))).TrimEnd()).ToList();
        return rows.Count <= most ? rows : [.. rows.Take(most - 1), $"… and {rows.Skip(most - 1).Count()} rows more"];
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

    private void Draw()
    {
        var (width, height) = size();
        // The last cell stays free, as terminals differ in where the cursor is behind it.
        var usable = Math.Max(width - 1, NextLine.Length + 2);
        var (rows, row, column) = Layout(_sign, _text, _at, usable);
        var note = _note.Select(line => WidthOf(line) <= usable ? line : string.Concat(line.Take(usable - 1)) + "…").ToList();

        // Rows that have left the screen cannot be drawn again, so a long entry shows the part around the cursor.
        var most = Math.Max(1, height - 1 - note.Count);
        var first = Math.Clamp(row - most + 1, 0, Math.Max(0, rows.Count - 1));
        var shown = rows.Skip(first).Take(most).ToList();
        row -= first;

        var drawn = new StringBuilder();
        Up(_row);
        drawn.Append("\r\e[J").AppendJoin("\r\n", shown);
        foreach (var line in note)
        {
            drawn.Append("\r\n\e[2m").Append(line).Append("\e[22m");
        }

        Up(shown.Count + note.Count - 1 - row);
        drawn.Append('\r');
        if (column > 0)
        {
            drawn.Append(CultureInfo.InvariantCulture, $"\e[{column}C");
        }

        output.Write(drawn.ToString());
        output.Flush();
        _row = row;

        void Up(int count)
        {
            if (count > 0)
            {
                drawn.Append(CultureInfo.InvariantCulture, $"\e[{count}A");
            }
        }
    }
}

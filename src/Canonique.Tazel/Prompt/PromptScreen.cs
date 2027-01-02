// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace Canonique.Tazel.Prompt;

/// <summary>What stands at the bottom of the terminal: its rows, and where the cursor is in them.</summary>
internal sealed record PromptView(IReadOnlyList<string> Rows, int Row, int Column);

/// <summary>
/// The terminal of the prompt: messages go up, and the editor stays below them. It may be called from any thread, as the
/// commands write while the editor is in use.
/// </summary>
internal sealed class PromptScreen(TextWriter terminal)
{
    private readonly System.Threading.Lock _gate = new();
    private PromptView? _view;
    private volatile bool _isShared;

    /// <summary>Whether more than one entry runs, so that each line has the number of its entry.</summary>
    public bool IsShared
    {
        get => _isShared;
        set => _isShared = value;
    }

    /// <summary>Draws the editor in the place of what was drawn before; null takes it away.</summary>
    public void Show(PromptView? view)
    {
        lock (_gate)
        {
            var drawn = new StringBuilder();
            Draw(drawn, "", view);
            Write(drawn);
        }
    }

    /// <summary>Writes whole lines above the editor.</summary>
    public void Write(string lines)
    {
        lock (_gate)
        {
            var drawn = new StringBuilder();
            Draw(drawn, lines, _view);
            Write(drawn);
        }
    }

    /// <summary>Writes sequences that draw nothing.</summary>
    public void Send(string sequences)
    {
        lock (_gate)
        {
            terminal.Write(sequences);
            terminal.Flush();
        }
    }

    /// <summary>What an entry writes to, which passes whole lines on; dispose it to pass on the last one.</summary>
    public TextWriter For(int number) => new Lines(this, number);

    // In one piece, so that nothing flickers in between.
    private void Write(StringBuilder drawn)
    {
        terminal.Write(drawn.ToString());
        terminal.Flush();
    }

    private void Draw(StringBuilder drawn, string lines, PromptView? view)
    {
        if (_view is not null)
        {
            Move(drawn, _view.Row, 'A');
            drawn.Append("\r\e[J");
        }

        drawn.Append(lines);
        _view = view;
        if (view is not null)
        {
            drawn.AppendJoin("\r\n", view.Rows);
            Move(drawn, view.Rows.Count - 1 - view.Row, 'A');
            drawn.Append('\r');
            Move(drawn, view.Column, 'C');
        }
    }

    private static void Move(StringBuilder drawn, int count, char direction)
    {
        if (count > 0)
        {
            drawn.Append(CultureInfo.InvariantCulture, $"\e[{count}{direction}");
        }
    }

    private sealed class Lines(PromptScreen screen, int number) : TextWriter
    {
        private readonly System.Threading.Lock _gate = new();
        private readonly StringBuilder _begun = new();

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value) => Write([value]);

        public override void Write(string? value) => Write(value.AsSpan());

        public override void Write(char[] buffer, int index, int count) => Write(buffer.AsSpan(index, count));

        public override void Write(ReadOnlySpan<char> buffer)
        {
            lock (_gate)
            {
                _begun.Append(buffer);
                var last = buffer.LastIndexOf('\n');
                if (last >= 0)
                {
                    var whole = _begun.Length - (buffer.Length - last - 1);
                    Pass(_begun.ToString(0, whole));
                    _begun.Remove(0, whole);
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            lock (_gate)
            {
                if (_begun.Length > 0)
                {
                    Pass(_begun.Append('\n').ToString());
                    _begun.Clear();
                }
            }

            base.Dispose(disposing);
        }

        private void Pass(string lines)
        {
            var mark = $"\e[2m[{number}]\e[22m ";
            screen.Write(screen.IsShared ? mark + lines[..^1].Replace("\n", "\n" + mark, StringComparison.Ordinal) + "\n" : lines);
        }
    }
}

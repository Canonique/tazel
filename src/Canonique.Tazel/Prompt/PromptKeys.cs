// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Spectre.Console;

namespace Canonique.Tazel.Prompt;

/// <summary>What a key asks the editor of the prompt to do.</summary>
internal enum PromptKeyKind
{
    /// <summary>Nothing it knows.</summary>
    Unknown,

    /// <summary>To insert text: a letter, or all that was pasted.</summary>
    Text,

    /// <summary>Enter: to send the entry.</summary>
    Send,

    /// <summary>Alt+Enter: to send it when what was sent before is done.</summary>
    SendLater,

    /// <summary>Shift+Enter or Ctrl+J: to begin a new line.</summary>
    NewLine,
    Left,
    Right,
    Up,
    Down,
    Home,
    End,
    Backspace,
    Delete,
    Tab,

    /// <summary>Ctrl+C.</summary>
    Interrupt,

    /// <summary>Ctrl+D.</summary>
    EndOfInput,
}

/// <summary>A key, with the text that it inserts.</summary>
internal readonly record struct PromptKey(PromptKeyKind Kind, string Text = "");

/// <summary>
/// Reads the keys of a terminal. .NET knows the sequences of terminfo and gives the letters of every other one apart, as of
/// the kitty keyboard protocol, which tells Shift+Enter from Enter, and of pasted text; they are put together here.
/// </summary>
internal sealed class PromptKeys(IAnsiConsoleInput input)
{
    /// <summary>Asks a terminal for the kitty protocol, where it only changes keys that were ambiguous, and to mark pasted text.</summary>
    public const string On = "\e[>1u\e[?2004h";

    /// <summary>Takes both back.</summary>
    public const string Off = "\e[?2004l\e[<u";

    private const char Escape = '\e';

    // The letters of a sequence come at once, but over a network they can come in two pieces.
    private static readonly TimeSpan Patience = TimeSpan.FromMilliseconds(25);

    /// <summary>The next key; null at the end of the input.</summary>
    public async Task<PromptKey?> ReadAsync(CancellationToken cancel)
    {
        if (await input.ReadKeyAsync(intercept: true, cancel).ConfigureAwait(false) is not { } info)
        {
            return null;
        }

        if (info.KeyChar != Escape)
        {
            return KeyOf(info);
        }

        if (!await IsMoreAsync(cancel).ConfigureAwait(false) || await LetterAsync(cancel).ConfigureAwait(false) is not '[')
        {
            return new PromptKey(PromptKeyKind.Unknown);
        }

        var body = new StringBuilder();
        while (await IsMoreAsync(cancel).ConfigureAwait(false) && await LetterAsync(cancel).ConfigureAwait(false) is { } letter)
        {
            if (letter is >= '@' and <= '~')
            {
                return letter is '~' && body.ToString() is "200" ? await PastedAsync(cancel).ConfigureAwait(false) : KeyOf(body.ToString(), letter);
            }

            body.Append(letter);
        }

        return new PromptKey(PromptKeyKind.Unknown);
    }

    private async Task<bool> IsMoreAsync(CancellationToken cancel)
    {
        if (!input.IsKeyAvailable())
        {
            await Task.Delay(Patience, cancel).ConfigureAwait(false);
        }

        return input.IsKeyAvailable();
    }

    private async Task<char?> LetterAsync(CancellationToken cancel) =>
        (await input.ReadKeyAsync(intercept: true, cancel).ConfigureAwait(false))?.KeyChar;

    // Up to ESC [201~. A terminal sends the new lines of a pasted text as Enter.
    private async Task<PromptKey> PastedAsync(CancellationToken cancel)
    {
        const string end = "\e[201~";
        var text = new StringBuilder();
        while (await LetterAsync(cancel).ConfigureAwait(false) is { } letter)
        {
            text.Append(letter);
            if (letter == end[^1] && text.Length >= end.Length && text.ToString(text.Length - end.Length, end.Length) == end)
            {
                text.Length -= end.Length;
                break;
            }
        }

        var lines = text.ToString().ReplaceLineEndings("\n");
        return new PromptKey(PromptKeyKind.Text, string.Concat(lines.Where(letter => letter is '\n' or '\t' || !char.IsControl(letter))));
    }

    private static PromptKey KeyOf(ConsoleKeyInfo info)
    {
        var isControl = info.Modifiers.HasFlag(ConsoleModifiers.Control);
        var isAlt = info.Modifiers.HasFlag(ConsoleModifiers.Alt);
        var kind = info.Key switch
        {
            ConsoleKey.Enter when isAlt => PromptKeyKind.SendLater,
            // Ctrl+J is Enter with a line feed in a terminal of Unix.
            ConsoleKey.Enter => info.Modifiers.HasFlag(ConsoleModifiers.Shift) || info.KeyChar == '\n' ? PromptKeyKind.NewLine : PromptKeyKind.Send,
            ConsoleKey.J when isControl && !isAlt => PromptKeyKind.NewLine,
            ConsoleKey.C when isControl && !isAlt => PromptKeyKind.Interrupt,
            ConsoleKey.D when isControl && !isAlt => PromptKeyKind.EndOfInput,
            ConsoleKey.LeftArrow => PromptKeyKind.Left,
            ConsoleKey.RightArrow => PromptKeyKind.Right,
            ConsoleKey.UpArrow => PromptKeyKind.Up,
            ConsoleKey.DownArrow => PromptKeyKind.Down,
            ConsoleKey.Home => PromptKeyKind.Home,
            ConsoleKey.End => PromptKeyKind.End,
            ConsoleKey.Backspace => PromptKeyKind.Backspace,
            ConsoleKey.Delete => PromptKeyKind.Delete,
            ConsoleKey.Tab => PromptKeyKind.Tab,
            _ => PromptKeyKind.Unknown,
        };
        // AltGr is Ctrl+Alt on Windows, and writes letters such as @ and \.
        return kind != PromptKeyKind.Unknown || char.IsControl(info.KeyChar) || isControl != isAlt
            ? new PromptKey(kind)
            : new PromptKey(PromptKeyKind.Text, info.KeyChar.ToString());
    }

    // ESC [ code ; modifiers u of the kitty protocol, ESC [ 27 ; modifiers ; code ~ of xterm, and arrows with modifiers
    // that terminfo does not name, such as those with num lock on.
    private static PromptKey KeyOf(string body, char last)
    {
        var numbers = body.Split(';').Select(part =>
            int.TryParse(part.Split(':')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 1).ToArray();
        var (code, modifiers) = (last, numbers) switch
        {
            ('u', [var key]) => (key, 1),
            ('u', [var key, var with, ..]) => (key, with),
            ('~', [27, var with, var key]) => (key, with),
            _ => (0, 1),
        };
        var (isShift, isAlt, isControl) = (((modifiers - 1) & 1) != 0, ((modifiers - 1) & 2) != 0, ((modifiers - 1) & 4) != 0);
        return new PromptKey((last, code) switch
        {
            (_, 13) => isAlt ? PromptKeyKind.SendLater : isShift ? PromptKeyKind.NewLine : PromptKeyKind.Send,
            (_, 'j') when isControl => PromptKeyKind.NewLine,
            (_, 'c') when isControl => PromptKeyKind.Interrupt,
            (_, 'd') when isControl => PromptKeyKind.EndOfInput,
            (_, 9) => PromptKeyKind.Tab,
            (_, 127) => PromptKeyKind.Backspace,
            ('A', _) => PromptKeyKind.Up,
            ('B', _) => PromptKeyKind.Down,
            ('C', _) => PromptKeyKind.Right,
            ('D', _) => PromptKeyKind.Left,
            ('H', _) => PromptKeyKind.Home,
            ('F', _) => PromptKeyKind.End,
            ('~', 0) when numbers[0] == 3 => PromptKeyKind.Delete,
            _ => PromptKeyKind.Unknown,
        });
    }
}

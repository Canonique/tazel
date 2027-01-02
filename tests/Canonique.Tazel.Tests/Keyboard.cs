// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Spectre.Console;

namespace Canonique.Tazel.Tests;

/// <summary>Gives the letters of a text as .NET gives those of a terminal: the sequences it knows are keys, the others letters.</summary>
internal sealed class Keyboard(string text) : IAnsiConsoleInput
{
    private static readonly (string Written, ConsoleKeyInfo Key)[] Known =
    [
        ("\e[A", new('\0', ConsoleKey.UpArrow, false, false, false)),
        ("\e[B", new('\0', ConsoleKey.DownArrow, false, false, false)),
        ("\e[C", new('\0', ConsoleKey.RightArrow, false, false, false)),
        ("\e[D", new('\0', ConsoleKey.LeftArrow, false, false, false)),
        ("\e[H", new('\0', ConsoleKey.Home, false, false, false)),
        ("\e[F", new('\0', ConsoleKey.End, false, false, false)),
        ("\e[3~", new('\0', ConsoleKey.Delete, false, false, false)),
        ("\e\r", new('\r', ConsoleKey.Enter, false, true, false)),
        ("\eb", new('b', ConsoleKey.B, false, true, false)),
        ("\r", new('\r', ConsoleKey.Enter, false, false, false)),
        ("\n", new('\n', ConsoleKey.Enter, false, false, true)),
        ("\t", new('\t', ConsoleKey.Tab, false, false, false)),
        ("\u007f", new('\u007f', ConsoleKey.Backspace, false, false, false)),
        ("\u0001", new('\0', ConsoleKey.Home, false, false, false)),
        ("\u0005", new('\0', ConsoleKey.End, false, false, false)),
        ("\u001f", new('\n', ConsoleKey.J, false, false, true)),
        ("\u0002", new('\u0002', ConsoleKey.B, false, false, true)),
        ("\u0003", new('\u0003', ConsoleKey.C, false, false, true)),
        ("\u0004", new('\u0004', ConsoleKey.D, false, false, true)),
        ("@", new('@', ConsoleKey.Q, false, true, true)),
    ];

    private int _at;

    public bool IsKeyAvailable() => _at < text.Length;

    public ConsoleKeyInfo? ReadKey(bool intercept)
    {
        if (!IsKeyAvailable())
        {
            return null;
        }

        foreach (var (written, key) in Known)
        {
            if (string.CompareOrdinal(text, _at, written, 0, written.Length) == 0)
            {
                _at += written.Length;
                return key;
            }
        }

        return new ConsoleKeyInfo(text[_at++], ConsoleKey.None, false, false, false);
    }

    public Task<ConsoleKeyInfo?> ReadKeyAsync(bool intercept, CancellationToken cancellationToken) => Task.FromResult(ReadKey(intercept));
}

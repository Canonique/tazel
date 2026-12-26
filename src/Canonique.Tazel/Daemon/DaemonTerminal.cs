// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System.IO;
using System.Text;
using Spectre.Console;

namespace Canonique.Tazel.Daemon;

/// <summary>What the daemon has to know of the client's standard output to draw for it.</summary>
/// <param name="IsTerminal">Whether it is a terminal, not a file or a pipe.</param>
/// <param name="Width">The columns of the terminal.</param>
/// <param name="Height">The rows of the terminal.</param>
internal sealed record DaemonTerminal(bool IsTerminal, int Width, int Height)
{
    private const int FallbackWidth = 80;
    private const int FallbackHeight = 24;

    /// <summary>The terminal of this process.</summary>
    public static DaemonTerminal Current()
    {
        if (System.Console.IsOutputRedirected)
        {
            return new DaemonTerminal(false, FallbackWidth, FallbackHeight);
        }

        try
        {
            return new DaemonTerminal(true, Positive(System.Console.WindowWidth, FallbackWidth),
                Positive(System.Console.WindowHeight, FallbackHeight));
        }
        catch (IOException)
        {
            return new DaemonTerminal(true, FallbackWidth, FallbackHeight);
        }
    }

    /// <summary>The output for Spectre.Console that writes to <paramref name="writer"/> as if it were this terminal.</summary>
    public IAnsiConsoleOutput For(TextWriter writer) => new Output(this, writer);

    private static int Positive(int value, int fallback) => value > 0 ? value : fallback;

    private sealed class Output(DaemonTerminal terminal, TextWriter writer) : IAnsiConsoleOutput
    {
        public TextWriter Writer => writer;

        public bool IsTerminal => terminal.IsTerminal;

        public int Width => Positive(terminal.Width, FallbackWidth);

        public int Height => Positive(terminal.Height, FallbackHeight);

        public void SetEncoding(Encoding encoding)
        {
            // The client's terminal is UTF-8, else the client would have run the command itself.
        }
    }
}

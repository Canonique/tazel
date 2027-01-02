// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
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
    /// <summary>
    /// The variable with which <c>tazel prompt</c> tells a command that its pipe ends at a terminal of so many columns and
    /// rows, <c>120x40</c>. The client in C reads it too.
    /// </summary>
    public const string Variable = "TAZEL_PROMPT_TERMINAL";

    private const int FallbackWidth = 80;
    private const int FallbackHeight = 24;

    /// <summary>The terminal that the prompt shows the output of this process on, or null without a prompt.</summary>
    public static DaemonTerminal? OfPrompt() => Read(Environment.GetEnvironmentVariable(Variable));

    /// <summary>Reads what <see cref="ToString"/> wrote.</summary>
    internal static DaemonTerminal? Read(string? text) =>
        text?.Split('x') is [var columns, var rows] &&
        int.TryParse(columns, NumberStyles.None, CultureInfo.InvariantCulture, out var width) &&
        int.TryParse(rows, NumberStyles.None, CultureInfo.InvariantCulture, out var height)
            ? new DaemonTerminal(true, Positive(width, FallbackWidth), Positive(height, FallbackHeight))
            : null;

    /// <summary>Its size, as in <see cref="Variable"/>.</summary>
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Width}x{Height}");

    /// <summary>The terminal of this process.</summary>
    public static DaemonTerminal Current() => OfPrompt() ??
        Of(System.Console.IsOutputRedirected, () => (System.Console.WindowWidth, System.Console.WindowHeight));

    /// <summary>A terminal of the size that <paramref name="size"/> gives, or none if the output is redirected.</summary>
    internal static DaemonTerminal Of(bool redirected, Func<(int Width, int Height)> size)
    {
        if (redirected)
        {
            return new DaemonTerminal(false, FallbackWidth, FallbackHeight);
        }

        try
        {
            var (width, height) = size();
            return new DaemonTerminal(true, Positive(width, FallbackWidth), Positive(height, FallbackHeight));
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

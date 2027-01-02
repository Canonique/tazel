// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Canonique.Tazel.Prompt;

/// <summary>
/// Entries line by line, from a pipe, or from a terminal that cannot move its cursor: a line, and those after it while
/// something is missing.
/// </summary>
/// <param name="input">Where the lines come from.</param>
/// <param name="shown">The terminal, or null for a pipe, which nobody looks at.</param>
internal sealed class PromptLines(TextReader input, TextWriter? shown)
{
    private volatile bool _isInterrupted;
    private string _sign = "";

    /// <summary>Whether somebody looks at them.</summary>
    public bool IsShown => shown is not null;

    /// <summary>Ctrl+C came while no command ran.</summary>
    public void Interrupt()
    {
        _isInterrupted = true;
        EndLine();
        Show(_sign);
    }

    /// <summary>The next entry, behind <paramref name="sign"/>, or null at the end of the input.</summary>
    public async Task<string?> NextAsync(string sign, CancellationToken cancel)
    {
        _sign = sign;
        _isInterrupted = false;
        var entry = "";
        while (true)
        {
            Show(entry.Length == 0 ? sign : "... ");
            if (await input.ReadLineAsync(cancel).ConfigureAwait(false) is not { } line)
            {
                // The line of the prompt has no end yet.
                EndLine();
                return entry.Length == 0 ? null : entry;
            }

            if (_isInterrupted)
            {
                // Ctrl+C took back what was there before this line.
                _isInterrupted = false;
                entry = "";
            }

            entry = entry.Length == 0 ? line : entry + "\n" + line;
            if (!IsIncomplete(entry))
            {
                return entry;
            }
        }
    }

    private void EndLine() => shown?.WriteLine();

    private void Show(string sign)
    {
        shown?.Write(sign);
        shown?.Flush();
    }

    private static bool IsIncomplete(string entry)
    {
        try
        {
            PromptLanguage.Parse(entry);
            return false;
        }
        catch (PromptException error)
        {
            return error.IsIncomplete;
        }
    }
}

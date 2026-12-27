// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;

namespace Canonique.Tazel.Driver;

/// <summary>
/// The digest of each source that Clang writes into debug information of DWARF 5. With it, an edited comment changes the
/// object; a debugger uses it only to say that a source is not the one of the program. Clang can leave it out, by an
/// option of its inner command, which it does not promise to keep. So it is tried, and the objects are compared.
/// </summary>
internal static class SourceDigests
{
    /// <summary>What tells Clang to leave the digests out.</summary>
    public static IReadOnlyList<string> Off { get; } = ["-Xclang", "-gsrc-hash=none"];

    /// <summary>Whether <paramref name="command"/> makes Clang write them.</summary>
    public static bool AreIn(IReadOnlyList<string> command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var debug = false;
        var old = false;
        foreach (var argument in command)
        {
            if (argument == Off[1])
            {
                return false;
            }

            debug = argument.StartsWith("-g", StringComparison.Ordinal) ? argument != "-g0" : debug;
            old = argument.StartsWith("-gdwarf", StringComparison.Ordinal) ? argument is "-gdwarf-4" or "-gdwarf-3" or "-gdwarf-2" : old;
        }

        return debug && !old;
    }

    /// <summary>Whether <paramref name="compiler"/>, a Clang, writes the same object for another comment when told to leave them out.</summary>
    public static bool CanBeLeftOut(string compiler) => CompilerTrials.Passes("source-digests", [compiler], Off, directory =>
    {
        var source = Path.Combine(directory, "source.c");
        var written = Path.Combine(directory, "source.o");
        return Compiled("one") is { } one && Compiled("another") is { } another && one.AsSpan().SequenceEqual(another);

        byte[]? Compiled(string comment)
        {
            File.WriteAllText(source, $"int f(int a) {{ return a; }} // {comment}\n");
            return CompilerTrials.Runs(compiler, directory, ["-g", .. Off, "-c", "source.c", "-o", "source.o"]) ? File.ReadAllBytes(written) : null;
        }
    });
}

// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Canonique.Tazel.Driver;

/// <summary>
/// Whether a compiler links with LLD here. It does so several times faster than with GNU ld, which GCC and Clang take on
/// Linux when nobody says otherwise. Being installed is not enough: an old GCC does not know <c>-fuse-ld=lld</c>, and LLD
/// refuses some options that GNU ld takes. So an empty program is linked once for each compiler, LLD and set of linker
/// options, and the answer is kept below <c>$TAZEL_HOME/Cache</c>.
/// </summary>
internal static class FastLinker
{
    /// <summary>The program compilers look for when they are told to use LLD.</summary>
    public const string Program = "ld.lld";

    /// <summary>What tells GCC and Clang to link with LLD. The last such flag counts, so one the user gives wins.</summary>
    public const string Flag = "-fuse-ld=lld";

    /// <summary>The name of these answers among those of <see cref="CompilerTrials"/>.</summary>
    internal const string Answers = "linkers";

    // What names a linker script, objects for link-time optimization, libraries that Tazel did not make, or another place or
    // target to take the linker for.
    private static readonly string[] Reserved =
        ["-flto", "-T", "-L", "-l:", "-B", "--sysroot", "-target", "--target", "--gcc-toolchain", "--ld-path", "-specs", "--specs"];

    /// <summary>
    /// Whether <paramref name="command"/> has an option with which the trial would say nothing about the real link: LLD
    /// reads no objects that GCC made for link-time optimization, which a library from elsewhere may hold, and is stricter
    /// with scripts; and a compiler told where or for what to look may find another linker than in the trial.
    /// </summary>
    /// <param name="command">The link.</param>
    /// <param name="made">The objects and libraries in it that this build makes.</param>
    public static bool IsOutOfPlace(IReadOnlyList<string> command, IEnumerable<string> made)
    {
        ArgumentNullException.ThrowIfNull(command);
        var own = made.ToHashSet(StringComparer.Ordinal);
        return command.Any(argument => argument.Contains("-script", StringComparison.Ordinal) ||
            argument.Contains(",-T", StringComparison.Ordinal) ||
            Array.Exists(Reserved, option => argument.StartsWith(option, StringComparison.Ordinal)) ||
            (Path.GetExtension(argument) is ".a" or ".o" && !own.Contains(argument)));
    }

    /// <summary>
    /// The options of a link command that go to the linker itself or choose the kind of program (<c>-m32</c>), without
    /// those Tazel adds, which every linker takes and which differ from target to target.
    /// </summary>
    public static IReadOnlyList<string> OptionsIn(IReadOnlyList<string> command) =>
        command.Where((argument, index) => (index > 0 && command[index - 1] == "-Xlinker") || IsOfTheUser(argument)).ToList();

    private static bool IsOfTheUser(string argument) =>
        argument == "-Xlinker" || argument.StartsWith("-m", StringComparison.Ordinal) ||
        (argument.StartsWith("-Wl,", StringComparison.Ordinal) &&
            !argument.StartsWith("-Wl,-soname,", StringComparison.Ordinal) &&
            !argument.StartsWith("-Wl,-rpath,", StringComparison.Ordinal) &&
            argument is not ("-Wl,--whole-archive" or "-Wl,--no-whole-archive"));

    /// <summary>Whether <paramref name="compiler"/>, a GCC or Clang, links a program with the LLD on PATH and <paramref name="options"/>.</summary>
    public static bool WorksWith(string compiler, IReadOnlyList<string> options, TimeSpan? patience = null)
    {
        ArgumentNullException.ThrowIfNull(compiler);
        ArgumentNullException.ThrowIfNull(options);
        // An option with a path may name a file to write, such as a map, and a trial must not touch files of the user.
        return !options.Any(option => option.Contains('/', StringComparison.Ordinal)) && Host.Which(Program) is { } linker &&
            CompilerTrials.Passes(Answers, [compiler, linker], options, directory =>
            {
                File.WriteAllText(Path.Combine(directory, "program.c"), "int main(void) { return 0; }\n");
                return CompilerTrials.Runs(compiler, directory, [Flag, .. options, "program.c", "-o", "program"], patience);
            });
    }
}

// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Canonique.Tazel.Dsl.Configuration;
using Canonique.Tazel.Project;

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

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private static readonly ConcurrentDictionary<string, bool> Known = new(StringComparer.Ordinal);

    // What names a linker script, objects for link-time optimization, or another place or target to take the linker for.
    private static readonly string[] Reserved =
        ["-flto", "-T", "-B", "--sysroot", "-target", "--target", "--gcc-toolchain", "--ld-path", "-specs", "--specs"];

    /// <summary>
    /// Whether <paramref name="command"/> has an option with which the trial would say nothing about the real link: LLD
    /// reads no objects that GCC made for link-time optimization and is stricter with scripts, and a compiler told where
    /// or for what to look may find another linker than in the trial.
    /// </summary>
    public static bool IsOutOfPlace(IReadOnlyList<string> command) =>
        command.Any(argument => argument.Contains("-script", StringComparison.Ordinal) || argument.Contains(",-T", StringComparison.Ordinal) ||
            Array.Exists(Reserved, option => argument.StartsWith(option, StringComparison.Ordinal)));

    /// <summary>
    /// The options of a link command that go to the linker itself or choose the kind of program (<c>-m32</c>), without
    /// those Tazel adds, which every linker takes and which differ from target to target.
    /// </summary>
    public static IReadOnlyList<string> OptionsIn(IReadOnlyList<string> command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var options = new List<string>();
        for (var index = 0; index < command.Count; index++)
        {
            var argument = command[index];
            if (argument == "-Xlinker" && index + 1 < command.Count)
            {
                options.Add(argument);
                options.Add(command[++index]);
            }
            else if (argument.StartsWith("-m", StringComparison.Ordinal))
            {
                options.Add(argument);
            }
            else if (argument.StartsWith("-Wl,", StringComparison.Ordinal) &&
                !argument.StartsWith("-Wl,-soname,", StringComparison.Ordinal) &&
                !argument.StartsWith("-Wl,-rpath,", StringComparison.Ordinal) &&
                argument is not ("-Wl,--whole-archive" or "-Wl,--no-whole-archive"))
            {
                options.Add(argument);
            }
        }

        return options;
    }

    /// <summary>Whether <paramref name="compiler"/>, a GCC or Clang, links a program with the LLD on PATH and <paramref name="options"/>.</summary>
    public static bool WorksWith(string compiler, IReadOnlyList<string> options, TimeSpan? patience = null)
    {
        ArgumentNullException.ThrowIfNull(compiler);
        ArgumentNullException.ThrowIfNull(options);
        if (Host.Which(Program) is not { } linker || Identity(compiler) is not { } first || Identity(linker) is not { } second)
        {
            return false;
        }

        // Another version of either is another pair, whatever its path.
        var pair = Digests.Sha256(Encoding.UTF8.GetBytes($"1\n{first}\n{second}\n{string.Join('\n', options)}\n"));
        return Known.GetOrAdd(pair, name => Kept(name) ?? Keep(name, Links(compiler, options, patience ?? Patience)));
    }

    private static string? Identity(string program)
    {
        if (!File.Exists(program))
        {
            // Starting it for the link says so, with its name.
            return null;
        }

        var file = File.ResolveLinkTarget(program, returnFinalTarget: true)?.FullName ?? program;
        return FileStamps.Of(file) is var (stamp, _) ? $"{program}\n{file}\n{stamp}" : null;
    }

    private static string FileOf(string pair) => Path.Combine(TazelHome.Directory(), "Cache", "linkers", pair);

    /// <summary>The answer an earlier process kept for <paramref name="pair"/>; null without a readable one.</summary>
    internal static bool? Kept(string pair)
    {
        try
        {
            return File.ReadAllText(FileOf(pair)) switch
            {
                "yes" => true,
                "no" => false,
                _ => null,
            };
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // The answer is as right without the file, which only spares the next process the question.
    private static bool Keep(string pair, bool works)
    {
        try
        {
            var file = FileOf(pair);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, works ? "yes" : "no");
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException)
        {
            // Asked again by the next process.
        }

        return works;
    }

    // In a directory of its own, so an option that names a file of the module fails here, and the compiler's linker stays.
    private static bool Links(string compiler, IReadOnlyList<string> options, TimeSpan patience)
    {
        var directory = Directory.CreateTempSubdirectory("tazel-linker-");
        try
        {
            File.WriteAllText(Path.Combine(directory.FullName, "program.c"), "int main(void) { return 0; }\n");
            var start = new ProcessStartInfo(compiler)
            {
                WorkingDirectory = directory.FullName,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var argument in (string[])[Flag, .. options, "program.c", "-o", "program"])
            {
                start.ArgumentList.Add(argument);
            }

            using var process = Process.Start(start)!;
            // Read, so that a compiler with much to say does not wait for a reader.
            process.ErrorDataReceived += (_, _) => { };
            process.OutputDataReceived += (_, _) => { };
            process.BeginErrorReadLine();
            process.BeginOutputReadLine();
            process.StandardInput.Close();
            if (!process.WaitForExit(patience))
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(Patience);
                return false;
            }

            return process.ExitCode == 0;
        }
        catch (Exception problem) when (problem is Win32Exception or IOException or InvalidOperationException)
        {
            return false;
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}

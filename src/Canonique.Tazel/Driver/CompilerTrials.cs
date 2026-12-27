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
/// Finds out by trying whether a compiler here can do something, once for each version of the programs that take part. The
/// answers are kept below <c>$TAZEL_HOME/Cache</c>. A trial that fails for any reason is a no.
/// </summary>
internal static class CompilerTrials
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private static readonly ConcurrentDictionary<string, bool> Known = new(StringComparer.Ordinal);

    /// <summary>The answer of <paramref name="trial"/>, which gets a directory of its own, or the one known from before.</summary>
    /// <param name="kind">What is tried; a directory of answers has this name.</param>
    /// <param name="programs">The programs whose versions decide, by their full paths; without one of them the answer is no.</param>
    /// <param name="options">What else decides.</param>
    /// <param name="trial">The trial.</param>
    public static bool Passes(string kind, IReadOnlyList<string> programs, IReadOnlyList<string> options, Func<string, bool> trial)
    {
        var text = new StringBuilder("2\n");
        foreach (var program in programs)
        {
            if (Identity(program) is not { } identity)
            {
                return false;
            }

            text.Append(identity).Append('\n');
        }

        // Another version of a program is another question, whatever its path.
        var name = Digests.Sha256(Encoding.UTF8.GetBytes(text.AppendJoin('\n', options).ToString()));
        return Known.GetOrAdd($"{kind}/{name}", _ => Kept(kind, name) ?? Keep(kind, name, Tried(trial)));
    }

    /// <summary>Whether <paramref name="compiler"/> ends well with <paramref name="arguments"/> in <paramref name="directory"/>, and in time.</summary>
    public static bool Runs(string compiler, string directory, IEnumerable<string> arguments, TimeSpan? patience = null)
    {
        var start = new ProcessStartInfo(compiler)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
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
        if (!process.WaitForExit(patience ?? Patience))
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit(Patience);
            return false;
        }

        return process.ExitCode == 0;
    }

    private static string? Identity(string program)
    {
        if (!File.Exists(program))
        {
            // Starting it for the build says so, with its name.
            return null;
        }

        var file = File.ResolveLinkTarget(program, returnFinalTarget: true)?.FullName ?? program;
        return FileStamps.Of(file) is var (stamp, _) ? $"{program}\n{file}\n{stamp}" : null;
    }

    private static string FileOf(string kind, string name) => Path.Combine(TazelHome.Directory(), "Cache", kind, name);

    /// <summary>The answer an earlier process kept; null without a readable one.</summary>
    internal static bool? Kept(string kind, string name)
    {
        try
        {
            return File.ReadAllText(FileOf(kind, name)) switch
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
    private static bool Keep(string kind, string name, bool passed)
    {
        try
        {
            var file = FileOf(kind, name);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, passed ? "yes" : "no");
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException)
        {
            // Asked again by the next process.
        }

        return passed;
    }

    private static bool Tried(Func<string, bool> trial)
    {
        string? directory = null;
        try
        {
            directory = Directory.CreateTempSubdirectory("tazel-trial-").FullName;
            return trial(directory);
        }
        catch (Exception problem) when (problem is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
        finally
        {
            Remove(directory);
        }
    }

    private static void Remove(string? directory)
    {
        try
        {
            if (directory is not null)
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException)
        {
            // A small file left in the directory for temporary files does no harm.
        }
    }
}

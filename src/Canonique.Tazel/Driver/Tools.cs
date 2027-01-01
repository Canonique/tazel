// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Driver;

/// <summary>
/// The programs of this machine that make the outputs of an action: its compiler, archiver and linker. They are read as its
/// sources are, so another version of one under the same path, as a package manager installs it, makes the outputs again.
/// </summary>
internal static class Tools
{
    /// <summary>Stands in a record for a program that is not there, as on a machine whose actions run elsewhere.</summary>
    public static string Missing { get; } = Digests.Sha256("missing"u8.ToArray());

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    // By the path and the stamp of the program, so a program that changed is asked again.
    private static readonly ConcurrentDictionary<string, Lazy<string?>> Known = new(StringComparer.Ordinal);

    /// <summary>The full paths of the programs of <paramref name="action"/>; none for a step, which Tazel knows nothing about.</summary>
    /// <param name="action">The action.</param>
    /// <param name="which">Finds a program on PATH.</param>
    public static IReadOnlyList<string> Of(BuildAction action, Func<string, string?> which)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(which);
        if (action.Kind == ActionKind.Step || action.Work is not null)
        {
            return [];
        }

        var tools = new List<string>();
        // A program of the module is an input, and compared as one.
        if (!action.Inputs.Contains(action.Command[0], StringComparer.Ordinal) && PathOf(action, action.Command[0], which) is { } first)
        {
            tools.Add(first);
        }

        // Another program may stand before the compiler, such as ccache.
        tools.AddRange(action.Command.Skip(1).TakeWhile(part => Path.IsPathFullyQualified(part) &&
            !action.Inputs.Contains(part, StringComparer.Ordinal) && !action.Outputs.Contains(part, StringComparer.Ordinal)));
        if (action.Kind == ActionKind.Link && tools.Count > 0 && LinkerOf(action, tools[^1], which) is { } linker)
        {
            tools.Add(linker);
        }

        return [.. tools.Distinct(StringComparer.Ordinal)];
    }

    private static string? PathOf(BuildAction action, string program, Func<string, string?> which)
    {
        if (Path.IsPathFullyQualified(program))
        {
            return program;
        }

        return program.Contains('/', StringComparison.Ordinal)
            ? File.Exists(action.Full(program)) ? action.Full(program) : null
            : which(program);
    }

    /// <summary>
    /// What tells <paramref name="program"/> from another version of itself; null when there is no such file. It is the
    /// digest of the file with what it answers to <c>--version</c>, since a compiler may be a small program that loads the
    /// rest from libraries. The same version installed again is the same program.
    /// </summary>
    public static string? IdentityOf(string program)
    {
        ArgumentNullException.ThrowIfNull(program);
        return FileStamps.Of(program) is var (stamp, _)
            ? Known.GetOrAdd($"{program}\n{stamp}", _ => new Lazy<string?>(() => Read(program))).Value
            : null;
    }

    // The linker that the compiler starts, as far as its command and its name say. A compiler for another platform, such as
    // aarch64-linux-gnu-g++, takes the linker of that name.
    private static string? LinkerOf(BuildAction action, string compiler, Func<string, string?> which)
    {
        var command = action.Command;
        // The last one counts.
        string? Last(string option) => command.LastOrDefault(part => part.StartsWith(option, StringComparison.Ordinal))?[option.Length..];
        var choice = Last("--ld-path=") ?? Last("-fuse-ld=");
        if (choice is not null && Path.IsPathFullyQualified(choice))
        {
            return choice;
        }

        string[] names = choice is null ? ["ld"] : [$"ld.{choice}", $"ld64.{choice}", $"{choice}-link"];
        // Without the version at the end of a name such as g++-15.
        var name = Path.GetFileName(compiler).TrimEnd("0123456789.".ToCharArray()).TrimEnd('-');
        var platform = name[..(name.LastIndexOf('-') + 1)];
        // What -B gives comes first.
        // A place that is no directory is how the path begins, as in -B/opt/bin/x-.
        return PlacesOf(command).Select(action.Full).SelectMany(place => names.Select(linker => Directory.Exists(place) ? Path.Combine(place, linker) : place + linker))
            .FirstOrDefault(Host.IsProgram)
            ?? names.Select(linker => platform + linker).Concat(names).Select(which).FirstOrDefault(found => found is not null);
    }

    // What -B gives, written as -Bplace or as -B place, in the order it is searched.
    private static IEnumerable<string> PlacesOf(IReadOnlyList<string> command)
    {
        var next = false;
        foreach (var part in command)
        {
            if (next)
            {
                yield return part;
            }
            else if (part.Length > 2 && part.StartsWith("-B", StringComparison.Ordinal))
            {
                yield return part[2..];
            }

            next = !next && part == "-B";
        }
    }

    private static string? Read(string program)
    {
        try
        {
            using var stream = File.OpenRead(program);
            var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream));
            return Digests.Sha256(Encoding.UTF8.GetBytes($"{digest}\n{VersionOf(program, Patience)}"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // What it says when it knows the option; the digest stands alone for one that does not.
    internal static string VersionOf(string program, TimeSpan patience)
    {
        var start = new ProcessStartInfo(program, ["--version"])
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment["LC_ALL"] = "C";
        try
        {
            using var process = Process.Start(start)!;
            process.StandardInput.Close();
            process.ErrorDataReceived += (_, _) => { };
            process.BeginErrorReadLine();
            var said = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(patience))
            {
                process.Kill(entireProcessTree: true);
                return "";
            }

            return process.ExitCode == 0 ? said.GetAwaiter().GetResult() : "";
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or IOException)
        {
            return "";
        }
    }
}

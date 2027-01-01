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

    private const string LinkerChoice = "-fuse-ld=";

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    // By the path and the stamp of the program, so a program that changed is asked again.
    private static readonly ConcurrentDictionary<string, Lazy<string?>> Known = new(StringComparer.Ordinal);

    /// <summary>The full paths of the programs of <paramref name="action"/>; none for a step, which Tazel knows nothing about.</summary>
    public static IReadOnlyList<string> Of(BuildAction action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (action.Kind == ActionKind.Step || action.Work is not null)
        {
            return [];
        }

        // Another program may stand before the compiler, such as ccache.
        var tools = action.Command.TakeWhile(part =>
            Path.IsPathFullyQualified(part) && !action.Inputs.Contains(part, StringComparer.Ordinal) &&
            !action.Outputs.Contains(part, StringComparer.Ordinal)).ToList();
        if (tools.Count == 0 && Host.Which(action.Command[0]) is { } found)
        {
            tools.Add(found);
        }

        if (action.Kind == ActionKind.Link && LinkerOf(action.Command) is { } linker)
        {
            tools.Add(linker);
        }

        return [.. tools.Distinct(StringComparer.Ordinal)];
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

    // The linker that the compiler starts, as far as its command says and PATH has it.
    private static string? LinkerOf(IReadOnlyList<string> command)
    {
        // The last one counts.
        var choice = command.LastOrDefault(part => part.StartsWith(LinkerChoice, StringComparison.Ordinal))?[LinkerChoice.Length..];
        string[] names = choice is null ? ["ld"] : Path.IsPathFullyQualified(choice) ? [choice] : [$"ld.{choice}", $"ld64.{choice}", $"{choice}-link"];
        return names.Select(Host.Which).FirstOrDefault(found => found is not null);
    }

    private static string? Read(string program)
    {
        try
        {
            using var stream = File.OpenRead(program);
            var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream));
            return Digests.Sha256(Encoding.UTF8.GetBytes($"{digest}\n{VersionOf(program)}"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // What it says when it knows the option; the digest stands alone for one that does not.
    private static string VersionOf(string program)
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
            if (!process.WaitForExit(Patience))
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

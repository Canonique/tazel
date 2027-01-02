// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Canonique.Tazel.Prompt;

/// <summary>
/// Runs a command of Tazel for the prompt, each in a process of its own: one that hangs or crashes leaves the prompt alone, and
/// the settings of the .NET runtime of one do not stay for the next. The client in C hands build, test and query to the daemon.
/// </summary>
/// <param name="program">The program of Tazel, and the arguments that come before those of every command.</param>
/// <param name="isInteractive">Whether the commands may read from the terminal; else they get no input.</param>
internal sealed class PromptProcess(IReadOnlyList<string> program, bool isInteractive)
{
    /// <summary>This Tazel: the client in C beside it, or the way this process was started.</summary>
    public static IReadOnlyList<string> Itself(string processPath, string directory)
    {
        if (string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            return [processPath, typeof(PromptProcess).Assembly.Location];
        }

        var client = Path.Combine(directory, OperatingSystem.IsWindows() ? "tazel.exe" : "tazel");
        return [File.Exists(client) ? client : processPath];
    }

    public async Task<int> RunAsync(IReadOnlyList<string> words, PromptOutput output, string directory, CancellationToken cancel)
    {
        List<string> command = [.. program, .. words];
        // A shell gives both streams the same open file, which keeps the order of what is written; .NET cannot.
        var isPiped = output != PromptOutput.Plain && OperatingSystem.IsWindows();
        if (output != PromptOutput.Plain && !isPiped)
        {
            command = ["/bin/sh", "-c", Script(output), "tazel", output.Output.File ?? "", output.Errors.File ?? "", .. command];
        }

        var start = new ProcessStartInfo(command[0], command[1..])
        {
            UseShellExecute = false,
            WorkingDirectory = directory,
            RedirectStandardInput = !isInteractive,
            RedirectStandardOutput = isPiped,
            RedirectStandardError = isPiped,
        };
        if (!OperatingSystem.IsWindows())
        {
            start.Environment["PWD"] = directory;
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{command[0]} did not start");
        if (!isInteractive)
        {
            process.StandardInput.Close();
        }

        try
        {
            if (isPiped)
            {
                await CopyAsync(process, output, cancel).ConfigureAwait(false);
            }

            await process.WaitForExitAsync(cancel).ConfigureAwait(false);
            return process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
    }

    /// <summary>
    /// Leads the output as <paramref name="output"/> says and becomes the program. The files were made before, so the script
    /// writes to their ends, and two streams that name the same file do not write over each other.
    /// </summary>
    internal static string Script(PromptOutput output) =>
        "o=$1; e=$2; shift 2; exec \"$@\"" +
        (output.Errors is { File: null, IsErrors: false } ? " 2>&1" : "") +
        (output.Output is { File: null, IsErrors: true } ? " 1>&2" : "") +
        (output.Output.File is null ? "" : " >>\"$o\"") +
        (output.Errors.File is null ? "" : output.Errors == output.Output ? " 2>&1" : " 2>>\"$e\"");

    private static async Task CopyAsync(Process process, PromptOutput output, CancellationToken cancel)
    {
        var one = Open(output.Output);
        await using (one.ConfigureAwait(false))
        {
            var other = output.Errors == output.Output ? one : Open(output.Errors);
            await using (other.ConfigureAwait(false))
            {
                using var gate = new SemaphoreSlim(1);
                await Task.WhenAll(
                    PumpAsync(process.StandardOutput.BaseStream, one, gate, cancel),
                    PumpAsync(process.StandardError.BaseStream, other, gate, cancel)).ConfigureAwait(false);
            }
        }

        static Stream Open(PromptSink sink) => sink.File is { } file ? new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)
            : sink.IsErrors ? Console.OpenStandardError() : Console.OpenStandardOutput();
    }

    private static async Task PumpAsync(Stream from, Stream to, SemaphoreSlim gate, CancellationToken cancel)
    {
        var buffer = new byte[16 * 1024];
        while (await from.ReadAsync(buffer, cancel).ConfigureAwait(false) is > 0 and var count)
        {
            await gate.WaitAsync(cancel).ConfigureAwait(false);
            try
            {
                await to.WriteAsync(buffer.AsMemory(0, count), cancel).ConfigureAwait(false);
                await to.FlushAsync(cancel).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }
    }
}

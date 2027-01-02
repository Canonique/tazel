// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Daemon;

namespace Canonique.Tazel.Prompt;

/// <summary>How the output of commands is shown while the editor has the terminal.</summary>
/// <param name="Writer">Makes a writer for one stream, which passes on whole lines.</param>
/// <param name="Terminal">The terminal they end up on, which the commands draw for.</param>
/// <param name="IsBeside">Whether other commands run: the daemon does one at a time, so these do without it.</param>
internal sealed record PromptShown(Func<TextWriter> Writer, DaemonTerminal Terminal, bool IsBeside);

/// <summary>
/// Runs a command of Tazel for the prompt, each in a process of its own: one that hangs or crashes leaves the prompt alone, and
/// the settings of the .NET runtime of one do not stay for the next. The client in C hands build, test and query to the daemon.
/// </summary>
/// <param name="program">The program of Tazel, and the arguments that come before those of every command.</param>
/// <param name="isInteractive">Whether the commands may read from the terminal; else they get no input.</param>
internal sealed class PromptProcess(IReadOnlyList<string> program, bool isInteractive)
{
    private static readonly TimeSpan LastWords = TimeSpan.FromSeconds(2);

    // The command that runs now, for Ctrl+C.
    private volatile Process? _process;

    /// <summary>How the output is shown; null when the commands have the terminal, or there is none.</summary>
    public PromptShown? Shown { get; init; }

    /// <summary>Gives Ctrl+C to the command that runs.</summary>
    [UnsupportedOSPlatform("windows")]
    public void Interrupt()
    {
        try
        {
            if (_process is { HasExited: false } process)
            {
                PromptSignals.Interrupt(process.Id);
            }
        }
        catch (InvalidOperationException)
        {
            // It has just ended.
        }
    }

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
        var isRedirected = output != PromptOutput.Plain;
        var isPiped = Shown is not null || (isRedirected && OperatingSystem.IsWindows());
        if (isRedirected && !OperatingSystem.IsWindows())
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

        if (Shown is { } shown)
        {
            if (output.Output.File is null)
            {
                start.Environment[DaemonTerminal.Variable] = shown.Terminal.ToString();
            }

            if (shown.IsBeside)
            {
                start.Environment["TAZEL_DAEMON"] = "off";
            }
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{command[0]} did not start");
        if (!isInteractive)
        {
            process.StandardInput.Close();
        }

        _process = process;
        try
        {
            await (isPiped ? CopyAsync(process, output, cancel) : process.WaitForExitAsync(cancel)).ConfigureAwait(false);
            return process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
        finally
        {
            _process = null;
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

    // Until the command has ended, and its last words are there. A program that it left behind can hold the pipes for longer.
    private async Task CopyAsync(Process process, PromptOutput output, CancellationToken cancel)
    {
        using var copies = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        using var gate = new SemaphoreSlim(1);
        var one = WriterFor(output.Output);
        var other = output.Errors == output.Output ? one : WriterFor(output.Errors);
        try
        {
            await Task.WhenAll(
                PumpAsync(process.StandardOutput, one, gate, copies.Token), PumpAsync(process.StandardError, other, gate, copies.Token),
                EndAsync(process, copies, cancel)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            // What the other program still writes is not of the command.
        }
        finally
        {
            foreach (var writer in new[] { one, other })
            {
                if (writer != Console.Out && writer != Console.Error)
                {
                    await writer.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }

    // On POSIX the shell leads into the files what goes there, and nothing comes through the pipe for them.
    private TextWriter WriterFor(PromptSink sink)
    {
        if (sink.File is { } file)
        {
            return OperatingSystem.IsWindows() ? new StreamWriter(file, append: true) : TextWriter.Null;
        }

        return Shown is { } shown ? shown.Writer() : sink.IsErrors ? Console.Error : Console.Out;
    }

    private static async Task EndAsync(Process process, CancellationTokenSource copies, CancellationToken cancel)
    {
        await process.WaitForExitAsync(cancel).ConfigureAwait(false);
        copies.CancelAfter(LastWords);
    }

    private static async Task PumpAsync(StreamReader from, TextWriter to, SemaphoreSlim gate, CancellationToken cancel)
    {
        var buffer = new char[8 * 1024];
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

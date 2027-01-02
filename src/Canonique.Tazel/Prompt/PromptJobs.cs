// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Daemon;
using Canonique.Tazel.Output;

namespace Canonique.Tazel.Prompt;

/// <summary>Runs the entries of a conversation with the program of Tazel, and shows what they write above the editor.</summary>
/// <param name="tazel">The program of Tazel, with the arguments before those of a command.</param>
/// <param name="screen">The terminal.</param>
/// <param name="terminal">What the terminal is now.</param>
/// <param name="reporterFor">A reporter that writes to a writer, or to the terminal itself for null.</param>
internal sealed class PromptJobs(
    IReadOnlyList<string> tazel, PromptScreen screen, Func<DaemonTerminal> terminal, Func<TextWriter?, Reporter> reporterFor) : IPromptJobs
{
    private readonly ConcurrentDictionary<PromptJob, PromptProcess> _processes = new();

    public async Task<int> StartAsync(PromptJob job, int number, bool ownsTerminal, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(job);
        // Messages of errors go through a writer of their own, which passes them on line by line as well.
        using var writer = ownsTerminal ? null : screen.For(number);
        using var reporter = reporterFor(writer);
        var seen = terminal();
        var isBeside = number > 1;
        var process = new PromptProcess(tazel, isInteractive: ownsTerminal)
        {
            // The number of the entry stands before each line.
            Shown = ownsTerminal ? null : new PromptShown(() => screen.For(number), isBeside ? seen with { Width = seen.Width - 4 } : seen, isBeside),
        };
        _processes[job] = process;
        try
        {
            return await new PromptWorker(reporter, writer ?? Console.Out, process.RunAsync, () => !screen.IsShared).RunAsync(job, cancel).ConfigureAwait(false);
        }
        finally
        {
            _processes.TryRemove(job, out _);
        }
    }

    public void Interrupt(IReadOnlyCollection<PromptJob> jobs)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        if (OperatingSystem.IsWindows())
        {
            // It reaches every program of the console, so once is enough.
            PromptSignals.InterruptConsole();
            return;
        }

        foreach (var job in jobs)
        {
            if (_processes.TryGetValue(job, out var process))
            {
                process.Interrupt();
            }
        }
    }
}

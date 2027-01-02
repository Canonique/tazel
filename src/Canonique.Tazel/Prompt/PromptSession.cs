// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Output;

namespace Canonique.Tazel.Prompt;

/// <summary>
/// <c>tazel prompt</c> without the editor: reads entries from a pipe, or from a terminal that cannot move its cursor, and runs
/// one after another.
/// </summary>
/// <param name="reporter">Says what is wrong with an entry.</param>
/// <param name="entries">Where the entries come from.</param>
/// <param name="output">Where the prompt and the answers of its own commands go.</param>
/// <param name="directory">The directory it begins in.</param>
/// <param name="run">Runs a command of Tazel.</param>
internal sealed class PromptSession(Reporter reporter, PromptLines entries, TextWriter output, string directory, PromptRun run)
{
    private volatile PromptJob? _running;
    private volatile bool _isInterrupted;
    private bool _isOver;
    private string _directory = Path.GetFullPath(directory);

    /// <summary>Whether the prompt shows <c>></c> instead of the directory.</summary>
    public bool HidesPath { get; init; }

    /// <summary>What stands before an entry in <paramref name="directory"/>.</summary>
    public static string SignOf(string directory, bool hidesPath) => hidesPath ? "> " : $"{directory}> ";

    /// <summary>What a prompt at a terminal begins with.</summary>
    public static string Greeting(Version version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return $"Tazel, version {version.ToString(3)}{Environment.NewLine}Copyright (c) 2026 Canonique{Environment.NewLine}";
    }

    /// <summary>
    /// Ctrl+C. The command that runs gets it from the terminal itself; here it keeps the rest of the entry from running, or
    /// begins a new line.
    /// </summary>
    public void Interrupt()
    {
        if (_running is { } job)
        {
            job.Interrupt();
        }
        else if (entries.IsShown)
        {
            entries.Interrupt();
            return;
        }

        _isInterrupted = true;
    }

    /// <summary>For a person at a terminal: until <c>:quit</c> or the end of the input, whatever fails in between.</summary>
    public async Task<int> ConverseAsync(Version version, CancellationToken cancel)
    {
        await output.WriteLineAsync(Greeting(version)).ConfigureAwait(false);
        while (!_isOver && await entries.NextAsync(SignOf(_directory, HidesPath), cancel).ConfigureAwait(false) is { } entry)
        {
            await RunAsync(entry, isShown: true, cancel).ConfigureAwait(false);
        }

        return 0;
    }

    /// <summary>For input that is no terminal: until the first entry that fails, whose status it returns.</summary>
    public async Task<int> ReadAsync(CancellationToken cancel)
    {
        var status = 0;
        while (status == 0 && !_isOver && !_isInterrupted && await entries.NextAsync("", cancel).ConfigureAwait(false) is { } entry)
        {
            status = await RunAsync(entry, isShown: false, cancel).ConfigureAwait(false);
        }

        return _isInterrupted ? PromptWorker.Interrupted : status;
    }

    private async Task<int> RunAsync(string entry, bool isShown, CancellationToken cancel)
    {
        IReadOnlyList<PromptCommandLine> commands;
        try
        {
            commands = PromptLanguage.Parse(entry);
        }
        catch (PromptException error)
        {
            reporter.Error(ErrorCodes.CommandLine, error.Message, ":help says what the prompt takes", "The prompt is prompt; the command was not.");
            return Program.UsageError;
        }

        var job = new PromptJob(entry, commands, _directory);
        _running = job;
        try
        {
            return await new PromptWorker(reporter, output, run, () => isShown).RunAsync(job, cancel).ConfigureAwait(false);
        }
        finally
        {
            _running = null;
            _directory = job.Directory;
            _isOver = job.Leaves;
        }
    }
}

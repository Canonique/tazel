// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Output;

namespace Canonique.Tazel.Prompt;

/// <summary>Runs the words of a command of Tazel in a directory, and returns its exit status.</summary>
internal delegate Task<int> PromptRun(IReadOnlyList<string> words, PromptOutput output, string directory, CancellationToken cancel);

/// <summary>An entry that was sent: its commands, and the directory that they run in.</summary>
internal sealed class PromptJob(string text, IReadOnlyList<PromptCommandLine> commands, string directory)
{
    private volatile bool _isInterrupted;

    public string Text { get; } = text;

    public IReadOnlyList<PromptCommandLine> Commands { get; } = commands;

    /// <summary>Where it began, which the prompt showed when it was sent.</summary>
    public string Origin { get; } = directory;

    /// <summary>Where the next of its commands runs: <c>:cd</c> changes it.</summary>
    public string Directory { get; set; } = directory;

    /// <summary>Whether <c>:quit</c> was among those that ran.</summary>
    public bool Leaves { get; set; }

    /// <summary>Whether Ctrl+C came, after which no other of its commands runs.</summary>
    public bool IsInterrupted => _isInterrupted;

    public void Interrupt() => _isInterrupted = true;
}

/// <summary>Runs the commands of an entry one after another, as its operators say.</summary>
/// <param name="reporter">Says what is wrong with a command.</param>
/// <param name="output">Where the answers of the prompt's own commands go.</param>
/// <param name="run">Runs a command of Tazel.</param>
/// <param name="hasGap">Whether an empty line stands after the messages of each command, which numbered lines do not need.</param>
internal sealed class PromptWorker(Reporter reporter, TextWriter output, PromptRun run, Func<bool> hasGap)
{
    /// <summary>The exit status of an entry that Ctrl+C ended.</summary>
    public const int Interrupted = 130;

    private const string Help = """
        An entry is a command of Tazel without the word tazel, such as build //app:hello; help lists them.
          ;  &&  ||                     between commands: && goes on after a success, || after a failure
          >  >>  2>  2>>  &>  &>>       lead standard output, standard error or both into a file
          2>&1  1>&2                    lead one of them to where the other goes
          "…"  '…'  `…`                 keep spaces and operators in a word; there are no escapes
          # …                           is a comment, to the end of the line
          :cd <path>                    goes to another directory; ~ is your home
          :pwd                          prints the directory
          :help                         prints this
          :quit                         leaves, as Ctrl+D does
        Enter sends, also beside a command that runs when the two cannot conflict. Alt+Enter sends when that is done.
        Shift+Enter or Ctrl+J begins a new line. Ctrl+C stops what runs and what waits.
        """;

    /// <summary>Runs <paramref name="job"/>, and returns the status of the last command of it that ran.</summary>
    public async Task<int> RunAsync(PromptJob job, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(job);
        var status = 0;
        foreach (var command in job.Commands)
        {
            if (job.IsInterrupted || job.Leaves)
            {
                break;
            }

            if (command.Link == PromptLink.Always || (status == 0) == (command.Link == PromptLink.IfSucceeded))
            {
                status = await RunAsync(command, job, cancel).ConfigureAwait(false);
            }
        }

        return job.IsInterrupted ? Interrupted : status;
    }

    private async Task<int> RunAsync(PromptCommandLine command, PromptJob job, CancellationToken cancel)
    {
        PromptOutput leads;
        try
        {
            leads = PromptOutput.Open(command.Redirections, job.Directory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Refuse($"{command.Words[0]} did not run, as its output has no place to go: {error.Message}", status: 1);
        }

        int status;
        if (command.IsOwn)
        {
            status = Own(command.Words, job, out var answer);
            if (answer is null)
            {
                return status;
            }

            await AnswerAsync(answer, leads.Output, cancel).ConfigureAwait(false);
        }
        else if (Refusal(command.Words) is { } refusal)
        {
            return Refuse(refusal);
        }
        else
        {
            try
            {
                status = await run(command.Words, leads, job.Directory, cancel).ConfigureAwait(false);
            }
            catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException)
            {
                return Refuse($"{command.Words[0]} could not be started: {error.Message}", status: 1);
            }
        }

        if (leads.IsSeen && hasGap())
        {
            await output.WriteLineAsync().ConfigureAwait(false);
        }

        return status;
    }

    private static string? Refusal(IReadOnlyList<string> words)
    {
        if (words[0] is "tazel")
        {
            return "commands stand here without the word tazel";
        }

        try
        {
            return CommandLine.Parse([.. words]) is PromptCommand ? "this is the prompt already" : null;
        }
        catch (CommandLineException)
        {
            // The command says it itself, with what helps.
            return null;
        }
    }

    // One of the prompt's own commands; the answer is null when it has none.
    private int Own(IReadOnlyList<string> words, PromptJob job, out string? answer)
    {
        answer = null;
        switch (words)
        {
            case [":cd", var path]:
                return Go(path, job);
            case [":cd", ..]:
                return Refuse(":cd takes one directory, such as :cd app or :cd ~");
            case [":pwd"]:
                answer = job.Directory;
                return 0;
            case [":help"]:
                answer = Help;
                return 0;
            case [":quit"]:
                job.Leaves = true;
                return 0;
            case [":pwd" or ":help" or ":quit", ..]:
                return Refuse($"{words[0]} takes nothing after it");
            default:
                return Refuse($"the prompt has no {words[0]}; its own commands are :cd, :pwd, :help and :quit");
        }
    }

    private int Go(string path, PromptJob job)
    {
        var to = PromptPaths.Of(path, job.Directory);
        if (!Directory.Exists(to))
        {
            return Refuse(File.Exists(to) ? $"{path} is no directory" : $"there is no directory {path}", status: 1);
        }

        job.Directory = to;
        return 0;
    }

    private async Task AnswerAsync(string answer, PromptSink sink, CancellationToken cancel)
    {
        if (sink.File is { } file)
        {
            await File.AppendAllTextAsync(file, answer + Environment.NewLine, cancel).ConfigureAwait(false);
        }
        else
        {
            await (sink.IsErrors ? Console.Error : output).WriteLineAsync(answer).ConfigureAwait(false);
        }
    }

    private int Refuse(string message, int status = Program.UsageError)
    {
        reporter.Error(ErrorCodes.CommandLine, message, ":help says what the prompt takes", "The prompt is prompt; the command was not.");
        return status;
    }
}

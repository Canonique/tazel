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

/// <summary><c>tazel prompt</c>: reads entries, runs their commands, and keeps the directory that they run in.</summary>
/// <param name="reporter">Says what is wrong with an entry.</param>
/// <param name="input">Where the entries come from.</param>
/// <param name="output">Where the prompt and the answers of its own commands go.</param>
/// <param name="directory">The directory it begins in.</param>
/// <param name="run">Runs a command of Tazel.</param>
internal sealed class PromptSession(Reporter reporter, TextReader input, TextWriter output, string directory, PromptRun run)
{
    private const int Interrupted = 130;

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
        """;

    private volatile bool _isInterrupted;
    private volatile bool _isRunning;
    private bool _isOver;

    public string Directory { get; private set; } = Path.GetFullPath(directory);

    /// <summary>Whether the prompt shows <c>></c> instead of the directory.</summary>
    public bool HidesPath { get; init; }

    private string Sign => HidesPath ? "> " : $"{Directory}> ";

    /// <summary>Runs the commands of <paramref name="input"/> with <paramref name="tazel"/> until they end.</summary>
    /// <param name="reporter">Says what is wrong with an entry.</param>
    /// <param name="input">Where the entries come from.</param>
    /// <param name="output">Where the prompt and the answers of its own commands go.</param>
    /// <param name="directory">The directory it begins in.</param>
    /// <param name="tazel">The program of Tazel, with the arguments before those of a command.</param>
    /// <param name="version">The version that it greets with.</param>
    /// <param name="isInteractive">Whether a person writes the entries.</param>
    /// <param name="hidesPath">Whether the prompt shows <c>></c> instead of the directory.</param>
    /// <param name="interruptsGoTo">Takes who gets Ctrl+C, and null at the end.</param>
    /// <param name="cancel">Ends it.</param>
    public static async Task<int> RunAsync(
        Reporter reporter, TextReader input, TextWriter output, string directory, IReadOnlyList<string> tazel, Version version,
        bool isInteractive, bool hidesPath, Action<Action?> interruptsGoTo, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(interruptsGoTo);
        var session = new PromptSession(reporter, input, output, directory, new PromptProcess(tazel, isInteractive).RunAsync) { HidesPath = hidesPath };
        interruptsGoTo(session.Interrupt);
        try
        {
            return await (isInteractive ? session.ConverseAsync(version, cancel) : session.ReadAsync(cancel)).ConfigureAwait(false);
        }
        finally
        {
            interruptsGoTo(null);
        }
    }

    /// <summary>
    /// Ctrl+C. The command that runs gets it from the terminal itself; here it keeps the rest of the entry from running, or
    /// begins a new line.
    /// </summary>
    public void Interrupt()
    {
        _isInterrupted = true;
        if (!_isRunning)
        {
            output.WriteLine();
            output.Write(Sign);
            output.Flush();
        }
    }

    /// <summary>For a person at a terminal: until <c>:quit</c> or the end of the input, whatever fails in between.</summary>
    public async Task<int> ConverseAsync(Version version, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(version);
        await output.WriteLineAsync($"Tazel, version {version.ToString(3)}").ConfigureAwait(false);
        await output.WriteLineAsync("Copyright (c) 2026 Canonique").ConfigureAwait(false);
        await output.WriteLineAsync().ConfigureAwait(false);
        while (!_isOver)
        {
            _isInterrupted = false;
            if (await NextAsync(isShown: true, cancel).ConfigureAwait(false) is not { } entry)
            {
                // The line of the prompt has no end yet.
                await output.WriteLineAsync().ConfigureAwait(false);
                break;
            }

            await RunAsync(entry, isShown: true, cancel).ConfigureAwait(false);
        }

        return 0;
    }

    /// <summary>For input that is no terminal: until the first entry that fails, whose status it returns.</summary>
    public async Task<int> ReadAsync(CancellationToken cancel)
    {
        var status = 0;
        while (status == 0 && !_isOver && await NextAsync(isShown: false, cancel).ConfigureAwait(false) is { } entry)
        {
            status = await RunAsync(entry, isShown: false, cancel).ConfigureAwait(false);
        }

        return status;
    }

    // A line, and those after it while something is missing; null at the end of the input.
    private async Task<string?> NextAsync(bool isShown, CancellationToken cancel)
    {
        var entry = "";
        while (true)
        {
            if (isShown)
            {
                await output.WriteAsync(entry.Length == 0 ? Sign : "... ").ConfigureAwait(false);
                await output.FlushAsync(cancel).ConfigureAwait(false);
            }

            if (await input.ReadLineAsync(cancel).ConfigureAwait(false) is not { } line)
            {
                return entry.Length == 0 ? null : entry;
            }

            if (isShown && _isInterrupted)
            {
                // Ctrl+C took back what was there before this line.
                _isInterrupted = false;
                entry = "";
            }

            entry = entry.Length == 0 ? line : entry + "\n" + line;
            if (!IsIncomplete(entry))
            {
                return entry;
            }
        }
    }

    private static bool IsIncomplete(string entry)
    {
        try
        {
            PromptLanguage.Parse(entry);
            return false;
        }
        catch (PromptException error)
        {
            return error.IsIncomplete;
        }
    }

    /// <summary>Runs an entry, and returns the status of the last command of it that ran.</summary>
    internal async Task<int> RunAsync(string entry, bool isShown, CancellationToken cancel)
    {
        IReadOnlyList<PromptCommandLine> commands;
        try
        {
            commands = PromptLanguage.Parse(entry);
        }
        catch (PromptException error)
        {
            return Refuse(error.Message);
        }

        var status = 0;
        foreach (var command in commands)
        {
            if (_isInterrupted)
            {
                return Interrupted;
            }

            if (command.Link != PromptLink.Always && (status == 0) != (command.Link == PromptLink.IfSucceeded))
            {
                continue;
            }

            _isRunning = true;
            try
            {
                status = await RunAsync(command, isShown, cancel).ConfigureAwait(false);
            }
            finally
            {
                _isRunning = false;
            }

            if (_isOver)
            {
                break;
            }
        }

        return _isInterrupted ? Interrupted : status;
    }

    private async Task<int> RunAsync(PromptCommandLine command, bool isShown, CancellationToken cancel)
    {
        PromptOutput leads;
        try
        {
            leads = PromptOutput.Open(command.Redirections, Directory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Refuse($"{command.Words[0]} did not run, as its output has no place to go: {error.Message}", status: 1);
        }

        int status;
        if (command.IsOwn)
        {
            status = Own(command.Words, out var answer);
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
                status = await run(command.Words, leads, Directory, cancel).ConfigureAwait(false);
            }
            catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException)
            {
                return Refuse($"{command.Words[0]} could not be started: {error.Message}", status: 1);
            }
        }

        if (isShown && leads.IsSeen)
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
    private int Own(IReadOnlyList<string> words, out string? answer)
    {
        answer = null;
        switch (words)
        {
            case [":cd", var path]:
                return Go(path);
            case [":cd", ..]:
                return Refuse(":cd takes one directory, such as :cd app or :cd ~");
            case [":pwd"]:
                answer = Directory;
                return 0;
            case [":help"]:
                answer = Help;
                return 0;
            case [":quit"]:
                _isOver = true;
                return 0;
            case [":pwd" or ":help" or ":quit", ..]:
                return Refuse($"{words[0]} takes nothing after it");
            default:
                return Refuse($"the prompt has no {words[0]}; its own commands are :cd, :pwd, :help and :quit");
        }
    }

    private int Go(string path)
    {
        var isInHome = path.StartsWith('~') && (path.Length == 1 || path[1] == '/' || path[1] == Path.DirectorySeparatorChar);
        var to = isInHome ? Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[1..]) : path;
        if (to.Length > 0)
        {
            to = Path.TrimEndingDirectorySeparator(Path.GetFullPath(to, Directory));
        }

        if (!System.IO.Directory.Exists(to))
        {
            return Refuse(File.Exists(to) ? $"{path} is no directory" : $"there is no directory {path}", status: 1);
        }

        Directory = to;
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

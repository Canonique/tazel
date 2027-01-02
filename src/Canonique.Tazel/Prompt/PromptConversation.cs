// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Spectre.Console;

namespace Canonique.Tazel.Prompt;

/// <summary>Runs the entries of a conversation.</summary>
internal interface IPromptJobs
{
    /// <summary>Starts an entry, and returns its exit status when it has ended.</summary>
    /// <param name="job">The entry.</param>
    /// <param name="number">Its number, which its messages have while others run.</param>
    /// <param name="ownsTerminal">Whether its commands get the terminal itself, as nothing else uses it then.</param>
    /// <param name="cancel">Ends it.</param>
    Task<int> StartAsync(PromptJob job, int number, bool ownsTerminal, CancellationToken cancel);

    /// <summary>Gives Ctrl+C to the commands of these entries.</summary>
    void Interrupt(IReadOnlyCollection<PromptJob> jobs);
}

/// <summary>
/// <c>tazel prompt</c> at a terminal: the editor stays below the messages while entries run. Enter sends beside them what
/// cannot conflict, and Alt+Enter sends what is to wait for them. One loop has all of the state; only the screen is shared.
/// </summary>
/// <param name="input">Where the keys come from.</param>
/// <param name="screen">The terminal.</param>
/// <param name="size">Its width and height now.</param>
/// <param name="history">The entries that were sent before.</param>
/// <param name="editing">Is told when it begins and ends to take the keys, Ctrl+C among them.</param>
/// <param name="jobs">Runs the entries.</param>
/// <param name="directory">The directory it begins in.</param>
internal sealed class PromptConversation(
    IAnsiConsoleInput input, PromptScreen screen, Func<(int Width, int Height)> size, PromptHistory history, Action<bool> editing,
    IPromptJobs jobs, string directory) : IDisposable
{
    private readonly PromptKeys _keys = new(input);
    private readonly PromptEditor _editor = new(history);
    private readonly List<Running> _running = [];
    private readonly List<Sent> _queue = [];
    private string _directory = Path.GetFullPath(directory);
    private bool _isOver;

    // The entry that has the terminal: Ctrl+C reaches its commands through the terminal, and the prompt as a signal.
    private volatile PromptJob? _owner;

    // A key that is being waited for, and what ends the wait when the terminal is needed.
    private Task<PromptKey?>? _key;
    private CancellationTokenSource _reading = new();

    private record Sent(PromptJob Job, PromptClaims Claims);

    private sealed record Running(PromptJob Job, PromptClaims Claims, int Number, Task<int> Ended) : Sent(Job, Claims);

    /// <summary>Whether the prompt shows <c>></c> instead of the directory.</summary>
    public bool HidesPath { get; init; }

    /// <summary>Ctrl+C came as a signal; the editor gets it as a key.</summary>
    public void Interrupt() => _owner?.Interrupt();

    /// <summary>Runs until <c>:quit</c>, Ctrl+D or the end of the input.</summary>
    public async Task<int> RunAsync(Version version, CancellationToken cancel)
    {
        screen.Write(PromptSession.Greeting(version) + Environment.NewLine);
        _editor.Begin("");
        TakeKeys(true);
        try
        {
            while (true)
            {
                await StartWaitingAsync(cancel).ConfigureAwait(false);
                if (_isOver && _running.Count == 0)
                {
                    return 0;
                }

                Draw();
                _key ??= ReadKeyAsync(cancel);
                await Task.WhenAny(_running.Select(one => (Task)one.Ended).Prepend(_key)).ConfigureAwait(false);
                await SettleAsync().ConfigureAwait(false);
                if (_key.IsCompleted)
                {
                    var key = await _key.ConfigureAwait(false);
                    _key = null;
                    Take(key, cancel);
                }
            }
        }
        finally
        {
            TakeKeys(false);
            screen.Show(null);
        }
    }

    public void Dispose() => _reading.Dispose();

    private async Task<PromptKey?> ReadKeyAsync(CancellationToken cancel)
    {
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancel, _reading.Token);
        return await _keys.ReadAsync(either.Token).ConfigureAwait(false);
    }

    private void TakeKeys(bool isOn)
    {
        if (isOn)
        {
            editing(true);
            screen.Send(PromptKeys.On);
        }
        else
        {
            screen.Send(PromptKeys.Off);
            editing(false);
        }
    }

    private void Draw()
    {
        var (width, height) = size();
        var waiting = _queue.Select(sent => $"then: {sent.Job.Text.ReplaceLineEndings(" ⏎ ")}").ToList();
        // Many of them leave room for the entry.
        const int most = 5;
        screen.Show(_editor.View(PromptSession.SignOf(_directory, HidesPath),
            waiting.Count <= most ? waiting : [.. waiting.Take(most - 1), $"and {waiting.Count - most + 1} more"], width, height));
    }

    // The next that waits, when nothing runs any more.
    private async Task StartWaitingAsync(CancellationToken cancel)
    {
        while (_running.Count == 0 && _queue.Count > 0 && !_isOver)
        {
            var next = _queue[0];
            _queue.RemoveAt(0);
            if (next.Claims.Terminal is null)
            {
                Start(next, cancel);
                return;
            }

            await LendTerminalAsync(next, cancel).ConfigureAwait(false);
        }
    }

    private void Start(Sent sent, CancellationToken cancel)
    {
        var number = _running.Count == 0 ? 1 : _running.Max(one => one.Number) + 1;
        Announce(sent, number);
        _running.Add(new Running(sent.Job, sent.Claims, number, jobs.StartAsync(sent.Job, number, ownsTerminal: false, cancel)));
        screen.IsShared = _running.Count > 1;
    }

    // An entry stays above its messages as it was sent.
    private void Announce(Sent sent, int number) =>
        screen.Write((number > 1 ? $"[{number}] " : "") + PromptSession.SignOf(sent.Job.Origin, HidesPath) +
            sent.Job.Text.Replace("\n", "\n... ", StringComparison.Ordinal) + "\n");

    // Its commands read and write as if there were no prompt.
    private async Task LendTerminalAsync(Sent sent, CancellationToken cancel)
    {
        await _reading.CancelAsync().ConfigureAwait(false);
        if (_key is not null)
        {
            try
            {
                await _key.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
                _key = null;
            }
        }

        _reading.Dispose();
        _reading = new CancellationTokenSource();
        screen.Show(null);
        Announce(sent, 1);
        TakeKeys(false);
        _owner = sent.Job;
        try
        {
            await jobs.StartAsync(sent.Job, 1, ownsTerminal: true, cancel).ConfigureAwait(false);
        }
        finally
        {
            _owner = null;
            TakeKeys(true);
        }

        if (sent.Job.IsInterrupted)
        {
            Drop();
        }

        Leave(sent.Job);
    }

    private async Task SettleAsync()
    {
        foreach (var one in _running.Where(one => one.Ended.IsCompleted).ToList())
        {
            var status = await one.Ended.ConfigureAwait(false);
            _running.Remove(one);
            if (screen.IsShared)
            {
                screen.Write($"\e[2m[{one.Number}]\e[22m {(status == 0 ? "done" : $"ended with {status}")}\n");
            }

            Leave(one.Job);
        }

        screen.IsShared = _running.Count > 1;
    }

    // What an entry leaves behind: the directory it went to, or the wish to end.
    private void Leave(PromptJob job)
    {
        _directory = job.Directory == job.Origin ? _directory : job.Directory;
        _isOver |= job.Leaves;
    }

    private void Take(PromptKey? key, CancellationToken cancel)
    {
        if (key is not { } pressed)
        {
            // The terminal is gone.
            _isOver = true;
            Stop();
            return;
        }

        switch (pressed.Kind)
        {
            case PromptKeyKind.Send or PromptKeyKind.SendLater:
                Send(waits: pressed.Kind == PromptKeyKind.SendLater, cancel);
                break;
            case PromptKeyKind.Interrupt when _running.Count > 0:
                Stop();
                break;
            case PromptKeyKind.EndOfInput when _editor.Text.Length == 0 && _running.Count > 0:
                _editor.Note("commands still run; Ctrl+C stops them, and :quit with Alt+Enter leaves when they are done");
                break;
            case PromptKeyKind.EndOfInput when _editor.Text.Length == 0:
                _isOver = true;
                break;
            case PromptKeyKind.Up when _editor.Text.Length == 0 && _queue.Count > 0:
                _editor.Begin(_queue[^1].Job.Text);
                _queue.RemoveAt(_queue.Count - 1);
                break;
            default:
                _editor.Take(pressed, _directory);
                break;
        }
    }

    private void Send(bool waits, CancellationToken cancel)
    {
        IReadOnlyList<PromptCommandLine> commands;
        try
        {
            commands = PromptLanguage.Parse(_editor.Text);
        }
        catch (PromptException error)
        {
            // It stays in the editor, with what is wrong under it.
            _editor.Note(error.Message);
            return;
        }

        var sent = new Sent(new PromptJob(_editor.Text, commands, _directory), PromptClaims.Of(commands, _directory));
        var isIdle = _running.Count == 0 && _queue.Count == 0;
        if (!waits && !isIdle &&
            _running.Concat(_queue).Select(before => sent.Claims.ConflictWith(before.Claims)).FirstOrDefault(conflict => conflict is not null) is { } reason)
        {
            _editor.Note($"{reason}; Alt+Enter sends it for when that is done");
            return;
        }

        history.Add(_editor.Text);
        _editor.Begin("");
        if (commands.Count == 0)
        {
            return;
        }

        if (waits || isIdle)
        {
            _queue.Add(sent);
        }
        else
        {
            Start(sent, cancel);
        }
    }

    private void Stop()
    {
        foreach (var one in _running)
        {
            one.Job.Interrupt();
        }

        jobs.Interrupt([.. _running.Select(one => one.Job)]);
        Drop();
    }

    private void Drop()
    {
        if (_queue.Count > 0)
        {
            screen.Write($"dropped: {string.Join("; ", _queue.Select(sent => sent.Job.Text.ReplaceLineEndings(" ⏎ ")))}\n");
            _queue.Clear();
        }
    }
}

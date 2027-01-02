// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Daemon;
using Canonique.Tazel.Prompt;
using Spectre.Console;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>Entries of <c>tazel prompt</c> that run beside and after each other.</summary>
public sealed class PromptConversationTests : IDisposable
{
    private readonly TemporaryModule _module = new TemporaryModule().Write("MODULE.csx", TemporaryModule.ModuleFile);
    private readonly StringWriter _written = new();
    private readonly List<string> _log = [];
    private readonly Dictionary<string, TaskCompletionSource<int>> _running = new(StringComparer.Ordinal);
    private PromptScreen _screen = null!;

    public void Dispose()
    {
        _module.Dispose();
        _written.Dispose();
    }

    // What is pressed, and between it what happens to the entries: =text ends one, with its status behind a colon.
    private async Task<List<string>> PlayAsync(params string[] steps)
    {
        _screen = new PromptScreen(TextWriter.Synchronized(_written));
        var script = new Script(steps, End);
        using var conversation = new PromptConversation(script, _screen, () => (80, 24), new PromptHistory(Path.Combine(_module.Root, "history")),
            isOn => _log.Add(isOn ? "keys" : "no keys"), new Jobs(this), _module.Root) { HidesPath = true };
        script.Interrupt = conversation.Interrupt;
        Assert.Equal(0, await conversation.RunAsync(new Version(1, 0, 0), TestContext.Current.CancellationToken));
        return _log;
    }

    private void End(string entry)
    {
        var colon = entry.LastIndexOf('=');
        _running[colon < 0 ? entry : entry[..colon]].SetResult(colon < 0 ? 0 : int.Parse(entry[(colon + 1)..], null));
    }

    [Fact]
    public async Task EnterRunsBesideWhatItCannotDisturb()
    {
        var log = await PlayAsync("build\r", "help\r", "=help", "query //...\r", "=build", "=query //...", "\u0004");
        Assert.Equal(["keys", "1 build", "2 help", "2 query //...", "no keys"], log);
        Assert.Contains("[2]\e[22m done", _written.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("[1]\e[22m done", _written.ToString().Split("query")[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task AltEnterWaitsAndKeepsTheOrder()
    {
        var log = await PlayAsync("build\r", "test\e[13;3u", "clean\e[13;3u", "=build=1", "=test", "=clean", "\u0004");
        Assert.Equal(["keys", "1 build", "1 test", "1 clean", "no keys"], log);
        Assert.Contains("\e[2mthen: clean\e[22m", _written.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task EnterSaysOverWhatTwoConflictAndKeepsTheText()
    {
        // The text stays, so Alt+Enter sends it then.
        var log = await PlayAsync("build\r", "test\r", "\e[13;3u", "=build", "=test", "\u0004");
        Assert.Equal(["keys", "1 build", "1 test", "no keys"], log);
        // A note that is wider than the terminal goes on in the next row.
        Assert.Contains($"both write the state of {_module.Root}; Alt+Enter",
            _written.ToString().Replace("\e[22m\r\n\e[2m", "", StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WhatNeedsTheTerminalGetsItWithoutTheEditor()
    {
        var log = await PlayAsync("build\r", "run //app\e[13;3u", "=build", "!", "=run //app", "version\r", "=version", "\u0004");
        Assert.Equal(["keys", "1 build", "no keys", "1 run //app, owner", "interrupted", "keys", "1 version", "no keys"], log);
    }

    [Fact]
    public async Task CtrlCStopsAllAndNamesWhatItDrops()
    {
        var log = await PlayAsync("build\r", "help\r", "test\nclean\e[13;3u", "\u0003", "=build=130", "=help=130", "\u0004");
        Assert.Equal(["keys", "1 build", "2 help", "stop build, help", "no keys"], log);
        Assert.Contains("dropped: test ⏎ clean", _written.ToString(), StringComparison.Ordinal);
        Assert.Contains("ended with 130", _written.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task UpTakesTheLastThatWaitsBack()
    {
        var log = await PlayAsync("build\r", "test\e[13;3u", "clean\e[13;3u", "\e[A", " --dry-run\e[13;3u", "=build", "=test", "=clean --dry-run", "\u0004");
        Assert.Equal(["keys", "1 build", "1 test", "1 clean --dry-run", "no keys"], log);
    }

    [Fact]
    public async Task LeavingWaitsForWhatRuns()
    {
        var log = await PlayAsync("build\r", "\u0004", ":quit\r", "\e[13;3u", "never\e[13;3u", "=build", "=:quit");
        Assert.Equal(["keys", "1 build", "1 :quit", "no keys"], log);
        Assert.Contains(":quit with Alt+Enter leaves", _written.ToString(), StringComparison.Ordinal);
        Assert.Contains("commands still run; Alt+Enter", _written.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnEntryKeepsTheDirectoryItWasSentFrom()
    {
        Directory.CreateDirectory(Path.Combine(_module.Root, "app"));
        var log = await PlayAsync(":cd app\r", "=:cd app", "build\r", "=build", "\u0004");
        Assert.Equal(["keys", "1 :cd app", "1 build in app", "no keys"], log);
    }

    [Fact]
    public async Task TheEndOfTheInputStopsWhatRuns()
    {
        var log = await PlayAsync("build\r", "$", "=build=130");
        Assert.Equal(["keys", "1 build", "stop build", "no keys"], log);
    }

    [Fact]
    public void ManyThatWaitLeaveRoomForTheEntry()
    {
        var editor = new PromptEditor(new PromptHistory(Path.Combine(_module.Root, "history")));
        editor.Begin("build");
        editor.Note("so");
        var view = editor.View("> ", ["one", "a row that is wider than the terminal"], 20, 10);
        Assert.Equal(["\e[2mone\e[22m", "\e[2ma row that is wide…\e[22m", "> build", "\e[2mso\e[22m"], view.Rows);
        Assert.Equal((2, 7), (view.Row, view.Column));
    }

    [Theory]
    [InlineData("build", "test", "both write the state of")]
    [InlineData("build", ":cd other && build", null)]
    [InlineData("build", "query //...", null)]
    [InlineData("query //...", "build", null)]
    [InlineData("build > log", "help > log", "both write ")]
    [InlineData("build > log", ":cd other; help > ../log", "both write ")]
    [InlineData("build", "plugin trusted", "plugin can change what the other depends on")]
    [InlineData("trash empty", "build", "trash can change what this depends on")]
    [InlineData("trash empty", "help", null)]
    [InlineData("build", "trash list", null)]
    [InlineData("build", "toolchain list", null)]
    [InlineData("build", "cache validate", null)]
    [InlineData("build", "cache repair", "both write the state of")]
    [InlineData("help", "exec 'ls'", "exec needs the terminal for itself")]
    [InlineData("run //app", "help", "run will need the terminal for itself")]
    [InlineData("help", ":quit", "commands still run")]
    [InlineData("build", ":pwd; :help", null)]
    [InlineData("build", "no-such-command", null)]
    public void KnowsWhatTwoEntriesConflictOver(string before, string after, string? expected)
    {
        _module.Write("other/MODULE.csx", TemporaryModule.ModuleFile);
        var conflict = ClaimsOf(after).ConflictWith(ClaimsOf(before));
        if (expected is null)
        {
            Assert.Null(conflict);
        }
        else
        {
            Assert.StartsWith(expected, conflict, StringComparison.Ordinal);
        }

        PromptClaims ClaimsOf(string entry) => PromptClaims.Of(PromptLanguage.Parse(entry), _module.Root);
    }

    [Fact]
    public async Task ManyCanWaitAndACommentIsNothing()
    {
        string[] waiting = ["one", "two", "three", "four", "five", "six"];
        var log = await PlayAsync(["# nothing\r", "build\r", .. waiting.Select(entry => entry + "\e[13;3u"), "\u0003", "=build=130", "\u0004"]);
        Assert.Equal(["keys", "1 build", "stop build", "no keys"], log);
        Assert.Contains("then: four\e[22m\r\n\e[2mand 2 more", _written.ToString(), StringComparison.Ordinal);
        Assert.Contains("dropped: one; two; three; four; five; six", _written.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASignalWithoutACommandChangesNothing()
    {
        using var conversation = new PromptConversation(new Keyboard("\u0004"), new PromptScreen(_written), () => (400, 24),
            new PromptHistory(Path.Combine(_module.Root, "history")), _ => { }, new Jobs(this), _module.Root);
        conversation.Interrupt();
        Assert.Equal(0, await conversation.RunAsync(new Version(1, 0, 0), TestContext.Current.CancellationToken));
        // The path stands before the entry unless it is hidden; the terminal is wide enough for that of any system.
        Assert.Contains($"{_module.Root}> ", _written.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void LinesOfEntriesThatRunTogetherHaveTheirNumber()
    {
        var screen = new PromptScreen(_written);
        using (var writer = screen.For(3))
        {
            writer.Write("a");
            writer.Write('b');
            writer.Write("c\nbegun");
            screen.IsShared = true;
            writer.Write(" alone\nsecond\nlast");
        }

        Assert.Equal(System.Text.Encoding.UTF8, screen.For(1).Encoding);
        Assert.Equal("abc\n\e[2m[3]\e[22m begun alone\n\e[2m[3]\e[22m second\n\e[2m[3]\e[22m last\n", _written.ToString());
    }

    private sealed record Stranger(OutputOptions Output) : Command(Output);

    [Fact]
    public void EveryCommandTakesASide()
    {
        var table = (IReadOnlyDictionary<Type, PromptReach>)typeof(PromptClaims)
            .GetField("Reaches", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
        var commands = typeof(Command).Assembly.GetTypes().Where(type => type.IsSubclassOf(typeof(Command)) && !type.IsAbstract).ToHashSet();
        Assert.Null(PromptClaims.ReachOf(new Stranger(CommandLine.Parse(["help"]).Output)));
        Assert.Empty(commands.Except(table.Keys).Select(type => type.Name));
        Assert.Empty(table.Keys.Except(commands).Select(type => type.Name));
    }

    [Fact]
    public void ATerminalIsToldInAVariable()
    {
        Assert.Equal(new DaemonTerminal(true, 120, 40), DaemonTerminal.Read(new DaemonTerminal(true, 120, 40).ToString()));
        Assert.Null(DaemonTerminal.Read(null));
        Assert.Null(DaemonTerminal.Read("120"));
        Assert.Null(DaemonTerminal.Read("x40"));
        Assert.Null(DaemonTerminal.Read("120x-4"));
    }

    private sealed class Jobs(PromptConversationTests test) : IPromptJobs
    {
        public async Task<int> StartAsync(PromptJob job, int number, bool ownsTerminal, CancellationToken cancel)
        {
            var place = Path.GetRelativePath(test._module.Root, job.Origin);
            test._log.Add($"{number} {job.Text}{(place == "." ? "" : " in " + place)}{(ownsTerminal ? ", owner" : "")}");
            var end = test._running[job.Text] = new TaskCompletionSource<int>();
            var status = await end.Task;
            if (job.IsInterrupted && ownsTerminal)
            {
                test._log.Add("interrupted");
            }

            job.Leaves = job.Text == ":quit";
            job.Directory = job.Text == ":cd app" ? Path.Combine(job.Directory, "app") : job.Directory;
            return status;
        }

        public void Interrupt(IReadOnlyCollection<PromptJob> jobs)
        {
            if (jobs.Count > 0)
            {
                test._log.Add("stop " + string.Join(", ", jobs.Select(job => job.Text)));
            }
        }
    }

    /// <summary>Plays steps one after another, each when the conversation has dealt with the one before.</summary>
    private sealed class Script : IAnsiConsoleInput
    {
        private readonly Queue<string> _steps;
        private readonly Action<string> _end;
        private Keyboard _keys = new("");
        private bool _isGone;

        public Script(IEnumerable<string> steps, Action<string> end)
        {
            _steps = new Queue<string>(steps);
            _end = end;
        }

        public Action? Interrupt { get; set; }

        public bool IsKeyAvailable() => _keys.IsKeyAvailable();

        public ConsoleKeyInfo? ReadKey(bool intercept) => _keys.ReadKey(intercept);

        public async Task<ConsoleKeyInfo?> ReadKeyAsync(bool intercept, CancellationToken cancellationToken)
        {
            while (!_keys.IsKeyAvailable())
            {
                // Time for the conversation to settle, and for it to take the terminal away.
                await Task.Delay(30, cancellationToken);
                if (_steps.Count == 0 || _isGone)
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }

                var step = _steps.Dequeue();
                if (step == "$")
                {
                    _isGone = true;
                    _ = Later(_steps.Dequeue());
                    return null;
                }

                if (step.StartsWith('='))
                {
                    _end(step[1..]);
                    if (_steps.TryPeek(out var next) && next == "!")
                    {
                        // The entry that gets the terminal: nobody reads keys until it has ended.
                        _steps.Dequeue();
                        var last = _steps.Dequeue();
                        _ = Task.Run(async () =>
                        {
                            await Task.Delay(100, CancellationToken.None);
                            Interrupt?.Invoke();
                            _end(last[1..]);
                        }, CancellationToken.None);
                    }
                }
                else
                {
                    _keys = new Keyboard(step);
                }
            }

            return _keys.ReadKey(intercept);
        }

        private async Task Later(string step)
        {
            await Task.Delay(50);
            _end(step[1..]);
        }
    }
}

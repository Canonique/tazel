// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Output;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>Programs that were begun ahead of a command, and the command that takes them over.</summary>
public sealed class HeadStartTests : IAsyncLifetime
{
    private readonly TemporaryModule _module = new TemporaryModule().Write("src.txt", "one\n");
    private readonly BegunPrograms _programs = new();

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        HeadStart.Current = null;
        await _programs.ClearAsync();
        _module.Dispose();
    }

    private string Read(string file) => File.ReadAllText(Path.Combine(_module.Root, file));

    // Says that it has begun, and goes on when there is a file "go".
    private BuildAction Slow(string end = "cat src.txt > out.txt", string output = "out.txt") => new()
    {
        Description = $"Making {output}",
        Command = ["sh", "-c", $"echo $$ >> began; while [ ! -e go ]; do sleep 0.02; done; {end}"],
        Directory = _module.Root,
        Inputs = ["src.txt"],
        Outputs = [output],
    };

    private async Task<bool> BuildAsync(HeadStart head, BuildAction action, CancellationToken? cancel = null, RebuildReasonLog? reasons = null)
    {
        HeadStart.Current = head;
        using var store = ActionStore.Open(Path.Combine(_module.Root, ".tazel"));
        using var reporter = new Reporter(MessageFormat.Jsonl, new StringWriter(), When.Never, true, When.Never);
        var executor = new Executor(1, false, new ActionCache(new Digests(), store), reporter, reasons: reasons);
        return await executor.RunAsync([action], cancel ?? Cancel);
    }

    private async Task<string[]> BeganAsync(int count)
    {
        var file = Path.Combine(_module.Root, "began");
        var waited = Stopwatch.StartNew();
        while (!File.Exists(file) || (await File.ReadAllLinesAsync(file, Cancel)).Length < count)
        {
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(30), "the action did not begin");
            await Task.Delay(10, Cancel);
        }

        return await File.ReadAllLinesAsync(file, Cancel);
    }

    // Begins the action ahead, and lets a command come while it runs.
    private async Task BeginAheadAsync(BuildAction action)
    {
        using var asked = new CancellationTokenSource();
        var reasons = new RebuildReasonLog();
        var ahead = BuildAsync(new HeadStart(_programs, asked.Token), action, reasons: reasons);
        await BeganAsync(1);
        await asked.CancelAsync();
        Assert.False(await ahead);
        _programs.KeepReasons(reasons.All);
        Assert.Equal(1, _programs.Count);
    }

    private HeadStart Asked => new(_programs, CancellationToken.None);

    private static bool Runs(string process)
    {
        try
        {
            using var found = Process.GetProcessById(int.Parse(process, System.Globalization.CultureInfo.InvariantCulture));
            return !found.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    [Fact]
    public async Task AProgramGoesOnForTheCommandThatTakesItOver()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the commands are sh");
        await BeginAheadAsync(Slow());

        var asked = BuildAsync(Asked, Slow());
        _module.Write("go", "");
        Assert.True(await asked);
        Assert.Single(await BeganAsync(1));
        Assert.Equal("one\n", Read("out.txt"));
        Assert.Equal(0, _programs.Count);

        // What it made is recorded like anything else.
        Assert.True(await BuildAsync(Asked, Slow()));
        Assert.Single(await BeganAsync(1));
    }

    [Fact]
    public async Task ABuildAheadTakesOverTheOneBeforeAndLeavesItAgain()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the commands are sh");
        await BeginAheadAsync(Slow());
        await BeginAheadAsync(Slow());
        Assert.Single(await BeganAsync(1));

        _module.Write("go", "");
        Assert.True(await BuildAsync(Asked, Slow()));
        Assert.Single(await BeganAsync(1));
    }

    [Fact]
    public async Task AProgramOfAnOlderFileEndsAndAnotherBegins()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the commands are sh");
        await BeginAheadAsync(Slow());
        var first = (await BeganAsync(1))[0];
        _module.Write("src.txt", "two\n");

        var asked = BuildAsync(Asked, Slow());
        await BeganAsync(2);
        Assert.False(Runs(first));
        _module.Write("go", "");
        Assert.True(await asked);
        Assert.Equal("two\n", Read("out.txt"));
    }

    [Fact]
    public async Task AFailureAheadIsTriedAgain()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the commands are sh");
        // The header is one that only the program knows of: it was wrong when that began, and is right now.
        const string command = "if [ $(wc -l < began) = 1 ]; then exit 1; fi; echo right > out.txt";
        await BeginAheadAsync(Slow(command));
        _module.Write("go", "");
        Assert.True(await BuildAsync(Asked, Slow(command)));
        Assert.Equal("right\n", Read("out.txt"));
    }

    [Fact]
    public async Task WhatNobodyNeedsEnds()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the commands are sh");
        await BeginAheadAsync(Slow());
        var first = (await BeganAsync(1))[0];
        var other = new BuildAction
        {
            Description = "Something else",
            Command = ["sh", "-c", "echo other > other.txt"],
            Directory = _module.Root,
            Inputs = [],
            Outputs = ["other.txt"],
        };
        Assert.True(await BuildAsync(Asked, other));
        Assert.False(Runs(first));
        Assert.Equal(0, _programs.Count);

        // Another command line for the same output is another action too.
        File.Delete(Path.Combine(_module.Root, "began"));
        await BeginAheadAsync(Slow());
        _module.Write("go", "");
        Assert.True(await BuildAsync(Asked, Slow("echo new > out.txt")));
        Assert.Equal("new\n", Read("out.txt"));
    }

    [Fact]
    public async Task ACommandThatIsStoppedLeavesNothingBehind()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the commands are sh");
        await BeginAheadAsync(Slow());
        var first = (await BeganAsync(1))[0];
        using var stop = new CancellationTokenSource();
        var asked = BuildAsync(Asked, Slow(), stop.Token);
        await stop.CancelAsync();
        Assert.False(await asked);
        Assert.False(Runs(first));
        Assert.Equal(0, _programs.Count);
    }

    [Fact]
    public async Task ABuildAheadThatNobodyInterruptsIsLikeAnyOther()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the commands are sh");
        _module.Write("go", "");
        using var asked = new CancellationTokenSource();
        Assert.True(await BuildAsync(new HeadStart(_programs, asked.Token), Slow()));
        Assert.Equal(0, _programs.Count);
        Assert.True(await BuildAsync(Asked, Slow()));
        Assert.Single(await BeganAsync(1));
    }

    [Fact]
    public async Task TheReasonIsThatOfTheFirstRunSinceTheLastCommand()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the commands are sh");
        _module.Write("go", "");
        Assert.True(await BuildAsync(Asked, Slow()));
        File.Delete(Path.Combine(_module.Root, "go"));
        File.Delete(Path.Combine(_module.Root, "began"));
        _module.Write("src.txt", "two\n");
        await BeginAheadAsync(Slow());

        _module.Write("go", "");
        var reasons = new RebuildReasonLog();
        Assert.True(await BuildAsync(Asked, Slow(), reasons: reasons));
        Assert.Equal(RebuildCause.NoRecord, Assert.Single(reasons.All).Cause);
        Assert.Equal(RebuildCause.InputChanged, Assert.Single(_programs.Explain(reasons.All)).Cause);
        Assert.Equal(reasons.All, _programs.Explain(reasons.All));
    }

    [Fact]
    public void ABuildAheadHasHalfOfTheJobs()
    {
        Assert.Equal(8, HeadStart.JobsOf(8));
        using var asked = new CancellationTokenSource();
        HeadStart.Current = new HeadStart(_programs, asked.Token);
        Assert.Equal(4, HeadStart.JobsOf(8));
        Assert.Equal(1, HeadStart.JobsOf(1));
    }
}

// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.CadreCeleste;
using Canonique.Tazel.Driver;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>The graph that the daemon keeps between commands, and when it is written.</summary>
[Collection("environment")]
public sealed class WarmGraphsTests : IDisposable
{
    private readonly string _state = Directory.CreateTempSubdirectory("tzw").FullName;
    private readonly string _input;
    private readonly string _output;

    public WarmGraphsTests()
    {
        _input = Path.Combine(_state, "in.txt");
        _output = Path.Combine(_state, "out.txt");
        // Old enough for their stamps to be trusted.
        Write(_input, "one", TimeSpan.FromHours(1));
        Write(_output, "made of one", TimeSpan.FromHours(1));
        WarmGraphs.On = true;
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private string GraphFile => Path.Combine(_state, ActionGraph.RelativePath);

    public void Dispose()
    {
        WarmGraphs.On = false;
        Directory.Delete(_state, recursive: true);
    }

    [Fact]
    public async Task TheNextCommandGetsTheSameGraphAndSeesWhatChanged()
    {
        var first = Open();
        await first.RecordAsync(Action(), Cancel);
        first.Save();

        var second = Open();
        Assert.Same(first, second);
        Assert.True(await second.IsCurrentAsync(Action(), Cancel));
        second.Save();

        Write(_input, "two!", TimeSpan.FromMinutes(30));
        var third = Open();
        Assert.Same(first, third);
        Assert.False(await third.IsCurrentAsync(Action(), Cancel));
    }

    [Fact]
    public async Task AGraphThatSaysNothingNewIsNotWritten()
    {
        var graph = Open();
        await graph.RecordAsync(Action(), Cancel);
        graph.Save();
        var written = CadreCelesteStore.GenerationOf(GraphFile);
        Assert.NotNull(written);

        // Also without the daemon.
        WarmGraphs.On = false;
        graph = Open();
        Assert.True(await graph.IsCurrentAsync(Action(), Cancel));
        graph.Save();
        Assert.Equal(written, CadreCelesteStore.GenerationOf(GraphFile));

        // After a day it is, since the file keeps when commands ran.
        graph = Open();
        Assert.True(await graph.IsCurrentAsync(Action(), Cancel));
        graph.Save(DateTimeOffset.UtcNow + TimeSpan.FromHours(25));
        Assert.NotEqual(written, CadreCelesteStore.GenerationOf(GraphFile));

        written = CadreCelesteStore.GenerationOf(GraphFile);
        Write(_output, "made otherwise", TimeSpan.FromMinutes(20));
        graph = Open();
        await graph.RecordAsync(Action(), Cancel);
        graph.Save();
        Assert.NotEqual(written, CadreCelesteStore.GenerationOf(GraphFile));
    }

    [Fact]
    public async Task AFileThatAnotherTazelWroteOrRemovedIsReadAgain()
    {
        var graph = Open();
        await graph.RecordAsync(Action(), Cancel);
        graph.Save();

        CadreCelesteStore.Save(GraphFile, CadreCelesteStore.Load(GraphFile));
        var other = Open();
        Assert.NotSame(graph, other);
        Assert.True(await other.IsCurrentAsync(Action(), Cancel));
        other.Save();

        File.Delete(GraphFile);
        var empty = Open();
        Assert.NotSame(other, empty);
        Assert.False(await empty.IsCurrentAsync(Action(), Cancel));

        await File.WriteAllTextAsync(GraphFile, "no graph at all", Cancel);
        Assert.Null(CadreCelesteStore.GenerationOf(GraphFile));
    }

    [Fact]
    public async Task ACommandThatDidNotSaveLeavesNothingBehind()
    {
        var graph = Open();
        await graph.RecordAsync(Action(), Cancel);
        graph.Save();
        Assert.Same(graph, Open());
        Assert.NotSame(graph, Open());
    }

    [Fact]
    public async Task OnlyTheGraphsUsedLastAreKept()
    {
        var states = Enumerable.Range(0, WarmGraphs.Capacity + 1).Select(i => Path.Combine(_state, $"module{i}")).ToList();
        foreach (var state in states)
        {
            var graph = ActionGraph.Open(state, new Digests());
            await graph.RecordAsync(Action(), Cancel);
            graph.Save();
        }

        Assert.Null(WarmGraphs.Take(Path.Combine(states[0], ActionGraph.RelativePath)));
        Assert.NotNull(WarmGraphs.Take(Path.Combine(states[^1], ActionGraph.RelativePath)));
        WarmGraphs.On = false;
        Assert.Null(WarmGraphs.Take(Path.Combine(states[1], ActionGraph.RelativePath)));
    }

    private static void Write(string file, string text, TimeSpan age)
    {
        File.WriteAllText(file, text);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow - age);
    }

    private ActionGraph Open() => ActionGraph.Open(_state, new Digests());

    private BuildAction Action() => new()
    {
        Description = "make out.txt",
        Command = ["make", "it"],
        Directory = _state,
        Inputs = [_input],
        Outputs = [_output],
    };
}

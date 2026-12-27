// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.CadreCeleste;
using Canonique.Tazel.CadreCeleste.FocusCeleste;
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
        WarmGraphs.Turn(on: true);
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private string GraphFile => FileOf(_state);

    // As the graph names it: with the separators of the system.
    private static string FileOf(string state) => Path.GetFullPath(Path.Combine(state, ActionGraph.RelativePath));

    public void Dispose()
    {
        WarmGraphs.Turn(on: false);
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
        await UntilStampsAreTrustedAsync();
        var graph = Open();
        await graph.RecordAsync(Action(), Cancel);
        graph.Save();
        var written = CadreCelesteStore.GenerationOf(GraphFile);
        Assert.NotNull(written);

        // Also without the daemon.
        WarmGraphs.Turn(on: false);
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
    public async Task AChangeAfterAnIdleCommandIsWritten()
    {
        await UntilStampsAreTrustedAsync();
        var graph = Open();
        await graph.RecordAsync(Action(), Cancel);
        graph.Save();
        for (var idle = 0; idle < 2; idle++)
        {
            graph = Open();
            var changes = graph.Engine.Changes;
            Assert.True(await graph.IsCurrentAsync(Action(), Cancel));
            graph.Save();
            Assert.Equal(changes, graph.Engine.Changes);
        }

        var written = CadreCelesteStore.GenerationOf(GraphFile);
        Write(_input, "two!", TimeSpan.FromMinutes(20));
        graph = Open();
        Assert.False(await graph.IsCurrentAsync(Action(), Cancel));
        await graph.RecordAsync(Action(), Cancel);
        graph.Save();
        Assert.NotEqual(written, CadreCelesteStore.GenerationOf(GraphFile));
        AssertSaysTheSame(graph.Engine.Snapshot(), CadreCelesteStore.Load(GraphFile));

        // An idle command does not make up for a file that is gone.
        File.Delete(GraphFile);
        graph.Save();
        Assert.True(File.Exists(GraphFile));
    }

    [Fact]
    public async Task ChangesCountsWhatAStoredGraphSays()
    {
        var engine = new GraphEngine();
        var (first, second, made) = (new NodeKey("in", "a"), new NodeKey("in", "b"), new NodeKey("out", "c"));
        engine.SetInput(first, "1");
        engine.SetInput(second, "2");
        var hash = ContentHash.FromString("made");
        await engine.RecordAsync(made, [first], hash, Cancel);

        var changes = engine.Changes;
        engine.SetInput(first, "1");
        await engine.RecordAsync(made, [first], hash, Cancel);
        engine.DiscardAnalysisCache();
        Assert.Equal(changes, engine.Changes);

        await engine.RecordAsync(made, [first, second], hash, Cancel);
        Assert.True(engine.Changes > changes, "other dependencies");
        changes = engine.Changes;
        await engine.RecordAsync(made, [first, second], ContentHash.FromString("made otherwise"), Cancel);
        Assert.True(engine.Changes > changes, "another result");
        changes = engine.Changes;
        engine.SetInput(second, "3");
        Assert.True(engine.Changes > changes, "another input");

        // The same content with another stamp: whoever loads the graph would read the file again without it.
        var stamp = "early";
        engine.RegisterInputResolver("file", (_, _, _, _) => ValueTask.FromResult<(object?, ContentHash, string?)>((null, hash, stamp)));
        var file = new NodeKey("file", "f");
        await engine.RefreshInputAsync(file, Cancel);
        changes = engine.Changes;
        await engine.RefreshInputAsync(file, Cancel);
        Assert.Equal(changes, engine.Changes);
        stamp = "late";
        await engine.RefreshInputAsync(file, Cancel);
        Assert.True(engine.Changes > changes, "another stamp");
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
    public async Task AGraphThatHoldsOnlyAWorkingSetIsNotKept()
    {
        var graph = Open();
        await graph.RecordAsync(Action(), Cancel);
        graph.Save();

        var focused = Open();
        Assert.Same(graph, focused);
        focused.Engine.ApplyFocus(WorkingSet.Parse(["elsewhere"]), _state);
        focused.Save();

        var next = Open();
        Assert.NotSame(focused, next);
        Assert.True(await next.IsCurrentAsync(Action(), Cancel));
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
    public async Task WhatNoCommandAskedForInAMonthLeavesTheMemoryToo()
    {
        var other = Path.Combine(_state, "other.txt");
        Write(other, "another output", TimeSpan.FromHours(1));
        var now = DateTimeOffset.UtcNow;
        var graph = ActionGraph.Open(_state, new Digests(), now: now - TimeSpan.FromDays(40));
        await graph.RecordAsync(Action(), Cancel);
        await graph.RecordAsync(Action(other), Cancel);
        graph.Save(now - TimeSpan.FromDays(40));

        graph = Open();
        Assert.True(await graph.IsCurrentAsync(Action(), Cancel));
        graph.Save(now);

        graph = Open();
        var keys = graph.Engine.Snapshot().Nodes.Select(node => node.Key).ToList();
        Assert.Contains(ActionGraph.NodeOf(Action()), keys);
        Assert.DoesNotContain(ActionGraph.NodeOf(Action(other)), keys);
        Assert.True(await graph.IsCurrentAsync(Action(), Cancel));
        Assert.Equal(CadreCelesteStore.Load(GraphFile).Nodes.Count, keys.Count);
    }

    [Fact]
    public async Task AnIdleCommandForgetsWhatIsAMonthOldEvenSoonAfterAWrite()
    {
        var other = Path.Combine(_state, "other.txt");
        Write(other, "another output", TimeSpan.FromHours(1));
        var first = DateTimeOffset.UtcNow - TimeSpan.FromDays(31);
        var graph = ActionGraph.Open(_state, new Digests(), now: first);
        await graph.RecordAsync(Action(), Cancel);
        await graph.RecordAsync(Action(other), Cancel);
        graph.Save(first);

        // The month ends five hours after the graph was written last, less than the day after which it is written anyway.
        foreach (var (after, isKept) in new[] { (TimeSpan.FromDays(30) - TimeSpan.FromHours(4), true), (TimeSpan.FromDays(30) + TimeSpan.FromHours(1), false) })
        {
            graph = ActionGraph.Open(_state, new Digests(), now: first + after);
            Assert.True(await graph.IsCurrentAsync(Action(), Cancel));
            graph.Save(first + after);
            var stored = CadreCelesteStore.Load(GraphFile).Nodes.Select(node => node.Key).ToList();
            Assert.Contains(ActionGraph.NodeOf(Action()), stored);
            Assert.Equal(isKept, stored.Contains(ActionGraph.NodeOf(Action(other))));
        }
    }

    [Fact]
    public async Task ACommandWritesOnlyTheNodesThatChanged()
    {
        var (input, output) = (Path.Combine(_state, "other-in.txt"), Path.Combine(_state, "other.txt"));
        Write(input, "another", TimeSpan.FromHours(1));
        Write(output, "made of another", TimeSpan.FromHours(1));
        var graph = Open();
        await graph.RecordAsync(Action(), Cancel);
        await graph.RecordAsync(Action(output, input), Cancel);
        graph.Save();
        var before = CadreCelesteStore.Load(GraphFile);

        Write(_input, "two", TimeSpan.FromMinutes(30));
        Write(_output, "made of two", TimeSpan.FromMinutes(30));
        graph = Open();
        Assert.False(await graph.IsCurrentAsync(Action(), Cancel));
        await graph.RecordAsync(Action(), Cancel);
        Assert.True(await graph.IsCurrentAsync(Action(output, input), Cancel));
        graph.Save();

        var after = CadreCelesteStore.Load(GraphFile);
        AssertSaysTheSame(graph.Engine.Snapshot(), after);
        Assert.NotEqual(before.Generation, after.Generation);
        var (changed, other) = (ActionGraph.NodeOf(Action()), ActionGraph.NodeOf(Action(output, input)));
        Assert.True(VerifiedAt(after, changed) > VerifiedAt(before, changed));
        Assert.Equal(VerifiedAt(before, other), VerifiedAt(after, other));

        // Both are current to a Tazel that knows only the file.
        WarmGraphs.Turn(on: false);
        graph = Open();
        Assert.True(await graph.IsCurrentAsync(Action(), Cancel));
        Assert.True(await graph.IsCurrentAsync(Action(output, input), Cancel));

        static long VerifiedAt(GraphSnapshot snapshot, NodeKey key) => snapshot.Nodes.Single(node => node.Key == key).VerifiedAt;
    }

    [Fact]
    public async Task AnActionThatCameOutTheSameFromAnotherInputIsNotRunAgainByTheNextProcess()
    {
        var graph = Open();
        await graph.RecordAsync(Action(), Cancel);
        graph.Save();

        Write(_input, "one, with a comment", TimeSpan.FromMinutes(30));
        graph = Open();
        Assert.False(await graph.IsCurrentAsync(Action(), Cancel));
        await graph.RecordAsync(Action(), Cancel);
        graph.Save();

        WarmGraphs.Turn(on: false);
        Assert.True(await Open().IsCurrentAsync(Action(), Cancel));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnActionMadeAgainAfterItsNewInputWasSavedIsNotMadeAThirdTime(bool warm)
    {
        var graph = Open();
        await graph.RecordAsync(Action(), Cancel);
        graph.Save();

        // This command is cancelled when it has seen the input, before the action ends.
        Write(_input, "one, with a comment", TimeSpan.FromMinutes(30));
        graph = Open();
        Assert.False(await graph.IsCurrentAsync(Action(), Cancel));
        graph.Save();

        WarmGraphs.Turn(on: warm);
        graph = Open();
        Assert.False(await graph.IsCurrentAsync(Action(), Cancel));
        await graph.RecordAsync(Action(), Cancel);
        graph.Save();

        WarmGraphs.Turn(on: false);
        Assert.True(await Open().IsCurrentAsync(Action(), Cancel));
    }

    [Fact]
    public void WhatChangesWhileTheGraphIsWrittenStaysUnsaved()
    {
        var engine = new GraphEngine();
        Assert.Null(engine.SnapshotOfUnsaved());
        engine.MarkSaved(engine.Changes);
        var (first, second) = (new NodeKey("in", "a"), new NodeKey("in", "b"));
        engine.SetInput(first, "1");

        var changes = engine.Changes;
        Assert.Equal([first], Keys());
        engine.SetInput(second, "2");
        engine.MarkSaved(changes);
        Assert.Contains(second, Keys());

        engine.MarkSaved(engine.Changes);
        Assert.Empty(Keys());

        List<NodeKey> Keys() => [.. engine.SnapshotOfUnsaved()!.Nodes.Select(node => node.Key)];
    }

    [Fact]
    public async Task AGraphThatAnotherTazelWroteMeanwhileOrThatDoesNotOpenIsWrittenWhole()
    {
        var graph = Open();
        await graph.RecordAsync(Action(), Cancel);
        graph.Save();
        var stored = CadreCelesteStore.Load(GraphFile);
        Assert.Null(CadreCelesteStore.Update(GraphFile, stored with { Nodes = [] }, stored.Generation + 1));
        Assert.Equal(stored.Generation, CadreCelesteStore.GenerationOf(GraphFile));
        Assert.Null(CadreCelesteStore.Update(Path.Combine(_state, "none", "graph.sqlite3"), stored, stored.Generation));

        foreach (var spoil in new Action[]
        {
            () => CadreCelesteStore.Save(GraphFile, stored with { Nodes = [] }),
            () => File.WriteAllText(GraphFile, "not a graph"),
        })
        {
            WarmGraphs.Turn(on: true);
            graph = Open();
            await graph.RecordAsync(Action(), Cancel);
            graph.Save();
            graph = Open();
            Write(_input, $"input {Guid.NewGuid()}", TimeSpan.FromMinutes(20));
            await graph.RecordAsync(Action(), Cancel);
            spoil();
            graph.Save();
            AssertSaysTheSame(graph.Engine.Snapshot(), CadreCelesteStore.Load(GraphFile));
        }
    }

    [Fact]
    public async Task AFileThatDoesNotSayWhenItWasWrittenWholeIsWrittenWholeAtOnce()
    {
        var graph = Open();
        await graph.RecordAsync(Action(), Cancel);
        graph.Save();
        var stored = CadreCelesteStore.Load(GraphFile);
        Assert.True(stored.Extra.ContainsKey("written"));

        // As Tazel 0.8.3 wrote it.
        CadreCelesteStore.Save(GraphFile, stored with { Extra = new Dictionary<string, string> { ["commands"] = stored.Extra["commands"] } });
        graph = Open();
        Assert.True(await graph.IsCurrentAsync(Action(), Cancel));
        graph.Save();
        Assert.True(CadreCelesteStore.Load(GraphFile).Extra.ContainsKey("written"));
    }

    // Apart from what was verified last, which the file learns once a day.
    private static void AssertSaysTheSame(GraphSnapshot memory, GraphSnapshot file)
    {
        Assert.Equal(Told(memory), Told(file));

        static List<string> Told(GraphSnapshot snapshot) => [.. snapshot.Nodes
            .Select(node => $"{node.Key} {node.IsInput} {node.ChangedAt} {node.Hash} {node.Stamp} {node.ErrorMessage} <- {string.Join(", ", node.Dependencies)}")
            .Order(StringComparer.Ordinal)];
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

        Assert.Null(WarmGraphs.Take(FileOf(states[0])));
        Assert.NotNull(WarmGraphs.Take(FileOf(states[^1])));
        WarmGraphs.Turn(on: false);
        Assert.Null(WarmGraphs.Take(FileOf(states[1])));
    }

    // The time of the last change, which no test can set, is part of a stamp on Linux and Windows. While it is less than two
    // seconds ago the stamp is not kept, and the first command after that writes it, on a slow machine in the middle of a test.
    private static Task UntilStampsAreTrustedAsync() => Task.Delay(TimeSpan.FromSeconds(3.5), Cancel);

    private static void Write(string file, string text, TimeSpan age)
    {
        File.WriteAllText(file, text);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow - age);
    }

    private ActionGraph Open() => ActionGraph.Open(_state, new Digests());

    private BuildAction Action(string? output = null, string? input = null) => new()
    {
        Description = "make out.txt",
        Command = ["make", "it"],
        Directory = _state,
        Inputs = [input ?? _input],
        Outputs = [output ?? _output],
    };
}

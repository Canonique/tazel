// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CsCheck;
using Canonique.Tazel.CadreCeleste;
using Canonique.Tazel.CadreCeleste.FocusCeleste;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>A focused graph never takes a node for current when something behind it changed (#147).</summary>
public sealed class FocusCelesteSafetyTests : IDisposable
{
    private static readonly NodeKey App = new("app", "bin");
    private static readonly NodeKey Lib = new("lib", "core");
    private static readonly NodeKey Mode = new("option", "mode");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "tazel-tests", Guid.NewGuid().ToString("N"));

    public FocusCelesteSafetyTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task EditsStayTrackedAfterASecondFocusedBuild()
    {
        var token = TestContext.Current.CancellationToken;
        var engine = CreateEngine();
        SetFiles(engine, ("apps/main.c", "m0"), ("libs/core.c", "c0"), ("libs/core.h", "h0"));
        await engine.GetAsync<string>(App, token);
        var state = new FocusState(_root);
        var focus = WorkingSet.Parse(["apps"]);
        state.OnBuildFinished(succeeded: true, focus, engine);

        state.RecordExternalEvents(["apps/main.c"]);
        Assert.Equal(FocusBuildActionKind.Proceed, state.PrepareBuild(focus, engine).Kind);
        SetFiles(engine, ("apps/main.c", "m1"));
        await engine.GetAsync<string>(App, token);
        state.OnBuildFinished(succeeded: true, focus, engine);

        Assert.True(state.VerificationSet.IntersectsPath("libs/core.c"));
        Assert.Equal(state.VerificationSet.Count, state.LastPlan!.VerificationSetCount);
        state.RecordExternalEvents(["libs/core.c"]);
        Assert.Equal(FocusBuildActionKind.Refocus, state.PrepareBuild(focus, engine).Kind);
    }

    [Fact]
    public async Task AFileTheWorkingSetReadsFromOutsideIsTracked()
    {
        // app reads libs/core.h itself: the header is at the boundary, not behind it.
        var token = TestContext.Current.CancellationToken;
        var engine = CreateEngine();
        SetFiles(engine, ("apps/main.c", "m0"), ("libs/core.c", "c0"), ("libs/core.h", "h0"));
        await engine.GetAsync<string>(App, token);
        var state = new FocusState(_root);
        var focus = WorkingSet.Parse(["apps"]);
        state.OnBuildFinished(succeeded: true, focus, engine);

        state.RecordExternalEvents(["libs/core.h"]);
        Assert.Equal(FocusBuildActionKind.Refocus, state.PrepareBuild(focus, engine).Kind);
        // The build that follows gives the graph its inputs again, as every build does.
        SetFiles(engine, ("libs/core.c", "c0"), ("libs/core.h", "h1"));
        engine.SetInput(Mode, "debug");
        Assert.Contains("h1", await engine.GetAsync<string>(App, token), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnInputAtTheBoundaryIsNeverSealed()
    {
        var token = TestContext.Current.CancellationToken;
        var engine = CreateEngine();
        SetFiles(engine, ("apps/main.c", "m0"), ("libs/core.c", "c0"), ("libs/core.h", "h0"));
        await engine.GetAsync<string>(App, token);
        engine.ApplyFocus(WorkingSet.Parse(["apps"]), _root);

        engine.RegisterInputResolver("file", (_, _, _, _) =>
            ValueTask.FromResult<(object?, ContentHash, string?)>(("h9", ContentHash.FromString("h9"), null)));
        engine.MarkInputUnknown(FileKey("libs/core.h"));
        engine.SetInput(Mode, "debug");

        Assert.Contains("h9", await engine.GetAsync<string>(App, token), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AChangedOptionBehindTheBoundaryIsSeen(bool evaluated)
    {
        // The option is read by the library only, which is sealed without its dependencies.
        var token = TestContext.Current.CancellationToken;
        var engine = CreateEngine();
        SetFiles(engine, ("apps/main.c", "m0"), ("libs/core.c", "c0"), ("libs/core.h", "h0"));
        await engine.GetAsync<string>(App, token);
        engine.ApplyFocus(WorkingSet.Parse(["apps"]), _root);

        engine.SetInput(Mode, "debug");
        Assert.NotNull(engine.ActiveFocusPlan);
        Assert.True(await engine.IsGreenAsync(Lib, token));

        engine.SetInput(Mode, "release");
        Assert.Null(engine.ActiveFocusPlan);
        if (evaluated)
        {
            SetFiles(engine, ("libs/core.c", "c0"));
            Assert.Contains("release", await engine.GetAsync<string>(App, token), StringComparison.Ordinal);
        }
        else
        {
            Assert.False(await engine.IsGreenAsync(Lib, token));
        }
    }

    [Fact]
    public async Task ANodeRecordedAgainWithAnotherResultOpensTheBoundary()
    {
        // As the actions of a build: object <- library <- program, recorded rather than evaluated.
        var token = TestContext.Current.CancellationToken;
        var engine = new GraphEngine();
        engine.RegisterInputResolver("file", (key, _, _, _) =>
            ValueTask.FromResult<(object?, ContentHash, string?)>((key.Name, ContentHash.FromString(key.Name), "stamp")));
        NodeKey compiled = new("action", "object"), archive = new("action", "library"), program = new("action", "program");
        await engine.RecordAsync(compiled, [FileKey("libs/core.c")], ContentHash.FromString("o1"), token);
        await engine.RecordAsync(archive, [compiled], ContentHash.FromString("a1"), token);
        await engine.RecordAsync(program, [archive, FileKey("apps/main.c")], ContentHash.FromString("p1"), token);
        engine.ApplyFocus(WorkingSet.Parse(["apps"]), _root);

        await engine.RecordAsync(compiled, [FileKey("libs/core.c")], ContentHash.FromString("o1"), token);
        Assert.True(await engine.IsGreenAsync(archive, token));
        await engine.RecordAsync(compiled, [FileKey("libs/core.c")], ContentHash.FromString("o2"), token);
        Assert.False(await engine.IsGreenAsync(archive, token));
    }

    [Fact]
    public async Task WhatChangedDuringTheBuildIsNotSealed()
    {
        var token = TestContext.Current.CancellationToken;
        var engine = CreateEngine();
        SetFiles(engine, ("apps/main.c", "m0"), ("libs/core.c", "c0"), ("libs/core.h", "h0"));
        await engine.GetAsync<string>(App, token);
        // Edited after the library read it, before the build ended.
        SetFiles(engine, ("libs/core.c", "c1"));

        var (plan, _) = engine.ApplyFocus(WorkingSet.Parse(["apps"]), _root);

        Assert.DoesNotContain(Lib, plan.FrontierDependencies.Keys);
        SetFiles(engine, ("libs/core.c", "c1"));
        engine.SetInput(Mode, "debug");
        Assert.Contains("c1", await engine.GetAsync<string>(App, token), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnEventDuringAFocusedBuildIsKeptForTheNext()
    {
        var token = TestContext.Current.CancellationToken;
        var engine = CreateEngine();
        SetFiles(engine, ("apps/main.c", "m0"), ("libs/core.c", "c0"), ("libs/core.h", "h0"));
        await engine.GetAsync<string>(App, token);
        var state = new FocusState(_root);
        var focus = WorkingSet.Parse(["apps"]);
        state.OnBuildFinished(succeeded: true, focus, engine);

        Assert.Equal(FocusBuildActionKind.Proceed, state.PrepareBuild(focus, engine).Kind);
        state.RecordExternalEvents(["libs/core.c"]);
        state.OnBuildFinished(succeeded: true, focus, engine);

        Assert.Equal(FocusBuildActionKind.Refocus, state.PrepareBuild(focus, engine).Kind);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFileFirstReadByAFocusedBuildIsTracked(bool succeeded)
    {
        // Edited while the build that read it for the first time still ran, so nobody knew the file at the event.
        var token = TestContext.Current.CancellationToken;
        var engine = CreateEngine();
        SetFiles(engine, ("apps/main.c", "m0"), ("libs/core.c", "c0"), ("libs/core.h", "h0"));
        await engine.GetAsync<string>(App, token);
        var state = new FocusState(_root);
        var focus = WorkingSet.Parse(["apps"]);
        state.OnBuildFinished(succeeded: true, focus, engine);

        Assert.Equal(FocusBuildActionKind.Proceed, state.PrepareBuild(focus, engine).Kind);
        SetFiles(engine, ("libs/new.c", "n0"));
        state.RecordExternalEvents(["libs/new.c", "docs/unread.md"]);
        state.OnBuildFinished(succeeded, focus, engine);

        Assert.Equal(["libs/new.c"], state.PendingViolations);
    }

    [Fact]
    public async Task PruningWaitsForNoRunningEvaluation()
    {
        var token = TestContext.Current.CancellationToken;
        var engine = CreateEngine();
        SetFiles(engine, ("apps/main.c", "m0"), ("libs/core.c", "c0"), ("libs/core.h", "h0"));
        await engine.GetAsync<string>(App, token);
        for (var i = 0; i < 40; i++)
        {
            engine.SetInput(new NodeKey("unused", $"{i}"), i);
        }

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.Register("slow", async (_, context, cancel) =>
        {
            var before = await context.GetAsync<string>(FileKey("libs/core.c"), cancel).ConfigureAwait(false);
            entered.SetResult();
            await resume.Task.ConfigureAwait(false);
            return before + await context.GetAsync<string>(FileKey("apps/main.c"), cancel).ConfigureAwait(false);
        });
        var slow = new NodeKey("slow", "one");
        using var stopped = CancellationTokenSource.CreateLinkedTokenSource(token);
        var running = engine.GetAsync<string>(slow, stopped.Token).AsTask();
        await entered.Task.WaitAsync(token);
        var state = new FocusState(_root);
        var focus = WorkingSet.Parse(["apps"]);

        // IDs are renumbered by pruning, and the evaluation holds some. A canceled caller does not end it at once.
        Assert.Throws<InvalidOperationException>(() => engine.ApplyFocus(focus, _root));
        await stopped.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Null(state.OnBuildFinished(succeeded: true, focus, engine));
        Assert.False(state.IsFocused);

        resume.SetResult();
        FocusPlan? plan = null;
        while (plan is null)
        {
            token.ThrowIfCancellationRequested();
            await Task.Yield();
            plan = state.OnBuildFinished(succeeded: true, focus, engine);
        }

        Assert.True(plan.CompactedInterner);
        Assert.Equal("c0m0", await RunAgainAsync(engine, slow, token));
    }

    [Fact]
    public async Task AFocusedGraphIsSavedWithoutLosingWhatIsBehindTheBoundary()
    {
        var token = TestContext.Current.CancellationToken;
        var file = Path.Combine(_root, "graph.sqlite3");
        var engine = CreateEngine();
        SetFiles(engine, ("apps/main.c", "m0"), ("libs/core.c", "c0"), ("libs/core.h", "h0"));
        await engine.GetAsync<string>(App, token);
        CadreCelesteStore.Save(file, engine.Snapshot());
        var whole = CadreCelesteStore.Load(file);

        engine.ApplyFocus(WorkingSet.Parse(["apps"]), _root);
        SetFiles(engine, ("apps/main.c", "m1"));
        await engine.GetAsync<string>(App, token);
        CadreCelesteStore.Save(file, engine.Snapshot(), whole);

        var merged = CadreCelesteStore.Load(file);
        Assert.Equal(whole.Nodes.Select(node => node.Key).ToHashSet(), merged.Nodes.Select(node => node.Key).ToHashSet());
        Assert.NotEmpty(merged.Nodes.Single(node => node.Key == Lib).Dependencies);
        await AssertEditBehindTheBoundaryIsSeenAsync(merged, token);

        // Without the file the graph was loaded from, only what is whole in memory is written.
        var alone = Path.Combine(_root, "alone.sqlite3");
        CadreCelesteStore.Save(alone, engine.Snapshot());
        var partial = CadreCelesteStore.Load(alone);
        Assert.DoesNotContain(partial.Nodes, node => node.Key == Lib);
        await AssertEditBehindTheBoundaryIsSeenAsync(partial, token);

        // Nor does a snapshot taken in memory bring a sealed node back without its dependencies.
        await AssertEditBehindTheBoundaryIsSeenAsync(engine.Snapshot(), token);
    }

    [Fact]
    public async Task AStoredNodeOlderThanTheSealedOneIsDropped()
    {
        // The graph was not saved between the change of the library and the pruning: the stored library is another one.
        var token = TestContext.Current.CancellationToken;
        var file = Path.Combine(_root, "graph.sqlite3");
        var engine = CreateEngine();
        SetFiles(engine, ("apps/main.c", "m0"), ("libs/core.c", "c0"), ("libs/core.h", "h0"));
        await engine.GetAsync<string>(App, token);
        CadreCelesteStore.Save(file, engine.Snapshot());
        var old = CadreCelesteStore.Load(file);

        SetFiles(engine, ("libs/core.c", "c1"));
        await engine.GetAsync<string>(App, token);
        engine.ApplyFocus(WorkingSet.Parse(["apps"]), _root);
        CadreCelesteStore.Save(file, engine.Snapshot(), old);

        var restored = CreateEngine();
        restored.RestoreMetadata(CadreCelesteStore.Load(file));
        SetFiles(restored, ("apps/main.c", "m0"), ("libs/core.c", "c0"), ("libs/core.h", "h0"));
        restored.SetInput(Mode, "debug");
        Assert.False(await restored.IsGreenAsync(App, token));
        Assert.Contains("c0", await restored.GetAsync<string>(App, token), StringComparison.Ordinal);
    }

    [Fact]
    public async Task EditsThroughSymbolicLinksReachTheFilesBehindThem()
    {
        var token = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(Path.Combine(_root, "real", "inner"));
        Directory.CreateDirectory(Path.Combine(_root, "apps"));
        File.WriteAllText(Path.Combine(_root, "real", "inner", "core.c"), "c0");
        File.WriteAllText(Path.Combine(_root, "real", "main.c"), "m0");
        // libs/core.c is real/inner/core.c by a linked directory; apps/main.c is a link to a file out of the working set.
        Directory.CreateSymbolicLink(Path.Combine(_root, "libs"), Path.Combine("real", "inner"));
        File.CreateSymbolicLink(Path.Combine(_root, "apps", "main.c"), Path.Combine("..", "real", "main.c"));
        var focus = WorkingSet.Parse(["apps"]);

        foreach (var (edited, inWorkingSet) in new[]
        {
            ("real/inner/core.c", false), ("libs/core.c", false), ("real/main.c", false), ("apps/main.c", true),
        })
        {
            var engine = CreateEngine();
            SetFiles(engine, ("apps/main.c", "m0"), ("libs/core.c", "c0"), ("libs/core.h", "h0"));
            await engine.GetAsync<string>(App, token);
            var state = new FocusState(_root);
            state.OnBuildFinished(succeeded: true, focus, engine);

            var inside = state.RecordExternalEvents([Path.Combine(_root, edited)]);

            Assert.Equal(inWorkingSet, inside.Contains("apps/main.c"));
            Assert.Equal(FocusBuildActionKind.Refocus, state.PrepareBuild(focus, engine).Kind);
        }
    }

    // The code of a file, without its comments, is a node of another kind and changes with the same file.
    [Theory]
    [InlineData("file", false)]
    [InlineData("code", false)]
    [InlineData("file", true)]
    [InlineData("code", true)]
    public async Task AFileBehindTheWorkingSetIsTracked(string kind, bool inTheModule)
    {
        var token = TestContext.Current.CancellationToken;
        var header = Path.Combine(inTheModule ? Path.Combine(_root, "libs") : Path.Combine(Path.GetTempPath(), "tazel-tests", "system"), "stdio.h");
        var engine = CreateEngine();
        engine.Register("lib", async (_, context, cancel) =>
            await context.GetAsync<string>(new NodeKey(kind, header), cancel).ConfigureAwait(false));
        SetFiles(engine, ("apps/main.c", "m0"), ("libs/core.h", "h0"));
        engine.SetInput(new NodeKey(kind, header), "s0");
        await engine.GetAsync<string>(App, token);
        var state = new FocusState(_root);
        var focus = WorkingSet.Parse(["apps"]);
        state.OnBuildFinished(succeeded: true, focus, engine);

        Assert.Empty(state.RecordExternalEvents([header]));
        Assert.Equal(FocusBuildActionKind.Refocus, state.PrepareBuild(focus, engine).Kind);
    }

    [Fact]
    public void FocusedBuildsOfRandomGraphsMatchBuildsFromScratch()
    {
        var token = TestContext.Current.CancellationToken;
        Gen.Int[0, int.MaxValue].Sample(
            seed => RunRandomBuildsAsync(new Random(seed), token).GetAwaiter().GetResult(), iter: 300, threads: 1);
    }

    // Eight files, half of them in the working set, two options and twelve nodes that read them and each other. Between
    // builds something is edited and, sometimes, the graph is saved and loaded again as after a restart of the daemon.
    private async Task RunRandomBuildsAsync(Random random, CancellationToken token)
    {
        var files = Enumerable.Range(0, 8).ToDictionary(i => i < 4 ? $"apps/{i}.c" : $"libs/{i}.c", _ => 0, StringComparer.Ordinal);
        var options = new Dictionary<string, int>(StringComparer.Ordinal) { ["mode"] = 0, ["flag"] = 0 };
        var leaves = files.Keys.Select(FileKey).Concat(options.Keys.Select(name => new NodeKey("option", name))).ToList();
        var reads = new List<List<NodeKey>>();
        for (var i = 0; i < 12; i++)
        {
            var below = leaves.Concat(Enumerable.Range(0, i).Select(n => new NodeKey("node", $"{n}"))).ToArray();
            reads.Add([.. random.GetItems(below, random.Next(1, 4)).Distinct()]);
        }

        var engine = Create();
        var state = new FocusState(_root);
        var file = Path.Combine(_root, $"{Guid.NewGuid():N}.sqlite3");
        for (var build = 0; build < 12; build++)
        {
            if (random.Next(8) == 0)
            {
                CadreCelesteStore.Save(file, engine.Snapshot());
                engine = Create();
                engine.RestoreMetadata(CadreCelesteStore.Load(file));
                engine.MarkAllInputsUnknown();
                state = new FocusState(_root);
            }

            if (random.Next(4) == 0)
            {
                options[random.GetItems(options.Keys.ToArray(), 1)[0]] = random.Next(3);
            }
            else
            {
                var edited = random.GetItems(files.Keys.ToArray(), 1)[0];
                files[edited] = random.Next(3);
                foreach (var name in state.RecordExternalEvents([edited]))
                {
                    engine.MarkInputUnknown(FileKey(name));
                }
            }

            var focus = WorkingSet.Parse([random.Next(3) == 0 ? "apps/0.c,apps/1.c" : "apps"]);
            if (state.PrepareBuild(focus, engine).Kind != FocusBuildActionKind.Proceed)
            {
                engine.MarkAllInputsUnknown();
            }

            foreach (var (name, value) in options)
            {
                engine.SetInput(new NodeKey("option", name), value);
            }

            foreach (var root in random.GetItems(Enumerable.Range(6, 6).ToArray(), 2))
            {
                Assert.Equal(FromScratch(new NodeKey("node", $"{root}")), await engine.GetAsync<string>(new NodeKey("node", $"{root}"), token));
            }

            state.OnBuildFinished(succeeded: random.Next(5) != 0, focus, engine);
        }

        GraphEngine Create()
        {
            var created = new GraphEngine();
            created.RegisterInputResolver("file", (key, _, _, _) =>
            {
                var value = ValueOf(key);
                return ValueTask.FromResult<(object?, ContentHash, string?)>((value, ContentHash.FromValue(value), null));
            });
            created.Register("node", async (key, context, cancel) =>
            {
                var parts = new List<string>();
                foreach (var read in reads[int.Parse(key.Name, CultureInfo.InvariantCulture)])
                {
                    parts.Add($"{await context.GetAsync(read, cancel).ConfigureAwait(false)}");
                }

                return $"({string.Join(',', parts)})";
            });
            return created;
        }

        int ValueOf(NodeKey key) => key.Kind == "option"
            ? options[key.Name]
            : files[Path.GetRelativePath(_root, key.Name).Replace('\\', '/')];

        string FromScratch(NodeKey key) => key.Kind == "node"
            ? $"({string.Join(',', reads[int.Parse(key.Name, CultureInfo.InvariantCulture)].Select(FromScratch))})"
            : $"{ValueOf(key)}";
    }

    [Fact]
    public void ALoopOfLinksEnds()
    {
        File.CreateSymbolicLink(Path.Combine(_root, "a"), "b");
        File.CreateSymbolicLink(Path.Combine(_root, "b"), "a");

        Assert.Contains("a", new FocusPaths(_root).NamesOf("a"));
        Assert.Empty(new FocusPaths(_root).NamesOf("  "));
        Assert.Equal([""], new FocusPaths(_root).NamesOf(_root));
        Assert.Equal((_root + "2/x").Replace('\\', '/'), new FocusPaths(_root).NamesOf(_root + "2/x")[0]);
        var top = Path.GetPathRoot(_root)!;
        Assert.Equal("x/y", new FocusPaths(top).NamesOf(Path.Combine(top, "x", "y"))[0]);
        Assert.Equal(["x/y"], new FocusPaths(null).NamesOf("./x/y"));
        Assert.Empty(new FocusPaths(null).NamesOf("../x"));
    }

    // app reads apps/main.c, libs/core.h and lib; lib reads libs/core.c and the mode.
    private GraphEngine CreateEngine()
    {
        var engine = new GraphEngine();
        engine.Register("lib", async (_, context, cancel) =>
            await context.GetAsync<string>(FileKey("libs/core.c"), cancel).ConfigureAwait(false) + "," +
            await context.GetAsync<string>(Mode, cancel).ConfigureAwait(false));
        engine.Register("app", async (_, context, cancel) =>
            await context.GetAsync<string>(FileKey("apps/main.c"), cancel).ConfigureAwait(false) + "," +
            await context.GetAsync<string>(FileKey("libs/core.h"), cancel).ConfigureAwait(false) + "," +
            await context.GetAsync<string>(Lib, cancel).ConfigureAwait(false));
        engine.SetInput(Mode, "debug");
        return engine;
    }

    private NodeKey FileKey(string relative) => new("file", Path.Combine(_root, relative));

    private void SetFiles(GraphEngine engine, params (string Path, string Content)[] files)
    {
        foreach (var (path, content) in files)
        {
            engine.SetInput(FileKey(path), content);
        }
    }

    private static Task<string> RunAgainAsync(GraphEngine engine, NodeKey key, CancellationToken token)
    {
        engine.Register(key.Kind, (_, _, _) => ValueTask.FromResult<object?>("c0m0"));
        return engine.GetAsync<string>(key, token).AsTask();
    }

    private async Task AssertEditBehindTheBoundaryIsSeenAsync(GraphSnapshot snapshot, CancellationToken token)
    {
        var restored = CreateEngine();
        restored.RestoreMetadata(snapshot);
        SetFiles(restored, ("apps/main.c", "m1"), ("libs/core.c", "edited"), ("libs/core.h", "h0"));
        restored.SetInput(Mode, "debug");
        Assert.Contains("edited", await restored.GetAsync<string>(App, token), StringComparison.Ordinal);
    }
}

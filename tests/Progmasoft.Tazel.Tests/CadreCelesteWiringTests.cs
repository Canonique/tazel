// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Progmasoft.Tazel.CadreCeleste;
using Progmasoft.Tazel.Driver;
using Xunit;

namespace Progmasoft.Tazel.Tests;

/// <summary>Cadre Celeste in builds: the engine's API for the executor, and the graph of actions (CadreCeleste.md).</summary>
public sealed class CadreCelesteWiringTests
{
    private static GraphEngine EngineOver(Dictionary<string, string> disk, List<string> resolved)
    {
        var engine = new GraphEngine();
        engine.RegisterInputResolver("file", (key, _, _, _) =>
        {
            resolved.Add(key.Name);
            var text = disk.GetValueOrDefault(key.Name, "missing");
            return ValueTask.FromResult<(object?, ContentHash, string?)>((text, ContentHash.FromString(text), text));
        });
        return engine;
    }

    [Fact]
    public async Task ARecordedNodeIsGreenUntilAFileItReadChanges()
    {
        var token = TestContext.Current.CancellationToken;
        var disk = new Dictionary<string, string>(StringComparer.Ordinal) { ["a.c"] = "int a;" };
        var engine = EngineOver(disk, []);
        var node = new NodeKey("action", "compile-a");
        Assert.False(await engine.IsGreenAsync(node, token));

        await engine.RecordAsync(node, [new NodeKey("file", "a.c")], ContentHash.FromString("a.o"), token);
        engine.MarkAllInputsUnknown();
        Assert.True(await engine.IsGreenAsync(node, token));

        disk["a.c"] = "int a = 1;";
        engine.MarkAllInputsUnknown();
        Assert.False(await engine.IsGreenAsync(node, token));
    }

    [Fact]
    public async Task ANodeAboveAnUnchangedResultStaysGreen()
    {
        var token = TestContext.Current.CancellationToken;
        var disk = new Dictionary<string, string>(StringComparer.Ordinal) { ["a.c"] = "int a; // x" };
        var engine = EngineOver(disk, []);
        var compile = new NodeKey("action", "compile");
        var link = new NodeKey("action", "link");
        await engine.RecordAsync(compile, [new NodeKey("file", "a.c")], ContentHash.FromString("object 1"), token);
        await engine.RecordAsync(link, [compile], ContentHash.FromString("program"), token);

        // A comment changed; the compilation runs again and its object comes out the same.
        disk["a.c"] = "int a; // y";
        engine.MarkAllInputsUnknown();
        Assert.False(await engine.IsGreenAsync(compile, token));
        await engine.RecordAsync(compile, [new NodeKey("file", "a.c")], ContentHash.FromString("object 1"), token);
        Assert.True(await engine.IsGreenAsync(link, token));

        // Now the object differs, so the link does not stay green.
        disk["a.c"] = "int a = 2;";
        engine.MarkAllInputsUnknown();
        Assert.False(await engine.IsGreenAsync(compile, token));
        await engine.RecordAsync(compile, [new NodeKey("file", "a.c")], ContentHash.FromString("object 2"), token);
        Assert.False(await engine.IsGreenAsync(link, token));
    }

    [Fact]
    public async Task ANodeWhosePrerequisiteWasNotHandledInThisRevisionIsNotGreen()
    {
        var token = TestContext.Current.CancellationToken;
        var engine = EngineOver(new Dictionary<string, string>(StringComparer.Ordinal), []);
        var compile = new NodeKey("action", "compile");
        var link = new NodeKey("action", "link");
        await engine.RecordAsync(compile, [], ContentHash.FromString("o"), token);
        await engine.RecordAsync(link, [compile], ContentHash.FromString("p"), token);
        engine.MarkAllInputsUnknown();
        engine.SetInput(new NodeKey("other", "x"), 1);
        // compile was not checked in this revision, so link cannot be.
        Assert.False(await engine.IsGreenAsync(link, token));
        Assert.True(await engine.IsGreenAsync(compile, token));
        Assert.True(await engine.IsGreenAsync(link, token));
    }

    [Fact]
    public async Task RefreshingAWrittenFileKeepsTheRevision()
    {
        var token = TestContext.Current.CancellationToken;
        var disk = new Dictionary<string, string>(StringComparer.Ordinal) { ["a.o"] = "old" };
        var engine = EngineOver(disk, []);
        var file = new NodeKey("file", "a.o");
        await engine.GetAsync(file, token);
        var revision = engine.Revision;

        disk["a.o"] = "new";
        await engine.RefreshInputAsync(file, token);

        Assert.Equal(revision, engine.Revision);
        Assert.Equal("new", await engine.GetAsync<string>(file, token));
        var node = engine.Snapshot().Nodes.Single(entry => entry.Key == file);
        Assert.Equal(revision, node.ChangedAt);
    }

    // A resolver that reads the file only when its stamp is not "s1", counting the reads.
    private static GraphEngine.InputResolver CountingResolver(Action read) => (_, stamp, hash, _) =>
    {
        if (stamp == "s1")
        {
            return ValueTask.FromResult<(object?, ContentHash, string?)>((null, hash, "s1"));
        }

        read();
        return ValueTask.FromResult<(object?, ContentHash, string?)>(("text", ContentHash.FromString("text"), "s1"));
    };

    [Fact]
    public async Task AStampThatDidNotMoveSavesTheRead()
    {
        var token = TestContext.Current.CancellationToken;
        var reads = 0;
        var engine = new GraphEngine();
        engine.RegisterInputResolver("file", CountingResolver(() => reads++));
        var node = new NodeKey("action", "x");
        await engine.RecordAsync(node, [new NodeKey("file", "f")], ContentHash.FromString("v"), token);
        Assert.Equal(1, reads);

        // Through the store, as between two commands.
        var cold = new GraphEngine();
        cold.RegisterInputResolver("file", CountingResolver(() => reads++));
        using var module = new TemporaryModule();
        var path = Path.Combine(module.Root, "graph.sqlite3");
        CadreCelesteStore.Save(path, engine.Snapshot());
        cold.RestoreMetadata(CadreCelesteStore.Load(path));
        cold.MarkAllInputsUnknown();

        Assert.True(await cold.IsGreenAsync(node, token));
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task ARestoredEvaluatedNodePrunesWithoutItsValue()
    {
        var token = TestContext.Current.CancellationToken;
        var disk = new Dictionary<string, string>(StringComparer.Ordinal) { ["x"] = "hello" };
        var runs = 0;
        GraphEngine Make()
        {
            var engine = EngineOver(disk, []);
            engine.Register("len", async (key, context, cancel) =>
            {
                runs++;
                return (await context.GetAsync<string>(new NodeKey("file", key.Name), cancel)).Length;
            });
            return engine;
        }

        var warm = Make();
        Assert.Equal(5, await warm.GetAsync<int>(new NodeKey("len", "x"), token));
        using var module = new TemporaryModule();
        var path = Path.Combine(module.Root, "graph.sqlite3");
        CadreCelesteStore.Save(path, warm.Snapshot());

        var cold = Make();
        cold.RestoreMetadata(CadreCelesteStore.Load(path));
        cold.MarkAllInputsUnknown();
        // Green, so the value is recomputed once; its hash is the same, so nothing above would change.
        Assert.Equal(5, await cold.GetAsync<int>(new NodeKey("len", "x"), token));
        Assert.Equal(2, runs);
        var node = cold.Snapshot().Nodes.Single(entry => entry.Key == new NodeKey("len", "x"));
        Assert.True(node.ChangedAt < cold.Revision);
    }

    [Fact]
    public async Task SettingAnUnknownInputToItsOldValueIsNoChange()
    {
        var engine = new GraphEngine();
        var key = new NodeKey("actionkey", "a");
        engine.SetInput(key, null, ContentHash.FromString("cc -c a.c"));
        var revision = engine.Revision;
        engine.MarkAllInputsUnknown();
        var marked = engine.Revision;
        Assert.False(engine.SetInput(key, null, ContentHash.FromString("cc -c a.c")));
        Assert.Equal(marked, engine.Revision);
        Assert.True(engine.SetInput(key, null, ContentHash.FromString("cc -O2 -c a.c")));
        Assert.True(engine.Revision > revision);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task DependenciesAwaitedTogetherAreAllRecorded()
    {
        var token = TestContext.Current.CancellationToken;
        var disk = Enumerable.Range(0, 64).ToDictionary(index => $"f{index}", index => $"v{index}", StringComparer.Ordinal);
        var engine = EngineOver(disk, []);
        engine.Register("all", async (_, context, cancel) =>
        {
            var values = await Task.WhenAll(disk.Keys.Select(name => context.GetAsync<string>(new NodeKey("file", name), cancel).AsTask()));
            return values.Length;
        });
        Assert.Equal(64, await engine.GetAsync<int>(new NodeKey("all", "x"), token));
        var node = engine.Snapshot().Nodes.Single(entry => entry.Key == new NodeKey("all", "x"));
        Assert.Equal(64, node.Dependencies.Distinct().Count());
    }

    [Fact]
    public async Task TheActionGraphFindsAnActionCurrentWithoutReadingItsFiles()
    {
        var token = TestContext.Current.CancellationToken;
        using var module = new TemporaryModule();
        module.Write("in.txt", "input").Write("out.txt", "output");
        // Out of the racy window, so their stamps are trusted: a stamp taken within two seconds of a modification or a
        // change is not, and setting the modification time back is itself a change.
        await Task.Delay(TimeSpan.FromSeconds(2.2), token);

        var state = Path.Combine(module.Root, ".tazel");
        var action = new BuildAction
        {
            Kind = Driver.ActionKind.Step,
            Target = "//:copy",
            Description = "Copying",
            Command = ["cp", "in.txt", "out.txt"],
            Directory = module.Root,
            Inputs = ["in.txt"],
            Outputs = ["out.txt"],
        };

        var first = ActionGraph.Open(state, new Digests());
        Assert.False(await first.IsCurrentAsync(action, token));
        await first.RecordAsync(action, token);
        first.Save();

        var digests = new Digests();
        var second = ActionGraph.Open(state, digests);
        Assert.True(await second.IsCurrentAsync(action, token));
        Assert.Equal(0, digests.Count);

        // Another command line is another action, even with the same files.
        var changed = new BuildAction
        {
            Kind = action.Kind,
            Target = action.Target,
            Description = action.Description,
            Command = ["cp", "-p", "in.txt", "out.txt"],
            Directory = action.Directory,
            Inputs = action.Inputs,
            Outputs = action.Outputs,
        };
        var third = ActionGraph.Open(state, new Digests());
        Assert.False(await third.IsCurrentAsync(changed, token));

        // An edit of the input turns it red.
        module.Write("in.txt", "edited");
        var fourth = ActionGraph.Open(state, new Digests());
        Assert.False(await fourth.IsCurrentAsync(action, token));
    }

    [Fact]
    public async Task AnActionNoCommandAskedForInThirtyDaysLeavesTheGraph()
    {
        var token = TestContext.Current.CancellationToken;
        using var module = new TemporaryModule();
        module.Write("shared.txt", "s").Write("old.txt", "o").Write("new.txt", "n").Write("old.out", "1").Write("new.out", "2");
        var state = Path.Combine(module.Root, ".tazel");
        var oldAction = new BuildAction
        {
            Kind = Driver.ActionKind.Step, Target = "//:old", Description = "Copying old", Command = ["cp", "old.txt", "old.out"],
            Directory = module.Root, Inputs = ["old.txt", "shared.txt"], Outputs = ["old.out"],
        };
        var newAction = new BuildAction
        {
            Kind = Driver.ActionKind.Step, Target = "//:new", Description = "Copying new", Command = ["cp", "new.txt", "new.out"],
            Directory = module.Root, Inputs = ["new.txt", "shared.txt"], Outputs = ["new.out"],
        };
        var start = new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);

        var first = ActionGraph.Open(state, new Digests(), now: start);
        await first.RecordAsync(oldAction, token);
        await first.RecordAsync(newAction, token);
        first.Save(start);

        // Ten days later only the new action is asked for: the old one stays, it is still recent.
        var second = ActionGraph.Open(state, new Digests(), now: start.AddDays(10));
        Assert.True(await second.IsCurrentAsync(newAction, token));
        second.Save(start.AddDays(10));
        Assert.Contains(Names(state), name => name == ActionGraph.NodeOf(oldAction).ToString());

        // Thirty-one days after the first command, the old action, its key and the file only it read are gone.
        var third = ActionGraph.Open(state, new Digests(), now: start.AddDays(31));
        Assert.True(await third.IsCurrentAsync(newAction, token));
        third.Save(start.AddDays(31));
        var names = Names(state);
        Assert.DoesNotContain(ActionGraph.NodeOf(oldAction).ToString(), names);
        Assert.DoesNotContain(names, name => name.StartsWith("actionkey:", StringComparison.Ordinal) &&
            name.EndsWith(ActionGraph.NodeOf(oldAction).Name, StringComparison.Ordinal));
        Assert.DoesNotContain(names, name => name.EndsWith("old.txt", StringComparison.Ordinal));
        Assert.Contains(ActionGraph.NodeOf(newAction).ToString(), names);
        Assert.Contains(names, name => name.EndsWith("shared.txt", StringComparison.Ordinal));

        // What stays is still green.
        var fourth = ActionGraph.Open(state, new Digests(), now: start.AddDays(32));
        Assert.True(await fourth.IsCurrentAsync(newAction, token));

        static List<string> Names(string state) =>
            CadreCelesteStore.Load(Path.Combine(state, ActionGraph.RelativePath)).Nodes.Select(node => node.Key.ToString()).ToList();
    }

    [Fact]
    public async Task TazelDumpShowsTheGraphTheLastBuildSaved()
    {
        var token = TestContext.Current.CancellationToken;
        using var module = new TemporaryModule();
        module.Write("MODULE.csx", TemporaryModule.ModuleFile).Write("in.txt", "i").Write("out.txt", "o");
        Assert.Equal(["not in a module, so there is no graph to show"],
            Cli.DumpCommands.GraphLines(Path.GetTempPath(), Cli.CadreCelesteDumpView.Summary, null));
        Assert.Contains("a build writes it", Assert.Single(Cli.DumpCommands.GraphLines(module.Root, Cli.CadreCelesteDumpView.Summary, null)), StringComparison.Ordinal);

        var action = new BuildAction
        {
            Kind = Driver.ActionKind.Step, Target = "//:copy", Description = "Copying", Command = ["cp", "in.txt", "out.txt"],
            Directory = module.Root, Inputs = ["in.txt"], Outputs = ["out.txt"],
        };
        var graph = ActionGraph.Open(Path.Combine(module.Root, ".tazel"), new Digests());
        await graph.RecordAsync(action, token);
        graph.Save();

        var summary = Cli.DumpCommands.GraphLines(module.Root, Cli.CadreCelesteDumpView.Summary, null);
        Assert.Contains(summary, line => line.StartsWith("graph: ", StringComparison.Ordinal) && line.EndsWith("graph.sqlite3", StringComparison.Ordinal));
        Assert.Contains("nodes:    4", summary);
        Assert.Contains("red:      1 (in the last command)", summary);

        var counts = Cli.DumpCommands.GraphLines(module.Root, Cli.CadreCelesteDumpView.Count, null);
        Assert.Equal(["action: 1", "actionkey: 1", "file: 2"], counts.Skip(1));

        var deps = Cli.DumpCommands.GraphLines(module.Root, Cli.CadreCelesteDumpView.Deps, "^action:");
        var line = Assert.Single(deps.Skip(1));
        Assert.StartsWith(ActionGraph.NodeOf(action).ToString(), line, StringComparison.Ordinal);
        Assert.Contains("in.txt", line, StringComparison.Ordinal);

        Assert.Contains("not kept", Assert.Single(Cli.DumpCommands.GraphLines(module.Root, Cli.CadreCelesteDumpView.FuncGraph, null)), StringComparison.Ordinal);
    }

    [Fact]
    public void AGraphThatDoesNotOpenIsReplacedAndSaidSo()
    {
        using var module = new TemporaryModule();
        module.Write($".tazel/{ActionGraph.RelativePath}", "not a database, but long enough to look like a header of one....");
        var said = new List<string>();
        var graph = ActionGraph.Open(Path.Combine(module.Root, ".tazel"), new Digests(), said.Add);
        Assert.Contains("starts a new one", Assert.Single(said), StringComparison.Ordinal);
        graph.Save();
        Assert.Equal("", string.Join("\n", ReOpen(module)));

        static List<string> ReOpen(TemporaryModule module)
        {
            var again = new List<string>();
            ActionGraph.Open(Path.Combine(module.Root, ".tazel"), new Digests(), again.Add);
            return again;
        }
    }
}

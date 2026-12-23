// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CsCheck;
using Canonique.Tazel.CadreCeleste;
using Canonique.Tazel.CadreCeleste.FocusCeleste;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class CadreCelesteTests
{
    [Fact]
    public async Task UnchangedInputDoesNotAdvanceRevisionOrRerunNodes()
    {
        var token = TestContext.Current.CancellationToken;
        var engine = new GraphEngine();
        var runs = 0;
        engine.Register("upper", async (key, ctx, ct) =>
        {
            runs++;
            var text = await ctx.GetAsync<string>(new NodeKey("input", key.Name), ct);
            return text.ToUpperInvariant();
        });

        var inputKey = new NodeKey("input", "a");
        var upperKey = new NodeKey("upper", "a");
        Assert.True(engine.SetInput(inputKey, "hello"));
        Assert.Equal("HELLO", await engine.GetAsync<string>(upperKey, token));
        Assert.Equal(1, runs);

        // Saving the same content again must not bump revision or re-run evaluators.
        var revBefore = engine.Revision;
        Assert.False(engine.SetInput(inputKey, "hello"));
        Assert.Equal(revBefore, engine.Revision);
        Assert.Equal("HELLO", await engine.GetAsync<string>(upperKey, token));
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task ChangePruningStopsDownstreamReevaluationOnSameHash()
    {
        var token = TestContext.Current.CancellationToken;
        var engine = new GraphEngine();
        var stripRuns = 0;
        var compileRuns = 0;

        engine.Register("strip", async (key, ctx, ct) =>
        {
            stripRuns++;
            var raw = await ctx.GetAsync<string>(new NodeKey("file", key.Name), ct);
            return raw.Split("//")[0].Trim();
        });

        engine.Register("compile", async (key, ctx, ct) =>
        {
            compileRuns++;
            var code = await ctx.GetAsync<string>(new NodeKey("strip", key.Name), ct);
            return $"obj:{code}";
        });

        var file = new NodeKey("file", "main.c");
        var target = new NodeKey("compile", "main.c");
        engine.SetInput(file, "int main() {} // v1");
        Assert.Equal("obj:int main() {}", await engine.GetAsync<string>(target, token));
        Assert.Equal(1, stripRuns);
        Assert.Equal(1, compileRuns);

        // Comment-only edit: strip re-runs, produces identical output -> compile stays green.
        engine.SetInput(file, "int main() {} // v2 comment");
        Assert.Equal("obj:int main() {}", await engine.GetAsync<string>(target, token));
        Assert.Equal(2, stripRuns);
        Assert.Equal(1, compileRuns);

        var snap = engine.Snapshot();
        Assert.Equal(1, snap.PrunedEvaluations);
        Assert.Contains("pruned:   1", snap.Format("summary"), StringComparison.Ordinal);
        Assert.Contains("compile: 1", snap.Format("count"), StringComparison.Ordinal);
        Assert.Contains("strip:main.c -> [file:main.c]", snap.Format("deps"), StringComparison.Ordinal);
        Assert.Contains("file:main.c <- [strip:main.c]", snap.Format("rdeps"), StringComparison.Ordinal);
        Assert.Contains("compile:main.c:", snap.Format("value"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DynamicDependenciesShortCircuitIrrelevantLaterReads()
    {
        var token = TestContext.Current.CancellationToken;
        var engine = new GraphEngine();
        var branchBRuns = 0;

        engine.Register("branch", async (key, ctx, ct) =>
        {
            if (key.Name == "B")
            {
                branchBRuns++;
            }

            return await ctx.GetAsync<string>(new NodeKey("in", key.Name), ct);
        });

        engine.Register("choose", async (_, ctx, ct) =>
        {
            var pick = await ctx.GetAsync<string>(new NodeKey("in", "pick"), ct);
            return await ctx.GetAsync<string>(new NodeKey("branch", pick), ct);
        });

        engine.SetInput(new NodeKey("in", "pick"), "B");
        engine.SetInput(new NodeKey("in", "A"), "alpha");
        engine.SetInput(new NodeKey("in", "B"), "beta");
        Assert.Equal("beta", await engine.GetAsync<string>(new NodeKey("choose", "root"), token));
        Assert.Equal(1, branchBRuns);

        // Switch pick to A and mutate B: ordered dependency check sees pick changed first,
        // so branch:B must NOT be re-evaluated.
        engine.SetInput(new NodeKey("in", "pick"), "A");
        engine.SetInput(new NodeKey("in", "B"), "beta-2");
        Assert.Equal("alpha", await engine.GetAsync<string>(new NodeKey("choose", "root"), token));
        Assert.Equal(1, branchBRuns);
    }

    [Fact]
    public async Task ACycleAcrossRequestsIsFoundAlongTheChainOfWaits()
    {
        var token = TestContext.Current.CancellationToken;
        var engine = new GraphEngine();
        var started = 0;
        var all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.Register("ring", async (key, ctx, ct) =>
        {
            if (Interlocked.Increment(ref started) == 3)
            {
                all.SetResult();
            }

            // All three are running before any asks for the next, so none finds the cycle on its own stack.
            await all.Task.WaitAsync(ct);
            var next = key.Name switch { "x" => "y", "y" => "z", _ => "x" };
            return await ctx.GetAsync<string>(new NodeKey("ring", next), ct);
        });
        NodeKey[] ring = [new("ring", "x"), new("ring", "y"), new("ring", "z")];

        var requests = ring.Select(key => engine.GetAsync<string>(key, token).AsTask()).ToList();

        foreach (var request in requests)
        {
            var error = await Assert.ThrowsAsync<CycleException>(() => request.WaitAsync(TimeSpan.FromSeconds(30), token));
            // Whoever finds it, the chain is closed and goes once around the ring.
            Assert.Equal(4, error.Chain.Count);
            Assert.Equal(error.Chain[0], error.Chain[^1]);
            Assert.Equal(ring, error.Chain.Distinct().OrderBy(key => key.Name, StringComparer.Ordinal));
        }
    }

    [Fact]
    public async Task ASealedFrontierNodeIsReusedWhatItWasMadeFromBeingGone()
    {
        var token = TestContext.Current.CancellationToken;
        var engine = new GraphEngine();
        var runs = new Dictionary<string, int>(StringComparer.Ordinal);
        engine.Register("obj", async (key, ctx, ct) =>
        {
            runs[key.Name] = runs.GetValueOrDefault(key.Name) + 1;
            return "obj(" + await ctx.GetAsync<string>(new NodeKey("file", key.Name), ct) + ")";
        });
        engine.Register("app", async (_, ctx, ct) =>
            await ctx.GetAsync<string>(new NodeKey("obj", "lib/b.c"), ct) + await ctx.GetAsync<string>(new NodeKey("obj", "src/a.c"), ct));
        engine.SetInput(new NodeKey("file", "lib/b.c"), "b1");
        engine.SetInput(new NodeKey("file", "src/a.c"), "a1");
        var app = new NodeKey("app", "all");
        Assert.Equal("obj(b1)obj(a1)", await engine.GetAsync<string>(app, token));

        var (plan, _) = engine.ApplyFocus(WorkingSet.Parse(["src"]));
        Assert.Equal(1, plan.FrontierCount);

        engine.SetInput(new NodeKey("file", "src/a.c"), "a2");
        Assert.False(await engine.IsGreenAsync(app, token));
        Assert.Equal("obj(b1)obj(a2)", await engine.GetAsync<string>(app, token));
        Assert.Equal(1, runs["lib/b.c"]);
        Assert.Equal(2, runs["src/a.c"]);

        engine.SetInput(new NodeKey("file", "src/new.c"), "n");
        Assert.False(await engine.IsGreenAsync(app, token));
        await engine.GetAsync<string>(new NodeKey("obj", "src/a.c"), token);
        Assert.True(await engine.IsGreenAsync(app, token));
    }

#pragma warning disable xUnit1051, CA2016 // The overloads without a token are what is tested.
    [Fact]
    public async Task TheCallsWithoutACancellationTokenAnswerAsTheOthersDo()
    {
        var engine = new GraphEngine();
        var disk = "one";
        engine.RegisterInputResolver("file", (_, _, _, _) =>
            ValueTask.FromResult<(object?, ContentHash, string?)>((disk, ContentHash.FromString(disk), null)));
        engine.Register("read", async (key, ctx, _) =>
            await ctx.GetAsync<string>(new NodeKey("file", key.Name)) + "/" + await ctx.GetAsync(new NodeKey("file", key.Name)));
        var file = new NodeKey("file", "x");
        var read = new NodeKey("read", "x");

        Assert.False(await engine.IsGreenAsync(read));
        Assert.Equal("one", await engine.GetAsync<string>(file));

        // A refresh reads the file again in the same revision, before anything here depends on it.
        disk = "two";
        await engine.RefreshInputAsync(file);
        Assert.Equal("two/two", await engine.GetAsync(read));
        Assert.Equal("two/two", await engine.GetAsync<string>(read));
        Assert.True(await engine.IsGreenAsync(read));

        var recorded = new NodeKey("action", "link");
        await engine.RecordAsync(recorded, [file], ContentHash.FromString("linked"));
        Assert.True(await engine.IsGreenAsync(recorded));
    }
#pragma warning restore xUnit1051, CA2016

    [Fact]
    public async Task DetectsCyclesWithOrderedChain()
    {
        var token = TestContext.Current.CancellationToken;
        var engine = new GraphEngine();
        engine.Register("loop", async (key, ctx, ct) =>
        {
            var next = key.Name == "a" ? "b" : "a";
            return await ctx.GetAsync<string>(new NodeKey("loop", next), ct);
        });

        var error = await Assert.ThrowsAsync<CycleException>(async () =>
            await engine.GetAsync<string>(new NodeKey("loop", "a"), token));
        Assert.Equal(3, error.Chain.Count);
        Assert.Equal(new NodeKey("loop", "a"), error.Chain[0]);
        Assert.Equal(new NodeKey("loop", "b"), error.Chain[1]);
        Assert.Equal(new NodeKey("loop", "a"), error.Chain[2]);
    }

    [Fact]
    public async Task CachesErrorsAsValuesAndInvalidatesWhenFixed()
    {
        var token = TestContext.Current.CancellationToken;
        var engine = new GraphEngine();
        var runs = 0;
        engine.Register("parse", async (key, ctx, ct) =>
        {
            runs++;
            var raw = await ctx.GetAsync<string>(new NodeKey("src", key.Name), ct);
            return int.Parse(raw, System.Globalization.CultureInfo.InvariantCulture);
        });

        var src = new NodeKey("src", "num");
        var parse = new NodeKey("parse", "num");
        engine.SetInput(src, "not-a-number");
        await Assert.ThrowsAsync<FormatException>(async () => await engine.GetAsync<int>(parse, token));
        await Assert.ThrowsAsync<FormatException>(async () => await engine.GetAsync<int>(parse, token));
        Assert.Equal(1, runs);

        engine.SetInput(src, "42");
        Assert.Equal(42, await engine.GetAsync<int>(parse, token));
        Assert.Equal(2, runs);
    }

    [Fact]
    public async Task DiscardAnalysisCacheAndMarkAllInputsUnknownWorkLazily()
    {
        var token = TestContext.Current.CancellationToken;
        var engine = new GraphEngine();
        var disk = new Dictionary<string, string>(StringComparer.Ordinal) { ["x"] = "hello" };
        var resolverCalls = 0;
        var computeCalls = 0;

        engine.RegisterInputResolver("file", (key, _, _, _) =>
        {
            resolverCalls++;
            var val = disk[key.Name];
            return ValueTask.FromResult<(object?, ContentHash, string?)>((val, ContentHash.FromString(val), null));
        });
        engine.Register("len", async (key, ctx, ct) =>
        {
            computeCalls++;
            var val = await ctx.GetAsync<string>(new NodeKey("file", key.Name), ct);
            return val.Length;
        });

        var file = new NodeKey("file", "x");
        var len = new NodeKey("len", "x");
        engine.SetInput(file, "hello");
        Assert.Equal(5, await engine.GetAsync<int>(len, token));
        Assert.Equal(1, computeCalls);

        // Simulate restart / watcher overflow with unchanged content on disk:
        engine.MarkAllInputsUnknown();
        Assert.Equal(5, await engine.GetAsync<int>(len, token));
        Assert.Equal(1, resolverCalls);
        Assert.Equal(1, computeCalls);

        // Discard analysis cache: value is evicted, hash stays, re-evaluation recomputes cleanly.
        engine.DiscardAnalysisCache();
        Assert.Contains("evicted(", engine.Snapshot().Format("value"), StringComparison.Ordinal);
        Assert.Equal(5, await engine.GetAsync<int>(len, token));
        Assert.Equal(2, computeCalls);
    }

    [Fact]
    public void PropertyIncrementalEqualsFromScratchAcrossRandomDagMutations()
    {
        var token = TestContext.Current.CancellationToken;
        var gen = Gen.Select(
            Gen.Int[0, 5].Array[3],
            Gen.Select(Gen.Int[0, 2], Gen.Int[0, 5]).Array[1, 8]);

        gen.Sample((initial, mutations) =>
        {
            var inc = BuildDagEngine();
            for (var i = 0; i < 3; i++)
            {
                inc.SetInput(new NodeKey("in", i.ToString(System.Globalization.CultureInfo.InvariantCulture)), initial[i]);
            }

            var current = (int[])initial.Clone();
            var root = new NodeKey("derived", "2");
            Assert.Equal(EvalScratch(current), inc.GetAsync<int>(root, token).AsTask().GetAwaiter().GetResult());

            foreach (var (index, newValue) in mutations)
            {
                current[index] = newValue;
                inc.SetInput(new NodeKey("in", index.ToString(System.Globalization.CultureInfo.InvariantCulture)), newValue);
                Assert.Equal(EvalScratch(current), inc.GetAsync<int>(root, token).AsTask().GetAwaiter().GetResult());
            }
        }, iter: 100);
    }

    private static GraphEngine BuildDagEngine()
    {
        var engine = new GraphEngine();
        engine.Register("derived", async (key, ctx, ct) =>
        {
            var a = await ctx.GetAsync<int>(new NodeKey("in", "0"), ct);
            var b = await ctx.GetAsync<int>(new NodeKey("in", "1"), ct);
            var c = await ctx.GetAsync<int>(new NodeKey("in", "2"), ct);
            return key.Name switch
            {
                "0" => (a + b) % 3,
                "1" => (await ctx.GetAsync<int>(new NodeKey("derived", "0"), ct) * 7) + c,
                _ => await ctx.GetAsync<int>(new NodeKey("derived", "1"), ct) + (a % 2),
            };
        });
        return engine;
    }

    private static int EvalScratch(int[] inputs)
    {
        var d0 = (inputs[0] + inputs[1]) % 3;
        var d1 = (d0 * 7) + inputs[2];
        return d1 + (inputs[0] % 2);
    }
}

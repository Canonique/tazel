// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CsCheck;
using Canonique.Tazel.CadreCeleste;
using Canonique.Tazel.CadreCeleste.FocusCeleste;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>Unit, branch-coverage, and CsCheck property tests for Focus Celeste (#147).</summary>
public sealed class FocusCelesteTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tazel-focus-{Guid.NewGuid():N}");

    public FocusCelesteTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void WorkingSetParseNormalizesExplicitAutoUnionAndRejectsInvalidPaths()
    {
        // Empty / disabled
        var empty = WorkingSet.Parse(["", " , "]);
        Assert.Equal(WorkingSetMode.Disabled, empty.Mode);
        Assert.False(empty.IsActive);
        Assert.False(empty.ContainsPath("src/a.c"));
        Assert.Throws<ArgumentException>(() => WorkingSet.Parse([""], strict: true));

        // Explicit with //, ./, backslashes, internal .., trailing slash, literal ./auto
        var explicitSet = WorkingSet.Parse(["//src/app/, ./libs\\core/../shared/foo.c", "./auto"], strict: true);
        Assert.Equal(WorkingSetMode.Explicit, explicitSet.Mode);
        Assert.True(explicitSet.Strict);
        Assert.True(explicitSet.IsActive);
        Assert.Equal(["auto", "libs/shared/foo.c", "src/app"], explicitSet.Entries);
        Assert.True(explicitSet.ContainsPath("src/app"));
        Assert.True(explicitSet.ContainsPath("src/app/main.c"));
        Assert.False(explicitSet.ContainsPath("src/app2/main.c"));
        Assert.True(explicitSet.ContainsPath("auto/file.c"));
        Assert.False(explicitSet.ContainsPath("../outside.c"));
        Assert.False(explicitSet.ContainsPath(""));

        // Explicit whole-module "." degrades to no-op
        var wholeExplicit = WorkingSet.Parse(["./"]);
        Assert.True(wholeExplicit.CoversWholeModule);
        Assert.False(wholeExplicit.IsActive);
        Assert.True(wholeExplicit.ContainsPath("anything/here.c"));

        // Auto mode
        var autoSet = WorkingSet.Parse(["auto"], targetPackages: ["//apps/cli:tazel", "//libs/core:all", "//tools/..."]);
        Assert.Equal(WorkingSetMode.Auto, autoSet.Mode);
        Assert.True(autoSet.IsActive);
        Assert.Equal(["apps/cli", "libs/core", "tools"], autoSet.Entries);

        // Auto covering whole module (//... or //:all)
        var autoAll = WorkingSet.Parse(["auto"], targetPackages: ["//..."]);
        Assert.True(autoAll.CoversWholeModule);
        Assert.False(autoAll.IsActive);
        Assert.True(WorkingSet.Parse(["auto"], targetPackages: ["//:all"]).CoversWholeModule);

        // Union mode
        var unionSet = WorkingSet.Parse(["auto,libs/shared"], targetPackages: ["//apps/cli:tazel"]);
        Assert.Equal(WorkingSetMode.Union, unionSet.Mode);
        Assert.Equal(["apps/cli", "libs/shared"], unionSet.Entries);

        // Invalid path rejections
        Assert.Throws<ArgumentException>(() => WorkingSet.NormalizePath(""));
        Assert.Throws<ArgumentException>(() => WorkingSet.NormalizePath("/etc/passwd"));
        Assert.Throws<ArgumentException>(() => WorkingSet.NormalizePath("C:/Windows/System32"));
        Assert.Throws<ArgumentException>(() => WorkingSet.NormalizePath("../escape"));
        Assert.Throws<ArgumentException>(() => WorkingSet.NormalizePath("a/../../escape"));

        // Relative normalization with moduleRoot
        var inside = Path.Combine(_root, "src", "main.c");
        var outside = Path.Combine(Path.GetTempPath(), "outside-focus-file.c");
        Assert.Equal("src/main.c", WorkingSet.TryNormalizeRelative(inside, _root));
        Assert.Null(WorkingSet.TryNormalizeRelative(outside, _root));
        Assert.Null(WorkingSet.TryNormalizeRelative("  ", _root));

        // Subset checks
        var narrow = WorkingSet.Parse(["src/app/sub"]);
        var wide = WorkingSet.Parse(["src/app"]);
        Assert.True(narrow.IsSubsetOf(wide));
        Assert.False(wide.IsSubsetOf(narrow));
        Assert.True(wide.IsSubsetOf(wholeExplicit));
        Assert.False(wholeExplicit.IsSubsetOf(wide));
    }

    [Fact]
    public void VerificationSetTracksPathsAndDirectoryPrefixes()
    {
        Assert.Equal(0, VerificationSet.Empty.Count);
        Assert.False(VerificationSet.Empty.IntersectsPath("a.c"));
        Assert.False(VerificationSet.Empty.IntersectsPath(null!));
        Assert.False(VerificationSet.Empty.IntersectsDirectory(""));
        Assert.False(VerificationSet.Empty.IntersectsDirectory(null!));

        var emptyFromBlank = VerificationSet.Create([""]);
        Assert.Same(VerificationSet.Empty, emptyFromBlank);

        var set = VerificationSet.Create(["libs/core/a.c", "libs/core/b.c", "libs/core/a.c", "root.c"]);
        Assert.Equal(3, set.Count);
        Assert.Contains("libs/core/a.c", set.Paths);
        Assert.Contains("libs", set.DirectoryPrefixes);
        Assert.Contains("libs/core", set.DirectoryPrefixes);
        Assert.Contains("", set.DirectoryPrefixes);

        Assert.True(set.IntersectsPath("libs/core/a.c"));
        Assert.True(set.IntersectsPath("libs/core"));
        Assert.True(set.IntersectsPath("libs"));
        Assert.False(set.IntersectsPath("apps/main.c"));

        Assert.True(set.IntersectsDirectory(""));
        Assert.True(set.IntersectsDirectory("libs"));
        Assert.True(set.IntersectsDirectory("libs/core"));
        Assert.False(set.IntersectsDirectory("apps"));
    }

    [Fact]
    public async Task ApplyFocusPrunesBehindFrontierShortCircuitsFrontierAndCompactsInterner()
    {
        var token = TestContext.Current.CancellationToken;
        var engine = new GraphEngine();
        var libRuns = 0;
        var appRuns = 0;

        engine.Register("obj", async (key, ctx, ct) =>
        {
            if (key.Name.StartsWith("libs/", StringComparison.Ordinal))
            {
                libRuns++;
            }

            var content = await ctx.GetAsync<string>(new NodeKey("file", key.Name), ct);
            return $"obj({content})";
        });
        engine.Register("lib", async (_, ctx, ct) =>
        {
            libRuns++;
            var parts = new List<string>();
            for (var i = 0; i < 6; i++)
            {
                parts.Add(await ctx.GetAsync<string>(new NodeKey("obj", $"libs/core/f{i}.c"), ct));
            }

            return string.Join("+", parts);
        });
        engine.Register("app", async (_, ctx, ct) =>
        {
            appRuns++;
            var main = await ctx.GetAsync<string>(new NodeKey("file", "apps/main.c"), ct);
            var lib = await ctx.GetAsync<string>(new NodeKey("lib", "core"), ct);
            return $"{main}|{lib}";
        });

        for (var i = 0; i < 6; i++)
        {
            engine.SetInput(new NodeKey("file", $"libs/core/f{i}.c"), $"v{i}");
        }

        engine.SetInput(new NodeKey("file", "apps/main.c"), "m0");
        engine.SetInput(new NodeKey("file", "unrelated/x.c"), "u0");
        engine.SetInput(new NodeKey("option", "mode"), "debug");

        var appKey = new NodeKey("app", "bin");
        var initial = await engine.GetAsync<string>(appKey, token);
        Assert.StartsWith("m0|obj(v0)", initial, StringComparison.Ordinal);

        // Inactive working set is a no-op.
        var (noopPlan, noopVer) = engine.ApplyFocus(WorkingSet.Empty);
        Assert.Equal(0, noopPlan.PrunedCount);
        Assert.Equal(0, noopVer.Count);
        Assert.Null(engine.ActiveFocusPlan);

        // Inactive snapshot formatting.
        var inactiveSnap = engine.Snapshot();
        Assert.Equal("focus celeste: inactive", inactiveSnap.Format("active-dirs"));
        Assert.Equal("focus celeste: inactive", inactiveSnap.Format("active-dirs-frontier-deps"));
        Assert.DoesNotContain("focus:", inactiveSnap.Format("summary"), StringComparison.Ordinal);

        // Apply focus to apps/: keeps file:apps/main.c, app:bin (active) + lib:core (frontier); prunes 6 obj + 6 lib files + unrelated + option.
        var workingSet = WorkingSet.Parse(["apps"], strict: true);
        var (plan, verification) = engine.ApplyFocus(workingSet);
        Assert.Equal(2, plan.ActiveCount);
        Assert.Equal(1, plan.FrontierCount);
        Assert.Equal(14, plan.PrunedCount);
        Assert.Equal(7, plan.VerificationSetCount);
        Assert.True(plan.CompactedInterner);
        Assert.Equal(["apps"], plan.ActiveDirectories);
        Assert.Contains(new NodeKey("lib", "core"), plan.FrontierDependencies.Keys);
        Assert.True(verification.IntersectsPath("libs/core/f0.c"));
        Assert.True(verification.IntersectsPath("unrelated/x.c"));
        Assert.False(verification.IntersectsPath("apps/main.c"));
        Assert.Same(plan, engine.ActiveFocusPlan);

        // Snapshot formatting when active.
        var activeSnap = engine.Snapshot();
        Assert.Contains("focus:    mode=explicit strict active=2 frontier=1 pruned=14 verification=7", activeSnap.Format("summary"), StringComparison.Ordinal);
        Assert.Contains("focus celeste: mode=explicit strict", activeSnap.Format("active-dirs"), StringComparison.Ordinal);
        Assert.Contains("  apps", activeSnap.Format("active-dirs"), StringComparison.Ordinal);
        Assert.Contains("lib:core <- [app:bin]", activeSnap.Format("active-dirs-frontier-deps"), StringComparison.Ordinal);

        // Edit inside working set: app re-runs, frontier lib:core short-circuits in O(1) without re-running!
        var libRunsBefore = libRuns;
        engine.SetInput(new NodeKey("file", "apps/main.c"), "m1");
        var updated = await engine.GetAsync<string>(appKey, token);
        Assert.StartsWith("m1|obj(v0)", updated, StringComparison.Ordinal);
        Assert.Equal(libRunsBefore, libRuns);
        Assert.Equal(2, appRuns);

        // IsGreenAsync also honors frontier O(1) short-circuit.
        Assert.True(await engine.IsGreenAsync(appKey, token));

        // ClearFocus removes frontier markers and plan.
        engine.ClearFocus();
        Assert.Null(engine.ActiveFocusPlan);
    }

    [Fact]
    public async Task FocusStateHandlesExternalEventsStrictModeExpansionFailureAndSymlinks()
    {
        var token = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(Path.Combine(_root, "apps"));
        Directory.CreateDirectory(Path.Combine(_root, "libs"));
        var realLibFile = Path.Combine(_root, "libs", "core.c");
        File.WriteAllText(realLibFile, "int x;");
        var linkToLib = Path.Combine(_root, "apps", "linked_core.c");
        File.CreateSymbolicLink(linkToLib, realLibFile);

        var realLibDir = Path.Combine(_root, "libs");
        var linkToLibDir = Path.Combine(_root, "apps_link_dir");
        Directory.CreateSymbolicLink(linkToLibDir, realLibDir);

        var engine = new GraphEngine();
        engine.Register("leaf", async (key, ctx, ct) => await ctx.GetAsync<string>(new NodeKey("file", key.Name), ct));
        engine.Register("mid", async (_, ctx, ct) => await ctx.GetAsync<string>(new NodeKey("leaf", Path.Combine(_root, "libs", "core.c")), ct));
        engine.Register("top", async (_, ctx, ct) =>
        {
            var a = await ctx.GetAsync<string>(new NodeKey("file", Path.Combine(_root, "apps", "main.c")), ct);
            var m = await ctx.GetAsync<string>(new NodeKey("mid", "m"), ct);
            return $"{a}+{m}";
        });
        engine.SetInput(new NodeKey("file", Path.Combine(_root, "apps", "main.c")), "a1");
        engine.SetInput(new NodeKey("file", realLibFile), "l1");
        await engine.GetAsync<string>(new NodeKey("top", "t"), token);

        var state = new FocusState(_root);
        Assert.False(state.IsFocused);
        Assert.Equal(FocusBuildActionKind.Proceed, state.PrepareBuild(WorkingSet.Parse(["apps"]), engine).Kind);

        // Unfocused event passes through.
        Assert.Equal(["apps/main.c"], state.RecordExternalEvents(["apps/main.c", "   "]));

        // Failed build does not prune.
        Assert.Null(state.OnBuildFinished(succeeded: false, WorkingSet.Parse(["apps"]), engine));
        Assert.False(state.IsFocused);

        // Succeeded build applies focus.
        var ws = WorkingSet.Parse(["apps"]);
        var plan = state.OnBuildFinished(succeeded: true, ws, engine);
        Assert.NotNull(plan);
        Assert.True(state.IsFocused);

        // In-set event vs unrelated ignored event vs symlink resolving to pruned libs/core.c.
        var inSet = state.RecordExternalEvents(["apps/main.c", "unrelated/other.c", linkToLib]);
        Assert.Equal(["apps/main.c", "apps/linked_core.c"], inSet);
        Assert.Contains("libs/core.c", state.PendingViolations);

        // Strict mode fails immediately without clearing focus.
        var strictWs = WorkingSet.Parse(["apps"], strict: true);
        var strictDecision = state.PrepareBuild(strictWs, engine);
        Assert.Equal(FocusBuildActionKind.StrictError, strictDecision.Kind);
        Assert.Contains("libs/core.c", strictDecision.Message, StringComparison.Ordinal);
        Assert.True(state.IsFocused);

        // Non-strict mode triggers refocus and clears focus.
        var refocusDecision = state.PrepareBuild(ws, engine);
        Assert.Equal(FocusBuildActionKind.Refocus, refocusDecision.Kind);
        Assert.False(refocusDecision.FromExpansion);
        Assert.False(state.IsFocused);

        // Re-focus, then test directory rename (via symlinked dir) & watcher overflow.
        engine.SetInput(new NodeKey("file", realLibFile), "l2");
        await engine.GetAsync<string>(new NodeKey("top", "t"), token);
        state.OnBuildFinished(succeeded: true, ws, engine);
        state.RecordExternalEvents([], watcherOverflow: true, renamedDirectories: [linkToLibDir]);
        Assert.Contains("libs", state.PendingViolations);
        var overflowDecision = state.PrepareBuild(ws, engine);
        Assert.Equal(FocusBuildActionKind.Refocus, overflowDecision.Kind);

        // Re-focus, then test watcher overflow alone (no path list).
        engine.SetInput(new NodeKey("file", realLibFile), "l3");
        await engine.GetAsync<string>(new NodeKey("top", "t"), token);
        state.OnBuildFinished(succeeded: true, ws, engine);
        state.RecordExternalEvents([], watcherOverflow: true);
        var overflowOnly = state.PrepareBuild(ws, engine);
        Assert.Equal(FocusBuildActionKind.Refocus, overflowOnly.Kind);
        Assert.Contains("watcher overflow", overflowOnly.Message, StringComparison.Ordinal);

        // Re-focus, then test subset narrowing (Proceed) and expansion (Refocus even in strict mode).
        engine.SetInput(new NodeKey("file", realLibFile), "l4");
        await engine.GetAsync<string>(new NodeKey("top", "t"), token);
        state.OnBuildFinished(succeeded: true, ws, engine);
        Assert.Equal(FocusBuildActionKind.Proceed, state.PrepareBuild(WorkingSet.Parse(["apps/sub"]), engine).Kind);
        var expanded = state.PrepareBuild(WorkingSet.Parse(["apps", "libs"], strict: true), engine);
        Assert.Equal(FocusBuildActionKind.Refocus, expanded.Kind);
        Assert.True(expanded.FromExpansion);

        // Disabling working set resets focus cleanly.
        engine.SetInput(new NodeKey("file", realLibFile), "l5");
        await engine.GetAsync<string>(new NodeKey("top", "t"), token);
        state.OnBuildFinished(succeeded: true, ws, engine);
        Assert.Equal(FocusBuildActionKind.Proceed, state.PrepareBuild(WorkingSet.Empty, engine).Kind);
        Assert.False(state.IsFocused);
        Assert.Null(state.OnBuildFinished(succeeded: true, WorkingSet.Empty, engine));
    }

    [Fact]
    public void PropertyFocusedEvaluationMatchesFromScratchAcrossRandomEdits()
    {
        var token = TestContext.Current.CancellationToken;
        var gen = Gen.Select(
            Gen.Int[0, 5].Array[4],
            Gen.Select(Gen.Int[0, 3], Gen.Int[0, 5], Gen.Bool).Array[1, 6]);

        gen.Sample((initial, edits) =>
        {
            var frontierRuns = 0;
            var engine = BuildEngine(() => frontierRuns++);
            var values = (int[])initial.Clone();
            string[] paths = ["apps/a.c", "apps/b.c", "libs/c.c", "other/d.c"];
            for (var i = 0; i < 3; i++)
            {
                engine.SetInput(new NodeKey("file", paths[i]), values[i].ToString(CultureInfo.InvariantCulture));
            }

            var rootKey = new NodeKey("root", "all");
            Assert.Equal(EvalScratch(values), engine.GetAsync<int>(rootKey, token).AsTask().GetAwaiter().GetResult());

            var state = new FocusState(_root);
            var ws = WorkingSet.Parse(["apps"]);
            state.OnBuildFinished(succeeded: true, ws, engine);

            foreach (var (index, newValue, strict) in edits)
            {
                var path = paths[index];
                var activeWs = WorkingSet.Parse(["apps"], strict: strict);
                var inSet = state.RecordExternalEvents([path]);
                var decision = state.PrepareBuild(activeWs, engine);

                if (index == 2 && strict)
                {
                    // libs/c.c is in VerificationSet: strict mode must report StrictError.
                    Assert.Equal(FocusBuildActionKind.StrictError, decision.Kind);
                    // Clear via non-strict refocus to keep testing remaining edits.
                    Assert.Equal(FocusBuildActionKind.Refocus, state.PrepareBuild(ws, engine).Kind);
                }
                else if (index == 2)
                {
                    Assert.Equal(FocusBuildActionKind.Refocus, decision.Kind);
                }
                else
                {
                    Assert.Equal(FocusBuildActionKind.Proceed, decision.Kind);
                }

                values[index] = newValue;
                if (inSet.Count > 0 || decision.Kind != FocusBuildActionKind.Proceed)
                {
                    engine.SetInput(new NodeKey("file", path), newValue.ToString(CultureInfo.InvariantCulture));
                }

                var frontierBefore = frontierRuns;
                var actual = engine.GetAsync<int>(rootKey, token).AsTask().GetAwaiter().GetResult();
                Assert.Equal(EvalScratch(values), actual);

                // In-set edits (apps/a.c or apps/b.c) must never re-run the frontier node.
                if (index <= 1)
                {
                    Assert.Equal(frontierBefore, frontierRuns);
                }

                if (!state.IsFocused)
                {
                    state.OnBuildFinished(succeeded: true, ws, engine);
                }
            }
        }, iter: 80);

        static GraphEngine BuildEngine(Action onLibRun)
        {
            var engine = new GraphEngine();
            engine.Register("lib", async (_, ctx, ct) =>
            {
                onLibRun();
                var c = int.Parse(await ctx.GetAsync<string>(new NodeKey("file", "libs/c.c"), ct), CultureInfo.InvariantCulture);
                return (c * 3) + 1;
            });
            engine.Register("root", async (_, ctx, ct) =>
            {
                var a = int.Parse(await ctx.GetAsync<string>(new NodeKey("file", "apps/a.c"), ct), CultureInfo.InvariantCulture);
                var b = int.Parse(await ctx.GetAsync<string>(new NodeKey("file", "apps/b.c"), ct), CultureInfo.InvariantCulture);
                var lib = await ctx.GetAsync<int>(new NodeKey("lib", "core"), ct);
                return (a * 10) + b + lib;
            });
            return engine;
        }

        static int EvalScratch(int[] v) => (v[0] * 10) + v[1] + ((v[2] * 3) + 1);
    }
}

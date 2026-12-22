// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Canonique.Tazel.CadreCeleste;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Label;
using Canonique.Tazel.Project;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>Incremental build planning in Cadre Celeste (#146).</summary>
public sealed class CadreCelestePlanningTests
{
    private const string LibBuildFile = """
        using Canonique.Tazel.Dsl.Build.Prelude;

        CC.StaticLibrary("math", new() {
            Sources = ["math.c"],
            Headers = ["math.h"],
            IncludeDirectories = ["."],
            Visibility = Visibility.Public,
        });
        """;

    private const string AppBuildFile = """
        using Canonique.Tazel.Dsl.Build.Prelude;

        CC.Executable("greeter", new() {
            Sources = ["main.c"],
            Depends = ["//lib:math"],
        });
        """;

    private static TemporaryModule CreateTwoPackageModule()
    {
        var module = new TemporaryModule();
        module.Write("MODULE.csx", TemporaryModule.ModuleFile);
        module.Write("lib/BUILD.csx", LibBuildFile);
        module.Write("lib/math.h", "int add(int a, int b);\n");
        module.Write("lib/math.c", "#include \"math.h\"\nint add(int a, int b) { return a + b; }\n");
        module.Write("app/BUILD.csx", AppBuildFile);
        module.Write("app/main.c", "#include \"math.h\"\nint main(void) { return add(1, 2); }\n");
        return module;
    }

    private static (Planner Planner, ProjectTarget Lib, ProjectTarget App) CreatePlanner(Workspace workspace, BuildOptions? options = null)
    {
        var opts = options ?? new BuildOptions { Mode = BuildMode.Debug, Platform = Host.Platform };
        var chooser = new ToolchainChooser(workspace, opts.Platform);
        var planner = new Planner(workspace, opts, chooser);
        var lib = workspace.Targets.Values.Single(target => target.Label.ToString() == "//lib:math");
        var app = workspace.Targets.Values.Single(target => target.Label.ToString() == "//app:greeter");
        return (planner, lib, app);
    }

    [Fact]
    public async Task PlanningThroughActionGraphRecordsPlanNodesAndDependencies()
    {
        var token = TestContext.Current.CancellationToken;
        using var module = CreateTwoPackageModule();
        var workspace = await module.LoadAsync();
        var (planner, lib, app) = CreatePlanner(workspace);
        var state = Path.Combine(module.Root, ".tazel");
        var graph = ActionGraph.Open(state, new Digests());

        var planned = await graph.PlanAsync(planner, [app], token);
        var (target, products) = Assert.Single(planned);
        Assert.Equal(app, target);
        Assert.NotNull(products.Main);
        Assert.NotEmpty(planner.AllUsedCCToolchains);

        var snapshot = graph.Engine.Snapshot();
        var appPlanKey = ActionGraph.PlanNodeOf(planner.Layout, app.Label);
        var libPlanKey = ActionGraph.PlanNodeOf(planner.Layout, lib.Label);
        var appNode = Assert.Single(snapshot.Nodes, node => node.Key == appPlanKey);
        var libNode = Assert.Single(snapshot.Nodes, node => node.Key == libPlanKey);

        Assert.Contains(libPlanKey, appNode.Dependencies);
        Assert.Contains(appNode.Dependencies, dep => dep.Kind == "planinput");
        Assert.Contains(appNode.Dependencies, dep => dep.Kind == "file" && dep.Name.EndsWith("BUILD.csx", StringComparison.Ordinal));
        Assert.Contains(libNode.Dependencies, dep => dep.Kind == "file" && dep.Name.EndsWith("MODULE.csx", StringComparison.Ordinal));
        Assert.Equal(2, snapshot.RedEvaluations);
    }

    [Fact]
    public async Task UnchangedBuildReusesCachedPlanWithGreenHits()
    {
        var token = TestContext.Current.CancellationToken;
        using var module = CreateTwoPackageModule();
        var workspace = await module.LoadAsync();
        var state = Path.Combine(module.Root, ".tazel");
        var graph = ActionGraph.Open(state, new Digests());

        var (firstPlanner, _, app1) = CreatePlanner(workspace);
        var first = await graph.PlanAsync(firstPlanner, [app1], token);
        var redAfterFirst = graph.Engine.Snapshot().RedEvaluations;
        var greenAfterFirst = graph.Engine.Snapshot().GreenHits;

        graph.Engine.MarkAllInputsUnknown();
        var (secondPlanner, _, app2) = CreatePlanner(workspace);
        var second = await graph.PlanAsync(secondPlanner, [app2], token);

        var snapshot = graph.Engine.Snapshot();
        Assert.Equal(redAfterFirst, snapshot.RedEvaluations);
        Assert.Equal(greenAfterFirst + 2, snapshot.GreenHits);
        Assert.Same(first[0].Products, second[0].Products);
        Assert.NotEmpty(secondPlanner.AllUsedCCToolchains);
    }

    [Fact]
    public async Task CommentOnlyEditInDependencyBuildFilePrunesDownstreamReplanning()
    {
        var token = TestContext.Current.CancellationToken;
        using var module = CreateTwoPackageModule();
        var state = Path.Combine(module.Root, ".tazel");
        var graph = ActionGraph.Open(state, new Digests());

        var workspace1 = await module.LoadAsync();
        var (planner1, lib1, app1) = CreatePlanner(workspace1);
        var first = await graph.PlanAsync(planner1, [app1], token);
        var libKey = ActionGraph.PlanNodeOf(planner1.Layout, lib1.Label);
        var appKey = ActionGraph.PlanNodeOf(planner1.Layout, app1.Label);
        var before = graph.Engine.Snapshot();
        var libChangedBefore = before.Nodes.Single(node => node.Key == libKey).ChangedAt;

        // Comment-only edit to lib/BUILD.csx: lib re-plans and prunes, app stays green.
        module.Write("lib/BUILD.csx", LibBuildFile + "\n// comment-only edit\n");
        graph.Engine.MarkAllInputsUnknown();
        var workspace2 = await module.LoadAsync();
        var (planner2, _, app2) = CreatePlanner(workspace2);
        var second = await graph.PlanAsync(planner2, [app2], token);

        var after = graph.Engine.Snapshot();
        var libNodeAfter = after.Nodes.Single(node => node.Key == libKey);
        var appNodeAfter = after.Nodes.Single(node => node.Key == appKey);

        Assert.Equal(libChangedBefore, libNodeAfter.ChangedAt);
        Assert.Equal(before.RedEvaluations + 1, after.RedEvaluations);
        Assert.Equal(before.PrunedEvaluations + 1, after.PrunedEvaluations);
        Assert.Equal(before.GreenHits + 1, after.GreenHits);
        Assert.Equal(after.Revision, appNodeAfter.VerifiedAt);
        Assert.Same(first[0].Products, second[0].Products);
    }

    [Fact]
    public async Task SemanticOptionChangeInvalidatesPlanAndUpdatesContentHash()
    {
        var token = TestContext.Current.CancellationToken;
        using var module = CreateTwoPackageModule();
        var workspace = await module.LoadAsync();
        var state = Path.Combine(module.Root, ".tazel");
        var graph = ActionGraph.Open(state, new Digests());

        var (planner1, _, app1) = CreatePlanner(workspace, new BuildOptions { Mode = BuildMode.Debug, Platform = Host.Platform });
        var first = await graph.PlanAsync(planner1, [app1], token);

        var (planner2, _, app2) = CreatePlanner(workspace, new BuildOptions
        {
            Mode = BuildMode.Debug,
            Platform = Host.Platform,
            CompilerOptions = ["-DEXTRA_FLAG=1"],
        });
        var second = await graph.PlanAsync(planner2, [app2], token);

        Assert.NotEqual(first[0].Products.ContentHash, second[0].Products.ContentHash);
        Assert.NotSame(first[0].Products, second[0].Products);
    }

    [Fact]
    public async Task PlanNodesPersistAcrossSaveAndPruneWhenUnused()
    {
        var token = TestContext.Current.CancellationToken;
        using var module = CreateTwoPackageModule();
        var workspace = await module.LoadAsync();
        var (planner, lib, app) = CreatePlanner(workspace);
        var state = Path.Combine(module.Root, ".tazel");
        var start = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

        var first = ActionGraph.Open(state, new Digests(), now: start);
        await first.PlanAsync(planner, [app], token);
        first.Save(start);

        var loaded = CadreCelesteStore.Load(Path.Combine(state, ActionGraph.RelativePath));
        var appPlanKey = ActionGraph.PlanNodeOf(planner.Layout, app.Label);
        var libPlanKey = ActionGraph.PlanNodeOf(planner.Layout, lib.Label);
        Assert.Contains(loaded.Nodes, node => node.Key == appPlanKey);
        Assert.Contains(loaded.Nodes, node => node.Key == libPlanKey);
        Assert.Contains(loaded.Nodes, node => node.Key.Kind == PlanGraph.PlanInputKind);

        // Thirty-one days later, only lib is planned: app's plan node and its planinput are pruned.
        var later = ActionGraph.Open(state, new Digests(), now: start.AddDays(31));
        var (laterPlanner, laterLib, _) = CreatePlanner(workspace);
        await later.PlanAsync(laterPlanner, [laterLib], token);
        later.Save(start.AddDays(31));

        var pruned = CadreCelesteStore.Load(Path.Combine(state, ActionGraph.RelativePath));
        Assert.Contains(pruned.Nodes, node => node.Key == libPlanKey);
        Assert.DoesNotContain(pruned.Nodes, node => node.Key == appPlanKey);
    }

    [Fact]
    public void ContentHashFromValueUsesIContentHashableAndHashesTargetProductsDeterministically()
    {
        var dep = new BuildAction
        {
            Kind = Driver.ActionKind.Compile,
            Description = "Compile",
            Command = ["cc", "-c", "a.c"],
            Directory = "/tmp",
            Inputs = ["a.c"],
            Outputs = ["a.o"],
            Depfile = "a.d",
            Identity = "a.o",
            LogFile = "a.log",
        };
        var main = new BuildAction
        {
            Kind = Driver.ActionKind.Link,
            Description = "Link",
            Command = ["cc", "a.o", "-o", "app"],
            Directory = "/tmp",
            Inputs = ["a.o"],
            Outputs = ["app"],
        };
        main.Prerequisites.Add(dep);
        main.Prerequisites.Add(dep);

        var productsA = new TargetProducts
        {
            Main = main,
            Library = "liba.a",
            IsShared = true,
            AlwaysLink = true,
            Executable = "app",
        };
        productsA.SharedLibraryDirectories.Add("out/lib");
        productsA.PublicIncludes.Add("include");
        productsA.PublicDefines.Add("FOO=1");
        productsA.PublicHeaders.Add("include/a.h");
        productsA.HeaderActions.Add(dep);
        productsA.LinkTail.Add("-lm");

        var productsB = new TargetProducts
        {
            Main = main,
            Library = "liba.a",
            IsShared = true,
            AlwaysLink = true,
            Executable = "app",
        };
        productsB.SharedLibraryDirectories.Add("out/lib");
        productsB.PublicIncludes.Add("include");
        productsB.PublicDefines.Add("FOO=1");
        productsB.PublicHeaders.Add("include/a.h");
        productsB.HeaderActions.Add(dep);
        productsB.LinkTail.Add("-lm");

        Assert.Equal(productsA.ContentHash, ContentHash.FromValue(productsA));
        Assert.Equal(productsA.ContentHash, productsB.ContentHash);

        productsB.PublicDefines.Add("BAR=2");
        Assert.NotEqual(productsA.ContentHash, productsB.ContentHash);
    }
}

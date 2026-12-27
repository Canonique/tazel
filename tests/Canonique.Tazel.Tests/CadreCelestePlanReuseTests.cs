// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Project;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>When a plan kept in Cadre Celeste may be taken again, and that what is taken is whole (#146).</summary>
public sealed class CadreCelestePlanReuseTests
{
    private const string BaseBuildFile = """
        using Canonique.Tazel.Dsl.Build.Prelude;
        CC.StaticLibrary("base", new() { Sources = ["base.c"], Visibility = Visibility.Public });
        """;

    private const string AppBuildFile = """
        using Canonique.Tazel.Dsl.Build.Prelude;
        CC.Executable("app", new() { Sources = ["app.c"], CompilerOptions = ["-DAPP=1"], Depends = ["//middle:middle"] });
        """;

    [Fact]
    public async Task MatrixSlicesDoNotShareAPlanWhoseSettingsDependOnTheMode()
    {
        // Each slice runs BUILD.csx with its own mode, so one label in one configuration can have other settings: the
        // //:tool the debug slice asks for in release, and the release slice's own.
        var token = TestContext.Current.CancellationToken;
        using var module = CreateModule("""
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.Executable("tool", new() {
                Sources = ["tool.c"],
                CompilerOptions = [Build.Mode == BuildMode.Debug ? "-DLOADED_AS_DEBUG" : "-DLOADED_AS_RELEASE"],
            });
            CC.Executable("app", new() { Sources = ["app.c"], Depends = [Exec("//:tool", BuildMode.Release)] });
            """, "tool.c", "app.c");
        var graph = OpenGraph(module);

        var debug = await LoadAsync(module, BuildMode.Debug);
        await graph.PlanAsync(PlannerOf(debug, BuildMode.Debug), [TargetOf(debug, "//:app")], token);

        var release = await LoadAsync(module, BuildMode.Release);
        var planned = await graph.PlanAsync(PlannerOf(release, BuildMode.Release), [TargetOf(release, "//:tool")], token);

        var commands = ActionsOf(planned[0].Products.Main!).Select(action => action.Command).ToList();
        Assert.Contains(commands, command => command.Contains("-DLOADED_AS_RELEASE"));
        Assert.DoesNotContain(commands, command => command.Contains("-DLOADED_AS_DEBUG"));
    }

    [Theory]
    [InlineData("src/two.c", false)]
    [InlineData("include/two.h", false)]
    [InlineData("two.zig", true)]
    public async Task AFileAGlobNowMatchesIsPlanned(string added, bool zig)
    {
        var token = TestContext.Current.CancellationToken;
        using var module = CreateModule(zig
            ? """
              using Canonique.Tazel.Dsl.Build.Prelude;
              Zig.StaticLibrary("lib", new() { RootSourceFile = "one.zig" });
              """
            : """
              using Canonique.Tazel.Dsl.Build.Prelude;
              CC.StaticLibrary("lib", new() { Sources = new Glob("src/*.c"), Headers = new Glob("include/*.h") });
              """, "src/one.c", "include/one.h", "one.zig");
        RegisterZig(module);
        var graph = OpenGraph(module);
        await PlanAsync(module, graph, token, "//:lib");

        module.Write(added, "\n");
        graph.Engine.MarkAllInputsUnknown();
        var (_, planned) = await PlanAsync(module, graph, token, "//:lib");

        Assert.Contains(ActionsOf(planned[0].Products.Main!), action => action.Inputs.Contains(added));
    }

    [Fact]
    public async Task AGreenRootRestoresTheToolchainsOfItsTransitionedDependencies()
    {
        // The Zig library chooses no C-family toolchain itself; the program it asks for in release does.
        var token = TestContext.Current.CancellationToken;
        using var module = CreateModule("""
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.Executable("tool", new() { Sources = ["tool.c"] });
            Zig.StaticLibrary("gen", new() { RootSourceFile = "gen.zig", Depends = [Exec("//:tool", BuildMode.Release)] });
            """, "tool.c", "gen.zig");
        RegisterZig(module);
        var graph = OpenGraph(module);
        var workspace = await module.LoadAsync();
        var first = PlannerOf(workspace, BuildMode.Debug);
        await graph.PlanAsync(first, [TargetOf(workspace, "//:gen")], token);
        Assert.NotEmpty(first.AllUsedCCToolchains);

        var red = graph.Engine.Snapshot().RedEvaluations;
        var second = PlannerOf(workspace, BuildMode.Debug);
        await graph.PlanAsync(second, [TargetOf(workspace, "//:gen")], token);

        Assert.Equal(red, graph.Engine.Snapshot().RedEvaluations);
        Assert.NotEmpty(second.AllUsedCCToolchains);
    }

    [Fact]
    public async Task ReplanningADependentKeepsOneActionForEachOutput()
    {
        // base <- middle <- app: only app changes, so its link must take the actions the green libraries already have.
        var token = TestContext.Current.CancellationToken;
        using var module = CreateChain();
        var graph = OpenGraph(module);
        await PlanAsync(module, graph, token, "//app:app");

        module.Write("app/BUILD.csx", AppBuildFile.Replace("-DAPP=1", "-DAPP=2", StringComparison.Ordinal));
        graph.Engine.MarkAllInputsUnknown();
        var (planner, planned) = await PlanAsync(module, graph, token, "//app:app", "//middle:middle", "//base:base");

        Assert.Empty(OutputChecks.Problems(planned.Select(entry => entry.Products.Main!), planner.Layout));
    }

    [Fact]
    public async Task AReplanThatChangesNothingKeepsOneActionForEachOutput()
    {
        // base is planned again to the same products, and what is above it stays green: all must name the same actions.
        var token = TestContext.Current.CancellationToken;
        using var module = CreateChain();
        var graph = OpenGraph(module);
        await PlanAsync(module, graph, token, "//app:app");

        module.Write("base/BUILD.csx", BaseBuildFile + "\n// comment-only edit\n");
        graph.Engine.MarkAllInputsUnknown();
        var (planner, planned) = await PlanAsync(module, graph, token, "//app:app", "//middle:middle", "//base:base");

        Assert.Empty(OutputChecks.Problems(planned.Select(entry => entry.Products.Main!), planner.Layout));
    }

    [Fact]
    public async Task APlanThatFailedIsMadeAgain()
    {
        var token = TestContext.Current.CancellationToken;
        using var module = CreateModule("""
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.StaticLibrary("lib", new() { Sources = ["one.c"], IncludeDirectories = ["generated"] });
            """, "one.c");
        var graph = OpenGraph(module);
        var error = await Assert.ThrowsAsync<ProjectException>(() => PlanAsync(module, graph, token, "//:lib"));
        Assert.Contains("'generated' does not exist", error.Message, StringComparison.Ordinal);

        Directory.CreateDirectory(Path.Combine(module.Root, "generated"));
        var (_, planned) = await PlanAsync(module, graph, token, "//:lib");
        Assert.NotNull(planned[0].Products.Main);

        // Nor is a good plan kept when the directory it needs is gone.
        Directory.Delete(Path.Combine(module.Root, "generated"));
        await Assert.ThrowsAsync<ProjectException>(() => PlanAsync(module, graph, token, "//:lib"));
    }

    [Fact]
    public void ThePlanDigestOfAnActionTakesInAllThatItReads()
    {
        var source = Top();
        Assert.Equal(source.PlanDigest, Top().PlanDigest);
        Assert.Equal(ActionStore.IdOf("//:t", ActionKind.Link, "top"), source.Id);

        // Two levels down, reached over two ways, and nowhere named by the action itself.
        Assert.NotEqual(source.PlanDigest, Top(command: "cc -O2").PlanDigest);
        Assert.NotEqual(source.PlanDigest, Top(input: "b.c").PlanDigest);
        Assert.NotEqual(source.PlanDigest, Top(swapped: true).PlanDigest);

        // The code of a step has no content to compare, so the same step planned again is another one.
        Assert.NotEqual(Top(step: true).PlanDigest, Top(step: true).PlanDigest);

        static BuildAction Top(string command = "cc", string input = "a.c", bool swapped = false, bool step = false)
        {
            var kept = new object();
            var bottom = Make(ActionKind.Compile, "bottom", [input], command,
                step ? _ => throw new InvalidOperationException(kept.ToString()) : null);
            var (left, right) = (Make(ActionKind.Archive, "left", ["bottom"], "ar"), Make(ActionKind.Archive, "right", ["bottom"], "ar"));
            left.Prerequisites.Add(bottom);
            right.Prerequisites.Add(bottom);
            var top = Make(ActionKind.Link, "top", ["left", "right"], "ld");
            top.Prerequisites.AddRange(swapped ? [right, left] : [left, right]);
            return top;
        }

        static BuildAction Make(ActionKind kind, string output, string[] inputs, string command,
            Func<CancellationToken, Task<ProcessResult>>? work = null) => new()
        {
            Kind = kind,
            Target = "//:t",
            Description = output,
            Command = [command],
            Directory = Path.GetTempPath(),
            Inputs = inputs,
            Outputs = [output],
            Work = work,
        };
    }

    [Fact]
    public void InputsAreWrittenByContentAndTheUnknownByIdentity()
    {
        static string Written(object? value)
        {
            var text = new StringBuilder();
            PlanInputs.Append(text, value);
            return text.ToString();
        }

        static CCExecutableSettings Settings(string define) => new()
        {
            Sources = ["a.c"],
            PreprocessorDefinitions = [define],
            TargetConstraints = [Os.Linux, Cpu.Amd64],
            EnvironmentVariables = new Dictionary<string, string>(StringComparer.Ordinal) { ["B"] = "2", ["A"] = "1" },
        };

        Assert.Equal(Written(Settings("X=1")), Written(Settings("X=1")));
        Assert.NotEqual(Written(Settings("X=1")), Written(Settings("X=2")));
        Assert.NotEqual(Written(new[] { "ab", "c" }), Written(new[] { "a", "bc" }));
        Assert.NotEqual(Written(null), Written(""));
        Assert.Equal(
            Written(new Dictionary<string, int> { ["a"] = 1, ["b"] = 2 }),
            Written(new Dictionary<string, int> { ["b"] = 2, ["a"] = 1 }));
        // Tazel cannot tell what these are, so only the very same object is the same input.
        var unknown = new object();
        Assert.Equal(Written(unknown), Written(unknown));
        Assert.NotEqual(Written(unknown), Written(new object()));
        Func<int> code = () => 1;
        Func<int> other = () => 1;
        Assert.Equal(Written(code), Written(code));
        Assert.NotEqual(Written(code), Written(other));
    }

    // A zig that is never run, for machines without one.
    private static void RegisterZig(TemporaryModule module)
    {
        module.Write("fake-tools/zig", "");
        module.Write("MODULE.csx", TemporaryModule.ModuleFile + "\ntoolchains = Toolchains.Define(\"//toolchains:zig\");\n");
        module.Write("toolchains/BUILD.csx", $$"""
            using Canonique.Tazel.Dsl.Build.Toolchain.Prelude;
            Zig.Toolchain("zig", new()
            {
                ExecutionPlatform = Platform.{{TemporaryModule.HostPlatformMember}},
                TargetPlatform = Platform.{{TemporaryModule.HostPlatformMember}},
                Tools = new() { Zig = @"{{Path.Combine(module.Root, "fake-tools", "zig")}}" },
            });
            """);
    }

    private static TemporaryModule CreateModule(string buildFile, params string[] files)
    {
        var module = new TemporaryModule();
        module.Write("MODULE.csx", TemporaryModule.ModuleFile);
        module.Write("BUILD.csx", buildFile);
        foreach (var file in files)
        {
            module.Write(file, "\n");
        }

        return module;
    }

    private static TemporaryModule CreateChain()
    {
        var module = new TemporaryModule();
        module.Write("MODULE.csx", TemporaryModule.ModuleFile);
        module.Write("base/BUILD.csx", BaseBuildFile);
        module.Write("base/base.c", "\n");
        module.Write("middle/BUILD.csx", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.StaticLibrary("middle", new() { Sources = ["middle.c"], Depends = ["//base:base"], Visibility = Visibility.Public });
            """);
        module.Write("middle/middle.c", "\n");
        module.Write("app/BUILD.csx", AppBuildFile);
        module.Write("app/app.c", "\n");
        return module;
    }

    private static ActionGraph OpenGraph(TemporaryModule module) =>
        ActionGraph.Open(Path.Combine(module.Root, ".tazel"), new Digests());

    // Loads the module again, as the next command does, and plans the labels with a new planner.
    private static async Task<(Planner Planner, List<(ProjectTarget Target, TargetProducts Products)> Planned)> PlanAsync(
        TemporaryModule module, ActionGraph graph, CancellationToken token, params string[] labels)
    {
        var workspace = await LoadAsync(module, BuildMode.Debug);
        var planner = PlannerOf(workspace, BuildMode.Debug);
        var planned = await graph.PlanAsync(planner, labels.Select(label => TargetOf(workspace, label)).ToList(), token);
        return (planner, planned);
    }

    private static Task<Workspace> LoadAsync(TemporaryModule module, BuildMode mode) =>
        Workspace.LoadAsync(module.Root, new BuildContext(mode, Host.Platform), new Version(0, 8, 0));

    private static Planner PlannerOf(Workspace workspace, BuildMode mode) =>
        new(workspace, new BuildOptions { Mode = mode, Platform = Host.Platform }, new ToolchainChooser(workspace, Host.Platform));

    private static ProjectTarget TargetOf(Workspace workspace, string label) =>
        workspace.Targets.Values.Single(target => target.Label.ToString() == label);

    private static HashSet<BuildAction> ActionsOf(BuildAction goal)
    {
        var found = new HashSet<BuildAction>();
        var waiting = new Stack<BuildAction>([goal]);
        while (waiting.TryPop(out var action))
        {
            if (found.Add(action))
            {
                action.Prerequisites.ForEach(waiting.Push);
            }
        }

        return found;
    }
}

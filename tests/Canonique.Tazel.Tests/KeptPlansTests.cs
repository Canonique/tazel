// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Project;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>Which plans the daemon keeps for the next command, and when it makes one again.</summary>
[Collection("environment")]
public sealed class KeptPlansTests : IDisposable
{
    private const string AppFile = """
        using Canonique.Tazel.Dsl.Build.Prelude;
        CC.Executable("app", new() { Sources = ["app.c"], CompilerOptions = ["-DAPP=1"], Depends = ["//base:base"] });
        """;

    private const string StepFile = """
        using Canonique.Tazel.Dsl.Build.Prelude;
        using Canonique.Tazel.PluginApi.Steps;
        Step.Declare("made", new()
        {
            Outputs = ["made.txt"],
            Run = (step, cancel) => System.Threading.Tasks.Task.CompletedTask,
        });
        """;

    private readonly TemporaryModule _module = new();
    private readonly string? _path = Environment.GetEnvironmentVariable("PATH");

    public KeptPlansTests()
    {
        _module.Write("MODULE.csx", TemporaryModule.ModuleFile);
        _module.Write("base/BUILD.csx", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.StaticLibrary("base", new() { Sources = new Glob("*.c"), Visibility = Visibility.Public });
            """);
        _module.Write("base/base.c", "\n");
        _module.Write("app/BUILD.csx", AppFile);
        _module.Write("app/app.c", "\n");
        WarmGraphs.Turn(on: true);
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        WarmGraphs.Turn(on: false);
        Environment.SetEnvironmentVariable("PATH", _path);
        _module.Dispose();
    }

    [Fact]
    public async Task TheNextCommandTakesTheActionsThatAreThere()
    {
        var first = await CommandAsync("//app:app");
        var second = await CommandAsync("//app:app");

        Assert.Same(first["//app:app"], second["//app:app"]);
    }

    [Fact]
    public async Task WhatChangedIsPlannedAgainAndNamesTheActionsThatStayed()
    {
        var first = await CommandAsync("//app:app", "//base:base");

        _module.Write("app/BUILD.csx", AppFile.Replace("-DAPP=1", "-DAPP=2", StringComparison.Ordinal));
        var second = await CommandAsync("//app:app", "//base:base");

        Assert.NotSame(first["//app:app"], second["//app:app"]);
        Assert.Same(first["//base:base"], second["//base:base"]);
        Assert.Contains(second["//base:base"], second["//app:app"].Prerequisites);
    }

    [Fact]
    public async Task ADependencyThatIsPlannedAgainToTheSameKeepsItsActions()
    {
        var first = await CommandAsync("//app:app", "//base:base");

        // Only a comment: base is planned again, comes out the same, and app is not planned.
        var file = Path.Combine(_module.Root, "base", "BUILD.csx");
        _module.Write("base/BUILD.csx", await File.ReadAllTextAsync(file, Cancel) + "\n// Only a comment.\n");
        var second = await CommandAsync("//app:app", "//base:base");

        Assert.Same(first["//app:app"], second["//app:app"]);
        Assert.Same(first["//base:base"], second["//base:base"]);
        Assert.Contains(second["//base:base"], second["//app:app"].Prerequisites);
    }

    [Fact]
    public async Task AFileAPatternNowMatchesIsPlannedInTheNextCommand()
    {
        var first = await CommandAsync("//app:app", "//base:base");

        _module.Write("base/more.c", "\n");
        var second = await CommandAsync("//app:app", "//base:base");

        Assert.NotSame(first["//base:base"], second["//base:base"]);
        Assert.Contains(second["//base:base"].Prerequisites, action => action.Inputs.Contains("base/more.c"));
        Assert.Contains(second["//base:base"], second["//app:app"].Prerequisites);
    }

    [Fact]
    public async Task ACompilerThatIsNowFoundEarlierOnPathIsTaken()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "a program needs no permission to run there");
        var first = await CommandAsync("//app:app");

        // From the second command to the third PATH is the same text; only what its first directory has changes. A directory of
        // the module that is named like a compiler is none.
        Directory.CreateDirectory(Path.Combine(_module.Root, "clang++"));
        var tools = Path.Combine(_module.Root, "tools");
        Directory.CreateDirectory(tools);
        Environment.SetEnvironmentVariable("PATH", tools + Path.PathSeparator + _path);
        var second = await CommandAsync("//app:app");
        Assert.NotSame(first["//app:app"], second["//app:app"]);

        foreach (var name in new[] { "clang", "clang++", "llvm-ar" })
        {
            var program = Path.Combine(tools, name);
            await File.WriteAllTextAsync(program, "#!/bin/sh\n", Cancel);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(program, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        var third = await CommandAsync("//app:app");
        Assert.Equal(Path.Combine(tools, "clang++"), third["//app:app"].Command[0]);
    }

    [Fact]
    public async Task ThePlansDependOnTheToolsOfRegisteredToolchains()
    {
        var host = TemporaryModule.HostPlatformMember;
        _module.Write("tools/cc", "");
        _module.Write("MODULE.csx", TemporaryModule.ModuleFile + "\ntoolchains = Toolchains.Define(\"//toolchains:cc\", \"//toolchains:zig\");\n");
        _module.Write("toolchains/BUILD.csx", $$"""
            using Canonique.Tazel.Dsl.Build.Toolchain.Prelude;
            var archive = Toolchain.Archive("https://example.invalid/zig.tar.xz", "{{new string('0', 64)}}");
            CC.Toolchain("cc", new()
            {
                ExecutionPlatform = Platform.{{host}},
                TargetPlatform = Platform.{{host}},
                Tools = new() { CCompiler = @"{{Path.Combine(_module.Root, "tools", "cc")}}" },
                Sysroot = "sys",
            });
            Zig.Toolchain("zig", new()
            {
                ExecutionPlatform = Platform.{{host}},
                TargetPlatform = Platform.{{host}},
                Tools = new() { Zig = archive.File("zig") },
                Sysroot = archive.Directory("lib"),
            });
            """);
        var workspace = await LoadAsync();
        var chooser = new ToolchainChooser(workspace, Host.Platform);

        var without = chooser.ToolsFound();
        Directory.CreateDirectory(Path.Combine(_module.Root, "sys"));
        File.Delete(Path.Combine(_module.Root, "tools", "cc"));
        var with = chooser.ToolsFound();

        var compiler = Path.Combine(_module.Root, "tools", "cc");
        Assert.Equal((compiler, null), (without[compiler], with[compiler]));
        Assert.Equal((null, ""), (without["sysroot sys"], with["sysroot sys"]));
        // What is in an archive is named by the SHA-256 of the archive, so it is not looked for, and not fetched here.
        Assert.DoesNotContain(with.Keys, name => name.Contains("example.invalid", StringComparison.Ordinal));
        Assert.Contains("clang", with.Keys);
    }

    [Fact]
    public async Task APlanWithCodeOfTheModuleIsMadeAgain()
    {
        _module.Write("BUILD.csx", StepFile);
        var first = await CommandAsync("//:made", "//app:app");
        var second = await CommandAsync("//:made", "//app:app");

        Assert.True(first["//:made"].HoldsCode);
        Assert.NotSame(first["//:made"], second["//:made"]);
        Assert.Same(first["//app:app"], second["//app:app"]);
    }

    [Theory]
    [InlineData("//app:app")]
    [InlineData("//:made")]
    public async Task TheModulesOfCommandsAreNotKeptWithTheirPlans(string label)
    {
        _module.Write("BUILD.csx", StepFile);
        var modules = new List<WeakReference>();
        for (var command = 0; command < 3; command++)
        {
            modules.Add(await ForgottenAsync(label));
        }

        for (var attempt = 0; attempt < 10 && modules.Exists(module => module.IsAlive); attempt++)
        {
            // Off the stack that the last command ended on. Whether something still holds a module shows only after a
            // collection; ten rounds are the most, and one is what it takes when nothing does.
            await Task.Yield();
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.DoesNotContain(modules, module => module.IsAlive);
    }

    [Fact]
    public async Task APlanNoCommandAskedForGoes()
    {
        var first = await CommandAsync("//app:app", "//base:base");
        for (var command = 0; command < PlanGraph.CommandsKept; command++)
        {
            var later = await CommandAsync("//base:base");
            Assert.Same(first["//base:base"], later["//base:base"]);
        }

        var last = await CommandAsync("//app:app", "//base:base");
        Assert.NotSame(first["//app:app"], last["//app:app"]);
        Assert.Same(first["//base:base"], last["//base:base"]);
    }

    [Fact]
    public async Task OutputsThatCollideAreReportedByEveryCommand()
    {
        _module.Write("twice/base.c", "\n");
        _module.Write("twice/BUILD.csx", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.StaticLibrary("one", new() { Sources = ["base.c"], Visibility = Visibility.Public });
            CC.StaticLibrary("One", new() { Sources = ["base.c"], Visibility = Visibility.Public });
            """);
        for (var command = 0; command < 2; command++)
        {
            var (graph, planner, planned) = await PlanAsync("//twice:one", "//twice:One");
            var goals = planned.Select(entry => entry.Products.Main!).ToList();
            Assert.NotEmpty(graph.OutputProblems(goals, planner.Layout));

            // And one that was in order is looked at again when another goal joins it.
            Assert.Empty(graph.OutputProblems([goals[0]], planner.Layout));
            Assert.Empty(graph.OutputProblems([goals[0]], planner.Layout));
            Assert.NotEmpty(graph.OutputProblems(goals, planner.Layout));

            // In many configurations as well, of which it remembers only some.
            for (var feature = 0; feature <= PlanGraph.CommandsKept; feature++)
            {
                var options = new BuildOptions { Platform = Host.Platform, FeaturesOn = [$"feature{feature}"] };
                Assert.Empty(graph.OutputProblems([goals[0]], new OutputLayout(_module.Root, options)));
            }

            Assert.Empty(graph.OutputProblems([goals[0]], planner.Layout));
            graph.Save();
        }
    }

    // Not inlined, so that nothing of the command is left on the stack of the test.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<WeakReference> ForgottenAsync(string label)
    {
        var (graph, planner, _) = await PlanAsync(label);
        graph.Save();
        return new WeakReference(planner.Workspace);
    }

    private Task<Workspace> LoadAsync() =>
        Workspace.LoadAsync(_module.Root, new BuildContext(BuildMode.Debug, Host.Platform), new Version(0, 8, 0));

    // Loads the module and plans the labels, as one command does, and keeps the graph for the next one.
    private async Task<Dictionary<string, BuildAction>> CommandAsync(params string[] labels)
    {
        var (graph, planner, planned) = await PlanAsync(labels);
        Assert.Empty(OutputChecks.Problems(planned.Select(entry => entry.Products.Main!), planner.Layout));
        graph.Save();
        return planned.ToDictionary(entry => entry.Target.Label.ToString(), entry => entry.Products.Main!, StringComparer.Ordinal);
    }

    private async Task<(ActionGraph Graph, Planner Planner, List<(ProjectTarget Target, TargetProducts Products)> Planned)> PlanAsync(
        params string[] labels)
    {
        var workspace = await LoadAsync();
        var planner = new Planner(workspace, new BuildOptions { Platform = Host.Platform }, new ToolchainChooser(workspace, Host.Platform));
        var graph = ActionGraph.Open(Path.Combine(_module.Root, ".tazel"), new Digests());
        var targets = labels.Select(label => workspace.Targets.Values.Single(target => target.Label.ToString() == label)).ToList();
        return (graph, planner, await graph.PlanAsync(planner, targets, Cancel));
    }
}

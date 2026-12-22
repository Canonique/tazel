// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Build.Toolchain.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Label;
using Canonique.Tazel.Project;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class DriverPlannerAndTestRunnerPass2BranchCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tazel-drv2-cov-{Guid.NewGuid():N}");
    private static readonly Version TestVersion = new(0, 7, 0);

    public DriverPlannerAndTestRunnerPass2BranchCoverageTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // Ignore transient cleanup lock on Windows.
        }
    }

    private void WriteToolchainAndModule(string targetMember)
    {
        var hostMember = TemporaryModule.HostPlatformMember;
        var toolsDir = Path.Combine(_root, "tools");
        Directory.CreateDirectory(toolsDir);
        var cc = Path.Combine(toolsDir, "clang");
        var cpp = Path.Combine(toolsDir, "clang++");
        var ar = Path.Combine(toolsDir, "llvm-ar");
        File.WriteAllText(cc, "");
        File.WriteAllText(cpp, "");
        File.WriteAllText(ar, "");

        File.WriteAllText(Path.Combine(_root, "MODULE.csx"), """
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "demo", Name = "app", Version = "1.0.0" });
            toolchains = Toolchains.Define("//tc:cc", "//tc:objc");
            """);
        Directory.CreateDirectory(Path.Combine(_root, "tc"));
        File.WriteAllText(Path.Combine(_root, "tc", "BUILD.csx"), $$"""
            using Canonique.Tazel.Dsl.Build.Toolchain.Prelude;
            using Canonique.Tazel.Dsl.Common;
            var warnings = CC.Feature("warnings", new()
            {
                Enabled = true,
                FlagSets = [ new() { Actions = [CCAction.CCompile, CCAction.CppCompile, CCAction.ObjectiveCCompile, CCAction.ObjectiveCppCompile, CCAction.Assemble], Flags = ["-Wall"] } ]
            });
            CC.Toolchain("cc", new()
            {
                ExecutionPlatform = Platform.{{hostMember}},
                TargetPlatform = Platform.{{targetMember}},
                Tools = new() { CCompiler = @"{{cc}}", CppCompiler = @"{{cpp}}", Archiver = @"{{ar}}" },
                Features = [warnings],
            });
            ObjectiveC.Toolchain("objc", new()
            {
                ExecutionPlatform = Platform.{{hostMember}},
                TargetPlatform = Platform.{{targetMember}},
                Tools = new() { CCompiler = @"{{cc}}", CppCompiler = @"{{cpp}}", Archiver = @"{{ar}}" },
                Features = [warnings],
            });
            """);
    }

    [Fact]
    public async Task CCPlannerCoversStampObjCModulesAsmHeadersErrorsAndFeatures()
    {
        WriteToolchainAndModule("MacOSArm64");
        File.WriteAllText(Path.Combine(_root, "hdr.h"), "int f(void);\n");
        File.WriteAllText(Path.Combine(_root, "asm.S"), ".text\n");
        File.WriteAllText(Path.Combine(_root, "a.m"), "int a(void) { return 1; }\n");
        File.WriteAllText(Path.Combine(_root, "b.mm"), "int b(void) { return 2; }\n");
        File.WriteAllText(Path.Combine(_root, "module.modulemap"), "module Demo {}\n");
        File.WriteAllText(Path.Combine(_root, "main.c"), "int main(void) { return 0; }\n");
        File.WriteAllText(Path.Combine(_root, "bad.txt"), "not code\n");
        File.WriteAllText(Path.Combine(_root, "BUILD.csx"), """
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.StaticLibrary("always", new() { Sources = ["hdr.h", "asm.S"], AlwaysLink = true });
            CC.SharedLibrary("shr", new() { Sources = ["main.c"] });
            ObjectiveC.StaticLibrary("objc_lib", new()
            {
                Sources = ["a.m", "b.mm"],
                NonAutomaticReferenceCountingSources = ["a.m"],
                EnableClangModules = true,
                ModuleName = "Demo",
                ModuleMap = "module.modulemap",
            });
            CC.Executable("app", new()
            {
                Sources = ["main.c"],
                StampBuildInformation = true,
                Depends = [":always", ":shr", ":objc_lib"],
            });
            CC.StaticLibrary("bad_ext", new() { Sources = ["bad.txt"] });
            CC.StaticLibrary("bad_objc", new() { Sources = ["a.m"] });
            """);

        var platform = Platform.MacOSArm64;
        var ws = await Workspace.LoadAsync(_root, new BuildContext(BuildMode.Debug, platform), TestVersion, _ => { }, []);
        var chooser = new ToolchainChooser(ws, platform);
        var planner = new Planner(ws, new BuildOptions { Platform = platform, Mode = BuildMode.Debug, FeaturesOn = ["warnings"] }, chooser);

        var appProducts = planner.Plan(ws.Targets[Labels.Target("//:app", PackageId.Root)]);
        Assert.NotNull(appProducts.Main);
        planner.CheckCommandLineFeatures([chooser.CC(Family.CC)]);

        // Invalid extension & Objective-C file in CC target
        Assert.Throws<ProjectException>(() => planner.Plan(ws.Targets[Labels.Target("//:bad_ext", PackageId.Root)]));
        Assert.Throws<ProjectException>(() => planner.Plan(ws.Targets[Labels.Target("//:bad_objc", PackageId.Root)]));

        // CheckCommandLineFeatures: near suggestion and unknown
        var nearPlanner = new Planner(ws, new BuildOptions { Platform = platform, Mode = BuildMode.Debug, FeaturesOn = ["warning"] }, chooser);
        Assert.Contains("did you mean 'warnings'?", Assert.Throws<ProjectException>(() => nearPlanner.CheckCommandLineFeatures([chooser.CC(Family.CC)])).Message, StringComparison.Ordinal);

        var farPlanner = new Planner(ws, new BuildOptions { Platform = platform, Mode = BuildMode.Debug, FeaturesOff = ["zzzz-feat"] }, chooser);
        Assert.Contains("no toolchain of this build", Assert.Throws<ProjectException>(() => farPlanner.CheckCommandLineFeatures([chooser.CC(Family.CC)])).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TestRunnerAndToolchainArchivesCoverPureHelperBranches()
    {
        Assert.Equal(TimeSpan.FromMinutes(1), TestRunner.TimeoutOf(TestSize.Small));
        Assert.Equal(TimeSpan.FromMinutes(5), TestRunner.TimeoutOf(TestSize.Medium));
        Assert.Equal(TimeSpan.FromMinutes(15), TestRunner.TimeoutOf(TestSize.Large));
        Assert.Equal(TimeSpan.FromMinutes(60), TestRunner.TimeoutOf(TestSize.Enormous));

        Assert.True(TestRunner.CanRunOnHost(Host.Platform));
        var other = Host.Platform == Platform.LinuxAmd64 ? Platform.MacOSArm64 : Platform.LinuxAmd64;
        Assert.False(TestRunner.CanRunOnHost(other));

        var layout = new OutputLayout(_root, new BuildOptions { Platform = Host.Platform, Mode = BuildMode.Debug });
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        Runfiles.AddLibraryPath(env, new TargetProducts(), layout);
        var withShared = new TargetProducts();
        withShared.SharedLibraryDirectories.Add("out/lib");
        Runfiles.AddLibraryPath(env, withShared, layout);

        Assert.Throws<ProjectException>(() => ToolchainArchives.Resolve("not-an-archive-ref", "test"));
    }
}

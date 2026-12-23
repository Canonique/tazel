// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Module.Prelude;
using Canonique.Tazel.Output;
using Canonique.Tazel.Project;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class MatrixAndTransitionsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tazel-matrix-" + Guid.NewGuid().ToString("N"));

    public MatrixAndTransitionsTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void TargetReferenceFactoriesPreserveTransitions()
    {
        TargetReference plain = "//:lib";
        Assert.Equal(DependencyTransitionKind.None, plain.Transition.Kind);
        Assert.Equal("//:lib", plain.ToString());

        var exec = TargetReference.Exec("//tools:gen", BuildMode.Release);
        Assert.Equal(DependencyTransitionKind.Exec, exec.Transition.Kind);
        Assert.Equal(BuildMode.Release, exec.Transition.Mode);
        Assert.Contains("exec:release", exec.ToString(), StringComparison.Ordinal);

        var onBoard = TargetReference.OnPlatform("//fw:img", "board");
        Assert.Equal(DependencyTransitionKind.OnPlatform, onBoard.Transition.Kind);
        Assert.Equal("board", onBoard.Transition.Platform);
        Assert.Contains("platform:board", onBoard.ToString(), StringComparison.Ordinal);

        var onBuiltIn = TargetReference.OnPlatform("//fw:img", Platform.LinuxAarch64);
        Assert.Equal("linux-aarch64", onBuiltIn.Transition.Platform);

        Assert.Throws<DslException>(() => TargetReference.OnPlatform("//fw:img", "   "));
    }

    [Fact]
    public void ReleaseDefineValidatesPlatformsAndTargets()
    {
        var release = Release.Define(new()
        {
            Platforms = ["linux-amd64", "windows-x64"],
            Targets = ["//app"],
            Modes = [BuildMode.Release],
        });
        Assert.Equal(["linux-amd64", "windows-x64"], release.Settings.Platforms);
        Assert.Equal(["//app"], release.Settings.Targets);
        Assert.Equal([BuildMode.Release], release.Settings.Modes);

        Assert.Throws<DslException>(() => Release.Define(new() { Platforms = [""], Targets = ["//app"] }));
        Assert.Throws<DslException>(() => Release.Define(new() { Platforms = ["linux-amd64"], Targets = [" "] }));
    }

    [Fact]
    public void CommandLineParsesPlatformAndModeListsAndRejectsInvalidOnes()
    {
        var build = Assert.IsType<BuildCommand>(CommandLine.Parse(
            ["build", "//:app", "--platform=linux-amd64,windows-x64,macos-arm64", "--mode=debug,release,debug"]));
        Assert.Equal(3, build.Flags.Platforms.Count);
        Assert.Equal(Platform.LinuxAmd64, build.Flags.Platforms[0].BuiltIn);
        Assert.Equal(Platform.WindowsX64, build.Flags.Platforms[1].BuiltIn);
        Assert.Equal(Platform.MacOSArm64, build.Flags.Platforms[2].BuiltIn);
        Assert.Equal([BuildMode.Debug, BuildMode.Release], build.Flags.Modes);

        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", "//:app", "--platform=linux-amd64,"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", "//:app", "--mode=debug,fast"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["run", "//:app", "--platform=linux-amd64,windows-x64"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["run", "//:app", "--mode=debug,release"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["toolchain", "which", "--platform=linux-amd64,windows-x64"]));
    }

    [Fact]
    public async Task ExecAndOnPlatformTransitionsPlanInDistinctConfigurationsInsideOneGraph()
    {
        var targetPlatform = Host.Platform == Platform.LinuxAmd64 ? Platform.LinuxAarch64 : Platform.LinuxAmd64;
        var hostExpr = $"Platform.{TemporaryModule.HostPlatformMember}";
        var targetExpr = targetPlatform == Platform.LinuxAarch64 ? "Platform.LinuxAarch64" : "Platform.LinuxAmd64";
        Write("fake-tools/cc", "");
        Write("fake-tools/c++", "");
        Write("fake-tools/ar", "");
        var ccPath = Path.Combine(_root, "fake-tools", "cc");
        var cppPath = Path.Combine(_root, "fake-tools", "c++");
        var arPath = Path.Combine(_root, "fake-tools", "ar");
        Write("MODULE.csx", """
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "com.example", Name = "transitions", Version = "0.1.0" });
            platforms = Platforms.Define(("board", "//platforms:board"));
            toolchains = Toolchains.Define("//toolchains:cross_target", "//platforms:cross_board");
            release = Release.Define(new() { Platforms = ["linux-amd64", "board"], Targets = ["//:app"] });
            """);
        Write("platforms/BUILD.csx", $$"""
            using Canonique.Tazel.Dsl.Build.Toolchain.Prelude;
            var boardCpu = Cpu.Define("board64", new() { PointerBits = 64, Endian = Endian.Little, ClangTriple = "aarch64", ZigTarget = "aarch64" });
            var board = Platform.Define("board", new() { Os = Os.Linux, Cpu = boardCpu, Abi = Abi.Musl });
            CC.Toolchain("cross_board", new()
            {
                ExecutionPlatform = {{hostExpr}},
                TargetPlatform = board,
                Tools = new() { CCompiler = @"{{ccPath}}", CppCompiler = @"{{cppPath}}", Archiver = @"{{arPath}}" },
            });
            """);
        Write("toolchains/BUILD.csx", $$"""
            using Canonique.Tazel.Dsl.Build.Toolchain.Prelude;
            CC.Toolchain("cross_target", new()
            {
                ExecutionPlatform = {{hostExpr}},
                TargetPlatform = {{targetExpr}},
                Tools = new() { CCompiler = @"{{ccPath}}", CppCompiler = @"{{cppPath}}", Archiver = @"{{arPath}}" },
            });
            """);
        Write("tools/BUILD.csx", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.Executable("gen", new() { Sources = ["gen.c"], Visibility = Visibility.Public });
            """);
        Write("tools/gen.c", "int main(void) { return 0; }\n");
        Write("firmware/BUILD.csx", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.Executable("image", new() { Sources = ["image.c"], Visibility = Visibility.Public });
            """);
        Write("firmware/image.c", "int main(void) { return 0; }\n");
        Write("BUILD.csx", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.Executable("app", new()
            {
                Sources = ["main.c"],
                Depends = [Exec("//tools:gen"), OnPlatform("//firmware:image", "board")],
            });
            """);
        Write("main.c", "int main(void) { return 0; }\n");

        var workspace = await Workspace.LoadAsync(_root, new BuildContext(BuildMode.Debug, targetPlatform), new Version(0, 8, 0));
        var app = workspace.Targets[Label.Labels.Target("//:app", Label.PackageId.Root)];

        Assert.Equal(2, app.DependencyEdges.Count);
        Assert.Equal(DependencyTransitionKind.Exec, app.DependencyEdges[0].Transition.Kind);
        Assert.Equal(DependencyTransitionKind.OnPlatform, app.DependencyEdges[1].Transition.Kind);
        Assert.Equal("board", app.DependencyEdges[1].Transition.Platform);

        var boardPlatform = workspace.ResolvePlatform("board", "test");
        Assert.Equal(Abi.Musl, boardPlatform.Abi);

        var options = new BuildOptions { Mode = BuildMode.Debug, Platform = targetPlatform };
        var planner = new Planner(workspace, options, new ToolchainChooser(workspace, targetPlatform));
        var products = planner.Plan(app);

        Assert.NotNull(products.Main);
        var hostPlanner = planner.ForConfiguration(Host.Platform, BuildMode.Debug);
        var boardPlanner = planner.ForConfiguration(boardPlatform, BuildMode.Debug);
        Assert.NotEqual(planner.Layout.OutRoot, hostPlanner.Layout.OutRoot);
        Assert.NotEqual(planner.Layout.OutRoot, boardPlanner.Layout.OutRoot);
        Assert.Contains(hostPlanner.Plan(app.DependencyEdges[0].Target).Main!, products.Main!.Prerequisites);
        Assert.Contains(boardPlanner.Plan(app.DependencyEdges[1].Target).Main!, products.Main!.Prerequisites);
    }

    [Fact]
    public async Task UnknownPlatformInOnPlatformTransitionThrowsProjectException()
    {
        Write("MODULE.csx", """
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "com.example", Name = "badplat", Version = "0.1.0" });
            """);
        Write("BUILD.csx", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.Executable("tool", new() { Sources = ["tool.c"] });
            CC.Executable("app", new() { Sources = ["main.c"], Depends = [OnPlatform(":tool", "nonexistent-board")] });
            """);
        Write("tool.c", "int main(void) { return 0; }\n");
        Write("main.c", "int main(void) { return 0; }\n");

        var workspace = await Workspace.LoadAsync(_root, new BuildContext(BuildMode.Debug, Host.Platform), new Version(0, 8, 0));
        var app = workspace.Targets[Label.Labels.Target("//:app", Label.PackageId.Root)];
        var options = new BuildOptions { Mode = BuildMode.Debug, Platform = Host.Platform };
        var planner = new Planner(workspace, options, new ToolchainChooser(workspace, Host.Platform));

        var error = Assert.Throws<ProjectException>(() => planner.Plan(app));
        Assert.Contains("unknown platform 'nonexistent-board'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MatrixBuildAndTestExecuteMultipleModesInOneInvocation()
    {
        Write("MODULE.csx", """
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "com.example", Name = "matrix", Version = "0.1.0" });
            """);
        Write("BUILD.csx", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.Executable("app", new() { Sources = ["main.c"] });
            CC.Test("check", new() { Sources = ["check.c"] });
            """);
        Write("main.c", "int main(void) { return 0; }\n");
        Write("check.c", "int main(void) { return 0; }\n");

        using var buildOut = new StringWriter();
        using var buildReporter = new Reporter(MessageFormat.ScriptFriendlyStdio, buildOut, When.Never, false, When.Never);
        var buildCmd = CommandLine.Parse(["build", "//:app", "--mode=debug,release"]);
        var buildStatus = await new Commands(buildReporter, _root).RunAsync(buildCmd, TestContext.Current.CancellationToken);
        Assert.Equal(0, buildStatus);
        Assert.Contains("across 2 configurations", buildOut.ToString(), StringComparison.Ordinal);

        using var testOut = new StringWriter();
        using var testReporter = new Reporter(MessageFormat.Jsonl, testOut, When.Never, false, When.Never);
        var testCmd = CommandLine.Parse(["test", "//:check", "--mode=debug,release"]);
        var testStatus = await new Commands(testReporter, _root).RunAsync(testCmd, TestContext.Current.CancellationToken);
        Assert.Equal(0, testStatus);
        var jsonl = testOut.ToString();
        Assert.Contains($"{Host.Platform.Name()}, debug", jsonl, StringComparison.Ordinal);
        Assert.Contains($"{Host.Platform.Name()}, release", jsonl, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CQuerySupportsPlatformAndModeMatrices()
    {
        Write("MODULE.csx", """
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "com.example", Name = "cqmatrix", Version = "0.1.0" });
            """);
        Write("BUILD.csx", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.Executable("app", new() { Sources = ["main.c"] });
            """);
        Write("main.c", "int main(void) { return 0; }\n");

        using var output = new StringWriter();
        using var reporter = new Reporter(MessageFormat.ScriptFriendlyStdio, output, When.Never, false, When.Never);
        var cmd = CommandLine.Parse(["cquery", "//...", "--platform=linux-amd64,windows-x64", "--mode=debug,release"]);
        var status = await new Commands(reporter, _root).RunAsync(cmd, TestContext.Current.CancellationToken);

        Assert.Equal(0, status);
        var text = output.ToString();
        Assert.Contains("linux-amd64-debug", text, StringComparison.Ordinal);
        Assert.Contains("linux-amd64-release", text, StringComparison.Ordinal);
        Assert.Contains("windows-x64-debug", text, StringComparison.Ordinal);
        Assert.Contains("windows-x64-release", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TestRunnerReportsBuiltNotTestedForForeignPlatform()
    {
        Write("MODULE.csx", """
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "com.example", Name = "foreign", Version = "0.1.0" });
            """);
        Write("BUILD.csx", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.Test("t", new() { Sources = ["t.c"] });
            """);
        Write("t.c", "int main(void) { return 0; }\n");

        var foreign = Host.Platform == Platform.WindowsX64 ? Platform.LinuxAarch64 : Platform.WindowsX64;
        var workspace = await Workspace.LoadAsync(_root, new BuildContext(BuildMode.Debug, foreign), new Version(0, 8, 0));
        var target = workspace.Targets[Label.Labels.Target("//:t", Label.PackageId.Root)];
        var layout = new OutputLayout(_root, new BuildOptions { Mode = BuildMode.Debug, Platform = foreign });

        using var output = new StringWriter();
        using var reporter = new Reporter(MessageFormat.Jsonl, output, When.Never, false, When.Never);
        var runner = new TestRunner(layout, 1, reporter, targetPlatform: foreign, labelSuffix: $"{foreign.Name()}, debug");
        var outcomes = await runner.RunAsync([(target, new TargetProducts(), true)], TestContext.Current.CancellationToken);

        Assert.Single(outcomes);
        Assert.Equal(TestStatus.NotTested, outcomes[0].Status);
        reporter.TestSummary(outcomes);
        var jsonl = output.ToString();
        Assert.Contains("built-not-tested", jsonl, StringComparison.Ordinal);
        Assert.Contains("\"not-tested\":1", jsonl, StringComparison.Ordinal);
    }

    // The firmware builds for its board alone and is in the graph of the program through OnPlatform: what is asked for
    // the platform of the command finds the firmware on the board, and the program still builds.
    [Fact]
    public async Task CQueryPutsADependencyWhereItsTransitionPutsIt()
    {
        WriteFirmware(toolchains: "");
        var host = Host.Platform.DirectoryName;

        var of = await RunAsync("cquery", "deps(//:app)");

        Assert.Collection(of,
            line => Assert.Equal($"//:app ({host}-debug)", line),
            line => Assert.Matches(@"^//firmware:image \(linux-riscv64-musl-[0-9a-f]+-debug\)$", line),
            line => Assert.Matches(@"^//firmware:startup \(linux-riscv64-musl-[0-9a-f]+-debug\)$", line),
            line => Assert.Equal($"//tools:gen ({host}-release)", line));

        // Named by a pattern, the tool is also a target of the command; the firmware is not, as it builds for its board alone.
        var all = await RunAsync("cquery", "//...");

        Assert.Equal(5, all.Length);
        Assert.Equal([$"//tools:gen ({host}-debug)", $"//tools:gen ({host}-release)"], all[^2..]);

        var users = await RunAsync("cquery", "rdeps(//..., //firmware:startup)", "--output", "labelkind");

        Assert.Collection(users,
            line => Assert.Equal($"CC.Executable //:app ({host}-debug)", line),
            line => Assert.StartsWith("CC.Executable //firmware:image (linux-riscv64-musl-", line, StringComparison.Ordinal),
            line => Assert.StartsWith("CC.StaticLibrary //firmware:startup (linux-riscv64-musl-", line, StringComparison.Ordinal));

        // A target in two configurations is one node of a graph, and query knows of no configuration.
        var graph = await RunAsync("cquery", "//...", "--output", "graph");

        Assert.Single(graph, line => line.Trim() == "\"//tools:gen\";");
        Assert.Equal(["//:app", "//firmware:image", "//firmware:startup", "//tools:gen"], await RunAsync("query", "deps(//:app)"));
    }

    [Fact]
    public async Task AQueryPrintsTheActionsOfEachTargetInTheConfigurationItBuildsIn()
    {
        var hostTarget = $"Platform.{TemporaryModule.HostPlatformMember}";
        foreach (var tool in new[] { "cc", "c++", "ar" })
        {
            Write($"fake-tools/{tool}", "");
        }

        var tools = $$"""new() { CCompiler = @"{{Path.Combine(_root, "fake-tools", "cc")}}", CppCompiler = @"{{Path.Combine(_root, "fake-tools", "c++")}}", Archiver = @"{{Path.Combine(_root, "fake-tools", "ar")}}" }""";
        WriteFirmware(toolchains: $$"""
            CC.Toolchain("host", new() { ExecutionPlatform = {{hostTarget}}, TargetPlatform = {{hostTarget}}, Tools = {{tools}} });
            CC.Toolchain("cross", new() { ExecutionPlatform = {{hostTarget}}, TargetPlatform = board, Tools = {{tools}} });
            """);
        var host = Host.Platform.DirectoryName;

        var actions = string.Join('\n', await RunAsync("aquery", "deps(//:app)"));

        var configured = System.Text.RegularExpressions.Regex.Matches(actions, @"Target: (\S+) \((.*)\)")
            .Select(match => $"{match.Groups[1].Value} {System.Text.RegularExpressions.Regex.Replace(match.Groups[2].Value, "-musl-[0-9a-f]+", "-musl")}")
            .Distinct()
            .ToList();
        Assert.Equal(
            [
                $"//:app {host}-debug",
                "//firmware:image linux-riscv64-musl-debug",
                "//firmware:startup linux-riscv64-musl-debug",
                $"//tools:gen {host}-release",
            ],
            configured);
    }

    [Fact]
    public async Task CQueryPrintsTheModulesAZigProgramImportsInItsConfiguration()
    {
        Write("MODULE.csx", """
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "com.example", Name = "imports", Version = "0.1.0" });
            """);
        Write("BUILD.csx", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            Zig.Module("bits", new() { RootSourceFile = "bits.zig" });
            Zig.Executable("app", new() { RootSourceFile = "main.zig", ModuleImports = new() { ["bits"] = ":bits" } });
            """);
        Write("bits.zig", "");
        Write("main.zig", "pub fn main() void {}\n");
        var host = Host.Platform.DirectoryName;

        Assert.Equal([$"//:app ({host}-debug)", $"//:bits ({host}-debug)"], await RunAsync("cquery", "deps(//:app)"));
    }

    // A program for the machine of the command, with a tool that makes code on this machine and firmware for a board.
    private void WriteFirmware(string toolchains)
    {
        Write("MODULE.csx", """
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "com.example", Name = "firmware", Version = "0.1.0" });
            platforms = Platforms.Define(("board", "//platforms:board"));
            """ + (toolchains.Length == 0 ? "" : "\ntoolchains = Toolchains.Define(\"//platforms:host\", \"//platforms:cross\");"));
        Write("platforms/BUILD.csx", """
            using Canonique.Tazel.Dsl.Build.Toolchain.Prelude;
            var riscv64 = Cpu.Define("riscv64", new() { PointerBits = 64, Endian = Endian.Little, ClangTriple = "riscv64", ZigTarget = "riscv64" });
            var board = Platform.Define("board", new() { Os = Os.Linux, Cpu = riscv64, Abi = Abi.Musl });

            """ + toolchains);
        Write("tools/BUILD.csx", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.Executable("gen", new() { Sources = ["gen.c"], Visibility = Visibility.Public });
            """);
        Write("firmware/BUILD.csx", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.Executable("image", new()
            {
                Sources = ["image.c"], Depends = [":startup"], TargetConstraints = ["//platforms:board"], Visibility = Visibility.Public,
            });
            CC.StaticLibrary("startup", new() { Sources = ["startup.c"], TargetConstraints = ["//platforms:board"] });
            """);
        Write("BUILD.csx", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.Executable("app", new()
            {
                Sources = ["main.c"],
                Depends = [Exec("//tools:gen", BuildMode.Release), OnPlatform("//firmware:image", "board")],
            });
            """);
        Write("tools/gen.c", "int main(void) { return 0; }\n");
        Write("firmware/image.c", "int main(void) { return 0; }\n");
        Write("firmware/startup.c", "int startup(void) { return 0; }\n");
        Write("main.c", "int main(void) { return 0; }\n");
    }

    private async Task<string[]> RunAsync(params string[] arguments)
    {
        using var output = new StringWriter();
        using var reporter = new Reporter(MessageFormat.ScriptFriendlyStdio, output, When.Never, false, When.Never);
        var status = await new Commands(reporter, _root).RunAsync(CommandLine.Parse(arguments), TestContext.Current.CancellationToken);
        Assert.True(status == 0, output.ToString());
        return output.ToString().Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
    }

    private void Write(string relative, string content)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
}

// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Project;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class DriverPlannerBranchCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tazel-drv-plan-" + Guid.NewGuid().ToString("N"));

    public DriverPlannerBranchCoverageTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void LanguageOfAndZigTriplesCoverAllExtensionsOsAndAbis()
    {
        // CCPlanner.LanguageOf — every extension arm + default
        Assert.Equal(SourceLanguage.C, Planner.LanguageOf("a.c"));
        foreach (var ext in new[] { ".cc", ".cpp", ".cxx", ".c++" })
        {
            Assert.Equal(SourceLanguage.Cpp, Planner.LanguageOf("a" + ext));
        }

        Assert.Equal(SourceLanguage.ObjectiveC, Planner.LanguageOf("a.m"));
        Assert.Equal(SourceLanguage.ObjectiveCpp, Planner.LanguageOf("a.mm"));
        Assert.Equal(SourceLanguage.Assembly, Planner.LanguageOf("a.s"));
        Assert.Equal(SourceLanguage.Assembly, Planner.LanguageOf("a.S"));
        foreach (var ext in new[] { ".h", ".hh", ".hpp", ".hxx", ".h++", ".inc", ".inl", ".ipp", ".tpp" })
        {
            Assert.Equal(SourceLanguage.Header, Planner.LanguageOf("a" + ext));
        }

        Assert.Null(Planner.LanguageOf("readme.md"));

        // ZigPlanner.ZigTriple / ZigStyleTriple / AbiSuffix — every OS + ABI + missing ZigTarget
        Assert.Equal("x86_64-linux-gnu", Planner.ZigTriple(Platform.LinuxAmd64));
        Assert.Equal("x86_64-linux-musl", Planner.ZigTriple(Platform.LinuxMuslAmd64));
        Assert.Equal("x86_64-windows-msvc", Planner.ZigTriple(Platform.WindowsX64));
        Assert.Equal("x86_64-windows-gnu", Planner.ZigTriple(Platform.WindowsGnuX64));
        Assert.Equal("aarch64-macos", Planner.ZigTriple(Platform.MacOSArm64));
        Assert.Equal("x86_64-freebsd", Planner.ZigTriple(Platform.FreeBSDAmd64));
        Assert.Equal("x86_64-openbsd", Planner.ZigTriple(Platform.OpenBSDAmd64));
        Assert.Equal("x86_64-dragonfly", Planner.ZigTriple(Platform.DragonFlyBSDAmd64));

        var scope = new DeclarationScope("p", "p/BUILD.csx");
        using (Declarations.Enter(scope))
        {
            var noZigCpu = Cpu.Define("nozig", new CpuSettings { PointerBits = 32 });
            var noZigPlat = Platform.Define("pnozig", new PlatformSettings { Os = Os.Linux, Cpu = noZigCpu });
            Assert.Throws<ProjectException>(() => Planner.ZigTriple(noZigPlat));
        }
    }

    [Fact]
    public async Task ZigAndCCPlannersCoverSwitchesSharedLibrariesAndMissingClangTriple()
    {
        var sh = Host.Which(OperatingSystem.IsWindows() ? "cmd" : "sh")!;
        var escapedSh = sh.Replace("\\", "\\\\", StringComparison.Ordinal);
        var hostPlatExpr = Host.Platform switch
        {
            var p when p == Platform.LinuxAmd64 => "Platform.LinuxAmd64",
            var p when p == Platform.LinuxAarch64 => "Platform.LinuxAarch64",
            var p when p == Platform.WindowsX64 => "Platform.WindowsX64",
            var p when p == Platform.WindowsArm64 => "Platform.WindowsArm64",
            var p when p == Platform.MacOSX86_64 => "Platform.MacOSX86_64",
            var p when p == Platform.MacOSArm64 => "Platform.MacOSArm64",
            _ => "Platform.LinuxAmd64",
        };

        File.WriteAllText(Path.Combine(_root, "main.zig"), "pub fn main() void {}\n");
        File.WriteAllText(Path.Combine(_root, "lib.c"), "int f(void) { return 1; }\n");
        Directory.CreateDirectory(Path.Combine(_root, "tc"));
        File.WriteAllText(Path.Combine(_root, "MODULE.csx"), """
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "com.example", Name = "plan", Version = "0.1.0" });
            toolchains = Toolchains.Define("//tc:cc_tc", "//tc:zig_linux", "//tc:zig_mingw");
            """);
        File.WriteAllText(Path.Combine(_root, "tc", "BUILD.csx"), $$"""
            using Canonique.Tazel.Dsl.Build.Toolchain.Prelude;
            using Canonique.Tazel.Dsl.Common;

            CC.Toolchain("cc_tc", new()
            {
                ExecutionPlatform = {{hostPlatExpr}},
                TargetPlatform = Platform.LinuxAmd64,
                Tools = new() { CCompiler = "{{escapedSh}}", CppCompiler = "{{escapedSh}}", Linker = "{{escapedSh}}", Archiver = "{{escapedSh}}" },
            });
            Zig.Toolchain("zig_linux", new()
            {
                ExecutionPlatform = {{hostPlatExpr}},
                TargetPlatform = Platform.LinuxAmd64,
                Tools = new() { Zig = "{{escapedSh}}" },
            });
            Zig.Toolchain("zig_mingw", new()
            {
                ExecutionPlatform = {{hostPlatExpr}},
                TargetPlatform = Platform.WindowsGnuX64,
                Tools = new() { Zig = "{{escapedSh}}" },
            });
            """);
        File.WriteAllText(Path.Combine(_root, "BUILD.csx"), """
            using Canonique.Tazel.Dsl.Build.Prelude;

            Zig.StaticLibrary("zstatic", new() { RootSourceFile = "main.zig" });
            Zig.SharedLibrary("zshared", new()
            {
                RootSourceFile = "main.zig",
                LibraryVersion = new System.Version(1, 2, 3),
                LinkCStandardLibrary = true,
                StripSymbols = true,
                LinkTimeOptimization = true,
            });
            Zig.Test("ztest", new() { RootSourceFile = "main.zig", TestFilter = "smoke" });
            CC.Executable("capp", new()
            {
                Sources = ["lib.c"],
                IncludeDirectories = ["."],
                SdkFrameworks = ["Foundation"],
                WeakSdkFrameworks = ["Metal"],
                SdkDynamicLibraries = ["z"],
            });
            """);

        // LinuxAmd64: Zig static, Zig shared (soname), Zig test (TestFilter, -lc, -fstrip, -flto), CC app
        var wsLinux = await Workspace.LoadAsync(_root, new BuildContext(BuildMode.Debug, Platform.LinuxAmd64), new Version(0, 8, 0));
        var plannerLinux = new Planner(wsLinux, new BuildOptions { Platform = Platform.LinuxAmd64 }, new ToolchainChooser(wsLinux, Platform.LinuxAmd64));
        Assert.NotNull(plannerLinux.Plan(wsLinux.Targets.Values.Single(t => t.Label.Name == "zstatic")));
        Assert.NotNull(plannerLinux.Plan(wsLinux.Targets.Values.Single(t => t.Label.Name == "zshared")));
        Assert.NotNull(plannerLinux.Plan(wsLinux.Targets.Values.Single(t => t.Label.Name == "ztest")));
        Assert.NotNull(plannerLinux.Plan(wsLinux.Targets.Values.Single(t => t.Label.Name == "capp")));

        // WindowsGnuX64 (MinGW): Zig shared emits -femit-implib
        var wsMingw = await Workspace.LoadAsync(_root, new BuildContext(BuildMode.Release, Platform.WindowsGnuX64), new Version(0, 8, 0));
        var plannerMingw = new Planner(wsMingw, new BuildOptions { Platform = Platform.WindowsGnuX64, Mode = BuildMode.Release }, new ToolchainChooser(wsMingw, Platform.WindowsGnuX64));
        var mingwShared = plannerMingw.Plan(wsMingw.Targets.Values.Single(t => t.Label.Name == "zshared"));
        Assert.True(mingwShared.IsShared);

        // Missing ClangTriple on custom CPU throws ProjectException
        Platform noClangPlat;
        using (Declarations.Enter(new DeclarationScope("p", "p/BUILD.csx")))
        {
            var noClangCpu = Cpu.Define("noclang2", new CpuSettings { PointerBits = 32 });
            noClangPlat = Platform.Define("pnoclang2", new PlatformSettings { Os = Os.Linux, Cpu = noClangCpu });
        }

        var plannerNoClang = new Planner(wsLinux, new BuildOptions { Platform = noClangPlat }, new ToolchainChooser(wsLinux, noClangPlat));
        Assert.Throws<ProjectException>(() => plannerNoClang.Plan(wsLinux.Targets.Values.Single(t => t.Label.Name == "capp")));
    }
}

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
using Canonique.Tazel.Project;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class DriverToolchainsBranchCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tazel-drv-tc-" + Guid.NewGuid().ToString("N"));

    public DriverToolchainsBranchCoverageTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task HostAndToolAndToolchainChooserCoverSelectionSysrootAndErrors()
    {
        // Tool.ToString & CCToolchain.ArchiverIsLibtool
        var t = new Tool("/usr/bin/zig", ["cc"]);
        Assert.Equal("/usr/bin/zig cc", t.ToString());
        Assert.True(new CCToolchain("tc", t, t, t, new Tool("/usr/bin/libtool", []), []).ArchiverIsLibtool);
        Assert.False(new CCToolchain("tc", t, t, t, new Tool("/usr/bin/ar", []), []).ArchiverIsLibtool);

        // Host.Linux all 4 arms + Host.IsMusl + Host.Which
        Assert.Equal(Platform.LinuxMuslAarch64, Host.Linux(arm: true, musl: true));
        Assert.Equal(Platform.LinuxMuslAmd64, Host.Linux(arm: false, musl: true));
        Assert.Equal(Platform.LinuxAarch64, Host.Linux(arm: true, musl: false));
        Assert.Equal(Platform.LinuxAmd64, Host.Linux(arm: false, musl: false));
        Assert.True(Host.IsMusl("linux-musl-x64"));
        Assert.False(Host.IsMusl("linux-x64"));

        var dummyTool = Path.Combine(_root, "mytool");
        File.WriteAllText(dummyTool, "#!/bin/sh\n");
        Assert.Equal(Path.GetFullPath(dummyTool), Host.Which(dummyTool));
        Assert.Null(Host.Which(Path.Combine(_root, "missing-tool")));
        Assert.Null(Host.Which("definitely-not-on-path-xyz-123"));

        // FamilyName & HostToolsOf
        Assert.Equal("C and C++", ToolchainChooser.FamilyName(Family.CC));
        Assert.Equal("Objective-C", ToolchainChooser.FamilyName(Family.ObjectiveC));
        Assert.Equal("Zig", ToolchainChooser.FamilyName(Family.Zig));
        _ = ToolchainChooser.HostToolsOf(Family.CC);
        _ = ToolchainChooser.HostToolsOf(Family.ObjectiveC);
        _ = ToolchainChooser.HostToolsOf(Family.Zig);

        // Build a minimal module + workspace for ToolchainChooser tests
        var modRoot = Path.Combine(_root, "mod");
        var sysrootInside = Path.Combine(modRoot, "sysroot");
        var sysrootOutside = Path.Combine(_root, "ext-sysroot");
        Directory.CreateDirectory(sysrootInside);
        Directory.CreateDirectory(sysrootOutside);

        var sh = Host.Which(OperatingSystem.IsWindows() ? "cmd" : "sh")!;
        File.WriteAllText(Path.Combine(modRoot, "MODULE.csx"), """
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "com.example", Name = "m", Version = "0.1.0" });
            toolchains = Toolchains.Define("//:cc_ok", "//:cc_exec_mismatch", "//:cc_target_mismatch", "//:zig_ok");
            """);

        var escapedSh = sh.Replace("\\", "\\\\", StringComparison.Ordinal);
        var escapedOutside = sysrootOutside.Replace("\\", "\\\\", StringComparison.Ordinal);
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
        var otherPlatExpr = Host.Platform == Platform.FreeBSDAmd64 ? "Platform.OpenBSDAmd64" : "Platform.FreeBSDAmd64";

        File.WriteAllText(Path.Combine(modRoot, "BUILD.csx"), $$"""
            using Canonique.Tazel.Dsl.Build.Toolchain.Prelude;
            using Canonique.Tazel.Dsl.Common;
            var gpu = Constraint.Setting("gpu", "none");
            var cuda = Constraint.Value(gpu, "cuda");
            var tier = Constraint.Setting("tier");
            var pro = Constraint.Value(tier, "pro");
            var customTarget = Platform.Define("custom_target", new()
            {
                Os = Os.Linux,
                Cpu = Cpu.Amd64,
                Constraints = [cuda, pro],
            });
            CC.Toolchain("cc_ok", new()
            {
                ExecutionPlatform = {{hostPlatExpr}},
                TargetPlatform = {{hostPlatExpr}},
                Tools = new() { CCompiler = "{{escapedSh}}", CppCompiler = "{{escapedSh}}", Linker = "{{escapedSh}}", Archiver = "{{escapedSh}}" },
                Sysroot = "sysroot",
            });
            CC.Toolchain("cc_exec_mismatch", new()
            {
                ExecutionPlatform = {{otherPlatExpr}},
                TargetPlatform = {{hostPlatExpr}},
                Tools = new() { CCompiler = "{{escapedSh}}" },
            });
            CC.Toolchain("cc_target_mismatch", new()
            {
                ExecutionPlatform = {{hostPlatExpr}},
                TargetPlatform = customTarget,
                Tools = new() { CCompiler = "{{escapedSh}}" },
            });
            Zig.Toolchain("zig_ok", new()
            {
                ExecutionPlatform = {{hostPlatExpr}},
                TargetPlatform = {{hostPlatExpr}},
                Tools = new() { Zig = "{{escapedSh}}" },
                Sysroot = "{{escapedOutside}}",
            });
            """);

        var ws = await Workspace.LoadAsync(modRoot, new BuildContext(BuildMode.Debug, Host.Platform), new Version(0, 8, 0));
        var chooser = new ToolchainChooser(ws, Host.Platform);
        Assert.Equal(Host.Platform, chooser.Platform);

        // Candidates shows mismatches for both ExecutionPlatform and TargetPlatform (with default & no-value setting)
        var candidates = chooser.Candidates(Family.CC);
        Assert.Equal(3, candidates.Count);
        Assert.Null(candidates[0].Mismatch);
        Assert.Contains("ExecutionPlatform", candidates[1].Mismatch, StringComparison.Ordinal);
        Assert.Contains("TargetPlatform", candidates[2].Mismatch, StringComparison.Ordinal);

        // CC() and cached CC() + UsedCC
        var cc1 = chooser.CC(Family.CC);
        var cc2 = chooser.CC(Family.CC);
        Assert.Same(cc1, cc2);
        Assert.Equal("sysroot", cc1.Sysroot);
        Assert.Single(chooser.UsedCC);

        // Zig() and cached Zig() with outside sysroot
        var z1 = chooser.Zig();
        var z2 = chooser.Zig();
        Assert.Same(z1, z2);
        Assert.Equal(Path.GetFullPath(sysrootOutside), z1.Sysroot);

        // RequireHost error when target platform != host platform and no toolchain matches
        var otherPlat = Host.Platform == Platform.FreeBSDAmd64 ? Platform.OpenBSDAmd64 : Platform.FreeBSDAmd64;
        var otherChooser = new ToolchainChooser(ws, otherPlat);
        Assert.Throws<ProjectException>(() => otherChooser.CC(Family.CC));
        Assert.Throws<ProjectException>(() => otherChooser.Zig());

        // Toolchain errors: missing CCompiler, missing tool on PATH, empty Sysroot, missing Sysroot dir
        await AssertToolchainErrorAsync(hostPlatExpr, """CC.Toolchain("bad", new() { ExecutionPlatform = HOST, TargetPlatform = HOST, Tools = new() });""");
        await AssertToolchainErrorAsync(hostPlatExpr, """CC.Toolchain("bad", new() { ExecutionPlatform = HOST, TargetPlatform = HOST, Tools = new() { CCompiler = "no-such-compiler-xyz" } });""");
        await AssertToolchainErrorAsync(hostPlatExpr, $$"""CC.Toolchain("bad", new() { ExecutionPlatform = HOST, TargetPlatform = HOST, Tools = new() { CCompiler = "{{escapedSh}}", Archiver = "{{escapedSh}}" }, Sysroot = "   " });""");
        await AssertToolchainErrorAsync(hostPlatExpr, $$"""CC.Toolchain("bad", new() { ExecutionPlatform = HOST, TargetPlatform = HOST, Tools = new() { CCompiler = "{{escapedSh}}", Archiver = "{{escapedSh}}" }, Sysroot = "no-such-sysroot" });""");
    }

    private async Task AssertToolchainErrorAsync(string hostPlatExpr, string decl)
    {
        var dir = Path.Combine(_root, "bad-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "MODULE.csx"), """
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "com.example", Name = "b", Version = "0.1.0" });
            toolchains = Toolchains.Define("//:bad");
            """);
        File.WriteAllText(Path.Combine(dir, "BUILD.csx"),
            "using Canonique.Tazel.Dsl.Build.Toolchain.Prelude;\nusing Canonique.Tazel.Dsl.Common;\n" +
            decl.Replace("HOST", hostPlatExpr, StringComparison.Ordinal) + "\n");
        var ws = await Workspace.LoadAsync(dir, new BuildContext(BuildMode.Debug, Host.Platform), new Version(0, 8, 0));
        var chooser = new ToolchainChooser(ws, Host.Platform);
        Assert.Throws<ProjectException>(() => chooser.CC(Family.CC));
    }
}

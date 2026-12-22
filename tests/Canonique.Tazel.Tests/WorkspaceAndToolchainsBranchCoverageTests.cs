// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Label;
using Canonique.Tazel.Project;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class WorkspaceAndToolchainsBranchCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tazel-wstc-cov-{Guid.NewGuid():N}");
    private static readonly Version TestVersion = new(0, 7, 0);

    public WorkspaceAndToolchainsBranchCoverageTests()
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

    private string NewCaseDir(string name)
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public async Task WorkspaceCoversPlatformResolutionTransitionsAndLoadPlatformErrors()
    {
        var dir = NewCaseDir("plat");
        File.WriteAllText(Path.Combine(dir, "MODULE.csx"), """
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "demo", Name = "plat", Version = "1.0.0" });
            platforms = Platforms.Define(("custom", "//:custom_plat"));
            """);
        File.WriteAllText(Path.Combine(dir, "a.c"), "int a(void) { return 1; }\n");
        File.WriteAllText(Path.Combine(dir, "BUILD.csx"), """
            using Canonique.Tazel.Dsl.Build.Prelude;
            using Canonique.Tazel.Dsl.Common;
            var setting = Constraint.Setting("tier", defaultValue: "fast");
            var fast = Constraint.Value(setting, "fast");
            var custom = Platform.Define("custom_plat", new() { Os = Os.Linux, Cpu = Cpu.Amd64, Constraints = [fast] });
            CC.StaticLibrary("lib", new() { Sources = ["a.c"] });
            CC.SharedLibrary("shr", new() { Sources = ["a.c"] });
            CC.Executable("app", new() { Sources = ["a.c"] });
            CC.Test("tst", new() { Sources = ["a.c"] });
            """);

        var sub = Path.Combine(dir, "sub");
        Directory.CreateDirectory(sub);
        var ws = await Workspace.LoadAsync(sub, new BuildContext(BuildMode.Debug, Host.Platform), TestVersion, null, []);

        Assert.True(ws.Targets[Labels.Target("//:lib", PackageId.Root)].IsLibrary);
        Assert.True(ws.Targets[Labels.Target("//:shr", PackageId.Root)].IsLibrary);
        Assert.False(ws.Targets[Labels.Target("//:app", PackageId.Root)].IsLibrary);
        Assert.True(ws.Targets[Labels.Target("//:app", PackageId.Root)].IsRunnable);
        Assert.True(ws.Targets[Labels.Target("//:tst", PackageId.Root)].IsRunnable);
        Assert.False(ws.Targets[Labels.Target("//:lib", PackageId.Root)].IsRunnable);

        Assert.Equal(Platform.LinuxAmd64, ws.ResolvePlatform("linux-amd64", "test"));
        Assert.NotNull(ws.ResolvePlatform("custom", "test"));
        Assert.NotNull(ws.ResolvePlatform("//:custom_plat", "test"));
        Assert.Contains("did you mean", Assert.Throws<ProjectException>(() => ws.ResolvePlatform("linux-amd6", "test")).Message, StringComparison.Ordinal);
        Assert.DoesNotContain("did you mean", Assert.Throws<ProjectException>(() => ws.ResolvePlatform("zzzz-unknown", "test")).Message, StringComparison.Ordinal);

        var execT = ws.ResolveTransition(new DependencyTransition(DependencyTransitionKind.Exec, null, BuildMode.Release), Platform.MacOSArm64, BuildMode.Debug, "t");
        Assert.Equal((Host.Platform, BuildMode.Release), execT);
        var onPlat = ws.ResolveTransition(new DependencyTransition(DependencyTransitionKind.OnPlatform, "linux-amd64", null), Host.Platform, BuildMode.Debug, "t");
        Assert.Equal((Platform.LinuxAmd64, BuildMode.Debug), onPlat);
        var noneT = ws.ResolveTransition(new DependencyTransition(DependencyTransitionKind.None, null, null), Host.Platform, BuildMode.Release, "t");
        Assert.Equal((Host.Platform, BuildMode.Release), noneT);

        // LoadPlatformAsync branches
        Assert.NotNull(await Workspace.LoadPlatformAsync(dir, "custom", BuildMode.Debug, TestVersion));
        Assert.Contains("did you mean", (await Assert.ThrowsAsync<ProjectException>(() => Workspace.LoadPlatformAsync(dir, "linux-amd6", BuildMode.Debug, TestVersion))).Message, StringComparison.Ordinal);
        Assert.DoesNotContain("did you mean", (await Assert.ThrowsAsync<ProjectException>(() => Workspace.LoadPlatformAsync(dir, "zzzz-plat", BuildMode.Debug, TestVersion))).Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<ProjectException>(() => Workspace.LoadPlatformAsync(dir, "@ext//:p", BuildMode.Debug, TestVersion));
        await Assert.ThrowsAsync<ProjectException>(() => Workspace.LoadPlatformAsync(dir, "//missing:p", BuildMode.Debug, TestVersion));
        Assert.Contains("did you mean", (await Assert.ThrowsAsync<ProjectException>(() => Workspace.LoadPlatformAsync(dir, "//:custom_pla", BuildMode.Debug, TestVersion))).Message, StringComparison.Ordinal);
        Assert.DoesNotContain("did you mean", (await Assert.ThrowsAsync<ProjectException>(() => Workspace.LoadPlatformAsync(dir, "//:zzzz_none", BuildMode.Debug, TestVersion))).Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<ProjectException>(() => Workspace.LoadPlatformAsync(dir, "//:tier", BuildMode.Debug, TestVersion));
    }

    [Fact]
    public async Task WorkspaceCoversModuleValidationErrorsAndDependencyKindErrors()
    {
        var noMod = NewCaseDir("nomod");
        File.WriteAllText(Path.Combine(noMod, "MODULE.csx"), "// empty\n");
        await Assert.ThrowsAsync<ProjectException>(() => Workspace.LoadMainModuleAsync(noMod, TestVersion));

        var badName = NewCaseDir("badname");
        File.WriteAllText(Path.Combine(badName, "MODULE.csx"), """
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "demo", Name = "bad name!", Version = "1.0.0" });
            """);
        await Assert.ThrowsAsync<ProjectException>(() => Workspace.LoadMainModuleAsync(badName, TestVersion));

        var badGroup = NewCaseDir("badgroup");
        File.WriteAllText(Path.Combine(badGroup, "MODULE.csx"), """
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "bad..group", Name = "ok", Version = "1.0.0" });
            """);
        await Assert.ThrowsAsync<ProjectException>(() => Workspace.LoadMainModuleAsync(badGroup, TestVersion));

        var badLocalName = NewCaseDir("badlocal");
        File.WriteAllText(Path.Combine(badLocalName, "MODULE.csx"), """
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "demo", Name = "ok", Version = "1.0.0" });
            dependencies = Dependencies.Define(LocalModule.From(new() { Name = "bad name!", Include = "deps/dep.tazel.tar.xz", Sha256 = "0000000000000000000000000000000000000000000000000000000000000000" }));
            """);
        await Assert.ThrowsAsync<ProjectException>(() => Workspace.LoadAsync(badLocalName, new BuildContext(BuildMode.Debug, Host.Platform), TestVersion));

        using var depMod = new TemporaryModule()
            .Write("MODULE.csx", """
                using Canonique.Tazel.Dsl.Module.Prelude;
                module = Module.Define(new() { Group = "demo", Name = "dep", Version = "1.0.0" });
                """)
            .Write("BUILD.csx", "using Canonique.Tazel.Dsl.Build.Prelude;\nCC.StaticLibrary(\"d\", new() { Visibility = Visibility.Public });");
        var (pkgStatus, pkgOut) = await depMod.TazelAsync(".", "package");
        Assert.True(pkgStatus == 0, pkgOut);
        var depArchive = Path.Combine(depMod.Root, ".tazel", "package", "demo.dep-1.0.0.tazel.tar.xz");
        var depSha = Archive.Sha256Sums.Sha256(depArchive);

        var dupLocal = NewCaseDir("duplocal");
        Directory.CreateDirectory(Path.Combine(dupLocal, "deps"));
        File.Copy(depArchive, Path.Combine(dupLocal, "deps", "dep.tazel.tar.xz"));
        File.WriteAllText(Path.Combine(dupLocal, "MODULE.csx"), $$"""
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "demo", Name = "ok", Version = "1.0.0" });
            dependencies = Dependencies.Define(
                LocalModule.From(new() { Name = "dep", Include = "deps/dep.tazel.tar.xz", Sha256 = "{{depSha}}" }),
                LocalModule.From(new() { Name = "dep", Include = "deps/dep.tazel.tar.xz", Sha256 = "{{depSha}}" }));
            """);
        await Assert.ThrowsAsync<ProjectException>(() => Workspace.LoadAsync(dupLocal, new BuildContext(BuildMode.Debug, Host.Platform), TestVersion));
    }

    [Fact]
    public async Task WorkspaceCoversResolveErrorsConstraintsAndFetchHelpers()
    {
        var depOnTest = NewCaseDir("dep_on_test");
        File.WriteAllText(Path.Combine(depOnTest, "MODULE.csx"), """
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "demo", Name = "ok", Version = "1.0.0" });
            """);
        File.WriteAllText(Path.Combine(depOnTest, "a.c"), "int main(void) { return 0; }\n");
        File.WriteAllText(Path.Combine(depOnTest, "BUILD.csx"), """
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.Test("t", new() { Sources = ["a.c"] });
            CC.Executable("app", new() { Sources = ["a.c"], Depends = [":t"] });
            """);
        Assert.Contains("is a test", (await Assert.ThrowsAsync<ProjectException>(() => Workspace.LoadAsync(depOnTest, new BuildContext(BuildMode.Debug, Host.Platform), TestVersion))).Message, StringComparison.Ordinal);

        var depOnExe = NewCaseDir("dep_on_exe");
        File.WriteAllText(Path.Combine(depOnExe, "MODULE.csx"), """
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "demo", Name = "ok", Version = "1.0.0" });
            """);
        File.WriteAllText(Path.Combine(depOnExe, "a.c"), "int main(void) { return 0; }\n");
        File.WriteAllText(Path.Combine(depOnExe, "BUILD.csx"), """
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.Executable("e", new() { Sources = ["a.c"] });
            CC.Executable("app", new() { Sources = ["a.c"], Depends = [":e"] });
            """);
        Assert.Contains("is a executable", (await Assert.ThrowsAsync<ProjectException>(() => Workspace.LoadAsync(depOnExe, new BuildContext(BuildMode.Debug, Host.Platform), TestVersion))).Message, StringComparison.Ordinal);

        var depOnZigMod = NewCaseDir("dep_on_zigmod");
        File.WriteAllText(Path.Combine(depOnZigMod, "MODULE.csx"), """
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "demo", Name = "ok", Version = "1.0.0" });
            """);
        File.WriteAllText(Path.Combine(depOnZigMod, "a.zig"), "pub fn f() void {}\n");
        File.WriteAllText(Path.Combine(depOnZigMod, "a.c"), "int main(void) { return 0; }\n");
        File.WriteAllText(Path.Combine(depOnZigMod, "BUILD.csx"), """
            using Canonique.Tazel.Dsl.Build.Prelude;
            Zig.Module("zm", new() { RootSourceFile = "a.zig" });
            CC.Executable("app", new() { Sources = ["a.c"], Depends = [":zm"] });
            """);
        Assert.Contains("ModuleImports", (await Assert.ThrowsAsync<ProjectException>(() => Workspace.LoadAsync(depOnZigMod, new BuildContext(BuildMode.Debug, Host.Platform), TestVersion))).Message, StringComparison.Ordinal);

        var badZigImport = NewCaseDir("bad_zig_import");
        File.WriteAllText(Path.Combine(badZigImport, "MODULE.csx"), """
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "demo", Name = "ok", Version = "1.0.0" });
            """);
        File.WriteAllText(Path.Combine(badZigImport, "a.zig"), "pub fn main() void {}\n");
        File.WriteAllText(Path.Combine(badZigImport, "a.c"), "int f(void) { return 0; }\n");
        File.WriteAllText(Path.Combine(badZigImport, "BUILD.csx"), """
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.StaticLibrary("clib", new() { Sources = ["a.c"] });
            Zig.Executable("zapp", new() { RootSourceFile = "a.zig", ModuleImports = new() { ["c"] = ":clib" } });
            """);
        Assert.Contains("not a Zig module", (await Assert.ThrowsAsync<ProjectException>(() => Workspace.LoadAsync(badZigImport, new BuildContext(BuildMode.Debug, Host.Platform), TestVersion))).Message, StringComparison.Ordinal);

        // Local module + LoadForFetchAsync (no portal requests) + ResolvePortalAsync (no portal requests)
        using var extMod = new TemporaryModule()
            .Write("MODULE.csx", """
                using Canonique.Tazel.Dsl.Module.Prelude;
                module = Module.Define(new() { Group = "demo", Name = "ext", Version = "1.0.0" });
                """)
            .Write("e.c", "int e(void) { return 1; }\n")
            .Write("BUILD.csx", """
                using Canonique.Tazel.Dsl.Build.Prelude;
                using Canonique.Tazel.Dsl.Common;
                var s = Constraint.Setting("kind", defaultValue: "a");
                var a = Constraint.Value(s, "a");
                CC.StaticLibrary("elib", new() { Sources = ["e.c"], Visibility = Visibility.Public, TargetConstraints = [TargetConstraint.FromLabel(":a")] });
                """);
        var (extStatus, extOut) = await extMod.TazelAsync(".", "package");
        Assert.True(extStatus == 0, extOut);
        var extArchive = Path.Combine(extMod.Root, ".tazel", "package", "demo.ext-1.0.0.tazel.tar.xz");
        var extSha = Archive.Sha256Sums.Sha256(extArchive);

        var fetchDir = NewCaseDir("fetch_local");
        Directory.CreateDirectory(Path.Combine(fetchDir, "deps"));
        File.Copy(extArchive, Path.Combine(fetchDir, "deps", "ext.tazel.tar.xz"));
        File.WriteAllText(Path.Combine(fetchDir, "MODULE.csx"), $$"""
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "demo", Name = "root", Version = "1.0.0" });
            dependencies = Dependencies.Define(LocalModule.From(new() { Name = "ext", Include = "deps/ext.tazel.tar.xz", Sha256 = "{{extSha}}" }));
            """);
        File.WriteAllText(Path.Combine(fetchDir, "m.c"), "int main(void) { return 0; }\n");
        File.WriteAllText(Path.Combine(fetchDir, "BUILD.csx"), """
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.Executable("app", new() { Sources = ["m.c"], Depends = ["@ext//:elib"] });
            """);

        var subFetch = Path.Combine(fetchDir, "sub");
        Directory.CreateDirectory(subFetch);
        var (fws, selected, unneeded) = await Workspace.LoadForFetchAsync(
            subFetch, new BuildContext(BuildMode.Debug, Host.Platform), TestVersion, null, ["//:app"],
            w => w.Targets.Values.ToList());
        Assert.NotEmpty(selected);
        Assert.Empty(unneeded);
        Assert.NotNull(fws.Main);

        using var regs = Portal.Registries.For(fetchDir, Path.Combine(fetchDir, "vendor"), offline: true);
        var (_, portalMods) = await Workspace.ResolvePortalAsync(fetchDir, TestVersion, regs);
        Assert.Empty(portalMods);
    }

    [Fact]
    public async Task WorkspaceCoversConstraintErrorsAndToolchainChooserBranches()
    {
        var cErr = NewCaseDir("constraint_setting_err");
        File.WriteAllText(Path.Combine(cErr, "MODULE.csx"), """
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "demo", Name = "ok", Version = "1.0.0" });
            """);
        File.WriteAllText(Path.Combine(cErr, "a.c"), "int a(void) { return 0; }\n");
        File.WriteAllText(Path.Combine(cErr, "BUILD.csx"), """
            using Canonique.Tazel.Dsl.Build.Prelude;
            using Canonique.Tazel.Dsl.Common;
            Constraint.Setting("tier", defaultValue: "fast");
            CC.StaticLibrary("lib", new() { Sources = ["a.c"], TargetConstraints = [TargetConstraint.FromLabel(":tier")] });
            """);
        Assert.Contains("constraint setting", (await Assert.ThrowsAsync<ProjectException>(() => Workspace.LoadAsync(cErr, new BuildContext(BuildMode.Debug, Host.Platform), TestVersion))).Message, StringComparison.Ordinal);

        var cMiss = NewCaseDir("constraint_missing_err");
        File.WriteAllText(Path.Combine(cMiss, "MODULE.csx"), """
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "demo", Name = "ok", Version = "1.0.0" });
            """);
        File.WriteAllText(Path.Combine(cMiss, "a.c"), "int a(void) { return 0; }\n");
        File.WriteAllText(Path.Combine(cMiss, "BUILD.csx"), """
            using Canonique.Tazel.Dsl.Build.Prelude;
            using Canonique.Tazel.Dsl.Common;
            var s = Constraint.Setting("tier", defaultValue: "fast");
            Constraint.Value(s, "fast");
            CC.StaticLibrary("lib", new() { Sources = ["a.c"], TargetConstraints = [TargetConstraint.FromLabel(":fas")] });
            """);
        Assert.Contains("did you mean :fast?", (await Assert.ThrowsAsync<ProjectException>(() => Workspace.LoadAsync(cMiss, new BuildContext(BuildMode.Debug, Host.Platform), TestVersion))).Message, StringComparison.Ordinal);

        // ToolchainChooser + Host.Which + SysrootOf + HostToolsOf branches
        Assert.Null(Host.Which(Path.Combine(_root, "does-not-exist-bin")));
        var existingFile = Path.Combine(_root, "tool.bin");
        File.WriteAllText(existingFile, "");
        Assert.Equal(Path.GetFullPath(existingFile), Host.Which(existingFile));
        Assert.Null(Host.Which("tazel-nonexistent-tool-xyz-999"));
        Assert.Equal("C and C++", ToolchainChooser.FamilyName(Family.CC));
        Assert.Equal("Objective-C", ToolchainChooser.FamilyName(Family.ObjectiveC));
        Assert.Equal("Zig", ToolchainChooser.FamilyName(Family.Zig));
        _ = ToolchainChooser.HostToolsOf(Family.CC);
        _ = ToolchainChooser.HostToolsOf(Family.ObjectiveC);
        _ = ToolchainChooser.HostToolsOf(Family.Zig);

        var tcDir = NewCaseDir("tc_sysroot");
        var relSys = Path.Combine(tcDir, "sys");
        Directory.CreateDirectory(relSys);
        var extSys = NewCaseDir("ext_sys");
        File.WriteAllText(Path.Combine(tcDir, "MODULE.csx"), """
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "demo", Name = "tc", Version = "1.0.0" });
            toolchains = Toolchains.Define("//:cc_rel", "//:cc_ext", "//:cc_empty_sys", "//:cc_bad_sys", "//:cc_no_c", "//:zig_ok");
            """);
        var hostMember = TemporaryModule.HostPlatformMember;
        File.WriteAllText(Path.Combine(tcDir, "BUILD.csx"), $$"""
            using Canonique.Tazel.Dsl.Build.Toolchain.Prelude;
            using Canonique.Tazel.Dsl.Common;
            CC.Toolchain("cc_rel", new() { ExecutionPlatform = Platform.{{hostMember}}, TargetPlatform = Platform.LinuxAmd64, Tools = new() { CCompiler = @"{{existingFile}}", Archiver = @"{{existingFile}}" }, Sysroot = "sys" });
            CC.Toolchain("cc_ext", new() { ExecutionPlatform = Platform.{{hostMember}}, TargetPlatform = Platform.LinuxAarch64, Tools = new() { CCompiler = @"{{existingFile}}", Archiver = @"{{existingFile}}" }, Sysroot = @"{{extSys}}" });
            CC.Toolchain("cc_empty_sys", new() { ExecutionPlatform = Platform.{{hostMember}}, TargetPlatform = Platform.MacOSArm64, Tools = new() { CCompiler = @"{{existingFile}}", Archiver = @"{{existingFile}}" }, Sysroot = "   " });
            CC.Toolchain("cc_bad_sys", new() { ExecutionPlatform = Platform.{{hostMember}}, TargetPlatform = Platform.MacOSX86_64, Tools = new() { CCompiler = @"{{existingFile}}", Archiver = @"{{existingFile}}" }, Sysroot = "no_such_sys" });
            CC.Toolchain("cc_no_c", new() { ExecutionPlatform = Platform.{{hostMember}}, TargetPlatform = Platform.WindowsX64, Tools = new() { Archiver = @"{{existingFile}}" } });
            Zig.Toolchain("zig_ok", new() { ExecutionPlatform = Platform.{{hostMember}}, TargetPlatform = Platform.LinuxAmd64, Tools = new() { Zig = @"{{existingFile}}" }, Sysroot = "sys" });
            """);

        var tcWs = await Workspace.LoadAsync(tcDir, new BuildContext(BuildMode.Debug, Host.Platform), TestVersion);
        var relChooser = new ToolchainChooser(tcWs, Platform.LinuxAmd64);
        Assert.Equal("sys", relChooser.CC(Family.CC).Sysroot);
        Assert.Equal("sys", relChooser.Zig().Sysroot);

        var extChooser = new ToolchainChooser(tcWs, Platform.LinuxAarch64);
        Assert.Equal(Path.GetFullPath(extSys), extChooser.CC(Family.CC).Sysroot);
        Assert.Throws<ProjectException>(() => new ToolchainChooser(tcWs, Platform.MacOSArm64).CC(Family.CC));
        Assert.Throws<ProjectException>(() => new ToolchainChooser(tcWs, Platform.MacOSX86_64).CC(Family.CC));
        Assert.Throws<ProjectException>(() => new ToolchainChooser(tcWs, Platform.WindowsX64).CC(Family.CC));
        Assert.Throws<ProjectException>(() => new ToolchainChooser(tcWs, Platform.FreeBSDAmd64).Zig());
    }
}

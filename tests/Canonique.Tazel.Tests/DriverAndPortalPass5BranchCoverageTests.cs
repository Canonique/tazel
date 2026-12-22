// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Label;
using Canonique.Tazel.Portal;
using Canonique.Tazel.Project;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class DriverAndPortalPass5BranchCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tazel-dp5-cov-{Guid.NewGuid():N}");
    private static readonly Version TestVersion = new(0, 7, 0);

    public DriverAndPortalPass5BranchCoverageTests()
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

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _ = cancellationToken;
            return Task.FromResult(respond(request));
        }
    }

    [Fact]
    public async Task CCPlannerCoversTriplesLibtoolStaticMinGwWindowsCoverageAndCustomCpu()
    {
        // All 6 OS arms of ClangTriple
        Assert.Contains("unknown-linux", Planner.ClangTriple("riscv64", Platform.LinuxAmd64), StringComparison.Ordinal);
        Assert.Contains("pc-windows", Planner.ClangTriple("riscv64", Platform.WindowsX64), StringComparison.Ordinal);
        Assert.Contains("apple-macos", Planner.ClangTriple("riscv64", Platform.MacOSArm64), StringComparison.Ordinal);
        Assert.Contains("unknown-freebsd", Planner.ClangTriple("riscv64", Platform.FreeBSDAmd64), StringComparison.Ordinal);
        Assert.Contains("unknown-openbsd", Planner.ClangTriple("riscv64", Platform.OpenBSDAmd64), StringComparison.Ordinal);
        Assert.Contains("unknown-dragonfly", Planner.ClangTriple("riscv64", Platform.DragonFlyBSDAmd64), StringComparison.Ordinal);

        var dir = Path.Combine(_root, "cc");
        var tools = Path.Combine(dir, "tools");
        var sys = Path.Combine(dir, "sys");
        Directory.CreateDirectory(tools);
        Directory.CreateDirectory(sys);
        var clang = Path.Combine(tools, "clang");
        var gcc = Path.Combine(tools, "gcc");
        var gxx = Path.Combine(tools, "g++");
        var ld = Path.Combine(tools, "ld");
        var libtool = Path.Combine(tools, "libtool");
        foreach (var f in new[] { clang, gcc, gxx, ld, libtool })
        {
            File.WriteAllText(f, "");
        }

        var hostMember = TemporaryModule.HostPlatformMember;
        File.WriteAllText(Path.Combine(dir, "MODULE.csx"), """
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "demo", Name = "cc5", Version = "1.0.0" });
            toolchains = Toolchains.Define("//tc:tc_mac", "//tc:tc_objc", "//tc:tc_mingw", "//tc:tc_win_gcc", "//tc:tc_win_ld", "//tc:tc_custom");
            """);
        File.WriteAllText(Path.Combine(dir, "a.c"), "int a(void) { return 0; }\n");
        File.WriteAllText(Path.Combine(dir, "b.m"), "int b(void) { return 0; }\n");
        var tcDir = Path.Combine(dir, "tc");
        Directory.CreateDirectory(tcDir);
        File.WriteAllText(Path.Combine(tcDir, "BUILD.csx"), $$"""
            using Canonique.Tazel.Dsl.Build.Toolchain.Prelude;
            using Canonique.Tazel.Dsl.Common;
            var riscv = Cpu.Define("riscv64", new() { ClangTriple = "riscv64", CompilerOptions = ["-march=rv64gc"] });
            var customPlat = Platform.Define("custom_rv", new() { Os = Os.Linux, Cpu = riscv, Abi = Abi.Gnu });
            CC.Toolchain("tc_mac", new() { ExecutionPlatform = Platform.{{hostMember}}, TargetPlatform = Platform.MacOSArm64, Tools = new() { CCompiler = @"{{clang}}", CppCompiler = @"{{clang}}", Archiver = @"{{libtool}}" } });
            ObjectiveC.Toolchain("tc_objc", new() { ExecutionPlatform = Platform.{{hostMember}}, TargetPlatform = Platform.MacOSArm64, Tools = new() { CCompiler = @"{{clang}}", CppCompiler = @"{{clang}}", Archiver = @"{{libtool}}" } });
            CC.Toolchain("tc_mingw", new() { ExecutionPlatform = Platform.{{hostMember}}, TargetPlatform = Platform.WindowsGnuX64, Tools = new() { CCompiler = @"{{clang}}", CppCompiler = @"{{clang}}", Archiver = @"{{libtool}}" } });
            CC.Toolchain("tc_win_gcc", new() { ExecutionPlatform = Platform.{{hostMember}}, TargetPlatform = Platform.WindowsX64, Tools = new() { CCompiler = @"{{gcc}}", CppCompiler = @"{{gxx}}", Archiver = @"{{libtool}}" } });
            CC.Toolchain("tc_win_ld", new() { ExecutionPlatform = Platform.{{hostMember}}, TargetPlatform = Platform.WindowsArm64, Tools = new() { CCompiler = @"{{gcc}}", CppCompiler = @"{{ld}}", Linker = @"{{ld}}", Archiver = @"{{libtool}}" } });
            CC.Toolchain("tc_custom", new() { ExecutionPlatform = Platform.{{hostMember}}, TargetPlatform = customPlat, Tools = new() { CCompiler = @"{{clang}}", CppCompiler = @"{{clang}}", Archiver = @"{{libtool}}" }, Sysroot = "sys" });
            """);
        File.WriteAllText(Path.Combine(dir, "BUILD.csx"), """
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.StaticLibrary("slib", new() { Sources = ["a.c"] });
            CC.SharedLibrary("shlib", new() { Sources = ["a.c"], LibraryVersion = new System.Version(1, 2, 3) });
            CC.Executable("fstatic", new() { Sources = ["a.c"], LinkingMode = LinkingMode.FullyStatic });
            ObjectiveC.StaticLibrary("objc_nomod", new() { Sources = ["a.c", "b.m"], EnableClangModules = false });
            ObjectiveC.StaticLibrary("objc_mod_bare", new() { Sources = ["b.m"], EnableClangModules = true });
            """);

        // macOS: libtool archiver, LibraryVersion, ObjC non-modules + bare modules + .c in ObjC
        var wsMac = await Workspace.LoadAsync(dir, new BuildContext(BuildMode.Debug, Platform.MacOSArm64), TestVersion);
        var pMac = new Planner(wsMac, new BuildOptions { Platform = Platform.MacOSArm64, Mode = BuildMode.Debug }, new ToolchainChooser(wsMac, Platform.MacOSArm64));
        Assert.Contains("-static", pMac.Plan(wsMac.Targets[Labels.Target("//:slib", PackageId.Root)]).Main!.Command);
        Assert.Contains("-current_version", pMac.Plan(wsMac.Targets[Labels.Target("//:shlib", PackageId.Root)]).Main!.Command);
        Assert.NotNull(pMac.Plan(wsMac.Targets[Labels.Target("//:objc_nomod", PackageId.Root)]).Main);
        Assert.NotNull(pMac.Plan(wsMac.Targets[Labels.Target("//:objc_mod_bare", PackageId.Root)]).Main);

        // WindowsGnuX64: --out-implib & --no-insert-timestamp & FullyStatic
        var wsMinGw = await Workspace.LoadAsync(dir, new BuildContext(BuildMode.Debug, Platform.WindowsGnuX64), TestVersion);
        var pMinGw = new Planner(wsMinGw, new BuildOptions { Platform = Platform.WindowsGnuX64, Mode = BuildMode.Debug }, new ToolchainChooser(wsMinGw, Platform.WindowsGnuX64));
        Assert.Contains(pMinGw.Plan(wsMinGw.Targets[Labels.Target("//:shlib", PackageId.Root)]).Main!.Command, a => a.StartsWith("-Wl,--out-implib,", StringComparison.Ordinal));
        Assert.Contains("-static", pMinGw.Plan(wsMinGw.Targets[Labels.Target("//:fstatic", PackageId.Root)]).Main!.Command);

        // Windows gcc linker + Windows ld linker + RequireClang failure under Coverage = true
        var wsWinGcc = await Workspace.LoadAsync(dir, new BuildContext(BuildMode.Debug, Platform.WindowsX64), TestVersion);
        var pWinGcc = new Planner(wsWinGcc, new BuildOptions { Platform = Platform.WindowsX64, Mode = BuildMode.Debug }, new ToolchainChooser(wsWinGcc, Platform.WindowsX64));
        Assert.Contains("-Wl,--no-insert-timestamp", pWinGcc.Plan(wsWinGcc.Targets[Labels.Target("//:fstatic", PackageId.Root)]).Main!.Command);
        var pCovErr = new Planner(wsWinGcc, new BuildOptions { Platform = Platform.WindowsX64, Mode = BuildMode.Debug, Coverage = true }, new ToolchainChooser(wsWinGcc, Platform.WindowsX64));
        Assert.Throws<ProjectException>(() => pCovErr.Plan(wsWinGcc.Targets[Labels.Target("//:slib", PackageId.Root)]));

        var wsWinLd = await Workspace.LoadAsync(dir, new BuildContext(BuildMode.Debug, Platform.WindowsArm64), TestVersion);
        var pWinLd = new Planner(wsWinLd, new BuildOptions { Platform = Platform.WindowsArm64, Mode = BuildMode.Debug }, new ToolchainChooser(wsWinLd, Platform.WindowsArm64));
        Assert.DoesNotContain("-Wl,--no-insert-timestamp", pWinLd.Plan(wsWinLd.Targets[Labels.Target("//:fstatic", PackageId.Root)]).Main!.Command);

        // Custom CPU + Sysroot
        var customPlat = wsMac.ResolvePlatform("//tc:custom_rv", "test");
        var wsCustom = await Workspace.LoadAsync(dir, new BuildContext(BuildMode.Debug, customPlat), TestVersion);
        var pCustom = new Planner(wsCustom, new BuildOptions { Platform = customPlat, Mode = BuildMode.Debug }, new ToolchainChooser(wsCustom, customPlat));
        var cmd = pCustom.Plan(wsCustom.Targets[Labels.Target("//:slib", PackageId.Root)]).Main!.Prerequisites[0].Command;
        Assert.Contains("--sysroot=sys", cmd);
        Assert.Contains("-march=rv64gc", cmd);
    }

    [Fact]
    public async Task ZigPlannerCoversModuleDirectMissingZigTargetSysrootEmitHeaderRpathAndClashingModules()
    {
        var dir = Path.Combine(_root, "zig");
        var sys = Path.Combine(dir, "sys");
        var pkgA = Path.Combine(dir, "a");
        var pkgB = Path.Combine(dir, "b");
        Directory.CreateDirectory(sys);
        Directory.CreateDirectory(pkgA);
        Directory.CreateDirectory(pkgB);
        var zigBin = Path.Combine(dir, "zig");
        var ccBin = Path.Combine(dir, "clang");
        File.WriteAllText(zigBin, "");
        File.WriteAllText(ccBin, "");

        var hostMember = TemporaryModule.HostPlatformMember;
        File.WriteAllText(Path.Combine(dir, "MODULE.csx"), """
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "demo", Name = "zig5", Version = "1.0.0" });
            toolchains = Toolchains.Define("//tc:z_lin", "//tc:z_mac", "//tc:c_lin", "//tc:c_mac");
            """);
        File.WriteAllText(Path.Combine(dir, "main.zig"), "pub fn main() void {}\n");
        File.WriteAllText(Path.Combine(dir, "extra.cpp"), "int f() { return 1; }\n");
        File.WriteAllText(Path.Combine(dir, "s.c"), "int s(void) { return 1; }\n");
        File.WriteAllText(Path.Combine(pkgA, "u.zig"), "pub const x = 1;\n");
        File.WriteAllText(Path.Combine(pkgA, "r.zig"), "pub const r = 2;\n");
        File.WriteAllText(Path.Combine(pkgB, "u.zig"), "pub const y = 3;\n");
        File.WriteAllText(Path.Combine(pkgA, "BUILD.csx"), """
            using Canonique.Tazel.Dsl.Build.Prelude;
            Zig.Module("util", new() { RootSourceFile = "u.zig", Visibility = Visibility.Public });
            Zig.Module("root", new() { RootSourceFile = "r.zig", Visibility = Visibility.Public });
            """);
        File.WriteAllText(Path.Combine(pkgB, "BUILD.csx"), """
            using Canonique.Tazel.Dsl.Build.Prelude;
            Zig.Module("util", new() { RootSourceFile = "u.zig", Visibility = Visibility.Public });
            """);
        var zigTcDir = Path.Combine(dir, "tc");
        Directory.CreateDirectory(zigTcDir);
        File.WriteAllText(Path.Combine(zigTcDir, "BUILD.csx"), $$"""
            using Canonique.Tazel.Dsl.Build.Toolchain.Prelude;
            using Canonique.Tazel.Dsl.Common;
            var noZigCpu = Cpu.Define("nozig", new() { ClangTriple = "riscv64" });
            Platform.Define("nozig_plat", new() { Os = Os.Linux, Cpu = noZigCpu, Abi = Abi.Gnu });
            Zig.Toolchain("z_lin", new() { ExecutionPlatform = Platform.{{hostMember}}, TargetPlatform = Platform.LinuxAmd64, Tools = new() { Zig = @"{{zigBin}}" }, Sysroot = "sys" });
            Zig.Toolchain("z_mac", new() { ExecutionPlatform = Platform.{{hostMember}}, TargetPlatform = Platform.MacOSArm64, Tools = new() { Zig = @"{{zigBin}}" } });
            CC.Toolchain("c_lin", new() { ExecutionPlatform = Platform.{{hostMember}}, TargetPlatform = Platform.LinuxAmd64, Tools = new() { CCompiler = @"{{ccBin}}", CppCompiler = @"{{ccBin}}", Archiver = @"{{ccBin}}" } });
            CC.Toolchain("c_mac", new() { ExecutionPlatform = Platform.{{hostMember}}, TargetPlatform = Platform.MacOSArm64, Tools = new() { CCompiler = @"{{ccBin}}", CppCompiler = @"{{ccBin}}", Archiver = @"{{ccBin}}" } });
            """);
        File.WriteAllText(Path.Combine(dir, "BUILD.csx"), """
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.SharedLibrary("csh", new() { Sources = ["s.c"] });
            Zig.StaticLibrary("zlib", new() { RootSourceFile = "main.zig", Sources = ["main.zig"], EmitHeader = "z.h", PositionIndependentCode = true });
            Zig.Executable("zapp", new() { RootSourceFile = "main.zig", CSources = ["extra.cpp"], Depends = [":csh", ":zlib"], ModuleImports = new() { ["u1"] = "//a:util", ["u2"] = "//b:util", ["r"] = "//a:root" } });
            """);

        var wsLin = await Workspace.LoadAsync(dir, new BuildContext(BuildMode.Debug, Platform.LinuxAmd64), TestVersion);
        var pLin = new Planner(wsLin, new BuildOptions { Platform = Platform.LinuxAmd64, Mode = BuildMode.Debug }, new ToolchainChooser(wsLin, Platform.LinuxAmd64));
        // Direct Zig.Module returns empty TargetProducts
        Assert.Null(pLin.Plan(wsLin.Targets[Labels.Target("//a:util", PackageId.Root)]).Main);
        // Static library with EmitHeader, PIC, Sysroot, explicit Sources
        var zlibCmd = pLin.Plan(wsLin.Targets[Labels.Target("//:zlib", PackageId.Root)]).Main!.Command;
        Assert.Contains("--sysroot", zlibCmd);
        Assert.Contains("-fPIC", zlibCmd);
        // Executable with shared lib ($ORIGIN), C++ source, clashing module names + "root" module
        var zappCmd = pLin.Plan(wsLin.Targets[Labels.Target("//:zapp", PackageId.Root)]).Main!.Command;
        Assert.Contains(zappCmd, a => a.StartsWith("$ORIGIN/", StringComparison.Ordinal));
        Assert.Contains("-cflags", zappCmd);

        // macOS rpath (@loader_path/)
        var wsMac = await Workspace.LoadAsync(dir, new BuildContext(BuildMode.Debug, Platform.MacOSArm64), TestVersion);
        var pMac = new Planner(wsMac, new BuildOptions { Platform = Platform.MacOSArm64, Mode = BuildMode.Debug }, new ToolchainChooser(wsMac, Platform.MacOSArm64));
        Assert.Contains(pMac.Plan(wsMac.Targets[Labels.Target("//:zapp", PackageId.Root)]).Main!.Command, a => a.StartsWith("@loader_path/", StringComparison.Ordinal));

        // Missing ZigTarget on custom CPU
        var noZigPlat = wsLin.ResolvePlatform("//tc:nozig_plat", "test");
        var pNoZig = new Planner(wsLin, new BuildOptions { Platform = noZigPlat, Mode = BuildMode.Debug }, new ToolchainChooser(wsLin, noZigPlat));
        Assert.Throws<ProjectException>(() => pNoZig.Plan(wsLin.Targets[Labels.Target("//:zlib", PackageId.Root)]));
    }

    [Fact]
    public async Task PortalModulesClientCoversErrorsCacheMissShaMismatchAndHighestPrerelease()
    {
        var ct = TestContext.Current.CancellationToken;
        // Non-HTTPS non-loopback rejected
        Assert.Throws<ProjectException>(() => new PortalModulesClient(new Uri("http://example.com")));

        // Highest with prereleases only vs releases
        var preOnly = new ModuleManifest("g", "m", [
            new ManifestVersion("1.0.0-alpha.1", DateTimeOffset.UtcNow, false, []),
            new ManifestVersion("1.0.0-beta.1", DateTimeOffset.UtcNow, false, []),
        ]);
        Assert.Equal("1.0.0-beta.1", PortalModulesClient.Highest(preOnly)!.Version);

        var cacheDir = Path.Combine(_root, "portal_cache");
        var vendorDir = Path.Combine(_root, "portal_vendor");
        Directory.CreateDirectory(vendorDir);
        var vendorSums = Path.Combine(vendorDir, "com.example.demo-1.0.0.tazel.tar.xz.sha256sums");
        File.WriteAllText(vendorSums, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa  com.example.demo-1.0.0.tazel.tar.xz\n");

        using var handler = new StubHttpHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("index.json", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("null", Encoding.UTF8, "application/json") };
            }

            if (path.EndsWith("badsums.tazel.tar.xz.sha256sums", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("aaaa  other.tar.xz\n") };
            }

            if (path.EndsWith("mismatch.tazel.tar.xz.sha256sums", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb  com.example.mismatch-1.0.0.tazel.tar.xz\n") };
            }

            if (path.EndsWith("com.example.mismatch-1.0.0.tazel.tar.xz", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes("tampered")) };
            }

            if (path.EndsWith("fail404.tazel.tar.xz.sha256sums", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc  com.example.fail404-1.0.0.tazel.tar.xz\n") };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var client = new PortalModulesClient(new Uri("http://127.0.0.1:8080"), handler, vendor: vendorDir, cache: cacheDir);
        // Vendored sha256sums hit
        Assert.Equal(new string('a', 64), await client.ArchiveSha256Async("com.example", "demo", "1.0.0", ct));
        // ManifestTextAsync cache miss + 404 -> null
        Assert.Null(await client.ManifestTextAsync("com.example", "missing", ct));
        // CatalogAsync returning JSON "null" -> ProjectException
        await Assert.ThrowsAsync<ProjectException>(() => client.CatalogAsync(ct));
        // ArchiveSha256Async 404 & missing entry in sums
        await Assert.ThrowsAsync<ProjectException>(() => client.ArchiveSha256Async("com.example", "nope", "1.0.0", ct));
        // DownloadAsync error branches: missing sums, bad sums entry, archive 404, archive SHA mismatch
        var dlDir = Path.Combine(_root, "dl");
        await Assert.ThrowsAsync<ProjectException>(() => client.DownloadAsync("com.example", "nope", "1.0.0", dlDir, ct));
        await Assert.ThrowsAsync<ProjectException>(() => client.DownloadAsync("com.example", "fail404", "1.0.0", dlDir, ct));
        await Assert.ThrowsAsync<ProjectException>(() => client.DownloadAsync("com.example", "mismatch", "1.0.0", dlDir, ct));
    }
}

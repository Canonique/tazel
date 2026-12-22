// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Canonique.Tazel.Cache;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Configuration;
using Canonique.Tazel.Output;
using Canonique.Tazel.Project;
using Spectre.Console;
using Xunit;
using Re = Build.Bazel.Remote.Execution.V2;

namespace Canonique.Tazel.Tests;

/// <summary>Pass 11 branch coverage for <see cref="Commands"/> remote cache checks and <see cref="ToolchainChooser"/>/<see cref="Host"/>.</summary>
[Collection("environment")]
public sealed class RemoteCacheAndToolchainsPass11BranchCoverageTests : IDisposable
{
    private const string BaseModule = """
        using Canonique.Tazel.Dsl.Module.Prelude;
        module = Module.Define(new() { Group = "demo", Name = "app", Version = "1.0.0" });
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "tazel-pass11-" + Guid.NewGuid().ToString("N"));

    public RemoteCacheAndToolchainsPass11BranchCoverageTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore transient cleanup locks on Windows.
        }
    }

    private sealed class FakeReapiState
    {
        public Re.ServerCapabilities Capabilities { get; set; } = new();
        public StatusCode? CapabilitiesError { get; set; }
    }

    private sealed class FakeCapabilitiesService(FakeReapiState state) : Re.Capabilities.CapabilitiesBase
    {
        public override Task<Re.ServerCapabilities> GetCapabilities(Re.GetCapabilitiesRequest request, ServerCallContext context)
        {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(context);
            if (state.CapabilitiesError is { } code)
            {
                throw new RpcException(new Grpc.Core.Status(code, "simulated capabilities failure"));
            }

            return Task.FromResult(state.Capabilities);
        }
    }

    private sealed class FakeActionCacheService : Re.ActionCache.ActionCacheBase
    {
        public override Task<Re.ActionResult> GetActionResult(Re.GetActionResultRequest request, ServerCallContext context)
        {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(context);
            throw new RpcException(new Grpc.Core.Status(StatusCode.NotFound, "not found"));
        }
    }

    private static async Task<(WebApplication App, string GrpcUrl)> StartReapiAsync(FakeReapiState state, CancellationToken cancel)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(options =>
            options.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http2));
        builder.Services.AddGrpc();
        builder.Services.AddSingleton(state);
        var app = builder.Build();
        app.MapGrpcService<FakeCapabilitiesService>();
        app.MapGrpcService<FakeActionCacheService>();
        await app.StartAsync(cancel);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        var uri = new Uri(address);
        return (app, $"grpc://127.0.0.1:{uri.Port}");
    }

    private async Task<(int Code, string Output)> RunCacheValidateRemoteAsync(string moduleTail, CancellationToken cancel)
    {
        var dir = Path.Combine(_root, "mod-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, ModuleFiles.ModuleFile), BaseModule + "\n" + moduleTail, cancel);
        await File.WriteAllTextAsync(Path.Combine(dir, ModuleFiles.BuildFile), "", cancel);

        using var writer = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Out = new AnsiConsoleOutput(writer),
        });
        var reporter = new Reporter(console, quiet: false, When.Never);
        var commands = new Commands(reporter, dir);
        var output = new OutputOptions(When.Never, When.Never, false, MessageFormat.RichStdio);
        var code = await commands.RunAsync(new CacheCheckCommand(output, Repair: false, Remote: true), cancel);
        return (code, writer.ToString());
    }

    [Fact]
    public async Task RemoteCacheValidateCoversReapiCapabilitiesExecutorAndSingleKeyBranches()
    {
        var cancel = TestContext.Current.CancellationToken;
        var state = new FakeReapiState();
        var (app, grpcUrl) = await StartReapiAsync(state, cancel);
        try
        {
            // 1. Full REAPI cache (with HighApi, SHA-256, UpdateEnabled, Zstd, ExecEnabled) + REAPI executor -> exit 0
            state.Capabilities = new Re.ServerCapabilities
            {
                LowApiVersion = new Build.Bazel.Semver.SemVer { Major = 2, Minor = 0 },
                HighApiVersion = new Build.Bazel.Semver.SemVer { Major = 2, Minor = 3 },
                CacheCapabilities = new Re.CacheCapabilities
                {
                    DigestFunctions = { Re.DigestFunction.Types.Value.Sha256 },
                    ActionCacheUpdateCapabilities = new Re.ActionCacheUpdateCapabilities { UpdateEnabled = true },
                    SupportedCompressors = { Re.Compressor.Types.Value.Zstd },
                },
                ExecutionCapabilities = new Re.ExecutionCapabilities
                {
                    DigestFunction = Re.DigestFunction.Types.Value.Sha256,
                    ExecEnabled = true,
                },
            };

            var (okCode, okOut) = await RunCacheValidateRemoteAsync(
                $$"""
                cache = Cache.Define(new() { Remote = Remote.From("{{grpcUrl}}", new() { Write = true }) });
                execution = Execution.Define(new() { Remote = Remote.From("{{grpcUrl}}", new()) });
                """,
                cancel);
            Assert.Equal(0, okCode);
            Assert.Contains("REAPI 2.0 to 2.3", okOut, StringComparison.Ordinal);
            Assert.Contains("offered, used", okOut, StringComparison.Ordinal);
            Assert.Contains("runs actions with SHA-256 digests", okOut, StringComparison.Ordinal);

            // 2. Empty capabilities (no HighApi, no SHA-256, no UpdateEnabled, no Zstd, ExecEnabled=false) -> exit 1
            state.Capabilities = new Re.ServerCapabilities();
            var (noShaCode, noShaOut) = await RunCacheValidateRemoteAsync(
                $$"""
                cache = Cache.Define(new() { Remote = Remote.From("{{grpcUrl}}", new()) });
                execution = Execution.Define(new() { Remote = Remote.From("{{grpcUrl}}", new()) });
                """,
                cancel);
            Assert.Equal(1, noShaCode);
            Assert.Contains("speaks REAPI; SHA-256: no", noShaOut, StringComparison.Ordinal);
            Assert.Contains("not offered", noShaOut, StringComparison.Ordinal);
            Assert.Contains("execution: disabled", noShaOut, StringComparison.Ordinal);

            // 3. Cache has SHA-256, UpdateEnabled=false, Write=true -> refused write -> exit 1
            state.Capabilities = new Re.ServerCapabilities
            {
                CacheCapabilities = new Re.CacheCapabilities
                {
                    DigestFunctions = { Re.DigestFunction.Types.Value.Sha256 },
                    ActionCacheUpdateCapabilities = new Re.ActionCacheUpdateCapabilities { UpdateEnabled = false },
                },
                ExecutionCapabilities = new Re.ExecutionCapabilities
                {
                    DigestFunction = Re.DigestFunction.Types.Value.Sha256,
                    ExecEnabled = true,
                },
            };
            var (readOnlyCode, _) = await RunCacheValidateRemoteAsync(
                $$"""
                cache = Cache.Define(new() { Remote = Remote.From("{{grpcUrl}}", new() { Write = true }) });
                """,
                cancel);
            Assert.Equal(1, readOnlyCode);

            // 4. Executor only (no cache.Remote) with gRPC Unavailable error -> exit 1
            state.CapabilitiesError = StatusCode.Unavailable;
            var (errCode, errOut) = await RunCacheValidateRemoteAsync(
                $$"""
                execution = Execution.Define(new() { Remote = Remote.From("{{grpcUrl}}", new()) });
                """,
                cancel);
            Assert.Equal(1, errCode);
            Assert.Contains("MODULE.csx sets none", errOut, StringComparison.Ordinal);

            // 5. Executor with non-REAPI URL (ProjectException caught by ExecutorCheckAsync) -> exit 1
            state.CapabilitiesError = null;
            var (badUrlCode, _) = await RunCacheValidateRemoteAsync(
                """
                execution = Execution.Define(new() { Remote = Remote.From("https://cache.example.com/", new()) });
                """,
                cancel);
            Assert.Equal(1, badUrlCode);

            // 6. Single encryption key (EncryptionKey only, DecryptionKey only) and single signing key (SigningKey only)
            state.Capabilities = new Re.ServerCapabilities
            {
                CacheCapabilities = new Re.CacheCapabilities
                {
                    DigestFunctions = { Re.DigestFunction.Types.Value.Sha256 },
                    ActionCacheUpdateCapabilities = new Re.ActionCacheUpdateCapabilities { UpdateEnabled = true },
                },
            };
            var (encKey, decKey) = CacheEncryptionKey.Generate();
            var (_, signKey) = CacheKey.Generate(SigningAlgorithm.Ed25519);

            var (encOnlyCode, encOnlyOut) = await RunCacheValidateRemoteAsync(
                $$"""
                cache = Cache.Define(new()
                {
                    Remote = Remote.From("{{grpcUrl}}", new()
                    {
                        EncryptionKey = "{{encKey}}",
                        SigningKey = "{{signKey}}",
                    }),
                });
                """,
                cancel);
            Assert.Equal(0, encOnlyCode);
            Assert.Contains("one key of the pair here", encOnlyOut, StringComparison.Ordinal);
            Assert.Contains("results are taken unsigned", encOnlyOut, StringComparison.Ordinal);

            var (decOnlyCode, decOnlyOut) = await RunCacheValidateRemoteAsync(
                $$"""
                cache = Cache.Define(new()
                {
                    Remote = Remote.From("{{grpcUrl}}", new()
                    {
                        DecryptionKey = "{{decKey}}",
                    }),
                });
                """,
                cancel);
            Assert.Equal(0, decOnlyCode);
            Assert.Contains("one key of the pair here", decOnlyOut, StringComparison.Ordinal);
        }
        finally
        {
            await app.StopAsync(CancellationToken.None);
            await app.DisposeAsync();
        }
    }

    private static void CreateStubExecutable(string dir, string name)
    {
        var fileName = OperatingSystem.IsWindows() ? name + ".exe" : name;
        var path = Path.Combine(dir, fileName);
        File.WriteAllText(path, "#!/bin/sh\nexit 0\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task ToolchainsHostDiscoveryCoversClangGccZigFallbacksAndErrors()
    {
        var cancel = TestContext.Current.CancellationToken;
        var workDir = Path.Combine(_root, "tc-host");
        Directory.CreateDirectory(workDir);
        await File.WriteAllTextAsync(Path.Combine(workDir, ModuleFiles.ModuleFile), BaseModule, cancel);
        await File.WriteAllTextAsync(Path.Combine(workDir, ModuleFiles.BuildFile), "", cancel);

        var workspace = await Workspace.LoadAsync(workDir, new BuildContext(BuildMode.Debug, Host.Platform), new Version(0, 7, 0));
        var previousPath = Environment.GetEnvironmentVariable("PATH");
        try
        {
            // 1. Empty/null PATH -> all HostToolsOf null; HostCC / Zig throw
            Environment.SetEnvironmentVariable("PATH", null);
            Assert.Null(Host.Which("definitely-not-a-tool"));
            Assert.Null(ToolchainChooser.HostToolsOf(Family.CC));
            Assert.Null(ToolchainChooser.HostToolsOf(Family.ObjectiveC));
            Assert.Null(ToolchainChooser.HostToolsOf(Family.Zig));

            var emptyChooser = new ToolchainChooser(workspace, Host.Platform);
            var ccErr = Assert.Throws<ProjectException>(() => emptyChooser.CC(Family.CC));
            Assert.Contains("clang, gcc or zig", ccErr.Message, StringComparison.Ordinal);
            var objcErr = Assert.Throws<ProjectException>(() => emptyChooser.CC(Family.ObjectiveC));
            Assert.DoesNotContain("gcc or zig", objcErr.Message, StringComparison.Ordinal);
            var zigErr = Assert.Throws<ProjectException>(() => emptyChooser.Zig());
            Assert.Contains("no zig on PATH", zigErr.Message, StringComparison.Ordinal);

            // 2. Non-executable file on Linux ignored by Host.Which; clang alone (no archiver) -> HostClang null
            var binClangOnly = Path.Combine(_root, "bin-clang-only");
            Directory.CreateDirectory(binClangOnly);
            CreateStubExecutable(binClangOnly, "clang");
            if (!OperatingSystem.IsWindows())
            {
                File.WriteAllText(Path.Combine(binClangOnly, "ar"), "not executable");
                File.SetUnixFileMode(Path.Combine(binClangOnly, "ar"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            Environment.SetEnvironmentVariable("PATH", binClangOnly);
            Assert.Null(ToolchainChooser.HostToolsOf(Family.CC));

            // Clang with ar only falls back to clang for C++ and ar for archiving.
            var binClangFallback = Path.Combine(_root, "bin-clang-fallback");
            Directory.CreateDirectory(binClangFallback);
            CreateStubExecutable(binClangFallback, "clang");
            CreateStubExecutable(binClangFallback, "ar");
            Environment.SetEnvironmentVariable("PATH", binClangFallback);
            Assert.Equal("clang on PATH", ToolchainChooser.HostToolsOf(Family.CC));
            var clangTc = new ToolchainChooser(workspace, Host.Platform).CC(Family.CC);
            Assert.Equal(clangTc.C.Program, clangTc.Cpp.Program);

            // GNU toolchain discovery requires the C compiler, C++ compiler, and an archiver.
            var binGcc = Path.Combine(_root, "bin-gcc");
            Directory.CreateDirectory(binGcc);
            CreateStubExecutable(binGcc, "gcc");
            Environment.SetEnvironmentVariable("PATH", binGcc);
            Assert.Null(ToolchainChooser.HostToolsOf(Family.CC));

            CreateStubExecutable(binGcc, "g++");
            Assert.Null(ToolchainChooser.HostToolsOf(Family.CC));

            CreateStubExecutable(binGcc, "ar");
            Assert.Equal("gcc on PATH", ToolchainChooser.HostToolsOf(Family.CC));
            Assert.Null(ToolchainChooser.HostToolsOf(Family.ObjectiveC));
            Assert.Equal("gcc on PATH", new ToolchainChooser(workspace, Host.Platform).CC(Family.CC).Name);

            CreateStubExecutable(binGcc, "gcc-ar");
            Assert.Equal("gcc on PATH", ToolchainChooser.HostToolsOf(Family.CC));

            // 5. zig only -> HostZig used for CC and Zig, null for ObjectiveC
            var binZig = Path.Combine(_root, "bin-zig");
            Directory.CreateDirectory(binZig);
            CreateStubExecutable(binZig, "zig");
            Environment.SetEnvironmentVariable("PATH", binZig);
            Assert.Equal("zig cc on PATH", ToolchainChooser.HostToolsOf(Family.CC));
            Assert.Equal("zig on PATH", ToolchainChooser.HostToolsOf(Family.Zig));
            Assert.Null(ToolchainChooser.HostToolsOf(Family.ObjectiveC));
            Assert.Equal("zig on PATH", new ToolchainChooser(workspace, Host.Platform).Zig().Name);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", previousPath);
        }
    }

    [Fact]
    public async Task ToolchainsArchiveReferencesAndConstraintWithoutDefaultValueCoverRemainingBranches()
    {
        var cancel = TestContext.Current.CancellationToken;
        var prevHome = Environment.GetEnvironmentVariable(TazelHome.Variable);
        var fakeHome = Path.Combine(_root, "tazel-home");
        var sha = new string('a', 64);
        var topDir = Path.Combine(fakeHome, "Toolchains", sha, "root");
        Directory.CreateDirectory(Path.Combine(topDir, "bin"));
        Directory.CreateDirectory(Path.Combine(topDir, "sysroot"));
        await File.WriteAllTextAsync(Path.Combine(fakeHome, "Toolchains", sha, ".tazel-complete"), "root", cancel);
        await File.WriteAllTextAsync(Path.Combine(topDir, "bin", "cc"), "#!/bin/sh\nexit 0\n", cancel);
        await File.WriteAllTextAsync(Path.Combine(topDir, "not-a-dir.txt"), "hello", cancel);

        Environment.SetEnvironmentVariable(TazelHome.Variable, fakeHome);
        try
        {
            var moduleWithTc = BaseModule + "\ntoolchains = Toolchains.Define(\"//:cc\");\n";

            // 1. Archive reference valid file for CCompiler + valid directory for Sysroot
            var modOk = Path.Combine(_root, "mod-arch-ok");
            Directory.CreateDirectory(modOk);
            await File.WriteAllTextAsync(Path.Combine(modOk, ModuleFiles.ModuleFile), moduleWithTc, cancel);
            await File.WriteAllTextAsync(
                Path.Combine(modOk, ModuleFiles.BuildFile),
                $$"""
                using Canonique.Tazel.Dsl.Build.Toolchain.Prelude;
                using Canonique.Tazel.Dsl.Common;
                var arch = Toolchain.Archive("https://example.invalid/tc.tar.xz", "{{sha}}");
                CC.Toolchain("cc", new()
                {
                    ExecutionPlatform = Platform.{{TemporaryModule.HostPlatformMember}},
                    TargetPlatform = Platform.{{TemporaryModule.HostPlatformMember}},
                    Tools = new() { CCompiler = arch.File("bin/cc"), Archiver = arch.File("bin/cc") },
                    Sysroot = arch.Directory("sysroot"),
                });
                """,
                cancel);
            var wsOk = await Workspace.LoadAsync(modOk, new BuildContext(BuildMode.Debug, Host.Platform), new Version(0, 7, 0));
            var chosen = new ToolchainChooser(wsOk, Host.Platform).CC(Family.CC);
            Assert.EndsWith("cc", chosen.C.Program, StringComparison.Ordinal);
            Assert.NotNull(chosen.Sysroot);

            // 2. Archive reference file passed as Sysroot -> throws "is a file of its archive, not a directory"
            var modBadSysroot = Path.Combine(_root, "mod-arch-bad-sysroot");
            Directory.CreateDirectory(modBadSysroot);
            await File.WriteAllTextAsync(Path.Combine(modBadSysroot, ModuleFiles.ModuleFile), moduleWithTc, cancel);
            await File.WriteAllTextAsync(
                Path.Combine(modBadSysroot, ModuleFiles.BuildFile),
                $$"""
                using Canonique.Tazel.Dsl.Build.Toolchain.Prelude;
                using Canonique.Tazel.Dsl.Common;
                var arch = Toolchain.Archive("https://example.invalid/tc.tar.xz", "{{sha}}");
                CC.Toolchain("cc", new()
                {
                    ExecutionPlatform = Platform.{{TemporaryModule.HostPlatformMember}},
                    TargetPlatform = Platform.{{TemporaryModule.HostPlatformMember}},
                    Tools = new() { CCompiler = arch.File("bin/cc"), Archiver = arch.File("bin/cc") },
                    Sysroot = arch.File("not-a-dir.txt"),
                });
                """,
                cancel);
            var wsBadSysroot = await Workspace.LoadAsync(modBadSysroot, new BuildContext(BuildMode.Debug, Host.Platform), new Version(0, 7, 0));
            var sysrootErr = Assert.Throws<ProjectException>(() => new ToolchainChooser(wsBadSysroot, Host.Platform).CC(Family.CC));
            Assert.Contains("not a directory", sysrootErr.Message, StringComparison.Ordinal);

            // 3. Archive reference directory passed as CCompiler -> throws "is a directory of its archive, not a program"
            var modBadTool = Path.Combine(_root, "mod-arch-bad-tool");
            Directory.CreateDirectory(modBadTool);
            await File.WriteAllTextAsync(Path.Combine(modBadTool, ModuleFiles.ModuleFile), moduleWithTc, cancel);
            await File.WriteAllTextAsync(
                Path.Combine(modBadTool, ModuleFiles.BuildFile),
                $$"""
                using Canonique.Tazel.Dsl.Build.Toolchain.Prelude;
                using Canonique.Tazel.Dsl.Common;
                var arch = Toolchain.Archive("https://example.invalid/tc.tar.xz", "{{sha}}");
                CC.Toolchain("cc", new()
                {
                    ExecutionPlatform = Platform.{{TemporaryModule.HostPlatformMember}},
                    TargetPlatform = Platform.{{TemporaryModule.HostPlatformMember}},
                    Tools = new() { CCompiler = arch.Directory("bin"), Archiver = arch.File("bin/cc") },
                });
                """,
                cancel);
            var wsBadTool = await Workspace.LoadAsync(modBadTool, new BuildContext(BuildMode.Debug, Host.Platform), new Version(0, 7, 0));
            var toolErr = Assert.Throws<ProjectException>(() => new ToolchainChooser(wsBadTool, Host.Platform).CC(Family.CC));
            Assert.Contains("not a program", toolErr.Message, StringComparison.Ordinal);

            // 4. ConstraintSetting with DefaultValue == null -> ValueOf reports "no value of ..."
            var modConstraint = Path.Combine(_root, "mod-constraint-nodefault");
            Directory.CreateDirectory(modConstraint);
            await File.WriteAllTextAsync(Path.Combine(modConstraint, ModuleFiles.ModuleFile), moduleWithTc, cancel);
            await File.WriteAllTextAsync(
                Path.Combine(modConstraint, ModuleFiles.BuildFile),
                $$"""
                using Canonique.Tazel.Dsl.Build.Toolchain.Prelude;
                using Canonique.Tazel.Dsl.Common;
                var arch = Toolchain.Archive("https://example.invalid/tc.tar.xz", "{{sha}}");
                var board = Constraint.Setting("board");
                var alpha = Constraint.Value(board, "alpha");
                var customPlat = Platform.Define("custom", new()
                {
                    Os = Platform.{{TemporaryModule.HostPlatformMember}}.Os,
                    Cpu = Platform.{{TemporaryModule.HostPlatformMember}}.Cpu,
                    Abi = Platform.{{TemporaryModule.HostPlatformMember}}.Abi,
                    Constraints = [alpha],
                });
                CC.Toolchain("cc", new()
                {
                    ExecutionPlatform = Platform.{{TemporaryModule.HostPlatformMember}},
                    TargetPlatform = customPlat,
                    Tools = new() { CCompiler = arch.File("bin/cc"), Archiver = arch.File("bin/cc") },
                });
                """,
                cancel);
            var wsConstraint = await Workspace.LoadAsync(modConstraint, new BuildContext(BuildMode.Debug, Host.Platform), new Version(0, 7, 0));
            var candidates = new ToolchainChooser(wsConstraint, Host.Platform).Candidates(Family.CC);
            Assert.Single(candidates);
            Assert.NotNull(candidates[0].Mismatch);
            Assert.Contains("no value of", candidates[0].Mismatch, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(TazelHome.Variable, prevHome);
        }
    }
}

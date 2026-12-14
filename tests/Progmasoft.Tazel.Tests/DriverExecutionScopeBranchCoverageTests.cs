// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Progmasoft.Tazel.Driver;
using Progmasoft.Tazel.Dsl.Build.Prelude;
using Progmasoft.Tazel.Dsl.Common;
using Progmasoft.Tazel.Dsl.Options;
using Progmasoft.Tazel.MicroVM;
using Xunit;

namespace Progmasoft.Tazel.Tests;

public sealed class DriverExecutionScopeBranchCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tazel-drv-scope-" + Guid.NewGuid().ToString("N"));

    public DriverExecutionScopeBranchCoverageTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task GuestCommandRunnerCoversEnvironmentRunCaptureAttachedAndWhich()
    {
        var ct = TestContext.Current.CancellationToken;

        // GuestEnvironment filters host-only vars and preserves custom vars
        var env = GuestCommandRunner.GuestEnvironment(new Dictionary<string, string>
        {
            ["PATH"] = "/host/path",
            ["HOME"] = "/host/home",
            ["CUSTOM_VAR"] = "keep-me",
        });
        Assert.Equal("keep-me", env["CUSTOM_VAR"]);
        Assert.NotEqual("/host/path", env["PATH"]);

        // RunAsync: ok, truncated output (> MaxOutput), timeout, user cancel, MicroVMException
        var mode = "ok";
        await using var instance = new FakeVmInstance((args, _, _, stdout, stderr, cancel) =>
        {
            if (mode == "ok")
            {
                stdout.Write("hello"u8);
                stderr.Write("warn"u8);
                return Task.FromResult(0);
            }

            if (mode == "truncate")
            {
                var chunk = new byte[1024 * 1024];
                for (var i = 0; i < 17; i++)
                {
                    stdout.Write(chunk, 0, chunk.Length);
                }

                return Task.FromResult(0);
            }

            if (mode == "delay")
            {
                return Task.Delay(TimeSpan.FromSeconds(10), cancel).ContinueWith(_ => 0, cancel, TaskContinuationOptions.None, TaskScheduler.Default);
            }

            throw new MicroVMException($"boom {args[0]}");
        });

        var outMs = new MemoryStream();
        var errMs = new MemoryStream();
        var runner = new GuestCommandRunner(instance, outMs, errMs);
        Assert.True(runner.Isolated);

        var rOk = await runner.RunAsync(["echo"], _root, new Dictionary<string, string>(), TimeSpan.FromSeconds(5), ct);
        Assert.Equal(0, rOk.ExitCode);
        Assert.Contains("hello", rOk.Output, StringComparison.Ordinal);

        mode = "truncate";
        var rTrunc = await runner.RunAsync(["big"], _root, new Dictionary<string, string>(), null, ct);
        Assert.Contains("cut at", rTrunc.Output, StringComparison.Ordinal);

        mode = "delay";
        var rTimeout = await runner.RunAsync(["slow"], _root, new Dictionary<string, string>(), TimeSpan.FromMilliseconds(30), ct);
        Assert.True(rTimeout.TimedOut);
        Assert.False(rTimeout.Canceled);

        using (var userCts = new CancellationTokenSource(30))
        {
            var rCancel = await runner.RunAsync(["slow"], _root, new Dictionary<string, string>(), null, userCts.Token);
            Assert.True(rCancel.Canceled);
            Assert.False(rCancel.TimedOut);
        }

        mode = "err";
        var rErr = await runner.RunAsync(["bad"], _root, new Dictionary<string, string>(), null, ct);
        Assert.Equal(-1, rErr.ExitCode);
        Assert.Contains("could not run in the MicroVM", rErr.Output, StringComparison.Ordinal);

        // CaptureAsync: ok & MicroVMException
        mode = "ok";
        var capOk = await runner.CaptureAsync(["echo"], _root, new Dictionary<string, string>(), ct);
        Assert.Equal((0, "hello", "warn"), capOk);

        mode = "err";
        var capErr = await runner.CaptureAsync(["bad"], _root, new Dictionary<string, string>(), ct);
        Assert.Equal(-1, capErr.ExitCode);
        Assert.Contains("could not run in the MicroVM", capErr.Errors, StringComparison.Ordinal);

        // RunAttachedAsync
        mode = "ok";
        Assert.Equal(0, await runner.RunAttachedAsync(["echo"], _root, new Dictionary<string, string>(), ct));
        Assert.True(outMs.Length > 0);
        Assert.True(errMs.Length > 0);

        // Which: relative with '/', missing full path, existing full path, missing bare name, Linux /usr/bin tool
        Assert.Null(runner.Which("rel/tool"));
        Assert.Null(runner.Which(Path.Combine(_root, "nope").Replace('\\', '/')));
        var existingFile = Path.Combine(_root, "tool");
        File.WriteAllText(existingFile, "x");
        var existingSlash = existingFile.Replace('\\', '/');
        Assert.Equal(existingSlash, runner.Which(existingSlash));
        Assert.Null(runner.Which("definitely-not-a-guest-tool-xyz"));
        if (OperatingSystem.IsLinux() && File.Exists("/usr/bin/env"))
        {
            Assert.NotNull(runner.Which("env"));
        }
    }

    [Fact]
    public async Task ExecutionScopeCoversHostAndSandboxedLifecycleBranches()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.False(ExecutionScope.Current.Sandboxed);
        Assert.False(HostCommandRunner.Instance.Isolated);

        // For() outside a module (catches ProjectException) and inside a module
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        await using (var sOut = ExecutionScope.For(outside, _ => { }))
        {
            Assert.False(sOut.Sandboxed);
            Assert.Same(HostCommandRunner.Instance, await sOut.RunnerAsync(ct));
            Assert.NotEmpty(await sOut.ActionEnvironmentAsync(ct));
            Assert.Null(await sOut.ScriptWorkerAsync(new BuildContext(BuildMode.Debug, Platform.LinuxAmd64, BuildSettingsRegistry.Empty), ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => sOut.GuestIdentityAsync(ct));
        }

        var modDir = Path.Combine(_root, "mod");
        Directory.CreateDirectory(modDir);
        File.WriteAllText(Path.Combine(modDir, "MODULE.csx"), "module = Module.Define(new() { Name = \"m\", Version = \"0.1.0\" });\n");
        await using (var sMod = ExecutionScope.For(modDir, _ => { }))
        {
            using (ExecutionScope.Enter(sMod))
            {
                Assert.Same(sMod, ExecutionScope.Current);
            }
        }

        // Sandboxed scope with FakeBackend: singular & plural CPUs, GuestIdentityAsync before & after InstanceAsync, RunnerAsync, StartWorkerAsync, DisposeAsync
        var statusLines = new List<string>();
        var backend = new FakeVmBackend();
        using (MicroVmBackends.Use(backend))
        {
            var opts1 = new TazelOptions
            {
                MicroVMMemory = new(512),
                MicroVMCpus = new(1),
            };
            await using var sb1 = ExecutionScope.Sandbox("tazel.options", opts1, modDir, statusLines.Add);
            Assert.True(sb1.Sandboxed);
            // GuestIdentityAsync before instance starts -> calls backend.GuestIdentityAsync
            Assert.Equal("fake-guest-id", await sb1.GuestIdentityAsync(ct));

            // ActionEnvironmentAsync sets TAZEL_GUEST_IMAGE
            var env = await sb1.ActionEnvironmentAsync(ct);
            Assert.Equal("fake-guest-id", env["TAZEL_GUEST_IMAGE"]);

            // RunnerAsync boots instance (1 processor singular) and second call hits cached _instance fast path
            var r1 = await sb1.RunnerAsync(ct);
            var r2 = await sb1.RunnerAsync(ct);
            Assert.True(r1.Isolated);
            Assert.True(r2.Isolated);
            Assert.Contains(statusLines, line => line.Contains("1 processor)", StringComparison.Ordinal));

            // GuestIdentityAsync after instance started -> reads _instance.GuestIdentity
            Assert.Equal("fake-guest-id", await sb1.GuestIdentityAsync(ct));

            // StartWorkerAsync in sandboxed scope -> GuestPluginHostTransport
            await using var worker = await sb1.StartWorkerAsync(ct);
            Assert.NotNull(worker.Input);
            await sb1.DisposeAsync();

            // Plural processors (2 processors)
            var opts2 = new TazelOptions
            {
                MicroVMMemory = new(512),
                MicroVMCpus = new(2),
            };
            await using var sb2 = ExecutionScope.Sandbox("tazel.options", opts2, modDir, statusLines.Add);
            _ = await sb2.RunnerAsync(ct);
            Assert.Contains(statusLines, line => line.Contains("2 processors)", StringComparison.Ordinal));
        }
    }

    private sealed class FakeVmBackend : IMicroVmBackend
    {
        public string Name => "fake";
        public string? Unavailable() => null;
        public MicroVmCapabilities GetCapabilities() => new(false, 4096, 8, true, "linux-x86_64");
        public Task<string> GuestIdentityAsync(CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            return Task.FromResult("fake-guest-id");
        }

        public Task<MicroVmInstance> CreateAsync(MicroVmSettings settings, CancellationToken cancel)
        {
            ArgumentNullException.ThrowIfNull(settings);
            cancel.ThrowIfCancellationRequested();
            return Task.FromResult<MicroVmInstance>(new FakeVmInstance((_, _, _, _, _, _) => Task.FromResult(0)));
        }
    }

    private sealed class FakeVmInstance(
        Func<IReadOnlyList<string>, IReadOnlyDictionary<string, string>, string, Stream, Stream, CancellationToken, Task<int>> run) : MicroVmInstance
    {
        public override string GuestIdentity => "fake-guest-id";

        public override Task<int> RunAsync(
            IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment, string directory, Stream output, Stream errors,
            CancellationToken cancel) => run(arguments, environment, directory, output, errors, cancel);

        public override Task<IGuestSession> OpenAsync(
            IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment, string directory, CancellationToken cancel)
        {
            ArgumentNullException.ThrowIfNull(arguments);
            ArgumentNullException.ThrowIfNull(environment);
            ArgumentNullException.ThrowIfNull(directory);
            cancel.ThrowIfCancellationRequested();
            return Task.FromResult<IGuestSession>(new FakeSession());
        }

        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeSession : IGuestSession
    {
        public Stream Input { get; } = new MemoryStream();
        public Stream Output { get; } = new MemoryStream();
        public Task<int> Exited { get; } = Task.FromResult(0);
        public string Diagnostics => "";
        public void Kill()
        {
            // No-op test double.
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

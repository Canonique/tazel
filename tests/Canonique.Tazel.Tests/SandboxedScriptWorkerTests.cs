// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Options;
using Canonique.Tazel.MicroVM;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>What runs inside the MicroVM of a sandboxed command: its project files and its attached programs.</summary>
public sealed class SandboxedScriptWorkerTests : IDisposable
{
    private readonly string _module = Directory.CreateTempSubdirectory("tazel-guest-").FullName;

    public void Dispose() => Directory.Delete(_module, recursive: true);

    [Fact]
    public async Task ProjectFilesRunInOneWorkerInsideTheGuestThatEndsWithTheCommand()
    {
        var cancel = TestContext.Current.CancellationToken;
        var backend = new Backend();
        using var use = MicroVmBackends.Use(backend);
        var build = new BuildContext(BuildMode.Debug, Platform.LinuxAmd64);
        var scope = ExecutionScope.Sandbox("tazel_options.txt", new TazelOptions(), _module, _ => { });

        var first = await scope.ScriptWorkerAsync(build, cancel);
        Assert.NotNull(first);
        Assert.Same(first, await scope.ScriptWorkerAsync(build, cancel));
        var (command, environment, directory) = Assert.Single(backend.Instance.Opened);
        Assert.Equal(["/tazel/plugin-host/tazel-plugin-host"], command);
        Assert.Equal(_module, directory);
        Assert.Equal(GuestPluginHostTransport.Environment, environment);
        var worker = Assert.Single(backend.Instance.Workers);
        Assert.False(worker.Exited.IsCompleted);

        await scope.DisposeAsync();

        // Asked to shut down, not killed.
        Assert.Equal(0, await worker.Exited);
        Assert.True(backend.Instance.Disposed);
    }

    [Fact]
    public async Task AnAttachedProgramRunsInTheGuestWithoutTheHostsOwnVariables()
    {
        var cancel = TestContext.Current.CancellationToken;
        var backend = new Backend();
        using var use = MicroVmBackends.Use(backend);
        await using var scope = ExecutionScope.Sandbox("tazel_options.txt", new TazelOptions(), _module, _ => { });
        var runner = await scope.RunnerAsync(cancel);
        var host = new Dictionary<string, string> { ["HOME"] = "/home/someone", ["GREETING"] = "hello" };

        var status = await runner.RunAttachedAsync(["/usr/bin/tool", "a b"], _module, host, cancel);

        Assert.Equal(7, status);
        var (command, environment, _) = Assert.Single(backend.Instance.Ran);
        Assert.Equal(["/usr/bin/tool", "a b"], command);
        Assert.Equal("hello", environment["GREETING"]);
        Assert.NotEqual("/home/someone", environment.GetValueOrDefault("HOME"));
    }

    private sealed class Backend : IMicroVmBackend
    {
        public Instance Instance { get; } = new();

        public string Name => "scripted";

        public string? Unavailable() => null;

        public MicroVmCapabilities GetCapabilities() => new(false, 4096, 8, true, "linux-x86_64");

        public Task<string> GuestIdentityAsync(CancellationToken cancel) => Task.FromResult(Instance.GuestIdentity);

        public Task<MicroVmInstance> CreateAsync(MicroVmSettings settings, CancellationToken cancel) =>
            Task.FromResult<MicroVmInstance>(Instance);
    }

    private sealed class Instance : MicroVmInstance
    {
        public List<(IReadOnlyList<string> Command, IReadOnlyDictionary<string, string> Environment, string Directory)> Opened { get; } = [];

        public List<(IReadOnlyList<string> Command, IReadOnlyDictionary<string, string> Environment, string Directory)> Ran { get; } = [];

        public List<ScriptedWorker> Workers { get; } = [];

        public bool Disposed { get; private set; }

        public override string GuestIdentity => "scripted-guest";

        public override Task<int> RunAsync(
            IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment, string directory, Stream output, Stream errors,
            CancellationToken cancel)
        {
            Ran.Add((arguments, environment, directory));
            return Task.FromResult(7);
        }

        public override Task<IGuestSession> OpenAsync(
            IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment, string directory, CancellationToken cancel)
        {
            Opened.Add((arguments, environment, directory));
            var worker = new ScriptedWorker((_, _) => Task.CompletedTask);
            Workers.Add(worker);
            return Task.FromResult<IGuestSession>(new Session(worker));
        }

        public override ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Session(ScriptedWorker worker) : IGuestSession
    {
        public Stream Input => worker.Input;

        public Stream Output => worker.Output;

        public Task<int> Exited => worker.Exited;

        public string Diagnostics => worker.Diagnostics;

        public void Kill() => worker.Kill();

        public ValueTask DisposeAsync() => worker.DisposeAsync();
    }
}

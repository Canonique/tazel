// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Dsl;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Module.Prelude;
using Canonique.Tazel.PluginHost;
using Canonique.Tazel.Project;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class TazelPluginHostClientBranchCoverageTests
{
    [Fact]
    public async Task PluginHostObserverAndConnectionCoverHandshakeCallbacksAndFailures()
    {
        var ct = TestContext.Current.CancellationToken;

        // Default fail-closed observer
        PluginHostObserver.None.Status("s");
        PluginHostObserver.None.Log("l");
        Assert.NotNull((await PluginHostObserver.None.RunProgramAsync(new ProgramRequest(1, "sh", [], null), ct)).Refusal);
        Assert.Null((await PluginHostObserver.None.FindProgramAsync(new FindProgramRequest(1, "sh"), ct)).Path);
        Assert.Null((await PluginHostObserver.None.EnvironmentValueAsync(new EnvironmentValueRequest(1, "K"), ct)).Value);

        // 1. Handshake failures: mismatch Welcome, Failed, EOF, unexpected kind, corrupt frame
        await AssertOpenThrowsAsync(async s =>
        {
            _ = await PluginHostProtocol.ReadAsync(s, ct);
            await PluginHostProtocol.WriteAsync(s, PluginHostMessageKind.Welcome, 0,
                PluginHostProtocol.Encode(new WelcomeMessage(99, "1.0.0", DslValueCodec.Schema, "0.8.0")), ct);
        }, ct);

        await AssertOpenThrowsAsync(async s =>
        {
            _ = await PluginHostProtocol.ReadAsync(s, ct);
            await PluginHostProtocol.WriteAsync(s, PluginHostMessageKind.Failed, 0,
                PluginHostProtocol.Encode(new FailedReply(FailureKind.Refused, "no")), ct);
        }, ct);

        await AssertOpenThrowsAsync(async s =>
        {
            _ = await PluginHostProtocol.ReadAsync(s, ct);
        }, ct);

        await AssertOpenThrowsAsync(async s =>
        {
            _ = await PluginHostProtocol.ReadAsync(s, ct);
            await PluginHostProtocol.WriteAsync(s, PluginHostMessageKind.Loaded, 0, ReadOnlyMemory<byte>.Empty, ct);
        }, ct);

        await AssertOpenThrowsAsync(async s =>
        {
            _ = await PluginHostProtocol.ReadAsync(s, ct);
            await s.WriteAsync(new byte[] { 255, 4, 0, 0, 0 }, ct);
        }, ct);

        // 2. Full connection lifecycle: RequestAsync ok, Failed(Reported), Failed(Canceled), timeout, Break, callbacks
        await WithTransportAsync(async (transport, worker) =>
        {
            var workerTask = Task.Run(async () =>
            {
                var hello = await PluginHostProtocol.ReadAsync(worker, ct);
                Assert.Equal(PluginHostMessageKind.Hello, hello!.Value.Kind);
                await PluginHostProtocol.WriteAsync(worker, PluginHostMessageKind.Welcome, 0,
                    PluginHostProtocol.Encode(new WelcomeMessage(1, "1.0.0", DslValueCodec.Schema, "0.8.0")), ct);

                // Req 1: ApplyPlugin -> Status callback + Applied
                var r1 = await PluginHostProtocol.ReadAsync(worker, ct);
                await PluginHostProtocol.WriteAsync(worker, PluginHostMessageKind.Status, r1!.Value.Id, PluginHostProtocol.EncodeText("hi"), ct);
                await PluginHostProtocol.WriteAsync(worker, PluginHostMessageKind.Applied, r1.Value.Id,
                    PluginHostProtocol.Encode(new AppliedReply(["Ns"])), ct);

                // Req 2: RunStep -> Log + FindProgram + RunProgram callbacks + Failed(Reported)
                var r2 = await PluginHostProtocol.ReadAsync(worker, ct);
                await PluginHostProtocol.WriteAsync(worker, PluginHostMessageKind.Log, r2!.Value.Id, PluginHostProtocol.EncodeText("log"), ct);
                await PluginHostProtocol.WriteAsync(worker, PluginHostMessageKind.FindProgram, PluginHostProtocol.WorkerRequest | 1,
                    PluginHostProtocol.Encode(new FindProgramRequest(r2.Value.Id, "sh")), ct);
                Assert.Equal(PluginHostMessageKind.FindProgramResult, (await PluginHostProtocol.ReadAsync(worker, ct))!.Value.Kind);
                await PluginHostProtocol.WriteAsync(worker, PluginHostMessageKind.RunProgram, PluginHostProtocol.WorkerRequest | 2,
                    PluginHostProtocol.Encode(new ProgramRequest(r2.Value.Id, "sh", [], null)), ct);
                Assert.Equal(PluginHostMessageKind.ProgramResult, (await PluginHostProtocol.ReadAsync(worker, ct))!.Value.Kind);
                await PluginHostProtocol.WriteAsync(worker, PluginHostMessageKind.Failed, r2.Value.Id,
                    PluginHostProtocol.Encode(new FailedReply(FailureKind.Reported, "fail")), ct);

                // Req 3: Evaluate -> GetEnvironmentValue callback + Failed(Canceled)
                var r3 = await PluginHostProtocol.ReadAsync(worker, ct);
                await PluginHostProtocol.WriteAsync(worker, PluginHostMessageKind.GetEnvironmentValue, PluginHostProtocol.WorkerRequest | 3,
                    PluginHostProtocol.Encode(new EnvironmentValueRequest(r3!.Value.Id, "K")), ct);
                Assert.Equal(PluginHostMessageKind.EnvironmentValueResult, (await PluginHostProtocol.ReadAsync(worker, ct))!.Value.Kind);
                await PluginHostProtocol.WriteAsync(worker, PluginHostMessageKind.Failed, r3.Value.Id,
                    PluginHostProtocol.Encode(new FailedReply(FailureKind.Canceled, "canceled")), ct);

                // Req 4: timeout triggers Break
                _ = await PluginHostProtocol.ReadAsync(worker, ct);
                worker.Socket.Shutdown(SocketShutdown.Send);
                transport.CompleteExit(0);
            }, ct);

            await using var conn = await PluginHostConnection.OpenAsync(transport, "1.0.0", ct);
            Assert.Equal("0.8.0", conn.Welcome.WorkerVersion);

            var body1 = await conn.RequestAsync(PluginHostMessageKind.ApplyPlugin, [], PluginHostMessageKind.Applied, PluginHostObserver.None, null, ct);
            Assert.Single(PluginHostProtocol.DecodeApplied(body1).Imports);

            await Assert.ThrowsAsync<PluginHostFailure>(() =>
                conn.RequestAsync(PluginHostMessageKind.RunStep, [], PluginHostMessageKind.StepDone, PluginHostObserver.None, null, ct));

            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                conn.RequestAsync(PluginHostMessageKind.Evaluate, [], PluginHostMessageKind.Evaluated, PluginHostObserver.None, null, ct));

            await Assert.ThrowsAsync<PluginHostException>(() =>
                conn.RequestAsync(PluginHostMessageKind.Evaluate, [], PluginHostMessageKind.Evaluated, PluginHostObserver.None, TimeSpan.FromMilliseconds(50), ct));

            // Request after Broken throws immediately
            await Assert.ThrowsAsync<PluginHostException>(() =>
                conn.RequestAsync(PluginHostMessageKind.Evaluate, [], PluginHostMessageKind.Evaluated, PluginHostObserver.None, null, ct));

            conn.Break("second break is no-op");
            await workerTask;
        }, ct);
    }

    [Fact]
    public async Task PluginHostSessionCoversModuleBuildValidationAndErrors()
    {
        var ct = TestContext.Current.CancellationToken;
        var build = new BuildContext(BuildMode.Debug, Platform.LinuxAmd64, BuildSettingsRegistry.Empty);

        await WithTransportAsync(async (transport, worker) =>
        {
            var workerTask = Task.Run(async () =>
            {
                try
                {
                    _ = await PluginHostProtocol.ReadAsync(worker, ct);
                    await PluginHostProtocol.WriteAsync(worker, PluginHostMessageKind.Welcome, 0,
                        PluginHostProtocol.Encode(new WelcomeMessage(1, PluginHostSession.PluginApiVersion, DslValueCodec.Schema, "0.8.0")), ct);

                    // 1. RunModuleAsync valid
                    var m1 = await PluginHostProtocol.ReadAsync(worker, ct);
                    await PluginHostProtocol.WriteAsync(worker, PluginHostMessageKind.Evaluated, m1!.Value.Id,
                        PluginHostProtocol.Encode(new EvaluatedReply([], [], DslValueCodec.Encode(new ModuleGlobals(), typeof(ModuleGlobals)))), ct);

                    // 2. RunModuleAsync with unexpected target -> PluginHostException
                    var m2 = await PluginHostProtocol.ReadAsync(worker, ct);
                    await PluginHostProtocol.WriteAsync(worker, PluginHostMessageKind.Evaluated, m2!.Value.Id,
                        PluginHostProtocol.Encode(new EvaluatedReply([new DeclaredTarget(0, 0, "t", 1, 0, [])], [], [])), ct);

                    // 3. RunBuildAsync with non-empty ModuleGlobals -> PluginHostException
                    var m3 = await PluginHostProtocol.ReadAsync(worker, ct);
                    await PluginHostProtocol.WriteAsync(worker, PluginHostMessageKind.Evaluated, m3!.Value.Id,
                        PluginHostProtocol.Encode(new EvaluatedReply([], [], [1])), ct);

                    // 4. RunBuildAsync with invalid family/kind -> PluginHostException
                    var m4 = await PluginHostProtocol.ReadAsync(worker, ct);
                    await PluginHostProtocol.WriteAsync(worker, PluginHostMessageKind.Evaluated, m4!.Value.Id,
                        PluginHostProtocol.Encode(new EvaluatedReply([new DeclaredTarget(99, 99, "t", 1, 0, [])], [], [])), ct);

                    // 5. RunBuildAsync with non-step target having non-zero StepHandle -> PluginHostException
                    var m5 = await PluginHostProtocol.ReadAsync(worker, ct);
                    await PluginHostProtocol.WriteAsync(worker, PluginHostMessageKind.Evaluated, m5!.Value.Id,
                        PluginHostProtocol.Encode(new EvaluatedReply([new DeclaredTarget((int)Family.CC, (int)TargetKind.Executable, "t", 1, 5, [])], [], [])), ct);

                    // 6. RunBuildAsync with valid CC executable target + invalid toolchain family
                    var m6 = await PluginHostProtocol.ReadAsync(worker, ct);
                    var exeBytes = DslValueCodec.Encode(new CCExecutableSettings(), typeof(CCExecutableSettings));
                    await PluginHostProtocol.WriteAsync(worker, PluginHostMessageKind.Evaluated, m6!.Value.Id,
                        PluginHostProtocol.Encode(new EvaluatedReply([new DeclaredTarget((int)Family.CC, (int)TargetKind.Executable, "app", 1, 0, exeBytes)], [], [])), ct);

                    var m7 = await PluginHostProtocol.ReadAsync(worker, ct);
                    await PluginHostProtocol.WriteAsync(worker, PluginHostMessageKind.Evaluated, m7!.Value.Id,
                        PluginHostProtocol.Encode(new EvaluatedReply([], [new DeclaredToolchain(99, "badtc", 1, [])], [])), ct);

                    // 8. RunBuildAsync worker returns Failed -> ProjectException
                    var m8 = await PluginHostProtocol.ReadAsync(worker, ct);
                    await PluginHostProtocol.WriteAsync(worker, PluginHostMessageKind.Failed, m8!.Value.Id,
                        PluginHostProtocol.Encode(new FailedReply(FailureKind.Reported, "bad script")), ct);

                    // Shutdown
                    _ = await PluginHostProtocol.ReadAsync(worker, ct);
                }
                finally
                {
                    worker.Socket.Shutdown(SocketShutdown.Send);
                    transport.CompleteExit(0);
                }
            }, ct);

            await using var session = new PluginHostSession([], _ => Task.FromResult<IPluginHostTransport>(transport), "/mod", build);
            await session.StartAsync(_ => { }, ct);
            Assert.Equal("0.8.0", session.WorkerVersion);
            Assert.True(session.MayRunPrograms);
            Assert.Empty(session.References);

            Assert.NotNull(await session.RunModuleAsync("MODULE.csx", [], null, ct));
            await Assert.ThrowsAsync<PluginHostException>(() => session.RunModuleAsync("MODULE.csx", [], null, ct));
            await Assert.ThrowsAsync<PluginHostException>(() => session.RunBuildAsync("BUILD.csx", new DeclarationScope("", "BUILD.csx"), [], build, null, ct));
            await Assert.ThrowsAsync<PluginHostException>(() => session.RunBuildAsync("BUILD.csx", new DeclarationScope("", "BUILD.csx"), [], build, null, ct));
            await Assert.ThrowsAsync<PluginHostException>(() => session.RunBuildAsync("BUILD.csx", new DeclarationScope("", "BUILD.csx"), [], build, null, ct));

            var appScope = new DeclarationScope("", "BUILD.csx");
            await session.RunBuildAsync("BUILD.csx", appScope, [], build, null, ct);
            Assert.Single(appScope.Targets);

            await Assert.ThrowsAsync<PluginHostException>(() => session.RunBuildAsync("BUILD.csx", new DeclarationScope("", "BUILD.csx"), [], build, null, ct));
            await Assert.ThrowsAsync<ProjectException>(() => session.RunBuildAsync("BUILD.csx", new DeclarationScope("", "BUILD.csx"), [], build, null, ct));

            await session.DisposeAsync();
            await workerTask;
        }, ct);
    }

    private static async Task AssertOpenThrowsAsync(Func<NetworkStream, Task> workerBehavior, CancellationToken ct)
    {
        await WithTransportAsync(async (transport, worker) =>
        {
            var task = Task.Run(async () =>
            {
                try
                {
                    await workerBehavior(worker);
                }
                finally
                {
                    worker.Socket.Shutdown(SocketShutdown.Send);
                    transport.CompleteExit(1);
                }
            }, ct);
            await Assert.ThrowsAsync<PluginHostException>(() => PluginHostConnection.OpenAsync(transport, "1.0.0", ct));
            await task;
        }, ct);
    }

    private static async Task WithTransportAsync(Func<LoopbackTransport, NetworkStream, Task> body, CancellationToken ct)
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        var port = ((IPEndPoint)listener.LocalEndPoint!).Port;
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var accept = listener.AcceptAsync(ct);
        await client.ConnectAsync(IPAddress.Loopback, port, ct);
        using var server = await accept;
        using var clientStream = new NetworkStream(client, ownsSocket: false);
        using var serverStream = new NetworkStream(server, ownsSocket: false);
        await using var transport = new LoopbackTransport(clientStream);
        await body(transport, serverStream);
    }

    private sealed class LoopbackTransport(NetworkStream stream) : IPluginHostTransport
    {
        private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Stream Input => stream;
        public Stream Output => stream;
        public Task<int> Exited => _exited.Task;
        public string Diagnostics => "diag line";
        public void CompleteExit(int code) => _exited.TrySetResult(code);
        public void Kill() => _exited.TrySetResult(1);
        public ValueTask DisposeAsync()
        {
            _exited.TrySetResult(0);
            return ValueTask.CompletedTask;
        }
    }
}

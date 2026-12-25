// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

extern alias pluginhost;

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Dsl.Common;
using Xunit;
using PhApplyReq = pluginhost::Canonique.Tazel.PluginHost.ApplyPluginRequest;
using PhCodec = pluginhost::Canonique.Tazel.PluginHost.DslValueCodec;
using PhEnvReply = pluginhost::Canonique.Tazel.PluginHost.EnvironmentValueReply;
using PhEvalReq = pluginhost::Canonique.Tazel.PluginHost.EvaluateRequest;
using PhFailureKind = pluginhost::Canonique.Tazel.PluginHost.FailureKind;
using PhHello = pluginhost::Canonique.Tazel.PluginHost.HelloMessage;
using PhKind = pluginhost::Canonique.Tazel.PluginHost.PluginHostMessageKind;
using PhKnown = pluginhost::Canonique.Tazel.PluginHost.KnownSetting;
using PhLoadReq = pluginhost::Canonique.Tazel.PluginHost.LoadPluginRequest;
using PhProgram = pluginhost::Canonique.Tazel.PluginHost.Program;
using PhProto = pluginhost::Canonique.Tazel.PluginHost.PluginHostProtocol;
using PhRunStep = pluginhost::Canonique.Tazel.PluginHost.RunStepRequest;
using PhScriptKind = pluginhost::Canonique.Tazel.PluginHost.ScriptKind;
using PhServer = pluginhost::Canonique.Tazel.PluginHost.PluginHostServer;

namespace Canonique.Tazel.Tests;

public sealed class PluginHostServerBranchCoverageTests
{
    [Fact]
    public async Task PluginHostServerHandshakeRefusalsAndProtocolErrorsCoverAllBranches()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.NotEmpty(PhServer.PluginApi);
        Assert.NotEmpty(PhServer.WorkerVersion);

        // 1. Immediate EOF on handshake -> Refused
        using (var empty = new MemoryStream())
        using (var outMs = new MemoryStream())
        {
            var server = new PhServer(empty, outMs, TextWriter.Null);
            Assert.Equal(PhProgram.Refused, await server.RunAsync(ct));
        }

        // 2. Non-Hello first message -> ProtocolError
        await RunSingleAsync(async (client, serverTask) =>
        {
            await PhProto.WriteAsync(client, PhKind.Shutdown, 0, ReadOnlyMemory<byte>.Empty, ct);
            Assert.Equal(PhProgram.ProtocolError, await serverTask);
        }, ct);

        // 3. Hello with non-zero Id -> ProtocolError
        await RunSingleAsync(async (client, serverTask) =>
        {
            await PhProto.WriteAsync(client, PhKind.Hello, 1,
                PhProto.Encode(new PhHello(1, 1, PhServer.PluginApi, PhCodec.Schema)), ct);
            Assert.Equal(PhProgram.ProtocolError, await serverTask);
        }, ct);

        // 4. Protocol version mismatch -> Failed(Refused) + Refused exit
        await RunSingleAsync(async (client, serverTask) =>
        {
            await PhProto.WriteAsync(client, PhKind.Hello, 0,
                PhProto.Encode(new PhHello(99, 100, PhServer.PluginApi, PhCodec.Schema)), ct);
            var reply = await PhProto.ReadAsync(client, ct);
            Assert.Equal(PhKind.Failed, reply!.Value.Kind);
            Assert.Equal(PhFailureKind.Refused, PhProto.DecodeFailed(reply.Value.Body).Kind);
            Assert.Equal(PhProgram.Refused, await serverTask);
        }, ct);

        // 5. PluginApi mismatch -> Failed(Refused)
        await RunSingleAsync(async (client, serverTask) =>
        {
            await PhProto.WriteAsync(client, PhKind.Hello, 0,
                PhProto.Encode(new PhHello(1, 1, "9.9.9", PhCodec.Schema)), ct);
            var reply = await PhProto.ReadAsync(client, ct);
            Assert.Equal(PhKind.Failed, reply!.Value.Kind);
            Assert.Equal(PhProgram.Refused, await serverTask);
        }, ct);

        // 6. Schema mismatch -> Failed(Refused)
        await RunSingleAsync(async (client, serverTask) =>
        {
            await PhProto.WriteAsync(client, PhKind.Hello, 0,
                PhProto.Encode(new PhHello(1, 1, PhServer.PluginApi, "wrong-schema")), ct);
            var reply = await PhProto.ReadAsync(client, ct);
            Assert.Equal(PhKind.Failed, reply!.Value.Kind);
            Assert.Equal(PhProgram.Refused, await serverTask);
        }, ct);

        // 7. IOException from input stream -> ProtocolError
        using (var broken = new BrokenReadStream())
        using (var outMs = new MemoryStream())
        {
            var server = new PhServer(broken, outMs, TextWriter.Null);
            Assert.Equal(PhProgram.ProtocolError, await server.RunAsync(ct));
        }
    }

    [Fact]
    public async Task PluginHostServerDispatchRequestsAndErrorsCoverAllBranches()
    {
        var ct = TestContext.Current.CancellationToken;
        var builtInPlatform = PlatformWire.Encode(Platform.LinuxAmd64);

        // 1. Valid handshake -> LoadPlugin(refused), ApplyPlugin(not loaded), Evaluate(not loaded, bad mode, bad platform, empty module, empty build, bad PE), RunStep(unknown handle), Cancel(unknown id), Shutdown
        await RunSingleAsync(async (client, serverTask) =>
        {
            await HandshakeOkAsync(client, ct);

            // LoadPlugin refused (relative directory)
            await PhProto.WriteAsync(client, PhKind.LoadPlugin, 1,
                PhProto.Encode(new PhLoadReq("p1", "g", "n", "1.0", "relative", "a.dll", [])), ct);
            var r1 = await PhProto.ReadAsync(client, ct);
            Assert.Equal(PhKind.Failed, r1!.Value.Kind);

            // ApplyPlugin unloaded
            await PhProto.WriteAsync(client, PhKind.ApplyPlugin, 2,
                PhProto.Encode(new PhApplyReq("p1", builtInPlatform, 0, "/root")), ct);
            var r2 = await PhProto.ReadAsync(client, ct);
            Assert.Equal(PhKind.Failed, r2!.Value.Kind);

            // Evaluate unloaded plugin
            await PhProto.WriteAsync(client, PhKind.Evaluate, 3,
                PhProto.Encode(new PhEvalReq(PhScriptKind.Build, "BUILD.csx", "", [], builtInPlatform, 0, ["p1"], [])), ct);
            var r3 = await PhProto.ReadAsync(client, ct);
            Assert.Equal(PhKind.Failed, r3!.Value.Kind);

            // Evaluate invalid BuildMode -> PluginHostProtocolException -> Failed(Refused)
            await PhProto.WriteAsync(client, PhKind.Evaluate, 4,
                PhProto.Encode(new PhEvalReq(PhScriptKind.Build, "BUILD.csx", "", [], builtInPlatform, 99, [], [])), ct);
            var r4 = await PhProto.ReadAsync(client, ct);
            Assert.Equal(PhKind.Failed, r4!.Value.Kind);

            // Evaluate invalid Platform -> Failed(Refused)
            await PhProto.WriteAsync(client, PhKind.Evaluate, 5,
                PhProto.Encode(new PhEvalReq(PhScriptKind.Build, "BUILD.csx", "", [], "{bad", 0, [], [])), ct);
            var r5 = await PhProto.ReadAsync(client, ct);
            Assert.Equal(PhKind.Failed, r5!.Value.Kind);

            // Evaluate empty image (Module & Build) -> Evaluated
            await PhProto.WriteAsync(client, PhKind.Evaluate, 6,
                PhProto.Encode(new PhEvalReq(PhScriptKind.Module, "MODULE.csx", "", [], builtInPlatform, 0, [], [])), ct);
            var r6 = await PhProto.ReadAsync(client, ct);
            Assert.Equal(PhKind.Evaluated, r6!.Value.Kind);

            await PhProto.WriteAsync(client, PhKind.Evaluate, 7,
                PhProto.Encode(new PhEvalReq(PhScriptKind.Build, "BUILD.csx", "", [], builtInPlatform, 0, [], [])), ct);
            var r7 = await PhProto.ReadAsync(client, ct);
            Assert.Equal(PhKind.Evaluated, r7!.Value.Kind);

            // Evaluate corrupt PE image -> BadImageFormatException -> Failed(Refused)
            await PhProto.WriteAsync(client, PhKind.Evaluate, 8,
                PhProto.Encode(new PhEvalReq(PhScriptKind.Build, "BUILD.csx", "", [1, 2, 3, 4], builtInPlatform, 0, [], [])), ct);
            var r8 = await PhProto.ReadAsync(client, ct);
            Assert.Equal(PhKind.Failed, r8!.Value.Kind);
            Assert.Equal(PhFailureKind.Refused, PhProto.DecodeFailed(r8.Value.Body).Kind);

            // Evaluate valid .NET assembly with no Submission#0.<Factory> -> BadImageFormatException
            var dslBytes = await File.ReadAllBytesAsync(typeof(Canonique.Tazel.Dsl.DslException).Assembly.Location, ct);
            await PhProto.WriteAsync(client, PhKind.Evaluate, 9,
                PhProto.Encode(new PhEvalReq(PhScriptKind.Build, "BUILD.csx", "", dslBytes, builtInPlatform, 0, [], [])), ct);
            var r9 = await PhProto.ReadAsync(client, ct);
            Assert.Equal(PhKind.Failed, r9!.Value.Kind);

            // RunStep unknown handle -> Failed(Refused)
            await PhProto.WriteAsync(client, PhKind.RunStep, 10,
                PhProto.Encode(new PhRunStep(999, "//a:b", "/m", "/p", "/o", [], new Dictionary<string, string>(), builtInPlatform, 0, [])), ct);
            var r10 = await PhProto.ReadAsync(client, ct);
            Assert.Equal(PhKind.Failed, r10!.Value.Kind);

            // Cancel unknown id (no-op) + Shutdown
            await PhProto.WriteAsync(client, PhKind.Cancel, 777, ReadOnlyMemory<byte>.Empty, ct);
            await PhProto.WriteAsync(client, PhKind.Shutdown, 0, ReadOnlyMemory<byte>.Empty, ct);
            Assert.Equal(0, await serverTask);
        }, ct);

        // 2. Duplicate request id -> ProtocolError
        await RunSingleAsync(async (client, serverTask) =>
        {
            await HandshakeOkAsync(client, ct);
            await PhProto.WriteAsync(client, PhKind.Evaluate, 1,
                PhProto.Encode(new PhEvalReq(PhScriptKind.Build, "BUILD.csx", "", [], builtInPlatform, 0, [], [])), ct);
            _ = await PhProto.ReadAsync(client, ct);
            await PhProto.WriteAsync(client, PhKind.Evaluate, 1,
                PhProto.Encode(new PhEvalReq(PhScriptKind.Build, "BUILD.csx", "", [], builtInPlatform, 0, [], [])), ct);
            Assert.Equal(PhProgram.ProtocolError, await serverTask);
        }, ct);

        // 3. Invalid request id (0 and WorkerRequest bit) -> ProtocolError
        await RunSingleAsync(async (client, serverTask) =>
        {
            await HandshakeOkAsync(client, ct);
            await PhProto.WriteAsync(client, PhKind.Evaluate, 0,
                PhProto.Encode(new PhEvalReq(PhScriptKind.Build, "BUILD.csx", "", [], builtInPlatform, 0, [], [])), ct);
            Assert.Equal(PhProgram.ProtocolError, await serverTask);
        }, ct);

        await RunSingleAsync(async (client, serverTask) =>
        {
            await HandshakeOkAsync(client, ct);
            await PhProto.WriteAsync(client, PhKind.Evaluate, PhProto.WorkerRequest | 1,
                PhProto.Encode(new PhEvalReq(PhScriptKind.Build, "BUILD.csx", "", [], builtInPlatform, 0, [], [])), ct);
            Assert.Equal(PhProgram.ProtocolError, await serverTask);
        }, ct);

        // 4. Unexpected callback reply id -> ProtocolError
        await RunSingleAsync(async (client, serverTask) =>
        {
            await HandshakeOkAsync(client, ct);
            await PhProto.WriteAsync(client, PhKind.EnvironmentValueResult, PhProto.WorkerRequest | 99,
                PhProto.Encode(new PhEnvReply("v", null)), ct);
            Assert.Equal(PhProgram.ProtocolError, await serverTask);
        }, ct);

        // 5. Worker-only message kind from Tazel -> ProtocolError
        await RunSingleAsync(async (client, serverTask) =>
        {
            await HandshakeOkAsync(client, ct);
            await PhProto.WriteAsync(client, PhKind.Loaded, 1, ReadOnlyMemory<byte>.Empty, ct);
            Assert.Equal(PhProgram.ProtocolError, await serverTask);
        }, ct);

        // 6. Clean EOF after handshake -> exit 0
        await RunSingleAsync(async (client, serverTask) =>
        {
            await HandshakeOkAsync(client, ct);
            client.Socket.Shutdown(SocketShutdown.Send);
            Assert.Equal(0, await serverTask);
        }, ct);
    }

    [Fact]
    public async Task ABuildSettingThatDoesNotFitItsKindIsRefusedByTheWorker()
    {
        var ct = TestContext.Current.CancellationToken;
        await RunSingleAsync(async (client, serverTask) =>
        {
            await HandshakeOkAsync(client, ct);
            var known = new PhKnown("//:x", Canonique.Tazel.Dsl.Build.Prelude.BuildSettingKind.Int, ["many"], "BUILD.csx:1");
            await PhProto.WriteAsync(client, PhKind.Evaluate, 1, PhProto.Encode(new PhEvalReq(
                PhScriptKind.Build, "BUILD.csx", "", [], PlatformWire.Encode(Platform.LinuxAmd64), 0, [], [], [known])), ct);

            var reply = await PhProto.ReadAsync(client, ct);

            Assert.Equal(PhKind.Failed, reply!.Value.Kind);
            Assert.Contains("//:x", PhProto.DecodeFailed(reply.Value.Body).Message, StringComparison.Ordinal);
            client.Socket.Shutdown(SocketShutdown.Send);
            await serverTask;
        }, ct);
    }

    private static async Task HandshakeOkAsync(NetworkStream client, CancellationToken ct)
    {
        await PhProto.WriteAsync(client, PhKind.Hello, 0,
            PhProto.Encode(new PhHello(1, 1, PhServer.PluginApi, PhCodec.Schema)), ct);
        var welcome = await PhProto.ReadAsync(client, ct);
        Assert.Equal(PhKind.Welcome, welcome!.Value.Kind);
    }

    private static async Task RunSingleAsync(Func<NetworkStream, Task<int>, Task> body, CancellationToken ct)
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        var port = ((IPEndPoint)listener.LocalEndPoint!).Port;
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var accept = listener.AcceptAsync(ct);
        await client.ConnectAsync(IPAddress.Loopback, port, ct);
        using var serverSock = await accept;
        using var clientStream = new NetworkStream(client, ownsSocket: false);
        using var serverStream = new NetworkStream(serverSock, ownsSocket: false);
        var server = new PhServer(serverStream, serverStream, TextWriter.Null);
        var serverTask = Task.Run(() => server.RunAsync(ct), ct);
        await body(clientStream, serverTask);
    }

    private sealed class BrokenReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 0;
        public override long Position { get; set; }
        public override void Flush()
        {
            // No-op test double.
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("broken");
        public override long Seek(long offset, SeekOrigin origin) => 0;
        public override void SetLength(long value)
        {
            // No-op test double.
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            // No-op test double.
        }
    }
}

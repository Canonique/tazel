// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

extern alias guest;

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using GuestAgent = guest::Progmasoft.Tazel.Guest.Agent;
using GuestLibc = guest::Progmasoft.Tazel.Guest.Libc;
using GuestMessageKind = guest::Progmasoft.Tazel.MicroVM.MessageKind;
using GuestProtocol = guest::Progmasoft.Tazel.MicroVM.MicroVMProtocol;
using GuestRunRequest = guest::Progmasoft.Tazel.MicroVM.RunRequest;
using GuestShare = guest::Progmasoft.Tazel.Guest.Share;
using GuestVsockStream = guest::Progmasoft.Tazel.Guest.VsockStream;

namespace Progmasoft.Tazel.Tests;

public sealed class MicroVMGuestBranchCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tazel-mvm-guest-cov-" + Guid.NewGuid().ToString("N"));

    public MicroVMGuestBranchCoverageTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void GuestLibcSockaddrVMEqualityCoversAllFields()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var a = new GuestLibc.SockaddrVM { Family = 40, Reserved = 0, Port = 1024, Cid = 3, Zero = 0 };
        var same = new GuestLibc.SockaddrVM { Family = 40, Reserved = 0, Port = 1024, Cid = 3, Zero = 0 };
        Assert.True(a == same);
        Assert.False(a != same);
        Assert.True(a.Equals((object)same));
        Assert.False(a.Equals("not-a-sockaddr"));
        Assert.Equal(a.GetHashCode(), same.GetHashCode());

        Assert.False(a.Equals(a with { Family = 1 }));
        Assert.False(a.Equals(a with { Reserved = 1 }));
        Assert.False(a.Equals(a with { Port = 2048 }));
        Assert.False(a.Equals(a with { Cid = 4 }));
        Assert.False(a.Equals(a with { Zero = 1 }));
    }

    [Fact]
    public Task GuestVsockStreamReadsWritesAndHandlesClosedFdOnLinux() =>
        OperatingSystem.IsLinux() ? GuestVsockStreamLinuxAsync() : Task.CompletedTask;

    [SupportedOSPlatform("linux")]
    private static async Task GuestVsockStreamLinuxAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        var port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var acceptTask = listener.AcceptAsync(ct);
        await client.ConnectAsync(IPAddress.Loopback, port, ct);
        using var server = await acceptTask;

        var invalid = new GuestVsockStream(-1);
        Assert.True(invalid.CanRead);
        Assert.False(invalid.CanSeek);
        Assert.True(invalid.CanWrite);
        Assert.Throws<NotSupportedException>(() => invalid.Length);
        Assert.Throws<NotSupportedException>(() => invalid.Position);
        Assert.Throws<NotSupportedException>(() => invalid.Position = 0);
        Assert.Throws<NotSupportedException>(() => invalid.Seek(0, SeekOrigin.Begin));
        Assert.Throws<NotSupportedException>(() => invalid.SetLength(0));
        invalid.Flush();
        Assert.Throws<IOException>(() => invalid.Read(new byte[4], 0, 4));
        Assert.Throws<IOException>(() => invalid.Write([1, 2], 0, 2));
        invalid.Dispose();
        invalid.Dispose();

        using var dupHandle = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var accept2 = listener.AcceptAsync(ct);
        await dupHandle.ConnectAsync(IPAddress.Loopback, port, ct);
        using var peer = await accept2;
        var dupFd = Dup(peer.Handle.ToInt32());
        Assert.True(dupFd >= 0);
        using var vs = new GuestVsockStream(dupFd);
        vs.Write([], 0, 0);
        await vs.WriteAsync("hello"u8.ToArray(), 0, 5, ct);
        await vs.WriteAsync("!"u8.ToArray().AsMemory(), ct);
        var recv = new byte[6];
        var total = 0;
        while (total < 6)
        {
            total += await dupHandle.ReceiveAsync(recv.AsMemory(total), ct);
        }

        Assert.Equal("hello!", Encoding.ASCII.GetString(recv));

        await dupHandle.SendAsync("world"u8.ToArray(), ct);
        var readBuf = new byte[5];
        var n = await vs.ReadAsync(readBuf.AsMemory(), ct);
        Assert.True(n > 0);
        Assert.StartsWith(Encoding.ASCII.GetString(readBuf, 0, n), "world", StringComparison.Ordinal);
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "dup", SetLastError = true)]
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.SafeDirectories)]
    private static extern int Dup(int fd);

    [Fact]
    public Task GuestAgentServeAsyncHandlesAllProtocolMessagesOnLinux() =>
        OperatingSystem.IsLinux() ? GuestAgentServeLinuxAsync() : Task.CompletedTask;

    [SupportedOSPlatform("linux")]
    private async Task GuestAgentServeLinuxAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.NotEmpty(GuestAgent.Version);

        // Find() branches
        var binDir = Path.Combine(_root, "bin");
        Directory.CreateDirectory(binDir);
        var nonExec = Path.Combine(binDir, "tool");
        File.WriteAllText(nonExec, "#!/bin/sh\n");
        var execFile = Path.Combine(binDir, "runme");
        File.WriteAllText(execFile, "#!/bin/sh\nexit 0\n");
        File.SetUnixFileMode(execFile, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Assert.Equal(execFile, GuestAgent.Find(execFile, binDir));
        Assert.Null(GuestAgent.Find(Path.Combine(binDir, "missing"), binDir));
        Assert.Equal(execFile, GuestAgent.Find("runme", binDir));
        Assert.Null(GuestAgent.Find("tool", binDir));
        Assert.NotNull(GuestAgent.Find("sh", null!));

        var agent = new GuestAgent([new GuestShare("s0", _root, false)]);
        using var off = new ManualResetEventSlim();

        // 1. Hello -> Ready
        await WithLoopbackPairAsync(async (client, server) =>
        {
            var serve = agent.ServeAsync(server, off);
            await GuestProtocol.WriteAsync(client, GuestMessageKind.Hello, ReadOnlyMemory<byte>.Empty, ct);
            var reply = await GuestProtocol.ReadAsync(client, ct);
            Assert.Equal(GuestMessageKind.Ready, reply!.Value.Kind);
            Assert.Contains(" 2", Encoding.UTF8.GetString(reply.Value.Payload), StringComparison.Ordinal);
            await serve;
        }, ct);

        // 2. PowerOff sets ManualResetEventSlim
        await WithLoopbackPairAsync(async (client, server) =>
        {
            var serve = agent.ServeAsync(server, off);
            await GuestProtocol.WriteAsync(client, GuestMessageKind.PowerOff, ReadOnlyMemory<byte>.Empty, ct);
            await serve;
            Assert.True(off.IsSet);
        }, ct);

        // 3. Empty EOF stream, unknown first message & broken stream
        using (var emptyServe = new MemoryStream())
        {
            await agent.ServeAsync(emptyServe, off);
        }

        using (var emptyForward = new MemoryStream())
        {
            await GuestAgent.ForwardAsync(emptyForward, null);
        }

        await WithLoopbackPairAsync(async (client, server) =>
        {
            var serve = agent.ServeAsync(server, off);
            await GuestProtocol.WriteAsync(client, GuestMessageKind.Stop, ReadOnlyMemory<byte>.Empty, ct);
            await serve;
        }, ct);

        await WithLoopbackPairAsync(async (client, server) =>
        {
            var serve = agent.ServeAsync(server, off);
            await client.WriteAsync(new byte[] { 1, 255, 255, 255, 255 }, ct);
            await serve;
        }, ct);

        // 4. Run error cases: empty args, outside share, missing dir, missing program
        foreach (var bad in new[]
        {
            new GuestRunRequest([], new Dictionary<string, string>(), _root),
            new GuestRunRequest(["sh"], new Dictionary<string, string>(), "/etc"),
            new GuestRunRequest(["sh"], new Dictionary<string, string>(), Path.Combine(_root, "no-such-dir")),
            new GuestRunRequest(["definitely-not-a-program-xyz"], new Dictionary<string, string>(), _root),
        })
        {
            await WithLoopbackPairAsync(async (client, server) =>
            {
                var serve = agent.ServeAsync(server, off);
                await GuestProtocol.WriteAsync(client, GuestMessageKind.Run, GuestProtocol.Encode(bad), ct);
                var reply = await GuestProtocol.ReadAsync(client, ct);
                Assert.Equal(GuestMessageKind.Error, reply!.Value.Kind);
                await serve;
            }, ct);
        }

        // 5. Run real command (stdout + stderr + exit code)
        await WithLoopbackPairAsync(async (client, server) =>
        {
            var serve = agent.ServeAsync(server, off);
            var req = new GuestRunRequest(
                ["/bin/sh", "-c", "echo out-line; echo err-line >&2; exit 7"],
                new Dictionary<string, string> { ["PATH"] = GuestAgent.DefaultPath },
                _root);
            await GuestProtocol.WriteAsync(client, GuestMessageKind.Run, GuestProtocol.Encode(req), ct);
            var stdout = new StringBuilder();
            var stderr = new StringBuilder();
            var exit = -1;
            while (true)
            {
                var msg = await GuestProtocol.ReadAsync(client, ct);
                if (msg is null)
                {
                    break;
                }

                if (msg.Value.Kind == GuestMessageKind.Output)
                {
                    var text = Encoding.UTF8.GetString(msg.Value.Payload, 1, msg.Value.Payload.Length - 1);
                    if (msg.Value.Payload[0] == 1)
                    {
                        stdout.Append(text);
                    }
                    else
                    {
                        stderr.Append(text);
                    }
                }
                else if (msg.Value.Kind == GuestMessageKind.Exit)
                {
                    exit = GuestProtocol.DecodeStatus(msg.Value.Payload);
                    break;
                }
            }

            Assert.Equal(7, exit);
            Assert.Contains("out-line", stdout.ToString(), StringComparison.Ordinal);
            Assert.Contains("err-line", stderr.ToString(), StringComparison.Ordinal);
            client.Socket.Shutdown(SocketShutdown.Send);
            await serve;
        }, ct);

        // 6. Open interactive command (Input + CloseInput -> Output + Exit)
        await WithLoopbackPairAsync(async (client, server) =>
        {
            var serve = agent.ServeAsync(server, off);
            var req = new GuestRunRequest(["/bin/cat"], new Dictionary<string, string> { ["PATH"] = GuestAgent.DefaultPath }, _root);
            await GuestProtocol.WriteAsync(client, GuestMessageKind.Open, GuestProtocol.Encode(req), ct);
            await GuestProtocol.WriteAsync(client, GuestMessageKind.Input, "ping\n"u8.ToArray(), ct);
            await GuestProtocol.WriteAsync(client, GuestMessageKind.CloseInput, ReadOnlyMemory<byte>.Empty, ct);
            var stdout = new StringBuilder();
            var exit = -1;
            while (true)
            {
                var msg = await GuestProtocol.ReadAsync(client, ct);
                if (msg is null)
                {
                    break;
                }

                if (msg.Value.Kind == GuestMessageKind.Output)
                {
                    stdout.Append(Encoding.UTF8.GetString(msg.Value.Payload, 1, msg.Value.Payload.Length - 1));
                }
                else if (msg.Value.Kind == GuestMessageKind.Exit)
                {
                    exit = GuestProtocol.DecodeStatus(msg.Value.Payload);
                    break;
                }
            }

            Assert.Equal(0, exit);
            Assert.Equal("ping\n", stdout.ToString());
            client.Socket.Shutdown(SocketShutdown.Send);
            await serve;
        }, ct);

        // 7. ForwardAsync direct edge cases (closed input IOException, CloseInput, Stop)
        using (var from = new MemoryStream())
        {
            await GuestProtocol.WriteAsync(from, GuestMessageKind.Input, "x"u8.ToArray(), ct);
            await GuestProtocol.WriteAsync(from, GuestMessageKind.CloseInput, ReadOnlyMemory<byte>.Empty, ct);
            await GuestProtocol.WriteAsync(from, GuestMessageKind.Stop, ReadOnlyMemory<byte>.Empty, ct);
            from.Position = 0;
            using var throwingInput = new ThrowingWriteStream();
            await GuestAgent.ForwardAsync(from, throwingInput);
        }
    }

    private static async Task WithLoopbackPairAsync(Func<NetworkStream, NetworkStream, Task> action, CancellationToken ct)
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
        await action(clientStream, serverStream);
    }

    private sealed class ThrowingWriteStream : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get; set; }
        public override void Flush()
        {
            // No-op test double.
        }

        public override int Read(byte[] buffer, int offset, int count) => 0;
        public override long Seek(long offset, SeekOrigin origin) => 0;
        public override void SetLength(long value)
        {
            // No-op test double.
        }

        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("broken pipe");
    }
}

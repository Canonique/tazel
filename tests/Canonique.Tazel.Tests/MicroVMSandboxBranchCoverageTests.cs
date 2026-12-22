// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.MicroVM;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class MicroVMSandboxBranchCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tazel-mvm-sbx-cov-" + Guid.NewGuid().ToString("N"));

    public MicroVMSandboxBranchCoverageTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public Task SandboxFullLifecycleAndErrorPathsOverFakeMonitorOnLinux() =>
        OperatingSystem.IsLinux() ? SandboxLifecycleLinuxAsync() : Task.CompletedTask;

    [SupportedOSPlatform("linux")]
    private async Task SandboxLifecycleLinuxAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var shareDir = Path.Combine(_root, "share");
        Directory.CreateDirectory(shareDir);

        // Fake virtiofsd script: creates --socket-path file and sleeps.
        var virtiofsd = WriteScript("fake-virtiofsd.sh", """
            #!/bin/sh
            for arg in "$@"; do
              case "$arg" in
                --socket-path=*) touch "${arg#--socket-path=}" ;;
              esac
            done
            sleep 30
            """);

        // 1. Failing virtiofsd exits early -> WaitForAsync throws MicroVMException.
        var badVirtiofsd = WriteScript("bad-virtiofsd.sh", "#!/bin/sh\nexit 9\n");
        var dummyMonitor = WriteScript("dummy-monitor.sh", "#!/bin/sh\nexit 0\n");
        await Assert.ThrowsAsync<MicroVMException>(() => Sandbox.StartAsync(
            new MicroVMFiles("vmlinux", "initramfs", dummyMonitor, badVirtiofsd),
            [new SharedDirectory(shareDir, false)],
            new MicroVMSize(256, 1),
            ct));

        // 2. Failing monitor exits early with stderr and console log -> WaitUntilReadyAsync throws with ConsoleTail.
        var badMonitor = WriteScript("bad-monitor.sh", """
            #!/bin/sh
            for arg in "$@"; do
              case "$arg" in
                file=*) echo "kernel panic line" > "${arg#file=}" ;;
              esac
            done
            echo "monitor err" >&2
            exit 3
            """);
        var monErr = await Assert.ThrowsAsync<MicroVMException>(() => Sandbox.StartAsync(
            new MicroVMFiles("vmlinux", "initramfs", badMonitor, virtiofsd),
            [new SharedDirectory(shareDir, false)],
            new MicroVMSize(256, 1),
            ct));
        Assert.Contains("Cloud Hypervisor ended with 3", monErr.Message, StringComparison.Ordinal);
        Assert.Contains("kernel panic line", monErr.Message, StringComparison.Ordinal);

        // 2b. Failing monitor with no console.log -> ConsoleTail handles missing file cleanly.
        var badMonitorNoConsole = WriteScript("bad-monitor-noconsole.sh", "#!/bin/sh\necho 'no log' >&2\nexit 4\n");
        var monErr2 = await Assert.ThrowsAsync<MicroVMException>(() => Sandbox.StartAsync(
            new MicroVMFiles("vmlinux", "initramfs", badMonitorNoConsole, virtiofsd),
            [new SharedDirectory(shareDir, false)],
            new MicroVMSize(256, 1),
            ct));
        Assert.Contains("Cloud Hypervisor ended with 4", monErr2.Message, StringComparison.Ordinal);

        // 3. Full fake monitor + in-process Unix domain socket server driving Ready (v2), RunAsync, OpenAsync, DisposeAsync.
        var vsockPathFile = Path.Combine(_root, "vsock-path.txt");
        var powerOffFile = Path.Combine(_root, "poweroff.flag");
        var fakeMonitor = WriteScript("fake-monitor.sh", $$"""
            #!/bin/sh
            for arg in "$@"; do
              case "$arg" in
                cid=3,socket=*) printf '%s' "${arg#cid=3,socket=}" > "{{vsockPathFile}}" ;;
                file=*) echo "boot ok" > "${arg#file=}" ;;
              esac
            done
            while [ ! -f "{{powerOffFile}}" ]; do sleep 0.05; done
            """);

        using var serverCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var mode = "v2";
        var runMode = "ok";
        var openMode = "ok";
        var powerOffSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var serverTask = Task.Run(async () =>
        {
            while (!File.Exists(vsockPathFile) || new FileInfo(vsockPathFile).Length == 0)
            {
                await Task.Delay(20, serverCts.Token);
            }

            var sockPath = File.ReadAllText(vsockPathFile).Trim();
            using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(sockPath));
            listener.Listen(16);
            var connectAttempt = 0;
            while (!serverCts.IsCancellationRequested)
            {
                Socket conn;
                try
                {
                    conn = await listener.AcceptAsync(serverCts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                var attempt = Interlocked.Increment(ref connectAttempt);
                _ = Task.Run(async () =>
                {
                    using (conn)
                    await using (var ns = new NetworkStream(conn, ownsSocket: false))
                    {
                        // Read CONNECT 1024\n
                        var line = new List<byte>();
                        var b = new byte[1];
                        while (await ns.ReadAsync(b, serverCts.Token) == 1 && b[0] != '\n')
                        {
                            line.Add(b[0]);
                        }

                        if (attempt == 1)
                        {
                            // Close immediately during CONNECT to hit ReceiveAsync == 0 branch.
                            return;
                        }

                        if (attempt == 2)
                        {
                            // Reject handshake to exercise ConnectAsync non-OK + WaitUntilReadyAsync retry.
                            await ns.WriteAsync("ERR\n"u8.ToArray(), serverCts.Token);
                            return;
                        }

                        await ns.WriteAsync("OK 1024\n"u8.ToArray(), serverCts.Token);
                        var msg = await MicroVMProtocol.ReadAsync(ns, serverCts.Token);
                        switch (msg?.Kind)
                        {
                            case MessageKind.Hello:
                                if (attempt == 3)
                                {
                                    // Non-Ready reply to Hello exercises WaitUntilReadyAsync non-Ready retry.
                                    await MicroVMProtocol.WriteAsync(ns, MessageKind.Error, "warming up"u8.ToArray(), serverCts.Token);
                                    break;
                                }

                                var ready = mode == "v1" ? "0.6.0" : MicroVMProtocol.ReadyText("0.8.0");
                                await MicroVMProtocol.WriteAsync(ns, MessageKind.Ready, Encoding.UTF8.GetBytes(ready), serverCts.Token);
                                break;
                            case MessageKind.Run:
                                if (runMode == "ok")
                                {
                                    await MicroVMProtocol.WriteAsync(ns, MessageKind.Output, (byte[])[1, .. "out"u8], serverCts.Token);
                                    await MicroVMProtocol.WriteAsync(ns, MessageKind.Output, (byte[])[2, .. "err"u8], serverCts.Token);
                                    await MicroVMProtocol.WriteAsync(ns, MessageKind.Exit, MicroVMProtocol.EncodeStatus(0), serverCts.Token);
                                }
                                else if (runMode == "error")
                                {
                                    await MicroVMProtocol.WriteAsync(ns, MessageKind.Error, "bad cmd"u8.ToArray(), serverCts.Token);
                                }
                                else if (runMode == "unexpected")
                                {
                                    await MicroVMProtocol.WriteAsync(ns, MessageKind.Ready, "x"u8.ToArray(), serverCts.Token);
                                }

                                // runMode == "eof" simply closes socket
                                break;
                            case MessageKind.Open:
                                if (openMode == "ok")
                                {
                                    var inp = await MicroVMProtocol.ReadAsync(ns, serverCts.Token);
                                    await MicroVMProtocol.WriteAsync(ns, MessageKind.Output, (byte[])[1, .. inp!.Value.Payload], serverCts.Token);
                                    await MicroVMProtocol.WriteAsync(ns, MessageKind.Output, (byte[])[2, .. "part"u8], serverCts.Token);
                                    await MicroVMProtocol.WriteAsync(ns, MessageKind.Output, (byte[])[2, .. "-line\n"u8], serverCts.Token);
                                    _ = await MicroVMProtocol.ReadAsync(ns, serverCts.Token); // CloseInput
                                    await MicroVMProtocol.WriteAsync(ns, MessageKind.Exit, MicroVMProtocol.EncodeStatus(0), serverCts.Token);
                                }
                                else if (openMode == "error")
                                {
                                    await MicroVMProtocol.WriteAsync(ns, MessageKind.Error, "open failed"u8.ToArray(), serverCts.Token);
                                }
                                else if (openMode == "unexpected")
                                {
                                    await MicroVMProtocol.WriteAsync(ns, MessageKind.Ready, "x"u8.ToArray(), serverCts.Token);
                                }

                                break;
                            case MessageKind.PowerOff:
                                File.WriteAllText(powerOffFile, "1");
                                powerOffSeen.TrySetResult();
                                break;
                            default:
                                throw new InvalidOperationException($"Unexpected message {msg?.Kind}");
                        }
                    }
                }, serverCts.Token);
            }
        }, serverCts.Token);

        try
        {
            await using var sandbox = await Sandbox.StartAsync(
                new MicroVMFiles("vmlinux", "initramfs", fakeMonitor, virtiofsd),
                [new SharedDirectory(shareDir, false)],
                new MicroVMSize(256, 1),
                ct);

            // RunAsync: ok, error, unexpected, eof
            using (var o = new MemoryStream())
            using (var e = new MemoryStream())
            {
                Assert.Equal(0, await sandbox.RunAsync(["echo"], shareDir, o, e, ct));
                Assert.Equal("out", Encoding.UTF8.GetString(o.ToArray()));
                Assert.Equal("err", Encoding.UTF8.GetString(e.ToArray()));
            }

            runMode = "error";
            await Assert.ThrowsAsync<MicroVMException>(() => sandbox.RunAsync(["echo"], shareDir, Stream.Null, Stream.Null, ct));

            runMode = "unexpected";
            await Assert.ThrowsAsync<MicroVMException>(() => sandbox.RunAsync(["echo"], shareDir, Stream.Null, Stream.Null, ct));

            runMode = "eof";
            await Assert.ThrowsAsync<MicroVMException>(() => sandbox.RunAsync(["echo"], shareDir, Stream.Null, Stream.Null, ct));

            // OpenAsync: ok, error, unexpected, eof
            await using (var session = await sandbox.OpenAsync(["cat"], Sandbox.Environment, shareDir, ct))
            {
                await session.Input.WriteAsync("hello"u8.ToArray(), ct);
                var buf = new byte[5];
                Assert.Equal(5, await session.Output.ReadAsync(buf, ct));
                Assert.Equal("hello", Encoding.ASCII.GetString(buf));
                await session.DisposeAsync();
                Assert.Contains("part-line", session.Diagnostics, StringComparison.Ordinal);
            }

            openMode = "error";
            await using (var errSession = await sandbox.OpenAsync(["cat"], Sandbox.Environment, shareDir, ct))
            {
                await Assert.ThrowsAsync<MicroVMException>(() => errSession.Exited);
            }

            openMode = "unexpected";
            await using (var unexpSession = await sandbox.OpenAsync(["cat"], Sandbox.Environment, shareDir, ct))
            {
                await Assert.ThrowsAsync<MicroVMException>(() => unexpSession.Exited);
            }

            openMode = "eof";
            await using (var eofSession = await sandbox.OpenAsync(["cat"], Sandbox.Environment, shareDir, ct))
            {
                await Assert.ThrowsAsync<MicroVMException>(() => eofSession.Exited);
            }
        }
        finally
        {
            await serverCts.CancelAsync();
            await serverTask;
        }

        // 4. Protocol-1 guest rejects OpenAsync (_protocol < 2).
        var vsockV1File = Path.Combine(_root, "vsock-v1.txt");
        var powerOffV1File = Path.Combine(_root, "poweroff-v1.flag");
        var fakeMonitorV1 = WriteScript("fake-monitor-v1.sh", $$"""
            #!/bin/sh
            for arg in "$@"; do
              case "$arg" in
                cid=3,socket=*) printf '%s' "${arg#cid=3,socket=}" > "{{vsockV1File}}" ;;
              esac
            done
            while [ ! -f "{{powerOffV1File}}" ]; do sleep 0.05; done
            """);

        using var v1Cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var v1ServerTask = Task.Run(async () =>
        {
            while (!File.Exists(vsockV1File) || new FileInfo(vsockV1File).Length == 0)
            {
                await Task.Delay(20, v1Cts.Token);
            }

            var sockPath = File.ReadAllText(vsockV1File).Trim();
            using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(sockPath));
            listener.Listen(4);
            while (!v1Cts.IsCancellationRequested)
            {
                Socket conn;
                try
                {
                    conn = await listener.AcceptAsync(v1Cts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                using (conn)
                await using (var ns = new NetworkStream(conn, ownsSocket: false))
                {
                    var b = new byte[1];
                    var drained = 0;
                    while (await ns.ReadAsync(b, v1Cts.Token) == 1 && b[0] != '\n')
                    {
                        drained++;
                    }

                    _ = drained;

                    await ns.WriteAsync("OK 1024\n"u8.ToArray(), v1Cts.Token);
                    var msg = await MicroVMProtocol.ReadAsync(ns, v1Cts.Token);
                    if (msg?.Kind == MessageKind.Hello)
                    {
                        await MicroVMProtocol.WriteAsync(ns, MessageKind.Ready, "0.6.0"u8.ToArray(), v1Cts.Token);
                    }
                    else if (msg?.Kind == MessageKind.PowerOff)
                    {
                        File.WriteAllText(powerOffV1File, "1");
                        break;
                    }
                }
            }
        }, v1Cts.Token);

        try
        {
            await using var v1Sandbox = await Sandbox.StartAsync(
                new MicroVMFiles("vmlinux", "initramfs", fakeMonitorV1, virtiofsd),
                [new SharedDirectory(shareDir, true)],
                new MicroVMSize(256, 1),
                ct);
            await Assert.ThrowsAsync<MicroVMException>(() => v1Sandbox.OpenAsync(["cat"], Sandbox.Environment, shareDir, ct));
        }
        finally
        {
            await v1Cts.CancelAsync();
            await v1ServerTask;
        }
    }


    private string WriteScript(string name, string content)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, content);
        if (OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return path;
    }
}

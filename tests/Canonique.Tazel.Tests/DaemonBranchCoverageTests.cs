// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Canonique.Tazel.Daemon;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class DaemonBranchCoverageTests : IDisposable
{
    // Short: macOS allows 104 bytes for the path of a socket, and its temporary directory takes 49 of them.
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"td-{Guid.NewGuid().ToString("N")[..8]}");

    public DaemonBranchCoverageTests()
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

    [Fact]
    public void DaemonConfigCoversParsingHashingAndDirectoryCreation()
    {
        Assert.Equal(DaemonMode.Auto, DaemonConfig.ParseMode(null));
        Assert.Equal(DaemonMode.Auto, DaemonConfig.ParseMode("  "));
        Assert.Equal(DaemonMode.Auto, DaemonConfig.ParseMode("auto"));
        Assert.Equal(DaemonMode.Start, DaemonConfig.ParseMode("START"));
        Assert.Equal(DaemonMode.Off, DaemonConfig.ParseMode("off"));
        Assert.Equal(DaemonMode.Auto, DaemonConfig.ParseMode("unknown"));

        Assert.Equal(DaemonConfig.DefaultIdleMinutes, DaemonConfig.ParseIdleMinutes(null));
        Assert.Equal(0, DaemonConfig.ParseIdleMinutes("0"));
        Assert.Equal(45, DaemonConfig.ParseIdleMinutes("45"));
        Assert.Equal(DaemonConfig.DefaultIdleMinutes, DaemonConfig.ParseIdleMinutes("-5"));
        Assert.Equal(DaemonConfig.DefaultIdleMinutes, DaemonConfig.ParseIdleMinutes("abc"));

        Assert.Equal(DaemonConfig.DefaultMaxHeapBytes, DaemonConfig.ParseHeapSize(null));
        Assert.Equal(2L * 1024 * 1024 * 1024, DaemonConfig.ParseHeapSize("2g"));
        Assert.Equal(512L * 1024 * 1024, DaemonConfig.ParseHeapSize("512M"));
        Assert.Equal(1024L * 1024, DaemonConfig.ParseHeapSize("1024k"));
        Assert.Equal(4096L * 1024 * 1024, DaemonConfig.ParseHeapSize("4096"));
        Assert.Equal(4096L, DaemonConfig.ParseHeapSize("4096B"));
        Assert.Equal(DaemonConfig.DefaultMaxHeapBytes, DaemonConfig.ParseHeapSize("999999999999999g"));
        Assert.Equal(DaemonConfig.DefaultMaxHeapBytes, DaemonConfig.ParseHeapSize("0"));
        Assert.Equal(DaemonConfig.DefaultMaxHeapBytes, DaemonConfig.ParseHeapSize("bad"));

        var hash = DaemonConfig.HashInstallPath("/usr/local/bin/tazel");
        Assert.Equal(16, hash.Length);

        var dir = Path.Combine(_root, "daemon-dir");
        var cfg = DaemonConfig.FromEnvironment(Path.Combine(_root, "tazel")) with { DirectoryPath = dir };
        cfg.EnsureDirectory();
        Assert.True(Directory.Exists(dir));
    }

    [Fact]
    public async Task DaemonProtocolCoversReadWriteLimitsAndUnixSocketSend()
    {
        var ct = TestContext.Current.CancellationToken;
        var req = new DaemonRequest(DaemonProtocol.ProtocolVersion, "status", Graceful: true);

        using (var ms = new MemoryStream())
        {
            await DaemonProtocol.WriteAsync(ms, req, ct);
            ms.Position = 0;
            var read = await DaemonProtocol.ReadAsync<DaemonRequest>(ms, ct);
            Assert.Equal(req, read);
        }

        // Empty stream returns default
        using (var empty = new MemoryStream())
        {
            Assert.Null(await DaemonProtocol.ReadAsync<DaemonRequest>(empty, ct));
        }

        // Oversize write throws InvalidDataException
        var huge = new DaemonRequest(1, new string('x', DaemonProtocol.MaxLineBytes + 10));
        using (var ms = new MemoryStream())
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => DaemonProtocol.WriteAsync(ms, huge, ct));
        }

        // Oversize read throws InvalidDataException
        using (var over = new MemoryStream(Encoding.UTF8.GetBytes(new string('a', DaemonProtocol.MaxLineBytes + 5) + "\n")))
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => DaemonProtocol.ReadAsync<DaemonRequest>(over, ct));
        }

        // Unix domain socket round trip via SendAsync
        var sockPath = Path.Combine(_root, "d.sock");
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(sockPath));
        listener.Listen(1);
        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptAsync(ct);
            await using var ns = new NetworkStream(client, ownsSocket: false);
            var incoming = await DaemonProtocol.ReadAsync<DaemonRequest>(ns, ct);
            Assert.Equal("status", incoming?.Kind);
            var reply = new DaemonReply(1, true, 123, "mvid", "0.7.0", "10.0", 1024, 2048, 5, null, "ok");
            await DaemonProtocol.WriteAsync(ns, reply, ct);
        }, ct);

        var got = await DaemonProtocol.SendAsync(sockPath, req, TimeSpan.FromSeconds(5), ct);
        await serverTask;
        Assert.NotNull(got);
        Assert.True(got.Ok);
        Assert.Equal(123, got.Pid);
    }
}

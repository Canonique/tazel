// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Daemon;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>The connection of the daemon ends for a reader whenever the other side closes it.</summary>
public sealed class DaemonStreamTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("tzc").FullName;
    private readonly Socket _listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public DaemonStreamTests()
    {
        _listener.Bind(new UnixDomainSocketEndPoint(Path.Combine(_directory, "s")));
        _listener.Listen(16);
    }

    public void Dispose()
    {
        _listener.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    private async Task<(Socket Client, Socket Peer)> ConnectAsync()
    {
        var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await client.ConnectAsync(_listener.LocalEndPoint!, Cancel);
        return (client, await _listener.AcceptAsync(Cancel));
    }

    private static async Task<int> ReadToEndAsync(Socket client)
    {
        await Task.Yield();
        using (client)
        {
            await using var stream = new DaemonStream(client);
            var buffer = new byte[16];
            var all = 0;
            while (await stream.ReadAsync(buffer, Cancel) is > 0 and var count)
            {
                all += count;
            }

            return all;
        }
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2025:Do not pass 'IDisposable' instances into unawaited tasks",
        Justification = "The reader has the client and disposes it.")]
    public async Task ACloseRightAfterTheDataIsNoticedEachTime()
    {
        // Windows lost one of some thousand closes, so there many connections are needed to see it.
        var rounds = OperatingSystem.IsWindows() ? 20_000 : 500;
        var reads = new List<Task<int>>();
        for (var round = 0; round < rounds; round++)
        {
            var (client, peer) = await ConnectAsync();
            reads.Add(ReadToEndAsync(client));
            using (peer)
            {
                await peer.SendAsync(new byte[] { 6, 0, 0, 0, 0 }, Cancel);
            }
        }

        Assert.All(await Task.WhenAll(reads).WaitAsync(TimeSpan.FromMinutes(1), Cancel), count => Assert.Equal(5, count));
    }

    [Fact]
    public async Task AReadWaitsForDataAndEndsWithItsToken()
    {
        var (client, peer) = await ConnectAsync();
        using (client)
        using (peer)
        {
            await using var stream = new DaemonStream(client);
            var buffer = new byte[4];
            var read = stream.ReadAsync(buffer, Cancel).AsTask();
            // Longer than it takes to look whether the other side is still there.
            await Task.Delay(TimeSpan.FromMilliseconds(1500), Cancel);
            Assert.False(read.IsCompleted);
            await peer.SendAsync(new byte[] { 1, 2 }, Cancel);
            Assert.Equal(2, await read);

            using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => Assert.Equal(0, await stream.ReadAsync(buffer, stop.Token)));
        }
    }
}

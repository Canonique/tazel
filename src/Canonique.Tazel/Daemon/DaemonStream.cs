// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Canonique.Tazel.Daemon;

/// <summary>
/// A connection between the daemon and a client, which notices on Windows too that the other side is gone. There a read that
/// waits on a Unix socket now and then never ends when the connection is closed just as it begins (seen in 5 of 18,000
/// connections on Windows Server 2025), while the socket itself says that there is something to read.
/// </summary>
internal sealed class DaemonStream(Socket socket) : NetworkStream(socket, ownsSocket: false)
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(1);

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        using var given = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var read = base.ReadAsync(buffer, given.Token).AsTask();
        while (!read.IsCompleted)
        {
            await ((Task)read).WaitAsync(Patience, CancellationToken.None).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (!read.IsCompleted && IsClosed())
            {
                await given.CancelAsync().ConfigureAwait(false);
            }
        }

        try
        {
            // Data that came in the meantime is not lost: then the read has ended with it, and not with the cancellation.
            return await read.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return 0;
        }
    }

    // Readable without data is the end of the connection.
    private bool IsClosed() => Socket.Poll(0, SelectMode.SelectRead) && Socket.Available == 0;
}

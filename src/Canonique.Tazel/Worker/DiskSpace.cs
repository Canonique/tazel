// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Reapi;

namespace Canonique.Tazel.Worker;

/// <summary>Keeps the disk of a worker from filling up: nothing else limits how much a command writes.</summary>
/// <param name="minFreeBytes">What has to stay free.</param>
/// <param name="free">What is free now.</param>
internal sealed class DiskSpace(long minFreeBytes, Func<long> free)
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(500);

    /// <summary>The disk <paramref name="directory"/> is on.</summary>
    public static DiskSpace Of(string directory, long minFreeBytes)
    {
        var drive = new DriveInfo(directory);
        return new DiskSpace(minFreeBytes, () => drive.AvailableFreeSpace);
    }

    /// <summary>Whether <paramref name="bytes"/> more would still leave enough.</summary>
    public bool HasRoomFor(long bytes) => free() - bytes >= minFreeBytes;

    /// <summary>What an action is told that found no room; another worker may have it.</summary>
    public ActionException Full() => new(GrpcStatusCode.ResourceExhausted, $"the disk of the worker would have less than {minFreeBytes} bytes left");

    /// <summary>Does <paramref name="work"/>, and stops it when there is too little left.</summary>
    public async Task<T> GuardAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(work);
        using var full = new CancellationTokenSource();
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancel, full.Token);
        using var done = new CancellationTokenSource();
        var watching = WatchAsync(full.CancelAsync, done.Token);
        try
        {
            return await work(either.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (full.IsCancellationRequested && !cancel.IsCancellationRequested)
        {
            throw Full();
        }
        finally
        {
            await done.CancelAsync().ConfigureAwait(false);
            await watching.ConfigureAwait(false);
        }
    }

    private async Task WatchAsync(Func<Task> stop, CancellationToken done)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            do
            {
                if (!HasRoomFor(0))
                {
                    await stop().ConfigureAwait(false);
                    return;
                }
            }
            while (await timer.WaitForNextTickAsync(done).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            // The work is done.
        }
    }
}

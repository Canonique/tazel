// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.MicroVM;
using Canonique.Tazel.Reapi;

namespace Canonique.Tazel.Worker;

/// <summary>
/// Runs each command in a MicroVM of its own, started for it and gone after it. The command has no network, sees of the
/// machine only <c>/usr</c>, which it cannot write to, and finds its directory at the same place on every worker.
/// </summary>
/// <param name="files">What a MicroVM is started from.</param>
/// <param name="size">How big each is.</param>
/// <param name="minFreeBytes">An action is stopped when the disk its directory is on has less than this left.</param>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
internal sealed class MicroVMRunner(MicroVMFiles files, MicroVMSize size, long minFreeBytes) : IActionRunner
{
    /// <summary>Where the command finds its directory: a path of this machine in an output would differ between workers.</summary>
    public const string GuestDirectory = "/tazel-action";

    private static readonly TimeSpan DiskInterval = TimeSpan.FromMilliseconds(500);

    /// <inheritdoc/>
    public async Task<int> RunAsync(ActionCommand command, Stream output, Stream errors, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(command);
        using var full = new CancellationTokenSource();
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancel, full.Token);
        using var done = new CancellationTokenSource();
        var watching = WatchDiskAsync(command.Directory, full.CancelAsync, done.Token);
        try
        {
            var sandbox = await Sandbox.StartAsync(files, [new(command.Directory, ReadOnly: false) { GuestPath = GuestDirectory }], size, either.Token)
                .ConfigureAwait(false);
            await using (sandbox.ConfigureAwait(false))
            {
                var working = command.Working.Length == 0 ? GuestDirectory : $"{GuestDirectory}/{command.Working}";
                return await sandbox.RunAsync(command.Arguments, command.Environment, working, output, errors, either.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (full.IsCancellationRequested && !cancel.IsCancellationRequested)
        {
            // Another worker may have the room.
            throw new ActionException(GrpcStatusCode.ResourceExhausted, $"the disk of the worker had less than {minFreeBytes} bytes left");
        }
        finally
        {
            await done.CancelAsync().ConfigureAwait(false);
            await watching.ConfigureAwait(false);
        }
    }

    // A command writes to the machine's disk through its directory, and nothing else limits how much.
    private async Task WatchDiskAsync(string directory, Func<Task> stop, CancellationToken done)
    {
        var drive = new DriveInfo(directory);
        using var timer = new PeriodicTimer(DiskInterval);
        try
        {
            do
            {
                if (drive.AvailableFreeSpace < minFreeBytes)
                {
                    await stop().ConfigureAwait(false);
                    return;
                }
            }
            while (await timer.WaitForNextTickAsync(done).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            // The command ended.
        }
    }
}

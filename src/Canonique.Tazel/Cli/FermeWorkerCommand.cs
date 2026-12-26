// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Dsl.Configuration;
using Canonique.Tazel.MicroVM;
using Canonique.Tazel.Output;
using Canonique.Tazel.Reapi;
using Canonique.Tazel.Worker;

namespace Canonique.Tazel.Cli;

/// <summary><c>tazel ferme worker</c>: runs the actions of a Ferme on this machine, each in a MicroVM of its own.</summary>
internal sealed class FermeWorkerCommand(Reporter reporter, Version tazelVersion)
{
    private const int MaxEntries = 1_000_000;
    private const long MaxActionBytes = 64L << 30;

    // How long actions that run may go on once the worker was asked to stop.
    private static readonly TimeSpan DrainTime = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Works until <paramref name="cancel"/> or SIGTERM, then finishes what runs, for a minute at most. Ctrl+C at a terminal
    /// reaches the MicroVMs too, which end at once; the Ferme gives their actions to other workers.
    /// </summary>
    public async Task<int> RunAsync(IReadOnlyDictionary<string, string> values, CancellationToken cancel)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new MicroVMException($"a worker runs on x86_64 Linux with KVM, and this machine is {RuntimeInformation.RuntimeIdentifier}");
        }

        var settings = WorkerSettings.From(values, TazelHome.Directory(), Environment.MachineName, Environment.ProcessorCount,
            GC.GetGCMemoryInfo().TotalAvailableMemoryBytes >> 20);
        var token = settings.ReadToken();
        var files = await MicroVMFiles.FindAsync(tazelVersion, reporter.Status, cancel).ConfigureAwait(false);

        Directory.CreateDirectory(settings.Directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using var only = Lock(settings.Directory);
        var scratch = Path.Combine(settings.Directory, "Actions");
        foreach (var left in Directory.Exists(scratch) ? Directory.GetDirectories(scratch) : [])
        {
            DirectoryRemoval.Remove(left);
        }

        Directory.CreateDirectory(scratch);
        var disk = DiskSpace.Of(settings.Directory, settings.MinFreeBytes);
        using var channel = GrpcChannel.For(settings.Server, token);
        using var client = new ReapiClient(channel, settings.Instance);
        using var cache = new InputCache(Path.Combine(settings.Directory, "Inputs"), settings.MaxCacheBytes, disk, client.ReadAsync, client.ReadSmallAsync);
        var limits = new ActionLimits(MaxEntries, MaxActionBytes, MaxActionBytes);
        // Half at most, as the blobs of a tree are kept too while it is made.
        using var trees = new KeptTrees(Path.Combine(settings.Directory, "Toolchains"), settings.MaxCacheBytes / 2, limits, disk, cache);
        cache.KeepBeside(trees);
        var executor = new ActionExecutor(cache, client.UploadAsync, new MicroVMRunner(files, settings.Size), scratch, limits, disk, TimeProvider.System, trees);
        var session = new WorkerSession(channel, settings.Offer, executor.ExecuteAsync, reporter.Status, TimeProvider.System);

        using var drain = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        using var terminated = PosixSignalRegistration.Create(PosixSignal.SIGTERM, signal =>
        {
            signal.Cancel = true;
            drain.Cancel();
        });
        using var stop = new CancellationTokenSource();
        using var asked = drain.Token.Register(() =>
        {
            reporter.Status("finishing the actions that run");
            stop.CancelAfter(DrainTime);
        });
        try
        {
            await session.RunAsync(drain.Token, stop.Token).ConfigureAwait(false);
            return 0;
        }
        catch (GrpcException error)
        {
            reporter.Error(ErrorCodes.Tool, $"the Ferme {channel.Host} does not take this worker: {error.Message}",
                "its token needs the scope worker, and the Ferme the setting execution: true");
            return 1;
        }
    }

    private static FileStream Lock(string directory)
    {
        try
        {
            return new FileStream(Path.Combine(directory, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException error)
        {
            throw new CommandLineException($"another worker uses {directory}; give this one its own directory ({error.Message})", error);
        }
    }
}

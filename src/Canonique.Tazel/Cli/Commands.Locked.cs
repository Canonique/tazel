// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Cli;

/// <content>Commands that hold the lock of the module's <c>.tazel/</c>.</content>
internal sealed partial class Commands
{
    private async Task<int> BuildAsync(
        IReadOnlyList<string> labels, BuildFlags flags, BuildKind kind, RunCommand? run,
        CancellationToken cancel)
    {
        RefuseWithoutSandbox();
        // Set before anything starts, so every compiler, linker and test inherits it.
        if (flags.IoPriority != IoPriorityLevel.Normal && IoPriority.Apply(flags.IoPriority) is { } notSet)
        {
            reporter.Warning($"--io-priority={flags.IoPriority.ToString().ToLowerInvariant()} is not set: {notSet}");
        }

        if (HeadStart.Current is { IsAhead: true } ahead)
        {
            return await BuildAheadAsync(ahead, labels, flags, kind, cancel).ConfigureAwait(false);
        }

        var held = await TakeStateAsync(kind.ToString().ToLowerInvariant(), cancel).ConfigureAwait(false);
        try
        {
            return await LockedBuildAsync(labels, flags, kind, run, () => { held?.Dispose(); held = null; }, cancel)
                .ConfigureAwait(false);
        }
        finally
        {
            held?.Dispose();
        }
    }

    /// <summary>
    /// Builds what the next command will probably ask for. It makes way for that command, which takes its programs and the lock
    /// over, and for a Tazel of another process, for which it ends them.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope",
        Justification = "The lock is disposed in finally, or stays with the programs that write under it.")]
    private async Task<int> BuildAheadAsync(
        HeadStart head, IReadOnlyList<string> labels, BuildFlags flags, BuildKind kind, CancellationToken cancel)
    {
        if (ModuleFiles.RootOf(workingDirectory) is not { } root)
        {
            return 1;
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancel, head.Asked);
        var held = await TakeStateAsync(StateLock.Ahead, waiting.Token).ConfigureAwait(false);
        try
        {
            await using var wanted = new Timer(_ => { if (held is { IsWanted: true }) { stop.Cancel(); } }, null, StateLock.Poll, StateLock.Poll).ConfigureAwait(false);
            return await LockedBuildAsync(labels, flags, kind, null, () => { }, stop.Token).ConfigureAwait(false);
        }
        finally
        {
            if (held is not null && !head.Programs.Keep(root, held))
            {
                held.Dispose();
            }
        }
    }

    // Programs that were begun ahead of a command write into .tazel/ already, and the lock is theirs.
    private async Task<StateLock?> TakeStateAsync(string command, CancellationToken cancel) =>
        HeadStart.Current is { } head && await head.Programs.TakeLockAsync(ModuleFiles.RootOf(workingDirectory)).ConfigureAwait(false) is { } taken
            ? taken
            : LockState(command, cancel);

    /// <summary>
    /// The module's state lock, held while a command writes <c>.tazel/</c>; null outside a module, where the command
    /// fails on its own.
    /// </summary>
    private Project.StateLock? LockState(string command, CancellationToken cancel) =>
        ModuleFiles.RootOf(workingDirectory) is { } root ? Project.StateLock.Acquire(root, command, reporter.Status, cancel) : null;

    // clean holds the state lock unless it only lists; Ctrl+C stops the wait for it as for the other commands.
    private int CleanLocked(CleanCommand clean, CancellationToken cancel)
    {
        using var held = clean.DryRun ? null : LockState("clean", cancel);
        return Clean(clean.Expunge, clean.DryRun);
    }

    private async Task<int> WithStateLockAsync(string command, Func<Task<int>> work, CancellationToken cancel)
    {
        using var held = LockState(command, cancel);
        return await work().ConfigureAwait(false);
    }
}

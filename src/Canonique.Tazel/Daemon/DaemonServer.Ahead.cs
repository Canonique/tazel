// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;

namespace Canonique.Tazel.Daemon;

/// <content>
/// Builds ahead of the next command, when a file is saved: what the last command built, with the same arguments and environment.
/// </content>
internal sealed partial class DaemonServer
{
    private readonly BegunPrograms _begun = new();
    private readonly CancellationTokenSource _noneAhead = new();

    // Guards who has the turn together with whether that is a build ahead, and the fields below.
    private readonly System.Threading.Lock _aheadGate = new();
    private AheadRun? _ahead;
    private SaveWatcher? _watcher;
    private DaemonRunRequest? _repeat;
    private bool _isSavedMeanwhile;

    /// <summary>A build ahead of a command, which ends soon after somebody asks for its turn.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
        Justification = "A command may ask when the build has just ended, and a source without a timer holds nothing of the system.")]
    private sealed class AheadRun
    {
        public CancellationTokenSource Asked { get; } = new();

        public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task MakeWayAsync()
        {
            await Asked.CancelAsync().ConfigureAwait(false);
            await Ended.Task.ConfigureAwait(false);
        }
    }

    /// <summary>How long nothing may be saved before a build begins: an editor saves several files one after another.</summary>
    internal TimeSpan QuietAfterSave { get; set; } = TimeSpan.FromMilliseconds(300);

    /// <summary>Whether the machine runs on its battery; tests say so themselves.</summary>
    internal Func<bool> IsOnBattery { get; set; } = PowerSource.IsBattery;

    /// <summary>What <c>tazel daemon status</c> says of it; null when nothing is watched.</summary>
    internal string? OnSave { get; private set; }

    /// <summary>Takes the turn if nobody has it; else gives the build ahead that has it, or null for a command.</summary>
    private bool TryTakeTurn(out AheadRun? ahead)
    {
        lock (_aheadGate)
        {
            ahead = _ahead;
            return _turn.Wait(0, CancellationToken.None);
        }
    }

    /// <summary>Takes the turn, from a build ahead too; false when another command has it.</summary>
    private async Task<bool> TakeTurnAsync()
    {
        while (!TryTakeTurn(out var ahead))
        {
            if (ahead is null)
            {
                return false;
            }

            await ahead.MakeWayAsync().ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>Runs after each command, before it gives the turn away.</summary>
    /// <param name="request">The command.</param>
    /// <param name="watched">What it says of <see cref="HeadStart.Watched"/>: null when it built nothing.</param>
    private async Task AfterCommandAsync(DaemonRunRequest request, string? watched)
    {
        if (watched is not null)
        {
            // Whatever it did not take over, nobody needs.
            await _begun.ClearAsync().ConfigureAwait(false);
            Watch(request, watched);
        }

        lock (_aheadGate)
        {
            if (_watcher is not null && (_isSavedMeanwhile || _begun.Count > 0))
            {
                _watcher.Restart();
            }
        }
    }

    private void Watch(DaemonRunRequest request, string root)
    {
        lock (_aheadGate)
        {
            _repeat = request;
            if (_watcher?.Root == root)
            {
                return;
            }

            _watcher?.Dispose();
            _watcher = null;
            _isSavedMeanwhile = false;
            OnSave = null;
            if (root.Length == 0 || _noneAhead.IsCancellationRequested)
            {
                return;
            }

            try
            {
                _watcher = new SaveWatcher(root, QuietAfterSave, () => _ = Task.Run(BuildAheadAsync));
                OnSave = $"builds again in {root}";
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // The setting changes only when a build begins, so a command does not fail for it.
                OnSave = $"cannot watch {root}: {error.Message}";
            }
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Nobody asked for this build. The command that does finds the same fault and reports it.")]
    internal async Task BuildAheadAsync()
    {
        if (IsOnBattery())
        {
            return;
        }

        var run = new AheadRun();
        DaemonRunRequest request;
        lock (_aheadGate)
        {
            if (_repeat is null || _watcher is null || _noneAhead.IsCancellationRequested)
            {
                return;
            }

            if (!_turn.Wait(0, CancellationToken.None))
            {
                // It reads the files as they were, or some of them: once it has ended, there is another build.
                _isSavedMeanwhile = true;
                _ = _ahead?.Asked.CancelAsync();
                return;
            }

            _isSavedMeanwhile = false;
            _ahead = run;
            request = _repeat;
        }

        try
        {
            ActiveCommand = "compile on save: tazel " + string.Join(' ', request.Arguments);
            HeadStart.Current = new HeadStart(_begun, run.Asked.Token);
            Become(request.Directory, request.Environment);
            await command!(request.Arguments, request.Directory, TextWriter.Null, request.Terminal, _noneAhead.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // See the justification above.
        }
        finally
        {
            HeadStart.Current = null;
            LeaveCommand();
            lock (_aheadGate)
            {
                ActiveCommand = null;
                _ahead = null;
                _turn.Release();
                if (_isSavedMeanwhile)
                {
                    _watcher?.Restart();
                }
            }

            run.Ended.SetResult();
        }
    }

    /// <summary>Ends what nobody asked for, when the daemon ends.</summary>
    private async Task EndAheadAsync()
    {
        // Without a watcher no other one begins.
        AheadRun? ahead;
        lock (_aheadGate)
        {
            _watcher?.Dispose();
            _watcher = null;
            ahead = _ahead;
        }

        await _noneAhead.CancelAsync().ConfigureAwait(false);
        if (ahead is not null)
        {
            await ahead.Ended.Task.ConfigureAwait(false);
        }

        await _begun.ClearAsync().ConfigureAwait(false);
    }
}

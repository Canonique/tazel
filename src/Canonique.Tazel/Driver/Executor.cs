// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Output;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Driver;

/// <summary>
/// Runs the actions of a build, at most <c>jobs</c> at a time, each once all it reads has been made. After a failure no
/// action starts unless <c>keepGoing</c> asks for it; those running are let finish, so no compiler is left writing
/// behind the back of the command.
/// </summary>
/// <remarks>
/// With remote <c>execution</c>, an action that may run remotely takes one of <c>remoteJobs</c> slots instead of a local
/// one, since it does not use this machine's cores (Remote.md §4, "Scheduling"); if it comes back to run here, it waits
/// for a local slot too.
/// </remarks>
internal sealed class Executor(
    int jobs, bool keepGoing, ActionCache cache, Reporter reporter, Cache.RemoteActions? remote = null,
    CachePolicy policy = CachePolicy.Normal, string? scratch = null, RebuildReasonLog? reasons = null, BuildTimeline? timeline = null,
    ActionGraph? graph = null, Cache.RemoteExecution? execution = null, int remoteJobs = 64, LoadGate? load = null)
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<BuildAction, bool> _made = new();
    private int _done;
    private int _failed;
    private int _graphGreen;
    private int _ranRemotely;
    private readonly HeadStart? _head = HeadStart.Current;
    private SemaphoreSlim? _slots;
    private Lazy<HashSet<string>> _ownOutputs = new([]);

    /// <summary>How many actions ran on the remote executor.</summary>
    public int RanRemotely => _ranRemotely;

    /// <summary>How many actions the Cadre Celeste graph found current, without the action cache.</summary>
    public int GraphGreen => _graphGreen;

    /// <summary>Whether <paramref name="action"/> was made, now or by an earlier build.</summary>
    public bool Succeeded(BuildAction action) => _made.ContainsKey(action);

    /// <summary>How many actions failed.</summary>
    public int Failed => _failed;

    /// <summary>
    /// Whether <paramref name="action"/> failed: its program said so, or an output it should have written is not there.
    /// A failure is reported, and stops the build unless it keeps going.
    /// </summary>
    private async Task<bool> FailedAsync(BuildAction action, ProcessResult result, CancellationTokenSource stop)
    {
        var missing = action.Outputs.FirstOrDefault(output => !File.Exists(action.Full(output)));
        if (result.ExitCode == 0 && missing is null)
        {
            return false;
        }

        var hint = missing is not null && action.MissingOutputHints.TryGetValue(missing, out var said) ? $"; {said}" : "";
        var output = result.ExitCode == 0 ? result.Output + $"{missing} was not written{hint}\n" : result.Output;
        Interlocked.Increment(ref _failed);
        timeline?.AddFailure(action);
        reporter.ActionFailed(action.Description, action.Command, output, action.Target);
        if (!keepGoing)
        {
            await stop.CancelAsync().ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>Runs <paramref name="goals"/> and what they need; true when all of them were made.</summary>
    public async Task<bool> RunAsync(IReadOnlyCollection<BuildAction> goals, CancellationToken cancel)
    {
        var all = Closure(goals);
        var total = all.Count;
        _ownOutputs = new(() => all.SelectMany(action => action.Outputs.Select(action.Full)).ToHashSet(StringComparer.Ordinal));
        if (_head is not null)
        {
            await _head.Programs.KeepOnlyAsync(all).ConfigureAwait(false);
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel, _head?.Asked ?? CancellationToken.None);
        using var slots = new SemaphoreSlim(Math.Max(1, jobs));
        using var remoteSlots = new SemaphoreSlim(Math.Max(1, remoteJobs));
        _slots = slots;
        var tasks = new Dictionary<BuildAction, Lazy<Task<bool>>>();
        foreach (var action in all)
        {
            tasks[action] = new Lazy<Task<bool>>(() => RunOneAsync(action), LazyThreadSafetyMode.ExecutionAndPublication);
        }

        var results = await Task.WhenAll(goals.Select(goal => tasks[goal].Value)).ConfigureAwait(false);
        return results.All(result => result);

        async Task<bool> RunOneAsync(BuildAction action)
        {
            var ready = await Task.WhenAll(action.Prerequisites.Select(prerequisite => tasks[prerequisite].Value))
                .ConfigureAwait(false);
            if (!ready.All(result => result) || stop.IsCancellationRequested)
            {
                return false;
            }

            var remotely = execution is not null && execution.WhyLocal(action) is null;
            var gate = remotely ? remoteSlots : slots;
            await WaitedAsync(action, gate.WaitAsync(CancellationToken.None)).ConfigureAwait(false);
            try
            {
                return !stop.IsCancellationRequested && await MakeAsync(action, total, stop, remotely).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }
    }

    /// <summary>
    /// Makes <paramref name="action"/>: it is current here, or the remote cache has its outputs, or it runs, and then the
    /// caches record it.
    /// </summary>
    private async Task<bool> MakeAsync(BuildAction action, int total, CancellationTokenSource stop, bool remotely)
    {
        var forced = Forced(action);
        // Cadre Celeste first: a green action is current without reading a file (CadreCeleste.md, "Wiring into builds").
        // The graph's work is local and short; it is not cut off when another action fails and stops the build.
        if (!forced && graph is not null && await graph.IsCurrentAsync(action, CancellationToken.None).ConfigureAwait(false))
        {
            Interlocked.Increment(ref _graphGreen);
            action.After?.Invoke();
            Interlocked.Increment(ref _done);
            _made[action] = true;
            return true;
        }

        var why = forced ? ActionCache.Reason(action, RebuildCause.Forced, null, null, null) : cache.Why(action);
        if (why is null)
        {
            if (graph is not null)
            {
                await graph.RecordAsync(action, CancellationToken.None).ConfigureAwait(false);
            }

            action.After?.Invoke();
            Interlocked.Increment(ref _done);
            _made[action] = true;
            return true;
        }

        reasons?.Add(why);
        var started = timeline?.Now ?? 0;
        var ok = false;
        try
        {
            ok = await RunStaleAsync(action, total, stop, forced, remotely).ConfigureAwait(false);
            return ok;
        }
        finally
        {
            timeline?.Add(action, started, ok);
        }
    }

    /// <summary>Runs <paramref name="action"/>, found not current, or takes its outputs from the remote cache.</summary>
    private async Task<bool> RunStaleAsync(BuildAction action, int total, CancellationTokenSource stop, bool forced, bool remotely)
    {
        if (await TakeOverAsync(action, forced, stop.Token).ConfigureAwait(false) is var (taken, since))
        {
            return !taken.Canceled && await FinishAsync(action, total, stop, taken, since, shareable: true, ranRemotely: false).ConfigureAwait(false);
        }

        foreach (var output in action.Outputs)
        {
            var full = action.Full(output);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.Delete(full);
        }

        // The compiler writes the depfile, and a remote result restores it, into a directory that has to be there.
        foreach (var file in new[] { action.Depfile, action.LogFile }.OfType<string>())
        {
            Directory.CreateDirectory(Path.GetDirectoryName(action.Full(file))!);
        }

        // --nocache writes no record, and so erases none: a later build checks the old one against the files.
        var writes = policy != CachePolicy.NoCache;
        if (writes)
        {
            cache.Forget(action);
        }
        else
        {
            cache.ForgetOutputs(action);
        }

        if (!forced && remote is not null && await remote.FetchAsync(action, stop.Token).ConfigureAwait(false))
        {
            timeline?.AddCached(action);
            Made(action, total, $"{action.Description} (remote cache)", "", record: true);
            await RecordInGraphAsync(action, writes, CancellationToken.None).ConfigureAwait(false);
            return true;
        }

        if (execution is { Required: true } && !remotely)
        {
            await FailedAsync(action, new ProcessResult(1,
                $"it must run remotely under --remote-required, and cannot: {execution.WhyLocal(action)}\n"), stop).ConfigureAwait(false);
            return false;
        }

        var begun = TimeOfFiles(action);
        ProcessResult? result = null;
        var shareable = true;
        if (remotely)
        {
            try
            {
                var run = await execution!.RunAsync(action, forced, stop.Token).ConfigureAwait(false);
                result = run.Result;
                shareable = !run.ReadServerFiles;
            }
            catch (Cache.RemoteRequiredException error)
            {
                await FailedAsync(action, new ProcessResult(1, error.Message + "\n"), stop).ConfigureAwait(false);
                return false;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return false;
            }
        }

        var ranRemotely = result is not null;
        result ??= remotely ? await RunWithLocalSlotAsync(action, forced, begun, stop.Token).ConfigureAwait(false)
            : await RunAsync(action, forced, begun, stop.Token).ConfigureAwait(false);
        return await FinishAsync(action, total, stop, result, begun, shareable, ranRemotely).ConfigureAwait(false);
    }

    /// <summary>
    /// The result of the program that was begun for <paramref name="action"/> ahead of this build, when it is that of the files as
    /// they are now; null when the action has to run.
    /// </summary>
    private async Task<(ProcessResult Result, DateTime Begun)?> TakeOverAsync(BuildAction action, bool forced, CancellationToken cancel)
    {
        if (_head?.Programs.Find(action) is not { } program)
        {
            return null;
        }

        if (!forced && ChangedSince(program.Begun, action, []) is null)
        {
            var result = await ResultAsync(action, program, cancel).ConfigureAwait(false);
            // Which headers a failed compilation has read is not known, and one of them may have been corrected since.
            if (result.Canceled || (result.ExitCode == 0 && ChangedSince(program.Begun, action) is null))
            {
                return (result, program.Begun);
            }
        }

        _head.Programs.Remove(action, program);
        await program.EndAsync().ConfigureAwait(false);
        return null;
    }

    /// <summary>How <paramref name="program"/> ends. When a command has come for which this build runs ahead, it is left to that.</summary>
    private async Task<ProcessResult> ResultAsync(BuildAction action, BegunProgram program, CancellationToken cancel)
    {
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        await Task.WhenAny([program.Result, Task.Delay(Timeout.Infinite, ended.Token)]).ConfigureAwait(false);
        await ended.CancelAsync().ConfigureAwait(false);
        if (program.Result.IsCompleted || !_head!.Asked.IsCancellationRequested)
        {
            _head!.Programs.Remove(action, program);
            await (program.Result.IsCompleted ? Task.CompletedTask : program.EndAsync()).ConfigureAwait(false);
            return await program.Result.ConfigureAwait(false);
        }

        return new ProcessResult(-1, "", Canceled: true);
    }

    /// <summary>Looks at how <paramref name="action"/> ended, and records it when it made what it should.</summary>
    private async Task<bool> FinishAsync(
        BuildAction action, int total, CancellationTokenSource stop, ProcessResult result, DateTime begun, bool shareable, bool ranRemotely)
    {
        var writes = policy != CachePolicy.NoCache;
        if (action.LogFile is { } log && !result.Canceled)
        {
            await WriteLogAsync(action, action.Full(log), result).ConfigureAwait(false);
        }
        // Stopped because another action failed: that one is reported, this one did not fail.
        if (result.Canceled || await FailedAsync(action, result, stop).ConfigureAwait(false))
        {
            return false;
        }

        // What it wrote may be of the file as it was before, and nobody knows: a record would say that it is of the new one.
        if (writes && ChangedSince(begun, action) is { } changed)
        {
            writes = false;
            reporter.Warning($"{changed} changed during \"{action.Description}\", so the next build does that again");
        }

        if (writes)
        {
            cache.Record(action);
        }

        if (writes && shareable && remote is { Writes: true })
        {
            await remote.StoreAsync(action, stop.Token).ConfigureAwait(false);
        }

        if (ranRemotely)
        {
            Interlocked.Increment(ref _ranRemotely);
        }

        Made(action, total, ranRemotely ? $"{action.Description} (remote, sandbox: server's own)" : action.Description,
            result.Output, record: false);
        await RecordInGraphAsync(action, writes, CancellationToken.None).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// The present time as the file system of <paramref name="action"/> gives it to files. It can be behind the clock by a tick of
    /// the kernel, and by more on a server, so only it can be compared with the times of files.
    /// </summary>
    private static DateTime TimeOfFiles(BuildAction action)
    {
        var file = action.Full(action.Outputs[0]);
        File.WriteAllBytes(file, []);
        var now = FileStamps.Of(file)?.Touched ?? DateTime.UtcNow;
        File.Delete(file);
        return now;
    }

    /// <summary>A file that <paramref name="action"/> read and that somebody else wrote after <paramref name="begun"/>; null for none.</summary>
    private string? ChangedSince(DateTime begun, BuildAction action) =>
        ChangedSince(begun, action, action.Depfile is { } depfile && File.Exists(action.Full(depfile))
            ? Depfiles.Inputs(File.ReadAllText(action.Full(depfile)))
            : []);

    private string? ChangedSince(DateTime begun, BuildAction action, IReadOnlyList<string> discovered)
    {
        // One that this build made just before has the same time when the clock of the files is a coarse one.
        return action.Inputs.Concat(discovered).FirstOrDefault(file =>
            FileStamps.Of(action.Full(file)) is var (_, touched) && touched >= begun && !_ownOutputs.Value.Contains(action.Full(file)));
    }

    // Waits for what action needs of the machine, and keeps for tazel log what-ran how long it took.
    private async Task WaitedAsync(BuildAction action, Task free)
    {
        if (free.IsCompletedSuccessfully)
        {
            return;
        }

        var from = timeline?.Now ?? 0;
        await free.ConfigureAwait(false);
        timeline?.AddWait(action, from);
    }

    /// <summary>Runs here an action that held a remote slot, once a local one is free.</summary>
    private async Task<ProcessResult> RunWithLocalSlotAsync(BuildAction action, bool forced, DateTime begun, CancellationToken cancel)
    {
        await WaitedAsync(action, _slots!.WaitAsync(CancellationToken.None)).ConfigureAwait(false);
        try
        {
            return await RunAsync(action, forced, begun, cancel).ConfigureAwait(false);
        }
        finally
        {
            _slots.Release();
        }
    }

    /// <summary>
    /// Whether <paramref name="action"/> runs whatever the caches say: every action with <c>--nocache</c>, the
    /// compilations with <c>--recompile</c>. A link or an archive under <c>--recompile</c> runs only when the objects it
    /// reads came out different.
    /// </summary>
    internal bool Forced(BuildAction action) => policy switch
    {
        CachePolicy.NoCache => true,
        CachePolicy.Recompile => action.Kind is ActionKind.Compile or ActionKind.CompileAndLink,
        _ => false,
    };

    // The action's work or command; a forced compilation with a cache of the compiler's own gets a fresh one, which
    // is removed after.
    private async Task<ProcessResult> RunAsync(BuildAction action, bool forced, DateTime begun, CancellationToken cancel)
    {
        if (action.Work is { } work)
        {
            return await work(cancel).ConfigureAwait(false);
        }

        // Under load scheduling a program starts when the machine's measured load leaves room for it.
        if (load is not null)
        {
            await WaitedAsync(action, load.EnterAsync(cancel)).ConfigureAwait(false);
        }

        try
        {
            return await RunProgramAsync(action, forced, begun, cancel).ConfigureAwait(false);
        }
        finally
        {
            load?.Leave();
        }
    }

    private async Task<ProcessResult> RunProgramAsync(BuildAction action, bool forced, DateTime begun, CancellationToken cancel)
    {
        if (_head is { IsAhead: true })
        {
            var program = _head.Programs.Begin(action, begun, stop => Processes.RunAsync(action.Command, action.Directory, action.Environment, null, stop));
            return await ResultAsync(action, program, cancel).ConfigureAwait(false);
        }

        if (!forced || action.WithCompilerCache is not { } withCache || scratch is null)
        {
            return await Processes.RunAsync(action.Command, action.Directory, action.Environment, null, cancel).ConfigureAwait(false);
        }

        var fresh = Path.Combine(scratch, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fresh);
        try
        {
            return await Processes.RunAsync(withCache(fresh), action.Directory, action.Environment, null, cancel).ConfigureAwait(false);
        }
        finally
        {
            Directory.Delete(fresh, recursive: true);
        }
    }

    // --nocache writes no record, in the graph either.
    private async Task RecordInGraphAsync(BuildAction action, bool writes, CancellationToken cancel)
    {
        if (writes && graph is not null)
        {
            await graph.RecordAsync(action, cancel).ConfigureAwait(false);
        }
    }

    // What the command printed, kept beside the action's outputs; a log that cannot be written costs nothing else.
    private async Task WriteLogAsync(BuildAction action, string file, ProcessResult result)
    {
        try
        {
            var text = $"{string.Join(' ', action.Command)}\nexit {result.ExitCode}\n{result.Output}";
            await File.WriteAllTextAsync(file, text).ConfigureAwait(false);
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException)
        {
            reporter.Warning($"the log of \"{action.Description}\" was not written: {problem.Message}");
        }
    }

    /// <summary>Marks <paramref name="action"/> made and says so; with <paramref name="record"/>, the local cache records it.</summary>
    private void Made(BuildAction action, int total, string description, string output, bool record)
    {
        if (record)
        {
            cache.Record(action);
        }

        action.After?.Invoke();
        _made[action] = true;
        reporter.ActionDone(Interlocked.Increment(ref _done), total, description, output, action.Target);
    }

    private static List<BuildAction> Closure(IEnumerable<BuildAction> goals)
    {
        var seen = new HashSet<BuildAction>();
        var order = new List<BuildAction>();
        var stack = new Stack<BuildAction>(goals);
        while (stack.Count > 0)
        {
            var action = stack.Pop();
            if (seen.Add(action))
            {
                order.Add(action);
                foreach (var prerequisite in action.Prerequisites)
                {
                    stack.Push(prerequisite);
                }
            }
        }

        return order;
    }
}

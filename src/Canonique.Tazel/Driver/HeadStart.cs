// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Driver;

/// <summary>A program that runs for an action, or has run, while no command has its result yet.</summary>
/// <param name="Key">The <see cref="BuildAction.Key"/> of the action.</param>
/// <param name="Begun">When it began, in the time of the file system.</param>
/// <param name="Result">How it ends.</param>
/// <param name="Stop">Ends it early.</param>
internal sealed record BegunProgram(string Key, DateTime Begun, Task<ProcessResult> Result, CancellationTokenSource Stop)
{
    /// <summary>Ends the program, and returns once it writes nothing any more.</summary>
    public async Task EndAsync()
    {
        await Stop.CancelAsync().ConfigureAwait(false);
        await Result.ConfigureAwait(false);
        Stop.Dispose();
    }
}

/// <summary>
/// The programs that the daemon began on its own, for the command that comes next. They write into <c>.tazel/</c> without a
/// command, so its lock stays with them.
/// </summary>
internal sealed class BegunPrograms
{
    // By the full path of the first output, which no two actions of a build share.
    private readonly ConcurrentDictionary<string, BegunProgram> _programs = new(StringComparer.Ordinal);
    private (string Root, StateLock Held)? _lock;

    // Why actions ran ahead since the last command, by the same path.
    private readonly ConcurrentDictionary<string, RebuildReason> _reasons = new(StringComparer.Ordinal);

    /// <summary>How many there are.</summary>
    public int Count => _programs.Count;

    /// <summary>Starts the program of <paramref name="action"/>.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope",
        Justification = "The program has it, and ends with it.")]
    public BegunProgram Begin(BuildAction action, DateTime begun, Func<CancellationToken, Task<ProcessResult>> run)
    {
        var stop = new CancellationTokenSource();
        var program = new BegunProgram(action.Key, begun, run(stop.Token), stop);
        _programs[PathOf(action)] = program;
        return program;
    }

    /// <summary>The program of <paramref name="action"/>, if there is one.</summary>
    public BegunProgram? Find(BuildAction action) => _programs.GetValueOrDefault(PathOf(action));

    /// <summary>Forgets <paramref name="program"/>, whose result the caller has or does not want.</summary>
    public void Remove(BuildAction action, BegunProgram program) => _programs.TryRemove(new(PathOf(action), program));

    /// <summary>Ends every program that belongs to none of <paramref name="actions"/> as they are planned now.</summary>
    public async Task KeepOnlyAsync(IEnumerable<BuildAction> actions)
    {
        if (_programs.IsEmpty)
        {
            return;
        }

        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var action in actions)
        {
            keys[PathOf(action)] = action.Key;
        }

        await EndAsync(_programs.Where(entry => keys.GetValueOrDefault(entry.Key) != entry.Value.Key)).ConfigureAwait(false);
    }

    /// <summary>Keeps the lock of the module at <paramref name="root"/> for as long as programs write into it.</summary>
    /// <returns>Whether it is kept; else there is no program, and it stays with the caller.</returns>
    public bool Keep(string root, StateLock held)
    {
        if (_programs.IsEmpty)
        {
            return false;
        }

        _lock = (root, held);
        return true;
    }

    /// <summary>The lock of the module at <paramref name="root"/>, if it is kept here; all programs of another module end.</summary>
    public async Task<StateLock?> TakeLockAsync(string? root)
    {
        if (_lock is var (kept, held) && kept == root)
        {
            _lock = null;
            return held;
        }

        await ClearAsync().ConfigureAwait(false);
        return null;
    }

    /// <summary>Ends all programs and releases the lock.</summary>
    public async Task ClearAsync()
    {
        await EndAsync(_programs).ConfigureAwait(false);
        _lock?.Held.Dispose();
        _lock = null;
    }

    /// <summary>
    /// The reasons of a build for <c>tazel log why</c>, with those of what ran ahead of it. An action that ran ahead has no
    /// record any more, so its first reason is the one that says something.
    /// </summary>
    public IReadOnlyList<RebuildReason> Explain(IReadOnlyList<RebuildReason> reasons)
    {
        var ahead = _reasons.Values.ToList();
        _reasons.Clear();
        var known = ahead.Select(reason => reason.Outputs[0]).ToHashSet(StringComparer.Ordinal);
        return [.. ahead, .. reasons.Where(reason => !known.Contains(reason.Outputs[0]))];
    }

    /// <summary>Keeps the reasons of a build ahead for <see cref="Explain"/>.</summary>
    public void KeepReasons(IReadOnlyList<RebuildReason> reasons)
    {
        foreach (var reason in reasons)
        {
            _reasons.TryAdd(reason.Outputs[0], reason);
        }
    }

    private async Task EndAsync(IEnumerable<KeyValuePair<string, BegunProgram>> programs) =>
        await Task.WhenAll(programs.ToList().Select(entry => _programs.TryRemove(entry) ? entry.Value.EndAsync() : Task.CompletedTask))
            .ConfigureAwait(false);

    private static string PathOf(BuildAction action) => action.Full(action.Outputs[0]);
}

/// <summary>
/// What a command in the daemon has to do with work that is begun before anybody asks for it: it takes that work over, or it is
/// itself the one that the daemon runs ahead of the next command.
/// </summary>
/// <param name="programs">The programs that were begun.</param>
/// <param name="asked">Ends when a command has come; <see cref="CancellationToken.None"/> for that command.</param>
internal sealed class HeadStart(BegunPrograms programs, CancellationToken asked)
{
    private static readonly AsyncLocal<HeadStart?> Now = new();

    /// <summary>That of the command that runs here; null outside the daemon.</summary>
    public static HeadStart? Current
    {
        get => Now.Value;
        set => Now.Value = value;
    }

    public BegunPrograms Programs => programs;

    public CancellationToken Asked => asked;

    /// <summary>Whether the daemon runs this ahead of a command.</summary>
    public bool IsAhead => asked.CanBeCanceled;

    /// <summary>Half of <paramref name="jobs"/> for a build that the daemon runs ahead, as somebody works on the machine; else all.</summary>
    public static int JobsOf(int jobs) => Current is { IsAhead: true } ? Math.Max(1, jobs / 2) : jobs;

    /// <summary>The root of the module whose files the daemon watches from now on, to do the same again; empty for none, and null when
    /// the command builds nothing.</summary>
    public string? Watched { get; set; }
}

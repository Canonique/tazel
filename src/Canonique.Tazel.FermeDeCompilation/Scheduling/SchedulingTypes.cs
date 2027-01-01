// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using Canonique.Tazel.Reapi;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Re = Build.Bazel.Remote.Execution.V2;
using Status = Grpc.Core.Status;

namespace Canonique.Tazel.FermeDeCompilation.Scheduling;

/// <summary>How a Ferme runs actions.</summary>
internal sealed record SchedulerSettings
{
    /// <summary>A lease a worker does not renew for this long is lost.</summary>
    public TimeSpan LeaseTime { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How often an action goes back to the queue after a worker lost it or failed to run it.</summary>
    public int MaxRetries { get; init; } = 3;

    /// <summary>How long an action whose workers all left waits for one to come back.</summary>
    public TimeSpan NoWorkerGrace { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>How long an operation nobody follows goes on; a client whose connection broke comes back sooner.</summary>
    public TimeSpan AbandonAfter { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>How long a finished operation can still be asked for.</summary>
    public TimeSpan KeepFinished { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>The most finished operations kept.</summary>
    public int MaxFinished { get; init; } = 4096;

    /// <summary>The most actions that wait for a worker.</summary>
    public int MaxQueued { get; init; } = 10_000;

    /// <summary>The most operations that have not ended, those that share a run included.</summary>
    public int MaxOperations { get; init; } = 50_000;

    /// <summary>How long an action waits for a worker that has not failed on it, before one that has may try again.</summary>
    public TimeSpan OtherWorkerWait { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>How long a command may take when its action does not say.</summary>
    public TimeSpan DefaultTimeout { get; init; } = TimeSpan.FromHours(1);

    /// <summary>The longest an action may ask for.</summary>
    public TimeSpan MaxTimeout { get; init; } = TimeSpan.FromHours(6);

    /// <summary>What a worker may take beside the command's time, for the inputs and the outputs, before its lease is lost.</summary>
    public TimeSpan TransferTime { get; init; } = TimeSpan.FromMinutes(30);
}

/// <summary>A property of a platform: what an action asks for, or what a worker offers.</summary>
internal readonly record struct PlatformProperty(string Name, string Value)
{
    /// <inheritdoc/>
    public override string ToString() => $"{Name}={Value}";
}

/// <summary>An action to run.</summary>
/// <param name="Action">Its digest.</param>
/// <param name="Mergeable">Whether two requests for it may share one run; not when its result may not be cached.</param>
/// <param name="Priority">Lower runs sooner; 0 is the default.</param>
/// <param name="Timeout">How long the command may take.</param>
/// <param name="Properties">What it asks of its worker.</param>
internal sealed record ExecutionRequest(
    BlobDigest Action, bool Mergeable, int Priority, TimeSpan Timeout, IReadOnlyList<PlatformProperty> Properties);

/// <summary>How an action ended: a result, a status that is not OK, or both when a command that ran out of time left one.</summary>
internal sealed record Outcome(Re.ActionResult? Result, Status Status)
{
    /// <summary>What names the blobs that were missing, for the client to upload them (<see cref="MissingBlobs"/>).</summary>
    public IReadOnlyList<Any> Details { get; init; } = [];
}

/// <summary>Where an operation is.</summary>
/// <param name="Stage">The stage, as the API names it.</param>
/// <param name="QueuedAt">When its action was queued.</param>
/// <param name="Worker">The name of the worker that has it.</param>
/// <param name="Outcome">How it ended; null until then.</param>
internal sealed record OperationState(Re.ExecutionStage.Types.Value Stage, DateTimeOffset QueuedAt, string? Worker, Outcome? Outcome);

/// <summary>What a worker says of itself.</summary>
internal sealed record WorkerDescription(string Name, int Slots, IReadOnlyCollection<PlatformProperty> Properties);

/// <summary>What the scheduler tells a worker.</summary>
internal abstract record WorkerCommand
{
    private WorkerCommand()
    {
    }

    /// <summary>Run this action.</summary>
    internal sealed record Run(string Lease, BlobDigest Action, TimeSpan Timeout) : WorkerCommand;

    /// <summary>Stop it, nobody waits for it.</summary>
    internal sealed record Stop(string Lease) : WorkerCommand;
}

/// <summary>Why an action was not queued.</summary>
internal enum SchedulerRefusal
{
    /// <summary>No worker offers what it asks for.</summary>
    NoWorker,

    /// <summary>Too many wait already.</summary>
    Full,
}

/// <summary>What the scheduler has to do now.</summary>
internal sealed record SchedulerStatistics(int Queued, int Running, int Workers, int Operations);

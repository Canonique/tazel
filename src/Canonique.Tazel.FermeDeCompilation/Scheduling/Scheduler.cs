// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Grpc.Core;
using Stage = Build.Bazel.Remote.Execution.V2.ExecutionStage.Types.Value;

namespace Canonique.Tazel.FermeDeCompilation.Scheduling;

/// <summary>
/// Gives actions to workers. Clients submit an action and follow an operation; workers hold an action by a lease they
/// renew. It knows neither the network nor the store, and does what takes time only when <see cref="Tick"/> is called.
/// </summary>
/// <remarks>
/// <para>
/// An operation is one client's request, an execution is the run it waits for. Requests for the same action share one
/// execution while it is under way, and it is stopped only when no operation wants it any more.
/// </para>
/// <para>
/// An execution is queued, or held by exactly one lease, or finished. A lease that is lost, or that ends with an error
/// which may be the worker's, puts it back in the queue <see cref="SchedulerSettings.MaxRetries"/> times; then it
/// ends with the last error. It goes to a worker that has not failed on it while there is one.
/// </para>
/// </remarks>
internal sealed class Scheduler(SchedulerSettings settings, TimeProvider clock)
{
    private readonly TimeProvider _clock = clock;
    private readonly Lock _gate = new();
    private readonly SortedSet<Execution> _queue = new(QueueOrder.Instance);
    private readonly Dictionary<BlobDigest, Execution> _mergeable = [];
    private readonly Dictionary<string, Operation> _operations = new(StringComparer.Ordinal);
    private readonly Queue<Operation> _finished = new();
    private readonly List<Worker> _workers = [];
    private long _sequence;

    /// <summary>How it was set.</summary>
    public SchedulerSettings Settings => settings;

    /// <summary>What there is to do now.</summary>
    public SchedulerStatistics Statistics
    {
        get
        {
            lock (_gate)
            {
                return new SchedulerStatistics(_queue.Count, _workers.Sum(worker => worker.Leases.Count), _workers.Count, _operations.Count);
            }
        }
    }

    /// <summary>
    /// Queues <paramref name="request"/>, or joins the run of the same action that is under way. The operation has to be
    /// followed (<see cref="Operation.Follow"/>) within <see cref="SchedulerSettings.AbandonAfter"/>.
    /// </summary>
    public bool TrySubmit(ExecutionRequest request, [NotNullWhen(true)] out Operation? operation, out SchedulerRefusal refusal)
    {
        ArgumentNullException.ThrowIfNull(request);
        (operation, refusal) = (null, default);
        lock (_gate)
        {
            if (_operations.Count - _finished.Count >= settings.MaxOperations)
            {
                refusal = SchedulerRefusal.Full;
                return false;
            }

            if (!request.Mergeable || !_mergeable.TryGetValue(request.Action, out var execution))
            {
                if (!_workers.Exists(worker => worker.Takes(request)))
                {
                    refusal = SchedulerRefusal.NoWorker;
                    return false;
                }

                if (_queue.Count >= settings.MaxQueued)
                {
                    refusal = SchedulerRefusal.Full;
                    return false;
                }

                execution = new Execution(request, _sequence++, _clock.GetUtcNow());
                if (request.Mergeable)
                {
                    _mergeable.Add(request.Action, execution);
                }

                _queue.Add(execution);
            }
            else if (request.Priority < execution.Priority)
            {
                // Whoever is in a greater hurry decides. The queue is sorted by it, so it is taken out first.
                var queued = _queue.Remove(execution);
                execution.Priority = request.Priority;
                if (queued)
                {
                    _queue.Add(execution);
                }
            }

            operation = new Operation(this, execution, _clock.GetTimestamp());
            execution.Operations.Add(operation);
            _operations.Add(operation.Name, operation);
            Dispatch();
            return true;
        }
    }

    /// <summary>The operation named <paramref name="name"/>; null when there is none, or none any more.</summary>
    public Operation? Find(string name)
    {
        lock (_gate)
        {
            return _operations.GetValueOrDefault(name);
        }
    }

    /// <summary>Ends <paramref name="operation"/> as cancelled, unless it has ended; its run stops when no other needs it.</summary>
    public void Cancel(Operation operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        lock (_gate)
        {
            Cancel(operation, "the operation was cancelled");
            Dispatch();
        }
    }

    /// <summary>Takes a worker on. It is told what to do through <see cref="Worker.Commands"/> until it is disposed.</summary>
    public Worker Connect(WorkerDescription description)
    {
        ArgumentNullException.ThrowIfNull(description);
        lock (_gate)
        {
            var worker = new Worker(this, description, _clock.GetTimestamp());
            _workers.Add(worker);
            Dispatch();
            return worker;
        }
    }

    /// <summary>
    /// Does what became due since the last time: leases that were not renewed, workers that said nothing, actions no
    /// worker is there for, operations nobody follows, and finished ones to forget. Called about once a second.
    /// </summary>
    public void Tick()
    {
        lock (_gate)
        {
            var now = _clock.GetTimestamp();
            foreach (var worker in _workers.ToList())
            {
                if (Passed(worker.HeardAt, now) > settings.LeaseTime)
                {
                    Leave(worker, "stopped answering");
                    continue;
                }

                foreach (var lease in worker.Leases.Values.ToList())
                {
                    // The worker answers. If it has the action after all, it is not to go on beside the next one.
                    if (Passed(lease.RenewedAt, now) > settings.LeaseTime)
                    {
                        worker.Tell(new WorkerCommand.Stop(lease.Id));
                        Lose(lease, $"the worker {worker.Name} does not have the action any more");
                    }
                    else if (lease.Execution.Lease == lease && Passed(lease.GivenAt, now) > lease.Execution.Request.Timeout + settings.TransferTime)
                    {
                        // It still runs there, so the slot stays taken until the worker says that it stopped.
                        worker.Tell(new WorkerCommand.Stop(lease.Id));
                        Settle(lease, Lost($"the worker {worker.Name} did not end the action in its time"));
                    }
                }
            }

            foreach (var execution in _queue.ToList())
            {
                if (_workers.Exists(worker => worker.Takes(execution.Request)))
                {
                    execution.NoWorkerSince = null;
                }
                else if (execution.NoWorkerSince is not { } since)
                {
                    execution.NoWorkerSince = now;
                }
                else if (Passed(since, now) > settings.NoWorkerGrace)
                {
                    Finish(execution, new Outcome(null, new Status(StatusCode.FailedPrecondition, "every worker that could run the action has left")));
                }
            }

            foreach (var operation in _operations.Values.Where(operation => operation is { Done: false, Followers: 0 }).ToList())
            {
                if (Passed(operation.LeftAt, now) > settings.AbandonAfter)
                {
                    Cancel(operation, "nobody followed the operation any more");
                }
            }

            while (_finished.TryPeek(out var oldest) && (_finished.Count > settings.MaxFinished || Passed(oldest.LeftAt, now) > settings.KeepFinished))
            {
                _finished.Dequeue();
                _operations.Remove(oldest.Name);
            }

            Dispatch();
        }
    }

    private static bool MayBeTheWorkers(StatusCode code) =>
        code is StatusCode.Aborted or StatusCode.Internal or StatusCode.ResourceExhausted or StatusCode.Unavailable or StatusCode.Unknown;

    private TimeSpan Passed(long since, long now) => _clock.GetElapsedTime(since, now);

    // Gives queued actions to free slots, in the queue's order. Every change that may free a slot or fill the queue ends
    // with it, so between two calls no action waits that could run.
    private void Dispatch()
    {
        var free = _workers.Sum(worker => worker.Free);
        if (free == 0)
        {
            return;
        }

        var now = _clock.GetTimestamp();
        var given = new List<Execution>();
        foreach (var execution in _queue)
        {
            // A worker that failed on it would soon use up its tries while the others are busy.
            var able = _workers.Where(worker => worker.Takes(execution.Request)).ToList();
            var fresh = execution.RetryAt is { } since && Passed(since, now) > settings.OtherWorkerWait
                ? []
                : able.Where(worker => !execution.FailedOn.Contains(worker)).ToList();
            if ((fresh.Count > 0 ? fresh : able).Where(worker => worker.Free > 0).MaxBy(worker => worker.Free) is not { } chosen)
            {
                continue;
            }

            given.Add(execution);
            var lease = new Lease(chosen, execution, now);
            execution.Lease = lease;
            execution.NoWorkerSince = null;
            chosen.Leases.Add(lease.Id, lease);
            chosen.Tell(new WorkerCommand.Run(lease.Id, execution.Request.Action, execution.Request.Timeout));
            execution.SayChanged();
            if (--free == 0)
            {
                break;
            }
        }

        _queue.ExceptWith(given);
    }

    private void Leave(Worker worker, string how)
    {
        if (!_workers.Remove(worker))
        {
            return;
        }

        worker.Close();
        foreach (var lease in worker.Leases.Values.ToList())
        {
            Lose(lease, $"the worker {worker.Name} {how}");
        }
    }

    private static Outcome Lost(string why) => new(null, new Status(StatusCode.Unavailable, why));

    private void Lose(Lease lease, string why) => End(lease, Lost(why));

    // The worker does not have the action any more.
    private void End(Lease lease, Outcome outcome)
    {
        lease.Worker.Leases.Remove(lease.Id);
        Settle(lease, outcome);
    }

    // What becomes of the action of a lease. Of one that was stopped, or given to another worker, that is known already.
    private void Settle(Lease lease, Outcome outcome)
    {
        var execution = lease.Execution;
        if (execution.Lease != lease)
        {
            return;
        }

        execution.Lease = null;
        if (!MayBeTheWorkers(outcome.Status.StatusCode))
        {
            Finish(execution, outcome);
            return;
        }

        execution.FailedOn.Add(lease.Worker);
        if (execution.Retries++ < settings.MaxRetries)
        {
            // Under its old place in the queue: it has waited already.
            execution.RetryAt = _clock.GetTimestamp();
            _queue.Add(execution);
            execution.SayChanged();
            return;
        }

        Finish(execution, outcome with
        {
            Status = new Status(outcome.Status.StatusCode, $"no worker could run the action in {execution.Retries} tries; the last time: {outcome.Status.Detail}"),
        });
    }

    private void Finish(Execution execution, Outcome outcome)
    {
        Forget(execution);
        execution.Outcome = outcome;
        foreach (var operation in execution.Operations)
        {
            End(operation, outcome);
        }

        execution.SayChanged();
    }

    // No request joins it any more, and it does not wait any more.
    private void Forget(Execution execution)
    {
        _queue.Remove(execution);
        if (execution.Request.Mergeable)
        {
            _mergeable.Remove(execution.Request.Action);
        }
    }

    private void End(Operation operation, Outcome outcome)
    {
        operation.Outcome = outcome;
        operation.LeftAt = _clock.GetTimestamp();
        _finished.Enqueue(operation);
    }

    private void Cancel(Operation operation, string why)
    {
        if (operation.Done)
        {
            return;
        }

        var execution = operation.Execution;
        execution.Operations.Remove(operation);
        End(operation, new Outcome(null, new Status(StatusCode.Cancelled, why)));
        if (execution.Operations.Count == 0)
        {
            Forget(execution);
            if (execution.Lease is { } lease)
            {
                // Its slot stays taken until the worker says that it stopped.
                execution.Lease = null;
                lease.Worker.Tell(new WorkerCommand.Stop(lease.Id));
            }
        }

        execution.SayChanged();
    }

    /// <summary>One client's request.</summary>
    internal sealed class Operation(Scheduler scheduler, Execution execution, long now)
    {
        /// <summary>Its name: random, so that only who asked for it knows it.</summary>
        public string Name { get; } = Guid.NewGuid().ToString("N");

        /// <summary>The digest of its action.</summary>
        public BlobDigest Action => Execution.Request.Action;

        internal Execution Execution { get; } = execution;

        internal Outcome? Outcome { get; set; }

        internal bool Done => Outcome is not null;

        internal int Followers { get; set; }

        // When its last follower left, or it ended, whichever was later.
        internal long LeftAt { get; set; } = now;

        /// <summary>Says that somebody waits for the operation, until the return value is disposed.</summary>
        public IDisposable Follow() => new Follower(scheduler, this);

        /// <summary>Where the operation is, and a task that ends when that changed.</summary>
        public (OperationState State, Task Changed) Look()
        {
            lock (scheduler._gate)
            {
                var stage = Done ? Stage.Completed : Execution.Lease is null ? Stage.Queued : Stage.Executing;
                return (new OperationState(stage, Execution.QueuedAt, Execution.Lease?.Worker.Name, Outcome), Execution.Changed);
            }
        }

        private sealed class Follower : IDisposable
        {
            private readonly Scheduler _scheduler;
            private Operation? _operation;

            public Follower(Scheduler scheduler, Operation operation)
            {
                (_scheduler, _operation) = (scheduler, operation);
                lock (scheduler._gate)
                {
                    operation.Followers++;
                }
            }

            public void Dispose()
            {
                lock (_scheduler._gate)
                {
                    if (_operation is { } operation)
                    {
                        _operation = null;
                        operation.Followers--;
                        if (!operation.Done)
                        {
                            operation.LeftAt = _scheduler._clock.GetTimestamp();
                        }
                    }
                }
            }
        }
    }

    /// <summary>A worker that is connected. Disposing it gives its actions to others.</summary>
    internal sealed class Worker : IDisposable
    {
        private readonly Scheduler _scheduler;
        private readonly HashSet<PlatformProperty> _properties;
        private readonly int _slots;
        // Bounded by the leases: each has a Run and at most two Stops.
        private readonly Channel<WorkerCommand> _commands = Channel.CreateUnbounded<WorkerCommand>(new UnboundedChannelOptions { SingleReader = true });
        private bool _draining;

        internal Worker(Scheduler scheduler, WorkerDescription description, long now)
        {
            _scheduler = scheduler;
            _slots = description.Slots;
            _properties = [.. description.Properties];
            Name = description.Name;
            HeardAt = now;
        }

        /// <summary>What people call it.</summary>
        public string Name { get; }

        /// <summary>What it is to do. It ends when the scheduler lets the worker go.</summary>
        public ChannelReader<WorkerCommand> Commands => _commands.Reader;

        internal Dictionary<string, Lease> Leases { get; } = new(StringComparer.Ordinal);

        internal long HeardAt { get; private set; }

        internal int Free => _draining ? 0 : _slots - Leases.Count;

        /// <summary>Renews the leases in <paramref name="leases"/>; those that are not the worker's are passed over.</summary>
        public void Renew(IEnumerable<string> leases)
        {
            ArgumentNullException.ThrowIfNull(leases);
            lock (_scheduler._gate)
            {
                HeardAt = _scheduler._clock.GetTimestamp();
                foreach (var id in leases)
                {
                    if (Leases.TryGetValue(id, out var lease))
                    {
                        lease.RenewedAt = HeardAt;
                    }
                }
            }
        }

        /// <summary>
        /// Ends a lease with what became of its action. False when the worker does not hold it any more: the action was
        /// given to another, or stopped.
        /// </summary>
        public bool Finish(string lease, Outcome outcome)
        {
            ArgumentNullException.ThrowIfNull(outcome);
            lock (_scheduler._gate)
            {
                HeardAt = _scheduler._clock.GetTimestamp();
                if (!Leases.TryGetValue(lease, out var held))
                {
                    return false;
                }

                var wanted = held.Execution.Lease == held;
                _scheduler.End(held, outcome);
                _scheduler.Dispatch();
                return wanted;
            }
        }

        /// <summary>Whether somebody still waits for the action of <paramref name="lease"/>, and which it is.</summary>
        public ExecutionRequest? RequestOf(string lease)
        {
            lock (_scheduler._gate)
            {
                return Leases.TryGetValue(lease, out var held) && held.Execution.Lease == held ? held.Execution.Request : null;
            }
        }

        /// <summary>The worker wants no more actions.</summary>
        public void Drain()
        {
            lock (_scheduler._gate)
            {
                HeardAt = _scheduler._clock.GetTimestamp();
                _draining = true;
            }
        }

        /// <summary>The worker is gone.</summary>
        public void Dispose()
        {
            lock (_scheduler._gate)
            {
                _scheduler.Leave(this, "left");
                _scheduler.Dispatch();
            }
        }

        // Whether it could run the action, now or when it has a free slot.
        internal bool Takes(ExecutionRequest request) => !_draining && request.Properties.All(_properties.Contains);

        internal void Tell(WorkerCommand command) => _commands.Writer.TryWrite(command);

        internal void Close() => _commands.Writer.TryComplete();
    }

    /// <summary>A run of an action.</summary>
    internal sealed class Execution(ExecutionRequest request, long sequence, DateTimeOffset now)
    {
        private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal ExecutionRequest Request { get; } = request;

        internal long Sequence { get; } = sequence;

        internal DateTimeOffset QueuedAt { get; } = now;

        internal int Priority { get; set; } = request.Priority;

        internal int Retries { get; set; }

        internal HashSet<Worker> FailedOn { get; } = [];

        // When it came back to the queue the last time.
        internal long? RetryAt { get; set; }

        internal long? NoWorkerSince { get; set; }

        internal Lease? Lease { get; set; }

        internal Outcome? Outcome { get; set; }

        internal List<Operation> Operations { get; } = [];

        internal Task Changed => _changed.Task;

        internal void SayChanged()
        {
            var changed = _changed;
            _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            changed.SetResult();
        }
    }

    /// <summary>A worker's hold on an execution.</summary>
    internal sealed class Lease(Worker worker, Execution execution, long now)
    {
        internal string Id { get; } = Guid.NewGuid().ToString("N");

        internal Worker Worker { get; } = worker;

        internal Execution Execution { get; } = execution;

        internal long GivenAt { get; } = now;

        internal long RenewedAt { get; set; } = now;
    }

    private sealed class QueueOrder : IComparer<Execution>
    {
        public static readonly QueueOrder Instance = new();

        public int Compare(Execution? x, Execution? y) => (x!.Priority, x.Sequence).CompareTo((y!.Priority, y.Sequence));
    }
}

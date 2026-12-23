// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Canonique.Tazel.FermeDeCompilation;
using Canonique.Tazel.FermeDeCompilation.Scheduling;
using Grpc.Core;
using Xunit;
using Re = Build.Bazel.Remote.Execution.V2;
using Stage = Build.Bazel.Remote.Execution.V2.ExecutionStage.Types.Value;

namespace Canonique.Tazel.Tests;

/// <summary>The scheduler of the Ferme de Compilation: which worker gets which action, and what becomes of it.</summary>
public sealed class FermeSchedulerTests
{
    private static readonly SchedulerSettings Settings = new()
    {
        LeaseTime = TimeSpan.FromSeconds(30),
        MaxRetries = 3,
        NoWorkerGrace = TimeSpan.FromSeconds(60),
        AbandonAfter = TimeSpan.FromSeconds(60),
        KeepFinished = TimeSpan.FromMinutes(5),
        MaxQueued = 100,
        MaxOperations = 150,
        MaxFinished = 50,
    };

    private static readonly PlatformProperty Linux = new("OSFamily", "linux");
    private static readonly PlatformProperty Mac = new("OSFamily", "macos");
    private static readonly PlatformProperty Arm = new("ISA", "aarch64");
    private static readonly Outcome Good = new(new Re.ActionResult(), Status.DefaultSuccess);

    private readonly Clock _clock = new();
    private readonly Scheduler _scheduler;

    public FermeSchedulerTests() => _scheduler = new Scheduler(Settings, _clock);

    [Fact]
    public void AnActionGoesToAWorkerAndItsResultToTheClient()
    {
        using var worker = Worker("one", 1, Linux);
        var operation = Submit("a", properties: Linux);
        var run = Run(worker);
        Assert.Equal((DigestOf("a"), TimeSpan.FromMinutes(1)), (run.Action, run.Timeout));

        var (state, changed) = operation.Look();
        Assert.Equal((Stage.Executing, "one", _clock.GetUtcNow()), (state.Stage, state.Worker, state.QueuedAt));
        Assert.False(changed.IsCompleted);
        Assert.True(worker.Finish(run.Lease, Good));
        Assert.True(changed.IsCompleted);
        Assert.Same(Good, operation.Look().State.Outcome);
        Assert.Equal(Stage.Completed, operation.Look().State.Stage);
        Assert.Equal(new SchedulerStatistics(0, 0, 1, 1), _scheduler.Statistics);

        // The lease is over.
        Assert.False(worker.Finish(run.Lease, Good));
        Assert.Null(worker.RequestOf(run.Lease));
    }

    [Fact]
    public void AWorkerNeedsEveryPropertyAndMayOfferMore()
    {
        Assert.Equal(SchedulerRefusal.NoWorker, Refused("a"));
        using var mac = Worker("mac", 4, Mac, Arm);
        using var both = Worker("both", 1, Linux, Mac, Arm);
        Assert.Equal(SchedulerRefusal.NoWorker, Refused("a", new PlatformProperty("OSFamily", "Linux")));
        Assert.Equal(SchedulerRefusal.NoWorker, Refused("a", Linux, new PlatformProperty("container-image", "x")));

        Submit("a", properties: [Linux, Arm]);
        Assert.Equal(DigestOf("a"), Run(both).Action);
        // The one with the most free slots; and what fits only a busy worker waits for it.
        Submit("b", properties: Mac);
        Assert.Equal(DigestOf("b"), Run(mac).Action);
        var waiting = Submit("c", properties: Linux);
        Assert.Equal(Stage.Queued, waiting.Look().State.Stage);
        AssertIdle(mac);
    }

    [Fact]
    public void TheQueueRunsByPriorityThenByAge()
    {
        using var worker = Worker("one", 1);
        Submit("running");
        var lease = Run(worker).Lease;
        Submit("late", priority: 5);
        Submit("first");
        Submit("second");
        Submit("urgent", priority: -1);
        // Asked for again by somebody in a greater hurry.
        Submit("late", priority: -2);

        var order = new List<BlobDigest>();
        while (worker.Finish(lease, Good) && worker.Commands.TryRead(out var next))
        {
            var run = Assert.IsType<WorkerCommand.Run>(next);
            order.Add(run.Action);
            lease = run.Lease;
        }

        Assert.Equal(new[] { "late", "urgent", "first", "second" }.Select(DigestOf), order);
    }

    [Fact]
    public void TheSameActionRunsOnceForEverybodyWhoWaits()
    {
        using var worker = Worker("one", 4);
        var (one, two) = (Submit("a"), Submit("a"));
        var run = Run(worker);
        AssertIdle(worker);
        Assert.NotEqual(one.Name, two.Name);

        // One of them gives up; the run goes on for the other.
        _scheduler.Cancel(one);
        Assert.Equal(StatusCode.Cancelled, one.Look().State.Outcome!.Status.StatusCode);
        AssertIdle(worker);
        Assert.True(worker.Finish(run.Lease, Good));
        Assert.Same(Good, two.Look().State.Outcome);
        Assert.Equal(StatusCode.Cancelled, one.Look().State.Outcome!.Status.StatusCode);

        // Over: the next request is a run of its own. One whose result may not be cached is never shared.
        Submit("a");
        Assert.Equal(DigestOf("a"), Run(worker).Action);
        Submit("alone", mergeable: false);
        Submit("alone", mergeable: false);
        Assert.NotEqual(Run(worker).Lease, Run(worker).Lease);
    }

    [Fact]
    public void ACancelledRunIsStoppedAndKeepsItsSlotUntilItSaysSo()
    {
        using var worker = Worker("one", 1);
        var operation = Submit("a");
        var run = Run(worker);
        var next = Submit("b");
        var gone = Submit("c");
        _scheduler.Cancel(gone);
        _scheduler.Cancel(operation);
        _scheduler.Cancel(operation);
        Assert.Equal(new WorkerCommand.Stop(run.Lease), Read(worker));
        Assert.Null(worker.RequestOf(run.Lease));
        AssertIdle(worker);

        // Asked for again meanwhile, it is not the run that is being stopped.
        var again = Submit("a");
        Assert.False(worker.Finish(run.Lease, Good));
        Assert.Equal(StatusCode.Cancelled, operation.Look().State.Outcome!.Status.StatusCode);
        Assert.Equal(DigestOf("b"), Run(worker).Action);
        Assert.Equal((Stage.Executing, Stage.Queued), (next.Look().State.Stage, again.Look().State.Stage));
        Assert.Equal(1, _scheduler.Statistics.Queued);
    }

    [Fact]
    public void WhatAWorkerLeavesGoesToAnother()
    {
        var first = Worker("first", 2);
        var operation = Submit("a");
        var lost = Run(first);
        using var second = Worker("second", 1);
        first.Dispose();
        first.Dispose();
        Assert.True(first.Commands.Completion.IsCompleted);
        Assert.False(first.Finish(lost.Lease, Good));

        var run = Run(second);
        Assert.Equal((lost.Action, "second"), (run.Action, operation.Look().State.Worker));
        Assert.True(second.Finish(run.Lease, Good));
        Assert.Same(Good, operation.Look().State.Outcome);
    }

    [Fact]
    public void ALeaseHasToBeRenewed()
    {
        using var worker = Worker("one", 2);
        using var other = Worker("other", 2);
        Submit("a");
        Submit("b");
        var (kept, forgotten) = (Run(worker), Run(other));
        for (var i = 0; i < 2; i++)
        {
            Pass(20);
            worker.Renew([kept.Lease, "not one of mine", forgotten.Lease]);
            other.Renew([]);
        }

        // The other worker answers and does not know the action: it never got there. It is tried elsewhere.
        Assert.Equal(forgotten.Action, Run(worker).Action);
        Assert.Equal(new WorkerCommand.Stop(forgotten.Lease), Read(other));
        Assert.False(other.Finish(forgotten.Lease, Good));
        Assert.True(worker.Finish(kept.Lease, Good));
        Assert.Equal(2, _scheduler.Statistics.Workers);

        // It says nothing at all any more.
        for (var i = 0; i < 2; i++)
        {
            Pass(20);
            other.Renew([]);
        }

        Assert.True(worker.Commands.Completion.IsCompleted);
        Assert.Equal(1, _scheduler.Statistics.Workers);
        Assert.Equal(forgotten.Action, Run(other).Action);
    }

    [Theory]
    [InlineData(StatusCode.Internal, true)]
    [InlineData(StatusCode.Unavailable, true)]
    [InlineData(StatusCode.ResourceExhausted, true)]
    [InlineData(StatusCode.Aborted, true)]
    [InlineData(StatusCode.Unknown, true)]
    [InlineData(StatusCode.DeadlineExceeded, false)]
    [InlineData(StatusCode.FailedPrecondition, false)]
    [InlineData(StatusCode.InvalidArgument, false)]
    public void OnlyWhatMayBeTheWorkersFaultIsTriedAgain(StatusCode code, bool again)
    {
        using var worker = Worker("one", 1);
        var operation = Submit("a");
        var tries = 0;
        while (worker.Commands.TryRead(out var command))
        {
            tries++;
            worker.Finish(Assert.IsType<WorkerCommand.Run>(command).Lease, new Outcome(null, new Status(code, $"try {tries}")));
        }

        Assert.Equal(again ? 4 : 1, tries);
        var status = operation.Look().State.Outcome!.Status;
        Assert.Equal((code, again ? "no worker could run the action in 4 tries; the last time: try 4" : "try 1"), (status.StatusCode, status.Detail));
    }

    [Fact]
    public void AnotherTryGoesToAnotherWorkerWhileThereIsOne()
    {
        using var bad = Worker("bad", 8);
        var operation = Submit("a");
        using var good = Worker("good", 1);
        var failure = new Outcome(null, new Status(StatusCode.Internal, "broken"));
        bad.Finish(Run(bad).Lease, failure);
        // The bad one has eight free slots, and the good one gets it.
        var retry = Run(good);
        AssertIdle(bad);
        good.Finish(retry.Lease, failure);
        // Both have failed on it now, so either may try.
        Assert.Equal(retry.Action, Run(bad).Action);
        Assert.Equal(Stage.Executing, operation.Look().State.Stage);
    }

    [Fact]
    public void AWorkerThatDoesNotEndAnActionInItsTimeLosesIt()
    {
        using var stuck = Worker("stuck", 1);
        Submit("a");
        var run = Run(stuck);
        using var other = Worker("other", 1);
        var limit = TimeSpan.FromMinutes(1) + Settings.TransferTime;
        for (var passed = TimeSpan.Zero; passed <= limit; passed += TimeSpan.FromSeconds(20))
        {
            AssertIdle(other);
            Pass(20);
            stuck.Renew([run.Lease]);
            other.Renew([]);
        }

        Pass(1);
        Assert.Equal(new WorkerCommand.Stop(run.Lease), Read(stuck));
        Assert.Equal(run.Action, Run(other).Action);

        // It still runs there, so there is no room for another until it ends.
        Submit("b");
        for (var i = 0; i < 3; i++)
        {
            Pass(20);
            stuck.Renew([run.Lease]);
            other.Renew([]);
            AssertIdle(stuck);
        }

        Assert.False(stuck.Finish(run.Lease, Good));
        Assert.Contains(Run(stuck).Action, new[] { DigestOf("a"), DigestOf("b") });
    }

    [Fact]
    public void AnActionWaitsAWhileForItsWorkersToComeBack()
    {
        var worker = Worker("one", 1, Linux);
        using var other = Worker("mac", 1, Mac);
        var (running, queued) = (Submit("a", properties: Linux), Submit("b", properties: Linux));
        worker.Dispose();
        PassAlive(50, other);
        using (var back = Worker("one", 2, Linux))
        {
            Assert.Equal(DigestOf("a"), Run(back).Action);
            Assert.Equal(DigestOf("b"), Run(back).Action);
        }

        // Its time begins anew.
        PassAlive(50, other);
        Assert.Equal(Stage.Queued, running.Look().State.Stage);
        PassAlive(30, other);
        Assert.All([running, queued], operation => Assert.Equal(StatusCode.FailedPrecondition, operation.Look().State.Outcome!.Status.StatusCode));
        Assert.Equal(SchedulerRefusal.NoWorker, Refused("c", Linux));
    }

    [Fact]
    public void ADrainingWorkerFinishesAndGetsNothingNew()
    {
        using var worker = Worker("one", 2);
        Submit("a");
        var run = Run(worker);
        worker.Drain();
        Assert.Equal(SchedulerRefusal.NoWorker, Refused("b"));
        Assert.True(worker.Finish(run.Lease, Good));
        AssertIdle(worker);
    }

    [Fact]
    public void AnOperationNobodyFollowsIsCancelledAfterAWhile()
    {
        using var worker = Worker("one", 1);
        var operation = Submit("a", follow: false);
        var run = Run(worker);
        var (first, second) = (operation.Follow(), operation.Follow());
        PassAlive(100, worker, run.Lease);
        first.Dispose();
        first.Dispose();
        PassAlive(100, worker, run.Lease);
        Assert.Equal(Stage.Executing, operation.Look().State.Stage);

        second.Dispose();
        PassAlive(50, worker, run.Lease);
        // The client is back in time.
        using (operation.Follow())
        {
            PassAlive(100, worker, run.Lease);
        }

        Assert.Equal(Stage.Executing, operation.Look().State.Stage);
        PassAlive(70, worker, run.Lease);
        Assert.Equal(StatusCode.Cancelled, operation.Look().State.Outcome!.Status.StatusCode);
        Assert.Equal(new WorkerCommand.Stop(run.Lease), Read(worker));
    }

    [Fact]
    public void AFinishedOperationIsKeptForAWhile()
    {
        using var worker = Worker("one", 1);
        var operation = Submit("a");
        using var following = operation.Follow();
        worker.Finish(Run(worker).Lease, Good);
        PassAlive(280, worker);
        Assert.Same(operation, _scheduler.Find(operation.Name));
        PassAlive(30, worker);
        Assert.Null(_scheduler.Find(operation.Name));
        Assert.Null(_scheduler.Find("another"));

        // And not more of them than there is room for.
        var many = Enumerable.Range(0, 60).Select(i =>
        {
            var one = Submit($"many {i}");
            worker.Finish(Run(worker).Lease, Good);
            return one;
        }).ToList();
        PassAlive(1, worker);
        Assert.Equal(Enumerable.Range(0, 60).Select(i => i >= 10), many.Select(one => _scheduler.Find(one.Name) is not null));
    }

    [Fact]
    public void TheQueueHasAnEnd()
    {
        using var worker = Worker("one", 1);
        for (var i = 0; i <= Settings.MaxQueued; i++)
        {
            Submit($"{i}");
        }

        Assert.Equal(SchedulerRefusal.Full, Refused("one more"));
        // Joining what waits takes no place in it, and there is an end to that as well.
        for (var i = _scheduler.Statistics.Operations; i < Settings.MaxOperations; i++)
        {
            Submit("5");
        }

        Assert.Equal(SchedulerRefusal.Full, Refused("5"));
    }

    [Fact]
    public void ARetryWaitsForAnotherWorkerOnlyForAWhile()
    {
        using var bad = Worker("bad", 1);
        Submit("a");
        var first = Run(bad);
        using var good = Worker("good", 1);
        Submit("b");
        var busy = Run(good);
        bad.Finish(first.Lease, new Outcome(null, new Status(StatusCode.Internal, "broken")));
        for (var i = 0; i < 6; i++)
        {
            AssertIdle(bad);
            Pass(10);
            bad.Renew([]);
            good.Renew([busy.Lease]);
        }

        Pass(1);
        Assert.Equal(first.Action, Run(bad).Action);
        AssertIdle(good);
    }

    // Whatever happens in whatever order: an action is held by one worker at a time, no slot stays free while an action
    // waits that fits it, and in the end every operation ends once.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void AnyOrderOfEventsLeavesNothingBehind(int seed)
    {
        for (var round = 0; round < 60; round++)
        {
            var random = new Random((seed * 1000) + round);
            var clock = new Clock();
            var scheduler = new Scheduler(Settings with { MaxOperations = int.MaxValue, MaxFinished = int.MaxValue, KeepFinished = TimeSpan.FromDays(1) }, clock);
            var workers = new List<Fake>();
            var operations = new List<Scheduler.Operation>();
            var followers = new List<IDisposable>();
            for (var step = 0; step < 150; step++)
            {
                Step(random, clock, scheduler, workers, operations, followers);
                foreach (var worker in workers)
                {
                    worker.Read();
                }

                Check(scheduler, workers);
            }

            // Everybody works and nothing fails any more.
            workers.Add(new Fake(scheduler, 500, [Linux, Mac]));
            for (var turn = 0; operations.Exists(operation => operation.Look().State.Outcome is null); turn++)
            {
                Assert.True(turn < 20, $"seed {seed}, round {round}: something never ends");
                foreach (var worker in workers)
                {
                    worker.Read();
                    foreach (var lease in worker.Held.Keys.ToList())
                    {
                        worker.Finish(lease, Good);
                    }
                }
            }

            Assert.Equal((0, 0), (scheduler.Statistics.Queued, workers.Sum(worker => worker.Held.Count)));
            Assert.All(operations, operation => Assert.True(operation.Look().State.Stage == Stage.Completed));
        }
    }

    private static void Step(
        Random random, Clock clock, Scheduler scheduler, List<Fake> workers, List<Scheduler.Operation> operations, List<IDisposable> followers)
    {
        var worker = workers.Count > 0 ? workers[random.Next(workers.Count)] : null;
        switch (random.Next(10))
        {
            case 0:
                workers.Add(new Fake(scheduler, random.Next(1, 4), random.Next(3) switch { 0 => [Linux], 1 => [Mac], _ => [Linux, Mac] }));
                break;
            case 1 when random.Next(3) == 0 && worker is not null:
                worker.Worker.Dispose();
                workers.Remove(worker);
                break;
            case 2 or 3 or 4:
                var request = new ExecutionRequest(DigestOf($"{random.Next(8)}"), random.Next(4) > 0, random.Next(-1, 2), TimeSpan.FromMinutes(1),
                    random.Next(3) switch { 0 => [Linux], 1 => [Mac], _ => [] });
                if (scheduler.TrySubmit(request, out var operation, out _))
                {
                    operations.Add(operation);
                    followers.Add(operation.Follow());
                }

                break;
            case 5 when operations.Count > 0:
                scheduler.Cancel(operations[random.Next(operations.Count)]);
                break;
            case 6 when followers.Count > 0:
                followers[random.Next(followers.Count)].Dispose();
                break;
            case 7:
                clock.Advance(TimeSpan.FromSeconds(random.Next(1, 25)));
                scheduler.Tick();
                workers.RemoveAll(one => one.Worker.Commands.Completion.IsCompleted);
                break;
            case 8 when worker is not null:
                worker.Worker.Renew(worker.Held.Keys);
                break;
            default:
                if (worker?.Held.Keys.FirstOrDefault() is { } lease)
                {
                    worker.Finish(lease, random.Next(3) switch
                    {
                        0 => new Outcome(null, new Status(StatusCode.Unavailable, "gone")),
                        1 => new Outcome(null, new Status(StatusCode.DeadlineExceeded, "slow")),
                        _ => Good,
                    });
                }

                break;
        }
    }

    private static void Check(Scheduler scheduler, List<Fake> workers)
    {
        Assert.All(workers, worker => Assert.InRange(worker.Held.Count, 0, worker.Slots));
        // A worker that was dropped still believes in its leases; those that count are the scheduler's.
        var wanted = workers.SelectMany(worker => worker.Held.Keys.Select(lease => worker.Worker.RequestOf(lease))).OfType<ExecutionRequest>().ToList();
        Assert.Equal(wanted.Count(request => request.Mergeable), wanted.Where(request => request.Mergeable).Select(request => request.Action).Distinct().Count());
        if (scheduler.Statistics.Queued > 0)
        {
            Assert.True(scheduler.Statistics.Running <= workers.Sum(worker => worker.Slots));
            Assert.DoesNotContain(workers, worker => worker.TakesAll && worker.Held.Count == 0 && worker.NeverFailed);
        }
    }

    private static BlobDigest DigestOf(string text)
    {
        Assert.True(BlobDigest.TryCreate(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text))), text.Length, out var digest));
        return digest;
    }

    private static ExecutionRequest Request(string action, int priority, bool mergeable, PlatformProperty[] properties) =>
        new(DigestOf(action), mergeable, priority, TimeSpan.FromMinutes(1), properties);

    private static WorkerCommand Read(Scheduler.Worker worker)
    {
        Assert.True(worker.Commands.TryRead(out var command), $"{worker.Name} is told nothing");
        return command;
    }

    private static WorkerCommand.Run Run(Scheduler.Worker worker) => Assert.IsType<WorkerCommand.Run>(Read(worker));

    private static void AssertIdle(Scheduler.Worker worker) => Assert.False(worker.Commands.TryRead(out var command), $"{worker.Name} is told {command}");

    private Scheduler.Worker Worker(string name, int slots, params PlatformProperty[] properties) =>
        _scheduler.Connect(new WorkerDescription(name, slots, properties));

    private Scheduler.Operation Submit(string action, int priority = 0, bool mergeable = true, bool follow = true, params PlatformProperty[] properties)
    {
        Assert.True(_scheduler.TrySubmit(Request(action, priority, mergeable, properties), out var operation, out var refusal), $"{refusal}");
        if (follow)
        {
            operation.Follow();
        }

        return operation;
    }

    private SchedulerRefusal Refused(string action, params PlatformProperty[] properties)
    {
        Assert.False(_scheduler.TrySubmit(Request(action, 0, true, properties), out var operation, out var refusal));
        Assert.Null(operation);
        return refusal;
    }

    private void Pass(int seconds)
    {
        _clock.Advance(TimeSpan.FromSeconds(seconds));
        _scheduler.Tick();
    }

    private void PassAlive(int seconds, Scheduler.Worker worker, params string[] leases)
    {
        for (; seconds > 0; seconds -= 10)
        {
            worker.Renew(leases);
            Pass(Math.Min(seconds, 10));
        }
    }

    // A worker that keeps count of what it was told.
    private sealed class Fake(Scheduler scheduler, int slots, PlatformProperty[] properties)
    {
        public Scheduler.Worker Worker { get; } = scheduler.Connect(new WorkerDescription("fake", slots, properties));

        public int Slots => slots;

        public bool TakesAll => properties.Length == 2;

        public bool NeverFailed { get; private set; } = true;

        public Dictionary<string, BlobDigest> Held { get; } = [];

        public void Read()
        {
            while (Worker.Commands.TryRead(out var command))
            {
                switch (command)
                {
                    case WorkerCommand.Run run:
                        Held.Add(run.Lease, run.Action);
                        break;
                    case WorkerCommand.Stop stop:
                        if (Held.ContainsKey(stop.Lease))
                        {
                            // Perhaps because it was lost here, and then another worker comes first.
                            NeverFailed = false;
                            Finish(stop.Lease, new Outcome(null, new Status(StatusCode.Cancelled, "stopped")));
                        }

                        break;
                    default:
                        Assert.Fail($"nobody knows {command}");
                        break;
                }
            }
        }

        public void Finish(string lease, Outcome outcome)
        {
            NeverFailed &= outcome.Status.StatusCode != StatusCode.Unavailable;
            Assert.True(Held.Remove(lease));
            Worker.Finish(lease, outcome);
        }
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => _now;

        public override long GetTimestamp() => _now.Ticks;

        public void Advance(TimeSpan by) => _now += by;
    }
}

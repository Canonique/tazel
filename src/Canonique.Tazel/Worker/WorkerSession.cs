// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Canonique.Tazel.Reapi;
using Canonique.Tazel.Reapi.Ferme;
using Grpc.Core;
using GrpcChannel = Canonique.Tazel.Reapi.GrpcChannel;
using Re = Build.Bazel.Remote.Execution.V2;
using Rpc = Google.Rpc;

namespace Canonique.Tazel.Worker;

/// <summary>What a worker tells a Ferme about itself.</summary>
/// <param name="Name">What people call it.</param>
/// <param name="Slots">How many actions it runs at once.</param>
/// <param name="Properties">What it offers; a name may come more than once.</param>
internal sealed record WorkerOffer(string Name, int Slots, IReadOnlyList<KeyValuePair<string, string>> Properties);

/// <summary>Does an action; only a stop comes out as an exception.</summary>
internal delegate Task<ActionOutcome> DoAction(Digest action, TimeSpan timeout, CancellationToken cancel);

/// <summary>
/// The worker's side of the conversation with a Ferme: it takes leases, renews them while their actions run, and says
/// what became of them. When the connection breaks, the actions are stopped, since the Ferme gives them to others, and
/// the worker connects again.
/// </summary>
internal sealed class WorkerSession(GrpcChannel channel, WorkerOffer offer, DoAction execute, Action<string> status, TimeProvider clock)
{
    private const uint Protocol = 1;
    private static readonly TimeSpan FirstPause = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan LongestPause = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan WelcomeTime = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Works until <paramref name="drain"/> is set and what runs has finished, or until <paramref name="stop"/>, which
    /// ends that too.
    /// </summary>
    /// <exception cref="GrpcException">The Ferme refuses this worker; connecting again would not change that.</exception>
    public async Task RunAsync(CancellationToken drain, CancellationToken stop)
    {
        var pause = FirstPause;
        while (!drain.IsCancellationRequested && !stop.IsCancellationRequested)
        {
            var welcomed = false;
            try
            {
                await ConverseAsync(() => welcomed = true, drain, stop).ConfigureAwait(false);
                if (drain.IsCancellationRequested)
                {
                    return;
                }

                status($"the Ferme {channel.Host} ended the connection");
            }
            catch (GrpcException error) when (!IsFinal(error.Code))
            {
                status(error.Message);
            }

            pause = welcomed ? FirstPause : pause;
            try
            {
                using var either = CancellationTokenSource.CreateLinkedTokenSource(drain, stop);
                await Task.Delay(pause, clock, either.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            pause = pause * 2 < LongestPause ? pause * 2 : LongestPause;
        }
    }

    // The worker itself is wrong here: its token, its version or what it says.
    private static bool IsFinal(GrpcStatusCode code) => code is GrpcStatusCode.Unauthenticated or GrpcStatusCode.PermissionDenied
        or GrpcStatusCode.InvalidArgument or GrpcStatusCode.FailedPrecondition or GrpcStatusCode.Unimplemented;

    private async Task ConverseAsync(Action welcomed, CancellationToken drain, CancellationToken stop)
    {
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(stop);
        using var call = new Workers.WorkersClient(channel.Invoker).Work(channel.Options(null, ending.Token));
        var leases = new Leases(execute, ending.Token);
        try
        {
            await call.RequestStream.WriteAsync(HelloOf(offer), ending.Token).ConfigureAwait(false);
            var renewal = await WelcomeAsync(call.ResponseStream, ending.Token).ConfigureAwait(false) / 3;
            welcomed();
            status($"connected to the Ferme {channel.Host} as {offer.Name}, with {offer.Slots} {(offer.Slots == 1 ? "slot" : "slots")}");

            var hearing = HearAsync(call.ResponseStream, leases, ending.Token);
            var telling = TellAsync(call.RequestStream, leases, renewal, drain, ending.Token);
            var first = await Task.WhenAny(hearing, telling).ConfigureAwait(false);
            var leftOpen = false;
            if (first == telling && telling.IsCompletedSuccessfully)
            {
                // Drained, and all was said. The Ferme ends the call once it has heard it.
                await call.RequestStream.CompleteAsync().ConfigureAwait(false);
                await hearing.WaitAsync(WelcomeTime, clock, ending.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                leftOpen = !hearing.IsCompleted;
            }

            await ending.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(hearing, telling).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (leftOpen)
            {
                // There was no more to hear, so that the call was cancelled here is nothing to report.
                return;
            }

            // How the call ended says more than a message that could not be written any more.
            await (hearing.IsFaulted ? hearing : first).ConfigureAwait(false);
        }
        catch (RpcException error) when (!stop.IsCancellationRequested)
        {
            throw GrpcChannel.Translate("Work", error);
        }
        catch (InvalidOperationException error) when (!stop.IsCancellationRequested)
        {
            // A message for a call that ended just then.
            throw new GrpcException(GrpcStatusCode.Unavailable, $"Work: {error.Message}", error);
        }
        catch (Exception error) when (error is OperationCanceledException or RpcException && stop.IsCancellationRequested)
        {
            // Asked for.
        }
        finally
        {
            await ending.CancelAsync().ConfigureAwait(false);
            await leases.EndAsync().ConfigureAwait(false);
        }
    }

    private static WorkerMessage HelloOf(WorkerOffer offer)
    {
        var hello = new Hello { Protocol = Protocol, Name = offer.Name, Slots = (uint)offer.Slots };
        hello.Properties.AddRange(offer.Properties.Select(property => new Re.Platform.Types.Property { Name = property.Key, Value = property.Value }));
        return new WorkerMessage { Hello = hello };
    }

    // The time a lease lasts without being renewed.
    private async Task<TimeSpan> WelcomeAsync(IAsyncStreamReader<FermeMessage> stream, CancellationToken cancel)
    {
        using var late = new CancellationTokenSource(WelcomeTime, clock);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancel, late.Token);
        try
        {
            if (!await stream.MoveNext(either.Token).ConfigureAwait(false) || stream.Current.Welcome is not { } welcome)
            {
                throw new GrpcException(GrpcStatusCode.Internal, $"{channel.Host} did not welcome this worker");
            }

            if (welcome.Protocol != Protocol)
            {
                throw new GrpcException(GrpcStatusCode.FailedPrecondition,
                    $"{channel.Host} speaks version {welcome.Protocol} of the workers' protocol, and this Tazel version {Protocol}");
            }

            var time = welcome.LeaseTime?.ToTimeSpan() ?? TimeSpan.Zero;
            return time > TimeSpan.Zero
                ? time
                : throw new GrpcException(GrpcStatusCode.Internal, $"{channel.Host} gives leases that last no time");
        }
        catch (Exception error) when (error is OperationCanceledException or RpcException && late.IsCancellationRequested && !cancel.IsCancellationRequested)
        {
            throw new GrpcException(GrpcStatusCode.Unavailable, $"{channel.Host} did not answer within {WelcomeTime.TotalSeconds:0} seconds");
        }
    }

    private static async Task HearAsync(IAsyncStreamReader<FermeMessage> stream, Leases leases, CancellationToken cancel)
    {
        while (await stream.MoveNext(cancel).ConfigureAwait(false))
        {
            switch (stream.Current.MessageCase)
            {
                case FermeMessage.MessageOneofCase.Lease:
                    leases.Start(stream.Current.Lease);
                    break;
                case FermeMessage.MessageOneofCase.Cancel:
                    leases.Stop(stream.Current.Cancel.Lease);
                    break;
                default:
                    // Something a later version of the protocol says; this one promised nothing about it.
                    break;
            }
        }
    }

    // The only one who writes: gRPC takes one message at a time.
    private async Task TellAsync(IClientStreamWriter<WorkerMessage> stream, Leases leases, TimeSpan renewal, CancellationToken drain, CancellationToken cancel)
    {
        using var timer = new PeriodicTimer(renewal, clock);
        var tick = timer.WaitForNextTickAsync(cancel).AsTask();
        var finished = leases.Finished.WaitToReadAsync(cancel).AsTask();
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var _ = drain.Register(() => drained.TrySetResult());
        var draining = false;
        while (!draining || leases.Any)
        {
            await Task.WhenAny(draining ? [tick, finished] : new Task[] { tick, finished, drained.Task }).ConfigureAwait(false);
            if (!draining && drained.Task.IsCompleted)
            {
                draining = true;
                await stream.WriteAsync(new WorkerMessage { Drain = new Drain() }, cancel).ConfigureAwait(false);
            }

            if (finished.IsCompleted)
            {
                await finished.ConfigureAwait(false);
                while (leases.Finished.TryRead(out var one))
                {
                    await stream.WriteAsync(new WorkerMessage { Finished = one }, cancel).ConfigureAwait(false);
                    leases.Told(one.Lease);
                }

                finished = leases.Finished.WaitToReadAsync(cancel).AsTask();
            }

            if (tick.IsCompleted)
            {
                await tick.ConfigureAwait(false);
                var running = new Running();
                running.Leases.AddRange(leases.Names);
                await stream.WriteAsync(new WorkerMessage { Running = running }, cancel).ConfigureAwait(false);
                tick = timer.WaitForNextTickAsync(cancel).AsTask();
            }
        }
    }

    /// <summary>The leases of one connection and the actions they are for.</summary>
    private sealed class Leases(DoAction execute, CancellationToken ending)
    {
        private readonly ConcurrentDictionary<string, (CancellationTokenSource Stop, TaskCompletionSource Done)> _all = new(StringComparer.Ordinal);
        private readonly Channel<Finished> _finished = Channel.CreateUnbounded<Finished>(new UnboundedChannelOptions { SingleReader = true });

        /// <summary>What there is to say.</summary>
        public ChannelReader<Finished> Finished => _finished.Reader;

        /// <summary>Those the Ferme has not been told the end of.</summary>
        public IEnumerable<string> Names => _all.Keys;

        public bool Any => !_all.IsEmpty;

        public void Start(Lease lease)
        {
            var stop = CancellationTokenSource.CreateLinkedTokenSource(ending);
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_all.TryAdd(lease.Id, (stop, done)))
            {
                stop.Dispose();
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    _finished.Writer.TryWrite(await DoAsync(lease, stop.Token).ConfigureAwait(false));
                }
                finally
                {
                    done.SetResult();
                }
            }, CancellationToken.None);
        }

        public void Stop(string lease)
        {
            if (_all.TryGetValue(lease, out var one))
            {
                one.Stop.Cancel();
            }
        }

        public void Told(string lease)
        {
            if (_all.TryRemove(lease, out var one))
            {
                one.Stop.Dispose();
            }
        }

        /// <summary>Waits until nothing runs any more; everything was told to stop before.</summary>
        public async Task EndAsync()
        {
            foreach (var (name, one) in _all)
            {
                await one.Done.Task.ConfigureAwait(false);
                Told(name);
            }
        }

        private async Task<Finished> DoAsync(Lease lease, CancellationToken cancel)
        {
            var finished = new Finished { Lease = lease.Id };
            RpcStatus status;
            Digest? missing = null;
            try
            {
                var outcome = await execute(Digest.From(lease.ActionDigest), lease.Timeout?.ToTimeSpan() ?? Timeout.InfiniteTimeSpan, cancel).ConfigureAwait(false);
                (finished.Result, status, missing) = (outcome.Result, outcome.Status, outcome.Missing);
            }
            catch (OperationCanceledException)
            {
                status = new RpcStatus(GrpcStatusCode.Cancelled, "stopped");
            }
#pragma warning disable CA1031 // One action that fails in a way nobody thought of must not take the others with it.
            catch (Exception error)
#pragma warning restore CA1031
            {
                status = new RpcStatus(GrpcStatusCode.Internal, $"the worker failed: {error.Message}");
            }

            finished.Status = new Rpc.Status { Code = (int)status.Code, Message = status.Message };
            if (missing is { } blob)
            {
                finished.Status.Details.Add(MissingBlobs.Name((blob.Hash, blob.Size)));
            }

            return finished;
        }
    }
}

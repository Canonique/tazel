// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.FermeDeCompilation.Scheduling;
using Canonique.Tazel.Reapi;
using Canonique.Tazel.Reapi.Ferme;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.Extensions.Hosting;
using Re = Build.Bazel.Remote.Execution.V2;
using Status = Grpc.Core.Status;

namespace Canonique.Tazel.FermeDeCompilation.Server;

/// <summary>Speaks with the workers: gives them leases, and takes in what their actions made.</summary>
internal sealed class WorkersService(FermeStore store, Scheduler scheduler, IHostApplicationLifetime server) : Workers.WorkersBase
{
    /// <summary>The version of the protocol.</summary>
    public const uint Protocol = 1;

    private const int MaxNameLength = 64;
    private const int MaxSlots = 1024;
    private const int MaxProperties = 256;
    private const int MaxPropertyLength = 1024;

    /// <inheritdoc/>
    public override async Task Work(
        IAsyncStreamReader<WorkerMessage> requestStream, IServerStreamWriter<FermeMessage> responseStream, ServerCallContext context)
    {
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, server.ApplicationStopping);
        try
        {
            var description = Describe(await HelloAsync(requestStream, ending.Token).ConfigureAwait(false));
            // Before the worker is known to the scheduler, so nothing else is written before it.
            await responseStream.WriteAsync(new FermeMessage
            {
                Welcome = new Welcome { Protocol = Protocol, LeaseTime = scheduler.Settings.LeaseTime.ToDuration() },
            }, ending.Token).ConfigureAwait(false);

            using var worker = scheduler.Connect(description);
            await SpeakAsync(worker, requestStream, responseStream, context, ending).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (server.ApplicationStopping.IsCancellationRequested)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "this Ferme stops"));
        }
        catch (IOException)
        {
            // The connection broke. There is nobody to tell.
        }
    }

    // Both directions, until one ends: it ends the other, and its failure, if it is one, is the call's. The call may be
    // open for days, so the token is looked at again before each message counts: a worker whose token is revoked gets no
    // lease and brings no result any more. It says something within every lease time, so it is gone by then.
    private async Task SpeakAsync(
        Scheduler.Worker worker, IAsyncStreamReader<WorkerMessage> from, IServerStreamWriter<FermeMessage> to, ServerCallContext context,
        CancellationTokenSource ending)
    {
        var telling = TellAsync(worker, to, context, ending.Token);
        var hearing = HearAsync(worker, from, context, ending.Token);
        var first = await Task.WhenAny(telling, hearing).ConfigureAwait(false);
        await ending.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(telling, hearing).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await first.ConfigureAwait(false);
    }

    private async Task<Hello> HelloAsync(IAsyncStreamReader<WorkerMessage> stream, CancellationToken cancel)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        waiting.CancelAfter(scheduler.Settings.LeaseTime);
        try
        {
            return await stream.MoveNext(waiting.Token).ConfigureAwait(false) && stream.Current.Hello is { } hello
                ? hello
                : throw Requests.Invalid("a worker says Hello first");
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            throw new RpcException(new Status(StatusCode.DeadlineExceeded, "the worker did not say Hello"));
        }
    }

    private static WorkerDescription Describe(Hello hello)
    {
        if (hello.Protocol != Protocol)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition,
                $"this Ferme speaks version {Protocol} of the workers' protocol, and the worker version {hello.Protocol}; use the same version of Tazel for both"));
        }

        if (hello.Name.Length is 0 or > MaxNameLength || !hello.Name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'))
        {
            throw Requests.Invalid($"the name of a worker is 1 to {MaxNameLength} letters, digits, '.', '_' and '-'");
        }

        if (hello.Slots is 0 or > MaxSlots)
        {
            throw Requests.Invalid($"a worker has 1 to {MaxSlots} slots");
        }

        if (hello.Properties.Count > MaxProperties || hello.Properties.Any(property => property.Name.Length == 0 || property.Name.Length + property.Value.Length > MaxPropertyLength))
        {
            throw Requests.Invalid($"a worker has at most {MaxProperties} properties, each with a name and at most {MaxPropertyLength} characters");
        }

        return new WorkerDescription(hello.Name, (int)hello.Slots, [.. hello.Properties.Select(property => new PlatformProperty(property.Name, property.Value))]);
    }

    private static async Task TellAsync(
        Scheduler.Worker worker, IServerStreamWriter<FermeMessage> stream, ServerCallContext context, CancellationToken cancel)
    {
        await foreach (var command in worker.Commands.ReadAllAsync(cancel).ConfigureAwait(false))
        {
            AccessInterceptor.CheckAgain(context);
            await stream.WriteAsync(command switch
            {
                WorkerCommand.Run run => new FermeMessage
                {
                    Lease = new Lease
                    {
                        Id = run.Lease,
                        ActionDigest = new Re.Digest { Hash = run.Action.Hash, SizeBytes = run.Action.Size },
                        Timeout = run.Timeout.ToDuration(),
                    },
                },
                WorkerCommand.Stop stop => new FermeMessage { Cancel = new Cancel { Lease = stop.Lease } },
                _ => throw new InvalidOperationException($"{command} has no message"),
            }, cancel).ConfigureAwait(false);
        }

        throw new RpcException(new Status(StatusCode.DeadlineExceeded, "the worker did not renew its leases in time"));
    }

    private async Task HearAsync(
        Scheduler.Worker worker, IAsyncStreamReader<WorkerMessage> stream, ServerCallContext context, CancellationToken cancel)
    {
        while (await stream.MoveNext(cancel).ConfigureAwait(false))
        {
            AccessInterceptor.CheckAgain(context);
            var message = stream.Current;
            switch (message.MessageCase)
            {
                case WorkerMessage.MessageOneofCase.Running:
                    worker.Renew(message.Running.Leases);
                    break;
                case WorkerMessage.MessageOneofCase.Finished:
                    await FinishAsync(worker, message.Finished, context, cancel).ConfigureAwait(false);
                    break;
                case WorkerMessage.MessageOneofCase.Drain:
                    worker.Drain();
                    break;
                default:
                    throw Requests.Invalid($"a worker does not say {message.MessageCase} here");
            }
        }
    }

    private async Task FinishAsync(Scheduler.Worker worker, Finished finished, ServerCallContext context, CancellationToken cancel)
    {
        // Of a lease that is over, nothing is looked at.
        if (worker.RequestOf(finished.Lease) is not { } request)
        {
            worker.Finish(finished.Lease, new Outcome(null, new Status(StatusCode.Cancelled, "stopped")));
            return;
        }

        var status = new Status((StatusCode)(finished.Status?.Code ?? 0), finished.Status?.Message ?? "");
        var result = finished.Result;
        if (result is null)
        {
            worker.Finish(finished.Lease, new Outcome(null, status.StatusCode == StatusCode.OK
                ? new Status(StatusCode.Internal, $"the worker {worker.Name} finished without a result")
                : status)
            {
                Details = finished.Status is { } said && MissingBlobs.AreNamedIn(said.Details) ? [.. said.Details] : [],
            });
            return;
        }

        try
        {
            result.ExecutionMetadata ??= new Re.ExecutedActionMetadata();
            result.ExecutionMetadata.Worker = worker.Name;
            var blobs = await ResultBlobs.OfAsync(store, result, cancel).ConfigureAwait(false);
            // Reading them may have taken a while.
            AccessInterceptor.CheckAgain(context);
            // Only what worked is worth finding again, as with Tazel's own cache.
            if (request.Mergeable && result.ExitCode == 0 && status.StatusCode == StatusCode.OK)
            {
                store.PutResult(request.Action, result.ToByteArray(), blobs);
            }
            else if (store.Missing(blobs) is { Count: > 0 } missing)
            {
                throw new StoreException(StoreRefusal.MissingBlobs, $"{missing[0]} is not here") { Missing = missing };
            }
        }
        catch (StoreException error) when (error.Refusal == StoreRefusal.Full)
        {
            // The result is good, and cannot be kept: the client still gets it.
        }
        catch (Exception error) when (error is StoreException or RpcException { StatusCode: not (StatusCode.Unauthenticated or StatusCode.PermissionDenied or StatusCode.Unavailable) })
        {
            // A client could not use it. Another worker may do better, unless this one says itself why there is no more.
            (result, status) = (null, status.StatusCode != StatusCode.OK ? status : new Status(StatusCode.Internal, $"the result of the worker {worker.Name} cannot be used: {(error as RpcException)?.Status.Detail ?? error.Message}"));
        }

        worker.Finish(finished.Lease, new Outcome(result, status));
    }
}

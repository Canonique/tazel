// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.FermeDeCompilation.Scheduling;
using Canonique.Tazel.Reapi;
using Google.LongRunning;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.Extensions.Hosting;
using Re = Build.Bazel.Remote.Execution.V2;
using Stage = Build.Bazel.Remote.Execution.V2.ExecutionStage.Types.Value;
using Status = Grpc.Core.Status;

namespace Canonique.Tazel.FermeDeCompilation.Server;

/// <summary>Has actions run, and tells the clients that wait how far they are.</summary>
internal sealed class ExecutionService(FermeSettings settings, FermeStore store, Scheduler scheduler, IHostApplicationLifetime server)
    : Re.Execution.ExecutionBase
{
    /// <summary>The priority that runs first.</summary>
    public const int MinPriority = -1000;

    /// <summary>The priority that runs last.</summary>
    public const int MaxPriority = 1000;

    // Both are read whole. A command line of a hundred thousand files has some 10 MiB.
    private const long MaxMessageBytes = 16L << 20;

    /// <inheritdoc/>
    public override async Task Execute(Re.ExecuteRequest request, IServerStreamWriter<Operation> responseStream, ServerCallContext context)
    {
        Requests.Check(settings, request.InstanceName, request.DigestFunction);
        var action = Requests.DigestOf(request.ActionDigest, "the action");
        var priority = request.ExecutionPolicy?.Priority ?? 0;
        if (priority is < MinPriority or > MaxPriority)
        {
            throw Requests.Invalid($"the priority {priority} is not between {MinPriority} and {MaxPriority}");
        }

        if (!request.SkipCacheLookup && store.GetResult(action) is { } cached)
        {
            // Finished before anybody could ask for it, so nobody needs its name.
            await responseStream.WriteAsync(Operations.Message(settings, Guid.NewGuid().ToString("N"), action,
                new OperationState(Stage.Completed, default, null, new Outcome(Re.ActionResult.Parser.ParseFrom(cached), Status.DefaultSuccess)), cached: true),
                context.CancellationToken).ConfigureAwait(false);
            return;
        }

        var wanted = await ReadAsync(action, priority, context.CancellationToken).ConfigureAwait(false);
        if (!scheduler.TrySubmit(wanted, out var operation, out var refusal))
        {
            throw new RpcException(refusal == SchedulerRefusal.Full
                ? new Status(StatusCode.ResourceExhausted, "too many actions wait for a worker already")
                : new Status(StatusCode.FailedPrecondition, wanted.Properties.Count == 0
                    ? "no worker is connected"
                    : $"no worker is connected that offers {string.Join(", ", wanted.Properties)}"));
        }

        await FollowAsync(operation, responseStream, context.CancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public override Task WaitExecution(Re.WaitExecutionRequest request, IServerStreamWriter<Operation> responseStream, ServerCallContext context) =>
        FollowAsync(Operations.Find(settings, scheduler, request.Name), responseStream, context.CancellationToken);

    private async Task FollowAsync(Scheduler.Operation operation, IServerStreamWriter<Operation> stream, CancellationToken cancel)
    {
        using var following = operation.Follow();
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(cancel, server.ApplicationStopping);
        try
        {
            while (true)
            {
                var (state, changed) = operation.Look();
                await stream.WriteAsync(Operations.Message(settings, operation.Name, operation.Action, state), ending.Token).ConfigureAwait(false);
                if (state.Outcome is not null)
                {
                    return;
                }

                await changed.WaitAsync(ending.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (server.ApplicationStopping.IsCancellationRequested)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "this Ferme stops"));
        }
    }

    // What the scheduler has to know of the action. Its inputs are the worker's to read, and to miss.
    private async Task<ExecutionRequest> ReadAsync(BlobDigest digest, int priority, CancellationToken cancel)
    {
        var action = await ReadAsync(digest, "the action", Re.Action.Parser, cancel).ConfigureAwait(false);
        var commandDigest = Requests.DigestOf(action.CommandDigest, "the command of the action");
        var inputs = Requests.DigestOf(action.InputRootDigest, "the input root of the action");
        var command = await ReadAsync(commandDigest, "the command", Re.Command.Parser, cancel).ConfigureAwait(false);
        if (command.Arguments.Count == 0)
        {
            throw Requests.Invalid("the command names no program");
        }

        if (store.Missing([inputs]).Count > 0)
        {
            throw NotHere("the input root", inputs);
        }

        // Since version 2.2 the platform belongs to the action; the command's is for older clients.
#pragma warning disable CS0612 // Command.Platform is deprecated for clients, not for a server that also takes version 2.0.
        var platform = action.Platform ?? command.Platform;
#pragma warning restore CS0612
        return new ExecutionRequest(digest, Mergeable: !action.DoNotCache, priority, TimeoutOf(action),
            platform is null ? [] : [.. platform.Properties.Select(property => new PlatformProperty(property.Name, property.Value)).Distinct()]);
    }

    private async Task<T> ReadAsync<T>(BlobDigest digest, string what, MessageParser<T> parser, CancellationToken cancel)
        where T : IMessage<T>
    {
        if (digest.Size > MaxMessageBytes)
        {
            throw Requests.Invalid($"{what} {digest} is larger than {MaxMessageBytes} bytes");
        }

        var bytes = await BlobReading.ReadAllAsync(store, digest, cancel).ConfigureAwait(false) ?? throw NotHere(what, digest);
        try
        {
            return parser.ParseFrom(bytes);
        }
        catch (InvalidProtocolBufferException error)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, $"{digest} is not {what}", error));
        }
    }

    private static RpcException NotHere(string what, BlobDigest digest)
    {
        var status = new Status(StatusCode.FailedPrecondition, $"{what} {digest} is not here; it has to be uploaded first");
        var details = new Google.Rpc.Status { Code = (int)status.StatusCode, Message = status.Detail, Details = { MissingBlobs.Name((digest.Hash, digest.Size)) } };
        return new RpcException(status, new Metadata { { MissingBlobs.Trailer, details.ToByteArray() } });
    }

    private TimeSpan TimeoutOf(Re.Action action)
    {
        if (action.Timeout is not { } asked || asked is { Seconds: 0, Nanos: 0 })
        {
            return scheduler.Settings.DefaultTimeout;
        }

        // Compared by its seconds first: a client can write a duration no TimeSpan holds.
        var most = scheduler.Settings.MaxTimeout;
        return asked.Seconds >= 0 && asked.Nanos is >= 0 and < 1_000_000_000 && asked.Seconds <= most.TotalSeconds && asked.ToTimeSpan() <= most
            ? asked.ToTimeSpan()
            : throw Requests.Invalid($"the timeout {asked} of the action is not between 0 and {most}");
    }
}

/// <summary>Answers for one operation by its name, and cancels it.</summary>
internal sealed class OperationsService(FermeSettings settings, Scheduler scheduler) : Google.LongRunning.Operations.OperationsBase
{
    /// <inheritdoc/>
    public override Task<Operation> GetOperation(GetOperationRequest request, ServerCallContext context)
    {
        var operation = Operations.Find(settings, scheduler, request.Name);
        return Task.FromResult(Operations.Message(settings, operation.Name, operation.Action, operation.Look().State));
    }

    /// <inheritdoc/>
    public override Task<Empty> CancelOperation(CancelOperationRequest request, ServerCallContext context)
    {
        scheduler.Cancel(Operations.Find(settings, scheduler, request.Name));
        return Task.FromResult(new Empty());
    }
}

/// <summary>Operations as the API writes them.</summary>
internal static class Operations
{
    private const string Prefix = "operations/";

    /// <summary>The operation a client names.</summary>
    /// <exception cref="RpcException">There is none, or none any more.</exception>
    public static Scheduler.Operation Find(FermeSettings settings, Scheduler scheduler, string name)
    {
        var prefix = PrefixOf(settings);
        return (name.StartsWith(prefix, StringComparison.Ordinal) ? scheduler.Find(name[prefix.Length..]) : null)
            ?? throw new RpcException(new Status(StatusCode.NotFound, "there is no such operation, or none any more"));
    }

    /// <summary>The message about an operation in <paramref name="state"/>.</summary>
    public static Operation Message(FermeSettings settings, string name, BlobDigest action, OperationState state, bool cached = false)
    {
        var metadata = new Re.ExecuteOperationMetadata
        {
            Stage = state.Stage,
            ActionDigest = new Re.Digest { Hash = action.Hash, SizeBytes = action.Size },
            DigestFunction = Re.DigestFunction.Types.Value.Sha256,
        };
        if (!cached)
        {
            metadata.PartialExecutionMetadata = new Re.ExecutedActionMetadata { Worker = state.Worker ?? "", QueuedTimestamp = state.QueuedAt.ToTimestamp() };
        }

        var message = new Operation { Name = PrefixOf(settings) + name, Metadata = Any.Pack(metadata), Done = state.Outcome is not null };
        if (state.Outcome is { } outcome)
        {
            // A failure stands in the response: the API leaves the operation's own error alone.
            message.Response = Any.Pack(new Re.ExecuteResponse
            {
                Result = outcome.Result,
                CachedResult = cached,
                Status = new Google.Rpc.Status
                {
                    Code = (int)outcome.Status.StatusCode,
                    Message = outcome.Status.Detail,
                    Details = { outcome.Missing.Count == 0 ? [] : [MissingBlobs.Name(outcome.Missing)] },
                },
            });
        }

        return message;
    }

    private static string PrefixOf(FermeSettings settings) => settings.Instance.Length == 0 ? Prefix : $"{settings.Instance}/{Prefix}";
}

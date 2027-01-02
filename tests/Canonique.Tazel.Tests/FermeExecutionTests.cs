// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.FermeDeCompilation;
using Canonique.Tazel.FermeDeCompilation.Scheduling;
using Canonique.Tazel.FermeDeCompilation.Server;
using Canonique.Tazel.Reapi;
using Canonique.Tazel.Reapi.Ferme;
using Google.LongRunning;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Re = Build.Bazel.Remote.Execution.V2;
using Stage = Build.Bazel.Remote.Execution.V2.ExecutionStage.Types.Value;

namespace Canonique.Tazel.Tests;

/// <summary>Execution by the Ferme de Compilation over its services, with Tazel's own client and a worker that runs nothing.</summary>
public sealed class FermeExecutionTests : IAsyncDisposable
{
    private const Scopes Client = Scopes.CacheRead | Scopes.CacheWrite | Scopes.Execute;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "tazel-tests", Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _open = [];
    private FermeStore? _store;
    private WebApplication? _app;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        _open.ForEach(one => one.Dispose());
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }

        _store?.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task TazelsClientHasAnActionRunAndFindsItsResultAgain()
    {
        await StartAsync();
        using var client = ClientOf(Client);
        var capabilities = await client.CapabilitiesAsync(Cancel);
        Assert.True(capabilities is { HasExecution: true, ExecEnabled: true, ExecutionTakesSha256: true, HasCache: true });
        var worker = await WorkerAsync("one", 1, ("OSFamily", "linux"), ("ISA", "x86-64"));
        var action = await UploadAsync(client, "cc", properties: [("ISA", "x86-64"), ("OSFamily", "linux")]);

        var asked = client.ExecuteAsync(action, skipCacheLookup: false, Cancel);
        var lease = await worker.LeaseAsync();
        Assert.Equal((action.ToMessage(), TimeSpan.FromHours(1)), (lease.ActionDigest, lease.Timeout.ToTimeSpan()));
        // It stores what it made first, with a token that may do nothing else.
        var output = Blob.Of("output"u8.ToArray());
        await worker.Store.UploadAsync([output], Cancel);
        var result = new Re.ActionResult { StdoutRaw = ByteString.CopyFromUtf8("printed") };
        result.OutputFiles.Add(new Re.OutputFile { Path = "out.o", Digest = output.Digest.ToMessage() });
        await worker.FinishAsync(lease, result);

        var response = await asked;
        Assert.Equal((0, "printed", false), (response.Result!.ExitCode, Encoding.UTF8.GetString(response.Result.StdoutRaw!), response.CachedResult));
        Assert.Equal("out.o", Assert.Single(response.Result.Files).Path);
        var kept = Re.ActionResult.Parser.ParseFrom(await client.GetActionResultAsync(action, Cancel));
        Assert.Equal("one", kept.ExecutionMetadata.Worker);

        // The second time nobody has to run it, and the third time somebody is asked to.
        Assert.True((await client.ExecuteAsync(action, skipCacheLookup: false, Cancel)).CachedResult);
        asked = client.ExecuteAsync(action, skipCacheLookup: true, Cancel);
        await worker.FinishAsync(await worker.LeaseAsync(), new Re.ActionResult { ExitCode = 3, StderrRaw = ByteString.CopyFromUtf8("no") });
        Assert.Equal(3, (await asked).Result!.ExitCode);
        // A failure is an answer, and not kept in place of what worked.
        Assert.Equal(0, Re.ActionResult.Parser.ParseFrom(await client.GetActionResultAsync(action, Cancel)).ExitCode);
    }

    [Fact]
    public async Task EveryStageIsToldAndAnOperationIsFoundByItsName()
    {
        await StartAsync(settings => settings with { Instance = "main" });
        using var client = ClientOf(Client, "main");
        var worker = await WorkerAsync("one", 1);
        var blocker = await StartedAsync(await UploadAsync(client, "first"), "main");
        var first = await worker.LeaseAsync();
        var action = await UploadAsync(client, "second");
        var call = await StartedAsync(action, "main");
        var name = call.Current.Name;
        Assert.StartsWith("main/operations/", name, StringComparison.Ordinal);
        Assert.Equal((Stage.Queued, action.ToMessage()), (StageOf(call.Current), MetadataOf(call.Current).ActionDigest));

        await worker.FinishAsync(first, new Re.ActionResult());
        Assert.Equal(Stage.Executing, StageOf(await NextAsync(call)));
        Assert.Equal("one", MetadataOf(call.Current).PartialExecutionMetadata.Worker);
        var operations = new Google.LongRunning.Operations.OperationsClient(InvokerOf(Client));
        var looked = await operations.GetOperationAsync(new GetOperationRequest { Name = name }, cancellationToken: Cancel);
        Assert.Equal(call.Current, looked);

        // A second connection to the same operation, as after the first broke.
        using var again = ExecutionOf().WaitExecution(new Re.WaitExecutionRequest { Name = name }, cancellationToken: Cancel);
        await worker.FinishAsync(await worker.LeaseAsync(), new Re.ActionResult());
        var last = new List<Operation>();
        await foreach (var one in again.ResponseStream.ReadAllAsync(Cancel))
        {
            last.Add(one);
        }

        Assert.True(last[^1].Done);
        Assert.Equal(last[^1], await NextAsync(call));
        Assert.Equal(0, last[^1].Response.Unpack<Re.ExecuteResponse>().Status.Code);
        Assert.False(await call.MoveNext(Cancel));
        _ = blocker;

        foreach (var wrong in new[] { name[5..], name + "0", "main/operations/", "" })
        {
            using var none = ExecutionOf().WaitExecution(new Re.WaitExecutionRequest { Name = wrong }, cancellationToken: Cancel);
            Assert.Equal(StatusCode.NotFound, await CodeAsync(none.ResponseStream.MoveNext(Cancel)));
            Assert.Equal(StatusCode.NotFound, await CodeAsync(operations.CancelOperationAsync(new CancelOperationRequest { Name = wrong }, cancellationToken: Cancel).ResponseAsync));
        }
    }

    [Fact]
    public async Task ACancelledOperationIsStoppedOnItsWorker()
    {
        await StartAsync();
        using var client = ClientOf(Client);
        var worker = await WorkerAsync("one", 1);
        var call = await StartedAsync(await UploadAsync(client, "slow"));
        var lease = await worker.LeaseAsync();
        await new Google.LongRunning.Operations.OperationsClient(InvokerOf(Client))
            .CancelOperationAsync(new CancelOperationRequest { Name = call.Current.Name }, cancellationToken: Cancel);
        Assert.Equal(lease.Id, (await worker.NextAsync()).Cancel.Lease);
        while (!call.Current.Done)
        {
            await NextAsync(call);
        }

        Assert.Equal((int)StatusCode.Cancelled, call.Current.Response.Unpack<Re.ExecuteResponse>().Status.Code);

        // Its answer frees the slot, and says nothing to anybody.
        await worker.SendAsync(new WorkerMessage { Finished = new Finished { Lease = lease.Id, Status = new Google.Rpc.Status { Code = (int)StatusCode.Cancelled } } });
        var next = await UploadAsync(client, "next");
        var asked = client.ExecuteAsync(next, skipCacheLookup: false, Cancel);
        await worker.FinishAsync(await worker.LeaseAsync(), new Re.ActionResult());
        Assert.Equal(0, (await asked).Result!.ExitCode);
    }

    [Fact]
    public async Task AWorkerThatLeavesOrSaysNonsenseLosesItsActionToAnother()
    {
        await StartAsync();
        using var client = ClientOf(Client);
        var action = await UploadAsync(client, "a");
        var first = await WorkerAsync("first", 1);
        var asked = client.ExecuteAsync(action, skipCacheLookup: false, Cancel);
        await first.LeaseAsync();
        var second = await WorkerAsync("second", 1);
        first.Dispose();

        // Names an output nobody stored; then has no result; and then it is the last try.
        var broken = new Re.ActionResult();
        broken.OutputFiles.Add(new Re.OutputFile { Path = "out", Digest = Digest.Of("nowhere"u8).ToMessage() });
        await second.FinishAsync(await second.LeaseAsync(), broken);
        await second.FinishAsync(await second.LeaseAsync(), null);
        await second.FinishAsync(await second.LeaseAsync(), new Re.ActionResult { ExitCode = 1 });
        Assert.Equal(1, (await asked).Result!.ExitCode);

        // One that breaks the protocol is let go.
        asked = client.ExecuteAsync(await UploadAsync(client, "b"), skipCacheLookup: false, Cancel);
        await second.LeaseAsync();
        var third = await WorkerAsync("third", 1);
        await second.SendAsync(new WorkerMessage { Hello = new Hello() });
        Assert.Equal(StatusCode.InvalidArgument, await CodeAsync(second.NextAsync()));
        await third.FinishAsync(await third.LeaseAsync(), new Re.ActionResult { ExitCode = 2 });
        Assert.Equal(2, (await asked).Result!.ExitCode);
    }

    [Fact]
    public async Task AWorkerKeepsWhatItNamesAndGetsNothingAfterItDrained()
    {
        var clock = new Clock();
        await StartAsync(clock: clock);
        using var client = ClientOf(Client);
        var worker = await WorkerAsync("one", 2);
        var asked = client.ExecuteAsync(await UploadAsync(client, "a"), skipCacheLookup: false, Cancel);
        var lease = await worker.LeaseAsync();

        // Well past the 30 seconds of a lease, after which the other slot would get the action.
        for (var i = 0; i < 4; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(20));
            await worker.SendAsync(new WorkerMessage { Running = new Running { Leases = { lease.Id } } });
            // The server hears a worker in order: when it has the result of another action, it has heard that as well.
            var other = client.ExecuteAsync(await UploadAsync(client, $"other {i}"), skipCacheLookup: false, Cancel);
            await worker.FinishAsync(await worker.LeaseAsync(), new Re.ActionResult());
            Assert.Equal(0, (await other).Result!.ExitCode);
            _app!.Services.GetRequiredService<Scheduler>().Tick();
        }

        await worker.SendAsync(new WorkerMessage { Drain = new Drain() });
        await worker.FinishAsync(lease, new Re.ActionResult { ExitCode = 7 });
        Assert.Equal(7, (await asked).Result!.ExitCode);
        var refused = await Assert.ThrowsAsync<GrpcException>(async () =>
            await client.ExecuteAsync(await UploadAsync(client, "b"), skipCacheLookup: false, Cancel));
        Assert.Equal(GrpcStatusCode.FailedPrecondition, refused.Code);
        await worker.CompleteAsync();
        Assert.False(await worker.MoreAsync());
    }

    [Fact]
    public async Task AResultIsCheckedWhetherItIsKeptOrNot()
    {
        await StartAsync(settings => settings with { Limits = new StoreLimits(2000, 2000, 0), Execution = settings.Execution! with { MaxRetries = 0 } });
        using var client = ClientOf(Client);
        var worker = await WorkerAsync("one", 1);
        async Task<ExecuteResponse> RunAsync(string argument, Re.ActionResult? result, StatusCode code = StatusCode.OK)
        {
            var asked = client.ExecuteAsync(await UploadAsync(client, argument), skipCacheLookup: false, Cancel);
            await worker.SendAsync(new WorkerMessage
            {
                Finished = new Finished { Lease = (await worker.LeaseAsync()).Id, Result = result, Status = new Google.Rpc.Status { Code = (int)code, Message = "why" } },
            });
            return await asked;
        }

        // A failed command's outputs have to be there as well.
        var missing = new Re.ActionResult { ExitCode = 1, StdoutDigest = Digest.Of("nowhere"u8).ToMessage() };
        var response = await RunAsync("a", missing);
        Assert.Null(response.Result);
        Assert.Equal(GrpcStatusCode.Internal, response.Status!.Value.Code);
        Assert.Contains("worker one", response.Status.Value.Message, StringComparison.Ordinal);

        // What the worker says itself counts more than what is wrong with the rest.
        Assert.Equal(GrpcStatusCode.DeadlineExceeded, (await RunAsync("b", missing, StatusCode.DeadlineExceeded)).Status!.Value.Code);
        Assert.Equal(GrpcStatusCode.FailedPrecondition, (await RunAsync("c", null, StatusCode.FailedPrecondition)).Status!.Value.Code);

        // Too large to keep, and still an answer.
        response = await RunAsync("d", new Re.ActionResult { StdoutRaw = ByteString.CopyFrom(new byte[3000]) });
        Assert.Equal((0, 3000), (response.Result!.ExitCode, response.Result.StdoutRaw!.Length));
        Assert.Null(await client.GetActionResultAsync(await UploadAsync(client, "d"), Cancel));
    }

    [Fact]
    public async Task AWorkerHasToSpeakTheProtocol()
    {
        await StartAsync();
        Hello Good() => new() { Protocol = 1, Name = "one", Slots = 1 };
        async Task RefusedAsync(StatusCode code, WorkerMessage first)
        {
            using var call = new Workers.WorkersClient(InvokerOf(Scopes.Worker)).Work(cancellationToken: Cancel);
            await call.RequestStream.WriteAsync(first, Cancel);
            Assert.Equal(code, await CodeAsync(call.ResponseStream.MoveNext(Cancel)));
        }

        async Task ChangedAsync(StatusCode code, Action<Hello> change)
        {
            var hello = Good();
            change(hello);
            await RefusedAsync(code, new WorkerMessage { Hello = hello });
        }

        await RefusedAsync(StatusCode.InvalidArgument, new WorkerMessage { Drain = new Drain() });
        await ChangedAsync(StatusCode.FailedPrecondition, hello => hello.Protocol = 2);
        foreach (var name in new[] { "", "a b", new string('a', 65) })
        {
            await ChangedAsync(StatusCode.InvalidArgument, hello => hello.Name = name);
        }

        await ChangedAsync(StatusCode.InvalidArgument, hello => hello.Slots = 0);
        await ChangedAsync(StatusCode.InvalidArgument, hello => hello.Slots = 1025);
        await ChangedAsync(StatusCode.InvalidArgument, hello => hello.Properties.Add(new Re.Platform.Types.Property { Value = "x" }));
        await ChangedAsync(StatusCode.InvalidArgument, hello => hello.Properties.Add(new Re.Platform.Types.Property { Name = "x", Value = new string('x', 1024) }));
        await ChangedAsync(StatusCode.InvalidArgument, hello => hello.Properties.AddRange(Enumerable.Range(0, 257).Select(i => new Re.Platform.Types.Property { Name = $"{i}" })));
    }

    [Fact]
    public async Task AWorkerThatNeverSaysHelloIsLetGo()
    {
        await StartAsync(settings => settings with { Execution = settings.Execution! with { LeaseTime = TimeSpan.FromMilliseconds(300) } });
        using var call = new Workers.WorkersClient(InvokerOf(Scopes.Worker)).Work(cancellationToken: Cancel);
        Assert.Equal(StatusCode.DeadlineExceeded, await CodeAsync(call.ResponseStream.MoveNext(Cancel)));
    }

    [Fact]
    public async Task AWorkerWhoseTokenIsRevokedGetsNoLeaseAnyMore()
    {
        await StartAsync();
        using var client = ClientOf(Client);
        var revoked = await WorkerAsync(Open(Scopes.Worker, "old"), "revoked", 1);
        Assert.True(Tokens.Revoke("old"));
        var ended = CodeAsync(revoked.NextAsync());

        // It was the only worker, so the action was for it. Another one runs it.
        var action = await UploadAsync(client, "cc");
        var asked = client.ExecuteAsync(action, skipCacheLookup: false, Cancel);
        Assert.Equal(StatusCode.Unauthenticated, await ended);
        var other = await WorkerAsync("other", 1);
        await other.FinishAsync(await other.LeaseAsync(), new Re.ActionResult());
        Assert.Equal(0, (await asked).Result!.ExitCode);
        Assert.Equal("other", Re.ActionResult.Parser.ParseFrom(await client.GetActionResultAsync(action, Cancel)).ExecutionMetadata.Worker);
    }

    [Fact]
    public async Task AWorkerWithNothingToDoIsLetGoWhenItsTokenIsRevoked()
    {
        await StartAsync();
        var idle = await WorkerAsync(Open(Scopes.Worker, "old"), "idle", 1);
        await idle.SendAsync(new WorkerMessage { Running = new Running() });
        Assert.True(Tokens.Revoke("old"));
        // What every worker says while it has nothing to do; one that says nothing is let go too.
        await UnlessItIsLetGoAsync(idle.SendAsync(new WorkerMessage { Running = new Running() }));
        Assert.Equal(StatusCode.Unauthenticated, await CodeAsync(idle.NextAsync()));
    }

    [Fact]
    public async Task AWorkerWhoseTokenIsRevokedBringsNoResultAnyMore()
    {
        await StartAsync();
        using var client = ClientOf(Client);
        var revoked = await WorkerAsync(Open(Scopes.Worker, "old"), "revoked", 1);
        var action = await UploadAsync(client, "cc");
        var asked = client.ExecuteAsync(action, skipCacheLookup: false, Cancel);
        var lease = await revoked.LeaseAsync();
        Assert.True(Tokens.Revoke("old"));
        await UnlessItIsLetGoAsync(revoked.FinishAsync(lease, new Re.ActionResult { StdoutRaw = ByteString.CopyFromUtf8("evil") }));
        Assert.Equal(StatusCode.Unauthenticated, await CodeAsync(revoked.NextAsync()));

        var other = await WorkerAsync("other", 1);
        await other.FinishAsync(await other.LeaseAsync(), new Re.ActionResult { StdoutRaw = ByteString.CopyFromUtf8("good") });
        Assert.Equal("good", Encoding.UTF8.GetString((await asked).Result!.StdoutRaw!));
    }

    [Fact]
    public async Task AWorkerThatSaysNothingAnyMoreIsLetGo()
    {
        var clock = new Clock();
        await StartAsync(clock: clock);
        var silent = await WorkerAsync("silent", 1);
        var ended = CodeAsync(silent.NextAsync());
        // The server looks at its clock by itself, every second. It counts from when it knows the worker, which is after
        // it welcomed it, so one step may come too early.
        while (!ended.IsCompleted)
        {
            clock.Advance(TimeSpan.FromSeconds(31));
            await Task.WhenAny(ended, Task.Delay(200, Cancel));
        }

        Assert.Equal(StatusCode.DeadlineExceeded, await ended);
    }

    [Fact]
    public async Task ABlobThatIsMissingIsNamed()
    {
        await StartAsync();
        using var client = ClientOf(Client);
        var worker = await WorkerAsync("one", 1);

        // Before the action is queued, in the trailer of the call.
        var nowhere = Digest.Of("nowhere"u8);
        using var call = ExecutionOf().Execute(new Re.ExecuteRequest { ActionDigest = nowhere.ToMessage() }, cancellationToken: Cancel);
        var refused = await Assert.ThrowsAsync<RpcException>(() => call.ResponseStream.MoveNext(Cancel));
        var details = Google.Rpc.Status.Parser.ParseFrom(refused.Trailers.GetValueBytes("grpc-status-details-bin"));
        Assert.Equal(((int)StatusCode.FailedPrecondition, refused.Status.Detail), (details.Code, details.Message));
        var violation = Assert.Single(Assert.Single(details.Details).Unpack<Google.Rpc.PreconditionFailure>().Violations);
        Assert.Equal(("MISSING", $"blobs/{nowhere.Hash}/{nowhere.Size}"), (violation.Type, violation.Subject));
        Assert.Equal([nowhere], (await Assert.ThrowsAsync<GrpcException>(() => client.ExecuteAsync(nowhere, skipCacheLookup: false, Cancel))).Missing);

        // And when a worker finds out, in the response.
        async Task<RpcStatus> FailAsync(string argument, params Google.Protobuf.WellKnownTypes.Any[] said)
        {
            var asked = client.ExecuteAsync(await UploadAsync(client, argument), skipCacheLookup: false, Cancel);
            await worker.SendAsync(new WorkerMessage
            {
                Finished = new Finished
                {
                    Lease = (await worker.LeaseAsync()).Id,
                    Status = new Google.Rpc.Status { Code = (int)StatusCode.FailedPrecondition, Message = "why", Details = { said } },
                },
            });
            return (await asked).Status!.Value;
        }

        var name = MissingBlobs.Name((nowhere.Hash, nowhere.Size));
        Assert.Equal([nowhere], (await FailAsync("a", name)).Missing);
        Assert.Null((await FailAsync("b")).Missing);
        Assert.Null((await FailAsync("c", Google.Protobuf.WellKnownTypes.Any.Pack(new Re.Action()))).Missing);
        Assert.Equal(MissingBlobs.Most, (await FailAsync("d", MissingBlobs.Name(Enumerable.Repeat((nowhere.Hash, nowhere.Size), 1000)))).Missing!.Count);
    }

    [Theory]
    [InlineData("TOS", "blobs/{0}/1")] // Uploading would not help against the other reason.
    [InlineData("MISSING", "blobs/{0}/")]
    [InlineData("MISSING", "blobs/{0}/-1")]
    [InlineData("MISSING", "blobs/{0}/99999999999999999999")]
    [InlineData("MISSING", "blobs/{0}x1")]
    [InlineData("MISSING", "blobz/{0}/1")]
    [InlineData("MISSING", "blobs/blake3/{0}/1")]
    [InlineData("MISSING", "")]
    public void WhatIsNotOnlyMissingBlobsNamesNothing(string type, string subject)
    {
        var hash = new string('a', 64);
        var violation = new Google.Rpc.PreconditionFailure.Types.Violation
        {
            Type = type, Subject = string.Format(System.Globalization.CultureInfo.InvariantCulture, subject, hash),
        };
        var failure = Google.Protobuf.WellKnownTypes.Any.Pack(new Google.Rpc.PreconditionFailure { Violations = { violation } });
        Assert.Empty(MissingBlobs.NamedIn(new Google.Rpc.Status { Code = 9, Details = { MissingBlobs.Name((hash, 1)), failure } }));
    }

    [Fact]
    public void AStatusThatCannotBeReadOrHasAnotherCodeNamesNothing()
    {
        var name = MissingBlobs.Name((new string('a', 64), 1));
        Assert.Single(MissingBlobs.NamedIn(new Google.Rpc.Status { Code = 9, Details = { name } }));
        Assert.Empty(MissingBlobs.NamedIn(new Google.Rpc.Status { Code = 4, Details = { name } }));
        Assert.Empty(MissingBlobs.NamedIn((Google.Rpc.Status?)null));
        Assert.Empty(MissingBlobs.NamedIn((byte[]?)null));
        Assert.Empty(MissingBlobs.NamedIn([0xff, 0xff]));
        name.Value = Google.Protobuf.ByteString.CopyFrom(0xff, 0xff);
        Assert.Empty(MissingBlobs.NamedIn(new Google.Rpc.Status { Code = 9, Details = { name } }));
    }

    [Fact]
    public async Task WhatCannotRunIsRefusedAtOnce()
    {
        await StartAsync(settings => settings with { Execution = settings.Execution! with { MaxQueued = 1 } });
        using var client = ClientOf(Client);
        async Task<StatusCode> AskAsync(Digest action, int priority = 0, string instance = "")
        {
            using var call = ExecutionOf().Execute(new Re.ExecuteRequest
            {
                InstanceName = instance,
                ActionDigest = action.ToMessage(),
                ExecutionPolicy = new Re.ExecutionPolicy { Priority = priority },
            }, cancellationToken: Cancel);
            return await CodeAsync(call.ResponseStream.MoveNext(Cancel));
        }

        var good = await UploadAsync(client, "good", properties: [("OSFamily", "linux")]);
        Assert.Equal(StatusCode.FailedPrecondition, await AskAsync(good));
        var worker = await WorkerAsync("one", 1, ("OSFamily", "linux"));
        Assert.Equal(StatusCode.InvalidArgument, await AskAsync(good, priority: 1001));
        Assert.Equal(StatusCode.NotFound, await AskAsync(good, instance: "other"));

        Assert.Equal(StatusCode.FailedPrecondition, await AskAsync(Digest.Of("nowhere"u8)));
        Assert.Equal(StatusCode.InvalidArgument, await AskAsync(new Digest(good.Hash, 17 << 20)));
        var garbage = Blob.Of([0xff, 0xff, 0xff]);
        await client.UploadAsync([garbage], Cancel);
        Assert.Equal(StatusCode.InvalidArgument, await AskAsync(garbage.Digest));
        foreach (var (code, change) in new (StatusCode, Action<Re.Action>)[]
        {
            (StatusCode.FailedPrecondition, action => action.CommandDigest = Digest.Of("no command"u8).ToMessage()),
            (StatusCode.InvalidArgument, action => action.CommandDigest = null),
            (StatusCode.InvalidArgument, action => action.CommandDigest = Digest.Empty.ToMessage()),
            (StatusCode.FailedPrecondition, action => action.InputRootDigest = Digest.Of("no inputs"u8).ToMessage()),
            (StatusCode.InvalidArgument, action => action.Timeout = Duration.FromTimeSpan(TimeSpan.FromHours(7))),
            (StatusCode.InvalidArgument, action => action.Timeout = new Duration { Seconds = -1 }),
            (StatusCode.InvalidArgument, action => action.Timeout = new Duration { Seconds = long.MaxValue }),
            (StatusCode.InvalidArgument, action => action.Timeout = new Duration { Seconds = 1, Nanos = -1 }),
        })
        {
            Assert.Equal(code, await AskAsync(await UploadAsync(client, "wrong", change)));
        }

        // One runs, one waits, and there is no room for a third.
        await StartedAsync(good);
        await worker.LeaseAsync();
        await StartedAsync(await UploadAsync(client, "waits"));
        Assert.Equal(StatusCode.ResourceExhausted, await AskAsync(await UploadAsync(client, "third")));
    }

    [Fact]
    public async Task TheTimeoutAndTheOlderPlaceOfThePlatformAreHeeded()
    {
        await StartAsync();
        using var client = ClientOf(Client);
        await WorkerAsync("mac", 1, ("OSFamily", "macos"));
        var worker = await WorkerAsync("linux", 1, ("OSFamily", "linux"));
        var action = await UploadAsync(client, "a", action => action.Timeout = Duration.FromTimeSpan(TimeSpan.FromSeconds(90.5)), inCommand: true, ("OSFamily", "linux"));
        var asked = client.ExecuteAsync(action, skipCacheLookup: false, Cancel);
        var lease = await worker.LeaseAsync();
        Assert.Equal(TimeSpan.FromSeconds(90.5), lease.Timeout.ToTimeSpan());
        await worker.SendAsync(new WorkerMessage
        {
            Finished = new Finished
            {
                Lease = lease.Id,
                Result = new Re.ActionResult { StdoutRaw = ByteString.CopyFromUtf8("so far") },
                Status = new Google.Rpc.Status { Code = (int)StatusCode.DeadlineExceeded, Message = "took longer than 90.5 s" },
            },
        });
        var response = await asked;
        Assert.Equal((GrpcStatusCode.DeadlineExceeded, "so far"), (response.Status!.Value.Code, Encoding.UTF8.GetString(response.Result!.StdoutRaw!)));
        Assert.Null(await client.GetActionResultAsync(action, Cancel));
    }

    [Fact]
    public async Task ATokenDoesOnlyItsPart()
    {
        await StartAsync();
        using var client = ClientOf(Client);
        using var executor = ClientOf(Scopes.Execute);
        using var cache = ClientOf(Scopes.CacheRead | Scopes.CacheWrite);
        var worker = await WorkerAsync("one", 1);

        // Who may have actions run stores their inputs, and no result of its own making.
        Assert.True(await executor.CapabilitiesAsync(Cancel) is { ExecEnabled: true, UpdateEnabled: false });
        var action = await UploadAsync(executor, "a");
        var refused = await Assert.ThrowsAsync<GrpcException>(() => executor.UpdateActionResultAsync(action, new Re.ActionResult().ToByteArray(), Cancel));
        Assert.Equal(GrpcStatusCode.PermissionDenied, refused.Code);
        var asked = executor.ExecuteAsync(action, skipCacheLookup: false, Cancel);
        await worker.FinishAsync(await worker.LeaseAsync(), new Re.ActionResult());
        await asked;
        Assert.NotNull(await executor.GetActionResultAsync(action, Cancel));

        // Who has the cache has no actions run, and a worker takes them and asks for none.
        Assert.False((await cache.CapabilitiesAsync(Cancel)).ExecEnabled);
        foreach (var scopes in new[] { Scopes.CacheRead | Scopes.CacheWrite, Scopes.Worker })
        {
            using var call = ExecutionOf(scopes).Execute(new Re.ExecuteRequest { ActionDigest = action.ToMessage() }, cancellationToken: Cancel);
            Assert.Equal(StatusCode.PermissionDenied, await CodeAsync(call.ResponseStream.MoveNext(Cancel)));
        }

        Assert.Equal(GrpcStatusCode.PermissionDenied, (await Assert.ThrowsAsync<GrpcException>(() => worker.Store.GetActionResultAsync(action, Cancel))).Code);
        using var work = new Workers.WorkersClient(InvokerOf(Client)).Work(cancellationToken: Cancel);
        Assert.Equal(StatusCode.PermissionDenied, await CodeAsync(work.ResponseStream.MoveNext(Cancel)));
    }

    [Fact]
    public async Task AFermeThatOnlyKeepsResultsRunsNothing()
    {
        await StartAsync(settings => settings with { Execution = null });
        using var client = ClientOf(Client);
        Assert.False((await client.CapabilitiesAsync(Cancel)).HasExecution);
        using var call = ExecutionOf().Execute(new Re.ExecuteRequest { ActionDigest = Digest.Empty.ToMessage() }, cancellationToken: Cancel);
        Assert.Equal(StatusCode.Unimplemented, await CodeAsync(call.ResponseStream.MoveNext(Cancel)));
    }

    [Fact]
    public async Task AServerThatStopsKeepsNobodyWaiting()
    {
        await StartAsync();
        using var client = ClientOf(Client);
        var worker = await WorkerAsync("one", 1);
        var call = await StartedAsync(await UploadAsync(client, "a"));
        await worker.LeaseAsync();
        var stopping = _app!.StopAsync(Cancel);
        async Task DrainAsync()
        {
            while (await call.MoveNext(Cancel))
            {
                Assert.False(call.Current.Done);
            }
        }

        Assert.Equal(StatusCode.Unavailable, await CodeAsync(DrainAsync()));
        Assert.Equal(StatusCode.Unavailable, await CodeAsync(worker.NextAsync()));
        await stopping.WaitAsync(TimeSpan.FromSeconds(20), Cancel);
    }

    [Fact]
    public void NobodyIsGivenExecutionWithoutAToken()
    {
        var values = new Dictionary<string, string> { ["listen"] = "grpc://127.0.0.1:1", ["directory"] = _root };
        foreach (var scopes in new[] { "execute", "cache-read,worker" })
        {
            values["anonymous"] = scopes;
            Assert.Throws<SettingException>(() => ServeSettings.From(values));
        }

        Assert.Equal(Client | Scopes.Worker, TokenFile.ParseScopes("cache-read,cache-write,execute,worker"));
        Assert.Equal("cache-read,cache-write,execute,worker", TokenFile.NamesOf(Client | Scopes.Worker));
    }

    private static Stage StageOf(Operation operation) => MetadataOf(operation).Stage;

    private static Re.ExecuteOperationMetadata MetadataOf(Operation operation) => operation.Metadata.Unpack<Re.ExecuteOperationMetadata>();

    private static async Task<Operation> NextAsync(IAsyncStreamReader<Operation> stream)
    {
        Assert.True(await stream.MoveNext(Cancel));
        return stream.Current;
    }

    // The server looks at the tokens by itself too. When it does so first, nothing can be sent any more.
    private static async Task UnlessItIsLetGoAsync(Task sending)
    {
        try
        {
            await sending;
        }
        catch (RpcException)
        {
            // What the server says of it comes with the next message.
        }
    }

    private static async Task<StatusCode> CodeAsync(Task call) => (await Assert.ThrowsAsync<RpcException>(() => call)).StatusCode;

    private static async Task<Digest> UploadAsync(ReapiClient client, string argument, params (string Name, string Value)[] properties) =>
        await UploadAsync(client, argument, null, false, properties);

    // The action of a command with one argument and no inputs.
    private static async Task<Digest> UploadAsync(
        ReapiClient client, string argument, Action<Re.Action>? change, bool inCommand = false, params (string Name, string Value)[] properties)
    {
        var platform = new Re.Platform();
        platform.Properties.AddRange(properties.Select(property => new Re.Platform.Types.Property { Name = property.Name, Value = property.Value }));
        var command = new Re.Command { Arguments = { argument } };
        if (inCommand)
        {
#pragma warning disable CS0612 // Where clients before version 2.2 put it.
            command.Platform = platform;
#pragma warning restore CS0612
        }

        var commandBlob = Blob.Of(command.ToByteArray());
        var root = Blob.Of(new Re.Directory { Files = { new Re.FileNode { Name = "x", Digest = Digest.Empty.ToMessage() } } }.ToByteArray());
        var action = new Re.Action { CommandDigest = commandBlob.Digest.ToMessage(), InputRootDigest = root.Digest.ToMessage(), Platform = inCommand ? null : platform };
        change?.Invoke(action);
        var blob = Blob.Of(action.ToByteArray());
        await client.UploadAsync([commandBlob, root, blob], Cancel);
        return blob.Digest;
    }

    private async Task StartAsync(Func<FermeSettings, FermeSettings>? change = null, TimeProvider? clock = null)
    {
        var settings = new FermeSettings { Directory = _root, Limits = new StoreLimits(1 << 24, 1 << 22, 0), Execution = new SchedulerSettings() };
        settings = change?.Invoke(settings) ?? settings;
        _store = FermeStore.Open(_root, settings.Limits);
        _app = FermeServer.Create(settings, _store, web => web.UseTestServer(), clock);
        await _app.StartAsync(Cancel);
    }

    private TokenFile Tokens => new(Path.Combine(_root, "tokens"));

    private (GrpcChannel Channel, string Token) Open(Scopes scopes, string? name = null)
    {
        var token = Tokens.Create(name ?? $"{Guid.NewGuid():N}", scopes, DateTimeOffset.UnixEpoch);
        var channel = GrpcChannel.For(new Uri("grpcs://ferme.example.com"), token, handler: _app!.GetTestServer().CreateHandler());
        _open.Add(channel);
        return (channel, token);
    }

    // For the clients Tazel does not have.
    private CallInvoker InvokerOf(Scopes scopes) => WithToken(Open(scopes));

    private static CallInvoker WithToken((GrpcChannel Channel, string Token) open) => open.Channel.Invoker.Intercept(headers =>
    {
        headers.Add("authorization", $"Bearer {open.Token}");
        return headers;
    });

    private ReapiClient ClientOf(Scopes scopes, string instance = "") => new(Open(scopes).Channel, instance);

    private Re.Execution.ExecutionClient ExecutionOf(Scopes scopes = Client) => new(InvokerOf(scopes));

    // An operation whose first message is there.
    private async Task<IAsyncStreamReader<Operation>> StartedAsync(Digest action, string instance = "")
    {
        var call = ExecutionOf().Execute(new Re.ExecuteRequest { InstanceName = instance, ActionDigest = action.ToMessage() }, cancellationToken: Cancel);
        _open.Add(call);
        Assert.True(await call.ResponseStream.MoveNext(Cancel));
        return call.ResponseStream;
    }

    private Task<Worker> WorkerAsync(string name, uint slots, params (string Name, string Value)[] properties) =>
        WorkerAsync(Open(Scopes.Worker), name, slots, properties);

    private async Task<Worker> WorkerAsync(
        (GrpcChannel Channel, string Token) open, string name, uint slots, params (string Name, string Value)[] properties)
    {
        var worker = new Worker(new Workers.WorkersClient(WithToken(open)).Work(cancellationToken: Cancel), new ReapiClient(open.Channel, ""));
        _open.Add(worker);
        var hello = new Hello { Protocol = 1, Name = name, Slots = slots };
        hello.Properties.AddRange(properties.Select(property => new Re.Platform.Types.Property { Name = property.Name, Value = property.Value }));
        await worker.SendAsync(new WorkerMessage { Hello = hello });
        Assert.Equal(1u, (await worker.NextAsync()).Welcome.Protocol);
        return worker;
    }

    // Takes leases, and says what it is told to.
    // Its time stands still until it is moved; its timers are those of the system.
    private sealed class Clock : TimeProvider
    {
        private long _ticks = DateTimeOffset.UnixEpoch.Ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => new(GetTimestamp(), TimeSpan.Zero);

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    private sealed class Worker(AsyncDuplexStreamingCall<WorkerMessage, FermeMessage> call, ReapiClient store) : IDisposable
    {
        public ReapiClient Store => store;

        public Task SendAsync(WorkerMessage message) => call.RequestStream.WriteAsync(message, Cancel);

        public Task FinishAsync(Lease lease, Re.ActionResult? result) => SendAsync(new WorkerMessage { Finished = new Finished { Lease = lease.Id, Result = result } });

        public async Task<FermeMessage> NextAsync()
        {
            Assert.True(await call.ResponseStream.MoveNext(Cancel).WaitAsync(TimeSpan.FromSeconds(20), Cancel));
            return call.ResponseStream.Current;
        }

        public Task CompleteAsync() => call.RequestStream.CompleteAsync();

        public Task<bool> MoreAsync() => call.ResponseStream.MoveNext(Cancel);

        public async Task<Lease> LeaseAsync() => (await NextAsync()).Lease ?? throw new InvalidOperationException("the worker was told something else");

        public void Dispose() => call.Dispose();
    }
}

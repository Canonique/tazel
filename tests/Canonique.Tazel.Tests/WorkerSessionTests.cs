// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Canonique.Tazel.Reapi;
using Canonique.Tazel.Reapi.Ferme;
using Canonique.Tazel.Worker;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using GrpcChannel = Canonique.Tazel.Reapi.GrpcChannel;
using Re = Build.Bazel.Remote.Execution.V2;

namespace Canonique.Tazel.Tests;

/// <summary>How a worker meets a server that says what each test tells it to, on a clock that rings only when told.</summary>
public sealed class WorkerSessionTests : IAsyncLifetime
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan WelcomeTime = TimeSpan.FromSeconds(30);
    // Long, so that the renewal, a third of it, is like no other wait of the worker.
    private static readonly TimeSpan LeaseTime = TimeSpan.FromSeconds(300);
    private static readonly TimeSpan Renewal = LeaseTime / 3;

    private readonly ScriptedFerme _ferme = new();
    private readonly ManualClock _clock = new();
    private readonly Channel<string> _said = Channel.CreateUnbounded<string>();
    private readonly CancellationTokenSource _stop = new();
    private WebApplication? _app;
    private GrpcChannel? _channel;
    private CancellationToken _drain;
    private Task? _worker;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddGrpc();
        builder.Services.AddSingleton(_ferme);
        _app = builder.Build();
        _app.MapGrpcService<ScriptedFerme>();
        await _app.StartAsync(Cancel);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        if (_worker is not null)
        {
            await _worker.WaitAsync(Patience).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            Assert.True(_worker.IsCompleted, "the worker stops when told to");
        }

        if (_app is not null)
        {
            await _app.StopAsync(CancellationToken.None);
            await _app.DisposeAsync();
        }

        _channel?.Dispose();
        _stop.Dispose();
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private Task Start(DoAction? execute = null, HttpMessageHandler? handler = null)
    {
        _channel = GrpcChannel.For(new Uri("grpcs://ferme.example.com"), "token", handler: handler ?? _app!.GetTestServer().CreateHandler());
        var session = new WorkerSession(_channel, new WorkerOffer("w1", 2, [new("OSFamily", "linux")]),
            execute ?? ((_, _, _) => throw new InvalidOperationException("no lease was expected")), said => _said.Writer.TryWrite(said), _clock);
        return _worker = session.RunAsync(_drain, _stop.Token);
    }

    private async Task<string> SaidAsync() => await _said.Reader.ReadAsync(Cancel).AsTask().WaitAsync(Patience, Cancel);

    // A call of which the server has the hello, while the worker waits for the answer.
    private async Task<Call> CallAsync()
    {
        var call = await _ferme.NextAsync();
        Assert.Equal(WorkerMessage.MessageOneofCase.Hello, (await call.HearAsync()).MessageCase);
        await _clock.NextAsync(WelcomeTime);
        return call;
    }

    private async Task<Call> WelcomedAsync()
    {
        var call = await CallAsync();
        await call.SayAsync(new FermeMessage { Welcome = new Welcome { Protocol = 1, LeaseTime = LeaseTime.ToDuration() } });
        Assert.Equal("connected to the Ferme ferme.example.com as w1, with 2 slots", await SaidAsync());
        return call;
    }

    private static FermeMessage LeaseOf(string id, TimeSpan? timeout = null) => new()
    {
        Lease = new Lease { Id = id, ActionDigest = ActionOf(id).ToMessage(), Timeout = timeout?.ToDuration() },
    };

    private static Digest ActionOf(string lease) => Digest.Of(Encoding.UTF8.GetBytes(lease));

    private static FermeMessage CancelOf(string lease) => new() { Cancel = new Canonique.Tazel.Reapi.Ferme.Cancel { Lease = lease } };

    private static ActionOutcome Done(int exit = 0) => new(new Re.ActionResult { ExitCode = exit }, new RpcStatus(GrpcStatusCode.Ok, ""));

    private static async Task<Finished> FinishedAsync(Call call)
    {
        var message = await call.HearAsync();
        Assert.Equal(WorkerMessage.MessageOneofCase.Finished, message.MessageCase);
        return message.Finished;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AServerThatDoesNotWelcomeTheWorkerIsCalledAgain(bool saysSomethingElse)
    {
        _ = Start();
        var call = await _ferme.NextAsync();
        var hello = (await call.HearAsync()).Hello;
        Assert.Equal((1u, "w1", 2u), (hello.Protocol, hello.Name, hello.Slots));
        Assert.Equal(("OSFamily", "linux"), (Assert.Single(hello.Properties).Name, hello.Properties[0].Value));
        await _clock.NextAsync(WelcomeTime);
        if (saysSomethingElse)
        {
            await call.SayAsync(CancelOf("1"));
        }
        else
        {
            call.End();
        }

        Assert.Equal("ferme.example.com did not welcome this worker", await SaidAsync());
        (await _clock.NextAsync(TimeSpan.FromSeconds(1))).Ring();
        await CallAsync();
    }

    [Fact]
    public async Task AMessageThatCannotBeWrittenIsAnotherTryAndNotTheEnd()
    {
        // What gRPC throws when a message is written to a call that ended just then.
        _ = Start(handler: new TakesNoMessage());
        Assert.Equal("Work: the call is complete", await SaidAsync());
        (await _clock.NextAsync(TimeSpan.FromSeconds(1))).Ring();
        Assert.Equal("Work: the call is complete", await SaidAsync());
    }

    [Fact]
    public async Task AServerOfAnotherVersionEndsTheWorker()
    {
        var worker = Start();
        var call = await CallAsync();
        await call.SayAsync(new FermeMessage { Welcome = new Welcome { Protocol = 2, LeaseTime = LeaseTime.ToDuration() } });
        var error = await Assert.ThrowsAsync<GrpcException>(() => worker.WaitAsync(Patience, Cancel));
        Assert.Equal(GrpcStatusCode.FailedPrecondition, error.Code);
        Assert.Equal("ferme.example.com speaks version 2 of the workers' protocol, and this Tazel version 1", error.Message);
    }

    [Theory]
    [InlineData(StatusCode.Unauthenticated)]
    [InlineData(StatusCode.PermissionDenied)]
    [InlineData(StatusCode.InvalidArgument)]
    [InlineData(StatusCode.FailedPrecondition)]
    [InlineData(StatusCode.Unimplemented)]
    public async Task ARefusalThatWouldComeAgainEndsTheWorker(StatusCode code)
    {
        var worker = Start();
        (await CallAsync()).End(code, "not you");
        var error = await Assert.ThrowsAsync<GrpcException>(() => worker.WaitAsync(Patience, Cancel));
        Assert.Equal((int)code, (int)error.Code);
        Assert.Contains("not you", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LeasesThatLastNoTimeAreNotTaken(bool zero)
    {
        _ = Start();
        var call = await CallAsync();
        await call.SayAsync(new FermeMessage { Welcome = new Welcome { Protocol = 1, LeaseTime = zero ? new Duration() : null } });
        Assert.Equal("ferme.example.com gives leases that last no time", await SaidAsync());
        (await _clock.NextAsync(TimeSpan.FromSeconds(1))).Ring();
        await CallAsync();
    }

    [Fact]
    public async Task AServerThatNeverAnswersIsGivenHalfAMinute()
    {
        _ = Start();
        var call = await _ferme.NextAsync();
        await call.HearAsync();
        var patience = await _clock.NextAsync(WelcomeTime);
        patience.Ring();
        Assert.Equal("ferme.example.com did not answer within 30 seconds", await SaidAsync());
        (await _clock.NextAsync(TimeSpan.FromSeconds(1))).Ring();
        await CallAsync();
    }

    [Fact]
    public async Task ThePauseGrowsToHalfAMinuteAndIsShortAgainAfterAWelcome()
    {
        _ = Start();
        foreach (var seconds in new[] { 1, 2, 4, 8, 16, 30, 30 })
        {
            (await CallAsync()).End(StatusCode.Unavailable, "busy");
            Assert.Equal("Work: Unavailable: busy", await SaidAsync());
            (await _clock.NextAsync(TimeSpan.FromSeconds(seconds))).Ring();
        }

        var call = await WelcomedAsync();
        await _clock.NextAsync(Renewal);
        call.End();
        Assert.Equal("the Ferme ferme.example.com ended the connection", await SaidAsync());
        await _clock.NextAsync(TimeSpan.FromSeconds(1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWorkerThatIsToEndDoesNotCall(bool drained)
    {
        if (!drained)
        {
            await _stop.CancelAsync();
        }

        _drain = new CancellationToken(drained);
        await Start().WaitAsync(Patience, Cancel);
        Assert.False(_ferme.WasCalled);
    }

    [Fact]
    public async Task ADrainedWorkerDoesNotWaitForEverForTheServerToEndTheCall()
    {
        using var drain = new CancellationTokenSource();
        _drain = drain.Token;
        var worker = Start();
        var call = await WelcomedAsync();
        await _clock.NextAsync(Renewal);
        await drain.CancelAsync();
        Assert.Equal(WorkerMessage.MessageOneofCase.Drain, (await call.HearAsync()).MessageCase);
        // The worker has said all it had to, and the server does not hang up.
        await call.SilenceAsync();
        (await _clock.NextAsync(WelcomeTime)).Ring();
        await worker.WaitAsync(Patience, Cancel);
        Assert.False(_said.Reader.TryRead(out var said), said);
    }

    [Fact]
    public async Task TheFermeIsToldWhichBlobIsMissing()
    {
        var missing = Digest.Of("gone"u8);
        _ = Start((_, _, _) => Task.FromResult(
            new ActionOutcome(null, new RpcStatus(GrpcStatusCode.FailedPrecondition, "gone")) { Missing = missing }));
        var call = await WelcomedAsync();
        await call.SayAsync(LeaseOf("a"));
        var status = (await FinishedAsync(call)).Status;
        Assert.Equal((int)GrpcStatusCode.FailedPrecondition, status.Code);
        Assert.Equal(MissingBlobs.Name((missing.Hash, missing.Size)), Assert.Single(status.Details));
    }

    [Fact]
    public async Task AnActionThatFailsInAWayNobodyThoughtOfDoesNotEndTheSession()
    {
        var timeouts = new ConcurrentQueue<TimeSpan>();
        _ = Start((action, timeout, _) =>
        {
            timeouts.Enqueue(timeout);
            return action == ActionOf("bad") ? throw new InvalidOperationException("boom") : Task.FromResult(Done(exit: 7));
        });
        var call = await WelcomedAsync();

        await call.SayAsync(LeaseOf("bad"));
        var failed = await FinishedAsync(call);
        Assert.Equal(("bad", (int)GrpcStatusCode.Internal, "the worker failed: boom"), (failed.Lease, failed.Status.Code, failed.Status.Message));
        Assert.Null(failed.Result);

        await call.SayAsync(LeaseOf("good", TimeSpan.FromSeconds(5)));
        var finished = await FinishedAsync(call);
        Assert.Equal(("good", (int)GrpcStatusCode.Ok, 7), (finished.Lease, finished.Status.Code, finished.Result.ExitCode));
        Assert.Empty(finished.Status.Details);
        // A lease that says nothing about time has no limit.
        Assert.Equal([Timeout.InfiniteTimeSpan, TimeSpan.FromSeconds(5)], timeouts);
    }

    [Fact]
    public async Task ALeaseSentTwiceRunsOnce()
    {
        var started = Channel.CreateUnbounded<Digest>();
        var release = new TaskCompletionSource();
        var runs = 0;
        _ = Start(async (action, _, cancel) =>
        {
            Interlocked.Increment(ref runs);
            started.Writer.TryWrite(action);
            await release.Task.WaitAsync(cancel);
            return Done();
        });
        var call = await WelcomedAsync();
        var renewal = await _clock.NextAsync(Renewal);

        await call.SayAsync(LeaseOf("a"));
        await call.SayAsync(LeaseOf("a"));
        await call.SayAsync(LeaseOf("b"));
        // What comes after the second one is running, so that one has been heard.
        var running = new[]
        {
            await started.Reader.ReadAsync(Cancel).AsTask().WaitAsync(Patience, Cancel),
            await started.Reader.ReadAsync(Cancel).AsTask().WaitAsync(Patience, Cancel),
        };
        Assert.Equivalent(new[] { ActionOf("a"), ActionOf("b") }, running, strict: true);

        renewal.Ring();
        Assert.Equal(["a", "b"], (await call.HearAsync()).Running.Leases.Order(StringComparer.Ordinal));
        release.SetResult();
        var finished = new[] { (await FinishedAsync(call)).Lease, (await FinishedAsync(call)).Lease };
        Assert.Equal(["a", "b"], finished.Order(StringComparer.Ordinal));
        Assert.Equal(2, runs);
    }

    [Fact]
    public async Task WordThatMeansNothingHereDoesNoHarm()
    {
        var release = new TaskCompletionSource();
        _ = Start(async (_, _, cancel) =>
        {
            await release.Task.WaitAsync(cancel);
            return Done();
        });
        var call = await WelcomedAsync();
        await call.SayAsync(LeaseOf("a"));
        await call.SayAsync(LeaseOf("b"));

        // Of a lease the worker does not have, of a later version of the protocol, and a welcome nobody needs.
        await call.SayAsync(CancelOf("nobody"));
        await call.SayAsync(new FermeMessage());
        await call.SayAsync(new FermeMessage { Welcome = new Welcome { Protocol = 1 } });
        await call.SayAsync(CancelOf("a"));

        var stopped = await FinishedAsync(call);
        Assert.Equal(("a", (int)GrpcStatusCode.Cancelled, "stopped"), (stopped.Lease, stopped.Status.Code, stopped.Status.Message));
        release.SetResult();
        var finished = await FinishedAsync(call);
        Assert.Equal(("b", (int)GrpcStatusCode.Ok), (finished.Lease, finished.Status.Code));
        Assert.False(_said.Reader.TryRead(out _));
    }

    /// <summary>One call of a worker, as the server has it.</summary>
    private sealed class Call(IServerStreamWriter<FermeMessage> writer)
    {
        private readonly Channel<WorkerMessage> _heard = Channel.CreateUnbounded<WorkerMessage>();

        public TaskCompletionSource<Status> Ending { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task ListenAsync(IAsyncStreamReader<WorkerMessage> reader, CancellationToken cancel)
        {
            try
            {
                while (await reader.MoveNext(cancel))
                {
                    _heard.Writer.TryWrite(reader.Current);
                }
            }
            finally
            {
                _heard.Writer.TryComplete();
            }
        }

        public async Task<WorkerMessage> HearAsync() => await _heard.Reader.ReadAsync(Cancel).AsTask().WaitAsync(Patience, Cancel);

        /// <summary>Waits until the worker says that it has no more to say.</summary>
        public async Task SilenceAsync() => Assert.False(await _heard.Reader.WaitToReadAsync(Cancel).AsTask().WaitAsync(Patience, Cancel));

        public Task SayAsync(FermeMessage message) => writer.WriteAsync(message);

        public void End(StatusCode code = StatusCode.OK, string detail = "") => Ending.SetResult(new Status(code, detail));
    }

    private sealed class ScriptedFerme : Workers.WorkersBase
    {
        private readonly Channel<Call> _calls = Channel.CreateUnbounded<Call>();
        private int _count;

        public bool WasCalled => _count > 0;

        public async Task<Call> NextAsync() => await _calls.Reader.ReadAsync(Cancel).AsTask().WaitAsync(Patience, Cancel);

        public override async Task Work(IAsyncStreamReader<WorkerMessage> requestStream, IServerStreamWriter<FermeMessage> responseStream, ServerCallContext context)
        {
            Interlocked.Increment(ref _count);
            var call = new Call(responseStream);
            _calls.Writer.TryWrite(call);
            var listening = call.ListenAsync(requestStream, context.CancellationToken);
            var status = await call.Ending.Task.WaitAsync(context.CancellationToken);
            // The test server takes a call that ends with a read still waiting for a broken one.
            context.GetHttpContext().Request.BodyReader.CancelPendingRead();
            await listening.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (status.StatusCode != StatusCode.OK)
            {
                throw new RpcException(status);
            }
        }
    }

    // A server that has answered and takes nothing: what the worker writes fails.
    private sealed class TakesNoMessage : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _ = request.Content!.CopyToAsync(new Ended(), cancellationToken);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Version = HttpVersion.Version20, RequestMessage = request, Content = new ByteArrayContent([]) };
            response.Content.Headers.ContentType = new("application/grpc");
            return Task.FromResult(response);
        }

        private sealed class Ended : MemoryStream
        {
            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
                throw new InvalidOperationException("the call is complete");

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                throw new InvalidOperationException("the call is complete");
        }
    }

    /// <summary>A clock whose timers ring when a test says so, and that tells which were set, in their order.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private readonly Channel<Alarm> _set = Channel.CreateUnbounded<Alarm>();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var alarm = new Alarm(_set.Writer, () => callback(state));
            alarm.Set(dueTime);
            return alarm;
        }

        /// <summary>The next timer the worker sets, which has to be of <paramref name="due"/>.</summary>
        public async Task<Alarm> NextAsync(TimeSpan due)
        {
            var alarm = await _set.Reader.ReadAsync(Cancel).AsTask().WaitAsync(Patience, Cancel);
            Assert.Equal(due, alarm.Due);
            return alarm;
        }
    }

    private sealed class Alarm(ChannelWriter<Alarm> set, Action ring) : ITimer
    {
        public TimeSpan Due { get; private set; }

        public void Ring() => ring();

        public void Set(TimeSpan dueTime)
        {
            Due = dueTime;
            if (dueTime != Timeout.InfiniteTimeSpan)
            {
                set.TryWrite(this);
            }
        }

        bool ITimer.Change(TimeSpan dueTime, TimeSpan period)
        {
            Set(dueTime);
            return true;
        }

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

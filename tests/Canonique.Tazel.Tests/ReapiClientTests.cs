// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.LibZstd;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Canonique.Tazel.Cache;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Output;
using Canonique.Tazel.Reapi;
using Xunit;
using Bs = Google.Bytestream;
using Lro = Google.LongRunning;
using Re = Build.Bazel.Remote.Execution.V2;

namespace Canonique.Tazel.Tests;

/// <summary>
/// The REAPI client against an in-process gRPC server: real Grpc.Net.Client calls over ASP.NET Core's test host, with
/// fake services that keep blobs and results in memory.
/// </summary>
public sealed class ReapiClientTests : IAsyncLifetime
{
    // A server that answers an upload while the client's write of the last message, or of the first, is still under way.
    private sealed class AnswersDuringAWrite(bool all, Func<long, long> committed) : HttpMessageHandler
    {
        public bool Missing { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            IMessage reply;
            if (request.RequestUri!.AbsolutePath.EndsWith("/GetCapabilities", StringComparison.Ordinal))
            {
                var cache = new Re.CacheCapabilities { MaxBatchTotalSizeBytes = 4096 };
                cache.DigestFunctions.Add(Re.DigestFunction.Types.Value.Sha256);
                cache.SupportedCompressors.Add(Re.Compressor.Types.Value.Zstd);
                reply = new Re.ServerCapabilities { CacheCapabilities = cache };
            }
            else if (request.RequestUri.AbsolutePath.EndsWith("/FindMissingBlobs", StringComparison.Ordinal))
            {
                var missing = new Re.FindMissingBlobsResponse();
                if (Missing)
                {
                    missing.MissingBlobDigests.Add(Digest.Of(new byte[10_000]).ToMessage());
                }

                reply = missing;
            }
            else
            {
                var sink = new Sink(all);
                _ = request.Content!.CopyToAsync(sink, cancellationToken);
                reply = new Bs.WriteResponse { CommittedSize = committed(await sink.Received.Task.WaitAsync(cancellationToken)) };
            }

            var body = reply.ToByteArray();
            var frame = new byte[5 + body.Length];
            BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1), body.Length);
            body.CopyTo(frame, 5);
            var response = new HttpResponseMessage { Version = HttpVersion.Version20, RequestMessage = request, Content = new ByteArrayContent(frame) };
            response.Content.Headers.ContentType = new("application/grpc");
            response.TrailingHeaders.Add("grpc-status", "0");
            return response;
        }

        // Each write of a gRPC client is one message, after five bytes of its own.
        private sealed class Sink(bool all) : MemoryStream
        {
            private long _received;

            public TaskCompletionSource<long> Received { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                var message = Bs.WriteRequest.Parser.ParseFrom(buffer.Span[5..]);
                _received += message.Data.Length;
                if (message.FinishWrite || !all)
                {
                    Received.TrySetResult(_received);
                    await Task.Delay(Timeout.Infinite, CancellationToken.None);
                }
            }
        }
    }

    private readonly FakeServer _server = new();
    private IHost? _host;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddGrpc();
        builder.Services.AddSingleton(_server);
        var app = builder.Build();
        app.MapGrpcService<FakeCapabilities>();
        app.MapGrpcService<FakeCas>();
        app.MapGrpcService<FakeActionCache>();
        app.MapGrpcService<FakeExecution>();
        app.MapGrpcService<FakeByteStream>();
        await app.StartAsync(TestContext.Current.CancellationToken);
        _host = app;
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }
    }

    private ReapiClient Client(string instance = "main", string? token = null)
    {
        var handler = _host!.GetTestServer().CreateHandler();
        return new ReapiClient(GrpcChannel.For(new Uri("grpcs://cache.example.com"), token, handler: handler), instance);
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CapabilitiesAreReadOnceAndMapped()
    {
        using var client = Client();
        var capabilities = await client.CapabilitiesAsync(Cancel);
        await client.CapabilitiesAsync(Cancel);
        Assert.Equal(1, _server.CapabilityCalls);
        Assert.True(capabilities.HasCache);
        Assert.True(capabilities.CacheTakesSha256);
        Assert.True(capabilities.UpdateEnabled);
        Assert.Equal(_server.BatchLimit, capabilities.MaxBatchTotalSize);
        Assert.True(capabilities.HasExecution);
        Assert.True(capabilities.ExecEnabled);
        Assert.True(capabilities.ExecutionTakesSha256);
        Assert.Equal("2.0", capabilities.LowApi);
        Assert.Equal("2.3", capabilities.HighApi);
        Assert.Equal("main", _server.LastInstance);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAnswerBeforeTheUploadEndsCounts(bool compression)
    {
        // As a server does that has the blob already. Kestrel then resets the stream, so this is over a real connection.
        var socket = Path.Combine(Path.GetTempPath(), $"tz-{Guid.NewGuid():N}"[..12] + ".sock");
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenUnixSocket(socket, listen => listen.Protocols = HttpProtocols.Http2));
        builder.Services.AddGrpc();
        builder.Services.AddSingleton(_server);
        await using var app = builder.Build();
        app.MapGrpcService<FakeCapabilities>();
        app.MapGrpcService<FakeCas>();
        app.MapGrpcService<FakeByteStream>();
        await app.StartAsync(Cancel);
        ReapiClient Client() => new(GrpcChannel.For(new Uri($"grpc+unix://{socket}"), null), "main") { Compression = compression };
        Task SendAsync(ReapiClient client, Blob blob) => client.UploadAsync([blob], Cancel).WaitAsync(TimeSpan.FromSeconds(20), Cancel);
        _server.Zstd = compression;
        _server.EarlyAnswer = Status.DefaultSuccess;
        var bytes = new byte[2 << 20];
        new Random(1).NextBytes(bytes);
        var blob = Blob.Of(bytes);
        _server.Blobs[blob.Digest] = bytes;
        for (var i = 0; i < 20; i++)
        {
            using var client = Client();
            await SendAsync(client, blob);
        }

        // Kestrel may close a connection over what a .NET client still sends after the reset, with every other call on it.
        // Those fail as calls do, which callers know how to take, and none waits for good.
        using (var client = Client())
        {
            var sent = await Task.WhenAll(Enumerable.Range(0, 80).Select(async _ =>
                await Record.ExceptionAsync(() => SendAsync(client, blob))));
            Assert.All(sent, error => Assert.True(error is null or GrpcException { Code: not GrpcStatusCode.Ok }, $"{error}"));
        }

        // Refused. .NET may lose the server's reason, but not that the blob is not there.
        _server.Blobs.Clear();
        _server.EarlyAnswer = new Status(StatusCode.ResourceExhausted, "no room");
        for (var i = 0; i < 10; i++)
        {
            using var client = Client();
            var error = await Assert.ThrowsAsync<GrpcException>(() => SendAsync(client, blob));
            Assert.True(error.Code is GrpcStatusCode.ResourceExhausted or GrpcStatusCode.Unavailable, $"{error}");
        }

        _server.EarlyAnswer = null;
        using (var client = Client())
        {
            await SendAsync(client, blob);
        }

        Assert.Equal(bytes, _server.Blobs[blob.Digest]);
    }

    // The write the server answers during never returns, as may happen in .NET when the server resets the stream.
    [Theory]
    // Everything came, and the server says how much that was: the compressed bytes, or those of the blob.
    [InlineData(true, true, 0, true)]
    [InlineData(false, true, 0, true)]
    // It says less, or more, than it was sent.
    [InlineData(true, true, -1, false)]
    [InlineData(true, true, 1, false)]
    [InlineData(false, true, -1, false)]
    // It kept what came first, and that is not all.
    [InlineData(true, false, 0, false)]
    [InlineData(false, false, 0, false)]
    public async Task AnAnswerDuringAWriteIsCheckedAgainstWhatWasSent(bool compression, bool all, int difference, bool stored)
    {
        using var server = new AnswersDuringAWrite(all, received => received + difference);
        using var client = new ReapiClient(GrpcChannel.For(new Uri("grpcs://cache.example.com"), null, handler: server), "") { Compression = compression };
        var bytes = new byte[1 << 20];
        new Random(1).NextBytes(bytes);
        var upload = client.UploadAsync([Blob.Of(bytes)], Cancel).WaitAsync(TimeSpan.FromSeconds(20), Cancel);
        if (stored)
        {
            await upload;
            return;
        }

        Assert.Equal(GrpcStatusCode.DataLoss, (await Assert.ThrowsAsync<GrpcException>(() => upload)).Code);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALostAnswerIsMadeUpForByAskingForTheBlob(bool there)
    {
        using var server = new AnswersDuringAWrite(all: true, _ => throw new OperationCanceledException()) { Missing = !there };
        using var client = new ReapiClient(GrpcChannel.For(new Uri("grpcs://cache.example.com"), null, handler: server), "");
        var error = await Record.ExceptionAsync(() => client.UploadAsync([Blob.Of(new byte[10_000])], Cancel).WaitAsync(TimeSpan.FromSeconds(20), Cancel));
        Assert.Equal(there ? null : GrpcStatusCode.Unavailable, (error as GrpcException)?.Code);
        Assert.Equal(there, error is null);
    }

    [Fact]
    public async Task AFaultOfTheSenderIsNotTakenForTheEndOfTheCall()
    {
        // The server answers nothing, so whoever waits for it waits until the deadline of the upload.
        using var server = new AnswersDuringAWrite(all: true, received => received);
        using var client = new ReapiClient(GrpcChannel.For(new Uri("grpcs://cache.example.com"), null, handler: server), "");
        foreach (var fault in new Exception[] { new InvalidOperationException("a fault"), new ObjectDisposedException("a stream") })
        {
            Assert.Same(fault, await Record.ExceptionAsync(() =>
                client.SendUploadAsync((_, _) => Task.FromException(fault), Cancel).WaitAsync(TimeSpan.FromSeconds(20), Cancel)));
        }
    }

    [Fact]
    public async Task SmallAndLargeBlobsRoundTrip()
    {
        using var client = Client();
        var small = Blob.Of(Encoding.UTF8.GetBytes("small blob"));
        var large = Blob.Of(Enumerable.Range(0, (int)_server.BatchLimit + 5000).Select(i => (byte)i).ToArray());
        var missing = await client.FindMissingAsync([small.Digest, large.Digest, Digest.Empty], Cancel);
        Assert.Equal(new[] { small.Digest, large.Digest }.OrderBy(digest => digest.Hash, StringComparer.Ordinal),
            missing.OrderBy(digest => digest.Hash, StringComparer.Ordinal));

        await client.UploadAsync([small, large, Blob.Of([])], Cancel);
        Assert.Equal(1, _server.ByteStreamWrites);
        Assert.Empty(await client.FindMissingAsync([small.Digest, large.Digest], Cancel));
        Assert.Equal(small.Bytes, await client.ReadAsync(small.Digest, Cancel));
        Assert.Equal(large.Bytes, await client.ReadAsync(large.Digest, Cancel));
        Assert.Equal(Array.Empty<byte>(), await client.ReadAsync(Digest.Empty, Cancel));
        Assert.Contains("main/uploads/", _server.LastWriteResource, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LargeBlobsTravelCompressedWhenTheServerOffersZstd()
    {
        _server.Zstd = true;
        using var client = Client();
        var text = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 40_000).Select(i => $"line {i % 50}\n")));
        var large = Blob.Of(text);
        Assert.True(large.Digest.Size > _server.BatchLimit);

        await client.UploadAsync([large], Cancel);
        Assert.Equal(1, _server.CompressedWrites);
        Assert.Contains("main/uploads/", _server.LastWriteResource, StringComparison.Ordinal);
        Assert.Contains("/compressed-blobs/zstd/", _server.LastWriteResource, StringComparison.Ordinal);
        Assert.Equal(text, await client.ReadAsync(large.Digest, Cancel));
        Assert.Equal(1, _server.CompressedReads);

        // From a file, as outputs are stored.
        var path = Path.Combine(Path.GetTempPath(), $"tazel-zstd-{Guid.NewGuid():N}");
        try
        {
            var other = text.Concat(Encoding.UTF8.GetBytes("and more")).ToArray();
            await File.WriteAllBytesAsync(path, other, Cancel);
            await client.UploadAsync([new Blob(Digest.Of(other), null, path)], Cancel);
            Assert.Equal(other, await client.ReadAsync(Digest.Of(other), Cancel));
        }
        finally
        {
            File.Delete(path);
        }

        Assert.Null(await client.ReadAsync(new Digest(new string('b', 64), _server.BatchLimit + 1), Cancel));
    }

    [Fact]
    public async Task CompressionCanBeTurnedOff()
    {
        _server.Zstd = true;
        var handler = _host!.GetTestServer().CreateHandler();
        using var client = new ReapiClient(GrpcChannel.For(new Uri("grpcs://cache.example.com"), null, handler: handler), "main")
        {
            Compression = false,
        };
        var large = Blob.Of(Enumerable.Range(0, (int)_server.BatchLimit + 100).Select(i => (byte)i).ToArray());
        await client.UploadAsync([large], Cancel);
        Assert.Equal(large.Bytes, await client.ReadAsync(large.Digest, Cancel));
        Assert.Equal(0, _server.CompressedWrites);
        Assert.Equal(0, _server.CompressedReads);
    }

    [Fact]
    public async Task BrokenOrTooLongCompressedDataIsDataLoss()
    {
        _server.Zstd = true;
        using var client = Client();
        var bytes = Enumerable.Repeat((byte)9, (int)_server.BatchLimit + 10).ToArray();
        var digest = Digest.Of(bytes);
        _server.Blobs[digest] = [.. bytes, 1, 2, 3];
        Assert.Equal(GrpcStatusCode.DataLoss, (await Assert.ThrowsAsync<GrpcException>(() => client.ReadAsync(digest, Cancel))).Code);

        _server.Blobs[digest] = bytes;
        _server.CorruptCompressedReads = true;
        Assert.Equal(GrpcStatusCode.DataLoss, (await Assert.ThrowsAsync<GrpcException>(() => client.ReadAsync(digest, Cancel))).Code);
    }

    [Fact]
    public async Task ACompressedBlobCannotAskForAWindowFarAboveItsSize()
    {
        _server.Zstd = true;
        using var client = Client();

        // 8 MiB, the window every zstd decoder should take (RFC 8878), is taken for a small blob too; twice that is not.
        var small = Enumerable.Repeat((byte)5, (int)_server.BatchLimit + 10).ToArray();
        var digest = Digest.Of(small);
        _server.Blobs[digest] = small;
        _server.CompressedPayload = FrameWithWindow(small, 23);
        Assert.Equal(small, await client.ReadAsync(digest, Cancel));
        _server.CompressedPayload = FrameWithWindow(small, 24);
        var error = await Assert.ThrowsAsync<GrpcException>(() => client.ReadAsync(digest, Cancel));
        Assert.Equal(GrpcStatusCode.DataLoss, error.Code);

        // A blob above 8 MiB takes a window up to its own size.
        var large = new byte[9 * 1024 * 1024];
        digest = Digest.Of(large);
        _server.Blobs[digest] = large;
        _server.CompressedPayload = FrameWithWindow(large, 24);
        Assert.Equal(large, await client.ReadAsync(digest, Cancel));
        _server.CompressedPayload = FrameWithWindow(large, 25);
        error = await Assert.ThrowsAsync<GrpcException>(() => client.ReadAsync(digest, Cancel));
        Assert.Equal(GrpcStatusCode.DataLoss, error.Code);
    }

    /// <summary>A frame as a stream of unknown length writes it: its header asks for the whole window.</summary>
    private static byte[] FrameWithWindow(byte[] bytes, int windowLog)
    {
        using var frame = new MemoryStream();
        using (var zstd = new ZstdStream(frame, new ZstdCompressionOptions { WindowLog = windowLog }, leaveOpen: true))
        {
            zstd.Write(bytes);
        }

        var result = frame.ToArray();
        Assert.Equal(1L << windowLog, Zstd.GetFrameWindowSize(result));
        return result;
    }

    [Fact]
    public async Task AMissingBlobIsNullBothWays()
    {
        using var client = Client();
        Assert.Null(await client.ReadAsync(Digest.Of("absent"u8), Cancel));
        var big = new Digest(new string('a', 64), _server.BatchLimit + 1);
        Assert.Null(await client.ReadAsync(big, Cancel));
    }

    [Fact]
    public async Task AServerThatSendsTooMuchIsDataLoss()
    {
        using var client = Client();
        var bytes = Enumerable.Repeat((byte)7, (int)_server.BatchLimit + 10).ToArray();
        var digest = Digest.Of(bytes);
        _server.Blobs[digest] = [.. bytes, 1, 2, 3];
        var error = await Assert.ThrowsAsync<GrpcException>(() => client.ReadAsync(digest, Cancel));
        Assert.Equal(GrpcStatusCode.DataLoss, error.Code);

        var small = Digest.Of("tiny"u8);
        _server.Blobs[small] = Encoding.UTF8.GetBytes("tiny but longer");
        Assert.Equal(GrpcStatusCode.DataLoss, (await Assert.ThrowsAsync<GrpcException>(() => client.ReadAsync(small, Cancel))).Code);
    }

    [Fact]
    public async Task ResultsAreStoredAndRead()
    {
        using var client = Client();
        var action = Digest.Of("action"u8);
        Assert.Null(await client.GetActionResultAsync(action, Cancel));
        var result = new Re.ActionResult { ExitCode = 3, StdoutRaw = ByteString.CopyFromUtf8("out") };
        await client.UpdateActionResultAsync(action, result.ToByteArray(), Cancel);
        var stored = await client.GetActionResultAsync(action, Cancel);
        Assert.Equal(result, Re.ActionResult.Parser.ParseFrom(stored));

        var invalid = await Assert.ThrowsAsync<GrpcException>(() => client.UpdateActionResultAsync(action, [0xff, 0xff, 0xff], Cancel));
        Assert.Equal(GrpcStatusCode.InvalidArgument, invalid.Code);
    }

    [Fact]
    public async Task AnExecutionReturnsItsResponse()
    {
        using var client = Client();
        var response = await client.ExecuteAsync(Digest.Of("run"u8), skipCacheLookup: true, Cancel);
        Assert.NotNull(response.Result);
        Assert.Equal(0, response.Result.ExitCode);
        var file = Assert.Single(response.Result.Files);
        Assert.Equal("out/app", file.Path);
        Assert.True(file.IsExecutable);
        Assert.Equal(["out/dir"], response.Result.OtherOutputs);
        Assert.True(_server.LastSkipCacheLookup);
        Assert.Equal("done", response.Message);
    }

    [Fact]
    public async Task AStreamThatEndsEarlyIsFollowedWithWaitExecution()
    {
        _server.EndExecuteEarly = true;
        using var client = Client();
        var response = await client.ExecuteAsync(Digest.Of("run"u8), skipCacheLookup: false, Cancel);
        Assert.Equal("done", response.Message);
        Assert.Equal(1, _server.WaitCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOperationThatNeverFinishesIsGivenUpAndNotRunTwice(bool named)
    {
        _server.ExecuteSaysNothing = !named;
        _server.EndExecuteEarly = named;
        _server.EndWaitEarly = true;
        using var client = Client();

        var error = await Assert.ThrowsAsync<GrpcException>(() => client.ExecuteAsync(Digest.Of("run"u8), skipCacheLookup: false, Cancel));

        Assert.Equal(GrpcStatusCode.Unavailable, error.Code);
        Assert.Contains("the execution's stream ended before the action finished", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, _server.ExecuteCalls);
        // Only an operation the server has named can be waited for.
        Assert.Equal(named, _server.WaitCalls > 0);
    }

    [Fact]
    public async Task AFailedOperationIsAnError()
    {
        _server.FailExecution = true;
        using var client = Client();
        var error = await Assert.ThrowsAsync<GrpcException>(() => client.ExecuteAsync(Digest.Of("run"u8), false, Cancel));
        Assert.Equal(GrpcStatusCode.FailedPrecondition, error.Code);
    }

    [Fact]
    public async Task TheTokenTravelsAsABearerAndARefusalKeepsItsStatus()
    {
        _server.RequiredToken = "Bearer secret";
        using (var client = Client(token: "secret"))
        {
            Assert.True((await client.CapabilitiesAsync(Cancel)).HasCache);
        }

        _server.CapabilityCalls = 0;
        using var anonymous = Client();
        var error = await Assert.ThrowsAsync<GrpcException>(() => anonymous.CapabilitiesAsync(Cancel));
        Assert.Equal(GrpcStatusCode.Unauthenticated, error.Code);
        Assert.Contains("GetCapabilities", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheStoreKeepsResultsAndContents()
    {
        using var store = new ReapiStore(Client());
        Assert.True(store.UsesActionDigests);
        Assert.Equal("cache.example.com", store.Host);
        var bytes = Encoding.UTF8.GetBytes("content");
        var content = Digest.Of(bytes);
        Assert.False(await store.HasContentAsync(content, Cancel));
        await store.PutContentAsync(content, bytes, Cancel);
        Assert.True(await store.HasContentAsync(content, Cancel));
        Assert.Equal(bytes, await store.GetContentAsync(content, Cancel));

        var file = System.IO.Path.GetTempFileName();
        try
        {
            var fileBytes = Encoding.UTF8.GetBytes("from a file");
            await System.IO.File.WriteAllBytesAsync(file, fileBytes, Cancel);
            var fromFile = Digest.Of(fileBytes);
            await store.PutContentAsync(fromFile, file, Cancel);
            using var copy = new System.IO.MemoryStream();
            Assert.True(await store.GetContentAsync(fromFile, copy, Cancel));
            Assert.Equal(fileBytes, copy.ToArray());
        }
        finally
        {
            System.IO.File.Delete(file);
        }

        var key = Digest.Of("key"u8);
        Assert.Null(await store.GetActionAsync(key, Cancel));
        var result = new Re.ActionResult { ExitCode = 0 };
        result.OutputFiles.Add(new Re.OutputFile { Path = "a.o", Digest = content.ToMessage() });
        await store.PutActionAsync(key, result.ToByteArray(), Cancel);
        Assert.Equal(result, Re.ActionResult.Parser.ParseFrom(await store.GetActionAsync(key, Cancel)));
    }

    [Fact]
    public async Task TheStoreRefusesWhatTheServerDoesNotOffer()
    {
        _server.UpdateEnabled = false;
        using (var store = new ReapiStore(Client()))
        {
            Assert.Null(await store.GetActionAsync(Digest.Of("k"u8), Cancel));
            await Assert.ThrowsAsync<RemoteCacheException>(() => store.PutActionAsync(Digest.Of("k"u8), [], Cancel));
        }

        _server.Sha256Cache = false;
        using var other = new ReapiStore(Client());
        await Assert.ThrowsAsync<RemoteCacheException>(() => other.HasContentAsync(Digest.Of("k"u8), Cancel));
    }

    private static async Task<(bool Succeeded, Executor Executor, string Output)> ExecuteAsync(
        Workspace workspace, BuildAction action, RemoteExecution? execution, bool logsBlocked = false)
    {
        using var store = ActionStore.Open(Path.Combine(workspace.Root, ".tazel"));
        using var output = new StringWriter();
        using var reporter = new Reporter(MessageFormat.ScriptFriendlyStdio, output, When.Never, true, When.Never);
        if (logsBlocked)
        {
            Directory.CreateDirectory(action.Full(action.LogFile!));
        }

        var executor = new Executor(1, false, new ActionCache(new Digests(), store), reporter, execution: execution);
        var succeeded = await executor.RunAsync([action], Cancel);
        return (succeeded, executor, output.ToString());
    }

    [Fact]
    public async Task ABuildRunsAHermeticActionOnTheExecutorAndCountsIt()
    {
        using var workspace = new Workspace();
        _server.ExecuteResult = () => ResultWith(Encoding.UTF8.GetBytes("ELF object"));

        var (succeeded, executor, output) = await ExecuteAsync(workspace, workspace.Action(), Executor([]));

        Assert.True(succeeded, output);
        Assert.Equal(1, executor.RanRemotely);
        Assert.Contains("compile a.c (remote, sandbox: server's own)", output, StringComparison.Ordinal);
        Assert.Equal("ELF object", await File.ReadAllTextAsync(Path.Combine(workspace.Root, "out", "a.o"), Cancel));
    }

    [Theory]
    [InlineData(true, "it must run remotely under --remote-required, and cannot: it runs ")]
    [InlineData(false, "\"compile a.c\" must run remotely under --remote-required, and cannot: the REAPI server at cache.example.com does not run actions")]
    public async Task UnderRemoteRequiredAnActionThatCannotRunThereFailsTheBuild(bool hostTool, string said)
    {
        using var workspace = new Workspace();
        _server.ExecEnabled = hostTool;
        var action = workspace.Action();
        if (hostTool)
        {
            action = new BuildAction
            {
                Description = action.Description, Command = [HostTool], Directory = action.Directory,
                Inputs = action.Inputs, Outputs = action.Outputs,
            };
        }

        var (succeeded, executor, output) = await ExecuteAsync(workspace, action, Executor([], required: true));

        Assert.False(succeeded);
        Assert.Contains(said, output, StringComparison.Ordinal);
        Assert.Equal(0, executor.RanRemotely);
        Assert.Equal(0, _server.ExecuteCalls);
        Assert.False(File.Exists(Path.Combine(workspace.Root, "out", "a.o")));
    }

    [Fact]
    public async Task AnOutputTheCommandDidNotWriteFailsTheActionWithWhatIsKnownAboutIt()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the command is sh");
        using var workspace = new Workspace();
        var action = new BuildAction
        {
            Description = "generate a.h",
            Command = ["/bin/sh", "-c", "echo ran"],
            Directory = workspace.Root,
            Inputs = [],
            Outputs = ["out/a.h"],
            MissingOutputHints = new Dictionary<string, string> { ["out/a.h"] = "the file exports nothing" },
        };

        var (succeeded, _, output) = await ExecuteAsync(workspace, action, null);

        Assert.False(succeeded);
        Assert.Contains("ran", output, StringComparison.Ordinal);
        Assert.Contains("out/a.h was not written; the file exports nothing", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnActionWhoseLogCannotBeWrittenStillSucceeds()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the command is sh");
        using var workspace = new Workspace();
        var action = new BuildAction
        {
            Description = "write a.txt",
            Command = ["/bin/sh", "-c", "echo a > out/a.txt"],
            Directory = workspace.Root,
            Inputs = [],
            Outputs = ["out/a.txt"],
            LogFile = "logs/a.log",
        };

        var (succeeded, _, output) = await ExecuteAsync(workspace, action, null, logsBlocked: true);

        Assert.True(succeeded, output);
        Assert.Contains("the log of \"write a.txt\" was not written: ", output, StringComparison.Ordinal);
    }

    private static string HostTool => OperatingSystem.IsWindows() ? @"C:\tools\cc.exe" : "/usr/bin/cc";

    private sealed class Workspace : IDisposable
    {
        public string Root { get; } = System.IO.Directory.CreateTempSubdirectory("tazel-remote-").FullName;

        public Workspace()
        {
            Write("tools/cc", "#!/bin/sh\n");
            Write("src/a.c", "int a;\n");
        }

        public void Write(string path, string text)
        {
            var full = System.IO.Path.Combine(Root, path);
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
            System.IO.File.WriteAllText(full, text);
        }

        public BuildAction Action(string description = "compile a.c") => new()
        {
            Description = description,
            Command = ["tools/cc", "-c", "src/a.c", "-o", "out/a.o"],
            Directory = Root,
            Inputs = ["tools/cc", "src/a.c"],
            Outputs = ["out/a.o"],
            Depfile = "out/a.d",
        };

        public void Dispose() => System.IO.Directory.Delete(Root, recursive: true);
    }

    private RemoteExecution Executor(List<string> warnings, bool required = false) =>
        new(Client(), new Digests(), warnings.Add, required, Platform.LinuxAmd64) { Backoff = [TimeSpan.Zero, TimeSpan.Zero] };

    private Re.ActionResult ResultWith(byte[] objectBytes, string extraPath = "")
    {
        var objectDigest = Digest.Of(objectBytes);
        _server.Blobs[objectDigest] = objectBytes;
        var result = new Re.ActionResult { ExitCode = 0, StdoutRaw = ByteString.CopyFromUtf8("compiled\n") };
        result.OutputFiles.Add(new Re.OutputFile { Path = "out/a.o", Digest = objectDigest.ToMessage(), IsExecutable = true });
        var depfile = Encoding.UTF8.GetBytes("out/a.o: src/a.c\n");
        result.OutputFiles.Add(new Re.OutputFile
        {
            Path = extraPath.Length > 0 ? extraPath : "out/a.d",
            Digest = Digest.Of(depfile).ToMessage(),
            Contents = ByteString.CopyFrom(depfile),
        });
        return result;
    }

    [Fact]
    public async Task ARemoteRunPutsItsOutputsInPlace()
    {
        using var workspace = new Workspace();
        var objectBytes = Encoding.UTF8.GetBytes("ELF object");
        _server.ExecuteResult = () => ResultWith(objectBytes);
        var warnings = new List<string>();
        var executor = Executor(warnings);
        Assert.Equal("cache.example.com", executor.Host);
        Assert.False(executor.Required);

        var run = await executor.RunAsync(workspace.Action(), skipCacheLookup: true, Cancel);
        Assert.Null(run.WhyLocal);
        Assert.NotNull(run.Result);
        Assert.Equal(0, run.Result.ExitCode);
        Assert.Equal("compiled\n", run.Result.Output);
        Assert.Equal(objectBytes, await System.IO.File.ReadAllBytesAsync(System.IO.Path.Combine(workspace.Root, "out/a.o"), Cancel));
        Assert.Equal("out/a.o: src/a.c\n", await System.IO.File.ReadAllTextAsync(System.IO.Path.Combine(workspace.Root, "out/a.d"), Cancel));
        Assert.Contains(Digest.Of(Encoding.UTF8.GetBytes("int a;\n")), _server.Blobs.Keys);
        Assert.True(_server.LastSkipCacheLookup);
        Assert.Empty(warnings);
    }

    [Fact]
    public async Task AResultThatIsNotWhatWasAskedIsRetriedThenRunHere()
    {
        using var workspace = new Workspace();
        _server.ExecuteResult = () => ResultWith(Encoding.UTF8.GetBytes("x"), extraPath: "out/stranger");
        var warnings = new List<string>();
        var run = await Executor(warnings).RunAsync(workspace.Action(), false, Cancel);
        Assert.Null(run.Result);
        Assert.Contains("failed 3 times", run.WhyLocal, StringComparison.Ordinal);
        Assert.Equal(3, _server.ExecuteCalls);
        Assert.Single(warnings);
        Assert.False(System.IO.File.Exists(System.IO.Path.Combine(workspace.Root, "out/a.o.remote")));
    }

    [Fact]
    public async Task AFileThatIsNotItsDigestIsRefused()
    {
        using var workspace = new Workspace();
        _server.ExecuteResult = () =>
        {
            var result = ResultWith(Encoding.UTF8.GetBytes("object"));
            result.OutputFiles[0].Digest = Digest.Of("something else"u8).ToMessage();
            _server.Blobs[Digest.Of("something else"u8)] = Encoding.UTF8.GetBytes("not it at all");
            return result;
        };
        var run = await Executor([]).RunAsync(workspace.Action(), false, Cancel);
        Assert.Null(run.Result);
        Assert.False(System.IO.File.Exists(System.IO.Path.Combine(workspace.Root, "out/a.o")));
    }

    [Fact]
    public async Task AnExecutorThatCannotRunTheActionLeavesItHereUnlessRemoteIsRequired()
    {
        using var workspace = new Workspace();
        _server.FailExecution = true;
        var run = await Executor([]).RunAsync(workspace.Action(), false, Cancel);
        Assert.Contains("cannot run it", run.WhyLocal, StringComparison.Ordinal);
        await Assert.ThrowsAsync<RemoteRequiredException>(() => Executor([], required: true).RunAsync(workspace.Action(), false, Cancel));
    }

    // An archive of one program, and an action that runs it.
    private static (BuildAction Action, string Store, Digest Program) WithToolchain(Workspace workspace, string description = "compile a.c")
    {
        var store = System.IO.Path.Combine(workspace.Root, "store");
        var sha256 = new string('c', 64);
        workspace.Write($"store/{sha256}/tool-1/cc", "#!/bin/sh\n# of an archive\n");
        workspace.Write($"store/{sha256}/.tazel-complete", "tool-1");
        var plain = workspace.Action(description);
        return (new BuildAction
        {
            Description = description, Command = [System.IO.Path.Combine(store, sha256, "tool-1", "cc"), "-c", "src/a.c", "-o", "out/a.o"],
            Directory = plain.Directory, Inputs = ["src/a.c"], Outputs = plain.Outputs, Depfile = plain.Depfile,
        }, store, Digest.Of("#!/bin/sh\n# of an archive\n"u8));
    }

    [Fact]
    public async Task AToolchainIsAskedForOnceAndAgainOnlyWhenARunFails()
    {
        using var workspace = new Workspace();
        var (action, store, program) = WithToolchain(workspace);
        _server.ExecuteResult = () => ResultWith(Encoding.UTF8.GetBytes("ELF object"));
        var executor = new RemoteExecution(Client(), new Digests(), _ => { }, true, Platform.LinuxAmd64, toolchainStore: store);
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(0, (await executor.RunAsync(action, false, Cancel)).Result!.ExitCode);
        }

        Assert.Single(_server.Asked, program);

        // The server drops it: the run fails, it is stored again, and the action runs after all.
        Assert.True(_server.Blobs.Remove(program, out _));
        _server.ExecuteResult = () => _server.Blobs.ContainsKey(program)
            ? ResultWith(Encoding.UTF8.GetBytes("ELF object"))
            : throw new RpcException(new Status(StatusCode.FailedPrecondition, "an input is not here"));
        Assert.Equal(0, (await executor.RunAsync(action, false, Cancel)).Result!.ExitCode);
        Assert.Equal(2, _server.Asked.Count(program.Equals));
        Assert.Equal(5, _server.ExecuteCalls);
    }

    [Fact]
    public async Task AnInputThatTheServerNamesAsMissingIsUploadedOnceMore()
    {
        using var workspace = new Workspace();
        var source = Digest.Of(await System.IO.File.ReadAllBytesAsync(System.IO.Path.Combine(workspace.Root, "src/a.c"), Cancel));
        var named = new Google.Rpc.Status { Code = (int)StatusCode.FailedPrecondition, Details = { MissingBlobs.Name((source.Hash, source.Size)) } };
        var failure = new RpcException(new Status(StatusCode.FailedPrecondition, "an input is not here"),
            new Metadata { { MissingBlobs.Trailer, named.ToByteArray() } });

        // It goes between the question what is missing and the run.
        var drops = 1;
        _server.ExecuteResult = () =>
        {
            if (drops-- > 0)
            {
                Assert.True(_server.Blobs.Remove(source, out _));
            }

            return _server.Blobs.ContainsKey(source) ? ResultWith(Encoding.UTF8.GetBytes("ELF object")) : throw failure;
        };
        Assert.Equal(0, (await Executor([]).RunAsync(workspace.Action(), false, Cancel)).Result!.ExitCode);
        Assert.Equal(2, _server.ExecuteCalls);

        // A server that always loses it is asked twice and not for ever.
        drops = int.MaxValue;
        Assert.Contains("an input is not here", (await Executor([]).RunAsync(workspace.Action(), false, Cancel)).WhyLocal, StringComparison.Ordinal);
        Assert.Equal(4, _server.ExecuteCalls);
    }

    [Fact]
    public async Task AServerWithoutAWorkerForItIsNotAskedForTheToolchainWithEveryAction()
    {
        using var workspace = new Workspace();
        var (action, store, program) = WithToolchain(workspace);
        _server.ExecuteResult = () => throw new RpcException(new Status(StatusCode.FailedPrecondition, "no worker"));
        var executor = new RemoteExecution(Client(), new Digests(), _ => { }, false, Platform.LinuxAmd64, toolchainStore: store);
        for (var i = 0; i < 3; i++)
        {
            Assert.Contains("no worker", (await executor.RunAsync(action, false, Cancel)).WhyLocal, StringComparison.Ordinal);
        }

        Assert.Equal(2, _server.Asked.Count(program.Equals));
        Assert.Equal(4, _server.ExecuteCalls);
    }

    [Fact]
    public async Task AFileOfAToolchainThatTheServerNamesIsStoredAtOnce()
    {
        using var workspace = new Workspace();
        var (action, store, program) = WithToolchain(workspace);
        _server.ExecuteResult = () => throw new RpcException(new Status(StatusCode.FailedPrecondition, "no worker"));
        var executor = new RemoteExecution(Client(), new Digests(), _ => { }, false, Platform.LinuxAmd64, toolchainStore: store) { AskAgainAfter = TimeSpan.FromHours(1) };
        Assert.Contains("no worker", (await executor.RunAsync(action, false, Cancel)).WhyLocal, StringComparison.Ordinal);

        // It was asked for again just now and was there, so without the name nobody would ask for an hour.
        Assert.True(_server.Blobs.Remove(program, out _));
        var named = new Google.Rpc.Status { Code = (int)StatusCode.FailedPrecondition, Details = { MissingBlobs.Name((program.Hash, program.Size)) } };
        _server.ExecuteResult = () => _server.Blobs.ContainsKey(program)
            ? ResultWith(Encoding.UTF8.GetBytes("ELF object"))
            : throw new RpcException(new Status(StatusCode.FailedPrecondition, "an input is not here"), new Metadata { { MissingBlobs.Trailer, named.ToByteArray() } });
        Assert.Equal(0, (await executor.RunAsync(action, false, Cancel)).Result!.ExitCode);
        Assert.Equal(3, _server.Asked.Count(program.Equals));
    }

    [Fact]
    public async Task AToolchainDroppedLongAfterItWasAskedForInVainIsStoredAgain()
    {
        using var workspace = new Workspace();
        var (action, store, program) = WithToolchain(workspace);
        _server.ExecuteResult = () => throw new RpcException(new Status(StatusCode.FailedPrecondition, "no worker"));
        var executor = new RemoteExecution(Client(), new Digests(), _ => { }, false, Platform.LinuxAmd64, toolchainStore: store) { AskAgainAfter = TimeSpan.Zero };
        Assert.Contains("no worker", (await executor.RunAsync(action, false, Cancel)).WhyLocal, StringComparison.Ordinal);

        Assert.True(_server.Blobs.Remove(program, out _));
        _server.ExecuteResult = () => _server.Blobs.ContainsKey(program)
            ? ResultWith(Encoding.UTF8.GetBytes("ELF object"))
            : throw new RpcException(new Status(StatusCode.FailedPrecondition, "an input is not here"));
        Assert.Equal(0, (await executor.RunAsync(action, false, Cancel)).Result!.ExitCode);
        Assert.Equal(3, _server.Asked.Count(program.Equals));
    }

    [Fact]
    public async Task AResultThatReadFilesOfTheServerSaysSo()
    {
        using var workspace = new Workspace();
        var depfile = Encoding.UTF8.GetBytes("out/a.o: src/a.c /usr/include/stdio.h\n");
        _server.ExecuteResult = () =>
        {
            var result = ResultWith(Encoding.UTF8.GetBytes("ELF object"));
            result.OutputFiles[1].Digest = Digest.Of(depfile).ToMessage();
            result.OutputFiles[1].Contents = ByteString.CopyFrom(depfile);
            return result;
        };
        Assert.True((await Executor([]).RunAsync(workspace.Action(), false, Cancel)).ReadServerFiles);
        Assert.Equal(["src/a.c"], Depfiles.Inputs(await System.IO.File.ReadAllTextAsync(System.IO.Path.Combine(workspace.Root, "out/a.d"), Cancel)));

        _server.ExecuteResult = () => ResultWith(Encoding.UTF8.GetBytes("ELF object"));
        Assert.False((await Executor([]).RunAsync(workspace.Action(), false, Cancel)).ReadServerFiles);
    }

    [Fact]
    public async Task AToolchainThatCannotBeReadLeavesTheActionHere()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "links need a privilege there");
        using var workspace = new Workspace();
        var (action, store, _) = WithToolchain(workspace);
        System.IO.File.CreateSymbolicLink(System.IO.Path.Combine(store, new string('c', 64), "tool-1", "host"), "/etc/hostname");
        var executor = new RemoteExecution(Client(), new Digests(), _ => { }, false, Platform.LinuxAmd64, toolchainStore: store);
        Assert.Contains("only relative links", (await executor.RunAsync(action, false, Cancel)).WhyLocal, StringComparison.Ordinal);
        Assert.Equal(0, _server.ExecuteCalls);
    }

    [Fact]
    public async Task AServerThatDoesNotExecuteDisablesRemoteRunsOnce()
    {
        using var workspace = new Workspace();
        _server.ExecEnabled = false;
        var warnings = new List<string>();
        var executor = Executor(warnings);
        var first = await executor.RunAsync(workspace.Action(), false, Cancel);
        var second = await executor.RunAsync(workspace.Action("again"), false, Cancel);
        Assert.Contains("does not run actions", first.WhyLocal, StringComparison.Ordinal);
        Assert.Equal(first.WhyLocal, second.WhyLocal);
        Assert.Equal(first.WhyLocal, executor.WhyLocal(workspace.Action()));
        Assert.Single(warnings);
        Assert.Equal(0, _server.ExecuteCalls);
    }

    [Fact]
    public async Task ALocalActionIsNotSent()
    {
        using var workspace = new Workspace();
        var action = workspace.Action();
        var local = new BuildAction
        {
            Description = action.Description, Command = [HostTool], Directory = action.Directory,
            Inputs = action.Inputs, Outputs = action.Outputs,
        };
        var run = await Executor([]).RunAsync(local, false, Cancel);
        Assert.StartsWith($"it runs {HostTool}", run.WhyLocal, StringComparison.Ordinal);
        Assert.Equal(0, _server.CapabilityCalls);
    }

    private RemoteExecution Executor(List<string> warnings, RemoteOptions options, List<string>? said = null) =>
        new(Client(), new Digests(), warnings.Add, false, Platform.LinuxAmd64, options, said is null ? null : said.Add)
        {
            Backoff = [.. options.Backoff().Select(_ => TimeSpan.Zero)],
        };

    [Fact]
    public async Task RetriesAndFallbackFollowTheOptions()
    {
        using var workspace = new Workspace();
        _server.ExecuteResult = () => ResultWith(Encoding.UTF8.GetBytes("x"), extraPath: "out/stranger");
        var once = await Executor([], new RemoteOptions { Retries = 0 }).RunAsync(workspace.Action(), false, Cancel);
        Assert.Contains("failed 1 times", once.WhyLocal, StringComparison.Ordinal);
        Assert.Equal(1, _server.ExecuteCalls);

        var warnings = new List<string>();
        var failed = await Executor(warnings, new RemoteOptions { Retries = 1, LocalFallback = false }).RunAsync(workspace.Action(), false, Cancel);
        Assert.Null(failed.WhyLocal);
        Assert.Equal(-1, failed.Result!.ExitCode);
        Assert.Contains("--noremote-local-fallback keeps it from running here", failed.Result.Output, StringComparison.Ordinal);
        Assert.Equal(3, _server.ExecuteCalls);
        Assert.Empty(warnings);
    }

    [Fact]
    public async Task TheExecutorsMessagesArePrintedForTheRunsTheOptionNames()
    {
        using var workspace = new Workspace();
        _server.ExecuteResult = () => ResultWith(Encoding.UTF8.GetBytes("ELF object"));
        _server.ExecuteMessage = "ran on worker-7";
        var said = new List<string>();
        await Executor([], RemoteOptions.None, said).RunAsync(workspace.Action(), false, Cancel);
        Assert.Empty(said);
        await Executor([], new RemoteOptions { PrintExecutionMessages = ExecutionMessages.Success }, said).RunAsync(workspace.Action(), false, Cancel);
        Assert.Equal("the executor at cache.example.com on \"compile a.c\": ran on worker-7", Assert.Single(said));
        await Executor([], new RemoteOptions { PrintExecutionMessages = ExecutionMessages.All }, said).RunAsync(workspace.Action(), false, Cancel);
        Assert.Equal(2, said.Count);
    }

    [Fact]
    public void DefaultExecPropertiesLieUnderThePlatformsOwn()
    {
        using var workspace = new Workspace();
        var remote = ReapiActions.Build(workspace.Action(), new Digests(), Platform.LinuxAmd64,
            [("container-image", "docker://builder:1"), ("OSFamily", "Windows")])!;
        var action = Re.Action.Parser.ParseFrom(remote.Action);
        var properties = action.Platform.Properties.ToDictionary(p => p.Name, p => p.Value);
        Assert.Equal("docker://builder:1", properties["container-image"]);
        Assert.Equal("linux", properties["OSFamily"]);
        Assert.NotEqual(ReapiActions.Build(workspace.Action(), new Digests(), Platform.LinuxAmd64)!.ActionDigest, remote.ActionDigest);
    }

    [Fact]
    public void AddressesAreChecked()
    {
        Assert.True(GrpcChannel.IsGrpc(new Uri("grpcs://h")));
        Assert.True(GrpcChannel.IsGrpc(new Uri("grpc://h")));
        Assert.True(GrpcChannel.IsGrpc(new Uri("grpc+unix:///run/reapi.sock")));
        Assert.False(GrpcChannel.IsGrpc(new Uri("https://h")));
        Assert.Throws<ArgumentException>(() => GrpcChannel.For(new Uri("grpc://h"), "token"));
        Assert.Throws<ArgumentException>(() => GrpcChannel.For(new Uri("grpcs://h/instance"), null));
        Assert.Throws<ArgumentException>(() => GrpcChannel.For(new Uri("https://h"), null));
        using var unix = GrpcChannel.For(new Uri("grpc+unix:///run/reapi.sock"), "token");
        Assert.Equal("/run/reapi.sock", unix.Host);
        using var plain = GrpcChannel.For(new Uri("grpc://cache.local:9092"), null);
        Assert.Equal("cache.local", plain.Host);
    }

    [Fact]
    public void ADigestMessageIsChecked()
    {
        var digest = Digest.Of("x"u8);
        Assert.Equal(digest, Digest.From(digest.ToMessage()));
        Assert.Throws<GrpcException>(() => Digest.From(null));
        Assert.Throws<GrpcException>(() => Digest.From(new Re.Digest { Hash = "XYZ", SizeBytes = 1 }));
        Assert.Throws<GrpcException>(() => Digest.From(new Re.Digest { Hash = digest.Hash, SizeBytes = -1 }));
    }

    [Fact]
    public void AnOperationWithAnotherResponseTypeIsRefused()
    {
        var operation = new Lro.Operation { Name = "op", Done = true, Response = Any.Pack(new Re.Digest()) };
        Assert.Throws<GrpcException>(() => ExecuteOperation.From(operation));
    }

    private static Lro.Operation Ends(Re.ActionResult? result, StatusCode status = StatusCode.OK) => new()
    {
        Name = "operations/1",
        Done = true,
        Response = Any.Pack(new Re.ExecuteResponse
        {
            Result = result,
            Status = new Google.Rpc.Status { Code = (int)status, Message = status == StatusCode.OK ? "" : "the worker was lost" },
        }),
    };

    [Theory]
    [InlineData(StatusCode.Aborted, "the execution failed: Aborted: the worker was lost")]
    [InlineData(StatusCode.OK, "the execution returned no result")]
    public async Task ARunThatDidNotEndWithAResultIsTriedAgainThenRunHere(StatusCode status, string why)
    {
        using var workspace = new Workspace();
        _server.Finished = () => Ends(null, status);
        var warnings = new List<string>();

        var run = await Executor(warnings).RunAsync(workspace.Action(), false, Cancel);

        Assert.Null(run.Result);
        Assert.Contains($"its remote run failed 3 times ({why}", run.WhyLocal, StringComparison.Ordinal);
        Assert.Equal(3, _server.ExecuteCalls);
        Assert.StartsWith("\"compile a.c\" its remote run failed", Assert.Single(warnings), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnOperationThatEndsWithoutAResponseIsAFailedRun()
    {
        using var workspace = new Workspace();
        _server.Finished = () => new Lro.Operation { Name = "operations/1", Done = true };

        var run = await Executor([]).RunAsync(workspace.Action(), false, Cancel);

        Assert.Contains("the execution finished without a response", run.WhyLocal, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("a directory", "the result has out/dir, a directory or symbolic link no action declares")]
    [InlineData("twice", "the result names an output twice")]
    [InlineData("lost", "the CAS lost out/a.o")]
    public async Task AResultThatWouldNotPutTheDeclaredOutputsInPlaceIsNotTaken(string what, string why)
    {
        using var workspace = new Workspace();
        _server.ExecuteResult = () =>
        {
            var result = ResultWith(Encoding.UTF8.GetBytes("object"));
            if (what == "a directory")
            {
                result.OutputDirectories.Add(new Re.OutputDirectory { Path = "out/dir", TreeDigest = Digest.Empty.ToMessage() });
            }
            else if (what == "twice")
            {
                result.OutputFiles.Add(result.OutputFiles[0].Clone());
            }
            else
            {
                _server.Blobs.TryRemove(Digest.Of(Encoding.UTF8.GetBytes("object")), out _);
            }

            return result;
        };

        var run = await Executor([]).RunAsync(workspace.Action(), false, Cancel);

        Assert.Null(run.Result);
        Assert.Contains(why, run.WhyLocal, StringComparison.Ordinal);
        Assert.False(System.IO.File.Exists(System.IO.Path.Combine(workspace.Root, "out/a.o")));
        Assert.Empty(System.IO.Directory.GetFiles(workspace.Root, "*.remote", System.IO.SearchOption.AllDirectories));
    }

    [Fact]
    public async Task WhatARemoteRunPrintedIsReadFromTheCasUnlessItIsTooMuch()
    {
        using var workspace = new Workspace();
        var printed = Encoding.UTF8.GetBytes("a.c:1: warning\n");
        _server.Blobs[Digest.Of(printed)] = printed;
        var huge = new Digest(new string('e', 64), 17L * 1024 * 1024);
        _server.ExecuteResult = () =>
        {
            var result = ResultWith(Encoding.UTF8.GetBytes("object"));
            result.StdoutRaw = ByteString.Empty;
            result.StdoutDigest = Digest.Of(printed).ToMessage();
            result.StderrDigest = huge.ToMessage();
            result.ExitCode = 1;
            return result;
        };

        var run = await Executor([]).RunAsync(workspace.Action(), false, Cancel);

        Assert.Equal(1, run.Result!.ExitCode);
        Assert.Equal($"a.c:1: warning\n(the output of {huge.Size} bytes is left on the server: {huge})\n", run.Result.Output);
    }

    [Theory]
    [InlineData(StatusCode.PermissionDenied, "the executor at cache.example.com refused: ")]
    [InlineData(StatusCode.Unimplemented, "the executor at cache.example.com refused: ")]
    public async Task AnExecutorThatRefusesIsNotAskedAgain(StatusCode refusal, string why)
    {
        using var workspace = new Workspace();
        _server.ExecuteRefusal = refusal;
        var warnings = new List<string>();
        var executor = Executor(warnings);

        var first = await executor.RunAsync(workspace.Action(), false, Cancel);
        var second = await executor.RunAsync(workspace.Action("again"), false, Cancel);

        Assert.StartsWith(why, first.WhyLocal, StringComparison.Ordinal);
        Assert.Equal(first.WhyLocal, second.WhyLocal);
        Assert.Equal(1, _server.ExecuteCalls);
        Assert.EndsWith("; actions run on this machine", Assert.Single(warnings), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnExecutorThatCannotBeAskedWhatItOffersIsNotUsed()
    {
        using var workspace = new Workspace();
        _server.RequiredToken = "Bearer secret";

        var run = await Executor([]).RunAsync(workspace.Action(), false, Cancel);

        Assert.StartsWith("the executor at cache.example.com cannot be used (", run.WhyLocal, StringComparison.Ordinal);
        Assert.Equal(0, _server.ExecuteCalls);
    }

    [Fact]
    public async Task AnActionWhoseInputCannotBeReadRunsHere()
    {
        using var workspace = new Workspace();
        System.IO.File.Delete(System.IO.Path.Combine(workspace.Root, "src/a.c"));

        var run = await Executor([]).RunAsync(workspace.Action(), false, Cancel);

        Assert.Equal("one of its inputs cannot be read, or a path leaves the directory it runs in", run.WhyLocal);
        Assert.Equal(0, _server.ExecuteCalls);
    }

    [Fact]
    public async Task AnExecutionThatNeverStartsIsNotWaitedFor()
    {
        _server.ExecuteRefusal = StatusCode.Unavailable;
        using var client = Client();

        var error = await Assert.ThrowsAsync<GrpcException>(() => client.ExecuteAsync(Digest.Of("run"u8), false, Cancel));

        Assert.Equal(GrpcStatusCode.Unavailable, error.Code);
        Assert.Equal(0, _server.WaitCalls);
    }

    [Fact]
    public async Task BlobsThatDoNotFitOneBatchGoInSeveral()
    {
        using var client = Client();
        var blobs = Enumerable.Range(0, 5).Select(n => Blob.Of(Enumerable.Repeat((byte)n, 20 * 1024).ToArray())).ToList();

        await client.UploadAsync(blobs, Cancel);

        Assert.Equal(2, _server.BatchUpdates);
        Assert.All(blobs, blob => Assert.Equal(blob.Bytes, _server.Blobs[blob.Digest]));
    }

    [Fact]
    public async Task AFileThatChangedSinceItsDigestIsNotStored()
    {
        using var workspace = new Workspace();
        var path = System.IO.Path.Combine(workspace.Root, "src/a.c");
        var blob = new Blob(Digest.Of("another length of text"u8), null, path);
        using var client = Client();

        var error = await Assert.ThrowsAsync<System.IO.IOException>(() => client.UploadAsync([blob], Cancel));

        Assert.Equal($"{path} changed while it was stored", error.Message);
        Assert.Empty(_server.Blobs);
    }

    [Fact]
    public async Task SmallBlobsAreReadInBatchesAndWhatDoesNotComeIsLeftOut()
    {
        static Digest Of(int i, int size) => Digest.Of(Enumerable.Repeat((byte)i, size).ToArray());
        var limit = (int)_server.BatchLimit;
        var size = (limit / 4) - 256;
        var wanted = Enumerable.Range(1, 9).Select(i => Of(i, size)).ToList();
        var large = Of(10, limit);
        var asked = new ConcurrentQueue<int>();
        _server.BatchRead = request =>
        {
            asked.Enqueue(request.Digests.Count);
            var reply = new Re.BatchReadBlobsResponse();
            foreach (var digest in request.Digests.Select(Digest.From))
            {
                var i = wanted.IndexOf(digest) + 1;
                var response = new Re.BatchReadBlobsResponse.Types.Response
                {
                    Digest = digest.ToMessage(),
                    Data = ByteString.CopyFrom(Enumerable.Repeat((byte)i, i == 2 ? 5 : size).ToArray()),
                    Status = i switch { 1 => new Google.Rpc.Status { Code = (int)StatusCode.NotFound }, 3 => null, _ => new Google.Rpc.Status() },
                };
                reply.Responses.Add(response);
                // Twice, and one nobody asked for.
                reply.Responses.Add(response);
                reply.Responses.Add(new Re.BatchReadBlobsResponse.Types.Response { Digest = Digest.Of("another"u8).ToMessage(), Data = ByteString.CopyFromUtf8("another") });
            }

            return reply;
        };
        using var client = Client();
        var got = new ConcurrentQueue<(Digest Digest, byte[] Bytes)>();

        await client.ReadSmallAsync([.. wanted, large, Digest.Empty, .. wanted], (digest, bytes, _) =>
        {
            got.Enqueue((digest, bytes));
            return Task.CompletedTask;
        }, Cancel);

        Assert.Equal([1, 4, 4], asked.Order());
        // The first is not there, and the second came short.
        Assert.Equal(wanted.Skip(2).Select(digest => digest.Hash).Order(), got.Select(one => one.Digest.Hash).Order());
        Assert.All(got, one => Assert.Equal(one.Digest, Digest.Of(one.Bytes)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABatchReadThatDoesNotGiveTheBlobIsAnError(bool answers)
    {
        var digest = Digest.Of("wanted"u8);
        _server.BatchRead = _ =>
        {
            var reply = new Re.BatchReadBlobsResponse();
            var status = new Google.Rpc.Status { Code = (int)StatusCode.PermissionDenied, Message = "not yours" };
            reply.Responses.Add(new Re.BatchReadBlobsResponse.Types.Response
            {
                Digest = (answers ? digest : Digest.Of("another"u8)).ToMessage(),
                Status = status,
            });
            return reply;
        };
        using var client = Client();

        var error = await Assert.ThrowsAsync<GrpcException>(() => client.ReadAsync(digest, Cancel));

        Assert.Equal(answers ? GrpcStatusCode.PermissionDenied : GrpcStatusCode.Internal, error.Code);
        Assert.Equal(answers ? $"{digest} was not read: PermissionDenied: not yours" : $"BatchReadBlobs did not answer for {digest}", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUploadTheServerDidNotCommitWholeIsDataLoss(bool compressed)
    {
        _server.Zstd = compressed;
        _server.Committed = 3;
        using var client = Client();
        var large = Blob.Of(Enumerable.Range(0, (int)_server.BatchLimit + 100).Select(i => (byte)i).ToArray());

        var error = await Assert.ThrowsAsync<GrpcException>(() => client.UploadAsync([large], Cancel));

        Assert.Equal(GrpcStatusCode.DataLoss, error.Code);
        Assert.Contains("the server committed 3", error.Message, StringComparison.Ordinal);
    }

    /// <summary>The state the fake services share.</summary>
    internal sealed class FakeServer
    {
        public long BatchLimit { get; set; } = 64 * 1024;

        public int BatchUpdates { get; set; }

        /// <summary>The status every call to Execute and WaitExecution fails with, when set.</summary>
        public StatusCode? ExecuteRefusal { get; set; }

        /// <summary>The operation an execution ends with, in place of the usual one.</summary>
        public Func<Lro.Operation>? Finished { get; set; }

        /// <summary>The reply of BatchReadBlobs, in place of the stored blobs.</summary>
        public Func<Re.BatchReadBlobsRequest, Re.BatchReadBlobsResponse>? BatchRead { get; set; }

        /// <summary>What ByteStream.Write answers after the first message, whatever is still to come.</summary>
        public Status? EarlyAnswer { get; set; }

        /// <summary>The size ByteStream.Write says it committed, in place of what it took.</summary>
        public long? Committed { get; set; }

        public ConcurrentDictionary<Digest, byte[]> Blobs { get; } = new();

        public ConcurrentDictionary<Digest, Re.ActionResult> Results { get; } = new();

        public int CapabilityCalls { get; set; }

        public int ByteStreamWrites { get; set; }

        public bool Zstd { get; set; }

        public int CompressedReads { get; set; }

        public int CompressedWrites { get; set; }

        public bool CorruptCompressedReads { get; set; }

        /// <summary>What compressed reads send instead of the blob compressed, when set.</summary>
        public byte[]? CompressedPayload { get; set; }

        public int WaitCalls { get; set; }

        /// <summary>Every digest FindMissingBlobs was asked for, as often as it was.</summary>
        public List<Digest> Asked { get; } = [];

        public string LastInstance { get; set; } = "";

        public string LastWriteResource { get; set; } = "";

        public bool LastSkipCacheLookup { get; set; }

        public bool EndExecuteEarly { get; set; }

        /// <summary>WaitExecution ends its stream without saying that the operation is done.</summary>
        public bool EndWaitEarly { get; set; }

        /// <summary>Execute ends its stream without naming an operation.</summary>
        public bool ExecuteSaysNothing { get; set; }

        public bool FailExecution { get; set; }

        public string? RequiredToken { get; set; }

        public bool UpdateEnabled { get; set; } = true;

        public bool Sha256Cache { get; set; } = true;

        public bool ExecEnabled { get; set; } = true;

        public Func<Re.ActionResult>? ExecuteResult { get; set; }

        public string ExecuteMessage { get; set; } = "";

        public int ExecuteCalls { get; set; }

        public void Authorize(ServerCallContext context)
        {
            if (RequiredToken is not null && context.RequestHeaders.GetValue("authorization") != RequiredToken)
            {
                throw new RpcException(new Status(StatusCode.Unauthenticated, "no token"));
            }
        }

        public static Digest DigestOf(string resource)
        {
            var parts = resource.Split('/');
            var at = Array.LastIndexOf(parts, "blobs");
            if (at < 0)
            {
                // compressed-blobs/{compressor}/{hash}/{size}
                at = Array.LastIndexOf(parts, "compressed-blobs") + 1;
            }

            return new Digest(parts[at + 1], long.Parse(parts[at + 2], System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    internal sealed class FakeCapabilities(FakeServer server) : Re.Capabilities.CapabilitiesBase
    {
        public override Task<Re.ServerCapabilities> GetCapabilities(Re.GetCapabilitiesRequest request, ServerCallContext context)
        {
            server.Authorize(context);
            server.CapabilityCalls++;
            server.LastInstance = request.InstanceName;
            var cache = new Re.CacheCapabilities
            {
                ActionCacheUpdateCapabilities = new Re.ActionCacheUpdateCapabilities { UpdateEnabled = server.UpdateEnabled },
                MaxBatchTotalSizeBytes = server.BatchLimit,
            };
            cache.DigestFunctions.Add(server.Sha256Cache ? Re.DigestFunction.Types.Value.Sha256 : Re.DigestFunction.Types.Value.Blake3);
            if (server.Zstd)
            {
                cache.SupportedCompressors.Add(Re.Compressor.Types.Value.Zstd);
            }

            var execution = new Re.ExecutionCapabilities { ExecEnabled = server.ExecEnabled, DigestFunction = Re.DigestFunction.Types.Value.Sha256 };
            return Task.FromResult(new Re.ServerCapabilities
            {
                CacheCapabilities = cache,
                ExecutionCapabilities = execution,
                LowApiVersion = new Build.Bazel.Semver.SemVer { Major = 2 },
                HighApiVersion = new Build.Bazel.Semver.SemVer { Major = 2, Minor = 3 },
            });
        }
    }

    internal sealed class FakeCas(FakeServer server) : Re.ContentAddressableStorage.ContentAddressableStorageBase
    {
        public override Task<Re.FindMissingBlobsResponse> FindMissingBlobs(Re.FindMissingBlobsRequest request, ServerCallContext context)
        {
            var reply = new Re.FindMissingBlobsResponse();
            server.Asked.AddRange(request.BlobDigests.Select(Digest.From));
            reply.MissingBlobDigests.AddRange(request.BlobDigests.Where(digest => !server.Blobs.ContainsKey(Digest.From(digest))));
            return Task.FromResult(reply);
        }

        public override Task<Re.BatchUpdateBlobsResponse> BatchUpdateBlobs(Re.BatchUpdateBlobsRequest request, ServerCallContext context)
        {
            server.BatchUpdates++;
            var reply = new Re.BatchUpdateBlobsResponse();
            foreach (var blob in request.Requests)
            {
                server.Blobs[Digest.From(blob.Digest)] = blob.Data.ToByteArray();
                reply.Responses.Add(new Re.BatchUpdateBlobsResponse.Types.Response { Digest = blob.Digest, Status = new Google.Rpc.Status() });
            }

            return Task.FromResult(reply);
        }

        public override Task<Re.BatchReadBlobsResponse> BatchReadBlobs(Re.BatchReadBlobsRequest request, ServerCallContext context)
        {
            if (server.BatchRead is { } answer)
            {
                return Task.FromResult(answer(request));
            }

            var reply = new Re.BatchReadBlobsResponse();
            foreach (var digest in request.Digests)
            {
                reply.Responses.Add(server.Blobs.TryGetValue(Digest.From(digest), out var bytes)
                    ? new Re.BatchReadBlobsResponse.Types.Response { Digest = digest, Data = ByteString.CopyFrom(bytes), Status = new Google.Rpc.Status() }
                    : new Re.BatchReadBlobsResponse.Types.Response { Digest = digest, Status = new Google.Rpc.Status { Code = (int)StatusCode.NotFound } });
            }

            return Task.FromResult(reply);
        }
    }

    internal sealed class FakeActionCache(FakeServer server) : Re.ActionCache.ActionCacheBase
    {
        public override Task<Re.ActionResult> GetActionResult(Re.GetActionResultRequest request, ServerCallContext context) =>
            server.Results.TryGetValue(Digest.From(request.ActionDigest), out var result)
                ? Task.FromResult(result)
                : throw new RpcException(new Status(StatusCode.NotFound, "no result"));

        public override Task<Re.ActionResult> UpdateActionResult(Re.UpdateActionResultRequest request, ServerCallContext context)
        {
            server.Results[Digest.From(request.ActionDigest)] = request.ActionResult;
            return Task.FromResult(request.ActionResult);
        }
    }

    internal sealed class FakeExecution(FakeServer server) : Re.Execution.ExecutionBase
    {
        public override async Task Execute(Re.ExecuteRequest request, IServerStreamWriter<Lro.Operation> responseStream,
            ServerCallContext context)
        {
            server.LastSkipCacheLookup = request.SkipCacheLookup;
            server.ExecuteCalls++;
            if (server.ExecuteRefusal is { } refusal)
            {
                throw new RpcException(new Status(refusal, "not today"));
            }

            if (server.ExecuteSaysNothing)
            {
                return;
            }

            await responseStream.WriteAsync(new Lro.Operation { Name = "operations/1" });
            if (server.EndExecuteEarly)
            {
                throw new RpcException(new Status(StatusCode.Unavailable, "stream lost"));
            }

            await responseStream.WriteAsync(Done());
        }

        public override async Task WaitExecution(Re.WaitExecutionRequest request, IServerStreamWriter<Lro.Operation> responseStream,
            ServerCallContext context)
        {
            server.WaitCalls++;
            Assert.Equal("operations/1", request.Name);
            if (!server.EndWaitEarly)
            {
                await responseStream.WriteAsync(Done());
            }
        }

        private Lro.Operation Done()
        {
            if (server.Finished is { } finished)
            {
                return finished();
            }

            if (server.FailExecution)
            {
                return new Lro.Operation
                {
                    Name = "operations/1",
                    Done = true,
                    Error = new Google.Rpc.Status { Code = (int)StatusCode.FailedPrecondition, Message = "no worker" },
                };
            }

            if (server.ExecuteResult is { } custom)
            {
                return new Lro.Operation
                {
                    Name = "operations/1",
                    Done = true,
                    Response = Any.Pack(new Re.ExecuteResponse { Result = custom(), Status = new Google.Rpc.Status(), Message = server.ExecuteMessage }),
                };
            }

            var result = new Re.ActionResult();
            result.OutputFiles.Add(new Re.OutputFile { Path = "out/app", Digest = Digest.Of("app"u8).ToMessage(), IsExecutable = true });
            result.OutputDirectories.Add(new Re.OutputDirectory { Path = "out/dir", TreeDigest = Digest.Empty.ToMessage() });
            return new Lro.Operation
            {
                Name = "operations/1",
                Done = true,
                Response = Any.Pack(new Re.ExecuteResponse { Result = result, Message = "done", Status = new Google.Rpc.Status() }),
            };
        }
    }

    internal sealed class FakeByteStream(FakeServer server) : Bs.ByteStream.ByteStreamBase
    {
        public override async Task Read(Bs.ReadRequest request, IServerStreamWriter<Bs.ReadResponse> responseStream, ServerCallContext context)
        {
            if (!server.Blobs.TryGetValue(FakeServer.DigestOf(request.ResourceName), out var bytes))
            {
                throw new RpcException(new Status(StatusCode.NotFound, "no blob"));
            }

            if (request.ResourceName.Contains("/compressed-blobs/zstd/", StringComparison.Ordinal) ||
                request.ResourceName.StartsWith("compressed-blobs/zstd/", StringComparison.Ordinal))
            {
                server.CompressedReads++;
                bytes = server.CompressedPayload ?? Zstd.Compress(bytes);
                if (server.CorruptCompressedReads)
                {
                    bytes[bytes.Length / 2] ^= 0xFF;
                }
            }

            foreach (var chunk in bytes.Chunk(ReapiClient.ChunkSize))
            {
                await responseStream.WriteAsync(new Bs.ReadResponse { Data = ByteString.CopyFrom(chunk) });
            }
        }

        public override async Task<Bs.WriteResponse> Write(IAsyncStreamReader<Bs.WriteRequest> requestStream, ServerCallContext context)
        {
            var data = new List<byte>();
            var resource = "";
            await foreach (var request in requestStream.ReadAllAsync())
            {
                resource = request.ResourceName.Length > 0 ? request.ResourceName : resource;
                Assert.Equal(data.Count, request.WriteOffset);
                data.AddRange(request.Data);
                if (server.EarlyAnswer is { } answer)
                {
                    return answer.StatusCode == StatusCode.OK ? new Bs.WriteResponse { CommittedSize = -1 } : throw new RpcException(answer);
                }
            }

            server.ByteStreamWrites++;
            server.LastWriteResource = resource;
            if (server.Committed is { } committed)
            {
                return new Bs.WriteResponse { CommittedSize = committed };
            }

            var digest = FakeServer.DigestOf(resource);
            if (resource.Contains("/compressed-blobs/zstd/", StringComparison.Ordinal))
            {
                server.CompressedWrites++;
                var plain = Zstd.Decompress([.. data]);
                if (Digest.Of(plain) != digest)
                {
                    throw new RpcException(new Status(StatusCode.InvalidArgument, "the data does not match its digest"));
                }

                server.Blobs[digest] = plain;
                return new Bs.WriteResponse { CommittedSize = data.Count };
            }

            server.Blobs[digest] = [.. data];
            return new Bs.WriteResponse { CommittedSize = data.Count };
        }
    }
}

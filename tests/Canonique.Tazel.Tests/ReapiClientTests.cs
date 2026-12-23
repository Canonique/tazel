// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.LibZstd;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Canonique.Tazel.Cache;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Common;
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

    /// <summary>The state the fake services share.</summary>
    internal sealed class FakeServer
    {
        public long BatchLimit { get; } = 64 * 1024;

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

        public string LastInstance { get; set; } = "";

        public string LastWriteResource { get; set; } = "";

        public bool LastSkipCacheLookup { get; set; }

        public bool EndExecuteEarly { get; set; }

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
            reply.MissingBlobDigests.AddRange(request.BlobDigests.Where(digest => !server.Blobs.ContainsKey(Digest.From(digest))));
            return Task.FromResult(reply);
        }

        public override Task<Re.BatchUpdateBlobsResponse> BatchUpdateBlobs(Re.BatchUpdateBlobsRequest request, ServerCallContext context)
        {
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
            await responseStream.WriteAsync(Done());
        }

        private Lro.Operation Done()
        {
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
            }

            server.ByteStreamWrites++;
            server.LastWriteResource = resource;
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

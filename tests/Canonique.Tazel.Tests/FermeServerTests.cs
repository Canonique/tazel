// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.FermeDeCompilation;
using Canonique.Tazel.FermeDeCompilation.Server;
using Canonique.Tazel.Reapi;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Xunit;
using Bs = Google.Bytestream;
using Re = Build.Bazel.Remote.Execution.V2;

namespace Canonique.Tazel.Tests;

/// <summary>The cache server of the Ferme de Compilation (#148), asked by Tazel's own client and by hand.</summary>
public sealed class FermeServerTests : IAsyncDisposable
{
    private const int Batch = 4096;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "tazel-tests", Guid.NewGuid().ToString("N"));
    private FermeStore? _store;
    private WebApplication? _app;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private TokenFile Tokens => new(Path.Combine(_root, "tokens"));

    public async ValueTask DisposeAsync()
    {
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
    public async Task TazelsClientStoresAndReadsBlobsOfAnySize()
    {
        await StartAsync(Scopes.CacheRead | Scopes.CacheWrite);
        using var client = Client();
        var capabilities = await client.CapabilitiesAsync(Cancel);
        Assert.True(capabilities is { HasCache: true, CacheTakesSha256: true, UpdateEnabled: true, HasExecution: false, MaxBatchTotalSize: Batch });

        // One that goes in a batch, one just too large for it, and one of several pieces.
        var blobs = new[] { 10, Batch, 300_000 }.Select(size => Blob.Of(Enumerable.Range(0, size).Select(i => (byte)(i * 7)).ToArray())).ToList();
        Assert.Equal(3, (await client.FindMissingAsync(blobs.Select(blob => blob.Digest), Cancel)).Count);
        Assert.Null(await client.ReadAsync(blobs[0].Digest, Cancel));
        Assert.Null(await client.ReadAsync(blobs[2].Digest, Cancel));

        await client.UploadAsync(blobs, Cancel);
        await client.UploadAsync(blobs, Cancel);
        Assert.Empty(await client.FindMissingAsync(blobs.Select(blob => blob.Digest), Cancel));
        foreach (var blob in blobs)
        {
            Assert.Equal(blob.Bytes, await client.ReadAsync(blob.Digest, Cancel));
        }
    }

    [Fact]
    public async Task AResultIsStoredWithItsBlobsOnly()
    {
        await StartAsync(Scopes.CacheRead | Scopes.CacheWrite);
        using var client = Client();
        var (action, output, printed) = (Digest.Of("action"u8), Blob.Of("output"u8.ToArray()), Blob.Of("printed"u8.ToArray()));
        var result = new Re.ActionResult { StdoutDigest = printed.Digest.ToMessage(), StdoutRaw = ByteString.CopyFromUtf8("printed") };
        result.OutputFiles.Add(new Re.OutputFile { Path = "out", Digest = output.Digest.ToMessage() });
        Assert.Null(await client.GetActionResultAsync(action, Cancel));

        await client.UploadAsync([output], Cancel);
        var refused = await Assert.ThrowsAsync<GrpcException>(() => client.UpdateActionResultAsync(action, result.ToByteArray(), Cancel));
        Assert.Equal(GrpcStatusCode.FailedPrecondition, refused.Code);
        Assert.Contains(printed.Digest.Hash, refused.Message, StringComparison.Ordinal);

        await client.UploadAsync([printed], Cancel);
        await client.UpdateActionResultAsync(action, result.ToByteArray(), Cancel);
        Assert.Equal(result.ToByteArray(), await client.GetActionResultAsync(action, Cancel));
    }

    [Fact]
    public async Task TheFilesOfAnOutputDirectoryBelongToTheResult()
    {
        await StartAsync(Scopes.CacheRead | Scopes.CacheWrite);
        using var client = Client();
        var (top, deep) = (Blob.Of("top"u8.ToArray()), Blob.Of("deep"u8.ToArray()));
        var child = new Re.Directory();
        child.Files.Add(new Re.FileNode { Name = "deep", Digest = deep.Digest.ToMessage() });
        var tree = new Re.Tree { Root = new Re.Directory() };
        tree.Root.Files.Add(new Re.FileNode { Name = "top", Digest = top.Digest.ToMessage() });
        tree.Root.Directories.Add(new Re.DirectoryNode { Name = "child", Digest = Digest.Of(child.ToByteArray()).ToMessage() });
        tree.Children.Add(child);
        var treeBlob = Blob.Of(tree.ToByteArray());
        var action = Digest.Of("action"u8);
        var result = new Re.ActionResult();
        result.OutputDirectories.Add(new Re.OutputDirectory { Path = "dir", TreeDigest = treeBlob.Digest.ToMessage() });

        async Task<GrpcException> RefusedAsync() =>
            await Assert.ThrowsAsync<GrpcException>(() => client.UpdateActionResultAsync(action, result.ToByteArray(), Cancel));
        Assert.Contains(treeBlob.Digest.Hash, (await RefusedAsync()).Message, StringComparison.Ordinal);
        await client.UploadAsync([treeBlob, top], Cancel);
        Assert.Contains(deep.Digest.Hash, (await RefusedAsync()).Message, StringComparison.Ordinal);
        await client.UploadAsync([deep], Cancel);
        await client.UpdateActionResultAsync(action, result.ToByteArray(), Cancel);

        // One file of it is gone: so is the result.
        File.Delete(Path.Combine(_root, "cas", deep.Digest.Hash[..2], deep.Digest.Hash[2..]));
        Assert.Null(await client.GetActionResultAsync(action, Cancel));

        // What is no Tree, one that is too large to look into, and none.
        await client.UploadAsync([top], Cancel);
        foreach (var wrong in new[] { top.Digest.ToMessage(), new Digest(top.Digest.Hash, 65L << 20).ToMessage(), null })
        {
            result.OutputDirectories[0].TreeDigest = wrong;
            Assert.Equal(GrpcStatusCode.InvalidArgument, (await RefusedAsync()).Code);
        }
    }

    [Fact]
    public async Task ATokenGivesWhatItsScopesSay()
    {
        await StartAsync();
        var reader = Tokens.Create("reader", Scopes.CacheRead, DateTimeOffset.UnixEpoch);
        var writer = Tokens.Create("ci", Scopes.CacheRead | Scopes.CacheWrite, DateTimeOffset.UnixEpoch);
        var blob = Blob.Of("blob"u8.ToArray());
        using var nobody = Client();
        using var wrong = Client("tzferme_wrong");
        using var reading = Client(reader);
        using var writing = Client(writer);

        Assert.Equal(GrpcStatusCode.Unauthenticated, await CodeAsync(() => nobody.CapabilitiesAsync(Cancel)));
        Assert.Equal(GrpcStatusCode.Unauthenticated, await CodeAsync(() => wrong.CapabilitiesAsync(Cancel)));
        Assert.False((await reading.CapabilitiesAsync(Cancel)).UpdateEnabled);
        Assert.True((await writing.CapabilitiesAsync(Cancel)).UpdateEnabled);
        Assert.Equal(GrpcStatusCode.PermissionDenied, await CodeAsync(() => reading.UploadAsync([blob], Cancel)));
        Assert.Equal(GrpcStatusCode.PermissionDenied,
            await CodeAsync(() => reading.UpdateActionResultAsync(blob.Digest, new Re.ActionResult().ToByteArray(), Cancel)));
        await writing.UploadAsync([blob], Cancel);
        Assert.Equal(blob.Bytes, await reading.ReadAsync(blob.Digest, Cancel));

        // Revoked while the server runs.
        Assert.True(Tokens.Revoke("reader"));
        Assert.Equal(GrpcStatusCode.Unauthenticated, await CodeAsync(() => reading.ReadAsync(blob.Digest, Cancel)));

        // A file that cannot be read lets nobody in.
        await File.AppendAllTextAsync(Path.Combine(_root, "tokens"), "nonsense\n", Cancel);
        Assert.Equal(GrpcStatusCode.Unavailable, await CodeAsync(() => writing.ReadAsync(blob.Digest, Cancel)));
    }

    [Fact]
    public async Task ATokenThatMayOnlyWriteStoresAndReadsNothing()
    {
        await StartAsync();
        using var client = Client(Tokens.Create("ci", Scopes.CacheWrite, DateTimeOffset.UnixEpoch));
        var blob = Blob.Of("blob"u8.ToArray());
        Assert.True((await client.CapabilitiesAsync(Cancel)).UpdateEnabled);
        Assert.Single(await client.FindMissingAsync([blob.Digest], Cancel));
        await client.UploadAsync([blob], Cancel);
        Assert.Empty(await client.FindMissingAsync([blob.Digest], Cancel));
        await client.UpdateActionResultAsync(blob.Digest, new Re.ActionResult().ToByteArray(), Cancel);
        Assert.Equal(GrpcStatusCode.PermissionDenied, await CodeAsync(() => client.ReadAsync(blob.Digest, Cancel)));
        Assert.Equal(GrpcStatusCode.PermissionDenied, await CodeAsync(() => client.GetActionResultAsync(blob.Digest, Cancel)));
    }

    [Fact]
    public void ATokenInPlaceOfAnotherIsSeenWhateverTheTimeOfTheFile()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "tokens");
        var server = Tokens;
        var old = Tokens.Create("ci", Scopes.CacheRead, DateTimeOffset.UnixEpoch);
        var (time, length) = (File.GetLastWriteTimeUtc(path), new FileInfo(path).Length);
        Assert.Equal(Scopes.CacheRead, server.ScopesOf(old));

        Assert.True(Tokens.Revoke("ci"));
        var next = Tokens.Create("ci", Scopes.CacheRead, DateTimeOffset.UnixEpoch);
        File.SetLastWriteTimeUtc(path, time);
        Assert.Equal(length, new FileInfo(path).Length);
        Assert.Equal((Scopes.None, Scopes.CacheRead), (server.ScopesOf(old), server.ScopesOf(next)));
    }

    [Fact]
    public async Task WhoMayReadWithoutATokenMayNotWrite()
    {
        await StartAsync(Scopes.CacheRead);
        var writer = Tokens.Create("ci", Scopes.CacheWrite, DateTimeOffset.UnixEpoch);
        using var nobody = Client();
        using var wrong = Client("tzferme_wrong");
        using var writing = Client(writer);
        Assert.False((await nobody.CapabilitiesAsync(Cancel)).UpdateEnabled);
        Assert.Equal(GrpcStatusCode.PermissionDenied, await CodeAsync(() => nobody.UploadAsync([Blob.Of([1])], Cancel)));
        Assert.Equal(GrpcStatusCode.Unauthenticated, await CodeAsync(() => wrong.CapabilitiesAsync(Cancel)));
        await writing.UploadAsync([Blob.Of([1])], Cancel);
    }

    [Fact]
    public async Task WhatIsNotOfferedIsRefusedWhateverTheToken()
    {
        await StartAsync(Scopes.CacheRead | Scopes.CacheWrite);
        using var channel = Channel();
        var storage = new Re.ContentAddressableStorage.ContentAddressableStorageClient(channel.Invoker);
        var digest = Digest.Of("x"u8).ToMessage();
        Assert.Equal(StatusCode.Unimplemented, await RawAsync(storage.SplitBlobAsync(new Re.SplitBlobRequest { BlobDigest = digest }, cancellationToken: Cancel).ResponseAsync));
        using var tree = storage.GetTree(new Re.GetTreeRequest { RootDigest = digest }, cancellationToken: Cancel);
        Assert.Equal(StatusCode.Unimplemented, await RawAsync(tree.ResponseStream.MoveNext(Cancel)));
    }

    [Fact]
    public async Task RequestsForAnotherInstanceOrDigestFunctionAreRefused()
    {
        await StartAsync(Scopes.CacheRead | Scopes.CacheWrite, settings => settings with { Instance = "main/linux" });
        using var here = new ReapiClient(Channel(), "main/linux");
        using var elsewhere = new ReapiClient(Channel(), "other");
        var large = Blob.Of(new byte[Batch * 2]);
        await here.UploadAsync([large], Cancel);
        Assert.Equal(large.Bytes, await here.ReadAsync(large.Digest, Cancel));
        Assert.Equal(GrpcStatusCode.NotFound, await CodeAsync(() => elsewhere.CapabilitiesAsync(Cancel)));

        using var channel = Channel();
        var storage = new Re.ContentAddressableStorage.ContentAddressableStorageClient(channel.Invoker);
        Assert.Equal(StatusCode.InvalidArgument, await RawAsync(storage.FindMissingBlobsAsync(
            new Re.FindMissingBlobsRequest { InstanceName = "main/linux", DigestFunction = Re.DigestFunction.Types.Value.Sha512 }, cancellationToken: Cancel).ResponseAsync));
        var bytes = new Bs.ByteStream.ByteStreamClient(channel.Invoker);
        using var read = bytes.Read(new Bs.ReadRequest { ResourceName = $"blobs/{large.Digest}" }, cancellationToken: Cancel);
        Assert.Equal(StatusCode.NotFound, await RawAsync(read.ResponseStream.MoveNext(Cancel)));
    }

    [Fact]
    public async Task OneWrongBlobOfABatchKeepsNoOtherOut()
    {
        await StartAsync(Scopes.CacheRead | Scopes.CacheWrite);
        using var channel = Channel();
        var storage = new Re.ContentAddressableStorage.ContentAddressableStorageClient(channel.Invoker);
        var (good, bad) = (Digest.Of("good"u8), Digest.Of("bad"u8));
        var request = new Re.BatchUpdateBlobsRequest();
        void Add(Re.Digest digest, string data, Re.Compressor.Types.Value compressor = Re.Compressor.Types.Value.Identity) =>
            request.Requests.Add(new Re.BatchUpdateBlobsRequest.Types.Request { Digest = digest, Data = ByteString.CopyFromUtf8(data), Compressor = compressor });
        Add(good.ToMessage(), "good");
        Add(bad.ToMessage(), "BAD");
        Add(bad.ToMessage(), "bad", Re.Compressor.Types.Value.Zstd);
        Add(new Re.Digest { Hash = "../../etc/passwd", SizeBytes = 3 }, "bad");
        var stored = await storage.BatchUpdateBlobsAsync(request, cancellationToken: Cancel);
        Assert.Equal([0, 3, 3, 3], stored.Responses.Select(response => response.Status.Code));

        var ask = new Re.BatchReadBlobsRequest();
        ask.Digests.AddRange([good.ToMessage(), bad.ToMessage(), Digest.Empty.ToMessage()]);
        var read = await storage.BatchReadBlobsAsync(ask, cancellationToken: Cancel);
        Assert.Equal([0, 5, 0], read.Responses.Select(response => response.Status.Code));
        Assert.Equal("good", read.Responses[0].Data.ToStringUtf8());

        // Larger than a batch may be, by what is sent and by what is asked for.
        request.Requests.Clear();
        Add(good.ToMessage(), new string('x', Batch + 1));
        Assert.Equal(StatusCode.InvalidArgument, await RawAsync(storage.BatchUpdateBlobsAsync(request, cancellationToken: Cancel).ResponseAsync));
        ask.Digests.Clear();
        ask.Digests.AddRange([new Digest(good.Hash, long.MaxValue).ToMessage(), new Digest(bad.Hash, long.MaxValue).ToMessage()]);
        Assert.Equal(StatusCode.InvalidArgument, await RawAsync(storage.BatchReadBlobsAsync(ask, cancellationToken: Cancel).ResponseAsync));
    }

    [Fact]
    public async Task ABlobIsReadFromAnyOffsetUpToALimit()
    {
        await StartAsync(Scopes.CacheRead | Scopes.CacheWrite);
        using var channel = Channel();
        var bytes = new Bs.ByteStream.ByteStreamClient(channel.Invoker);
        var digest = Digest.Of("0123456789"u8);
        using (var client = Client())
        {
            await client.UploadAsync([Blob.Of("0123456789"u8.ToArray())], Cancel);
        }

        async Task<string> ReadAsync(long offset, long limit, string? name = null)
        {
            using var call = bytes.Read(new Bs.ReadRequest { ResourceName = name ?? $"blobs/{digest}", ReadOffset = offset, ReadLimit = limit }, cancellationToken: Cancel);
            var text = new StringBuilder();
            await foreach (var part in call.ResponseStream.ReadAllAsync(Cancel))
            {
                text.Append(part.Data.ToStringUtf8());
            }

            return text.ToString();
        }

        Assert.Equal("0123456789", await ReadAsync(0, 0));
        Assert.Equal("345", await ReadAsync(3, 3));
        Assert.Equal("89", await ReadAsync(8, 100));
        Assert.Equal("", await ReadAsync(10, 0));
        Assert.Equal(StatusCode.OutOfRange, await RawAsync(ReadAsync(11, 0)));
        Assert.Equal(StatusCode.OutOfRange, await RawAsync(ReadAsync(-1, 0)));
        Assert.Equal(StatusCode.InvalidArgument, await RawAsync(ReadAsync(0, -1)));
        foreach (var name in new[] { "", "blobs", $"blobs/{digest}/more", $"compressed-blobs/brotli/{digest}", $"compressed-blobs/identity/{digest}", $"compressed-blobs/{digest}", $"blobs/{digest.Hash}/+10", $"blobs/{digest.Hash}/-1", "blobs/../10" })
        {
            Assert.Equal(StatusCode.InvalidArgument, await RawAsync(ReadAsync(0, 0, name)));
        }

        // Damaged on the disk: what is wrong is not sent as if it were right, and then it is gone.
        await File.WriteAllTextAsync(Path.Combine(_root, "cas", digest.Hash[..2], digest.Hash[2..]), "012345678X", Cancel);
        Assert.Equal(StatusCode.DataLoss, await RawAsync(ReadAsync(0, 0)));
        Assert.Equal(StatusCode.NotFound, await RawAsync(ReadAsync(0, 0)));
    }

    [Fact]
    public async Task AnUploadIsTakenWholeOrNotAtAll()
    {
        await StartAsync(Scopes.CacheRead | Scopes.CacheWrite);
        using var channel = Channel();
        var bytes = new Bs.ByteStream.ByteStreamClient(channel.Invoker);
        var digest = Digest.Of("0123456789"u8);
        var name = $"uploads/{Guid.NewGuid()}/blobs/{digest}";
        Bs.WriteRequest Part(string data, long offset, bool last = false, string? resource = null) =>
            new() { ResourceName = resource ?? name, Data = ByteString.CopyFromUtf8(data), WriteOffset = offset, FinishWrite = last };

        async Task<long> WriteAsync(params Bs.WriteRequest[] parts)
        {
            using var call = bytes.Write(cancellationToken: Cancel);
            foreach (var part in parts)
            {
                await call.RequestStream.WriteAsync(part, Cancel);
            }

            await call.RequestStream.CompleteAsync();
            return (await call.ResponseAsync).CommittedSize;
        }

        async Task RefusedAsync(StatusCode code, params Bs.WriteRequest[] parts)
        {
            Assert.Equal(code, await RawAsync(WriteAsync(parts)));
            Assert.Equal(StatusCode.NotFound, await RawAsync(bytes.QueryWriteStatusAsync(new Bs.QueryWriteStatusRequest { ResourceName = name }, cancellationToken: Cancel).ResponseAsync));
        }

        await RefusedAsync(StatusCode.InvalidArgument);
        await RefusedAsync(StatusCode.InvalidArgument, Part("01234", 0));
        await RefusedAsync(StatusCode.InvalidArgument, Part("01234", 0), Part("56789", 6, last: true));
        await RefusedAsync(StatusCode.InvalidArgument, Part("01234", 0), Part("56789", 5, last: true, resource: name + "0"));
        await RefusedAsync(StatusCode.InvalidArgument, Part("01234", 0), Part("5678X", 5, last: true));
        await RefusedAsync(StatusCode.InvalidArgument, Part("01234", 0, last: true));
        await RefusedAsync(StatusCode.InvalidArgument, Part("01234567890", 0));
        await RefusedAsync(StatusCode.InvalidArgument, Part("0123456789", 0, last: true, resource: $"blobs/{digest}"));
        await RefusedAsync(StatusCode.InvalidArgument, Part("0", 0, last: true, resource: $"uploads/id/blobs/{digest.Hash}/{long.MaxValue}"));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_root, "uploads")));

        // The name need not come again, and may have more to read after the size.
        Assert.Equal(10, await WriteAsync(Part("01234", 0, resource: name + "/main.o"), Part("56789", 5, last: true, resource: "")));
        var status = await bytes.QueryWriteStatusAsync(new Bs.QueryWriteStatusRequest { ResourceName = name }, cancellationToken: Cancel);
        Assert.True(status is { Complete: true, CommittedSize: 10 });
    }

    [Fact]
    public async Task AnUploadThatSaysNothingAnyMoreEnds()
    {
        await StartAsync(Scopes.CacheRead | Scopes.CacheWrite, settings => settings with { UploadIdle = TimeSpan.FromMilliseconds(300) });
        using var channel = Channel();
        using var call = new Bs.ByteStream.ByteStreamClient(channel.Invoker).Write(cancellationToken: Cancel);
        await call.RequestStream.WriteAsync(new Bs.WriteRequest
        {
            ResourceName = $"uploads/id/blobs/{Digest.Of("0123456789"u8)}",
            Data = ByteString.CopyFromUtf8("01234"),
        }, Cancel);
        Assert.Equal(StatusCode.DeadlineExceeded, await RawAsync(call.ResponseAsync));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_root, "uploads")));
    }

    [Fact]
    public async Task AFullStoreSaysSo()
    {
        await StartAsync(Scopes.CacheRead | Scopes.CacheWrite, max: 100);
        using var client = Client();
        Assert.Equal(GrpcStatusCode.ResourceExhausted, await CodeAsync(() => client.UploadAsync([Blob.Of(new byte[101])], Cancel)));
        Assert.Equal(GrpcStatusCode.ResourceExhausted, await CodeAsync(() => client.UploadAsync([Blob.Of(new byte[Batch * 2])], Cancel)));
    }

    [Fact]
    public void TokensAreKeptByTheirHashOnly()
    {
        Directory.CreateDirectory(_root);
        var token = Tokens.Create("ci", Scopes.CacheRead | Scopes.CacheWrite, new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.FromHours(3)));
        Assert.StartsWith(TokenFile.Prefix, token, StringComparison.Ordinal);
        Assert.Equal(TokenFile.Prefix.Length + 64, token.Length);
        var path = Path.Combine(_root, "tokens");
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        Assert.Equal($"{hash} cache-read,cache-write 2026-12-22T09:00:00.0000000+00:00 ci\n", File.ReadAllText(path));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        }

        Assert.NotEqual(token, Tokens.Create("other", Scopes.CacheRead, DateTimeOffset.UnixEpoch));
        Assert.Equal(["ci", "other"], Tokens.Read().Select(entry => entry.Name));
        foreach (var name in new[] { "ci", "", "a b", "a\nb", new string('a', 65) })
        {
            Assert.Throws<SettingException>(() => Tokens.Create(name, Scopes.CacheRead, DateTimeOffset.UnixEpoch));
        }

        Assert.Throws<SettingException>(() => Tokens.Create("none", Scopes.None, DateTimeOffset.UnixEpoch));
        Assert.False(Tokens.Revoke("nobody"));
        Assert.True(Tokens.Revoke("ci"));
        Assert.Equal(Scopes.None, Tokens.ScopesOf(token));
        Assert.Null(TokenFile.ParseScopes("cache-read,all"));
        Assert.Equal(["tokens", "tokens.lock"], Directory.EnumerateFiles(_root).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    private async Task StartAsync(Scopes anonymous = Scopes.None, Func<FermeSettings, FermeSettings>? change = null, long max = 1 << 24)
    {
        var settings = new FermeSettings { Directory = _root, Limits = new StoreLimits(max, 1 << 22, 0), Anonymous = anonymous, MaxBatchBytes = Batch };
        settings = change?.Invoke(settings) ?? settings;
        _store = FermeStore.Open(_root, settings.Limits);
        _app = FermeServer.Create(settings, _store, web => web.UseTestServer());
        await _app.StartAsync(Cancel);
    }

    private Reapi.GrpcChannel Channel(string? token = null) =>
        Reapi.GrpcChannel.For(new Uri("grpcs://ferme.example.com"), token, handler: _app!.GetTestServer().CreateHandler());

    private ReapiClient Client(string? token = null) => new(Channel(token), "");

    private static async Task<GrpcStatusCode> CodeAsync(Func<Task> call) => (await Assert.ThrowsAsync<GrpcException>(call)).Code;

    private static async Task<StatusCode> RawAsync(Task call) => (await Assert.ThrowsAsync<RpcException>(() => call)).StatusCode;
}

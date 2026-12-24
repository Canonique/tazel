// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.LibZstd;
using Canonique.Tazel.FermeDeCompilation;
using Canonique.Tazel.FermeDeCompilation.Server;
using Canonique.Tazel.Reapi;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Bs = Google.Bytestream;
using Re = Build.Bazel.Remote.Execution.V2;

namespace Canonique.Tazel.Tests;

/// <summary><c>compressed-blobs/zstd/</c> of the Ferme de Compilation (#148), asked by Tazel's own client and by hand.</summary>
public sealed class FermeCompressionTests : IAsyncDisposable
{
    private const int Batch = 4096;
    private const Scopes ReadWrite = Scopes.CacheRead | Scopes.CacheWrite;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "tazel-tests", Guid.NewGuid().ToString("N"));
    private FermeStore? _store;
    private WebApplication? _app;
    private bool _overSocket;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private TokenFile Tokens => new(Path.Combine(_root, "tokens"));

    private UploadWindows Windows => _app!.Services.GetRequiredService<UploadWindows>();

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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TazelsClientSendsAndTakesBlobsBothWays(bool compression)
    {
        await StartAsync();
        using var client = new ReapiClient(Channel(), "") { Compression = compression };
        var capabilities = await client.CapabilitiesAsync(Cancel);
        Assert.Equal([ServerCapabilities.Zstd], capabilities.Compressors);

        // None, one for a batch, and ones of one and of many messages, which compress well and not at all.
        var blobs = new[] { Blob.Of([]), Blob.Of(Text(100)), Blob.Of(Text(Batch * 2)), Blob.Of(Text(3_000_000)), Blob.Of(Noise(3_000_000)) };
        await client.UploadAsync(blobs, Cancel);
        Assert.Empty(await client.FindMissingAsync(blobs.Select(blob => blob.Digest), Cancel));
        foreach (var blob in blobs)
        {
            Assert.Equal(blob.Bytes, await client.ReadAsync(blob.Digest, Cancel));
        }

        // Kept as they are.
        var large = blobs[3];
        Assert.Equal(large.Bytes, await File.ReadAllBytesAsync(FileOf(large.Digest), Cancel));
    }

    [Fact]
    public async Task TazelsClientSpeaksTheInstanceOfTheServer()
    {
        await StartAsync(change: settings => settings with { Instance = "main/linux" });
        using var client = new ReapiClient(Channel(), "main/linux");
        var blob = Blob.Of(Text(100_000));
        await client.UploadAsync([blob], Cancel);
        Assert.Equal(blob.Bytes, await client.ReadAsync(blob.Digest, Cancel));

        using var channel = Channel();
        var bytes = new Bs.ByteStream.ByteStreamClient(channel.Invoker);
        Assert.Equal(StatusCode.NotFound, await RawAsync(ReadAsync(bytes, $"compressed-blobs/zstd/{blob.Digest}")));
        Assert.Equal(StatusCode.NotFound, await RawAsync(WriteAsync(bytes, Upload(blob.Digest), [Zstd.Compress(blob.Bytes!)])));
    }

    [Fact]
    public async Task ACompressedReadStartsAtAnOffsetInTheBlobAsItIs()
    {
        await StartAsync();
        var blob = Noise(1_000_000);
        var digest = await StoreAsync(blob);
        using var channel = Channel();
        var bytes = new Bs.ByteStream.ByteStreamClient(channel.Invoker);
        var name = $"compressed-blobs/zstd/{digest}";

        foreach (var offset in new[] { 0, 3, 999_999, 1_000_000 })
        {
            var pieces = await ReadAsync(bytes, name, offset);
            Assert.Equal(blob[offset..], Zstd.Decompress(Join(pieces)));
            Assert.All(pieces, piece => Assert.InRange(piece.Length, 1, 64 * 1024));
        }

        // Sent as it is read: a large one comes in many messages.
        Assert.True((await ReadAsync(bytes, name)).Count > 10);

        // The empty blob is a frame too.
        var empty = Join(await ReadAsync(bytes, $"compressed-blobs/zstd/{Digest.Empty}"));
        Assert.NotEmpty(empty);
        Assert.Empty(Zstd.Decompress(empty));

        Assert.Equal(StatusCode.OutOfRange, await RawAsync(ReadAsync(bytes, name, 1_000_001)));
        Assert.Equal(StatusCode.OutOfRange, await RawAsync(ReadAsync(bytes, name, -1)));
        Assert.Equal(StatusCode.InvalidArgument, await RawAsync(ReadAsync(bytes, name, limit: 1)));
        Assert.Equal(StatusCode.InvalidArgument, await RawAsync(ReadAsync(bytes, name, limit: -1)));
        Assert.Equal(StatusCode.NotFound, await RawAsync(ReadAsync(bytes, $"compressed-blobs/zstd/{Digest.Of("absent"u8)}")));
        foreach (var wrong in new[]
        {
            $"compressed-blobs/ZSTD/{digest}", $"compressed-blobs/deflate/{digest}", $"compressed-blobs/zstd/{digest}/more",
            $"compressed-blobs/zstd/{digest.Hash}", "compressed-blobs/zstd", "compressed-blobs",
        })
        {
            Assert.Equal(StatusCode.InvalidArgument, await RawAsync(ReadAsync(bytes, wrong)));
        }

        foreach (var wrong in new[] { $"uploads/{Guid.NewGuid()}/compressed-blobs/brotli/{digest}", "uploads/id/compressed-blobs/zstd", "uploads/id" })
        {
            Assert.Equal(StatusCode.InvalidArgument, await RawAsync(WriteAsync(bytes, wrong, [[1]])));
        }
    }

    [Fact]
    public async Task ADamagedBlobNeverComesAsAWholeFrame()
    {
        await StartAsync();
        var blob = Noise(1 << 20);
        var digest = await StoreAsync(blob);
        Damage(digest);

        using var channel = Channel();
        var bytes = new Bs.ByteStream.ByteStreamClient(channel.Invoker);
        var pieces = new List<byte[]>();
        Assert.Equal(StatusCode.DataLoss, await RawAsync(ReadAsync(bytes, $"compressed-blobs/zstd/{digest}", into: pieces)));
        Assert.NotEmpty(pieces);
        Assert.Throws<ZstdException>(() => Zstd.Decompress(Join(pieces)));
        Assert.Equal(StatusCode.NotFound, await RawAsync(ReadAsync(bytes, $"compressed-blobs/zstd/{digest}")));
    }

    [Fact]
    public async Task NothingIsSentAfterAReadFailsOrIsCanceled()
    {
        await StartAsync();
        var blob = Noise(1 << 20);
        var digest = await StoreAsync(blob);

        // Canceled after the first piece: nothing more of the blob is compressed for anyone.
        using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(Cancel))
        {
            var sent = 0;
            await using var reader = _store!.OpenRead(Stored(digest))!;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CompressedBlobs.CompressAsync(reader, async _ =>
            {
                cancel.Token.ThrowIfCancellationRequested();
                sent++;
                await cancel.CancelAsync();
            }, cancel.Token));
            Assert.Equal(1, sent);
        }

        // Found damaged at its end: not one piece follows that, not even what the compressor still held.
        Damage(digest);
        await using var damaged = _store!.OpenRead(Stored(digest))!;
        var afterwards = 0;
        var error = await Assert.ThrowsAsync<StoreException>(() => CompressedBlobs.CompressAsync(damaged, _ =>
        {
            afterwards += _store.Statistics.Blobs == 0 ? 1 : 0;
            return Task.CompletedTask;
        }, Cancel));
        Assert.Equal((StoreRefusal.Damaged, 0), (error.Refusal, afterwards));
    }

    [Fact]
    public async Task ACompressedUploadCountsTheCompressedBytes()
    {
        await StartAsync();
        using var channel = Channel();
        var bytes = new Bs.ByteStream.ByteStreamClient(channel.Invoker);
        var blob = Text(100_000);
        var digest = Digest.Of(blob);
        var frame = Zstd.Compress(blob);
        Assert.True(frame.Length < blob.Length / 2);
        var name = Upload(digest);

        Assert.Equal(frame.Length, await WriteAsync(bytes, name + "/main.o", [frame[..10], [], frame[10..20], frame[20..]]));
        var read = await ReadAsync(bytes, $"blobs/{digest}");
        Assert.Equal(blob, Join(read));

        // It is here now, and what brought it is not known any more.
        var status = await bytes.QueryWriteStatusAsync(new Bs.QueryWriteStatusRequest { ResourceName = name }, cancellationToken: Cancel);
        Assert.Equal((true, -1), (status.Complete, status.CommittedSize));
        status = await bytes.QueryWriteStatusAsync(
            new Bs.QueryWriteStatusRequest { ResourceName = $"uploads/id/blobs/{digest}" }, cancellationToken: Cancel);
        Assert.Equal((true, digest.Size), (status.Complete, status.CommittedSize));

        // Frames one after another, and ones that hold nothing, are one stream.
        var other = Noise(300_000);
        byte[][] frames = [Zstd.Compress(other[..1000]), Skippable(100), Zstd.Compress(other[1000..]), Zstd.Compress(Array.Empty<byte>()), Skippable(0)];
        Assert.Equal(frames.Sum(part => part.Length), await WriteAsync(bytes, Upload(Digest.Of(other)), frames));
        Assert.Equal(other, Join(await ReadAsync(bytes, $"blobs/{Digest.Of(other)}")));
    }

    [Fact]
    public async Task ACompressedUploadOfABlobThatIsHereSaysSo()
    {
        await StartAsync();
        var digest = await StoreAsync(Text(100_000));
        using var channel = Channel();
        var bytes = new Bs.ByteStream.ByteStreamClient(channel.Invoker);

        // What comes is read and dropped, not decompressed: -1 is what the API has a compressed upload say then.
        Assert.Equal(-1, await WriteAsync(bytes, Upload(digest), ["not"u8.ToArray(), "zstd"u8.ToArray()]));

        // No more is read than an upload of this blob could bring: the answer comes while the client still sends.
        var name = Upload(digest);
        var endless = Enumerable.Range(0, 1000).Select(i => new Bs.WriteRequest
        {
            ResourceName = name,
            WriteOffset = i * 65536L,
            Data = ByteString.CopyFrom(new byte[65536]),
        });
        Assert.Equal(-1, await SendAsync(bytes, endless));

        // Every store has the empty blob.
        Assert.Equal(-1, await WriteAsync(bytes, Upload(Digest.Empty), [Zstd.Compress(Array.Empty<byte>())]));
        Assert.Equal(1, _store!.Statistics.Blobs);
    }

    [Fact]
    public async Task ACompressedUploadIsTakenWholeOrNotAtAll()
    {
        // Room for the last blob only when nothing of the refused ones is counted against the store.
        var blob = Text(100_000);
        await StartAsync(max: blob.Length);
        using var channel = Channel();
        var bytes = new Bs.ByteStream.ByteStreamClient(channel.Invoker);
        var digest = Digest.Of(blob);
        var frame = Zstd.Compress(blob);
        var name = Upload(digest);
        var half = frame.Length / 2;
        Bs.WriteRequest Part(byte[] data, long offset, bool last = false, string? resource = null) =>
            new() { ResourceName = resource ?? name, Data = ByteString.CopyFrom(data), WriteOffset = offset, FinishWrite = last };

        async Task RefusedAsync(StatusCode code, Task<long> upload, string resource)
        {
            Assert.Equal(code, await RawAsync(upload));
            Assert.Equal(StatusCode.NotFound, await RawAsync(bytes.QueryWriteStatusAsync(
                new Bs.QueryWriteStatusRequest { ResourceName = resource }, cancellationToken: Cancel).ResponseAsync));
            Assert.Equal((0, 0L), (_store!.Statistics.Blobs, _store.Statistics.Bytes));
            Assert.Empty(Directory.EnumerateFiles(Path.Combine(_root, "uploads")));
            Assert.Equal(512, Windows.Statistics.CurrentAvailablePermits);
        }

        Task FramesRefusedAsync(byte[] frames, string? resource = null) =>
            RefusedAsync(StatusCode.InvalidArgument, WriteAsync(bytes, resource ?? name, [frames]), resource ?? name);
        Task PartsRefusedAsync(params Bs.WriteRequest[] parts) => RefusedAsync(StatusCode.InvalidArgument, SendAsync(bytes, parts), name);

        // Resumed, or with offsets of the blob as it is: an upload of this server begins at 0 and counts compressed bytes.
        await PartsRefusedAsync(Part(frame[half..], half, last: true));
        await PartsRefusedAsync(Part(frame[..half], 0), Part(frame[half..], blob.Length / 2, last: true));
        await PartsRefusedAsync(Part(frame[..half], 0), Part(frame[half..], half, last: true, resource: name + "0"));
        await PartsRefusedAsync(Part(frame[..half], 0));
        await PartsRefusedAsync(Part(frame[..half], 0, last: true));

        // No frames, cut ones, ones with something behind them.
        await FramesRefusedAsync("not zstd at all"u8.ToArray());
        await FramesRefusedAsync(frame[..^1]);
        await FramesRefusedAsync(frame[..3]);
        await FramesRefusedAsync([.. frame, 0]);
        await FramesRefusedAsync([.. frame, .. frame[..2]]);
        await FramesRefusedAsync([.. frame, .. Skippable(10)[..12]]);
        var broken = frame.ToArray();
        broken[0] ^= 0xFF;
        await FramesRefusedAsync(broken);

        // Another content, more, less, none, and a name with another size.
        await FramesRefusedAsync(Zstd.Compress([.. blob[..^1], 0]));
        await FramesRefusedAsync([.. frame, .. Zstd.Compress([0])]);
        await FramesRefusedAsync(Zstd.Compress(blob[..^1]));
        await FramesRefusedAsync(Skippable(0));
        await FramesRefusedAsync([]);
        await FramesRefusedAsync(frame, Upload(new Digest(digest.Hash, digest.Size - 1)));
        await FramesRefusedAsync(frame, Upload(new Digest(digest.Hash, digest.Size + 1)));
        // Larger than the store takes.
        await FramesRefusedAsync(frame, Upload(Digest.Of(Noise(blob.Length + 1))));
        Assert.Equal(StatusCode.InvalidArgument, await RawAsync(WriteAsync(bytes, $"uploads/id/compressed-blobs/zstd/{digest.Hash}/{long.MaxValue}", [frame])));

        Assert.Equal(frame.Length, await WriteAsync(bytes, name, [frame]));
        Assert.Equal(1, _store!.Statistics.Blobs);
    }

    [Fact]
    public async Task ACompressedUploadThatSaysNothingAnyMoreEnds()
    {
        await StartAsync(change: settings => settings with { UploadIdle = TimeSpan.FromMilliseconds(500) });
        using var channel = Channel();
        var blob = Text(100_000);
        using var call = new Bs.ByteStream.ByteStreamClient(channel.Invoker).Write(cancellationToken: Cancel);
        await call.RequestStream.WriteAsync(
            new Bs.WriteRequest { ResourceName = Upload(Digest.Of(blob)), Data = ByteString.CopyFrom(Zstd.Compress(blob), 0, 100) }, Cancel);
        Assert.Equal(StatusCode.DeadlineExceeded, await RawAsync(call.ResponseAsync));

        // It keeps neither its room nor its memory.
        await UntilAsync(() => Windows.Statistics.CurrentAvailablePermits == 512);
        Assert.Equal((0, 0L), (_store!.Statistics.Blobs, _store.Statistics.Bytes));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_root, "uploads")));
    }

    [Fact]
    public async Task FramesThatHoldNothingDoNotGoOnForEver()
    {
        await StartAsync();
        using var channel = Channel();
        var bytes = new Bs.ByteStream.ByteStreamClient(channel.Invoker);
        var blob = "blob"u8.ToArray();
        var digest = Digest.Of(blob);
        var nothing = Skippable(64 * 1024);

        // Whole frames after the whole content, far more than this blob could compress to: refused while they come.
        var endless = Enumerable.Repeat(nothing, 64).Prepend(Zstd.Compress(blob));
        var refused = await Assert.ThrowsAsync<RpcException>(() => WriteAsync(bytes, Upload(digest), endless));
        Assert.Equal(StatusCode.InvalidArgument, refused.StatusCode);
        Assert.Contains("compressed bytes", refused.Status.Detail, StringComparison.Ordinal);
        Assert.Equal(0, _store!.Statistics.Blobs);

        // Some are no harm.
        await WriteAsync(bytes, Upload(digest), Enumerable.Repeat(nothing, 4).Prepend(Zstd.Compress(blob)));
        Assert.Equal(1, _store.Statistics.Blobs);
    }

    [Fact]
    public async Task ACompressedUploadCannotAskForAWindowFarAboveItsSize()
    {
        await StartAsync(max: 1 << 26);
        using var channel = Channel();
        var bytes = new Bs.ByteStream.ByteStreamClient(channel.Invoker);

        // 8 MiB, the window every zstd decoder should take (RFC 8878), is taken for a small blob too; twice that is not.
        var small = Text(10_000);
        await RefusedAsync(small, 24);
        await TakenAsync(small, 23);

        // A blob above 8 MiB takes a window up to its own size.
        var large = new byte[(9 << 20) + 1];
        await RefusedAsync(large, 25);
        await TakenAsync(large, 24);

        async Task RefusedAsync(byte[] blob, int windowLog)
        {
            var refused = await Assert.ThrowsAsync<RpcException>(
                () => WriteAsync(bytes, Upload(Digest.Of(blob)), [FrameWithWindow(blob, windowLog)]));
            Assert.Equal(StatusCode.InvalidArgument, refused.StatusCode);
            Assert.Contains("memory", refused.Status.Detail, StringComparison.Ordinal);
        }

        async Task TakenAsync(byte[] blob, int windowLog)
        {
            var frame = FrameWithWindow(blob, windowLog);
            Assert.Equal(frame.Length, await WriteAsync(bytes, Upload(Digest.Of(blob)), [frame]));
        }
    }

    [Fact]
    public async Task AnUploadThatBreaksOffLeavesNothingAndBeginsAnew()
    {
        await StartAsync();
        using var channel = Channel();
        var bytes = new Bs.ByteStream.ByteStreamClient(channel.Invoker);
        var blob = Noise(1_000_000);
        var digest = Digest.Of(blob);
        var frame = Zstd.Compress(blob);
        var name = Upload(digest);

        using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(Cancel))
        {
            using var call = bytes.Write(cancellationToken: cancel.Token);
            await call.RequestStream.WriteAsync(new Bs.WriteRequest { ResourceName = name, Data = ByteString.CopyFrom(frame, 0, 500_000) }, Cancel);
            await UntilAsync(() => Windows.Statistics.CurrentAvailablePermits < 512);
            await cancel.CancelAsync();
        }

        await UntilAsync(() => Windows.Statistics.CurrentAvailablePermits == 512 && !Directory.EnumerateFiles(Path.Combine(_root, "uploads")).Any());
        Assert.Equal(StatusCode.NotFound, await RawAsync(bytes.QueryWriteStatusAsync(
            new Bs.QueryWriteStatusRequest { ResourceName = name }, cancellationToken: Cancel).ResponseAsync));
        Assert.Equal(frame.Length, await WriteAsync(bytes, name, [frame]));
        Assert.Equal(-1, await WriteAsync(bytes, name, [frame]));
    }

    [Fact]
    public async Task OneBlobIsSentByManyAtOnce()
    {
        await StartAsync(socket: true);
        using var compressing = Client();
        using var plain = new ReapiClient(Channel(), "") { Compression = false };
        var blob = Blob.Of(Noise(2_000_000));
        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => (i % 2 == 0 ? compressing : plain).UploadAsync([blob], Cancel)));
        Assert.Equal(1, _store!.Statistics.Blobs);
        Assert.Equal(blob.Bytes, await compressing.ReadAsync(blob.Digest, Cancel));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TazelsClientSendsABlobThatIsHereAgain(bool socket)
    {
        // Answered while it still sends, the client would fail, over a socket only now and then.
        await StartAsync(socket: socket);
        using var client = Client();
        var blob = Blob.Of(Noise(8 << 20));
        for (var i = 0; i < 4; i++)
        {
            await client.UploadAsync([blob], Cancel);
        }
    }

    [Fact]
    public async Task UploadsWaitForMemoryInTurnAndNotEndlessMany()
    {
        // Memory for one small upload at a time, and four that wait.
        await StartAsync(change: settings => settings with { UploadWindowsMiB = 8 });
        using var channel = Channel();
        var bytes = new Bs.ByteStream.ByteStreamClient(channel.Invoker);
        var blobs = Enumerable.Range(0, 6).Select(i => Text(10_000 + i)).ToList();
        var frames = blobs.Select(blob => Zstd.Compress(blob)).ToList();
        var present = await StoreAsync("here already"u8.ToArray());

        using var holder = bytes.Write(cancellationToken: Cancel);
        await holder.RequestStream.WriteAsync(
            new Bs.WriteRequest { ResourceName = Upload(Digest.Of(blobs[0])), Data = ByteString.CopyFrom(frames[0], 0, 5) }, Cancel);
        await UntilAsync(() => Windows.Statistics.CurrentAvailablePermits == 0);

        using var leaving = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        // The last one brings what the holder brings.
        var waiting = new[] { 1, 2, 3, 0 }
            .Select(i => WriteAsync(bytes, Upload(Digest.Of(blobs[i])), [frames[i]], i == 1 ? leaving.Token : Cancel)).ToList();
        await UntilAsync(() => Windows.Statistics.CurrentQueuedCount == 32);
        Assert.Equal(StatusCode.ResourceExhausted, await RawAsync(WriteAsync(bytes, Upload(Digest.Of(blobs[5])), [frames[5]])));
        Assert.All(waiting, upload => Assert.False(upload.IsCompleted));
        // What is here needs no memory, and so does not wait for it.
        Assert.Equal(-1, await WriteAsync(bytes, Upload(present), [frames[0]]).WaitAsync(TimeSpan.FromSeconds(20), Cancel));

        // One gives up while it waits.
        await leaving.CancelAsync();
        await Assert.ThrowsAsync<RpcException>(() => waiting[0]);
        await UntilAsync(() => Windows.Statistics.CurrentQueuedCount == 24);

        await holder.RequestStream.WriteAsync(
            new Bs.WriteRequest { Data = ByteString.CopyFrom(frames[0].AsSpan(5)), WriteOffset = 5, FinishWrite = true }, Cancel);
        await holder.RequestStream.CompleteAsync();
        Assert.Equal(frames[0].Length, await Committed(holder));
        // When its turn comes the blob is here, and it says so as one that begins then would.
        Assert.Equal([frames[2].Length, frames[3].Length, -1L], await Task.WhenAll(waiting.Skip(1)));
        await UntilAsync(() => Windows.Statistics.CurrentAvailablePermits == 8);
        Assert.Equal(4, _store!.Statistics.Blobs);
    }

    [Fact]
    public async Task UploadsThatWaitDoNotKeepTheDataOfTheOneTheyWaitForFromComing()
    {
        // Over a socket: what a waiting upload's client sends ahead counts against the window of the whole connection.
        await StartAsync(socket: true, change: settings => settings with { UploadWindowsMiB = 8, UploadIdle = TimeSpan.FromSeconds(20) });
        using var channel = Channel();
        using var client = new ReapiClient(channel, "");
        var bytes = new Bs.ByteStream.ByteStreamClient(channel.Invoker);
        var held = Noise(8 << 20);
        var frame = Zstd.Compress(held);

        using var holder = bytes.Write(cancellationToken: Cancel);
        await holder.RequestStream.WriteAsync(
            new Bs.WriteRequest { ResourceName = Upload(Digest.Of(held)), Data = ByteString.CopyFrom(frame, 0, 1024) }, Cancel);
        await UntilAsync(() => Windows.Statistics.CurrentAvailablePermits == 0);

        var others = Enumerable.Range(1, 4).Select(seed => Blob.Of(Noise(2 << 20, seed))).ToList();
        var waiting = others.Select(blob => client.UploadAsync([blob], Cancel)).ToList();
        await UntilAsync(() => Windows.Statistics.CurrentQueuedCount == 32);

        for (var sent = 1024; sent < frame.Length; sent += 256 * 1024)
        {
            var length = Math.Min(256 * 1024, frame.Length - sent);
            await holder.RequestStream.WriteAsync(new Bs.WriteRequest
            {
                Data = ByteString.CopyFrom(frame, sent, length),
                WriteOffset = sent,
                FinishWrite = sent + length == frame.Length,
            }, Cancel);
        }

        await holder.RequestStream.CompleteAsync();
        Assert.Equal(frame.Length, await Committed(holder));
        await Task.WhenAll(waiting);
        Assert.Equal(5, _store!.Statistics.Blobs);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnUploadThatOnlyTricklesEnds(bool compressed)
    {
        // Something comes long before UploadIdle is over each time, and never enough.
        await StartAsync(change: settings => settings with { UploadIdle = TimeSpan.FromSeconds(2), UploadMinRate = 1 << 20 });
        using var channel = Channel();
        var bytes = new Bs.ByteStream.ByteStreamClient(channel.Invoker);
        var blob = Noise(100_000);
        var data = compressed ? Zstd.Compress(blob) : blob;
        var name = compressed ? Upload(Digest.Of(blob)) : $"uploads/id/blobs/{Digest.Of(blob)}";
        using var call = bytes.Write(cancellationToken: Cancel);
        var answer = call.ResponseAsync;
        for (var sent = 0; !answer.IsCompleted; sent++)
        {
            Assert.True(sent < 1000, "the upload goes on for ever");
            try
            {
                await call.RequestStream.WriteAsync(new Bs.WriteRequest
                {
                    ResourceName = sent == 0 ? name : "",
                    Data = ByteString.CopyFrom(data, sent, 1),
                    WriteOffset = sent,
                }, Cancel);
            }
            catch (Exception error) when (error is RpcException or InvalidOperationException)
            {
                break; // The server has ended it.
            }

            await Task.WhenAny(answer, Task.Delay(50, Cancel));
        }

        Assert.Equal(StatusCode.DeadlineExceeded, await RawAsync(answer));
        await UntilAsync(() => Windows.Statistics.CurrentAvailablePermits == 512);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_root, "uploads")));
    }

    [Fact]
    public async Task AnUploadWaitsForMemoryOnlySoLong()
    {
        await StartAsync(change: settings => settings with { UploadWindowsMiB = 8, MemoryWait = TimeSpan.FromMilliseconds(300) });
        using var channel = Channel();
        var bytes = new Bs.ByteStream.ByteStreamClient(channel.Invoker);
        var (held, late) = (Text(10_000), Text(10_001));
        using var holder = bytes.Write(cancellationToken: Cancel);
        await holder.RequestStream.WriteAsync(
            new Bs.WriteRequest { ResourceName = Upload(Digest.Of(held)), Data = ByteString.CopyFrom(Zstd.Compress(held), 0, 5) }, Cancel);
        await UntilAsync(() => Windows.Statistics.CurrentAvailablePermits == 0);

        Assert.Equal(StatusCode.ResourceExhausted, await RawAsync(WriteAsync(bytes, Upload(Digest.Of(late)), [Zstd.Compress(late)])));
        Assert.Equal(0, Windows.Statistics.CurrentQueuedCount);
        holder.Dispose();
        await UntilAsync(() => Windows.Statistics.CurrentAvailablePermits == 8);
    }

    [Fact]
    public async Task ACompressedReadNobodyTakesGivesItsTurnToAnother()
    {
        // Over a socket, where a client that takes nothing stops the server from sending.
        await StartAsync(socket: true, change: settings => settings with
        {
            CompressedReads = 1, MemoryWait = TimeSpan.FromMilliseconds(300), ReadIdle = TimeSpan.FromSeconds(10),
        });
        var blob = Noise(16 << 20);
        var name = $"compressed-blobs/zstd/{await StoreAsync(blob)}";
        var turns = _app!.Services.GetRequiredService<CompressedReads>();
        using var channel = Channel();
        var bytes = new Bs.ByteStream.ByteStreamClient(channel.Invoker);

        using var idle = bytes.Read(new Bs.ReadRequest { ResourceName = name }, cancellationToken: Cancel);
        Assert.True(await idle.ResponseStream.MoveNext(Cancel));
        Assert.Equal(0, turns.Statistics.CurrentAvailablePermits);
        Assert.Equal(StatusCode.ResourceExhausted, await RawAsync(ReadAsync(bytes, name)));

        await UntilAsync(() => turns.Statistics.CurrentAvailablePermits == 1);
        // With its window full no status reaches the client, only the end of the stream.
        await Assert.ThrowsAsync<RpcException>(async () =>
        {
            while (await idle.ResponseStream.MoveNext(Cancel))
            {
            }
        });
        Assert.Equal(blob, Zstd.Decompress(Join(await ReadAsync(bytes, name))));
        await UntilAsync(() => turns.Statistics.CurrentAvailablePermits == 1);
    }

    [Fact]
    public async Task AnUploadWithALargerWindowThanThereIsHasAllOfIt()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new UploadWindows(7, TimeSpan.FromSeconds(1)));
        using var windows = new UploadWindows(8, TimeSpan.FromSeconds(10));
        using (await windows.TakeAsync(1L << 30, Cancel))
        {
            Assert.Equal(0, windows.Statistics.CurrentAvailablePermits);
        }

        Assert.Equal(8, windows.Statistics.CurrentAvailablePermits);
    }

    [Fact]
    public async Task TheNamesOfCompressedBlobsNeedTheSameScopes()
    {
        await StartAsync(Scopes.None);
        var blob = Text(100_000);
        var digest = Digest.Of(blob);
        var frame = Zstd.Compress(blob);
        var (read, write) = ($"compressed-blobs/zstd/{digest}", Upload(digest));
        using var channel = Channel();
        var bytes = new Bs.ByteStream.ByteStreamClient(channel.Invoker);
        Metadata With(string token) => new() { { "authorization", $"Bearer {token}" } };
        var reader = With(Tokens.Create("reader", Scopes.CacheRead, DateTimeOffset.UnixEpoch));
        var writer = With(Tokens.Create("writer", Scopes.CacheWrite, DateTimeOffset.UnixEpoch));
        Task<List<byte[]>> Reading(Metadata? headers) => ReadAsync(bytes, read, headers: headers);
        Task<long> Writing(Metadata? headers) => WriteAsync(bytes, write, [frame], headers: headers);
        Task Asking(Metadata? headers) =>
            bytes.QueryWriteStatusAsync(new Bs.QueryWriteStatusRequest { ResourceName = write }, headers, cancellationToken: Cancel).ResponseAsync;

        foreach (var nobody in new[] { null, With("tzferme_wrong") })
        {
            Assert.Equal(StatusCode.Unauthenticated, await RawAsync(Reading(nobody)));
            Assert.Equal(StatusCode.Unauthenticated, await RawAsync(Writing(nobody)));
            Assert.Equal(StatusCode.Unauthenticated, await RawAsync(Asking(nobody)));
        }

        Assert.Equal(StatusCode.PermissionDenied, await RawAsync(Writing(reader)));
        Assert.Equal(StatusCode.PermissionDenied, await RawAsync(Asking(reader)));
        Assert.Equal(frame.Length, await Writing(writer));
        Assert.Equal(StatusCode.PermissionDenied, await RawAsync(Reading(writer)));
        Assert.Equal(blob, Zstd.Decompress(Join(await Reading(reader))));
    }

    [Fact]
    public async Task TheStreamsOfFramesGoOneWayOnly()
    {
        await using var frames = new UploadedFrames(AsyncEnumerable.Empty<ReadOnlyMemory<byte>>().GetAsyncEnumerator(Cancel), 1);
        Assert.Equal((true, false, false), (frames.CanRead, frames.CanWrite, frames.CanSeek));
        frames.Flush();
        Assert.Throws<NotSupportedException>(() => frames.Length);
        Assert.Throws<NotSupportedException>(() => frames.Position);
        Assert.Throws<NotSupportedException>(() => frames.Position = 0);
        Assert.Throws<NotSupportedException>(() => frames.Seek(0, SeekOrigin.Begin));
        Assert.Throws<NotSupportedException>(() => frames.SetLength(0));
        Assert.Throws<NotSupportedException>(() => frames.Write([0], 0, 1));
        // Never synchronously: that would keep a thread of the server waiting for a client.
        Assert.Throws<NotSupportedException>(() => frames.Read(new byte[1], 0, 1));
    }

    private static byte[] Text(int length) => Encoding.UTF8.GetBytes(
        string.Concat(Enumerable.Range(0, (length / 6) + 1).Select(i => $"line{i % 50}\n")))[..length];

    private static byte[] Noise(int length, int seed = 0)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    // A frame that decoders pass over, of length bytes after its header.
    private static byte[] Skippable(int length) =>
        [0x50, 0x2A, 0x4D, 0x18, (byte)length, (byte)(length >> 8), (byte)(length >> 16), (byte)(length >> 24), .. new byte[length]];

    // As a stream of unknown length writes it: its header asks for the whole window.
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

    private static string Upload(Digest digest) => $"uploads/{Guid.NewGuid()}/compressed-blobs/zstd/{digest}";

    private static byte[] Join(List<byte[]> pieces) => [.. pieces.SelectMany(piece => piece)];

    private static async Task<List<byte[]>> ReadAsync(
        Bs.ByteStream.ByteStreamClient client, string name, long offset = 0, long limit = 0, Metadata? headers = null, List<byte[]>? into = null)
    {
        into ??= [];
        using var call = client.Read(
            new Bs.ReadRequest { ResourceName = name, ReadOffset = offset, ReadLimit = limit }, headers, cancellationToken: Cancel);
        await foreach (var reply in call.ResponseStream.ReadAllAsync(Cancel))
        {
            into.Add(reply.Data.ToByteArray());
        }

        return into;
    }

    // Writes the parts one after another, the last one with finish_write, and returns the committed size.
    private static async Task<long> WriteAsync(
        Bs.ByteStream.ByteStreamClient client, string name, IEnumerable<byte[]> parts, CancellationToken? cancel = null, Metadata? headers = null)
    {
        var all = parts.ToList();
        long offset = 0;
        return await SendAsync(client, all.Select((part, i) =>
        {
            var request = new Bs.WriteRequest
            {
                ResourceName = name,
                WriteOffset = offset,
                FinishWrite = i == all.Count - 1,
                Data = ByteString.CopyFrom(part),
            };
            offset += part.Length;
            return request;
        }), cancel, headers);
    }

    private static async Task<long> SendAsync(
        Bs.ByteStream.ByteStreamClient client, IEnumerable<Bs.WriteRequest> requests, CancellationToken? cancel = null, Metadata? headers = null)
    {
        using var call = client.Write(headers, cancellationToken: cancel ?? Cancel);
        try
        {
            foreach (var request in requests)
            {
                await call.RequestStream.WriteAsync(request, Cancel);
            }

            await call.RequestStream.CompleteAsync();
        }
        catch (Exception error) when (error is RpcException or InvalidOperationException or IOException or OperationCanceledException)
        {
            // The server answered before everything was sent, or the call was canceled: the answer says which.
        }

        return await Committed(call);
    }

    private static async Task<long> Committed(AsyncClientStreamingCall<Bs.WriteRequest, Bs.WriteResponse> call) =>
        (await call.ResponseAsync).CommittedSize;

    private static async Task<StatusCode> RawAsync(Task call) => (await Assert.ThrowsAsync<RpcException>(() => call)).StatusCode;

    private static async Task UntilAsync(Func<bool> done)
    {
        var watch = Stopwatch.StartNew();
        while (!done())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), "this did not happen");
            await Task.Delay(10, Cancel);
        }
    }

    private static BlobDigest Stored(Digest digest)
    {
        Assert.True(BlobDigest.TryCreate(digest.Hash, digest.Size, out var stored));
        return stored;
    }

    private string FileOf(Digest digest) => Path.Combine(_root, "cas", digest.Hash[..2], digest.Hash[2..]);

    // The same size, so only reading it tells.
    private void Damage(Digest digest)
    {
        using var file = new FileStream(FileOf(digest), FileMode.Open, FileAccess.ReadWrite);
        file.Position = digest.Size - 1;
        var last = file.ReadByte();
        file.Position = digest.Size - 1;
        file.WriteByte((byte)(last ^ 1));
    }

    private async Task<Digest> StoreAsync(byte[] bytes)
    {
        var digest = Digest.Of(bytes);
        await _store!.PutAsync(Stored(digest), bytes, Cancel);
        return digest;
    }

    private async Task StartAsync(
        Scopes anonymous = ReadWrite, Func<FermeSettings, FermeSettings>? change = null, long max = 1 << 27, bool socket = false)
    {
        var settings = new FermeSettings { Directory = _root, Limits = new StoreLimits(max, max, 0), Anonymous = anonymous, MaxBatchBytes = Batch };
        settings = change?.Invoke(settings) ?? settings;
        _overSocket = socket;
        _store = FermeStore.Open(_root, settings.Limits);
        _app = FermeServer.Create(settings, _store, web =>
        {
            if (socket)
            {
                web.ConfigureKestrel(static kestrel => FermeServer.Listen(kestrel, new Uri("grpc://127.0.0.1:0"), null));
            }
            else
            {
                web.UseTestServer();
            }
        });
        await _app.StartAsync(Cancel);
    }

    private Reapi.GrpcChannel Channel() => _overSocket
        ? Reapi.GrpcChannel.For(new UriBuilder(_app!.Urls.Single()) { Scheme = "grpc" }.Uri, null)
        : Reapi.GrpcChannel.For(new Uri("grpcs://ferme.example.com"), null, handler: _app!.GetTestServer().CreateHandler());

    private ReapiClient Client() => new(Channel(), "");
}

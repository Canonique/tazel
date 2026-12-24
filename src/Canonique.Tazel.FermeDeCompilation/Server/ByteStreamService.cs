// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Canonique.LibZstd;
using Google.Protobuf;
using Grpc.Core;
using Bs = Google.Bytestream;

namespace Canonique.Tazel.FermeDeCompilation.Server;

/// <summary>
/// Large blobs, in pieces. They are read as <c>[instance/]blobs/hash/size</c> and written as
/// <c>[instance/]uploads/id/blobs/hash/size</c>, or zstd-compressed with <c>compressed-blobs/zstd</c> in place of
/// <c>blobs</c>. An upload that breaks off begins anew: what came is not kept.
/// </summary>
internal sealed class ByteStreamService(FermeSettings settings, FermeStore store, UploadWindows windows, CompressedReads reads)
    : Bs.ByteStream.ByteStreamBase
{
    // Below the size at which .NET puts an array on the large object heap.
    private const int ChunkSize = 64 * 1024;

    /// <inheritdoc/>
    public override async Task Read(Bs.ReadRequest request, IServerStreamWriter<Bs.ReadResponse> responseStream, ServerCallContext context)
    {
        var (digest, compressed) = BlobOf(request.ResourceName, upload: false);
        // Of the blob as it is, however it travels.
        if (request.ReadOffset < 0 || request.ReadOffset > digest.Size)
        {
            throw new RpcException(new Status(StatusCode.OutOfRange, $"{request.ReadOffset} is not within the {digest.Size} bytes of {digest}"));
        }

        if (compressed && request.ReadLimit != 0)
        {
            throw Requests.Invalid("a compressed blob is read to its end; it takes no limit");
        }

        if (request.ReadLimit < 0)
        {
            throw Requests.Invalid("the limit of what to read is negative");
        }

        var reader = store.OpenRead(digest, request.ReadOffset)
            ?? throw new RpcException(new Status(StatusCode.NotFound, $"{digest} is not here"));
        await using (reader.ConfigureAwait(false))
        {
            Task SendAsync(ByteString data) =>
                responseStream.WriteAsync(new Bs.ReadResponse { Data = data }, context.CancellationToken);
            try
            {
                if (compressed)
                {
                    await SendCompressedAsync(reader, responseStream, context.CancellationToken).ConfigureAwait(false);
                    return;
                }

                var left = request.ReadLimit > 0 ? request.ReadLimit : long.MaxValue;
                var buffer = new byte[ChunkSize];
                while (left > 0 && await reader.ReadAsync(buffer.AsMemory(0, (int)Math.Min(left, ChunkSize)), context.CancellationToken)
                           .ConfigureAwait(false) is > 0 and var read)
                {
                    left -= read;
                    await SendAsync(ByteString.CopyFrom(buffer, 0, read)).ConfigureAwait(false);
                }
            }
            catch (StoreException error)
            {
                throw new RpcException(Requests.StatusOf(error));
            }
        }
    }

    /// <inheritdoc/>
    public override async Task<Bs.WriteResponse> Write(IAsyncStreamReader<Bs.WriteRequest> requestStream, ServerCallContext context)
    {
        // Room is promised to an upload when it begins, so one that says nothing any more has to end.
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        try
        {
            idle.CancelAfter(settings.UploadIdle);
            if (!await requestStream.MoveNext(idle.Token).ConfigureAwait(false))
            {
                throw Requests.Invalid("the upload has no message");
            }

            // Only the wait for the client counts, not what the server does with what came.
            idle.CancelAfter(Timeout.InfiniteTimeSpan);
            var name = requestStream.Current.ResourceName;
            var (digest, compressed) = BlobOf(name, upload: true);
            var data = DataOfAsync(requestStream, name, digest, idle).GetAsyncEnumerator(context.CancellationToken);
            await using (data.ConfigureAwait(false))
            {
                return compressed
                    ? await TakeCompressedAsync(digest, data, context.CancellationToken).ConfigureAwait(false)
                    : await TakeAsync(digest, data, context.CancellationToken).ConfigureAwait(false);
            }
        }
        catch (StoreException error)
        {
            throw new RpcException(Requests.StatusOf(error));
        }
        catch (ZstdException error)
        {
            var code = error.ErrorCode == ZstdErrorCode.MemoryAllocation ? StatusCode.ResourceExhausted : StatusCode.InvalidArgument;
            throw new RpcException(new Status(code, $"the zstd data cannot be decompressed: {error.Message}", error));
        }
        catch (OperationCanceledException error) when (!context.CancellationToken.IsCancellationRequested)
        {
            throw new RpcException(new Status(
                StatusCode.DeadlineExceeded,
                $"nothing came for {settings.UploadIdle}, or less than {settings.UploadMinRate} bytes a second over a longer time",
                error));
        }
    }

    /// <inheritdoc/>
    public override Task<Bs.QueryWriteStatusResponse> QueryWriteStatus(Bs.QueryWriteStatusRequest request, ServerCallContext context)
    {
        var (digest, compressed) = BlobOf(request.ResourceName, upload: true);
        // How many compressed bytes brought a blob is not known afterwards; -1 is what a write of one that is here says.
        return store.Missing([digest]).Count == 0
            ? Task.FromResult(new Bs.QueryWriteStatusResponse { CommittedSize = compressed ? -1 : digest.Size, Complete = true })
            : throw new RpcException(new Status(StatusCode.NotFound, $"there is nothing of {digest}; begin anew"));
    }

    // A compressor is held only while its client takes what it makes.
    private async Task SendCompressedAsync(BlobReader reader, IServerStreamWriter<Bs.ReadResponse> client, CancellationToken cancel)
    {
        using var turn = await reads.TakeAsync(cancel).ConfigureAwait(false)
            ?? throw new RpcException(new Status(StatusCode.ResourceExhausted, "too many compressed reads go on; try again later"));
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        try
        {
            await CompressedBlobs.CompressAsync(
                reader,
                async data =>
                {
                    idle.CancelAfter(settings.ReadIdle);
                    await client.WriteAsync(new Bs.ReadResponse { Data = data }, idle.Token).ConfigureAwait(false);
                    idle.CancelAfter(Timeout.InfiniteTimeSpan);
                },
                cancel).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (!cancel.IsCancellationRequested)
        {
            throw new RpcException(new Status(StatusCode.DeadlineExceeded, $"nothing was taken for {settings.ReadIdle}", error));
        }
    }

    private async Task<Bs.WriteResponse> TakeAsync(BlobDigest digest, IAsyncEnumerator<ReadOnlyMemory<byte>> data, CancellationToken cancel)
    {
        var upload = store.BeginUpload(digest);
        await using (upload.ConfigureAwait(false))
        {
            while (await data.MoveNextAsync().ConfigureAwait(false))
            {
                await upload.WriteAsync(data.Current, cancel).ConfigureAwait(false);
            }

            await upload.CommitAsync().ConfigureAwait(false);
        }

        return new Bs.WriteResponse { CommittedSize = digest.Size };
    }

    private async Task<Bs.WriteResponse> TakeCompressedAsync(
        BlobDigest digest, IAsyncEnumerator<ReadOnlyMemory<byte>> data, CancellationToken cancel)
    {
        var most = CompressedBlobs.MaxLength(digest.Size);
        if (store.Missing([digest]).Count == 0)
        {
            return await HereAsync(data, most).ConfigureAwait(false);
        }

        // Before the room in the store, which an upload that waits for memory would keep from others.
        using var window = await windows.TakeAsync(digest.Size, cancel).ConfigureAwait(false);
        if (window is null)
        {
            await DropAsync(data, most).ConfigureAwait(false);
            throw new RpcException(new Status(StatusCode.ResourceExhausted, "too many compressed uploads wait for memory; try again later"));
        }

        if (store.Missing([digest]).Count == 0)
        {
            window.Dispose(); // The next one need not wait for what is only dropped.
            return await HereAsync(data, most).ConfigureAwait(false);
        }

        var upload = store.BeginUpload(digest);
        await using (upload.ConfigureAwait(false))
        {
            var frames = new UploadedFrames(data, most);
            await using (frames.ConfigureAwait(false))
            {
                await CompressedBlobs.DecompressAsync(frames, upload, cancel).ConfigureAwait(false);
                await upload.CommitAsync().ConfigureAwait(false);
                return new Bs.WriteResponse { CommittedSize = frames.Received };
            }
        }
    }

    // What the API says of a compressed upload of a blob that is here: no error, and -1.
    private static async Task<Bs.WriteResponse> HereAsync(IAsyncEnumerator<ReadOnlyMemory<byte>> data, long most)
    {
        await DropAsync(data, most).ConfigureAwait(false);
        return new Bs.WriteResponse { CommittedSize = -1 };
    }

    // Reads what a client still sends and drops it, before an answer that does not need it. The API has such an upload end
    // at once, but Kestrel then resets the stream, and a .NET client that is still sending may hang for good, or send
    // after the reset and lose its connection with every other call on it.
    private static async Task DropAsync(IAsyncEnumerator<ReadOnlyMemory<byte>> data, long most)
    {
        long received = 0;
        while (received <= most && await data.MoveNextAsync().ConfigureAwait(false))
        {
            received += data.Current.Length;
        }
    }

    // The bytes of the messages of an upload, the current one first, which come in order and end with finish_write.
    private async IAsyncEnumerable<ReadOnlyMemory<byte>> DataOfAsync(
        IAsyncStreamReader<Bs.WriteRequest> requests, string name, BlobDigest digest, CancellationTokenSource idle)
    {
        long received = 0;
        var waited = TimeSpan.Zero;
        while (true)
        {
            var message = requests.Current;
            if (message.ResourceName.Length > 0 && message.ResourceName != name)
            {
                throw Requests.Invalid("the name changed within the upload");
            }

            if (message.WriteOffset != received)
            {
                throw Requests.Invalid($"bytes from {message.WriteOffset} on came where those from {received} on were due");
            }

            received += message.Data.Length;
            yield return message.Data.Memory;
            if (message.FinishWrite)
            {
                yield break;
            }

            // Never more than UploadIdle at once, and altogether no more than that and what the slowest client needs.
            var allowed = settings.UploadIdle + TimeSpan.FromSeconds((double)received / settings.UploadMinRate) - waited;
            idle.CancelAfter(allowed < settings.UploadIdle ? (allowed > TimeSpan.Zero ? allowed : TimeSpan.Zero) : settings.UploadIdle);
            var since = Stopwatch.GetTimestamp();
            if (!await requests.MoveNext(idle.Token).ConfigureAwait(false))
            {
                throw Requests.Invalid($"the upload of {digest} ended after {received} bytes without being finished");
            }

            waited += Stopwatch.GetElapsedTime(since);
            idle.CancelAfter(Timeout.InfiniteTimeSpan);
        }
    }

    private (BlobDigest Digest, bool Compressed) BlobOf(string name, bool upload)
    {
        var prefix = settings.Instance.Length > 0 ? settings.Instance + "/" : "";
        if (!name.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw new RpcException(new Status(StatusCode.NotFound, $"'{name}' is not of the instance '{settings.Instance}'"));
        }

        var parts = name[prefix.Length..].Split('/');
        var kind = !upload ? 0 : parts.Length > 2 && parts[0] == "uploads" && parts[1].Length > 0 ? 2 : -1;
        var compressed = kind >= 0 && parts.Length > kind + 1 && parts[kind] == "compressed-blobs" && parts[kind + 1] == "zstd";
        var hash = kind + (compressed ? 2 : 1);
        // An upload may have more after the size, for people to read; the API says to ignore it.
        return kind >= 0 && (compressed || parts[kind] == "blobs") && (upload ? parts.Length >= hash + 2 : parts.Length == hash + 2) &&
            long.TryParse(parts[hash + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var size) &&
            BlobDigest.TryCreate(parts[hash], size, out var digest)
                ? (digest, compressed)
                : throw Requests.Invalid(
                    $"'{name}' does not name a blob as {(upload ? "uploads/id/" : "")}blobs/hash/size or {(upload ? "uploads/id/" : "")}compressed-blobs/zstd/hash/size");
    }
}

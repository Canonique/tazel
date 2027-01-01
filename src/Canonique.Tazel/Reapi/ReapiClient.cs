// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Buffers;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Net.Http;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Canonique.LibZstd;
using Google.Protobuf;
using Grpc.Core;
using Bs = Google.Bytestream;
using Re = Build.Bazel.Remote.Execution.V2;

namespace Canonique.Tazel.Reapi;

/// <summary>A blob to store in a CAS: its digest, and its bytes or the file that holds them.</summary>
internal sealed record Blob(Digest Digest, byte[]? Bytes, string? Path)
{
    public static Blob Of(byte[] bytes) => new(Digest.Of(bytes), bytes, null);
}

/// <summary>
/// A client of the Remote Execution API v2: <c>Capabilities</c>, <c>ContentAddressableStorage</c>, <c>ActionCache</c>,
/// <c>Execution</c> and <c>google.bytestream.ByteStream</c>, with SHA-256 digests, over the clients generated from the
/// vendored .proto files.
/// </summary>
/// <remarks>
/// Small blobs travel in batches (<c>BatchUpdateBlobs</c>, <c>BatchReadBlobs</c>) up to the server's
/// <c>max_batch_total_size_bytes</c>, at most 4 MiB, the message limit most servers keep; larger ones are streamed with
/// <c>ByteStream</c> in chunks, zstd-compressed (<c>compressed-blobs/zstd/</c>) when the server offers zstd and
/// <see cref="Compression"/> allows it. A server never sends more bytes for a blob than its digest says, compressed or
/// not. The client checks no hash of what it reads: its callers do, so a bad blob is a miss where the caller decides.
/// </remarks>
internal sealed class ReapiClient : IDisposable
{
    /// <summary>The bytes of one <c>ByteStream</c> chunk.</summary>
    public const int ChunkSize = 256 * 1024;

    /// <summary>The deadline of each unary call; streams of blobs and executions have none of their own.</summary>
    public static readonly TimeSpan CallDeadline = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan UploadDeadline = TimeSpan.FromMinutes(10);

    // How long the sender of an upload that was answered early may take to stop.
    private static readonly TimeSpan SenderGrace = TimeSpan.FromSeconds(2);

    // How long an answer may take that was under way when the connection stopped taking data.
    private static readonly TimeSpan AnswerGrace = TimeSpan.FromSeconds(10);
    private const long DefaultBatchLimit = 4L * 1024 * 1024;
    private const int PerBlobOverhead = 256;
    private const int MaxDigestsPerCall = 4096;
    private const int ParallelBatches = 4;
    private const int MaxReconnects = 3;

    // The binary logarithms of the least and the most window a compressed blob may ask for, whatever its size: 8 MiB,
    // which RFC 8878 asks every decoder to take, and 128 MiB, libzstd's own limit.
    private const int LeastWindowLog = 23;
    private const int MostWindowLog = 27;

    private readonly GrpcChannel _channel;
    private readonly Re.Capabilities.CapabilitiesClient _capabilitiesClient;
    private readonly Re.ContentAddressableStorage.ContentAddressableStorageClient _cas;
    private readonly Re.ActionCache.ActionCacheClient _ac;
    private readonly Re.Execution.ExecutionClient _execution;
    private readonly Bs.ByteStream.ByteStreamClient _byteStream;
    private readonly SemaphoreSlim _capabilitiesLock = new(1, 1);
    private ServerCapabilities? _capabilities;

    public ReapiClient(GrpcChannel channel, string instance)
    {
        ArgumentNullException.ThrowIfNull(channel);
        _channel = channel;
        Instance = instance ?? "";
        var invoker = channel.Invoker;
        _capabilitiesClient = new Re.Capabilities.CapabilitiesClient(invoker);
        _cas = new Re.ContentAddressableStorage.ContentAddressableStorageClient(invoker);
        _ac = new Re.ActionCache.ActionCacheClient(invoker);
        _execution = new Re.Execution.ExecutionClient(invoker);
        _byteStream = new Bs.ByteStream.ByteStreamClient(invoker);
    }

    /// <summary>The host of the server, or the path of its socket, for messages.</summary>
    public string Host => _channel.Host;

    /// <summary>The instance name every request carries.</summary>
    public string Instance { get; }

    /// <summary>
    /// Whether streamed blobs travel zstd-compressed when the server offers zstd (<c>--noremote-cache-compression</c>
    /// makes it false). Batched blobs always travel as they are.
    /// </summary>
    public bool Compression { get; init; } = true;

    /// <summary>The zstd level of uploads: zstd's default, fast and still small.</summary>
    private const int CompressionLevel = 3;

    /// <summary>What the server offers, asked once.</summary>
    public async Task<ServerCapabilities> CapabilitiesAsync(CancellationToken cancel)
    {
        if (Volatile.Read(ref _capabilities) is { } known)
        {
            return known;
        }

        await _capabilitiesLock.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            if (_capabilities is null)
            {
                var reply = await GrpcChannel.CallAsync("GetCapabilities", () => _capabilitiesClient.GetCapabilitiesAsync(
                    new Re.GetCapabilitiesRequest { InstanceName = Instance }, Unary(cancel)).ResponseAsync, cancel).ConfigureAwait(false);
                Volatile.Write(ref _capabilities, ServerCapabilities.From(reply));
            }

            return _capabilities!;
        }
        finally
        {
            _capabilitiesLock.Release();
        }
    }

    /// <summary>The digests of <paramref name="digests"/> the CAS lacks; the empty blob is never missing.</summary>
    public async Task<HashSet<Digest>> FindMissingAsync(IEnumerable<Digest> digests, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(digests);
        var missing = new HashSet<Digest>();
        foreach (var chunk in digests.Where(digest => digest.Size > 0).Distinct().Chunk(MaxDigestsPerCall))
        {
            var request = new Re.FindMissingBlobsRequest { InstanceName = Instance };
            request.BlobDigests.AddRange(chunk.Select(digest => digest.ToMessage()));
            var reply = await GrpcChannel.CallAsync("FindMissingBlobs",
                () => _cas.FindMissingBlobsAsync(request, Unary(cancel)).ResponseAsync, cancel).ConfigureAwait(false);
            missing.UnionWith(reply.MissingBlobDigests.Select(Digest.From));
        }

        return missing;
    }

    /// <summary>Stores <paramref name="blobs"/>: small ones in batches, large ones streamed.</summary>
    public async Task UploadAsync(IEnumerable<Blob> blobs, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(blobs);
        var limit = await BatchLimitAsync(cancel).ConfigureAwait(false);
        var batch = new List<(Digest Digest, byte[] Bytes)>();
        long total = 0;
        foreach (var blob in blobs.Where(blob => blob.Digest.Size > 0).DistinctBy(blob => blob.Digest))
        {
            if (blob.Digest.Size + PerBlobOverhead > limit)
            {
                await StreamAsync(blob, cancel).ConfigureAwait(false);
                continue;
            }

            if (total + blob.Digest.Size + PerBlobOverhead > limit)
            {
                await BatchUpdateAsync(batch, cancel).ConfigureAwait(false);
                batch.Clear();
                total = 0;
            }

            var bytes = blob.Bytes ?? await File.ReadAllBytesAsync(blob.Path!, cancel).ConfigureAwait(false);
            if (bytes.Length != blob.Digest.Size)
            {
                throw new IOException($"{blob.Path} changed while it was stored");
            }

            batch.Add((blob.Digest, bytes));
            total += blob.Digest.Size + PerBlobOverhead;
        }

        if (batch.Count > 0)
        {
            await BatchUpdateAsync(batch, cancel).ConfigureAwait(false);
        }
    }

    /// <summary>The bytes of <paramref name="digest"/>, or null when the CAS lacks it.</summary>
    public async Task<byte[]?> ReadAsync(Digest digest, CancellationToken cancel)
    {
        using var bytes = new MemoryStream();
        return await ReadAsync(digest, bytes, cancel).ConfigureAwait(false) ? bytes.ToArray() : null;
    }

    /// <summary>
    /// Gives <paramref name="take"/> those of <paramref name="digests"/> that fit into batches, several at once. What the
    /// server lacks or refuses is left out, as are large blobs: whoever needs one asks for it alone and is told why.
    /// </summary>
    public async Task ReadSmallAsync(IEnumerable<Digest> digests, Func<Digest, byte[], CancellationToken, Task> take, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(digests);
        ArgumentNullException.ThrowIfNull(take);
        var limit = await BatchLimitAsync(cancel).ConfigureAwait(false);
        var batches = new List<HashSet<Digest>>();
        var total = limit;
        foreach (var digest in digests.Where(digest => digest.Size > 0 && digest.Size + PerBlobOverhead <= limit).Distinct())
        {
            if (total + digest.Size + PerBlobOverhead > limit)
            {
                batches.Add([]);
                total = 0;
            }

            batches[^1].Add(digest);
            total += digest.Size + PerBlobOverhead;
        }

        await Parallel.ForEachAsync(batches, new ParallelOptions { MaxDegreeOfParallelism = ParallelBatches, CancellationToken = cancel }, async (batch, stop) =>
        {
            foreach (var response in (await BatchReadAsync(batch, stop).ConfigureAwait(false)).Responses)
            {
                if (response.Digest is not null && response.Status is null or { Code: 0 } && Digest.From(response.Digest) is var digest &&
                    batch.Remove(digest) && response.Data.Length == digest.Size)
                {
                    await take(digest, response.Data.ToByteArray(), stop).ConfigureAwait(false);
                }
            }
        }).ConfigureAwait(false);
    }

    /// <summary>Writes the bytes of <paramref name="digest"/> to <paramref name="destination"/>; false when the CAS lacks it.</summary>
    public async Task<bool> ReadAsync(Digest digest, Stream destination, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (digest.Size == 0)
        {
            return true;
        }

        if (digest.Size + PerBlobOverhead <= await BatchLimitAsync(cancel).ConfigureAwait(false))
        {
            if (await BatchReadAsync(digest, cancel).ConfigureAwait(false) is not { } bytes)
            {
                return false;
            }

            await destination.WriteAsync(bytes, cancel).ConfigureAwait(false);
            return true;
        }

        if (await UsesZstdAsync(cancel).ConfigureAwait(false))
        {
            return await ReadCompressedAsync(digest, destination, cancel).ConfigureAwait(false);
        }

        return await GrpcChannel.CallAsync("ByteStream.Read", async () =>
        {
            using var call = _byteStream.Read(new Bs.ReadRequest { ResourceName = ResourceOf(digest) }, Streaming(cancel));
            long received = 0;
            try
            {
                await foreach (var reply in call.ResponseStream.ReadAllAsync(cancel).ConfigureAwait(false))
                {
                    received += reply.Data.Length;
                    if (received > digest.Size)
                    {
                        throw new GrpcException(GrpcStatusCode.DataLoss, $"the server sent more than the {digest.Size} bytes of {digest}");
                    }

                    await destination.WriteAsync(reply.Data.Memory, cancel).ConfigureAwait(false);
                }
            }
            catch (RpcException error) when (error.StatusCode == StatusCode.NotFound)
            {
                return false;
            }

            return true;
        }, cancel).ConfigureAwait(false);
    }

    /// <summary>The <c>ActionResult</c> stored for <paramref name="action"/>, as its bytes; null when there is none.</summary>
    public async Task<byte[]?> GetActionResultAsync(Digest action, CancellationToken cancel)
    {
        var request = new Re.GetActionResultRequest { InstanceName = Instance, ActionDigest = action.ToMessage() };
        try
        {
            var result = await GrpcChannel.CallAsync("GetActionResult",
                () => _ac.GetActionResultAsync(request, Unary(cancel)).ResponseAsync, cancel).ConfigureAwait(false);
            return result.ToByteArray();
        }
        catch (GrpcException error) when (error.Code == GrpcStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>Stores <paramref name="result"/>, the bytes of an <c>ActionResult</c>, for <paramref name="action"/>.</summary>
    public async Task UpdateActionResultAsync(Digest action, byte[] result, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(result);
        Re.ActionResult parsed;
        try
        {
            parsed = Re.ActionResult.Parser.ParseFrom(result);
        }
        catch (InvalidProtocolBufferException error)
        {
            throw new GrpcException(GrpcStatusCode.InvalidArgument, "the result to store is not an ActionResult", error);
        }

        var request = new Re.UpdateActionResultRequest
        {
            InstanceName = Instance,
            ActionDigest = action.ToMessage(),
            ActionResult = parsed,
        };
        await GrpcChannel.CallAsync("UpdateActionResult",
            () => _ac.UpdateActionResultAsync(request, Unary(cancel)).ResponseAsync, cancel).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs the action <paramref name="action"/>, whose blobs the CAS holds, and returns the response of its finished
    /// operation. The operation's stream is followed with <c>WaitExecution</c> when it ends before the operation is done.
    /// </summary>
    public async Task<ExecuteResponse> ExecuteAsync(Digest action, bool skipCacheLookup, CancellationToken cancel)
    {
        string? name = null;
        for (var reconnects = 0; reconnects <= MaxReconnects; reconnects++)
        {
            try
            {
                var finished = await GrpcChannel.CallAsync(name is null ? "Execute" : "WaitExecution", async () =>
                {
                    using var call = name is null
                        ? _execution.Execute(new Re.ExecuteRequest
                        {
                            InstanceName = Instance,
                            SkipCacheLookup = skipCacheLookup,
                            ActionDigest = action.ToMessage(),
                        }, Streaming(cancel))
                        : _execution.WaitExecution(new Re.WaitExecutionRequest { Name = name }, Streaming(cancel));
                    await foreach (var message in call.ResponseStream.ReadAllAsync(cancel).ConfigureAwait(false))
                    {
                        var operation = ExecuteOperation.From(message);
                        name = operation.Name.Length > 0 ? operation.Name : name;
                        if (operation.Done)
                        {
                            return Finished(operation);
                        }
                    }

                    return null;
                }, cancel).ConfigureAwait(false);
                if (finished is not null)
                {
                    return finished;
                }
            }
            catch (GrpcException error) when (error.Code == GrpcStatusCode.Unavailable && name is not null && reconnects < MaxReconnects)
            {
                // The stream broke after the server took the action: wait for that operation rather than run it again.
            }

            if (name is null || reconnects >= MaxReconnects)
            {
                throw new GrpcException(GrpcStatusCode.Unavailable, "the execution's stream ended before the action finished");
            }
        }

        throw new GrpcException(GrpcStatusCode.Unavailable, "the execution's stream ended before the action finished");
    }

    public void Dispose()
    {
        _channel.Dispose();
        _capabilitiesLock.Dispose();
    }

    private CallOptions Unary(CancellationToken cancel) => _channel.Options(_channel.CallTimeout ?? CallDeadline, cancel);

    private CallOptions Streaming(CancellationToken cancel) => _channel.Options(null, cancel);

    private static ExecuteResponse Finished(ExecuteOperation operation)
    {
        if (operation.Error is { } error)
        {
            throw new GrpcException(error.Code, $"the execution failed: {error.Code}: {error.Message}") { LacksBlobs = error.LacksBlobs };
        }

        return operation.Response ?? throw new GrpcException(GrpcStatusCode.Internal, "the execution finished without a response");
    }

    /// <summary>The largest total of a batch: the server's limit, at most 4 MiB.</summary>
    private async Task<long> BatchLimitAsync(CancellationToken cancel)
    {
        var server = (await CapabilitiesAsync(cancel).ConfigureAwait(false)).MaxBatchTotalSize;
        return server > 0 ? Math.Min(server, DefaultBatchLimit) : DefaultBatchLimit;
    }

    private async Task BatchUpdateAsync(List<(Digest Digest, byte[] Bytes)> batch, CancellationToken cancel)
    {
        var request = new Re.BatchUpdateBlobsRequest { InstanceName = Instance };
        request.Requests.AddRange(batch.Select(entry => new Re.BatchUpdateBlobsRequest.Types.Request
        {
            Digest = entry.Digest.ToMessage(),
            Data = ByteString.CopyFrom(entry.Bytes),
        }));
        var reply = await GrpcChannel.CallAsync("BatchUpdateBlobs",
            () => _cas.BatchUpdateBlobsAsync(request, Unary(cancel)).ResponseAsync, cancel).ConfigureAwait(false);
        foreach (var status in reply.Responses.Where(response => response.Status is { Code: not 0 })
                     .Select(response => RpcStatus.From(response.Status)))
        {
            throw new GrpcException(status.Code, $"a blob was not stored: {status.Code}: {status.Message}");
        }
    }

    private Task<Re.BatchReadBlobsResponse> BatchReadAsync(IEnumerable<Digest> digests, CancellationToken cancel)
    {
        var request = new Re.BatchReadBlobsRequest { InstanceName = Instance };
        request.Digests.AddRange(digests.Select(digest => digest.ToMessage()));
        return GrpcChannel.CallAsync("BatchReadBlobs", () => _cas.BatchReadBlobsAsync(request, Unary(cancel)).ResponseAsync, cancel);
    }

    private async Task<byte[]?> BatchReadAsync(Digest digest, CancellationToken cancel)
    {
        var reply = await BatchReadAsync([digest], cancel).ConfigureAwait(false);
        foreach (var response in reply.Responses)
        {
            if (response.Digest is null || Digest.From(response.Digest) != digest)
            {
                continue;
            }

            var status = response.Status is { } said ? RpcStatus.From(said) : new RpcStatus(GrpcStatusCode.Ok, "");
            if (status.Code == GrpcStatusCode.NotFound)
            {
                return null;
            }

            if (status.Code != GrpcStatusCode.Ok)
            {
                throw new GrpcException(status.Code, $"{digest} was not read: {status.Code}: {status.Message}");
            }

            return response.Data.Length <= digest.Size
                ? response.Data.ToByteArray()
                : throw new GrpcException(GrpcStatusCode.DataLoss, $"the server sent more than the {digest.Size} bytes of {digest}");
        }

        throw new GrpcException(GrpcStatusCode.Internal, $"BatchReadBlobs did not answer for {digest}");
    }

    /// <summary>Streams <paramref name="blob"/>, compressed when that is allowed and offered.</summary>
    private async Task StreamAsync(Blob blob, CancellationToken cancel)
    {
        var compressed = await UsesZstdAsync(cancel).ConfigureAwait(false);
        try
        {
            await (compressed ? WriteCompressedAsync(blob, cancel) : WriteAsync(blob, cancel)).ConfigureAwait(false);
        }
        catch (GrpcException error) when (error.Code == GrpcStatusCode.Cancelled && !cancel.IsCancellationRequested)
        {
            // Nobody canceled it: when the server resets the stream after an early answer, .NET may drop that answer and
            // end the call so. Whether the blob is there is what matters, and the server knows.
            if ((await FindMissingAsync([blob.Digest], cancel).ConfigureAwait(false)).Count > 0)
            {
                throw new GrpcException(GrpcStatusCode.Unavailable, $"ByteStream.Write: the answer was lost, and {blob.Digest} is not there", error);
            }
        }
    }

    /// <summary>
    /// One <c>ByteStream.Write</c>, whose messages <paramref name="send"/> writes. A server may answer before it has them
    /// all, when it holds the blob already or refuses it: its answer counts, and the rest is not sent.
    /// </summary>
    internal Task<Bs.WriteResponse> SendUploadAsync(
        Func<IClientStreamWriter<Bs.WriteRequest>, CancellationToken, Task> send, CancellationToken cancel) =>
        GrpcChannel.CallAsync("ByteStream.Write", async () =>
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            using var call = _byteStream.Write(_channel.Options(UploadDeadline, cancel));
            async Task SendAsync()
            {
                await send(call.RequestStream, stop.Token).ConfigureAwait(false);
                await call.RequestStream.CompleteAsync().ConfigureAwait(false);
            }

            var sending = SendAsync();
            if (await Task.WhenAny(sending, call.ResponseAsync).ConfigureAwait(false) == sending)
            {
                try
                {
                    await sending.ConfigureAwait(false);
                }
                catch (Exception error) when (error is RpcException or InvalidOperationException && Ended(call))
                {
                    // The call ended during a write. How it ended is what the answer says, below.
                }
                catch (Exception error) when (error is HttpRequestException or HttpIOException)
                {
                    // The connection takes nothing more. An answer that came before that still counts.
                    if (await Task.WhenAny(call.ResponseAsync, Task.Delay(AnswerGrace, cancel)).ConfigureAwait(false) != call.ResponseAsync)
                    {
                        cancel.ThrowIfCancellationRequested();
                        throw new GrpcException(GrpcStatusCode.Unavailable, $"ByteStream.Write: the connection was lost: {error.Message}", error);
                    }
                }

                return await call.ResponseAsync.ConfigureAwait(false);
            }

            // Nothing more is wanted. .NET may leave a write to a stream the server has reset waiting for good, so the
            // sender gets a moment to let go of its file, and no more.
            await stop.CancelAsync().ConfigureAwait(false);
            await Task.WhenAny(sending, Task.Delay(SenderGrace, cancel)).ConfigureAwait(false);
            _ = sending.ContinueWith(static ended => ended.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return await call.ResponseAsync.ConfigureAwait(false);
        }, cancel);

    /// <summary>
    /// Whether <paramref name="call"/> is over. An <see cref="InvalidOperationException"/> of a write says that it is, or
    /// that the sender itself is at fault, whose call nobody would end.
    /// </summary>
    private static bool Ended(AsyncClientStreamingCall<Bs.WriteRequest, Bs.WriteResponse> call)
    {
        try
        {
            _ = call.GetStatus();
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Streams <paramref name="blob"/> with <c>ByteStream.Write</c>.</summary>
    private async Task WriteAsync(Blob blob, CancellationToken cancel)
    {
        var resource = $"{Prefix}uploads/{Guid.NewGuid():D}/blobs/{blob.Digest.Hash}/{blob.Digest.Size}";
        var reply = await SendUploadAsync(async (requests, cancel) =>
        {
            Stream source = blob.Bytes is { } bytes ? new MemoryStream(bytes, writable: false) : File.OpenRead(blob.Path!);
            await using (source.ConfigureAwait(false))
            {
                var buffer = new byte[ChunkSize];
                long offset = 0;
                while (offset < blob.Digest.Size)
                {
                    var wanted = (int)Math.Min(ChunkSize, blob.Digest.Size - offset);
                    var read = await source.ReadAtLeastAsync(buffer.AsMemory(0, wanted), wanted, throwOnEndOfStream: false, cancel)
                        .ConfigureAwait(false);
                    if (read < wanted)
                    {
                        throw new IOException($"{blob.Path} changed while it was stored");
                    }

                    var request = new Bs.WriteRequest
                    {
                        WriteOffset = offset,
                        FinishWrite = offset + read == blob.Digest.Size,
                        Data = ByteString.CopyFrom(buffer, 0, read),
                    };
                    if (offset == 0)
                    {
                        request.ResourceName = resource;
                    }

                    await requests.WriteAsync(request, cancel).ConfigureAwait(false);
                    offset += read;
                }
            }
        }, cancel).ConfigureAwait(false);

        // A server that already holds the blob may stop the upload early and say so with its full size.
        if (reply.CommittedSize != blob.Digest.Size && reply.CommittedSize != -1)
        {
            throw new GrpcException(GrpcStatusCode.DataLoss,
                $"the server committed {reply.CommittedSize} of the {blob.Digest.Size} bytes of {blob.Digest}");
        }
    }

    /// <summary>Whether streamed blobs travel zstd-compressed: allowed, and offered by the server.</summary>
    private async Task<bool> UsesZstdAsync(CancellationToken cancel)
        => Compression && (await CapabilitiesAsync(cancel).ConfigureAwait(false)).Compressors.Contains(ServerCapabilities.Zstd);

    /// <summary>
    /// Reads <paramref name="digest"/> as zstd data and writes it, decompressed, to <paramref name="destination"/>: the
    /// chunks the server sends go through a pipe to a decompressor that runs beside the call, and more than the
    /// digest's size once decompressed is data loss.
    /// </summary>
    private async Task<bool> ReadCompressedAsync(Digest digest, Stream destination, CancellationToken cancel)
    {
        return await GrpcChannel.CallAsync("ByteStream.Read", async () =>
        {
            var pipe = new Pipe();
            var decompressing = DecompressAsync(pipe.Reader, destination, digest, cancel);
            using var call = _byteStream.Read(new Bs.ReadRequest { ResourceName = CompressedResourceOf(digest) }, Streaming(cancel));
            try
            {
                await foreach (var reply in call.ResponseStream.ReadAllAsync(cancel).ConfigureAwait(false))
                {
                    var flushed = await pipe.Writer.WriteAsync(reply.Data.Memory, cancel).ConfigureAwait(false);
                    if (flushed.IsCompleted)
                    {
                        // The decompressor stopped, on an error it raises below.
                        break;
                    }
                }
            }
            catch (RpcException error) when (error.StatusCode == StatusCode.NotFound)
            {
                await pipe.Writer.CompleteAsync(error).ConfigureAwait(false);
                await Settled(decompressing).ConfigureAwait(false);
                return false;
            }
            catch (Exception error)
            {
                await pipe.Writer.CompleteAsync(error).ConfigureAwait(false);
                await Settled(decompressing).ConfigureAwait(false);
                throw;
            }

            await pipe.Writer.CompleteAsync().ConfigureAwait(false);
            await decompressing.ConfigureAwait(false);
            return true;
        }, cancel).ConfigureAwait(false);
    }

    /// <summary>
    /// Decompresses what <paramref name="reader"/> gets into <paramref name="destination"/>, at most the digest's size.
    /// The memory libzstd takes for it is bounded by that size too: a frame may ask for a window of at most the size
    /// rounded up to a power of two, or of 8 MiB when that is more.
    /// </summary>
    private static async Task DecompressAsync(PipeReader reader, Stream destination, Digest digest, CancellationToken cancel)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(ChunkSize);
        try
        {
            var window = BitOperations.Log2(BitOperations.RoundUpToPowerOf2((ulong)digest.Size));
            var options = new ZstdDecompressionOptions { MaxWindowLog = Math.Clamp(window, LeastWindowLog, MostWindowLog) };
            var zstd = new ZstdStream(reader.AsStream(leaveOpen: true), options, leaveOpen: true);
            await using (zstd.ConfigureAwait(false))
            {
                long written = 0;
                int read;
                while ((read = await zstd.ReadAsync(buffer.AsMemory(0, ChunkSize), cancel).ConfigureAwait(false)) > 0)
                {
                    written += read;
                    if (written > digest.Size)
                    {
                        throw new GrpcException(GrpcStatusCode.DataLoss, $"the server sent more than the {digest.Size} bytes of {digest}");
                    }

                    await destination.WriteAsync(buffer.AsMemory(0, read), cancel).ConfigureAwait(false);
                }
            }
        }
        catch (ZstdException error)
        {
            throw new GrpcException(GrpcStatusCode.DataLoss, $"the zstd data the server sent for {digest} is broken: {error.Message}", error);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            await reader.CompleteAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Waits for <paramref name="task"/> and drops its error: the caller already has the one that matters.</summary>
    private static async Task Settled(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception error) when (error is GrpcException or IOException or InvalidOperationException or RpcException or OperationCanceledException)
        {
            // The decompressor stopped because the call did; the call's own error is the one to report.
        }
    }

    /// <summary>
    /// Streams <paramref name="blob"/> zstd-compressed with <c>ByteStream.Write</c>: the compressed bytes go out in
    /// chunks as they are made, each write offset the compressed bytes sent before it, as the API asks.
    /// </summary>
    private async Task WriteCompressedAsync(Blob blob, CancellationToken cancel)
    {
        var resource = $"{Prefix}uploads/{Guid.NewGuid():D}/compressed-blobs/zstd/{blob.Digest.Hash}/{blob.Digest.Size}";
        WriteChunks? sent = null;
        var reply = await SendUploadAsync(async (requests, cancel) =>
        {
            var chunks = sent = new WriteChunks(requests, resource, cancel);
            Stream source = blob.Bytes is { } bytes ? new MemoryStream(bytes, writable: false) : File.OpenRead(blob.Path!);
            await using (source.ConfigureAwait(false))
            {
                var zstd = new ZstdStream(chunks, new ZstdCompressionOptions { Level = CompressionLevel }, leaveOpen: true);
                await using (zstd.ConfigureAwait(false))
                {
                    var buffer = new byte[ChunkSize];
                    long offset = 0;
                    while (offset < blob.Digest.Size)
                    {
                        var wanted = (int)Math.Min(ChunkSize, blob.Digest.Size - offset);
                        var read = await source.ReadAtLeastAsync(buffer.AsMemory(0, wanted), wanted, throwOnEndOfStream: false, cancel)
                            .ConfigureAwait(false);
                        if (read < wanted)
                        {
                            throw new IOException($"{blob.Path} changed while it was stored");
                        }

                        await zstd.WriteAsync(buffer.AsMemory(0, read), cancel).ConfigureAwait(false);
                        offset += read;
                    }
                }
            }

            await chunks.FinishAsync().ConfigureAwait(false);
        }, cancel).ConfigureAwait(false);

        // -1: the server already held the blob and stopped the upload early. The compressed bytes count only when all of them
        // were given out, if only to a write the answer came during; a number for part of them is a loss.
        if (reply.CommittedSize != -1 && reply.CommittedSize != blob.Digest.Size && reply.CommittedSize != sent?.Total)
        {
            throw new GrpcException(GrpcStatusCode.DataLoss,
                $"the server committed {reply.CommittedSize} bytes of the compressed {blob.Digest}, {(sent?.Total is { } total ? $"of {total} sent" : "before all of them were sent")}");
        }
    }

    private string Prefix => Instance.Length > 0 ? Instance.TrimEnd('/') + "/" : "";

    private string ResourceOf(Digest digest) => $"{Prefix}blobs/{digest.Hash}/{digest.Size}";

    private string CompressedResourceOf(Digest digest) => $"{Prefix}compressed-blobs/zstd/{digest.Hash}/{digest.Size}";

    /// <summary>
    /// What a compressing <see cref="ZstdStream"/> writes, cut into <c>WriteRequest</c>s of <see cref="ChunkSize"/>
    /// bytes; the last one, with <c>finish_write</c>, goes out on <see cref="FinishAsync"/>.
    /// </summary>
    private sealed class WriteChunks(IClientStreamWriter<Bs.WriteRequest> requests, string resource, CancellationToken cancel) : Stream
    {
        private readonly byte[] _buffer = new byte[ChunkSize];
        private int _length;
        private long _sent;
        private long _total = -1;

        /// <summary>
        /// All the compressed bytes, once the last of them were given out to be sent; null before that. It is known before
        /// the server can have them, and may be read while that last write is still under way.
        /// </summary>
        public long? Total => Interlocked.Read(ref _total) is >= 0 and var total ? total : null;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (!buffer.IsEmpty)
            {
                var taken = Math.Min(buffer.Length, _buffer.Length - _length);
                buffer[..taken].CopyTo(_buffer.AsMemory(_length));
                _length += taken;
                buffer = buffer[taken..];
                if (_length == _buffer.Length)
                {
                    await SendAsync(finish: false).ConfigureAwait(false);
                }
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        /// <summary>Sends what is left, as the last request.</summary>
        public Task FinishAsync() => SendAsync(finish: true);

        public override void Flush()
        {
        }

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException("written to asynchronously only");

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        private async Task SendAsync(bool finish)
        {
            var request = new Bs.WriteRequest
            {
                WriteOffset = _sent,
                FinishWrite = finish,
                Data = ByteString.CopyFrom(_buffer, 0, _length),
            };
            if (_sent == 0)
            {
                request.ResourceName = resource;
            }

            if (finish)
            {
                Interlocked.Exchange(ref _total, _sent + _length);
            }

            await requests.WriteAsync(request, cancel).ConfigureAwait(false);
            _sent += _length;
            _length = 0;
        }
    }
}

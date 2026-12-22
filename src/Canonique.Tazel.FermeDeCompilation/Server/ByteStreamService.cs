// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Grpc.Core;
using Bs = Google.Bytestream;

namespace Canonique.Tazel.FermeDeCompilation.Server;

/// <summary>
/// Large blobs, in pieces. They are read as <c>[instance/]blobs/hash/size</c> and written as
/// <c>[instance/]uploads/id/blobs/hash/size</c>. An upload that breaks off begins anew: what came is not kept.
/// </summary>
internal sealed class ByteStreamService(FermeSettings settings, FermeStore store) : Bs.ByteStream.ByteStreamBase
{
    // Below the size at which .NET puts an array on the large object heap.
    private const int ChunkSize = 64 * 1024;

    /// <inheritdoc/>
    public override async Task Read(Bs.ReadRequest request, IServerStreamWriter<Bs.ReadResponse> responseStream, ServerCallContext context)
    {
        var digest = DigestIn(request.ResourceName, upload: false);
        if (request.ReadOffset < 0 || request.ReadOffset > digest.Size)
        {
            throw new RpcException(new Status(StatusCode.OutOfRange, $"{request.ReadOffset} is not within the {digest.Size} bytes of {digest}"));
        }

        if (request.ReadLimit < 0)
        {
            throw Requests.Invalid("the limit of what to read is negative");
        }

        var reader = store.OpenRead(digest, request.ReadOffset)
            ?? throw new RpcException(new Status(StatusCode.NotFound, $"{digest} is not here"));
        await using (reader.ConfigureAwait(false))
        {
            var left = request.ReadLimit > 0 ? request.ReadLimit : long.MaxValue;
            var buffer = new byte[ChunkSize];
            try
            {
                while (left > 0 && await reader.ReadAsync(buffer.AsMemory(0, (int)Math.Min(left, ChunkSize)), context.CancellationToken)
                           .ConfigureAwait(false) is > 0 and var read)
                {
                    left -= read;
                    await responseStream.WriteAsync(new Bs.ReadResponse { Data = ByteString.CopyFrom(buffer, 0, read) }, context.CancellationToken)
                        .ConfigureAwait(false);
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

            var name = requestStream.Current.ResourceName;
            var digest = DigestIn(name, upload: true);
            var upload = store.BeginUpload(digest);
            await using (upload.ConfigureAwait(false))
            {
                while (true)
                {
                    var message = requestStream.Current;
                    if (message.ResourceName.Length > 0 && message.ResourceName != name)
                    {
                        throw Requests.Invalid("the name changed within the upload");
                    }

                    if (message.WriteOffset != upload.Written)
                    {
                        throw Requests.Invalid($"bytes from {message.WriteOffset} on came where those from {upload.Written} on were due");
                    }

                    await upload.WriteAsync(message.Data.Memory, idle.Token).ConfigureAwait(false);
                    if (message.FinishWrite)
                    {
                        break;
                    }

                    idle.CancelAfter(settings.UploadIdle);
                    if (!await requestStream.MoveNext(idle.Token).ConfigureAwait(false))
                    {
                        throw Requests.Invalid($"the upload ended after {upload.Written} of {digest.Size} bytes without being finished");
                    }
                }

                await upload.CommitAsync().ConfigureAwait(false);
            }

            return new Bs.WriteResponse { CommittedSize = digest.Size };
        }
        catch (StoreException error)
        {
            throw new RpcException(Requests.StatusOf(error));
        }
        catch (OperationCanceledException error) when (!context.CancellationToken.IsCancellationRequested)
        {
            throw new RpcException(new Status(StatusCode.DeadlineExceeded, $"nothing came for {settings.UploadIdle}", error));
        }
    }

    /// <inheritdoc/>
    public override Task<Bs.QueryWriteStatusResponse> QueryWriteStatus(Bs.QueryWriteStatusRequest request, ServerCallContext context)
    {
        var digest = DigestIn(request.ResourceName, upload: true);
        return store.Missing([digest]).Count == 0
            ? Task.FromResult(new Bs.QueryWriteStatusResponse { CommittedSize = digest.Size, Complete = true })
            : throw new RpcException(new Status(StatusCode.NotFound, $"there is nothing of {digest}; begin anew"));
    }

    private BlobDigest DigestIn(string name, bool upload)
    {
        var prefix = settings.Instance.Length > 0 ? settings.Instance + "/" : "";
        if (!name.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw new RpcException(new Status(StatusCode.NotFound, $"'{name}' is not of the instance '{settings.Instance}'"));
        }

        var parts = name[prefix.Length..].Split('/');
        // An upload may have more after the size, for people to read; the API says to ignore it.
        var blob = upload ? parts.Length >= 5 && parts[0] == "uploads" && parts[1].Length > 0 ? 2 : -1 : parts.Length == 3 ? 0 : -1;
        return blob >= 0 && parts[blob] == "blobs" &&
            long.TryParse(parts[blob + 2], NumberStyles.None, CultureInfo.InvariantCulture, out var size) &&
            BlobDigest.TryCreate(parts[blob + 1], size, out var digest)
                ? digest
                : throw Requests.Invalid($"'{name}' does not name a blob as {(upload ? "uploads/id/blobs/hash/size" : "blobs/hash/size")}");
    }
}

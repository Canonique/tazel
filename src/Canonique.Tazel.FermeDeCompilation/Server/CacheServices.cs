// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Build.Bazel.Semver;
using Google.Protobuf;
using Grpc.Core;
using Re = Build.Bazel.Remote.Execution.V2;

namespace Canonique.Tazel.FermeDeCompilation.Server;

/// <summary>Says what this server offers: a cache with SHA-256 digests, and no execution yet.</summary>
internal sealed class CapabilitiesService(FermeSettings settings) : Re.Capabilities.CapabilitiesBase
{
    /// <inheritdoc/>
    public override Task<Re.ServerCapabilities> GetCapabilities(Re.GetCapabilitiesRequest request, ServerCallContext context)
    {
        Requests.CheckInstance(settings, request.InstanceName);
        var cache = new Re.CacheCapabilities
        {
            ActionCacheUpdateCapabilities = new Re.ActionCacheUpdateCapabilities
            {
                // Of this client, so one that may only read does not try to write.
                UpdateEnabled = AccessInterceptor.ScopesOf(context).HasFlag(Scopes.CacheWrite),
            },
            MaxBatchTotalSizeBytes = settings.MaxBatchBytes,
            MaxCasBlobSizeBytes = settings.Limits.MaxBlobBytes,
            SymlinkAbsolutePathStrategy = Re.SymlinkAbsolutePathStrategy.Types.Value.Disallowed,
        };
        cache.DigestFunctions.Add(Re.DigestFunction.Types.Value.Sha256);
        return Task.FromResult(new Re.ServerCapabilities
        {
            CacheCapabilities = cache,
            LowApiVersion = new SemVer { Major = 2, Minor = 0 },
            HighApiVersion = new SemVer { Major = 2, Minor = 3 },
        });
    }
}

/// <summary>The blobs, small ones many at a time; <see cref="ByteStreamService"/> has the large ones.</summary>
internal sealed class StorageService(FermeSettings settings, FermeStore store) : Re.ContentAddressableStorage.ContentAddressableStorageBase
{
    /// <inheritdoc/>
    public override Task<Re.FindMissingBlobsResponse> FindMissingBlobs(Re.FindMissingBlobsRequest request, ServerCallContext context)
    {
        Requests.Check(settings, request.InstanceName, request.DigestFunction);
        var response = new Re.FindMissingBlobsResponse();
        response.MissingBlobDigests.AddRange(store.Missing(request.BlobDigests.Select(digest => Requests.DigestOf(digest, "a blob")))
            .Select(digest => new Re.Digest { Hash = digest.Hash, SizeBytes = digest.Size }));
        return Task.FromResult(response);
    }

    /// <inheritdoc/>
    public override async Task<Re.BatchUpdateBlobsResponse> BatchUpdateBlobs(Re.BatchUpdateBlobsRequest request, ServerCallContext context)
    {
        Requests.Check(settings, request.InstanceName, request.DigestFunction);
        CheckBatch(Requests.Total(request.Requests.Select(blob => (long)blob.Data.Length)));
        var response = new Re.BatchUpdateBlobsResponse();
        foreach (var blob in request.Requests)
        {
            response.Responses.Add(new Re.BatchUpdateBlobsResponse.Types.Response
            {
                Digest = blob.Digest,
                Status = await StoreAsync(blob, context.CancellationToken).ConfigureAwait(false),
            });
        }

        return response;
    }

    /// <inheritdoc/>
    public override async Task<Re.BatchReadBlobsResponse> BatchReadBlobs(Re.BatchReadBlobsRequest request, ServerCallContext context)
    {
        Requests.Check(settings, request.InstanceName, request.DigestFunction);
        var digests = request.Digests.Select(digest => Requests.DigestOf(digest, "a blob")).Distinct().ToList();
        CheckBatch(Requests.Total(digests.Select(digest => digest.Size)));
        var response = new Re.BatchReadBlobsResponse();
        foreach (var digest in digests)
        {
            var bytes = await BlobReading.ReadAllAsync(store, digest, context.CancellationToken).ConfigureAwait(false);
            response.Responses.Add(new Re.BatchReadBlobsResponse.Types.Response
            {
                Digest = new Re.Digest { Hash = digest.Hash, SizeBytes = digest.Size },
                Data = bytes is null ? ByteString.Empty : UnsafeByteOperations.UnsafeWrap(bytes),
                Status = bytes is null ? StatusOf(new Status(StatusCode.NotFound, $"{digest} is not here")) : new Google.Rpc.Status(),
            });
        }

        return response;
    }

    private static Google.Rpc.Status StatusOf(Status status) => new() { Code = (int)status.StatusCode, Message = status.Detail };

    private async Task<Google.Rpc.Status> StoreAsync(Re.BatchUpdateBlobsRequest.Types.Request blob, CancellationToken cancel)
    {
        // One blob that is wrong does not keep the others out.
        try
        {
            if (blob.Compressor != Re.Compressor.Types.Value.Identity)
            {
                throw Requests.Invalid($"the compressor {blob.Compressor} is not offered in a batch");
            }

            await store.PutAsync(Requests.DigestOf(blob.Digest, "a blob"), blob.Data.Memory, cancel).ConfigureAwait(false);
            return new Google.Rpc.Status();
        }
        catch (RpcException error)
        {
            return StatusOf(error.Status);
        }
        catch (StoreException error)
        {
            return StatusOf(Requests.StatusOf(error));
        }
    }

    private void CheckBatch(long total)
    {
        if (total > settings.MaxBatchBytes)
        {
            throw Requests.Invalid($"a batch may have {settings.MaxBatchBytes} bytes; this one has {total}");
        }
    }
}

/// <summary>The results of actions.</summary>
internal sealed class ActionCacheService(FermeSettings settings, FermeStore store) : Re.ActionCache.ActionCacheBase
{
    // A Tree is read whole, to see what it names; one of a hundred thousand files has some 10 MiB.
    private const long MaxTreeBytes = 64L << 20;

    /// <inheritdoc/>
    public override Task<Re.ActionResult> GetActionResult(Re.GetActionResultRequest request, ServerCallContext context)
    {
        Requests.Check(settings, request.InstanceName, request.DigestFunction);
        var action = Requests.DigestOf(request.ActionDigest, "the action");
        return store.GetResult(action) is { } result
            ? Task.FromResult(Re.ActionResult.Parser.ParseFrom(result))
            : throw new RpcException(new Status(StatusCode.NotFound, $"there is no result of {action}"));
    }

    /// <inheritdoc/>
    public override async Task<Re.ActionResult> UpdateActionResult(Re.UpdateActionResultRequest request, ServerCallContext context)
    {
        Requests.Check(settings, request.InstanceName, request.DigestFunction);
        var action = Requests.DigestOf(request.ActionDigest, "the action");
        var result = request.ActionResult ?? throw Requests.Invalid("there is no result to store");
        try
        {
            store.PutResult(action, result.ToByteArray(), await NeededAsync(result, context.CancellationToken).ConfigureAwait(false));
        }
        catch (StoreException error)
        {
            throw new RpcException(Requests.StatusOf(error));
        }

        return result;
    }

    // Every blob a client reads to use the result, those its trees name included.
    private async Task<List<BlobDigest>> NeededAsync(Re.ActionResult result, CancellationToken cancel)
    {
        var needed = result.OutputFiles.Select(file => Requests.DigestOf(file.Digest, $"the output {file.Path}")).ToList();
        needed.AddRange(new[] { result.StdoutDigest, result.StderrDigest }.Where(digest => digest is not null)
            .Select(digest => Requests.DigestOf(digest, "what the action printed")));
        foreach (var directory in result.OutputDirectories)
        {
            if (directory.TreeDigest is null)
            {
                throw Requests.Invalid($"the output {directory.Path} has no Tree");
            }

            var digest = Requests.DigestOf(directory.TreeDigest, $"the output {directory.Path}");
            needed.Add(digest);
            var tree = await TreeAsync(digest, cancel).ConfigureAwait(false);
            needed.AddRange(tree.Children.Append(tree.Root ?? new Re.Directory()).SelectMany(one => one.Files)
                .Select(file => Requests.DigestOf(file.Digest, $"{file.Name} in {directory.Path}")));
        }

        return needed;
    }

    private async Task<Re.Tree> TreeAsync(BlobDigest digest, CancellationToken cancel)
    {
        if (digest.Size > MaxTreeBytes)
        {
            throw Requests.Invalid($"the Tree {digest} is larger than {MaxTreeBytes} bytes");
        }

        var bytes = await BlobReading.ReadAllAsync(store, digest, cancel).ConfigureAwait(false)
            ?? throw new StoreException(StoreRefusal.MissingBlobs, $"the Tree {digest} is not here") { Missing = [digest] };
        try
        {
            return Re.Tree.Parser.ParseFrom(bytes);
        }
        catch (InvalidProtocolBufferException error)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, $"{digest} is not a Tree", error));
        }
    }
}

/// <summary>Reads whole blobs of the store.</summary>
internal static class BlobReading
{
    /// <summary>The bytes of <paramref name="digest"/>, or null when the store does not have it, or found it damaged.</summary>
    public static async Task<byte[]?> ReadAllAsync(FermeStore store, BlobDigest digest, CancellationToken cancel)
    {
        var reader = store.OpenRead(digest);
        if (reader is null)
        {
            return null;
        }

        await using (reader.ConfigureAwait(false))
        {
            var bytes = new byte[digest.Size];
            var read = 0;
            try
            {
                while (await reader.ReadAsync(bytes.AsMemory(read), cancel).ConfigureAwait(false) is > 0 and var more)
                {
                    read += more;
                }
            }
            catch (StoreException error) when (error.Refusal == StoreRefusal.Damaged)
            {
                // Nothing of it was sent yet, and it is gone now: to the client it is simply not here.
                return null;
            }

            return bytes;
        }
    }
}

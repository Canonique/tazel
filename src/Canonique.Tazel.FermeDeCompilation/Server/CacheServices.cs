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

/// <summary>Says what this server offers: a cache with SHA-256 digests, and execution when it was set to.</summary>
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
        // Of ByteStream only: batches take and give blobs as they are.
        cache.SupportedCompressors.Add(Re.Compressor.Types.Value.Zstd);
        var capabilities = new Re.ServerCapabilities
        {
            CacheCapabilities = cache,
            LowApiVersion = new SemVer { Major = 2, Minor = 0 },
            HighApiVersion = new SemVer { Major = 2, Minor = 3 },
        };
        if (settings.Execution is not null)
        {
            var execution = new Re.ExecutionCapabilities
            {
                DigestFunction = Re.DigestFunction.Types.Value.Sha256,
                ExecEnabled = AccessInterceptor.ScopesOf(context).HasFlag(Scopes.Execute),
                ExecutionPriorityCapabilities = new Re.PriorityCapabilities(),
            };
            execution.DigestFunctions.Add(Re.DigestFunction.Types.Value.Sha256);
            execution.ExecutionPriorityCapabilities.Priorities.Add(new Re.PriorityCapabilities.Types.PriorityRange
            {
                MinPriority = ExecutionService.MinPriority,
                MaxPriority = ExecutionService.MaxPriority,
            });
            capabilities.ExecutionCapabilities = execution;
        }

        return Task.FromResult(capabilities);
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
            store.PutResult(action, result.ToByteArray(), await ResultBlobs.OfAsync(store, result, context.CancellationToken).ConfigureAwait(false));
        }
        catch (StoreException error)
        {
            throw new RpcException(Requests.StatusOf(error));
        }

        return result;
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

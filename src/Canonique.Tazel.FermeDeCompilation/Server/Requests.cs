// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using Grpc.Core;
using Re = Build.Bazel.Remote.Execution.V2;

namespace Canonique.Tazel.FermeDeCompilation.Server;

/// <summary>What every service checks of a request, and the status it answers a refusal of the store with.</summary>
internal static class Requests
{
    /// <summary>Checks that a request is for this server's instance and names its blobs with SHA-256.</summary>
    public static void Check(FermeSettings settings, string instance, Re.DigestFunction.Types.Value function)
    {
        CheckInstance(settings, instance);
        // Unknown is what clients from before v2.3 send, which had one function a server.
        if (function is not (Re.DigestFunction.Types.Value.Sha256 or Re.DigestFunction.Types.Value.Unknown))
        {
            throw Invalid($"the digest function {function} is not offered; SHA256 is");
        }
    }

    /// <summary>Checks that <paramref name="instance"/> is this server's.</summary>
    public static void CheckInstance(FermeSettings settings, string instance)
    {
        if (instance != settings.Instance)
        {
            throw new RpcException(new Status(StatusCode.NotFound, $"there is no instance '{instance}' here"));
        }
    }

    /// <summary>The digest of <paramref name="message"/>.</summary>
    public static BlobDigest DigestOf(Re.Digest? message, string what) =>
        message is not null && BlobDigest.TryCreate(message.Hash, message.SizeBytes, out var digest)
            ? digest
            : throw Invalid($"{what} is not a SHA-256 in lower case and a size");

    /// <summary>A request that is wrong whatever the state of the server.</summary>
    public static RpcException Invalid(string message) => new(new Status(StatusCode.InvalidArgument, message));

    /// <summary>The status of a refusal of the store.</summary>
    public static Status StatusOf(StoreException error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new Status(error.Refusal switch
        {
            StoreRefusal.WrongContent or StoreRefusal.TooLarge => StatusCode.InvalidArgument,
            StoreRefusal.Full => StatusCode.ResourceExhausted,
            StoreRefusal.MissingBlobs => StatusCode.FailedPrecondition,
            StoreRefusal.Damaged => StatusCode.DataLoss,
            _ => StatusCode.Internal,
        }, error.Message, error);
    }

    /// <summary>The sum of the sizes, which clients choose, without running over.</summary>
    public static long Total(IEnumerable<long> sizes) =>
        sizes.Aggregate(0L, static (total, size) => size > long.MaxValue - total ? long.MaxValue : total + size);
}

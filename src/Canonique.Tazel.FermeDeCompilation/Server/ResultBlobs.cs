// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Grpc.Core;
using Re = Build.Bazel.Remote.Execution.V2;

namespace Canonique.Tazel.FermeDeCompilation.Server;

/// <summary>Every blob a client reads to use a result, those its trees name included.</summary>
internal static class ResultBlobs
{
    // A Tree is read whole, to see what it names; one of a hundred thousand files has some 10 MiB.
    private const long MaxTreeBytes = 64L << 20;

    /// <summary>The blobs of <paramref name="result"/>.</summary>
    /// <exception cref="RpcException">The result is not one.</exception>
    /// <exception cref="StoreException">One of its trees is not here, so what that names is not known.</exception>
    public static async Task<List<BlobDigest>> OfAsync(FermeStore store, Re.ActionResult result, CancellationToken cancel)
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
            var tree = await TreeAsync(store, digest, cancel).ConfigureAwait(false);
            needed.AddRange(tree.Children.Append(tree.Root ?? new Re.Directory()).SelectMany(one => one.Files)
                .Select(file => Requests.DigestOf(file.Digest, $"{file.Name} in {directory.Path}")));
        }

        return needed;
    }

    private static async Task<Re.Tree> TreeAsync(FermeStore store, BlobDigest digest, CancellationToken cancel)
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

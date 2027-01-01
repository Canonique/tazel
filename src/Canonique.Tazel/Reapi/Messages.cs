// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using Re = Build.Bazel.Remote.Execution.V2;
using Rpc = Google.Rpc;

namespace Canonique.Tazel.Reapi;

// What Tazel reads of the messages of the Remote Execution API v2. The messages themselves are the classes generated
// from the vendored .proto files (Canonique.Tazel.Reapi); these records hold the parts Tazel uses, checked as
// they are read, so the rest of Tazel never handles a generated class.

/// <summary>A <c>Digest</c>: the SHA-256 of a blob, as lower-case hexadecimal, and its size.</summary>
internal readonly record struct Digest(string Hash, long Size)
{
    /// <summary>The digest of the empty blob, which every server holds without being given it.</summary>
    public static readonly Digest Empty = Of([]);

    /// <summary>The digest of <paramref name="bytes"/>.</summary>
    public static Digest Of(ReadOnlySpan<byte> bytes) => new(Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.Length);

    /// <summary>Whether <paramref name="hash"/> is a SHA-256 written as Tazel and the API write it.</summary>
    public static bool IsHash(string hash) =>
        hash.Length == 64 && hash.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>The digests of what <see cref="MissingBlobs"/> read; null when it is nothing.</summary>
    public static IReadOnlyList<Digest>? ListOf(IReadOnlyList<(string Hash, long Size)> named) =>
        named.Count == 0 ? null : [.. named.Select(blob => new Digest(blob.Hash, blob.Size))];

    /// <summary>The message of this digest.</summary>
    public Re.Digest ToMessage() => new() { Hash = Hash, SizeBytes = Size };

    /// <summary>Reads a digest; one whose hash is not a SHA-256 or whose size is negative is refused.</summary>
    public static Digest From(Re.Digest? message) =>
        message is not null && IsHash(message.Hash) && message.SizeBytes >= 0
            ? new Digest(message.Hash, message.SizeBytes)
            : throw new GrpcException(GrpcStatusCode.Internal, "a digest is not a SHA-256 and a size");

    public override string ToString() => $"{Hash}/{Size}";
}

/// <summary>A <c>google.rpc.Status</c>.</summary>
internal readonly record struct RpcStatus(GrpcStatusCode Code, string Message)
{
    /// <summary>The blobs that the server names as missing, if it does: once they are uploaded, the same call can work.</summary>
    public IReadOnlyList<Digest>? Missing { get; init; }

    public static RpcStatus From(Rpc.Status message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return new RpcStatus(message.Code is >= 0 and <= 16 ? (GrpcStatusCode)message.Code : GrpcStatusCode.Unknown,
            message.Message)
        {
            Missing = Digest.ListOf(MissingBlobs.NamedIn(message)),
        };
    }
}

/// <summary>What a server offers, from <c>ServerCapabilities</c>.</summary>
internal sealed record ServerCapabilities
{
    /// <summary><c>DigestFunction.Value.SHA256</c>.</summary>
    public const int Sha256 = (int)Re.DigestFunction.Types.Value.Sha256;

    /// <summary><c>Compressor.Value.ZSTD</c>.</summary>
    public const int Zstd = (int)Re.Compressor.Types.Value.Zstd;

    /// <summary>Whether the server has a cache (<c>cache_capabilities</c>).</summary>
    public bool HasCache { get; init; }

    /// <summary>The digest functions of its cache.</summary>
    public IReadOnlyList<long> CacheDigestFunctions { get; init; } = [];

    /// <summary>Whether clients may write to its action cache.</summary>
    public bool UpdateEnabled { get; init; }

    /// <summary>The largest total of a batch it takes, in bytes; 0 for no limit.</summary>
    public long MaxBatchTotalSize { get; init; }

    /// <summary>The compressors its CAS offers.</summary>
    public IReadOnlyList<long> Compressors { get; init; } = [];

    /// <summary>Whether the server has an executor (<c>execution_capabilities</c>).</summary>
    public bool HasExecution { get; init; }

    /// <summary>Whether it runs actions.</summary>
    public bool ExecEnabled { get; init; }

    /// <summary>The digest functions of its executor.</summary>
    public IReadOnlyList<long> ExecutionDigestFunctions { get; init; } = [];

    /// <summary>The lowest and highest versions of the API it speaks, as <c>major.minor</c>; empty when it does not say.</summary>
    public string LowApi { get; init; } = "";

    /// <inheritdoc cref="LowApi"/>
    public string HighApi { get; init; } = "";

    /// <summary>Whether its cache takes SHA-256 digests.</summary>
    public bool CacheTakesSha256 => CacheDigestFunctions.Contains(Sha256);

    /// <summary>Whether its executor takes SHA-256 digests.</summary>
    public bool ExecutionTakesSha256 => ExecutionDigestFunctions.Contains(Sha256);

    public static ServerCapabilities From(Re.ServerCapabilities message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var capabilities = new ServerCapabilities
        {
            LowApi = message.LowApiVersion is { } low ? $"{low.Major}.{low.Minor}" : "",
            HighApi = message.HighApiVersion is { } high ? $"{high.Major}.{high.Minor}" : "",
        };
        if (message.CacheCapabilities is { } cache)
        {
            capabilities = capabilities with
            {
                HasCache = true,
                CacheDigestFunctions = cache.DigestFunctions.Select(function => (long)function).ToList(),
                UpdateEnabled = cache.ActionCacheUpdateCapabilities?.UpdateEnabled ?? false,
                MaxBatchTotalSize = Math.Max(0, cache.MaxBatchTotalSizeBytes),
                Compressors = cache.SupportedCompressors.Select(compressor => (long)compressor).ToList(),
            };
        }

        if (message.ExecutionCapabilities is { } execution)
        {
            // digest_function is the one of servers before v2.3; digest_functions lists them all from v2.3.
            var functions = execution.DigestFunctions.Select(function => (long)function)
                .Append((long)execution.DigestFunction).Distinct().ToList();
            capabilities = capabilities with
            {
                HasExecution = true,
                ExecEnabled = execution.ExecEnabled,
                ExecutionDigestFunctions = functions,
            };
        }

        return capabilities;
    }
}

/// <summary>A file of an <c>ActionResult</c>: its path, digest and whether it runs, and its bytes when sent inline.</summary>
internal sealed record ResultFile(string Path, Digest Digest, bool IsExecutable, byte[]? Contents);

/// <summary>An <c>ActionResult</c> of an action a server ran, with what Tazel reads of it.</summary>
internal sealed record ExecutedResult
{
    public IReadOnlyList<ResultFile> Files { get; init; } = [];

    /// <summary>The paths of outputs that are directories or symbolic links, which no action of Tazel declares.</summary>
    public IReadOnlyList<string> OtherOutputs { get; init; } = [];

    public int ExitCode { get; init; }

    public byte[]? StdoutRaw { get; init; }

    public Digest? StdoutDigest { get; init; }

    public byte[]? StderrRaw { get; init; }

    public Digest? StderrDigest { get; init; }

    public static ExecutedResult From(Re.ActionResult message)
    {
        ArgumentNullException.ThrowIfNull(message);
#pragma warning disable CS0612 // output_file_symlinks and output_directory_symlinks are deprecated, still sent by older servers.
        var others = message.OutputDirectories.Select(directory => directory.Path)
            .Concat(message.OutputFileSymlinks.Select(link => link.Path))
            .Concat(message.OutputDirectorySymlinks.Select(link => link.Path))
            .Concat(message.OutputSymlinks.Select(link => link.Path)).ToList();
#pragma warning restore CS0612
        return new ExecutedResult
        {
            Files = message.OutputFiles.Select(FileOf).ToList(),
            OtherOutputs = others,
            ExitCode = message.ExitCode,
            StdoutRaw = message.StdoutRaw.IsEmpty ? null : message.StdoutRaw.ToByteArray(),
            StdoutDigest = message.StdoutDigest is { } stdout ? Digest.From(stdout) : null,
            StderrRaw = message.StderrRaw.IsEmpty ? null : message.StderrRaw.ToByteArray(),
            StderrDigest = message.StderrDigest is { } stderr ? Digest.From(stderr) : null,
        };
    }

    private static ResultFile FileOf(Re.OutputFile file) =>
        file.Path.Length > 0 && file.Digest is not null
            ? new ResultFile(file.Path, Digest.From(file.Digest), file.IsExecutable,
                file.Contents.IsEmpty ? null : file.Contents.ToByteArray())
            : throw new GrpcException(GrpcStatusCode.Internal, "an output file of a result has no path or no digest");
}

/// <summary>A <c>google.longrunning.Operation</c> of an execution, with its <c>ExecuteResponse</c> once it is done.</summary>
internal sealed record ExecuteOperation(string Name, bool Done, RpcStatus? Error, ExecuteResponse? Response)
{
    public static ExecuteOperation From(Google.LongRunning.Operation message)
    {
        ArgumentNullException.ThrowIfNull(message);
        RpcStatus? error = message.ResultCase == Google.LongRunning.Operation.ResultOneofCase.Error
            ? RpcStatus.From(message.Error)
            : null;
        ExecuteResponse? response = null;
        if (message.ResultCase == Google.LongRunning.Operation.ResultOneofCase.Response)
        {
            response = message.Response.TryUnpack<Re.ExecuteResponse>(out var unpacked)
                ? ExecuteResponse.From(unpacked)
                : throw new GrpcException(GrpcStatusCode.Internal,
                    $"an execution answered with {message.Response.TypeUrl}, not an ExecuteResponse");
        }

        return new ExecuteOperation(message.Name, message.Done, error, response);
    }
}

/// <summary>An <c>ExecuteResponse</c>.</summary>
internal sealed record ExecuteResponse(ExecutedResult? Result, bool CachedResult, RpcStatus? Status, string Message)
{
    public static ExecuteResponse From(Re.ExecuteResponse message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return new ExecuteResponse(message.Result is { } result ? ExecutedResult.From(result) : null, message.CachedResult,
            message.Status is { } status ? RpcStatus.From(status) : null, message.Message);
    }
}

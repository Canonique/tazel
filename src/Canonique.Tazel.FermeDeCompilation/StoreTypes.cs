// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;

namespace Canonique.Tazel.FermeDeCompilation;

/// <summary>Why a store refused something; the services answer each with a status of its own.</summary>
public enum StoreRefusal
{
    /// <summary>Something else.</summary>
    None,

    /// <summary>The bytes are not those the digest names.</summary>
    WrongContent,

    /// <summary>The blob is larger than the store takes.</summary>
    TooLarge,

    /// <summary>There is no room, with everything that may go gone.</summary>
    Full,

    /// <summary>A result names blobs the store does not have.</summary>
    MissingBlobs,

    /// <summary>Another process has the store open.</summary>
    InUse,
}

/// <summary>A store refused something.</summary>
public sealed class StoreException : Exception
{
    /// <summary>A refusal and what to say about it.</summary>
    public StoreException(StoreRefusal refusal, string message, Exception? inner = null)
        : base(message, inner) => Refusal = refusal;

    /// <summary>A refusal of no kind.</summary>
    public StoreException(string message)
        : base(message)
    {
    }

    /// <summary>A refusal of no kind and its cause.</summary>
    public StoreException(string message, Exception inner)
        : base(message, inner)
    {
    }

    /// <summary>Nothing to say.</summary>
    public StoreException()
    {
    }

    /// <summary>Why.</summary>
    public StoreRefusal Refusal { get; }

    /// <summary>For <see cref="StoreRefusal.MissingBlobs"/>: which.</summary>
    public IReadOnlyList<BlobDigest> Missing { get; init; } = [];
}

/// <summary>How much a store holds.</summary>
/// <param name="MaxBytes">The most it keeps, blobs and results, uploads that are under way included.</param>
/// <param name="MaxBlobBytes">The largest blob it takes.</param>
internal sealed record StoreLimits(long MaxBytes, long MaxBlobBytes = StoreLimits.DefaultMaxBlobBytes)
{
    /// <summary>4 GiB.</summary>
    public const long DefaultMaxBlobBytes = 4L << 30;
}

/// <summary>What a store holds, and what was asked of it since it was opened.</summary>
internal sealed record StoreStatistics(int Blobs, int Results, long Bytes, long ResultHits, long ResultMisses, long Evicted);

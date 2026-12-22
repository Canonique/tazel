// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;

namespace Canonique.Tazel.FermeDeCompilation;

/// <summary>Why a store refused something; the services answer each with a status of its own.</summary>
internal enum StoreRefusal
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

    /// <summary>The bytes on the disk are not those the digest names any more.</summary>
    Damaged,
}

/// <summary>A store refused something.</summary>
internal sealed class StoreException : Exception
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
/// <param name="EntryBytes">
/// What each blob and each result counts beside its bytes, for its block on the disk and its places in the index: without
/// it, any number of tiny ones would fit. A blob a result names counts a 32nd of it.
/// </param>
internal sealed record StoreLimits(long MaxBytes, long MaxBlobBytes = StoreLimits.DefaultMaxBlobBytes, long EntryBytes = 4096)
{
    /// <summary>4 GiB.</summary>
    public const long DefaultMaxBlobBytes = 4L << 30;
}

/// <summary>What a store holds, counted as its limit counts, and what was asked of it since it was opened.</summary>
internal sealed record StoreStatistics(int Blobs, int Results, long Bytes, long ResultHits, long ResultMisses, long Evicted);

// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Canonique.Tazel.FermeDeCompilation;

/// <summary>
/// Reads one blob, which the store keeps until the reader is disposed. Read from its start, the blob is checked against
/// its digest on the way: the last bytes of a damaged one are never given out, and the store drops it, so that a client
/// uploads it again. The store itself looks at the size of a file only, since it cannot read all it holds each time.
/// </summary>
internal sealed class BlobReader : IAsyncDisposable
{
    private readonly FermeStore _store;
    private readonly FileStream? _file;
    private readonly IncrementalHash? _hash;
    private bool _disposed;

    /// <summary>Reads <paramref name="file"/>, null for the empty blob, from where it stands.</summary>
    internal BlobReader(FermeStore store, BlobDigest digest, FileStream? file)
    {
        _store = store;
        _file = file;
        _hash = file is { Position: 0 } ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        Digest = digest;
    }

    /// <summary>What is read.</summary>
    public BlobDigest Digest { get; }

    /// <summary>Reads the next bytes into <paramref name="buffer"/> and returns how many; 0 at the end.</summary>
    /// <exception cref="StoreException">The blob is not what its digest names.</exception>
    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancel)
    {
        if (_file is null || _file.Position >= Digest.Size)
        {
            return 0;
        }

        var read = await _file.ReadAsync(buffer, cancel).ConfigureAwait(false);
        _hash?.AppendData(buffer.Span[..read]);
        var atEnd = _file.Position >= Digest.Size;
        if ((read == 0 && buffer.Length > 0) || (atEnd && _hash is not null && Convert.ToHexStringLower(_hash.GetHashAndReset()) != Digest.Hash))
        {
            _store.Drop(Digest);
            throw new StoreException(StoreRefusal.Damaged, $"{Digest} was damaged on the disk and is gone");
        }

        return read;
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (_disposed || _file is null)
        {
            return;
        }

        _disposed = true;
        _hash?.Dispose();
        await _file.DisposeAsync().ConfigureAwait(false);
        _store.Release(Digest);
    }
}

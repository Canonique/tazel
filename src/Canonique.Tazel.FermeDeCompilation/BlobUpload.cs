// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Canonique.Tazel.FermeDeCompilation;

/// <summary>
/// The upload of one blob. Its bytes go to a temporary file, and <see cref="CommitAsync"/> puts it under the name of its
/// digest only when they are what the digest names, so nobody ever sees a blob that is half written or wrong. Disposing
/// of an upload that was not committed leaves nothing of it.
/// </summary>
internal sealed class BlobUpload : IAsyncDisposable
{
    private readonly FermeStore _store;
    private readonly string? _file;
    private readonly FileStream? _stream;
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private bool _done;

    /// <summary>Uploads to <paramref name="file"/>; null when the store has the blob, and the bytes are only checked.</summary>
    internal BlobUpload(FermeStore store, BlobDigest digest, string? file)
    {
        _store = store;
        _file = file;
        Digest = digest;
        _stream = file is null ? null : new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 0, useAsync: true);
    }

    /// <summary>What is uploaded.</summary>
    public BlobDigest Digest { get; }

    /// <summary>How many bytes came so far.</summary>
    public long Written { get; private set; }

    /// <summary>Takes the next bytes; more than the digest says are refused at once.</summary>
    public async Task WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancel)
    {
        if (bytes.Length > Digest.Size - Written)
        {
            throw new StoreException(StoreRefusal.WrongContent, $"more bytes came than the {Digest.Size} of {Digest}");
        }

        _hash.AppendData(bytes.Span);
        if (_stream is not null)
        {
            await _stream.WriteAsync(bytes, cancel).ConfigureAwait(false);
        }

        Written += bytes.Length;
    }

    /// <summary>Checks the bytes against the digest and makes the blob visible.</summary>
    public async Task CommitAsync()
    {
        var hash = Convert.ToHexStringLower(_hash.GetHashAndReset());
        if (Written != Digest.Size || hash != Digest.Hash)
        {
            throw new StoreException(StoreRefusal.WrongContent, $"{Written} bytes with the SHA-256 {hash} came for {Digest}");
        }

        if (_stream is null)
        {
            // Held since the upload began, so it is only gone when a reader found it damaged.
            if (_store.Missing([Digest]).Count > 0)
            {
                throw new StoreException(StoreRefusal.Damaged, $"{Digest} was damaged on the disk and is gone; send it again");
            }

            return;
        }

        // On the disk before it has its name: after a power failure a name never stands for other bytes.
        RandomAccess.FlushToDisk(_stream.SafeFileHandle);
        await _stream.DisposeAsync().ConfigureAwait(false);
        _store.Keep(Digest, _file!);
        _done = true;
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        _hash.Dispose();
        if (_stream is not null)
        {
            await _stream.DisposeAsync().ConfigureAwait(false);
        }

        if (_done)
        {
            return;
        }

        _done = true;
        if (_file is null)
        {
            _store.Release(Digest);
        }
        else
        {
            File.Delete(_file);
            _store.Abandon(Digest);
        }
    }
}

// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Threading;
using System.Threading.RateLimiting;
using System.Threading.Tasks;
using Canonique.LibZstd;
using Google.Protobuf;

namespace Canonique.Tazel.FermeDeCompilation.Server;

/// <summary>
/// The blobs of <c>compressed-blobs/zstd/</c>: compressed while they are read and decompressed while they arrive. The
/// store keeps every blob as it is.
/// </summary>
internal static class CompressedBlobs
{
    /// <summary>
    /// The level of what this server compresses. A read compresses the blob anew each time: level 1 keeps up with a fast
    /// network, and level 3 takes three to four times as long to send about a tenth less.
    /// </summary>
    public const int Level = 1;

    // Below the size at which .NET puts an array on the large object heap.
    private const int ChunkSize = 64 * 1024;

    /// <summary>
    /// The binary logarithm of the largest window a frame of a blob of <paramref name="size"/> bytes may ask for: the size
    /// rounded up to a power of two, at least the 8 MiB every decoder should take (RFC 8878), at most 128 MiB.
    /// </summary>
    public static int MaxWindowLog(long size) =>
        Math.Clamp(BitOperations.Log2(BitOperations.RoundUpToPowerOf2((ulong)size)), 23, 27);

    /// <summary>
    /// The most compressed bytes an upload of a blob of <paramref name="size"/> bytes may have. It is well above what
    /// compression makes of data that does not compress, and it ends an upload of frames that hold nothing.
    /// </summary>
    public static long MaxLength(long size) => size + (size >> 7) + (1 << 20);

    /// <summary>
    /// Gives <paramref name="send"/> what <paramref name="reader"/> reads, as one frame, in pieces. When reading or sending
    /// fails, or is canceled, the frame is not ended: nobody takes what was sent for a whole blob.
    /// </summary>
    public static async Task CompressAsync(BlobReader reader, Func<ByteString, Task> send, CancellationToken cancel)
    {
        using var frame = new FrameChunks(send);
        var zstd = new ZstdStream(frame, new ZstdCompressionOptions { Level = Level }, leaveOpen: true);
        await using (zstd.ConfigureAwait(false))
        {
            try
            {
                var buffer = new byte[ChunkSize];
                int read;
                while ((read = await reader.ReadAsync(buffer, cancel).ConfigureAwait(false)) > 0)
                {
                    await zstd.WriteAsync(buffer.AsMemory(0, read), cancel).ConfigureAwait(false);
                }
            }
            catch
            {
                // Disposing of the compressor ends the frame; none of that may go out.
                frame.Abandon();
                throw;
            }
        }

        await frame.FinishAsync().ConfigureAwait(false);
    }

    /// <summary>Writes into <paramref name="upload"/> what the frames of <paramref name="compressed"/> hold.</summary>
    /// <exception cref="ZstdException">What came is not whole frames, or one asks for too large a window.</exception>
    /// <exception cref="StoreException">The frames hold more than the digest of the upload says.</exception>
    public static async Task DecompressAsync(Stream compressed, BlobUpload upload, CancellationToken cancel)
    {
        var options = new ZstdDecompressionOptions { MaxWindowLog = MaxWindowLog(upload.Digest.Size) };
        var zstd = new ZstdStream(compressed, options, leaveOpen: true);
        await using (zstd.ConfigureAwait(false))
        {
            var buffer = new byte[ChunkSize];
            int read;
            while ((read = await zstd.ReadAsync(buffer, cancel).ConfigureAwait(false)) > 0)
            {
                await upload.WriteAsync(buffer.AsMemory(0, read), cancel).ConfigureAwait(false);
            }
        }
    }

    // What a compressor writes, sent in pieces of ChunkSize bytes until it is abandoned.
    private sealed class FrameChunks(Func<ByteString, Task> send) : OneWayStream
    {
        private readonly byte[] _buffer = new byte[ChunkSize];
        private int _length;
        private bool _abandoned;

        public override bool CanWrite => true;

        /// <summary>Drops what is written from now on.</summary>
        public void Abandon() => _abandoned = true;

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (!_abandoned && !buffer.IsEmpty)
            {
                var taken = Math.Min(buffer.Length, ChunkSize - _length);
                buffer[..taken].CopyTo(_buffer.AsMemory(_length));
                _length += taken;
                buffer = buffer[taken..];
                if (_length == ChunkSize)
                {
                    await FinishAsync().ConfigureAwait(false);
                }
            }
        }

        /// <summary>Sends what is left.</summary>
        public async Task FinishAsync()
        {
            if (_length > 0)
            {
                var piece = ByteString.CopyFrom(_buffer, 0, _length);
                _length = 0;
                await send(piece).ConfigureAwait(false);
            }
        }
    }
}

/// <summary>
/// The compressed bytes of an upload as the stream a decompressor reads, from <paramref name="data"/>, at most
/// <paramref name="most"/> of them.
/// </summary>
internal sealed class UploadedFrames(IAsyncEnumerator<ReadOnlyMemory<byte>> data, long most) : OneWayStream
{
    private ReadOnlyMemory<byte> _left;

    /// <summary>How many compressed bytes came so far.</summary>
    public long Received { get; private set; }

    public override bool CanRead => true;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (_left.IsEmpty)
        {
            if (!await data.MoveNextAsync().ConfigureAwait(false))
            {
                return 0;
            }

            _left = data.Current;
            Received += _left.Length;
            if (Received > most)
            {
                throw Requests.Invalid($"more than {most} compressed bytes came, which is more than this blob can compress to");
            }
        }

        var taken = Math.Min(buffer.Length, _left.Length);
        _left[..taken].CopyTo(buffer);
        _left = _left[taken..];
        return taken;
    }
}

/// <summary>A stream that is only read or only written, asynchronously, and has no position.</summary>
internal abstract class OneWayStream : Stream
{
    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();
}

/// <summary>
/// The memory the windows of all compressed uploads may take together, in MiB. An upload takes the largest window its blob
/// may ask for before it decompresses anything, once, and holds it until it ends; the others wait in the order they came.
/// </summary>
internal sealed class UploadWindows : Turns
{
    private readonly int _mebibytes;

    public UploadWindows(int mebibytes, TimeSpan wait)
        : base(mebibytes, wait)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(mebibytes, 8);
        _mebibytes = mebibytes;
    }

    /// <summary>
    /// Takes the window of an upload of <paramref name="size"/> bytes, given back when disposed of; null when too many wait
    /// already, or its turn does not come in time.
    /// </summary>
    public ValueTask<IDisposable?> TakeAsync(long size, CancellationToken cancel) =>
        TakePermitsAsync(Math.Min(_mebibytes, 1 << (CompressedBlobs.MaxWindowLog(size) - 20)), cancel);
}

/// <summary>The compressed reads that go on at once, each of which has a compressor.</summary>
internal sealed class CompressedReads(int most, TimeSpan wait) : Turns(most, wait)
{
    /// <summary>
    /// Takes the turn of one read, given back when disposed of; null when too many wait already, or it does not come in time.
    /// </summary>
    public ValueTask<IDisposable?> TakeAsync(CancellationToken cancel) => TakePermitsAsync(1, cancel);
}

/// <summary>
/// Something there is <paramref name="permits"/> of, for which calls wait in the order they came, up to four times as much
/// between them and none longer than <paramref name="wait"/>.
/// </summary>
internal abstract class Turns(int permits, TimeSpan wait) : IDisposable
{
    // Those that wait hold what their clients sent ahead, so there are not endlessly many of them.
    private readonly ConcurrencyLimiter _limiter = new(new ConcurrencyLimiterOptions
    {
        PermitLimit = permits,
        QueueLimit = permits * 4,
        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
    });

    /// <summary>How much is free, and how much is waited for.</summary>
    public RateLimiterStatistics Statistics => _limiter.GetStatistics()!;

    public void Dispose() => _limiter.Dispose();

    /// <summary>Takes <paramref name="count"/> of them; null when that cannot be had in time.</summary>
    protected async ValueTask<IDisposable?> TakePermitsAsync(int count, CancellationToken cancel)
    {
        using var late = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        late.CancelAfter(wait);
        try
        {
            var lease = await _limiter.AcquireAsync(count, late.Token).ConfigureAwait(false);
            return lease.IsAcquired ? lease : null;
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            return null;
        }
    }
}

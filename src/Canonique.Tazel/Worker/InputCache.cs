// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Reapi;

namespace Canonique.Tazel.Worker;

/// <summary>Writes the blob of a digest to a stream; false when the Ferme lacks it.</summary>
internal delegate Task<bool> FetchBlob(Digest digest, Stream destination, CancellationToken cancel);

/// <summary>
/// Fetches many blobs at once and gives <paramref name="keep"/> those that came; which do not is no error here.
/// </summary>
internal delegate Task FetchBlobs(IReadOnlyCollection<Digest> digests, Func<Digest, byte[], CancellationToken, Task> keep, CancellationToken cancel);

/// <summary>
/// The blobs a worker keeps between actions, so it fetches a compiler or a header once. Each is a file named by its hash
/// below <c>directory</c>; the least recently used go when there are more than <c>maxBytes</c>. Actions get copies and
/// never see this directory. A copy is hashed as it is made, so a blob that changed on the disk is fetched again and
/// reaches no action.
/// </summary>
internal sealed class InputCache : IInputSource, IDisposable
{
    private const int BufferSize = 128 * 1024;
    private const string PartialSuffix = ".partial";
    private const int MaxAttempts = 3;
    // Larger ones travel alone in any case.
    private const long MaxSmallBytes = 4 << 20;

    private readonly string _directory;
    private readonly long _maxBytes;
    private readonly DiskSpace _disk;
    private readonly FetchBlob _fetch;
    private readonly FetchBlobs? _fetchMany;
    private readonly ConcurrentDictionary<Digest, Lazy<Task>> _fetching = new();
    private readonly CancellationTokenSource _closing = new();
    private readonly System.Threading.Lock _lock = new();
    private readonly Dictionary<Digest, LinkedListNode<Digest>> _known = [];
    private readonly LinkedList<Digest> _byUse = [];
    private readonly Dictionary<Digest, int> _copying = [];
    private long _bytes;
    private long _arriving;
    private long _partials;
    private Func<long> _bytesBeside = () => 0;
    private Func<bool> _removeBeside = () => false;

    /// <summary>Opens the cache, with what an earlier worker left in it.</summary>
    /// <param name="directory">Where it is; no other worker may use it at the same time.</param>
    /// <param name="maxBytes">How much it keeps. It holds more only while actions are given what does not fit.</param>
    /// <param name="disk">What has to stay free; blobs go for that before their time.</param>
    /// <param name="fetch">Where a missing blob comes from.</param>
    /// <param name="fetchMany">Where many small ones come from; without it each is fetched alone.</param>
    public InputCache(string directory, long maxBytes, DiskSpace disk, FetchBlob fetch, FetchBlobs? fetchMany = null)
    {
        ArgumentNullException.ThrowIfNull(disk);
        ArgumentNullException.ThrowIfNull(fetch);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        (_directory, _maxBytes, _disk, _fetch, _fetchMany) = (Directory.CreateDirectory(directory).FullName, maxBytes, disk, fetch, fetchMany);
        foreach (var file in new DirectoryInfo(_directory).EnumerateFiles().OrderBy(file => file.LastWriteTimeUtc).ToList())
        {
            if (Digest.IsHash(file.Name))
            {
                Add(new Digest(file.Name, file.Length));
            }
            else if (file.Name.EndsWith(PartialSuffix, StringComparison.Ordinal))
            {
                file.Delete();
            }
        }

        Trim();
    }

    /// <summary>What is kept beside the blobs, and counts towards the same bytes and the same disk.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public void KeepBeside(KeptTrees trees)
    {
        ArgumentNullException.ThrowIfNull(trees);
        (_bytesBeside, _removeBeside) = (() => trees.Bytes, trees.RemoveOldest);
        trees.Grown = Trim;
    }

    /// <summary>The bytes it holds.</summary>
    public long Bytes
    {
        get
        {
            lock (_lock)
            {
                return _bytes;
            }
        }
    }

    /// <inheritdoc/>
    public async Task<byte[]> ReadAsync(Digest digest, CancellationToken cancel)
    {
        // Only messages are read whole, and none is larger than what a call carries.
        if (digest.Size > GrpcChannel.MaxReceiveMessage)
        {
            throw new ActionException(GrpcStatusCode.InvalidArgument, $"{digest} is too large for a message of an action");
        }

        using var bytes = new MemoryStream((int)digest.Size);
        await CopyAsync(digest, bytes, cancel).ConfigureAwait(false);
        return bytes.ToArray();
    }

    /// <inheritdoc/>
    public async Task CopyToAsync(Digest digest, string path, CancellationToken cancel)
    {
        var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 0);
        await using (file.ConfigureAwait(false))
        {
            await CopyAsync(digest, file, cancel).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    public async Task FetchAheadAsync(IEnumerable<Digest> digests, CancellationToken cancel)
    {
        if (_fetchMany is null)
        {
            return;
        }

        // As many as fit into half of what is kept: of more, the first would be gone before they are needed.
        var missing = new List<Digest>();
        long bytes = 0;
        foreach (var digest in digests.Where(digest => digest.Size is > 0 and <= MaxSmallBytes).Distinct())
        {
            if (bytes + digest.Size > _maxBytes / 2)
            {
                break;
            }

            lock (_lock)
            {
                if (_known.ContainsKey(digest))
                {
                    continue;
                }
            }

            missing.Add(digest);
            bytes += digest.Size;
        }

        // One is fetched as fast when it is needed.
        if (missing.Count < 2)
        {
            return;
        }

        // Whoever needs one of them meanwhile waits for it here, and does not fetch it too.
        var coming = new ConcurrentDictionary<Digest, TaskCompletionSource>();
        try
        {
            foreach (var digest in missing)
            {
                var came = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (_fetching.TryAdd(digest, new Lazy<Task>(came.Task)))
                {
                    coming[digest] = came;
                }
            }

            await _fetchMany([.. coming.Keys], async (digest, blob, stop) =>
            {
                await KeepAsync(digest, blob, stop).ConfigureAwait(false);
                Done(digest);
            }, cancel).ConfigureAwait(false);
        }
        finally
        {
            // Those that did not come: who waits finds no file, and asks for it alone.
            foreach (var digest in coming.Keys)
            {
                Done(digest);
            }
        }

        void Done(Digest digest)
        {
            if (coming.TryRemove(digest, out var came))
            {
                _fetching.TryRemove(digest, out _);
                came.SetResult();
            }
        }
    }

    /// <summary>Stops what is being fetched.</summary>
    public void Dispose()
    {
        _closing.Cancel();
        _closing.Dispose();
    }

    private async Task CopyAsync(Digest digest, Stream destination, CancellationToken cancel)
    {
        if (digest.Size == 0)
        {
            if (digest != Digest.Empty)
            {
                throw new ActionException(GrpcStatusCode.InvalidArgument, $"{digest} is not the digest of an empty file");
            }

            return;
        }

        lock (_lock)
        {
            _copying[digest] = _copying.GetValueOrDefault(digest) + 1;
        }

        try
        {
            // Again for one that turned out to be spoilt on the disk.
            for (var attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                await FetchAsync(digest, cancel).ConfigureAwait(false);
                // What an earlier attempt wrote is not the blob.
                destination.SetLength(0);
                if (await CopyCheckedAsync(digest, destination, cancel).ConfigureAwait(false))
                {
                    return;
                }

                Forget(digest);
            }

            throw new ActionException(GrpcStatusCode.Internal, $"the worker cannot keep {digest}: what it reads back is something else");
        }
        finally
        {
            lock (_lock)
            {
                if (--_copying[digest] == 0)
                {
                    _copying.Remove(digest);
                }
            }

            Trim();
        }
    }

    // Once for all who want it now; one who gives up does not stop it for the others.
    private async Task FetchAsync(Digest digest, CancellationToken cancel)
    {
        if (Use(digest))
        {
            return;
        }

        var fetch = _fetching.GetOrAdd(digest, wanted => new Lazy<Task>(() => Task.Run(() => FetchNowAsync(wanted, _closing.Token))));
        await fetch.Value.WaitAsync(cancel).ConfigureAwait(false);
    }

    private async Task FetchNowAsync(Digest digest, CancellationToken cancel)
    {
        var partial = Path.Combine(_directory, $"{Interlocked.Increment(ref _partials)}{PartialSuffix}");
        long expected = 0;
        try
        {
            // It may have come between the look and here.
            if (Use(digest))
            {
                return;
            }

            MakeRoom(digest.Size);
            expected = digest.Size;
            var file = new FileStream(partial, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, BufferSize);
            await using (file.ConfigureAwait(false))
            {
                if (!await _fetch(digest, file, cancel).ConfigureAwait(false))
                {
                    throw new ActionException(GrpcStatusCode.FailedPrecondition, $"the Ferme does not have {digest}, which the action needs");
                }

                file.Position = 0;
                if (file.Length != digest.Size ||
                    Convert.ToHexStringLower(await SHA256.HashDataAsync(file, cancel).ConfigureAwait(false)) != digest.Hash)
                {
                    throw new ActionException(GrpcStatusCode.Unavailable, $"what came for {digest} is something else");
                }
            }

            File.Move(partial, PathOf(digest), overwrite: true);
            Add(digest);
            Trim();
        }
        finally
        {
            File.Delete(partial);
            lock (_lock)
            {
                _arriving -= expected;
            }

            _fetching.TryRemove(digest, out _);
        }
    }

    // What is not the blob is not kept: the copy fetches it again, and says so when that is no better.
    private async Task KeepAsync(Digest digest, byte[] bytes, CancellationToken cancel)
    {
        if (Digest.Of(bytes) != digest)
        {
            return;
        }

        MakeRoom(digest.Size);
        var partial = Path.Combine(_directory, $"{Interlocked.Increment(ref _partials)}{PartialSuffix}");
        try
        {
            await File.WriteAllBytesAsync(partial, bytes, cancel).ConfigureAwait(false);
            File.Move(partial, PathOf(digest), overwrite: true);
            Add(digest);
        }
        finally
        {
            File.Delete(partial);
            lock (_lock)
            {
                _arriving -= digest.Size;
            }
        }

        Trim();
    }

    // False when the file is gone or is not the blob. An open file stays readable when it is deleted meanwhile.
    private async Task<bool> CopyCheckedAsync(Digest digest, Stream destination, CancellationToken cancel)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            var file = new FileStream(PathOf(digest), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
            await using (file.ConfigureAwait(false))
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                int read;
                while ((read = await file.ReadAsync(buffer, cancel).ConfigureAwait(false)) > 0)
                {
                    hash.AppendData(buffer, 0, read);
                    await destination.WriteAsync(buffer.AsMemory(0, read), cancel).ConfigureAwait(false);
                }

                return Convert.ToHexStringLower(hash.GetHashAndReset()) == digest.Hash;
            }
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private string PathOf(Digest digest) => Path.Combine(_directory, digest.Hash);

    // The time is for the next worker, which reads the order from the files.
    private bool Use(Digest digest)
    {
        lock (_lock)
        {
            if (!_known.TryGetValue(digest, out var node))
            {
                return false;
            }

            _byUse.Remove(node);
            _byUse.AddLast(node);
        }

        try
        {
            File.SetLastWriteTimeUtc(PathOf(digest), DateTime.UtcNow);
        }
        catch (IOException)
        {
            // It is gone; the copy finds that out.
        }

        return true;
    }

    private void Add(Digest digest)
    {
        lock (_lock)
        {
            if (_known.TryAdd(digest, new LinkedListNode<Digest>(digest)))
            {
                _byUse.AddLast(_known[digest]);
                _bytes += digest.Size;
            }
        }
    }

    private void Forget(Digest digest)
    {
        lock (_lock)
        {
            Remove(digest);
        }
    }

    private void Trim()
    {
        lock (_lock)
        {
            // Asked once: removing blobs does not change it.
            var beside = _bytesBeside();
            RemoveWhile(() => _bytes + beside > _maxBytes);
        }
    }

    // Counts what others are fetching as if none of it had come yet: rather too careful than a full disk.
    private void MakeRoom(long bytes)
    {
        lock (_lock)
        {
            RemoveWhile(() => !_disk.HasRoomFor(_arriving + bytes));
            while (!_disk.HasRoomFor(_arriving + bytes))
            {
                // Toolchains last: each saves more time than any blob.
                if (!_removeBeside())
                {
                    throw _disk.Full();
                }
            }

            _arriving += bytes;
        }
    }

    // The oldest go first, but none that is being copied.
    private void RemoveWhile(Func<bool> tooMuch)
    {
        // Asked after every copy, nearly always for nothing: it must not cost more with every blob that is kept.
        var next = _byUse.First;
        while (next is not null && tooMuch())
        {
            var digest = next.Value;
            next = next.Next;
            if (!_copying.ContainsKey(digest))
            {
                Remove(digest);
            }
        }
    }

    private void Remove(Digest digest)
    {
        if (_known.Remove(digest, out var node))
        {
            _byUse.Remove(node);
            _bytes -= digest.Size;
            File.Delete(PathOf(digest));
        }
    }
}

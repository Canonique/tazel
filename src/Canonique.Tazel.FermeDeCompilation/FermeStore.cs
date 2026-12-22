// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Canonique.Tazel.FermeDeCompilation;

/// <summary>
/// What a Ferme keeps, in one directory: blobs by the SHA-256 of their bytes (<c>cas/ab/cdef…</c>) and the results of
/// actions (<see cref="ResultTable"/>).
/// </summary>
/// <remarks>
/// Three things always hold. A blob has its name only once its bytes were checked (<see cref="BlobUpload"/>). A result is
/// given out only while every blob it names is there: a result holds its blobs, which are not evicted before it, and so
/// does a reader the blob it reads, whose bytes stay on the disk until it is done. And blobs, results and uploads under way never take more than <see cref="StoreLimits.MaxBytes"/>: what was not used for
/// longest goes first. The index is in memory and made from the directory when the store is opened; the times of use are
/// kept as those of the files, so the order survives a restart to within <see cref="KeptEvery"/>.
/// </remarks>
internal sealed class FermeStore : IDisposable
{
    /// <summary>How old the time of use on disk may be before a use writes it again.</summary>
    public static readonly TimeSpan KeptEvery = TimeSpan.FromMinutes(1);

    private readonly Lock _gate = new();
    private readonly string _blobDirectory;
    private readonly string _uploadDirectory;
    private readonly StoreLimits _limits;
    private readonly TimeProvider _clock;
    private readonly FileStream _lock;
    private readonly ResultTable _table;
    private readonly Dictionary<string, Item> _blobs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Item> _results = new(StringComparer.Ordinal);

    // How many results, readers and repeated uploads hold a blob, by its hash.
    private readonly Dictionary<string, int> _holds = new(StringComparer.Ordinal);

    // The results, and the blobs nobody holds; the one to go first is the smallest.
    private readonly SortedSet<Item> _evictable = new(Comparer<Item>.Create(Compare));
    private long _bytes;
    private long _reserved;
    private long _lastTick;
    private long _hits;
    private long _misses;
    private long _evicted;

    /// <summary>For <see cref="Open"/> only, which makes the directory and takes its lock.</summary>
    internal FermeStore(string directory, StoreLimits limits, TimeProvider clock, FileStream held)
    {
        _limits = limits;
        _clock = clock;
        _lock = held;
        _blobDirectory = Path.Combine(directory, "cas");
        _uploadDirectory = Path.Combine(directory, "uploads");
        // What a process that ended did not finish.
        if (Directory.Exists(_uploadDirectory))
        {
            Directory.Delete(_uploadDirectory, recursive: true);
        }

        Directory.CreateDirectory(_uploadDirectory);
        Directory.CreateDirectory(_blobDirectory);
        _table = ResultTable.Open(Path.Combine(directory, "ac.sqlite3"));
        Index();
    }

    /// <summary>
    /// Opens the store in <paramref name="directory"/>, made when it is not there, for this process alone.
    /// </summary>
    /// <exception cref="StoreException">Another process has it open.</exception>
    public static FermeStore Open(string directory, StoreLimits limits, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(limits);
        var full = Path.GetFullPath(directory);
        MakeDirectory(full);
        FileStream held;
        try
        {
            held = new FileStream(Path.Combine(full, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException error)
        {
            throw new StoreException(StoreRefusal.InUse, $"{full} is open in another process", error);
        }

        try
        {
            return new FermeStore(full, limits, clock ?? TimeProvider.System, held);
        }
        catch
        {
            held.Dispose();
            throw;
        }
    }

    /// <summary>Makes <paramref name="directory"/>, which nobody else may look into, when it is not there.</summary>
    public static void MakeDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directory);
        }
        else
        {
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>What the store holds now.</summary>
    public StoreStatistics Statistics
    {
        get
        {
            lock (_gate)
            {
                return new StoreStatistics(_blobs.Count, _results.Count, _bytes, _hits, _misses, _evicted);
            }
        }
    }

    /// <summary>
    /// Those of <paramref name="digests"/> the store does not have. The others count as used: a client that asks is about to
    /// rely on them.
    /// </summary>
    public IReadOnlyList<BlobDigest> Missing(IEnumerable<BlobDigest> digests)
    {
        ArgumentNullException.ThrowIfNull(digests);
        var missing = new List<BlobDigest>();
        foreach (var digest in digests.Distinct())
        {
            // One at a time, so a long question does not keep the others waiting.
            lock (_gate)
            {
                if (!Has(digest))
                {
                    missing.Add(digest);
                }
            }
        }

        return missing;
    }

    /// <summary>
    /// Reads <paramref name="digest"/> from <paramref name="offset"/> on, or returns null when the store does not have it.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The offset is not within the blob.</exception>
    public BlobReader? OpenRead(BlobDigest digest, long offset = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(offset, digest.Size);
        lock (_gate)
        {
            if (!Has(digest))
            {
                return null;
            }

            if (digest == BlobDigest.Empty)
            {
                return new BlobReader(this, digest, null);
            }

            // Shared for deleting: a damaged blob can go while others still read it.
            var file = new FileStream(FileOf(digest.Hash), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 0, useAsync: true);
            file.Position = offset;
            Hold(digest);
            return new BlobReader(this, digest, file);
        }
    }

    /// <summary>
    /// Begins the upload of <paramref name="digest"/> and makes room for all of it at once, so uploads that run together
    /// never fill the disk past the limit. One the store has already takes no room: its bytes are checked and dropped, and
    /// it stays meanwhile.
    /// </summary>
    /// <exception cref="StoreException">The blob is too large, or there is no room beside the other uploads.</exception>
    public BlobUpload BeginUpload(BlobDigest digest)
    {
        if (digest.Size > _limits.MaxBlobBytes)
        {
            throw new StoreException(StoreRefusal.TooLarge, $"{digest} is larger than the {_limits.MaxBlobBytes} bytes a blob may have");
        }

        lock (_gate)
        {
            if (digest != BlobDigest.Empty && Has(digest))
            {
                Hold(digest);
                return new BlobUpload(this, digest, null);
            }

            MakeRoom(CostOf(digest));
            _reserved += CostOf(digest);
        }

        try
        {
            return new BlobUpload(this, digest, Path.Combine(_uploadDirectory, Guid.NewGuid().ToString("N")));
        }
        catch
        {
            Abandon(digest);
            throw;
        }
    }

    /// <summary>Uploads <paramref name="bytes"/> as <paramref name="digest"/>.</summary>
    public async Task PutAsync(BlobDigest digest, ReadOnlyMemory<byte> bytes, CancellationToken cancel)
    {
        var upload = BeginUpload(digest);
        await using (upload.ConfigureAwait(false))
        {
            await upload.WriteAsync(bytes, cancel).ConfigureAwait(false);
            await upload.CommitAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The result of <paramref name="action"/>, or null when there is none or a blob it names is gone. It and its blobs
    /// count as used.
    /// </summary>
    public byte[]? GetResult(BlobDigest action)
    {
        lock (_gate)
        {
            if (!_results.TryGetValue(action.Hash, out var result) || result.Digest.Size != action.Size)
            {
                _misses++;
                return null;
            }

            if (!result.Blobs.All(Has))
            {
                // Somebody else took a blob from the directory.
                Remove(result);
                _misses++;
                return null;
            }

            // After its blobs: when it goes one day, they are the next to go.
            Use(result);
            _hits++;
            return _table.Read(action.Hash);
        }
    }

    /// <summary>
    /// Keeps <paramref name="result"/> for <paramref name="action"/>, which needs <paramref name="blobs"/>: every blob a
    /// client reads to use it, those of a tree included.
    /// </summary>
    /// <exception cref="StoreException">The store lacks some of the blobs, or has no room.</exception>
    public void PutResult(BlobDigest action, byte[] result, IEnumerable<BlobDigest> blobs)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(blobs);
        lock (_gate)
        {
            var needed = blobs.Distinct().Where(blob => blob != BlobDigest.Empty).ToList();
            if (needed.Where(blob => !Has(blob)).ToList() is { Count: > 0 } missing)
            {
                throw new StoreException(StoreRefusal.MissingBlobs, $"the result of {action} needs {missing[0]}, which is not here")
                {
                    Missing = missing,
                };
            }

            // Held before anything is evicted for the result, and before the old result lets go of what both need.
            needed.ForEach(Hold);
            try
            {
                if (_results.TryGetValue(action.Hash, out var old))
                {
                    Remove(old);
                }

                var cost = CostOf(result.Length, needed.Count);
                MakeRoom(cost);
                var item = new Item(action, cost, needed) { LastUsed = Tick() };
                _table.Write(action, result, item.LastUsed, needed);
                item.Kept = item.LastUsed;
                _results[action.Hash] = item;
                _evictable.Add(item);
                _bytes += item.Bytes;
            }
            catch
            {
                needed.ForEach(LetGo);
                throw;
            }
        }
    }

    /// <summary>Puts the checked upload in <paramref name="file"/> under the name of <paramref name="digest"/>.</summary>
    internal void Keep(BlobDigest digest, string file)
    {
        lock (_gate)
        {
            // Two clients may send one blob at once; the first to finish makes it. The empty one is never kept.
            if (Has(digest))
            {
                File.Delete(file);
            }
            else
            {
                var name = FileOf(digest.Hash);
                Directory.CreateDirectory(Path.GetDirectoryName(name)!);
                var now = Tick();
                File.SetLastWriteTimeUtc(file, new DateTime(now, DateTimeKind.Utc));
                File.Move(file, name, overwrite: true);
                Add(digest, now);
            }

            _reserved -= CostOf(digest);
        }
    }

    /// <summary>Gives back the room of an upload that came to nothing.</summary>
    internal void Abandon(BlobDigest digest)
    {
        lock (_gate)
        {
            _reserved -= CostOf(digest);
        }
    }

    /// <summary>Lets go of a blob that was read or sent again.</summary>
    internal void Release(BlobDigest digest)
    {
        lock (_gate)
        {
            LetGo(digest);
        }
    }

    /// <summary>Removes a blob whose bytes are wrong; the results that need it go when they are asked for.</summary>
    internal void Drop(BlobDigest digest)
    {
        lock (_gate)
        {
            if (_blobs.TryGetValue(digest.Hash, out var damaged))
            {
                Remove(damaged);
            }
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_gate)
        {
            _table.Dispose();
            _lock.Dispose();
        }
    }

    // Everything below runs under _gate.

    private void Index()
    {
        foreach (var file in new DirectoryInfo(_blobDirectory).EnumerateDirectories().SelectMany(directory => directory.EnumerateFiles()))
        {
            if (file.Directory!.Name.Length == 2 && file.LinkTarget is null &&
                BlobDigest.TryCreate(file.Directory.Name + file.Name, file.Length, out var digest))
            {
                Add(digest, file.LastWriteTimeUtc.Ticks);
            }
        }

        foreach (var row in _table.All())
        {
            if (!row.Blobs.All(blob => _blobs.TryGetValue(blob.Hash, out var held) && held.Digest == blob))
            {
                _table.Delete(row.Action.Hash);
                continue;
            }

            foreach (var blob in row.Blobs)
            {
                Hold(blob);
            }

            var item = new Item(row.Action, CostOf(row.Bytes, row.Blobs.Count), row.Blobs) { LastUsed = row.LastUsed, Kept = row.LastUsed };
            _results[row.Action.Hash] = item;
            _evictable.Add(item);
            _bytes += item.Bytes;
            _lastTick = Math.Max(_lastTick, item.LastUsed);
        }

        // The limit may be lower than it was.
        MakeRoom(0);
    }

    // Whether digest is here and whole, by a look at its file; then it counts as used.
    private bool Has(BlobDigest digest)
    {
        if (digest == BlobDigest.Empty)
        {
            return true;
        }

        if (!_blobs.TryGetValue(digest.Hash, out var blob) || blob.Digest != digest)
        {
            return false;
        }

        var file = new FileInfo(FileOf(digest.Hash));
        if (!file.Exists || file.Length != digest.Size)
        {
            Remove(blob);
            return false;
        }

        Use(blob);
        return true;
    }

    private void Add(BlobDigest digest, long lastUsed)
    {
        // One of the same name with another size was damaged, and its file is replaced.
        if (_blobs.Remove(digest.Hash, out var damaged))
        {
            _evictable.Remove(damaged);
            _bytes -= damaged.Bytes;
        }

        var blob = new Item(digest, CostOf(digest), null) { LastUsed = lastUsed, Kept = lastUsed };
        _blobs[digest.Hash] = blob;
        _bytes += blob.Bytes;
        _lastTick = Math.Max(_lastTick, lastUsed);
        if (!_holds.ContainsKey(digest.Hash))
        {
            _evictable.Add(blob);
        }
    }

    private void Use(Item item)
    {
        var evictable = _evictable.Remove(item);
        item.LastUsed = Tick();
        if (evictable)
        {
            _evictable.Add(item);
        }

        if (item.LastUsed - item.Kept < KeptEvery.Ticks)
        {
            return;
        }

        item.Kept = item.LastUsed;
        if (item.IsResult)
        {
            _table.Use(item.Digest.Hash, item.LastUsed);
        }
        else
        {
            File.SetLastWriteTimeUtc(FileOf(item.Digest.Hash), new DateTime(item.LastUsed, DateTimeKind.Utc));
        }
    }

    // The time, a little later than the last one, so no two uses are of the same time.
    private long Tick() => _lastTick = Math.Max(_lastTick + 1, _clock.GetUtcNow().UtcTicks);

    private void Hold(BlobDigest blob)
    {
        _holds[blob.Hash] = _holds.GetValueOrDefault(blob.Hash) + 1;
        _evictable.Remove(_blobs[blob.Hash]);
    }

    private void LetGo(BlobDigest blob)
    {
        if (--_holds[blob.Hash] > 0)
        {
            return;
        }

        _holds.Remove(blob.Hash);
        if (_blobs.TryGetValue(blob.Hash, out var item))
        {
            _evictable.Add(item);
        }
    }

    private long CostOf(BlobDigest blob) => CostOf(blob.Size, 0);

    private long CostOf(long bytes, int blobs) => bytes + _limits.EntryBytes + (blobs * (_limits.EntryBytes / 32));

    private void MakeRoom(long bytes)
    {
        if (_reserved + bytes > _limits.MaxBytes)
        {
            throw new StoreException(
                StoreRefusal.Full, $"{bytes} bytes do not fit beside the uploads under way in the {_limits.MaxBytes} bytes of the store");
        }

        while (_bytes + _reserved + bytes > _limits.MaxBytes)
        {
            if (_evictable.Min is not { } oldest)
            {
                // What is left is being read, or needed by the very result there should be room for.
                throw new StoreException(StoreRefusal.Full, $"{bytes} bytes do not fit beside the blobs in use");
            }

            Remove(oldest);
            _evicted++;
        }
    }

    private void Remove(Item item)
    {
        if (item.IsResult)
        {
            _table.Delete(item.Digest.Hash);
            _results.Remove(item.Digest.Hash);
        }
        else
        {
            File.Delete(FileOf(item.Digest.Hash));
            _blobs.Remove(item.Digest.Hash);
        }

        _evictable.Remove(item);
        _bytes -= item.Bytes;
        foreach (var blob in item.Blobs)
        {
            LetGo(blob);
        }
    }

    private string FileOf(string hash) => Path.Combine(_blobDirectory, hash[..2], Path.GetFileName(hash[2..]));

    private static int Compare(Item? left, Item? right)
    {
        var byTime = left!.LastUsed.CompareTo(right!.LastUsed);
        var byKind = byTime != 0 ? byTime : left.IsResult.CompareTo(right.IsResult);
        return byKind != 0 ? byKind : string.CompareOrdinal(left.Digest.Hash, right.Digest.Hash);
    }

    // A blob, or the result of the action Digest names, with the blobs it holds.
    private sealed class Item(BlobDigest digest, long bytes, IReadOnlyList<BlobDigest>? blobs)
    {
        public BlobDigest Digest { get; } = digest;

        public long Bytes { get; } = bytes;

        public bool IsResult { get; } = blobs is not null;

        public IReadOnlyList<BlobDigest> Blobs { get; } = blobs ?? [];

        /// <summary>When it was last used, in ticks of UTC.</summary>
        public long LastUsed { get; set; }

        /// <summary>The <see cref="LastUsed"/> that is on the disk.</summary>
        public long Kept { get; set; }
    }
}

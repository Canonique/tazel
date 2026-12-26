// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Reapi;

namespace Canonique.Tazel.Worker;

/// <summary>
/// The toolchains a worker keeps laid out between actions. Copying a compiler of thousands of files for every small
/// action costs more than the action, so each tree is made once, its files checked as they are copied, and every
/// MicroVM gets it read-only. What an action does can therefore not change what another one finds.
/// </summary>
/// <remarks>
/// A tree is known by the digest of its directory, never by a name a client chose. Nothing checks a tree again after it
/// was made, so a worker starts without those of an earlier one: a crash may have left files the disk never got.
/// </remarks>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
internal sealed class KeptTrees : IDisposable
{
    // As in the Ferme: a file or directory takes room without having a byte.
    private const long BytesPerEntry = 4096;

    private readonly string _directory;
    private readonly long _maxBytes;
    private readonly ActionLimits _limits;
    private readonly DiskSpace _disk;
    private readonly IInputSource _source;
    private readonly CancellationTokenSource _closing = new();
    private readonly System.Threading.Lock _lock = new();
    private readonly Dictionary<Digest, Tree> _trees = [];
    private long _made;

    /// <summary>Opens the store, empty.</summary>
    /// <param name="directory">Where it is; no other worker may use it at the same time.</param>
    /// <param name="maxBytes">How much it keeps. It holds more only while actions use what does not fit.</param>
    /// <param name="limits">What one action may bring, a tree included.</param>
    /// <param name="disk">What has to stay free.</param>
    /// <param name="source">Where the files come from.</param>
    public KeptTrees(string directory, long maxBytes, ActionLimits limits, DiskSpace disk, IInputSource source)
    {
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(disk);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        (_directory, _maxBytes, _limits, _disk, _source) = (Directory.CreateDirectory(directory).FullName, maxBytes, limits, disk, source);
        foreach (var left in Directory.GetDirectories(_directory))
        {
            DirectoryRemoval.Remove(left);
        }
    }

    /// <summary>Called when there is a tree more, so that what is kept beside can make room.</summary>
    public Action Grown { get; set; } = () => { };

    /// <summary>The bytes of the trees that are whole, with 4 KiB for each file, directory and link.</summary>
    public long Bytes
    {
        get
        {
            lock (_lock)
            {
                return Total();
            }
        }
    }

    /// <summary>
    /// The tree <paramref name="digest"/>, laid out now if it is not yet; it stays until the result is disposed. Null
    /// when it is larger than what is kept: the action then needs a copy of its own.
    /// </summary>
    public async Task<KeptTree?> HoldAsync(Digest digest, CancellationToken cancel)
    {
        Tree tree;
        lock (_lock)
        {
            if (!_trees.TryGetValue(digest, out tree!))
            {
                // By a number: one that failed may still be on its way out when the next begins.
                tree = new Tree(digest, Path.Combine(_directory, $"{++_made}"));
                _trees.Add(digest, tree);
                var made = tree;
                tree.Laying = Task.Run(() => LayOutAsync(made), CancellationToken.None);
            }

            tree.Users++;
        }

        try
        {
            // One who gives up does not stop it for the others.
            if (await tree.Laying.WaitAsync(cancel).ConfigureAwait(false) is { } size)
            {
                return new KeptTree(tree.Path, size, () => Release(tree));
            }
        }
        catch
        {
            Release(tree);
            throw;
        }

        Release(tree);
        return null;
    }

    /// <summary>Removes the tree that was not used for longest; false when every one is in use.</summary>
    public bool RemoveOldest()
    {
        lock (_lock)
        {
            if (_trees.Values.Where(tree => tree.Users == 0 && tree.Kept > 0).MinBy(tree => tree.Used) is not { } oldest)
            {
                return false;
            }

            _trees.Remove(oldest.Digest);
            // Within the lock: who asked needs the room now.
            DirectoryRemoval.Remove(oldest.Path);
            return true;
        }
    }

    /// <summary>Stops what is being laid out.</summary>
    public void Dispose()
    {
        _closing.Cancel();
        _closing.Dispose();
    }

    // Null when it is too large to be kept; that is remembered, as the digest cannot come to mean something smaller.
    private async Task<TreeSize?> LayOutAsync(Tree tree)
    {
        try
        {
            using var stopped = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token, tree.Unwanted.Token);
            Directory.CreateDirectory(tree.Path);
            var limits = _limits with { MaxInputBytes = Math.Min(_limits.MaxInputBytes, _maxBytes - BytesPerEntry), BytesPerInput = BytesPerEntry };
            var counted = await _disk.GuardAsync(stop => ActionDirectory.LayOutAsync(_source, tree.Digest, tree.Path, limits, stop), stopped.Token)
                .ConfigureAwait(false);
            lock (_lock)
            {
                // The last who wanted it may have left just now.
                tree.Unwanted.Token.ThrowIfCancellationRequested();
                // Its own directory too, so that no tree counts nothing.
                tree.Kept = counted.Bytes + BytesPerEntry;
            }

            Trim();
            Grown();
            return counted with { Bytes = counted.Bytes - (counted.Entries * BytesPerEntry) };
        }
        catch (InputsTooLargeException)
        {
            DirectoryRemoval.Remove(tree.Path);
            return null;
        }
        catch
        {
            lock (_lock)
            {
                // The next action tries again; it may have begun to, when nobody wanted this one any more.
                if (_trees.GetValueOrDefault(tree.Digest) == tree)
                {
                    _trees.Remove(tree.Digest);
                }
            }

            DirectoryRemoval.Remove(tree.Path);
            throw;
        }
    }

    private void Release(Tree tree)
    {
        var unwanted = false;
        lock (_lock)
        {
            tree.Used = ++_made;
            if (--tree.Users == 0 && tree.Kept == 0 && !tree.Laying.IsCompleted && _trees.GetValueOrDefault(tree.Digest) == tree)
            {
                // Nobody waits for it any more, and nothing would limit how many of those there are.
                unwanted = _trees.Remove(tree.Digest);
            }
        }

        if (unwanted)
        {
            // Outside the lock: what it stops may go on right here, into the locks of others.
            tree.Unwanted.Cancel();
        }

        Trim();
    }

    private void Trim()
    {
        while (Bytes > _maxBytes && RemoveOldest())
        {
            // One at a time, the oldest first.
        }
    }

    private long Total() => _trees.Values.Sum(tree => tree.Kept);

    private sealed class Tree(Digest digest, string path)
    {
        public Digest Digest { get; } = digest;

        public string Path { get; } = path;

        public Task<TreeSize?> Laying { get; set; } = null!;

        // Cancelled when the last who waited for it left. It has no timer and no handle, so nothing disposes it.
        public CancellationTokenSource Unwanted { get; } = new();

        // What it counts; nothing before it is whole.
        public long Kept { get; set; }

        public int Users { get; set; }

        public long Used { get; set; }
    }
}

/// <summary>What a tree of inputs has.</summary>
/// <param name="Entries">Its files, directories and links.</param>
/// <param name="Bytes">The bytes of its files, each counted as often as it is placed.</param>
internal sealed record TreeSize(int Entries, long Bytes);

/// <summary>A kept tree in use.</summary>
internal sealed class KeptTree(string path, TreeSize size, Action release) : IDisposable
{
    private int _released;

    /// <summary>Where it is on this machine.</summary>
    public string Path { get; } = path;

    /// <summary>What it has.</summary>
    public TreeSize Size { get; } = size;

    /// <summary>Lets go of it; nothing may use it any more.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            release();
        }
    }
}

// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Reapi;
using Canonique.Tazel.Worker;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>What a worker keeps between actions, and how it removes what they leave.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class WorkerCacheTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tazel-worker-cache-").FullName;
    private readonly ConcurrentDictionary<Digest, byte[]> _ferme = new();
    private int _fetched;
    private int _copies;
    private Func<long> _free = () => long.MaxValue;

    public WorkerCacheTests() => Assert.SkipUnless(OperatingSystem.IsLinux(), "a worker runs on Linux");

    public void Dispose() => Assert.True(DirectoryRemoval.Remove(_root));

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private string Kept => Path.Combine(_root, "cache");

    private Digest Add(byte fill, int size)
    {
        var bytes = Enumerable.Repeat(fill, size).ToArray();
        var digest = Digest.Of(bytes);
        _ferme[digest] = bytes;
        return digest;
    }

    private InputCache Open(long max = 1 << 20) => new(Kept, max, new DiskSpace(100, _free), async (digest, to, cancel) =>
    {
        Interlocked.Increment(ref _fetched);
        await Task.Delay(20, cancel);
        if (!_ferme.TryGetValue(digest, out var bytes))
        {
            return false;
        }

        await to.WriteAsync(bytes, cancel);
        return true;
    });

    private async Task<byte[]> CopyAsync(InputCache cache, Digest digest)
    {
        var path = Path.Combine(_root, $"copy{Interlocked.Increment(ref _copies)}");
        await cache.CopyToAsync(digest, path, Cancel);
        return await File.ReadAllBytesAsync(path, Cancel);
    }

    [Fact]
    public async Task ABlobIsFetchedOnceForAllAndForTheNextWorker()
    {
        var digest = Add(1, 300_000);
        using (var cache = Open())
        {
            var copies = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => CopyAsync(cache, digest)));
            Assert.All(copies, copy => Assert.Equal(_ferme[digest], copy));
            Assert.Equal(300_000, cache.Bytes);
        }

        await File.WriteAllTextAsync(Path.Combine(Kept, "7.partial"), "half", Cancel);
        using var next = Open();
        Assert.Equal(_ferme[digest], await next.ReadAsync(digest, Cancel));
        Assert.Equal(1, _fetched);
        Assert.Equal([digest.Hash], Directory.EnumerateFiles(Kept).Select(Path.GetFileName));
    }

    [Fact]
    public async Task ACopyIsTheActionsOwn()
    {
        var digest = Add(1, 100);
        using var cache = Open();
        var path = Path.Combine(_root, "mine");
        await cache.CopyToAsync(digest, path, Cancel);
        await File.WriteAllTextAsync(path, "changed", Cancel);
        Assert.Equal(_ferme[digest], await CopyAsync(cache, digest));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABlobSpoiltOnTheDiskIsFetchedAgain(bool gone)
    {
        var digest = Add(1, 1000);
        using var cache = Open();
        await CopyAsync(cache, digest);
        var file = Path.Combine(Kept, digest.Hash);
        if (gone)
        {
            File.Delete(file);
        }
        else
        {
            var bytes = await File.ReadAllBytesAsync(file, Cancel);
            bytes[500] ^= 1;
            await File.WriteAllBytesAsync(file, bytes, Cancel);
        }

        Assert.Equal(_ferme[digest], await CopyAsync(cache, digest));
        Assert.Equal(2, _fetched);
        Assert.Equal(1000, cache.Bytes);
    }

    [Fact]
    public async Task ADiskThatGivesBackSomethingElseEveryTimeEndsTheAction()
    {
        var digest = Add(1, 1000);
        var fetched = 0;
        using var cache = new InputCache(Kept, 1 << 20, new DiskSpace(0, _free), async (wanted, to, cancel) =>
        {
            fetched++;
            await to.WriteAsync(_ferme[wanted], cancel);
            // What is checked is the open file; what the cache then keeps under its name is another one.
            var name = Assert.IsType<FileStream>(to).Name;
            File.Delete(name);
            await File.WriteAllTextAsync(name, "something else", cancel);
            return true;
        });

        var error = await Assert.ThrowsAsync<ActionException>(() => cache.ReadAsync(digest, Cancel));
        Assert.Equal(GrpcStatusCode.Internal, error.Code);
        Assert.Equal($"the worker cannot keep {digest}: what it reads back is something else", error.Message);
        Assert.Equal(3, fetched);
        Assert.Equal(0, cache.Bytes);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Kept));
    }

    [Fact]
    public async Task TheLeastRecentlyUsedGoFirst()
    {
        var (a, b, c) = (Add(1, 400), Add(2, 400), Add(3, 400));
        using var cache = Open(max: 1000);
        await CopyAsync(cache, a);
        await CopyAsync(cache, b);
        await CopyAsync(cache, a);
        await CopyAsync(cache, c);
        Assert.Equal(800, cache.Bytes);
        Assert.Equal(new[] { a.Hash, c.Hash }.Order(), Directory.EnumerateFiles(Kept).Select(Path.GetFileName).Order());

        // One that is larger than all is used all the same, and not kept.
        var large = Add(4, 5000);
        Assert.Equal(_ferme[large], await CopyAsync(cache, large));
        Assert.True(cache.Bytes <= 1000);
        Assert.False(File.Exists(Path.Combine(Kept, large.Hash)));
    }

    [Fact]
    public async Task ManyCopiesAtOnceDoNotPushEachOtherOut()
    {
        var all = Enumerable.Range(1, 40).Select(i => Add((byte)i, 1000)).ToList();
        using var cache = Open(max: 0);
        var copies = await Task.WhenAll(all.Concat(all).Select(digest => CopyAsync(cache, digest)));
        Assert.All(all.Concat(all).Zip(copies), pair => Assert.Equal(_ferme[pair.First], pair.Second));
        Assert.Equal(0, cache.Bytes);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Kept));
    }

    [Fact]
    public async Task KeptBlobsMakeRoomOnAFullDiskAndNothingComesWithoutIt()
    {
        var (a, b, large) = (Add(1, 400), Add(2, 400), Add(3, 2000));
        _free = () => 1000 - Directory.EnumerateFiles(Kept).Sum(file => new FileInfo(file).Length);
        using var cache = Open();
        await CopyAsync(cache, a);
        await CopyAsync(cache, b);
        Assert.Equal(800, cache.Bytes);
        // 200 bytes are free, and 100 have to stay: the older one goes.
        await CopyAsync(cache, Add(4, 300));
        Assert.Equal(700, cache.Bytes);
        var error = await Assert.ThrowsAsync<ActionException>(() => CopyAsync(cache, large));
        Assert.Equal(GrpcStatusCode.ResourceExhausted, error.Code);
        // What did not come does not count as coming.
        await CopyAsync(cache, Add(5, 300));
    }

    [Fact]
    public async Task WhatIsNotTheBlobIsNotTaken()
    {
        var digest = Digest.Of([1, 2, 3]);
        using var cache = Open();
        var error = await Assert.ThrowsAsync<ActionException>(() => cache.ReadAsync(digest, Cancel));
        Assert.Equal(GrpcStatusCode.FailedPrecondition, error.Code);
        foreach (var wrong in new byte[][] { [1, 2, 4], [1, 2, 3, 4], [] })
        {
            _ferme[digest] = wrong;
            error = await Assert.ThrowsAsync<ActionException>(() => cache.ReadAsync(digest, Cancel));
            Assert.Equal(GrpcStatusCode.Unavailable, error.Code);
        }

        Assert.Empty(Directory.EnumerateFileSystemEntries(Kept));
        Assert.Empty(await cache.ReadAsync(Digest.Empty, Cancel));
        await Assert.ThrowsAsync<ActionException>(() => cache.ReadAsync(digest with { Size = 0 }, Cancel));
        await Assert.ThrowsAsync<ActionException>(() => cache.ReadAsync(digest with { Size = 1L << 40 }, Cancel));

        // A failure is not remembered.
        _ferme[digest] = [1, 2, 3];
        Assert.Equal([1, 2, 3], await cache.ReadAsync(digest, Cancel));
    }

    [Fact]
    public async Task OneWhoGivesUpDoesNotStopTheOthers()
    {
        var digest = Add(1, 1000);
        using var cache = Open();
        using var impatient = new CancellationTokenSource();
        var first = cache.ReadAsync(digest, impatient.Token);
        var second = cache.ReadAsync(digest, Cancel);
        await impatient.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.Equal(_ferme[digest], await second);
        Assert.Equal(1, _fetched);
    }

    [Fact]
    public void WhatCannotBeRemovedIsSaidAndStaysForTheNextTime()
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "root may write anywhere");
        var parent = Path.Combine(_root, "closed");
        var left = Path.Combine(parent, "left");
        Directory.CreateDirectory(left);
        File.WriteAllText(Path.Combine(left, "f"), "");
        File.SetUnixFileMode(parent, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            Assert.False(DirectoryRemoval.Remove(left));
            Assert.True(File.Exists(Path.Combine(left, "f")));
        }
        finally
        {
            File.SetUnixFileMode(parent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Assert.True(DirectoryRemoval.Remove(left));
        Assert.False(Directory.Exists(left));
    }

    [Fact]
    public void WhateverACommandLeavesIsRemovedAndNothingElse()
    {
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "kept"), "");
        var left = Path.Combine(_root, "left");
        Directory.CreateDirectory(left);
        // Links out, a directory nobody may enter with something in it, and one whose path no call takes as a whole.
        var script = $"""
            set -e; cd '{left}'; ln -s '{outside}' link; ln -s nowhere broken; mkdir -p shut/in; echo x > shut/in/f; chmod 000 shut/in shut
            n=$(printf 'd%.0s' $(seq 200)); mkdir $n; echo deep > $n/f
            for i in $(seq 40); do mkdir t; mv $n t/$n; mv t $n; done
            """;
        using (var shell = Process.Start(new ProcessStartInfo("/bin/sh", ["-c", script]))!)
        {
            shell.WaitForExit();
            Assert.Equal(0, shell.ExitCode);
        }

        Assert.True(DirectoryRemoval.Remove(left));
        Assert.Equal([outside], Directory.EnumerateFileSystemEntries(_root));
        Assert.True(File.Exists(Path.Combine(outside, "kept")));
        Assert.True(DirectoryRemoval.Remove(left));
    }
}

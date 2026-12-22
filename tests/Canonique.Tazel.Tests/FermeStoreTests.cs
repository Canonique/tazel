// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.FermeDeCompilation;
using CsCheck;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>The store of the Ferme de Compilation (#148).</summary>
public sealed class FermeStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tazel-tests", Guid.NewGuid().ToString("N"));
    private readonly Clock _clock = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData("", 1)]
    [InlineData("../../../etc/passwd", 1)]
    [InlineData("E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855", 1)]
    [InlineData("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", -1)]
    public void WhatIsNoDigestIsRefused(string? hash, long size)
    {
        Assert.False(BlobDigest.TryCreate(hash, size, out var digest));
        Assert.Equal(default, digest);
    }

    [Fact]
    public async Task ABlobIsThereOnceItIsWholeAndRight()
    {
        using var store = Open();
        var (digest, bytes) = Blob("hello");
        Assert.Equal([digest], store.Missing([digest, digest]));
        Assert.Null(store.OpenRead(digest));

        var upload = store.BeginUpload(digest);
        await using (upload.ConfigureAwait(true))
        {
            await upload.WriteAsync(bytes.AsMemory(0, 2), Token);
            Assert.Equal(2, upload.Written);
            Assert.Equal([digest], store.Missing([digest]));
            await upload.WriteAsync(bytes.AsMemory(2), Token);
            await upload.CommitAsync();
        }

        Assert.Empty(store.Missing([digest]));
        Assert.Equal(bytes, await ReadAsync(store, digest));
        Assert.Equal(new StoreStatistics(1, 0, 5, 0, 0, 0), store.Statistics);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_root, "uploads")));
    }

    [Fact]
    public async Task WrongBytesLeaveNothing()
    {
        using var store = Open(max: 10);
        var (digest, _) = Blob("hello");
        foreach (var wrong in new[] { "hellO", "hell", "hello!" })
        {
            var error = await Assert.ThrowsAsync<StoreException>(() => store.PutAsync(digest, Encoding.UTF8.GetBytes(wrong), Token));
            Assert.Equal(StoreRefusal.WrongContent, error.Refusal);
        }

        Assert.Equal([digest], store.Missing([digest]));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_root, "uploads")));

        // Nor did they keep their room: two blobs fill the store.
        await PutAsync(store, "12345");
        await PutAsync(store, "67890");
        Assert.Equal(10, store.Statistics.Bytes);
    }

    [Fact]
    public async Task TheEmptyBlobIsAlwaysThereAndNeverKept()
    {
        using var store = Open();
        Assert.Empty(store.Missing([BlobDigest.Empty]));
        Assert.Empty((await ReadAsync(store, BlobDigest.Empty))!);
        await store.PutAsync(BlobDigest.Empty, default, Token);
        store.PutResult(Action("a"), [1], [BlobDigest.Empty]);
        Assert.NotNull(store.GetResult(Action("a")));
        Assert.Equal(0, store.Statistics.Blobs);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_root, "uploads")));
    }

    [Fact]
    public async Task ABlobThatCanNeverFitIsRefusedBeforeItComes()
    {
        using var store = Open(max: 10, blob: 8);
        Assert.Equal(StoreRefusal.TooLarge, Assert.Throws<StoreException>(() => store.BeginUpload(Blob("123456789").Digest)).Refusal);

        await PutAsync(store, "abc");
        var first = store.BeginUpload(Blob("12345678").Digest);
        await using (first.ConfigureAwait(true))
        {
            // What the other upload was promised is not given twice, and nothing is evicted in vain.
            Assert.Equal(StoreRefusal.Full, Assert.Throws<StoreException>(() => store.BeginUpload(Blob("1234").Digest)).Refusal);
        }

        await PutAsync(store, "1234");
    }

    [Fact]
    public async Task WhatWasNotUsedForLongestGoesFirst()
    {
        using var store = Open(max: 9);
        var (one, two, three) = (await PutAsync(store, "111"), await PutAsync(store, "222"), await PutAsync(store, "333"));
        // Reading a blob and asking for it both count.
        await ReadAsync(store, one);
        Assert.Empty(store.Missing([two]));

        var four = await PutAsync(store, "444");
        Assert.Equal([three], store.Missing([three, four, two, one]));
        await PutAsync(store, "555555");
        Assert.Equal([four, two], store.Missing([one, four, two]));
        Assert.Equal(3, store.Statistics.Evicted);
    }

    [Fact]
    public async Task ABlobStaysAsLongAsAResultNeedsIt()
    {
        using var store = Open(max: 12);
        var shared = await PutAsync(store, "111");
        var own = await PutAsync(store, "222");
        store.PutResult(Action("a"), [1], [shared, own]);
        store.PutResult(Action("b"), [2], [shared]);
        var loose = await PutAsync(store, "333");

        // The loose blob is the newest, and still the only one that may go before a result does.
        Assert.NotNull(store.GetResult(Action("b")));
        await PutAsync(store, "4444");
        Assert.Null(store.GetResult(Action("a")));
        Assert.Empty(store.Missing([shared]));
        Assert.Equal([own], store.Missing([own, loose]));
        Assert.Equal([2], store.GetResult(Action("b")));
        Assert.Equal(new StoreStatistics(3, 1, 11, 2, 1, 2), store.Statistics);
    }

    [Fact]
    public async Task AResultNeedsItsBlobsHere()
    {
        using var store = Open();
        var here = await PutAsync(store, "here");
        var gone = Blob("gone").Digest;
        Assert.True(BlobDigest.TryCreate(here.Hash, here.Size + 1, out var otherSize));

        var error = Assert.Throws<StoreException>(() => store.PutResult(Action("a"), [1], [here, gone, otherSize]));
        Assert.Equal(StoreRefusal.MissingBlobs, error.Refusal);
        Assert.Equal([gone, otherSize], error.Missing);
        Assert.Null(store.GetResult(Action("a")));

        store.PutResult(Action("a"), [1], [here, here]);
        Assert.Equal([1], store.GetResult(Action("a")));
        Assert.True(BlobDigest.TryCreate(Action("a").Hash, 99, out var otherAction));
        Assert.Null(store.GetResult(otherAction));
    }

    [Fact]
    public async Task ANewResultTakesThePlaceOfTheOld()
    {
        using var store = Open(max: 8);
        var (one, two) = (await PutAsync(store, "111"), await PutAsync(store, "222"));
        store.PutResult(Action("a"), [1, 1], [one]);
        store.PutResult(Action("a"), [2, 2], [one, two]);

        Assert.Equal([2, 2], store.GetResult(Action("a")));
        Assert.Equal(new StoreStatistics(2, 1, 8, 1, 0, 0), store.Statistics);

        // No room beside the very blobs it needs: refused, and they are free to go again.
        var error = Assert.Throws<StoreException>(() => store.PutResult(Action("b"), [3, 3, 3], [one, two]));
        Assert.Equal(StoreRefusal.Full, error.Refusal);
        await PutAsync(store, "44444444");
        Assert.Equal(1, store.Statistics.Blobs);
    }

    [Fact]
    public async Task EverythingIsThereAfterARestart()
    {
        BlobDigest old, held, recent;
        using (var store = Open())
        {
            (old, held) = (await PutAsync(store, "old"), await PutAsync(store, "held"));
            store.PutResult(Action("a"), [7], [held]);
            _clock.Now += TimeSpan.FromHours(1);
            recent = await PutAsync(store, "recent");
            _clock.Now += TimeSpan.FromHours(1);
            Assert.NotNull(store.GetResult(Action("a")));
            Assert.Equal(StoreRefusal.InUse, Assert.Throws<StoreException>(() => Open()).Refusal);
        }

        // What an upload left, and files that are no blobs.
        File.WriteAllText(Path.Combine(_root, "uploads", "half"), "x");
        Directory.CreateDirectory(Path.Combine(_root, "cas", "notes"));
        File.WriteAllText(Path.Combine(_root, "cas", "notes", "readme"), "x");
        File.WriteAllText(Path.Combine(_root, "cas", old.Hash[..2], "readme"), "x");

        // The limit is lower now: the order of use was kept, and the result was used last.
        using (var store = Open(max: 11))
        {
            Assert.Equal(new StoreStatistics(2, 1, 11, 0, 0, 1), store.Statistics);
            Assert.Equal([old], store.Missing([old, recent, held]));
            Assert.Equal([7], store.GetResult(Action("a")));
            Assert.Empty(Directory.EnumerateFiles(Path.Combine(_root, "uploads")));
        }
    }

    [Fact]
    public async Task WhatSomebodyTookFromTheDirectoryIsMissing()
    {
        BlobDigest gone, cut, lost;
        using (var store = Open())
        {
            (gone, cut, lost) = (await PutAsync(store, "gone"), await PutAsync(store, "cut short"), await PutAsync(store, "lost"));
            store.PutResult(Action("a"), [1], [gone]);
            store.PutResult(Action("b"), [2], [cut]);
            store.PutResult(Action("c"), [3], [lost]);
            File.Delete(FileOf(gone));
            File.WriteAllText(FileOf(cut), "cut");

            Assert.Null(store.GetResult(Action("a")));
            Assert.Null(store.OpenRead(cut));
            Assert.Null(store.GetResult(Action("b")));

            // The same blob may come again.
            Assert.Equal(cut, await PutAsync(store, "cut short"));
            Assert.Equal("cut short"u8.ToArray(), await ReadAsync(store, cut));
            Assert.Equal(new StoreStatistics(2, 1, 14, 0, 2, 0), store.Statistics);
        }

        File.Delete(FileOf(lost));
        File.WriteAllText(FileOf(cut), "cut");
        using (var store = Open())
        {
            Assert.Null(store.GetResult(Action("c")));
            Assert.Equal(new StoreStatistics(1, 0, 3, 0, 1, 0), store.Statistics);
            // A name whose bytes were damaged while nobody looked gets the right ones.
            Assert.Equal(cut, await PutAsync(store, "cut short"));
            Assert.Equal("cut short"u8.ToArray(), await ReadAsync(store, cut));
            Assert.Equal(9, store.Statistics.Bytes);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("DROP TABLE result_blobs")]
    [InlineData("CREATE TABLE more (x)")]
    [InlineData("DROP TABLE results; CREATE TABLE results (action TEXT PRIMARY KEY, result BLOB)")]
    public async Task ATableThatIsNotThisOneIsMadeAnew(string? change)
    {
        BlobDigest blob;
        using (var store = Open())
        {
            blob = await PutAsync(store, "blob");
            store.PutResult(Action("a"), [1], [blob]);
        }

        var table = Path.Combine(_root, "ac.sqlite3");
        if (change is not null)
        {
            using var connection = new SqliteConnection($"Data Source={table};Pooling=False");
            connection.Open();
            using var command = connection.CreateCommand();
#pragma warning disable CA2100 // The text is one of the cases above.
            command.CommandText = change;
#pragma warning restore CA2100
            command.ExecuteNonQuery();
        }
        else
        {
            File.WriteAllText(table, "this is no database, however long the text of it may be");
        }

        using (var store = Open())
        {
            Assert.Null(store.GetResult(Action("a")));
            Assert.Empty(store.Missing([blob]));
            store.PutResult(Action("a"), [2], [blob]);
            Assert.Equal([2], store.GetResult(Action("a")));
        }
    }

    [Fact]
    public async Task ABlobStaysWhileItIsRead()
    {
        using var store = Open(max: 8);
        var (read, other) = (await PutAsync(store, "12345"), await PutAsync(store, "abc"));
        var reading = store.OpenRead(read)!;
        await using (reading.ConfigureAwait(true))
        {
            // Its bytes are on the disk until the reader is done, so they count until then: only the other one can go.
            await PutAsync(store, "xyz");
            Assert.Equal([other], store.Missing([read, other]));
            Assert.Equal(StoreRefusal.Full, Assert.Throws<StoreException>(() => store.BeginUpload(Blob("1234").Digest)).Refusal);
            Assert.Equal("12345", Encoding.UTF8.GetString(await ReadAllAsync(reading)));
        }

        // Disposing of it again gives nothing back twice.
        await reading.DisposeAsync();
        await PutAsync(store, "12345678");
        Assert.Equal([read], store.Missing([read]));
    }

    [Fact]
    public async Task ABlobCanBeReadFromAnyOfItsBytes()
    {
        using var store = Open();
        var digest = await PutAsync(store, "hello");
        foreach (var (offset, rest) in new[] { (0, "hello"), (2, "llo"), (5, "") })
        {
            var reader = store.OpenRead(digest, offset)!;
            await using (reader.ConfigureAwait(true))
            {
                Assert.Equal(digest, reader.Digest);
                Assert.Equal(rest, Encoding.UTF8.GetString(await ReadAllAsync(reader)));
            }
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => store.OpenRead(digest, 6));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.OpenRead(digest, -1));
    }

    [Fact]
    public async Task ADamagedBlobIsNeverGivenOutWhole()
    {
        using var store = Open();
        var digest = await PutAsync(store, "hello");
        store.PutResult(Action("a"), [1], [digest]);
        // The same size, so nothing but its bytes tells.
        File.WriteAllText(FileOf(digest), "hellO");

        var again = store.BeginUpload(digest);
        await using (again.ConfigureAwait(true))
        {
            await again.WriteAsync("hello"u8.ToArray(), Token);
            var error = await Assert.ThrowsAsync<StoreException>(() => ReadAsync(store, digest));
            Assert.Equal(StoreRefusal.Damaged, error.Refusal);
            Assert.False(File.Exists(FileOf(digest)));
            // Sent again while it looked whole: the client is told, or it would rely on what is gone.
            Assert.Equal(StoreRefusal.Damaged, (await Assert.ThrowsAsync<StoreException>(again.CommitAsync)).Refusal);
        }

        Assert.Null(store.GetResult(Action("a")));
        await PutAsync(store, "hello");
        Assert.Equal("hello"u8.ToArray(), await ReadAsync(store, digest));
    }

    [Fact]
    public async Task ABlobCutWhileItIsReadIsDamaged()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows lets nobody write to a blob that is read");
        using var store = Open();
        var digest = await PutAsync(store, "hello");
        var reader = store.OpenRead(digest, 1)!;
        await using (reader.ConfigureAwait(true))
        {
            using (var file = new FileStream(FileOf(digest), FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            {
                file.SetLength(1);
            }

            Assert.Equal(StoreRefusal.Damaged, (await Assert.ThrowsAsync<StoreException>(() => ReadAllAsync(reader))).Refusal);
        }

        Assert.Equal([digest], store.Missing([digest]));
        store.Drop(digest);
    }

    [Fact]
    public async Task SendingABlobAgainPushesNothingOut()
    {
        using var store = Open(max: 6);
        var (one, two) = (await PutAsync(store, "111"), await PutAsync(store, "222"));
        var again = store.BeginUpload(one);
        await using (again.ConfigureAwait(true))
        {
            await again.WriteAsync("111"u8.ToArray(), Token);
            Assert.Empty(Directory.EnumerateFiles(Path.Combine(_root, "uploads")));
            await again.CommitAsync();
        }

        Assert.Empty(store.Missing([one, two]));
        Assert.Equal(StoreRefusal.WrongContent, (await Assert.ThrowsAsync<StoreException>(() => store.PutAsync(two, "223"u8.ToArray(), Token))).Refusal);
        Assert.Equal(0, store.Statistics.Evicted);
    }

    [Fact]
    public async Task TinyEntriesDoNotFitWithoutEnd()
    {
        using var store = Open(max: 3_200, entry: 320);
        var blob = await PutAsync(store, "x");
        for (var i = 0; i < 100; i++)
        {
            store.PutResult(Action($"{i}"), [], [blob]);
        }

        // 321 bytes for the blob, 330 for each result: the entry itself, and one blob it names.
        Assert.Equal(new StoreStatistics(1, 8, 321 + (8 * 330), 0, 0, 92), store.Statistics);
        Assert.Equal([], store.GetResult(Action("99"))!);
    }

    [Fact]
    public async Task AStoreThatDoesNotOpenLetsGoOfItsDirectory()
    {
        var table = Path.Combine(_root, "ac.sqlite3");
        Directory.CreateDirectory(table);
        Assert.Throws<UnauthorizedAccessException>(() => Open());
        Directory.Delete(table);
        using var store = Open(max: 4);

        // An upload that cannot begin keeps no room.
        Directory.Delete(Path.Combine(_root, "uploads"));
        Assert.Throws<DirectoryNotFoundException>(() => store.BeginUpload(Blob("1234").Digest));
        Directory.CreateDirectory(Path.Combine(_root, "uploads"));
        await PutAsync(store, "1234");
    }

    [Fact]
    public void ARefusalKeepsItsCause()
    {
        var cause = new IOException("disk");
        Assert.Same(cause, new StoreException("text", cause).InnerException);
        Assert.Equal("text", new StoreException("text").Message);
        Assert.Equal(StoreRefusal.None, new StoreException().Refusal);
    }

    [Fact]
    public async Task ManyClientsAtOnceNeverSeeAWrongBlobNorFillTheDisk()
    {
        const int limit = 40_000;
        using var store = Open(max: limit);
        var blobs = Enumerable.Range(0, 24).Select(i => Blob(new string((char)('a' + i), 4_000))).ToList();
        await Parallel.ForEachAsync(Enumerable.Range(0, 8), Token, async (client, cancel) =>
        {
            var random = new Random(client);
            for (var i = 0; i < 60; i++)
            {
                var (digest, bytes) = blobs[random.Next(blobs.Count)];
                try
                {
                    await store.PutAsync(digest, bytes, cancel);
                    store.PutResult(Action($"{client}/{random.Next(3)}"), [(byte)client], [digest]);
                }
                catch (StoreException error) when (error.Refusal is StoreRefusal.MissingBlobs or StoreRefusal.Full)
                {
                    // Another client's blobs took the room meanwhile.
                }

                if (await ReadAsync(store, blobs[random.Next(blobs.Count)].Digest) is { } read)
                {
                    Assert.Equal(4_000, read.Length);
                    Assert.Single(read.Distinct());
                }
            }
        });

        Assert.InRange(store.Statistics.Bytes, 1, limit);
        var onDisk = new DirectoryInfo(Path.Combine(_root, "cas")).EnumerateFiles("*", SearchOption.AllDirectories).ToList();
        Assert.Equal(store.Statistics.Blobs, onDisk.Count);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_root, "uploads")));
    }

    [Fact]
    public void AnyOrderOfRequestsKeepsThePromises()
    {
        Gen.Int[0, int.MaxValue].Sample(seed => RunAnyOrderAsync(new Random(seed)).GetAwaiter().GetResult(), iter: 60, threads: 1);
    }

    // Uploads, results, reads and restarts in any order: a result comes back as it was last kept, with all its blobs, or
    // not at all, and the store stays within its limit.
    private async Task RunAnyOrderAsync(Random random)
    {
        const int limit = 60;
        Dispose();
        var kept = new Dictionary<BlobDigest, (byte[] Result, BlobDigest[] Needs)>();
        var blobs = Enumerable.Range(0, 12).Select(i => Blob(new string((char)('a' + i), i + 1))).ToArray();
        var store = Open(limit);
        try
        {
            for (var step = 0; step < 60; step++)
            {
                _clock.Now += TimeSpan.FromSeconds(random.Next(90));
                var action = Action($"{random.Next(6)}");
                switch (random.Next(6))
                {
                    case 0:
                        store.Dispose();
                        store = Open(limit);
                        break;
                    case 1 or 2:
                        var (digest, bytes) = blobs[random.Next(blobs.Length)];
                        await store.PutAsync(digest, bytes, Token);
                        Assert.Equal(bytes, await ReadAsync(store, digest));
                        break;
                    case 3 or 4:
                        var needs = random.GetItems(blobs, random.Next(4)).Select(blob => blob.Digest).Distinct().ToArray();
                        var result = new byte[random.Next(1, 4)];
                        random.NextBytes(result);
                        var missing = store.Missing(needs);
                        if (missing.Count > 0)
                        {
                            Assert.Equal(missing, Assert.Throws<StoreException>(() => store.PutResult(action, result, needs)).Missing);
                            break;
                        }

                        store.PutResult(action, result, needs);
                        kept[action] = (result, needs);
                        break;
                    default:
                        if (store.GetResult(action) is { } found)
                        {
                            Assert.Equal(kept[action].Result, found);
                            Assert.Empty(store.Missing(kept[action].Needs));
                        }

                        break;
                }

                var files = new DirectoryInfo(Path.Combine(_root, "cas")).EnumerateFiles("*", SearchOption.AllDirectories).ToList();
                var statistics = store.Statistics;
                Assert.InRange(statistics.Bytes, files.Sum(file => file.Length), limit);
                Assert.Equal(statistics.Blobs, files.Count);
            }
        }
        finally
        {
            store.Dispose();
        }
    }

    // Without what an entry counts by itself, unless a test is about that, so that the sums are those of the bytes.
    private FermeStore Open(long max = 1 << 20, long blob = StoreLimits.DefaultMaxBlobBytes, long entry = 0) =>
        FermeStore.Open(_root, new StoreLimits(max, blob, entry), _clock);

    private string FileOf(BlobDigest digest) => Path.Combine(_root, "cas", digest.Hash[..2], digest.Hash[2..]);

    private static (BlobDigest Digest, byte[] Bytes) Blob(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        Assert.True(BlobDigest.TryCreate(Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.Length, out var digest));
        return (digest, bytes);
    }

    private static BlobDigest Action(string name) => Blob("action " + name).Digest;

    private static async Task<BlobDigest> PutAsync(FermeStore store, string text)
    {
        var (digest, bytes) = Blob(text);
        await store.PutAsync(digest, bytes, Token);
        return digest;
    }

    private static async Task<byte[]?> ReadAsync(FermeStore store, BlobDigest digest)
    {
        if (store.OpenRead(digest) is not { } reader)
        {
            return null;
        }

        await using (reader.ConfigureAwait(false))
        {
            return await ReadAllAsync(reader);
        }
    }

    // In pieces, as a service sends them.
    private static async Task<byte[]> ReadAllAsync(BlobReader reader)
    {
        var bytes = new List<byte>();
        var buffer = new byte[3];
        while (await reader.ReadAsync(buffer, Token) is > 0 and var read)
        {
            bytes.AddRange(buffer.AsSpan(0, read));
        }

        return [.. bytes];
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }
}

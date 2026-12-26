// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Reapi;
using Canonique.Tazel.Worker;
using Google.Protobuf;
using Xunit;
using Re = Build.Bazel.Remote.Execution.V2;

namespace Canonique.Tazel.Tests;

/// <summary>The toolchains a worker keeps laid out, and which actions get them.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class WorkerKeptTreesTests : IDisposable
{
    private static readonly string Name = new('a', 64);
    private static readonly ActionLimits Limits = new(100, 1 << 20, 1 << 20);
    private static readonly DiskSpace Roomy = new(0, () => long.MaxValue);

    private readonly string _root = Directory.CreateTempSubdirectory("tazel-worker-trees-").FullName;
    private readonly Source _source = new();
    private readonly List<ActionCommand> _ran = [];

    public WorkerKeptTreesTests() => Assert.SkipUnless(OperatingSystem.IsLinux(), "a worker runs on Linux");

    public void Dispose() => Assert.True(DirectoryRemoval.Remove(_root));

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private string Store => Path.Combine(_root, "Toolchains");

    private sealed class Source : IInputSource
    {
        private readonly ConcurrentDictionary<Digest, byte[]> _blobs = [];
        public readonly ConcurrentDictionary<Digest, int> Copies = [];
        public Task Gate = Task.CompletedTask;

        public Digest Add(byte[] bytes)
        {
            var digest = Digest.Of(bytes);
            _blobs[digest] = bytes;
            return digest;
        }

        public void Lose(Digest digest) => _blobs.TryRemove(digest, out _);

        public Action Ahead = () => { };

        public Task<byte[]> ReadAsync(Digest digest, CancellationToken cancel) => Task.FromResult(_blobs[digest]);

        public Task FetchAheadAsync(IEnumerable<Digest> digests, CancellationToken cancel)
        {
            Ahead();
            return Task.CompletedTask;
        }

        public async Task CopyToAsync(Digest digest, string path, CancellationToken cancel)
        {
            await Gate.WaitAsync(cancel);
            Copies.AddOrUpdate(digest, 1, (_, before) => before + 1);
            await File.WriteAllBytesAsync(path, _blobs.TryGetValue(digest, out var bytes) ? bytes
                : throw new ActionException(GrpcStatusCode.FailedPrecondition, $"no {digest}"), cancel);
        }
    }

    private sealed class Runner(Action<ActionCommand> run) : IActionRunner
    {
        public Task<int> RunAsync(ActionCommand command, Stream output, Stream errors, CancellationToken cancel)
        {
            run(command);
            return Task.FromResult(0);
        }
    }

    private KeptTrees Open(long max = 1 << 16) => new(Store, max, Limits, Roomy, _source);

    // Of a toolchain with 100 bytes: its directory, bin, cc and the link to it.
    private const long Counted = 100 + (4 * 4096);

    private static byte[] Bytes(string text, int size) => Encoding.UTF8.GetBytes(text.PadRight(size, '.'));

    // bin/cc with the text, and a link to it.
    private (Digest Tree, Digest File) Toolchain(string text, int size = 100)
    {
        var file = _source.Add(Bytes(text, size));
        var bin = new Re.Directory { Files = { new Re.FileNode { Name = "cc", Digest = file.ToMessage(), IsExecutable = true } } };
        var root = new Re.Directory
        {
            Directories = { new Re.DirectoryNode { Name = "bin", Digest = _source.Add(bin.ToByteArray()).ToMessage() } },
            Symlinks = { new Re.SymlinkNode { Name = "cc", Target = "bin/cc" } },
        };
        return (_source.Add(root.ToByteArray()), file);
    }

    private async Task<ActionOutcome> ExecuteAsync(
        KeptTrees trees, IEnumerable<(string Name, Digest Tree)> toolchains, string working = "", string output = "out", ActionLimits? limits = null)
    {
        var among = new Re.Directory { Directories = { toolchains.Select(one => new Re.DirectoryNode { Name = one.Name, Digest = one.Tree.ToMessage() }) } };
        var root = new Re.Directory { Directories = { new Re.DirectoryNode { Name = ".tazel-toolchains", Digest = _source.Add(among.ToByteArray()).ToMessage() } } };
        var command = new Re.Command { Arguments = { "cc" }, WorkingDirectory = working, OutputPaths = { output } };
        var action = new Re.Action
        {
            CommandDigest = _source.Add(command.ToByteArray()).ToMessage(),
            InputRootDigest = _source.Add(root.ToByteArray()).ToMessage(),
        };
        var executor = new ActionExecutor(_source, (_, _) => Task.CompletedTask, new Runner(_ran.Add), Directory.CreateDirectory(Path.Combine(_root, "scratch")).FullName,
            limits ?? Limits, Roomy, TimeProvider.System, trees);
        return await executor.ExecuteAsync(_source.Add(action.ToByteArray()), TimeSpan.FromSeconds(20), Cancel);
    }

    [Fact]
    public async Task ATreeIsLaidOutOnceForAllWhoWantIt()
    {
        using var trees = Open();
        var (tree, file) = Toolchain("one");
        var open = new TaskCompletionSource();
        _source.Gate = open.Task;
        var both = Task.WhenAll(trees.HoldAsync(tree, Cancel), trees.HoldAsync(tree, Cancel));
        Assert.Equal(0, trees.Bytes);
        open.SetResult();
        var held = await both;

        Assert.Equal(held[0]!.Path, held[1]!.Path);
        Assert.Equal(new TreeSize(3, 100), held[0]!.Size);
        Assert.StartsWith("one", await File.ReadAllTextAsync(Path.Combine(held[0]!.Path, "cc"), Cancel), StringComparison.Ordinal);
        Assert.True(File.GetUnixFileMode(Path.Combine(held[0]!.Path, "bin", "cc")).HasFlag(UnixFileMode.OtherExecute));
        Array.ForEach(held, one => one!.Dispose());

        using var later = await trees.HoldAsync(tree, Cancel);
        Assert.Equal((held[0]!.Path, 1, Counted), (later!.Path, _source.Copies[file], trees.Bytes));
    }

    [Fact]
    public async Task OneWhoGivesUpDoesNotStopItForTheOther()
    {
        using var trees = Open();
        var (tree, _) = Toolchain("one");
        var open = new TaskCompletionSource();
        _source.Gate = open.Task;
        using var impatient = new CancellationTokenSource();
        var first = trees.HoldAsync(tree, impatient.Token);
        var second = trees.HoldAsync(tree, Cancel);
        await impatient.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        open.SetResult();
        using var held = await second;
        Assert.True(File.Exists(Path.Combine(held!.Path, "bin", "cc")));
    }

    [Fact]
    public async Task WhatNobodyWaitsForIsNotLaidOut()
    {
        using var trees = Open();
        var (tree, file) = Toolchain("one");
        _source.Gate = new TaskCompletionSource().Task;
        using var impatient = new CancellationTokenSource();
        var only = trees.HoldAsync(tree, impatient.Token);
        await impatient.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => only);

        // The next begins anew, and what the first had made goes.
        _source.Gate = Task.CompletedTask;
        using var held = await trees.HoldAsync(tree, Cancel);
        Assert.Equal((1, Counted), (_source.Copies[file], trees.Bytes));
        while (Directory.GetFileSystemEntries(Store).Length != 1)
        {
            await Task.Delay(20, Cancel);
        }

        Assert.True(File.Exists(Path.Combine(held!.Path, "cc")));
    }

    [Fact]
    public async Task EmptyFilesAndDirectoriesCountToo()
    {
        using var trees = Open(max: 10 * 4096);
        Digest Empty(int files, string name) => _source.Add(new Re.Directory
        {
            Files = { Enumerable.Range(0, files).Select(i => new Re.FileNode { Name = $"{name}{i}", Digest = _source.Add([]).ToMessage() }) },
        }.ToByteArray());

        (await trees.HoldAsync(Empty(5, "a"), Cancel))!.Dispose();
        Assert.Equal(6 * 4096, trees.Bytes);
        (await trees.HoldAsync(Empty(5, "b"), Cancel))!.Dispose();
        Assert.Equal(6 * 4096, trees.Bytes);
        Assert.Null(await trees.HoldAsync(Empty(11, "c"), Cancel));
    }

    [Fact]
    public async Task TheOldestGoesFirstAndNoneInUse()
    {
        using var trees = Open(max: (2 * Counted) + 50);
        var (one, two, three) = (Toolchain("one").Tree, Toolchain("two").Tree, Toolchain("three").Tree);
        var used = await trees.HoldAsync(one, Cancel);
        var second = await trees.HoldAsync(two, Cancel);
        second!.Dispose();
        second.Dispose();

        using var third = await trees.HoldAsync(three, Cancel);
        Assert.Equal((true, false, true, 2 * Counted), (Directory.Exists(used!.Path), Directory.Exists(second.Path), Directory.Exists(third!.Path), trees.Bytes));
        Assert.False(trees.RemoveOldest());
        used.Dispose();
        Assert.True(trees.RemoveOldest());
        Assert.False(Directory.Exists(used.Path));
    }

    [Fact]
    public async Task OneThatFailedIsTriedAgain()
    {
        using var trees = Open();
        var (tree, file) = Toolchain("one");
        _source.Lose(file);
        await Assert.ThrowsAsync<ActionException>(() => trees.HoldAsync(tree, Cancel));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Store));
        _source.Add(Bytes("one", 100));
        using var held = await trees.HoldAsync(tree, Cancel);
        Assert.True(File.Exists(Path.Combine(held!.Path, "cc")));
    }

    [Fact]
    public async Task AWorkerDoesNotTrustWhatAnEarlierOneLeft()
    {
        var (tree, file) = Toolchain("one");
        using (var before = Open())
        {
            using var held = await before.HoldAsync(tree, Cancel);
            await File.WriteAllTextAsync(Path.Combine(held!.Path, "bin", "cc"), "", Cancel);
        }

        using var trees = Open();
        Assert.Empty(Directory.EnumerateFileSystemEntries(Store));
        using var again = await trees.HoldAsync(tree, Cancel);
        Assert.StartsWith("one", await File.ReadAllTextAsync(Path.Combine(again!.Path, "cc"), Cancel), StringComparison.Ordinal);
        Assert.Equal(2, _source.Copies[file]);
    }

    [Fact]
    public async Task ActionsGetTheKeptTreeInAnEmptyDirectory()
    {
        using var trees = Open();
        var (tree, file) = Toolchain("one");
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal(GrpcStatusCode.Ok, (await ExecuteAsync(trees, [(Name, tree)])).Status.Code);
        }

        Assert.Equal(1, _source.Copies[file]);
        Assert.All(_ran, ran => Assert.Equal($".tazel-toolchains/{Name}", Assert.Single(ran.Kept).At));
        // Let go of after the action.
        Assert.True(trees.RemoveOldest());
    }

    [Fact]
    public async Task ATreeIsHeldBeforeOtherInputsAreFetched()
    {
        using var trees = Open();
        var (tree, file) = Toolchain("one");
        Assert.Equal(GrpcStatusCode.Ok, (await ExecuteAsync(trees, [(Name, tree)])).Status.Code);
        // As on a short disk, where what is fetched ahead takes the room of trees.
        var removed = 0;
        _source.Ahead = () => removed += trees.RemoveOldest() ? 1 : 0;
        Assert.Equal(GrpcStatusCode.Ok, (await ExecuteAsync(trees, [(Name, tree)])).Status.Code);
        Assert.Equal((0, 1), (removed, _source.Copies[file]));
    }

    [Theory]
    [InlineData("name")]
    [InlineData("working")]
    [InlineData("output")]
    [InlineData("large")]
    public async Task OthersGetACopyOfTheirOwn(string why)
    {
        using var trees = Open(max: why == "large" ? Counted - 1 : 1 << 16);
        var (tree, file) = Toolchain("one");
        var name = why == "name" ? "llvm" : Name;
        for (var i = 0; i < 2; i++)
        {
            var outcome = await ExecuteAsync(trees, [(name, tree)], working: why == "working" ? $".tazel-toolchains/{name}/bin" : "",
                output: why == "output" ? $".tazel-toolchains/{name}/made/x" : "out");
            Assert.True(outcome.Status.Code == GrpcStatusCode.Ok, outcome.Status.Message);
        }

        Assert.Equal(2, _source.Copies[file]);
        Assert.All(_ran, ran => Assert.Empty(ran.Kept));
        Assert.Equal(0, trees.Bytes);
    }

    [Fact]
    public async Task OnlyFourTreesAreGivenToOneAction()
    {
        using var trees = Open();
        var toolchains = Enumerable.Range(0, 5).Select(i => (Name: new string((char)('a' + i), 64), Toolchain($"{i}").Tree)).ToList();
        Assert.Equal(GrpcStatusCode.Ok, (await ExecuteAsync(trees, toolchains)).Status.Code);
        Assert.Equal(toolchains.Take(4).Select(one => $".tazel-toolchains/{one.Name}"), Assert.Single(_ran).Kept.Select(kept => kept.At));
    }

    [Theory]
    [InlineData(4, 1 << 20, "files and directories")]
    [InlineData(100, 99, "bytes")]
    public async Task AKeptTreeCountsAsInputsOfTheAction(int entries, long bytes, string what)
    {
        using var trees = Open();
        var (tree, _) = Toolchain("one");
        var outcome = await ExecuteAsync(trees, [(Name, tree)], limits: new ActionLimits(entries, bytes, 1 << 20));
        Assert.Equal(GrpcStatusCode.InvalidArgument, outcome.Status.Code);
        Assert.EndsWith(what, outcome.Status.Message, StringComparison.Ordinal);
        Assert.Empty(_ran);
        // A failed action holds nothing either.
        Assert.True(trees.RemoveOldest());
    }

    [Fact]
    public async Task BlobsMakeRoomForTreesAndTreesForAFullDisk()
    {
        var free = long.MaxValue;
        var blobs = new ConcurrentDictionary<Digest, byte[]>();
        Digest Blob(string text)
        {
            var bytes = Bytes(text, 100);
            blobs[Digest.Of(bytes)] = bytes;
            return Digest.Of(bytes);
        }

        using var cache = new InputCache(Path.Combine(_root, "Inputs"), Counted + 150, new DiskSpace(100, () => Volatile.Read(ref free)), async (digest, to, cancel) =>
        {
            await to.WriteAsync(blobs[digest], cancel);
            return true;
        });
        using var trees = Open(max: Counted);
        cache.KeepBeside(trees);
        await cache.ReadAsync(Blob("1"), Cancel);
        await cache.ReadAsync(Blob("2"), Cancel);
        Assert.Equal(200, cache.Bytes);
        // The oldest blob goes as soon as the tree is there.
        var held = await trees.HoldAsync(Toolchain("one").Tree, Cancel);
        Assert.Equal((100L, Counted), (cache.Bytes, trees.Bytes));

        // The disk is full: the blobs go, but not a tree in use.
        Volatile.Write(ref free, 150);
        var full = await Assert.ThrowsAsync<ActionException>(() => cache.ReadAsync(Blob("3"), Cancel));
        Assert.Equal((GrpcStatusCode.ResourceExhausted, 0L, Counted), (full.Code, cache.Bytes, trees.Bytes));
        held!.Dispose();
        await Assert.ThrowsAsync<ActionException>(() => cache.ReadAsync(Blob("3"), Cancel));
        Assert.Equal(0, trees.Bytes);
    }
}

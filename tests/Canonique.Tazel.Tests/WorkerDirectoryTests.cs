// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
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

/// <summary>What a worker makes of the inputs a client names, and what it takes of what a command left.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class WorkerDirectoryTests : IDisposable
{
    private static readonly ActionLimits Limits = new(1000, 1 << 20, 1 << 20);

    private readonly string _root = Directory.CreateTempSubdirectory("tazel-worker-").FullName;
    private readonly Source _source = new();

    public WorkerDirectoryTests() => Assert.SkipUnless(OperatingSystem.IsLinux(), "a worker runs on Linux");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private sealed class Source : IInputSource
    {
        private readonly Dictionary<Digest, byte[]> _blobs = [];

        public Re.Digest Add(byte[] bytes)
        {
            var digest = Digest.Of(bytes);
            _blobs[digest] = bytes;
            return digest.ToMessage();
        }

        public Re.Digest Add(IMessage message) => Add(message.ToByteArray());

        public Task<byte[]> ReadAsync(Digest digest, CancellationToken cancel) => Task.FromResult(_blobs[digest]);

        public Task CopyToAsync(Digest digest, string path, CancellationToken cancel) => File.WriteAllBytesAsync(path, _blobs[digest], cancel);
    }

    private Re.FileNode FileNode(string name, string content, bool executable = false) =>
        new() { Name = name, Digest = _source.Add(Encoding.UTF8.GetBytes(content)), IsExecutable = executable };

    private Task<TreeSize> LayOutAsync(Re.Directory root, ActionLimits? limits = null) =>
        ActionDirectory.LayOutAsync(_source, Digest.From(_source.Add(root)), _root, limits ?? Limits, Cancel);

    private Task<CollectedOutputs> CollectAsync(params string[] outputs) => ActionDirectory.CollectAsync(_root, _root, outputs, Limits, Cancel);

    private string At(string path) => Path.Combine(_root, path);

    private static async Task<ActionException> RefusedAsync(Func<Task> action, GrpcStatusCode code, string said)
    {
        var error = await Assert.ThrowsAnyAsync<ActionException>(action);
        Assert.Equal(code, error.Code);
        Assert.Contains(said, error.Message, StringComparison.Ordinal);
        return error;
    }

    [Fact]
    public async Task InputsAreLaidOutAsTheTreeSays()
    {
        var inner = new Re.Directory { Files = { FileNode("tool", "run", executable: true) }, Symlinks = { new Re.SymlinkNode { Name = "up", Target = "../a.txt" } } };
        await LayOutAsync(new Re.Directory
        {
            Files = { FileNode("a.txt", "hello"), FileNode("empty", "") },
            Directories =
            {
                new Re.DirectoryNode { Name = "one", Digest = _source.Add(inner) },
                new Re.DirectoryNode { Name = "two", Digest = _source.Add(inner) },
                new Re.DirectoryNode { Name = "void", Digest = _source.Add(new Re.Directory()) },
            },
        });

        Assert.Equal("hello", await File.ReadAllTextAsync(At("a.txt"), Cancel));
        Assert.Equal("", await File.ReadAllTextAsync(At("empty"), Cancel));
        Assert.Equal("hello", await File.ReadAllTextAsync(At("two/up"), Cancel));
        Assert.True(File.GetUnixFileMode(At("one/tool")).HasFlag(UnixFileMode.UserExecute));
        Assert.False(File.GetUnixFileMode(At("a.txt")).HasFlag(UnixFileMode.UserExecute));
        Assert.Empty(Directory.GetFileSystemEntries(At("void")));
    }

    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("")]
    [InlineData("a/b")]
    [InlineData("/etc")]
    [InlineData("a\0b")]
    public async Task AnInputCannotLeaveItsDirectoryByName(string name)
    {
        await RefusedAsync(() => LayOutAsync(new Re.Directory { Files = { FileNode(name, "x") } }), GrpcStatusCode.InvalidArgument, "name of an input");
        await RefusedAsync(() => LayOutAsync(new Re.Directory { Directories = { new Re.DirectoryNode { Name = name, Digest = _source.Add(new Re.Directory()) } } }),
            GrpcStatusCode.InvalidArgument, "name of an input");
        await RefusedAsync(() => LayOutAsync(new Re.Directory { Symlinks = { new Re.SymlinkNode { Name = name, Target = "x" } } }),
            GrpcStatusCode.InvalidArgument, "name of an input");
        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }

    [Fact]
    public async Task AnInputIsNotWrittenThroughALinkOfTheSameName()
    {
        var outside = Directory.CreateTempSubdirectory("tazel-worker-outside-");
        try
        {
            var inner = new Re.Directory { Files = { FileNode("stolen", "x") } };
            var target = Path.GetRelativePath(_root, outside.FullName);
            await RefusedAsync(() => LayOutAsync(new Re.Directory
            {
                Symlinks = { new Re.SymlinkNode { Name = "d", Target = target } },
                Directories = { new Re.DirectoryNode { Name = "d", Digest = _source.Add(inner) } },
            }), GrpcStatusCode.InvalidArgument, "twice");
            Assert.Empty(outside.GetFileSystemInfos());
        }
        finally
        {
            outside.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("/etc/passwd")]
    [InlineData("")]
    public async Task OnlyRelativeLinksAreInputs(string target) =>
        await RefusedAsync(() => LayOutAsync(new Re.Directory { Symlinks = { new Re.SymlinkNode { Name = "l", Target = target } } }),
            GrpcStatusCode.InvalidArgument, "only relative links");

    [Fact]
    public async Task ATreeThatNamesItselfManyTimesEndsAtTheLimit()
    {
        // Forty messages that would make 2^40 directories.
        var digest = _source.Add(new Re.Directory());
        for (var i = 0; i < 40; i++)
        {
            digest = _source.Add(new Re.Directory
            {
                Directories = { new Re.DirectoryNode { Name = "a", Digest = digest }, new Re.DirectoryNode { Name = "b", Digest = digest } },
            });
        }

        await RefusedAsync(() => ActionDirectory.LayOutAsync(_source, Digest.From(digest), _root, Limits, Cancel),
            GrpcStatusCode.InvalidArgument, "more than 1000 files");

        digest = _source.Add(new Re.Directory());
        for (var i = 0; i < 200; i++)
        {
            digest = _source.Add(new Re.Directory { Directories = { new Re.DirectoryNode { Name = "d", Digest = digest } } });
        }

        Directory.Delete(_root, recursive: true);
        Directory.CreateDirectory(_root);
        await RefusedAsync(() => ActionDirectory.LayOutAsync(_source, Digest.From(digest), _root, Limits, Cancel),
            GrpcStatusCode.InvalidArgument, "directories deep");
    }

    [Fact]
    public async Task TheBytesOfTheInputsAreCountedBeforeAnyIsFetched()
    {
        var file = FileNode("a", new string('x', 600));
        var twice = new Re.FileNode { Name = "b", Digest = file.Digest };
        await RefusedAsync(() => LayOutAsync(new Re.Directory { Files = { file, twice } }, Limits with { MaxInputBytes = 1000 }),
            GrpcStatusCode.InvalidArgument, "more than 1000 bytes");
        // A size a client made up, which no sum can hold.
        var endless = new Re.FileNode { Name = "b", Digest = new Re.Digest { Hash = file.Digest.Hash, SizeBytes = long.MaxValue } };
        await RefusedAsync(() => LayOutAsync(new Re.Directory { Files = { file, endless } }), GrpcStatusCode.InvalidArgument, "bytes");
        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }

    [Fact]
    public async Task WhatIsNoDirectoryMessageIsRefused()
    {
        var digest = Digest.From(_source.Add([0xFF, 0xFF, 0xFF]));
        await RefusedAsync(() => ActionDirectory.LayOutAsync(_source, digest, _root, Limits, Cancel), GrpcStatusCode.InvalidArgument, "not what it should be");
        await RefusedAsync(() => LayOutAsync(new Re.Directory { Files = { new Re.FileNode { Name = "a", Digest = new Re.Digest { Hash = "../x", SizeBytes = 1 } } } }),
            GrpcStatusCode.InvalidArgument, "no digest");
        await RefusedAsync(() => LayOutAsync(new Re.Directory { Directories = { new Re.DirectoryNode { Name = "d" } } }),
            GrpcStatusCode.InvalidArgument, "no digest");
    }

    [Fact]
    public async Task TheWorkingDirectoryAndTheOutputsStayInside()
    {
        Directory.CreateDirectory(At("work"));
        File.CreateSymbolicLink(At("link"), "/tmp");
        Assert.Equal(_root, ActionDirectory.WorkingDirectoryOf(new Re.Command(), _root));
        Assert.Equal(At("work"), ActionDirectory.WorkingDirectoryOf(new Re.Command { WorkingDirectory = "work" }, _root));
        foreach (var wrong in new[] { "..", "missing", "link", "/tmp", "work/../.." })
        {
            await RefusedAsync(() => Task.FromResult(ActionDirectory.WorkingDirectoryOf(new Re.Command { WorkingDirectory = wrong }, _root)),
                GrpcStatusCode.InvalidArgument, "working directory");
        }

        foreach (var wrong in new[] { "../x", "/etc/passwd", "a//b", "" })
        {
            await RefusedAsync(() => Task.FromResult(ActionDirectory.OutputsOf(new Re.Command { OutputPaths = { "a", wrong } })),
                GrpcStatusCode.InvalidArgument, "not a path below");
        }
    }

    [Fact]
    public async Task TheDirectoriesAboveTheOutputsAreMadeAndNotThroughALink()
    {
        File.CreateSymbolicLink(At("link"), "/tmp");
        ActionDirectory.MakeParents(_root, ["out/deep/a.o", "b.o"]);
        Assert.True(Directory.Exists(At("out/deep")));
        Assert.False(Path.Exists(At("out/deep/a.o")));
        await RefusedAsync(() =>
        {
            ActionDirectory.MakeParents(_root, ["link/evil/a.o"]);
            return Task.CompletedTask;
        }, GrpcStatusCode.InvalidArgument, "below link");
    }

    [Fact]
    public async Task OutputsAreFilesDirectoriesAndLinksAndWhatIsMissingIsLeftOut()
    {
        Directory.CreateDirectory(At("tree/b/c"));
        Directory.CreateDirectory(At("tree/a/c"));
        await File.WriteAllTextAsync(At("tree/B"), "same", Cancel);
        await File.WriteAllTextAsync(At("tree/a/c/x"), "same", Cancel);
        await File.WriteAllTextAsync(At("tree/b/c/x"), "same", Cancel);
        await File.WriteAllTextAsync(At("app"), "binary", Cancel);
        File.SetUnixFileMode(At("app"), UnixFileMode.UserRead | UnixFileMode.UserExecute);
        File.CreateSymbolicLink(At("latest"), "app");

        var collected = await CollectAsync("app", "latest", "missing", "nowhere/x", "tree");

        var file = Assert.Single(collected.Result.OutputFiles);
        Assert.Equal(("app", true, Digest.Of("binary"u8)), (file.Path, file.IsExecutable, Digest.From(file.Digest)));
        var link = Assert.Single(collected.Result.OutputSymlinks);
        Assert.Equal(("latest", "app"), (link.Path, link.Target));
        var directory = Assert.Single(collected.Result.OutputDirectories);
        var blobs = collected.Blobs.ToDictionary(blob => blob.Digest);
        var tree = Re.Tree.Parser.ParseFrom(blobs[Digest.From(directory.TreeDigest)].Bytes);
        Assert.Equal(["a", "b"], tree.Root.Directories.Select(child => child.Name));
        Assert.Equal("B", Assert.Single(tree.Root.Files).Name);
        // The two equal subtrees are one child each, and the equal files one blob.
        Assert.Equal(2, tree.Children.Count);
        Assert.Equal(3, blobs.Count);
        Assert.Equal(At("app"), blobs[Digest.Of("binary"u8)].Path);
    }

    [Theory]
    [InlineData("tree/link", "../other/file", true)]
    [InlineData("tree/link", "../../out", false)]
    [InlineData("tree/link", "./x/../../gone/./y", true)]
    [InlineData("tree/link", "up/in", true)] // up -> .. is the root, and in is below it
    [InlineData("tree/link", "up/../out", false)] // inside by its letters alone
    [InlineData("tree/link", "deep/../../../out", true)] // deep -> a/b/c/d, so this is a/out
    [InlineData("tree/link", "loop/x", false)]
    [InlineData("tree/link", "machine/x", false)]
    [InlineData("tree/link", "..//a/", true)]
    [InlineData("tree/link", "../plain/x", true)] // below a file there is nothing, which leads nowhere else
    public async Task ALinkMayLeadAnywhereInTheDirectoryAndNowhereElse(string path, string target, bool taken)
    {
        Directory.CreateDirectory(At("tree"));
        Directory.CreateDirectory(At("a/b/c/d"));
        Directory.CreateSymbolicLink(At("tree/up"), "..");
        Directory.CreateSymbolicLink(At("tree/deep"), "../a/b/c/d");
        Directory.CreateSymbolicLink(At("tree/loop"), "loop");
        Directory.CreateSymbolicLink(At("tree/machine"), "/etc");
        await File.WriteAllTextAsync(At("plain"), "", Cancel);
        File.CreateSymbolicLink(At(path), target);
        if (taken)
        {
            Assert.Equal(target, Assert.Single((await CollectAsync(path)).Result.OutputSymlinks).Target);
        }
        else
        {
            await RefusedAsync(() => CollectAsync(path), GrpcStatusCode.FailedPrecondition, "leads out of the action's directory");
        }
    }

    [Fact]
    public async Task NoOutputLeadsToAFileOfTheMachine()
    {
        var secret = Path.Combine(Path.GetTempPath(), $"tazel-secret-{Guid.NewGuid():N}");
        Directory.CreateDirectory(secret);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(secret, "key"), "secret", Cancel);
            File.CreateSymbolicLink(At("absolute"), Path.Combine(secret, "key"));
            Directory.CreateSymbolicLink(At("above"), Path.GetRelativePath(_root, secret));
            Directory.CreateDirectory(At("tree"));
            File.CreateSymbolicLink(At("tree/inside"), Path.Combine(secret, "key"));

            await RefusedAsync(() => CollectAsync("absolute"), GrpcStatusCode.FailedPrecondition, "only relative links");
            await RefusedAsync(() => CollectAsync("above/key"), GrpcStatusCode.FailedPrecondition, "in the place of a directory");
            await RefusedAsync(() => CollectAsync("tree"), GrpcStatusCode.FailedPrecondition, "tree/inside is a link");
            // Whoever gets the link itself would have a file of their own machine behind it.
            await RefusedAsync(() => CollectAsync("above"), GrpcStatusCode.FailedPrecondition, "leads out of the action's directory");
        }
        finally
        {
            Directory.Delete(secret, recursive: true);
        }
    }

    [Fact]
    public async Task AnOutputTheWorkerMayNotReadIsSaid()
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "root may read anything");
        await File.WriteAllTextAsync(At("secret"), "x", Cancel);
        File.SetUnixFileMode(At("secret"), UnixFileMode.None);
        await RefusedAsync(() => CollectAsync("secret"), GrpcStatusCode.FailedPrecondition, "the output secret cannot be read");
    }

    [Fact]
    public async Task AnOutputWhoseNameIsTooLongIsNotTakenForMissing()
    {
        // Longer than any name of a file may be.
        var error = await Assert.ThrowsAsync<PathTooLongException>(() => CollectAsync(new string('a', 300)));
        Assert.Contains("is too long a path", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task APipeInThePlaceOfAnOutputDoesNotHoldTheWorker()
    {
        Assert.SkipWhen(Driver.Host.Which("mkfifo") is null, "no mkfifo");
        using var made = Process.Start("mkfifo", At("pipe"))!;
        await made.WaitForExitAsync(Cancel);
        await RefusedAsync(() => CollectAsync("pipe"), GrpcStatusCode.FailedPrecondition, "neither a file nor");
    }

    [Fact]
    public async Task OutputsHaveLimits()
    {
        await File.WriteAllBytesAsync(At("big"), new byte[(1 << 20) + 1], Cancel);
        await RefusedAsync(() => CollectAsync("big"), GrpcStatusCode.FailedPrecondition, "bytes");
        Directory.CreateDirectory(At("many"));
        for (var i = 0; i < 1001; i++)
        {
            await File.WriteAllBytesAsync(At($"many/{i}"), [], Cancel);
        }

        await RefusedAsync(() => CollectAsync("many"), GrpcStatusCode.FailedPrecondition, "more than 1000 files");
        Directory.CreateDirectory(At(string.Join('/', Enumerable.Repeat("d", 200))));
        await RefusedAsync(() => CollectAsync("d"), GrpcStatusCode.FailedPrecondition, "directories deep");
    }
}

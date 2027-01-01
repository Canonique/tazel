// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.MicroVM;
using Canonique.Tazel.Reapi;
using Canonique.Tazel.Worker;
using Google.Protobuf;
using Xunit;
using Re = Build.Bazel.Remote.Execution.V2;

namespace Canonique.Tazel.Tests;

/// <summary>What the Ferme is told when an action cannot be done for a reason that is not the command's.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class WorkerExecutorTests : IDisposable
{
    private readonly string _root;
    private readonly Source _source = new();

    public WorkerExecutorTests()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "a worker runs on Linux");
        _root = Directory.CreateTempSubdirectory("tazel-worker-executor-").FullName;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private sealed class Source : IInputSource
    {
        private readonly Dictionary<Digest, byte[]> _blobs = [];

        public Digest Add(IMessage message)
        {
            var bytes = message.ToByteArray();
            var digest = Digest.Of(bytes);
            _blobs[digest] = bytes;
            return digest;
        }

        public Task<byte[]> ReadAsync(Digest digest, CancellationToken cancel) =>
            _blobs.TryGetValue(digest, out var bytes) ? Task.FromResult(bytes) : throw new MissingInputException(digest);

        public Task CopyToAsync(Digest digest, string path, CancellationToken cancel) => File.WriteAllBytesAsync(path, _blobs[digest], cancel);
    }

    private sealed class Runner(Func<Task<int>> run) : IActionRunner
    {
        public Task<int> RunAsync(ActionCommand command, Stream output, Stream errors, CancellationToken cancel) => run();
    }

    private Digest Action(bool command = true, bool root = true, string? output = null)
    {
        var action = new Re.Action();
        if (command)
        {
            var message = new Re.Command { Arguments = { "true" } };
            if (output is not null)
            {
                message.OutputPaths.Add(output);
            }

            action.CommandDigest = _source.Add(message).ToMessage();
        }

        if (root)
        {
            action.InputRootDigest = _source.Add(new Re.Directory()).ToMessage();
        }

        return _source.Add(action);
    }

    private async Task<ActionOutcome> ExecuteAsync(Digest action, Func<Task<int>>? run = null, StoreBlobs? store = null, CancellationToken? cancel = null)
    {
        var scratch = Directory.CreateDirectory(Path.Combine(_root, "scratch")).FullName;
        var executor = new ActionExecutor(_source, store ?? ((_, _) => Task.CompletedTask), new Runner(run ?? (() => Task.FromResult(0))), scratch,
            new ActionLimits(1000, 1 << 20, 1 << 20), new DiskSpace(0, () => long.MaxValue), TimeProvider.System);
        try
        {
            return await executor.ExecuteAsync(action, TimeSpan.FromSeconds(20), cancel ?? Cancel);
        }
        finally
        {
            // Whatever happened, the directory of the action is gone.
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
    }

    private static void Failed(ActionOutcome outcome, GrpcStatusCode code, string message)
    {
        Assert.Null(outcome.Result);
        Assert.Equal((code, message), (outcome.Status.Code, outcome.Status.Message));
    }

    [Fact]
    public async Task AStoreThatDoesNotTakeTheOutputsIsUnavailable()
    {
        var outcome = await ExecuteAsync(Action(), store: (_, _) => throw new GrpcException(GrpcStatusCode.PermissionDenied, "the store says no"));
        // Not the action's fault, so another worker may try it.
        Failed(outcome, GrpcStatusCode.Unavailable, "the store says no");
    }

    private static Exception FailureOf(string kind) => kind switch
    {
        "disk" => new IOException("the disk broke"),
        "machine" => new MicroVMException("the MicroVM did not boot"),
        _ => new UnauthorizedAccessException("the device is closed"),
    };

    [Theory]
    [InlineData("disk")]
    [InlineData("machine")]
    [InlineData("access")]
    public async Task ARunnerThatFailsIsAFaultOfTheWorker(string kind)
    {
        var failure = FailureOf(kind);
        Failed(await ExecuteAsync(Action(), run: () => throw failure), GrpcStatusCode.Internal, failure.Message);
    }

    [Theory]
    [InlineData("disk")]
    [InlineData("machine")]
    public async Task WhatFailsWhileTheActionIsStoppedIsOnlyTheStop(string kind)
    {
        // A MicroVM that is torn down fails in ways that say nothing about the action.
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ExecuteAsync(Action(), run: () =>
        {
            stop.Cancel();
            throw FailureOf(kind);
        }, cancel: stop.Token));
    }

    [Theory]
    [InlineData("")]
    [InlineData("/out")]
    public async Task ANameThatFitsOnNoWorkerIsAFaultOfTheAction(string below)
    {
        var outcome = await ExecuteAsync(Action(output: new string('a', 300) + below));
        Assert.Null(outcome.Result);
        Assert.Equal(GrpcStatusCode.InvalidArgument, outcome.Status.Code);
    }

    [Fact]
    public async Task ABlobThatTheFermeLacksIsNamed()
    {
        var gone = Digest.Of("gone"u8);
        var outcome = await ExecuteAsync(gone);
        Failed(outcome, GrpcStatusCode.FailedPrecondition, $"the Ferme does not have {gone}, which the action needs");
        Assert.Equal(gone, outcome.Missing);
        Assert.Null((await ExecuteAsync(Action(command: false))).Missing);
    }

    [Fact]
    public async Task AnActionThatLacksADigestIsRefused()
    {
        Failed(await ExecuteAsync(Action(command: false)), GrpcStatusCode.InvalidArgument, "the action has no digest for its command");
        Failed(await ExecuteAsync(Action(root: false)), GrpcStatusCode.InvalidArgument, "the action has no digest for its input root");
    }
}

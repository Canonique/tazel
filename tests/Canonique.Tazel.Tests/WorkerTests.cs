// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.FermeDeCompilation;
using Canonique.Tazel.FermeDeCompilation.Scheduling;
using Canonique.Tazel.FermeDeCompilation.Server;
using Canonique.Tazel.Reapi;
using Canonique.Tazel.Worker;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Xunit;
using Re = Build.Bazel.Remote.Execution.V2;

namespace Canonique.Tazel.Tests;

/// <summary>A worker and a Ferme in one process. The commands run on this machine, since the MicroVM has tests of its own.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class WorkerTests : IAsyncLifetime
{
    private static readonly ActionLimits Limits = new(1000, 1 << 22, 1 << 22);

    private readonly string _root = Directory.CreateTempSubdirectory("tazel-worker-").FullName;
    private readonly List<IDisposable> _open = [];
    private readonly ConcurrentQueue<string> _said = new();
    private readonly Runner _runner = new();
    private WebApplication? _app;
    private FermeStore? _store;

    public ValueTask InitializeAsync()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "a worker runs on Linux");
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        _open.ForEach(one => one.Dispose());
        await StopFermeAsync();
        Assert.True(DirectoryRemoval.Remove(_root));
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>Runs commands on this machine.</summary>
    internal sealed class Runner : IActionRunner
    {
        public int Started;
        public int Running;

        public async Task<int> RunAsync(ActionCommand command, Stream output, Stream errors, CancellationToken cancel)
        {
            foreach (var kept in command.Kept)
            {
                // The MicroVM mounts it there.
                var at = Path.Combine(command.Directory, kept.At);
                Directory.Delete(at);
                Directory.CreateSymbolicLink(at, kept.Tree.Path);
            }

            var working = Path.Combine(command.Directory, command.Working);
            // .NET takes a relative path from the directory of this process.
            var program = command.Arguments[0].Contains('/', StringComparison.Ordinal) ? Path.Combine(working, command.Arguments[0]) : command.Arguments[0];
            var start = new ProcessStartInfo(program, command.Arguments.Skip(1))
            {
                WorkingDirectory = working,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.Environment.Clear();
            foreach (var (name, value) in command.Environment)
            {
                start.Environment[name] = value;
            }

            using var process = Process.Start(start)!;
            Interlocked.Increment(ref Started);
            Interlocked.Increment(ref Running);
            try
            {
                await Task.WhenAll(process.StandardOutput.BaseStream.CopyToAsync(output, cancel), process.StandardError.BaseStream.CopyToAsync(errors, cancel));
                await process.WaitForExitAsync(cancel);
                return process.ExitCode;
            }
            finally
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
                Interlocked.Decrement(ref Running);
            }
        }
    }

    private async Task StartFermeAsync()
    {
        var settings = new FermeSettings
        {
            Directory = Path.Combine(_root, "ferme"),
            Limits = new StoreLimits(1 << 26, 1 << 24, 0),
            Execution = new SchedulerSettings { LeaseTime = TimeSpan.FromSeconds(3), AbandonAfter = TimeSpan.FromSeconds(1) },
        };
        _store = FermeStore.Open(settings.Directory, settings.Limits);
        _app = FermeServer.Create(settings, _store, web => web.UseTestServer());
        await _app.StartAsync(Cancel);
    }

    private async Task StopFermeAsync()
    {
        if (_app is not null)
        {
            await _app.StopAsync(CancellationToken.None);
            await _app.DisposeAsync();
            _app = null;
        }

        _store?.Dispose();
        _store = null;
    }

    private GrpcChannel Open(Scopes scopes, string? token = null)
    {
        token ??= new TokenFile(Path.Combine(_root, "ferme", "tokens")).Create($"{Guid.NewGuid():N}", scopes, DateTimeOffset.UnixEpoch);
        var channel = GrpcChannel.For(new Uri("grpcs://ferme.example.com"), token, handler: _app!.GetTestServer().CreateHandler());
        _open.Add(channel);
        return channel;
    }

    private ReapiClient Client(Scopes scopes = Scopes.Execute) => new(Open(scopes), "");

    private static readonly DiskSpace Roomy = new(0, () => long.MaxValue);

    private ActionExecutor Executor(ReapiClient client, long cacheBytes = 1 << 24, DiskSpace? disk = null)
    {
        var cache = new InputCache(Path.Combine(_root, "cache"), cacheBytes, Roomy, client.ReadAsync);
        _open.Add(cache);
        return new ActionExecutor(cache, client.UploadAsync, _runner, Directory.CreateDirectory(Path.Combine(_root, "scratch")).FullName, Limits, disk ?? Roomy, TimeProvider.System);
    }

    private WorkerSession Session(int slots = 2)
    {
        var channel = Open(Scopes.Worker);
        var executor = Executor(new ReapiClient(channel, ""));
        return new WorkerSession(channel, new WorkerOffer("w1", slots, [new("OSFamily", "linux")]), executor.ExecuteAsync, _said.Enqueue, TimeProvider.System);
    }

    private static async Task<Digest> StoreAsync(ReapiClient client, string script, TimeSpan? timeout = null, Action<Re.Command>? change = null, Re.Directory? root = null,
        params string[] outputs)
    {
        var command = new Re.Command { Arguments = { "/bin/sh", "-c", script }, OutputPaths = { outputs } };
        change?.Invoke(command);
        var input = Blob.Of(Encoding.UTF8.GetBytes("hello\n"));
        root ??= new Re.Directory { Files = { new Re.FileNode { Name = "in.txt", Digest = input.Digest.ToMessage() } } };
        var action = new Re.Action
        {
            CommandDigest = Digest.Of(command.ToByteArray()).ToMessage(),
            InputRootDigest = Digest.Of(root.ToByteArray()).ToMessage(),
            Timeout = timeout?.ToDuration(),
        };
        await client.UploadAsync([input, Blob.Of(command.ToByteArray()), Blob.Of(root.ToByteArray()), Blob.Of(action.ToByteArray())], Cancel);
        return Digest.Of(action.ToByteArray());
    }

    private static async Task UntilAsync(Func<bool> true_, string what)
    {
        for (var i = 0; i < 400 && !true_(); i++)
        {
            await Task.Delay(50, Cancel);
        }

        Assert.True(true_(), what);
    }

    [Fact]
    public async Task AnActionGoesFromTheClientThroughTheWorkerAndBack()
    {
        await StartFermeAsync();
        using var client = Client(Scopes.Execute | Scopes.CacheRead);
        using var drain = new CancellationTokenSource();
        var worker = Session().RunAsync(drain.Token, Cancel);

        var action = await StoreAsync(client, "cat in.txt > out/a.txt; echo said; echo wrong >&2; echo \"$NAME\"; mkdir -p tree/x; echo t > tree/x/f",
            change: command => command.EnvironmentVariables.Add(new Re.Command.Types.EnvironmentVariable { Name = "NAME", Value = "value" }), outputs: ["out/a.txt", "tree", "none"]);
        var response = await client.ExecuteAsync(action, skipCacheLookup: false, Cancel);

        Assert.Equal(0, response.Result!.ExitCode);
        Assert.Equal("said\nvalue\n", Encoding.UTF8.GetString(response.Result.StdoutRaw!));
        Assert.Equal("wrong\n", Encoding.UTF8.GetString(response.Result.StderrRaw!));
        var file = Assert.Single(response.Result.Files);
        Assert.Equal("out/a.txt", file.Path);
        Assert.Equal("hello\n", Encoding.UTF8.GetString((await client.ReadAsync(file.Digest, Cancel))!));

        // The Ferme keeps the result, so nothing runs for the second one.
        Assert.True((await client.ExecuteAsync(action, skipCacheLookup: false, Cancel)).CachedResult);
        Assert.Equal(1, _runner.Started);
        var kept = Re.ActionResult.Parser.ParseFrom((await client.GetActionResultAsync(action, Cancel))!);
        Assert.Equal("w1", kept.ExecutionMetadata.Worker);
        Assert.True(kept.ExecutionMetadata.WorkerStartTimestamp <= kept.ExecutionMetadata.WorkerCompletedTimestamp);
        Assert.Equal("tree", Assert.Single(kept.OutputDirectories).Path);

        await drain.CancelAsync();
        await worker.WaitAsync(TimeSpan.FromSeconds(20), Cancel);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_root, "scratch")));
        Assert.Contains("connected to the Ferme ferme.example.com as w1, with 2 slots", _said);
    }

    [Fact]
    public async Task AFailedCommandIsAResult()
    {
        await StartFermeAsync();
        using var client = Client();
        using var stop = new CancellationTokenSource();
        var worker = Session().RunAsync(CancellationToken.None, stop.Token);
        var response = await client.ExecuteAsync(await StoreAsync(client, "echo no; exit 3"), skipCacheLookup: false, Cancel);
        Assert.Equal(3, response.Result!.ExitCode);
        Assert.Equal("no\n", Encoding.UTF8.GetString(response.Result.StdoutRaw!));
        await stop.CancelAsync();
        await worker.WaitAsync(TimeSpan.FromSeconds(20), Cancel);
    }

    [Fact]
    public async Task ACommandThatTakesTooLongIsStoppedAndSaysWhatItPrinted()
    {
        await StartFermeAsync();
        using var client = Client();
        var executor = Executor(client);
        var action = await StoreAsync(client, "echo early; echo x > a; sleep 60", outputs: ["a"]);
        var outcome = await executor.ExecuteAsync(action, TimeSpan.FromSeconds(1), Cancel);
        Assert.Equal(GrpcStatusCode.DeadlineExceeded, outcome.Status.Code);
        Assert.Contains("longer than 1 s", outcome.Status.Message, StringComparison.Ordinal);
        Assert.Equal("early\n", outcome.Result!.StdoutRaw.ToStringUtf8());
        Assert.Empty(outcome.Result.OutputFiles);
        Assert.Equal(0, _runner.Running);
    }

    [Fact]
    public async Task AFullDiskEndsTheActionAndSaysSo()
    {
        await StartFermeAsync();
        using var client = Client();
        var executor = Executor(client, disk: new DiskSpace(100, () => _runner.Running > 0 ? 99 : 1000));
        var outcome = await executor.ExecuteAsync(await StoreAsync(client, "sleep 60"), TimeSpan.FromSeconds(50), Cancel);
        Assert.Null(outcome.Result);
        Assert.Equal(GrpcStatusCode.ResourceExhausted, outcome.Status.Code);
        Assert.Contains("less than 100 bytes left", outcome.Status.Message, StringComparison.Ordinal);
        Assert.Equal((1, 0), (_runner.Started, _runner.Running));

        // One somebody stopped is that, whatever the disk says.
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await Executor(client).ExecuteAsync(await StoreAsync(client, "sleep 61"), TimeSpan.FromSeconds(50), stop.Token));
    }

    [Fact]
    public async Task WhatTheActionLacksIsSaid()
    {
        await StartFermeAsync();
        using var client = Client();
        var executor = Executor(client);

        async Task FailsAsync(Digest action, GrpcStatusCode code, string said)
        {
            var outcome = await executor.ExecuteAsync(action, TimeSpan.FromSeconds(20), Cancel);
            Assert.Null(outcome.Result);
            Assert.Contains(said, outcome.Status.Message, StringComparison.Ordinal);
            Assert.Equal(code, outcome.Status.Code);
        }

        await FailsAsync(Digest.Of([1, 2, 3]), GrpcStatusCode.FailedPrecondition, "the Ferme does not have");
        await FailsAsync(await StoreAsync(client, "true", change: command => command.Arguments.Clear()), GrpcStatusCode.InvalidArgument, "names no program");
        await FailsAsync(await StoreAsync(client, "true", change: command => command.WorkingDirectory = "gone"), GrpcStatusCode.InvalidArgument, "working directory 'gone'");
        await FailsAsync(await StoreAsync(client, "true", root: new Re.Directory { Files = { new Re.FileNode { Name = "f", Digest = Digest.Of([9]).ToMessage() } } }),
            GrpcStatusCode.FailedPrecondition, "the Ferme does not have");
        await FailsAsync(await StoreAsync(client, "mkfifo p", outputs: ["p"]), GrpcStatusCode.FailedPrecondition, "neither a file nor a directory");
        Assert.Equal(1, _runner.Started);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_root, "scratch")));
    }

    [Fact]
    public async Task MuchOutputBecomesABlobAndTooMuchEndsTheAction()
    {
        await StartFermeAsync();
        using var client = Client(Scopes.Execute | Scopes.CacheRead);
        var executor = Executor(client);
        var outcome = await executor.ExecuteAsync(await StoreAsync(client, "head -c 20000 /dev/zero"), TimeSpan.FromSeconds(20), Cancel);
        Assert.Empty(outcome.Result!.StdoutRaw);
        Assert.Equal(20000, (await client.ReadAsync(Digest.From(outcome.Result.StdoutDigest), Cancel))!.Length);

        var file = new LimitedFile(Path.Combine(_root, "printed"), 10);
        await using (file)
        {
            await file.WriteAsync(new byte[10], Cancel);
            var error = Assert.Throws<ActionException>(() => file.Write([1]));
            Assert.Equal(GrpcStatusCode.FailedPrecondition, error.Code);
            Assert.Equal(10, file.Length);
        }
    }

    [Fact]
    public async Task AnActionNobodyWaitsForIsStopped()
    {
        await StartFermeAsync();
        using var client = Client();
        using var stop = new CancellationTokenSource();
        var worker = Session().RunAsync(CancellationToken.None, stop.Token);
        using var gone = new CancellationTokenSource();
        var asked = client.ExecuteAsync(await StoreAsync(client, "sleep 60"), skipCacheLookup: false, gone.Token);
        await UntilAsync(() => _runner.Running == 1, "the action runs");
        await gone.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asked);
        await UntilAsync(() => _runner.Running == 0, "the action was stopped");
        await stop.CancelAsync();
        await worker.WaitAsync(TimeSpan.FromSeconds(20), Cancel);
    }

    [Fact]
    public async Task ALongActionKeepsItsLease()
    {
        await StartFermeAsync();
        using var client = Client();
        using var stop = new CancellationTokenSource();
        var worker = Session().RunAsync(CancellationToken.None, stop.Token);
        // More than twice as long as a lease lasts without being renewed.
        var response = await client.ExecuteAsync(await StoreAsync(client, "sleep 7; echo done"), skipCacheLookup: false, Cancel);
        Assert.Equal("done\n", Encoding.UTF8.GetString(response.Result!.StdoutRaw!));
        Assert.Equal(1, _runner.Started);
        await stop.CancelAsync();
        await worker.WaitAsync(TimeSpan.FromSeconds(20), Cancel);
    }

    [Fact]
    public async Task DrainingFinishesWhatRunsAndTakesNothingNew()
    {
        await StartFermeAsync();
        using var client = Client();
        using var drain = new CancellationTokenSource();
        var worker = Session(slots: 1).RunAsync(drain.Token, Cancel);
        var asked = client.ExecuteAsync(await StoreAsync(client, "sleep 2; echo first"), skipCacheLookup: false, Cancel);
        await UntilAsync(() => _runner.Running == 1, "the action runs");
        await drain.CancelAsync();
        Assert.Equal("first\n", Encoding.UTF8.GetString((await asked).Result!.StdoutRaw!));
        await worker.WaitAsync(TimeSpan.FromSeconds(20), Cancel);
        Assert.Equal(1, _runner.Started);
    }

    [Fact]
    public async Task ARefusedWorkerDoesNotTryAgain()
    {
        await StartFermeAsync();
        var channel = Open(Scopes.CacheRead);
        var session = new WorkerSession(channel, new WorkerOffer("w1", 1, []), (_, _, _) => throw new InvalidOperationException(), _said.Enqueue, TimeProvider.System);
        var error = await Assert.ThrowsAsync<GrpcException>(() => session.RunAsync(CancellationToken.None, Cancel).WaitAsync(TimeSpan.FromSeconds(20), Cancel));
        Assert.Equal(GrpcStatusCode.PermissionDenied, error.Code);
    }

    [Fact]
    public async Task AWorkerStopsItsActionsAndComesBackWhenTheFermeWasAway()
    {
        await StartFermeAsync();
        using var client = Client();
        var token = new TokenFile(Path.Combine(_root, "ferme", "tokens")).Create("worker", Scopes.Worker, DateTimeOffset.UnixEpoch);
        // One channel for both Fermes, as with one address.
        using var channel = GrpcChannel.For(new Uri("grpcs://ferme.example.com"), token, handler: new ToTheCurrent(() => _app!.GetTestServer().CreateHandler()));
        var executor = Executor(new ReapiClient(channel, ""));
        using var stop = new CancellationTokenSource();
        var worker = new WorkerSession(channel, new WorkerOffer("w1", 1, []), executor.ExecuteAsync, _said.Enqueue, TimeProvider.System).RunAsync(CancellationToken.None, stop.Token);
        var asked = client.ExecuteAsync(await StoreAsync(client, "sleep 60"), skipCacheLookup: false, Cancel);
        await UntilAsync(() => _runner.Running == 1, "the action runs");

        await StopFermeAsync();
        await Assert.ThrowsAnyAsync<Exception>(() => asked);
        await UntilAsync(() => _runner.Running == 0, "the action was stopped");
        await StartFermeAsync();
        await UntilAsync(() => _said.Count(said => said.StartsWith("connected", StringComparison.Ordinal)) == 2, "the worker came back");
        using var second = Client();
        Assert.Equal("back\n", Encoding.UTF8.GetString((await second.ExecuteAsync(await StoreAsync(second, "echo back"), skipCacheLookup: false, Cancel)).Result!.StdoutRaw!));
        await stop.CancelAsync();
        await worker.WaitAsync(TimeSpan.FromSeconds(20), Cancel);
    }

    private sealed class ToTheCurrent(Func<System.Net.Http.HttpMessageHandler> current) : System.Net.Http.HttpMessageHandler
    {
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken) =>
            new System.Net.Http.HttpMessageInvoker(current()).SendAsync(request, cancellationToken);
    }
}

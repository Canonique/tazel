// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Canonique.Tazel.FermeDeCompilation;
using Canonique.Tazel.FermeDeCompilation.Scheduling;
using Canonique.Tazel.FermeDeCompilation.Server;
using Canonique.Tazel.MicroVM;
using Canonique.Tazel.Output;
using Canonique.Tazel.Reapi;
using Canonique.Tazel.Worker;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Xunit;
using Re = Build.Bazel.Remote.Execution.V2;

namespace Canonique.Tazel.Tests;

/// <summary><c>tazel ferme worker</c> as a whole, against a Ferme at a socket; where MicroVMs boot, as for <see cref="MicroVMBootTests"/>.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class FermeWorkerCommandTests : IAsyncLifetime
{
    // Short: the path of a Unix socket has at most about a hundred bytes.
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tw-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly StringWriter _said = new();
    private WebApplication? _app;
    private FermeStore? _store;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private string Work => Path.Combine(_root, "worker");

    public async ValueTask InitializeAsync()
    {
        var why = !OperatingSystem.IsLinux() || !File.Exists("/dev/kvm") ? "no KVM here"
            : Environment.GetEnvironmentVariable("TAZEL_MICROVM_IMAGE") is { Length: > 0 } ? null
            : "TAZEL_MICROVM_IMAGE is not set";
        if (why is not null)
        {
            Assert.False(Environment.GetEnvironmentVariable("TAZEL_REQUIRE_MICROVM") == "1", why);
            Assert.Skip(why);
        }

        var settings = new FermeSettings { Directory = Path.Combine(_root, "ferme"), Limits = new StoreLimits(1 << 24, 1 << 22, 0), Execution = new SchedulerSettings() };
        _store = FermeStore.Open(settings.Directory, settings.Limits);
        _app = FermeServer.Create(settings, _store, web =>
            web.ConfigureKestrel(kestrel => FermeServer.Listen(kestrel, new Uri($"grpc+unix://{_root}/s"), null)));
        await _app.StartAsync(Cancel);
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }

        _store?.Dispose();
        await _said.DisposeAsync();
        DirectoryRemoval.Remove(_root);
    }

    private string Token(Scopes scopes) =>
        new TokenFile(Path.Combine(_root, "ferme", "tokens")).Create($"{Guid.NewGuid():N}", scopes, DateTimeOffset.UnixEpoch);

    private Task<int> RunAsync(Scopes scopes, CancellationToken stop)
    {
        var file = Path.Combine(_root, $"token-{Guid.NewGuid():N}");
        File.WriteAllText(file, Token(scopes));
        File.SetUnixFileMode(file, UnixFileMode.UserRead);
        var values = new Dictionary<string, string>
        {
            ["server"] = $"grpc+unix://{_root}/s",
            ["token-file"] = file,
            ["directory"] = Work,
            ["slots"] = "1",
            ["microvm-memory"] = "512",
            ["min-free"] = "0",
        };
        var reporter = new Reporter(MessageFormat.ScriptFriendlyStdio, TextWriter.Synchronized(_said), When.Never, false, When.Never);
        return new FermeWorkerCommand(reporter, new Version(0, 0, 0)).RunAsync(values, stop);
    }

    [Fact]
    public async Task ItRunsAnActionAndStopsWhenAsked()
    {
        // What a worker that broke off left.
        var left = Path.Combine(Work, "Actions", "old");
        Directory.CreateDirectory(left);
        using var stop = new CancellationTokenSource();
        var worker = RunAsync(Scopes.Worker, stop.Token);

        using var channel = GrpcChannel.For(new Uri($"grpc+unix://{_root}/s"), Token(Scopes.Execute));
        using var client = new ReapiClient(channel, "");
        var command = new Re.Command { Arguments = { "/bin/sh", "-c", "pwd; uname -n > out" }, OutputPaths = { "out" } };
        var root = new Re.Directory();
        var action = new Re.Action { CommandDigest = Digest.Of(command.ToByteArray()).ToMessage(), InputRootDigest = Digest.Of(root.ToByteArray()).ToMessage() };
        await client.UploadAsync([Blob.Of(command.ToByteArray()), Blob.Of(root.ToByteArray()), Blob.Of(action.ToByteArray())], Cancel);
        ExecuteResponse? response = null;
        for (var i = 0; response is null; i++)
        {
            try
            {
                response = await client.ExecuteAsync(Digest.Of(action.ToByteArray()), skipCacheLookup: false, Cancel);
            }
            catch (GrpcException error) when (error.Code == GrpcStatusCode.FailedPrecondition && i < 100)
            {
                // The worker is not there yet.
                await Task.Delay(100, Cancel);
            }
        }

        Assert.Equal((0, "/tazel-action\n"), (response.Result!.ExitCode, Encoding.UTF8.GetString(response.Result.StdoutRaw!)));
        Assert.Single(response.Result.Files);
        Assert.False(Directory.Exists(left));

        // One directory is for one worker.
        Assert.Contains("another worker uses", (await Assert.ThrowsAsync<CommandLineException>(() => RunAsync(Scopes.Worker, Cancel))).Message, StringComparison.Ordinal);

        await stop.CancelAsync();
        Assert.Equal(0, await worker.WaitAsync(TimeSpan.FromSeconds(30), Cancel));
        Assert.Contains("connected to the Ferme", _said.ToString(), StringComparison.Ordinal);
        Assert.Contains("finishing the actions that run", _said.ToString(), StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(Work, "Actions")));
    }

    [Fact]
    public async Task ATokenWithoutTheScopeEndsItWithTheReason()
    {
        Assert.Equal(1, await RunAsync(Scopes.CacheRead, Cancel).WaitAsync(TimeSpan.FromSeconds(30), Cancel));
        Assert.Contains("does not take this worker", _said.ToString(), StringComparison.Ordinal);
        Assert.Contains("needs the scope worker", _said.ToString(), StringComparison.Ordinal);
    }
}

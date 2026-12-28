// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Daemon;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>
/// What <c>tazel dotnet daemon</c> does about a daemon it did not start: one of another build, one that no longer
/// answers, and a record left behind. A socket in the test stands in for the daemon and a script for the program.
/// </summary>
[Collection("environment")]
public sealed class DaemonClientTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tzd-").FullName;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static void SkipWithoutShell() => Assert.SkipWhen(OperatingSystem.IsWindows(), "needs a POSIX shell");

    private DaemonConfig Config(string program)
    {
        var path = Path.Combine(_root, "program");
        File.WriteAllText(path, $"#!/bin/sh\n{program}\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return new DaemonConfig(_root, Path.Combine(_root, "d.sock"), Path.Combine(_root, "d.json"), path, "this-build",
            DaemonMode.Auto, 1, DaemonConfig.DefaultMaxHeapBytes);
    }

    private static Process Sleeper() => Process.Start(new ProcessStartInfo("sleep", "60") { UseShellExecute = false })!;

    [Fact]
    public async Task ADaemonOfAnotherBuildIsShutDownBeforeOneIsStarted()
    {
        SkipWithoutShell();
        using var old = Sleeper();
        var config = Config("exit 7");
        using var daemon = new StandIn(config, "another-build", old);

        var result = await DaemonClient.StartAsync(config, Cancel);

        Assert.Equal(["status", "status", "shutdown"], daemon.Requests);
        Assert.True(old.HasExited);
        // The new one is the script, which ends at once, and that is said rather than waited for.
        Assert.False(result.Ok);
        Assert.Equal("daemon exited immediately with status 7", result.Message);
    }

    [Fact]
    public async Task ADaemonThatDoesNotEndIsNotReplaced()
    {
        SkipWithoutShell();
        using var old = Sleeper();
        var config = Config($"echo x >> '{_root}/runs'");
        await File.WriteAllTextAsync(config.MetadataPath, $$"""{"pid":{{old.Id}}}""", Cancel);
        using var daemon = new StandIn(config, "another-build", old, ends: false);
        var patience = DaemonClient.TerminateTimeout;
        DaemonClient.TerminateTimeout = TimeSpan.FromMilliseconds(200);
        try
        {
            var result = await DaemonClient.StartAsync(config, Cancel);
            Assert.False(result.Ok);
            Assert.Contains("did not exit", result.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(_root, "runs")));
            // What the message advises finds it.
            Assert.Equal($"daemon killed (pid {old.Id})", (await DaemonClient.KillAsync(config, Cancel)).Message);
            Assert.True(old.HasExited);
        }
        finally
        {
            DaemonClient.TerminateTimeout = patience;
        }
    }

    [Fact]
    public async Task ACancelledStartLeavesNoDaemonBehind()
    {
        SkipWithoutShell();
        var config = Config($"echo $$ > '{_root}/pid'; exec sleep 60");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        var starting = DaemonClient.StartAsync(config, stop.Token);
        var pid = "";
        while (pid.Length == 0)
        {
            await Task.Delay(10, Cancel);
            pid = File.Exists(Path.Combine(_root, "pid")) ? (await File.ReadAllTextAsync(Path.Combine(_root, "pid"), Cancel)).Trim() : "";
        }

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => starting);
        for (var i = 0; i < 200 && IsThere(pid); i++)
        {
            await Task.Delay(10, Cancel);
        }

        Assert.False(IsThere(pid));
    }

    private static bool IsThere(string pid)
    {
        try
        {
            using var process = Process.GetProcessById(int.Parse(pid, System.Globalization.CultureInfo.InvariantCulture));
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    [Fact]
    public async Task ADaemonOfThisBuildIsLeftRunning()
    {
        SkipWithoutShell();
        using var running = Sleeper();
        var config = Config("exit 7");
        using var daemon = new StandIn(config, "this-build", running);

        var result = await DaemonClient.StartAsync(config, Cancel);

        Assert.True(result.Ok);
        Assert.Equal($"daemon already running (pid {running.Id})", result.Message);
        Assert.Equal(["status"], daemon.Requests);
        running.Kill();
    }

    [Fact]
    public async Task KillEndsTheProcessOfTheRecordWhenNothingAnswers()
    {
        SkipWithoutShell();
        using var stuck = Sleeper();
        var config = Config("exit 0");
        await File.WriteAllTextAsync(config.MetadataPath, JsonSerializer.Serialize(
            new DaemonMetadata(stuck.Id, "this-build", "0.0.0", config.SocketPath, DateTimeOffset.UtcNow, 0),
            JsonSerializerOptions.Web), Cancel);
        await File.WriteAllTextAsync(config.SocketPath, "not a socket", Cancel);

        Assert.Null(await DaemonClient.TryStatusAsync(config, Cancel));
        var result = await DaemonClient.KillAsync(config, Cancel);

        Assert.Equal($"daemon killed (pid {stuck.Id})", result.Message);
        await stuck.WaitForExitAsync(Cancel);
        Assert.False(File.Exists(config.MetadataPath));
        Assert.False(File.Exists(config.SocketPath));
    }

    [Theory]
    [InlineData("""{"pid":2147483000}""", "daemon killed (pid 2147483000)")]
    [InlineData("not a record", "daemon is not running")]
    public async Task ARecordOfADaemonThatIsGoneIsCleanedUp(string record, string said)
    {
        var config = Config("exit 0");
        await File.WriteAllTextAsync(config.MetadataPath, record, Cancel);

        var result = await DaemonClient.KillAsync(config, Cancel);

        Assert.True(result.Ok);
        Assert.Equal(said, result.Message);
        Assert.False(File.Exists(config.MetadataPath));
    }

    [Fact]
    public async Task StartWaitsForAnotherStarterAndThenFindsTheDaemon()
    {
        SkipWithoutShell();
        using var running = Sleeper();
        var config = Config("exit 7");
        using var daemon = new StandIn(config, "this-build", running);

        Task<DaemonActionResult> waiting;
        await using (new FileStream(Path.ChangeExtension(config.SocketPath, ".start"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            waiting = DaemonClient.StartAsync(config, Cancel);
            await Task.Delay(120, Cancel);
            Assert.False(waiting.IsCompleted);
        }

        var result = await waiting;
        Assert.True(result.Ok);
        Assert.Equal($"daemon already running (pid {running.Id})", result.Message);
        running.Kill();
    }

    [Fact]
    public async Task StartGivesUpWhenAnotherStarterHoldsTheGateOrTheDaemonNeverAnswers()
    {
        SkipWithoutShell();
        var config = Config("exec sleep 60");
        var patience = DaemonClient.StartTimeout;
        DaemonClient.StartTimeout = TimeSpan.FromMilliseconds(150);
        try
        {
            await using (new FileStream(Path.ChangeExtension(config.SocketPath, ".start"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                var blocked = await DaemonClient.StartAsync(config, Cancel);
                Assert.False(blocked.Ok);
                Assert.Equal("another command has been starting the daemon for ten seconds", blocked.Message);
            }

            var timedOut = await DaemonClient.StartAsync(config, Cancel);
            Assert.False(timedOut.Ok);
            Assert.Equal("timed out waiting for the daemon to accept connections", timedOut.Message);
        }
        finally
        {
            DaemonClient.StartTimeout = patience;
        }
    }

    // Answers status with the given build and the sleeper's pid, and ends the sleeper when asked to shut down. Like the daemon
    // of Tazel 0.8.3 it knows version 1 alone.
    private sealed class StandIn : IDisposable
    {
        private readonly Socket _listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);

        public StandIn(DaemonConfig config, string mvid, Process process, bool ends = true)
        {
            _listener.Bind(new UnixDomainSocketEndPoint(config.SocketPath));
            _listener.Listen();
            _ = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        using var client = await _listener.AcceptAsync();
                        await using var stream = new NetworkStream(client, ownsSocket: false);
                        var request = await DaemonProtocol.ReadAsync<DaemonRequest>(stream, CancellationToken.None);
                        Requests.Enqueue(request!.Kind);
                        await DaemonProtocol.WriteAsync(stream,
                            new DaemonReply(1, request.Version == 1, process.Id, mvid, "0.0.0", "10", 0, 0, 0, null, null, config.Build),
                            CancellationToken.None);
                        if (request.Kind == "shutdown" && ends)
                        {
                            process.Kill();
                        }
                    }
                }
                catch (Exception error) when (error is SocketException or IOException or ObjectDisposedException)
                {
                    // The test is over.
                }
            });
        }

        public ConcurrentQueue<string> Requests { get; } = new();

        public void Dispose() => _listener.Dispose();
    }
}

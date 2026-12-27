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
        using var daemon = new StandIn(config.SocketPath, "another-build", old);

        var result = await DaemonClient.StartAsync(config, Cancel);

        Assert.Equal(["status", "status", "shutdown"], daemon.Requests);
        Assert.True(old.HasExited);
        // The new one is the script, which ends at once, and that is said rather than waited for.
        Assert.False(result.Ok);
        Assert.Equal("daemon exited immediately with status 7", result.Message);
    }

    [Fact]
    public async Task ADaemonOfThisBuildIsLeftRunning()
    {
        SkipWithoutShell();
        using var running = Sleeper();
        var config = Config("exit 7");
        using var daemon = new StandIn(config.SocketPath, "this-build", running);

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

    // Answers status with the given build and the sleeper's pid, and ends the sleeper when asked to shut down. Like the daemon
    // of Tazel 0.8.3 it knows version 1 alone.
    private sealed class StandIn : IDisposable
    {
        private readonly Socket _listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);

        public StandIn(string path, string build, Process process)
        {
            _listener.Bind(new UnixDomainSocketEndPoint(path));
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
                            new DaemonReply(1, request.Version == 1, process.Id, build, "0.0.0", "10", 0, 0, 0, null, null),
                            CancellationToken.None);
                        if (request.Kind == "shutdown")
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

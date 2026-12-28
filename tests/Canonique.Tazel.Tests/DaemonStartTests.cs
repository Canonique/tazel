// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Daemon;
using Canonique.Tazel.Dsl.Options;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>When a command starts the daemon by itself, and what happens when that fails.</summary>
[Collection("environment")]
public sealed class DaemonStartTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tzs-").FullName;
    private readonly List<string> _said = [];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>No Tazel that a test starts brings up a daemon of the user, except where the test asks for one.</summary>
    [ModuleInitializer]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should not be used in libraries",
        Justification = "This is a test program.")]
    internal static void KeepDaemonsAway() => Environment.SetEnvironmentVariable("TAZEL_DAEMON", "off");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private DaemonConfig Config(string program)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "needs a POSIX shell");
        var path = Path.Combine(_root, "program");
        File.WriteAllText(path, $"#!/bin/sh\necho x >> '{_root}/runs'\n{program}\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return new DaemonConfig(Path.Combine(_root, "d"), Path.Combine(_root, "d", "a.sock"), Path.Combine(_root, "d", "a.json"), path,
            "this-build", DaemonMode.Auto, 1, DaemonConfig.DefaultMaxHeapBytes);
    }

    private int Runs => File.Exists(Path.Combine(_root, "runs")) ? File.ReadAllLines(Path.Combine(_root, "runs")).Length : 0;

    [Fact]
    public async Task ADaemonThatDoesNotStartIsNotTriedByEveryCommand()
    {
        var config = Config("exit 7");
        Assert.False(await DaemonStart.TryAsync(config, DaemonWish.No, _said.Add, Cancel));
        Assert.Equal(0, Runs);

        Assert.False(await DaemonStart.TryAsync(config, DaemonWish.Aloud, _said.Add, Cancel));
        Assert.False(await DaemonStart.TryAsync(config, DaemonWish.Aloud, _said.Add, Cancel));
        Assert.Equal(1, Runs);
        Assert.Equal(["the daemon did not start, so commands run without it until tomorrow: daemon exited immediately with status 7"], _said);

        // Another build may do better, and so may a day later.
        Assert.False(await DaemonStart.TryAsync(config with { Build = "new" }, DaemonWish.Quietly, _said.Add, Cancel));
        Assert.Equal(2, Runs);
        await File.WriteAllTextAsync(Path.Combine(_root, "d", "a.failed"), $"{config.Build} {DateTimeOffset.UtcNow.AddDays(-2):O}", Cancel);
        Assert.Null(DaemonStart.FailedAt(config));
        Assert.Single(_said);
        await File.WriteAllTextAsync(Path.Combine(_root, "d", "a.failed"), "nonsense", Cancel);
        Assert.Null(DaemonStart.FailedAt(config));
    }

    [Fact]
    public async Task OnlyOneCommandStartsIt()
    {
        var config = Config("exit 7");
        config.EnsureDirectory();
        await using (new FileStream(Path.Combine(_root, "d", "a.start"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.False(await DaemonStart.TryAsync(config, DaemonWish.Aloud, _said.Add, Cancel));
        }

        // Somebody else was at it, which is no failure.
        Assert.Equal((0, 0), (Runs, _said.Count));
        Assert.Null(DaemonStart.FailedAt(config));
    }

    [Fact]
    public async Task AHomeThatCannotBeWrittenIsNoReasonToComplain()
    {
        var config = Config("exit 7");
        await File.WriteAllTextAsync(Path.Combine(_root, "d"), "a file where the directory goes", Cancel);
        Assert.False(await DaemonStart.TryAsync(config, DaemonWish.Aloud, _said.Add, Cancel));
        Assert.Equal((0, 0), (Runs, _said.Count));
    }

    [Theory]
    [InlineData("Aloud", "build", "//...")]
    [InlineData("Aloud", "query", "//...", "--message-format=script-friendly-stdio")]
    [InlineData("Quietly", "test", "//...", "--quiet")]
    [InlineData("Quietly", "build", "//...", "--message-format=jsonl")]
    [InlineData("No", "build", "--no-such-option")]
    [InlineData("No", "build", "--io-priority=idle")]
    public void TheCommandLineDecides(string wish, params string[] arguments)
    {
        using var ci = new EnvironmentVariable("CI", "");
        using var home = new EnvironmentVariable("TAZEL_HOME", Path.Combine(_root, "home"));
        Assert.Equal(DaemonWish.No, Program.WishOf(arguments, _root));
        File.WriteAllText(Path.Combine(_root, "MODULE.csx"), "");
        Assert.Equal(Enum.Parse<DaemonWish>(wish), Program.WishOf(arguments, _root));
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("1", true)]
    [InlineData("false", false)]
    [InlineData("0", false)]
    [InlineData("", false)]
    public void ACIJobIsKnownByItsVariable(string value, bool isCI)
    {
        using var ci = new EnvironmentVariable("CI", value);
        Assert.Equal(isCI, DaemonStart.IsInCI());
    }

    [Fact]
    public void OnlyTheUsersOwnOptionsKeepItFromStarting()
    {
        using var ci = new EnvironmentVariable("CI", "");
        using var home = new EnvironmentVariable("TAZEL_HOME", Path.Combine(_root, "home"));
        File.WriteAllText(Path.Combine(_root, "MODULE.csx"), "");
        var user = Directory.CreateDirectory(Path.Combine(_root, "home", "User")).FullName;
        File.WriteAllText(Path.Combine(user, "tazel_options.txt"), "start-daemon: false;");
        Assert.Equal(DaemonWish.No, Program.WishOf(["build"], _root));

        File.Delete(Path.Combine(user, "tazel_options.txt"));
        File.WriteAllText(Path.Combine(_root, "tazel_options.txt"), "start-daemon: false;");
        var error = Assert.Throws<TazelOptionsException>(() => TazelOptionsFile.Effective(_root));
        Assert.Contains("a project does not decide what runs in the background", error.Message, StringComparison.Ordinal);
        Assert.Equal(DaemonWish.No, Program.WishOf(["build"], _root));
    }

    [Fact]
    public void ADaemonOfTheSameVersionFromOtherFilesIsAnotherBuild()
    {
        var config = Config("exit 7") with { Build = "b1" };
        DaemonReply Reply(string mvid, string? build) => new(1, true, 1, mvid, "0.9.0", ".NET", 0, 0, 0, null, null, build);
        Assert.True(DaemonClient.IsOfThisBuild(Reply("this-build", "b1"), config));
        Assert.False(DaemonClient.IsOfThisBuild(Reply("this-build", null), config));
        Assert.False(DaemonClient.IsOfThisBuild(Reply("this-build", "b2"), config));
        Assert.False(DaemonClient.IsOfThisBuild(Reply("another", null), config));
    }

    [Fact]
    public async Task MissingProgramAndCancellationAreHandledCleanly()
    {
        var config = Config("exec sleep 60");
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        Assert.False(await DaemonStart.TryAsync(config, DaemonWish.Aloud, _said.Add, cancelled.Token));
        Assert.Empty(_said);
        Assert.Null(DaemonStart.FailedAt(config));

        var missing = config with { ExecutablePath = Path.Combine(_root, "does-not-exist") };
        Assert.False(await DaemonStart.TryAsync(missing, DaemonWish.Aloud, _said.Add, Cancel));
        Assert.Single(_said);
        Assert.Contains("the daemon did not start", _said[0], StringComparison.Ordinal);
        Assert.NotNull(DaemonStart.FailedAt(missing));
    }

    [Fact]
    public async Task UnreadableOrDirectoryFailureNotesDoNotThrow()
    {
        var config = Config("exit 7");
        config.EnsureDirectory();
        var failure = Path.ChangeExtension(config.SocketPath, ".failed");

        // A directory at the failure path makes Note and ForgetFailure hit their catch handlers on every OS.
        Directory.CreateDirectory(failure);
        Assert.False(await DaemonStart.TryAsync(config, DaemonWish.Quietly, _said.Add, Cancel));
        DaemonStart.ForgetFailure(config);
        Directory.Delete(failure);

        // An unreadable failure file makes FailedAt hit its catch handler.
        await File.WriteAllTextAsync(failure, $"{config.Build} {DateTimeOffset.UtcNow:O}", Cancel);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(failure, UnixFileMode.None);
            try
            {
                Assert.Null(DaemonStart.FailedAt(config));
            }
            finally
            {
                File.SetUnixFileMode(failure, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
    }

    [Fact]
    public async Task ExistingDaemonsOfThisBuildOrBusyOlderOnesAreLeftAloneAndIdleOlderOnesAreReplaced()
    {
        var config = Config("exit 7") with { Build = "new-build" };
        config.EnsureDirectory();
        var sameServer = new DaemonServer(config, new Version(0, 9, 0));
        using var stopSame = new CancellationTokenSource();
        var sameRun = sameServer.RunAsync(stopSame.Token);
        try
        {
            while (await DaemonClient.TryStatusAsync(config, Cancel) is null)
            {
                await Task.Delay(20, Cancel);
            }

            Assert.False(await DaemonStart.TryAsync(config, DaemonWish.Aloud, _said.Add, Cancel));
            Assert.Equal(0, Runs);
        }
        finally
        {
            await stopSame.CancelAsync();
            await sameRun;
            sameServer.Dispose();
        }

        // An older daemon with a separate process PID so TerminateAsync observes its exit cleanly.
        using var sleeper = Process.Start(new ProcessStartInfo("sleep", "60") { UseShellExecute = false })!;
        string? activeCommand = "tazel build //...";
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(config.SocketPath));
        listener.Listen();
        var serve = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    using var client = await listener.AcceptAsync();
                    await using var stream = new NetworkStream(client, ownsSocket: false);
                    var request = await DaemonProtocol.ReadAsync<DaemonRequest>(stream, CancellationToken.None);
                    await DaemonProtocol.WriteAsync(stream,
                        new DaemonReply(1, true, sleeper.Id, config.AssemblyMvid, "0.8.6", "10", 0, 0, 0, activeCommand, null, "old-build"),
                        CancellationToken.None);
                    if (request?.Kind == "shutdown")
                    {
                        sleeper.Kill();
                        break;
                    }
                }
            }
            catch (Exception error) when (error is SocketException or IOException or ObjectDisposedException)
            {
                // The test is over.
            }
        }, Cancel);

        try
        {
            // Busy older daemon stays untouched.
            Assert.False(await DaemonStart.TryAsync(config, DaemonWish.Aloud, _said.Add, Cancel));
            Assert.Equal(0, Runs);

            // Idle older daemon is stopped and replacement is attempted (runs the dummy script).
            activeCommand = null;
            Assert.False(await DaemonStart.TryAsync(config, DaemonWish.Quietly, _said.Add, Cancel));
            Assert.Equal(1, Runs);
            Assert.True(sleeper.HasExited);
        }
        finally
        {
            listener.Dispose();
            if (!sleeper.HasExited)
            {
                sleeper.Kill();
            }

            await serve;
        }
    }

    [Fact]
    public async Task RemoveOwnFilesIgnoresAnUnwritableGate()
    {
        var config = Config("exit 0");
        using var server = new DaemonServer(config, new Version(0, 9, 0));
        using var stop = new CancellationTokenSource();
        var running = server.RunAsync(stop.Token);
        while (await DaemonClient.TryStatusAsync(config, Cancel) is null)
        {
            await Task.Delay(20, Cancel);
        }

        // Making the .start gate a directory forces UnauthorizedAccessException inside RemoveOwnFiles.
        Directory.CreateDirectory(Path.ChangeExtension(config.SocketPath, ".start"));
        await stop.CancelAsync();
        Assert.Equal(0, await running);
    }
}

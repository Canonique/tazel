// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Daemon;
using Xunit;

namespace Canonique.Tazel.Tests;

[Collection("environment")]
public sealed class DaemonTests
{
    [Theory]
    [InlineData("start", nameof(DaemonAction.Start))]
    [InlineData("restart", nameof(DaemonAction.Restart))]
    [InlineData("terminate", nameof(DaemonAction.Terminate))]
    [InlineData("kill", nameof(DaemonAction.Kill))]
    public void ParsesDotnetDaemonActions(string action, string expected)
    {
        var command = Assert.IsType<DaemonCommand>(CommandLine.Parse(["dotnet", "daemon", action]));
        Assert.Equal(expected, command.Action.ToString());
    }

    [Theory]
    [InlineData(new[] { "dotnet", "daemon" }, "takes one action: start, restart, terminate or kill")]
    [InlineData(new[] { "dotnet", "daemon", "stop" }, "did you mean terminate?")]
    [InlineData(new[] { "dotnet", "daemon", "strat" }, "did you mean start?")]
    [InlineData(new[] { "dotnet", "deamon", "start" }, "did you mean daemon?")]
    [InlineData(new[] { "dotnet", "start-daemon" }, "use 'tazel dotnet daemon start'")]
    [InlineData(new[] { "dotnet", "restart-daemon" }, "use 'tazel dotnet daemon restart'")]
    [InlineData(new[] { "dotnet", "stop-daemon" }, "use 'tazel dotnet daemon terminate'")]
    public void RejectsInvalidDaemonCommandsWithHints(string[] arguments, string expectedHint)
    {
        var error = Assert.Throws<CommandLineException>(() => CommandLine.Parse(arguments));
        Assert.Contains(expectedHint, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ParsesConfigValuesAndProducesShortSocketHash()
    {
        Assert.Equal(DaemonMode.Auto, DaemonConfig.ParseMode(null));
        Assert.Equal(DaemonMode.Start, DaemonConfig.ParseMode("start"));
        Assert.Equal(DaemonMode.Off, DaemonConfig.ParseMode("OFF"));
        Assert.Equal(180, DaemonConfig.ParseIdleMinutes(null));
        Assert.Equal(0, DaemonConfig.ParseIdleMinutes("0"));
        Assert.Equal(45, DaemonConfig.ParseIdleMinutes("45"));
        Assert.Equal(2L * 1024 * 1024 * 1024, DaemonConfig.ParseHeapSize(null));
        Assert.Equal(2L * 1024 * 1024 * 1024, DaemonConfig.ParseHeapSize("invalid"));
        Assert.Equal(2L * 1024 * 1024 * 1024, DaemonConfig.ParseHeapSize("99999999999999g"));
        Assert.Equal(512L * 1024 * 1024, DaemonConfig.ParseHeapSize("512m"));
        Assert.Equal(1024L * 1024, DaemonConfig.ParseHeapSize("1024k"));
        Assert.Equal(4096L, DaemonConfig.ParseHeapSize("4096"));
        Assert.Equal(DaemonMode.Auto, DaemonConfig.ParseMode("unknown"));
        Assert.Equal(180, DaemonConfig.ParseIdleMinutes("-5"));
        Assert.Equal(180, DaemonConfig.ParseIdleMinutes("abc"));

        var hash = DaemonConfig.HashInstallPath("/usr/local/bin/tazel");
        Assert.Equal(16, hash.Length);
        Assert.Matches("^[0-9a-f]{16}$", hash);
    }

    [Fact]
    public async Task LiveDaemonRespondsToStatusLogAndGracefulShutdown()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"tz-d-{Guid.NewGuid():N}"[..16]);
        Directory.CreateDirectory(dir);
        try
        {
            using var envDir = new EnvironmentVariable("TAZEL_DAEMON_DIR", dir);
            var config = DaemonConfig.FromEnvironment();
            Assert.Equal(dir, config.DirectoryPath);
            Assert.Null(await DaemonClient.TryStatusAsync(config, CancellationToken.None));

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var server = new DaemonServer(config, new Version(0, 3, 0));
            var runTask = Task.Run(() => server.RunAsync(cts.Token), cts.Token);

            DaemonReply? status = null;
            for (var i = 0; i < 60 && status is null; i++)
            {
                status = await DaemonClient.TryStatusAsync(config, cts.Token);
                if (status is null)
                {
                    if (runTask.IsCompleted)
                    {
                        // Its own error says more than that there is no daemon.
                        await runTask;
                    }

                    await Task.Delay(25, cts.Token);
                }
            }

            Assert.NotNull(status);
            Assert.True(status.Ok);
            Assert.Equal(Environment.ProcessId, status.Pid);
            Assert.Equal("0.3.0", status.TazelVersion);

            using var writer = new StringWriter();
            var exit = await Program.RunAsync(["--color", "never", "log", "daemon"], dir, writer, cts.Token);
            Assert.Equal(0, exit);
            var logOut = writer.ToString();
            Assert.Contains("running: true", logOut, StringComparison.Ordinal);
            Assert.Contains($"pid:     {Environment.ProcessId}", logOut, StringComparison.Ordinal);

            // Unsupported protocol version returns Ok = false without crashing the server.
            var badReply = await DaemonProtocol.SendAsync(
                config.SocketPath,
                new DaemonRequest(999, "status"),
                TimeSpan.FromSeconds(2),
                cts.Token);
            Assert.NotNull(badReply);
            Assert.False(badReply.Ok);

            var reply = await DaemonProtocol.SendAsync(
                config.SocketPath,
                new DaemonRequest(DaemonProtocol.ProtocolVersion, "shutdown", Graceful: true),
                TimeSpan.FromSeconds(2),
                cts.Token);
            Assert.NotNull(reply);
            Assert.True(reply.Ok);

            var serverExit = await runTask;
            Assert.Equal(0, serverExit);
            Assert.False(File.Exists(config.SocketPath));
            Assert.Null(await DaemonClient.TryStatusAsync(config, CancellationToken.None));
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task TerminateAndKillWhenNotRunningSucceedCleanly()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"tz-e-{Guid.NewGuid():N}"[..16]);
        Directory.CreateDirectory(dir);
        try
        {
            using var envDir = new EnvironmentVariable("TAZEL_DAEMON_DIR", dir);
            using var outTerm = new StringWriter();
            var termExit = await Program.RunAsync(["--color", "never", "dotnet", "daemon", "terminate"], dir, outTerm, CancellationToken.None);
            Assert.Equal(0, termExit);
            Assert.Contains("not running", outTerm.ToString(), StringComparison.Ordinal);

            using var outKill = new StringWriter();
            var killExit = await Program.RunAsync(["--color", "never", "dotnet", "daemon", "kill"], dir, outKill, CancellationToken.None);
            Assert.Equal(0, killExit);
            Assert.Contains("not running", outKill.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task StartRestartAndKillManageRealDaemonProcess()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"tz-p-{Guid.NewGuid():N}"[..16]);
        Directory.CreateDirectory(dir);
        try
        {
            using var envDir = new EnvironmentVariable("TAZEL_DAEMON_DIR", dir);
            using var envIdle = new EnvironmentVariable("TAZEL_DAEMON_IDLE_MINUTES", "5");
            using var envHeap = new EnvironmentVariable("TAZEL_DAEMON_MAX_HEAP", "256m");
            using var envMode = new EnvironmentVariable("TAZEL_DAEMON", "start");

            var config = DaemonConfig.FromEnvironment(typeof(Program).Assembly.Location);
            Assert.Equal(DaemonMode.Start, config.Mode);
            Assert.Equal(5, config.IdleMinutes);
            Assert.Equal(256L * 1024 * 1024, config.MaxHeapBytes);

            var tazelExe = Path.Combine(Path.GetDirectoryName(typeof(Program).Assembly.Location)!, OperatingSystem.IsWindows() ? "tazel.exe" : "tazel");
            var runConfig = File.Exists(tazelExe)
                ? DaemonConfig.FromEnvironment(tazelExe)
                : DaemonConfig.FromEnvironment();

            var started = await DaemonClient.StartAsync(runConfig, CancellationToken.None);
            Assert.True(started.Ok, started.Message);
            Assert.NotNull(started.Pid);

            var again = await DaemonClient.StartAsync(runConfig, CancellationToken.None);
            Assert.True(again.Ok, again.Message);
            Assert.Contains("already running", again.Message, StringComparison.Ordinal);

            var restarted = await DaemonClient.RestartAsync(runConfig, CancellationToken.None);
            Assert.True(restarted.Ok, restarted.Message);
            Assert.NotNull(restarted.Pid);

            var killed = await DaemonClient.KillAsync(runConfig, CancellationToken.None);
            Assert.True(killed.Ok, killed.Message);
            Assert.Null(await DaemonClient.TryStatusAsync(runConfig, CancellationToken.None));

            // Exercise Program.RunAsync dispatch for start -> restart -> terminate.
            using var startOut = new StringWriter();
            Assert.Equal(0, await Program.RunAsync(["--color", "never", "dotnet", "daemon", "start"], dir, startOut, CancellationToken.None));
            using var restartOut = new StringWriter();
            Assert.Equal(0, await Program.RunAsync(["--color", "never", "dotnet", "daemon", "restart"], dir, restartOut, CancellationToken.None));
            using var termOut = new StringWriter();
            Assert.Equal(0, await Program.RunAsync(["--color", "never", "dotnet", "daemon", "terminate"], dir, termOut, CancellationToken.None));
            Assert.Contains("daemon terminated", termOut.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ADaemonStartedByATazelThatRunsUnderDotnetIsTheSameAssembly()
    {
        var dotnet = DotnetHost.Find();
        Assert.SkipWhen(dotnet is null, "no dotnet host");
        var dir = Directory.CreateTempSubdirectory("tz-").FullName;
        try
        {
            using var envDir = new EnvironmentVariable("TAZEL_DAEMON_DIR", dir);
            var config = DaemonConfig.FromEnvironment(dotnet);
            var cancel = TestContext.Current.CancellationToken;

            var started = await DaemonClient.StartAsync(config, cancel);
            try
            {
                Assert.True(started.Ok, started.Message);
                var status = await DaemonClient.TryStatusAsync(config, cancel);
                Assert.NotNull(status);
                Assert.Equal(started.Pid, status.Pid);
            }
            finally
            {
                var stopped = await DaemonClient.TerminateAsync(config, cancel);
                Assert.True(stopped.Ok, stopped.Message);
            }

            Assert.Null(await DaemonClient.TryStatusAsync(config, cancel));
        }
        finally
        {
            DeleteDirectoryWithRetry(dir);
        }
    }

    [Fact]
    public async Task ADaemonOutlivesAClientThatTalksNonsenseAndEndsWhenItsTazelIsGone()
    {
        var dir = Directory.CreateTempSubdirectory("tz-").FullName;
        try
        {
            using var envDir = new EnvironmentVariable("TAZEL_DAEMON_DIR", dir);
            var program = Path.Combine(dir, "tazel");
            await File.WriteAllTextAsync(program, "", TestContext.Current.CancellationToken);
            var config = DaemonConfig.FromEnvironment(program);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            var run = Task.Run(() => new DaemonServer(config, new Version(0, 3, 0)).RunAsync(limit.Token), limit.Token);
            while (await DaemonClient.TryStatusAsync(config, limit.Token) is null)
            {
                await Task.Delay(25, limit.Token);
            }

            using (var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
            {
                await client.ConnectAsync(new UnixDomainSocketEndPoint(config.SocketPath), limit.Token);
                await client.SendAsync("not a request\n"u8.ToArray(), limit.Token);
                client.Shutdown(SocketShutdown.Send);
                // The daemon answers nothing and hangs up.
                Assert.Equal(0, await client.ReceiveAsync(new byte[16], limit.Token));
            }

            Assert.NotNull(await DaemonClient.TryStatusAsync(config, limit.Token));

            // An update replaces the program; the daemon of the old one must not keep serving.
            File.Delete(program);
            Assert.Equal(0, await run);
            Assert.False(limit.IsCancellationRequested);
            Assert.False(File.Exists(config.SocketPath));
            Assert.False(File.Exists(config.MetadataPath));
        }
        finally
        {
            DeleteDirectoryWithRetry(dir);
        }
    }

    private static void DeleteDirectoryWithRetry(string path)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }

                return;
            }
            catch (IOException) when (attempt < 19)
            {
                Thread.Sleep(50);
            }
        }
    }

    [Fact]
    public void DaemonSecurityAndProtocolHelpersWork()
    {
        Assert.True(DaemonServer.IsQueryCommand(["query", "//..."]));
        Assert.True(DaemonServer.IsQueryCommand(["--color", "never", "query", "//..."]));
        Assert.True(DaemonServer.IsQueryCommand(["--color=never", "--progress:never", "--quiet", "query", "//..."]));
        Assert.False(DaemonServer.IsQueryCommand(["build", "//pkg:query"]));
        Assert.False(DaemonServer.IsQueryCommand(["--", "query"]));
        Assert.False(DaemonServer.IsQueryCommand([]));

        Assert.False(string.IsNullOrWhiteSpace(DaemonPeerCredentials.CurrentUserTag()));
        Assert.Equal("user", DaemonPeerCredentials.SanitizeUserTag(null));
        Assert.Equal("user", DaemonPeerCredentials.SanitizeUserTag("   "));
        Assert.Equal("alice_01-bob_c", DaemonPeerCredentials.SanitizeUserTag("alice_01-bob c"));
        Assert.True(DaemonPeerCredentials.IsUidMatch(0, 1000, 1000));
        Assert.False(DaemonPeerCredentials.IsUidMatch(0, 1000, 2000));
        Assert.False(DaemonPeerCredentials.IsUidMatch(-1, 1000, 1000));

        Assert.True(DaemonPeerCredentials.TryParseWindowsPeerPid(4, [0x39, 0x05, 0x00, 0x00], out var pid4));
        Assert.Equal(1337u, pid4);
        Assert.False(DaemonPeerCredentials.TryParseWindowsPeerPid(4, [0, 0, 0, 0], out _));
        Assert.False(DaemonPeerCredentials.TryParseWindowsPeerPid(4, [1, 2], out _));
        Assert.True(DaemonPeerCredentials.TryParseWindowsPeerPid(8, [0x39, 0x05, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00], out var pid8));
        Assert.Equal(1337u, pid8);
        Assert.False(DaemonPeerCredentials.TryParseWindowsPeerPid(8, [0, 0, 0, 0, 0, 0, 0, 0], out _));
        Assert.False(DaemonPeerCredentials.TryParseWindowsPeerPid(8, [1, 2, 3, 4], out _));
        Assert.False(DaemonPeerCredentials.TryParseWindowsPeerPid(2, [1, 2], out _));

        // Idempotent outside an active daemon command.
        DaemonServer.NotifyAccepted();

        var fallbackDir = DaemonConfig.ResolveDirectory(null, null, "");
        Assert.Contains($"tazel-daemon-{DaemonPeerCredentials.CurrentUserTag()}", fallbackDir, StringComparison.Ordinal);

        if (OperatingSystem.IsLinux() || OperatingSystem.IsWindows())
        {
            using var unconnected = new System.Net.Sockets.Socket(
                System.Net.Sockets.AddressFamily.Unix,
                System.Net.Sockets.SocketType.Stream,
                System.Net.Sockets.ProtocolType.Unspecified);
            Assert.False(DaemonPeerCredentials.IsSameUser(unconnected));
        }
    }

    [Fact]
    public async Task AConnectionOfThisProcessIsOfTheSameUser()
    {
        var cancel = TestContext.Current.CancellationToken;
        var path = Path.Combine(Path.GetTempPath(), $"tz-p-{Guid.NewGuid():N}"[..16]);
        try
        {
            using var listener = new System.Net.Sockets.Socket(
                System.Net.Sockets.AddressFamily.Unix,
                System.Net.Sockets.SocketType.Stream,
                System.Net.Sockets.ProtocolType.Unspecified);
            listener.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(path));
            listener.Listen(1);
            using var client = new System.Net.Sockets.Socket(
                System.Net.Sockets.AddressFamily.Unix,
                System.Net.Sockets.SocketType.Stream,
                System.Net.Sockets.ProtocolType.Unspecified);
            await client.ConnectAsync(new System.Net.Sockets.UnixDomainSocketEndPoint(path), cancel);
            using var accepted = await listener.AcceptAsync(cancel);
            Assert.True(DaemonPeerCredentials.IsSameUser(accepted));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void WhatIsRestrictedToTheUserIsStillReadByTheUser()
    {
        var directory = Directory.CreateTempSubdirectory("tz-acl-").FullName;
        try
        {
            DaemonPeerCredentials.RestrictToCurrentUserWindows(directory, isDirectory: true);
            var file = Path.Combine(directory, "record");
            File.WriteAllText(file, "inherited");
            Assert.True(File.Exists(file));
            Assert.Equal("inherited", File.ReadAllText(file));

            DaemonPeerCredentials.RestrictToCurrentUserWindows(file);
            Assert.True(File.Exists(file));
            File.WriteAllText(file, "its own");
            Assert.Equal("its own", File.ReadAllText(file));
            Assert.Equal([file], Directory.GetFiles(directory));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}

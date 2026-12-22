// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Daemon;
using Xunit;

namespace Canonique.Tazel.Tests;

[Collection("environment")]
public sealed class DoctorTests
{
    [Fact]
    public void ParsesDoctorAndRejectsArguments()
    {
        Assert.IsType<DoctorCommand>(CommandLine.Parse(["doctor"]));
        var error = Assert.Throws<CommandLineException>(() => CommandLine.Parse(["doctor", "extra"]));
        Assert.Contains("takes no 'extra'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunsWithoutWorkspaceAndReportsEnvironmentChecks()
    {
        var token = TestContext.Current.CancellationToken;
        var dir = Path.Combine(Path.GetTempPath(), $"tz-doc-{Guid.NewGuid():N}"[..16]);
        Directory.CreateDirectory(dir);
        try
        {
            using var envDir = new EnvironmentVariable("TAZEL_DAEMON_DIR", dir);
            using var writer = new StringWriter();
            var exit = await Program.RunAsync(["--color", "never", "doctor"], dir, writer, token);
            Assert.Equal(0, exit);
            var text = writer.ToString();
            Assert.Contains(".NET Runtime", text, StringComparison.Ordinal);
            Assert.Contains("C/C++ Compiler", text, StringComparison.Ordinal);
            Assert.Contains(".NET Daemon", text, StringComparison.Ordinal);
            Assert.Contains("stopped", text, StringComparison.Ordinal);

            using var jsonWriter = new StringWriter();
            var jsonExit = await Program.RunAsync(["--message-format=jsonl", "doctor"], dir, jsonWriter, token);
            Assert.Equal(0, jsonExit);
            Assert.Contains("\"kind\":\"table\"", jsonWriter.ToString(), StringComparison.Ordinal);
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
    public async Task ReportsRunningDaemonWhenLive()
    {
        var token = TestContext.Current.CancellationToken;
        var dir = Path.Combine(Path.GetTempPath(), $"tz-dl-{Guid.NewGuid():N}"[..16]);
        Directory.CreateDirectory(dir);
        try
        {
            using var envDir = new EnvironmentVariable("TAZEL_DAEMON_DIR", dir);
            var config = DaemonConfig.FromEnvironment();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(TimeSpan.FromSeconds(15));
            var server = new DaemonServer(config, new Version(0, 3, 0));
            var runTask = Task.Run(() => server.RunAsync(cts.Token), cts.Token);

            for (var i = 0; i < 60 && await DaemonClient.TryStatusAsync(config, cts.Token) is null; i++)
            {
                await Task.Delay(25, cts.Token);
            }

            using var writer = new StringWriter();
            var exit = await Program.RunAsync(["--color", "never", "doctor"], dir, writer, cts.Token);
            Assert.Equal(0, exit);
            Assert.Contains("running", writer.ToString(), StringComparison.Ordinal);

            await DaemonProtocol.SendAsync(
                config.SocketPath,
                new DaemonRequest(DaemonProtocol.ProtocolVersion, "shutdown", Graceful: true),
                TimeSpan.FromSeconds(2),
                cts.Token);
            await runTask;
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }
}

// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.CadreCeleste;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Daemon;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Output;
using Canonique.Tazel.Project;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class CliDumpCommandsBranchCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tazel-dump-cov-{Guid.NewGuid():N}");

    public CliDumpCommandsBranchCoverageTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // Ignore transient cleanup lock on Windows.
        }
    }

    private static Reporter PlainReporter() =>
        new(MessageFormat.ScriptFriendlyStdio, TextWriter.Null, When.Never, quiet: false, When.Never);

    [Fact]
    public void ValidateFilterAndGraphLinesCoverAllSnapshotAndErrorBranches()
    {
        DumpCommands.ValidateFilter(null);
        DumpCommands.ValidateFilter("action:.*");
        Assert.Throws<CommandLineException>(() => DumpCommands.ValidateFilter(new string('a', DumpCommands.MaxFilterLength + 1)));
        Assert.Throws<CommandLineException>(() => DumpCommands.ValidateFilter("[unclosed"));
        Assert.Equal(CadreCelesteDumpView.Summary, DumpCommands.ParseView("summary"));
        Assert.Throws<CommandLineException>(() => DumpCommands.ParseView("nonexistent"));
        Assert.Equal("summary", DumpCommands.ViewName(CadreCelesteDumpView.Summary));
        Assert.Throws<ArgumentOutOfRangeException>(() => DumpCommands.ViewName((CadreCelesteDumpView)999));

        // Outside a module
        var outside = Path.Combine(Path.GetTempPath(), $"tazel-dump-out-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outside);
        try
        {
            var lines = DumpCommands.GraphLines(outside, CadreCelesteDumpView.Summary, null);
            Assert.Contains("not in a module", lines[0], StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }

        // Inside module, no graph file yet
        File.WriteAllText(Path.Combine(_root, "MODULE.csx"), TemporaryModule.ModuleFile);
        Assert.Contains("no graph", DumpCommands.GraphLines(_root, CadreCelesteDumpView.Summary, null)[0], StringComparison.Ordinal);

        // Corrupt graph file
        var graphPath = Path.Combine(_root, ModuleFiles.StateDirectory, ActionGraph.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(graphPath)!);
        File.WriteAllText(graphPath, "not a sqlite database");
        Assert.Contains("does not open", DumpCommands.GraphLines(_root, CadreCelesteDumpView.Summary, null)[0], StringComparison.Ordinal);

        // Valid graph file: NotKept view, normal view, filtered view
        File.Delete(graphPath);
        var keyA = new NodeKey("action", "a");
        var keyB = new NodeKey("action", "b");
        var snapshot = new GraphSnapshot(1, 0, 2, 0,
        [
            new GraphNodeSnapshot(keyA, false, 1, 1, ContentHash.FromString("a"), true, null, []),
            new GraphNodeSnapshot(keyB, false, 1, 1, ContentHash.FromString("b"), true, null, [keyA]),
        ]);
        CadreCelesteStore.Save(graphPath, snapshot);

        Assert.Contains("not kept", DumpCommands.GraphLines(_root, CadreCelesteDumpView.FuncGraph, null)[0], StringComparison.Ordinal);
        Assert.True(DumpCommands.GraphLines(_root, CadreCelesteDumpView.Summary, null).Count >= 2);
        Assert.True(DumpCommands.GraphLines(_root, CadreCelesteDumpView.Deps, "a").Count >= 2);
    }

    [Fact]
    public async Task RunAsyncCoversNoDaemonAndTextAndJsonWithMockDaemon()
    {
        var ct = TestContext.Current.CancellationToken;
        File.WriteAllText(Path.Combine(_root, "MODULE.csx"), TemporaryModule.ModuleFile);
        var graphPath = Path.Combine(_root, ModuleFiles.StateDirectory, ActionGraph.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(graphPath)!);
        var snapshot = new GraphSnapshot(1, 0, 1, 0,
        [
            new GraphNodeSnapshot(new NodeKey("action", "x"), false, 1, 1, ContentHash.FromString("1"), true, null, []),
        ]);
        CadreCelesteStore.Save(graphPath, snapshot);

        var prevDir = Environment.GetEnvironmentVariable("TAZEL_DAEMON_DIR");
        var daemonDir = Path.Combine(Path.GetTempPath(), $"td-{Guid.NewGuid():N}"[..11]);
        Directory.CreateDirectory(daemonDir);
        Environment.SetEnvironmentVariable("TAZEL_DAEMON_DIR", daemonDir);
        try
        {
            var opts = new OutputOptions(When.Never, When.Never, Quiet: false, MessageFormat.ScriptFriendlyStdio);
            using var reporter = PlainReporter();
            var cmds = new DumpCommands(reporter, _root);

            // No daemon running -> returns 1
            Assert.Equal(1, await cmds.RunAsync(new DumpCommand(opts, CadreCelesteDumpView.Summary, true, true, true, true, true, null, null, DumpFormat.Text), ct));

            // Start mock Unix socket daemon at DaemonConfig.FromEnvironment().SocketPath
            var cfg = DaemonConfig.FromEnvironment();
            using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(cfg.SocketPath));
            listener.Listen(8);
            using var stop = new CancellationTokenSource();
            var activeCmd = "build";
            var server = Task.Run(async () =>
            {
                try
                {
                    while (!stop.Token.IsCancellationRequested)
                    {
                        using var client = await listener.AcceptAsync(stop.Token).ConfigureAwait(false);
                        await using var ns = new NetworkStream(client, ownsSocket: false);
                        _ = await DaemonProtocol.ReadAsync<DaemonRequest>(ns, stop.Token).ConfigureAwait(false);
                        var reply = new DaemonReply(1, true, 42, cfg.AssemblyMvid, "0.7.0", "10.0", 1024, 2048, 9, activeCmd, "ok");
                        await DaemonProtocol.WriteAsync(ns, reply, stop.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    // Shutdown.
                }
                catch (SocketException)
                {
                    // Listener closed.
                }
            }, ct);

            try
            {
                Assert.Equal(0, await cmds.RunAsync(new DumpCommand(opts, CadreCelesteDumpView.Deps, true, true, true, true, true, null, "//:x", DumpFormat.Json), ct));
                activeCmd = null!;
                Assert.Equal(0, await cmds.RunAsync(new DumpCommand(opts, CadreCelesteDumpView.False, false, false, false, false, false, null, null, DumpFormat.Json), ct));
                Assert.Equal(0, await cmds.RunAsync(new DumpCommand(opts, CadreCelesteDumpView.Summary, true, true, true, true, true, null, null, DumpFormat.Text), ct));
                Assert.Equal(0, await cmds.RunAsync(new DumpCommand(opts, CadreCelesteDumpView.False, false, false, false, false, false, null, null, DumpFormat.Text), ct));
            }
            finally
            {
                await stop.CancelAsync();
                listener.Close();
                await server;
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("TAZEL_DAEMON_DIR", prevDir);
            try
            {
                if (Directory.Exists(daemonDir))
                {
                    Directory.Delete(daemonDir, recursive: true);
                }
            }
            catch (IOException)
            {
                // Ignore transient cleanup lock on Windows.
            }
        }
    }
}

// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Progmasoft.Tazel.Cli;
using Progmasoft.Tazel.Daemon;
using Xunit;

namespace Progmasoft.Tazel.Tests;

[Collection("environment")]
public sealed class DumpAndIdeTests
{
    [Fact]
    public void ParsesDumpAndIdeCompdbCommands()
    {
        var dump = Assert.IsType<DumpCommand>(CommandLine.Parse(["dump", "--cadre-celeste=deps", "--watcher=false", "-o", "json"]));
        Assert.Equal(CadreCelesteDumpView.Deps, dump.CadreCelesteView);
        Assert.False(dump.IncludeWatcher);
        Assert.True(dump.IncludeDaemon);
        Assert.Equal(DumpFormat.Json, dump.Format);

        var compdb = Assert.IsType<IdeCompdbCommand>(CommandLine.Parse(["ide", "compdb", "//app:hello", "-o", "out.json"]));
        Assert.Equal(["//app:hello"], compdb.Labels);
        Assert.Equal("out.json", compdb.OutputPath);

        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["dump", "--cadre-celeste=bogus"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["dump", "--filter=[unclosed"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["ide"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["ide", "unknown"]));
    }

    [Fact]
    public async Task DumpFailsWithoutDaemonAndAnswersWhenDaemonIsLive()
    {
        var token = TestContext.Current.CancellationToken;
        var dir = Path.Combine(Path.GetTempPath(), $"tz-dp-{Guid.NewGuid():N}"[..16]);
        Directory.CreateDirectory(dir);
        try
        {
            using var envDir = new EnvironmentVariable("TAZEL_DAEMON_DIR", dir);
            using var noDaemonOut = new StringWriter();
            var failExit = await Program.RunAsync(["--color", "never", "dump"], dir, noDaemonOut, token);
            Assert.Equal(1, failExit);
            Assert.Contains("no daemon is running", noDaemonOut.ToString(), StringComparison.Ordinal);

            var config = DaemonConfig.FromEnvironment();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(TimeSpan.FromSeconds(15));
            var server = new DaemonServer(config, new Version(0, 3, 0));
            var runTask = Task.Run(() => server.RunAsync(cts.Token), cts.Token);

            for (var i = 0; i < 60 && await DaemonClient.TryStatusAsync(config, cts.Token) is null; i++)
            {
                await Task.Delay(25, cts.Token);
            }

            using var textOut = new StringWriter();
            Assert.Equal(0, await Program.RunAsync(["--color", "never", "dump", "--cadre-celeste=summary"], dir, textOut, cts.Token));
            Assert.Contains("cadre-celeste (summary)", textOut.ToString(), StringComparison.Ordinal);

            using var jsonOut = new StringWriter();
            Assert.Equal(0, await Program.RunAsync(["--color", "never", "dump", "-o", "json"], dir, jsonOut, cts.Token));
            using var doc = JsonDocument.Parse(jsonOut.ToString());
            Assert.Equal(Environment.ProcessId, doc.RootElement.GetProperty("daemon").GetProperty("pid").GetInt32());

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

    [Fact]
    public async Task IdeCompdbWritesDeterministicCompileCommandsJson()
    {
        var token = TestContext.Current.CancellationToken;
        using var module = new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile)
            .Write("BUILD.csx", """
                using Progmasoft.Tazel.Dsl.Build.Prelude;
                CC.Executable("hello", new()
                {
                    Sources = ["main.c"],
                });
                """)
            .Write("main.c", "int main(void) { return 0; }\n");

        using var writer = new StringWriter();
        var exit = await Program.RunAsync(["--color", "never", "ide", "compdb"], module.Root, writer, token);
        Assert.True(exit == 0, writer.ToString());

        var compdbPath = Path.Combine(module.Root, "compile_commands.json");
        Assert.True(File.Exists(compdbPath));
        using var doc = JsonDocument.Parse(File.ReadAllText(compdbPath));
        Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        Assert.True(doc.RootElement.GetArrayLength() >= 1);
        var first = doc.RootElement[0];
        Assert.Equal(module.Root, first.GetProperty("directory").GetString());
        Assert.EndsWith("main.c", first.GetProperty("file").GetString(), StringComparison.Ordinal);
        Assert.True(first.GetProperty("arguments").GetArrayLength() >= 2);
    }
}

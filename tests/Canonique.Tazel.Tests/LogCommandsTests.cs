// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class LogCommandsTests
{
    [Theory]
    [InlineData("cache", nameof(LogAction.Cache))]
    [InlineData("workspace", nameof(LogAction.Workspace))]
    [InlineData("what-ran", nameof(LogAction.WhatRan))]
    [InlineData("what-failed", nameof(LogAction.WhatFailed))]
    [InlineData("what-up", nameof(LogAction.WhatUp))]
    [InlineData("snoop", nameof(LogAction.Snoop))]
    [InlineData("daemon", nameof(LogAction.Daemon))]
    [InlineData("registries", nameof(LogAction.Registries))]
    public void CommandLineParsesAllLogSubcommands(string action, string expectedName)
    {
        var cmd = Assert.IsType<LogCommand>(CommandLine.Parse(["log", action]));
        Assert.Equal(Enum.Parse<LogAction>(expectedName), cmd.Action);
    }

    [Fact]
    public void CommandLineRejectsInvalidLogSubcommandWithHint()
    {
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["log"]));
        var error = Assert.Throws<CommandLineException>(() => CommandLine.Parse(["log", "daemn"]));
        Assert.Contains("did you mean daemon?", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LogDaemonAndRegistriesWorkWithoutWorkspaceAndNeverPrintTokens()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tazel-log-bare-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var daemon = await RunAsync(["--color", "never", "log", "daemon"], dir);
            Assert.Contains("running: false", daemon, StringComparison.Ordinal);
            Assert.Contains("dotnet:", daemon, StringComparison.Ordinal);

            var registries = await RunAsync(["--color", "never", "log", "registries"], dir);
            Assert.Contains("portal-modules", registries, StringComparison.Ordinal);
            Assert.Contains("source: built-in", registries, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task LogWorkspaceCacheAndWhatRanInspectModuleState()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tazel-log-mod-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "MODULE.csx"),
                "using Canonique.Tazel.Dsl.Module.Prelude;\nmodule = Module.Define(new() { Group = \"com.example\", Name = \"logdemo\", Version = \"0.1.0\", License = \"MIT\" });\n",
                TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(dir, "tazel_registries.txt"),
                "1. portal-modules\n2. corp\n  \"https://tazel.example.com\"\n",
                TestContext.Current.CancellationToken);
            var logsDir = Path.Combine(dir, ".tazel", "out", "linux-amd64-debug", "0123456789abcdef", "testlogs");
            foreach (var (key, label) in new[] { ("pass-1", "//:pass"), ("fail-2", "//pkg:fail") })
            {
                Directory.CreateDirectory(Path.Combine(logsDir, key));
                await File.WriteAllTextAsync(Path.Combine(logsDir, key, "test.log"), "log", TestContext.Current.CancellationToken);
                await File.WriteAllTextAsync(Path.Combine(logsDir, key, "label"), label + "\n", TestContext.Current.CancellationToken);
            }

            using (var store = Driver.ActionStore.Open(Path.Combine(dir, ".tazel")))
            {
                store.WritePass("linux-amd64-debug/0123456789abcdef", "//:pass", new string('a', 64));
                store.WriteFailed("linux-amd64-debug/0123456789abcdef", "//pkg:fail", true);
            }

            var workspace = await RunAsync(["--color", "never", "log", "workspace"], dir);
            Assert.Equal(Path.GetFullPath(dir), workspace.Trim());

            var cache = await RunAsync(["--color", "never", "log", "cache"], dir);
            Assert.Contains("out", cache, StringComparison.Ordinal);

            var whatRan = await RunAsync(["--color", "never", "log", "what-ran"], dir);
            Assert.Contains("PASSED  //:pass  (linux-amd64-debug/0123456789abcdef)", whatRan, StringComparison.Ordinal);
            Assert.Contains("FAILED  //pkg:fail", whatRan, StringComparison.Ordinal);

            var whatFailed = await RunAsync(["--color", "never", "log", "what-failed"], dir);
            Assert.DoesNotContain("//:pass", whatFailed, StringComparison.Ordinal);
            Assert.Contains("//pkg:fail", whatFailed, StringComparison.Ordinal);

            var registries = await RunAsync(["--color", "never", "log", "registries"], dir);
            Assert.Contains("tazel_registries.txt", registries, StringComparison.Ordinal);
            Assert.DoesNotContain("super-secret-value", registries, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static async Task<string> RunAsync(string[] args, string directory)
    {
        using var output = new StringWriter();
        var status = await Program.RunAsync(args, directory, output, TestContext.Current.CancellationToken);
        Assert.Equal(0, status);
        return output.ToString();
    }
}

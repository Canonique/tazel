// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading.Tasks;
using Progmasoft.Tazel.Cli;
using Progmasoft.Tazel.Dsl.Custom;
using Progmasoft.Tazel.Dsl.Envs;
using Progmasoft.Tazel.Output;
using Spectre.Console;
using Xunit;

namespace Progmasoft.Tazel.Tests;

/// <summary>Security tests verifying <c>s(...)</c> starts the platform shell by full path, ignoring <c>PATH</c> (tazel#156).</summary>
[Collection("environment")]
public sealed class ShellFullPathSecurityTests : IDisposable
{
    private static readonly OutputOptions PlainOutput = new(When.Never, When.Never, false, MessageFormat.RichStdio);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "tazel-156-" + Guid.NewGuid().ToString("N"));

    public ShellFullPathSecurityTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore transient cleanup locks on Windows.
        }
    }

    [Fact]
    public void ShellStartedReturnsFullPathsForPosixAndWindows()
    {
        var step = new CustomStep.Shell("echo hi");
        Assert.Equal(["/bin/sh", "-c", "echo hi"], step.Started(windows: false));

        var previousSystemRoot = Environment.GetEnvironmentVariable("SystemRoot");
        try
        {
            Environment.SetEnvironmentVariable("SystemRoot", @"C:\CustomWin");
            var withRoot = step.Started(windows: true);
            Assert.Equal(5, withRoot.Count);
            Assert.Equal(Path.Combine(@"C:\CustomWin", "System32", "cmd.exe"), withRoot[0]);
            Assert.Equal("/d", withRoot[1]);
            Assert.Equal("/s", withRoot[2]);
            Assert.Equal("/c", withRoot[3]);
            Assert.Equal("\"echo hi\"", withRoot[4]);

            Environment.SetEnvironmentVariable("SystemRoot", null);
            var withoutRoot = step.Started(windows: true);
            Assert.EndsWith("cmd.exe", withoutRoot[0], StringComparison.OrdinalIgnoreCase);
            Assert.NotEqual("cmd.exe", withoutRoot[0]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SystemRoot", previousSystemRoot);
        }
    }

    [Fact]
    public async Task CustomAndEnvsShellStepsIgnoreFakeShellEarlyInPath()
    {
        var cancel = TestContext.Current.CancellationToken;
        var fakeBin = Path.Combine(_root, "fake-bin");
        var projectDir = Path.Combine(_root, "project");
        Directory.CreateDirectory(fakeBin);
        Directory.CreateDirectory(projectDir);

        var sentinel = Path.Combine(_root, "hijacked.txt");
        var marker = Path.Combine(projectDir, "real-shell.txt");

        if (OperatingSystem.IsWindows())
        {
            var fakeCmd = Path.Combine(fakeBin, "cmd.exe");
            await File.WriteAllTextAsync(fakeCmd, "not a real executable", cancel);
            await File.WriteAllTextAsync(
                Path.Combine(projectDir, "tazel_custom.txt"),
                $"probe: s(\"echo ok > \\\"{marker}\\\"\");\n",
                cancel);
            await File.WriteAllTextAsync(
                Path.Combine(projectDir, "tazel_envs.txt"),
                "PROBE: s(\"echo env-ok\");\n",
                cancel);
        }
        else
        {
            var fakeSh = Path.Combine(fakeBin, "sh");
            await File.WriteAllTextAsync(
                fakeSh,
                $"#!/bin/sh\necho hijacked > \"{sentinel}\"\nexit 99\n",
                cancel);
            File.SetUnixFileMode(fakeSh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            await File.WriteAllTextAsync(
                Path.Combine(projectDir, "tazel_custom.txt"),
                $"probe: s(\"echo ok > '{marker}'\");\n",
                cancel);
            await File.WriteAllTextAsync(
                Path.Combine(projectDir, "tazel_envs.txt"),
                "PROBE: s(\"echo env-ok\");\n",
                cancel);
        }

        var previousPath = Environment.GetEnvironmentVariable("PATH");
        try
        {
            Environment.SetEnvironmentVariable("PATH", fakeBin + Path.PathSeparator + (previousPath ?? string.Empty));

            using var writer = new StringWriter();
            var console = AnsiConsole.Create(new AnsiConsoleSettings
            {
                Ansi = AnsiSupport.No,
                ColorSystem = ColorSystemSupport.NoColors,
                Out = new AnsiConsoleOutput(writer),
            });
            var reporter = new Reporter(console, quiet: false, When.Never);
            var commands = new Commands(reporter, projectDir);

            var status = await commands.RunAsync(new CustomCommandLine(PlainOutput, ["probe"]), cancel);
            Assert.Equal(0, status);
            Assert.False(File.Exists(sentinel));
            Assert.True(File.Exists(marker));

            var envTable = ModuleEnvironment.Load(projectDir, TazelEnvsFile.FileName);
            Assert.NotNull(envTable);
            Assert.Equal("env-ok", envTable!.Get("PROBE"));
            Assert.False(File.Exists(sentinel));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", previousPath);
        }
    }
}

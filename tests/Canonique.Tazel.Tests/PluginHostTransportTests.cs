// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.PluginHost;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>The worker as a process of this machine: what it is given, and what is left of it, with a shell as the worker.</summary>
public sealed class PluginHostTransportTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static void SkipWithoutShell() => Assert.SkipWhen(OperatingSystem.IsWindows(), "needs a POSIX shell");

    [Fact]
    public async Task TheWorkerGetsNothingOfTheUsersEnvironmentAndADirectoryThatGoesWithIt()
    {
        SkipWithoutShell();
        var transport = ProcessPluginHostTransport.Start(["/bin/sh", "-c", "/usr/bin/env; echo \"cwd=$(pwd -P)\"; echo why >&2; exit 3"]);
        Dictionary<string, string> environment;
        await using (transport)
        {
            using var reader = new StreamReader(transport.Output);
            environment = (await reader.ReadToEndAsync(Cancel)).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Split('=', 2)).ToDictionary(pair => pair[0], pair => pair[1], StringComparer.Ordinal);
            Assert.Equal(3, await transport.Exited.WaitAsync(Cancel));
        }

        Assert.Equal("why", transport.Diagnostics);
        Assert.False(environment.ContainsKey("USER"));
        Assert.Equal(environment["HOME"], environment["TMPDIR"]);
        Assert.EndsWith(Path.GetFileName(environment["TMPDIR"]), environment["cwd"], StringComparison.Ordinal);
        Assert.StartsWith("tazel-plugin-host-", Path.GetFileName(environment["TMPDIR"]), StringComparison.Ordinal);
        Assert.False(Directory.Exists(environment["TMPDIR"]));
    }

    [Fact]
    public async Task KillEndsAWorkerThatDoesNot()
    {
        SkipWithoutShell();
        await using var transport = ProcessPluginHostTransport.Start(["/bin/sh", "-c", "exec sleep 60"]);
        Assert.False(transport.Exited.IsCompleted);

        transport.Kill();

        Assert.NotEqual(0, await transport.Exited.WaitAsync(TimeSpan.FromSeconds(20), Cancel));
        transport.Kill();
    }

    [Fact]
    public void AProgramThatCannotBeStartedIsAPluginError()
    {
        var missing = Path.Combine(Path.GetTempPath(), "tazel-no-such-worker-" + Guid.NewGuid().ToString("N"));

        var error = Assert.Throws<PluginHostException>(() => ProcessPluginHostTransport.Start([missing]));

        Assert.StartsWith("tazel-plugin-host could not be started: ", error.Message, StringComparison.Ordinal);
    }
}

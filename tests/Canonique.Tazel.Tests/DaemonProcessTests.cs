// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>The program and its daemon as processes of their own, as a user starts them.</summary>
public sealed class DaemonProcessTests : IAsyncLifetime
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private readonly string _directory = Directory.CreateTempSubdirectory("tzp").FullName;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await File.WriteAllTextAsync(Path.Combine(_directory, "MODULE.csx"), """
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "com.example", Name = "demo", Version = "1.0.0", License = "MIT" });
            """, Cancel);
        await File.WriteAllTextAsync(Path.Combine(_directory, "BUILD.csx"), """
            using System;
            using Canonique.Tazel.Dsl.Build.Prelude;
            if (Environment.GetEnvironmentVariable("DEMO_BREAK") is { } why) throw new InvalidOperationException(why);
            """, Cancel);
    }

    public async ValueTask DisposeAsync()
    {
        await RunAsync([], "dotnet", "daemon", "kill");
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task TheDaemonLetsGoOfThePipeAndAnswersLikeTheProgram()
    {
        // The output is a pipe: it only ends when nobody holds its other end, the daemon included.
        var (started, startStatus) = await RunAsync([], "dotnet", "daemon", "start");
        Assert.Equal(0, startStatus);
        Assert.Contains("daemon started", started, StringComparison.Ordinal);

        var off = new Dictionary<string, string> { ["TAZEL_DAEMON"] = "off" };
        Assert.Equal(await RunAsync(off, "query", "//..."), await RunAsync([], "query", "//..."));

        // The variable reaches project files in the daemon, and is gone with the command that had it.
        var broken = new Dictionary<string, string> { ["DEMO_BREAK"] = "the client says so" };
        var (error, errorStatus) = await RunAsync(broken, "build", "//...");
        Assert.Equal(1, errorStatus);
        Assert.Contains("the client says so", error, StringComparison.Ordinal);
        Assert.Equal(0, (await RunAsync([], "build", "//...")).Status);

        var (log, _) = await RunAsync([], "log", "daemon");
        Assert.Contains("running: true", log, StringComparison.Ordinal);
        Assert.Equal(0, (await RunAsync([], "dotnet", "daemon", "terminate")).Status);
    }

    [Fact]
    public async Task TheFirstCommandStartsItAndSaysSoOnce()
    {
        // Two at once, and one of them starts it.
        var both = await Task.WhenAll(RunAsync([], "query", "//..."), RunAsync([], "query", "//..."));
        Assert.All(both, ran => Assert.Equal(0, ran.Status));
        Assert.Single(both, ran => ran.Output.Contains("a daemon now runs in the background", StringComparison.Ordinal));
        Assert.Contains("running: true", (await RunAsync([], "log", "daemon")).Output, StringComparison.Ordinal);

        Assert.Equal(0, (await RunAsync([], "dotnet", "daemon", "terminate")).Status);
        var (again, status) = await RunAsync([], "query", "//...");
        Assert.Equal(0, status);
        Assert.DoesNotContain("daemon", again, StringComparison.Ordinal);
        Assert.Contains("running: true", (await RunAsync([], "log", "daemon")).Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ItIsNotStartedInCIOrWhenTheUserSaysNo()
    {
        Assert.Equal(0, (await RunAsync(new() { ["CI"] = "true" }, "query", "//...")).Status);
        Assert.Contains("running: false", (await RunAsync([], "log", "daemon")).Output, StringComparison.Ordinal);

        Assert.Equal(0, (await RunAsync([], "options", "update", "start-daemon", "false", "--user", "--create")).Status);
        Assert.Equal(0, (await RunAsync([], "query", "//...")).Status);
        Assert.Contains("running: false", (await RunAsync([], "log", "daemon")).Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ModeStartBringsTheDaemonUp()
    {
        var start = new Dictionary<string, string> { ["TAZEL_DAEMON"] = "start" };
        Assert.Equal(0, (await RunAsync(start, "query", "//...")).Status);
        Assert.Contains("running: true", (await RunAsync([], "log", "daemon")).Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ZeroIdleMinutesSaysTheDaemonGoesOnUntilEnded()
    {
        var noIdle = new Dictionary<string, string> { ["TAZEL_DAEMON_IDLE_MINUTES"] = "0" };
        var (output, status) = await RunAsync(noIdle, "query", "//...");
        Assert.Equal(0, status);
        Assert.Contains("goes on until it is ended", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheDaemonHoldsNothingElseOfWhoeverStartsIt()
    {
        // A shell may hand on more than the three streams: Git Bash does so on Windows, and 3>&1 does everywhere.
        await using var pipe = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        Assert.Equal(0, (await RunAsync([], "dotnet", "daemon", "start")).Status);
        pipe.DisposeLocalCopyOfClientHandle();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        Assert.Equal(0, await pipe.ReadAsync(new byte[1], limit.Token));
        Assert.Contains("running: true", (await RunAsync([], "log", "daemon")).Output, StringComparison.Ordinal);
    }

    private async Task<(string Output, int Status)> RunAsync(Dictionary<string, string> environment, params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            WorkingDirectory = _directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "tazel.dll"));
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["TAZEL_HOME"] = Path.Combine(_directory, "h");
        start.Environment.Remove("TAZEL_DAEMON");
        start.Environment.Remove("CI");
        foreach (var (name, value) in environment)
        {
            start.Environment[name] = value;
        }

        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        limit.CancelAfter(Patience);
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(limit.Token);
            var errors = process.StandardError.ReadToEndAsync(limit.Token);
            var text = await output + await errors;
            await process.WaitForExitAsync(limit.Token);
            return (text, process.ExitCode);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
    }
}

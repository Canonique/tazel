// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>What a build and a test run say when Ctrl+C stops them in the middle.</summary>
public sealed class StoppedBuildTests
{
    private const string Waits = """
        using System.IO;
        using System.Threading;
        using System.Threading.Tasks;
        using Canonique.Tazel.Dsl.Build.Prelude;
        using Canonique.Tazel.PluginApi.Steps;
        Step.Declare("waits", new()
        {
            Outputs = ["never.txt"],
            Run = async (step, cancel) =>
            {
                File.WriteAllText(Path.Combine(step.ModuleRoot, "started"), "");
                await Task.Delay(Timeout.Infinite, cancel);
            },
        });
        """;

    [Theory(Timeout = 60_000)]
    [InlineData("build", "//...")]
    [InlineData("build", "//...", "--mode=debug,release")]
    public async Task ABuildThatIsStoppedDidNotFail(params string[] arguments)
    {
        using var module = new TemporaryModule().Write("MODULE.csx", TemporaryModule.ModuleFile).Write("BUILD.csx", Waits);

        var (status, said) = await StopAsync(module, TestContext.Current.CancellationToken, arguments);

        Assert.Equal(130, status);
        Assert.Contains("stopped", said, StringComparison.Ordinal);
        Assert.DoesNotContain("failed", said, StringComparison.OrdinalIgnoreCase);
    }

    [Fact(Timeout = 60_000)]
    public async Task ATestThatIsStoppedDidNotFail()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the test program uses sleep()");
        Assert.SkipWhen(Host.Which("clang") is null && Host.Which("gcc") is null, "no C compiler on PATH");
        using var module = new TemporaryModule().Write("MODULE.csx", TemporaryModule.ModuleFile);
        module.Write("BUILD.csx", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.Test("sleeps", new() { Sources = ["sleeps.c"] });
            """);
        module.Write("sleeps.c", $$"""
            #include <stdio.h>
            #include <unistd.h>
            int main(void) { fclose(fopen("{{Path.Combine(module.Root, "started")}}", "w")); sleep(60); return 0; }
            """);

        var (status, said) = await StopAsync(module, TestContext.Current.CancellationToken, "test", "//...");

        Assert.Equal(130, status);
        Assert.Contains("stopped", said, StringComparison.Ordinal);
    }

    // Runs the command, and stops it as soon as what it runs has made the file "started".
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2025:Do not pass 'IDisposable' instances into unawaited tasks",
        Justification = "The command is awaited before what it uses is disposed.")]
    private static async Task<(int Status, string Said)> StopAsync(
        TemporaryModule module, CancellationToken cancel, params string[] arguments)
    {
        using var output = new StringWriter();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var run = Program.RunAsync(["--color", "never", .. arguments], module.Root, output, stop.Token);
        while (!File.Exists(Path.Combine(module.Root, "started")) && !run.IsCompleted)
        {
            await Task.Delay(20, cancel);
        }

        await stop.CancelAsync();
        var status = await run;
        return (status, output.ToString());
    }
}

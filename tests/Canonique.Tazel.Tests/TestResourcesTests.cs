// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>A test's <c>Resources</c> and the local pool of <c>--local-resources</c>.</summary>
public sealed class TestResourcesTests
{
    private static ResourcePool Pool(params (string Name, long Amount)[] limits) =>
        new(Array.ConvertAll(limits, limit => new ResourceLimit(limit.Name, limit.Amount, "test")));

    [Fact]
    public void ANeedTakesOneCpuByDefaultAndItsDeclaredResources()
    {
        Assert.Equal([("CPU", 1L)], ResourcePool.Amounts(new ResourceNeeds()));
        Assert.Equal([("CPU", 2L), ("Memory", 512L << 20), ("GPU", 1L), ("License.X", 3L)],
            ResourcePool.Amounts(new ResourceNeeds { Cpus = 2, Memory = 512L.Mebibytes(), Custom = new() { ["License.X"] = 3, ["GPU"] = 1 } }));
    }

    [Fact]
    public void MoreThanTheWholeLimitIsSaid()
    {
        var pool = Pool(("CPU", 4), ("Memory", 1L << 30), ("GPU", 1));
        Assert.Null(pool.TooMuch(new ResourceNeeds { Cpus = 4, Memory = 1L.Gibibytes() }));
        Assert.Equal("CPU=8, more than the whole limit 4", pool.TooMuch(new ResourceNeeds { Cpus = 8 }));
        Assert.Equal("GPU=2, more than the whole limit 1", pool.TooMuch(new ResourceNeeds { Custom = new() { ["GPU"] = 2 } }));
        // A resource without a limit is unlimited.
        Assert.Null(pool.TooMuch(new ResourceNeeds { Custom = new() { ["Device"] = 99 } }));
    }

    [Fact]
    public async Task ATestWaitsUntilWhatItNeedsIsFree()
    {
        var pool = Pool(("CPU", 4), ("GPU", 1));
        var gpu = new ResourceNeeds { Custom = new() { ["GPU"] = 1 } };
        await pool.AcquireAsync(gpu, TestContext.Current.CancellationToken);
        await pool.AcquireAsync(new ResourceNeeds { Cpus = 2 }, TestContext.Current.CancellationToken);

        var second = pool.AcquireAsync(gpu, TestContext.Current.CancellationToken);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.False(second.IsCompleted);

        pool.Release(gpu);
        await second.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        // Three CPUs are held now; two more must wait, and a cancelled wait ends.
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pool.AcquireAsync(new ResourceNeeds { Cpus = 2 }, cancel.Token));
    }

    private const string Build = """
        using Canonique.Tazel.Dsl.Build.Prelude;
        using Canonique.Tazel.Dsl.Common;
        CC.Test("big_test", new() { Sources = ["pass.c"], Resources = new() { Cpus = 2, Memory = 64L.Mebibytes() } });
        CC.Test("gpu_test", new() { Sources = ["pass.c"], Resources = new() { Custom = new() { ["GPU"] = 2 } } });
        """;

    [Fact]
    public async Task ABuildRefusesATestThatNeedsMoreThanTheLimitBeforeItStarts()
    {
        Assert.SkipWhen(Host.Which("clang") is null && Host.Which("gcc") is null && Host.Which("zig") is null, "no C compiler");
        using var module = new TemporaryModule().Write("MODULE.csx", TemporaryModule.ModuleFile).Write("BUILD.csx", Build)
            .Write("pass.c", "int main(void) { return 0; }\n");

        var (status, output) = await module.TazelAsync(".", "test", "//...", "--local-resources", "CPU=2,GPU=2");
        Assert.True(status == 0, output);
        Assert.Contains("2 tests passed", output, StringComparison.Ordinal);

        (status, output) = await module.TazelAsync(".", "test", "//...", "--local-resources", "GPU=1");
        Assert.True(status != 0, output);
        Assert.Contains("//:gpu_test needs GPU=2, more than the whole limit 1", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Compiling", output, StringComparison.Ordinal);

        (status, output) = await module.TazelAsync(".", "test", "//:big_test", "--local-resources", "Memory=32M");
        Assert.True(status != 0, output);
        Assert.Contains("needs Memory=67108864, more than the whole limit 33554432", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Resources = new() { Cpus = 0 }", "Resources.Cpus is at least 1")]
    [InlineData("Resources = new() { Custom = new() { [\"CPU\"] = 1 } }", "cannot name CPU")]
    [InlineData("Resources = new() { Custom = new() { [\"9x\"] = 1 } }", "is not a resource name")]
    [InlineData("Resources = new() { Custom = new() { [\"GPU\"] = 0 } }", "Resources.Custom[\"GPU\"] is at least 1")]
    public async Task BadResourcesAreRefused(string resources, string message)
    {
        using var module = new TemporaryModule().Write("MODULE.csx", TemporaryModule.ModuleFile)
            .Write("BUILD.csx", $$"""
                using Canonique.Tazel.Dsl.Build.Prelude;
                CC.Test("t_test", new() { Sources = ["t.c"], {{resources}} });
                """)
            .Write("t.c", "int main(void) { return 0; }\n");
        var (status, output) = await module.TazelAsync(".", "query", "//...");
        Assert.True(status != 0, output);
        Assert.Contains(message, output, StringComparison.Ordinal);
    }
}

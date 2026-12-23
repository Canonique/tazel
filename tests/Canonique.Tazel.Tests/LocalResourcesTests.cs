// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Options;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary><c>--local-resources</c> and <c>local-resources</c> of <c>tazel_options.txt</c> (CLI.md).</summary>
public sealed class LocalResourcesTests
{
    private static readonly HostResources Host = new(16, 8, 32L << 30);

    private static long Of(string entry) => LocalResources.Evaluate(LocalResources.Parse(entry, "test"), Host);

    [Theory]
    [InlineData("CPU=4", 4)]
    [InlineData("CPU=2.5", 2)]
    [InlineData("CPU=host-cpus", 16)]
    [InlineData("CPU=host-cpus-1", 15)]
    [InlineData("CPU=host-cpus*0.5", 8)]
    [InlineData("CPU=host-cores", 8)]
    [InlineData("Memory=48G", 48L << 30)]
    [InlineData("Memory=512M", 512L << 20)]
    [InlineData("Memory=host-ram*0.5", 16L << 30)]
    [InlineData("Memory=host-ram-1024", (32L << 30) - 1024)]
    [InlineData("GPU=2", 2)]
    [InlineData("License.IntelCompiler=4", 4)]
    [InlineData("Device_Android=1*3", 3)]
    [InlineData("GPU=4-1", 3)]
    public void AValueComesToAnAmount(string entry, long amount) => Assert.Equal(amount, Of(entry));

    [Theory]
    [InlineData("CPU", "is not Name=Value")]
    [InlineData("=4", "is not Name=Value")]
    [InlineData("1GPU=2", "is not a resource name")]
    [InlineData("G-PU=2", "is not a resource name")]
    [InlineData("CPU=host-ram", "CPU takes a number of processors")]
    [InlineData("Memory=host-cpus", "Memory takes a size")]
    [InlineData("GPU=host-cpus", "GPU takes a number")]
    [InlineData("CPU=host-cpus+1", "CPU takes a number of processors")]
    [InlineData("CPU=host-cpus-x", "a number after -")]
    [InlineData("CPU=four", "not 'four'")]
    [InlineData("Memory=48GB", "not '48GB'")]
    [InlineData("CPU=host-cpus-", "a number after -")]
    public void BadEntriesAreRefused(string entry, string message) =>
        Assert.Contains(message, Assert.Throws<FormatException>(() => LocalResources.Parse(entry, "test")).Message, StringComparison.Ordinal);

    [Fact]
    public void NamesAreCaseSensitive()
    {
        // cpu is not CPU: it is a resource of its own, which takes a plain number.
        Assert.Equal(2, Of("cpu=2"));
        Assert.Throws<FormatException>(() => LocalResources.Parse("cpu=host-cpus", "test"));
    }

    [Fact]
    public void AnAmountBelowOneIsRefusedWhereItIsResolved()
    {
        var entry = LocalResources.Parse("CPU=host-cpus-16", "--local-resources");
        var error = Assert.Throws<FormatException>(() => LocalResources.Evaluate(entry, Host));
        Assert.Contains("--local-resources: CPU=host-cpus-16 comes to 0", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheLastOfANameWinsAfterTheDefaults()
    {
        var limits = LocalResources.Resolve(
            [LocalResources.Parse("CPU=host-cpus-1", "tazel_options.txt:1"), LocalResources.Parse("GPU=2", "tazel_options.txt:1")],
            [LocalResources.Parse("GPU=4", "--local-resources"), LocalResources.Parse("Memory=8G", "--local-resources")],
            Host);
        Assert.Equal(["CPU", "Memory", "GPU"], limits.Select(limit => limit.Name));
        Assert.Equal([15L, 8L << 30, 4L], limits.Select(limit => limit.Amount));
        Assert.Equal("host-cpus-1, tazel_options.txt:1; host-cpus = 16", limits[0].Origin);
        Assert.Equal("4, --local-resources", limits[2].Origin);

        var shares = LocalResources.Resolve(
            [LocalResources.Parse("CPU=host-cores", "a"), LocalResources.Parse("Memory=host-ram*0.5", "b")], [], Host);
        Assert.Equal(["host-cores, a; host-cores = 8", $"host-ram*0.5, b; host-ram = {32L << 30} bytes"], shares.Select(limit => limit.Origin));
        var huge = LocalResources.Parse("GPU=1", "c") with { Value = "99999999999999999999" };
        Assert.Contains("a resource needs at least 1", Assert.Throws<FormatException>(() => LocalResources.Evaluate(huge, Host)).Message, StringComparison.Ordinal);

        var defaults = LocalResources.Resolve([], [], Host);
        Assert.Equal([16L, (long)Math.Floor((32L << 30) * 0.67)], defaults.Select(limit => limit.Amount));
        Assert.StartsWith("host-cpus, default", defaults[0].Origin, StringComparison.Ordinal);
    }

    [Fact]
    public void ThisMachineIsRead()
    {
        var host = HostResources.Current;
        Assert.Equal(Environment.ProcessorCount, host.Cpus);
        Assert.InRange(host.Cores, 1, host.Cpus);
        Assert.True(host.Ram > 0);
    }

    [Fact]
    public void TheCommandLineTakesListsAndRepeats()
    {
        var command = Assert.IsType<BuildCommand>(CommandLine.Parse(
            ["build", "//...", "--local-resources", "CPU=4,Memory=8G", "--local-resources=GPU=1"]));
        Assert.Equal(["CPU=4", "Memory=8G", "GPU=1"], command.Flags.LocalResources.Select(r => $"{r.Name}={r.Value}"));
        Assert.Equal("--local-resources", command.Flags.LocalResources[0].Source);
        Assert.IsType<DumpCommand>(CommandLine.Parse(["dump", "--local-resources", "CPU=2"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", "//...", "--local-resources", "CPU=host-ram"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["clean", "--local-resources", "CPU=2"]));
    }

    [Fact]
    public void TheOptionsFileTakesAList()
    {
        var options = TazelOptionsFile.Parse("local-resources: [ \"CPU=host-cpus-1\" 'Memory=host-ram*0.5' ];");
        Assert.Equal(["CPU=host-cpus-1", "Memory=host-ram*0.5"], options.LocalResources.Select(r => $"{r.Name}={r.Value}"));
        Assert.Equal("tazel_options.txt:1", options.LocalResources[0].Source);
        var error = Assert.Throws<TazelOptionsException>(() => TazelOptionsFile.Parse("local-resources: [ \"CPU=lots\" ];"));
        Assert.Contains("CPU takes a number of processors", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ABuildRefusesALimitBelowOne()
    {
        using var module = new TemporaryModule().Write("MODULE.csx", TemporaryModule.ModuleFile).Write("BUILD.csx", "");
        var (status, output) = await module.TazelAsync(".", "build", "//...", "--local-resources", "CPU=host-cpus-100000");
        Assert.True(status != 0, output);
        Assert.Contains("CPU=host-cpus-100000 comes to", output, StringComparison.Ordinal);

        (status, output) = await module.TazelAsync(".", "options", "get", "local-resources");
        Assert.True(status == 0, output);
        Assert.Contains("local-resources: none (default)", output, StringComparison.Ordinal);
    }
}

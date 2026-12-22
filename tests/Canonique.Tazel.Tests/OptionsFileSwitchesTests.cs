// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Dsl.Configuration;
using Canonique.Tazel.Dsl.Options;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary><c>--nouser-options</c>, <c>--noproject-options</c> and <c>--nooptions</c>.</summary>
[Collection(nameof(TazelHomeCollection))]
public sealed class OptionsFileSwitchesTests
{
    [Fact]
    public void TheSwitchesAreReadForEveryCommand()
    {
        Assert.Equal(SkippedOptions.None, CommandLine.Parse(["build", "//..."]).SkippedOptions);
        Assert.Equal(SkippedOptions.User, CommandLine.Parse(["build", "//...", "--nouser-options"]).SkippedOptions);
        Assert.Equal(SkippedOptions.Project, CommandLine.Parse(["options", "get", "platform", "--noproject-options"]).SkippedOptions);
        Assert.Equal(SkippedOptions.All, CommandLine.Parse(["version", "--nouser-options", "--noproject-options"]).SkippedOptions);
        Assert.Equal(SkippedOptions.All, CommandLine.Parse(["clean", "--nooptions"]).SkippedOptions);
    }

    private sealed class Home : IDisposable
    {
        private readonly string? _was = Environment.GetEnvironmentVariable(TazelHome.Variable);

        public Home(string value) => Environment.SetEnvironmentVariable(TazelHome.Variable, value);

        public void Dispose() => Environment.SetEnvironmentVariable(TazelHome.Variable, _was);
    }

    [Fact]
    public async Task EachSwitchLeavesItsLayersUnread()
    {
        using var tree = new TemporaryModule()
            .Write("mod/MODULE.csx", TemporaryModule.ModuleFile)
            .Write("home/User/tazel_options.txt", "microvm-cpus: 3; microvm-memory: 300;")
            .Write("mod/tazel_options.txt", "microvm-cpus: 5;");
        using var home = new Home(Path.Combine(tree.Root, "home"));

        var (status, output) = await tree.TazelAsync("mod", "options", "get", "microvm-cpus");
        Assert.True(status == 0, output);
        Assert.Contains("microvm-cpus: 5 (", output, StringComparison.Ordinal);

        (_, output) = await tree.TazelAsync("mod", "options", "get", "microvm-cpus", "--noproject-options");
        Assert.Contains("microvm-cpus: 3 (", output, StringComparison.Ordinal);

        (_, output) = await tree.TazelAsync("mod", "options", "get", "microvm-memory", "--nouser-options");
        Assert.Contains("microvm-memory: auto (default)", output, StringComparison.Ordinal);
        (_, output) = await tree.TazelAsync("mod", "options", "get", "microvm-cpus", "--nouser-options");
        Assert.Contains("microvm-cpus: 5 (", output, StringComparison.Ordinal);

        (_, output) = await tree.TazelAsync("mod", "options", "get", "microvm-cpus", "--nooptions");
        Assert.Contains("microvm-cpus: auto (default)", output, StringComparison.Ordinal);

        // The switch holds for its own command alone.
        (_, output) = await tree.TazelAsync("mod", "options", "get", "microvm-cpus");
        Assert.Contains("microvm-cpus: 5 (", output, StringComparison.Ordinal);
        Assert.Equal(SkippedOptions.None, TazelOptionsFile.Skipped);
    }
}

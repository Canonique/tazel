// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>The names options had before 0.8.0 still work, with a warning, until Tazel 1.0.0.</summary>
public sealed class CliRenamedOptionsTests
{
    [Fact]
    public void NewNamesParseWithoutWarnings()
    {
        var build = Assert.IsType<BuildCommand>(CommandLine.Parse(
            ["build", "--nocache", "--noremote", "--nofeature=lto,pic", "--remote-download-outputs", "all"]));
        Assert.True(build.Flags.NoCache);
        Assert.True(build.Flags.NoRemote);
        Assert.Equal(["lto", "pic"], build.Flags.FeaturesOff);
        Assert.Equal(RemoteDownload.All, build.Flags.RemoteDownload);
        Assert.Empty(build.Warnings);
    }

    [Fact]
    public void OldNamesParseAsTheNewOnesAndWarnOnce()
    {
        var build = Assert.IsType<BuildCommand>(CommandLine.Parse(
            ["build", "--no-cache", "--no-remote", "--no-feature", "lto", "--no-feature:pic", "--remote-download=all"]));
        Assert.True(build.Flags.NoCache);
        Assert.True(build.Flags.NoRemote);
        Assert.Equal(["lto", "pic"], build.Flags.FeaturesOff);
        Assert.Equal(RemoteDownload.All, build.Flags.RemoteDownload);
        Assert.Equal(
            [
                "--no-cache is deprecated and is removed in Tazel 1.0.0; use --nocache",
                "--no-remote is deprecated and is removed in Tazel 1.0.0; use --noremote",
                "--no-feature is deprecated and is removed in Tazel 1.0.0; use --nofeature",
                "--remote-download is deprecated and is removed in Tazel 1.0.0; use --remote-download-outputs",
            ],
            build.Warnings);
    }

    [Fact]
    public void OldNamesKeepTheScopeAndChecksOfTheNewOnes()
    {
        Assert.Contains("--no-cache is not an option of tazel clean",
            Assert.Throws<CommandLineException>(() => CommandLine.Parse(["clean", "--no-cache"])).Message);
        Assert.Contains("--no-cache takes no value",
            Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", "--no-cache=yes"])).Message);
        Assert.Contains("--noremote cannot be used with --remote-cache",
            Assert.Throws<CommandLineException>(() => CommandLine.Parse(
                ["build", "--no-remote", "--remote-cache", "grpcs://cache.example"])).Message);
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", "--remote-download=everything"]));
    }

    [Fact]
    public void UnknownOptionsSuggestOnlyTheNewNames()
    {
        var error = Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", "--nocach"]));
        Assert.Contains("did you mean --nocache?", error.Message);
    }

    [Fact]
    public async Task TheWarningIsPrintedAndTheCommandStillRuns()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tazel-renamed-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var output = new StringWriter();
            var status = await Program.RunAsync(["--color", "never", "build", "--help", "--no-cache"], dir, output,
                TestContext.Current.CancellationToken);
            Assert.Equal(0, status);
            Assert.Contains("warning: --no-cache is deprecated and is removed in Tazel 1.0.0; use --nocache", output.ToString());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void RenamedCommandsAndIgnoreVerbsWarnUntil100AndStillParse()
    {
        // Canonical new names produce no warnings.
        Assert.Empty(CommandLine.Parse(["mod", "verify"]).Warnings);
        Assert.Empty(CommandLine.Parse(["plugin", "trusted"]).Warnings);
        Assert.Empty(CommandLine.Parse(["ignore", "new", "--from=.gitignore"]).Warnings);
        Assert.Empty(CommandLine.Parse(["ignore", "delete", "*.o"]).Warnings);
        Assert.Empty(CommandLine.Parse(["ignore", "why", "build/app.o"]).Warnings);
        Assert.Empty(CommandLine.Parse(["ignore", "validate", ".tazelignore"]).Warnings);

        // Deprecated aliases parse identically and warn until 1.0.0.
        var oldMod = Assert.IsType<ModulesCommand>(CommandLine.Parse(["modules", "verify"]));
        Assert.Single(oldMod.Warnings, w => w.Contains("tazel modules is deprecated", StringComparison.Ordinal) && w.Contains("tazel mod", StringComparison.Ordinal));

        var oldPlugin = Assert.IsType<PluginsCommand>(CommandLine.Parse(["plugins", "trusted"]));
        Assert.Single(oldPlugin.Warnings, w => w.Contains("tazel plugins is deprecated", StringComparison.Ordinal) && w.Contains("tazel plugin", StringComparison.Ordinal));

        var oldCreate = Assert.IsType<IgnoreCommand>(CommandLine.Parse(["ignore", "create-from", ".gitignore"]));
        Assert.Equal(("new", ".gitignore"), (oldCreate.Action, oldCreate.Argument));
        Assert.Single(oldCreate.Warnings, w => w.Contains("tazel ignore create-from is deprecated", StringComparison.Ordinal));

        var oldDel = Assert.IsType<IgnoreCommand>(CommandLine.Parse(["ignore", "del", "*.o"]));
        Assert.Equal(("delete", "*.o"), (oldDel.Action, oldDel.Argument));
        Assert.Single(oldDel.Warnings, w => w.Contains("tazel ignore del is deprecated", StringComparison.Ordinal));

        // Validation errors on new --from / bad ignore invocations.
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["ignore", "new"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["ignore", "validate", "--from=.gitignore"]));
        Assert.Contains("did you mean validate?", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["ignore", "validat"])).Message, StringComparison.Ordinal);

        // Help resolves old command names to the new topics.
        Assert.Contains("tazel mod", Help.Text("modules", HelpLength.Short), StringComparison.Ordinal);
        Assert.Contains("tazel plugin", Help.Text("plugins", HelpLength.Short), StringComparison.Ordinal);
    }
}

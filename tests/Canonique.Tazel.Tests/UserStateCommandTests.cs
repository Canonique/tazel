// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading.Tasks;
using Canonique.Tazel.Dsl.Configuration;
using Canonique.Tazel.Project;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>
/// Commands that work on the user's own state under TAZEL_HOME: the daemon when none runs, the stored sign-in and the
/// Trash that is emptied after a command. They set TAZEL_HOME, so one at a time.
/// </summary>
[Collection(nameof(TazelHomeCollection))]
public sealed class UserStateCommandTests : IDisposable
{
    private readonly string? _was = Environment.GetEnvironmentVariable(TazelHome.Variable);
    private readonly string? _daemon = Environment.GetEnvironmentVariable("TAZEL_DAEMON_DIR");
    private readonly string _home = Directory.CreateTempSubdirectory("tazel-user-").FullName;
    private readonly TemporaryModule _module = new TemporaryModule().Write("MODULE.csx", TemporaryModule.ModuleFile);

    public UserStateCommandTests()
    {
        Environment.SetEnvironmentVariable(TazelHome.Variable, _home);
        Environment.SetEnvironmentVariable("TAZEL_DAEMON_DIR", null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(TazelHome.Variable, _was);
        Environment.SetEnvironmentVariable("TAZEL_DAEMON_DIR", _daemon);
        _module.Dispose();
        Directory.Delete(_home, recursive: true);
    }

    [Theory]
    [InlineData("terminate")]
    [InlineData("kill")]
    public async Task StoppingADaemonThatDoesNotRunSucceeds(string action)
    {
        var (status, output) = await _module.TazelAsync(".", "dotnet", "daemon", action);

        Assert.True(status == 0, output);
        Assert.Contains("daemon is not running", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SigningOutWhereNobodySignedInSaysSo()
    {
        var (status, output) = await _module.TazelAsync(".", "logout", "--api", "https://tazel.canoniqueapis.com");

        Assert.Equal(0, status);
        Assert.Contains("not signed in to https://", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task APluginCommandWithoutATokenNamesTheSignInThatHelps()
    {
        var (status, output) = await _module.TazelAsync(".", "plugin", "yank", "--reason", "broken", "com.example.demo@1.0.0");

        Assert.NotEqual(0, status);
        Assert.Contains("run `tazel login --api https://tazel.canoniqueapis.com`", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AfterACommandOldTrashIsEmptiedByTheUsersOwnAge()
    {
        Directory.CreateDirectory(Path.Combine(_home, "User"));
        await File.WriteAllTextAsync(Path.Combine(_home, "User", "tazel_options.txt"), "trash-max-age: 0;\n", TestContext.Current.CancellationToken);
        _module.Write(".tazel/out/lib/a.o", "object code");
        var (expunged, said) = await _module.TazelAsync(".", "clean", "--expunge");
        Assert.True(expunged == 0, said);
        Assert.Single(Trash.List());

        var (status, output) = await _module.TazelAsync(".", "fetch");

        Assert.True(status == 0, output);
        Assert.Contains("removed 1 old entries from the Trash (", output, StringComparison.Ordinal);
        Assert.Empty(Trash.List());
    }

    [Fact]
    public async Task ATrashThatCannotBeEmptiedDoesNotFailTheCommand()
    {
        Directory.CreateDirectory(Path.Combine(_home, "Projects"));
        Directory.CreateDirectory(Path.Combine(_home, Trash.CollectStamp));

        var (status, output) = await _module.TazelAsync(".", "fetch");

        Assert.True(status == 0, output);
        Assert.Contains("the automatic Trash GC did not run: ", output, StringComparison.Ordinal);
    }
}

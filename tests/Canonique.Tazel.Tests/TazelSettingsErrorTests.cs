// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Configuration;
using Canonique.Tazel.Dsl.Options;
using Canonique.Tazel.Dsl.Settings;
using Canonique.Tazel.FermeDeCompilation.Server;
using Canonique.Tazel.Output;
using Canonique.Tazel.Project;
using Canonique.Tazel.Worker;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>Which settings file decides, and what Tazel says when one cannot be read.</summary>
[Collection("environment")]
public sealed class TazelSettingsErrorTests : IDisposable
{
    private static readonly OutputOptions Plain = new(When.Never, When.Never, Quiet: false, MessageFormat.ScriptFriendlyStdio);

    private readonly TemporaryModule _module = new();
    private readonly string _home;
    private readonly EnvironmentVariable _variable;
    private readonly StringWriter _said = new();
    private readonly Reporter _reporter;

    public TazelSettingsErrorTests()
    {
        _home = Path.Combine(_module.Root, "home");
        _variable = new EnvironmentVariable("TAZEL_HOME", _home);
        _module.Write("MODULE.csx", TemporaryModule.ModuleFile);
        _reporter = new Reporter(MessageFormat.ScriptFriendlyStdio, _said, When.Never, quiet: false, When.Never);
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private SettingsCommands Commands => new(_reporter, _module.Root);

    public void Dispose()
    {
        _reporter.Dispose();
        _said.Dispose();
        _variable.Dispose();
        _module.Dispose();
    }

    [Fact]
    public async Task AnOldFileOfAProjectGivesItsEnvironmentBeforeTheNewFileOfTheUser()
    {
        _module.Write("home/User/tazel_settings.txt", "[SetEnvironment]\nWho=\"user\"\nOnlyNew=\"new\"\n");
        _module.Write("tazel_envs.txt", "Who: \"project\";\nOnlyOld: \"old\";\n");
        _module.Write("one.c", "\n");
        _module.Write("BUILD.csx", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            using Canonique.Tazel.Dsl.Environment;
            CC.StaticLibrary("lib", new() { Sources = ["one.c"], CompilerOptions = ["-DWHO=" + GetEnvironment.From("Who")] });
            """);
        var graph = ActionGraph.Open(Path.Combine(_module.Root, ".tazel"), new Digests());

        var (values, command) = await PlanAsync(graph);
        Assert.Equal(["project", "new", "old", null], new[] { "Who", "OnlyNew", "OnlyOld", "Neither" }.Select(values.Get));
        Assert.Contains("-DWHO=project", command);

        // In one directory the new file wins, and what it says is planned again.
        _module.Write("tazel_settings.txt", "[SetEnvironment]\nWho=\"settings\"\n");
        graph.Engine.MarkAllInputsUnknown();
        (values, command) = await PlanAsync(graph);
        Assert.Equal("settings", values.Get("Who"));
        Assert.Contains("-DWHO=settings", command);

        File.Delete(Path.Combine(_module.Root, "tazel_envs.txt"));
        (values, command) = await PlanAsync(graph);
        Assert.IsType<SettingsEnvironment>(values);
        Assert.Contains("-DWHO=settings", command);
    }

    private async Task<(Dsl.Environment.IEnvironmentValues Values, IReadOnlyList<string> Command)> PlanAsync(ActionGraph graph)
    {
        var workspace = await _module.LoadAsync();
        var target = Assert.Single(workspace.Targets.Values);
        var planner = new Planner(workspace, new BuildOptions { Mode = BuildMode.Debug, Platform = Host.Platform }, new ToolchainChooser(workspace, Host.Platform));
        var planned = await graph.PlanAsync(planner, [target], Cancel);
        return (target.Module.Environment!, planned[0].Products.Main!.Prerequisites[0].Command);
    }

    [Fact]
    public void WhatADependencySaysInItsOwnFileIsOfItsOwnDirectory()
    {
        _module.Write("dependency/tazel_settings.txt", "[SetEnvironment]\nWho=\"dependency\"\n");
        var values = SettingsEnvironment.Load(Path.Combine(_module.Root, "dependency"), inherit: false)!;
        Assert.Equal("dependency", values.Get("Who"));
        Assert.Equal(LayerKind.Local, values.LayerOf("Who")!.Kind);
        Assert.Null(values.LayerOf("Other"));
    }

    [Fact]
    public async Task ASettingsFileThatCannotBeReadIsAnErrorWithItsLine()
    {
        _module.Write("tazel_settings.txt", "[Sandbox]\nEnabled=true\n");
        foreach (var arguments in new string[][] { ["build"], ["settings", "validate"] })
        {
            var (code, output) = await _module.TazelAsync(".", arguments);
            Assert.Equal(1, code);
            Assert.Contains("tazel_settings.txt:2", output, StringComparison.Ordinal);
        }

        // What reads no settings still works.
        Assert.Equal(0, (await _module.TazelAsync(".", "version")).Status);
        var error = await Assert.ThrowsAsync<ProjectException>(() => _module.LoadAsync());
        Assert.IsType<TazelSettingsException>(error.InnerException);
    }

    [Fact]
    public void TheSandboxIsOnWhenAnyFileAsksForIt()
    {
        _module.Write("home/User/tazel_settings.txt", "[Sandbox]\nEnabled=True\n");
        _module.Write("tazel_options.txt", "sandboxing-with-microvm: false;\n");
        var layered = TazelOptionsFile.Layered(_module.Root);
        Assert.True(layered.Options.SandboxingWithMicroVM);
        Assert.Equal(Path.Combine(_home, "User", TazelSettings.FileName), layered.SandboxFile);
    }

    [Fact]
    public void AHomeThatIsNoAbsolutePathIsRefusedWhereItIsNeeded()
    {
        _module.Write("tazel_settings.txt", "[Compilation]\nSourceDigests=True\n");
        using var relative = new EnvironmentVariable("TAZEL_HOME", "relative");
        foreach (var command in new SettingsCommand[]
        {
            new(Plain, "validate", null, [], null), new(Plain, "get", null, [], LayerKind.User),
            new(Plain, "edit", "Customize", ["Quiet=True"], LayerKind.User), new(Plain, "delete", "Customize", [], LayerKind.User),
        })
        {
            Assert.Contains("TAZEL_HOME", Assert.Throws<CommandLineException>(() => Commands.Run(command)).Message, StringComparison.Ordinal);
        }

        Assert.Throws<TazelSettingsException>(() => Commands.Run(new SettingsCommand(Plain, "get", null, [], null)));
        Assert.Throws<CommandLineException>(() => Commands.RunFerme(new FermeSettingsCommand(Plain, "get", null, [])));
        Assert.Empty(TazelSettingsFile.ReadUserOnly().ShellOutputs);

        // A file that is named needs no home.
        Assert.Equal(0, Commands.Run(new SettingsCommand(Plain, "validate", "tazel_settings.txt", [], null)));
    }

    [Theory]
    [InlineData("Sandbo", "Sandbox")]
    [InlineData("Qqqqqqqqqqqq", null)]
    public void AnUnknownNameIsMetWithTheNearestOneWhenThereIsOne(string name, string? near)
    {
        foreach (var command in new SettingsCommand[]
        {
            new(Plain, "what-is", name, [], null), new(Plain, "get", name, [], null), new(Plain, "edit", name, ["A=1"], null),
        })
        {
            AssertSuggests(near, Assert.Throws<CommandLineException>(() => Commands.Run(command)).Message);
        }

        AssertSuggests(near, Assert.Throws<TazelSettingsException>(() => TazelSettingsFile.Parse($"[{name}]\nA=1\n")).Message);
    }

    [Theory]
    [InlineData("Worke", "Worker")]
    [InlineData("Qqqqqqqqqqqq", null)]
    public void TheFermeIsMetTheSameWay(string name, string? near)
    {
        foreach (var command in new FermeSettingsCommand[]
        {
            new(Plain, "what-is", name, []), new(Plain, "get", name, []), new(Plain, "edit", name, ["A=1"]),
        })
        {
            AssertSuggests(near, Assert.Throws<CommandLineException>(() => Commands.RunFerme(command)).Message);
        }

        AssertSuggests(near, Assert.Throws<TazelSettingsException>(() => FermeSettingsFile.Parse($"[{name}]\nA=1\n")).Message);
    }

    [Theory]
    [InlineData("[Compilation]\nPlatform=linux-amd6\n", "linux-amd64")]
    [InlineData("[Compilation]\nPlatform=qqqqqqqqqqqq\n", null)]
    [InlineData("[Customize]\nMessageLanguage=qqqqqqqqqqqq\n", null)]
    [InlineData("[SetEnvironment]\nA.GetShellOutput=Qqqqqqqq\n", null)]
    public void AnUnknownValueIsMetTheSameWay(string text, string? near) =>
        AssertSuggests(near, Assert.Throws<TazelSettingsException>(() => TazelSettingsFile.Parse(text)).Message);

    [Theory]
    [InlineData("[Worker]\nSlot=1\n", "Slots")]
    [InlineData("[Worker]\nQqqqqqqqqqqq=1\n", null)]
    public void AnUnknownSettingOfTheFermeIsMetTheSameWay(string text, string? near) =>
        AssertSuggests(near, Assert.Throws<TazelSettingsException>(() => FermeSettingsFile.Parse(text)).Message);

    [Fact]
    public void AnUnknownActionIsMetTheSameWay()
    {
        foreach (var words in new string[][] { ["settings"], ["ferme", "settings"] })
        {
            AssertSuggests(null, Assert.Throws<CommandLineException>(() => CommandLine.Parse([.. words, "qqqqqqqqqqqq"])).Message);
            Assert.Throws<CommandLineException>(() => CommandLine.Parse([.. words, "--properties=A=1"]));
        }
    }

    private static void AssertSuggests(string? near, string message)
    {
        if (near is null)
        {
            Assert.DoesNotContain("did you mean", message, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains("did you mean", message, StringComparison.Ordinal);
            Assert.Contains(near, message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void WithoutAFileTheFermeHasItsDefaults()
    {
        Assert.Equal(0, Commands.RunFerme(new FermeSettingsCommand(Plain, "get", "Worker", [])));
        Assert.Equal(0, Commands.RunFerme(new FermeSettingsCommand(Plain, "get", "Worker.Properties", [])));
        Assert.Contains("Worker.Slots: Auto (default)", _said.ToString(), StringComparison.Ordinal);
        Assert.Contains("[Worker.Properties]: (empty)", _said.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnEditWaitsForTheOneBeforeIt()
    {
        var file = Path.Combine(_module.Root, TazelSettings.FileName);
        var name = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(file)))[..16];
        var locks = Directory.CreateDirectory(Path.Combine(_home, "Locks")).FullName;
        Task<int> edit;
        await using (new FileStream(Path.Combine(locks, $"settings-{name}.lock"), FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            edit = Task.Run(() => Commands.Run(new SettingsCommand(Plain, "edit", "Compilation", ["SourceDigests=True"], null)), Cancel);
            await Task.Delay(200, Cancel);
            Assert.False(edit.IsCompleted);
            Assert.False(File.Exists(file));
        }

        Assert.Equal(0, await edit);
        Assert.Contains("SourceDigests=True", await File.ReadAllTextAsync(file, Cancel), StringComparison.Ordinal);
    }

    [Fact]
    public void AShellOutputThatTakesTooLongIsAnError()
    {
        var line = OperatingSystem.IsWindows() ? "ping -n 30 127.0.0.1" : "sleep 30";
        var parsed = TazelSettingsFile.Parse($"[SetShellOutputs]\nSlow=\"{line}\"\n[SetEnvironment]\nA.GetShellOutput=Slow\n").Settings;
        var values = new SettingsEnvironment(_module.Root, parsed.Environment, parsed.ShellOutputs, TimeSpan.FromMilliseconds(300));
        Assert.Contains("timed out after 0.3s", Assert.Throws<DslException>(() => values.Get("A")).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("700", 700L)]
    [InlineData("700B", 700L)]
    [InlineData("3K", 3L << 10)]
    [InlineData("3m", 3L << 20)]
    [InlineData("3G", 3L << 30)]
    [InlineData("3T", 3L << 40)]
    public void ASizeMeansTheSameToTheServerAndTheWorker(string text, long bytes)
    {
        Assert.Equal(bytes, Server(text).Ferme.Limits.MaxBytes);
        Assert.Equal(bytes, Worker(text).MaxCacheBytes);
    }

    [Theory]
    [InlineData("")]
    [InlineData("G")]
    [InlineData("-1G")]
    [InlineData("1X")]
    [InlineData("9000000000T")]
    public void WhatIsNoSizeIsRefusedByBoth(string text)
    {
        Assert.Contains("is not a size", Assert.Throws<SettingException>(() => Server(text)).Message, StringComparison.Ordinal);
        Assert.Contains("is not a size", Assert.Throws<CommandLineException>(() => Worker(text)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AServerWithoutAnAddressIsRefused() =>
        Assert.Contains("needs an address", Assert.Throws<SettingException>(() => ServeSettings.From(
            new Dictionary<string, string> { ["listen"] = " \n ", ["directory"] = _home })).Message, StringComparison.Ordinal);

    private ServeSettings Server(string size) => ServeSettings.From(
        new Dictionary<string, string> { ["listen"] = "grpc+unix:///s", ["directory"] = _home, ["max-size"] = size });

    private WorkerSettings Worker(string size) => WorkerSettings.From(
        new Dictionary<string, string> { ["server"] = "grpcs://ferme.example.com:8980", ["token-file"] = "/t", ["max-size"] = size },
        _home, "builder", 4, 8192);

    [Fact]
    public async Task AWorkerWhoseTokenCannotBeMadeIsNotStarted()
    {
        // The store is a file, so the server's program can keep nothing in it.
        _module.Write("store", "");
        _module.Write("home/User/ferme_settings.txt",
            $"[Ferme]\nListen=grpc+unix:///f.sock\n[Ferme.Storage]\nDirectory={Path.Combine(_module.Root, "store")}\n[Worker]\nSlots=1\n");
        var commands = new FermeCommands(_reporter, _module.Root, new Version(1, 0, 0)) { RunWorker = (_, _) => throw new InvalidOperationException("started") };
        var error = await Assert.ThrowsAsync<IOException>(() => commands.RunAsync(Assert.IsType<FermeCommand>(CommandLine.Parse(["ferme", "serve"])), Cancel));
        Assert.Contains("the token of the internal worker could not be made", error.Message, StringComparison.Ordinal);
    }
}

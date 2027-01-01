// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Lock;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary><c>tazel yank</c>, and what it means to the modules that use the version (#262).</summary>
[Collection("environment")]
public sealed class YankCommandTests : IDisposable
{
    private const string Library = "using Canonique.Tazel.Dsl.Build.Prelude;\n";

    private readonly TemporaryModule _module = new();
    private readonly EnvironmentVariable _home;
    private readonly string _registry;

    public YankCommandTests()
    {
        _home = new EnvironmentVariable("TAZEL_HOME", Path.Combine(_module.Root, "home"));
        _registry = Directory.CreateDirectory(Path.Combine(_module.Root, "registry")).FullName;
        RegistryLayout.Push(_registry, "com.example", "json", "1.0.0", Library);
        RegistryLayout.Push(_registry, "com.example", "json", "1.1.0", Library);
        _module.Write("app/MODULE.csx", TemporaryModule.ModuleFile +
            "\ndependencies = Dependencies.Define(Module.From(new() { Group = \"com.example\", Name = \"json\", Version = \"1.*\" }));\n");
        _module.Write("app/BUILD.csx", Library);
        _module.Write("app/tazel_registries.txt", "[ours]\nMirror=../registry\nPriority=50\n");
    }

    private string Locked => Lockfile.Read(Path.Combine(_module.Root, "app", "LOCK.sqlite3")).Modules.Single(module => module.Module == "json").Version;

    public void Dispose()
    {
        _home.Dispose();
        _module.Dispose();
    }

    private async Task<string> RunAsync(int expected, params string[] arguments)
    {
        var (status, output) = await _module.TazelAsync("app", arguments);
        Assert.True(status == expected, output);
        return output;
    }

    [Fact]
    public async Task AYankedVersionIsKeptByThoseWhoHaveItAndChosenByNobodyElse()
    {
        await RunAsync(0, "mod", "resolve");
        Assert.Equal("1.1.0", Locked);
        Assert.Contains("yanked com.example:json 1.1.0 in the registry ours", await RunAsync(0, "yank", "com.example:json@1.1.0", "--reason", "Crashes on start"), StringComparison.Ordinal);
        Assert.Contains("already", await RunAsync(0, "yank", "com.example:json@1.1.0", "--reason", "Crashes on start"), StringComparison.Ordinal);

        // It is in LOCK.sqlite3, so the build goes on, and says why it should not stay so.
        const string Warning = "com.example:json 1.1.0 was yanked: Crashes on start; tazel update takes another version";
        Assert.Contains(Warning, await RunAsync(0, "build", "//..."), StringComparison.Ordinal);
        // What has everything asks no registry, so it cannot know.
        Assert.DoesNotContain("was yanked", await RunAsync(0, "build", "//..."), StringComparison.Ordinal);
        Assert.DoesNotContain("was yanked", await RunAsync(0, "mod", "resolve"), StringComparison.Ordinal);
        Assert.Equal("1.1.0", Locked);

        Assert.DoesNotContain("was yanked", await RunAsync(0, "update"), StringComparison.Ordinal);
        Assert.Equal("1.0.0", Locked);

        // With nothing else to take, it stays with what it has.
        await RunAsync(0, "yank", "com.example:json@1.0.0", "--reason", "Also");
        Assert.Contains("com.example:json 1.0.0 was yanked: Also", await RunAsync(0, "update"), StringComparison.Ordinal);
        Assert.Equal("1.0.0", Locked);
        File.Delete(Path.Combine(_module.Root, "app", "LOCK.sqlite3"));
        Assert.Contains("cannot be resolved", await RunAsync(1, "mod", "resolve"), StringComparison.Ordinal);

        Assert.Contains("can be chosen again", await RunAsync(0, "yank", "--undo", "com.example:json@1.1.0"), StringComparison.Ordinal);
        Assert.Contains("is not yanked", await RunAsync(0, "yank", "--undo", "com.example:json@1.1.0"), StringComparison.Ordinal);
        await RunAsync(0, "mod", "resolve");
        Assert.Equal("1.1.0", Locked);
    }

    [Fact]
    public async Task OnlyTheYankedVersionWithoutAnotherOneStays()
    {
        RegistryLayout.Push(_registry, "com.example", "text", "1.0.0", Library);
        _module.Write("app/MODULE.csx", TemporaryModule.ModuleFile + "\ndependencies = Dependencies.Define(" +
            string.Join(", ", new[] { "json", "text" }.Select(name => $$"""Module.From(new() { Group = "com.example", Name = "{{name}}", Version = "1.*" })""")) + ");\n");
        await RunAsync(0, "mod", "resolve");
        await RunAsync(0, "yank", "com.example:json@1.1.0", "--reason", "First");
        await RunAsync(0, "yank", "com.example:text@1.0.0", "--reason", "Second");

        var output = await RunAsync(0, "update");
        Assert.Equal("1.0.0", Locked);
        Assert.Contains("com.example:text 1.0.0 was yanked: Second", output, StringComparison.Ordinal);
        Assert.DoesNotContain("First", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData()]
    [InlineData("//...")]
    [InlineData("@json//...")]
    public async Task FetchingAYankedVersionSaysSo(params string[] patterns)
    {
        await RunAsync(0, "mod", "resolve");
        await RunAsync(0, "yank", "com.example:json@1.1.0", "--reason", "Crashes");
        var output = await RunAsync(0, ["fetch", .. patterns]);
        Assert.Equal(!patterns.Contains("//..."), output.Contains("com.example:json 1.1.0 was yanked: Crashes", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("takes one version of a module")]
    [InlineData("takes one version of a module", "json@1.0.0", "--reason", "x")]
    [InlineData("takes one version of a module", "com.example:json", "--reason", "x")]
    [InlineData("is no version", "com.example:json@1.x", "--reason", "x")]
    [InlineData("is not a valid group", "../..:json@1.0.0", "--reason", "x")]
    [InlineData("is not a valid package name", "com.example:..@1.0.0", "--reason", "x")]
    [InlineData("needs --reason", "com.example:json@1.0.0")]
    [InlineData("needs --reason", "com.example:json@1.0.0", "--reason", " ")]
    [InlineData("takes no --reason", "com.example:json@1.0.0", "--reason", "x", "--undo")]
    public void WhatItTakesIsSaid(string message, params string[] arguments) =>
        Assert.Contains(message, Assert.Throws<CommandLineException>(() => CommandLine.Parse(["yank", .. arguments])).Message, StringComparison.Ordinal);
}

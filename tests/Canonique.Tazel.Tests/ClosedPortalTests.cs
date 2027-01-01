// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading.Tasks;
using Canonique.Tazel.Portal;
using Canonique.Tazel.Project;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>The Tazel Portal is not open yet, and is asked nothing (#230).</summary>
[Collection("environment")]
public sealed class ClosedPortalTests : IDisposable
{
    private const string Json = """Module.From(new() { Group = "com.example", Name = "json", Version = "1.0.0" })""";

    private readonly TemporaryModule _module = new();
    private readonly EnvironmentVariable _home;

    public ClosedPortalTests() => _home = new EnvironmentVariable("TAZEL_HOME", Path.Combine(_module.Root, "home"));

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
    public async Task AModuleThatOnlyThePortalCouldHaveIsAnErrorThatSaysSo()
    {
        _module.Write("app/MODULE.csx", TemporaryModule.ModuleFile + $"\ndependencies = Dependencies.Define({Json});\n").Write("app/BUILD.csx", "");
        foreach (var command in new string[][] { ["query", "//..."], ["mod", "resolve"], ["mod", "resolve", "--offline"] })
        {
            Assert.Contains("com.example:json would come from Tazel Portal Registry, which is not open yet; take it from a registry of " +
                "tazel_registries.txt, or as a LocalModule", await RunAsync(1, command), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ARegistryIsAskedFirstAndNamed()
    {
        var registry = Directory.CreateDirectory(Path.Combine(_module.Root, "registry")).FullName;
        _module.Write("app/MODULE.csx", TemporaryModule.ModuleFile + $"\ndependencies = Dependencies.Define({Json});\n").Write("app/BUILD.csx", "")
            .Write("app/tazel_registries.txt", "[ours]\nMirror=../registry\nPriority=50\n");
        Assert.Contains("com.example:json is not in ours, and Tazel Portal Registry is not open yet", await RunAsync(1, "query", "//..."), StringComparison.Ordinal);

        RegistryLayout.Push(registry, "com.example", "json", "1.0.0", "");
        await RunAsync(0, "query", "//...");
    }

    [Fact]
    public async Task AFileOfThePortalIsAnErrorAndNoAbsence()
    {
        var files = new ClosedPortalFiles();
        var cancel = TestContext.Current.CancellationToken;
        Assert.True(files.AreLocal);
        Assert.Equal("https://registry.tazel.net/a/b/index.json", files.Show("a/b/index.json"));
        Assert.StartsWith("a:b would come from", (await Assert.ThrowsAsync<ProjectException>(() => files.ReadAsync("a/b/index.json", null, cancel))).Message, StringComparison.Ordinal);
        Assert.StartsWith("a:b would come from", (await Assert.ThrowsAsync<ProjectException>(() => files.CopyAsync("a/b/x", "x", 1, cancel))).Message, StringComparison.Ordinal);
    }
}

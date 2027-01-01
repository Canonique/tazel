// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Project;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>What tazel push asks of a module before it writes anything (#216).</summary>
[Collection("environment")]
public sealed class PushChecksTests : IDisposable
{
    private readonly TemporaryModule _module = new();

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        // Git makes its objects read-only, which Windows does not delete.
        foreach (var file in Directory.EnumerateFiles(_module.Root, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        _module.Dispose();
    }

    [Fact]
    public async Task EverythingThatIsMissingIsSaidAtOnce()
    {
        var problems = await ProblemsAsync("""
            module = Module.Define(new() {
                Group = "Com.Example", Name = "json", Version = "1.0.0", Authors = [" "], Readme = "READ.me",
                Homepage = "http://example.com", GitRepository = "https://me:secret@example.com/a.git",
            });
            dependencies = Dependencies.Define(LocalModule.From(new() { Name = "base", Include = "base.tazel.tar.xz" }));
            """);

        string[] expected =
        [
            "it is not meant to be pushed", "the Group 'Com.Example'", "Description is missing", "Authors is missing", "License or LicenseFile is missing",
            "Readme is 'READ.me'", "Homepage is 'http://example.com'", "GitRepository is 'https://***@example.com/a.git'", "it depends on the LocalModule base",
        ];
        Assert.Equal(expected.Length, problems.Length);
        Assert.All(expected.Zip(problems), pair => Assert.StartsWith(pair.First, pair.Second, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("License = \"MIT\"", 0, 0)]
    [InlineData("LicenseFile = \"LICENSE\"", 0, 0)]
    [InlineData("LicenseFile = \"docs/LICENSE\"", 1, 0)]
    public async Task ALicenseIsNamedOrBroughtAlong(string license, int problems, int warnings)
    {
        _module.Write("README.md", "");
        _module.Write("LICENSE", "");
        var text = $$"""
            module = Module.Define(new() {
                Group = "com.example", Name = "json", Version = "1.0.0", Description = "JSON.", Authors = ["Jane Doe"], {{license}},
                Homepage = "https://example.com", GitRepository = "https://example.com/a.git",
            });
            moduleArchive = ModuleArchive.Define(new() { Push = true });
            dependencies = Dependencies.Define(Module.From(new() { Group = "com.example", Name = "base", Version = "1.0.0" }));
            """;
        Assert.Equal(problems, (await ProblemsAsync(text)).Length);
        Assert.Equal(warnings, PushChecks.Warnings(await LoadAsync(text)).Count);
    }

    [Fact]
    public async Task GitNamesWhatIsInNoCommit()
    {
        Assert.SkipWhen(Host.Which("git") is null, "there is no git here");
        string[] files = ["built/deep/made.c", "changed.c", "ignored.c", "kept.c", "new name.c", "staged.c", "çay.c"];
        Assert.Null(await GitState.OfAsync(_module.Root, files, Cancel));

        var inner = Path.Combine(_module.Root, "libs", "json");
        foreach (var name in new[] { "changed.c", "kept.c", "old.c" })
        {
            _module.Write("libs/json/" + name, name);
        }

        _module.Write("libs/json/.gitignore", "ignored.c\nbuilt/\n");
        Git("init", "--quiet");
        var empty = (await GitState.OfAsync(inner, files, Cancel))!;
        Assert.Equal((null, "changed.c kept.c"), (empty.Revision, string.Join(' ', empty.Uncommitted)));
        Git("add", ".");
        Git("-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", "commit", "--quiet", "-m", "one");

        _module.Write("libs/json/changed.c", "other");
        _module.Write("libs/json/ignored.c", "");
        _module.Write("libs/json/built/deep/made.c", "");
        _module.Write("libs/json/staged.c", "");
        _module.Write("libs/json/çay.c", "");
        _module.Write("elsewhere.c", "");
        Git("mv", "libs/json/old.c", "libs/json/new name.c");
        Git("add", "libs/json/staged.c");

        var state = (await GitState.OfAsync(inner, files, Cancel))!;
        Assert.Matches("^[0-9a-f]{40,64}$", state.Revision);
        Assert.Equal(["built/deep/made.c", "changed.c", "ignored.c", "new name.c", "staged.c", "çay.c"], state.Uncommitted);
        Assert.Empty((await GitState.OfAsync(inner, ["kept.c"], Cancel))!.Uncommitted);
    }

    [Fact]
    public async Task GitThatCannotSayIsAnError()
    {
        Assert.SkipWhen(Host.Which("git") is null, "there is no git here");
        _module.Write(".git/HEAD", "ref: refs/heads/main\n");
        Directory.CreateDirectory(Path.Combine(_module.Root, ".git", "objects"));
        Directory.CreateDirectory(Path.Combine(_module.Root, ".git", "refs"));
        _module.Write(".git/config", "[core\n");
        Assert.Contains("git cannot say", (await Assert.ThrowsAsync<ProjectException>(() => GitState.OfAsync(_module.Root, [], Cancel))).Message, StringComparison.Ordinal);
    }

    private void Git(params string[] arguments) => Assert.Equal(0, Processes.RunAttached([Host.Which("git")!, .. arguments], _module.Root, Processes.Inherited()));

    private async Task<LoadedModule> LoadAsync(string text)
    {
        _module.Write("MODULE.csx", "using Canonique.Tazel.Dsl.Module.Prelude;\n" + text);
        return await Workspace.LoadMainModuleAsync(_module.Root, new Version(0, 9, 0));
    }

    private async Task<string[]> ProblemsAsync(string text) => [.. PushChecks.Problems(await LoadAsync(text), ["MODULE.csx", "README.md", "LICENSE"])];
}

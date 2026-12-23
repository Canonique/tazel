// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>
/// What a build does besides its actions: the outputs it refuses before anything runs, and the files it keeps afterwards,
/// none of which may turn a build that succeeded into one that failed.
/// </summary>
public sealed class BuildSideEffectTests
{
    private const string Build = """
        using Canonique.Tazel.Dsl.Build.Prelude;
        CC.Executable("app", new() { Sources = ["main.c"] });
        """;

    private static TemporaryModule Module(string build = Build)
    {
        Assert.SkipWhen(Host.Which("clang") is null && Host.Which("gcc") is null, "no C compiler on PATH");
        Assert.SkipWhen(OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("INCLUDE") is null,
            "no MSVC environment (INCLUDE) for the headers of clang on Windows");
        return new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile)
            .Write("BUILD.csx", build)
            .Write("main.c", "int main(void) { return 0; }\n")
            .Write("other.c", "int main(void) { return 0; }\n");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OutputsThatDifferOnlyInCaseStopTheBuildBeforeAnythingRuns(bool twoPlatforms)
    {
        Assert.SkipWhen(twoPlatforms && !OperatingSystem.IsLinux(), "cross compiles Linux targets");
        using var module = Module("""
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.Executable("app", new() { Sources = ["main.c"] });
            CC.Executable("App", new() { Sources = ["other.c"] });
            """);
        string[] args = twoPlatforms
            ? ["build", "--platform", "linux-amd64", "--platform", "linux-aarch64", "//..."]
            : ["build", "//..."];

        var (status, output) = await module.TazelAsync(".", args);

        Assert.NotEqual(0, status);
        Assert.Contains("the outputs of the build collide, so nothing ran:", output, StringComparison.Ordinal);
        Assert.Contains("differ only in case", output, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(module.Root, ".tazel", "build")));
    }

    [Fact]
    public async Task ADirectoryWhereTheCurrentLinkGoesIsLeftAloneAndSaid()
    {
        using var module = Module();
        var (first, built) = await module.TazelAsync(".", "build", "//:app");
        Assert.True(first == 0, built);
        var alias = Path.Combine(Assert.Single(Directory.GetDirectories(Path.Combine(module.Root, ".tazel", "out"))), "current");
        Directory.Delete(alias);
        Directory.CreateDirectory(alias);
        await File.WriteAllTextAsync(Path.Combine(alias, "mine.txt"), "mine", TestContext.Current.CancellationToken);

        var (status, output) = await module.TazelAsync(".", "build", "//:app");

        Assert.True(status == 0, output);
        Assert.Contains("is not a link that Tazel made", output, StringComparison.Ordinal);
        Assert.Equal("mine", await File.ReadAllTextAsync(Path.Combine(alias, "mine.txt"), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("graph/graph.sqlite3", "the Cadre Celeste graph was not saved, so the next build checks every file: ")]
    [InlineData("logs/why.json", "tazel log why, tazel log what-ran and tazel trace will not know this build: ")]
    public async Task AStateFileThatCannotBeWrittenDoesNotFailTheBuild(string file, string warning)
    {
        using var module = Module();
        Directory.CreateDirectory(Path.Combine(module.Root, ".tazel", file, "in-the-way"));

        var (status, output) = await module.TazelAsync(".", "build", "//:app");

        Assert.True(status == 0, output);
        Assert.Contains(warning, output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TwoBuildFilesInOnePackageAreNotMigratedByGuessing()
    {
        using var module = new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile)
            .Write("BUILD", "one\n")
            .Write("BUILD.tazel", "two\n");

        var (status, output) = await module.TazelAsync(".", "limited-time", "C#");

        Assert.Equal(1, status);
        Assert.Contains("nothing was changed:", output, StringComparison.Ordinal);
        Assert.Contains("keep one, and run this again", output, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(module.Root, "BUILD.csx")));
        Assert.True(File.Exists(Path.Combine(module.Root, "BUILD")) && File.Exists(Path.Combine(module.Root, "BUILD.tazel")));
    }
}

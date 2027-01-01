// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary><c>--since</c> takes the targets that a change can affect, and more when it cannot tell (#237).</summary>
[Collection("environment")]
public sealed class SinceTests : IDisposable
{
    private const string All = "//app:app //core:core //core:extra //lone:lone";

    private readonly TemporaryModule _module = new();

    public SinceTests()
    {
        Assert.SkipWhen(Host.Which("git") is null, "there is no git here");
        _module.Write("MODULE.csx", TemporaryModule.ModuleFile);
        _module.Write("README.md", "A module. Its header is core.h.");
        _module.Write("core/BUILD.csx", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.StaticLibrary("core", new() { Sources = ["core.c"], Headers = ["core.h"], Visibility = Visibility.Public });
            CC.StaticLibrary("extra", new() { Sources = ["extra.c"], CompilerOptions = ["-include", "../config/forced.h"] });
            """);
        _module.Write("core/core.c", "#include \"core.h\"\n");
        _module.Write("core/core.h", "int core(void);\n");
        _module.Write("core/extra.c", "int extra;\n");
        _module.Write("config/forced.h", "");
        _module.Write("app/BUILD.csx", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            using Canonique.Tazel.Dsl.Common;
            CC.Executable("app", new() { Sources = new Glob("**/*.c"), Depends = ["//core:core"] });
            """);
        _module.Write("app/main.c", "int main(void) { return 0; }\n");
        _module.Write("app/more.c", "int more;\n");
        _module.Write("app/sub/part.c", "int part;\n");
        _module.Write("lone/BUILD.csx", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.StaticLibrary("lone", new() { Sources = ["lone.c"], CompilerOptions = ["-Iinclude"] });
            """);
        // Nobody lists the headers: a build finds them by compiling.
        _module.Write("lone/lone.c", "#  include /* here */ \"hidden.h\"\n");
        _module.Write("lone/hidden.h", "#include \\\n  <deep/inner.h>\n#include <stdio.h>\n");
        _module.Write("include/deep/inner.h", "int inner;\n");
        _module.Write("other/hidden.h", "not the one beside lone.c\n");
        _module.Write(".gitignore", "ignored/\n.tazel/\n");
        Git("init", "--quiet", "--initial-branch=main");
        Commit();
    }

    public void Dispose()
    {
        // Git makes its objects read-only, which Windows does not delete.
        foreach (var file in Directory.EnumerateFiles(_module.Root, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        _module.Dispose();
    }

    [Theory]
    [InlineData("README.md", "")]
    [InlineData("docs/new.md", "")]
    [InlineData("ignored/x.c", "")]
    [InlineData("other/hidden.h", "")]
    [InlineData("core/core.c", "//app:app //core:core")]
    [InlineData("core/core.h", "//app:app //core:core")]
    [InlineData("core/extra.c", "//core:extra")]
    [InlineData("config/forced.h", "//core:extra")]
    [InlineData("lone/hidden.h", "//lone:lone")]
    [InlineData("include/deep/inner.h", "//lone:lone")]
    [InlineData("elsewhere/deep/inner.h", "//lone:lone")] // New, and perhaps found first.
    [InlineData("app/new.c", "//app:app")]
    [InlineData("MODULE.csx", All)]
    [InlineData("tazel_settings.txt", All)]
    [InlineData("core/.tazelignore", All)]
    [InlineData("scripts/shared.csx", All)]
    public async Task OnlyWhatAChangeCanAffectIsTaken(string changed, string expected)
    {
        var path = Path.Combine(_module.Root, changed);
        _module.Write(changed, File.Exists(path) ? File.ReadAllText(path) + "\n" : "");
        await AssertAsync(expected);

        // The same when it is committed, and seen from a branch that has gone on.
        Git("switch", "--quiet", "-c", "work");
        Commit();
        Git("switch", "--quiet", "main");
        _module.Write("core/extra.c", "int other;\n");
        Commit();
        Git("switch", "--quiet", "work");
        await AssertAsync(expected);
    }

    [Fact]
    public async Task AProjectFileCountsForItsPackageAndANewOneForThePackageAboveIt()
    {
        _module.Write("core/BUILD.csx", File.ReadAllText(Path.Combine(_module.Root, "core/BUILD.csx")) + "// changed\n");
        await AssertAsync("//app:app //core:core //core:extra");
        Commit();

        _module.Write("app/sub/BUILD.csx", "");
        await AssertAsync("//app:app", "HEAD");
        Commit();
        File.Delete(Path.Combine(_module.Root, "app/sub/BUILD.csx"));
        await AssertAsync("//app:app", "HEAD");
    }

    [Fact]
    public async Task AModuleCanBeBelowTheTopOfItsRepository()
    {
        _module.Write("inner/MODULE.csx", TemporaryModule.ModuleFile);
        _module.Write("inner/BUILD.csx", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            Zig.Module("z", new() { RootSourceFile = "src/z.zig" });
            Zig.Module("flat", new() { RootSourceFile = "flat.zig", Sources = ["flat.zig"] });
            CC.StaticLibrary("c", new() { Sources = ["c.c"] });
            """);
        _module.Write("inner/src/z.zig", "const part = @import(\"part.zig\");\n");
        _module.Write("inner/src/part.zig", "");
        _module.Write("inner/flat.zig", "const text = @embedFile(\"text.txt\");\n");
        _module.Write("inner/text.txt", "");
        _module.Write("inner/c.c", "#include <shared/out.h>\n#include \"..\"\n");
        _module.Write("shared/out.h", "");
        Commit();
        foreach (var (changed, expected) in new[]
        {
            ("inner/src/part.zig", "//:z"), ("inner/text.txt", "//:flat"), ("shared/out.h", "//:c"), ("README.md", ""), ("core/core.c", ""),
        })
        {
            _module.Write(changed, "changed");
            await AssertAsync(expected, "HEAD", "inner");
            Commit();
        }

        File.Delete(Path.Combine(_module.Root, "README.md"));
        await AssertAsync("", "HEAD", "inner");
    }

    [Fact]
    public async Task ARepositoryInTheRepositoryCountsForAll()
    {
        _module.Write("nested/a.txt", "");
        string[] inside = ["-C", "nested", "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false"];
        Git("init", "--quiet", "nested");
        Git([.. inside, "commit", "--quiet", "--allow-empty", "-m", "one"]);
        Git("-c", "advice.addEmbeddedRepo=false", "add", "nested");
        Commit();
        Git([.. inside, "commit", "--quiet", "--allow-empty", "-m", "two"]);
        await AssertAsync(All, "HEAD");
    }

    [Fact]
    public async Task ALinkLeadsToWhatItNames()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "links need a privilege there");
        _module.Write("elsewhere/real.c", "int real;\n");
        File.Delete(Path.Combine(_module.Root, "lone/lone.c"));
        File.CreateSymbolicLink(Path.Combine(_module.Root, "lone/lone.c"), Path.Combine(_module.Root, "elsewhere/real.c"));
        Commit();
        _module.Write("elsewhere/real.c", "int changed;\n");
        await AssertAsync("//lone:lone", "HEAD");
    }

    [Fact]
    public async Task AnIncludeThatCannotBeReadCountsAsAffected()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "links need a privilege there");
        _module.Write("lone/lone.c", "#include <deep/gone.h>\n");
        _module.Write("app/main.c", "#include \".\"\n");
        File.CreateSymbolicLink(Path.Combine(_module.Root, "include/deep/gone.h"), "nowhere.h");
        Commit();
        _module.Write("README.md", "changed");
        await AssertAsync("//lone:lone", "HEAD");
    }

    [Fact]
    public async Task WhatAProgramReadsCountsToo()
    {
        _module.Write("app/BUILD.csx", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.Executable("app", new() { Sources = ["main.c"], RuntimeData = ["data.txt"], EnvironmentVariables = new() { ["SETTINGS"] = "app.ini" } });
            """);
        _module.Write("app/data.txt", "");
        _module.Write("app/app.ini", "");
        Commit();
        foreach (var changed in new[] { "app/data.txt", "app/app.ini" })
        {
            _module.Write(changed, "changed");
            await AssertAsync("//app:app", "HEAD");
            Commit();
        }
    }

    [Fact]
    public async Task AFileThatIsGoneCountsForItsPackage()
    {
        File.Delete(Path.Combine(_module.Root, "app/more.c"));
        await AssertAsync("//app:app");
    }

    [Fact]
    public async Task WhatNobodyCanFollowCountsAsAffected()
    {
        _module.Write("lone/lone.c", "#include HEADER\n");
        _module.Write("app/BUILD.csx", """
            using System.IO;
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.Executable("app", new() { Sources = ["main.c"], PreprocessorDefinitions = [$"N={Directory.GetFiles(".").Length}"] });
            """);
        Commit();
        _module.Write("README.md", "changed");
        await AssertAsync("//app:app //lone:lone", "HEAD");
    }

    [Fact]
    public async Task APackageWithSomethingForOthersCountsForAll()
    {
        _module.Write("config/BUILD.csx", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            Setting.Bool("fast", defaultValue: false);
            """);
        Commit();
        _module.Write("config/BUILD.csx", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            Setting.Bool("fast", defaultValue: true);
            """);
        var (status, output) = await _module.TazelAsync(_module.Root, "query", "//...", "--since", "HEAD");
        Assert.Equal(0, status);
        Assert.Contains("config/BUILD.csx changed", output, StringComparison.Ordinal);
        Assert.Contains("so all 4 targets count as affected", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EveryPlatformIsAskedByItself()
    {
        _module.Write("core/extra.c", "int other;\n");
        var (status, output) = await _module.TazelAsync(_module.Root, "build", "//core:core", "--platform=linux-amd64,linux-aarch64", "--since=main");
        Assert.True(status == 0, output);
        Assert.Equal(2, output.Split("0 of 1 targets can be affected").Length - 1);
    }

    [Fact]
    public async Task AFileThatTheModuleNamesCountsForAll()
    {
        _module.Write("MODULE.csx", TemporaryModule.ModuleFile + "\n// \"assets/list\"\n");
        _module.Write("assets/list/a.txt", "");
        Commit();
        _module.Write("assets/list/a.txt", "changed");
        await AssertAsync(All, "HEAD");
    }

    [Fact]
    public async Task ABuildWithNothingAffectedRunsNothing()
    {
        foreach (var command in new[] { "build", "test" })
        {
            var (status, output) = await _module.TazelAsync(_module.Root, command, "//core:core", "--since=main");
            Assert.True(status == (command == "build" ? 0 : 1), output);
            Assert.Contains(command == "build" ? "0 of 1 targets can be affected" : "is not a test", output, StringComparison.Ordinal);
        }

        Assert.False(Directory.Exists(Path.Combine(_module.Root, ".tazel", "out")));
    }

    [Theory]
    [InlineData("nowhere", "is no commit")]
    [InlineData("--help", "is no commit")]
    [InlineData(" ", "--since needs a commit")]
    public async Task ACommitThatIsNotThereIsAnErrorAndRunsNothing(string since, string expected)
    {
        var (status, output) = await _module.TazelAsync(_module.Root, "build", "//...", "--since=" + since);
        Assert.NotEqual(0, status);
        Assert.Contains(expected, output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HistoriesWithNothingInCommonAreAnError()
    {
        Git("switch", "--quiet", "--orphan", "alone");
        _module.Write("MODULE.csx", TemporaryModule.ModuleFile);
        _module.Write("BUILD.csx", "");
        Commit();
        var (status, output) = await _module.TazelAsync(_module.Root, "query", "//...", "--since=main");
        Assert.Equal(1, status);
        Assert.Contains("no commit in common", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutARepositoryThereIsNothingToAsk()
    {
        using var module = new TemporaryModule();
        module.Write("MODULE.csx", TemporaryModule.ModuleFile).Write("BUILD.csx", "");
        var (status, output) = await module.TazelAsync(module.Root, "query", "//...", "--since=main");
        Assert.Equal(1, status);
        Assert.Contains("--since needs a Git repository", output, StringComparison.Ordinal);
    }

    private async Task AssertAsync(string expected, string since = "main", string directory = "")
    {
        var (status, output) = await _module.TazelAsync(directory, "query", "//...", "--since", since);
        Assert.True(status == 0, output);
        var labels = output.Split('\n').Select(line => line.Trim()).Where(line => line.StartsWith("//", StringComparison.Ordinal));
        Assert.Equal((expected, output), (string.Join(' ', labels), output));
    }

    private void Commit()
    {
        Git("add", "--all");
        Git("-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", "commit", "--quiet", "--allow-empty", "-m", "change");
    }

    private void Git(params string[] arguments)
    {
        using var git = Process.Start(new ProcessStartInfo("git", arguments) { WorkingDirectory = _module.Root })!;
        git.WaitForExit();
        Assert.Equal(0, git.ExitCode);
    }
}

// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Project;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>When Tazel tells a compiler to link with LLD, and when it leaves the linker to the compiler.</summary>
[Collection("environment")]
public sealed class FastLinkerTests : IDisposable
{
    private readonly TemporaryModule _module = new();
    private readonly string? _path = Environment.GetEnvironmentVariable("PATH");
    private readonly string? _home = Environment.GetEnvironmentVariable("TAZEL_HOME");
    private readonly string _tools;

    public FastLinkerTests()
    {
        _tools = Path.Combine(_module.Root, "tools");
        _module.Write("MODULE.csx", TemporaryModule.ModuleFile);
        _module.Write("main.c", "int main(void) { return 0; }\n");
        _module.Write("script.ld", "\n");
        Environment.SetEnvironmentVariable("TAZEL_HOME", Path.Combine(_module.Root, "home"));
    }

    private string Tried => Path.Combine(_module.Root, "tried");

    // Only the links: a clang is asked about its debug information too.
    private string NotesLinks => $"case \"$*\" in *{FastLinker.Flag}*) echo tried >> '{Tried}';; esac\n";

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("PATH", _path);
        Environment.SetEnvironmentVariable("TAZEL_HOME", _home);
        _module.Dispose();
    }

    [Fact]
    public async Task ACompilerThatLinksWithItIsToldToAndAskedOnce()
    {
        OnlyOnLinux();
        Pretend(links: true);

        Assert.Contains(FastLinker.Flag, await LinkAsync(""));
        Assert.Contains(FastLinker.Flag, await LinkAsync(""));
        Assert.Single(await File.ReadAllLinesAsync(Tried, TestContext.Current.CancellationToken));

        // The answer is there for the next process as well, by the version of both programs.
        var kept = Assert.Single(Directory.GetFiles(Path.Combine(_module.Root, "home", "Cache", "linkers")));
        Assert.Equal("yes", await File.ReadAllTextAsync(kept, TestContext.Current.CancellationToken));
        Tool("ld.lld", "# another version\n");
        Assert.Contains(FastLinker.Flag, await LinkAsync(""));
        Assert.Equal(2, (await File.ReadAllLinesAsync(Tried, TestContext.Current.CancellationToken)).Length);
    }

    [Fact]
    public async Task ACompilerThatCannotOrAMachineWithoutItKeepsItsLinker()
    {
        OnlyOnLinux();
        Pretend(links: false);
        Assert.DoesNotContain(FastLinker.Flag, await LinkAsync(""));

        Pretend(links: true);
        File.Delete(Path.Combine(_tools, "ld.lld"));
        Environment.SetEnvironmentVariable("PATH", _tools);
        Assert.DoesNotContain(FastLinker.Flag, await LinkAsync(""));
    }

    [Theory]
    [InlineData("CompilerOptions = [\"-flto\"]")]
    [InlineData("LinkerOptions = [\"-flto=thin\"]")]
    [InlineData("LinkerOptions = [\"-Wl,--version-script=script.ld\"]")]
    [InlineData("LinkerOptions = [\"-T\", \"script.ld\"]")]
    [InlineData("LinkerOptions = [\"-Wl,-T,script.ld\"]")]
    [InlineData("LinkerOptions = [\"-B/opt/other\"]")]
    [InlineData("LinkerOptions = [\"vendor/libother.a\"]")]
    [InlineData("LinkerOptions = [\"-Lvendor\", \"-lother\"]")]
    [InlineData("LinkerOptions = [\"-Wl,-Map=/tmp/of-the-user.map\"]")]
    [InlineData("LinkerOptions = [\"--sysroot=/opt/other\"]")]
    [InlineData("LinkerOptions = [\"--target=riscv64-linux-gnu\"]")]
    [InlineData("AdditionalLinkerInputs = [\"script.ld\"]")]
    public async Task WhatItCouldRefuseIsLeftToTheCompiler(string settings)
    {
        OnlyOnLinux();
        Pretend(links: true);

        Assert.DoesNotContain(FastLinker.Flag, await LinkAsync(settings));
    }

    [Fact]
    public async Task ALibraryForLinkTimeOptimizationCountsForTheProgramToo()
    {
        OnlyOnLinux();
        Pretend(links: true);
        _module.Write("lib.c", "\n");

        Assert.DoesNotContain(FastLinker.Flag, await LinkAsync("Depends = [\"//:lib\"]",
            "CC.StaticLibrary(\"lib\", new() { Sources = [\"lib.c\"], CompilerOptions = [\"-flto\"] });"));
    }

    [Fact]
    public async Task ALinkerTheUserNamesComesLater()
    {
        OnlyOnLinux();
        Pretend(links: true);

        var command = await LinkAsync("LinkerOptions = [\"-fuse-ld=bfd\"]");

        Assert.True(command.IndexOf(FastLinker.Flag) < command.IndexOf("-fuse-ld=bfd"));
    }

    [Fact]
    public async Task ARegisteredToolchainWithASystemRootKeepsItsLinker()
    {
        OnlyOnLinux();
        Pretend(links: true);
        Directory.CreateDirectory(Path.Combine(_module.Root, "home"));
        foreach (var (linker, takes) in new[] { ("}", true), (", Linker = \"clang\" }", true), ("}, Sysroot = \"home\"", false) })
        {
            _module.Write("MODULE.csx", TemporaryModule.ModuleFile + "\ntoolchains = Toolchains.Define(\"//toolchains:own\");\n");
            _module.Write("toolchains/BUILD.csx", $$"""
                using Canonique.Tazel.Dsl.Build.Toolchain.Prelude;
                CC.Toolchain("own", new()
                {
                    ExecutionPlatform = Platform.{{TemporaryModule.HostPlatformMember}},
                    TargetPlatform = Platform.{{TemporaryModule.HostPlatformMember}},
                    Tools = new() { CCompiler = "clang", CppCompiler = "clang++"{{linker}},
                });
                """);

            Assert.Equal(takes, (await LinkAsync("")).Contains(FastLinker.Flag));
        }
    }

    [Fact]
    public async Task ARealProgramIsLinkedByItAndRuns()
    {
        OnlyOnLinux();
        Assert.SkipWhen(Host.Which(FastLinker.Program) is null || (Host.Which("clang") ?? Host.Which("gcc")) is null, "no LLD or C compiler on PATH");
        _module.Write("BUILD.csx", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.Executable("app", new() { Sources = ["main.c"] });
            """);

        var (status, output) = await _module.TazelAsync(".", "run", "//:app");

        Assert.True(status == 0, output);
        var program = Directory.GetFiles(Path.Combine(_module.Root, ".tazel", "out"), "app", SearchOption.AllDirectories)[0];
        Assert.Contains("LLD ", Encoding.Latin1.GetString(await File.ReadAllBytesAsync(program, TestContext.Current.CancellationToken)),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALinkerOptionItDoesNotKnowKeepsTheCompilersLinker()
    {
        OnlyOnLinux();
        Pretend(links: true);
        Tool("clang++", $"{NotesLinks}case \"$*\" in *--only-gnu-ld-knows*) exit 1;; esac\n");

        Assert.Contains(FastLinker.Flag, await LinkAsync("LinkerOptions = [\"-Wl,--as-needed\"]"));
        Assert.DoesNotContain(FastLinker.Flag, await LinkAsync("LinkerOptions = [\"-Wl,--only-gnu-ld-knows\"]"));
        Assert.DoesNotContain(FastLinker.Flag, await LinkAsync("LinkerOptions = [\"-Xlinker\", \"--only-gnu-ld-knows\"]"));
        Assert.Equal(3, (await File.ReadAllLinesAsync(Tried, TestContext.Current.CancellationToken)).Length);
    }

    [Fact]
    public void OnlyTheOptionsOfTheUserAreTried() =>
        Assert.Equal(["-m32", "-Wl,-z,now", "-Xlinker", "--gc-sections"], FastLinker.OptionsIn([
            "g++", "-O2", "-m32", "-shared", "-Wl,-soname,liba.so.1", "-Wl,-z,now", "-o", "liba.so", "a.o", "-Wl,--whole-archive", "libb.a",
            "-Wl,--no-whole-archive", "-Wl,-rpath,$ORIGIN/lib", "-Xlinker", "--gc-sections", "-lm"]));

    [Fact]
    public void ACompilerThatDoesNotEndOrIsNoProgramKeepsItsLinker()
    {
        OnlyOnLinux();
        Pretend(links: true);
        Tool("clang", "sleep 60\n");
        Assert.False(FastLinker.WorksWith(Path.Combine(_tools, "clang"), [], TimeSpan.FromSeconds(1)));

        var broken = Path.Combine(_tools, "broken");
        Tool("broken", "");
        File.WriteAllBytes(broken, [0x7f, (byte)'E', (byte)'L', (byte)'F', 0]);
        Assert.False(FastLinker.WorksWith(broken, []));
        Assert.False(FastLinker.WorksWith(Path.Combine(_tools, "missing"), []));
    }

    [Fact]
    public async Task ALibraryThatThisBuildMakesDoesNotCountAsOneFromElsewhere()
    {
        OnlyOnLinux();
        Pretend(links: true);
        _module.Write("lib.c", "\n");

        Assert.Contains(FastLinker.Flag, await LinkAsync("Depends = [\"//:lib\"]", "CC.StaticLibrary(\"lib\", new() { Sources = [\"lib.c\"] });"));
    }

    [Fact]
    public void ACompilerBehindALinkMayLeaveWhatCannotBeRemoved()
    {
        OnlyOnLinux();
        Pretend(links: true);
        Tool("real", "mkdir kept && touch kept/file && chmod 555 kept\n");
        File.CreateSymbolicLink(Path.Combine(_tools, "linked"), Path.Combine(_tools, "real"));
        var temporary = Directory.CreateDirectory(Path.Combine(_module.Root, "temporary")).FullName;
        var before = Environment.GetEnvironmentVariable("TMPDIR");
        Environment.SetEnvironmentVariable("TMPDIR", temporary);
        try
        {
            Assert.True(FastLinker.WorksWith(Path.Combine(_tools, "linked"), []));
        }
        finally
        {
            Environment.SetEnvironmentVariable("TMPDIR", before);
            if (!OperatingSystem.IsWindows())
            {
                foreach (var kept in Directory.GetDirectories(temporary, "kept", SearchOption.AllDirectories))
                {
                    File.SetUnixFileMode(kept, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
            }
        }
    }

    [Fact]
    public void WithoutAPlaceForTemporaryFilesTheLinkerStays()
    {
        OnlyOnLinux();
        Pretend(links: true);
        var before = Environment.GetEnvironmentVariable("TMPDIR");
        Environment.SetEnvironmentVariable("TMPDIR", Path.Combine(_module.Root, "main.c"));
        try
        {
            Assert.False(FastLinker.WorksWith(Path.Combine(_tools, "clang"), ["-Wl,-z,relro"]));
        }
        finally
        {
            Environment.SetEnvironmentVariable("TMPDIR", before);
        }
    }

    [Fact]
    public void AnAnswerThatCannotBeKeptOrReadIsAskedAgain()
    {
        OnlyOnLinux();
        Pretend(links: true);
        var clang = Path.Combine(_tools, "clang");
        var kept = Path.Combine(_module.Root, "home", "Cache", "linkers");
        Directory.CreateDirectory(Path.GetDirectoryName(kept)!);

        // A file where the directory of the answers belongs.
        File.WriteAllText(kept, "");
        Assert.True(FastLinker.WorksWith(clang, ["-Wl,-z,now"]));

        File.Delete(kept);
        Assert.True(FastLinker.WorksWith(clang, ["-Wl,-z,lazy"]));
        var answer = Assert.Single(Directory.GetFiles(kept));
        Assert.True(CompilerTrials.Kept(FastLinker.Answers, Path.GetFileName(answer)));
        Assert.Null(CompilerTrials.Kept(FastLinker.Answers, "no such answer"));
        File.WriteAllText(answer, "perhaps");
        Assert.Null(CompilerTrials.Kept(FastLinker.Answers, Path.GetFileName(answer)));
        File.WriteAllText(answer, "no");
        Assert.False(CompilerTrials.Kept(FastLinker.Answers, Path.GetFileName(answer)));
    }

    private static void OnlyOnLinux() => Assert.SkipUnless(OperatingSystem.IsLinux(), "only there Tazel names a linker");

    // A clang that says whether it was tried, and an LLD, before all else on PATH.
    private void Pretend(bool links)
    {
        var tries = $"{NotesLinks}exit {(links ? 0 : 1)}\n";
        Tool("clang", tries);
        Tool("clang++", tries);
        Tool("llvm-ar", "");
        Tool("ld.lld", "");
        Environment.SetEnvironmentVariable("PATH", _tools + Path.PathSeparator + _path);
    }

    private void Tool(string name, string script)
    {
        var file = Path.Combine(_tools, name);
        _module.Write("tools/" + name, "#!/bin/sh\n" + script);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    // The command that links a program with these settings.
    private async Task<List<string>> LinkAsync(string settings, string others = "")
    {
        _module.Write("BUILD.csx", $$"""
            using Canonique.Tazel.Dsl.Build.Prelude;
            {{others}}
            CC.Executable("app", new() { Sources = ["main.c"], {{settings}} });
            """);
        var workspace = await Workspace.LoadAsync(_module.Root, new BuildContext(BuildMode.Debug, Host.Platform), new Version(0, 9, 0));
        var planner = new Planner(workspace, new BuildOptions { Platform = Host.Platform }, new ToolchainChooser(workspace, Host.Platform));
        return planner.Plan(workspace.Targets.Values.Single(target => target.Label.Name == "app")).Main!.Command.ToList();
    }
}

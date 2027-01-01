// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Canonique.Tazel.Cache;
using Canonique.Tazel.Driver;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>A compiler, archiver or linker that changed under its path makes its outputs again (#294).</summary>
[Collection("environment")]
public sealed class ToolsTests : IDisposable
{
    private readonly TemporaryModule _module = new();
    private readonly EnvironmentVariable _home;
    private readonly EnvironmentVariable _path;
    private readonly string _programs;

    public ToolsTests()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the programs here are scripts for a POSIX shell");
        _home = new EnvironmentVariable("TAZEL_HOME", Path.Combine(_module.Root, "home"));
        _programs = Directory.CreateDirectory(Path.Combine(_module.Root, "programs")).FullName;
        _path = new EnvironmentVariable("PATH", _programs + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"));
    }

    public void Dispose()
    {
        _path.Dispose();
        _home.Dispose();
        _module.Dispose();
    }

    private string Program(string name, string version, string rest = "")
    {
        var file = Path.Combine(_programs, name);
        // Another file each time, as a package manager puts it there.
        File.Delete(file);
        File.WriteAllText(file, $"#!/bin/sh\n. {file}.version\n{rest}\n");
        File.WriteAllText(file + ".version", $"[ \"$1\" = --version ] && echo {version} && exit 0\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return file;
    }

    private static BuildAction Action(ActionKind kind, params string[] command) => new()
    {
        Kind = kind,
        Description = "x",
        Command = command,
        Directory = "/",
        Inputs = ["/in/a.o"],
        Outputs = ["/out/a"],
    };

    [Fact]
    public void AProgramIsItsFileAndTheVersionItSays()
    {
        var file = Program("cc1", "one");
        var one = Tools.IdentityOf(file);
        Program("cc1", "one");
        Assert.Equal(one, Tools.IdentityOf(file));

        // The file is the same; the compiler is in a library that it loads.
        Program("cc1", "two");
        var two = Tools.IdentityOf(file);
        Assert.NotEqual(one, two);
        Program("cc1", "two", "# another build of the same version");
        Assert.NotEqual(two, Tools.IdentityOf(file));
        Assert.Null(Tools.IdentityOf(file + ".none"));
    }

    [Fact]
    public void AProgramThatKnowsNoVersionIsItsFile()
    {
        var file = Program("old", "x");
        File.WriteAllText(file + ".version", "echo $$; exit 1\n");
        var one = Tools.IdentityOf(file);
        File.Delete(file);
        File.WriteAllText(file, $"#!/bin/sh\n. {file}.version\n\n");
        Assert.NotNull(one);
        // It cannot be started, which is no reason to fail here.
        Assert.Equal(one, Tools.IdentityOf(file));
    }

    [Fact]
    public void TheProgramsOfAnActionAreThoseThatStandFirstAndTheLinker()
    {
        var (cache, compiler, lld) = (Program("ccache", "1"), Program("cxx", "1"), Program("ld.lld", "1"));
        Assert.Equal([cache, compiler], Of(Action(ActionKind.Compile, cache, compiler, "-c", "/in/a.c")));
        Assert.Equal([compiler], Of(Action(ActionKind.Compile, "cxx", "-c", "a.c")));
        Assert.Equal([compiler], Of(Action(ActionKind.Archive, compiler, "/in/a.o", "/out/a")));
        Assert.Equal([compiler, lld], Of(Action(ActionKind.Link, compiler, "-fuse-ld=bfd", "-fuse-ld=lld", "a.o")));
        Assert.Equal([compiler, cache], Of(Action(ActionKind.Link, compiler, "-fuse-ld=" + cache, "a.o")));
        Assert.Empty(Of(Action(ActionKind.Step, compiler)));
        Assert.Empty(Of(Action(ActionKind.Compile, "no-such-compiler-anywhere")));
        Assert.Empty(Of(Action(ActionKind.Link, "no-such-compiler-anywhere")));
        Assert.Equal([compiler], Tools.Of(Action(ActionKind.Link, compiler, "a.o"), _ => null));
    }

    private static IReadOnlyList<string> Of(BuildAction action) => Tools.Of(action, Host.Which);

    [Fact]
    public void TheLinkerIsTheOneThatTheCompilerTakes()
    {
        var (cross, versioned, plain) = (Program("m-linux-g++", "1"), Program("m-linux-g++-15", "1"), Program("g++-15", "1"));
        var (linker, crossLinker, mold) = (Program("ld", "1"), Program("m-linux-ld", "1"), Program("ld.mold", "1"));
        string LinkerOf(string compiler, params string[] options) => Of(Action(ActionKind.Link, [compiler, .. options, "a.o"]))[^1];
        Assert.Equal(crossLinker, LinkerOf(cross));
        Assert.Equal(crossLinker, LinkerOf(versioned));
        Assert.Equal(linker, LinkerOf(plain));
        // There is no m-linux-ld.mold.
        Assert.Equal(mold, LinkerOf(cross, "-fuse-ld=mold"));
        Assert.Equal(cross, LinkerOf(plain, "-fuse-ld=mold", "--ld-path=" + cross));
        Assert.Equal(plain, LinkerOf(plain, "-fuse-ld=no-such-linker"));

        var other = Directory.CreateDirectory(Path.Combine(_module.Root, "other")).FullName;
        Assert.Equal(crossLinker, LinkerOf(cross, "-B" + other));
        File.Copy(linker, Path.Combine(other, "ld"));
        Assert.Equal(Path.Combine(other, "ld"), LinkerOf(cross, "-B" + other));
        Assert.Equal(Path.Combine(other, "ld"), LinkerOf(cross, "-B", other));
        // From where the compiler runs, and the first directory that has one.
        Assert.Equal(Path.Combine(other, "ld"), LinkerOf(cross, "-Bnowhere", "-B", Path.GetRelativePath("/", other)));
        Assert.Equal(crossLinker, LinkerOf(cross, "-Bstatic"));
        Assert.Equal(crossLinker, LinkerOf(cross, "-B"));
        // How its path begins, when that is no directory.
        File.Copy(linker, Path.Combine(other, "x-ld"));
        Assert.Equal(Path.Combine(other, "x-ld"), LinkerOf(cross, "-B" + Path.Combine(other, "x-")));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(Path.Combine(other, "ld"), UnixFileMode.UserRead);
            Assert.Equal((true, false), (Host.ProgramsOf(windows: true)(Path.Combine(other, "ld")), Host.ProgramsOf(windows: false)(Path.Combine(other, "ld"))));
            Assert.Equal(crossLinker, LinkerOf(cross, "-B" + other));
        }
    }

    [Fact]
    public void AProgramOfTheModuleIsAnInputOrFoundInIt()
    {
        Directory.CreateDirectory(Path.Combine(_module.Root, "bin"));
        File.WriteAllText(Path.Combine(_module.Root, "bin", "cc"), "");
        BuildAction Compile(params string[] inputs) => new()
        {
            Kind = ActionKind.Compile, Description = "x", Command = ["bin/cc", "a.c"], Directory = _module.Root, Inputs = inputs, Outputs = ["a.o"],
        };
        Assert.Empty(Of(Compile("bin/cc", "a.c")));
        Assert.Equal([Path.Combine(_module.Root, "bin", "cc")], Of(Compile("a.c")));
        File.Delete(Path.Combine(_module.Root, "bin", "cc"));
        Assert.Empty(Of(Compile("a.c")));
    }

    [Fact]
    public void AProgramThatDoesNotEndIsNotWaitedFor()
    {
        var file = Program("slow", "1");
        File.WriteAllText(file + ".version", "sleep 20\n");
        Assert.Equal("", Tools.VersionOf(file, TimeSpan.FromMilliseconds(100)));
    }

    [Fact]
    public void ASharedResultIsBoundToTheProgramsHoweverTheyAreNamed()
    {
        string? KeyOf() => new Digests().ToolsOf(Action(ActionKind.Compile, "cxx", "-c", "/in/a.c"));
        Program("cxx", "one");
        var one = KeyOf();
        Program("cxx", "two");
        Assert.NotEqual(one, KeyOf());
        Assert.Null(new Digests().ToolsOf(Action(ActionKind.Compile, "/no/such/compiler", "-c", "/in/a.c")));
        Assert.Equal("", new Digests().ToolsOf(Action(ActionKind.Compile, "no-such-compiler-anywhere")));
    }

    [Fact]
    public void WithoutItsProgramAnActionHasNoKeyInASharedCache()
    {
        using var server = new FakeRemoteCache();
        using var cache = new RemoteCache(new Uri(server.Address), token: null);
        string? KeyOf(string compiler) => new RemoteActions(cache, read: true, write: false, new Digests(), _ => { }).KeyOf(new BuildAction
        {
            Kind = ActionKind.Compile, Description = "x", Command = [compiler, "-c", "a.c"], Directory = _module.Root, Inputs = [], Outputs = ["a.o"],
        });
        Assert.NotNull(KeyOf(Program("cxx", "1")));
        Assert.Null(KeyOf("/no/such/compiler"));
    }

    [Fact]
    public void AProgramThatCannotBeReadIsNotKnown()
    {
        var file = Program("hidden", "1");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(file, UnixFileMode.UserExecute);
        }

        Assert.SkipWhen(CanRead(file), "this user reads everything");
        Assert.Null(Tools.IdentityOf(file));
    }

    private static bool CanRead(string file)
    {
        try
        {
            File.OpenRead(file).Dispose();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    [Fact]
    public async Task AnotherLinkerThatComesFirstNowLinksAgain()
    {
        var cancel = TestContext.Current.CancellationToken;
        var compiler = Program("cxx", "1");
        Program("ld", "1");
        var output = Path.Combine(_module.Root, "a");
        await File.WriteAllTextAsync(output, "", cancel);
        var link = new BuildAction
        {
            Kind = ActionKind.Link, Description = "x", Command = [compiler, "-o", "a"], Directory = _module.Root, Inputs = [], Outputs = [output],
        };
        var graph = ActionGraph.Open(Path.Combine(_module.Root, "state"), new Digests());
        await graph.RecordAsync(link, cancel);
        Assert.True(await graph.IsCurrentAsync(link, cancel));
        graph.Save();

        var first = Directory.CreateDirectory(Path.Combine(_module.Root, "first")).FullName;
        File.Copy(Path.Combine(_programs, "ld"), Path.Combine(first, "ld"));
        using var path = new EnvironmentVariable("PATH", first + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"));
        Assert.False(await ActionGraph.Open(Path.Combine(_module.Root, "state"), new Digests()).IsCurrentAsync(link, cancel));
    }

    [Fact]
    public async Task ACompilerThatChangedInPlaceCompilesAgain()
    {
        Assert.SkipWhen(Host.Which("clang++") is null, "no Clang here");
        var clang = Host.Which("clang++")!;
        var clangC = Host.Which("clang") ?? clang;
        void Install(string version)
        {
            Program("clang++", version, $"exec {clang} -DWHO='\"{version}\"' \"$@\"");
            Program("clang", version, $"exec {clangC} -DWHO='\"{version}\"' \"$@\"");
        }

        Install("one");
        _module.Write("app/MODULE.csx", TemporaryModule.ModuleFile)
            .Write("app/BUILD.csx", "using Canonique.Tazel.Dsl.Build.Prelude;\nvar app = CC.Executable(\"app\", new() { Sources = [\"main.cc\"] });\n")
            .Write("app/main.cc", "#include <cstdio>\nint main() { std::puts(WHO); }\n");
        async Task<string> RunAsync(params string[] arguments)
        {
            var (status, output) = await _module.TazelAsync("app", arguments);
            Assert.True(status == 0, output);
            return output;
        }

        Assert.Contains("Compiling", await RunAsync("build", "//:app"), StringComparison.Ordinal);
        Assert.DoesNotContain("Compiling", await RunAsync("build", "//:app"), StringComparison.Ordinal);

        // The same one installed again is another file with the same content.
        Install("one");
        Assert.DoesNotContain("Compiling", await RunAsync("build", "//:app"), StringComparison.Ordinal);

        Install("two");
        Assert.Contains("Compiling", await RunAsync("build", "//:app"), StringComparison.Ordinal);
        Assert.Contains("clang", await RunAsync("log", "why", "//:app"), StringComparison.Ordinal);
        Assert.DoesNotContain("Compiling", await RunAsync("build", "//:app"), StringComparison.Ordinal);
        Assert.Contains("2 valid, 0 stale, 0 broken", await RunAsync("cache", "validate"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARecordWithoutItsProgramsIsNotTrusted()
    {
        var compiler = Program("cxx", "1");
        var (input, output) = (Path.Combine(_module.Root, "a.c"), Path.Combine(_module.Root, "a.o"));
        await File.WriteAllTextAsync(input, "", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(output, "", TestContext.Current.CancellationToken);
        var action = new BuildAction
        {
            Kind = ActionKind.Compile, Description = "x", Command = [compiler, "-c", "a.c"], Directory = _module.Root, Inputs = [input], Outputs = [output],
        };
        using var store = ActionStore.Open(_module.Root);
        new ActionCache(new Digests(), store).Record(action);
        Assert.Null(new ActionCache(new Digests(), store).Why(action));

        // As Tazel 0.8 wrote it.
        var record = store.Read(ActionStore.IdOf(action))!;
        store.Write(record with { Files = new List<RecordedFile>(record.Files).FindAll(file => file.Role != RecordedRole.Tool) });
        var why = new ActionCache(new Digests(), store).Why(action);
        Assert.Equal((RebuildCause.InputAdded, compiler), (why!.Cause, why.File));

        new ActionCache(new Digests(), store).Record(action);
        File.Delete(compiler);
        var gone = new ActionCache(new Digests(), store).Why(action);
        Assert.Equal((RebuildCause.InputChanged, compiler, Tools.Missing), (gone!.Cause, gone.File, gone.Now));
    }
}

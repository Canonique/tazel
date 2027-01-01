// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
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
        Assert.Equal([cache, compiler], Tools.Of(Action(ActionKind.Compile, cache, compiler, "-c", "/in/a.c")));
        Assert.Equal([compiler], Tools.Of(Action(ActionKind.Compile, "cxx", "-c", "a.c")));
        Assert.Equal([compiler], Tools.Of(Action(ActionKind.Archive, compiler, "/in/a.o", "/out/a")));
        Assert.Equal([compiler, lld], Tools.Of(Action(ActionKind.Link, compiler, "-fuse-ld=bfd", "-fuse-ld=lld", "a.o")));
        Assert.Equal([compiler, cache], Tools.Of(Action(ActionKind.Link, compiler, "-fuse-ld=" + cache, "a.o")));
        Assert.Empty(Tools.Of(Action(ActionKind.Step, compiler)));
        Assert.Empty(Tools.Of(Action(ActionKind.Compile, "no-such-compiler-anywhere")));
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

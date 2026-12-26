// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Cache;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Configuration;
using Canonique.Tazel.FermeDeCompilation;
using Canonique.Tazel.FermeDeCompilation.Scheduling;
using Canonique.Tazel.FermeDeCompilation.Server;
using Canonique.Tazel.Reapi;
using Canonique.Tazel.Worker;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Xunit;
using Re = Build.Bazel.Remote.Execution.V2;

namespace Canonique.Tazel.Tests;

/// <summary>Toolchain archives as inputs of remote actions: how commands name them, what is sent, and what comes back.</summary>
[Collection(nameof(TazelHomeCollection))]
public sealed class RemoteToolchainTests : IDisposable
{
    private static readonly string Sha = new('a', 64);
    private static readonly string Other = new('b', 64);

    // Writes the "object" of a source: the header of the toolchain and the source itself. Its depfile names the header
    // as compilers do, by the way they found it, and on a worker one of that machine.
    private const string Compiler = """
        #!/bin/sh
        here=$(dirname "$0")
        [ -f "$here/../lib/tool.h" ] || { echo "no headers beside $0" >&2; exit 9; }
        while [ $# -gt 0 ]; do
          case "$1" in
            -MF) dep=$2; shift ;;
            -o) out=$2; shift ;;
            -c) src=$2; shift ;;
            rcsD) out=$2; shift; cat "$2" > "$out"; exit 0 ;;
          esac
          shift
        done
        cat "$here/../lib/tool.h" "$src" > "$out"
        case "$here" in /*) full=$here ;; *) full=$PWD/$here ;; esac
        case "$PWD" in */scratch/*) theirs=/usr/include/of-the-worker.h ;; *) theirs= ;; esac
        printf '%s: %s \\\n  %s/../lib/tool.h %s/../lib/more.h \\\n  %s\n' "$out" "$src" "$here" "$full" "$theirs" > "$dep"
        """;

    // Short: the path of a Unix socket has at most about a hundred bytes.
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tt-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _store;
    private readonly string _top;

    public RemoteToolchainTests()
    {
        _store = Path.Combine(_root, "home", "Toolchains");
        _top = Unpack(_store, Sha);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // An archive in the store, as if it had been fetched.
    private static string Unpack(string store, string sha256)
    {
        var top = Path.Combine(store, sha256, "llvm-1");
        Write(Path.Combine(top, "bin", "cc"), Compiler.ReplaceLineEndings("\n"));
        Write(Path.Combine(top, "lib", "tool.h"), "// tool\n");
        Write(Path.Combine(top, "lib", "more.h"), "// tool\n");
        Directory.CreateDirectory(Path.Combine(top, "empty"));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(Path.Combine(top, "bin", "cc"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.CreateSymbolicLink(Path.Combine(top, "bin", "c++"), "cc");
        }

        File.WriteAllText(Path.Combine(store, sha256, ".tazel-complete"), "llvm-1");
        return top;
    }

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private RemoteToolchains Toolchains(string? store = null) => new(new Digests(), store ?? _store);

    private string In(string path) => Path.Combine([_top, .. path.Split('/')]);

    private BuildAction Compile(params string[] flags)
    {
        Write(Path.Combine(_root, "work", "a.c"), "int a;\n");
        return new BuildAction
        {
            Description = "compile a.c",
            Command = [In("bin/cc"), .. flags, "-MD", "-MF", "out/a.d", "-c", "a.c", "-o", "out/a.o"],
            Directory = Path.Combine(_root, "work"),
            Inputs = ["a.c"],
            Outputs = ["out/a.o"],
            Depfile = "out/a.d",
        };
    }

    [Fact]
    public void ACommandNamesItsToolchainsBelowTheInputRoot()
    {
        var there = $".tazel-toolchains/{Sha}";
        var translated = Toolchains().Translate(
        [
            In("bin/cc"), $"--sysroot={_top}", $"-I{In("lib")}", $"-Wl,-rpath,{In("lib")},-z,now", $"{In("lib")}:{In("bin")}", In("lib"), "-c", "a.c", "",
        ]);

        Assert.Equal(
        [
            $"{there}/bin/cc", $"--sysroot={there}", $"-I{there}/lib", $"-Wl,-rpath,{there}/lib,-z,now", $"{there}/lib:{there}/bin", $"{there}/lib", "-c", "a.c", "",
        ], translated.Arguments);
        Assert.Equal([Sha], translated.Archives);
        Assert.True(translated.HasProgram);
    }

    [Fact]
    public void WhatIsNoFileOfAWholeArchiveStaysAsItIs()
    {
        Directory.CreateDirectory(Path.Combine(_store, Other, "half"));
        string[] command =
        [
            "cc", _store, Path.Combine(_store, "short"), Path.Combine(_store, Other, "half", "cc"), _top + "-more/cc", "/mnt" + In("bin/cc"),
        ];
        var translated = Toolchains().Translate(command);
        Assert.Equal(command, translated.Arguments);
        Assert.Empty(translated.Archives);
        Assert.False(translated.HasProgram);
    }

    [Fact]
    public void AnActionOfAnArchiveMayRunRemotelyUnlessItNamesAnotherPathOfThisHost()
    {
        var toolchains = Toolchains();
        Assert.Null(ReapiActions.WhyLocal(Compile($"--sysroot={_top}"), toolchains));
        Assert.StartsWith($"it runs {In("bin/cc")}, a tool of this host", ReapiActions.WhyLocal(Compile()), StringComparison.Ordinal);
        Assert.Contains("--sysroot=/opt/sdk", ReapiActions.WhyLocal(Compile("--sysroot=/opt/sdk"), toolchains), StringComparison.Ordinal);
        // No option of the kind the check knows, and yet a path of the store.
        var hidden = $"-Wl,-rpath,{Path.Combine(_store, "elsewhere")}";
        Assert.Contains(hidden, ReapiActions.WhyLocal(Compile(hidden), toolchains), StringComparison.Ordinal);

        var compile = Compile();
        BuildAction With(string variable) => new()
        {
            Description = compile.Description, Command = compile.Command, Directory = compile.Directory, Inputs = compile.Inputs,
            Outputs = compile.Outputs, Environment = new Dictionary<string, string> { [variable] = $"/usr/bin:{In("bin")}" },
        };
        Assert.Equal("its PATH names a toolchain archive of this host", ReapiActions.WhyLocal(With("PATH"), toolchains));
        Assert.Null(ReapiActions.WhyLocal(With("HOME"), toolchains));
    }

    [Fact]
    public async Task TheArchiveIsAnInputAndTheActionIsTheSameWhereverItWasUnpacked()
    {
        var digests = new Digests();
        var action = Compile($"--sysroot={_top}");
        var form = await new RemoteToolchains(digests, _store).FormOfAsync(action, Cancel);
        var built = ReapiActions.Build(action, digests, Platform.LinuxAmd64, form: form)!;

        var tree = Assert.Single(built.Toolchains);
        var messages = built.Blobs.Concat(tree.Blobs).ToDictionary(blob => blob.Digest, blob => blob.Bytes ?? File.ReadAllBytes(blob.Path!));
        Re.Directory At(Re.Digest digest) => Re.Directory.Parser.ParseFrom(messages[Digest.From(digest)]);
        var root = At(Re.Action.Parser.ParseFrom(built.Action).InputRootDigest);
        Assert.Equal("a.c", Assert.Single(root.Files).Name);
        var archives = At(Assert.Single(root.Directories, directory => directory.Name == ".tazel-toolchains").Digest);
        var archive = At(Assert.Single(archives.Directories, directory => directory.Name == Sha).Digest);
        Assert.Equal(["bin", "empty", "lib"], archive.Directories.Select(directory => directory.Name));
        var bin = At(archive.Directories[0].Digest);
        Assert.Equal("cc", Assert.Single(bin.Files).Name);
        if (!OperatingSystem.IsWindows())
        {
            Assert.True(bin.Files[0].IsExecutable);
            Assert.Equal(("c++", "cc"), (Assert.Single(bin.Symlinks).Name, bin.Symlinks[0].Target));
            Assert.False(At(archive.Directories[2].Digest).Files[0].IsExecutable);
        }

        // It is no tool of this host, and nothing of the store's path is sent.
        Assert.DoesNotContain(Re.Action.Parser.ParseFrom(built.Action).Platform.Properties, property => property.Name == ReapiActions.HostToolProperty);
        Assert.DoesNotContain(_root, Re.Command.Parser.ParseFrom(built.Command).ToString(), StringComparison.Ordinal);

        var elsewhere = Path.Combine(_root, "other home");
        var top = Unpack(elsewhere, Sha);
        var moved = new BuildAction
        {
            Description = action.Description, Command = [.. action.Command.Select(part => part.Replace(_top, top, StringComparison.Ordinal))],
            Directory = action.Directory, Inputs = action.Inputs, Outputs = action.Outputs, Depfile = action.Depfile,
        };
        var there = await new RemoteToolchains(digests, elsewhere).FormOfAsync(moved, Cancel);
        Assert.Equal(built.ActionDigest, ReapiActions.Build(moved, digests, Platform.LinuxAmd64, form: there)!.ActionDigest);

        File.AppendAllText(In("lib/tool.h"), "// changed\n");
        var changed = new Digests();
        Assert.NotEqual(built.ActionDigest, ReapiActions.Build(action, changed, Platform.LinuxAmd64,
            form: await new RemoteToolchains(changed, _store).FormOfAsync(action, Cancel))!.ActionDigest);
    }

    [Fact]
    public async Task AProjectThatHasTheDirectoryItselfCannotSendAnArchiveThere()
    {
        var digests = new Digests();
        var action = Compile();
        Write(Path.Combine(action.Directory, ".tazel-toolchains", "mine"), "x");
        var both = new BuildAction
        {
            Description = action.Description, Command = action.Command, Directory = action.Directory,
            Inputs = ["a.c", ".tazel-toolchains/mine"], Outputs = action.Outputs,
        };
        Assert.Null(ReapiActions.Build(both, digests, Platform.LinuxAmd64, form: await new RemoteToolchains(digests, _store).FormOfAsync(both, Cancel)));
    }

    [Fact]
    public async Task ALinkThatNamesAPathOfThisHostCannotBeSent()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "links need a privilege there");
        File.CreateSymbolicLink(In("lib/host"), "/etc/hostname");
        var error = await Assert.ThrowsAsync<IOException>(() => Toolchains().FormOfAsync(Compile(), Cancel));
        Assert.Contains("only relative links can be inputs", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ADepfileNamesTheToolchainWhereItIsHere()
    {
        var there = $".tazel-toolchains/{Sha}";
        var (translated, namedServerFiles) = Toolchains().TranslateDepfile(
            $"out/a.o: a.c with\\ space.h pa$$th.h \\\n  {there}/bin/../lib/tool.h /build/7/root/{there}/lib/more.h \\\n" +
            $"  /build/7/root/b.h /usr/include/stdio.h .tazel-toolchains/{Other}/x.h\n");

        Assert.StartsWith("out/a.o:", translated, StringComparison.Ordinal);
        Assert.Equal(
            ["a.c", "with space.h", "pa$th.h", _top + "/bin/../lib/tool.h", _top + "/lib/more.h", "b.h", $".tazel-toolchains/{Other}/x.h"],
            Depfiles.Inputs(translated).Select(input => OperatingSystem.IsWindows() ? input.Replace("\\\\", "\\", StringComparison.Ordinal) : input));
        Assert.True(namedServerFiles);
        Assert.Equal(("no depfile", false), Toolchains().TranslateDepfile("no depfile"));
        Assert.False(Toolchains().TranslateDepfile($"a.o: a.c /root/{there}/lib/tool.h\n").NamedServerFiles);
    }

    /// <summary>A build whose compiler is in an archive, with a Ferme and a worker, here on this machine.</summary>
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public async Task ABuildWithAnArchiveRunsOnAWorkerAndIsCurrentAfterwards()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "a worker runs on Linux");
        var was = Environment.GetEnvironmentVariable(TazelHome.Variable);
        Environment.SetEnvironmentVariable(TazelHome.Variable, Path.Combine(_root, "home"));
        const string ModuleFile = TemporaryModule.ModuleFile + "\ntoolchains = Toolchains.Define(\"//toolchains:cc\");\n";
        using var module = new TemporaryModule()
            .Write("toolchains/BUILD.csx", $$"""
                using Canonique.Tazel.Dsl.Build.Toolchain.Prelude;
                using Canonique.Tazel.Dsl.Common;
                var llvm = Toolchain.Archive("https://example.com/llvm-1.tar.xz", "{{Sha}}");
                CC.Toolchain("cc", new()
                {
                    ExecutionPlatform = Platform.{{TemporaryModule.HostPlatformMember}}, TargetPlatform = Platform.{{TemporaryModule.HostPlatformMember}},
                    Sysroot = llvm.Directory("lib"),
                    Tools = new() { CCompiler = llvm.File("bin/cc"), CppCompiler = llvm.File("bin/c++"), Archiver = llvm.File("bin/cc") },
                });
                """)
            .Write("BUILD.csx", """
                using Canonique.Tazel.Dsl.Build.Prelude;
                CC.StaticLibrary("a", new() { Sources = ["a.c", "b.cpp"], Headers = ["a.h"] });
                """)
            .Write("a.h", "int a(void);\n").Write("a.c", "int a(void) { return 1; }\n").Write("b.cpp", "int b;\n");

        var settings = new FermeSettings { Directory = Path.Combine(_root, "ferme"), Limits = new StoreLimits(1 << 26, 1 << 24, 0), Execution = new SchedulerSettings() };
        using var ferme = FermeStore.Open(settings.Directory, settings.Limits);
        var address = $"grpc+unix://{_root}/s";
        await using var app = FermeServer.Create(settings, ferme, web => web.ConfigureKestrel(kestrel => FermeServer.Listen(kestrel, new Uri(address), null)));
        await app.StartAsync(Cancel);
        string Token(Scopes scopes) => new TokenFile(Path.Combine(settings.Directory, "tokens")).Create($"{Guid.NewGuid():N}", scopes, DateTimeOffset.UnixEpoch);

        using var channel = GrpcChannel.For(new Uri(address), Token(Scopes.Worker));
        using var client = new ReapiClient(channel, "");
        var roomy = new DiskSpace(0, () => long.MaxValue);
        using var inputs = new InputCache(Path.Combine(_root, "inputs"), 1 << 24, roomy, client.ReadAsync, client.ReadSmallAsync);
        var runner = new WorkerTests.Runner();
        var limits = new ActionLimits(1000, 1 << 22, 1 << 22);
        using var trees = new KeptTrees(Path.Combine(_root, "trees"), 1 << 22, limits, roomy, inputs);
        var executor = new ActionExecutor(inputs, client.UploadAsync, runner, Directory.CreateDirectory(Path.Combine(_root, "scratch")).FullName,
            limits, roomy, TimeProvider.System, trees);
        var connected = new TaskCompletionSource();
        using var stop = new CancellationTokenSource();
        var worker = new WorkerSession(channel, new WorkerOffer("w1", 2, [new("OSFamily", "linux"), new("ISA", Host.Platform.Cpu == Cpu.Amd64 ? "x86-64" : "aarch64")]),
            executor.ExecuteAsync, said => connected.TrySetResult(), TimeProvider.System).RunAsync(CancellationToken.None, stop.Token);
        try
        {
            await connected.Task.WaitAsync(TimeSpan.FromSeconds(30), Cancel);
            var cached = ModuleFile + $$"""

                cache = Cache.Define(new() { Remote = Remote.From("{{address}}", new() { Write = true, Token = "{{Token(Scopes.CacheRead | Scopes.CacheWrite)}}" }) });
                """;
            module.Write("MODULE.csx", cached + $$"""

                execution = Execution.Define(new() { Remote = Remote.From("{{address}}", new() { Token = "{{Token(Scopes.Execute | Scopes.CacheRead)}}" }) });
                """);

            var (status, output) = await module.TazelAsync(".", "build", "//:a", "--remote-required");
            Assert.True(status == 0, output);
            Assert.Contains("Compiling //:a a.c (remote", output, StringComparison.Ordinal);
            Assert.Equal(3, runner.Started);
            Assert.Single(Directory.GetDirectories(Path.Combine(_root, "trees")));
            // The library is in the directory of its package and in that of its action.
            string Made() => Assert.Single(Directory.GetFiles(module.Root, "liba.a", SearchOption.AllDirectories).Select(File.ReadAllText).Distinct());
            var made = Made();
            Assert.StartsWith("// tool\nint ", made, StringComparison.Ordinal);

            (status, output) = await module.TazelAsync(".", "build", "//:a", "--remote-required");
            Assert.True(status == 0, output);
            Assert.Equal(3, runner.Started);
            Assert.DoesNotContain("Compiling", output, StringComparison.Ordinal);

            // A header the first run found by itself, in the toolchain.
            File.AppendAllText(In("lib/more.h"), "// more\n");
            (status, output) = await module.TazelAsync(".", "build", "//:a", "--remote-required");
            Assert.True(status == 0, output);
            Assert.Contains("Compiling //:a a.c (remote", output, StringComparison.Ordinal);

            // The same bytes as when it runs here.
            (status, output) = await module.TazelAsync(".", "build", "//:a", "--nocache", "--noremote");
            Assert.True(status == 0, output);
            Assert.DoesNotContain("(remote", output, StringComparison.Ordinal);
            Assert.Equal(made, Made());

            // The remote cache got the library, and not the objects: their compilation read a header of the worker.
            module.Write("MODULE.csx", cached);
            Directory.Delete(Path.Combine(module.Root, ".tazel"), recursive: true);
            (status, output) = await module.TazelAsync(".", "build", "//:a");
            Assert.True(status == 0, output);
            Assert.DoesNotContain("a.c (remote cache)", output, StringComparison.Ordinal);
            Assert.Contains("Archiving //:a (remote cache)", output, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(TazelHome.Variable, was);
            await stop.CancelAsync();
            await worker.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
        }
    }
}

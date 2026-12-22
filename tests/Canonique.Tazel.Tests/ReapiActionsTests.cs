// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Canonique.Tazel.Cache;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Reapi;
using Xunit;
using Re = Build.Bazel.Remote.Execution.V2;

namespace Canonique.Tazel.Tests;

/// <summary>The REAPI form of an action (Remote.md §2) and the rules for running it remotely (§4).</summary>
public sealed class ReapiActionsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tazel-reapi-").FullName;

    public ReapiActionsTests()
    {
        Write("tools/cc", "#!/bin/sh\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(Path.Combine(_root, "tools/cc"),
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Write("src/a.c", "int a;\n");
        Write("src/b/c.h", "int c;\n");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Write(string path, string text)
    {
        var full = Path.Combine(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private BuildAction Action(IReadOnlyList<string>? command = null, IReadOnlyList<string>? inputs = null,
        IReadOnlyList<string>? outputs = null, IReadOnlyDictionary<string, string>? environment = null) => new()
    {
        Description = "compile a.c",
        Command = command ?? ["tools/cc", "-c", "src/a.c", "-o", "out/a.o", ""],
        Directory = _root,
        Inputs = inputs ?? ["tools/cc", "src/a.c", "src/b/c.h"],
        Outputs = outputs ?? ["out/a.o"],
        Depfile = "out/a.d",
        Environment = environment ?? new Dictionary<string, string> { ["PATH"] = "/usr/bin", ["HOME"] = "/home/me", ["CFLAGS"] = "-O2" },
    };

    [Fact]
    public void AnActionIsWrittenCanonically()
    {
        var built = ReapiActions.Build(Action(), new Digests(), Platform.LinuxAmd64);
        Assert.NotNull(built);
        Assert.Equal(Digest.Of(built.Action), built.ActionDigest);

        var command = Re.Command.Parser.ParseFrom(built.Command);
        Assert.Equal(["tools/cc", "-c", "src/a.c", "-o", "out/a.o", ""], command.Arguments);
        Assert.Equal(["CFLAGS", "PATH"], command.EnvironmentVariables.Select(variable => variable.Name));
        Assert.Equal(["out/a.d", "out/a.o"], command.OutputPaths);
        Assert.Equal(["out/a.d", "out/a.o"], built.OutputPaths);

        var action = Re.Action.Parser.ParseFrom(built.Action);
        Assert.Equal(Digest.Of(built.Command), Digest.From(action.CommandDigest));
        Assert.Equal([("ISA", "x86-64"), ("OSFamily", "linux")],
            action.Platform.Properties.Select(property => (property.Name, property.Value)));
#pragma warning disable CS0612
        Assert.Equal(action.Platform, command.Platform);
#pragma warning restore CS0612

        // The root is the last Directory written; it names src/, which names a.c and b/.
        var root = Re.Directory.Parser.ParseFrom(built.Directories[^1]);
        Assert.Equal(Digest.Of(built.Directories[^1]), Digest.From(action.InputRootDigest));
        Assert.Equal(["src", "tools"], root.Directories.Select(directory => directory.Name));
        var src = built.Directories.Select(bytes => Re.Directory.Parser.ParseFrom(bytes))
            .Single(directory => directory.Files.Any(file => file.Name == "a.c"));
        Assert.Equal(["b"], src.Directories.Select(directory => directory.Name));
        var tools = built.Directories.Select(bytes => Re.Directory.Parser.ParseFrom(bytes))
            .Single(directory => directory.Files.Any(file => file.Name == "cc"));
        Assert.Equal(!OperatingSystem.IsWindows(), tools.Files.Single().IsExecutable);

        Assert.Equal(3, built.Files.Count);
        Assert.Equal(2 + built.Directories.Count + 3, built.Blobs.Count());

        // The same action gives the same digest; another environment gives another.
        Assert.Equal(built.ActionDigest, ReapiActions.Build(Action(), new Digests(), Platform.LinuxAmd64)!.ActionDigest);
        var otherHome = Action(environment: new Dictionary<string, string> { ["PATH"] = "/usr/bin", ["HOME"] = "/home/other", ["CFLAGS"] = "-O2" });
        Assert.Equal(built.ActionDigest, ReapiActions.Build(otherHome, new Digests(), Platform.LinuxAmd64)!.ActionDigest);
        var otherFlags = Action(environment: new Dictionary<string, string> { ["CFLAGS"] = "-O0" });
        Assert.NotEqual(built.ActionDigest, ReapiActions.Build(otherFlags, new Digests(), Platform.LinuxAmd64)!.ActionDigest);
        Assert.NotEqual(built.ActionDigest, ReapiActions.Build(Action(), new Digests(), Platform.LinuxAarch64)!.ActionDigest);
    }

    [Fact]
    public void TheOperatingSystemAndArchitectureArePlatformProperties()
    {
        string Properties(Platform platform) => string.Join(",", Re.Action.Parser
            .ParseFrom(ReapiActions.Build(Action(), new Digests(), platform)!.Action).Platform.Properties
            .Select(property => $"{property.Name}={property.Value}"));
        Assert.Equal("ISA=aarch64,OSFamily=linux", Properties(Platform.LinuxAarch64));
        Assert.Equal("ISA=x86-64,OSFamily=windows", Properties(Platform.WindowsX64));
        Assert.Equal("ISA=x86-64,OSFamily=macos", Properties(Platform.MacOSX86_64));
    }

    [Fact]
    public async Task ADeclaredPlatformSendsItsCpuConstraintsAndExecProperties()
    {
        using var module = new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile)
            .Write("platforms/BUILD.csx", """
                using Canonique.Tazel.Dsl.Build.Prelude;
                using Canonique.Tazel.Dsl.Common;
                var riscv64 = Cpu.Define("riscv64", new() { ClangTriple = "riscv64", ZigTarget = "riscv64" });
                var gpu = Constraint.Setting("gpu", defaultValue: "none");
                Platform.Define("board", new() { Os = Os.Linux, Cpu = riscv64, Abi = Abi.Musl, Constraints = [Constraint.Value(gpu, "cuda")],
                    ExecProperties = new() { ["container-image"] = "docker://example/board:1" } });
                """);
        var platform = await Project.Workspace.LoadPlatformAsync(module.Root, "//platforms:board", BuildMode.Debug,
            Cli.Commands.TazelVersion);
        var built = ReapiActions.Build(Action(), new Digests(), platform);
        Assert.NotNull(built);
        var properties = Re.Action.Parser.ParseFrom(built.Action).Platform.Properties.ToDictionary(p => p.Name, p => p.Value);
        Assert.Equal("riscv64", properties["ISA"]);
        Assert.Equal("linux", properties["OSFamily"]);
        Assert.Equal("cuda", properties["gpu"]);
        Assert.Equal("docker://example/board:1", properties["container-image"]);
    }

    [Fact]
    public void AHostToolBindsTheResultToItsDigest()
    {
        var tool = Path.Combine(_root, "tools/cc");
        var built = ReapiActions.Build(Action(command: [tool, "-c", "src/a.c"]), new Digests(), Platform.LinuxAmd64);
        Assert.NotNull(built);
        var properties = Re.Action.Parser.ParseFrom(built.Action).Platform.Properties.ToDictionary(p => p.Name, p => p.Value);
        Assert.Equal(new Digests().Of(tool), properties[ReapiActions.HostToolProperty]);
        Assert.Null(ReapiActions.Build(Action(command: [Path.Combine(_root, "missing"), "-c"]), new Digests(), Platform.LinuxAmd64));
    }

    [Theory]
    [InlineData("/abs/out.o")]
    [InlineData("../out.o")]
    [InlineData("out/./a.o")]
    public void AnOutputOutsideTheRootCannotRunRemotely(string output) =>
        Assert.Null(ReapiActions.Build(Action(outputs: [output]), new Digests(), Platform.LinuxAmd64));

    [Fact]
    public void AnInputThatCannotBeReadOrCollidesCannotRunRemotely()
    {
        Assert.Null(ReapiActions.Build(Action(inputs: ["tools/cc", "src/missing.c"]), new Digests(), Platform.LinuxAmd64));
        Assert.Null(ReapiActions.Build(Action(inputs: ["tools/cc", "../a.c"]), new Digests(), Platform.LinuxAmd64));
        // A directory is not an input file: its digest cannot be read.
        Assert.Null(ReapiActions.Build(Action(inputs: ["src/b", "src/b/c.h"]), new Digests(), Platform.LinuxAmd64));
    }

    [Fact]
    public void WhyAnActionStaysLocal()
    {
        Assert.Null(ReapiActions.WhyLocal(Action()));
        Assert.Equal("it runs inside Tazel", ReapiActions.WhyLocal(new BuildAction
        {
            Description = "d", Command = ["x"], Directory = _root, Inputs = [], Outputs = [],
            Work = _ => Task.FromResult<ProcessResult>(null!),
        }));
        var hostTool = OperatingSystem.IsWindows() ? @"C:\tools\cc.exe" : "/usr/bin/cc";
        Assert.StartsWith($"it runs {hostTool}", ReapiActions.WhyLocal(Action(command: [hostTool])), StringComparison.Ordinal);
        Assert.Contains("is not one of its inputs", ReapiActions.WhyLocal(Action(command: ["tools/ld"])), StringComparison.Ordinal);
        Assert.Contains("-I/usr/include", ReapiActions.WhyLocal(Action(command: ["tools/cc", "-I/usr/include"])), StringComparison.Ordinal);
        Assert.Contains("--sysroot=/opt/sdk", ReapiActions.WhyLocal(Action(command: ["tools/cc", "--sysroot=/opt/sdk"])), StringComparison.Ordinal);
        Assert.Contains("API_TOKEN", ReapiActions.WhyLocal(Action(environment: new Dictionary<string, string> { ["API_TOKEN"] = "x" })),
            StringComparison.Ordinal);
        Assert.Null(ReapiActions.WhyLocal(Action(environment: new Dictionary<string, string> { ["HOME"] = "/home/me" })));
    }

    [Fact]
    public void PathsArePortableAndRelative()
    {
        Assert.Equal("a/b", ReapiActions.Portable("a\\b"));
        Assert.True(ReapiActions.IsRelative("a/b.c"));
        Assert.False(ReapiActions.IsRelative(""));
        Assert.False(ReapiActions.IsRelative("a//b"));
        Assert.False(ReapiActions.IsRelative("C:/a"));
        Assert.False(ReapiActions.IsRelative("a\\b"));
        Assert.Equal(["out/a.o", "out/a.d"], ReapiActions.Wanted(Action()));
    }
}

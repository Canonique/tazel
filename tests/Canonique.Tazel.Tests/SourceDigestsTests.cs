// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Options;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>That Clang's debug information leaves the digests of the sources out, unless someone wants them.</summary>
[Collection("environment")]
public sealed class SourceDigestsTests : IDisposable
{
    private readonly TemporaryModule _module = new();
    private readonly string? _home = Environment.GetEnvironmentVariable("TAZEL_HOME");

    public SourceDigestsTests() => Environment.SetEnvironmentVariable("TAZEL_HOME", Path.Combine(_module.Root, "home"));

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TAZEL_HOME", _home);
        _module.Dispose();
    }

    [Theory]
    [InlineData(true, "clang", "-g")]
    [InlineData(true, "clang", "-ggdb3", "-gdwarf-5")]
    [InlineData(false, "clang", "-O2")]
    [InlineData(false, "clang", "-g", "-g0")]
    [InlineData(false, "clang", "-g", "-gdwarf-4")]
    [InlineData(false, "clang", "-g", "-Xclang", "-gsrc-hash=none")]
    public void DigestsAreInDebugInformationOfDwarf5(bool there, params string[] command) => Assert.Equal(there, SourceDigests.AreIn(command));

    [Fact]
    public void ACommandThatLeavesThemOutLooksAtTheCode()
    {
        Assert.True(CodeText.IsEnoughFor(["clang", "-g", .. SourceDigests.Off], isClang: true));
        Assert.False(CodeText.IsEnoughFor(["clang", "-g", .. SourceDigests.Off, "-Xclang", "-other"], isClang: true));
        Assert.False(CodeText.IsEnoughFor(["clang", "-g", "-Xclang"], isClang: true));
    }

    [Theory]
    [InlineData("exit 1", false)]
    // It takes the option and writes the digest all the same.
    [InlineData("cp source.c source.o", false)]
    [InlineData("echo same > source.o", true)]
    [InlineData("exit 0", false)]
    public void ACompilerIsBelievedByWhatItWrites(string script, bool believed)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the compiler is a shell script");
        _module.Write("clang", "#!/bin/sh\n" + script + "\n");
        var clang = Path.Combine(_module.Root, "clang");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(clang, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Assert.Equal(believed, SourceDigests.CanBeLeftOut(clang));
        Assert.Equal(believed ? "yes" : "no", File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(_module.Root, "home", "Cache", "source-digests")))));
    }

    [Theory]
    [InlineData("", null, false)]
    [InlineData("", "--source-digests", true)]
    [InlineData("source-digests: true;\n", null, true)]
    [InlineData("source-digests: true;\n", "--nosource-digests", false)]
    public async Task ACommentCompilesInTheDebugModeOnlyWithThem(string options, string? flag, bool compiles)
    {
        Assert.SkipWhen(Host.Which("clang") is not { } clang || !OperatingSystem.IsLinux() || !SourceDigests.CanBeLeftOut(clang),
            "no clang here that can leave them out");
        _module.Write("tazel_options.txt", options);
        _module.Write("MODULE.csx", TemporaryModule.ModuleFile);
        _module.Write("BUILD.csx", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.Executable("app", new() { Sources = ["main.c"] });
            """);
        _module.Write("main.c", "int main(void) { return 0; } // one\n");
        await BuildAsync();
        var written = Written();

        _module.Write("main.c", "int main(void) { return 0; } // another\n");
        await BuildAsync();

        Assert.Equal(compiles, written != Written());

        async Task BuildAsync()
        {
            var (status, output) = await _module.TazelAsync(".", ["build", "//:app", .. flag is null ? Array.Empty<string>() : [flag]]);
            Assert.True(status == 0, output);
        }

        DateTime Written() => File.GetLastWriteTimeUtc(
            Directory.GetFiles(Path.Combine(_module.Root, ".tazel", "build"), "main.c.o", SearchOption.AllDirectories).Single());
    }

    [Fact]
    public void AConditionOfTheFileSeesThePlatformOfTheBuild()
    {
        _module.Write("tazel_options.txt", ".if target_system.os == \"windows\"\nsource-digests: true;\n.end\n");

        Assert.True(Commands.SourceDigestsOf(new BuildFlags(), _module.Root, Platform.WindowsX64));
        Assert.False(Commands.SourceDigestsOf(new BuildFlags(), _module.Root, Platform.LinuxAmd64));
        Assert.False(Commands.SourceDigestsOf(new BuildFlags { SourceDigests = false }, _module.Root, Platform.WindowsX64));
    }

    [Fact]
    public async Task ACommandThatLooksAtTheBytesAnywayKeepsThem()
    {
        Assert.SkipWhen(Host.Which("clang") is not { } clang || !OperatingSystem.IsLinux() || !SourceDigests.CanBeLeftOut(clang),
            "no clang here that can leave them out");
        _module.Write("MODULE.csx", TemporaryModule.ModuleFile);
        _module.Write("main.c", "int main(void) { return 0; }\n");
        foreach (var (option, leftOut) in new[] { ("-Wall", true), ("-save-temps", false) })
        {
            _module.Write("BUILD.csx", $$"""
                using Canonique.Tazel.Dsl.Build.Prelude;
                CC.Executable("app", new() { Sources = ["main.c"], CompilerOptions = ["{{option}}"] });
                """);

            var (status, output) = await _module.TazelAsync(".", "aquery", "//:app");

            Assert.True(status == 0, output);
            Assert.Equal(leftOut, output.Contains(SourceDigests.Off[1], StringComparison.Ordinal));
        }
    }

    [Fact]
    public void TheSettingIsReadAndPutsOutputsApart()
    {
        Assert.False(TazelOptionsFile.Parse("").SourceDigests);
        Assert.True(TazelOptionsFile.Parse("source-digests: true;").SourceDigests);
        Assert.Null(FlagsOf("build", "//:app").SourceDigests);
        Assert.False(FlagsOf("build", "--source-digests", "--nosource-digests", "//:app").SourceDigests);

        Assert.NotEqual(OutputLayout.ConfigurationFingerprint(new BuildOptions()),
            OutputLayout.ConfigurationFingerprint(new BuildOptions { SourceDigests = true }));

        static BuildFlags FlagsOf(params string[] arguments) => Assert.IsType<BuildCommand>(CommandLine.Parse(arguments)).Flags;
    }
}

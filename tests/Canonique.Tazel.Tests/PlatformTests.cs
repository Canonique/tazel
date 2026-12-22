// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Common;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>Platforms as constraint values, the platforms a module declares, and <c>tazel toolchain</c> (Platforms.md §1-§3).</summary>
public sealed class PlatformTests
{
    private const string Platforms = """
        using Canonique.Tazel.Dsl.Build.Prelude;
        using Canonique.Tazel.Dsl.Common;
        var riscv64 = Cpu.Define("riscv64", new() { PointerBits = 64, Endian = Endian.Little, ClangTriple = "riscv64", ZigTarget = "riscv64" });
        var gpu = Constraint.Setting("gpu", defaultValue: "none");
        var cuda = Constraint.Value(gpu, "cuda");
        Platform.Define("board", new() { Os = Os.Linux, Cpu = riscv64, Abi = Abi.Musl, Constraints = [cuda] });
        Platform.Define("plain", new() { Os = Os.Linux, Cpu = Cpu.Amd64, Abi = Abi.Gnu, Constraints = [Constraint.Value(gpu, "none")] });
        """;

    private static TemporaryModule Module(string platforms = Platforms) => new TemporaryModule()
        .Write("MODULE.csx", TemporaryModule.ModuleFile + "\nplatforms = Platforms.Define((\"board\", \"//platforms:board\"));\n")
        .Write("platforms/BUILD.csx", platforms)
        .Write("BUILD.csx", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.Executable("app", new() { Sources = ["main.c"] });
            """)
        .Write("main.c", "int main(void) { return 0; }\n");

    [Fact]
    public async Task WhichNamesTheConstraintsAndWhyNoToolchainFits()
    {
        using var module = Module();
        foreach (var name in new[] { "board", "//platforms:board" })
        {
            var (status, output) = await module.TazelAsync(".", "--color", "never", "toolchain", "which", $"--platform={name}");
            Assert.Equal(0, status);
            Assert.Contains("//platforms:board (os=linux, cpu=riscv64, abi=musl, gpu=cuda)", output, StringComparison.Ordinal);
            Assert.Contains("picks none: no C and C++ toolchain of MODULE.csx runs on", output, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ThisMachinesPlatformTakesItsOwnTools()
    {
        using var module = Module();
        var (status, output) = await module.TazelAsync(".", "--color", "never", "toolchain", "which", $"--platform={Host.Platform.Name()}");
        Assert.Equal(0, status);
        Assert.Contains("the platform is this machine's, so its own tools", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ListSaysWhenNoToolchainIsRegistered()
    {
        using var module = Module();
        var (status, output) = await module.TazelAsync(".", "--color", "never", "toolchain", "list");
        Assert.Equal(0, status);
        Assert.Contains("MODULE.csx registers no toolchain", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ABuildForAPlatformWithoutAToolchainStopsWithTheReason()
    {
        using var module = Module();
        var (status, output) = await module.TazelAsync(".", "--color", "never", "build", "//:app", "--platform=board");
        Assert.Equal(1, status);
        Assert.Contains("no C and C++ toolchain of MODULE.csx runs on", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUnknownPlatformNameIsRefused()
    {
        using var module = Module();
        var (status, output) = await module.TazelAsync(".", "--color", "never", "toolchain", "which", "--platform=nowhere");
        Assert.NotEqual(0, status);
        Assert.Contains("nowhere", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Platform.Define(\"p\", new() { Os = Os.Linux });", "needs its Os and its Cpu")]
    [InlineData("var s = Constraint.Setting(\"s\"); Platform.Define(\"p\", new() { Os = Os.Linux, Cpu = Cpu.Amd64, Constraints = [Constraint.Value(s, \"a\"), Constraint.Value(s, \"b\")] });", "has two values of")]
    [InlineData("Platform.Define(\"p\", new() { Os = Os.Linux, Cpu = Cpu.Amd64, Constraints = [Os.Windows] });", "set Os, Cpu and Abi by their properties")]
    [InlineData("Platform.Define(\"p\", null!);", "needs its settings")]
    public async Task AWrongPlatformIsAnErrorOfItsBuildFile(string declaration, string said)
    {
        using var module = new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile)
            .Write("platforms/BUILD.csx", "using Canonique.Tazel.Dsl.Build.Prelude;\nusing Canonique.Tazel.Dsl.Common;\n" + declaration + "\n");
        var (status, output) = await module.TazelAsync(".", "--color", "never", "toolchain", "which", "--platform=//platforms:p");
        Assert.NotEqual(0, status);
        Assert.Contains(said, output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConstraintValuesChooseTargetsAndConditions()
    {
        using var module = new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile)
            .Write("BUILD.csx", $$"""
                using Canonique.Tazel.Dsl.Build.Prelude;
                using Canonique.Tazel.Dsl.Common;
                CC.Executable("app", new() { Sources = ["main.c"] });
                CC.Executable("other_abi", new() { Sources = ["main.c"], TargetConstraints = [Abi.{{(Host.Platform.Abi == Abi.Musl ? "Gnu" : "Musl")}}] });
                if (Build.Platform.Has(Os.{{Host.Platform.Os.Kind}})) { CC.Executable("this_os", new() { Sources = ["main.c"] }); }
                """)
            .Write("main.c", "int main(void) { return 0; }\n");
        var (status, output) = await module.TazelAsync(".", "--color", "never", "cquery", "//...");
        Assert.Equal(0, status);
        Assert.Contains("//:app (", output, StringComparison.Ordinal);
        Assert.Contains("//:this_os (", output, StringComparison.Ordinal);
        Assert.DoesNotContain("//:other_abi", output, StringComparison.Ordinal);
    }

    [Fact]
    public void APlatformIsItsConstraintValues()
    {
        Assert.Equal(Platform.LinuxAmd64, Platform.LinuxAmd64);
        Assert.NotEqual(Platform.LinuxAmd64, Platform.LinuxMuslAmd64);
        Assert.Equal("linux-amd64", Platform.LinuxAmd64.Name());
        Assert.True(Platform.LinuxAmd64.Has(Os.Linux));
        Assert.True(Platform.LinuxAmd64.Has(Abi.Gnu));
        Assert.False(Platform.LinuxAmd64.Has(Abi.Musl));
        Assert.Equal(OS.Windows, Platform.WindowsGnuX64.GetOS());
        Assert.Equal(Abi.Mingw, Platform.WindowsGnuX64.Abi);
        Assert.Equal(Platform.LinuxAmd64.Identity, Platform.LinuxAmd64.Identity);
        Assert.Contains("os=linux", Platform.LinuxAmd64.Identity, StringComparison.Ordinal);
        Assert.All(Dsl.Common.Platforms.BuiltIn, platform => Assert.True(platform.IsBuiltIn));
        Assert.Equal(Dsl.Common.Platforms.BuiltIn.Count, Dsl.Common.Platforms.Names.Count);
    }

    [Fact]
    public void ShortNamesMapToLabels()
    {
        var names = Dsl.Common.Platforms.Define(("board", "//platforms:board"));
        Assert.Equal("//platforms:board", names.LabelOf("board"));
        Assert.Null(names.LabelOf("other"));
    }
}

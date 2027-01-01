// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Threading.Tasks;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>Settings a declaration may not have: the command stops at the BUILD.csx line and says what is wrong.</summary>
public sealed class TargetSettingsErrorTests
{
    [Theory]
    [InlineData("CC.Test(\"t\", new() { Sources = [\"a.c\"], ShardCount = 0 });", "ShardCount is at least 1")]
    [InlineData("CC.Test(\"t\", new() { Sources = [\"a.c\"], Timeout = System.TimeSpan.Zero });", "Timeout must be longer than nothing")]
    [InlineData("CC.Test(\"t\", new() { Sources = [\"a.c\"], Resources = new() { Cpus = 0 } });", "Resources.Cpus is at least 1")]
    [InlineData("CC.Test(\"t\", new() { Sources = [\"a.c\"], Resources = new() { Memory = (-1L).Bytes() } });",
        "Resources.Memory cannot be less than nothing")]
    [InlineData("CC.Test(\"t\", new() { Sources = [\"a.c\"], Resources = new() { Custom = new() { [\"CPU\"] = 2 } } });",
        "Resources.Custom cannot name CPU; Cpus and Memory say how much of it a test takes")]
    [InlineData("CC.Test(\"t\", new() { Sources = [\"a.c\"], Resources = new() { Custom = new() { [\"2gpu\"] = 1 } } });",
        "'2gpu' in Resources.Custom is not a resource name")]
    [InlineData("CC.Test(\"t\", new() { Sources = [\"a.c\"], Resources = new() { Custom = new() { [\"GPU\"] = 0 } } });",
        "Resources.Custom[\"GPU\"] is at least 1")]
    [InlineData("CC.Executable(\"t\", new() { Sources = [\"a.c\"], PreprocessorDefinitions = [\"-DX\"] });",
        "'-DX' is not a macro; write NAME or NAME=value")]
    [InlineData("CC.StaticLibrary(\"t\", new() { Sources = [\"a.c\"], LocalPreprocessorDefinitions = [\"\"] });", "'' is not a macro")]
    [InlineData("Zig.Executable(\"t\", new());", "//:t needs its RootSourceFile")]
    [InlineData("Zig.Executable(\"t\", new() { RootSourceFile = \"a.c\" });", "the RootSourceFile 'a.c' is not a .zig file")]
    [InlineData("Zig.Executable(\"t\", new() { RootSourceFile = \"a.zig\", ModuleImports = new() { [\"a-b\"] = \"//:m\" } });",
        "'a-b' cannot be the name of an @import")]
    public async Task ADeclarationWithASettingItMayNotHaveStopsTheCommand(string declaration, string said)
    {
        using var module = new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile)
            .Write("BUILD.csx", $"""
                using Canonique.Tazel.Dsl.Common;
                using Canonique.Tazel.Dsl.Build.Prelude;
                {declaration}
                """)
            .Write("a.c", "int main(void) { return 0; }\n")
            .Write("a.zig", "pub fn main() void {}\n");

        var (status, output) = await module.TazelAsync(".", "query", "//...");

        Assert.NotEqual(0, status);
        Assert.Contains("BUILD.csx", output, StringComparison.Ordinal);
        Assert.Contains(said, output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Public ish", 1)]
    [InlineData("GPL-2.0", 1)]
    // A license of one's own: tazel push asks for its file.
    [InlineData("Public-ish", 0)]
    public async Task AModuleWhoseLicenseIsNoSpdxExpressionIsRefused(string license, int expected)
    {
        using var module = new TemporaryModule()
            .Write("MODULE.csx", $$"""
                using Canonique.Tazel.Dsl.Module.Prelude;
                module = Module.Define(new() { Group = "com.example", Name = "sample", Version = "0.1.0", License = "{{license}}" });
                """)
            .Write("BUILD.csx", "");

        var (status, output) = await module.TazelAsync(".", "query", "//...");

        Assert.True(status == expected, output);
        Assert.Equal(expected == 1, output.Contains("error[E0509]", StringComparison.Ordinal) && output.Contains(license, StringComparison.Ordinal));
    }
}

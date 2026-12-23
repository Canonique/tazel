// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Threading.Tasks;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>Platforms and constraints named by label: <c>--platform</c> and TargetConstraints, when the label does not lead to one.</summary>
public sealed class PlatformLabelErrorTests
{
    private const string Declarations = """
        using Canonique.Tazel.Dsl.Build.Prelude;
        var accelerator = Constraint.Setting("accelerator", "none");
        Constraint.Value(accelerator, "cuda");
        CC.StaticLibrary("lib", new() { Sources = ["a.c"] });
        """;

    [Theory]
    [InlineData("//:cudaa", "the platform //:cudaa is not declared; did you mean :cuda?")]
    [InlineData("//:cuda", "//:cuda is not a platform; Platform.Define declares one")]
    [InlineData("//nowhere:p", "the platform //nowhere:p is not declared: //nowhere has no BUILD.csx")]
    [InlineData("@other//:p", "is in another module; --platform takes the platforms of this module")]
    [InlineData("//:a b", "the platform //:a b: ")]
    [InlineData("linux-amd46x", "'linux-amd46x' is not a platform; did you mean linux-amd64?")]
    public async Task APlatformLabelThatIsNotAPlatformOfThisModuleIsRefused(string platform, string said)
    {
        using var module = Module(Declarations);

        var (status, output) = await module.TazelAsync(".", "build", "//:lib", $"--platform={platform}");

        Assert.NotEqual(0, status);
        Assert.Contains(said, output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("//:accelerator", "name the constraint setting //:accelerator; name one of its values")]
    [InlineData("//:cudaa", "name //:cudaa, which is not declared; did you mean :cuda?")]
    [InlineData("//:a b", "BUILD.csx")]
    public async Task ATargetConstraintThatNamesNoPlatformOrValueIsRefused(string constraint, string said)
    {
        using var module = Module(Declarations + $"""

            CC.StaticLibrary("bound", new() {"{"} Sources = ["a.c"], TargetConstraints = ["{constraint}"] {"}"});
            """);

        var (status, output) = await module.TazelAsync(".", "query", "//...");

        Assert.NotEqual(0, status);
        Assert.Contains(said, output, StringComparison.Ordinal);
    }

    private static TemporaryModule Module(string build) => new TemporaryModule()
        .Write("MODULE.csx", TemporaryModule.ModuleFile)
        .Write("BUILD.csx", build)
        .Write("a.c", "int a(void) { return 0; }\n");
}

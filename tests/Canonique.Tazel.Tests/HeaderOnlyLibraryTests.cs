// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>Libraries that have headers and no sources.</summary>
public sealed class HeaderOnlyLibraryTests
{
    [Fact]
    public async Task ItHasNoArchiveAndItsUsersBuild()
    {
        Assert.SkipWhen(Host.Which("clang++") is null && Host.Which("g++") is null, "no C++ compiler");
        using var module = new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile)
            .Write("BUILD.csx", """
                using Canonique.Tazel.Dsl.Build.Prelude;
                CC.StaticLibrary("common", new() { Headers = ["include/common.h"], IncludeDirectories = ["include"] });
                CC.StaticLibrary("whole", new() { Headers = ["include/common.h"], AlwaysLink = true, Depends = ["//:common"] });
                CC.StaticLibrary("code", new() { Sources = ["code.cpp"], Depends = ["//:whole"] });
                CC.Executable("app", new() { Sources = ["main.cpp"], Depends = ["//:code"] });
                """)
            .Write("include/common.h", "#define ANSWER 42\nint code();\n")
            .Write("code.cpp", "#include \"common.h\"\nint code() { return ANSWER; }\n")
            .Write("main.cpp", "#include \"common.h\"\nint main() { return code() - ANSWER; }\n");

        var (status, output) = await module.TazelAsync(".", "--color", "never", "build", "//:app");
        Assert.True(status == 0, output);
        Assert.Contains("Archiving //:code", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Archiving //:common", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Archiving //:whole", output, StringComparison.Ordinal);
        Assert.Equal(0, (await module.TazelAsync(".", "run", "//:app")).Status);

        // By itself it is nothing to do.
        (status, output) = await module.TazelAsync(".", "--color", "never", "build", "//:common");
        Assert.True(status == 0, output);
        Assert.Contains("built 1 target", output, StringComparison.Ordinal);
    }
}

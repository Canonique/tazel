// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>Clang finds the headers and libraries of Visual Studio without the variables of a developer prompt.</summary>
[Collection("environment")]
public sealed class VisualStudioTests
{
    // What vcvars64.bat sets and Clang looks at.
    private static readonly string[] OfThePrompt = ["INCLUDE", "LIB", "LIBPATH", "VCToolsInstallDir", "VCINSTALLDIR", "VSINSTALLDIR", "WindowsSdkDir"];

    [Fact]
    public async Task AnyTerminalOfWindowsBuilds()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "other systems have their headers in one place");
        Assert.SkipWhen(Host.Which("clang++") is null, "no Clang");
        var without = OfThePrompt.Select(name => new EnvironmentVariable(name, null)).ToList();
        try
        {
            using var module = new TemporaryModule()
                .Write("MODULE.csx", TemporaryModule.ModuleFile)
                .Write("BUILD.csx", """
                    using Canonique.Tazel.Dsl.Build.Prelude;
                    CC.Executable("app", new() { Sources = ["main.cpp"] });
                    """)
                .Write("main.cpp", "#include <algorithm>\n#include <cstdio>\nint main() { return std::max(std::puts(\"ok\") * 0, 0); }\n");
            var (status, output) = await module.TazelAsync(".", "--color", "never", "build", "//:app");
            Assert.True(status == 0, output);
        }
        finally
        {
            without.ForEach(variable => variable.Dispose());
        }
    }

    [Fact]
    public void TheVariablesOfWindowsAreForWindowsAlone()
    {
        using var data = new EnvironmentVariable("ProgramData", "C:\\ProgramData");
        Assert.Equal(OperatingSystem.IsWindows(), Processes.ForActions().ContainsKey("ProgramData"));
        // The guest of a MicroVM is a Linux of its own.
        Assert.DoesNotContain("ProgramData", GuestCommandRunner.GuestEnvironment(Processes.ForActions()).Keys);
    }
}

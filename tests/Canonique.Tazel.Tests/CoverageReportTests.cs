// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>
/// What <c>tazel coverage</c> says when LLVM's tools fail: the toolchain's clang is the host's one behind a script, with
/// scripts beside it that stand in for <c>llvm-profdata</c> and <c>llvm-cov</c>.
/// </summary>
public sealed class CoverageReportTests
{
    private const string Main = "int main(void) { return 0; }\n";

    [Fact]
    public async Task ProfilesThatDoNotMergeFailTheCommandWithWhatTheToolSaid()
    {
        SkipWithoutShellAndClang();
        using var module = Module(Main, profdata: "echo 'the profile is malformed'; exit 1", cov: "exit 0");

        var (status, output) = await module.TazelAsync(".", "coverage", "//...");

        Assert.NotEqual(0, status);
        Assert.Contains("Merging the coverage profiles", output, StringComparison.Ordinal);
        Assert.Contains("the profile is malformed", output, StringComparison.Ordinal);
        Assert.Empty(Reports(module));
    }

    [Fact]
    public async Task AnExportThatFailsLeavesNoReport()
    {
        SkipWithoutShellAndClang();
        using var module = Module(Main, profdata: "exit 0", cov: "echo 'no coverage data found'; exit 1");

        var (status, output) = await module.TazelAsync(".", "coverage", "//...");

        Assert.NotEqual(0, status);
        Assert.Contains("Writing the coverage report", output, StringComparison.Ordinal);
        Assert.Contains("no coverage data found", output, StringComparison.Ordinal);
        Assert.Empty(Reports(module));
    }

    [Fact]
    public async Task TheReportIsWrittenWhenOnlyTheSummaryFails()
    {
        SkipWithoutShellAndClang();
        using var module = Module(Main, profdata: "exit 0",
            cov: "if [ \"$1\" = export ]; then echo 'SF:main.c'; exit 0; fi; echo 'a summary that failed'; exit 1");

        var (status, output) = await module.TazelAsync(".", "coverage", "//...");

        Assert.True(status == 0, output);
        var report = Reports(module)[0];
        Assert.Equal("SF:main.c\n", await File.ReadAllTextAsync(report, TestContext.Current.CancellationToken));
        Assert.Contains("wrote ", output, StringComparison.Ordinal);
        Assert.DoesNotContain("a summary that failed", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ATestThatWritesNoProfileLeavesNoReportAndFails()
    {
        SkipWithoutShellAndClang();
        // The runtime creates the profile as it starts, so the test takes it away and ends before it is written.
        using var module = Module("""
            #include <stdlib.h>
            int main(void) {
              if (system("rm -f \"${LLVM_PROFILE_FILE%/*}\"/*.profraw") != 0) { return 1; }
              _Exit(0);
            }
            """, profdata: "echo 'must not run'; exit 1", cov: "exit 1");

        var (status, output) = await module.TazelAsync(".", "coverage", "//...");

        Assert.NotEqual(0, status);
        Assert.Contains("no test wrote a coverage profile, so there is no report", output, StringComparison.Ordinal);
        Assert.DoesNotContain("must not run", output, StringComparison.Ordinal);
    }

    private static void SkipWithoutShellAndClang() => Assert.SkipWhen(
        OperatingSystem.IsWindows() || Host.Which("clang") is null, "needs a POSIX shell and clang");

    private static string[] Reports(TemporaryModule module) =>
        Directory.GetFiles(Path.Combine(module.Root, ".tazel"), "coverage.lcov", SearchOption.AllDirectories);

    private static TemporaryModule Module(string main, string profdata, string cov)
    {
        var module = new TemporaryModule();
        var tools = Path.Combine(module.Root, "tools");
        module.Write("MODULE.csx", TemporaryModule.ModuleFile + """

                toolchains = Toolchains.Define("//toolchains:clang");
                """)
            .Write("toolchains/BUILD.csx", string.Create(CultureInfo.InvariantCulture, $$"""
                using Canonique.Tazel.Dsl.Build.Toolchain.Prelude;
                CC.Toolchain("clang", new()
                {
                    ExecutionPlatform = Platform.{{TemporaryModule.HostPlatformMember}},
                    TargetPlatform = Platform.{{TemporaryModule.HostPlatformMember}},
                    Tools = new() { CCompiler = @"{{tools}}/clang", Archiver = "ar" },
                });
                """))
            .Write("BUILD.csx", """
                using Canonique.Tazel.Dsl.Build.Prelude;
                CC.Test("main_test", new() { Sources = ["main.c"] });
                """)
            .Write("main.c", main);
        Script(module, "tools/clang", $"exec '{Host.Which("clang")}' \"$@\"");
        Script(module, "tools/llvm-profdata", profdata);
        Script(module, "tools/llvm-cov", cov);
        return module;
    }

    private static void Script(TemporaryModule module, string relative, string body)
    {
        module.Write(relative, "#!/bin/sh\n" + body + "\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(Path.Combine(module.Root, relative),
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }
}

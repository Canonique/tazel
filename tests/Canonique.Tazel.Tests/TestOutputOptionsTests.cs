// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Common;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary><c>--test-output</c>, <c>--test-summary</c>, <c>--test-keep-going</c> and <c>--cache-test-results</c>.</summary>
public sealed class TestOutputOptionsTests
{
    private static TestOptions Of(params string[] arguments) =>
        Assert.IsType<TestCommand>(CommandLine.Parse(["test", "//...", .. arguments])).Flags.Test;

    [Fact]
    public void TheOptionsAreReadAndTheLastOfAPairWins()
    {
        var none = Of();
        Assert.Equal(TestOutputMode.Errors, none.Output);
        Assert.Equal(TestSummaryMode.Short, none.Summary);
        Assert.True(none.KeepGoing);
        Assert.Equal(TestCacheResults.Auto, none.CacheResults);

        Assert.Equal(TestOutputMode.Summary, Of("--test-output=summary").Output);
        Assert.Equal(TestOutputMode.All, Of("--test-output", "all").Output);
        Assert.Equal(TestOutputMode.Streamed, Of("--test-output=streamed").Output);
        Assert.Equal(TestOutputMode.Errors, Of("--test-output=all", "--test-output=errors").Output);
        Assert.Equal(TestSummaryMode.Terse, Of("--test-summary=terse").Summary);
        Assert.Equal(TestSummaryMode.Detailed, Of("--test-summary=detailed").Summary);
        Assert.Equal(TestSummaryMode.None, Of("--test-summary=none").Summary);

        Assert.False(Of("--notest-keep-going").KeepGoing);
        Assert.True(Of("--notest-keep-going", "--test-keep-going").KeepGoing);
        Assert.False(Of("--test-keep-going", "--notest-keep-going").KeepGoing);

        Assert.Equal(TestCacheResults.Yes, Of("--cache-test-results=yes").CacheResults);
        Assert.Equal(TestCacheResults.No, Of("--cache-test-results=no").CacheResults);
        Assert.Equal(TestCacheResults.No, Of("--nocache-test-results").CacheResults);
        Assert.Equal(TestCacheResults.Auto, Of("--nocache-test-results", "--cache-test-results=auto").CacheResults);
        Assert.Equal(TestCacheResults.No, Of("--cache-test-results=yes", "--nocache-test-results").CacheResults);
    }

    [Theory]
    [InlineData("--test-output=verbose")]
    [InlineData("--test-summary=testcase")]
    [InlineData("--cache-test-results=maybe")]
    public void OtherValuesAreRefused(string argument) => Assert.Throws<CommandLineException>(() => Of(argument));

    [Theory]
    [InlineData("--test-output=all")]
    [InlineData("--test-summary=none")]
    [InlineData("--notest-keep-going")]
    [InlineData("--nocache-test-results")]
    public void TheyBelongToTestAndCoverageOnly(string argument)
    {
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", "//...", argument]));
        Assert.IsType<CoverageCommand>(CommandLine.Parse(["coverage", "//...", argument]));
    }

    private const string Build = """
        using Canonique.Tazel.Dsl.Build.Prelude;
        CC.Test("pass_test", new() { Sources = ["pass.c"] });
        CC.Test("fail_test", new() { Sources = ["fail.c"] });
        CC.Test("fail_too_test", new() { Sources = ["fail.c"] });
        """;

    private const string Pass = """
        #include <stdio.h>
        int main(void) { printf("pass-output\n"); return 0; }
        """;

    private const string Fail = """
        #include <stdio.h>
        int main(void) { printf("fail-output\n"); return 1; }
        """;

    private static bool NoCompiler => Host.Which("clang") is null && Host.Which("gcc") is null && Host.Which("zig") is null;

    private static TemporaryModule Module() => new TemporaryModule().Write("MODULE.csx", TemporaryModule.ModuleFile)
        .Write("BUILD.csx", Build).Write("pass.c", Pass).Write("fail.c", Fail);

    [Fact]
    public async Task TheOutputModesPrintTheLogsTheyName()
    {
        Assert.SkipWhen(NoCompiler, "no C compiler");
        using var module = Module();

        var (status, output) = await module.TazelAsync(".", "test", "//:pass_test", "//:fail_test", "--nocache");
        Assert.True(status != 0, output);
        Assert.Contains("fail-output", output, StringComparison.Ordinal);
        Assert.DoesNotContain("pass-output", output, StringComparison.Ordinal);

        (status, output) = await module.TazelAsync(".", "test", "//:pass_test", "//:fail_test", "--nocache", "--test-output=summary");
        Assert.True(status != 0, output);
        Assert.DoesNotContain("fail-output", output, StringComparison.Ordinal);

        (status, output) = await module.TazelAsync(".", "test", "//:pass_test", "//:fail_test", "--nocache", "--test-output=all");
        Assert.Contains("fail-output", output, StringComparison.Ordinal);
        Assert.Contains("pass-output", output, StringComparison.Ordinal);

        (status, output) = await module.TazelAsync(".", "test", "//:pass_test", "--nocache", "--test-output=streamed");
        Assert.True(status == 0, output);
        Assert.Contains("pass-output", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheSummaryModesShapeTheTable()
    {
        Assert.SkipWhen(NoCompiler, "no C compiler");
        using var module = Module();

        var (_, output) = await module.TazelAsync(".", "test", "//:pass_test", "//:fail_test", "--test-summary=terse");
        Assert.DoesNotContain("PASSED", output, StringComparison.Ordinal);
        Assert.Contains("FAILED", output, StringComparison.Ordinal);
        Assert.Contains("1 of 2 tests failed", output, StringComparison.Ordinal);

        (_, output) = await module.TazelAsync(".", "test", "//:pass_test", "//:fail_test", "--test-summary=detailed");
        Assert.Contains("PASSED", output, StringComparison.Ordinal);
        Assert.Contains("test.log", output, StringComparison.Ordinal);

        (_, output) = await module.TazelAsync(".", "test", "//:pass_test", "//:fail_test", "--test-summary=none");
        Assert.DoesNotContain("tests failed", output, StringComparison.Ordinal);
        Assert.DoesNotContain("PASSED", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoTestStartsAfterAFailureUnderNotestKeepGoing()
    {
        Assert.SkipWhen(NoCompiler, "no C compiler");
        using var module = Module();

        var (status, output) = await module.TazelAsync(".", "test", "//:fail_test", "//:fail_too_test", "--local-test-jobs=1");
        Assert.True(status != 0, output);
        Assert.DoesNotContain("NOT RUN", output, StringComparison.Ordinal);
        Assert.Contains("2 of 2 tests failed", output, StringComparison.Ordinal);

        (status, output) = await module.TazelAsync(".", "test", "//:fail_test", "//:fail_too_test", "--local-test-jobs=1",
            "--notest-keep-going");
        Assert.True(status != 0, output);
        Assert.Contains("NOT RUN", output, StringComparison.Ordinal);
        Assert.Contains("1 of 2 tests failed, 1 not run", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CacheTestResultsDecidesWhenAPassStands()
    {
        Assert.SkipWhen(NoCompiler, "no C compiler");
        using var module = Module();

        var (status, output) = await module.TazelAsync(".", "test", "//:pass_test");
        Assert.True(status == 0, output);

        // no runs the test and keeps the recorded pass, which the next run uses.
        (_, output) = await module.TazelAsync(".", "test", "//:pass_test", "--cache-test-results=no");
        Assert.DoesNotContain("(cached)", output, StringComparison.Ordinal);
        (_, output) = await module.TazelAsync(".", "test", "//:pass_test");
        Assert.Contains("(cached)", output, StringComparison.Ordinal);

        // Repeated runs are never cached by default, but are with yes, apart from a single run.
        (_, output) = await module.TazelAsync(".", "test", "//:pass_test", "--runs-per-test=2");
        Assert.DoesNotContain("(cached)", output, StringComparison.Ordinal);
        (_, output) = await module.TazelAsync(".", "test", "//:pass_test", "--runs-per-test=2", "--cache-test-results=yes");
        Assert.DoesNotContain("(cached)", output, StringComparison.Ordinal);
        (_, output) = await module.TazelAsync(".", "test", "//:pass_test", "--runs-per-test=2", "--cache-test-results=yes");
        Assert.Contains("(cached)", output, StringComparison.Ordinal);
    }
}

// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary><c>--test-arg</c>, <c>--test-env</c>, <c>--test-filter</c>, <c>--test-timeout</c>, <c>--local-test-jobs</c>.</summary>
public sealed class TestRunOptionsTests
{
    private static TestOptions Of(params string[] arguments) =>
        Assert.IsType<TestCommand>(CommandLine.Parse(["test", "//...", .. arguments])).Flags.Test;

    [Fact]
    public void TheOptionsAreReadInOrder()
    {
        var test = Of("--test-arg", "--gtest_brief=1", "--test-arg=a,b", "--test-env", "FOO=bar=baz", "--test-env=HOME_DIR",
            "--test-filter", "Suite.*", "--test-timeout=30", "--local-test-jobs:2");
        Assert.Equal(["--gtest_brief=1", "a,b"], test.Arguments);
        (string Name, string? Value)[] environment = [("FOO", "bar=baz"), ("HOME_DIR", null)];
        Assert.Equal(environment, test.Environment);
        Assert.Equal("Suite.*", test.Filter);
        Assert.Equal([TimeSpan.FromSeconds(30)], test.Timeouts);
        Assert.Equal(2, test.LocalJobs);
        Assert.Empty(TestOptions.None.Arguments);
        Assert.Empty(Of().Arguments);
        Assert.Null(Of().Filter);
    }

    [Theory]
    [InlineData("--test-env=1X=y", "with a name of letters, digits and _")]
    [InlineData("--test-env==y", "with a name of letters, digits and _")]
    [InlineData("--test-env=A-B", "with a name of letters, digits and _")]
    [InlineData("--test-env=HOME=/tmp", "cannot set HOME, which Tazel sets for every test")]
    [InlineData("--test-env=TESTBRIDGE_TEST_ONLY=x", "cannot set TESTBRIDGE_TEST_ONLY")]
    [InlineData("--test-timeout=0", "seconds from 1 to 604800")]
    [InlineData("--test-timeout=1,2", "one number of seconds or four")]
    [InlineData("--test-timeout=1,2,x,4", "not 'x'")]
    [InlineData("--local-test-jobs=0", "--local-test-jobs takes a number from 1 to 4096")]
    public void BadValuesAreRefused(string argument, string message) =>
        Assert.Contains(message, Assert.Throws<CommandLineException>(() => Of(argument)).Message);

    [Fact]
    public void TheyBelongToTestAndCoverageOnly()
    {
        Assert.IsType<CoverageCommand>(CommandLine.Parse(["coverage", "//...", "--test-arg", "x"]));
        Assert.Contains("--test-arg is not an option of tazel build",
            Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", "--test-arg", "x"])).Message);
    }

    [Fact]
    public void OneTimeoutHoldsForEveryTestAndFourGoBySize()
    {
        var small = new CCTestSettings { TestSize = TestSize.Small };
        var ownLimit = new CCTestSettings { TestSize = TestSize.Small, Timeout = TimeSpan.FromSeconds(7) };
        var large = new CCTestSettings { TestSize = TestSize.Large };

        Assert.Equal(TimeSpan.FromMinutes(1), TestOptions.None.TimeoutOf(small));
        Assert.Equal(TimeSpan.FromSeconds(7), TestOptions.None.TimeoutOf(ownLimit));

        var one = new TestOptions { Timeouts = TestOptions.ParseTimeouts("90") };
        Assert.Equal(TimeSpan.FromSeconds(90), one.TimeoutOf(small));
        Assert.Equal(TimeSpan.FromSeconds(90), one.TimeoutOf(ownLimit));

        var four = new TestOptions { Timeouts = TestOptions.ParseTimeouts("10,-1,30,40") };
        Assert.Equal(TimeSpan.FromSeconds(10), four.TimeoutOf(small));
        Assert.Equal(TimeSpan.FromSeconds(7), four.TimeoutOf(ownLimit));
        Assert.Equal(TimeSpan.FromSeconds(30), four.TimeoutOf(large));
        Assert.Equal(TimeSpan.FromMinutes(5), four.TimeoutOf(new CCTestSettings { TestSize = TestSize.Medium }));
    }

    private const string Build = """
        using Canonique.Tazel.Dsl.Build.Prelude;
        CC.Test("checks_test", new() { Sources = ["checks.c"], Arguments = ["own"], EnvironmentVariables = new() { ["FOO"] = "target" } });
        """;

    // Passes only when the command line's argument, variable and filter reach it, after the target's own.
    private const string Checks = """
        #include <stdio.h>
        #include <stdlib.h>
        #include <string.h>
        static int same(const char *a, const char *b) { return a && b && strcmp(a, b) == 0; }
        int main(int argc, char **argv) {
            printf("argc=%d FOO=%s FILTER=%s\n", argc, getenv("FOO") ? getenv("FOO") : "-",
                getenv("TESTBRIDGE_TEST_ONLY") ? getenv("TESTBRIDGE_TEST_ONLY") : "-");
            return argc == 3 && same(argv[1], "own") && same(argv[2], "--extra") && same(getenv("FOO"), "line")
                && same(getenv("TESTBRIDGE_TEST_ONLY"), "Suite.*") ? 0 : 1;
        }
        """;

    [Fact]
    public async Task ArgumentsEnvironmentAndFilterReachTheTestAndItsCacheKey()
    {
        Assert.SkipWhen(Host.Which("clang") is null && Host.Which("gcc") is null && Host.Which("zig") is null, "no C compiler");
        using var module = new TemporaryModule().Write("MODULE.csx", TemporaryModule.ModuleFile).Write("BUILD.csx", Build)
            .Write("checks.c", Checks);
        var (status, output) = await module.TazelAsync(".", "test", "//:checks_test");
        Assert.True(status != 0, output);
        Assert.Contains("argc=2 FOO=target FILTER=-", output, StringComparison.Ordinal);

        string[] given = ["test", "//:checks_test", "--test-arg", "--extra", "--test-env", "FOO=line", "--test-filter", "Suite.*",
            "--local-test-jobs", "1", "--test-timeout", "120"];
        (status, output) = await module.TazelAsync(".", given);
        Assert.True(status == 0, output);
        Assert.DoesNotContain("(cached)", output, StringComparison.Ordinal);

        (status, output) = await module.TazelAsync(".", given);
        Assert.True(status == 0, output);
        Assert.Contains("(cached)", output, StringComparison.Ordinal);

        // Another filter is another run: the options are part of the test's key.
        given[7] = "Other.*";
        (status, output) = await module.TazelAsync(".", given);
        Assert.True(status != 0, output);
        Assert.Contains("FILTER=Other.*", output, StringComparison.Ordinal);
    }
}

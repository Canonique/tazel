// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Output;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary><c>--runs-per-test</c> and <c>--flaky-test-attempts</c>.</summary>
public sealed class TestRepeatOptionsTests
{
    private static TestOptions Of(params string[] arguments) =>
        Assert.IsType<TestCommand>(CommandLine.Parse(["test", "//...", .. arguments])).Flags.Test;

    [Fact]
    public void TheOptionsAreRead()
    {
        Assert.Equal(1, Of().RunsPerTest);
        Assert.Null(Of().FlakyAttempts);
        Assert.Equal(5, Of("--runs-per-test=5").RunsPerTest);
        Assert.Equal(4, Of("--flaky-test-attempts", "4").FlakyAttempts);
        Assert.Null(Of("--flaky-test-attempts=2", "--flaky-test-attempts=default").FlakyAttempts);
        Assert.Equal(2, Assert.IsType<CoverageCommand>(CommandLine.Parse(["coverage", "//...", "--runs-per-test=2"])).Flags.Test.RunsPerTest);
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", "//...", "--runs-per-test=2"]));
    }

    [Theory]
    [InlineData("--runs-per-test=0", "--runs-per-test takes a number from 1 to 1000, not '0'")]
    [InlineData("--runs-per-test=1001", "not '1001'")]
    [InlineData("--runs-per-test=x", "not 'x'")]
    [InlineData("--flaky-test-attempts=0", "--flaky-test-attempts takes a number from 1 to 10, or default, not '0'")]
    [InlineData("--flaky-test-attempts=11", "not '11'")]
    [InlineData("--flaky-test-attempts=Default", "not 'Default'")]
    public void BadValuesAreRefused(string argument, string message) =>
        Assert.Contains(message, Assert.Throws<CommandLineException>(() => Of(argument)).Message, StringComparison.Ordinal);

    [Fact]
    public void TheOptionGivesEveryTestItsAttempts()
    {
        var flaky = new CCTestSettings { Flaky = true };
        var steady = new CCTestSettings();
        Assert.Equal(3, TestOptions.None.AttemptsOf(flaky));
        Assert.Equal(1, TestOptions.None.AttemptsOf(steady));
        var two = new TestOptions { FlakyAttempts = 2 };
        Assert.Equal(2, two.AttemptsOf(flaky));
        Assert.Equal(2, two.AttemptsOf(steady));
    }

    [Theory]
    [InlineData("Passed", "Passed")]
    [InlineData("Passed Passed", "Passed")]
    [InlineData("Passed Flaky", "Flaky")]
    [InlineData("Failed TimedOut", "Failed")]
    [InlineData("TimedOut TimedOut", "TimedOut")]
    [InlineData("Passed Failed", "Inconsistent")]
    [InlineData("TimedOut Flaky", "Inconsistent")]
    public void RunsCombine(string runs, string combined) =>
        Assert.Equal(Enum.Parse<TestStatus>(combined), TestRunner.Combine(Array.ConvertAll(runs.Split(' '), Enum.Parse<TestStatus>)));

    private const string Build = """
        using Canonique.Tazel.Dsl.Build.Prelude;
        CC.Test("odd_test", new() { Sources = ["odd.c"] });
        """;

    // Counts its runs in the file COUNTER names and fails every odd one: the first fails, the second passes.
    private const string Odd = """
        #include <stdio.h>
        #include <stdlib.h>
        int main(void) {
            const char *path = getenv("COUNTER");
            int count = 0;
            FILE *file = path ? fopen(path, "r") : NULL;
            if (file) { if (fscanf(file, "%d", &count) != 1) count = 0; fclose(file); }
            count++;
            file = path ? fopen(path, "w") : NULL;
            if (!file) return 2;
            fprintf(file, "%d\n", count);
            fclose(file);
            printf("call %d\n", count);
            return count % 2 == 1 ? 1 : 0;
        }
        """;

    [Fact]
    public async Task RepeatedRunsThatDisagreeFailAndAttemptsMakeAFlakyPass()
    {
        Assert.SkipWhen(Host.Which("clang") is null && Host.Which("gcc") is null && Host.Which("zig") is null, "no C compiler");
        using var module = new TemporaryModule().Write("MODULE.csx", TemporaryModule.ModuleFile).Write("BUILD.csx", Build)
            .Write("odd.c", Odd);
        var counter = Path.Combine(module.Root, "count.txt");

        // Two runs of one attempt each: the first fails and the second passes, so the runs disagree.
        var (status, output) = await module.TazelAsync(".", "test", "//:odd_test", "--test-env", $"COUNTER={counter}", "--runs-per-test=2");
        Assert.True(status != 0, output);
        Assert.Contains("runs disagree", output, StringComparison.Ordinal);
        Assert.Contains("run 1 failed, run 2 passed", output, StringComparison.Ordinal);

        // One run of two attempts: the first fails, the retry passes, so the test is flaky and passes.
        File.Delete(counter);
        (status, output) = await module.TazelAsync(".", "test", "//:odd_test", "--test-env", $"COUNTER={counter}", "--flaky-test-attempts=2");
        Assert.True(status == 0, output);
        Assert.Contains("FLAKY", output, StringComparison.Ordinal);
        Assert.DoesNotContain("runs disagree", output, StringComparison.Ordinal);

        // Two runs that both pass on their second attempt: flaky, not inconsistent.
        File.Delete(counter);
        (status, output) = await module.TazelAsync(".", "test", "//:odd_test", "--test-env", $"COUNTER={counter}",
            "--flaky-test-attempts=2", "--runs-per-test=2");
        Assert.True(status == 0, output);
        Assert.Contains("FLAKY", output, StringComparison.Ordinal);
        Assert.Equal("4", File.ReadAllText(counter).Trim());

        // A flaky pass is not remembered, and --runs-per-test never reads the cache: each call runs again.
        (status, output) = await module.TazelAsync(".", "test", "//:odd_test", "--test-env", $"COUNTER={counter}", "--flaky-test-attempts=2");
        Assert.True(status == 0, output);
        Assert.DoesNotContain("(cached)", output, StringComparison.Ordinal);
    }
}

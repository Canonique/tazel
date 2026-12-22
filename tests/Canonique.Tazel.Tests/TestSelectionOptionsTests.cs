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

/// <summary><c>--test-failed-first</c>, <c>--test-only-failed</c>, <c>--test-tag-filters</c>, <c>--test-size-filters</c>.</summary>
public sealed class TestSelectionOptionsTests
{
    private static TestOptions Of(params string[] arguments) =>
        Assert.IsType<TestCommand>(CommandLine.Parse(["test", "//...", .. arguments])).Flags.Test;

    [Fact]
    public void TheOptionsAreRead()
    {
        var none = Of();
        Assert.False(none.FailedFirst);
        Assert.False(none.OnlyFailed);
        Assert.Empty(none.Tags.Wanted);
        Assert.Empty(none.Sizes.Unwanted);

        Assert.True(Of("--test-failed-first").FailedFirst);
        Assert.True(Of("--test-only-failed").OnlyFailed);
        var tags = Of("--test-tag-filters=fast,-network,gpu").Tags;
        Assert.Equal(["fast", "gpu"], tags.Wanted);
        Assert.Equal(["network"], tags.Unwanted);
        var sizes = Of("--test-size-filters", "small,-enormous").Sizes;
        Assert.Equal([TestSize.Small], sizes.Wanted);
        Assert.Equal([TestSize.Enormous], sizes.Unwanted);
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", "//...", "--test-only-failed"]));
    }

    [Theory]
    [InlineData("--test-tag-filters=a,,b", "--test-tag-filters takes tags separated by commas")]
    [InlineData("--test-tag-filters=-", "not '-'")]
    [InlineData("--test-tag-filters=a b", "not 'a b'")]
    [InlineData("--test-size-filters=tiny", "not 'tiny'")]
    [InlineData("--test-size-filters=Small", "not 'Small'")]
    public void BadValuesAreRefused(string argument, string message) =>
        Assert.Contains(message, Assert.Throws<CommandLineException>(() => Of(argument)).Message, StringComparison.Ordinal);

    [Fact]
    public void TheFiltersChooseByTagAndSize()
    {
        var small = new CCTestSettings { TestSize = TestSize.Small };
        var large = new CCTestSettings { TestSize = TestSize.Large };
        Assert.True(TestOptions.None.Selects(small, []));

        var tags = Of("--test-tag-filters=fast,-network");
        Assert.True(tags.Selects(small, ["fast"]));
        Assert.False(tags.Selects(small, []));
        Assert.False(tags.Selects(small, ["fast", "network"]));
        Assert.True(Of("--test-tag-filters=-network").Selects(small, []));

        var sizes = Of("--test-size-filters=small,medium");
        Assert.True(sizes.Selects(small, []));
        Assert.False(sizes.Selects(large, []));
        Assert.False(Of("--test-size-filters=-large").Selects(large, []));
        Assert.True(Of("--test-size-filters=-large").Selects(small, []));
    }

    private const string Build = """
        using Canonique.Tazel.Dsl.Build.Prelude;
        using Canonique.Tazel.Dsl.Common;
        CC.Test("alpha_test", new() { Sources = ["pass.c"], Tags = ["fast"], TestSize = TestSize.Small });
        CC.Test("beta_test", new() { Sources = ["toggle.c"], TestSize = TestSize.Large });
        """;

    private const string Pass = """
        #include <stdio.h>
        int main(void) { printf("alpha ran\n"); return 0; }
        """;

    // Fails while the file named by TOGGLE exists.
    private const string Toggle = """
        #include <stdio.h>
        #include <stdlib.h>
        int main(void) {
            const char *path = getenv("TOGGLE");
            FILE *file = path ? fopen(path, "r") : NULL;
            printf("beta ran\n");
            if (file) { fclose(file); return 1; }
            return 0;
        }
        """;

    [Fact]
    public async Task TheFiltersAndTheHistoryChooseTheTests()
    {
        Assert.SkipWhen(Host.Which("clang") is null && Host.Which("gcc") is null && Host.Which("zig") is null, "no C compiler");
        using var module = new TemporaryModule().Write("MODULE.csx", TemporaryModule.ModuleFile).Write("BUILD.csx", Build)
            .Write("pass.c", Pass).Write("toggle.c", Toggle).Write("fail-now", "");
        var toggle = $"TOGGLE={System.IO.Path.Combine(module.Root, "fail-now")}";

        var (status, output) = await module.TazelAsync(".", "test", "//...", "--test-tag-filters=fast", "--test-output=all");
        Assert.True(status == 0, output);
        Assert.Contains("1 test passed", output, StringComparison.Ordinal);
        Assert.Contains("alpha ran", output, StringComparison.Ordinal);
        Assert.DoesNotContain("beta ran", output, StringComparison.Ordinal);

        (status, output) = await module.TazelAsync(".", "test", "//...", "--test-size-filters=-small", "--test-env", toggle, "--test-output=all");
        Assert.True(status != 0, output);
        Assert.Contains("1 of 1 test failed", output, StringComparison.Ordinal);
        Assert.DoesNotContain("alpha ran", output, StringComparison.Ordinal);

        // beta failed last: only it runs, then it passes and leaves the list.
        (status, output) = await module.TazelAsync(".", "test", "//...", "--test-only-failed", "--nocache", "--test-output=all");
        Assert.True(status == 0, output);
        Assert.Contains("beta ran", output, StringComparison.Ordinal);
        Assert.DoesNotContain("alpha ran", output, StringComparison.Ordinal);

        (status, output) = await module.TazelAsync(".", "test", "//...", "--test-only-failed");
        Assert.True(status == 0, output);
        Assert.Contains("no test of these labels failed in its last run", output, StringComparison.Ordinal);

        // Failed first still runs every test.
        (status, output) = await module.TazelAsync(".", "test", "//...", "--test-failed-first", "--nocache");
        Assert.True(status == 0, output);
        Assert.Contains("2 tests passed", output, StringComparison.Ordinal);
    }
}

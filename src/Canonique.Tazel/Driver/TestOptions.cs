// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;

namespace Canonique.Tazel.Driver;

/// <summary><c>--test-output</c>: which test logs are printed.</summary>
internal enum TestOutputMode
{
    /// <summary>None: the table only.</summary>
    Summary,

    /// <summary>The logs of the tests that failed, after they ran; the default.</summary>
    Errors,

    /// <summary>The log of every test, after they ran.</summary>
    All,

    /// <summary>One test at a time, its output printed as it comes.</summary>
    Streamed,
}

/// <summary><c>--test-summary</c>: how the table after the tests looks.</summary>
internal enum TestSummaryMode
{
    /// <summary>A row for every test; the default.</summary>
    Short,

    /// <summary>Rows only for the tests that did not pass.</summary>
    Terse,

    /// <summary>A row for every test, with the file that keeps its log.</summary>
    Detailed,

    /// <summary>No table and no total.</summary>
    None,
}

/// <summary><c>--cache-test-results</c>: when a test's earlier pass stands for a run.</summary>
internal enum TestCacheResults
{
    /// <summary>Unless the test is tagged no-cache or <c>--runs-per-test</c> asks for runs; the default.</summary>
    Auto,

    /// <summary>Unless the test is tagged no-cache, <c>--runs-per-test</c> included.</summary>
    Yes,

    /// <summary>Never: every test runs.</summary>
    No,
}

/// <summary>
/// How the tests of one command run, from its command line: arguments and environment variables added to every
/// test, the filter given to their runners, their time limits, and how many run at once.
/// </summary>
internal sealed record TestOptions
{
    /// <summary>No test option given.</summary>
    public static TestOptions None { get; } = new();

    /// <summary>
    /// Variables Tazel sets for every test to keep it apart from the others and from this machine; <c>--test-env</c>
    /// may not change them.
    /// </summary>
    public static IReadOnlySet<string> Reserved { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "TEST_TMPDIR", "TMPDIR", "HOME", "TEST_SRCDIR", "TEST_TARGET", "TEST_TOTAL_SHARDS", "TEST_SHARD_INDEX",
        "TESTBRIDGE_TEST_ONLY", "LLVM_PROFILE_FILE",
    };

    /// <summary><c>--test-arg</c>: arguments after each test's own.</summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>
    /// <c>--test-env</c>: variables set for every test, after the target's own; a null value is taken from Tazel's
    /// environment, and left out when Tazel has none.
    /// </summary>
    public IReadOnlyList<(string Name, string? Value)> Environment { get; init; } = [];

    /// <summary><c>--test-filter</c>: given to each test as <c>TESTBRIDGE_TEST_ONLY</c>, as Bazel does.</summary>
    public string? Filter { get; init; }

    /// <summary>
    /// <c>--test-timeout</c>: one limit for every test, or four for small, medium, large and enormous tests without a
    /// <c>Timeout</c> of their own; null where the default holds.
    /// </summary>
    public IReadOnlyList<TimeSpan?> Timeouts { get; init; } = [];

    /// <summary><c>--local-test-jobs</c>: how many tests run at once on this machine; null for <c>--jobs</c>.</summary>
    public int? LocalJobs { get; init; }

    /// <summary><c>--runs-per-test</c>: how many times each test runs on purpose; runs that disagree make it flaky and failed.</summary>
    public int RunsPerTest { get; init; } = 1;

    /// <summary>
    /// <c>--flaky-test-attempts</c>: how many attempts a test gets before it fails, as Bazel's
    /// <c>--flaky_test_attempts</c>; null for the default, three for a test marked <c>Flaky</c> and one for the rest.
    /// </summary>
    public int? FlakyAttempts { get; init; }

    /// <summary><c>--test-output</c>: which logs are printed.</summary>
    public TestOutputMode Output { get; init; } = TestOutputMode.Errors;

    /// <summary><c>--test-summary</c>: how the table looks.</summary>
    public TestSummaryMode Summary { get; init; } = TestSummaryMode.Short;

    /// <summary><c>--test-keep-going</c>: false after <c>--notest-keep-going</c>, when no test starts after one fails.</summary>
    public bool KeepGoing { get; init; } = true;

    /// <summary><c>--cache-test-results</c>: when an earlier pass stands for a run.</summary>
    public TestCacheResults CacheResults { get; init; } = TestCacheResults.Auto;

    /// <summary><c>--test-failed-first</c>: the tests that failed in their last run start first.</summary>
    public bool FailedFirst { get; init; }

    /// <summary><c>--test-only-failed</c>: only the tests that failed in their last run run.</summary>
    public bool OnlyFailed { get; init; }

    /// <summary><c>--test-tag-filters</c>: tags a test needs one of (none for any), and tags it may not have.</summary>
    public (IReadOnlyList<string> Wanted, IReadOnlyList<string> Unwanted) Tags { get; init; } = ([], []);

    /// <summary><c>--test-size-filters</c>: sizes a test needs one of (none for any), and sizes it may not have.</summary>
    public (IReadOnlyList<TestSize> Wanted, IReadOnlyList<TestSize> Unwanted) Sizes { get; init; } = ([], []);

    /// <summary>Whether a test with <paramref name="settings"/> passes the tag and size filters.</summary>
    public bool Selects(ITestSettings settings, IEnumerable<string> tags)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(tags);
        var own = tags.ToHashSet(StringComparer.Ordinal);
        return (Tags.Wanted.Count == 0 || Tags.Wanted.Any(own.Contains)) && !Tags.Unwanted.Any(own.Contains) &&
               (Sizes.Wanted.Count == 0 || Sizes.Wanted.Contains(settings.TestSize)) && !Sizes.Unwanted.Contains(settings.TestSize);
    }

    /// <summary>
    /// Reads <c>--test-tag-filters</c>: tags separated by commas, each one wanted, or unwanted after <c>-</c>, as
    /// Bazel's <c>--test_tag_filters</c>.
    /// </summary>
    public static (IReadOnlyList<string> Wanted, IReadOnlyList<string> Unwanted) ParseTagFilters(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var (wanted, unwanted) = (new List<string>(), new List<string>());
        foreach (var part in text.Split(','))
        {
            var unwantedTag = part.StartsWith('-');
            var tag = unwantedTag ? part[1..] : part;
            if (tag.Length == 0 || tag.Any(c => char.IsWhiteSpace(c) || c == ','))
            {
                throw new FormatException($"--test-tag-filters takes tags separated by commas, each with - before it to leave it out, not '{text}'");
            }

            (unwantedTag ? unwanted : wanted).Add(tag);
        }

        return (wanted, unwanted);
    }

    /// <summary>Reads <c>--test-size-filters</c>: small, medium, large or enormous, separated by commas, with <c>-</c> to leave one out.</summary>
    public static (IReadOnlyList<TestSize> Wanted, IReadOnlyList<TestSize> Unwanted) ParseSizeFilters(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var (wanted, unwanted) = (new List<TestSize>(), new List<TestSize>());
        foreach (var part in text.Split(','))
        {
            var unwantedSize = part.StartsWith('-');
            var size = (unwantedSize ? part[1..] : part) switch
            {
                "small" => TestSize.Small,
                "medium" => TestSize.Medium,
                "large" => TestSize.Large,
                "enormous" => TestSize.Enormous,
                _ => throw new FormatException($"--test-size-filters takes small, medium, large or enormous, each with - before it to leave it out, not '{part}'"),
            };
            (unwantedSize ? unwanted : wanted).Add(size);
        }

        return (wanted, unwanted);
    }

    /// <summary>How many attempts a test with <paramref name="settings"/> gets in each of its runs.</summary>
    public int AttemptsOf(ITestSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return FlakyAttempts ?? (settings.Flaky ? 3 : 1);
    }

    /// <summary>The time limit of a test with <paramref name="settings"/>.</summary>
    public TimeSpan TimeoutOf(ITestSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (Timeouts is [{ } all])
        {
            return all;
        }

        if (settings.Timeout is { } own)
        {
            return own;
        }

        return Timeouts.Count == 4 && Timeouts[(int)settings.TestSize] is { } bySize ? bySize : TestRunner.TimeoutOf(settings.TestSize);
    }

    /// <summary>Reads <c>--test-timeout</c>: whole seconds, one value or four separated by commas, -1 for the default.</summary>
    public static IReadOnlyList<TimeSpan?> ParseTimeouts(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var parts = text.Split(',');
        if (parts.Length is not (1 or 4))
        {
            throw new FormatException($"--test-timeout takes one number of seconds or four separated by commas, not '{text}'");
        }

        return parts.Select(part => part == "-1" ? (TimeSpan?)null
            : int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds is > 0 and <= 7 * 24 * 3600
                ? TimeSpan.FromSeconds(seconds)
                : throw new FormatException($"--test-timeout takes seconds from 1 to 604800, or -1 for the default, not '{part}'"))
            .ToList();
    }

    /// <summary>Reads <c>--runs-per-test</c>: a number of runs from 1 to 1000.</summary>
    public static int ParseRunsPerTest(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var runs) && runs is > 0 and <= 1000
            ? runs
            : throw new FormatException($"--runs-per-test takes a number from 1 to 1000, not '{text}'");
    }

    /// <summary>Reads <c>--flaky-test-attempts</c>: a number of attempts from 1 to 10, or <c>default</c>.</summary>
    public static int? ParseFlakyAttempts(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text == "default")
        {
            return null;
        }

        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var attempts) && attempts is > 0 and <= 10
            ? attempts
            : throw new FormatException($"--flaky-test-attempts takes a number from 1 to 10, or default, not '{text}'");
    }

    /// <summary>Reads one <c>--test-env</c>: <c>NAME=value</c>, or <c>NAME</c> to pass on Tazel's own value.</summary>
    public static (string Name, string? Value) ParseEnvironment(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var equals = text.IndexOf('=', StringComparison.Ordinal);
        var name = equals < 0 ? text : text[..equals];
        if (name.Length == 0 || !(char.IsAsciiLetter(name[0]) || name[0] == '_') ||
            !name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
        {
            throw new FormatException($"--test-env takes NAME=value or NAME, with a name of letters, digits and _, not '{text}'");
        }

        return Reserved.Contains(name)
            ? throw new FormatException($"--test-env cannot set {name}, which Tazel sets for every test")
            : (name, equals < 0 ? null : text[(equals + 1)..]);
    }
}

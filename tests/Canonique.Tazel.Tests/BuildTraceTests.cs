// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Output;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>The timeline every build keeps, and the critical path <c>tazel trace</c> finds in it.</summary>
public sealed class BuildTraceTests
{
    private static BuildAction Sleep(string root, string name, string seconds, params BuildAction[] after)
    {
        var action = new BuildAction
        {
            Description = $"Running //:{name}",
            Target = $"//:{name}",
            Command = ["sh", "-c", $"sleep {seconds} && echo {name} > {name}.out"],
            Directory = root,
            Inputs = [],
            Outputs = [$"{name}.out"],
        };
        action.Prerequisites.AddRange(after);
        return action;
    }

    [Fact]
    public async Task TheTimelineFollowsTheSlowBranchAndKeepsParallelActionsOnSeparateLanes()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the commands are sh");
        using var module = new TemporaryModule();
        // slow and quick run side by side; last waits for both, so the path is slow -> last.
        using var store = ActionStore.Open(Path.Combine(module.Root, ".tazel"));
        var slow = Sleep(module.Root, "slow", "0.4");
        var quick = Sleep(module.Root, "quick", "0.05");
        var last = Sleep(module.Root, "last", "0.05", slow, quick);
        var timeline = new BuildTimeline();
        using var reporter = new Reporter(MessageFormat.Jsonl, new StringWriter(), When.Never, true, When.Never);
        var executor = new Executor(2, false, new ActionCache(new Digests(), store), reporter, null, CachePolicy.Normal, null, null, timeline);
        Assert.True(await executor.RunAsync([last], TestContext.Current.CancellationToken));

        var spans = timeline.Spans();
        Assert.Equal(3, spans.Count);
        var bySlow = spans.Single(span => span.Target == "//:slow");
        var byQuick = spans.Single(span => span.Target == "//:quick");
        var byLast = spans.Single(span => span.Target == "//:last");
        Assert.NotEqual(bySlow.Lane, byQuick.Lane);
        Assert.Equal([bySlow.Id, byQuick.Id], byLast.After.Order());
        Assert.True(byLast.Start >= bySlow.End);

        var path = BuildTrace.CriticalPath(spans);
        Assert.Equal(["//:slow", "//:last"], path.Select(span => span.Target));
    }

    [Fact]
    public async Task ACurrentActionPassesOnWhatItWaitedFor()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the commands are sh");
        using var module = new TemporaryModule();
        // first -> middle -> last; once built, middle alone is kept current while first and last rerun.
        using var store = ActionStore.Open(Path.Combine(module.Root, ".tazel"));
        BuildAction First() => Sleep(module.Root, "first", "0");
        var timeline = new BuildTimeline();
        using var reporter = new Reporter(MessageFormat.Jsonl, new StringWriter(), When.Never, true, When.Never);
        var cache = new ActionCache(new Digests(), store);
        var first = First();
        var middle = Sleep(module.Root, "middle", "0", first);
        var last = Sleep(module.Root, "last", "0", middle);
        Assert.True(await new Executor(1, false, cache, reporter).RunAsync([last], TestContext.Current.CancellationToken));

        File.Delete(Path.Combine(module.Root, "first.out"));
        File.Delete(Path.Combine(module.Root, "last.out"));
        var executor = new Executor(1, false, new ActionCache(new Digests(), store), reporter, null, CachePolicy.Normal, null, null, timeline);
        Assert.True(await executor.RunAsync([last], TestContext.Current.CancellationToken));

        var spans = timeline.Spans();
        Assert.Equal(["//:first", "//:last"], spans.Select(span => span.Target));
        Assert.Equal([spans[0].Id], spans[1].After);
    }

    [Fact]
    public void TheTraceFileIsChromeTraceEventsAndReadsBack()
    {
        using var module = new TemporaryModule();
        var state = Path.Combine(module.Root, ".tazel");
        Assert.Null(BuildTrace.Read(state));
        TraceSpan[] spans =
        [
            new(1, "Compiling //:a a.c", "//:a", 0, 1500, true, 0, []),
            new(2, "Linking //:a", "//:a", 1500, 2000, false, 0, [1]) { Waited = 30, Held = 200, Failed = true },
        ];
        var started = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
        BuildTrace.Write(state, spans, started);
        Assert.Equal(started, BuildTrace.ReadBuild(state)!.Value.Started);

        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(state, BuildTrace.RelativePath)));
        var events = document.RootElement.GetProperty("traceEvents");
        Assert.Equal(2, events.GetArrayLength());
        var link = events[1];
        Assert.Equal("X", link.GetProperty("ph").GetString());
        Assert.Equal(1500, link.GetProperty("ts").GetInt64());
        Assert.Equal(500, link.GetProperty("dur").GetInt64());
        Assert.Equal(1, link.GetProperty("tid").GetInt32());

        var read = BuildTrace.Read(state)!;
        Assert.Equal(spans, read, (x, y) => x.Id == y.Id && x.Start == y.Start && x.End == y.End && x.Ok == y.Ok &&
            x.Lane == y.Lane && x.Waited == y.Waited && x.Held == y.Held && x.Failed == y.Failed && x.After.SequenceEqual(y.After) && x.Description == y.Description);
        Assert.Equal([1, 2], BuildTrace.CriticalPath(read).Select(span => span.Id));
    }

    [Fact]
    public void ATraceWithoutItsStartCountsBackFromWhenItWasWritten()
    {
        using var module = new TemporaryModule();
        var state = Path.Combine(module.Root, ".tazel");
        BuildTrace.Write(state, [new(1, "a", null, 0, 5_000_000, true, 0, [])]);
        var written = File.GetLastWriteTimeUtc(Path.Combine(state, BuildTrace.RelativePath));
        Assert.Equal(written - TimeSpan.FromSeconds(5), BuildTrace.ReadBuild(state)!.Value.Started.UtcDateTime);

        BuildTrace.Write(state, []);
        Assert.Empty(BuildTrace.ReadBuild(state)!.Value.Spans);
        File.WriteAllText(Path.Combine(state, BuildTrace.RelativePath), "null");
        Assert.Null(BuildTrace.ReadBuild(state));
    }

    [Fact]
    public async Task AnActionKeepsHowLongItWaitedForAJob()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the commands are sh");
        using var module = new TemporaryModule();
        using var store = ActionStore.Open(Path.Combine(module.Root, ".tazel"));
        var timeline = new BuildTimeline();
        using var reporter = new Reporter(MessageFormat.Jsonl, new StringWriter(), When.Never, true, When.Never);
        // Both are ready at once and there is one job: the second waits for the first.
        var executor = new Executor(1, false, new ActionCache(new Digests(), store), reporter, null, CachePolicy.Normal, null, null, timeline);
        Assert.True(await executor.RunAsync(
            [Sleep(module.Root, "one", "0.3"), Sleep(module.Root, "two", "0.3")], TestContext.Current.CancellationToken));

        var spans = timeline.Spans();
        Assert.Equal(0, spans[0].Waited);
        Assert.InRange(spans[1].Waited, 250_000, spans[1].Start);
        Assert.All(spans, span => Assert.Equal(0, span.Held));
    }

    [Fact]
    public async Task WaitingForTheLoadIsHeldWithinTheRun()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the commands are sh");
        using var module = new TemporaryModule();
        using var store = ActionStore.Open(Path.Combine(module.Root, ".tazel"));
        var timeline = new BuildTimeline();
        using var reporter = new Reporter(MessageFormat.Jsonl, new StringWriter(), When.Never, true, When.Never);
        // Two jobs, and a machine that has no processor left: only one program runs at a time.
        var load = new LoadGate(new BusyMachine(), byCpu: true, cpuLimit: 1, byMemory: false, memoryLimit: 0);
        var executor = new Executor(2, false, new ActionCache(new Digests(), store), reporter, null, CachePolicy.Normal, null, null, timeline, load: load);
        Assert.True(await executor.RunAsync(
            [Sleep(module.Root, "one", "0.3"), Sleep(module.Root, "two", "0.3")], TestContext.Current.CancellationToken));

        var held = Assert.Single(timeline.Spans(), span => span.Held > 0);
        Assert.InRange(held.Held, 200_000, held.Duration);
    }

    [Fact]
    public async Task ATraceOfAnEarlierTazelStillNamesWhatFailed()
    {
        using var module = new TemporaryModule().Write("MODULE.csx", TemporaryModule.ModuleFile).Write(".tazel/logs/trace.json", """
            {"traceEvents":[
              {"name":"Compiling //:a a.c","cat":"//:a","ph":"X","ts":0,"dur":1000,"pid":1,"tid":1,"args":{"id":1,"target":"//:a","ok":true,"after":[]}},
              {"name":"Compiling //:a b.c","cat":"//:a","ph":"X","ts":0,"dur":2000,"pid":1,"tid":2,"args":{"id":2,"target":"//:a","ok":false,"after":[]}}
            ],"displayTimeUnit":"ms"}
            """);

        var (_, failed) = await module.TazelAsync(".", "log", "what-failed");
        Assert.Contains("FAILED  Compiling //:a b.c  (2.0 ms)", failed, StringComparison.Ordinal);
        Assert.DoesNotContain("a.c", failed, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ABuildThatRanNothingLeavesNothingToShow()
    {
        using var module = new TemporaryModule().Write("MODULE.csx", TemporaryModule.ModuleFile);
        BuildTrace.Write(Path.Combine(module.Root, ".tazel"), [], DateTimeOffset.UtcNow);

        var (status, ran) = await module.TazelAsync(".", "log", "what-ran");
        Assert.True(status == 0, ran);
        Assert.Equal("no runs recorded", ran.Trim());
    }

    [Theory]
    [InlineData("--local-test-jobs=1")]
    [InlineData("--local-resources=CPU=1")]
    public async Task WhatRanSaysHowLongATestWaited(string limit)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the tests sleep with unistd.h");
        const string test = "#include <unistd.h>\nint main(void) { usleep(400000); return 0; }\n";
        using var module = new TemporaryModule().Write("MODULE.csx", TemporaryModule.ModuleFile).Write("one.c", test).Write("two.c", test)
            .Write("BUILD.csx", """
                using Canonique.Tazel.Dsl.Build.Prelude;
                CC.Test("one", new() { Sources = ["one.c"] });
                CC.Test("two", new() { Sources = ["two.c"] });
                """);

        var (status, output) = await module.TazelAsync(".", "test", limit, "//...");
        Assert.True(status == 0, output);

        var (_, ran) = await module.TazelAsync(".", "log", "what-ran");
        var tests = ran.Split('\n').Where(line => line.Contains("PASSED", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, tests.Count);
        Assert.Matches(@"  waited \d+\.\d ms$", Assert.Single(tests, line => line.Contains("waited", StringComparison.Ordinal)).TrimEnd());
        Assert.Contains("RAN     Linking //:one", ran, StringComparison.Ordinal);
    }

    private sealed class BusyMachine : IMachineLoad
    {
        public double BusyCpus => 64;

        public long UsedMemory => 0;
    }

    [Fact]
    public async Task WhatRanShowsTheActionsOfTheLastBuildAndWhatFailedOnlyTheGuilty()
    {
        using var module = new TemporaryModule().Write("MODULE.csx", TemporaryModule.ModuleFile);
        var state = Path.Combine(module.Root, ".tazel");
        BuildTrace.Write(
            state,
            [
                new(1, "Compiling //:a a.c", "//:a", 0, 1_500, true, 0, []),
                new(2, "Compiling //:a b.c", "//:a", 2_000, 12_000, false, 0, []) { Waited = 1_250, Held = 4_000, Failed = true },
                new(3, "Compiling //:a c.c", "//:a", 2_500, 13_000, false, 1, []) { Waited = 900 },
            ],
            new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));

        var (status, ran) = await module.TazelAsync(".", "log", "what-ran");
        Assert.True(status == 0, ran);
        Assert.Equal(
            [
                "2026-12-22T12:00:00.0130000Z  HALTED  Compiling //:a c.c  (10.5 ms)",
                "2026-12-22T12:00:00.0120000Z  FAILED  Compiling //:a b.c  (6.0 ms)  waited 5.3 ms",
                "2026-12-22T12:00:00.0015000Z  RAN     Compiling //:a a.c  (1.5 ms)",
            ],
            ran.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n'));

        var (_, failed) = await module.TazelAsync(".", "log", "what-failed");
        Assert.Contains("b.c", failed, StringComparison.Ordinal);
        Assert.DoesNotContain("c.c", failed, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFailureStopsTheOthersWithoutBlamingThem()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the commands are sh");
        using var module = new TemporaryModule();
        using var store = ActionStore.Open(Path.Combine(module.Root, ".tazel"));
        var timeline = new BuildTimeline();
        using var reporter = new Reporter(MessageFormat.Jsonl, new StringWriter(), When.Never, true, When.Never);
        var failing = new BuildAction
        {
            Description = "failing", Target = "//:failing", Command = ["sh", "-c", "sleep 0.2; exit 1"], Directory = module.Root,
            Inputs = [], Outputs = ["failing.out"],
        };
        var executor = new Executor(2, false, new ActionCache(new Digests(), store), reporter, null, CachePolicy.Normal, null, null, timeline);
        Assert.False(await executor.RunAsync([failing, Sleep(module.Root, "stopped", "20")], TestContext.Current.CancellationToken));

        var spans = timeline.Spans().ToDictionary(span => span.Target!);
        Assert.True(spans["//:failing"] is { Ok: false, Failed: true });
        Assert.True(spans["//:stopped"] is { Ok: false, Failed: false });
    }

    [Fact]
    public void TheCriticalPathOfNothingIsEmptyAndACycleEnds()
    {
        Assert.Empty(BuildTrace.CriticalPath([]));
        TraceSpan[] looped = [new(1, "a", null, 0, 10, true, 0, [2]), new(2, "b", null, 0, 5, true, 1, [1])];
        Assert.Equal([2, 1], BuildTrace.CriticalPath(looped).Select(span => span.Id));
    }

    [Fact]
    public void TraceTakesOnlyItsOutputOption()
    {
        var command = Assert.IsType<TraceCommand>(CommandLine.Parse(["trace", "--output", "build.json"]));
        Assert.Equal("build.json", command.OutputFile);
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["trace", "now"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", "--output", "x.json"]));
    }

    [Fact]
    public async Task TazelTracePrintsThePathAndExportsTheTimeline()
    {
        Assert.SkipWhen(Host.Which("cc") is null && Host.Which("gcc") is null && Host.Which("clang") is null, "no C compiler");
        using var module = new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile)
            .Write("BUILD.csx", """
                using Canonique.Tazel.Dsl.Build.Prelude;
                CC.StaticLibrary("math", new() { Sources = ["math.c"], Headers = ["math.h"] });
                CC.Executable("app", new() { Sources = ["main.c"], Depends = ["//:math"] });
                """)
            .Write("math.h", "int add(int a, int b);\n")
            .Write("math.c", "#include \"math.h\"\nint add(int a, int b) { return a + b; }\n")
            .Write("main.c", "#include \"math.h\"\nint main(void) { return add(1, 1) - 2; }\n");

        var (status, output) = await module.TazelAsync(".", ["--color", "never", "trace"]);
        Assert.Equal(0, status);
        Assert.Contains("no build has been traced", output, StringComparison.Ordinal);

        (status, output) = await module.TazelAsync(".", ["--color", "never", "build", "//:app"]);
        Assert.True(status == 0, output);
        (status, output) = await module.TazelAsync(".", ["--color", "never", "trace", "--output", "out/trace.json"]);
        Assert.Equal(0, status);
        Assert.Contains("Linking //:app", output, StringComparison.Ordinal);
        Assert.Contains("critical path:", output, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(module.Root, "out", "trace.json")));
        Assert.True(document.RootElement.GetProperty("traceEvents").GetArrayLength() >= 3);

        (status, output) = await module.TazelAsync(".", ["--color", "never", "build", "//:app"]);
        Assert.True(status == 0, output);
        (status, output) = await module.TazelAsync(".", ["--color", "never", "trace"]);
        Assert.Contains("ran no actions", output, StringComparison.Ordinal);
    }
}

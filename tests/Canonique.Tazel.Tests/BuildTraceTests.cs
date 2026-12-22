// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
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
            new(2, "Linking //:a", "//:a", 1500, 2000, false, 0, [1]),
        ];
        BuildTrace.Write(state, spans);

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
            x.Lane == y.Lane && x.After.SequenceEqual(y.After) && x.Description == y.Description);
        Assert.Equal([1, 2], BuildTrace.CriticalPath(read).Select(span => span.Id));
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

// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Progmasoft.Tazel.Cli;
using Progmasoft.Tazel.Driver;
using Progmasoft.Tazel.Output;
using Xunit;

namespace Progmasoft.Tazel.Tests;

/// <summary>Why actions ran, as the build records it and <c>tazel log why</c> tells it.</summary>
public sealed class RebuildReasonsTests
{
    // src.txt -> (copy) -> mid.txt -> (copy) -> out.txt, each step one action.
    private static (BuildAction First, BuildAction Second) Pipeline(string root, string firstCommand = "cp src.txt mid.txt") =>
        (new BuildAction
        {
            Description = "Copying //:first",
            Target = "//:first",
            Command = ["sh", "-c", firstCommand],
            Directory = root,
            Inputs = ["src.txt"],
            Outputs = ["mid.txt"],
        },
        new BuildAction
        {
            Description = "Copying //:second",
            Target = "//:second",
            Command = ["sh", "-c", "cp mid.txt out.txt"],
            Directory = root,
            Inputs = ["mid.txt"],
            Outputs = ["out.txt"],
        });

    private static async Task<RebuildReasonLog> BuildAsync(string root, string firstCommand = "cp src.txt mid.txt")
    {
        var (first, second) = Pipeline(root, firstCommand);
        second.Prerequisites.Add(first);
        var reasons = new RebuildReasonLog();
        using var store = ActionStore.Open(Path.Combine(root, ".tazel"));
        using var reporter = new Reporter(MessageFormat.Jsonl, new StringWriter(), When.Never, true, When.Never);
        var executor = new Executor(1, false, new ActionCache(new Digests(), store), reporter, null, CachePolicy.Normal, null, reasons);
        Assert.True(await executor.RunAsync([second], TestContext.Current.CancellationToken));
        return reasons;
    }

    [Fact]
    public async Task EachRebuildRecordsItsFirstCauseAndTheChainLeadsBackToTheSource()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the commands are sh");
        using var module = new TemporaryModule().Write("src.txt", "one\n");

        var first = await BuildAsync(module.Root);
        Assert.All(first.All, reason => Assert.Equal(RebuildCause.NoRecord, reason.Cause));
        Assert.Equal(2, first.All.Count);

        Assert.Empty((await BuildAsync(module.Root)).All);

        File.WriteAllText(Path.Combine(module.Root, "src.txt"), "two\n");
        var all = (await BuildAsync(module.Root)).All;
        var second = Assert.Single(all, reason => reason.Target == "//:second");
        Assert.Equal(RebuildCause.InputChanged, second.Cause);
        Assert.Equal(Path.Combine(module.Root, "mid.txt"), second.File);
        Assert.NotEqual(second.Was, second.Now);

        var chain = RebuildReasons.Chain(second, all);
        Assert.Equal(["//:first", "//:second"], chain.Select(reason => reason.Target));
        Assert.Equal(RebuildCause.InputChanged, chain[0].Cause);
        Assert.Equal(Path.Combine(module.Root, "src.txt"), chain[0].File);
    }

    [Fact]
    public async Task RewritingTheSameBytesRunsNothingAndACommandChangeIsNamed()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the commands are sh");
        using var module = new TemporaryModule().Write("src.txt", "one\n");
        await BuildAsync(module.Root);

        File.WriteAllText(Path.Combine(module.Root, "src.txt"), "one\n");
        Assert.Empty((await BuildAsync(module.Root)).All);

        // Same output bytes, other command: the first reruns for its command, and the second, reading the same bytes,
        // does not run at all.
        var reason = Assert.Single((await BuildAsync(module.Root, "cat src.txt > mid.txt")).All);
        Assert.Equal(RebuildCause.CommandChanged, reason.Cause);
        Assert.Equal("//:first", reason.Target);
    }

    [Fact]
    public async Task AnOutputChangedBehindTheBuildsBackIsNamed()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the commands are sh");
        using var module = new TemporaryModule().Write("src.txt", "one\n");
        await BuildAsync(module.Root);

        File.WriteAllText(Path.Combine(module.Root, "out.txt"), "edited by hand\n");
        var reason = Assert.Single((await BuildAsync(module.Root)).All);
        Assert.Equal(RebuildCause.OutputChanged, reason.Cause);
        Assert.Equal(Path.Combine(module.Root, "out.txt"), reason.File);
    }

    [Fact]
    public void TheChainStopsAtACycleAndAtOtherCauses()
    {
        var a = new RebuildReason("//:a", "A", RebuildCause.InputChanged, "/b.out", "1", "2", ["/a.out"]);
        var b = new RebuildReason("//:b", "B", RebuildCause.InputChanged, "/a.out", "1", "2", ["/b.out"]);
        Assert.Equal(["B", "A"], RebuildReasons.Chain(a, [a, b]).Select(reason => reason.Description));

        var c = new RebuildReason("//:c", "C", RebuildCause.CommandChanged, null, null, null, ["/c.out"]);
        Assert.Equal(["C"], RebuildReasons.Chain(c, [a, b, c]).Select(reason => reason.Description));
    }

    [Fact]
    public void ReasonsSurviveTheFileAndAMissingFileReadsAsNoBuild()
    {
        using var module = new TemporaryModule();
        var state = Path.Combine(module.Root, ".tazel");
        Assert.Null(RebuildReasons.Read(state));

        var reason = new RebuildReason("//:a", "A", RebuildCause.InputAdded, "/x.h", null, "abc", ["/a.out"]);
        RebuildReasons.Write(state, [reason]);
        var read = Assert.Single(RebuildReasons.Read(state)!);
        Assert.Equal(reason.Target, read.Target);
        Assert.Equal(reason.Cause, read.Cause);
        Assert.Equal(reason.Outputs, read.Outputs);
        Assert.Contains("\"InputAdded\"", File.ReadAllText(Path.Combine(state, RebuildReasons.RelativePath)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("log why")]
    [InlineData("log why //:a //:b")]
    public void LogWhyTakesExactlyOneLabel(string line) =>
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(line.Split(' ')));

    [Theory]
    [InlineData(RebuildCause.NoRecord, null, null, null, "no earlier run was recorded")]
    [InlineData(RebuildCause.CommandChanged, null, null, null, "its command, directory or environment changed")]
    [InlineData(RebuildCause.InputChanged, "src/a.h", "aaaaaaaaaaaaaaaa", null, "src/a.h was removed")]
    [InlineData(RebuildCause.InputChanged, "src/a.h", "aaaaaaaaaaaaaaaa", "bbbbbbbbbbbbbbbb", "src/a.h changed (aaaaaaaaaaaa -> bbbbbbbbbbbb)")]
    [InlineData(RebuildCause.InputAdded, "src/b.h", null, "cccccccccccccccc", "src/b.h is read for the first time")]
    [InlineData(RebuildCause.OutputChanged, "out/a.o", "aaaaaaaaaaaaaaaa", null, "out/a.o, which it writes, was changed or removed since")]
    [InlineData(RebuildCause.Forced, null, null, null, "--nocache, --recompile or a disabled local cache ran it regardless")]
    public async Task LogWhyNamesEachCause(RebuildCause cause, string? file, string? was, string? now, string expected)
    {
        using var module = new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile)
            .Write("app/BUILD.csx", "using Progmasoft.Tazel.Dsl.Build.Prelude;\n");
        var full = file is null ? null : Path.Combine(module.Root, file);
        RebuildReasons.Write(Path.Combine(module.Root, ".tazel"),
            [new RebuildReason("//app:tool", "Compiling //app:tool main.c", cause, full, was, now, [Path.Combine(module.Root, "out/a.o")])]);

        // :tool is read in the package of the working directory, app/.
        using var output = new StringWriter();
        var status = await Program.RunAsync(["--color", "never", "log", "why", ":tool"], Path.Combine(module.Root, "app"), output,
            TestContext.Current.CancellationToken);
        Assert.True(status == 0, output.ToString());
        Assert.Contains(expected, output.ToString(), StringComparison.Ordinal);
        Assert.Contains("-> Compiling //app:tool main.c", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void LogWhyParsesItsLabel()
    {
        var command = Assert.IsType<LogCommand>(CommandLine.Parse(["log", "why", "//app:greeter"]));
        Assert.Equal(LogAction.Why, command.Action);
        Assert.Equal("//app:greeter", command.Argument);
    }

    [Fact]
    public async Task LogWhyTellsTheChainAfterAHeaderChange()
    {
        Assert.SkipWhen(Host.Which("cc") is null && Host.Which("gcc") is null && Host.Which("clang") is null, "no C compiler");
        using var module = new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile)
            .Write("BUILD.csx", """
                using Progmasoft.Tazel.Dsl.Build.Prelude;
                CC.StaticLibrary("math", new() { Sources = ["math.c"], Headers = ["math.h"] });
                CC.Executable("app", new() { Sources = ["main.c"], Depends = ["//:math"] });
                """)
            .Write("math.h", "int add(int a, int b);\n")
            .Write("math.c", "#include \"math.h\"\nint add(int a, int b) { return a + b; }\n")
            .Write("main.c", "#include \"math.h\"\nint main(void) { return add(1, 1) - 2; }\n");

        var (status, output) = await module.TazelAsync(".", ["--color", "never", "log", "why", "//:app"]);
        Assert.Equal(0, status);
        Assert.Contains("no build has been recorded", output, StringComparison.Ordinal);

        (status, output) = await module.TazelAsync(".", ["--color", "never", "build", "//:app"]);
        Assert.True(status == 0, output);
        (status, output) = await module.TazelAsync(".", ["--color", "never", "build", "//:app"]);
        Assert.True(status == 0, output);
        (status, output) = await module.TazelAsync(".", ["--color", "never", "log", "why", "//:app"]);
        Assert.Contains("was not rebuilt in the last build", output, StringComparison.Ordinal);

        module.Write("math.h", "int add(int a, int b); /* documented */\nint sub(int a, int b);\n");
        (status, output) = await module.TazelAsync(".", ["--color", "never", "build", "//:app"]);
        Assert.True(status == 0, output);
        (status, output) = await module.TazelAsync(".", ["--color", "never", "log", "why", "//:app"]);
        Assert.Equal(0, status);
        Assert.Contains("math.h changed", output, StringComparison.Ordinal);
        Assert.Contains("-> Compiling //:app main.c", output, StringComparison.Ordinal);
    }
}

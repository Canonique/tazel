// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Output;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>Files that change while an action reads them: what it wrote is of neither state for sure.</summary>
public sealed class ChangedWhileBuiltTests : IDisposable
{
    private readonly TemporaryModule _module = new();

    public void Dispose() => _module.Dispose();

    private string Read(string file) => File.ReadAllText(Path.Combine(_module.Root, file));

    private async Task<string> BuildAsync(string command, string source = "src.txt", BuildAction? before = null)
    {
        var action = new BuildAction
        {
            Description = "Copying",
            Command = ["sh", "-c", command],
            Directory = _module.Root,
            Inputs = [source],
            Outputs = ["out.txt"],
            Depfile = "out.d",
        };
        if (before is not null)
        {
            action.Prerequisites.Add(before);
        }

        using var store = ActionStore.Open(Path.Combine(_module.Root, ".tazel"));
        var output = new StringWriter();
        using var reporter = new Reporter(MessageFormat.ScriptFriendlyStdio, output, When.Never, quiet: false, When.Never);
        var digests = new Digests();
        var graph = ActionGraph.Open(Path.Combine(_module.Root, ".tazel"), digests, _ => { });
        var executor = new Executor(1, false, new ActionCache(digests, store), reporter, graph: graph);
        Assert.True(await executor.RunAsync([action], TestContext.Current.CancellationToken));
        graph.Save();
        return output.ToString();
    }

    // The same command line each time, as the action is another one else: the first run finds the file that makes it slow.
    // The edit puts an older file in the place of the other, which only the change time shows; macOS does not give that.
    private static readonly string Copy = "cat src.txt header.txt > out.txt; echo 'out.txt: src.txt header.txt' > out.d; " +
        $"if [ -f edit ]; then {(OperatingSystem.IsMacOS() ? "cat edit > \"$(cat which)\"; rm edit" : "mv edit \"$(cat which)\"")}; rm which; fi";

    [Theory]
    [InlineData("src.txt")]
    [InlineData("header.txt")]
    public async Task AnEditDuringTheActionIsBuiltTheNextTime(string edited)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the commands are sh");
        _module.Write("src.txt", "one\n").Write("header.txt", "two\n").Write("edit", "new\n").Write("which", edited + "\n");
        var output = await BuildAsync(Copy);
        Assert.Equal("one\ntwo\n", Read("out.txt"));
        Assert.Equal("new\n", Read(edited));
        Assert.Contains($"{edited} changed during \"Copying\"", output, StringComparison.Ordinal);

        output = await BuildAsync(Copy);
        Assert.Equal(Read("src.txt") + Read("header.txt"), Read("out.txt"));
        Assert.DoesNotContain("changed during", output, StringComparison.Ordinal);

        // That one is recorded.
        Assert.DoesNotContain("Copying", await BuildAsync(Copy), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnActionThatWritesNoDepfileIsRecordedToo()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the commands are sh");
        _module.Write("src.txt", "one\n");
        const string command = "cat src.txt > out.txt";
        Assert.Contains("Copying", await BuildAsync(command), StringComparison.Ordinal);
        Assert.DoesNotContain("Copying", await BuildAsync(command), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFileThatTheBuildMakesIsNoEdit()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the commands are sh");
        _module.Write("header.txt", "two\n");
        var made = new BuildAction
        {
            Description = "Making",
            Command = ["sh", "-c", "echo one > made.txt"],
            Directory = _module.Root,
            Inputs = [],
            Outputs = ["made.txt"],
        };
        // Written during the action, as one of the same tick of a coarse clock would seem to be.
        const string command = "cat made.txt header.txt > out.txt; touch made.txt; echo 'out.txt: made.txt' > out.d";
        Assert.DoesNotContain("changed during", await BuildAsync(command, "made.txt", made), StringComparison.Ordinal);
        Assert.Equal("one\ntwo\n", Read("out.txt"));
    }
}

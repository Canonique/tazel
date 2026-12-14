// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading.Tasks;
using Progmasoft.Tazel.Cli;
using Progmasoft.Tazel.Dsl.Custom;
using Progmasoft.Tazel.Output;
using Spectre.Console;
using Xunit;

namespace Progmasoft.Tazel.Tests;

/// <summary>Parsing, quoting, and execution tests for <c>tazel exec</c>.</summary>
public sealed class ExecCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tazel-exec-" + Guid.NewGuid().ToString("N"));

    public ExecCommandTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore transient cleanup locks on Windows.
        }
    }

    private static (Commands Commands, StringWriter Writer) MakeCommands(string directory)
    {
        var writer = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Out = new AnsiConsoleOutput(writer),
        });
        var reporter = new Reporter(console, quiet: false, When.Never);
        return (new Commands(reporter, directory), writer);
    }

    [Fact]
    public void ParseAcceptsSingleLineAndAfterDashFormsAndRejectsInvalidCombinations()
    {
        var single = Assert.IsType<ExecCommand>(CommandLine.Parse(["exec", "tazel build"]));
        Assert.Equal("tazel build", single.Line);
        Assert.Empty(single.Arguments);

        var multi = Assert.IsType<ExecCommand>(CommandLine.Parse(["exec", "--", "foo", "-o", "bar"]));
        Assert.Null(multi.Line);
        Assert.Equal(["foo", "-o", "bar"], multi.Arguments);

        var help = Assert.IsType<HelpCommand>(CommandLine.Parse(["exec", "--help"]));
        Assert.Equal("exec", help.Topic);

        // Missing arguments and empty --
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["exec"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["exec", "--"]));

        // Multiple unquoted arguments without --
        var extraErr = Assert.Throws<CommandLineException>(() => CommandLine.Parse(["exec", "tazel", "build"]));
        Assert.Contains("quote the whole command", extraErr.Message, StringComparison.Ordinal);

        // Both positional and --
        var bothErr = Assert.Throws<CommandLineException>(() => CommandLine.Parse(["exec", "foo", "--", "bar"]));
        Assert.Contains("not both", bothErr.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void QuoteArgumentsQuotesPosixSafelyAndValidatesWindowsCharacters()
    {
        Assert.Equal("'foo' '-o' 'bar'", CustomStep.Shell.QuoteArguments(["foo", "-o", "bar"], windows: false));
        Assert.Equal(
            "'echo' 'a b' 'it'\\''s' '$HOME;false'",
            CustomStep.Shell.QuoteArguments(["echo", "a b", "it's", "$HOME;false"], windows: false));

        Assert.Equal("\"foo\" \"-o\" \"a b\"", CustomStep.Shell.QuoteArguments(["foo", "-o", "a b"], windows: true));

        Assert.Throws<CommandLineException>(() => CustomStep.Shell.QuoteArguments(["a\"b"], windows: true));
        Assert.Throws<CommandLineException>(() => CustomStep.Shell.QuoteArguments(["%PATH%"], windows: true));
        Assert.Throws<CommandLineException>(() => CustomStep.Shell.QuoteArguments(["a\nb"], windows: true));
        Assert.Throws<CommandLineException>(() => CustomStep.Shell.QuoteArguments(["a\rb"], windows: true));
    }

    [Fact]
    public async Task ExecRunsOneArgumentAndAfterDashFormsInWorkingDirectoryAndPropagatesExitCode()
    {
        var cancel = TestContext.Current.CancellationToken;
        var (commands, writer) = MakeCommands(_root);
        using (writer)
        {
            // 1. One-argument form runs in working directory and returns 0
            var marker = Path.Combine(_root, "ran.txt");
            var ok = await commands.RunAsync(CommandLine.Parse(["exec", "echo ok > ran.txt"]), cancel);
            Assert.Equal(0, ok);
            Assert.True(File.Exists(marker));

            // 2. Non-zero exit status is propagated
            var exitCode = await commands.RunAsync(CommandLine.Parse(["exec", "exit 7"]), cancel);
            Assert.Equal(7, exitCode);

            // 3. -- form passes arguments safely without shell splitting or injection
            if (!OperatingSystem.IsWindows())
            {
                var sentinel = Path.Combine(_root, "injected.txt");
                var safeCode = await commands.RunAsync(
                    CommandLine.Parse(["exec", "--", "true", "a b", $"; touch {sentinel}"]),
                    cancel);
                Assert.Equal(0, safeCode);
                Assert.False(File.Exists(sentinel));
            }
            else
            {
                var safeCode = await commands.RunAsync(
                    CommandLine.Parse(["exec", "--", "cmd", "/c", "exit 0"]),
                    cancel);
                Assert.Equal(0, safeCode);
            }

            // 4. tazel help exec succeeds
            var helpCode = await commands.RunAsync(CommandLine.Parse(["help", "exec"]), cancel);
            Assert.Equal(0, helpCode);
            Assert.Contains("tazel exec", writer.ToString(), StringComparison.Ordinal);
        }
    }
}

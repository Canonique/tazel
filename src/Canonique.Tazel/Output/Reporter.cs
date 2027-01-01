// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using Spectre.Console;

namespace Canonique.Tazel.Output;

/// <summary>When colors or the progress counter are shown.</summary>
internal enum When
{
    /// <summary>When the output is a terminal.</summary>
    Auto,

    /// <summary>Always.</summary>
    Always,

    /// <summary>Never.</summary>
    Never,
}

/// <summary>How a test ended.</summary>
internal enum TestStatus
{
    Passed,

    /// <summary>It passed before with the same program, data, arguments and environment, so it did not run again.</summary>
    Cached,
    Failed,
    TimedOut,
    Flaky,

    /// <summary>Its runs under <c>--runs-per-test</c> disagreed: some passed and some failed. It counts as failed.</summary>
    Inconsistent,
    NotBuilt,

    /// <summary>Built for a target platform that cannot run on this host without a runner.</summary>
    NotTested,

    /// <summary>Not started, because an earlier test failed under <c>--notest-keep-going</c>.</summary>
    NotRun,
}

/// <summary>One line of the summary of <c>tazel test</c>.</summary>
internal sealed record TestOutcome(string Label, TestStatus Status, TimeSpan Duration, string Log, string? LogFile = null)
{
    /// <summary>The JUnit XML files that the framework of the test wrote, one for each shard, with the cases of the test.</summary>
    public IReadOnlyList<string> Reports { get; init; } = [];
}

/// <summary>
/// Everything Tazel prints, in the format of <c>--message-format</c>: through Spectre.Console, or as messages of a
/// <see cref="MessageWriter"/>. It is safe to call from the jobs of a build. Disposing it ends what it wrote.
/// </summary>
internal sealed class Reporter : IDisposable
{
    private readonly System.Threading.Lock _lock = new();
    private readonly bool _quiet;
    private readonly bool _counter;
    private readonly MessageWriter? _writer;
    private readonly MessageLabels _labels;

    public Reporter(IAnsiConsole console, bool quiet, When progress, MessageLanguage language = MessageLanguage.EnUs)
    {
        Console = console;
        _quiet = quiet;
        _counter = progress == When.Always || (progress == When.Auto && !quiet && console.Profile.Capabilities.Interactive);
        Language = language == MessageLanguage.Auto ? MessageLanguage.EnUs : language;
        _labels = MessageLanguages.LabelsFor(Language);
    }

    /// <summary>A reporter of <paramref name="format"/>; <paramref name="color"/> and <paramref name="progress"/> are for rich-stdio alone.</summary>
    public Reporter(
        MessageFormat format,
        System.IO.TextWriter? output,
        When color,
        bool quiet,
        When progress,
        MessageLanguage language = MessageLanguage.EnUs,
        Daemon.DaemonTerminal? terminal = null)
        : this(CreateConsole(format == MessageFormat.RichStdio ? color : When.Never, output, terminal), quiet,
            format == MessageFormat.RichStdio ? progress : When.Never, language)
    {
        _writer = MessageWriter.For(format, output ?? System.Console.Out);
    }

    /// <summary>The effective concrete language of user-facing messages.</summary>
    public MessageLanguage Language { get; }

    /// <summary>The console of rich-stdio; the other formats do not write to it.</summary>
    public IAnsiConsole Console { get; }

    /// <summary>Whether this is rich-stdio, drawn with <see cref="Console"/>.</summary>
    public bool Rich => _writer is null;

    /// <summary>Ends what was written: the XML format closes its document.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            _writer?.Dispose();
        }
    }

    // Writes a message of the formats other than rich-stdio; false for rich-stdio.
    private bool Send(Message message)
    {
        if (_writer is null)
        {
            return false;
        }

        lock (_lock)
        {
            _writer.Write(message);
        }

        return true;
    }

    private static string? Some(string? text) => string.IsNullOrEmpty(text) ? null : text;

    /// <summary>
    /// A console with the colors that <paramref name="color"/> asks for; <paramref name="terminal"/> is what
    /// <paramref name="output"/> leads to when that is the client of the daemon.
    /// </summary>
    public static IAnsiConsole CreateConsole(When color, System.IO.TextWriter? output = null, Daemon.DaemonTerminal? terminal = null)
    {
        // Spectre.Console looks at the environment alone when the output is not this process's own.
        var plain = color == When.Never || (color == When.Auto && terminal is { IsTerminal: false });
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = color switch
            {
                _ when plain => AnsiSupport.No,
                When.Always => AnsiSupport.Yes,
                _ => AnsiSupport.Detect,
            },
            ColorSystem = plain ? ColorSystemSupport.NoColors : ColorSystemSupport.Detect,
            Out = output is null ? null : terminal?.For(output) ?? new AnsiConsoleOutput(output),
            // The enrichers of CI services turn ANSI on by themselves; --color decides here, and auto detects alone.
            Enrichment = new ProfileEnrichment { UseDefaultEnrichers = color == When.Auto },
        });
        if (plain || color == When.Always)
        {
            console.Profile.Capabilities.Ansi = !plain;
        }

        // Lines that go to a file or a pipe are not wrapped: a command line stays one line.
        if (output is null ? System.Console.IsOutputRedirected : terminal is not { IsTerminal: true })
        {
            console.Profile.Width = 4096;
        }

        return console;
    }

    /// <summary>A status line, such as what is being loaded; <c>--quiet</c> drops it.</summary>
    public void Status(string text)
    {
        if (!_quiet && !Send(new Message("status", new Field("text", text))))
        {
            Write($"[blue]INFO[/] {Markup.Escape(text)}");
        }
    }

    /// <summary>An action finished; its output, when it printed any, follows it.</summary>
    public void ActionDone(int done, int total, string description, string output, string? target = null)
    {
        if (_quiet && output.Length == 0)
        {
            return;
        }

        if (Send(new Message("action", new Field("done", done), new Field("total", total),
                new Field("description", description), new Field("target", target), new Field("output", Some(output)))))
        {
            SendProblems(Structured && output.Length > 0 ? Problem.OfTool(output) : [], target);
            return;
        }

        var counter = _counter ? $"[grey][[{done}/{total}]][/] " : "";
        lock (_lock)
        {
            if (!_quiet || output.Length > 0)
            {
                Console.MarkupLine($"{counter}{Markup.Escape(description)}");
            }

            if (output.Length > 0)
            {
                Console.WriteLine(output.TrimEnd('\n'));
            }
        }
    }

    /// <summary>An action failed, with its command line and what it printed.</summary>
    public void ActionFailed(string description, IReadOnlyList<string> command, string output, string? target = null)
    {
        if (Send(new Message("action-failed", new Field("description", description), new Field("target", target),
                new Field("command", command), new Field("output", Some(output)))))
        {
            SendProblems(Structured ? Problem.OfTool(output) : [], target);
            return;
        }

        lock (_lock)
        {
            Console.MarkupLine($"[red bold]FAILED[/] {Markup.Escape(description)}");
            Console.MarkupLine($"[grey]{Markup.Escape(Quote(command))}[/]");
            if (output.Length > 0)
            {
                Console.WriteLine(output.TrimEnd('\n'));
            }
        }
    }

    // The formats that programs read have each problem by itself; the plain lines have the text, which says the same.
    private bool Structured => _writer is JsonlWriter or XmlMessageWriter;

    private void SendProblems(IEnumerable<Problem> problems, string? target, string? code = null)
    {
        foreach (var problem in problems)
        {
            Send(new Message("diagnostic", new Field("severity", problem.Severity), new Field("code", problem.Code ?? code),
                new Field("message", problem.Message), new Field("file", problem.File is { } file ? Shown(file) : null),
                new Field("line", problem.Line), new Field("column", problem.Column), new Field("target", target)));
        }
    }

    /// <summary>
    /// An error of the project's files, ending the command: programs get a <c>diagnostic</c> for each place it names, and then
    /// the whole as <see cref="Error"/> writes it.
    /// </summary>
    public void ProjectError(string code, string message, string? joke = null)
    {
        SendProblems(Structured ? Problem.OfProject(message) : [], target: null, code);
        Error(code, message, null, joke);
    }

    /// <summary>What went wrong, ending the command, with how to fix it and a light line when there are ones.</summary>
    public void Error(string code, string message, string? help = null, string? joke = null)
    {
        if (Send(new Message("error", new Field("code", code), new Field("message", message), new Field("help", help),
                new Field("joke", joke))))
        {
            return;
        }

        lock (_lock)
        {
            var fancy = Console.Profile.Capabilities.Unicode;
            Console.MarkupLine($"[red bold]{(fancy ? "✖ " : "")}{Heading(code)}[/] [bold]{Markup.Escape(message)}[/]");
            if (help is not null)
            {
                Console.MarkupLine($"  [blue]{(fancy ? "├─" : "|-")}[/] [green]{(fancy ? "💡 " : "")}{Markup.Escape(_labels.Help)}:[/] {Markup.Escape(help)}");
            }

            Console.MarkupLine($"  [blue]{(fancy ? "├─" : "|-")}[/] [cyan]{(fancy ? "📖 " : "")}more:[/] tazel explain {code}");

            if (joke is not null)
            {
                Console.MarkupLine($"  [blue]{(fancy ? "╰─" : "`-")}[/] [magenta italic]{(fancy ? "🎭 " : "")}{Markup.Escape(joke)}[/]");
            }
        }
    }

    /// <summary>
    /// A problem in a file the user wrote, drawn as a little picture: the line, a mark under the problem with what it
    /// says, how to fix it, and a light line.
    /// </summary>
    public void Diagnostic(Dsl.Custom.Diagnostic problem)
    {
        ArgumentNullException.ThrowIfNull(problem);
        if (Send(new Message("diagnostic", new Field("severity", "error"), new Field("code", problem.Code), new Field("message", problem.Message),
                new Field("file", Shown(problem.File)), new Field("line", problem.Line), new Field("column", problem.Column),
                new Field("width", Math.Max(1, problem.Width)), new Field("label", problem.Label),
                new Field("source", problem.SourceLine), new Field("help", problem.Help), new Field("joke", problem.Joke))))
        {
            return;
        }

        lock (_lock)
        {
            var fancy = Console.Profile.Capabilities.Unicode;
            var number = problem.Line.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var pad = new string(' ', number.Length);
            var bar = fancy ? "│" : "|";
            var before = new string(' ', Math.Max(0, problem.Column - 1));
            var width = Math.Max(1, problem.Width);
            string Gutter(string left) => $"[blue]{left} {bar}[/]";

            Console.MarkupLine($"[red bold]{(fancy ? "✖ " : "")}{Heading(problem.Code)}[/] [bold]{Markup.Escape(problem.Message)}[/]");
            Console.MarkupLine($"[blue]{pad} {(fancy ? "╭─[[" : ",-[[")}[/] [cyan]{Markup.Escape($"{Shown(problem.File)}:{problem.Line}:{problem.Column}")}[/] [blue]]][/]");
            Console.MarkupLine(Gutter(pad));
            if (problem.SourceLine.Length > 0 || problem.Column == 1)
            {
                Console.MarkupLine($"{Gutter(number)} {Markup.Escape(problem.SourceLine)}");
                var mark = fancy
                    ? (width == 1 ? "┬" : new string('─', width / 2) + "┬" + new string('─', width - (width / 2) - 1))
                    : new string('^', width);
                var tee = fancy ? before + new string(' ', width / 2) : before;
                Console.MarkupLine($"{Gutter(pad)} [red bold]{Markup.Escape(before + mark)}[/]");
                Console.MarkupLine($"{Gutter(pad)} [red bold]{Markup.Escape(tee + (fancy ? "╰── " : "`-- "))}{Markup.Escape(problem.Label)}[/]");
                Console.MarkupLine(Gutter(pad));
            }

            if (problem.Help is not null)
            {
                Console.MarkupLine($"[blue]{pad} {(fancy ? "├─" : "|-")}[/] [green]{(fancy ? "💡 " : "")}{Markup.Escape(_labels.Help)}:[/] {Markup.Escape(problem.Help)}");
            }

            Console.MarkupLine($"[blue]{pad} {(fancy ? "├─" : "|-")}[/] [cyan]{(fancy ? "📖 " : "")}more:[/] tazel explain {problem.Code}");
            if (problem.Joke is not null)
            {
                Console.MarkupLine($"[blue]{pad} {(fancy ? "╰─" : "`-")}[/] [magenta italic]{(fancy ? "🎭 " : "")}{Markup.Escape(problem.Joke)}[/]");
            }
        }
    }

    // error[E0406]: the code in brackets, as rustc writes it; markup needs its brackets doubled.
    private string Heading(string code) => $"{Markup.Escape(_labels.Error)}[[{Markup.Escape(code)}]]:";

    // A file below the current directory is shown from there, which is shorter and what the user typed.
    private static string Shown(string file)
    {
        if (!System.IO.Path.IsPathRooted(file))
        {
            return file;
        }

        var relative = System.IO.Path.GetRelativePath(Environment.CurrentDirectory, file);
        return relative.StartsWith("..", StringComparison.Ordinal) ? file : relative;
    }

    /// <summary>Something the user should know that does not stop the command.</summary>
    public void Warning(string message)
    {
        if (!Send(new Message("warning", new Field("message", message))))
        {
            Write($"[yellow]{Markup.Escape(_labels.Warning)}[/]: {Markup.Escape(message)}");
        }
    }

    /// <summary>The end of a build.</summary>
    public void Success(string message)
    {
        if (!_quiet && !Send(new Message("success", new Field("message", message))))
        {
            Write($"[green]{Markup.Escape(message)}[/]");
        }
    }

    /// <summary>The summary of <c>tazel test</c>, a table of the tests and how each ended.</summary>
    public void TestSummary(IReadOnlyList<TestOutcome> outcomes, Driver.TestSummaryMode summary = Driver.TestSummaryMode.Short)
    {
        ArgumentNullException.ThrowIfNull(outcomes);
        var counts = new TestCounts(
            outcomes.Count,
            outcomes.Count(o => o.Status is TestStatus.Failed or TestStatus.TimedOut or TestStatus.Inconsistent or TestStatus.NotBuilt),
            outcomes.Count(o => o.Status == TestStatus.NotTested),
            outcomes.Count(o => o.Status == TestStatus.NotRun));
        if (_writer is not null)
        {
            SendTestSummary(counts);
        }
        else if (summary != Driver.TestSummaryMode.None)
        {
            WriteTestSummary(outcomes, summary, counts);
        }
    }

    /// <summary>How the tests of a summary ended, counted.</summary>
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Auto)]
    private readonly record struct TestCounts(int Total, int Failed, int NotTested, int NotRun)
    {
        public int Passed => Total - Failed - NotTested - NotRun;
    }

    private void SendTestSummary(TestCounts counts)
    {
        Send(new Message("test-summary", new Field("passed", counts.Passed), new Field("failed", counts.Failed),
            new Field("not-tested", counts.NotTested > 0 ? counts.NotTested : null),
            new Field("not-run", counts.NotRun > 0 ? counts.NotRun : null), new Field("total", counts.Total)));
    }

    private void WriteTestSummary(IReadOnlyList<TestOutcome> outcomes, Driver.TestSummaryMode summary, TestCounts counts)
    {
        var detailed = summary == Driver.TestSummaryMode.Detailed;
        var table = new Table().Border(TableBorder.Rounded).AddColumn("Test").AddColumn("Result").AddColumn(new TableColumn("Time").RightAligned());
        if (detailed)
        {
            table.AddColumn("Log");
        }

        var rows = summary == Driver.TestSummaryMode.Terse
            ? outcomes.Where(o => o.Status is not (TestStatus.Passed or TestStatus.Cached)).ToList()
            : outcomes;
        foreach (var outcome in rows)
        {
            string[] cells = [Markup.Escape(outcome.Label), StatusMarkup(outcome.Status), $"{outcome.Duration.TotalSeconds:0.0} s"];
            table.AddRow(detailed ? [.. cells, Markup.Escape(outcome.LogFile ?? "")] : cells);
        }

        lock (_lock)
        {
            if (rows.Count > 0)
            {
                Console.Write(table);
            }

            Console.MarkupLine(TotalLine(counts));
        }
    }

    private static string StatusMarkup(TestStatus status) => status switch
    {
        TestStatus.Passed => "[green]PASSED[/]",
        TestStatus.Cached => "[green]PASSED[/] [grey](cached)[/]",
        TestStatus.Flaky => "[yellow]FLAKY[/]",
        TestStatus.Inconsistent => "[red]FLAKY[/] [grey](runs disagree)[/]",
        TestStatus.TimedOut => "[red]TIMEOUT[/]",
        TestStatus.NotBuilt => "[red]NOT BUILT[/]",
        TestStatus.NotTested => "[yellow]BUILT, NOT TESTED[/]",
        TestStatus.NotRun => "[grey]NOT RUN[/]",
        _ => "[red]FAILED[/]",
    };

    private static string Tests(int count) => $"{count} test{(count == 1 ? "" : "s")}";

    private static string TotalLine(TestCounts counts) =>
        counts.Failed > 0
            ? $"[red]{counts.Failed} of {Tests(counts.Total)} failed{(counts.NotRun > 0 ? $", {counts.NotRun} not run" : "")}[/]"
            : counts.NotTested > 0
                ? $"[yellow]{Tests(counts.Passed)} passed, {counts.NotTested} built, not tested[/]"
                : $"[green]{Tests(counts.Total)} passed[/]";

    /// <summary>How many tests are about to run or to be looked up; for programs alone.</summary>
    public void TestPlan(int total) => Send(new Message("test-plan", new Field("total", total)));

    /// <summary>A test begins to run; for programs alone.</summary>
    public void TestStarted(string label) => Send(new Message("test-started", new Field("label", label)));

    /// <summary>A test has ended. Programs hear of it at once; people read the summary at the end.</summary>
    public void TestEnded(TestOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        Send(new Message("test", new Field("label", outcome.Label), new Field("status", StatusName(outcome.Status)),
            new Field("seconds", outcome.Duration.TotalSeconds), new Field("reports", outcome.Reports.Count > 0 ? outcome.Reports : null)));
    }

    /// <summary>A line a test printed, as it came, under <c>--test-output=streamed</c>.</summary>
    public void TestLine(string label, string line)
    {
        if (Send(new Message("test-output", new Field("label", label), new Field("text", line))))
        {
            return;
        }

        lock (_lock)
        {
            Console.WriteLine(line);
        }
    }

    /// <summary>The output of a test that failed.</summary>
    public void TestLog(string label, string log)
    {
        if (Send(new Message("test-log", new Field("label", label), new Field("log", log))))
        {
            return;
        }

        lock (_lock)
        {
            Console.MarkupLine($"[red]--- {Markup.Escape(label)} ---[/]");
            Console.WriteLine(log.TrimEnd('\n'));
        }
    }

    /// <summary>How to start a program that was built: where, with which command, and with which variables besides the ones of Tazel.</summary>
    public void Program(string label, IReadOnlyList<string> command, IReadOnlyList<string> environment, string directory)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(environment);
        if (!Send(new Message("program", new Field("label", label), new Field("program", command[0]), new Field("arguments", command.Skip(1).ToList()),
                new Field("environment", environment), new Field("directory", directory))))
        {
            Plain(string.Join('\n', [$"directory: {directory}", .. environment.Select(variable => $"environment: {variable}"), $"command: {Quote(command)}"]));
        }
    }

    /// <summary>Plain text, as help prints it.</summary>
    public void Plain(string text)
    {
        if (Send(new Message("output", new Field("text", text))))
        {
            return;
        }

        lock (_lock)
        {
            Console.WriteLine(text);
        }
    }

    /// <summary>A JSON document that a command prints as its result; the messages say that their text is one.</summary>
    public void Json(string document)
    {
        if (!Send(new Message("output", new Field("text", document), new Field("format", "json"))))
        {
            Plain(document);
        }
    }

    /// <summary>A heading of the output of a command, bold in rich-stdio.</summary>
    public void Strong(string text)
    {
        if (!Send(new Message("output", new Field("text", text))))
        {
            Write($"[bold]{Markup.Escape(text)}[/]");
        }
    }

    /// <summary>A table of the output of a command, such as the modules a search found.</summary>
    public void Table(IReadOnlyList<string> columns, IReadOnlyList<IReadOnlyList<string>> rows)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(rows);
        if (Send(new Message("table", new Field("columns", columns), new Field("rows", rows))))
        {
            return;
        }

        var table = new Table().Border(TableBorder.Rounded);
        foreach (var column in columns)
        {
            table.AddColumn(Markup.Escape(column));
        }

        foreach (var row in rows)
        {
            table.AddRow(row.Select(Markup.Escape).ToArray());
        }

        lock (_lock)
        {
            Console.Write(table);
        }
    }

    /// <summary>
    /// What an error code means, for the formats other than rich-stdio (which <c>tazel explain</c> draws itself):
    /// short is code, title and where; medium adds the first sentence and right text; long adds everything and related codes.
    /// </summary>
    public void Explanation(ErrorCode entry, Cli.HelpLength length, IReadOnlyList<string> related)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var first = entry.Explanation.IndexOf(". ", StringComparison.Ordinal);
        var text = length switch
        {
            Cli.HelpLength.Short => null,
            Cli.HelpLength.Long => entry.Explanation,
            _ => first < 0 ? entry.Explanation : entry.Explanation[..(first + 1)],
        };
        Send(new Message("explanation", new Field("code", entry.Code), new Field("title", entry.Title),
            new Field("where", entry.Where),
            new Field("text", text),
            new Field("wrong", length == Cli.HelpLength.Long ? entry.Wrong : null),
            new Field("right", length == Cli.HelpLength.Short ? null : entry.Right),
            new Field("related", length == Cli.HelpLength.Long && related.Count > 0 ? related : null)));
    }

    private static string StatusName(TestStatus status) => status switch
    {
        TestStatus.Passed => "passed",
        TestStatus.Cached => "cached",
        TestStatus.Flaky => "flaky",
        TestStatus.Inconsistent => "flaky-failed",
        TestStatus.TimedOut => "timed-out",
        TestStatus.NotBuilt => "not-built",
        TestStatus.NotTested => "built-not-tested",
        TestStatus.NotRun => "not-run",
        _ => "failed",
    };

    /// <summary>A command line as a shell would take it, for messages.</summary>
    public static string Quote(IEnumerable<string> command) =>
        string.Join(' ', command.Select(part =>
            part.Length > 0 && part.All(c => char.IsAsciiLetterOrDigit(c) || "-_./=:,+@%".Contains(c, StringComparison.Ordinal))
                ? part
                : "'" + part.Replace("'", "'\\''", StringComparison.Ordinal) + "'"));

    private void Write(string markup)
    {
        lock (_lock)
        {
            Console.MarkupLine(markup);
        }
    }
}

// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Output;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class OutputMessagesBranchCoverageTests
{
    [Fact]
    public void MessageWritersCoverScriptFriendlyJsonlXmlAndRichNull()
    {
        Assert.Null(MessageWriter.For(MessageFormat.RichStdio, TextWriter.Null));

        var formats = new[] { MessageFormat.ScriptFriendlyStdio, MessageFormat.Jsonl, MessageFormat.Xml };
        foreach (var format in formats)
        {
            using var sw = new StringWriter();
            using (var reporter = new Reporter(format, sw, When.Never, quiet: false, When.Never))
            {
                reporter.Plain("plain line");
                reporter.Strong("strong line");
                reporter.Status("status line");
                reporter.Success("success line");
                reporter.Warning("warning line");
                reporter.Error(ErrorCodes.Project, "err msg", "help text", "joke text");
                reporter.Table(["Col1", "Col2"], [["a", "b"], ["c", "d"]]);
                reporter.Explanation(ErrorCodes.Codes[0], HelpLength.Long, ["E0001"]);
                reporter.TestSummary([
                    new TestOutcome("//:p", TestStatus.Passed, TimeSpan.FromMilliseconds(5), ""),
                    new TestOutcome("//:c", TestStatus.Cached, TimeSpan.Zero, ""),
                    new TestOutcome("//:f", TestStatus.Failed, TimeSpan.FromMilliseconds(10), "fail log"),
                    new TestOutcome("//:t", TestStatus.TimedOut, TimeSpan.FromSeconds(1), ""),
                    new TestOutcome("//:fl", TestStatus.Flaky, TimeSpan.FromMilliseconds(3), ""),
                    new TestOutcome("//:nb", TestStatus.NotBuilt, TimeSpan.Zero, ""),
                    new TestOutcome("//:nt", TestStatus.NotTested, TimeSpan.Zero, ""),
                ]);
            }

            var output = sw.ToString();
            Assert.NotEmpty(output);
        }

        // Direct MessageWriter coverage for action/action-failed/unknown kinds and value types
        foreach (var format in formats)
        {
            using var sw = new StringWriter();
            using (var writer = MessageWriter.For(format, sw)!)
            {
                writer.Write(new Message("action", new Field("description", "cc a.c"), new Field("output", "ok\nline2")));
                writer.Write(new Message("action-failed", new Field("description", "cc b.c"),
                    new Field("command", (IReadOnlyList<string>)["cc", "b c.c"]), new Field("output", "err")));
                var custom = new Message("custom-kind", new Field("num", 42), new Field("flag", true), new Field("nil", null));
                if (format == MessageFormat.ScriptFriendlyStdio)
                {
                    Assert.Throws<ArgumentException>(() => writer.Write(custom));
                }
                else
                {
                    writer.Write(custom);
                }
            }

            Assert.NotEmpty(sw.ToString());
        }
    }
}

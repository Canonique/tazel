// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Dsl;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Custom;
using Canonique.Tazel.Output;
using Canonique.Tazel.Project;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class SelectorReporterAndMoreCommandsBranchCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tazel-srm-cov-{Guid.NewGuid():N}");
    private static readonly Version TestVersion = new(0, 7, 0);

    public SelectorReporterAndMoreCommandsBranchCoverageTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // Ignore transient cleanup lock on Windows.
        }
    }

    [Fact]
    public async Task SelectorCoversPackageWalkNamedErrorsAndIncompatibilityBranches()
    {
        File.WriteAllText(Path.Combine(_root, "MODULE.csx"), """
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "demo", Name = "sel", Version = "1.0.0" });
            """);
        var pkg = Path.Combine(_root, "pkg");
        var deep = Path.Combine(pkg, "sub", "deep");
        Directory.CreateDirectory(deep);
        File.WriteAllText(Path.Combine(pkg, "a.c"), "int a(void) { return 0; }\n");
        File.WriteAllText(Path.Combine(pkg, "b.m"), "int b(void) { return 0; }\n");
        File.WriteAllText(Path.Combine(pkg, "BUILD.csx"), """
            using Canonique.Tazel.Dsl.Build.Prelude;
            using Canonique.Tazel.Dsl.Common;
            CC.StaticLibrary("lib", new() { Sources = ["a.c"] });
            ObjectiveC.StaticLibrary("objc_default", new() { Sources = ["b.m"] });
            CC.StaticLibrary("win_only", new() { Sources = ["a.c"], TargetConstraints = [Os.Windows] });
            CC.Executable("depends_incompat", new() { Sources = ["a.c"], Depends = [":win_only"] });
            """);

        var ws = await Workspace.LoadAsync(_root, new BuildContext(BuildMode.Debug, Platform.LinuxAmd64), TestVersion);
        var selector = new Selector(ws, Platform.LinuxAmd64);

        // No BUILD.csx at root => current package is null
        Assert.Contains("in no package", Assert.Throws<ProjectException>(() => selector.Select([], _root, _ => true, "a target")).Message, StringComparison.Ordinal);

        // Nested subdir walks up to //pkg
        var fromDeep = selector.Select([], deep, _ => true, "a target");
        Assert.Single(fromDeep);
        Assert.True(selector.Skipped >= 2);

        // Named target errors: missing target in existing package vs nonexistent package
        Assert.Contains("has no target 'nope'", Assert.Throws<ProjectException>(() => selector.Select(["//pkg:nope"], _root, _ => true, "a target")).Message, StringComparison.Ordinal);
        Assert.Contains("no package //missing", Assert.Throws<ProjectException>(() => selector.Select(["//missing:x"], _root, _ => true, "a target")).Message, StringComparison.Ordinal);

        // Unwanted target
        Assert.Contains("is not a test", Assert.Throws<ProjectException>(() => selector.Select(["//pkg:lib"], _root, t => t.Kind == TargetKind.Test, "a test")).Message, StringComparison.Ordinal);

        // Incompatible target: Objective-C default constraint + transitive incompatible dependency
        Assert.Contains("default of Objective-C", Assert.Throws<ProjectException>(() => selector.Select(["//pkg:objc_default"], _root, _ => true, "a target")).Message, StringComparison.Ordinal);
        Assert.Contains("depends on //pkg:win_only", Assert.Throws<ProjectException>(() => selector.Select(["//pkg:depends_incompat"], _root, _ => true, "a target")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ReporterCoversAsciiUnicodeDiagnosticsErrorsAndTestSummaries()
    {
        ExerciseReporter(unicode: false);
        ExerciseReporter(unicode: true);
    }

    private void ExerciseReporter(bool unicode)
    {
        using var writer = new StringWriter();
        using var reporter = new Reporter(MessageFormat.RichStdio, writer, When.Never, quiet: false, When.Never);
        reporter.Console.Profile.Capabilities.Unicode = unicode;

        reporter.Error("E0001", "plain error");
        reporter.Error("E0002", "rich error", help: "fix it", joke: "keep smiling");

        var outsideFile = Path.Combine(_root, "sample.txt");
        var insideFile = Path.Combine(Environment.CurrentDirectory, "inside-sample.txt");

        // SourceLine empty & Column > 1 skips source snippet block
        reporter.Diagnostic(new Diagnostic("E0003", outsideFile, 1, 2, 1, "", "empty line", "here", null, null));
        // Width == 1 and Width > 1, with help & joke, both inside and outside cwd
        reporter.Diagnostic(new Diagnostic("E0004", insideFile, 10, 1, 1, "abc", "single char", "point", "try x", "joke"));
        reporter.Diagnostic(new Diagnostic("E0005", outsideFile, 12, 2, 4, "abcdef", "wide span", "span", "try y", "joke2"));

        // Quiet reporter with non-empty action output
        using var quietWriter = new StringWriter();
        using var quietReporter = new Reporter(MessageFormat.RichStdio, quietWriter, When.Never, quiet: true, When.Never);
        quietReporter.ActionDone(1, 1, "compile", "compiler warning\n");
        Assert.Contains("compiler warning", quietWriter.ToString(), StringComparison.Ordinal);

        // TestSummary: all statuses + singular/plural branches
        reporter.TestSummary([
            new TestOutcome("//:p", TestStatus.Passed, TimeSpan.FromSeconds(0.1), ""),
            new TestOutcome("//:c", TestStatus.Cached, TimeSpan.Zero, ""),
            new TestOutcome("//:f", TestStatus.Flaky, TimeSpan.FromSeconds(0.2), ""),
            new TestOutcome("//:t", TestStatus.TimedOut, TimeSpan.FromSeconds(1.0), ""),
            new TestOutcome("//:nb", TestStatus.NotBuilt, TimeSpan.Zero, ""),
            new TestOutcome("//:nt", TestStatus.NotTested, TimeSpan.Zero, ""),
            new TestOutcome("//:fail", TestStatus.Failed, TimeSpan.FromSeconds(0.3), ""),
        ]);
        reporter.TestSummary([new TestOutcome("//:one_fail", TestStatus.Failed, TimeSpan.Zero, "")]);
        reporter.TestSummary([
            new TestOutcome("//:p1", TestStatus.Passed, TimeSpan.Zero, ""),
            new TestOutcome("//:nt1", TestStatus.NotTested, TimeSpan.Zero, ""),
        ]);
        reporter.TestSummary([
            new TestOutcome("//:p1", TestStatus.Passed, TimeSpan.Zero, ""),
            new TestOutcome("//:p2", TestStatus.Passed, TimeSpan.Zero, ""),
            new TestOutcome("//:nt1", TestStatus.NotTested, TimeSpan.Zero, ""),
        ]);
        reporter.TestSummary([new TestOutcome("//:only_pass", TestStatus.Passed, TimeSpan.Zero, "")]);
        reporter.TestSummary([
            new TestOutcome("//:p1", TestStatus.Passed, TimeSpan.Zero, ""),
            new TestOutcome("//:p2", TestStatus.Passed, TimeSpan.Zero, ""),
        ]);

        var text = writer.ToString();
        Assert.Contains("error[E0002]", text, StringComparison.Ordinal);
        Assert.Contains("BUILT, NOT TESTED", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MoreCommandsCoversExplainAsciiUnicodeFetchVendorAndCurrentPackage()
    {
        File.WriteAllText(Path.Combine(_root, "MODULE.csx"), """
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "demo", Name = "more", Version = "1.0.0" });
            """);
        var pkg = Path.Combine(_root, "pkg");
        var deep = Path.Combine(pkg, "nested", "dir");
        Directory.CreateDirectory(deep);
        File.WriteAllText(Path.Combine(pkg, "a.c"), "int main(void) { return 0; }\n");
        File.WriteAllText(Path.Combine(pkg, "BUILD.csx"), """
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.Executable("app", new() { Sources = ["a.c"] });
            """);

        // Explain in ASCII and Unicode across Short, Medium, Long
        foreach (var unicode in new[] { false, true })
        {
            foreach (var args in new[]
            {
                new[] { "explain", "E0001" },
                new[] { "explain", "E0001", "--short" },
                new[] { "explain", "E0001", "--long" },
            })
            {
                using var sw = new StringWriter();
                using var rep = new Reporter(MessageFormat.RichStdio, sw, When.Never, quiet: false, When.Never);
                rep.Console.Profile.Capabilities.Unicode = unicode;
                var cmd = CommandLine.Parse(args);
                var status = await new Commands(rep, _root).RunAsync(cmd, CancellationToken.None);
                Assert.Equal(0, status);
            }
        }

        // Query from nested subdir inside pkg (CurrentPackage walk)
        using (var sw = new StringWriter())
        using (var rep = new Reporter(MessageFormat.RichStdio, sw, When.Never, quiet: false, When.Never))
        {
            var status = await new Commands(rep, deep).RunAsync(CommandLine.Parse(["query", ":app"]), CancellationToken.None);
            Assert.Equal(0, status);
            Assert.Contains("//pkg:app", sw.ToString(), StringComparison.Ordinal);
        }

        // Fetch with pattern + Vendor with no portal modules
        using (var sw = new StringWriter())
        using (var rep = new Reporter(MessageFormat.RichStdio, sw, When.Never, quiet: false, When.Never))
        {
            var status = await new Commands(rep, _root).RunAsync(CommandLine.Parse(["fetch", "//pkg:app"]), CancellationToken.None);
            Assert.Equal(0, status);
            Assert.Contains("for 1 target", sw.ToString(), StringComparison.Ordinal);
        }

        using (var sw = new StringWriter())
        using (var rep = new Reporter(MessageFormat.RichStdio, sw, When.Never, quiet: false, When.Never))
        {
            var status = await new Commands(rep, _root).RunAsync(CommandLine.Parse(["vendor"]), CancellationToken.None);
            Assert.Equal(0, status);
            Assert.Contains("depends on no module", sw.ToString(), StringComparison.Ordinal);
        }
    }
}

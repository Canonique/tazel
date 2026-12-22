// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Text.RegularExpressions;
using Canonique.Tazel.Cli;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary><c>tazel doc</c> (CLI.md): offline, pure Markdown, from the embedded docs and the help.</summary>
public sealed partial class DocumentationTests
{
    private static readonly HelpLength[] Lengths = [HelpLength.Short, HelpLength.Medium, HelpLength.Long];

    [Fact]
    public void TheIndexNamesEverySubject()
    {
        var index = Documentation.Render(null, [], HelpLength.Medium);
        Assert.StartsWith("# Tazel documentation", index, StringComparison.Ordinal);
        Assert.Contains("`tazel doc cli [<command>...]`", index, StringComparison.Ordinal);
        foreach (var subject in new[] { "architecture", "commands", "microvm", "plugins", "project-files", "remote-cache" })
        {
            Assert.Contains(subject, Documentation.Subjects);
            Assert.Contains($"`tazel doc {subject}`", index, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("readme", Documentation.Subjects);
    }

    [Fact]
    public void EverySubjectIsPureMarkdownWithoutRelativeMarkdownLinks()
    {
        foreach (var subject in Documentation.Subjects)
        {
            foreach (var length in Lengths)
            {
                var text = Documentation.Render(subject, [], length);
                Assert.DoesNotContain('\u001b', text);
                Assert.DoesNotContain("SPDX-License-Identifier", text, StringComparison.Ordinal);
                Assert.DoesNotContain("tazel-doc:", text, StringComparison.Ordinal);
                Assert.False(RelativeMarkdownLink().IsMatch(text), $"{subject} ({length}) links to a .md file");
                Assert.EndsWith("\n", text, StringComparison.Ordinal);
            }

            Assert.True(Documentation.Render(subject, [], HelpLength.Short).Length <=
                Documentation.Render(subject, [], HelpLength.Long).Length, subject);
        }
    }

    [Fact]
    public void CliRendersTheHelpOfTheCommands()
    {
        var list = Documentation.Render(Documentation.CliSubject, [], HelpLength.Medium);
        foreach (var command in CommandLine.Commands)
        {
            Assert.Contains($"`tazel doc cli {command}`", list, StringComparison.Ordinal);
        }

        foreach (var length in Lengths)
        {
            var build = Documentation.Render(Documentation.CliSubject, ["build"], length);
            Assert.StartsWith("# tazel build", build, StringComparison.Ordinal);
            Assert.Contains(Help.Text("build", length).TrimEnd(), build, StringComparison.Ordinal);
        }

        var daemon = Documentation.Render(Documentation.CliSubject, ["dotnet", "daemon"], HelpLength.Long);
        Assert.StartsWith("# tazel dotnet daemon", daemon, StringComparison.Ordinal);
        Assert.Contains(Help.Text("dotnet", HelpLength.Long).TrimEnd(), daemon, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("plugin", "did you mean plugins?")]
    [InlineData("nothing-like-it", "run tazel doc to list the subjects")]
    public void AnUnknownSubjectIsACommandLineError(string subject, string said)
    {
        var error = Assert.Throws<CommandLineException>(() => Documentation.Render(subject, [], HelpLength.Medium));
        Assert.Contains(said, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UnknownCommandsAndSubtopicsAreRefused()
    {
        Assert.Throws<CommandLineException>(() => Documentation.Render("cli", ["bild"], HelpLength.Medium));
        Assert.Throws<CommandLineException>(() => Documentation.Render("plugins", ["trust"], HelpLength.Medium));
    }

    [Fact]
    public void TheCommandLineRefusesShortWithLongAndUnknownSubjects()
    {
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["doc", "plugins", "--short", "--long"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["doc", "nowhere"]));
        var doc = Assert.IsType<DocCommand>(CommandLine.Parse(["doc", "cli", "dotnet", "daemon", "--long"]));
        Assert.Equal("cli", doc.Subject);
        Assert.Equal(["dotnet", "daemon"], doc.Path);
        Assert.Equal(HelpLength.Long, doc.Length);
    }

    [Fact]
    public void MarkersSliceTheLengths()
    {
        var text = $"# Title\n\nSummary.\n{Documentation.ShortEnd}\n\nCore.\n{Documentation.MediumEnd}\n\nExtra.\n";
        Assert.Equal("# Title\n\nSummary.\n", Documentation.Slice(text, HelpLength.Short));
        Assert.DoesNotContain("Extra", Documentation.Slice(text, HelpLength.Medium), StringComparison.Ordinal);
        Assert.Contains("Core.", Documentation.Slice(text, HelpLength.Medium), StringComparison.Ordinal);
        var all = Documentation.Slice(text, HelpLength.Long);
        Assert.Contains("Extra.", all, StringComparison.Ordinal);
        Assert.DoesNotContain("tazel-doc:", all, StringComparison.Ordinal);
        Assert.Equal("# Title\n\nFirst.\n", Documentation.Slice("# Title\n\nFirst.\n\n## Then\n\nMore.\n", HelpLength.Short));
    }

    [Fact]
    public void LinksToMarkdownFilesBecomeCommands()
    {
        Assert.Equal("see Trust (`tazel doc plugins`)", Documentation.RewriteLinks("see [Trust](plugins.md#trust)"));
        Assert.Equal("the README (`tazel doc`)", Documentation.RewriteLinks("the [README](../README.md)"));
        Assert.Equal("[site](https://tazel.net/a.md)", Documentation.RewriteLinks("[site](https://tazel.net/a.md)"));
        Assert.Equal("[code](../src/A.cs)", Documentation.RewriteLinks("[code](../src/A.cs)"));
    }

    [Fact]
    public void CompletionOffersTheSubjects()
    {
        foreach (var shell in Enum.GetValues<ShellKind>())
        {
            var script = ShellCompletion.Generate(shell);
            Assert.Contains("remote-cache", script, StringComparison.Ordinal);
            Assert.Contains("project-files", script, StringComparison.Ordinal);
        }
    }

    [GeneratedRegex(@"\]\((?![a-zA-Z][a-zA-Z0-9+.-]*:)[^)#\s]*\.md(#[^)]*)?\)")]
    private static partial Regex RelativeMarkdownLink();
}

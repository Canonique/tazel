// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class LicenseAndHelpTests
{
    [Fact]
    public void HelpSupportsShortMediumAndLong()
    {
        var medium = Assert.IsType<HelpCommand>(CommandLine.Parse(["help", "build"]));
        Assert.Equal(HelpLength.Medium, medium.Length);
        Assert.False(medium.Long);

        var @short = Assert.IsType<HelpCommand>(CommandLine.Parse(["help", "build", "--short"]));
        Assert.Equal(HelpLength.Short, @short.Length);
        Assert.False(@short.Long);

        var @long = Assert.IsType<HelpCommand>(CommandLine.Parse(["help", "build", "--long"]));
        Assert.Equal(HelpLength.Long, @long.Length);
        Assert.True(@long.Long);

        var shortText = Help.Text("build", HelpLength.Short);
        var mediumText = Help.Text("build", HelpLength.Medium);
        var longText = Help.Text("build", HelpLength.Long);
        Assert.DoesNotContain("More: tazel help build --long", shortText, StringComparison.Ordinal);
        Assert.Contains("More: tazel help build --long", mediumText, StringComparison.Ordinal);
        Assert.True(longText.Length > mediumText.Length);

        var generalShort = Help.Text(null, HelpLength.Short);
        var generalMedium = Help.Text(null, HelpLength.Medium);
        var generalLong = Help.Text(null, HelpLength.Long);
        Assert.DoesNotContain("Options of every command:", generalShort, StringComparison.Ordinal);
        Assert.Contains("Options of every command:", generalMedium, StringComparison.Ordinal);
        Assert.Contains("Exit status:", generalLong, StringComparison.Ordinal);
    }

    [Fact]
    public void HelpRejectsShortAndLongTogether()
    {
        var error = Assert.Throws<CommandLineException>(() => CommandLine.Parse(["help", "--short", "--long"]));
        Assert.Contains("together", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(new[] { "license" }, "Text")]
    [InlineData(new[] { "license", "--output", "text" }, "Text")]
    [InlineData(new[] { "license", "--output=md" }, "Markdown")]
    [InlineData(new[] { "license", "--output:markdown" }, "Markdown")]
    [InlineData(new[] { "license", "--output", "rst" }, "RestructuredText")]
    [InlineData(new[] { "license", "-o", "md" }, "Markdown")]
    [InlineData(new[] { "license", "-o=markdown" }, "Markdown")]
    [InlineData(new[] { "license", "-o:rst" }, "RestructuredText")]
    [InlineData(new[] { "license", "-orst" }, "RestructuredText")]
    [InlineData(new[] { "-o", "md", "license" }, "Markdown")]
    public void LicenseParsesAllOutputOptionForms(string[] args, string expected)
    {
        var cmd = Assert.IsType<LicenseCommand>(CommandLine.Parse(args));
        Assert.Equal(Enum.Parse<LicenseFormat>(expected), cmd.Format);
    }

    [Fact]
    public void LicenseRejectsUnknownFormatAndExtraArguments()
    {
        var bad = Assert.Throws<CommandLineException>(() => CommandLine.Parse(["license", "--output", "mdd"]));
        Assert.Contains("did you mean --output md", bad.Message, StringComparison.Ordinal);
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["license", "extra"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["license", "-o"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["license", "-o="]));
    }

    [Fact]
    public void LicenseFormatsIncludeMitPatentGrantAndShippedLibraries()
    {
        var text = LicenseText.Format(LicenseFormat.Text);
        Assert.Contains("License: MIT", text, StringComparison.Ordinal);
        Assert.Contains("Progmasoft Patent Grant 1.1 and Canonique Patent Grant 1.0", text, StringComparison.Ordinal);
        Assert.Contains("2026 Canonique", text, StringComparison.Ordinal);
        Assert.Contains("Spectre.Console", text, StringComparison.Ordinal);
        Assert.Contains("NuGet.Versioning", text, StringComparison.Ordinal);

        var md = LicenseText.Format(LicenseFormat.Markdown);
        Assert.StartsWith("# Tazel License", md, StringComparison.Ordinal);
        Assert.Contains("| Library | License | Source |", md, StringComparison.Ordinal);

        var rst = LicenseText.Format(LicenseFormat.RestructuredText);
        Assert.StartsWith("Tazel License" + Environment.NewLine + "=============", rst, StringComparison.Ordinal);
        Assert.Contains(":License: MIT", rst, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LicenseRunsWithoutWorkspace()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tazel-license-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var output = new StringWriter();
            var status = await Program.RunAsync(["--color", "never", "license", "-o", "md"], dir, output, TestContext.Current.CancellationToken);
            Assert.Equal(0, status);
            Assert.Contains("# Tazel License", output.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}

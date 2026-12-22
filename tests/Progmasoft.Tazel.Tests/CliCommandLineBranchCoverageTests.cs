// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using Progmasoft.Tazel.Cli;
using Progmasoft.Tazel.Output;
using Xunit;

namespace Progmasoft.Tazel.Tests;

public sealed class CliCommandLineBranchCoverageTests
{
    [Fact]
    public void BuildSettingArgumentsCoverValidAndInvalidForms()
    {
        var build = Assert.IsType<BuildCommand>(CommandLine.Parse([
            "build",
            "--//:flag",
            "--//pkg:opt=val",
            "--//pkg:opt2:val2",
            "--@ext//pkg:flag=1",
            "--no//:flag",
            "--no@ext//pkg:flag",
        ]));
        Assert.Equal(6, build.Flags.BuildSettings.Count);
        Assert.True(build.Flags.BuildSettings[4].IsNegated);
        Assert.Null(build.Flags.BuildSettings[0].RawValue);
        Assert.Equal("val", build.Flags.BuildSettings[1].RawValue);
        Assert.Equal("val2", build.Flags.BuildSettings[2].RawValue);

        Assert.Contains("not an option of tazel doctor", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["doctor", "--//:flag"])).Message, StringComparison.Ordinal);
        Assert.Contains("not a valid build setting label", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", "--@:flag"])).Message, StringComparison.Ordinal);
        Assert.Contains("not a valid build setting label", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", "--@//pkg:flag"])).Message, StringComparison.Ordinal);
        Assert.Contains("missing ':name'", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", "--//pkg"])).Message, StringComparison.Ordinal);
        Assert.Contains("invalid build setting name", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", "--//pkg:bad!name"])).Message, StringComparison.Ordinal);
        Assert.Contains("takes no value", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", "--no//pkg:flag=true"])).Message, StringComparison.Ordinal);
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", "--//bad..pkg/../x:flag"]));
    }

    [Fact]
    public void ShortOptionsRemappingAndErrorPathsCoverBranches()
    {
        Assert.Equal("out", Assert.IsType<PackageCommand>(CommandLine.Parse(["package", "-o=out"])).OutputDir);
        Assert.Equal("out", Assert.IsType<PackageCommand>(CommandLine.Parse(["package", "-o:out"])).OutputDir);
        Assert.Equal("out", Assert.IsType<PackageCommand>(CommandLine.Parse(["package", "-oout"])).OutputDir);
        Assert.True(Assert.IsType<VersionCommand>(CommandLine.Parse(["version", "-o=json"])).Json);
        Assert.Equal(DumpFormat.Json, Assert.IsType<DumpCommand>(CommandLine.Parse(["dump", "-o", "json"])).Format);
        Assert.Equal(LicenseFormat.Markdown, Assert.IsType<LicenseCommand>(CommandLine.Parse(["license", "-o", "md"])).Format);
        Assert.Equal("g:m", Assert.IsType<ModulesCommand>(CommandLine.Parse(["modules", "graph", "-d", "-i", "g:m"])).Invert);
        Assert.Equal("g:m", Assert.IsType<ModulesCommand>(CommandLine.Parse(["modules", "graph", "-i=g:m"])).Invert);
        Assert.Equal("g:m", Assert.IsType<ModulesCommand>(CommandLine.Parse(["modules", "graph", "-i:g:m"])).Invert);
        Assert.Equal("g:m", Assert.IsType<ModulesCommand>(CommandLine.Parse(["modules", "graph", "-ig:m"])).Invert);

        Assert.Contains("-o needs a value", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["package", "-o"])).Message, StringComparison.Ordinal);
        Assert.Contains("-o has an empty value", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["package", "-o="])).Message, StringComparison.Ordinal);
        Assert.Contains("-i needs a value", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["modules", "graph", "-i"])).Message, StringComparison.Ordinal);
        Assert.Contains("-i has an empty value", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["modules", "graph", "-i="])).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LongOptionErrorsDotnetSettingsAfterDashesAndFormatOfCoverBranches()
    {
        Assert.Contains("needs a value", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", "--jobs"])).Message, StringComparison.Ordinal);
        Assert.Contains("empty value", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", "--jobs="])).Message, StringComparison.Ordinal);
        Assert.Contains("is not an option", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", "--zzzz-unknown"])).Message, StringComparison.Ordinal);
        Assert.Contains("takes nothing after --", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", "--", "arg"])).Message, StringComparison.Ordinal);
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", "--dotnet-settings", "invalid-setting-without-equals"]));

        var parsed = CommandLine.Parse(["--dotnet-settings", "GCHeapHardLimit=512M", "--message-format", "jsonl", "--progress", "never", "doctor"]);
        Assert.Single(parsed.DotnetSettings);
        Assert.Equal(MessageFormat.Jsonl, parsed.Output.Format);
        Assert.Equal(When.Never, parsed.Output.Progress);

        Assert.Equal(MessageFormat.RichStdio, CommandLine.FormatOf(["build"]));
        Assert.Equal(MessageFormat.Jsonl, CommandLine.FormatOf(["--message-format", "jsonl", "build"]));
        Assert.Equal(MessageFormat.Xml, CommandLine.FormatOf(["--message-format=xml", "build"]));
        Assert.Equal(MessageFormat.ScriptFriendlyStdio, CommandLine.FormatOf(["--message-format:script-friendly-stdio", "build"]));
        Assert.Equal(MessageFormat.RichStdio, CommandLine.FormatOf(["run", "//:a", "--", "--message-format=jsonl"]));
        Assert.Equal(MessageFormat.RichStdio, CommandLine.FormatOf(["--message-format", "unknown"]));
    }
}

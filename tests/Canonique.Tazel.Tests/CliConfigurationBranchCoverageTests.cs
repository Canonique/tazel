// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Dsl.Configuration;
using Canonique.Tazel.Output;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class CliConfigurationBranchCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tazel-cfg-cov-{Guid.NewGuid():N}");

    public CliConfigurationBranchCoverageTests()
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

    private static Reporter QuietReporter() =>
        new(MessageFormat.ScriptFriendlyStdio, TextWriter.Null, When.Never, quiet: false, When.Never);

    [Fact]
    public void ValidateGetWhatIsAndUpdateCoverConfigurationCommandsBranches()
    {
        var cmds = new ConfigurationCommands(QuietReporter(), _root);
        var opts = new OutputOptions(When.Never, When.Never, Quiet: false, MessageFormat.ScriptFriendlyStdio);

        // ShownFrom: inside and outside workingDirectory
        Assert.Equal("sub/file.txt", ConfigurationCommands.ShownFrom(_root, Path.Combine(_root, "sub", "file.txt")));
        var outside = Path.GetFullPath(Path.Combine(_root, "..", "other.txt"));
        Assert.Equal(outside, ConfigurationCommands.ShownFrom(_root, outside));

        // Validate when no files exist in local layer
        Assert.Equal(0, cmds.Validate(ConfigurationKind.Options, LayerKind.Local));
        Assert.Equal(0, cmds.Validate(ConfigurationKind.Custom, LayerKind.Local));
        Assert.Equal(0, cmds.Validate(ConfigurationKind.Envs, LayerKind.Local));

        // OptionGet when local file does not exist
        Assert.Equal(0, cmds.Options(new OptionsCommand(opts, "get", "platform", null, LayerKind.Local, false)));

        // OptionWhatIs: valid, near suggestion, far unknown
        Assert.Equal(0, cmds.Options(new OptionsCommand(opts, "what-is", "platform", null, null, false)));
        Assert.Contains("did you mean platform?", Assert.Throws<CommandLineException>(
            () => cmds.Options(new OptionsCommand(opts, "what-is", "platfrm", null, null, false))).Message, StringComparison.Ordinal);
        Assert.Contains("is not an option", Assert.Throws<CommandLineException>(
            () => cmds.Options(new OptionsCommand(opts, "what-is", "zzzz-unknown", null, null, false))).Message, StringComparison.Ordinal);

        // OptionUpdate: missing file without --create throws
        Assert.Contains("add --create", Assert.Throws<CommandLineException>(
            () => cmds.Options(new OptionsCommand(opts, "update", "platform", "linux-amd64", LayerKind.Local, false))).Message, StringComparison.Ordinal);

        // OptionUpdate: --create creates file, then replace updates in-place, then append adds new entries
        Assert.Equal(0, cmds.Options(new OptionsCommand(opts, "update", "platform", "linux-amd64", LayerKind.Local, true)));
        Assert.Equal(0, cmds.Options(new OptionsCommand(opts, "update", "platform", "macos-arm64", LayerKind.Local, false)));
        Assert.Equal(0, cmds.Options(new OptionsCommand(opts, "update", "sandboxing-with-microvm", "true", LayerKind.Local, false)));
        Assert.Equal(0, cmds.Options(new OptionsCommand(opts, "update", "microvm-network", "true", LayerKind.Local, false)));
        Assert.Equal(0, cmds.Options(new OptionsCommand(opts, "update", "microvm-memory", "512", LayerKind.Local, false)));
        Assert.Equal(0, cmds.Options(new OptionsCommand(opts, "update", "microvm-cpus", "4", LayerKind.Local, false)));
        Assert.Equal(0, cmds.Options(new OptionsCommand(opts, "update", "dotnet-settings", "GCHeapHardLimit=512M", LayerKind.Local, false)));

        // Validate and OptionGet with all options populated
        Assert.Equal(0, cmds.Options(new OptionsCommand(opts, "validate", null, null, LayerKind.Local, false)));
        foreach (var name in new[] { "sandboxing-with-microvm", "microvm-network", "microvm-memory", "microvm-cpus", "platform", "dotnet-settings" })
        {
            Assert.Equal(0, cmds.Options(new OptionsCommand(opts, "get", name, null, LayerKind.Local, false)));
            Assert.Equal(0, cmds.Options(new OptionsCommand(opts, "get", name, null, null, false)));
        }

        // Validate Custom & Envs files
        File.WriteAllText(Path.Combine(_root, "tazel_custom.txt"), "hello: (\"echo\" \"hi\");\n");
        File.WriteAllText(Path.Combine(_root, "tazel_envs.txt"), "FOO: \"bar\";\n");
        Assert.Equal(0, cmds.Validate(ConfigurationKind.Custom, LayerKind.Local));
        Assert.Equal(0, cmds.Validate(ConfigurationKind.Envs, LayerKind.Local));
    }

    [Fact]
    public void OptionUpdateHandlesNotSetMissingSemicolonIfBlockDuplicatesAndIncludes()
    {
        var cmds = new ConfigurationCommands(QuietReporter(), _root);
        var opts = new OutputOptions(When.Never, When.Never, Quiet: false, MessageFormat.ScriptFriendlyStdio);
        var optionsPath = Path.Combine(_root, "tazel_options.txt");

        // Entry without trailing semicolon + OptionGet for a key not set in this file
        File.WriteAllText(optionsPath, "microvm-cpus: 2");
        Assert.Equal(0, cmds.Options(new OptionsCommand(opts, "get", "platform", null, LayerKind.Local, false)));
        Assert.Equal(0, cmds.Options(new OptionsCommand(opts, "update", "microvm-network", "false", LayerKind.Local, false)));

        // Inside .if block refuses edit
        File.WriteAllText(optionsPath, ".if host_os == linux\nmicrovm-cpus: 2;\n.end\n");
        Assert.Contains("inside .if", Assert.Throws<CommandLineException>(
            () => cmds.Options(new OptionsCommand(opts, "update", "microvm-cpus", "4", LayerKind.Local, false))).Message, StringComparison.Ordinal);

        // Duplicate entry refuses edit
        File.WriteAllText(optionsPath, "microvm-cpus: 2;\nmicrovm-cpus: 4;\n");
        Assert.Contains("2 times", Assert.Throws<CommandLineException>(
            () => cmds.Options(new OptionsCommand(opts, "update", "microvm-cpus", "8", LayerKind.Local, false))).Message, StringComparison.Ordinal);

        // Included file setting key refuses edit
        File.WriteAllText(Path.Combine(_root, "inc.txt"), "microvm-cpus: 2;\n");
        File.WriteAllText(optionsPath, ".include \"inc.txt\"\n");
        Assert.Contains("includes; edit that file", Assert.Throws<CommandLineException>(
            () => cmds.Options(new OptionsCommand(opts, "update", "microvm-cpus", "4", LayerKind.Local, false))).Message, StringComparison.Ordinal);
    }
}

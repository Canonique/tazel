// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class ShellCompletionAndExplainTests
{
    [Fact]
    public void ExplainSupportsShortMediumLongAndRejectsConflict()
    {
        var medium = Assert.IsType<ExplainCommand>(CommandLine.Parse(["explain", "E0406"]));
        Assert.Equal("E0406", medium.Code);
        Assert.Equal(HelpLength.Medium, medium.Length);
        Assert.False(medium.Long);

        var @short = Assert.IsType<ExplainCommand>(CommandLine.Parse(["explain", "e0406", "--short"]));
        Assert.Equal("E0406", @short.Code);
        Assert.Equal(HelpLength.Short, @short.Length);
        Assert.False(@short.Long);

        var @long = Assert.IsType<ExplainCommand>(CommandLine.Parse(["explain", "E0406", "--long"]));
        Assert.Equal(HelpLength.Long, @long.Length);
        Assert.True(@long.Long);

        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["explain", "E0406", "--short", "--long"]));
    }

    // The one message after the "start" that every jsonl output begins with.
    private static string AfterStart(string jsonl)
    {
        var lines = jsonl.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(2, lines.Length);
        Assert.StartsWith("{\"kind\":\"start\",", lines[0], StringComparison.Ordinal);
        return lines[1];
    }

    [Fact]
    public async Task ExplainShortMediumLongRenderDistinctLengthsInRichAndJsonl()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tazel-explain-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var shortRich = await RunAsync(["--color", "never", "explain", "E0406", "--short"], dir);
            var mediumRich = await RunAsync(["--color", "never", "explain", "E0406"], dir);
            var longRich = await RunAsync(["--color", "never", "explain", "E0406", "--long"], dir);

            Assert.Contains("E0406", shortRich, StringComparison.Ordinal);
            Assert.DoesNotContain("More: tazel explain E0406 --long", shortRich, StringComparison.Ordinal);
            Assert.True(shortRich.Length < mediumRich.Length);
            Assert.True(mediumRich.Length < longRich.Length);

            var shortJsonl = await RunAsync(["--message-format", "jsonl", "explain", "E0406", "--short"], dir);
            using var shortDoc = JsonDocument.Parse(AfterStart(shortJsonl));
            Assert.Equal("E0406", shortDoc.RootElement.GetProperty("code").GetString());
            Assert.True(shortDoc.RootElement.TryGetProperty("title", out _));
            Assert.False(shortDoc.RootElement.TryGetProperty("text", out _));
            Assert.False(shortDoc.RootElement.TryGetProperty("right", out _));
            Assert.False(shortDoc.RootElement.TryGetProperty("wrong", out _));

            var mediumJsonl = await RunAsync(["--message-format", "jsonl", "explain", "E0406"], dir);
            using var mediumDoc = JsonDocument.Parse(AfterStart(mediumJsonl));
            Assert.True(mediumDoc.RootElement.TryGetProperty("text", out _));
            Assert.False(mediumDoc.RootElement.TryGetProperty("wrong", out _));

            var longJsonl = await RunAsync(["--message-format", "jsonl", "explain", "E0406", "--long"], dir);
            using var longDoc = JsonDocument.Parse(AfterStart(longJsonl));
            Assert.True(longDoc.RootElement.TryGetProperty("wrong", out _));
            Assert.True(longDoc.RootElement.TryGetProperty("related", out _));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("bash", "Bash")]
    [InlineData("zsh", "Zsh")]
    [InlineData("fish", "Fish")]
    [InlineData("powershell", "PowerShell")]
    public void ShellCompletionParsesSupportedShells(string arg, string expectedName)
    {
        var command = Assert.IsType<ShellCompletionCommand>(CommandLine.Parse(["shell-completion", arg]));
        Assert.Equal(Enum.Parse<ShellKind>(expectedName), command.Shell);
    }

    [Fact]
    public void ShellCompletionRejectsMissingExtraAndUnknownShellsWithHints()
    {
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["shell-completion"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["shell-completion", "zsh", "bash"]));

        var pwshError = Assert.Throws<CommandLineException>(() => CommandLine.Parse(["shell-completion", "pwsh"]));
        Assert.Contains("did you mean powershell?", pwshError.Message, StringComparison.Ordinal);

        var typoError = Assert.Throws<CommandLineException>(() => CommandLine.Parse(["shell-completion", "zhs"]));
        Assert.Contains("did you mean zsh?", typoError.Message, StringComparison.Ordinal);

        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["shell-completion", "ZSH"]));
    }

    [Theory]
    [InlineData("Bash")]
    [InlineData("Zsh")]
    [InlineData("Fish")]
    [InlineData("PowerShell")]
    public void EveryShellScriptIncludesAllCommands(string shellName)
    {
        var script = ShellCompletion.Generate(Enum.Parse<ShellKind>(shellName));
        foreach (var cmd in CommandLine.Commands)
        {
            Assert.Contains(cmd, script, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void FishScriptErasesPriorCompletionsAndSupportsColonValuesWithoutDuplicatingOptions()
    {
        var script = ShellCompletion.Generate(ShellKind.Fish);
        Assert.Contains("complete -c tazel -e", script, StringComparison.Ordinal);
        Assert.Contains("function __tazel_complete_colon_opt", script, StringComparison.Ordinal);
        Assert.Contains("__tazel_complete_colon_opt --message-format rich-stdio script-friendly-stdio jsonl xml", script, StringComparison.Ordinal);
        Assert.DoesNotContain("echo \"$opt=\"", script, StringComparison.Ordinal);
    }

    [Fact]
    public void ZshScriptSupportsDirectSourceAndCompdef()
    {
        var script = ShellCompletion.Generate(ShellKind.Zsh);
        Assert.StartsWith("#compdef tazel", script, StringComparison.Ordinal);
        Assert.Contains("source <(tazel shell-completion zsh)", script, StringComparison.Ordinal);
        Assert.Contains("compdef _tazel tazel", script, StringComparison.Ordinal);
    }

    [Fact]
    public void PowerShellScriptIsCompatibleWithPowerShell51()
    {
        var script = ShellCompletion.Generate(ShellKind.PowerShell);
        Assert.Contains("PowerShell 5.1", script, StringComparison.Ordinal);
        Assert.Contains("Register-ArgumentCompleter -Native -CommandName 'tazel'", script, StringComparison.Ordinal);
        Assert.Contains("[System.Management.Automation.CompletionResult]::new", script, StringComparison.Ordinal);

        // Guard against PowerShell 7-only operators/parameters.
        Assert.DoesNotContain("??", script, StringComparison.Ordinal);
        Assert.DoesNotContain("&&", script, StringComparison.Ordinal);
        Assert.DoesNotContain("||", script, StringComparison.Ordinal);
        Assert.DoesNotContain("-AsHashtable", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShellCompletionRunsWithoutWorkspace()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tazel-completion-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var zsh = await RunAsync(["--color", "never", "shell-completion", "zsh"], dir);
            Assert.Contains("#compdef tazel", zsh, StringComparison.Ordinal);
            Assert.Contains("compdef _tazel tazel", zsh, StringComparison.Ordinal);

            var ps = await RunAsync(["--color", "never", "shell-completion", "powershell"], dir);
            Assert.Contains("Register-ArgumentCompleter", ps, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static async Task<string> RunAsync(string[] args, string directory)
    {
        using var output = new StringWriter();
        var status = await Program.RunAsync(args, directory, output, TestContext.Current.CancellationToken);
        Assert.Equal(0, status);
        return output.ToString();
    }
}

// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading.Tasks;
using Canonique.Tazel.Cache;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Dsl.Custom;
using Canonique.Tazel.Output;
using Canonique.Tazel.Project;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class CliCommandsDispatchBranchCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tazel-cmd-cov-{Guid.NewGuid():N}");
    private static readonly OutputOptions PlainOutput = new(When.Never, When.Never, Quiet: false, MessageFormat.ScriptFriendlyStdio);

    public CliCommandsDispatchBranchCoverageTests()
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

    private sealed record UnknownCommand(OutputOptions Output) : Command(Output);

    private static Reporter PlainReporter() =>
        new(MessageFormat.ScriptFriendlyStdio, TextWriter.Null, When.Never, quiet: false, When.Never);

    [Fact]
    public async Task RunAtOnceVersionWhatIsKeygenAndWrapperCoverBranches()
    {
        var ct = TestContext.Current.CancellationToken;
        using var reporter = PlainReporter();
        var cmds = new Commands(reporter, _root);

        // Version: text, verbose, json, json+verbose
        Assert.Equal(0, await cmds.RunAsync(new VersionCommand(PlainOutput, Verbose: false, Json: false), ct));
        Assert.Equal(0, await cmds.RunAsync(new VersionCommand(PlainOutput, Verbose: true, Json: false), ct));
        Assert.Equal(0, await cmds.RunAsync(new VersionCommand(PlainOutput, Verbose: false, Json: true), ct));
        Assert.Equal(0, await cmds.RunAsync(new VersionCommand(PlainOutput, Verbose: true, Json: true), ct));

        // Help, License, ShellCompletion, DotnetGet, CacheKeygen (signing & encryption)
        Assert.Equal(0, await cmds.RunAsync(new HelpCommand(PlainOutput, "build", HelpLength.Short), ct));
        Assert.Equal(0, await cmds.RunAsync(new LicenseCommand(PlainOutput, LicenseFormat.Text), ct));
        Assert.Equal(0, await cmds.RunAsync(new ShellCompletionCommand(PlainOutput, ShellKind.Bash), ct));
        Assert.Equal(0, await cmds.RunAsync(new DotnetGetCommand(PlainOutput, "GCSettings.LatencyMode"), ct));
        Assert.Equal(0, await cmds.RunAsync(new CacheKeygenCommand(PlainOutput, SigningAlgorithm.Ed25519, Encryption: false), ct));
        Assert.Equal(0, await cmds.RunAsync(new CacheKeygenCommand(PlainOutput, SigningAlgorithm.Ed25519MlDsa65, Encryption: true), ct));

        // DotnetWhatIs: valid terms (with and without title), near suggestion, unknown term
        Assert.Equal(0, await cmds.RunAsync(new DotnetWhatIsCommand(PlainOutput, "CLI"), ct));
        Assert.Equal(0, await cmds.RunAsync(new DotnetWhatIsCommand(PlainOutput, "RyuJIT"), ct));
        Assert.Contains("did you mean", (await Assert.ThrowsAsync<CommandLineException>(
            () => cmds.RunAsync(new DotnetWhatIsCommand(PlainOutput, "RyuJI"), ct))).Message, StringComparison.Ordinal);
        Assert.Contains("is not a term", (await Assert.ThrowsAsync<CommandLineException>(
            () => cmds.RunAsync(new DotnetWhatIsCommand(PlainOutput, "zzzz-not-a-term"), ct))).Message, StringComparison.Ordinal);

        // Unknown command throws InvalidOperationException
        await Assert.ThrowsAsync<InvalidOperationException>(() => cmds.RunAsync(new UnknownCommand(PlainOutput), ct));

        // Tool create-wrapper in temp dir
        var binDir = Path.Combine(_root, "bin");
        Directory.CreateDirectory(binDir);
        Assert.Equal(0, await cmds.RunAsync(new ToolWrapperCommand(PlainOutput, "mytool", binDir), ct));
    }

    [Fact]
    public async Task CleanPackageMigrateCustomAndSandboxRefusalCoverBranches()
    {
        var ct = TestContext.Current.CancellationToken;
        File.WriteAllText(Path.Combine(_root, "MODULE.csx"), TemporaryModule.ModuleFile);
        using var reporter = PlainReporter();
        var cmds = new Commands(reporter, _root);

        // Migrate when nothing to change
        Assert.Equal(0, await cmds.RunAsync(new MigrateCommand(PlainOutput), ct));

        // Clean dry-run empty, expunge missing, then with .tazel/out dry-run + delete
        Assert.Equal(0, await cmds.RunAsync(new CleanCommand(PlainOutput, Expunge: false, DryRun: true), ct));
        Assert.Equal(0, await cmds.RunAsync(new CleanCommand(PlainOutput, Expunge: true, DryRun: false), ct));
        var outDir = Path.Combine(_root, ".tazel", "out");
        Directory.CreateDirectory(outDir);
        File.WriteAllText(Path.Combine(outDir, "a.o"), "12345");
        Assert.Equal(0, await cmds.RunAsync(new CleanCommand(PlainOutput, Expunge: false, DryRun: true), ct));
        Assert.Equal(0, await cmds.RunAsync(new CleanCommand(PlainOutput, Expunge: true, DryRun: true), ct));
        Assert.Equal(0, await cmds.RunAsync(new CleanCommand(PlainOutput, Expunge: false, DryRun: false), ct));
        Assert.False(Directory.Exists(outDir));

        // Package: --list, default dir, external output dir
        Assert.Equal(0, await cmds.RunAsync(new PackageCommand(PlainOutput, List: true, AllowDirty: true, OutputDir: null), ct));
        Assert.Equal(0, await cmds.RunAsync(new PackageCommand(PlainOutput, List: false, AllowDirty: true, OutputDir: null), ct));
        var extOut = Path.Combine(Path.GetTempPath(), $"tazel-pkg-out-{Guid.NewGuid():N}");
        try
        {
            Assert.Equal(0, await cmds.RunAsync(new PackageCommand(PlainOutput, List: false, AllowDirty: true, OutputDir: extOut), ct));
        }
        finally
        {
            if (Directory.Exists(extOut))
            {
                Directory.Delete(extOut, recursive: true);
            }
        }

        // Custom: missing tazel_custom.txt, unknown command + near suggestion, wrong arity, missing program
        await Assert.ThrowsAsync<CustomCommandsException>(() => cmds.RunAsync(new CustomCommandLine(PlainOutput, ["hello"]), ct));
        File.WriteAllText(Path.Combine(_root, "tazel_custom.txt"), "hello: (\"definitely-not-a-program-xyz\" <1>);\n");
        Assert.Contains("did you mean 'hello'?", (await Assert.ThrowsAsync<CustomCommandsException>(
            () => cmds.RunAsync(new CustomCommandLine(PlainOutput, ["helo"]), ct))).Message, StringComparison.Ordinal);
        Assert.Contains("needs 1 arguments", (await Assert.ThrowsAsync<CommandLineException>(
            () => cmds.RunAsync(new CustomCommandLine(PlainOutput, ["hello"]), ct))).Message, StringComparison.Ordinal);
        Assert.Contains("takes 1 arguments", (await Assert.ThrowsAsync<CommandLineException>(
            () => cmds.RunAsync(new CustomCommandLine(PlainOutput, ["hello", "a", "b"]), ct))).Message, StringComparison.Ordinal);
        Assert.Contains("not found", (await Assert.ThrowsAsync<CustomCommandsException>(
            () => cmds.RunAsync(new CustomCommandLine(PlainOutput, ["hello", "a"]), ct))).Message, StringComparison.Ordinal);

        // Sandbox refusal when sandboxing-with-microvm: true
        File.WriteAllText(Path.Combine(_root, "tazel_options.txt"), "sandboxing-with-microvm: true;\n");
        Assert.Contains("sandboxing-with-microvm", (await Assert.ThrowsAsync<ProjectException>(
            () => cmds.RunAsync(new FetchCommand(PlainOutput, false, false, true), ct))).Message, StringComparison.Ordinal);
    }
}

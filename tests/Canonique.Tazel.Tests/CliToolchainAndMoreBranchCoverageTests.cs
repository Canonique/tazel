// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Output;
using Spectre.Console;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class CliToolchainAndMoreBranchCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tazel-tc-cov-{Guid.NewGuid():N}");
    private static readonly Version TestVersion = new(0, 7, 0);
    private static readonly OutputOptions PlainOutput = new(When.Never, When.Never, Quiet: false, MessageFormat.ScriptFriendlyStdio);

    public CliToolchainAndMoreBranchCoverageTests()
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

    private static Reporter PlainReporter() =>
        new(MessageFormat.ScriptFriendlyStdio, TextWriter.Null, When.Never, quiet: false, When.Never);

    private static Reporter RichReporter(bool unicode)
    {
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(TextWriter.Null),
        });
        console.Profile.Capabilities.Unicode = unicode;
        return new Reporter(console, quiet: false, When.Never);
    }

    [Fact]
    public async Task ToolchainCommandsCoverListWhichDoctorFetchAndRegisteredChecks()
    {
        var ct = TestContext.Current.CancellationToken;
        File.WriteAllText(Path.Combine(_root, "MODULE.csx"), TemporaryModule.ModuleFile);
        var cmds = new ToolchainCommands(PlainReporter(), _root, TestVersion);

        // No registered toolchains: List, Which, Fetch, Doctor
        Assert.Equal(0, await cmds.RunAsync(new ToolchainCommand(PlainOutput, ToolchainAction.List, new BuildFlags()), ct));
        Assert.Equal(0, await cmds.RunAsync(new ToolchainCommand(PlainOutput, ToolchainAction.Which, new BuildFlags()), ct));
        Assert.Equal(0, await cmds.RunAsync(new ToolchainCommand(PlainOutput, ToolchainAction.Fetch, new BuildFlags()), ct));
        Assert.Equal(0, await cmds.RunAsync(new ToolchainCommand(PlainOutput, ToolchainAction.Doctor, new BuildFlags()), ct));

        // Registered toolchain with missing tool and missing sysroot triggers Doctor problem count = 1
        var hostMember = TemporaryModule.HostPlatformMember;
        var otherMember = Host.Platform == Platform.LinuxAmd64 ? "MacOSArm64" : "LinuxAmd64";
        File.WriteAllText(Path.Combine(_root, "MODULE.csx"), $$"""
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "demo", Name = "app", Version = "1.0.0" });
            toolchains = Toolchains.Define("//tc:other_cc", "//tc:host_zig");
            """);
        Directory.CreateDirectory(Path.Combine(_root, "tc"));
        File.WriteAllText(Path.Combine(_root, "tc", "BUILD.csx"), $$"""
            using Canonique.Tazel.Dsl.Build.Toolchain.Prelude;
            using Canonique.Tazel.Dsl.Common;
            CC.Toolchain("other_cc", new()
            {
                ExecutionPlatform = Platform.{{otherMember}},
                TargetPlatform = Platform.{{otherMember}},
                Sysroot = "missing-sysroot-dir",
                Tools = new() { CCompiler = "definitely-missing-cc-xyz" },
            });
            Zig.Toolchain("host_zig", new()
            {
                ExecutionPlatform = Platform.{{hostMember}},
                TargetPlatform = Platform.{{hostMember}},
                Sysroot = ".",
                Tools = new() { Zig = "definitely-missing-zig-xyz" },
            });
            """);

        Assert.Equal(0, await cmds.RunAsync(new ToolchainCommand(PlainOutput, ToolchainAction.List, new BuildFlags()), ct));
        Assert.Equal(0, await cmds.RunAsync(new ToolchainCommand(PlainOutput, ToolchainAction.Which, new BuildFlags()), ct));
        Assert.Equal(1, await cmds.RunAsync(new ToolchainCommand(PlainOutput, ToolchainAction.Doctor, new BuildFlags()), ct));

        // Broken MODULE.csx in Doctor hits CheckRegisteredAsync catch branch
        File.WriteAllText(Path.Combine(_root, "MODULE.csx"), "this is invalid C#;");
        Assert.Equal(1, await cmds.RunAsync(new ToolchainCommand(PlainOutput, ToolchainAction.Doctor, new BuildFlags()), ct));

        // Outside a module: Doctor skips CheckRegisteredAsync
        var outside = Path.Combine(Path.GetTempPath(), $"tazel-tc-outside-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outside);
        try
        {
            var outsideCmds = new ToolchainCommands(PlainReporter(), outside, TestVersion);
            Assert.Equal(0, await outsideCmds.RunAsync(new ToolchainCommand(PlainOutput, ToolchainAction.Doctor, new BuildFlags()), ct));
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }

        Assert.Contains(Host.Platform.Name(), ToolchainCommands.Describe(Host.Platform), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExplainRichUnicodeAsciiPlainAndOfflineFetchCoverMoreCommandsBranches()
    {
        var ct = TestContext.Current.CancellationToken;
        var codeWithExamples = ErrorCodes.Codes[0].Code;
        foreach (var entry in ErrorCodes.Codes)
        {
            if (entry.Wrong is not null && entry.Right is not null)
            {
                codeWithExamples = entry.Code;
                break;
            }
        }

        // Plain (non-rich), Rich Unicode, Rich ASCII for Short / Medium / Long
        foreach (var reporter in new[] { PlainReporter(), RichReporter(unicode: true), RichReporter(unicode: false) })
        {
            var commands = new Commands(reporter, _root);
            foreach (var len in new[] { HelpLength.Short, HelpLength.Medium, HelpLength.Long })
            {
                Assert.Equal(0, await commands.RunAsync(new ExplainCommand(PlainOutput, codeWithExamples, len), ct));
            }
        }

        // FetchAsync: locked with missing lockfile fails; offline passes without network
        File.WriteAllText(Path.Combine(_root, "MODULE.csx"), TemporaryModule.ModuleFile);
        var cmds = new Commands(PlainReporter(), _root);
        Assert.Equal(1, await cmds.RunAsync(new FetchCommand(PlainOutput, Locked: true, Frozen: false, Offline: false), ct));
        Assert.Equal(0, await cmds.RunAsync(new FetchCommand(PlainOutput, Locked: false, Frozen: false, Offline: true), ct));
    }
}

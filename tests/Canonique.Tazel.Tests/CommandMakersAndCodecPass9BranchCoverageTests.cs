// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using Canonique.Tazel.Archive;
using Canonique.Tazel.Cli;
using Canonique.Tazel.MicroVM;
using Canonique.Tazel.PluginHost;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class CommandMakersAndCodecPass9BranchCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tazel-cmc9-cov-{Guid.NewGuid():N}");

    public CommandMakersAndCodecPass9BranchCoverageTests()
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore transient cleanup locks on Windows.
        }
    }

    [Fact]
    public void CommandMakersCoversRemainingValidationAndErrorBranches()
    {
        // Valid remote-download & remote-cache URI schemes
        var dlAll = Assert.IsType<BuildCommand>(CommandLine.Parse(["build", "--remote-download-outputs=all"]));
        Assert.Equal(RemoteDownload.All, dlAll.Flags.RemoteDownload);
        var dlTop = Assert.IsType<BuildCommand>(CommandLine.Parse(["build", "--remote-download-outputs=toplevel"]));
        Assert.Equal(RemoteDownload.TopLevel, dlTop.Flags.RemoteDownload);
        Assert.IsType<BuildCommand>(CommandLine.Parse(["build", "--remote-cache", "grpcs://cache.example.com"]));
        Assert.IsType<BuildCommand>(CommandLine.Parse(["build", "--remote-cache", "grpc+unix:///tmp/reapi.sock"]));
        Assert.IsType<BuildCommand>(CommandLine.Parse(["build", "--jobs", "4", "--remote-jobs", "8"]));

        // Error branches across MakeOptions, MakeIgnore, MakeTool, MakeValidate, MakeCache, Flags, MakeToolchain, RemoteAddress, Explain
        var invalidLines = new string[][]
        {
            ["options", "validate", "--create"],
            ["options", "zzz"],
            ["ignore", "create-from"],
            ["ignore", "add"],
            ["ignore", "delete"],
            ["ignore", "zzz"],
            ["ignore", "ad"],
            ["tool", "-o", "out", "launch", "foo"],
            ["tool", "create-wrapper", "a", "b"],
            ["tool", "zzz"],
            ["custom-cmds", "bad"],
            ["envs", "bad"],
            ["cache"],
            ["cache", "unknown"],
            ["build", "--jobs", "0"],
            ["build", "--jobs", "5000"],
            ["build", "--jobs", "abc"],
            ["build", "--remote-jobs", "0"],
            ["build", "--remote-jobs", "5000"],
            ["build", "--remote-jobs", "abc"],
            ["build", "--remote-download-outputs=minimal"],
            ["build", "--remote-cache", "not-a-uri"],
            ["toolchain", "zzz"],
            ["toolchain", "lis"],
            ["explain", "E9999"],
            ["explain", "E0000"],
            ["explain", "E0001", "--short", "--long"],
        };
        foreach (var args in invalidLines)
        {
            Assert.Throws<CommandLineException>(() => CommandLine.Parse(args));
        }
    }

    [Fact]
    public void BoundedTailAndMicroVMFilesCoverTruncationAndImageValidationBranches()
    {
        // BoundedTail: under limit (no prefix) vs over limit ("...\n" prefix)
        var small = new BoundedTail(100);
        small.Add("line1");
        Assert.Equal("line1", small.ToString());

        var tiny = new BoundedTail(10);
        tiny.Add("first-line");
        tiny.Add("second-line");
        tiny.Add("third");
        Assert.StartsWith("...\n", tiny.ToString(), StringComparison.Ordinal);

        // MicroVMFiles.CheckImage: missing SHA256SUMS, missing entry, missing file, sha mismatch, valid + IdentityOf
        var emptyDir = Path.Combine(_root, "mv_empty");
        Directory.CreateDirectory(emptyDir);
        Assert.Throws<MicroVMException>(() => MicroVMFiles.CheckImage(emptyDir));

        var badSumsDir = Path.Combine(_root, "mv_badsums");
        Directory.CreateDirectory(badSumsDir);
        File.WriteAllText(Path.Combine(badSumsDir, "SHA256SUMS"), "0000000000000000000000000000000000000000000000000000000000000000  other\n");
        Assert.Throws<MicroVMException>(() => MicroVMFiles.CheckImage(badSumsDir));

        var vmlinux = Path.Combine(badSumsDir, "vmlinux");
        var initrd = Path.Combine(badSumsDir, "initramfs.cpio.gz");
        File.WriteAllText(vmlinux, "kernel");
        var vSha = Sha256Sums.Sha256(vmlinux);
        File.WriteAllText(Path.Combine(badSumsDir, "SHA256SUMS"), $"{vSha}  vmlinux\n{vSha}  initramfs.cpio.gz\n");
        // Missing initramfs
        Assert.Throws<MicroVMException>(() => MicroVMFiles.CheckImage(badSumsDir));

        // Mismatched initramfs
        File.WriteAllText(initrd, "different");
        Assert.Throws<MicroVMException>(() => MicroVMFiles.CheckImage(badSumsDir));

        // Valid image + IdentityOf
        var iSha = Sha256Sums.Sha256(initrd);
        File.WriteAllText(Path.Combine(badSumsDir, "SHA256SUMS"), $"{vSha}  vmlinux\n{iSha}  initramfs.cpio.gz\n");
        MicroVMFiles.CheckImage(badSumsDir);
        Assert.Equal(64, MicroVMFiles.IdentityOf(badSumsDir).Length);
    }

    [Fact]
    public void CustomLexerCoversDirectiveCommentsQuotesAndPlaceholderErrors()
    {
        // Directive with single-quoted, backtick-quoted, double-quoted strings containing '#' and trailing '#' comment
        var tokens = new Dsl.Custom.Lexer.CustomLexer(".include 'a#b' # comment\n.include `c#d`\n.include \"e#f\"\n", "tazel_custom.txt").Tokens();
        Assert.Equal(3, tokens.Count);

        // Placeholder error cases: unclosed at EOF, whitespace before '>', <0>, <999>, non-digits (<1/> and <1a>)
        foreach (var bad in new[] { "cmd <1", "cmd <1 >", "cmd <0>", "cmd <999>", "cmd <1/>", "cmd <1a>" })
        {
            Assert.Throws<Dsl.Custom.CustomCommandsException>(() => new Dsl.Custom.Lexer.CustomLexer(bad, "tazel_custom.txt").Tokens());
        }
    }
}

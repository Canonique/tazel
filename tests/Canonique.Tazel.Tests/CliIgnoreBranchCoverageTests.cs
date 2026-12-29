// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Output;
using Canonique.Tazel.Project.Ignore;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class CliIgnoreBranchCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tazel-ign-cov-{Guid.NewGuid():N}");
    private static readonly OutputOptions PlainOutput = new(When.Never, When.Never, Quiet: false, MessageFormat.ScriptFriendlyStdio);

    public CliIgnoreBranchCoverageTests()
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

    [Fact]
    public void CreateFromValidateAddAndDeleteCoverIgnoreCommandsBranches()
    {
        File.WriteAllText(Path.Combine(_root, "MODULE.csx"), TemporaryModule.ModuleFile);
        using var reporter = PlainReporter();
        var cmds = new IgnoreCommands(reporter, _root);

        // Validate when no .tazelignore exists
        Assert.Equal(0, cmds.Run(new IgnoreCommand(PlainOutput, "validate", null)));

        // Add/delete before .tazelignore exists fails
        Assert.Throws<IgnoreException>(() => cmds.Run(new IgnoreCommand(PlainOutput, "add", "*.o")));
        Assert.Throws<IgnoreException>(() => cmds.Run(new IgnoreCommand(PlainOutput, "delete", "*.o")));

        // create-from missing file & NUL byte file
        Assert.Throws<IgnoreException>(() => cmds.Run(new IgnoreCommand(PlainOutput, "create-from", "missing.gitignore")));
        var nulFile = Path.Combine(_root, "nul.gitignore");
        File.WriteAllText(nulFile, "a\0b");
        Assert.Throws<IgnoreException>(() => cmds.Run(new IgnoreCommand(PlainOutput, "create-from", nulFile)));

        // create-from valid gitignore with CRLF + directive lines that need escaping
        var gi = Path.Combine(_root, ".gitignore");
        File.WriteAllText(gi, "*.o\r\ninclude:foo\r\n!include:bar\r\n");
        Assert.Equal(0, cmds.Run(new IgnoreCommand(PlainOutput, "create-from", gi)));

        // create-from when .tazelignore already exists throws
        Assert.Throws<IgnoreException>(() => cmds.Run(new IgnoreCommand(PlainOutput, "create-from", gi)));

        // Nested module and hidden directory are skipped during validate; regular subdir is checked
        var sub = Path.Combine(_root, "sub");
        Directory.CreateDirectory(sub);
        File.WriteAllText(Path.Combine(sub, ".tazelignore"), "*.tmp\n");
        var nestedMod = Path.Combine(_root, "nested");
        Directory.CreateDirectory(nestedMod);
        File.WriteAllText(Path.Combine(nestedMod, "MODULE.csx"), TemporaryModule.ModuleFile);
        var hidden = Path.Combine(_root, ".hidden");
        Directory.CreateDirectory(hidden);
        Assert.Equal(0, cmds.Run(new IgnoreCommand(PlainOutput, "validate", null)));

        // Add: invalid patterns (empty, newline, comment, pragma/import/include), new pattern, duplicate pattern
        Assert.Throws<IgnoreException>(() => cmds.Run(new IgnoreCommand(PlainOutput, "add", "")));
        Assert.Throws<IgnoreException>(() => cmds.Run(new IgnoreCommand(PlainOutput, "add", "a\nb")));
        Assert.Throws<IgnoreException>(() => cmds.Run(new IgnoreCommand(PlainOutput, "add", "#comment")));
        Assert.Throws<IgnoreException>(() => cmds.Run(new IgnoreCommand(PlainOutput, "add", "pragma:x")));
        Assert.Throws<IgnoreException>(() => cmds.Run(new IgnoreCommand(PlainOutput, "add", "import:x")));
        Assert.Throws<IgnoreException>(() => cmds.Run(new IgnoreCommand(PlainOutput, "add", "include:x")));

        Assert.Equal(0, cmds.Run(new IgnoreCommand(PlainOutput, "add", "*.log")));
        Assert.Equal(0, cmds.Run(new IgnoreCommand(PlainOutput, "add", "*.log")));

        // Delete: missing line throws; existing line (and duplicate lines) succeed
        Assert.Throws<IgnoreException>(() => cmds.Run(new IgnoreCommand(PlainOutput, "delete", "*.missing")));
        Assert.Equal(0, cmds.Run(new IgnoreCommand(PlainOutput, "delete", "*.log")));
        File.WriteAllText(Path.Combine(_root, ".tazelignore"), "*.dup\n*.dup");
        Assert.Equal(0, cmds.Run(new IgnoreCommand(PlainOutput, "delete", "*.dup")));

        // Explicit file validate and why outside root / directory / unmatched / empty Explain.
        Assert.Equal(0, cmds.Run(new IgnoreCommand(PlainOutput, "validate", ".tazelignore")));
        Assert.Throws<IgnoreException>(() => cmds.Run(new IgnoreCommand(PlainOutput, "validate", "nope.ignore")));
        Assert.Throws<IgnoreException>(() => cmds.Run(new IgnoreCommand(PlainOutput, "why", "../outside")));
        Assert.Equal(0, cmds.Run(new IgnoreCommand(PlainOutput, "why", "sub/")));
        Assert.Equal(0, cmds.Run(new IgnoreCommand(PlainOutput, "why", "file.c")));
        Assert.Equal(0, cmds.Run(new IgnoreCommand(PlainOutput, "why", ".hidden/")));
        Assert.False(IgnoreRules.For(_root).Explain("", directory: false).Ignored);
    }
}

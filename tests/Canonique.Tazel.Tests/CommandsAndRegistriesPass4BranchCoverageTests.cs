// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading.Tasks;
using Canonique.Tazel.Cache;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Dsl.Custom;
using Canonique.Tazel.Dsl.Registries;
using Canonique.Tazel.Output;
using Canonique.Tazel.Project;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class CommandsAndRegistriesPass4BranchCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tazel-cr4-cov-{Guid.NewGuid():N}");

    public CommandsAndRegistriesPass4BranchCoverageTests()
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
    public void TazelRegistriesCoversLineBreaksInvalidHeadersAndControlChars()
    {
        // CRLF, lone CR, and comment at EOF with no trailing newline
        var validText = "1. portal-modules\r\n2. corp\r  \"https://example.com\"\r# eof comment";
        var parsed = TazelRegistriesFile.Parse(validText, "tazel_registries.txt");
        Assert.Equal(2, parsed.Count);

        // Invalid headers & priorities & control characters
        var invalidInputs = new[]
        {
            "1.\n  \"https://example.com\"\n",
            "abc. name\n  \"https://example.com\"\n",
            "1 foo bar\n  \"https://example.com\"\n",
            "1. 123\n  \"https://example.com\"\n",
            "0. zero\n  \"https://example.com\"\n",
            "99999999999999999999. huge\n  \"https://example.com\"\n",
            "1. \"bad\u0001name\"\n  \"https://example.com\"\n",
            "1. \"bad\u007fname\"\n  \"https://example.com\"\n",
        };
        foreach (var text in invalidInputs)
        {
            Assert.Throws<CustomCommandsException>(() => TazelRegistriesFile.Parse(text, "tazel_registries.txt"));
        }
    }

    [Fact]
    public async Task CommandsCoversRunSelectionSkippedTargetsAndRemoteRequiredErrors()
    {
        var ct = TestContext.Current.CancellationToken;
        var noExeDir = Path.Combine(_root, "no_exe");
        Directory.CreateDirectory(noExeDir);
        File.WriteAllText(Path.Combine(noExeDir, "MODULE.csx"), """
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "demo", Name = "noexe", Version = "1.0.0" });
            """);
        File.WriteAllText(Path.Combine(noExeDir, "a.c"), "int a(void) { return 0; }\n");
        File.WriteAllText(Path.Combine(noExeDir, "BUILD.csx"), """
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.StaticLibrary("lib", new() { Sources = ["a.c"] });
            """);

        // tazel run with 0 executables
        using (var sw = new StringWriter())
        using (var rep = new Reporter(MessageFormat.RichStdio, sw, When.Never, quiet: false, When.Never))
        {
            var ex = await Assert.ThrowsAsync<ProjectException>(() => new Commands(rep, noExeDir).RunAsync(CommandLine.Parse(["run"]), ct));
            Assert.Contains("no executable", ex.Message, StringComparison.Ordinal);
        }

        // tazel run with 2 executables (and skipped incompatible targets)
        var twoExeDir = Path.Combine(_root, "two_exe");
        Directory.CreateDirectory(twoExeDir);
        File.WriteAllText(Path.Combine(twoExeDir, "MODULE.csx"), """
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "demo", Name = "twoexe", Version = "1.0.0" });
            """);
        File.WriteAllText(Path.Combine(twoExeDir, "a.c"), "int main(void) { return 0; }\n");
        File.WriteAllText(Path.Combine(twoExeDir, "BUILD.csx"), """
            using Canonique.Tazel.Dsl.Build.Prelude;
            using Canonique.Tazel.Dsl.Common;
            CC.Executable("e1", new() { Sources = ["a.c"] });
            CC.Executable("e2", new() { Sources = ["a.c"] });
            CC.StaticLibrary("skip1", new() { Sources = ["a.c"], TargetConstraints = [Os.DragonFlyBSD] });
            CC.StaticLibrary("skip2", new() { Sources = ["a.c"], TargetConstraints = [Os.DragonFlyBSD] });
            """);

        using (var sw = new StringWriter())
        using (var rep = new Reporter(MessageFormat.RichStdio, sw, When.Never, quiet: false, When.Never))
        {
            var ex = await Assert.ThrowsAsync<ProjectException>(() => new Commands(rep, twoExeDir).RunAsync(CommandLine.Parse(["run"]), ct));
            Assert.Contains("runs one program", ex.Message, StringComparison.Ordinal);
        }

        // --remote-required without remote executor
        using (var sw = new StringWriter())
        using (var rep = new Reporter(MessageFormat.RichStdio, sw, When.Never, quiet: false, When.Never))
        {
            var ex = await Assert.ThrowsAsync<RemoteRequiredException>(() => new Commands(rep, twoExeDir).RunAsync(CommandLine.Parse(["build", "--remote-required", "//:e1"]), ct));
            Assert.Contains("--remote-required needs a remote executor", ex.Message, StringComparison.Ordinal);
        }

        // --remote-cache with invalid scheme triggers RemoteOf DslException -> CommandLineException
        using (var sw = new StringWriter())
        using (var rep = new Reporter(MessageFormat.RichStdio, sw, When.Never, quiet: false, When.Never))
        {
            await Assert.ThrowsAsync<CommandLineException>(() => new Commands(rep, twoExeDir).RunAsync(CommandLine.Parse(["build", "--remote-cache", "ftp://example.invalid/cache", "//:e1"]), ct));
        }
    }
}

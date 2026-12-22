// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Cache;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Output;
using Canonique.Tazel.Project;
using Spectre.Console;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>Pass 12 branch coverage for <see cref="Commands"/> (matrix builds, remote flags, locked builds, custom, run, select).</summary>
public sealed class CommandsPass12BranchCoverageTests : IDisposable
{
    private const string BaseModule = """
        using Canonique.Tazel.Dsl.Module.Prelude;
        module = Module.Define(new() { Group = "demo", Name = "app", Version = "1.0.0" });
        """;

    private static readonly OutputOptions PlainOutput = new(When.Never, When.Never, false, MessageFormat.RichStdio);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "tazel-pass12-" + Guid.NewGuid().ToString("N"));

    public CommandsPass12BranchCoverageTests() => Directory.CreateDirectory(_root);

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

    private static (Commands Commands, StringWriter Writer) MakeCommands(string directory)
    {
        var writer = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Out = new AnsiConsoleOutput(writer),
        });
        console.Profile.Width = 240;
        var reporter = new Reporter(console, quiet: false, When.Never);
        return (new Commands(reporter, directory), writer);
    }

    private string CreateModule(string name, string moduleContent, string buildContent)
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, ModuleFiles.ModuleFile), moduleContent);
        File.WriteAllText(Path.Combine(dir, ModuleFiles.BuildFile), buildContent);
        return dir;
    }

    [Fact]
    public async Task CustomCommandCoversMaxArgumentsSuggestionAndNonZeroStep()
    {
        var cancel = TestContext.Current.CancellationToken;
        var dir = Path.Combine(_root, "custom-mod");
        Directory.CreateDirectory(dir);
        var customLine = OperatingSystem.IsWindows()
            ? "hello: (\"cmd\" \"/c\" \"exit 7\");\n"
            : "hello: (\"sh\" \"-c\" \"exit 7\");\n";
        await File.WriteAllTextAsync(Path.Combine(dir, "tazel_custom.txt"), customLine, cancel);

        var (commands, writer) = MakeCommands(dir);
        using (writer)
        {
            // 1. Too many words (> MaxArguments) -> CommandLineException
            var tooMany = Enumerable.Repeat("a", Dsl.Custom.CustomCommandFiles.MaxArguments + 1).ToList();
            await Assert.ThrowsAsync<CommandLineException>(() =>
                commands.RunAsync(new CustomCommandLine(PlainOutput, tooMany), cancel));

            // 2. Unknown command with close suggestion ("helo" -> "hello")
            var nearErr = await Assert.ThrowsAsync<Dsl.Custom.CustomCommandsException>(() =>
                commands.RunAsync(new CustomCommandLine(PlainOutput, ["helo"]), cancel));
            Assert.Contains("did you mean 'hello'", nearErr.Message, StringComparison.Ordinal);

            // 3. Unknown command with no close suggestion
            var farErr = await Assert.ThrowsAsync<Dsl.Custom.CustomCommandsException>(() =>
                commands.RunAsync(new CustomCommandLine(PlainOutput, ["zzzzzzzzz"]), cancel));
            Assert.DoesNotContain("did you mean", farErr.Message, StringComparison.Ordinal);

            // 4. Shell step returning non-zero exit code (7)
            var exitCode = await commands.RunAsync(new CustomCommandLine(PlainOutput, ["hello"]), cancel);
            Assert.Equal(7, exitCode);
        }
    }

    [Fact]
    public async Task LockedAndNoModuleAndSkippedTargetsAndRemoteRequiredCoverCommandsBranches()
    {
        var cancel = TestContext.Current.CancellationToken;

        // 1. LockState outside any module (no MODULE.csx) -> throws ProjectException
        var emptyDir = Path.Combine(_root, "no-module");
        Directory.CreateDirectory(emptyDir);
        var (noModCommands, noModWriter) = MakeCommands(emptyDir);
        using (noModWriter)
        {
            await Assert.ThrowsAsync<ProjectException>(() =>
                noModCommands.RunAsync(new BuildCommand(PlainOutput, ["//..."], new BuildFlags()), cancel));
        }

        // 2. --locked and --frozen when a Portal dependency has no LOCK.sqlite3 -> returns 1
        var lockedDir = CreateModule(
            "locked-mod",
            BaseModule + "\ndependencies = Dependencies.Define(Module.From(new() { Group = \"demo\", Name = \"lib\", Version = \"1.0.0\" }));\n",
            "");
        var (lockedCommands, lockedWriter) = MakeCommands(lockedDir);
        using (lockedWriter)
        {
            Assert.Equal(1, await lockedCommands.RunAsync(
                new BuildCommand(PlainOutput, ["//..."], new BuildFlags { Locked = true }), cancel));
            Assert.Equal(1, await lockedCommands.RunAsync(
                new BuildCommand(PlainOutput, ["//..."], new BuildFlags { Frozen = true }), cancel));
        }

        // 3. Skipped incompatible targets (1 skipped, then 2 skipped) + --remote-required without executor
        var skipDir = CreateModule(
            "skip-mod",
            BaseModule,
            """
            using Canonique.Tazel.Dsl.Build.Prelude;
            using Canonique.Tazel.Dsl.Common;
            CC.Executable("ok", new() { Sources = ["main.c"] });
            CC.Executable("bsd1", new() { Sources = ["main.c"], TargetConstraints = [Os.FreeBSD] });
            """);
        await File.WriteAllTextAsync(Path.Combine(skipDir, "main.c"), "int main(void) { return 0; }\n", cancel);

        var (skipCommands, skipWriter) = MakeCommands(skipDir);
        using (skipWriter)
        {
            // --remote-required without any executor -> RemoteRequiredException
            var noExecErr = await Assert.ThrowsAsync<RemoteRequiredException>(() =>
                skipCommands.RunAsync(new BuildCommand(PlainOutput, ["//..."], new BuildFlags { RemoteRequired = true }), cancel));
            Assert.Contains("--remote-required needs a remote executor", noExecErr.Message, StringComparison.Ordinal);

            // --remote-required WITH a remote executor on a host-compiler action -> RemoteRequiredException (1 action)
            var local1Err = await Assert.ThrowsAsync<RemoteRequiredException>(() =>
                skipCommands.RunAsync(
                    new BuildCommand(
                        PlainOutput,
                        ["//:ok"],
                        new BuildFlags
                        {
                            RemoteExecutor = new Uri("grpc://127.0.0.1:9"),
                            RemoteRequired = true,
                        }),
                    cancel));
            Assert.Contains("would run on this machine under --remote-required", local1Err.Message, StringComparison.Ordinal);

            // Invalid --remote-cache URI (DslException -> CommandLineException in RemoteOf)
            await Assert.ThrowsAsync<CommandLineException>(() =>
                skipCommands.RunAsync(
                    new BuildCommand(
                        PlainOutput,
                        ["//:ok"],
                        new BuildFlags { RemoteCache = new Uri("ftp://example.invalid/cache") }),
                    cancel));

            // --noremote skips MODULE.csx remote
            var okCode = await skipCommands.RunAsync(
                new BuildCommand(PlainOutput, ["//..."], new BuildFlags { NoRemote = true }), cancel);
            Assert.Equal(0, okCode);
            Assert.Contains("left out 1 target that do not build", skipWriter.ToString(), StringComparison.Ordinal);
        }

        // Add a second incompatible target + second buildable target -> plural skipped & plural RemoteRequired
        await File.WriteAllTextAsync(
            Path.Combine(skipDir, ModuleFiles.BuildFile),
            """
            using Canonique.Tazel.Dsl.Build.Prelude;
            using Canonique.Tazel.Dsl.Common;
            CC.Executable("ok", new() { Sources = ["main.c"] });
            CC.Executable("ok2", new() { Sources = ["main2.c"] });
            CC.Executable("bsd1", new() { Sources = ["main.c"], TargetConstraints = [Os.FreeBSD] });
            CC.Executable("bsd2", new() { Sources = ["main.c"], TargetConstraints = [Os.FreeBSD] });
            """,
            cancel);
        await File.WriteAllTextAsync(Path.Combine(skipDir, "main2.c"), "int main(void) { return 0; }\n", cancel);

        var (skip2Commands, skip2Writer) = MakeCommands(skipDir);
        using (skip2Writer)
        {
            var local2Err = await Assert.ThrowsAsync<RemoteRequiredException>(() =>
                skip2Commands.RunAsync(
                    new BuildCommand(
                        PlainOutput,
                        ["//..."],
                        new BuildFlags
                        {
                            RemoteExecutor = new Uri("grpc://127.0.0.1:9"),
                            RemoteRequired = true,
                            NoCache = true,
                        }),
                    cancel));
            Assert.Contains("actions would run on this machine", local2Err.Message, StringComparison.Ordinal);
            Assert.Contains("left out 2 targets", skip2Writer.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task MatrixBuildFailureRunFailureAndDecryptionWithoutEncryptionWarnCoverRemainingCommandsBranches()
    {
        var cancel = TestContext.Current.CancellationToken;
        var (_, decKey) = CacheEncryptionKey.Generate();

        // 1. Failing C target + cache.Local = false + DecryptionKey without EncryptionKey + Write = true
        var failDir = CreateModule(
            "fail-matrix-mod",
            BaseModule + $$"""

                cache = Cache.Define(new()
                {
                    Local = false,
                    Remote = Remote.From("https://127.0.0.1:9/", new()
                    {
                        Write = true,
                        DecryptionKey = "{{decKey}}",
                    }),
                });
                """,
            """
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.Executable("bad1", new() { Sources = ["bad1.c"] });
            CC.Executable("bad2", new() { Sources = ["bad2.c"] });
            """);
        await File.WriteAllTextAsync(Path.Combine(failDir, "bad1.c"), "int main(void) { syntax error here }\n", cancel);
        await File.WriteAllTextAsync(Path.Combine(failDir, "bad2.c"), "int main(void) { syntax error here }\n", cancel);

        var (failCommands, failWriter) = MakeCommands(failDir);
        using (failWriter)
        {
            // Matrix build with 1 failing target across debug+release (2 actions fail) + --noremote + --keep-going
            var matFail1 = await failCommands.RunAsync(
                new BuildCommand(
                    PlainOutput,
                    ["//:bad1"],
                    new BuildFlags
                    {
                        Modes = [BuildMode.Debug, BuildMode.Release],
                        NoRemote = true,
                        KeepGoing = true,
                    }),
                cancel);
            Assert.Equal(1, matFail1);

            // Matrix build with --nocache and --remote-required (no executor) -> RemoteRequiredException
            await Assert.ThrowsAsync<RemoteRequiredException>(() =>
                failCommands.RunAsync(
                    new BuildCommand(
                        PlainOutput,
                        ["//:bad1"],
                        new BuildFlags
                        {
                            Modes = [BuildMode.Debug, BuildMode.Release],
                            NoCache = true,
                            RemoteRequired = true,
                        }),
                    cancel));

            // Single build with 2 failing targets + --keep-going + --noremote (hits FinishBuild failed > 1)
            var singleFail = await failCommands.RunAsync(
                new BuildCommand(PlainOutput, ["//..."], new BuildFlags { NoRemote = true, KeepGoing = true }), cancel);
            Assert.Equal(1, singleFail);

            // RunCommand when build fails -> returns 1 without executing
            var runFail = await failCommands.RunAsync(
                new RunCommand(PlainOutput, "//:bad1", new BuildFlags { NoRemote = true }, ["--flag"]), cancel);
            Assert.Equal(1, runFail);

            // Build with Write=true + DecryptionKey without EncryptionKey (warns in RemoteActionsOf)
            var warnCode = await failCommands.RunAsync(
                new BuildCommand(PlainOutput, ["//:bad1"], new BuildFlags()), cancel);
            Assert.Equal(1, warnCode);
            Assert.Contains("writes to it without an EncryptionKey", failWriter.ToString(), StringComparison.Ordinal);
        }

        // 2. RunCommand with EnvironmentVariables and program arguments -> succeeds (hits RunProgram env loop)
        var runDir = CreateModule(
            "run-env-mod",
            BaseModule,
            """
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.Executable("prog", new()
            {
                Sources = ["main.c"],
                Arguments = ["one"],
                EnvironmentVariables = new() { ["TAZEL_TEST_ENV"] = "ok" },
            });
            """);
        await File.WriteAllTextAsync(Path.Combine(runDir, "main.c"), "int main(int argc, char** argv) { return argc >= 3 ? 0 : 1; }\n", cancel);

        var (runCommands, runWriter) = MakeCommands(runDir);
        using (runWriter)
        {
            var runOk = await runCommands.RunAsync(
                new RunCommand(PlainOutput, "//:prog", new BuildFlags(), ["two"]), cancel);
            Assert.Equal(0, runOk);
        }
    }
}

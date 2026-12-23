// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Output;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class NewInitAndGitTests
{
    [Fact]
    public void CommandLineParsesNewInitAndGitAdd()
    {
        var create = Assert.IsType<NewCommand>(CommandLine.Parse(["new", "demo", "--force"]));
        Assert.Equal("demo", create.Name);
        Assert.True(create.Force);

        var init = Assert.IsType<InitCommand>(CommandLine.Parse(["init"]));
        Assert.False(init.Force);

        Assert.IsType<GitAddCommand>(CommandLine.Parse(["git", "add"]));

        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["new"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["git", "push"]));
    }

    [Fact]
    public void NewAndInitRefuseNonInteractiveInput()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tazel-new-tty-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var writer = new StringWriter();
            using var reporter = new Reporter(MessageFormat.RichStdio, writer, When.Never, quiet: false, When.Never);
            var commands = new NewInitCommands(reporter, dir, interactiveOverride: false);
            Assert.Equal(1, commands.Init(false));
            Assert.Contains("interactive terminal", writer.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void NewCreatesModuleGitIgnoreAndGitRepoAndRepromptsInvalidLicense()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tazel-new-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var answers = new Queue<string>([
                "com.example",
                "greeter",
                "0.1.0",
                "Sample module",
                "Alice, Bob",
                "NOT-A-VALID-SPDX",
                "MIT",
                "README.md",
            ]);
            using var writer = new StringWriter();
            using var reporter = new Reporter(MessageFormat.RichStdio, writer, When.Never, quiet: false, When.Never);
            var commands = new NewInitCommands(reporter, dir, (_, _) => answers.Dequeue(), interactiveOverride: true);

            Assert.Equal(0, commands.New("greeter", false));
            var projectDir = Path.Combine(dir, "greeter");
            var manifest = File.ReadAllText(Path.Combine(projectDir, "MODULE.csx"));
            Assert.Contains("Group = \"com.example\"", manifest, StringComparison.Ordinal);
            Assert.Contains("Name = \"greeter\"", manifest, StringComparison.Ordinal);
            Assert.Contains("License = \"MIT\"", manifest, StringComparison.Ordinal);
            Assert.Contains("Authors = [\"Alice\", \"Bob\"]", manifest, StringComparison.Ordinal);
            Assert.Equal("/.tazel\n", File.ReadAllText(Path.Combine(projectDir, ".gitignore")));
            Assert.True(Directory.Exists(Path.Combine(projectDir, ".git")));
            Assert.False(File.Exists(Path.Combine(projectDir, "BUILD.csx")));
            Assert.False(Directory.Exists(Path.Combine(projectDir, "src")));

            // Without --force, existing non-empty directory is refused.
            Assert.Equal(1, commands.New("greeter", false));
        }
        finally
        {
            DeleteDirectory(dir);
        }
    }

    [Fact]
    public void InitForcedAddsToTheIgnoreFileAndSaysWhenGitRefuses()
    {
        var dir = Directory.CreateTempSubdirectory("tazel-init-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, ".gitignore"), "obj");
            // A .git that is a file and no gitfile: git init refuses it.
            File.WriteAllText(Path.Combine(dir, ".git"), "nonsense");
            using var writer = new StringWriter();
            using var reporter = new Reporter(MessageFormat.ScriptFriendlyStdio, writer, When.Never, quiet: false, When.Never);
            var commands = new NewInitCommands(reporter, dir, (_, fallback) => fallback ?? "", interactiveOverride: true);

            var status = commands.Init(force: true);

            Assert.Equal(1, status);
            Assert.Contains("git init failed (exit ", writer.ToString(), StringComparison.Ordinal);
            Assert.Equal("obj\n/.tazel\n", File.ReadAllText(Path.Combine(dir, ".gitignore")));
            Assert.True(File.Exists(Path.Combine(dir, "MODULE.csx")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task GitAddStagesModuleFilesAndRespectsGitIgnore()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tazel-git-add-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            RunGit(dir, "init");
            await File.WriteAllTextAsync(Path.Combine(dir, ".gitignore"), "/.tazel\nignored.txt\n", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(dir, "ignored.txt"), "skip me\n", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(dir, "MODULE.csx"),
                "using Canonique.Tazel.Dsl.Module.Prelude;\nmodule = Module.Define(new() { Group = \"com.example\", Name = \"gitdemo\", Version = \"0.1.0\", License = \"MIT\" });\n",
                TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(dir, "BUILD.csx"),
                "using Canonique.Tazel.Dsl.Build.Prelude;\nCC.Executable(\"app\", new() { Sources = [\"main.c\"] });\n",
                TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(dir, "main.c"), "int main(void) { return 0; }\n", TestContext.Current.CancellationToken);

            using var writer = new StringWriter();
            var status = await Program.RunAsync(["--color", "never", "git", "add"], dir, writer, TestContext.Current.CancellationToken);
            Assert.Equal(0, status);

            var staged = RunGit(dir, "diff", "--cached", "--name-only");
            Assert.Contains("MODULE.csx", staged, StringComparison.Ordinal);
            Assert.Contains("BUILD.csx", staged, StringComparison.Ordinal);
            Assert.Contains("main.c", staged, StringComparison.Ordinal);
            Assert.Contains(".gitignore", staged, StringComparison.Ordinal);
            Assert.DoesNotContain("ignored.txt", staged, StringComparison.Ordinal);
        }
        finally
        {
            DeleteDirectory(dir);
        }
    }

    [Fact]
    public void InitForcePreservesGitIgnoreAndRepromptsInvalidFields()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tazel-init-force-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "MODULE.csx"), "// existing\n");
            File.WriteAllText(Path.Combine(dir, ".gitignore"), "*.tmp\n");

            using var writer = new StringWriter();
            var reporter = new Reporter(MessageFormat.RichStdio, writer, When.Never, quiet: false, When.Never);

            var answers = new Queue<string>([
                ".bad-group",
                "com.example",
                "bad name!",
                "demo",
                "not-semver",
                "1.0.0",
                "",
                "",
                "",
                "MIT",
                "",
            ]);
            var commands = new NewInitCommands(reporter, dir, (_, _) => answers.Dequeue(), interactiveOverride: true);

            Assert.Equal(1, commands.Init(false));
            Assert.Equal(0, commands.Init(true));
            var ignore = File.ReadAllText(Path.Combine(dir, ".gitignore"));
            Assert.Contains("*.tmp", ignore, StringComparison.Ordinal);
            Assert.Contains("/.tazel", ignore, StringComparison.Ordinal);
            Assert.True(Directory.Exists(Path.Combine(dir, ".git")));

            Assert.Throws<CommandLineException>(() => commands.New("../escape", false));
        }
        finally
        {
            DeleteDirectory(dir);
        }
    }

    private static void DeleteDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(path, recursive: true);
    }

    private static string RunGit(string directory, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        return stdout;
    }
}

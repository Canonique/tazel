// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Archive;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Module.Prelude;
using Canonique.Tazel.Output;
using Canonique.Tazel.Packaging;
using Canonique.Tazel.Project;
using Canonique.Tazel.Runtime;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class ProjectGitAndRuntimePass6BranchCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tazel-pgr6-cov-{Guid.NewGuid():N}");
    private static readonly Version TestVersion = new(0, 7, 0);

    public ProjectGitAndRuntimePass6BranchCoverageTests()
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
            // Ignore read-only .git object files or transient cleanup locks on Windows.
        }
    }

    [Fact]
    public async Task LocalModulesCoversValidationSha256SumsAndStaleDestUnpack()
    {
        var modDir = Path.Combine(_root, "lm");
        var depsDir = Path.Combine(modDir, "deps");
        Directory.CreateDirectory(depsDir);

        // Invalid Include paths: empty, rooted, wildcard, wrong extension, missing file
        Assert.Throws<ProjectException>(() => LocalModules.Unpack(modDir, modDir, new LocalModuleSettings { Name = "a", Include = "" }, "p"));
        Assert.Throws<ProjectException>(() => LocalModules.Unpack(modDir, modDir, new LocalModuleSettings { Name = "a", Include = Path.Combine(modDir, "a.tazel.tar.xz") }, "p"));
        Assert.Throws<ProjectException>(() => LocalModules.Unpack(modDir, modDir, new LocalModuleSettings { Name = "a", Include = "deps/*.tazel.tar.xz" }, "p"));
        Assert.Throws<ProjectException>(() => LocalModules.Unpack(modDir, modDir, new LocalModuleSettings { Name = "a", Include = "deps/a.zip" }, "p"));
        Assert.Throws<ProjectException>(() => LocalModules.Unpack(modDir, modDir, new LocalModuleSettings { Name = "a", Include = "deps/missing.tazel.tar.xz" }, "p"));

        // Package a real archive
        using var depMod = new TemporaryModule()
            .Write("MODULE.csx", """
                using Canonique.Tazel.Dsl.Module.Prelude;
                module = Module.Define(new() { Group = "demo", Name = "dep", Version = "1.0.0" });
                """)
            .Write("BUILD.csx", "using Canonique.Tazel.Dsl.Build.Prelude;\nCC.StaticLibrary(\"d\", new() { Visibility = Visibility.Public });");
        var (status, output) = await depMod.TazelAsync(".", "package");
        Assert.True(status == 0, output);
        var packed = Path.Combine(depMod.Root, ".tazel", "package", "demo.dep-1.0.0.tazel.tar.xz");
        var archivePath = Path.Combine(depsDir, "dep.tazel.tar.xz");
        File.Copy(packed, archivePath);
        var sha = Archive.Sha256Sums.Sha256(archivePath);

        // Neither Sha256 nor Sha256Sums, or both
        Assert.Throws<ProjectException>(() => LocalModules.Unpack(modDir, modDir, new LocalModuleSettings { Name = "dep", Include = "deps/dep.tazel.tar.xz" }, "p"));
        Assert.Throws<ProjectException>(() => LocalModules.Unpack(modDir, modDir, new LocalModuleSettings { Name = "dep", Include = "deps/dep.tazel.tar.xz", Sha256 = sha, Sha256Sums = "deps/sums" }, "p"));

        // Malformed Sha256: wrong length, bad first char, bad later char
        Assert.Throws<ProjectException>(() => LocalModules.Unpack(modDir, modDir, new LocalModuleSettings { Name = "dep", Include = "deps/dep.tazel.tar.xz", Sha256 = "abcd" }, "p"));
        Assert.Throws<ProjectException>(() => LocalModules.Unpack(modDir, modDir, new LocalModuleSettings { Name = "dep", Include = "deps/dep.tazel.tar.xz", Sha256 = "z" + new string('a', 63) }, "p"));
        Assert.Throws<ProjectException>(() => LocalModules.Unpack(modDir, modDir, new LocalModuleSettings { Name = "dep", Include = "deps/dep.tazel.tar.xz", Sha256 = new string('a', 63) + "z" }, "p"));

        // Sha256Sums: missing file, file without archive name, valid file + stale destination dir without marker
        Assert.Throws<ProjectException>(() => LocalModules.Unpack(modDir, modDir, new LocalModuleSettings { Name = "dep", Include = "deps/dep.tazel.tar.xz", Sha256Sums = "deps/missing.sums" }, "p"));
        var badSums = Path.Combine(depsDir, "bad.sums");
        File.WriteAllText(badSums, $"{sha}  other.tazel.tar.xz\n");
        Assert.Throws<ProjectException>(() => LocalModules.Unpack(modDir, modDir, new LocalModuleSettings { Name = "dep", Include = "deps/dep.tazel.tar.xz", Sha256Sums = "deps/bad.sums" }, "p"));

        var goodSums = Path.Combine(depsDir, "good.sums");
        File.WriteAllText(goodSums, $"{sha}  dep.tazel.tar.xz\n");
        var staleDest = Path.Combine(modDir, ModuleFiles.StateDirectory, "external", $"dep-{sha[..16]}");
        Directory.CreateDirectory(staleDest);
        File.WriteAllText(Path.Combine(staleDest, "junk.txt"), "stale");

        var unpacked = LocalModules.Unpack(modDir, modDir, new LocalModuleSettings { Name = "dep", Include = "deps/dep.tazel.tar.xz", Sha256Sums = "deps/good.sums" }, "p");
        Assert.True(Directory.Exists(unpacked));
        // Second call hits marker cache
        Assert.Equal(unpacked, LocalModules.Unpack(modDir, modDir, new LocalModuleSettings { Name = "dep", Include = "deps/dep.tazel.tar.xz", Sha256Sums = "deps/good.sums" }, "p"));
    }

    [Fact]
    public async Task GitCommandsCoversZigTargetsSubpackagesAndGitAddBranches()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Path.Combine(_root, "gitmod");
        var sub = Path.Combine(dir, "sub");
        Directory.CreateDirectory(sub);
        File.WriteAllText(Path.Combine(dir, "MODULE.csx"), """
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "demo", Name = "gitm", Version = "1.0.0" });
            """);
        File.WriteAllText(Path.Combine(dir, "a.c"), "int main(void) { return 0; }\n");
        File.WriteAllText(Path.Combine(dir, "a.h"), "int a(void);\n");
        File.WriteAllText(Path.Combine(dir, "data.txt"), "hello\n");
        File.WriteAllText(Path.Combine(dir, "BUILD.csx"), """
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.Executable("app", new() { Sources = ["a.c"], Headers = ["a.h"], RuntimeData = ["data.txt"] });
            """);
        File.WriteAllText(Path.Combine(sub, "m.zig"), "pub fn main() void {}\n");
        File.WriteAllText(Path.Combine(sub, "c.c"), "int c(void) { return 0; }\n");
        File.WriteAllText(Path.Combine(sub, "BUILD.csx"), """
            using Canonique.Tazel.Dsl.Build.Prelude;
            Zig.Module("zm", new() { RootSourceFile = "m.zig", Sources = ["m.zig"] });
            Zig.Executable("zapp", new() { RootSourceFile = "m.zig", CSources = ["c.c"] });
            """);

        var ws = await Workspace.LoadAsync(dir, new BuildContext(BuildMode.Debug, Host.Platform), TestVersion);
        await File.WriteAllTextAsync(Path.Combine(dir, "tazel_settings.txt"), "", TestContext.Current.CancellationToken);
        var collected = GitCommands.CollectModuleFiles(ws, dir);
        Assert.Contains("tazel_settings.txt", collected);
        Assert.Contains("sub/m.zig", collected);
        Assert.Contains("sub/c.c", collected);
        Assert.Contains("data.txt", collected);
        Assert.Contains("sub/BUILD.csx", collected);

        // Non-git directory => git add fails (exit != 0 without .gitignore message)
        using (var sw = new StringWriter())
        using (var rep = new Reporter(MessageFormat.RichStdio, sw, When.Never, quiet: false, When.Never))
        {
            var status = await new GitCommands(rep, dir).AddAsync(TestVersion);
            Assert.Equal(1, status);
        }

        // Real git repo => git add succeeds cleanly on any locale
        var psi = new ProcessStartInfo("git", "init") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        using var initProc = Process.Start(psi);
        if (initProc is not null)
        {
            await initProc.WaitForExitAsync(ct);
            if (initProc.ExitCode == 0)
            {
                using var sw = new StringWriter();
                using var rep = new Reporter(MessageFormat.RichStdio, sw, When.Never, quiet: false, When.Never);
                var status = await new GitCommands(rep, dir).AddAsync(TestVersion);
                Assert.Equal(0, status);
            }
        }
    }

    [Fact]
    public async Task PluginsAndDotnetSettingsCoverValidationAndGetBranches()
    {
        // PluginPackages.CheckApi errors
        Assert.Throws<ProjectException>(() => PluginPackages.CheckApi(new TazelPluginManifest("g", "n", "1.0.0", "a.dll", "not-a-version"), "p"));
        Assert.Throws<ProjectException>(() => PluginPackages.CheckApi(new TazelPluginManifest("g", "n", "1.0.0", "a.dll", "99.0.0"), "p"));

        // PluginPackages.Prepare invalid paths
        foreach (var badPath in new[] { "", Path.Combine(_root, "p.tazel.tar.xz"), "bad.zip", "../escape.tazel.tar.xz", "missing.tazel.tar.xz" })
        {
            var pDir = Path.Combine(_root, $"plg_{Guid.NewGuid():N}");
            Directory.CreateDirectory(pDir);
            File.WriteAllText(Path.Combine(pDir, "MODULE.csx"), $$"""
                using Canonique.Tazel.Dsl.Module.Prelude;
                module = Module.Define(new() { Group = "demo", Name = "p", Version = "1.0.0" });
                plugins = Plugins.Define(LocalPlugin.From(@"{{badPath}}"));
                """);
            var loaded = await Workspace.LoadMainModuleAsync(pDir, TestVersion);
            Assert.Throws<ProjectException>(() => PluginPackages.Prepare(pDir, loaded));
        }

        // DotnetSettings.Get + Validate error branches
        Assert.Single(DotnetSettings.Get("GCSettings.LatencyMode"));
        Assert.Single(DotnetSettings.Get("ThreadPool.MinWorkerThreads"));
        Assert.Single(DotnetSettings.Get("ThreadPool.MinCompletionPortThreads"));
        Assert.Single(DotnetSettings.Get("ThreadPool.MaxWorkerThreads"));
        Assert.Single(DotnetSettings.Get("ThreadPool.MaxCompletionPortThreads"));
        Assert.NotEmpty(DotnetSettings.Get("GCHeapHardLimit"));
        Assert.Contains("did you mean", Assert.Throws<DotnetSettingsException>(() => DotnetSettings.Get("GCSettings.LatencyMod")).Message, StringComparison.Ordinal);
        Assert.DoesNotContain("did you mean", Assert.Throws<DotnetSettingsException>(() => DotnetSettings.Get("zzz-nope")).Message, StringComparison.Ordinal);

        // MinCompletionPortThreads > MaxCompletionPortThreads
        Assert.Throws<DotnetSettingsException>(() => DotnetSettings.Effective([], [
            DotnetSettings.Parse("ThreadPool.MinCompletionPortThreads=200", "t"),
            DotnetSettings.Parse("ThreadPool.MaxCompletionPortThreads=100", "t"),
        ]));

        // MaxWorkerThreads < Environment.ProcessorCount (when ProcessorCount > 1)
        if (Environment.ProcessorCount > 1)
        {
            Assert.Throws<DotnetSettingsException>(() => DotnetSettings.Effective([], [
                DotnetSettings.Parse("ThreadPool.MinWorkerThreads=1", "t"),
                DotnetSettings.Parse("ThreadPool.MaxWorkerThreads=1", "t"),
            ]));
        }
    }

    [Fact]
    public void TazelOptionsCoversEofSemicolonListBooleanAmountAndPlatformBranches()
    {
        // Valid options at EOF without trailing semicolon (both dotnet-settings and scalar)
        var parsedList = Dsl.Options.TazelOptionsFile.Parse("dotnet-settings: [\"GCSettings.LatencyMode=Batch\"]", "tazel_options.txt");
        Assert.Single(parsedList.DotnetSettings);
        var parsedScalar = Dsl.Options.TazelOptionsFile.Parse("sandboxing-with-microvm: true", "tazel_options.txt");
        Assert.True(parsedScalar.SandboxingWithMicroVM);

        // Error branches: unclosed list at EOF, bad token in list, string boolean, leading-zero / >9-digit amount, string platform, missing value, missing '[' at EOF
        var invalidOptions = new[]
        {
            "dotnet-settings: [\"GCSettings.LatencyMode=Batch\"",
            "dotnet-settings: [\"GCSettings.LatencyMode=Batch\" bad]",
            "dotnet-settings:",
            "sandboxing-with-microvm: \"true\";",
            "sandboxing-with-microvm: \"false\";",
            "sandboxing-with-microvm: ;",
            "sandboxing-with-microvm:",
            "microvm-memory: 0128;",
            "microvm-memory: 1234567890;",
            "platform: \"linux-amd64\";",
        };
        foreach (var text in invalidOptions)
        {
            Assert.Throws<Dsl.Options.TazelOptionsException>(() => Dsl.Options.TazelOptionsFile.Parse(text, "tazel_options.txt"));
        }
    }
}

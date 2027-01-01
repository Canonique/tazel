// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Lock;
using Canonique.Tazel.Output;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class ModulesCommandsTests
{
    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"tazel-modules-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2025:Do not pass 'IDisposable' instances into unawaited tasks", Justification = "RunAsync completes synchronously via GetAwaiter().GetResult() before writer is disposed.")]
    private static (int Code, string Output) Run(string dir, params string[] args)
    {
        using var writer = new StringWriter();
        var fullArgs = new string[args.Length + 2];
        fullArgs[0] = "--color";
        fullArgs[1] = "never";
        Array.Copy(args, 0, fullArgs, 2, args.Length);
        var code = Program.RunAsync(fullArgs, dir, writer, CancellationToken.None).GetAwaiter().GetResult();
        return (code, writer.ToString());
    }

    [Fact]
    public void ParsesModulesUpdateAndLockFlags()
    {
        var build = (BuildCommand)CommandLine.Parse(["build", "//:app", "--frozen"]);
        Assert.True(build.Flags.Frozen);
        Assert.True(build.Flags.Locked);
        Assert.True(build.Flags.Offline);

        var graph = (ModulesCommand)CommandLine.Parse(["mod", "graph", "-d", "-i", "com.acme:core", "--depth", "2"]);
        Assert.Equal(ModulesAction.Graph, graph.Action);
        Assert.True(graph.Duplicates);
        Assert.Equal("com.acme:core", graph.Invert);
        Assert.Equal(2, graph.Depth);

        var diff = (ModulesCommand)CommandLine.Parse(["mod", "diff", "a.sqlite3", "b.sqlite3", "--format", "markdown"]);
        Assert.Equal(ModulesAction.Diff, diff.Action);
        Assert.Equal(ModulesFormat.Markdown, diff.Format);

        var update = (UpdateCommand)CommandLine.Parse(["update", "--offline"]);
        Assert.True(update.Offline);
        Assert.False(update.Locked);
    }

    [Fact]
    public void ResolveVerifyExportGraphDepsExplainAndUpdateWorkEndToEnd()
    {
        var dir = CreateTempDir();
        try
        {
            File.WriteAllText(Path.Combine(dir, "MODULE.csx"), """
                using Canonique.Tazel.Dsl.Module.Prelude;
                module = Module.Define(new() { Group = "com.example", Name = "app", Version = "1.0.0", License = "MIT" });
                """);

            var (resolveCode, _) = Run(dir, "mod", "resolve");
            Assert.Equal(0, resolveCode);
            Assert.True(File.Exists(Path.Combine(dir, Lockfile.FileName)));

            var (verifyCode, _) = Run(dir, "mod", "verify");
            Assert.Equal(0, verifyCode);

            var (exportStdCode, exportJson) = Run(dir, "mod", "export", "--path", "-");
            Assert.Equal(0, exportStdCode);
            Assert.Contains("\"rootGroup\": \"com.example\"", exportJson, StringComparison.Ordinal);

            var (exportFileCode, _) = Run(dir, "mod", "export");
            Assert.Equal(0, exportFileCode);
            Assert.True(File.Exists(Path.Combine(dir, "LOCK.dump.json")));

            var (missingDirCode, _) = Run(dir, "mod", "export", "--path", "no-such-dir/out.json");
            Assert.Equal(1, missingDirCode);

            var (graphCode, graphOut) = Run(dir, "mod", "graph", "--depth", "1");
            Assert.Equal(0, graphCode);
            Assert.Contains("com.example:app@1.0.0", graphOut, StringComparison.Ordinal);

            var (depsCode, depsOut) = Run(dir, "mod", "deps", "com.example:app");
            Assert.Equal(0, depsCode);
            Assert.Contains("com.example:app: (none)", depsOut, StringComparison.Ordinal);

            var (updateLockedCode, _) = Run(dir, "update", "--locked");
            Assert.Equal(1, updateLockedCode);

            var (updateCode, _) = Run(dir, "update");
            Assert.Equal(0, updateCode);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void DiffAndExplainDetectVersionAndShaChanges()
    {
        var dir = CreateTempDir();
        try
        {
            var shaA = new string('a', 64);
            var shaB = new string('b', 64);
            var docA = new LockDocument(
                "0.5.0", "com.example", "app", "1.0.0",
                [new LockRequest("com.acme", "core", "1.0.0", null, "portal-registry")],
                [new LockModule("com.acme", "core", "1.0.0", null, "registry", "portal-registry", shaA, shaA, null)],
                [new LockEdge("com.example", "app", "com.acme", "core", "1.0.0")]);
            var docB = docA with
            {
                Modules = [docA.Modules[0] with { ArchiveSha256 = shaB }],
            };

            var pathA = Path.Combine(dir, "a.sqlite3");
            var pathB = Path.Combine(dir, "b.sqlite3");
            var rootLock = Path.Combine(dir, Lockfile.FileName);
            Lockfile.Write(pathA, docA);
            Lockfile.Write(pathB, docB);
            Lockfile.Write(rootLock, docA);

            var (sameCode, _) = Run(dir, "mod", "diff", pathA, rootLock);
            Assert.Equal(0, sameCode);

            var (shaDiffCode, shaDiffOut) = Run(dir, "mod", "diff", pathA, pathB);
            Assert.Equal(1, shaDiffCode);
            Assert.Contains("SHA-256", shaDiffOut, StringComparison.Ordinal);

            var (mdCode, mdOut) = Run(dir, "mod", "diff", pathA, pathB, "--format", "markdown");
            Assert.Equal(1, mdCode);
            Assert.Contains("| changed | `com.acme:core` |", mdOut, StringComparison.Ordinal);

            var (explainCode, explainOut) = Run(dir, "mod", "explain", "com.acme:core");
            Assert.Equal(0, explainCode);
            Assert.Contains("com.example:app -> com.acme:core", explainOut, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void MergeResolvesOneSidedAdditionsAndLeavesOursUntouchedOnConflict()
    {
        var dir = CreateTempDir();
        try
        {
            var sha = new string('c', 64);
            var baseDoc = new LockDocument("0.5.0", "com.example", "app", "1.0.0", [], [], []);
            var oursDoc = new LockDocument(
                "0.5.0", "com.example", "app", "1.0.0",
                [new LockRequest("com.acme", "a", "1.0.0", null, "portal-registry")],
                [new LockModule("com.acme", "a", "1.0.0", null, "registry", "portal-registry", sha, sha, null)],
                [new LockEdge("com.example", "app", "com.acme", "a", "1.0.0")]);
            var theirsDoc = new LockDocument(
                "0.5.0", "com.example", "app", "1.0.0",
                [new LockRequest("com.acme", "b", "2.0.0", null, "portal-registry")],
                [new LockModule("com.acme", "b", "2.0.0", null, "registry", "portal-registry", sha, sha, null)],
                [new LockEdge("com.example", "app", "com.acme", "b", "2.0.0")]);

            var basePath = Path.Combine(dir, "base.sqlite3");
            var oursPath = Path.Combine(dir, "ours.sqlite3");
            var theirsPath = Path.Combine(dir, "theirs.sqlite3");
            Lockfile.Write(basePath, baseDoc);
            Lockfile.Write(oursPath, oursDoc);
            Lockfile.Write(theirsPath, theirsDoc);

            var (mergeCode, _) = Run(dir, "mod", "merge", basePath, oursPath, theirsPath);
            Assert.Equal(0, mergeCode);

            var merged = Lockfile.Read(oursPath);
            Assert.Equal(2, merged.Modules.Count);

            // NuGet ranges: a bare 2.0.0 is >= 2.0.0, which ours' >= 1.0.0 allows, so both sides hold with a at 2.0.0.
            var raisedTheirs = new LockDocument(
                "0.5.0", "com.example", "app", "1.0.0",
                [new LockRequest("com.acme", "a", "2.0.0", null, "portal-registry")],
                [new LockModule("com.acme", "a", "2.0.0", null, "registry", "portal-registry", sha, sha, null)],
                [new LockEdge("com.example", "app", "com.acme", "a", "2.0.0")]);
            Lockfile.Write(oursPath, oursDoc);
            Lockfile.Write(theirsPath, raisedTheirs);
            (mergeCode, _) = Run(dir, "mod", "merge", basePath, oursPath, theirsPath);
            Assert.Equal(0, mergeCode);
            var raised = Lockfile.Read(oursPath);
            Assert.Equal("2.0.0", Assert.Single(raised.Modules).Version);
            Assert.Equal("[2.0.0, )", Assert.Single(raised.Requests).VersionRange);

            // Exact versions that differ cannot both hold: a conflict, and ours stays as it was.
            var exactOurs = oursDoc with { Requests = [new LockRequest("com.acme", "a", "[1.0.0]", null, "portal-registry")] };
            var conflictTheirs = new LockDocument(
                "0.5.0", "com.example", "app", "1.0.0",
                [new LockRequest("com.acme", "a", "[2.0.0]", null, "portal-registry")],
                [new LockModule("com.acme", "a", "2.0.0", null, "registry", "portal-registry", sha, sha, null)],
                [new LockEdge("com.example", "app", "com.acme", "a", "2.0.0")]);
            Lockfile.Write(oursPath, exactOurs);
            Lockfile.Write(theirsPath, conflictTheirs);
            var originalBytes = File.ReadAllBytes(oursPath);

            var (conflictCode, _) = Run(dir, "mod", "merge", basePath, oursPath, theirsPath);
            Assert.Equal(1, conflictCode);
            Assert.Equal(originalBytes, File.ReadAllBytes(oursPath));

            // The same module under two aliases is a conflict as well.
            var aliasTheirs = oursDoc with { Requests = [new LockRequest("com.acme", "a", "1.0.0", "other", "portal-registry")] };
            Lockfile.Write(oursPath, oursDoc);
            Lockfile.Write(theirsPath, aliasTheirs);
            originalBytes = File.ReadAllBytes(oursPath);
            var (aliasCode, aliasOutput) = Run(dir, "mod", "merge", basePath, oursPath, theirsPath);
            Assert.Equal(1, aliasCode);
            Assert.Contains("differently", aliasOutput, StringComparison.Ordinal);
            Assert.Equal(originalBytes, File.ReadAllBytes(oursPath));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void TidyRemovesUnusedDependenciesAndSortsWithRoslyn()
    {
        var dir = CreateTempDir();
        try
        {
            File.WriteAllText(Path.Combine(dir, "MODULE.csx"), """
                // Keep this header comment
                using Canonique.Tazel.Dsl.Module.Prelude;
                module = Module.Define(new() { Group = "com.example", Name = "app", Version = "1.0.0", License = "MIT" });
                dependencies = Dependencies.Define(
                    Module.From(new() { Group = "com.acme", Name = "zeta", Version = "1.0.0" }),
                    Module.From(new() { Group = "com.acme", Name = "unused", Version = "1.0.0" }),
                    Module.From(new() { Group = "com.acme", Name = "alpha", Version = "1.0.0" })
                );
                """);
            File.WriteAllText(Path.Combine(dir, "BUILD.csx"), """
                var refs = new[] { "@zeta//:lib", "@alpha//:lib" };
                """);

            var (code, output) = Run(dir, "mod", "tidy");
            Assert.Equal(0, code);
            Assert.Contains("1 unused dependency removed", output, StringComparison.Ordinal);

            var updated = File.ReadAllText(Path.Combine(dir, "MODULE.csx"));
            Assert.Contains("// Keep this header comment", updated, StringComparison.Ordinal);
            Assert.DoesNotContain("unused", updated, StringComparison.Ordinal);
            Assert.True(updated.IndexOf("alpha", StringComparison.Ordinal) < updated.IndexOf("zeta", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ShellCompletionEscapesRegistryNamesAcrossAllFourShells()
    {
        Assert.Equal("corp-main", ShellCompletion.EscapeRegistryValue(ShellKind.Bash, "corp-main"));
        Assert.Equal("'Title Case'", ShellCompletion.EscapeRegistryValue(ShellKind.Bash, "Title Case"));
        Assert.Equal("'Team'\\''s $HOME'", ShellCompletion.EscapeRegistryValue(ShellKind.Bash, "Team's $HOME"));

        Assert.Equal("'Title Case'", ShellCompletion.EscapeRegistryValue(ShellKind.Zsh, "Title Case"));
        Assert.Equal("'Team'\\''s Reg'", ShellCompletion.EscapeRegistryValue(ShellKind.Zsh, "Team's Reg"));

        Assert.Equal("'Title Case'", ShellCompletion.EscapeRegistryValue(ShellKind.Fish, "Title Case"));
        Assert.Equal("'a\\\\b\\'c'", ShellCompletion.EscapeRegistryValue(ShellKind.Fish, "a\\b'c"));

        Assert.Equal("'Title Case'", ShellCompletion.EscapeRegistryValue(ShellKind.PowerShell, "Title Case"));
        Assert.Equal("'Team''s Reg'", ShellCompletion.EscapeRegistryValue(ShellKind.PowerShell, "Team's Reg"));
        Assert.Equal("'Türkçe Kayıt'", ShellCompletion.EscapeRegistryValue(ShellKind.PowerShell, "Türkçe Kayıt"));

        foreach (var shell in Enum.GetValues<ShellKind>())
        {
            var script = ShellCompletion.Generate(shell);
            Assert.Contains("mod", script, StringComparison.Ordinal);
            Assert.Contains("update", script, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TheLockCommandsSayWhatIsMissingOrNoLongerHolds()
    {
        var dir = CreateTempDir();
        try
        {
            const string Module = """
                using Canonique.Tazel.Dsl.Module.Prelude;
                module = Module.Define(new() { Group = "com.example", Name = "app", Version = "1.0.0" });
                """;
            File.WriteAllText(Path.Combine(dir, "MODULE.csx"), Module);

            var (code, output) = Run(dir, "mod", "verify");
            Assert.Equal(1, code);
            Assert.Contains("LOCK.sqlite3 not found", output, StringComparison.Ordinal);
            Assert.Contains("run 'tazel modules resolve' to generate it", output, StringComparison.Ordinal);

            (code, output) = Run(dir, "mod", "graph", "--locked");
            Assert.Equal(1, code);
            Assert.Contains("run 'tazel modules resolve' first", output, StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(dir, Lockfile.FileName)));

            // Without --locked, a command that inspects the lock resolves it first.
            (code, output) = Run(dir, "mod", "graph");
            Assert.True(code == 0, output);
            Assert.True(File.Exists(Path.Combine(dir, Lockfile.FileName)));

            (code, output) = Run(dir, "mod", "diff", "other.sqlite3");
            Assert.Equal(1, code);
            Assert.Contains($"lockfile not found: '{Path.Combine(dir, "other.sqlite3")}'", output, StringComparison.Ordinal);

            (code, output) = Run(dir, "mod", "diff", Lockfile.FileName, "other.sqlite3");
            Assert.Equal(1, code);
            Assert.Contains($"lockfile not found: '{Path.Combine(dir, "other.sqlite3")}'", output, StringComparison.Ordinal);

            File.WriteAllText(Path.Combine(dir, "MODULE.csx"), Module +
                "\ndependencies = Dependencies.Define(Module.From(new() { Group = \"com.example\", Name = \"absent-from-every-cache\", Version = \"1.0.0\" }));\n");
            (code, output) = Run(dir, "mod", "verify");
            Assert.Equal(1, code);
            Assert.Contains("com.example:absent-from-every-cache", output, StringComparison.Ordinal);

            (code, output) = Run(dir, "mod", "resolve", "--offline");
            Assert.Equal(1, code);
            Assert.Contains("absent-from-every-cache", output, StringComparison.Ordinal);
            // Only the portal could have it, which is asked nothing, online or not.
            Assert.Contains("Tazel Portal Registry, which is not open yet", output, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}

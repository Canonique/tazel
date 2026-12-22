// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Progmasoft.Tazel.Cli;
using Progmasoft.Tazel.Lock;
using Progmasoft.Tazel.Output;
using Xunit;

namespace Progmasoft.Tazel.Tests;

public sealed class CliModulesBranchCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tazel-mod-cov-{Guid.NewGuid():N}");
    private static readonly Version TestVersion = new(0, 7, 0);
    private static readonly OutputOptions PlainOutput = new(When.Never, When.Never, Quiet: false, MessageFormat.ScriptFriendlyStdio);

    public CliModulesBranchCoverageTests()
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

    private static Reporter QuietReporter() =>
        new(MessageFormat.ScriptFriendlyStdio, TextWriter.Null, When.Never, quiet: false, When.Never);

    private static ModulesCommand MakeCmd(ModulesAction action, params string[] args) =>
        new(PlainOutput, action, args, false, false, false, false, false, null, null, null, ModulesFormat.Text);

    private static LockDocument SampleDoc(
        IReadOnlyList<LockRequest>? requests = null,
        IReadOnlyList<LockModule>? modules = null,
        IReadOnlyList<LockEdge>? edges = null) =>
        new("0.7.0", "demo", "app", "1.0.0", requests ?? [], modules ?? [], edges ?? []);

    [Fact]
    public async Task UpdateVerifyCheckLockedExportAndDiffCoverBranches()
    {
        var ct = TestContext.Current.CancellationToken;
        File.WriteAllText(Path.Combine(_root, "MODULE.csx"),
            "using Progmasoft.Tazel.Dsl.Module.Prelude;\nmodule = Module.Define(new() { Group = \"demo\", Name = \"app\", Version = \"1.0.0\" });\n");
        var cmds = new ModulesCommands(QuietReporter(), _root, TestVersion);

        // Update under --locked fails
        Assert.Equal(1, await cmds.UpdateAsync(new UpdateCommand(PlainOutput, true, false, false), ct));
        Assert.Equal(1, await cmds.UpdateAsync(new UpdateCommand(PlainOutput, false, true, false), ct));

        // Missing lockfile: CheckLockedAsync, Verify, Export, Graph(locked), Deps, Explain
        Assert.NotEmpty(await ModulesCommands.CheckLockedAsync(_root, TestVersion));
        Assert.Equal(1, await cmds.RunAsync(MakeCmd(ModulesAction.Verify), ct));
        Assert.Equal(1, await cmds.RunAsync(MakeCmd(ModulesAction.Export), ct));
        Assert.Equal(1, await cmds.RunAsync(MakeCmd(ModulesAction.Graph) with { Locked = true }, ct));
        Assert.Equal(1, await cmds.RunAsync(MakeCmd(ModulesAction.Deps, "demo:app"), ct));
        Assert.Equal(1, await cmds.RunAsync(MakeCmd(ModulesAction.Explain, "g:a"), ct));

        // Update offline with empty deps writes LOCK.sqlite3
        Assert.Equal(0, await cmds.UpdateAsync(new UpdateCommand(PlainOutput, false, false, true), ct));
        Assert.Empty(await ModulesCommands.CheckLockedAsync(_root, TestVersion));
        Assert.Equal(0, await cmds.RunAsync(MakeCmd(ModulesAction.Verify), ct));
        Assert.Equal(0, await cmds.RunAsync(MakeCmd(ModulesAction.Resolve) with { Locked = true }, ct));

        // Export to stdout ("-"), file, and missing parent dir
        Assert.Equal(0, await cmds.RunAsync(MakeCmd(ModulesAction.Export) with { Path = "-" }, ct));
        var dumpPath = Path.Combine(_root, "out.json");
        Assert.Equal(0, await cmds.RunAsync(MakeCmd(ModulesAction.Export) with { Path = dumpPath }, ct));
        Assert.True(File.Exists(dumpPath));
        Assert.Equal(1, await cmds.RunAsync(MakeCmd(ModulesAction.Export) with { Path = Path.Combine(_root, "no-such-dir", "out.json") }, ct));

        // Diff: missing file, identical, added/removed/changed-version/changed-meta, markdown
        var aPath = Path.Combine(_root, "a.sqlite3");
        var bPath = Path.Combine(_root, "b.sqlite3");
        var docA = SampleDoc(
            modules:
            [
                new("g", "rem", "1.0.0", null, "registry", "r", "aaa", "mmm", null),
                new("g", "ver", "1.0.0", null, "registry", "r", "aaa", "mmm", null),
                new("g", "meta", "1.0.0", null, "registry", "r", "aaa", "mmm", null),
            ]);
        var docB = SampleDoc(
            modules:
            [
                new("g", "add", "1.0.0", null, "registry", "r", "aaa", "mmm", null),
                new("g", "ver", "2.0.0", null, "registry", "r", "bbb", "mmm", null),
                new("g", "meta", "1.0.0", null, "registry", "r", "zzz", "mmm", null),
            ]);
        Lockfile.Write(aPath, docA);
        Lockfile.Write(bPath, docB);
        Assert.Equal(1, await cmds.RunAsync(MakeCmd(ModulesAction.Diff, "missing.sqlite3"), ct));
        Assert.Equal(0, await cmds.RunAsync(MakeCmd(ModulesAction.Diff, aPath, aPath), ct));
        Assert.Equal(1, await cmds.RunAsync(MakeCmd(ModulesAction.Diff, aPath, bPath), ct));
        Assert.Equal(1, await cmds.RunAsync(MakeCmd(ModulesAction.Diff, aPath, bPath) with { Format = ModulesFormat.Markdown }, ct));

        // Unknown action falls back to 1
        Assert.Equal(1, await cmds.RunAsync(MakeCmd((ModulesAction)999), ct));
    }

    [Fact]
    public async Task GraphDepsExplainAndMergeTidyCoverBranches()
    {
        var ct = TestContext.Current.CancellationToken;
        File.WriteAllText(Path.Combine(_root, "MODULE.csx"),
            "using Progmasoft.Tazel.Dsl.Module.Prelude;\nmodule = Module.Define(new() { Group = \"demo\", Name = \"app\", Version = \"1.0.0\" });\n");
        var lockPath = Path.Combine(_root, Lockfile.FileName);
        var doc = SampleDoc(
            requests: [new("g", "a", "[1.0.0, 2.0.0)", null, null)],
            modules:
            [
                new("g", "a", "1.0.0", null, "registry", "r", "111", "222", null),
                new("g", "b", "1.0.0", null, "registry", "r", "333", "444", null),
                new("g", "orphan", "1.0.0", null, "registry", "r", "555", "666", null),
            ],
            edges:
            [
                new("demo", "app", "g", "a", "[1.0.0,)"),
                new("demo", "app", "g", "b", "[1.0.0,)"),
                new("g", "a", "g", "b", "[1.0.0,)"),
            ]);
        Lockfile.Write(lockPath, doc);
        var cmds = new ModulesCommands(QuietReporter(), _root, TestVersion);

        // Verify mismatch (MODULE.csx has no deps, lockfile has g:a)
        Assert.Equal(1, await cmds.RunAsync(MakeCmd(ModulesAction.Verify), ct));

        // Graph: normal, duplicates, depth, invert found, invert missing
        Assert.Equal(0, await cmds.RunAsync(MakeCmd(ModulesAction.Graph), ct));
        Assert.Equal(0, await cmds.RunAsync(MakeCmd(ModulesAction.Graph) with { Duplicates = true, Depth = 2 }, ct));
        Assert.Equal(0, await cmds.RunAsync(MakeCmd(ModulesAction.Graph) with { Invert = "b" }, ct));
        Assert.Equal(1, await cmds.RunAsync(MakeCmd(ModulesAction.Graph) with { Invert = "no:such" }, ct));

        // Deps: with edges, without edges, missing
        Assert.Equal(0, await cmds.RunAsync(MakeCmd(ModulesAction.Deps, "g:a", "g:b"), ct));
        Assert.Equal(1, await cmds.RunAsync(MakeCmd(ModulesAction.Deps, "no:such"), ct));

        // Explain: reachable, unreachable orphan, missing
        Assert.Equal(0, await cmds.RunAsync(MakeCmd(ModulesAction.Explain, "g:b"), ct));
        Assert.Equal(1, await cmds.RunAsync(MakeCmd(ModulesAction.Explain, "g:orphan"), ct));
        Assert.Equal(1, await cmds.RunAsync(MakeCmd(ModulesAction.Explain, "no:such"), ct));

        // Merge: missing files, clean merge (identical + subset + ours-only + theirs-only), disjoint conflict, alias conflict
        Assert.Equal(1, await cmds.RunAsync(MakeCmd(ModulesAction.Merge, "x", "y", "z"), ct));
        var baseP = Path.Combine(_root, "base.sqlite3");
        var oursP = Path.Combine(_root, "ours.sqlite3");
        var theirsP = Path.Combine(_root, "theirs.sqlite3");
        var modA1 = new LockModule("g", "a", "1.0.0", null, "registry", "r", "111", "222", null);
        var modB1 = new LockModule("g", "b", "1.0.0", null, "registry", "r", "333", "444", null);
        var modC1 = new LockModule("g", "c", "1.0.0", null, "registry", "r", "555", "666", null);
        Lockfile.Write(baseP, SampleDoc(requests: [new("g", "a", "[1.0.0, 2.0.0)", null, null)], modules: [modA1]));
        Lockfile.Write(oursP, SampleDoc(requests: [new("g", "a", "[1.0.0, 2.0.0)", null, null), new("g", "b", "[1.0.0, 2.0.0)", null, null)], modules: [modA1, modB1]));
        Lockfile.Write(theirsP, SampleDoc(requests: [new("g", "a", "[1.0.0, 1.5.0)", null, null), new("g", "c", "[1.0.0, 2.0.0)", null, null)], modules: [modA1, modC1]));
        Assert.Equal(0, await cmds.RunAsync(MakeCmd(ModulesAction.Merge, baseP, oursP, theirsP), ct));

        // Disjoint version range conflict
        Lockfile.Write(oursP, SampleDoc(requests: [new("g", "a", "[1.0.0, 1.1.0)", null, null)], modules: [modA1]));
        Lockfile.Write(theirsP, SampleDoc(requests: [new("g", "a", "[2.0.0, 3.0.0)", null, null)], modules: [modA1]));
        Assert.Equal(1, await cmds.RunAsync(MakeCmd(ModulesAction.Merge, baseP, oursP, theirsP), ct));

        // Alias conflict
        Lockfile.Write(oursP, SampleDoc(requests: [new("g", "a", "[1.0.0, 2.0.0)", "alias1", null)], modules: [modA1]));
        Lockfile.Write(theirsP, SampleDoc(requests: [new("g", "a", "[1.0.0, 2.0.0)", "alias2", null)], modules: [modA1]));
        Assert.Equal(1, await cmds.RunAsync(MakeCmd(ModulesAction.Merge, baseP, oursP, theirsP), ct));

        // TidyAsync: already tidy (no Dependencies.Define), then with used + unused dependencies
        Assert.Equal(0, await cmds.RunAsync(MakeCmd(ModulesAction.Tidy), ct));
        File.WriteAllText(Path.Combine(_root, "BUILD.csx"), "var used = \"@used_alias//:lib\";\n");
        File.WriteAllText(Path.Combine(_root, "MODULE.csx"), """
            using Progmasoft.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "demo", Name = "app", Version = "1.0.0" });
            dependencies = Dependencies.Define(
                Module.From(new() { Group = "g", Name = "unused", Version = "1.0.0" }),
                Module.From(new() { Group = "g", Name = "kept", Alias = "used_alias", Version = "1.0.0" })
            );
            """);
        Assert.Equal(0, await cmds.RunAsync(MakeCmd(ModulesAction.Tidy), ct));
        var tidied = File.ReadAllText(Path.Combine(_root, "MODULE.csx"));
        Assert.Contains("used_alias", tidied, StringComparison.Ordinal);
        Assert.DoesNotContain("unused", tidied, StringComparison.Ordinal);
    }
}

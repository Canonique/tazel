// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Canonique.Tazel.CadreCeleste;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class CadreCelesteBranchCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tazel-cc-cov-" + Guid.NewGuid().ToString("N"));

    public CadreCelesteBranchCoverageTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void ContentHashCoversAllValueKindsAndNullText()
    {
        var nullText = ContentHash.FromString(null);
        var emptyText = ContentHash.FromString("");
        Assert.Equal(emptyText, nullText);

        var zero = ContentHash.FromValue(null);
        Assert.Equal(new ContentHash(0, 0), zero);
        Assert.Equal(emptyText, ContentHash.FromValue(emptyText));
        Assert.Equal(ContentHash.FromBytes([1, 2, 3]), ContentHash.FromValue(new byte[] { 1, 2, 3 }));
        Assert.Equal(ContentHash.FromString("hello"), ContentHash.FromValue("hello"));
        Assert.NotEqual(zero, ContentHash.FromValue(42));
        Assert.NotEqual(zero, ContentHash.FromValue(new CustomBox("x")));
    }

    [Fact]
    public void GraphSnapshotFormatsReverseDepsWithUnlistedDepAndAllValueStates()
    {
        var a = new NodeKey("k", "a");
        var b = new NodeKey("k", "b");
        var missing = new NodeKey("k", "missing");
        var hash = ContentHash.FromString("v");
        var snap = new GraphSnapshot(
            Revision: 3,
            GreenHits: 1,
            RedEvaluations: 2,
            PrunedEvaluations: 0,
            Nodes:
            [
                new GraphNodeSnapshot(a, false, 1, 3, hash, true, null, [missing]),
                new GraphNodeSnapshot(b, false, 2, 3, hash, false, "boom", []),
                new GraphNodeSnapshot(new NodeKey("k", "c"), false, 2, 3, hash, false, null, []),
            ]);

        var rdeps = snap.Format("rdeps");
        Assert.Contains("k:missing <- [k:a]", rdeps, StringComparison.Ordinal);

        var values = snap.Format("value");
        Assert.Contains("error(boom)", values, StringComparison.Ordinal);
        Assert.Contains("evicted(", values, StringComparison.Ordinal);
        Assert.Contains("hash=", values, StringComparison.Ordinal);
    }

    [Fact]
    public void StoreHandlesTempCleanupOnMoveFailureInvalidGenerationAndErrorNodes()
    {
        var dirTarget = Path.Combine(_root, "as-dir");
        Directory.CreateDirectory(dirTarget);
        var snap = new GraphSnapshot(1, 0, 0, 0,
        [
            new GraphNodeSnapshot(new NodeKey("k", "err"), false, 1, 1, ContentHash.FromString("e"), false, "failed", [], "s1"),
            new GraphNodeSnapshot(new NodeKey("k", "ok"), true, 1, 1, ContentHash.FromString("o"), false, null, [], null),
        ]);

        Assert.ThrowsAny<Exception>(() => CadreCelesteStore.Save(dirTarget, snap));

        var dbPath = Path.Combine(_root, "graph.sqlite3");
        CadreCelesteStore.Save(dbPath, snap);
        var loaded = CadreCelesteStore.Load(dbPath);
        Assert.Contains(loaded.Nodes, n => n.ErrorMessage == "failed" && n.Stamp == "s1");
        Assert.Contains(loaded.Nodes, n => n.ErrorMessage is null && n.Stamp is null);

        // Corrupt generation value -> TrySaveIncrementally reads generation as 0 and falls back to full save.
        using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE meta SET value = 'not-a-number' WHERE key = 'generation';";
            cmd.ExecuteNonQuery();
        }

        CadreCelesteStore.Save(dbPath, snap, loaded);
        Assert.NotEqual(0, CadreCelesteStore.Load(dbPath).Generation);

        // Missing generation row -> ReadGeneration returns 0.
        using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM meta WHERE key = 'generation';";
            cmd.ExecuteNonQuery();
        }

        Assert.Equal(0, CadreCelesteStore.Load(dbPath).Generation);
    }

    [Fact]
    public void AbiFingerprintExercisesAllLexerEdgeBranches()
    {
        // Leading whitespace, string at index 0, raw string prefixes (R, u8R, uR, UR, LR, non-raw fooR).
        Assert.Equal("\"at0\"", AbiFingerprint.NormalizeHeaderTokens("\"at0\""));
        Assert.Equal("int x;", AbiFingerprint.NormalizeHeaderTokens("   /* lead */ int x;\n  "));
        Assert.Equal("R\"(a  b)\"", AbiFingerprint.NormalizeHeaderTokens("R\"(a  b)\""));
        Assert.Equal("u8R\"(a)\" uR\"(b)\" UR\"(c)\" LR\"(d)\" fooR\"(e)\"",
            AbiFingerprint.NormalizeHeaderTokens("u8R\"(a)\" uR\"(b)\" UR\"(c)\" LR\"(d)\" fooR\"(e)\""));

        // Malformed / unterminated raw strings.
        Assert.Equal("R\"no_paren", AbiFingerprint.NormalizeHeaderTokens("R\"no_paren"));
        Assert.Equal("R\"0123456789abcdefg(x)\"", AbiFingerprint.NormalizeHeaderTokens("R\"0123456789abcdefg(x)\""));
        Assert.Equal("R\"(unterminated", AbiFingerprint.NormalizeHeaderTokens("R\"(unterminated"));

        // Digit separators & char literals at boundaries.
        Assert.Equal("'a'", AbiFingerprint.NormalizeHeaderTokens("'a'"));
        Assert.Equal("1'000'000 1.2'3 0x1'a foo'a 123' ' 123'",
            AbiFingerprint.NormalizeHeaderTokens("1'000'000 1.2'3 0x1'a foo'a 123' ' 123'"));

        // Include header names: normal, newline-terminated, EOF-terminated.
        Assert.Equal("#include <a/b.h>\n#include <unterminated\n#include <eof",
            AbiFingerprint.NormalizeHeaderTokens("#include <a/b.h>\n#include <unterminated\n#include <eof"));

        // Division, trailing slash, block comment with interior '*', unterminated block comment, escaped quotes & trailing backslash.
        Assert.Equal("a / b /", AbiFingerprint.NormalizeHeaderTokens("a / b /"));
        Assert.Equal("x y", AbiFingerprint.NormalizeHeaderTokens("x /* * not end */ y"));
        Assert.Equal("x", AbiFingerprint.NormalizeHeaderTokens("x /* unterminated"));
        Assert.Equal("x", AbiFingerprint.NormalizeHeaderTokens("x /* *"));
        Assert.Equal("\"a\\\"b\" \"eof\\", AbiFingerprint.NormalizeHeaderTokens("\"a\\\"b\" \"eof\\"));
    }

    [Fact]
    public async Task GraphEngineCoversMarkInputUnknownIsGreenErrorsNullsAndRestoredErrors()
    {
        var engine = new GraphEngine();
        var inputKey = new NodeKey("in", "a");
        var missingKey = new NodeKey("in", "missing");
        var evalKey = new NodeKey("ev", "x");
        var nullKey = new NodeKey("null", "n");
        var errKey = new NodeKey("err", "e");
        var parentKey = new NodeKey("parent", "p");

        engine.Register("ev", (_, _, _) => ValueTask.FromResult<object?>("ok"));
        engine.Register("null", (_, _, _) => ValueTask.FromResult<object?>(null));
        var shouldThrow = true;
        engine.Register("err", (_, _, _) => shouldThrow
            ? throw new InvalidOperationException("bad")
            : ValueTask.FromResult<object?>("recovered"));
        engine.Register("parent", async (_, ctx, ct) =>
        {
            var n = await ctx.GetAsync<string?>(nullKey, ct);
            Assert.Null(n);
            return await ctx.GetAsync<string>(errKey, ct);
        });

        var ct = TestContext.Current.CancellationToken;

        // MarkInputUnknown on unseen key, non-input node, and input node without resolver.
        engine.MarkInputUnknown(missingKey);
        _ = await engine.GetAsync<string>(evalKey, ct);
        Assert.True(await engine.IsGreenAsync(evalKey, ct));
        engine.MarkInputUnknown(evalKey);
        engine.SetInput(inputKey, "v1");
        engine.MarkInputUnknown(inputKey);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await engine.GetAsync(inputKey, ct));

        // Missing evaluator/input throws.
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await engine.GetAsync(new NodeKey("nope", "z"), ct));

        // Null value via GetAsync<TValue>.
        Assert.Null(await engine.GetAsync<string?>(nullKey, ct));

        // IsGreenAsync when already verified at current revision, when input, when error, when tracking off.
        Assert.True(await engine.IsGreenAsync(evalKey, ct));
        Assert.False(await engine.IsGreenAsync(inputKey, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await engine.GetAsync(parentKey, ct));
        Assert.False(await engine.IsGreenAsync(errKey, ct));

        // Snapshot includes error message; RestoreMetadata restores error node.
        var snap = engine.Snapshot();
        Assert.Contains(snap.Nodes, n => n.Key == errKey && n.ErrorMessage == "bad");
        var restored = new GraphEngine();
        restored.RestoreMetadata(snap);
        Assert.False(await restored.IsGreenAsync(errKey, ct));

        // Re-evaluating errKey from error -> non-error hits (previous.Error is null) == (error is null) false branch.
        shouldThrow = false;
        engine.SetInput(new NodeKey("in", "bump"), "1");
        engine.TrackIncrementalState = false;
        Assert.False(await engine.IsGreenAsync(evalKey, ct));
        Assert.Equal("recovered", await engine.GetAsync<string>(errKey, ct));

        // IsUnchangedForAsync when dependency is null in _nodes (not yet evaluated), with and without input resolver.
        var fresh = new GraphEngine();
        fresh.RegisterInputResolver("lazy", (_, _, _, _) => ValueTask.FromResult<(object?, ContentHash, string?)>(("v", ContentHash.FromString("v"), "s")));
        var actionKey = new NodeKey("act", "a");
        var unrecordedDep = new NodeKey("other", "missing");
        await fresh.RecordAsync(actionKey, [unrecordedDep], ContentHash.FromString("h1"), ct);
        fresh.MarkInputUnknown(unrecordedDep);
        Assert.False(await fresh.IsGreenAsync(unrecordedDep, ct));
        fresh.SetInput(new NodeKey("in", "tick"), "1");
        Assert.False(await fresh.IsGreenAsync(actionKey, ct));

        // Dependency with resolver not yet in _nodes (restored metadata pointing at lazy input).
        var lazyEngine = new GraphEngine();
        lazyEngine.RegisterInputResolver("lazy", (_, _, _, _) => ValueTask.FromResult<(object?, ContentHash, string?)>(("v", ContentHash.FromString("v"), "s")));
        lazyEngine.RestoreMetadata(new GraphSnapshot(2, 0, 0, 0,
        [
            new GraphNodeSnapshot(actionKey, false, 1, 1, ContentHash.FromString("h"), false, null, [new NodeKey("lazy", "f")]),
        ]));
        Assert.False(await lazyEngine.IsGreenAsync(actionKey, ct));
    }

    private sealed class CustomBox(string text)
    {
        public override string ToString() => text;
    }
}

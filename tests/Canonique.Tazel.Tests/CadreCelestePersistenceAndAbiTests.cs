// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Canonique.Tazel.CadreCeleste;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class CadreCelestePersistenceAndAbiTests
{
    [Fact]
    public async Task SqliteStoreRoundTripsGraphMetadataAndSupportsColdRestore()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"tazel-cc-store-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var dbPath = Path.Combine(dir, "cadre-celeste.sqlite3");
            var engine = new GraphEngine();
            var headerKey = new NodeKey("header", "include/math.h");
            var abiKey = new NodeKey("abi", "include/math.h");
            var objKey = new NodeKey("compile", "src/app.cpp");

            engine.SetInput(headerKey, "int add(int a, int b);");
            engine.Register("abi", async (key, ctx, cancel) =>
            {
                var src = await ctx.GetAsync<string>(new NodeKey("header", key.Name), cancel);
                return AbiFingerprint.HashHeaderTokens(src);
            });
            engine.Register("compile", async (_, ctx, cancel) =>
            {
                var abi = await ctx.GetAsync<ContentHash>(abiKey, cancel);
                return $"obj:{abi}";
            });

            var initialObj = await engine.GetAsync<string>(objKey, TestContext.Current.CancellationToken);
            var savedSnapshot = engine.Snapshot();
            CadreCelesteStore.Save(dbPath, savedSnapshot);

            var loadedSnapshot = CadreCelesteStore.Load(dbPath);
            Assert.Equal(savedSnapshot.Revision, loadedSnapshot.Revision);
            Assert.Equal(savedSnapshot.Nodes.Count, loadedSnapshot.Nodes.Count);
            var restoredObjNode = loadedSnapshot.Nodes.Single(n => n.Key == objKey);
            Assert.Equal([abiKey], restoredObjNode.Dependencies);

            // Restore into a fresh cold engine and verify metadata (revision, hashes, edges) is preserved.
            var coldEngine = new GraphEngine();
            coldEngine.RestoreMetadata(loadedSnapshot);
            var coldSnapshot = coldEngine.Snapshot();
            Assert.Equal(savedSnapshot.Revision, coldSnapshot.Revision);
            Assert.Equal(
                savedSnapshot.Nodes.Single(n => n.Key == abiKey).Hash,
                coldSnapshot.Nodes.Single(n => n.Key == abiKey).Hash);
            Assert.StartsWith("obj:", initialObj, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task AbiHeaderTokenHashPrunesDownstreamOnCommentAndWhitespaceEdits()
    {
        var engine = new GraphEngine();
        var headerKey = new NodeKey("header", "include/api.hpp");
        var abiKey = new NodeKey("abi", "include/api.hpp");
        var downstreamKey = new NodeKey("compile", "src/consumer.cpp");
        var downstreamBuilds = 0;

        engine.Register("abi", async (key, ctx, cancel) =>
        {
            var src = await ctx.GetAsync<string>(new NodeKey("header", key.Name), cancel);
            return AbiFingerprint.HashHeaderTokens(src);
        });
        engine.Register("compile", async (_, ctx, cancel) =>
        {
            var abi = await ctx.GetAsync<ContentHash>(abiKey, cancel);
            downstreamBuilds++;
            return $"compiled:{abi}";
        });

        engine.SetInput(headerKey, """
            #pragma once
            // Public API
            struct Vec2 { float x; float y; };
            inline float dot(Vec2 a, Vec2 b) { return a.x * b.x + a.y * b.y; }
            """);
        await engine.GetAsync<string>(downstreamKey, TestContext.Current.CancellationToken);
        Assert.Equal(1, downstreamBuilds);

        // Non-ABI edit: comments and whitespace only -> 0 downstream rebuilds!
        engine.SetInput(headerKey, """
            #pragma once
            /* Updated documentation comment explaining dot product */
            struct   Vec2   {   float x;   float y;   };
            inline float dot(Vec2 a, Vec2 b) {   return a.x * b.x + a.y * b.y;   } // trailing note
            """);
        await engine.GetAsync<string>(downstreamKey, TestContext.Current.CancellationToken);
        Assert.Equal(1, downstreamBuilds);

        // ABI-affecting edit: inline body changed -> MUST rebuild downstream!
        engine.SetInput(headerKey, """
            #pragma once
            struct Vec2 { float x; float y; };
            inline float dot(Vec2 a, Vec2 b) { return a.x * b.x + a.y * b.y + 1.0f; }
            """);
        await engine.GetAsync<string>(downstreamKey, TestContext.Current.CancellationToken);
        Assert.Equal(2, downstreamBuilds);

        // ABI-affecting edit: struct layout field added -> MUST rebuild downstream!
        engine.SetInput(headerKey, """
            #pragma once
            struct Vec2 { float x; float y; float z; };
            inline float dot(Vec2 a, Vec2 b) { return a.x * b.x + a.y * b.y + 1.0f; }
            """);
        await engine.GetAsync<string>(downstreamKey, TestContext.Current.CancellationToken);
        Assert.Equal(3, downstreamBuilds);
    }

    [Theory]
    [InlineData("auto s = R\"(say \"hi  there\")\";", "auto s = R\"(say \"hi there\")\";")]
    [InlineData("auto s = R\"(a // not a comment)\";", "auto s = R\"(a // still not a comment)\";")]
    [InlineData("auto s = u8R\"x(a \"b\" )\" c)x\";", "auto s = u8R\"x(a \"b\" )\"  c)x\";")]
    [InlineData("int n = 1'000; auto s = \"a  b\";", "int n = 1'000; auto s = \"a b\";")]
    [InlineData("int n = 0x1'F; char c = 'x'; auto s = \"p  q\";", "int n = 0x1'F; char c = 'x'; auto s = \"p q\";")]
    [InlineData("#include <dir//a.h>", "#include <dir//b.h>")]
    [InlineData("#import <dir/x y.h>", "#import <dir/x  y.h>")]
    public void AbiHeaderTokenHashSeesChangesInsideLiteralsAndHeaderNames(string before, string after)
    {
        Assert.NotEqual(AbiFingerprint.HashHeaderTokens(before), AbiFingerprint.HashHeaderTokens(after));
    }

    [Theory]
    [InlineData("int n = 1'000;  // note", "int n = 1'000; /* other note */")]
    [InlineData("char c = 'a';   int x;", "char c = 'a'; int x; // trailing")]
    [InlineData("#include <a/b.h>   // why", "#include <a/b.h>")]
    [InlineData("auto s = R\"(x)\";   // c", "auto s = R\"(x)\";")]
    public void AbiHeaderTokenHashIgnoresCommentsAndSpacingAroundLiterals(string before, string after)
    {
        Assert.Equal(AbiFingerprint.HashHeaderTokens(before), AbiFingerprint.HashHeaderTokens(after));
    }

    [Fact]
    public void ExportedSymbolFingerprintIsOrderIndependentAndSensitiveToSignatureChanges()
    {
        var a = AbiFingerprint.HashExportedSymbols(["_Z3addii", "_Z3subii"]);
        var b = AbiFingerprint.HashExportedSymbols(["_Z3subii", "_Z3addii"]);
        var c = AbiFingerprint.HashExportedSymbols(["_Z3addll", "_Z3subii"]);

        Assert.Equal(a, b);
        Assert.NotEqual(a, c);
    }
}

// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Security.Cryptography;
using Canonique.Tazel.Lock;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class LockfileTests
{
    [Fact]
    public void WriteAndReadProducesByteIdenticalDeterministicLockfile()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"tazel-lock-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var docA = new LockDocument(
                "0.9.0", "com.example", "app", "1.0.0",
                [
                    new LockRequest("org.zeta", "z", ">=1.0.0", null, "portal-registry"),
                    new LockRequest("com.alpha", "a", "^2.0.0", "a2", null),
                ],
                [
                    new LockModule("org.zeta", "z", "1.4.0", null, "registry", "portal-registry", "aaaa", "bbbb", null),
                    new LockModule("com.alpha", "a", "2.1.0", "a2", "directory", null, "", "cccc", "../alpha"),
                ],
                [
                    new LockEdge("com.example", "app", "org.zeta", "z", ">=1.0.0"),
                    new LockEdge("com.example", "app", "com.alpha", "a", "^2.0.0"),
                ],
                Plugins:
                [
                    new LockPlugin("com.example.plugins", "fmt", "1.0.0", "registry", "portal-registry", "dddd", "eeee", null),
                ]);

            var docB = new LockDocument(
                "0.9.1", "com.example", "app", "1.0.0",
                [
                    new LockRequest("com.alpha", "a", "^2.0.0", "a2", null),
                    new LockRequest("org.zeta", "z", ">=1.0.0", null, "portal-registry"),
                ],
                [
                    new LockModule("com.alpha", "a", "2.1.0", "a2", "directory", null, "", "cccc", "../alpha"),
                    new LockModule("org.zeta", "z", "1.4.0", null, "registry", "portal-registry", "aaaa", "bbbb", null),
                ],
                [
                    new LockEdge("com.example", "app", "com.alpha", "a", "^2.0.0"),
                    new LockEdge("com.example", "app", "org.zeta", "z", ">=1.0.0"),
                ],
                Plugins:
                [
                    new LockPlugin("com.example.plugins", "fmt", "1.0.0", "registry", "portal-registry", "dddd", "eeee", null),
                ]);

            var pathA = Path.Combine(dir, "A.sqlite3");
            var pathB = Path.Combine(dir, "B.sqlite3");
            Lockfile.Write(pathA, docA);
            Lockfile.Write(pathB, docB);

            var hashA = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(pathA)));
            var hashB = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(pathB)));
            Assert.Equal(hashA, hashB);

            var read = Lockfile.Read(pathA);
            Assert.Equal(3, Lockfile.SchemaVersion);
            Assert.Equal("", read.TazelVersion);
            Assert.Equal("com.example", read.RootGroup);
            Assert.Equal(2, read.Requests.Count);
            Assert.Equal("com.alpha:a", read.Modules[0].Key);
            Assert.Equal("org.zeta:z", read.Modules[1].Key);
            Assert.Equal(2, read.Edges.Count);
            Assert.Equal("com.example.plugins:fmt", Assert.Single(read.PinnedPlugins).Key);
            Assert.Equal(Lockfile.ExportJson(docA), Lockfile.ExportJson(read));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void DiffAndVerifyReportChangesAndMismatches()
    {
        var reqA = new LockRequest("com.a", "lib", "1.0.0", null, "portal-registry");
        var reqB = new LockRequest("com.b", "util", "2.0.0", null, "portal-registry");

        var baseDoc = new LockDocument(
            "0.5.0", "com.example", "app", "1.0.0",
            [reqA],
            [new LockModule("com.a", "lib", "1.0.0", null, "registry", "portal-registry", "h1", "m1", null)],
            [new LockEdge("com.example", "app", "com.a", "lib", "1.0.0")]);

        var nextDoc = new LockDocument(
            "0.5.0", "com.example", "app", "1.0.0",
            [reqA, reqB],
            [
                new LockModule("com.a", "lib", "1.1.0", null, "registry", "portal-registry", "h2", "m2", null),
                new LockModule("com.b", "util", "2.0.0", null, "registry", "portal-registry", "h3", "m3", null),
            ],
            [
                new LockEdge("com.example", "app", "com.a", "lib", "1.0.0"),
                new LockEdge("com.example", "app", "com.b", "util", "2.0.0"),
            ]);

        var diff = Lockfile.Diff(baseDoc, nextDoc);
        Assert.Equal(2, diff.Count);
        Assert.Equal(("changed", "com.a:lib", "1.0.0", "1.1.0"), (diff[0].Kind, diff[0].Key, diff[0].OldVersion, diff[0].NewVersion));
        Assert.Equal(("added", "com.b:util", null, "2.0.0"), (diff[1].Kind, diff[1].Key, diff[1].OldVersion, diff[1].NewVersion));

        var md = Lockfile.FormatDiffMarkdown(diff);
        Assert.Contains("| changed | `com.a:lib` | 1.0.0 | 1.1.0 |", md, StringComparison.Ordinal);
        Assert.Contains("| added | `com.b:util` | — | 2.0.0 |", md, StringComparison.Ordinal);

        Assert.Empty(Lockfile.Verify(nextDoc, [reqA, reqB]));
        var errors = Lockfile.Verify(baseDoc, [reqA, reqB]);
        Assert.Single(errors);
        Assert.Contains("com.b:util", errors[0], StringComparison.Ordinal);
    }
}

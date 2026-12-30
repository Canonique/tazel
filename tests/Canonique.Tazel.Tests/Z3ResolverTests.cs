// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NuGet.Versioning;
using Canonique.Tazel.Lock;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class Z3ResolverTests
{
    private static CandidateModuleVersion Cand(
        string group, string module, string version,
        IReadOnlyList<LockEdge>? deps = null, bool yanked = false) =>
        new(group, module, NuGetVersion.Parse(version), yanked, deps ?? [],
            "registry", "portal-registry", $"sha-{module}-{version}", $"msha-{module}-{version}", null);

    [Fact]
    public void ResolvesDiamondDeterministicallyRegardlessOfRequestOrder()
    {
        var catalog = new Dictionary<string, IReadOnlyList<CandidateModuleVersion>>(StringComparer.Ordinal)
        {
            ["com.a:a"] =
            [
                Cand("com.a", "a", "1.0.0", [new LockEdge("com.a", "a", "com.c", "c", "[1.0.0, 2.0.0)")]),
            ],
            ["com.b:b"] =
            [
                Cand("com.b", "b", "1.0.0", [new LockEdge("com.b", "b", "com.c", "c", "[1.2.0, 1.5.0)")]),
            ],
            ["com.c:c"] =
            [
                Cand("com.c", "c", "1.0.0"),
                Cand("com.c", "c", "1.4.0"),
                Cand("com.c", "c", "2.0.0"),
            ],
            ["com.unused:stray"] =
            [
                Cand("com.unused", "stray", "9.0.0"),
            ],
        };

        var reqA = new LockRequest("com.a", "a", "1.0.0", null, "portal-registry");
        var reqB = new LockRequest("com.b", "b", "1.0.0", null, "portal-registry");

        var doc1 = Z3ModuleResolver.Resolve("0.5.0", "com.root", "app", "0.1.0", [reqA, reqB], catalog);
        var doc2 = Z3ModuleResolver.Resolve("0.5.0", "com.root", "app", "0.1.0", [reqB, reqA], catalog);

        Assert.Equal(Lockfile.ExportJson(doc1), Lockfile.ExportJson(doc2));
        Assert.Equal(3, doc1.Modules.Count);
        Assert.DoesNotContain(doc1.Modules, m => m.Key == "com.unused:stray");
        Assert.Contains(doc1.Modules, m => m.Key == "com.c:c" && m.Version == "1.4.0");
    }

    [Fact]
    public void ExcludesYankedVersionsUnlessAlreadyLocked()
    {
        var catalog = new Dictionary<string, IReadOnlyList<CandidateModuleVersion>>(StringComparer.Ordinal)
        {
            ["com.a:lib"] =
            [
                Cand("com.a", "lib", "1.0.0"),
                Cand("com.a", "lib", "1.1.0", yanked: true),
            ],
        };

        var req = new LockRequest("com.a", "lib", "[1.0.0, 2.0.0)", null, "portal-registry");
        var fresh = Z3ModuleResolver.Resolve("0.5.0", "com.root", "app", "0.1.0", [req], catalog);
        Assert.Single(fresh.Modules);
        Assert.Equal("1.0.0", fresh.Modules[0].Version);

        var lockedAllow = new HashSet<string>(StringComparer.Ordinal) { "com.a:lib@1.1.0" };
        var kept = Z3ModuleResolver.Resolve("0.5.0", "com.root", "app", "0.1.0", [req], catalog,
            lockedAllow, Z3ModuleResolver.DefaultResourceLimit, Z3ModuleResolver.DefaultTimeoutMilliseconds);
        Assert.Equal("1.1.0", kept.Modules[0].Version);
    }

    [Fact]
    public void DetectsModuleCycles()
    {
        var catalog = new Dictionary<string, IReadOnlyList<CandidateModuleVersion>>(StringComparer.Ordinal)
        {
            ["com.a:a"] = [Cand("com.a", "a", "1.0.0", [new LockEdge("com.a", "a", "com.b", "b", "1.0.0")])],
            ["com.b:b"] = [Cand("com.b", "b", "1.0.0", [new LockEdge("com.b", "b", "com.a", "a", "1.0.0")])],
        };

        var req = new LockRequest("com.a", "a", "1.0.0", null, "portal-registry");
        var ex = Assert.Throws<ResolutionException>(() =>
            Z3ModuleResolver.Resolve("0.5.0", "com.root", "app", "0.1.0", [req], catalog));
        Assert.Contains("cycle", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReportsSubsetMinimalUnsatConflictCore()
    {
        var catalog = new Dictionary<string, IReadOnlyList<CandidateModuleVersion>>(StringComparer.Ordinal)
        {
            ["com.a:a"] = [Cand("com.a", "a", "1.0.0", [new LockEdge("com.a", "a", "com.c", "c", "[1.0.0, 2.0.0)")])],
            ["com.b:b"] = [Cand("com.b", "b", "1.0.0", [new LockEdge("com.b", "b", "com.c", "c", "[2.0.0, 3.0.0)")])],
            ["com.c:c"] = [Cand("com.c", "c", "1.0.0"), Cand("com.c", "c", "2.0.0")],
            ["com.ok:ok"] = [Cand("com.ok", "ok", "1.0.0")],
        };

        var requests = new[]
        {
            new LockRequest("com.a", "a", "1.0.0", null, "portal-registry"),
            new LockRequest("com.b", "b", "1.0.0", null, "portal-registry"),
            new LockRequest("com.ok", "ok", "1.0.0", null, "portal-registry"),
        };

        var ex = Assert.Throws<ResolutionException>(() =>
            Z3ModuleResolver.Resolve("0.5.0", "com.root", "app", "0.1.0", requests, catalog));
        Assert.NotEmpty(ex.Conflicts);
        Assert.DoesNotContain(ex.Conflicts, c => c.Contains("com.ok:ok", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("1.2.0", "1.2.0", true)]
    [InlineData("1.2.0", "1.9.0", true)]
    [InlineData("1.2.0", "3.0.0", true)]
    [InlineData("1.2.0", "1.1.9", false)]
    [InlineData("1.2", "1.2.0", true)]
    [InlineData("[1.2.0]", "1.2.0", true)]
    [InlineData("[1.2.0]", "1.2.1", false)]
    [InlineData("[1.0.0, 2.0.0)", "1.9.9", true)]
    [InlineData("[1.0.0, 2.0.0)", "2.0.0", false)]
    [InlineData("1.*", "1.0.0", true)]
    [InlineData("1.*", "1.7.3", true)]
    [InlineData("1.*", "2.0.0", false)]
    [InlineData("1.*", "0.9.0", false)]
    [InlineData("1.2.*", "1.2.5", true)]
    [InlineData("1.2.*", "1.3.0", false)]
    [InlineData("*", "7.0.0", true)]
    [InlineData("1.2.3.*", "1.2.3.9", true)]
    [InlineData("1.2.3.*", "1.2.4", false)]
    [InlineData("1.2.0-*", "1.2.0-beta", true)]
    [InlineData("1.2.0-*", "1.3.0", false)]
    [InlineData("1.2.*-*", "1.2.5-rc.1", true)]
    [InlineData("1.2.*-*", "1.3.0-rc.1", false)]
    [InlineData("1.*-*", "1.9.0-rc.1", true)]
    [InlineData("1.*-*", "2.0.0-rc.1", false)]
    [InlineData("*-*", "9.0.0-rc.1", true)]
    public void VersionsAndRangesReadAsNuGetDoes(string range, string version, bool accepted) =>
        Assert.Equal(accepted, Z3ModuleResolver.Accepts(Z3ModuleResolver.ParseRange(range), NuGetVersion.Parse(version)));

    [Fact]
    public void ABareVersionIsAMinimumAndTheHighestMatchIsChosen()
    {
        var catalog = new Dictionary<string, IReadOnlyList<CandidateModuleVersion>>
        {
            ["com.a:a"] = [Cand("com.a", "a", "1.0.0", [new LockEdge("com.a", "a", "com.c", "c", "1.2.0")])],
            ["com.c:c"] = [Cand("com.c", "c", "1.1.0"), Cand("com.c", "c", "1.2.0"), Cand("com.c", "c", "1.4.0"), Cand("com.c", "c", "2.0.0")],
        };
        var doc = Z3ModuleResolver.Resolve("0.6.0", "com.root", "app", "0.1.0",
            [new LockRequest("com.a", "a", "1.0.0", null, "portal-registry")], catalog);
        Assert.Equal("2.0.0", doc.Modules.Single(m => m.Key == "com.c:c").Version);

        var floating = Z3ModuleResolver.Resolve("0.6.0", "com.root", "app", "0.1.0",
            [new LockRequest("com.a", "a", "1.0.0", null, "portal-registry"), new LockRequest("com.c", "c", "1.*", null, "portal-registry")],
            catalog);
        Assert.Equal("1.4.0", floating.Modules.Single(m => m.Key == "com.c:c").Version);
    }

    [Fact]
    public void AVersionOrRangeNuGetCannotReadIsAResolutionError() =>
        Assert.Throws<ResolutionException>(() => Z3ModuleResolver.ParseRange("not a version"));

    // Fedora and Alpine have the versioned name only, such as libz3.so.4.16 and libz3.so.5.4.
    [Fact]
    public void AnInstalledLibraryIsFoundByAnyVersionTheNewestFirst()
    {
        var root = Directory.CreateTempSubdirectory("tazel-z3-").FullName;
        try
        {
            var (first, second) = (Path.Combine(root, "first"), Path.Combine(root, "second"));
            Directory.CreateDirectory(first);
            Directory.CreateDirectory(second);
            foreach (var name in new[] { "libz3.so.4", "libz3.so.4.8.12", "libz3.so.4.16", "libz3.so", "libz3.so.old", "libz3.a" })
            {
                File.WriteAllText(Path.Combine(first, name), "");
            }

            File.WriteAllText(Path.Combine(second, "libz3.so.5.5"), "");
            var found = Z3Native.Installed([first, Path.Combine(root, "none"), second]).ToList();
            Assert.Equal(
                [Path.Combine(first, "libz3.so.4.16"), Path.Combine(first, "libz3.so.4.8.12"), Path.Combine(first, "libz3.so.4"), Path.Combine(second, "libz3.so.5.5")],
                found);

            // None of them is a library, so none loads, and the next is tried instead of failing.
            Assert.Equal(IntPtr.Zero, Z3Native.Load(found));

            // The directories of LD_LIBRARY_PATH come right after the plain names; Windows looks beside tazel alone.
            // A path of Windows has a colon itself, so it cannot stand in LD_LIBRARY_PATH.
            if (!OperatingSystem.IsWindows())
            {
                var candidates = Z3Native.Candidates(windows: false, $"{first}::{second}").ToList();
                Assert.Equal("libz3", candidates[0]);
                Assert.Equal(found, candidates.SkipWhile(name => name != found[0]).Take(found.Count));
            }

            Assert.DoesNotContain(found[0], Z3Native.Candidates(windows: false, null));
            Assert.Equal(["libz3"], Z3Native.Candidates(windows: true, first));

            // A directory that cannot be read is passed over.
            if (!OperatingSystem.IsWindows() && !Environment.IsPrivilegedProcess)
            {
                File.SetUnixFileMode(first, UnixFileMode.None);
                try
                {
                    Assert.Equal([Path.Combine(second, "libz3.so.5.5")], Z3Native.Installed([first, second]));
                }
                finally
                {
                    File.SetUnixFileMode(first, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void AMissingLibraryIsAResolutionErrorThatSaysWhatToInstall()
    {
        var error = Assert.Throws<ResolutionException>(() => Z3Native.Require(IntPtr.Zero));
        Assert.Contains("install", error.Message, StringComparison.Ordinal);
        Z3Native.Require(1);
    }
}

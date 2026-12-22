// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

extern alias pluginhost;

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using Xunit;
using PhContext = pluginhost::Canonique.Tazel.PluginHost.PluginLoadContext;
using PhFile = pluginhost::Canonique.Tazel.PluginHost.PluginFile;
using PhLoadReq = pluginhost::Canonique.Tazel.PluginHost.LoadPluginRequest;
using PhLoading = pluginhost::Canonique.Tazel.PluginHost.PluginLoading;
using PhProgram = pluginhost::Canonique.Tazel.PluginHost.Program;
using PhRefusedEx = pluginhost::Canonique.Tazel.PluginHost.PluginRefusedException;

namespace Canonique.Tazel.Tests;

public sealed class PluginLoadingBranchCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tazel-ph-load-" + Guid.NewGuid().ToString("N"));

    public PluginLoadingBranchCoverageTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Collectible AssemblyLoadContext may still hold a file lock on Windows until GC completes.
            }
        }
    }

    [Fact]
    public void ProgramMainRejectsArgumentsAndPluginLoadingCoversValidationBranches()
    {
        Assert.Equal(PhProgram.Refused, PhProgram.Main(["--unexpected"]));

        // PluginRefusedException constructors
        Assert.NotNull(new PhRefusedEx());
        Assert.Equal("m", new PhRefusedEx("m").Message);
        Assert.Equal("m", new PhRefusedEx("m", new InvalidOperationException()).Message);

        // Non-qualified / non-existent directory
        Assert.Throws<PhRefusedEx>(() => PhLoading.Load(new PhLoadReq("p", "g", "n", "1.0", "relative", "a.dll", [])));
        Assert.Throws<PhRefusedEx>(() => PhLoading.Load(new PhLoadReq("p", "g", "n", "1.0", Path.Combine(_root, "nope"), "a.dll", [])));

        // Too many files (> MaxFiles)
        var tooMany = Enumerable.Range(0, PhLoading.MaxFiles + 1).Select(i => new PhFile($"f{i}", "00")).ToList();
        Assert.Throws<PhRefusedEx>(() => PhLoading.Load(new PhLoadReq("p", "g", "n", "1.0", _root, "a.dll", tooMany)));

        // Invalid file paths
        foreach (var badPath in new[] { "", @"a\b", "/abs", "a/../b", "a/./b", "a//b" })
        {
            Assert.Throws<PhRefusedEx>(() => PhLoading.Load(new PhLoadReq("p", "g", "n", "1.0", _root, "a.dll", [new PhFile(badPath, "00")])));
        }

        // Missing file, wrong SHA-256, duplicate file, unadmitted file
        var dir1 = Path.Combine(_root, "d1");
        Directory.CreateDirectory(dir1);
        Assert.Throws<PhRefusedEx>(() => PhLoading.Load(new PhLoadReq("p", "g", "n", "1.0", dir1, "a.dll", [new PhFile("a.dll", "00")])));

        var f1 = Path.Combine(dir1, "a.dll");
        File.WriteAllText(f1, "not a dll");
        var sha1 = Sha256(f1);
        Assert.Throws<PhRefusedEx>(() => PhLoading.Load(new PhLoadReq("p", "g", "n", "1.0", dir1, "a.dll", [new PhFile("a.dll", "wrong")])));
        Assert.Throws<PhRefusedEx>(() => PhLoading.Load(new PhLoadReq("p", "g", "n", "1.0", dir1, "a.dll", [new PhFile("a.dll", sha1), new PhFile("a.dll", sha1)])));

        // Unadmitted extra file
        File.WriteAllText(Path.Combine(dir1, "extra.txt"), "x");
        Assert.Throws<PhRefusedEx>(() => PhLoading.Load(new PhLoadReq("p", "g", "n", "1.0", dir1, "a.dll", [new PhFile("a.dll", sha1)])));
        File.Delete(Path.Combine(dir1, "extra.txt"));

        // Entry assembly contains '/' or is not in files
        Assert.Throws<PhRefusedEx>(() => PhLoading.Load(new PhLoadReq("p", "g", "n", "1.0", dir1, "sub/a.dll", [new PhFile("a.dll", sha1)])));
        Assert.Throws<PhRefusedEx>(() => PhLoading.Load(new PhLoadReq("p", "g", "n", "1.0", dir1, "missing.dll", [new PhFile("a.dll", sha1)])));

        // BadImageFormatException (corrupt DLL)
        Assert.Throws<PhRefusedEx>(() => PhLoading.Load(new PhLoadReq("p", "g", "n", "1.0", dir1, "a.dll", [new PhFile("a.dll", sha1)])));

        // Symlink file & symlink parent directory on Linux
        if (OperatingSystem.IsLinux())
        {
            var dirSym = Path.Combine(_root, "dsym");
            Directory.CreateDirectory(dirSym);
            var targetFile = Path.Combine(_root, "target.txt");
            File.WriteAllText(targetFile, "x");
            File.CreateSymbolicLink(Path.Combine(dirSym, "link.txt"), targetFile);
            Assert.Throws<PhRefusedEx>(() => PhLoading.Load(new PhLoadReq("p", "g", "n", "1.0", dirSym, "link.txt", [new PhFile("link.txt", Sha256(targetFile))])));

            var dirSym2 = Path.Combine(_root, "dsym2");
            Directory.CreateDirectory(dirSym2);
            var realSub = Path.Combine(_root, "realsub");
            Directory.CreateDirectory(realSub);
            var subFile = Path.Combine(realSub, "x.txt");
            File.WriteAllText(subFile, "x");
            Directory.CreateSymbolicLink(Path.Combine(dirSym2, "sub"), realSub);
            Assert.Throws<PhRefusedEx>(() => PhLoading.Load(new PhLoadReq("p", "g", "n", "1.0", dirSym2, "sub/x.txt", [new PhFile("sub/x.txt", Sha256(subFile))])));
        }

        // Valid .NET assembly with 0 ITazelPlugin types (e.g. copy Canonique.Tazel.Dsl.dll as entry) -> EntryType count != 1
        var dir0 = Path.Combine(_root, "d0");
        Directory.CreateDirectory(dir0);
        var dslDll = typeof(Canonique.Tazel.Dsl.DslException).Assembly.Location;
        var entryCopy = Path.Combine(dir0, "NotAPlugin.dll");
        File.Copy(dslDll, entryCopy);
        var entrySha = Sha256(entryCopy);
        Assert.Throws<PhRefusedEx>(() => PhLoading.Load(new PhLoadReq("p", "g", "n", "1.0", dir0, "NotAPlugin.dll", [new PhFile("NotAPlugin.dll", entrySha)])));

        // PluginLoadContext.Load & LoadUnmanagedDll branches
        Assert.NotEmpty(PhContext.RuntimeIdentifiers);
        var ctx = new PhContext("test-ctx", new System.Collections.Generic.Dictionary<string, string>
        {
            ["NotAPlugin.dll"] = entryCopy,
        });
        try
        {
            var loadMethod = typeof(PhContext).GetMethod("Load", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Assert.Null(loadMethod.Invoke(ctx, [new AssemblyName()]));
            Assert.Null(loadMethod.Invoke(ctx, [new AssemblyName("Canonique.Tazel.Dsl")]));
            Assert.Null(loadMethod.Invoke(ctx, [new AssemblyName("MissingAssembly")]));
            Assert.NotNull(loadMethod.Invoke(ctx, [new AssemblyName("NotAPlugin")]));

            var nativeMethod = typeof(PhContext).GetMethod("LoadUnmanagedDll", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Assert.Equal(IntPtr.Zero, nativeMethod.Invoke(ctx, ["no_such_native_lib"]));
        }
        finally
        {
            ctx.Unload();
        }
    }

    private static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }
}

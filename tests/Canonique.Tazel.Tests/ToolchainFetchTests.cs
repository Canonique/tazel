// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Module.Prelude;
using Canonique.Tazel.Lock;
using Canonique.Tazel.Project;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class ToolchainFetchTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tazel-tcfetch-{Guid.NewGuid():N}");

    public ToolchainFetchTests()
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
            // Ignore transient cleanup locks.
        }
    }

    [Fact]
    public void DslValidatesVersionAndMixesLabelsWithFetches()
    {
        var zig = Toolchain.Fetch(ToolchainKind.Zig, "0.15.2");
        Assert.Equal(ToolchainKind.Zig, zig.Kind);
        Assert.Equal("0.15.2", zig.Version);

        var combined = Toolchains.Define("//toolchains:cc", zig, "//toolchains:custom");
        Assert.Equal(["//toolchains:cc", "//toolchains:custom"], combined.Labels);
        Assert.Equal([zig], combined.Fetched);

        Assert.Throws<DslException>(() => Toolchain.Fetch(ToolchainKind.Zig, ""));
        Assert.Throws<DslException>(() => Toolchain.Fetch(ToolchainKind.Zig, "0.15.2/bad"));
        Assert.Throws<DslException>(() => Toolchain.Fetch(ToolchainKind.Zig, "0.15.2 beta"));
        Assert.Throws<DslException>(() => Toolchain.Fetch((ToolchainKind)99, "0.15.2"));
    }

    [Fact]
    public void LockfileRoundTripsAndCanonicalizesPinnedToolchains()
    {
        var tcA = new LockToolchain("zig", "0.15.2", "aarch64-macos", "https://ziglang.org/download/0.15.2/zig-macos-aarch64.tar.xz", new string('a', 64));
        var tcB = new LockToolchain("zig", "0.15.2", "x86_64-linux", "https://ziglang.org/download/0.15.2/zig-linux-x86_64.tar.xz", new string('b', 64));

        var path1 = Path.Combine(_root, "lock1.sqlite3");
        var path2 = Path.Combine(_root, "lock2.sqlite3");
        Lockfile.Write(path1, new LockDocument("0.8.0", "com.example", "app", "1.0.0", [], [], [], [tcB, tcA]));
        Lockfile.Write(path2, new LockDocument("0.8.0", "com.example", "app", "1.0.0", [], [], [], [tcA, tcB]));

        Assert.Equal(File.ReadAllBytes(path1), File.ReadAllBytes(path2));

        var read = Lockfile.Read(path1);
        Assert.Equal([tcA, tcB], read.PinnedToolchains);
    }

    [Fact]
    public void ZigHostKeyMapsBuiltInPlatforms()
    {
        Assert.Equal("x86_64-linux", ToolchainFetcher.ZigHostKey(Platform.LinuxAmd64));
        Assert.Equal("aarch64-linux", ToolchainFetcher.ZigHostKey(Platform.LinuxAarch64));
        Assert.Equal("x86_64-macos", ToolchainFetcher.ZigHostKey(Platform.MacOSX86_64));
        Assert.Equal("aarch64-macos", ToolchainFetcher.ZigHostKey(Platform.MacOSArm64));
        Assert.Equal("x86_64-windows", ToolchainFetcher.ZigHostKey(Platform.WindowsX64));
        Assert.Equal("aarch64-windows", ToolchainFetcher.ZigHostKey(Platform.WindowsArm64));
        Assert.Equal("x86_64-freebsd", ToolchainFetcher.ZigHostKey(Platform.FreeBSDAmd64));
        Assert.Equal("aarch64-freebsd", ToolchainFetcher.ZigHostKey(Platform.FreeBSDAarch64));
        Assert.Null(ToolchainFetcher.ZigHostKey(Platform.OpenBSDAmd64));
    }

    [Fact]
    public void ParseZigIndexExtractsEntryAndRejectsInvalidPayloads()
    {
        var sha = new string('c', 64);
        var json = $$"""
            {
              "0.15.2": {
                "x86_64-linux": {
                  "tarball": "https://ziglang.org/download/0.15.2/zig-linux-x86_64-0.15.2.tar.xz",
                  "shasum": "{{sha}}"
                }
              }
            }
            """;
        var pin = ToolchainFetcher.ParseZigIndex(json, "0.15.2", "x86_64-linux", "test");
        Assert.Equal("zig", pin.Kind);
        Assert.Equal("0.15.2", pin.Version);
        Assert.Equal("x86_64-linux", pin.Host);
        Assert.Equal(sha, pin.Sha256);

        Assert.Throws<ProjectException>(() => ToolchainFetcher.ParseZigIndex(json, "9.9.9", "x86_64-linux", "test"));
        Assert.Throws<ProjectException>(() => ToolchainFetcher.ParseZigIndex(json, "0.15.2", "aarch64-linux", "test"));
        Assert.Throws<ProjectException>(() => ToolchainFetcher.ParseZigIndex("""{"0.15.2":{"x86_64-linux":{}}}""", "0.15.2", "x86_64-linux", "test"));
    }

    [Fact]
    public async Task FetchAsyncDownloadsVerifiesPinsInLockfileAndReusesOffline()
    {
        var moduleDir = Path.Combine(_root, "mod");
        var homeDir = Path.Combine(_root, "tazel-home");
        Directory.CreateDirectory(moduleDir);
        Directory.CreateDirectory(homeDir);
        File.WriteAllText(Path.Combine(moduleDir, "MODULE.csx"), """
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "Example", Name = "zigapp", Version = "1.0.0" });
            toolchains = Toolchains.Define(Toolchain.Fetch(ToolchainKind.Zig, "0.15.2"));
            """);
        File.WriteAllText(Path.Combine(moduleDir, "BUILD.csx"), "");

        var binaryName = Host.Platform.Os == Os.Windows ? "zig.exe" : "zig";
        var archiveBytes = MakeTarGz($"zig-0.15.2/{binaryName}", "#!/bin/sh\necho 0.15.2\n");
        var archiveSha = Convert.ToHexStringLower(SHA256.HashData(archiveBytes));
        var hostKey = ToolchainFetcher.ZigHostKey(Host.Platform)!;

        using var listener = StartLoopbackServer(out var prefix);
        var archiveUrl = $"{prefix}zig.tar.gz";
        var indexUrl = $"{prefix}index.json";
        var indexBytes = Encoding.UTF8.GetBytes($$"""
            {
              "0.15.2": {
                "{{hostKey}}": {
                  "tarball": "{{archiveUrl}}",
                  "shasum": "{{archiveSha}}"
                }
              }
            }
            """);

        using var serverCts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (HttpListenerException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                var payload = ctx.Request.Url!.AbsolutePath.EndsWith("index.json", StringComparison.Ordinal)
                    ? indexBytes
                    : archiveBytes;
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentLength64 = payload.Length;
                await ctx.Response.OutputStream.WriteAsync(payload, serverCts.Token).ConfigureAwait(false);
                ctx.Response.Close();
            }
        }, TestContext.Current.CancellationToken);

        var oldHome = Environment.GetEnvironmentVariable("TAZEL_HOME");
        var oldIndex = Environment.GetEnvironmentVariable("TAZEL_ZIG_INDEX_URL");
        try
        {
            Environment.SetEnvironmentVariable("TAZEL_HOME", homeDir);
            Environment.SetEnvironmentVariable("TAZEL_ZIG_INDEX_URL", indexUrl);

            var ws = await Workspace.LoadAsync(moduleDir, new BuildContext(BuildMode.Debug, Host.Platform), new Version(0, 8, 0));
            var request = Assert.Single(ws.Main.Globals.toolchains!.Fetched);
            var ct = TestContext.Current.CancellationToken;
            var first = await ToolchainFetcher.FetchAsync(request, ws, Host.Platform, new Version(0, 8, 0), ct);
            Assert.False(first.FromLockfile);
            Assert.True(File.Exists(first.BinaryPath));
            Assert.Equal(archiveSha, first.Pin.Sha256);

            // Lockfile now records the per-host pin.
            var lockDoc = Lockfile.Read(Path.Combine(moduleDir, Lockfile.FileName));
            var lockedPin = Assert.Single(lockDoc.PinnedToolchains);
            Assert.Equal(first.Pin, lockedPin);

            // Stop server: second fetch succeeds completely offline from LOCK.sqlite3 + store.
            serverCts.Cancel();
            listener.Stop();
            await serverTask;

            var second = await ToolchainFetcher.FetchAsync(request, ws, Host.Platform, new Version(0, 8, 0), ct);
            Assert.True(second.FromLockfile);
            Assert.Equal(first.BinaryPath, second.BinaryPath);

            // Llvm reports clearly that Canonique's LLVM builds are not published yet.
            var llvmErr = await Assert.ThrowsAsync<ProjectException>(() =>
                ToolchainFetcher.FetchAsync(Toolchain.Fetch(ToolchainKind.Llvm, "19.1.0"), ws, Host.Platform, new Version(0, 8, 0), ct));
            Assert.Contains("not published yet", llvmErr.Message, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TAZEL_HOME", oldHome);
            Environment.SetEnvironmentVariable("TAZEL_ZIG_INDEX_URL", oldIndex);
            serverCts.Cancel();
            if (listener.IsListening)
            {
                listener.Stop();
            }
        }
    }

    private static HttpListener StartLoopbackServer(out string prefix)
    {
        using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        prefix = $"http://127.0.0.1:{port}/";
        var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();
        return listener;
    }

    private static byte[] MakeTarGz(string entryName, string content)
    {
        using var ms = new MemoryStream();
        using (var gzip = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: true))
        {
            var bytes = Encoding.UTF8.GetBytes(content);
            var entry = new PaxTarEntry(TarEntryType.RegularFile, entryName)
            {
                DataStream = new MemoryStream(bytes),
                Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            };
            tar.WriteEntry(entry);
        }

        return ms.ToArray();
    }
}

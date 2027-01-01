// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Cache;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl;
using Canonique.Tazel.Dsl.Build.Toolchain.Prelude;
using Canonique.Tazel.Label;
using Canonique.Tazel.Lock;
using Canonique.Tazel.Output;
using Canonique.Tazel.Project;
using Canonique.Tazel.Reapi;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class CacheAndToolchainPass4BranchCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tazel-ct4-cov-{Guid.NewGuid():N}");

    public CacheAndToolchainPass4BranchCoverageTests()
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

    private sealed class FaultyRemoteStore : IRemoteStore
    {
        public Dictionary<string, byte[]> Actions { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, byte[]> Blobs { get; } = new(StringComparer.Ordinal);
        public Func<Exception>? ThrowOnGetAction { get; set; }
        public string Host => "faulty-cache.test";
        public bool UsesActionDigests => false;

        public Task<byte[]?> GetActionAsync(Digest key, CancellationToken cancel)
        {
            _ = cancel;
            if (ThrowOnGetAction is { } make)
            {
                throw make();
            }

            return Task.FromResult(Actions.TryGetValue(key.Hash, out var bytes) ? bytes : null);
        }

        public Task PutActionAsync(Digest key, byte[] message, CancellationToken cancel)
        {
            _ = cancel;
            Actions[key.Hash] = message;
            return Task.CompletedTask;
        }

        public Task<bool> HasContentAsync(Digest content, CancellationToken cancel)
        {
            _ = cancel;
            return Task.FromResult(Blobs.ContainsKey(content.Hash));
        }

        public async Task<bool> GetContentAsync(Digest content, Stream destination, CancellationToken cancel)
        {
            if (!Blobs.TryGetValue(content.Hash, out var bytes))
            {
                return false;
            }

            await destination.WriteAsync(bytes, cancel).ConfigureAwait(false);
            return true;
        }

        public Task<byte[]?> GetContentAsync(Digest content, CancellationToken cancel)
        {
            _ = cancel;
            return Task.FromResult(Blobs.TryGetValue(content.Hash, out var bytes) ? bytes : null);
        }

        public async Task PutContentAsync(Digest content, string sourceFile, CancellationToken cancel)
        {
            Blobs[content.Hash] = await File.ReadAllBytesAsync(sourceFile, cancel).ConfigureAwait(false);
        }

        public Task PutContentAsync(Digest content, byte[] bytes, CancellationToken cancel)
        {
            _ = cancel;
            Blobs[content.Hash] = bytes;
            return Task.CompletedTask;
        }

        public void Dispose()
        {
            // No unmanaged resources to release.
        }
    }

    private BuildAction MakeAction(string name)
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        return new BuildAction
        {
            Description = name,
            Directory = dir,
            Command = ["echo", name],
            Inputs = [],
            Outputs = ["out.txt"],
            Environment = new Dictionary<string, string>(StringComparer.Ordinal),
        };
    }

    [Fact]
    public async Task RemoteActionsCoversSignatureValidationPathSafetyAndTroubleBranches()
    {
        var ct = TestContext.Current.CancellationToken;
        var (pubText, _) = CacheKey.Generate(SigningAlgorithm.Ed25519);
        var pubKey = CacheKey.ParsePublic(pubText, "test");
        using var store = new FaultyRemoteStore();
        var warnings = new List<string>();
        var remote = new RemoteActions(store, read: true, write: true, new Digests(), warnings.Add, trusted: [pubKey], signing: null);

        var action = MakeAction("sig");
        var key = remote.KeyOf(action)!;
        var outBytes = Encoding.UTF8.GetBytes("ok");
        var outHash = Digests.Sha256(outBytes);
        store.Blobs[outHash] = outBytes;
        var outFile = new OutputFile("out.txt", outHash, outBytes.Length, false);

        // 1. Signature record > 64 KiB, hash mismatch, malformed header/algorithm/signature/base64, wrong position, duplicate
        var badSigRecords = new (OutputFile[] Files, byte[]? SigBlob)[]
        {
            ([outFile, new OutputFile(".tazel/signature", "00", 65 * 1024, false)], null),
            ([outFile, new OutputFile(".tazel/signature", "00", 4, false)], Encoding.UTF8.GetBytes("diff")),
            ([outFile, new OutputFile(".tazel/signature", Digests.Sha256(Encoding.UTF8.GetBytes("bad")), 3, false)], Encoding.UTF8.GetBytes("bad")),
            ([outFile, new OutputFile(".tazel/signature", Digests.Sha256(Encoding.UTF8.GetBytes("tazel signature 1\nwrong\nsignature AA==")), 39, false)], Encoding.UTF8.GetBytes("tazel signature 1\nwrong\nsignature AA==")),
            ([outFile, new OutputFile(".tazel/signature", Digests.Sha256(Encoding.UTF8.GetBytes("tazel signature 1\nalgorithm unknown\nsignature AA==")), 50, false)], Encoding.UTF8.GetBytes("tazel signature 1\nalgorithm unknown\nsignature AA==")),
            ([outFile, new OutputFile(".tazel/signature", Digests.Sha256(Encoding.UTF8.GetBytes("tazel signature 1\nalgorithm ed25519\nwrong")), 41, false)], Encoding.UTF8.GetBytes("tazel signature 1\nalgorithm ed25519\nwrong")),
            ([outFile, new OutputFile(".tazel/signature", Digests.Sha256(Encoding.UTF8.GetBytes("tazel signature 1\nalgorithm ed25519\nsignature !!!not-base64!!!")), 62, false)], Encoding.UTF8.GetBytes("tazel signature 1\nalgorithm ed25519\nsignature !!!not-base64!!!")),
            ([new OutputFile(".tazel/signature", outHash, outBytes.Length, false), outFile], outBytes),
            ([new OutputFile(".tazel/signature", outHash, outBytes.Length, false), new OutputFile(".tazel/signature", outHash, outBytes.Length, false)], outBytes),
        };

        foreach (var (files, blob) in badSigRecords)
        {
            if (blob is not null)
            {
                store.Blobs[files[^1].Hash] = blob;
            }

            store.Actions[key] = ActionResultMessage.Encode(files);
            Assert.False(await remote.HoldsTrustedAsync(action, ct));
        }

        // 2. IsInside rejection paths via FetchAsync with unsigned RemoteActions
        var unsignedRemote = new RemoteActions(store, read: true, write: false, new Digests(), warnings.Add);
        foreach (var badPath in new[] { "", "/abs/out", "a\\b", "c:d", "a//b", "./a", "../a" })
        {
            store.Actions[key] = ActionResultMessage.Encode([new OutputFile(badPath, outHash, outBytes.Length, false)]);
            Assert.False(await unsignedRemote.FetchAsync(action, ct));
        }

        // 3. IsCacheTrouble exception types + Broken called twice
        var exceptions = new Func<Exception>[]
        {
            () => new HttpRequestException("net"),
            () => new RemoteCacheException("cache"),
            () => new IOException("io"),
            () => new UnauthorizedAccessException("auth"),
            () => new OperationCanceledException("timeout"),
        };
        foreach (var exFactory in exceptions)
        {
            using var s = new FaultyRemoteStore { ThrowOnGetAction = exFactory };
            var w = new List<string>();
            var r = new RemoteActions(s, read: true, write: false, new Digests(), w.Add);
            Assert.False(await r.FetchAsync(action, ct));
            Assert.False(await r.FetchAsync(action, ct));
            Assert.Single(w);
        }
    }

    [Fact]
    public async Task ToolchainCommandsCoversArchiveRefsListFetchLockWhichAndDoctorBranches()
    {
        var ct = TestContext.Current.CancellationToken;
        var unknownTc = new ProjectToolchain(Labels.Target("//:u", PackageId.Root), Family.CC, new object(), "BUILD.csx:1");
        Assert.Empty(ToolchainCommands.ArchiveReferencesOf(unknownTc));
        var zigTc = new ProjectToolchain(Labels.Target("//:z", PackageId.Root), Family.Zig, new ZigToolchainSettings { ExecutionPlatform = Host.Platform, TargetPlatform = Host.Platform }, "BUILD.csx:2");
        Assert.Empty(ToolchainCommands.ArchiveReferencesOf(zigTc));

        // Failing VersionAsync returns empty string
        var badVer = await ToolchainCommands.VersionAsync("dotnet", "--definitely-not-a-valid-dotnet-flag-xyz", ct);
        Assert.Equal("", badVer);

        var dir = Path.Combine(_root, "tc_mod");
        var sys = Path.Combine(dir, "sys");
        Directory.CreateDirectory(sys);
        var fakeTool = Path.Combine(dir, "tool");
        File.WriteAllText(fakeTool, "");
        var hostMember = TemporaryModule.HostPlatformMember;

        File.WriteAllText(Path.Combine(dir, "MODULE.csx"), """
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "demo", Name = "tc", Version = "1.0.0" });
            toolchains = Toolchains.Define(
                "//:cc_sys", "//:cc_broken", "//:zig_bare",
                Toolchain.Fetch(ToolchainKind.Llvm, "23.1.3"),
                Toolchain.Fetch(ToolchainKind.Zig, "0.15.2"));
            """);
        File.WriteAllText(Path.Combine(dir, "BUILD.csx"), $$"""
            using Canonique.Tazel.Dsl.Build.Toolchain.Prelude;
            using Canonique.Tazel.Dsl.Common;
            CC.Toolchain("cc_sys", new() { ExecutionPlatform = Platform.{{hostMember}}, TargetPlatform = Platform.{{hostMember}}, Tools = new() { CCompiler = @"{{fakeTool}}", Archiver = @"{{fakeTool}}" }, Sysroot = "sys" });
            CC.Toolchain("cc_broken", new() { ExecutionPlatform = Platform.MacOSArm64, TargetPlatform = Platform.MacOSArm64, Tools = new() { }, Sysroot = "   " });
            Zig.Toolchain("zig_bare", new() { ExecutionPlatform = Platform.{{hostMember}}, TargetPlatform = Platform.{{hostMember}}, Tools = new() { } });
            """);

        // toolchain list (without LOCK.sqlite3)
        using (var sw = new StringWriter())
        using (var rep = new Reporter(MessageFormat.RichStdio, sw, When.Never, quiet: false, When.Never))
        {
            var status = await new Commands(rep, dir).RunAsync(CommandLine.Parse(["toolchain", "list"]), ct);
            Assert.Equal(0, status);
            Assert.Contains("not published yet", sw.ToString(), StringComparison.Ordinal);
            Assert.Contains("not fetched yet", sw.ToString(), StringComparison.Ordinal);
        }

        // Write LOCK.sqlite3 with pinned Zig toolchain and re-run toolchain list
        var hostKey = ToolchainFetcher.ZigHostKey(Host.Platform);
        if (hostKey is not null)
        {
            Lockfile.Write(Path.Combine(dir, Lockfile.FileName),
                new LockDocument("demo", "tc", "1.0.0", "0.7.0", [], [], [],
                    [new LockToolchain("zig", "0.15.2", hostKey, "https://example.invalid/zig.tar.xz", "00")]));
            using var sw = new StringWriter();
            using var rep = new Reporter(MessageFormat.RichStdio, sw, When.Never, quiet: false, When.Never);
            var status = await new Commands(rep, dir).RunAsync(CommandLine.Parse(["toolchain", "list"]), ct);
            Assert.Equal(0, status);
            Assert.Contains("pinned in LOCK.sqlite3", sw.ToString(), StringComparison.Ordinal);
        }

        // toolchain which (picks cc_sys with --sysroot=sys)
        using (var sw = new StringWriter())
        using (var rep = new Reporter(MessageFormat.RichStdio, sw, When.Never, quiet: false, When.Never))
        {
            var status = await new Commands(rep, dir).RunAsync(CommandLine.Parse(["toolchain", "which"]), ct);
            Assert.Equal(0, status);
            Assert.Contains("--sysroot=sys", sw.ToString(), StringComparison.Ordinal);
        }

        // toolchain doctor (reports missing CCompiler / empty Sysroot / bare Zig)
        using (var sw = new StringWriter())
        using (var rep = new Reporter(MessageFormat.RichStdio, sw, When.Never, quiet: false, When.Never))
        {
            var status = await new Commands(rep, dir).RunAsync(CommandLine.Parse(["toolchain", "doctor"]), ct);
            Assert.Equal(1, status);
            Assert.Contains("problem", sw.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task RemoteCacheCommandsCoversSingleKeyAndUnreachableExecutorBranches()
    {
        var ct = TestContext.Current.CancellationToken;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    using var client = await listener.AcceptTcpClientAsync(cts.Token).ConfigureAwait(false);
                    using var stream = client.GetStream();
                    var buf = new byte[1024];
                    _ = await stream.ReadAsync(buf, cts.Token).ConfigureAwait(false);
                    var resp = Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(resp, cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (SocketException)
                {
                    break;
                }
            }
        }, ct);

        try
        {
            var (pubKey, _) = CacheKey.Generate(SigningAlgorithm.Ed25519);
            var (encKey, decKey) = CacheEncryptionKey.Generate();

            var cases = new[]
            {
                $"cache = Cache.Define(new() {{ Remote = Remote.From(\"http://127.0.0.1:{port}\", new() {{ PublicKey = \"{pubKey}\", EncryptionKey = \"{encKey}\" }}) }});",
                $"cache = Cache.Define(new() {{ Remote = Remote.From(\"http://127.0.0.1:{port}\", new() {{ DecryptionKey = \"{decKey}\" }}) }});",
                $"execution = Execution.Define(new() {{ Remote = Remote.From(\"grpc://127.0.0.1:1\", new()) }});",
            };

            for (var i = 0; i < cases.Length; i++)
            {
                var dir = Path.Combine(_root, $"rc_{i}");
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "MODULE.csx"), $$"""
                    using Canonique.Tazel.Dsl.Module.Prelude;
                    module = Module.Define(new() { Group = "demo", Name = "rc", Version = "1.0.0" });
                    {{cases[i]}}
                    """);
                using var sw = new StringWriter();
                using var rep = new Reporter(MessageFormat.RichStdio, sw, When.Never, quiet: false, When.Never);
                var status = await new Commands(rep, dir).RunAsync(CommandLine.Parse(["cache", "validate", "--remote"]), ct);
                Assert.Equal(i == 2 ? 1 : 0, status);
            }
        }
        finally
        {
            await cts.CancelAsync();
            listener.Stop();
            await serverTask;
        }
    }
}

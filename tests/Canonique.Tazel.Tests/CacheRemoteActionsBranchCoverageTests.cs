// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Cache;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Reapi;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class CacheRemoteActionsBranchCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tazel-ra-cov-{Guid.NewGuid():N}");

    public CacheRemoteActionsBranchCoverageTests()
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

    private sealed class MemoryRemoteStore : IRemoteStore
    {
        public Dictionary<string, byte[]> Actions { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, byte[]> Blobs { get; } = new(StringComparer.Ordinal);
        public bool FailOnCalls { get; set; }
        public string Host => "mem-cache.test";
        public bool UsesActionDigests => false;

        public Task<byte[]?> GetActionAsync(Digest key, CancellationToken cancel)
        {
            _ = cancel;
            if (FailOnCalls)
            {
                throw new HttpRequestException("offline");
            }

            return Task.FromResult(Actions.TryGetValue(key.Hash, out var bytes) ? bytes : null);
        }

        public Task PutActionAsync(Digest key, byte[] message, CancellationToken cancel)
        {
            _ = cancel;
            if (FailOnCalls)
            {
                throw new HttpRequestException("offline");
            }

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

        public async Task PutContentAsync(Digest content, string path, CancellationToken cancel)
        {
            Blobs[content.Hash] = await File.ReadAllBytesAsync(path, cancel).ConfigureAwait(false);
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

    private BuildAction MakeAction(string inputFile, string outputFile, string? depfile, Func<CancellationToken, Task<ProcessResult>>? work) =>
        new()
        {
            Description = "compile",
            Directory = _root,
            Command = ["cc", "-c", inputFile, "-o", outputFile],
            Environment = new Dictionary<string, string>(StringComparer.Ordinal) { ["FOO"] = "1", ["HOME"] = "/tmp" },
            Inputs = [inputFile],
            Outputs = [outputFile],
            Depfile = depfile,
            Work = work,
        };

    [Fact]
    public async Task PlainSignedSealedErrorAndTamperPathsCoverRemoteActionsBranches()
    {
        var ct = TestContext.Current.CancellationToken;
        File.WriteAllText(Path.Combine(_root, "in.c"), "int x = 1;\n");
        File.WriteAllText(Path.Combine(_root, "hdr.h"), "#define H 1\n");
        File.WriteAllText(Path.Combine(_root, "out.o"), "OBJDATA");
        File.WriteAllText(Path.Combine(_root, "out.d"), "out.o: hdr.h\n");
        var action = MakeAction("in.c", "out.o", "out.d", null);

        using var store = new MemoryRemoteStore();
        var warnings = new List<string>();
        var digests = new Digests();

        // Missing input -> null key
        var missingInputAction = MakeAction("missing.c", "out.o", null, null);
        var plain = new RemoteActions(store, read: true, write: true, digests, warnings.Add);
        Assert.Null(plain.KeyOf(missingInputAction));
        Assert.False(await plain.FetchAsync(missingInputAction, ct));

        // Work != null -> skipped by Fetch/Store, HoldsTrusted returns true
        var workAction = MakeAction("in.c", "out.o", null, _ => Task.FromResult(new ProcessResult(0, "", false)));
        Assert.False(await plain.FetchAsync(workAction, ct));
        Assert.True(await plain.HoldsTrustedAsync(workAction, ct));
        await plain.StoreAsync(workAction, ct);

        // Plain Store + HoldsTrusted + Fetch round trip (including discovered inputs)
        await plain.StoreAsync(action, ct);
        Assert.True(await plain.HoldsTrustedAsync(action, ct));
        File.Delete(Path.Combine(_root, "out.o"));
        Assert.True(await plain.FetchAsync(action, ct));
        Assert.Equal("OBJDATA", File.ReadAllText(Path.Combine(_root, "out.o")));

        // Signed + Sealed round trip with ML-KEM-768 and Ed25519
        var (pubText, signText) = CacheKey.Generate(SigningAlgorithm.Ed25519);
        var (encText, decText) = CacheEncryptionKey.Generate();
        var (_, otherDecText) = CacheEncryptionKey.Generate();
        var pub = CacheKey.ParsePublic(pubText, "test");
        var sign = CacheKey.ParseSigning(signText, "test");
        var enc = CacheEncryptionKey.ParseEncryption(encText, "test");
        var dec = CacheEncryptionKey.ParseDecryption(decText, "test");
        var otherDec = CacheEncryptionKey.ParseDecryption(otherDecText, "test");

        using var sealedStore = new MemoryRemoteStore();
        var writer = new RemoteActions(sealedStore, read: true, write: true, new Digests(), warnings.Add, trusted: [pub], signing: sign, encrypting: enc, decrypting: [dec]);
        await writer.StoreAsync(action, ct);
        Assert.True(await writer.HoldsTrustedAsync(action, ct));
        File.Delete(Path.Combine(_root, "out.o"));
        Assert.True(await writer.FetchAsync(action, ct));

        // Reader without DecryptionKey refuses sealed result and warns once
        var noDecReader = new RemoteActions(sealedStore, read: true, write: false, new Digests(), warnings.Add, trusted: [pub]);
        Assert.False(await noDecReader.FetchAsync(action, ct));

        // Reader with wrong DecryptionKey fails opening discovered inputs and warns
        var wrongDecReader = new RemoteActions(sealedStore, read: true, write: false, new Digests(), warnings.Add, trusted: [pub], decrypting: [otherDec]);
        Assert.False(await wrongDecReader.FetchAsync(action, ct));

        // Reader with trusted key refuses unsigned plain store result and warns
        var strictReader = new RemoteActions(store, read: true, write: false, new Digests(), warnings.Add, trusted: [pub]);
        Assert.False(await strictReader.FetchAsync(action, ct));

        // Path traversal in cached ActionResult is refused
        using var badStore = new MemoryRemoteStore();
        var key = plain.KeyOf(action)!;
        badStore.Actions[key] = ActionResultMessage.Encode([new OutputFile("../escape.o", new string('a', 64), 1, false)]);
        var badReader = new RemoteActions(badStore, read: true, write: false, new Digests(), warnings.Add);
        Assert.False(await badReader.FetchAsync(action, ct));

        // Cache trouble marks broken and disables reads/writes
        store.FailOnCalls = true;
        Assert.False(await plain.FetchAsync(action, ct));
        Assert.False(plain.Writes);
        await plain.StoreAsync(action, ct);
        Assert.NotEmpty(warnings);
    }
}

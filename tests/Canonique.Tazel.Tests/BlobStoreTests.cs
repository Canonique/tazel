// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Cache;
using Canonique.Tazel.Dsl;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Module.Prelude;
using Canonique.Tazel.Reapi;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>Remote caches in S3 and Redis (Remote.md §11).</summary>
public sealed class BlobStoreTests
{
    private sealed class Memory : IBlobs
    {
        public ConcurrentDictionary<string, byte[]> Blobs { get; } = new(StringComparer.Ordinal);

        public Exception? Fail { get; set; }

        public Task<byte[]?> GetAsync(string name, CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            return Fail is { } fail ? Task.FromException<byte[]?>(fail) : Task.FromResult(Blobs.TryGetValue(name, out var bytes) ? bytes : null);
        }

        public Task<bool> ExistsAsync(string name, CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            return Task.FromResult(Blobs.ContainsKey(name));
        }

        public Task PutAsync(string name, byte[] bytes, CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            Blobs[name] = bytes;
            return Task.CompletedTask;
        }

        public void Dispose()
        {
            // The blobs live in this object alone; there is nothing to let go of.
        }
    }

    private static Digest Of(string text) => Digest.Of(Encoding.UTF8.GetBytes(text));

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ResultsAndContentsGoUnderTheirNames()
    {
        var blobs = new Memory();
        using var store = new BlobStore(blobs, "s3://bucket", '/', "team/");
        var content = Of("hello");
        await store.PutContentAsync(content, "hello"u8.ToArray(), Cancel);
        await store.PutActionAsync(Of("action"), [1, 2, 3], Cancel);
        Assert.Equal([$"team/ac/{Of("action").Hash}", $"team/cas/{content.Hash}"], blobs.Blobs.Keys.Order(StringComparer.Ordinal));

        Assert.True(await store.HasContentAsync(content, Cancel));
        Assert.False(await store.HasContentAsync(Of("other"), Cancel));
        Assert.Equal("hello"u8.ToArray(), await store.GetContentAsync(content, Cancel));
        Assert.Equal([1, 2, 3], await store.GetActionAsync(Of("action"), Cancel));
        Assert.Null(await store.GetActionAsync(Of("none"), Cancel));
        using var destination = new MemoryStream();
        Assert.True(await store.GetContentAsync(content, destination, Cancel));
        Assert.Equal("hello"u8.ToArray(), destination.ToArray());
        Assert.False(await store.GetContentAsync(Of("none"), destination, Cancel));
        Assert.False(store.UsesActionDigests);
        Assert.Equal("s3://bucket", store.Host);
    }

    [Fact]
    public async Task RedisKeepsNoBlobLargerThanItsLimitAndSaysSoOnce()
    {
        var blobs = new Memory();
        var said = new List<string>();
        using var store = new BlobStore(blobs, "cache.local", ':', maxBlobSize: 4, said: said.Add);
        await store.PutContentAsync(Of("a"), [1, 2, 3, 4], Cancel);
        await store.PutContentAsync(Of("b"), [1, 2, 3, 4, 5], Cancel);
        using var file = new TemporaryModule().Write("big", "123456");
        await store.PutContentAsync(Of("c"), Path.Combine(file.Root, "big"), Cancel);
        Assert.Equal([$"cas:{Of("a").Hash}"], blobs.Blobs.Keys);
        Assert.Contains("keeps blobs up to 4 bytes (MaxBlobSize)", Assert.Single(said), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TroubleWithTheStoreIsCacheTrouble()
    {
        var blobs = new Memory { Fail = new StackExchange.Redis.RedisException("no server") };
        using var store = new BlobStore(blobs, "cache.local", ':');
        var error = await Assert.ThrowsAsync<RemoteCacheException>(() => store.GetActionAsync(Of("x"), Cancel));
        Assert.Equal("cache.local: no server", error.Message);
    }

    [Theory]
    [InlineData("s3://bucket/team", null)]
    [InlineData("redis://cache.local:6379", null)]
    [InlineData("rediss://cache.example.com", null)]
    [InlineData("s3://", "is not an https://")]
    [InlineData("redis://cache.local/2", "is redis://host:port")]
    [InlineData("redis://user:pass@cache.local", "is redis://host:port")]
    public void TheirAddressesAreChecked(string url, string? message)
    {
        if (message is null)
        {
            Assert.Equal(url, Remote.From(url, new RemoteSettings()).Url.OriginalString);
        }
        else
        {
            Assert.Contains(message, Assert.Throws<DslException>(() => Remote.From(url, new RemoteSettings())).Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TheirSettingsAreChecked()
    {
        void Refused(string url, RemoteSettings settings, string message) =>
            Assert.Contains(message, Assert.Throws<DslException>(() => Remote.From(url, settings)).Message, StringComparison.Ordinal);

        Refused("s3://bucket", new RemoteSettings { Token = "t" }, "signs in with the AWS chain");
        Refused("s3://bucket", new RemoteSettings { Endpoint = "http://minio.example.com" }, "is an https:// URL");
        Refused("s3://bucket", new RemoteSettings { TimeToLive = TimeSpan.FromHours(1) }, "are for a redis://");
        Refused("redis://cache.local", new RemoteSettings { Token = "secret" }, "use rediss://");
        Refused("rediss://cache.local", new RemoteSettings { TimeToLive = TimeSpan.Zero }, "at least one second");
        Refused("rediss://cache.local", new RemoteSettings { MaxBlobSize = 1L.Gibibytes() }, "from 1 byte to 512 MiB");
        Refused("https://cache.example.com", new RemoteSettings { Region = "eu-west-1" }, "are for an s3:// cache");
        Refused("redis://cache.local/0", new RemoteSettings(), "is redis://host:port or rediss://host:port; a password goes in Token");
        Refused("rediss://me@cache.local", new RemoteSettings(), "a password goes in Token");
        Refused("rediss://cache.local", new RemoteSettings { ClientCertificate = "c", ClientKey = "k" }, "takes no client certificate");
        Refused("rediss://cache.local", new RemoteSettings { MaxBlobSize = 0L.Bytes() }, "from 1 byte to 512 MiB");
        Refused("s3://bucket", new RemoteSettings { Endpoint = "minio" }, "is an https:// URL");
        Refused("grpcs://reapi.example.com/instance", new RemoteSettings(), "the REAPI instance name goes in Instance");
        Refused("grpcs://reapi.example.com", new RemoteSettings { ClientCertificate = "c" }, "needs both ClientCertificate and ClientKey, or neither");
        Refused("grpc://reapi.example.com", new RemoteSettings { Token = "t" }, "has no TLS, so a Token or a client certificate would travel in the clear");

        Assert.NotNull(Remote.From("s3://bucket", new RemoteSettings { Region = "eu-central-1", Endpoint = "http://127.0.0.1:9000" }));
        Assert.NotNull(Remote.From("rediss://cache.local", new RemoteSettings { Token = "secret", TimeToLive = TimeSpan.FromDays(7) }));
    }

    // Against real servers when they are given: TAZEL_TEST_REDIS=redis://127.0.0.1:16379, TAZEL_TEST_S3=http://127.0.0.1:19090.
    [Fact]
    public async Task ARealRedisKeepsAndExpiresBlobs()
    {
        var address = Environment.GetEnvironmentVariable("TAZEL_TEST_REDIS");
        Assert.SkipWhen(address is null, "TAZEL_TEST_REDIS names no Redis server");
        var said = new List<string>();
        using var store = RemoteServices.OpenStore(
            Remote.From(address!, new RemoteSettings { TimeToLive = TimeSpan.FromSeconds(60), MaxBlobSize = 8L.Bytes() }), said: said.Add);
        var content = Of(Guid.NewGuid().ToString());
        await store.PutContentAsync(content, "12345678"u8.ToArray(), Cancel);
        Assert.True(await store.HasContentAsync(content, Cancel));
        Assert.Equal("12345678"u8.ToArray(), await store.GetContentAsync(content, Cancel));
        await store.PutContentAsync(Of(Guid.NewGuid().ToString()), "123456789"u8.ToArray(), Cancel);
        Assert.Contains(said, line => line.Contains("without TLS", StringComparison.Ordinal));
        Assert.Contains(said, line => line.Contains("MaxBlobSize", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARealS3BucketKeepsBlobs()
    {
        var endpoint = Environment.GetEnvironmentVariable("TAZEL_TEST_S3");
        Assert.SkipWhen(endpoint is null, "TAZEL_TEST_S3 names no S3 endpoint");
        Environment.SetEnvironmentVariable("AWS_ACCESS_KEY_ID", Environment.GetEnvironmentVariable("AWS_ACCESS_KEY_ID") ?? "test");
        Environment.SetEnvironmentVariable("AWS_SECRET_ACCESS_KEY", Environment.GetEnvironmentVariable("AWS_SECRET_ACCESS_KEY") ?? "test");
        using var store = RemoteServices.OpenStore(
            Remote.From("s3://tazel-test/run", new RemoteSettings { Region = "us-east-1", Endpoint = endpoint }));
        var content = Of(Guid.NewGuid().ToString());
        Assert.False(await store.HasContentAsync(content, Cancel));
        Assert.Null(await store.GetContentAsync(content, Cancel));
        await store.PutContentAsync(content, "hello s3"u8.ToArray(), Cancel);
        Assert.True(await store.HasContentAsync(content, Cancel));
        Assert.Equal("hello s3"u8.ToArray(), await store.GetContentAsync(content, Cancel));
        await store.PutActionAsync(content, [9, 8, 7], Cancel);
        Assert.Equal([9, 8, 7], await store.GetActionAsync(content, Cancel));
    }
}

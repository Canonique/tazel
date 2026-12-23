// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Canonique.Tazel.Reapi;
using StackExchange.Redis;

namespace Canonique.Tazel.Cache;

/// <summary>What a cache of blobs under names needs: an S3 bucket or a Redis server, behind one seam for tests.</summary>
internal interface IBlobs : IDisposable
{
    /// <summary>The bytes under <paramref name="name"/>, or null when there are none.</summary>
    Task<byte[]?> GetAsync(string name, CancellationToken cancel);

    /// <summary>Whether something is under <paramref name="name"/>.</summary>
    Task<bool> ExistsAsync(string name, CancellationToken cancel);

    /// <summary>Puts <paramref name="bytes"/> under <paramref name="name"/>.</summary>
    Task PutAsync(string name, byte[] bytes, CancellationToken cancel);
}

/// <summary>
/// A remote cache of blobs under names (Remote.md §11): results under <c>ac</c>, contents under <c>cas</c>, as in the
/// HTTP cache, so results are signed and sealed above it exactly as there. What it reads is checked by the layer above,
/// which hashes every content.
/// </summary>
internal sealed class BlobStore(IBlobs blobs, string host, char separator, string prefix = "", long? maxBlobSize = null,
    Action<string>? said = null, TimeSpan? timeout = null) : IRemoteStore
{
    private int _saidTooLarge;

    /// <summary>The time limit of one call, its retries included. The AWS SDK has none of its own.</summary>
    internal TimeSpan Limit { get; } = timeout ?? TimeSpan.FromMinutes(5);

    public string Host => host;

    public bool UsesActionDigests => false;

    private string Name(string kind, string hash) => $"{prefix}{kind}{separator}{hash}";

    public Task<byte[]?> GetActionAsync(Digest key, CancellationToken cancel) =>
        Guard(limited => blobs.GetAsync(Name("ac", key.Hash), limited), cancel);

    public Task PutActionAsync(Digest key, byte[] message, CancellationToken cancel) => PutAsync(Name("ac", key.Hash), message, cancel);

    public Task<bool> HasContentAsync(Digest content, CancellationToken cancel) =>
        Guard(limited => blobs.ExistsAsync(Name("cas", content.Hash), limited), cancel);

    public async Task<bool> GetContentAsync(Digest content, Stream destination, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (await GetContentAsync(content, cancel).ConfigureAwait(false) is not { } bytes)
        {
            return false;
        }

        await destination.WriteAsync(bytes, cancel).ConfigureAwait(false);
        return true;
    }

    public Task<byte[]?> GetContentAsync(Digest content, CancellationToken cancel) =>
        Guard(limited => blobs.GetAsync(Name("cas", content.Hash), limited), cancel);

    public async Task PutContentAsync(Digest content, string path, CancellationToken cancel)
    {
        // A blob Redis would not take is not even read from the disk.
        if (maxBlobSize is { } max && new FileInfo(path).Length > max)
        {
            TooLarge(content.Hash, new FileInfo(path).Length);
            return;
        }

        await PutAsync(Name("cas", content.Hash), await File.ReadAllBytesAsync(path, cancel).ConfigureAwait(false), cancel).ConfigureAwait(false);
    }

    public Task PutContentAsync(Digest content, byte[] bytes, CancellationToken cancel) => PutAsync(Name("cas", content.Hash), bytes, cancel);

    public void Dispose() => blobs.Dispose();

    private Task PutAsync(string name, byte[] bytes, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (maxBlobSize is { } max && bytes.Length > max)
        {
            TooLarge(name, bytes.Length);
            return Task.CompletedTask;
        }

        return Guard(async limited =>
        {
            await blobs.PutAsync(name, bytes, limited).ConfigureAwait(false);
            return true;
        }, cancel);
    }

    private void TooLarge(string name, long length)
    {
        if (Interlocked.Exchange(ref _saidTooLarge, 1) == 0)
        {
            said?.Invoke($"{host} keeps blobs up to {maxBlobSize} bytes (MaxBlobSize), so {name} ({length} bytes) and any other larger blob is not stored there");
        }
    }

    // Trouble with the store is cache trouble, which the build says once and goes on without the cache.
    private async Task<T> Guard<T>(Func<CancellationToken, Task<T>> call, CancellationToken cancel)
    {
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limited.CancelAfter(Limit);
        try
        {
            return await call(limited.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is AmazonServiceException or AmazonClientException or RedisException or HttpRequestException or TimeoutException)
        {
            throw new RemoteCacheException($"{host}: {error.Message}");
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            throw new RemoteCacheException($"{host}: no answer in {Limit.TotalSeconds:0.#} seconds");
        }
    }
}

/// <summary>An S3 bucket, or an S3-compatible store, through AWSSDK.S3; credentials from the AWS chain.</summary>
internal sealed class S3Blobs(IAmazonS3 client, string bucket, long maxObjectBytes = S3Blobs.DefaultMaxObjectBytes) : IBlobs
{
    internal const long DefaultMaxObjectBytes = 64L * 1024 * 1024;
    /// <summary>The client of the bucket of <paramref name="region"/> or at <paramref name="endpoint"/>.</summary>
    public static IAmazonS3 Client(string? region, string? endpoint, TimeSpan? timeout, int? maxConnections = null, Uri? proxy = null)
    {
        var config = new AmazonS3Config();
        if (maxConnections is { } most)
        {
            config.MaxConnectionsPerServer = most;
        }

        if (proxy is not null)
        {
            config.SetWebProxy(new WebProxy(proxy));
        }

        if (region is not null)
        {
            config.RegionEndpoint = Amazon.RegionEndpoint.GetBySystemName(region);
        }

        if (endpoint is not null)
        {
            // S3-compatible stores take the bucket in the path, not in the host name.
            config.ServiceURL = endpoint;
            config.ForcePathStyle = true;
            config.AuthenticationRegion = region ?? "us-east-1";
        }

        if (timeout is { } limit)
        {
            config.Timeout = limit;
        }

        return new AmazonS3Client(config);
    }

    public async Task<byte[]?> GetAsync(string name, CancellationToken cancel)
    {
        try
        {
            using var response = await client.GetObjectAsync(bucket, name, cancel).ConfigureAwait(false);
            if (response.ContentLength > maxObjectBytes || response.Headers.ContentLength > maxObjectBytes)
            {
                throw new RemoteCacheException($"S3 object {name} exceeded {maxObjectBytes} bytes");
            }

            using var bytes = new MemoryStream();
            var buffer = new byte[81920];
            long total = 0;
            while (true)
            {
                var read = await response.ResponseStream.ReadAsync(buffer, cancel).ConfigureAwait(false);
                if (read == 0)
                {
                    return bytes.ToArray();
                }

                total += read;
                if (total > maxObjectBytes)
                {
                    throw new RemoteCacheException($"S3 object {name} exceeded {maxObjectBytes} bytes");
                }

                await bytes.WriteAsync(buffer.AsMemory(0, read), cancel).ConfigureAwait(false);
            }
        }
        catch (AmazonS3Exception error) when (error.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<bool> ExistsAsync(string name, CancellationToken cancel)
    {
        try
        {
            await client.GetObjectMetadataAsync(bucket, name, cancel).ConfigureAwait(false);
            return true;
        }
        catch (AmazonS3Exception error) when (error.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    public async Task PutAsync(string name, byte[] bytes, CancellationToken cancel)
    {
        using var body = new MemoryStream(bytes, writable: false);
        await client.PutObjectAsync(new PutObjectRequest
        {
            BucketName = bucket,
            Key = name,
            InputStream = body,
            ContentType = "application/octet-stream",
        }, cancel).ConfigureAwait(false);
    }

    public void Dispose() => client.Dispose();
}

/// <summary>A Redis server through StackExchange.Redis: one string per blob, with an optional time to live.</summary>
internal sealed class RedisBlobs(IConnectionMultiplexer connection, TimeSpan? timeToLive) : IBlobs
{
    /// <summary>The connection to <paramref name="address"/>: TLS for <c>rediss://</c>, a password from the Token.</summary>
    public static IConnectionMultiplexer Connect(Uri address, string? password, TimeSpan? timeout)
    {
        ArgumentNullException.ThrowIfNull(address);
        var options = new ConfigurationOptions
        {
            Ssl = address.Scheme == "rediss",
            Password = password,
            AbortOnConnectFail = false,
            ConnectTimeout = (int)(timeout ?? TimeSpan.FromSeconds(10)).TotalMilliseconds,
            SyncTimeout = (int)(timeout ?? TimeSpan.FromSeconds(60)).TotalMilliseconds,
            AsyncTimeout = (int)(timeout ?? TimeSpan.FromSeconds(60)).TotalMilliseconds,
        };
        options.EndPoints.Add(address.Host, address.Port > 0 ? address.Port : 6379);
        return ConnectionMultiplexer.Connect(options);
    }

    private IDatabase Database => connection.GetDatabase();

    public async Task<byte[]?> GetAsync(string name, CancellationToken cancel)
    {
        var value = await Database.StringGetAsync(name).WaitAsync(cancel).ConfigureAwait(false);
        return value.IsNull ? null : (byte[]?)value;
    }

    public Task<bool> ExistsAsync(string name, CancellationToken cancel) => Database.KeyExistsAsync(name).WaitAsync(cancel);

    public Task PutAsync(string name, byte[] bytes, CancellationToken cancel) =>
        (timeToLive is { } ttl ? Database.StringSetAsync(name, bytes, ttl) : Database.StringSetAsync(name, bytes)).WaitAsync(cancel);

    public void Dispose() => connection.Dispose();
}

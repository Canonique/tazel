// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Progmasoft.Tazel.Reapi;

namespace Progmasoft.Tazel.Cache;

/// <summary>
/// The HTTP side of a remote cache, as Bazel's HTTP caching protocol lays it out and bazel-remote serves it: action
/// results at <c>/ac/&lt;sha256&gt;</c> and file contents at <c>/cas/&lt;sha256&gt;</c>, read with GET and HEAD and written
/// with PUT.
/// </summary>
/// <remarks>
/// Requests ask for HTTP/2 and fall back to HTTP/1.1 when the server does not offer it in ALPN, so one TLS connection
/// carries many requests at once. A plain <c>http://</c> loopback cache, as in tests, stays on HTTP/1.1, since HTTP/2
/// without TLS is never tried.
/// </remarks>
internal sealed class RemoteCache : IRemoteStore
{
    private readonly HttpClient _http;
    private readonly string _base;

    /// <summary>
    /// The cache at <paramref name="address"/>. A <paramref name="token"/> that starts with <c>Basic </c> or
    /// <c>Bearer </c> is sent as it is in <c>Authorization</c>; any other is sent as a bearer token.
    /// </summary>
    public RemoteCache(Uri address, string? token, HttpMessageHandler? handler = null,
        IReadOnlyList<(string Name, string Value)>? headers = null, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.Scheme != Uri.UriSchemeHttps && !address.IsLoopback)
        {
            throw new ArgumentException($"a remote cache is reached over https only, not {address}", nameof(address));
        }

        Address = address;
        _base = address.ToString().TrimEnd('/');
        // More connections open only when a server's limit of concurrent streams is reached on the first one.
        // Redirects are disabled so custom headers and bearer tokens cannot be forwarded to another host.
        SocketsHttpHandler? ownedHandler = handler is null
            ? new SocketsHttpHandler { EnableMultipleHttp2Connections = true, AllowAutoRedirect = false }
            : null;
        try
        {
            _http = new HttpClient(ownedHandler ?? handler!)
            {
                Timeout = timeout ?? TimeSpan.FromMinutes(5),
                DefaultRequestVersion = HttpVersion.Version20,
                DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            };
            ownedHandler = null;
        }
        finally
        {
            ownedHandler?.Dispose();
        }
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"tazel/{Cli.Commands.TazelVersion.ToString(3)}");
        foreach (var (name, value) in headers ?? [])
        {
            _http.DefaultRequestHeaders.Add(name, value);
        }

        if (token is { Length: > 0 })
        {
            _http.DefaultRequestHeaders.Authorization = token.StartsWith("Basic ", StringComparison.Ordinal) ||
                token.StartsWith("Bearer ", StringComparison.Ordinal)
                    ? AuthenticationHeaderValue.Parse(token)
                    : new AuthenticationHeaderValue("Bearer", token);
        }
    }

    internal const long DefaultMaxActionBytes = 16L * 1024 * 1024;
    internal const long DefaultMaxContentBytes = 2L * 1024 * 1024 * 1024;

    public Uri Address { get; }

    /// <summary>The action result stored under <paramref name="key"/>, or null when there is none.</summary>
    public Task<byte[]?> GetActionAsync(string key, CancellationToken cancel) => GetAsync($"ac/{key}", DefaultMaxActionBytes, cancel);

    /// <summary>Stores <paramref name="message"/> as the action result of <paramref name="key"/>.</summary>
    public async Task PutActionAsync(string key, byte[] message, CancellationToken cancel)
    {
        using var content = new ByteArrayContent(message);
        await PutAsync($"ac/{key}", content, cancel).ConfigureAwait(false);
    }

    /// <summary>Whether the cache holds the content <paramref name="hash"/>.</summary>
    public async Task<bool> HasContentAsync(string hash, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Head, $"{_base}/cas/{hash}")
        {
            Version = _http.DefaultRequestVersion,
            VersionPolicy = _http.DefaultVersionPolicy,
        };
        using var response = await _http.SendAsync(request, cancel).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }

        Check(response, "HEAD", $"cas/{hash}");
        return true;
    }

    /// <summary>Writes the content <paramref name="hash"/> to <paramref name="destination"/>; false when there is none.</summary>
    public Task<bool> GetContentAsync(string hash, Stream destination, CancellationToken cancel) =>
        GetContentAsync(hash, destination, DefaultMaxContentBytes, cancel);

    internal async Task<bool> GetContentAsync(string hash, Stream destination, long maxBytes, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(destination);
        using var response = await _http.GetAsync(new Uri($"{_base}/cas/{hash}"), HttpCompletionOption.ResponseHeadersRead, cancel)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }

        Check(response, "GET", $"cas/{hash}");
        if (response.Content.Headers.ContentLength is { } declared && declared > maxBytes)
        {
            throw new RemoteCacheException($"{Address}: GET cas/{hash} exceeded {maxBytes} bytes");
        }

        var source = await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false);
        await using (source.ConfigureAwait(false))
        {
            await CopyBoundedAsync(source, destination, maxBytes, $"GET cas/{hash}", cancel).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>Stores the file <paramref name="path"/> as the content <paramref name="hash"/>.</summary>
    public async Task PutContentAsync(string hash, string path, CancellationToken cancel)
    {
        var stream = File.OpenRead(path);
        await using (stream.ConfigureAwait(false))
        {
            using var content = new StreamContent(stream);
            await PutAsync($"cas/{hash}", content, cancel).ConfigureAwait(false);
        }
    }

    /// <summary>Stores <paramref name="bytes"/> as the content <paramref name="hash"/>.</summary>
    public async Task PutContentAsync(string hash, byte[] bytes, CancellationToken cancel)
    {
        using var content = new ByteArrayContent(bytes);
        await PutAsync($"cas/{hash}", content, cancel).ConfigureAwait(false);
    }

    /// <summary>The content <paramref name="hash"/>, or null when there is none; for small contents only.</summary>
    public Task<byte[]?> GetContentAsync(string hash, CancellationToken cancel) => GetAsync($"cas/{hash}", DefaultMaxActionBytes, cancel);

    public void Dispose() => _http.Dispose();

    string IRemoteStore.Host => Address.Host;

    bool IRemoteStore.UsesActionDigests => false;

    Task<byte[]?> IRemoteStore.GetActionAsync(Digest key, CancellationToken cancel) => GetActionAsync(key.Hash, cancel);

    Task IRemoteStore.PutActionAsync(Digest key, byte[] message, CancellationToken cancel) => PutActionAsync(key.Hash, message, cancel);

    Task<bool> IRemoteStore.HasContentAsync(Digest content, CancellationToken cancel) => HasContentAsync(content.Hash, cancel);

    Task<bool> IRemoteStore.GetContentAsync(Digest content, Stream destination, CancellationToken cancel) =>
        GetContentAsync(content.Hash, destination, content.Size > 0 ? content.Size : DefaultMaxContentBytes, cancel);

    Task<byte[]?> IRemoteStore.GetContentAsync(Digest content, CancellationToken cancel) => GetContentAsync(content.Hash, cancel);

    Task IRemoteStore.PutContentAsync(Digest content, string path, CancellationToken cancel) =>
        PutContentAsync(content.Hash, path, cancel);

    Task IRemoteStore.PutContentAsync(Digest content, byte[] bytes, CancellationToken cancel) =>
        PutContentAsync(content.Hash, bytes, cancel);

    private async Task<byte[]?> GetAsync(string path, long maxBytes, CancellationToken cancel)
    {
        using var response = await _http.GetAsync(new Uri($"{_base}/{path}"), HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        Check(response, "GET", path);
        if (response.Content.Headers.ContentLength is { } declared && declared > maxBytes)
        {
            throw new RemoteCacheException($"{Address}: GET {path} exceeded {maxBytes} bytes");
        }

        var source = await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false);
        await using (source.ConfigureAwait(false))
        {
            using var buffer = new MemoryStream();
            await CopyBoundedAsync(source, buffer, maxBytes, $"GET {path}", cancel).ConfigureAwait(false);
            return buffer.ToArray();
        }
    }

    private async Task CopyBoundedAsync(Stream source, Stream destination, long maxBytes, string operation, CancellationToken cancel)
    {
        var buffer = new byte[81920];
        long total = 0;
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancel).ConfigureAwait(false);
            if (read == 0)
            {
                return;
            }

            total += read;
            if (total > maxBytes)
            {
                throw new RemoteCacheException($"{Address}: {operation} exceeded {maxBytes} bytes");
            }

            await destination.WriteAsync(buffer.AsMemory(0, read), cancel).ConfigureAwait(false);
        }
    }

    private async Task PutAsync(string path, HttpContent content, CancellationToken cancel)
    {
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var response = await _http.PutAsync(new Uri($"{_base}/{path}"), content, cancel).ConfigureAwait(false);
        Check(response, "PUT", path);
    }

    private void Check(HttpResponseMessage response, string method, string path)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new RemoteCacheException(
                $"{method} {Address.Host}/{path} answered {(int)response.StatusCode} {response.ReasonPhrase}");
        }
    }
}

/// <summary>A key of the remote cache in MODULE.csx cannot be read.</summary>
public sealed class CacheKeyException(string message) : Exception(message);

/// <summary>A remote cache answered with an error or could not be reached.</summary>
public sealed class RemoteCacheException(string message) : Exception(message);

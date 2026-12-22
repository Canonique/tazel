// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Reapi;

namespace Canonique.Tazel.Cache;

/// <summary>
/// Where <see cref="RemoteActions"/> keeps results: an action cache of <c>ActionResult</c> messages and a store of
/// contents by SHA-256, over Bazel's HTTP protocol (<see cref="RemoteCache"/>) or the Remote Execution API
/// (<see cref="ReapiStore"/>).
/// </summary>
internal interface IRemoteStore : IDisposable
{
    /// <summary>The host of the cache, or the path of its socket, for messages.</summary>
    string Host { get; }

    /// <summary>
    /// Whether results are kept under the digest of their REAPI <c>Action</c> (<see cref="ReapiActions"/>) rather than
    /// under the key Tazel writes for the HTTP cache.
    /// </summary>
    bool UsesActionDigests { get; }

    /// <summary>The action result stored under <paramref name="key"/>, or null when there is none.</summary>
    Task<byte[]?> GetActionAsync(Digest key, CancellationToken cancel);

    /// <summary>Stores <paramref name="message"/> as the action result of <paramref name="key"/>.</summary>
    Task PutActionAsync(Digest key, byte[] message, CancellationToken cancel);

    /// <summary>Whether the cache holds <paramref name="content"/>.</summary>
    Task<bool> HasContentAsync(Digest content, CancellationToken cancel);

    /// <summary>Writes <paramref name="content"/> to <paramref name="destination"/>; false when there is none.</summary>
    Task<bool> GetContentAsync(Digest content, Stream destination, CancellationToken cancel);

    /// <summary>The bytes of <paramref name="content"/>, or null when there is none; for small contents only.</summary>
    Task<byte[]?> GetContentAsync(Digest content, CancellationToken cancel);

    /// <summary>Stores the file <paramref name="path"/> as <paramref name="content"/>.</summary>
    Task PutContentAsync(Digest content, string path, CancellationToken cancel);

    /// <summary>Stores <paramref name="bytes"/> as <paramref name="content"/>.</summary>
    Task PutContentAsync(Digest content, byte[] bytes, CancellationToken cancel);
}

/// <summary>
/// A remote cache that speaks the Remote Execution API v2 (Remote.md §1, phase 1): results in its <c>ActionCache</c>
/// under the digest of their <c>Action</c>, contents in its CAS. Results keep the files Tazel adds over HTTP, the
/// signature and the discovered inputs, since an <c>ActionResult</c> is a list of files to any server.
/// </summary>
/// <remarks>
/// The first request asks the server's capabilities: a cache that does not take SHA-256 is refused, and one that does
/// not let clients write its action cache refuses a write. Either is cache trouble, said once by
/// <see cref="RemoteActions"/>, and the build goes on without the cache.
/// </remarks>
internal sealed class ReapiStore(ReapiClient client) : IRemoteStore
{
    public string Host => client.Host;

    public bool UsesActionDigests => true;

    /// <summary>The client, which remote execution shares when the cache and the executor are one server.</summary>
    public ReapiClient Client => client;

    public async Task<byte[]?> GetActionAsync(Digest key, CancellationToken cancel)
    {
        await CheckAsync(write: false, cancel).ConfigureAwait(false);
        return await client.GetActionResultAsync(key, cancel).ConfigureAwait(false);
    }

    public async Task PutActionAsync(Digest key, byte[] message, CancellationToken cancel)
    {
        await CheckAsync(write: true, cancel).ConfigureAwait(false);
        await client.UpdateActionResultAsync(key, message, cancel).ConfigureAwait(false);
    }

    public async Task<bool> HasContentAsync(Digest content, CancellationToken cancel)
    {
        await CheckAsync(write: false, cancel).ConfigureAwait(false);
        return !(await client.FindMissingAsync([content], cancel).ConfigureAwait(false)).Contains(content);
    }

    public async Task<bool> GetContentAsync(Digest content, Stream destination, CancellationToken cancel)
    {
        await CheckAsync(write: false, cancel).ConfigureAwait(false);
        return await client.ReadAsync(content, destination, cancel).ConfigureAwait(false);
    }

    public async Task<byte[]?> GetContentAsync(Digest content, CancellationToken cancel)
    {
        await CheckAsync(write: false, cancel).ConfigureAwait(false);
        return await client.ReadAsync(content, cancel).ConfigureAwait(false);
    }

    public async Task PutContentAsync(Digest content, string path, CancellationToken cancel)
    {
        await CheckAsync(write: false, cancel).ConfigureAwait(false);
        await client.UploadAsync([new Blob(content, null, path)], cancel).ConfigureAwait(false);
    }

    public async Task PutContentAsync(Digest content, byte[] bytes, CancellationToken cancel)
    {
        await CheckAsync(write: false, cancel).ConfigureAwait(false);
        await client.UploadAsync([new Blob(content, bytes, null)], cancel).ConfigureAwait(false);
    }

    public void Dispose() => client.Dispose();

    private async Task CheckAsync(bool write, CancellationToken cancel)
    {
        var capabilities = await client.CapabilitiesAsync(cancel).ConfigureAwait(false);
        if (!capabilities.HasCache || !capabilities.CacheTakesSha256)
        {
            throw new RemoteCacheException($"the REAPI server at {client.Host} has no cache that takes SHA-256 digests");
        }

        if (write && !capabilities.UpdateEnabled)
        {
            throw new RemoteCacheException($"the REAPI server at {client.Host} does not let clients write its action cache");
        }
    }
}

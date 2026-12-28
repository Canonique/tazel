// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Canonique.Tazel.Dsl.Module.Prelude;
using Canonique.Tazel.Reapi;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Cache;

/// <summary>Opens the remote cache and the remote executor a <see cref="Remote"/> of MODULE.csx names.</summary>
internal static class RemoteServices
{
    /// <summary>
    /// The cache at <paramref name="remote"/>: Bazel's HTTP cache for <c>https://</c> and <c>http://</c>, a REAPI cache for
    /// <c>grpcs://</c>, <c>grpc://</c> and <c>grpc+unix://</c>.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "ReapiStore takes ownership of ReapiClient and disposes it.")]
    public static IRemoteStore OpenStore(Remote remote, RemoteOptions? options = null, Action<string>? said = null)
    {
        ArgumentNullException.ThrowIfNull(remote);
        Network.Check($"the remote at {remote.Url}");
        options ??= RemoteOptions.None;
        if (GrpcChannel.IsGrpc(remote.Url))
        {
            return new ReapiStore(OpenReapi(remote, options.CacheHeaders, options.Timeout, options));
        }

        if (remote.Url.Scheme == "s3")
        {
            return OpenS3(remote, options);
        }

        if (remote.Url.Scheme is "redis" or "rediss")
        {
            return OpenRedis(remote, options, said);
        }

        var certificate = ClientCertificateOf(remote.Settings);
        var custom = certificate is not null || options.MaxConnections is not null || options.Proxy is not null;
        var handler = custom ? GrpcChannel.MakeHandler(null, certificate, options.MaxConnections, options.Proxy) : null;
        try
        {
            var cache = new RemoteCache(remote.Url, remote.Settings.Token, handler, options.CacheHeaders, options.Timeout);
            handler = null;
            return cache;
        }
        finally
        {
            handler?.Dispose();
        }
    }

    // s3://bucket/prefix: the prefix, if any, ends with a slash before ac/ and cas/.
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "S3Blobs and BlobStore take ownership of the client and dispose it.")]
    private static BlobStore OpenS3(Remote remote, RemoteOptions options)
    {
        if (options.Proxy is { Scheme: "unix" })
        {
            throw new Project.ProjectException("--remote-proxy unix:/path is for REAPI and HTTP caches; an s3:// cache takes an http:// proxy");
        }

        var settings = remote.Settings;
        var prefix = remote.Url.AbsolutePath.Trim('/');
        var blobs = new S3Blobs(
            S3Blobs.Client(settings.Region, settings.Endpoint, options.Timeout, options.MaxConnections, options.Proxy),
            remote.Url.Host);
        try
        {
            var store = new BlobStore(blobs, $"s3://{remote.Url.Host}", '/', prefix.Length == 0 ? "" : prefix + "/",
                timeout: options.Timeout);
            blobs = null;
            return store;
        }
        finally
        {
            blobs?.Dispose();
        }
    }

    private static BlobStore OpenRedis(Remote remote, RemoteOptions options, Action<string>? said)
    {
        if (remote.Url.Scheme == "redis")
        {
            said?.Invoke($"{remote.Url} carries the cache without TLS: use it on a network you trust, or rediss://");
        }

        var settings = remote.Settings;
        var blobs = new RedisBlobs(RedisBlobs.Connect(remote.Url, settings.Token, options.Timeout), settings.TimeToLive);
        try
        {
            var store = new BlobStore(blobs, remote.Url.Host, ':', maxBlobSize: settings.MaxBlobSize?.Bytes ?? DefaultMaxBlobSize, said: said,
                timeout: options.Timeout);
            blobs = null;
            return store;
        }
        finally
        {
            blobs?.Dispose();
        }
    }

    /// <summary>The largest blob a Redis cache stores without a MaxBlobSize of its own: 4 MiB, since Redis is memory.</summary>
    public const long DefaultMaxBlobSize = 4L * 1024 * 1024;

    /// <summary>The REAPI client of <paramref name="remote"/>, which must be a gRPC address.</summary>
    public static ReapiClient OpenReapi(Remote remote) => OpenReapi(remote, [], null, null);

    /// <summary>The REAPI client of <paramref name="remote"/>, with extra headers and a time limit for each call.</summary>
    public static ReapiClient OpenReapi(
        Remote remote, IReadOnlyList<(string Name, string Value)> headers, TimeSpan? timeout, RemoteOptions? options)
    {
        ArgumentNullException.ThrowIfNull(remote);
        Network.Check($"the remote at {remote.Url}");
        if (!GrpcChannel.IsGrpc(remote.Url))
        {
            throw new Project.ProjectException(
                $"remote execution speaks the Remote Execution API, at a grpcs://, grpc:// or grpc+unix:// address, not {remote.Url}");
        }

        return new ReapiClient(GrpcChannel.For(remote.Url, remote.Settings.Token, ClientCertificateOf(remote.Settings),
            extraHeaders: headers, callTimeout: timeout, maxConnections: options?.MaxConnections, proxy: options?.Proxy), remote.Settings.Instance)
        {
            Compression = options?.CacheCompression ?? true,
        };
    }

    /// <summary>
    /// The settings of a remote given on the command line in place of <paramref name="module"/>'s: its keys and its
    /// choice to read and write stay, and its credentials stay only for the same scheme, host and port, so a token is
    /// never sent to a server it was not meant for.
    /// </summary>
    public static RemoteSettings Retarget(Uri address, Remote? module)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (module is null)
        {
            return new RemoteSettings();
        }

        var settings = module.Settings;
        var same = Uri.Compare(address, module.Url, UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.Unescaped,
            StringComparison.OrdinalIgnoreCase) == 0;
        return new RemoteSettings
        {
            Read = settings.Read,
            Write = settings.Write,
            Token = same ? settings.Token : null,
            PublicKey = settings.PublicKey,
            SigningKey = settings.SigningKey,
            EncryptionKey = settings.EncryptionKey,
            DecryptionKey = settings.DecryptionKey,
            Instance = settings.Instance,
            ClientCertificate = same ? settings.ClientCertificate : null,
            ClientKey = same ? settings.ClientKey : null,
            Region = address.Scheme == module.Url.Scheme ? settings.Region : null,
            Endpoint = same ? settings.Endpoint : null,
            TimeToLive = address.Scheme == module.Url.Scheme ? settings.TimeToLive : null,
            MaxBlobSize = address.Scheme == module.Url.Scheme ? settings.MaxBlobSize : null,
        };
    }

    /// <summary>The client certificate of <paramref name="settings"/> with its key, from their PEM files; null for none.</summary>
    private static X509Certificate2? ClientCertificateOf(RemoteSettings settings)
    {
        if (settings.ClientCertificate is not { } certificateFile || settings.ClientKey is not { } keyFile)
        {
            return null;
        }

        try
        {
            using var loaded = X509Certificate2.CreateFromPemFile(certificateFile, keyFile);
            // SChannel on Windows presents only a key it can find again, so the pair goes through PKCS#12 on every host.
            return X509CertificateLoader.LoadPkcs12(loaded.Export(X509ContentType.Pkcs12), null);
        }
        catch (Exception error) when (error is CryptographicException or System.IO.IOException or UnauthorizedAccessException)
        {
            throw new CacheKeyException($"the client certificate {certificateFile} with the key {keyFile} cannot be read: {error.Message}");
        }
    }
}

// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Cache;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Module.Prelude;
using Canonique.Tazel.Project;
using Xunit;

namespace Canonique.Tazel.Tests;

[Collection("environment")]
public sealed class RemoteServicesAndToolchainFetcherPass10BranchCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tazel-rstf10-cov-{Guid.NewGuid():N}");
    private static readonly Version TestVersion = new(0, 7, 0);

    public RemoteServicesAndToolchainFetcherPass10BranchCoverageTests()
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore transient cleanup locks on Windows.
        }
    }

    [Fact]
    public void RemoteServicesCoversOpenStoreOpenReapiRetargetAndClientCertificates()
    {
        // OpenStore with gRPC returns ReapiStore; OpenReapi with HTTP throws ProjectException
        using var grpcStore = RemoteServices.OpenStore(Remote.From("grpc://127.0.0.1:1", new()));
        Assert.IsType<ReapiStore>(grpcStore);
        Assert.Throws<ProjectException>(() => RemoteServices.OpenReapi(Remote.From("https://cache.example.com", new())));

        // Retarget: null module, same host (keeps token/cert), different host (strips token/cert)
        var emptyRetarget = RemoteServices.Retarget(new Uri("https://a.example.com"), null);
        Assert.Null(emptyRetarget.Token);

        var orig = Remote.From("https://cache.example.com/v1", new()
        {
            Read = true,
            Write = true,
            Token = "secret-tok",
            ClientCertificate = "cert.pem",
            ClientKey = "key.pem",
        });
        var same = RemoteServices.Retarget(new Uri("https://cache.example.com/v1"), orig);
        Assert.Equal("secret-tok", same.Token);
        Assert.Equal("cert.pem", same.ClientCertificate);
        Assert.Equal("key.pem", same.ClientKey);

        var diff = RemoteServices.Retarget(new Uri("https://other.example.com/v1"), orig);
        Assert.Null(diff.Token);
        Assert.Null(diff.ClientCertificate);
        Assert.Null(diff.ClientKey);
        Assert.True(diff.Write);

        // OpenStore with real self-signed PEM client certificate + key
        var certPath = Path.Combine(_root, "client.crt");
        var keyPath = Path.Combine(_root, "client.key");
        using (var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256))
        {
            var req = new CertificateRequest("CN=tazel-test", ecdsa, HashAlgorithmName.SHA256);
            using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
            File.WriteAllText(certPath, cert.ExportCertificatePem());
            File.WriteAllText(keyPath, ecdsa.ExportPkcs8PrivateKeyPem());
        }

        using var mtlsStore = RemoteServices.OpenStore(Remote.From("https://cache.example.com", new()
        {
            ClientCertificate = certPath,
            ClientKey = keyPath,
        }));
        Assert.IsType<RemoteCache>(mtlsStore);

        // Invalid PEM files throw CacheKeyException
        var badCert = Path.Combine(_root, "bad.crt");
        File.WriteAllText(badCert, "not-a-pem");
        Assert.Throws<CacheKeyException>(() => RemoteServices.OpenStore(Remote.From("https://cache.example.com", new()
        {
            ClientCertificate = badCert,
            ClientKey = keyPath,
        })));
    }

    [Fact]
    public async Task ToolchainFetcherCoversUnsupportedHostInvalidIndexUrlAndHttpError()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.Null(ToolchainFetcher.ZigHostKey(Platform.DragonFlyBSDAmd64));

        var dir = Path.Combine(_root, "tf");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "MODULE.csx"), """
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "demo", Name = "tf", Version = "1.0.0" });
            """);
        var ws = await Workspace.LoadAsync(dir, new BuildContext(BuildMode.Debug, Host.Platform), TestVersion);

        // Unsupported host platform
        await Assert.ThrowsAsync<ProjectException>(() =>
            ToolchainFetcher.FetchAsync(new ToolchainFetch(ToolchainKind.Zig, "0.15.2"), ws, Platform.DragonFlyBSDAmd64, TestVersion, ct));

        var oldIndex = Environment.GetEnvironmentVariable("TAZEL_ZIG_INDEX_URL");
        try
        {
            // Non-HTTPS non-loopback TAZEL_ZIG_INDEX_URL rejected
            Environment.SetEnvironmentVariable("TAZEL_ZIG_INDEX_URL", "http://example.com/index.json");
            await Assert.ThrowsAsync<ProjectException>(() =>
                ToolchainFetcher.FetchAsync(new ToolchainFetch(ToolchainKind.Zig, "0.15.2"), ws, Platform.LinuxAmd64, TestVersion, ct));

            // Loopback HTTP returning 404 rejected
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var cts = new CancellationTokenSource();
            var server = Task.Run(async () =>
            {
                try
                {
                    using var client = await listener.AcceptTcpClientAsync(cts.Token).ConfigureAwait(false);
                    using var stream = client.GetStream();
                    var buf = new byte[1024];
                    _ = await stream.ReadAsync(buf, cts.Token).ConfigureAwait(false);
                    await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Expected on shutdown.
                }
            }, ct);
            try
            {
                Environment.SetEnvironmentVariable("TAZEL_ZIG_INDEX_URL", $"http://127.0.0.1:{port}/index.json");
                await Assert.ThrowsAsync<ProjectException>(() =>
                    ToolchainFetcher.FetchAsync(new ToolchainFetch(ToolchainKind.Zig, "0.15.2"), ws, Platform.LinuxAmd64, TestVersion, ct));
            }
            finally
            {
                await cts.CancelAsync();
                listener.Stop();
                await server;
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("TAZEL_ZIG_INDEX_URL", oldIndex);
        }
    }
}

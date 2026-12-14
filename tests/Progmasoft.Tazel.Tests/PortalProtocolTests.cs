// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NuGet.Versioning;
using Progmasoft.Tazel.Portal.ModulesProtocol;
using Progmasoft.Tazel.Portal.PluginsProtocol;
using Xunit;

namespace Progmasoft.Tazel.Tests;

public sealed class PortalProtocolTests
{
    private static readonly Uri LoopbackRepo = new("http://127.0.0.1:18080/");
    private static readonly Uri LoopbackApi = new("http://127.0.0.1:18081/");

    [Fact]
    public void ModuleProtocolException_And_Validation_Cover_All_Rules()
    {
        var ex1 = new ModuleProtocolException();
        var ex2 = new ModuleProtocolException("msg");
        var ex3 = new ModuleProtocolException("msg", new InvalidOperationException("inner"));
        var ex4 = new ModuleProtocolException("forbidden", HttpStatusCode.Forbidden);
        Assert.NotNull(ex1);
        Assert.Equal("msg", ex2.Message);
        Assert.Equal("inner", ex3.InnerException?.Message);
        Assert.Equal(HttpStatusCode.Forbidden, ex4.StatusCode);

        ModuleProtocolValidation.ValidateGroup("com.example.sub_1");
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateGroup(""));
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateGroup("Com.Example"));

        ModuleProtocolValidation.ValidateName("greeter-1.0_a+b");
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateName(""));
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateName("."));
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateName(".."));
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateName("bad/name"));

        ModuleProtocolValidation.ValidateVersion("1.2.0");
        ModuleProtocolValidation.ValidateVersion("1.2.0-rc.1+abc");
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateVersion("not-a-version"));

        var validHash = Sha256Hex("hello");
        ModuleProtocolValidation.ValidateSha256(validHash, "test");
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateSha256(validHash.ToUpperInvariant(), "test"));
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateSha256("abcd", "test"));

        Assert.Equal("versions/1.0.0/manifest.json", ModuleProtocolValidation.ValidateRelativePath("./versions/x/../1.0.0/manifest.json", "p"));
        Assert.Equal("versions/1.0.0/a.tazel.tar.xz", ModuleProtocolValidation.ResolveContainedPath("versions/1.0.0", "a.tazel.tar.xz", "p"));
        Assert.Equal("a.tazel.tar.xz", ModuleProtocolValidation.ResolveContainedPath("", "a.tazel.tar.xz", "p"));
        Assert.Equal("a.tazel.tar.xz", ModuleProtocolValidation.ResolveContainedPath("/", "a.tazel.tar.xz", "p"));

        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateRelativePath("", "p"));
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateRelativePath("/abs", "p"));
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateRelativePath("a\\b", "p"));
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateRelativePath("a?b=1", "p"));
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateRelativePath("a#frag", "p"));
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateRelativePath("https://evil.test/a", "p"));
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateRelativePath("a:b", "p"));
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateRelativePath("../escape", "p"));
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateRelativePath("./.", "p"));

        Assert.Equal("com.example/dep/index.json", ModulesPortalClient.IndexPath("com.example", "dep"));
        Assert.Equal("index.json.sig", ModulesPortalClient.SignaturePath("index.json"));
    }

    [Fact]
    public void ModuleIndex_And_Manifest_Validation_Rejects_Invalid_Payloads_And_Selects_Highest()
    {
        var manifestHash = Sha256Hex("{}");
        var archiveHash = Sha256Hex("archive-bytes");
        var sbomHash = Sha256Hex("sbom-bytes");

        var validIndex = new ModuleIndex(
            ModuleProtocolConstants.IndexSchema,
            1,
            "com.example",
            "dep",
            [
                new ModuleIndexVersion("0.9.0", DateTimeOffset.UtcNow, Yanked: false, null, null, [new ModuleDependency("com.example", "other", "[1.0.0, 2.0.0)")], new ModuleManifestReference("versions/0.9.0/manifest.json", manifestHash)),
                new ModuleIndexVersion("1.0.0", DateTimeOffset.UtcNow, Yanked: true, DateTimeOffset.UtcNow, "broken", [], new ModuleManifestReference("versions/1.0.0/manifest.json", manifestHash)),
                new ModuleIndexVersion("2.0.0-rc.1", DateTimeOffset.UtcNow, Yanked: false, null, null, [], new ModuleManifestReference("versions/2.0.0-rc.1/manifest.json", manifestHash)),
            ]);

        ModuleProtocolValidation.ValidateIndex(validIndex, "com.example", "dep");
        Assert.Equal("0.9.0", ModuleProtocolValidation.SelectHighestVersion(validIndex)?.Version);

        var prereleaseOnly = validIndex with { Versions = [validIndex.Versions[1], validIndex.Versions[2]] };
        Assert.Equal("2.0.0-rc.1", ModuleProtocolValidation.SelectHighestVersion(prereleaseOnly)?.Version);

        var allYanked = validIndex with { Versions = [validIndex.Versions[1]] };
        Assert.Null(ModuleProtocolValidation.SelectHighestVersion(allYanked));

        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateIndex(validIndex with { SchemaVersion = 2 }, "com.example", "dep"));
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateIndex(validIndex with { Name = "wrong" }, "com.example", "dep"));
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateIndex(validIndex with { Versions = null! }, "com.example", "dep"));
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateIndex(validIndex with { Versions = [validIndex.Versions[0], validIndex.Versions[0]] }, "com.example", "dep"));
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateIndex(validIndex with { Versions = [validIndex.Versions[0] with { Manifest = null! }] }, "com.example", "dep"));
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateIndex(validIndex with { Versions = [validIndex.Versions[0] with { Dependencies = [new ModuleDependency("com.example", "other", "not-range")] }] }, "com.example", "dep"));

        var validManifest = CreateValidModuleManifest(archiveHash, 13, sbomHash, 10);
        ModuleProtocolValidation.ValidateManifest(validManifest, "com.example", "dep", "0.9.0");

        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateManifest(validManifest with { SchemaVersion = 9 }, "com.example", "dep", "0.9.0"));
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateManifest(validManifest with { Version = "0.8.0" }, "com.example", "dep", "0.9.0"));
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateManifest(validManifest with { Description = " " }, "com.example", "dep", "0.9.0"));
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateManifest(validManifest with { License = "" }, "com.example", "dep", "0.9.0"));
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateManifest(validManifest with { License = "MIT AND (" }, "com.example", "dep", "0.9.0"));
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateManifest(validManifest with { License = "GPL-2.0" }, "com.example", "dep", "0.9.0"));
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateManifest(validManifest with { Authors = [] }, "com.example", "dep", "0.9.0"));
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateManifest(validManifest with { Homepage = "http://example.com" }, "com.example", "dep", "0.9.0"));
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateManifest(validManifest with { GitRepository = "https://user:pass@github.com/a/b.git" }, "com.example", "dep", "0.9.0"));
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateManifest(validManifest with { Tazel = "invalid-range" }, "com.example", "dep", "0.9.0"));
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateManifest(validManifest with { Files = [] }, "com.example", "dep", "0.9.0"));
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateManifest(validManifest with { Files = [new ModuleFileEntry("archive", "bad.tar.gz", 10, archiveHash)] }, "com.example", "dep", "0.9.0"));
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateManifest(validManifest with { Files = [new ModuleFileEntry("archive", "a.tazel.tar.xz", ModuleProtocolConstants.MaxArchiveSizeBytes + 1, archiveHash)] }, "com.example", "dep", "0.9.0"));
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateManifest(validManifest with { Files = [new ModuleFileEntry("archive", "a.tazel.tar.xz", 0, archiveHash)] }, "com.example", "dep", "0.9.0"));
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateManifest(validManifest with { Files = [new ModuleFileEntry("unknown", "a.tazel.tar.xz", 10, archiveHash)] }, "com.example", "dep", "0.9.0"));
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateManifest(validManifest with { Files = [new ModuleFileEntry("sbom", "a.cdx.json", 10, sbomHash)] }, "com.example", "dep", "0.9.0"));
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateManifest(validManifest with
        {
            Files =
            [
                new ModuleFileEntry("archive", "a.tazel.tar.xz", 10, archiveHash),
                new ModuleFileEntry("sbom", "a.cdx.json", 10, sbomHash),
                new ModuleFileEntry("sbom", "b.cdx.json", 10, sbomHash),
            ],
        }, "com.example", "dep", "0.9.0"));
    }

    [Fact]
    public async Task ModulesPortalClient_Reads_Verifies_Downloads_And_Pushes_EndToEnd()
    {
        var token = TestContext.Current.CancellationToken;
        Assert.Throws<ModuleProtocolException>(() => new ModulesPortalClient(new Uri("relative/path", UriKind.Relative)));
        Assert.Throws<ModuleProtocolException>(() => new ModulesPortalClient(new Uri("http://modules.example.com")));
        Assert.Throws<ModuleProtocolException>(() => new ModulesPortalClient(new Uri("https://user:pass@modules.example.com")));
        Assert.Throws<ModuleProtocolException>(() => new ModulesPortalClient(new Uri("https://modules.example.com?q=1")));

        var archiveBytes = Encoding.UTF8.GetBytes("fake-xz-archive-payload");
        var archiveHash = Convert.ToHexStringLower(SHA256.HashData(archiveBytes));
        var sbomJson = "{\"bomFormat\":\"CycloneDX\",\"specVersion\":\"1.6\"}";
        var sbomBytes = Encoding.UTF8.GetBytes(sbomJson);
        var sbomHash = Convert.ToHexStringLower(SHA256.HashData(sbomBytes));

        var manifest = CreateValidModuleManifest(archiveHash, archiveBytes.Length, sbomHash, sbomBytes.Length);
        var manifestJson = JsonSerializer.Serialize(manifest, ModuleProtocolJsonContext.Default.ModuleManifest);
        var manifestHash = Sha256Hex(manifestJson);

        var index = new ModuleIndex(
            ModuleProtocolConstants.IndexSchema,
            1,
            "com.example",
            "dep",
            [
                new ModuleIndexVersion(
                    "0.9.0",
                    DateTimeOffset.Parse("2026-12-14T12:00:00Z", CultureInfo.InvariantCulture),
                    Yanked: false,
                    null,
                    null,
                    [],
                    new ModuleManifestReference("versions/0.9.0/manifest.json", manifestHash)),
            ]);
        var indexJson = JsonSerializer.Serialize(index, ModuleProtocolJsonContext.Default.ModuleIndex);

        var pushedAuth = "";
        var yankedReason = "";
        var unyankedCalled = false;

        using var handler = new StubHandler(async (req, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Get && path == "/com.example/dep/index.json")
            {
                if (req.Headers.IfNoneMatch.ToString() == "\"v1\"")
                {
                    return new HttpResponseMessage(HttpStatusCode.NotModified);
                }

                var ok = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(indexJson, Encoding.UTF8, "application/json") };
                ok.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
                return ok;
            }

            if (req.Method == HttpMethod.Get && path == "/com.example/missing/index.json")
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (req.Method == HttpMethod.Get && path == "/com.example/badjson/index.json")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{not-json", Encoding.UTF8, "application/json") };
            }

            if (req.Method == HttpMethod.Get && path == "/com.example/dep/versions/0.9.0/manifest.json")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(manifestJson, Encoding.UTF8, "application/json") };
            }

            if (req.Method == HttpMethod.Get && path == "/com.example/dep/index.json.sig")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ed25519:sig-bytes", Encoding.UTF8, "text/plain") };
            }

            if (req.Method == HttpMethod.Get && path == "/com.example/dep/versions/0.9.0/com.example.dep-0.9.0.tazel.tar.xz")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archiveBytes) };
            }

            if (req.Method == HttpMethod.Get && path == "/com.example/dep/versions/0.9.0/com.example.dep-0.9.0.cdx.json")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(sbomBytes) };
            }

            if (req.Method == HttpMethod.Get && path == "/v1/modules/namespaces/com.example")
            {
                var status = JsonSerializer.Serialize(new ModuleNamespaceStatus("com.example", true, null), ModuleProtocolJsonContext.Default.ModuleNamespaceStatus);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(status, Encoding.UTF8, "application/json") };
            }

            if (req.Method == HttpMethod.Post && path == "/v1/modules/com.example/dep/0.9.0")
            {
                pushedAuth = req.Headers.Authorization?.ToString() ?? "";
                var body = await req.Content!.ReadAsStringAsync(ct);
                Assert.Contains("manifest.json", body, StringComparison.Ordinal);
                Assert.Contains("CycloneDX", body, StringComparison.Ordinal);
                return new HttpResponseMessage(HttpStatusCode.Created);
            }

            if (req.Method == HttpMethod.Post && path == "/v1/modules/com.example/dep/0.9.0/yank")
            {
                var body = await req.Content!.ReadAsStringAsync(ct);
                yankedReason = JsonSerializer.Deserialize(body, ModuleProtocolJsonContext.Default.ModuleYankRequest)!.Reason;
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            if (req.Method == HttpMethod.Post && path == "/v1/modules/com.example/dep/0.9.0/unyank")
            {
                unyankedCalled = true;
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var anonClient = new ModulesPortalClient(LoopbackRepo, LoopbackApi, handler);
        Assert.Equal("http://127.0.0.1:18080", anonClient.RepositoryAddress.ToString().TrimEnd('/'));
        Assert.Equal("http://127.0.0.1:18081", anonClient.ApiAddress.ToString().TrimEnd('/'));

        var fetchedIndex = await anonClient.GetIndexAsync("com.example", "dep", cancellationToken: token);
        Assert.NotNull(fetchedIndex);
        Assert.False(fetchedIndex!.NotModified);
        Assert.Equal("\"v1\"", fetchedIndex.ETag);
        Assert.Equal(Sha256Hex(indexJson), fetchedIndex.Sha256);

        var notModified = await anonClient.GetIndexAsync("com.example", "dep", "\"v1\"", token);
        Assert.True(notModified!.NotModified);

        Assert.Null(await anonClient.GetIndexAsync("com.example", "missing", cancellationToken: token));
        await Assert.ThrowsAsync<ModuleProtocolException>(() => anonClient.GetIndexAsync("com.example", "badjson", cancellationToken: token));

        var fetchedManifest = await anonClient.GetManifestAsync("com.example", "dep", "0.9.0", fetchedIndex.Index!.Versions[0].Manifest, token);
        Assert.Equal(manifestHash, fetchedManifest.Sha256);
        await Assert.ThrowsAsync<ModuleProtocolException>(() =>
            anonClient.GetManifestAsync("com.example", "dep", "0.9.0", new ModuleManifestReference("versions/0.9.0/manifest.json", Sha256Hex("wrong")), token));

        Assert.Equal("ed25519:sig-bytes", await anonClient.GetSignatureAsync("com.example", "dep", "index.json", token));
        Assert.Null(await anonClient.GetSignatureAsync("com.example", "dep", "missing.json", token));

        var tempDir = Path.Combine(Path.GetTempPath(), $"tazel-modproto-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var downloaded = await anonClient.DownloadArchiveAsync("versions/0.9.0/manifest.json", fetchedManifest.Manifest, tempDir, token);
            Assert.Equal(archiveHash, downloaded.Sha256);
            Assert.Equal(archiveBytes.Length, downloaded.Size);
            Assert.True(File.Exists(downloaded.FilePath));

            var downloadedSbom = await anonClient.DownloadSbomAsync("versions/0.9.0/manifest.json", fetchedManifest.Manifest, token);
            Assert.Equal(sbomJson, downloadedSbom);

            var noSbomManifest = fetchedManifest.Manifest with { Files = [fetchedManifest.Manifest.Files[0]] };
            Assert.Null(await anonClient.DownloadSbomAsync("versions/0.9.0/manifest.json", noSbomManifest, token));

            await Assert.ThrowsAsync<ModuleProtocolException>(() => anonClient.CheckNamespaceAsync("com.example", token));
            await Assert.ThrowsAsync<ModuleProtocolException>(() => anonClient.PushAsync(manifest, downloaded.FilePath, sbomJson, token));
            await Assert.ThrowsAsync<ModuleProtocolException>(() => anonClient.YankAsync("com.example", "dep", "0.9.0", "bad", token));
            await Assert.ThrowsAsync<ModuleProtocolException>(() => anonClient.UnyankAsync("com.example", "dep", "0.9.0", token));

            using var authedClient = new ModulesPortalClient(LoopbackRepo, LoopbackApi, handler, token: "tazel_pat_testtoken", userAgent: "tazel-test/1.0");
            var ns = await authedClient.CheckNamespaceAsync("com.example", token);
            Assert.True(ns.Allowed);

            await authedClient.PushAsync(manifest, downloaded.FilePath, sbomJson, token);
            Assert.Equal("Bearer tazel_pat_testtoken", pushedAuth);

            await Assert.ThrowsAsync<ModuleProtocolException>(() => authedClient.PushAsync(manifest, Path.Combine(tempDir, "missing.tazel.tar.xz"), sbomJson, token));
            await Assert.ThrowsAsync<ModuleProtocolException>(() => authedClient.PushAsync(manifest, downloaded.FilePath, sbomJson: null, token));
            await Assert.ThrowsAsync<ModuleProtocolException>(() => authedClient.PushAsync(manifest, downloaded.FilePath, sbomJson: "{}", token));

            await authedClient.YankAsync("com.example", "dep", "0.9.0", "security fix", token);
            Assert.Equal("security fix", yankedReason);
            await Assert.ThrowsAsync<ModuleProtocolException>(() => authedClient.YankAsync("com.example", "dep", "0.9.0", "  ", token));

            await authedClient.UnyankAsync("com.example", "dep", "0.9.0", token);
            Assert.True(unyankedCalled);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ModulesPortalClient_Rejects_Tampered_Download_And_Network_Failures()
    {
        var token = TestContext.Current.CancellationToken;
        var realBytes = Encoding.UTF8.GetBytes("real-archive-content");
        var realHash = Convert.ToHexStringLower(SHA256.HashData(realBytes));
        var sbomBytes = Encoding.UTF8.GetBytes("{\"specVersion\":\"1.6\"}");
        var sbomHash = Convert.ToHexStringLower(SHA256.HashData(sbomBytes));
        var manifest = CreateValidModuleManifest(realHash, realBytes.Length, sbomHash, sbomBytes.Length);

        var mode = "oversize";
        using var handler = new StubHandler((req, _) =>
        {
            if (mode == "neterr")
            {
                throw new HttpRequestException("connection refused");
            }

            if (mode == "http500")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("boom") });
            }

            if (mode == "oversize")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[realBytes.Length + 5]) });
            }

            if (mode == "short")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[realBytes.Length - 2]) });
            }

            if (mode == "badhash")
            {
                var tampered = (byte[])realBytes.Clone();
                tampered[0] ^= 0xFF;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(tampered) });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[sbomBytes.Length]) });
        });

        using var client = new ModulesPortalClient(LoopbackRepo, LoopbackApi, handler);
        var tempDir = Path.Combine(Path.GetTempPath(), $"tazel-moderr-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            await Assert.ThrowsAsync<ModuleProtocolException>(() => client.DownloadArchiveAsync("versions/0.9.0/manifest.json", manifest, tempDir, token));
            Assert.Empty(Directory.GetFiles(tempDir));

            mode = "short";
            await Assert.ThrowsAsync<ModuleProtocolException>(() => client.DownloadArchiveAsync("versions/0.9.0/manifest.json", manifest, tempDir, token));
            Assert.Empty(Directory.GetFiles(tempDir));

            mode = "badhash";
            await Assert.ThrowsAsync<ModuleProtocolException>(() => client.DownloadArchiveAsync("versions/0.9.0/manifest.json", manifest, tempDir, token));
            Assert.Empty(Directory.GetFiles(tempDir));

            mode = "sbombadhash";
            await Assert.ThrowsAsync<ModuleProtocolException>(() => client.DownloadSbomAsync("versions/0.9.0/manifest.json", manifest, token));

            mode = "oversize";
            await Assert.ThrowsAsync<ModuleProtocolException>(() => client.DownloadSbomAsync("versions/0.9.0/manifest.json", manifest, token));

            mode = "http500";
            var httpEx = await Assert.ThrowsAsync<ModuleProtocolException>(() => client.GetIndexAsync("com.example", "dep", cancellationToken: token));
            Assert.Equal(HttpStatusCode.InternalServerError, httpEx.StatusCode);

            mode = "neterr";
            await Assert.ThrowsAsync<ModuleProtocolException>(() => client.GetIndexAsync("com.example", "dep", cancellationToken: token));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void PluginProtocol_Validation_And_PluginApi_Compatibility()
    {
        var ex1 = new PluginProtocolException();
        var ex2 = new PluginProtocolException("msg");
        var ex3 = new PluginProtocolException("msg", new InvalidOperationException("inner"));
        var ex4 = new PluginProtocolException("unauth", HttpStatusCode.Unauthorized);
        Assert.NotNull(ex1);
        Assert.Equal("msg", ex2.Message);
        Assert.Equal("inner", ex3.InnerException?.Message);
        Assert.Equal(HttpStatusCode.Unauthorized, ex4.StatusCode);

        PluginProtocolValidation.ValidateGroup("com.example.plugins");
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateGroup("BAD"));
        PluginProtocolValidation.ValidateName("sample-plugin");
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateName(".."));
        PluginProtocolValidation.ValidateVersion("1.0.0");
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateVersion("bad"));
        Assert.Equal("com.example.plugins/sample/index.json", PluginsPortalClient.IndexPath("com.example.plugins", "sample"));
        Assert.Equal("manifest.json.sig", PluginsPortalClient.SignaturePath("manifest.json"));
        Assert.Equal("versions/1.0.0/p.tazel.tar.xz", PluginProtocolValidation.ResolveContainedPath("versions/1.0.0", "p.tazel.tar.xz", "p"));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateRelativePath("../x", "p"));

        var archiveHash = Sha256Hex("plugin-archive");
        var sbomHash = Sha256Hex("plugin-sbom");
        var manifest = CreateValidPluginManifest(archiveHash, 14, sbomHash, 11);
        PluginProtocolValidation.ValidateManifest(manifest, "com.example.plugins", "sample", "1.0.0");

        Assert.True(PluginProtocolValidation.IsCompatibleWithPluginApi(manifest, NuGetVersion.Parse("0.7.0")));
        Assert.False(PluginProtocolValidation.IsCompatibleWithPluginApi(manifest, NuGetVersion.Parse("2.0.0")));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.IsCompatibleWithPluginApi(manifest with { PluginApi = "not-a-range" }, NuGetVersion.Parse("0.7.0")));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateManifest(manifest with { PluginApi = "" }, "com.example.plugins", "sample", "1.0.0"));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateManifest(manifest with { License = "GPL-2.0" }, "com.example.plugins", "sample", "1.0.0"));

        var index = new PluginIndex(
            PluginProtocolConstants.IndexSchema,
            1,
            "com.example.plugins",
            "sample",
            [
                new PluginIndexVersion("1.0.0", DateTimeOffset.UtcNow, Yanked: false, null, null, [], new PluginManifestReference("versions/1.0.0/manifest.json", Sha256Hex("{}"))),
                new PluginIndexVersion("1.1.0-alpha.1", DateTimeOffset.UtcNow, Yanked: false, null, null, [], new PluginManifestReference("versions/1.1.0-alpha.1/manifest.json", Sha256Hex("{}"))),
            ]);
        PluginProtocolValidation.ValidateIndex(index, "com.example.plugins", "sample");
        Assert.Equal("1.0.0", PluginProtocolValidation.SelectHighestVersion(index)?.Version);
    }

    [Fact]
    public async Task PluginsPortalClient_Reads_Verifies_Downloads_And_Pushes_EndToEnd()
    {
        var token = TestContext.Current.CancellationToken;
        Assert.Throws<PluginProtocolException>(() => new PluginsPortalClient(new Uri("http://plugins.example.com")));

        var archiveBytes = Encoding.UTF8.GetBytes("plugin-archive-bytes");
        var archiveHash = Convert.ToHexStringLower(SHA256.HashData(archiveBytes));
        var sbomJson = "{\"bomFormat\":\"CycloneDX\",\"specVersion\":\"1.6\"}";
        var sbomBytes = Encoding.UTF8.GetBytes(sbomJson);
        var sbomHash = Convert.ToHexStringLower(SHA256.HashData(sbomBytes));

        var manifest = CreateValidPluginManifest(archiveHash, archiveBytes.Length, sbomHash, sbomBytes.Length);
        var manifestJson = JsonSerializer.Serialize(manifest, PluginProtocolJsonContext.Default.PluginManifest);
        var manifestHash = Sha256Hex(manifestJson);

        var index = new PluginIndex(
            PluginProtocolConstants.IndexSchema,
            1,
            "com.example.plugins",
            "sample",
            [
                new PluginIndexVersion(
                    "1.0.0",
                    DateTimeOffset.Parse("2026-12-14T12:00:00Z", CultureInfo.InvariantCulture),
                    Yanked: false,
                    null,
                    null,
                    [],
                    new PluginManifestReference("versions/1.0.0/manifest.json", manifestHash)),
            ]);
        var indexJson = JsonSerializer.Serialize(index, PluginProtocolJsonContext.Default.PluginIndex);

        var pushed = false;
        var yanked = false;
        var unyanked = false;

        using var handler = new StubHandler(async (req, _) =>
        {
            await Task.Yield();
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Get && path == "/com.example.plugins/sample/index.json")
            {
                if (req.Headers.IfNoneMatch.ToString() == "\"p1\"")
                {
                    return new HttpResponseMessage(HttpStatusCode.NotModified);
                }

                var ok = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(indexJson, Encoding.UTF8, "application/json") };
                ok.Headers.ETag = new EntityTagHeaderValue("\"p1\"");
                return ok;
            }

            if (req.Method == HttpMethod.Get && path == "/com.example.plugins/sample/versions/1.0.0/manifest.json")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(manifestJson, Encoding.UTF8, "application/json") };
            }

            if (req.Method == HttpMethod.Get && path == "/com.example.plugins/sample/versions/1.0.0/com.example.plugins.sample-1.0.0.tazel.tar.xz")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archiveBytes) };
            }

            if (req.Method == HttpMethod.Get && path == "/com.example.plugins/sample/versions/1.0.0/com.example.plugins.sample-1.0.0.cdx.json")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(sbomBytes) };
            }

            if (req.Method == HttpMethod.Get && path == "/com.example.plugins/sample/index.json.sig")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ed25519:plugin-sig", Encoding.UTF8, "text/plain") };
            }

            if (req.Method == HttpMethod.Get && path == "/v1/plugins/namespaces/com.example.plugins")
            {
                var status = JsonSerializer.Serialize(new PluginNamespaceStatus("com.example.plugins", true, null), PluginProtocolJsonContext.Default.PluginNamespaceStatus);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(status, Encoding.UTF8, "application/json") };
            }

            if (req.Method == HttpMethod.Post && path == "/v1/plugins/com.example.plugins/sample/1.0.0")
            {
                pushed = true;
                return new HttpResponseMessage(HttpStatusCode.Created);
            }

            if (req.Method == HttpMethod.Post && path == "/v1/plugins/com.example.plugins/sample/1.0.0/yank")
            {
                yanked = true;
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            if (req.Method == HttpMethod.Post && path == "/v1/plugins/com.example.plugins/sample/1.0.0/unyank")
            {
                unyanked = true;
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var client = new PluginsPortalClient(LoopbackRepo, LoopbackApi, handler, token: "tazel_pat_plugintoken");
        var fetchedIndex = await client.GetIndexAsync("com.example.plugins", "sample", cancellationToken: token);
        Assert.NotNull(fetchedIndex);
        Assert.True((await client.GetIndexAsync("com.example.plugins", "sample", "\"p1\"", token))!.NotModified);
        Assert.Null(await client.GetIndexAsync("com.example.plugins", "absent", cancellationToken: token));

        var fetchedManifest = await client.GetManifestAsync("com.example.plugins", "sample", "1.0.0", fetchedIndex!.Index!.Versions[0].Manifest, token);
        Assert.True(fetchedManifest.Manifest.RunsPrograms);
        Assert.Equal("ed25519:plugin-sig", await client.GetSignatureAsync("com.example.plugins", "sample", "index.json", token));
        Assert.Null(await client.GetSignatureAsync("com.example.plugins", "sample", "absent.json", token));

        var tempDir = Path.Combine(Path.GetTempPath(), $"tazel-plugproto-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var downloaded = await client.DownloadArchiveAsync("versions/1.0.0/manifest.json", fetchedManifest.Manifest, tempDir, token);
            Assert.Equal(archiveHash, downloaded.Sha256);
            Assert.Equal(sbomJson, await client.DownloadSbomAsync("versions/1.0.0/manifest.json", fetchedManifest.Manifest, token));

            var ns = await client.CheckNamespaceAsync("com.example.plugins", token);
            Assert.True(ns.Allowed);

            await client.PushAsync(manifest, downloaded.FilePath, sbomJson, token);
            Assert.True(pushed);

            await client.YankAsync("com.example.plugins", "sample", "1.0.0", "superseded", token);
            Assert.True(yanked);

            await client.UnyankAsync("com.example.plugins", "sample", "1.0.0", token);
            Assert.True(unyanked);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static ModuleManifest CreateValidModuleManifest(string archiveHash, long archiveSize, string sbomHash, long sbomSize) =>
        new(
            ModuleProtocolConstants.ManifestSchema,
            1,
            "com.example",
            "dep",
            "0.9.0",
            "Example module.",
            "MIT",
            ["Jane Doe"],
            "https://example.com/dep",
            "https://github.com/example/dep.git",
            "[0.7.0, )",
            [new ModuleDependency("com.example", "other", "[1.0.0, 2.0.0)")],
            [
                new ModuleFileEntry("archive", "com.example.dep-0.9.0.tazel.tar.xz", archiveSize, archiveHash),
                new ModuleFileEntry("sbom", "com.example.dep-0.9.0.cdx.json", sbomSize, sbomHash),
            ]);

    private static PluginManifest CreateValidPluginManifest(string archiveHash, long archiveSize, string sbomHash, long sbomSize) =>
        new(
            PluginProtocolConstants.ManifestSchema,
            1,
            "com.example.plugins",
            "sample",
            "1.0.0",
            "Example plugin.",
            "MIT",
            ["Jane Doe"],
            "https://example.com/sample",
            "https://github.com/example/sample.git",
            "[0.7.0, )",
            "[0.7.0, 1.0.0)",
            RunsPrograms: true,
            [],
            [
                new PluginFileEntry("archive", "com.example.plugins.sample-1.0.0.tazel.tar.xz", archiveSize, archiveHash),
                new PluginFileEntry("sbom", "com.example.plugins.sample-1.0.0.cdx.json", sbomSize, sbomHash),
            ]);

    private static string Sha256Hex(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }
}

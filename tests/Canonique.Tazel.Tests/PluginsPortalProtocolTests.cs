// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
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
using Canonique.Tazel.Portal.PluginsProtocol;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class PluginsPortalProtocolTests
{
    private static readonly Uri LoopbackRepo = new("http://127.0.0.1:18082/");
    private static readonly Uri LoopbackApi = new("http://127.0.0.1:18083/");

    [Fact]
    public void PluginProtocolException_And_Validation_Cover_All_Rules()
    {
        var ex1 = new PluginProtocolException();
        var ex2 = new PluginProtocolException("msg");
        var ex3 = new PluginProtocolException("msg", new InvalidOperationException("inner"));
        var ex4 = new PluginProtocolException("unauth", HttpStatusCode.Unauthorized);
        Assert.NotNull(ex1);
        Assert.Equal("msg", ex2.Message);
        Assert.Equal("inner", ex3.InnerException?.Message);
        Assert.Equal(HttpStatusCode.Unauthorized, ex4.StatusCode);
        Assert.Equal(new Uri("https://tazel.canoniqueapis.com"), PluginProtocolConstants.DefaultApiAddress);

        PluginProtocolValidation.ValidateGroup("com.example.plugins_1");
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateGroup(""));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateGroup("BAD"));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateGroup("com..plugins"));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateGroup("com."));

        PluginProtocolValidation.ValidateName("sample-plugin_1.0+a");
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateName(""));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateName("."));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateName(".."));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateName("bad/name"));

        PluginProtocolValidation.ValidateVersion("1.0.0");
        PluginProtocolValidation.ValidateVersion("1.0.0-alpha.1+build");
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateVersion("bad"));

        var validHash = Sha256Hex("plugin");
        PluginProtocolValidation.ValidateSha256(validHash, "test");
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateSha256(validHash.ToUpperInvariant(), "test"));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateSha256("abcd", "test"));

        Assert.Equal("versions/1.0.0/manifest.json", PluginProtocolValidation.ValidateRelativePath("./versions/x/../1.0.0/manifest.json", "p"));
        Assert.Equal("versions/1.0.0/p.tazel.tar.xz", PluginProtocolValidation.ResolveContainedPath("versions/1.0.0", "p.tazel.tar.xz", "p"));
        Assert.Equal("p.tazel.tar.xz", PluginProtocolValidation.ResolveContainedPath("", "p.tazel.tar.xz", "p"));
        Assert.Equal("p.tazel.tar.xz", PluginProtocolValidation.ResolveContainedPath("/", "p.tazel.tar.xz", "p"));

        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateRelativePath("", "p"));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateRelativePath("/abs", "p"));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateRelativePath("a\\b", "p"));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateRelativePath("a?b=1", "p"));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateRelativePath("a#frag", "p"));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateRelativePath("https://evil.test/a", "p"));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateRelativePath("a:b", "p"));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateRelativePath("../x", "p"));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateRelativePath("./.", "p"));

        Assert.Equal("com.example.plugins/sample/index.json", PluginsPortalClient.IndexPath("com.example.plugins", "sample"));
        Assert.Equal("manifest.json.sig", PluginsPortalClient.SignaturePath("manifest.json"));
    }

    [Fact]
    public void PluginIndex_And_Manifest_Validation_Rejects_Invalid_Payloads_And_Checks_PluginApi()
    {
        var manifestHash = Sha256Hex("{}");
        var archiveHash = Sha256Hex("plugin-archive");
        var sbomHash = Sha256Hex("plugin-sbom");

        var validIndex = new PluginIndex(
            PluginProtocolConstants.IndexSchema,
            1,
            "com.example.plugins",
            "sample",
            [
                new PluginIndexVersion("1.0.0", DateTimeOffset.UtcNow, Yanked: false, null, null, [new PluginDependency("com.example.plugins", "core", "[1.0.0, 2.0.0)")], new PluginManifestReference("versions/1.0.0/manifest.json", manifestHash)),
                new PluginIndexVersion("1.0.1", DateTimeOffset.UtcNow, Yanked: true, DateTimeOffset.UtcNow, "broken", [], new PluginManifestReference("versions/1.0.1/manifest.json", manifestHash)),
                new PluginIndexVersion("1.1.0-alpha.1", DateTimeOffset.UtcNow, Yanked: false, null, null, [], new PluginManifestReference("versions/1.1.0-alpha.1/manifest.json", manifestHash)),
            ]);

        PluginProtocolValidation.ValidateIndex(validIndex, "com.example.plugins", "sample");
        Assert.Equal("1.0.0", PluginProtocolValidation.SelectHighestVersion(validIndex)?.Version);

        var prereleaseOnly = validIndex with { Versions = [validIndex.Versions[1], validIndex.Versions[2]] };
        Assert.Equal("1.1.0-alpha.1", PluginProtocolValidation.SelectHighestVersion(prereleaseOnly)?.Version);

        var allYanked = validIndex with { Versions = [validIndex.Versions[1]] };
        Assert.Null(PluginProtocolValidation.SelectHighestVersion(allYanked));

        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateIndex(validIndex with { SchemaVersion = 2 }, "com.example.plugins", "sample"));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateIndex(validIndex with { Name = "wrong" }, "com.example.plugins", "sample"));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateIndex(validIndex with { Versions = null! }, "com.example.plugins", "sample"));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateIndex(validIndex with { Versions = [validIndex.Versions[0], validIndex.Versions[0]] }, "com.example.plugins", "sample"));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateIndex(validIndex with { Versions = [validIndex.Versions[0] with { Manifest = null! }] }, "com.example.plugins", "sample"));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateIndex(validIndex with { Versions = [validIndex.Versions[0] with { Dependencies = [new PluginDependency("com.example.plugins", "core", "bad-range")] }] }, "com.example.plugins", "sample"));

        var manifest = CreateValidPluginManifest(archiveHash, 14, sbomHash, 11);
        PluginProtocolValidation.ValidateManifest(manifest, "com.example.plugins", "sample", "1.0.0");

        Assert.True(PluginProtocolValidation.IsCompatibleWithPluginApi(manifest, NuGetVersion.Parse("0.7.0")));
        Assert.False(PluginProtocolValidation.IsCompatibleWithPluginApi(manifest, NuGetVersion.Parse("2.0.0")));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.IsCompatibleWithPluginApi(manifest with { PluginApi = "not-a-range" }, NuGetVersion.Parse("0.7.0")));

        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateManifest(manifest with { SchemaVersion = 9 }, "com.example.plugins", "sample", "1.0.0"));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateManifest(manifest with { Version = "0.9.0" }, "com.example.plugins", "sample", "1.0.0"));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateManifest(manifest with { Description = " " }, "com.example.plugins", "sample", "1.0.0"));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateManifest(manifest with { License = "" }, "com.example.plugins", "sample", "1.0.0"));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateManifest(manifest with { License = "MIT AND (" }, "com.example.plugins", "sample", "1.0.0"));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateManifest(manifest with { License = "GPL-2.0" }, "com.example.plugins", "sample", "1.0.0"));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateManifest(manifest with { Authors = [] }, "com.example.plugins", "sample", "1.0.0"));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateManifest(manifest with { Homepage = "http://example.com" }, "com.example.plugins", "sample", "1.0.0"));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateManifest(manifest with { GitRepository = "https://user:pass@github.com/a/b.git" }, "com.example.plugins", "sample", "1.0.0"));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateManifest(manifest with { Tazel = "invalid-range" }, "com.example.plugins", "sample", "1.0.0"));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateManifest(manifest with { PluginApi = "" }, "com.example.plugins", "sample", "1.0.0"));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateManifest(manifest with { Files = [] }, "com.example.plugins", "sample", "1.0.0"));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateManifest(manifest with { Files = [new PluginFileEntry("archive", "bad.tar.gz", 10, archiveHash)] }, "com.example.plugins", "sample", "1.0.0"));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateManifest(manifest with { Files = [new PluginFileEntry("archive", "p.tazel.tar.xz", PluginProtocolConstants.MaxArchiveSizeBytes + 1, archiveHash)] }, "com.example.plugins", "sample", "1.0.0"));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateManifest(manifest with { Files = [new PluginFileEntry("archive", "p.tazel.tar.xz", 0, archiveHash)] }, "com.example.plugins", "sample", "1.0.0"));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateManifest(manifest with { Files = [new PluginFileEntry("unknown", "p.tazel.tar.xz", 10, archiveHash)] }, "com.example.plugins", "sample", "1.0.0"));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateManifest(manifest with { Files = [new PluginFileEntry("sbom", "p.cdx.json", 10, sbomHash)] }, "com.example.plugins", "sample", "1.0.0"));
        Assert.Throws<PluginProtocolException>(() => PluginProtocolValidation.ValidateManifest(manifest with
        {
            Files =
            [
                new PluginFileEntry("archive", "p.tazel.tar.xz", 10, archiveHash),
                new PluginFileEntry("sbom", "a.cdx.json", 10, sbomHash),
                new PluginFileEntry("sbom", "b.cdx.json", 10, sbomHash),
            ],
        }, "com.example.plugins", "sample", "1.0.0"));
    }

    [Fact]
    public async Task PluginsPortalClient_Reads_Verifies_Downloads_And_Pushes_EndToEnd()
    {
        var token = TestContext.Current.CancellationToken;
        using var defaultClient = new PluginsPortalClient();
        Assert.Equal(PluginProtocolConstants.DefaultRepositoryAddress, defaultClient.RepositoryAddress);
        Assert.Equal(PluginProtocolConstants.DefaultApiAddress, defaultClient.ApiAddress);

        Assert.Throws<PluginProtocolException>(() => new PluginsPortalClient(new Uri("relative/path", UriKind.Relative), null, null, null, null));
        Assert.Throws<PluginProtocolException>(() => new PluginsPortalClient(new Uri("http://plugins.example.com"), null, null, null, null));
        Assert.Throws<PluginProtocolException>(() => new PluginsPortalClient(new Uri("https://user:pass@plugins.example.com"), null, null, null, null));
        Assert.Throws<PluginProtocolException>(() => new PluginsPortalClient(new Uri("https://plugins.example.com?q=1"), null, null, null, null));

        var archiveBytes = Encoding.UTF8.GetBytes("plugin-archive-bytes");
        var archiveHash = Convert.ToHexStringLower(SHA256.HashData(archiveBytes));
        var sbomJson = "{\"bomFormat\":\"CycloneDX\",\"specVersion\":\"1.6\"}";
        var sbomBytes = Encoding.UTF8.GetBytes(sbomJson);
        var sbomHash = Convert.ToHexStringLower(SHA256.HashData(sbomBytes));

        var manifest = CreateValidPluginManifest(archiveHash, archiveBytes.Length, sbomHash, sbomBytes.Length);
        var manifestJson = JsonSerializer.Serialize(manifest, PluginProtocolJson.Options);
        var manifestHash = Sha256Hex(manifestJson);
        var indexJson = CreatePluginIndexJson(manifestHash);

        var state = new PluginStubState();
        using var handler = BuildPluginStubHandler(indexJson, manifestJson, archiveBytes, sbomBytes, state);

        using var anonClient = new PluginsPortalClient(LoopbackRepo, LoopbackApi, handler, null, null);
        var fetchedIndex = await anonClient.GetIndexAsync("com.example.plugins", "sample", token);
        Assert.NotNull(fetchedIndex);
        Assert.True((await anonClient.GetIndexAsync("com.example.plugins", "sample", "\"p1\"", token))!.NotModified);
        Assert.Null(await anonClient.GetIndexAsync("com.example.plugins", "absent", token));
        await Assert.ThrowsAsync<PluginProtocolException>(() => anonClient.GetIndexAsync("com.example.plugins", "badjson", token));

        var fetchedManifest = await anonClient.GetManifestAsync("com.example.plugins", "sample", "1.0.0", fetchedIndex!.Index!.Versions[0].Manifest, token);
        Assert.True(fetchedManifest.Manifest.RunsPrograms);
        await Assert.ThrowsAsync<PluginProtocolException>(() =>
            anonClient.GetManifestAsync("com.example.plugins", "sample", "1.0.0", new PluginManifestReference("versions/1.0.0/manifest.json", Sha256Hex("wrong")), token));

        Assert.Equal("ed25519:plugin-sig", await anonClient.GetSignatureAsync("com.example.plugins", "sample", "index.json", token));
        Assert.Null(await anonClient.GetSignatureAsync("com.example.plugins", "sample", "absent.json", token));

        var tempDir = Path.Combine(Path.GetTempPath(), $"tazel-plugproto-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var downloaded = await anonClient.DownloadArchiveAsync("versions/1.0.0/manifest.json", fetchedManifest.Manifest, tempDir, token);
            Assert.Equal(archiveHash, downloaded.Sha256);
            Assert.Equal(sbomJson, await anonClient.DownloadSbomAsync("versions/1.0.0/manifest.json", fetchedManifest.Manifest, token));

            var noSbomManifest = fetchedManifest.Manifest with { Files = [fetchedManifest.Manifest.Files[0]] };
            Assert.Null(await anonClient.DownloadSbomAsync("versions/1.0.0/manifest.json", noSbomManifest, token));

            await Assert.ThrowsAsync<PluginProtocolException>(() => anonClient.CheckNamespaceAsync("com.example.plugins", token));
            await Assert.ThrowsAsync<PluginProtocolException>(() => anonClient.PushAsync(manifest, downloaded.FilePath, sbomJson, token));
            await Assert.ThrowsAsync<PluginProtocolException>(() => anonClient.YankAsync("com.example.plugins", "sample", "1.0.0", "bad", token));
            await Assert.ThrowsAsync<PluginProtocolException>(() => anonClient.UnyankAsync("com.example.plugins", "sample", "1.0.0", token));

            using var authedClient = new PluginsPortalClient(LoopbackRepo, LoopbackApi, handler, "tazel_pat_plugintoken", "tazel-test/1.0");
            Assert.True((await authedClient.CheckNamespaceAsync("com.example.plugins", token)).Allowed);

            await authedClient.PushAsync(manifest, downloaded.FilePath, sbomJson, token);
            Assert.True(state.Pushed);
            await authedClient.PushAsync(noSbomManifest, downloaded.FilePath, token);

            await Assert.ThrowsAsync<PluginProtocolException>(() => authedClient.PushAsync(manifest, Path.Combine(tempDir, "missing.tazel.tar.xz"), sbomJson, token));
            await Assert.ThrowsAsync<PluginProtocolException>(() => authedClient.PushAsync(manifest, downloaded.FilePath, null, token));
            await Assert.ThrowsAsync<PluginProtocolException>(() => authedClient.PushAsync(manifest, downloaded.FilePath, "{}", token));

            await authedClient.YankAsync("com.example.plugins", "sample", "1.0.0", "superseded", token);
            Assert.True(state.Yanked);
            await Assert.ThrowsAsync<PluginProtocolException>(() => authedClient.YankAsync("com.example.plugins", "sample", "1.0.0", "  ", token));

            await authedClient.UnyankAsync("com.example.plugins", "sample", "1.0.0", token);
            Assert.True(state.Unyanked);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task PluginsPortalClient_Rejects_Tampered_Download_And_Network_Failures()
    {
        var token = TestContext.Current.CancellationToken;
        var realBytes = Encoding.UTF8.GetBytes("real-plugin-archive-content");
        var realHash = Convert.ToHexStringLower(SHA256.HashData(realBytes));
        var sbomBytes = Encoding.UTF8.GetBytes("{\"specVersion\":\"1.6\"}");
        var sbomHash = Convert.ToHexStringLower(SHA256.HashData(sbomBytes));
        var manifest = CreateValidPluginManifest(realHash, realBytes.Length, sbomHash, sbomBytes.Length);

        var mode = "oversize";
        using var handler = new RouteStubHandler((_, _) => Task.FromResult(BuildFailureResponse(mode, realBytes, sbomBytes)));

        using var client = new PluginsPortalClient(LoopbackRepo, LoopbackApi, handler, "tazel_pat_plugintoken", null);
        var tempDir = Path.Combine(Path.GetTempPath(), $"tazel-plugerr-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            await Assert.ThrowsAsync<PluginProtocolException>(() => client.DownloadArchiveAsync("versions/1.0.0/manifest.json", manifest, tempDir, token));
            Assert.Empty(Directory.GetFiles(tempDir));

            mode = "short";
            await Assert.ThrowsAsync<PluginProtocolException>(() => client.DownloadArchiveAsync("versions/1.0.0/manifest.json", manifest, tempDir, token));
            Assert.Empty(Directory.GetFiles(tempDir));

            mode = "badhash";
            await Assert.ThrowsAsync<PluginProtocolException>(() => client.DownloadArchiveAsync("versions/1.0.0/manifest.json", manifest, tempDir, token));
            Assert.Empty(Directory.GetFiles(tempDir));

            mode = "sbombadhash";
            await Assert.ThrowsAsync<PluginProtocolException>(() => client.DownloadSbomAsync("versions/1.0.0/manifest.json", manifest, token));

            mode = "oversize";
            await Assert.ThrowsAsync<PluginProtocolException>(() => client.DownloadSbomAsync("versions/1.0.0/manifest.json", manifest, token));

            mode = "badnsjson";
            await Assert.ThrowsAsync<PluginProtocolException>(() => client.CheckNamespaceAsync("com.example.plugins", token));

            mode = "http500";
            var httpEx = await Assert.ThrowsAsync<PluginProtocolException>(() => client.GetIndexAsync("com.example.plugins", "sample", token));
            Assert.Equal(HttpStatusCode.InternalServerError, httpEx.StatusCode);

            mode = "neterr";
            await Assert.ThrowsAsync<PluginProtocolException>(() => client.GetIndexAsync("com.example.plugins", "sample", token));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static HttpResponseMessage BuildFailureResponse(string mode, byte[] realBytes, byte[] sbomBytes) =>
        mode switch
        {
            "neterr" => throw new HttpRequestException("connection refused"),
            "http500" => new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("boom") },
            "badnsjson" => JsonResponse("{not-json"),
            "oversize" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[realBytes.Length + 5]) },
            "short" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[realBytes.Length - 2]) },
            "badhash" => CreateTamperedResponse(realBytes),
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[sbomBytes.Length]) },
        };

    private static HttpResponseMessage CreateTamperedResponse(byte[] realBytes)
    {
        var tampered = (byte[])realBytes.Clone();
        tampered[0] ^= 0xFF;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(tampered) };
    }

    private static string CreatePluginIndexJson(string manifestHash)
    {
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
        return JsonSerializer.Serialize(index, PluginProtocolJson.Options);
    }

    [Fact]
    public async Task PluginsPortalClient_PushesOnlyTheArchiveItsManifestNames_AndNamesAnswersItCannotRead()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("tazel-pluginpush-").FullName;
        try
        {
            var archive = Path.Combine(directory, "archive.tazel.tar.xz");
            await File.WriteAllTextAsync(archive, "real bytes", token);
            var sent = new List<string>();
            using var handler = new RouteStubHandler((request, _) =>
            {
                sent.Add(request.Method + " " + request.RequestUri!.AbsolutePath);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>") });
            });
            using var client = new PluginsPortalClient(LoopbackRepo, LoopbackApi, handler, "tazel_pat_testtoken", null);
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("fake bytes")));

            var shorter = await Assert.ThrowsAsync<PluginProtocolException>(() =>
                client.PushAsync(CreateValidPluginManifest(hash, 9, hash, 1), archive, "{}", token));
            Assert.Equal("Local archive size (10) does not match manifest size (9).", shorter.Message);
            var other = await Assert.ThrowsAsync<PluginProtocolException>(() =>
                client.PushAsync(CreateValidPluginManifest(hash, 10, hash, 1), archive, "{}", token));
            Assert.StartsWith("Local archive SHA-256 (", other.Message, StringComparison.Ordinal);
            Assert.EndsWith($") does not match manifest SHA-256 ({hash}).", other.Message, StringComparison.Ordinal);
            Assert.Empty(sent);

            var status = await Assert.ThrowsAsync<PluginProtocolException>(() => client.CheckNamespaceAsync("com.example", token));
            Assert.Contains("returned invalid namespace JSON", status.Message, StringComparison.Ordinal);
            var manifest = await Assert.ThrowsAsync<PluginProtocolException>(() => client.GetManifestAsync("com.example", "dep", "0.9.0",
                new PluginManifestReference("versions/0.9.0/manifest.json", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("<html>")))), token));
            Assert.Contains("is not a valid plugin manifest", manifest.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("group", "identity 'com.other:")]
    [InlineData("authors", "'authors' must contain at least one non-empty author")]
    [InlineData("blank author", "'authors' must contain at least one non-empty author")]
    [InlineData("license", "'license' is not a valid SPDX expression")]
    [InlineData("unknown license", "'license' problem (")]
    [InlineData("homepage", "manifest.homepage: 'http://example.com' must be an https:// URL without embedded credentials")]
    [InlineData("repository", "manifest.gitRepository: 'https://me@example.com/x.git' must be an https:// URL")]
    [InlineData("files", "'files' must contain an archive entry")]
    [InlineData("dependency", "has invalid NuGet version range 'newest'")]
    public void PluginProtocolValidation_SaysWhatIsWrongWithAManifest(string broken, string said)
    {
        var good = CreateValidPluginManifest(new string('a', 64), 1, new string('b', 64), 1);
        PluginProtocolValidation.ValidateManifest(good with { Dependencies = null!, Homepage = null, GitRepository = null }, good.Group, good.Name, good.Version);
        var manifest = broken switch
        {
            "group" => good with { Group = "com.other" },
            "authors" => good with { Authors = [] },
            "blank author" => good with { Authors = [" "] },
            "license" => good with { License = "MIT OR" },
            "unknown license" => good with { License = "Public-ish" },
            "homepage" => good with { Homepage = "http://example.com" },
            "repository" => good with { GitRepository = "https://me@example.com/x.git" },
            "files" => good with { Files = [] },
            _ => good with { Dependencies = [new PluginDependency("com.example", "other", "newest")] },
        };

        var error = Assert.Throws<PluginProtocolException>(() =>
            PluginProtocolValidation.ValidateManifest(manifest, good.Group, good.Name, good.Version));

        Assert.Contains(said, error.Message, StringComparison.Ordinal);
    }

    private static RouteStubHandler BuildPluginStubHandler(
        string indexJson,
        string manifestJson,
        byte[] archiveBytes,
        byte[] sbomBytes,
        PluginStubState state)
    {
        var routes = new Dictionary<(HttpMethod Method, string Path), Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>>
        {
            [(HttpMethod.Get, "/com.example.plugins/sample/index.json")] = (req, _) => Task.FromResult(IndexResponse(req, indexJson, "\"p1\"")),
            [(HttpMethod.Get, "/com.example.plugins/badjson/index.json")] = (_, _) => Task.FromResult(JsonResponse("{not-json")),
            [(HttpMethod.Get, "/com.example.plugins/sample/versions/1.0.0/manifest.json")] = (_, _) => Task.FromResult(JsonResponse(manifestJson)),
            [(HttpMethod.Get, "/com.example.plugins/sample/versions/1.0.0/com.example.plugins.sample-1.0.0.tazel.tar.xz")] = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archiveBytes) }),
            [(HttpMethod.Get, "/com.example.plugins/sample/versions/1.0.0/com.example.plugins.sample-1.0.0.cdx.json")] = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(sbomBytes) }),
            [(HttpMethod.Get, "/com.example.plugins/sample/index.json.sig")] = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ed25519:plugin-sig", Encoding.UTF8, "text/plain") }),
            [(HttpMethod.Get, "/v1/portal/namespaces/com.example.plugins")] = (_, _) => Task.FromResult(JsonResponse(JsonSerializer.Serialize(new PluginNamespaceStatus("com.example.plugins", true, null), PluginProtocolJson.Options))),
            [(HttpMethod.Post, "/v1/portal/plugins/push")] = (_, _) =>
            {
                state.Pushed = true;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created));
            },
            [(HttpMethod.Post, "/v1/portal/plugins/yank")] = async (req, ct) =>
            {
                var yank = JsonSerializer.Deserialize<PluginYankRequest>(await req.Content!.ReadAsStringAsync(ct).ConfigureAwait(false), PluginProtocolJson.Options)!;
                Assert.Equal(("com.example.plugins", "sample", "1.0.0"), (yank.Group, yank.Name, yank.Version));
                state.Yanked = true;
                return new HttpResponseMessage(HttpStatusCode.OK);
            },
            [(HttpMethod.Post, "/v1/portal/plugins/unyank")] = async (req, ct) =>
            {
                var unyank = JsonSerializer.Deserialize<PluginUnyankRequest>(await req.Content!.ReadAsStringAsync(ct).ConfigureAwait(false), PluginProtocolJson.Options)!;
                Assert.Equal(("com.example.plugins", "sample", "1.0.0"), (unyank.Group, unyank.Name, unyank.Version));
                state.Unyanked = true;
                return new HttpResponseMessage(HttpStatusCode.OK);
            },
        };

        return new RouteStubHandler((req, ct) =>
            routes.TryGetValue((req.Method, req.RequestUri!.AbsolutePath), out var handler)
                ? handler(req, ct)
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)));
    }

    private static HttpResponseMessage IndexResponse(HttpRequestMessage req, string indexJson, string etag)
    {
        if (string.Equals(req.Headers.IfNoneMatch.ToString(), etag, StringComparison.Ordinal))
        {
            return new HttpResponseMessage(HttpStatusCode.NotModified);
        }

        var ok = JsonResponse(indexJson);
        ok.Headers.ETag = new EntityTagHeaderValue(etag);
        return ok;
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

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

    private sealed class PluginStubState
    {
        public bool Pushed { get; set; }
        public bool Yanked { get; set; }
        public bool Unyanked { get; set; }
    }

    private sealed class RouteStubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }
}

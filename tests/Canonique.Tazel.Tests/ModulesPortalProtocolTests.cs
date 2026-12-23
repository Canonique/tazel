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
using Canonique.Tazel.Portal.ModulesProtocol;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class ModulesPortalProtocolTests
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
        Assert.Equal(new Uri("https://tazel.canoniqueapis.com"), ModuleProtocolConstants.DefaultApiAddress);

        ModuleProtocolValidation.ValidateGroup("com.example.sub_1");
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateGroup(""));
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateGroup("Com.Example"));
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateGroup("com..example"));
        Assert.Throws<ModuleProtocolException>(() => ModuleProtocolValidation.ValidateGroup("com."));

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
        using var defaultClient = new ModulesPortalClient();
        Assert.Equal(ModuleProtocolConstants.DefaultRepositoryAddress, defaultClient.RepositoryAddress);
        Assert.Equal(ModuleProtocolConstants.DefaultApiAddress, defaultClient.ApiAddress);

        Assert.Throws<ModuleProtocolException>(() => new ModulesPortalClient(new Uri("relative/path", UriKind.Relative), null, null, null, null));
        Assert.Throws<ModuleProtocolException>(() => new ModulesPortalClient(new Uri("http://modules.example.com"), null, null, null, null));
        Assert.Throws<ModuleProtocolException>(() => new ModulesPortalClient(new Uri("https://user:pass@modules.example.com"), null, null, null, null));
        Assert.Throws<ModuleProtocolException>(() => new ModulesPortalClient(new Uri("https://modules.example.com?q=1"), null, null, null, null));

        var archiveBytes = Encoding.UTF8.GetBytes("fake-xz-archive-payload");
        var archiveHash = Convert.ToHexStringLower(SHA256.HashData(archiveBytes));
        var sbomJson = "{\"bomFormat\":\"CycloneDX\",\"specVersion\":\"1.6\"}";
        var sbomBytes = Encoding.UTF8.GetBytes(sbomJson);
        var sbomHash = Convert.ToHexStringLower(SHA256.HashData(sbomBytes));

        var manifest = CreateValidModuleManifest(archiveHash, archiveBytes.Length, sbomHash, sbomBytes.Length);
        var manifestJson = JsonSerializer.Serialize(manifest, ModuleProtocolJson.Options);
        var manifestHash = Sha256Hex(manifestJson);
        var indexJson = CreateModuleIndexJson(manifestHash);

        var state = new ModuleStubState();
        using var handler = BuildModuleStubHandler(indexJson, manifestJson, archiveBytes, sbomBytes, state);

        using var anonClient = new ModulesPortalClient(LoopbackRepo, LoopbackApi, handler, null, null);
        Assert.Equal("http://127.0.0.1:18080", anonClient.RepositoryAddress.ToString().TrimEnd('/'));
        Assert.Equal("http://127.0.0.1:18081", anonClient.ApiAddress.ToString().TrimEnd('/'));

        var fetchedIndex = await anonClient.GetIndexAsync("com.example", "dep", token);
        Assert.NotNull(fetchedIndex);
        Assert.False(fetchedIndex!.NotModified);
        Assert.Equal("\"v1\"", fetchedIndex.ETag);
        Assert.Equal(Sha256Hex(indexJson), fetchedIndex.Sha256);

        Assert.True((await anonClient.GetIndexAsync("com.example", "dep", "\"v1\"", token))!.NotModified);
        Assert.Null(await anonClient.GetIndexAsync("com.example", "missing", token));
        await Assert.ThrowsAsync<ModuleProtocolException>(() => anonClient.GetIndexAsync("com.example", "badjson", token));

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

            Assert.Equal(sbomJson, await anonClient.DownloadSbomAsync("versions/0.9.0/manifest.json", fetchedManifest.Manifest, token));
            var noSbomManifest = fetchedManifest.Manifest with { Files = [fetchedManifest.Manifest.Files[0]] };
            Assert.Null(await anonClient.DownloadSbomAsync("versions/0.9.0/manifest.json", noSbomManifest, token));

            await Assert.ThrowsAsync<ModuleProtocolException>(() => anonClient.CheckNamespaceAsync("com.example", token));
            await Assert.ThrowsAsync<ModuleProtocolException>(() => anonClient.PushAsync(manifest, downloaded.FilePath, sbomJson, token));
            await Assert.ThrowsAsync<ModuleProtocolException>(() => anonClient.YankAsync("com.example", "dep", "0.9.0", "bad", token));
            await Assert.ThrowsAsync<ModuleProtocolException>(() => anonClient.UnyankAsync("com.example", "dep", "0.9.0", token));

            using var authedClient = new ModulesPortalClient(LoopbackRepo, LoopbackApi, handler, "tazel_pat_testtoken", "tazel-test/1.0");
            Assert.True((await authedClient.CheckNamespaceAsync("com.example", token)).Allowed);

            await authedClient.PushAsync(manifest, downloaded.FilePath, sbomJson, token);
            Assert.Equal("Bearer tazel_pat_testtoken", state.PushedAuth);
            await authedClient.PushAsync(noSbomManifest, downloaded.FilePath, token);

            await Assert.ThrowsAsync<ModuleProtocolException>(() => authedClient.PushAsync(manifest, Path.Combine(tempDir, "missing.tazel.tar.xz"), sbomJson, token));
            await Assert.ThrowsAsync<ModuleProtocolException>(() => authedClient.PushAsync(manifest, downloaded.FilePath, null, token));
            await Assert.ThrowsAsync<ModuleProtocolException>(() => authedClient.PushAsync(manifest, downloaded.FilePath, "{}", token));

            await authedClient.YankAsync("com.example", "dep", "0.9.0", "security fix", token);
            Assert.Equal("security fix", state.YankedReason);
            await Assert.ThrowsAsync<ModuleProtocolException>(() => authedClient.YankAsync("com.example", "dep", "0.9.0", "  ", token));

            await authedClient.UnyankAsync("com.example", "dep", "0.9.0", token);
            Assert.True(state.UnyankedCalled);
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
        using var handler = new RouteStubHandler((_, _) => Task.FromResult(BuildFailureResponse(mode, realBytes, sbomBytes)));

        using var client = new ModulesPortalClient(LoopbackRepo, LoopbackApi, handler, null, null);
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
            var httpEx = await Assert.ThrowsAsync<ModuleProtocolException>(() => client.GetIndexAsync("com.example", "dep", token));
            Assert.Equal(HttpStatusCode.InternalServerError, httpEx.StatusCode);

            mode = "neterr";
            await Assert.ThrowsAsync<ModuleProtocolException>(() => client.GetIndexAsync("com.example", "dep", token));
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

    private static string CreateModuleIndexJson(string manifestHash)
    {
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
        return JsonSerializer.Serialize(index, ModuleProtocolJson.Options);
    }

    [Fact]
    public async Task ModulesPortalClient_PushesOnlyTheArchiveItsManifestNames_AndNamesAnswersItCannotRead()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("tazel-modulepush-").FullName;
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
            using var client = new ModulesPortalClient(LoopbackRepo, LoopbackApi, handler, "tazel_pat_testtoken", null);
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("fake bytes")));

            var shorter = await Assert.ThrowsAsync<ModuleProtocolException>(() =>
                client.PushAsync(CreateValidModuleManifest(hash, 9, hash, 1), archive, "{}", token));
            Assert.Equal("Local archive size (10) does not match manifest size (9).", shorter.Message);
            var other = await Assert.ThrowsAsync<ModuleProtocolException>(() =>
                client.PushAsync(CreateValidModuleManifest(hash, 10, hash, 1), archive, "{}", token));
            Assert.StartsWith("Local archive SHA-256 (", other.Message, StringComparison.Ordinal);
            Assert.EndsWith($") does not match manifest SHA-256 ({hash}).", other.Message, StringComparison.Ordinal);
            Assert.Empty(sent);

            var status = await Assert.ThrowsAsync<ModuleProtocolException>(() => client.CheckNamespaceAsync("com.example", token));
            Assert.Contains("returned invalid namespace JSON", status.Message, StringComparison.Ordinal);
            var manifest = await Assert.ThrowsAsync<ModuleProtocolException>(() => client.GetManifestAsync("com.example", "dep", "0.9.0",
                new ModuleManifestReference("versions/0.9.0/manifest.json", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("<html>")))), token));
            Assert.Contains("is not a valid module manifest", manifest.Message, StringComparison.Ordinal);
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
    public void ModuleProtocolValidation_SaysWhatIsWrongWithAManifest(string broken, string said)
    {
        var good = CreateValidModuleManifest(new string('a', 64), 1, new string('b', 64), 1);
        ModuleProtocolValidation.ValidateManifest(good with { Dependencies = null!, Homepage = null, GitRepository = null }, good.Group, good.Name, good.Version);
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
            _ => good with { Dependencies = [new ModuleDependency("com.example", "other", "newest")] },
        };

        var error = Assert.Throws<ModuleProtocolException>(() =>
            ModuleProtocolValidation.ValidateManifest(manifest, good.Group, good.Name, good.Version));

        Assert.Contains(said, error.Message, StringComparison.Ordinal);
    }

    private static RouteStubHandler BuildModuleStubHandler(
        string indexJson,
        string manifestJson,
        byte[] archiveBytes,
        byte[] sbomBytes,
        ModuleStubState state)
    {
        var routes = new Dictionary<(HttpMethod Method, string Path), Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>>
        {
            [(HttpMethod.Get, "/com.example/dep/index.json")] = (req, _) => Task.FromResult(IndexResponse(req, indexJson, "\"v1\"")),
            [(HttpMethod.Get, "/com.example/missing/index.json")] = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)),
            [(HttpMethod.Get, "/com.example/badjson/index.json")] = (_, _) => Task.FromResult(JsonResponse("{not-json")),
            [(HttpMethod.Get, "/com.example/dep/versions/0.9.0/manifest.json")] = (_, _) => Task.FromResult(JsonResponse(manifestJson)),
            [(HttpMethod.Get, "/com.example/dep/index.json.sig")] = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ed25519:sig-bytes", Encoding.UTF8, "text/plain") }),
            [(HttpMethod.Get, "/com.example/dep/versions/0.9.0/com.example.dep-0.9.0.tazel.tar.xz")] = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archiveBytes) }),
            [(HttpMethod.Get, "/com.example/dep/versions/0.9.0/com.example.dep-0.9.0.cdx.json")] = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(sbomBytes) }),
            [(HttpMethod.Get, "/v1/portal/namespaces/com.example")] = (_, _) => Task.FromResult(JsonResponse(JsonSerializer.Serialize(new ModuleNamespaceStatus("com.example", true, null), ModuleProtocolJson.Options))),
            [(HttpMethod.Post, "/v1/portal/modules/push")] = async (req, ct) =>
            {
                state.PushedAuth = req.Headers.Authorization?.ToString() ?? "";
                var body = await req.Content!.ReadAsStringAsync(ct).ConfigureAwait(false);
                Assert.Contains("manifest.json", body, StringComparison.Ordinal);
                return new HttpResponseMessage(HttpStatusCode.Created);
            },
            [(HttpMethod.Post, "/v1/portal/modules/yank")] = async (req, ct) =>
            {
                var body = await req.Content!.ReadAsStringAsync(ct).ConfigureAwait(false);
                var yank = JsonSerializer.Deserialize<ModuleYankRequest>(body, ModuleProtocolJson.Options)!;
                Assert.Equal(("com.example", "dep", "0.9.0"), (yank.Group, yank.Name, yank.Version));
                state.YankedReason = yank.Reason;
                return new HttpResponseMessage(HttpStatusCode.OK);
            },
            [(HttpMethod.Post, "/v1/portal/modules/unyank")] = async (req, ct) =>
            {
                var body = await req.Content!.ReadAsStringAsync(ct).ConfigureAwait(false);
                var unyank = JsonSerializer.Deserialize<ModuleUnyankRequest>(body, ModuleProtocolJson.Options)!;
                Assert.Equal(("com.example", "dep", "0.9.0"), (unyank.Group, unyank.Name, unyank.Version));
                state.UnyankedCalled = true;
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

    private static string Sha256Hex(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private sealed class ModuleStubState
    {
        public string PushedAuth { get; set; } = "";
        public string YankedReason { get; set; } = "";
        public bool UnyankedCalled { get; set; }
    }

    private sealed class RouteStubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }
}

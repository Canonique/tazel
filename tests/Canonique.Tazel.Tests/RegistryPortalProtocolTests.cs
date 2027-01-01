// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Reflection;
using System.Text.Json.Serialization;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Packaging;
using Canonique.Tazel.Portal.RegistryProtocol;
using NuGet.Versioning;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class RegistryPortalProtocolTests
{
    private static readonly Uri LoopbackRepo = new("http://127.0.0.1:18080/");
    private static readonly Uri LoopbackApi = new("http://127.0.0.1:18081/");
    private static readonly string SampleSha = new('a', 64);

    // The schemas are written by hand, so this keeps them and the records from growing apart.
    [Fact]
    public void TheSchemasHaveThePropertiesOfTheRecords()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root!.FullName, "Tazel.slnx")))
        {
            root = root.Parent;
        }

        JsonElement Read(string name, string id)
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(root.FullName, "schemas", "registry", "2026", "12", name)));
            Assert.Equal(id, document.RootElement.GetProperty("$id").GetString());
            Assert.Equal("SPDX-License-Identifier: 0BSD", document.RootElement.GetProperty("$comment").GetString());
            return document.RootElement.Clone();
        }

        static void Same<T>(JsonElement schema) => Assert.Equal(
            typeof(T).GetProperties().Select(property => property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name).OfType<string>().Order(StringComparer.Ordinal),
            schema.GetProperty("properties").EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));

        var index = Read("index.json", RegistryProtocolConstants.IndexSchema);
        Same<RegistryIndex>(index);
        var version = index.GetProperty("$defs").GetProperty("version");
        Same<RegistryIndexVersion>(version);
        Same<RegistryManifestReference>(version.GetProperty("properties").GetProperty("manifest"));
        Same<RegistryDependency>(index.GetProperty("$defs").GetProperty("dependency"));

        var manifest = Read("manifest.json", RegistryProtocolConstants.ManifestSchema);
        Same<RegistryManifest>(manifest);
        Same<RegistryFileEntry>(manifest.GetProperty("$defs").GetProperty("file"));
        Same<RegistryDependency>(manifest.GetProperty("$defs").GetProperty("dependency"));

        // What is not there is left out, never null, which the schemas refuse.
        Assert.DoesNotContain("null", JsonSerializer.Serialize(
            new RegistryIndexVersion("1.0.0", DateTimeOffset.UnixEpoch, false, null, null, [], new("versions/1.0.0/manifest.json", SampleSha)), RegistryProtocolJson.Options),
            StringComparison.Ordinal);

        // The patterns agree with the code.
        static bool Takes(JsonElement property, string value) =>
            System.Text.RegularExpressions.Regex.IsMatch(value, property.GetProperty("pattern").GetString()!);
        var path = manifest.GetProperty("$defs").GetProperty("file").GetProperty("properties").GetProperty("path");
        Assert.All(["a.tazel.tar.xz", "versions/0.1.0/manifest.json", "..a/b..", ".hidden"], value => Assert.True(Takes(path, value), value));
        Assert.All(["../a", "a/../b", "a/..", ".", "./a", "/a", "a//b", "a/", "a\\b", "c:a", "a%2e"], value => Assert.False(Takes(path, value), value));
        var repository = manifest.GetProperty("properties").GetProperty("gitRepository");
        Assert.All(["https://example.com/a.git", "HTTPS://example.com", "https://example.com/@a"], value => Assert.True(Takes(repository, value), value));
        Assert.All(["http://example.com", "https://user:secret@example.com/a.git", "https://", "https:///a"], value => Assert.False(Takes(repository, value), value));
    }

    [Fact]
    public void ConstantsAndExceptionConstructorsWork()
    {
        Assert.Equal("https://registry.tazel.net/", RegistryProtocolConstants.DefaultRepositoryAddress.ToString());
        Assert.Equal("https://tazel.canoniqueapis.com/", RegistryProtocolConstants.DefaultApiAddress.ToString());
        Assert.Equal("https://schemas.tazel.net/registry/2026/12/index.json", RegistryProtocolConstants.IndexSchema);
        Assert.Equal("https://schemas.tazel.net/registry/2026/12/manifest.json", RegistryProtocolConstants.ManifestSchema);
        Assert.Equal("module", RegistryProtocolConstants.ModuleKind);
        Assert.Equal("plugin", RegistryProtocolConstants.PluginKind);

        using var defaultClient = new RegistryPortalClient();
        Assert.Equal("https://registry.tazel.net/", defaultClient.RepositoryAddress.ToString());
        Assert.Equal("https://tazel.canoniqueapis.com/", defaultClient.ApiAddress.ToString());

        Assert.Null(new RegistryProtocolException().StatusCode);
        Assert.Equal("msg", new RegistryProtocolException("msg").Message);
        var inner = new InvalidOperationException("cause");
        Assert.Same(inner, new RegistryProtocolException("wrap", inner).InnerException);
        Assert.Equal(HttpStatusCode.Forbidden, new RegistryProtocolException("denied", HttpStatusCode.Forbidden).StatusCode);
    }

    [Fact]
    public void ValidatesKindsIdentitiesPathsAndPluginApiCompatibility()
    {
        RegistryProtocolValidation.ValidateKind("module");
        RegistryProtocolValidation.ValidateKind("plugin");
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateKind("other"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateKind(""));

        RegistryProtocolValidation.ValidateGroup("com.example.tools");
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateGroup(""));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateGroup("Com.Example"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateGroup("com..example"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateGroup("com.example."));

        RegistryProtocolValidation.ValidateName("my_pkg-1.0+a");
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateName("."));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateName(".."));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateName("bad/name"));

        RegistryProtocolValidation.ValidateVersion("1.2.3-rc.1");
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateVersion("not-a-ver"));

        RegistryProtocolValidation.ValidateSha256(SampleSha, "ctx");
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateSha256("ABCDEF", "ctx"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateSha256(new string('Z', 64), "ctx"));

        Assert.Equal("versions/1.0.0/manifest.json", RegistryProtocolValidation.ValidateRelativePath("./versions/./1.0.0/manifest.json", "p"));
        Assert.Equal("versions/1.0.0/a.tazel.tar.xz", RegistryProtocolValidation.ResolveContainedPath("versions/1.0.0", "a.tazel.tar.xz", "p"));
        Assert.Equal("a.tazel.tar.xz", RegistryProtocolValidation.ResolveContainedPath("", "a.tazel.tar.xz", "p"));
        Assert.Equal("a.tazel.tar.xz", RegistryProtocolValidation.ResolveContainedPath("/", "a.tazel.tar.xz", "p"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateRelativePath("", "p"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateRelativePath("/abs", "p"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateRelativePath("a\\b", "p"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateRelativePath("a?b=1", "p"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateRelativePath("a#frag", "p"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateRelativePath("https://x/y", "p"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateRelativePath("../escape", "p"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateRelativePath("%2e%2e/escape", "p"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateRelativePath("a%2fb/file", "p"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateRelativePath("./.", "p"));

        var pluginManifest = MakePluginManifest("1.0.0", SampleSha, 10, pluginApi: "[0.9.0, 1.0.0)");
        Assert.True(RegistryProtocolValidation.IsCompatibleWithPluginApi(pluginManifest, NuGetVersion.Parse("0.9.1")));
        Assert.False(RegistryProtocolValidation.IsCompatibleWithPluginApi(pluginManifest, NuGetVersion.Parse("1.0.0")));
        Assert.False(RegistryProtocolValidation.IsCompatibleWithPluginApi(MakeModuleManifest("1.0.0", SampleSha, 10), NuGetVersion.Parse("0.9.1")));
    }

    [Fact]
    public void EnforcesLicensePolicyRecommendationsAndRejectsDeprecatedSpdx()
    {
        // Standard SPDX license in License -> valid, no warnings.
        Assert.Empty(RegistryProtocolValidation.CheckLicense("MIT OR Apache-2.0", null));

        // Non-SPDX license in LicenseFile -> valid, no warnings.
        Assert.Empty(RegistryProtocolValidation.CheckLicense(null, "LICENSES/EF-1.0.txt"));

        // Both License and LicenseFile -> valid, no warnings (even for non-SPDX).
        Assert.Empty(RegistryProtocolValidation.CheckLicense("EF-1.0", "LICENSES/EF-1.0.txt"));
        Assert.Empty(RegistryProtocolValidation.CheckLicense("Elemental Formation 1.0", "LICENSES/EF-1.0.txt"));

        // Non-SPDX in License alone -> warning (not error), recommends licenseFile.
        var nonSpdxWarnings = RegistryProtocolValidation.CheckLicense("EF-1.0", null);
        Assert.Single(nonSpdxWarnings);
        Assert.Contains("licenseFile", nonSpdxWarnings[0], StringComparison.Ordinal);

        var freeformWarnings = RegistryProtocolValidation.CheckLicense("Elemental Formation 1.0", null);
        Assert.Single(freeformWarnings);
        Assert.Contains("licenseFile", freeformWarnings[0], StringComparison.Ordinal);

        // Known SPDX license placed only in LicenseFile -> warning (not error), recommends license.
        var spdxFileWarnings = RegistryProtocolValidation.CheckLicense(null, "LICENSE", licenseFileIsSpdx: true);
        Assert.Single(spdxFileWarnings);
        Assert.Contains("'license'", spdxFileWarnings[0], StringComparison.Ordinal);

        // Both missing -> error.
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.CheckLicense(null, null));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.CheckLicense("   ", "  "));

        // Deprecated SPDX identifier -> error naming canonical replacement.
        var deprecated = Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.CheckLicense("GPL-2.0+", null));
        Assert.Contains("GPL-2.0-or-later", deprecated.Message, StringComparison.Ordinal);

        // Invalid licenseFile path -> error.
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.CheckLicense(null, "../LICENSE"));
    }

    [Fact]
    public void ValidatesIndexAndManifestKindIsolationAndErrors()
    {
        var moduleIndex = new RegistryIndex(
            RegistryProtocolConstants.IndexSchema,
            1,
            RegistryProtocolConstants.ModuleKind,
            "com.example",
            "dep",
            [
                new RegistryIndexVersion("1.0.0-rc.1", DateTimeOffset.UnixEpoch, false, null, null, [], new RegistryManifestReference("versions/1.0.0-rc.1/manifest.json", SampleSha)),
                new RegistryIndexVersion("1.0.0", DateTimeOffset.UnixEpoch, false, null, null, [new RegistryDependency("com.example", "base", "[1.0.0, 2.0.0)")], new RegistryManifestReference("versions/1.0.0/manifest.json", SampleSha)),
                new RegistryIndexVersion("2.0.0", DateTimeOffset.UnixEpoch, true, DateTimeOffset.UnixEpoch, "broken", [], new RegistryManifestReference("versions/2.0.0/manifest.json", SampleSha)),
            ]);

        RegistryProtocolValidation.ValidateIndex(moduleIndex, "com.example", "dep", RegistryProtocolConstants.ModuleKind);
        Assert.Equal("1.0.0", RegistryProtocolValidation.SelectHighestVersion(moduleIndex)!.Version);

        // Kind mismatch rejected.
        Assert.Throws<RegistryProtocolException>(() =>
            RegistryProtocolValidation.ValidateIndex(moduleIndex, "com.example", "dep", RegistryProtocolConstants.PluginKind));
        // Wrong schema / identity / duplicate version / null versions / bad dep rejected.
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateIndex(moduleIndex with { SchemaVersion = 99 }, "com.example", "dep"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateIndex(moduleIndex with { Name = "other" }, "com.example", "dep"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateIndex(moduleIndex with { Versions = null! }, "com.example", "dep"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateIndex(
            moduleIndex with { Versions = [moduleIndex.Versions[0], moduleIndex.Versions[0]] }, "com.example", "dep"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateIndex(
            moduleIndex with { Versions = [moduleIndex.Versions[0] with { Manifest = null! }] }, "com.example", "dep"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateIndex(
            moduleIndex with { Versions = [moduleIndex.Versions[0] with { Dependencies = [new RegistryDependency("com.example", "b", "not-a-range")] }] }, "com.example", "dep"));

        // Module vs plugin manifest rules.
        var moduleManifest = MakeModuleManifest("1.0.0", SampleSha, 100);
        RegistryProtocolValidation.ValidateManifest(moduleManifest, "com.example", "dep", "1.0.0", RegistryProtocolConstants.ModuleKind);
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateManifest(moduleManifest, "com.example", "dep", "1.0.0", RegistryProtocolConstants.PluginKind));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateManifest(moduleManifest with { PluginApi = "[0.9.0, )" }, "com.example", "dep", "1.0.0"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateManifest(moduleManifest with { RunsPrograms = false }, "com.example", "dep", "1.0.0"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateManifest(moduleManifest with { SchemaVersion = 2 }, "com.example", "dep", "1.0.0"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateManifest(moduleManifest with { Version = "2.0.0" }, "com.example", "dep", "1.0.0"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateManifest(moduleManifest with { Description = "" }, "com.example", "dep", "1.0.0"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateManifest(moduleManifest with { Authors = [] }, "com.example", "dep", "1.0.0"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateManifest(moduleManifest with { Homepage = "http://insecure.example" }, "com.example", "dep", "1.0.0"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateManifest(moduleManifest with { GitRepository = "https://user:pass@example.com/r.git" }, "com.example", "dep", "1.0.0"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateManifest(moduleManifest with { Tazel = "bad-range" }, "com.example", "dep", "1.0.0"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateManifest(moduleManifest with { Files = [] }, "com.example", "dep", "1.0.0"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateManifest(
            moduleManifest with { Files = [new RegistryFileEntry("archive", "a.tar.gz", 10, SampleSha)] }, "com.example", "dep", "1.0.0"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateManifest(
            moduleManifest with { Files = [new RegistryFileEntry("archive", "a.tazel.tar.xz", 0, SampleSha)] }, "com.example", "dep", "1.0.0"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateManifest(
            moduleManifest with { Files = [new RegistryFileEntry("archive", "a.tazel.tar.xz", RegistryProtocolConstants.MaxArchiveSizeBytes + 1, SampleSha)] }, "com.example", "dep", "1.0.0"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateManifest(
            moduleManifest with { Files = [new RegistryFileEntry("unknown", "a.tazel.tar.xz", 10, SampleSha)] }, "com.example", "dep", "1.0.0"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateManifest(
            moduleManifest with
            {
                Files =
                [
                    new RegistryFileEntry("archive", "a.tazel.tar.xz", 10, SampleSha),
                    new RegistryFileEntry("sbom", "a.cdx.json", 10, SampleSha),
                    new RegistryFileEntry("sbom", "b.cdx.json", 10, SampleSha),
                ],
            }, "com.example", "dep", "1.0.0"));

        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateIndex(
            moduleIndex with { Versions = [null!] }, "com.example", "dep"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateIndex(
            moduleIndex with { Versions = [moduleIndex.Versions[0] with { Dependencies = [null!] }] }, "com.example", "dep"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateManifest(
            moduleManifest with { Files = [null!] }, "com.example", "dep", "1.0.0"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateManifest(
            moduleManifest with
            {
                Files =
                [
                    new RegistryFileEntry("archive", "a.tazel.tar.xz", 10, SampleSha),
                    new RegistryFileEntry("sbom", "a.cdx.json", RegistryProtocolConstants.MaxSbomSizeBytes + 1, SampleSha),
                ],
            }, "com.example", "dep", "1.0.0"));

        var pluginManifest = MakePluginManifest("1.0.0", SampleSha, 100);
        RegistryProtocolValidation.ValidateManifest(pluginManifest, "com.example", "dep", "1.0.0", RegistryProtocolConstants.PluginKind);
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateManifest(pluginManifest with { PluginApi = null }, "com.example", "dep", "1.0.0"));
    }

    [Fact]
    public void CoversValidationEdgeBranches()
    {
        // Relative path collapsing an inner ".." without escaping root.
        Assert.Equal("a/c.txt", RegistryProtocolValidation.ValidateRelativePath("a/b/../c.txt", "p"));

        // Empty name, empty version, null SHA-256, digit/underscore group, invalid non-start group char.
        RegistryProtocolValidation.ValidateGroup("com.ex_1.a2");
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateGroup("com.a-b"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateName(""));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateVersion(""));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateSha256(null!, "ctx"));

        // License suggestions (typo of MIT) and non-SPDX without suggestion.
        var typoWarnings = RegistryProtocolValidation.CheckLicense("MITT", null);
        Assert.Single(typoWarnings);
        Assert.Contains("did you mean", typoWarnings[0], StringComparison.Ordinal);
        var unknownWarnings = RegistryProtocolValidation.CheckLicense("ZZZ-CUSTOM-999", null);
        Assert.Single(unknownWarnings);

        // PluginApi compatibility with null/invalid range.
        var plugin = MakePluginManifest("1.0.0", SampleSha, 100);
        Assert.False(RegistryProtocolValidation.IsCompatibleWithPluginApi(plugin with { PluginApi = null }, NuGetVersion.Parse("0.9.0")));
        Assert.False(RegistryProtocolValidation.IsCompatibleWithPluginApi(plugin with { PluginApi = "bad-range" }, NuGetVersion.Parse("0.9.0")));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateManifest(plugin with { PluginApi = "bad-range" }, "com.example", "dep", "1.0.0"));

        // SelectHighestVersion when only prereleases exist or all are yanked.
        var preOnly = new RegistryIndex(
            RegistryProtocolConstants.IndexSchema, 1, RegistryProtocolConstants.ModuleKind, "com.example", "dep",
            [new RegistryIndexVersion("1.0.0-alpha.1", DateTimeOffset.UnixEpoch, false, null, null, [], new RegistryManifestReference("versions/1.0.0-alpha.1/manifest.json", SampleSha))]);
        Assert.Equal("1.0.0-alpha.1", RegistryProtocolValidation.SelectHighestVersion(preOnly)!.Version);
        Assert.Null(RegistryProtocolValidation.SelectHighestVersion(preOnly with { Versions = [preOnly.Versions[0] with { Yanked = true }] }));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateIndex(preOnly with { Group = "org.other" }, "com.example", "dep"));

        // Manifest identity/metadata/files edge branches.
        var mod = MakeModuleManifest("1.0.0", SampleSha, 100);
        RegistryProtocolValidation.ValidateManifest(mod with { Tazel = "[0.9.0, 1.0.0)", Homepage = "https://example.com" }, "com.example", "dep", "1.0.0");
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateManifest(mod with { Group = "org.other" }, "com.example", "dep", "1.0.0"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateManifest(mod with { Name = "other" }, "com.example", "dep", "1.0.0"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateManifest(mod with { Authors = null! }, "com.example", "dep", "1.0.0"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateManifest(mod with { Authors = ["  "] }, "com.example", "dep", "1.0.0"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateManifest(mod with { Homepage = "not a uri" }, "com.example", "dep", "1.0.0"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateManifest(mod with { Dependencies = [new RegistryDependency("com.example", "b", "")] }, "com.example", "dep", "1.0.0"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateManifest(mod with { Files = null! }, "com.example", "dep", "1.0.0"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateManifest(
            mod with { Files = [new RegistryFileEntry("sbom", "a.cdx.json", 10, SampleSha)] }, "com.example", "dep", "1.0.0"));
        Assert.Throws<RegistryProtocolException>(() => RegistryProtocolValidation.ValidateManifest(
            mod with
            {
                Files =
                [
                    new RegistryFileEntry("archive", "a.tazel.tar.xz", 10, SampleSha),
                    new RegistryFileEntry("archive", "b.tazel.tar.xz", 10, SampleSha),
                ],
            }, "com.example", "dep", "1.0.0"));
    }

    [Fact]
    public async Task ClientReadsVerifiesAndDownloadsPackages()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Directory.CreateTempSubdirectory("tazel-regproto-").FullName;
        try
        {
            var (archivePath, archiveBytes, archiveSha, sbomText, sbomBytes, manifest, manifestJson, index, indexJson) =
                await CreateSamplePackageFixtureAsync(tempDir, ct);

            using var handler = new StubHandler(req =>
            {
                var path = req.RequestUri!.AbsolutePath;
                return path switch
                {
                    "/com.example/missing/index.json" => new HttpResponseMessage(HttpStatusCode.NotFound),
                    "/com.example/dep/index.json" when req.Headers.IfNoneMatch.ToString() == "\"v1\"" => new HttpResponseMessage(HttpStatusCode.NotModified),
                    "/com.example/dep/index.json" => WithETag(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(indexJson, Encoding.UTF8, "application/json") }, "\"v1\""),
                    "/com.example/dep/versions/1.0.0/manifest.json" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(manifestJson, Encoding.UTF8, "application/json") },
                    "/com.example/dep/versions/1.0.0/com.example.dep-1.0.0.tazel.tar.xz" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archiveBytes) },
                    "/com.example/dep/versions/1.0.0/com.example.dep-1.0.0.cdx.json" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(sbomBytes) },
                    _ => new HttpResponseMessage(HttpStatusCode.InternalServerError),
                };
            });

            using var client = new RegistryPortalClient(LoopbackRepo, LoopbackApi, handler, "tazel_pat_test", "test-agent/1.0");
            Assert.Equal("com.example/dep/index.json", RegistryPortalClient.IndexPath("com.example", "dep"));
            Assert.Null(await client.GetIndexAsync("com.example", "missing", ct));

            var fetchedIndex = await client.GetIndexAsync("com.example", "dep", ct);
            Assert.Equal("\"v1\"", fetchedIndex!.ETag);
            Assert.Equal(RegistryProtocolConstants.ModuleKind, fetchedIndex.Index!.Kind);
            Assert.True((await client.GetIndexAsync("com.example", "dep", RegistryProtocolConstants.ModuleKind, "\"v1\"", ct))!.NotModified);

            var fetchedManifest = await client.GetManifestAsync("com.example", "dep", "1.0.0", index.Versions[0].Manifest, ct);
            Assert.Equal("LICENSES/EF-1.0.txt", fetchedManifest.Manifest.LicenseFile);

            var downloaded = await client.DownloadArchiveAsync("versions/1.0.0/manifest.json", fetchedManifest.Manifest, Path.Combine(tempDir, "dl"), ct);
            Assert.Equal(archiveSha, downloaded.Sha256);
            Assert.Equal(archiveBytes.Length, downloaded.Size);
            Assert.Equal(sbomText, await client.DownloadSbomAsync("versions/1.0.0/manifest.json", fetchedManifest.Manifest, ct));
            Assert.Null(await client.DownloadSbomAsync("versions/1.0.0/manifest.json", MakeModuleManifest("1.0.0", archiveSha, archiveBytes.Length), ct));
            Assert.True(File.Exists(archivePath));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ClientChecksNamespacePublishesYanksAndEnforcesGuards()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Directory.CreateTempSubdirectory("tazel-regpub-").FullName;
        try
        {
            var (archivePath, archiveBytes, archiveSha, sbomText, _, manifest, _, _, _) =
                await CreateSamplePackageFixtureAsync(tempDir, ct);

            var requests = new List<string>();
            using var handler = new StubHandler(req =>
            {
                var path = req.RequestUri!.AbsolutePath;
                requests.Add($"{req.Method} {path}");
                if (path == "/v1/portal/namespaces/com.example")
                {
                    var ns = JsonSerializer.Serialize(new RegistryNamespaceStatus("com.example", true, "Jane", null), RegistryProtocolJson.Options);
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ns, Encoding.UTF8, "application/json") };
                }

                return path is "/v1/portal/registry/push" or "/v1/portal/registry/yank" or "/v1/portal/registry/unyank"
                    ? new HttpResponseMessage(HttpStatusCode.OK)
                    : new HttpResponseMessage(HttpStatusCode.InternalServerError);
            });

            using var client = new RegistryPortalClient(LoopbackRepo, LoopbackApi, handler, "tazel_pat_test", "test-agent/1.0");
            Assert.True((await client.CheckNamespaceAsync("com.example", ct)).Authorized);

            await client.PushAsync(manifest, archivePath, sbomText, ct);
            await client.PushAsync(MakeModuleManifest("1.0.0", archiveSha, archiveBytes.Length), archivePath, ct);
            await client.YankAsync(RegistryProtocolConstants.ModuleKind, "com.example", "dep", "1.0.0", "bad release", ct);
            await client.UnyankAsync(RegistryProtocolConstants.ModuleKind, "com.example", "dep", "1.0.0", ct);

            Assert.Contains("POST /v1/portal/registry/push", requests);
            Assert.Contains("POST /v1/portal/registry/yank", requests);
            Assert.Contains("POST /v1/portal/registry/unyank", requests);

            Assert.Throws<RegistryProtocolException>(() => new RegistryPortalClient(new Uri("relative", UriKind.Relative), null, handler, null, null));
            Assert.Throws<RegistryProtocolException>(() => new RegistryPortalClient(new Uri("http://registry.example.com"), null, handler, null, null));
            Assert.Throws<RegistryProtocolException>(() => new RegistryPortalClient(new Uri("https://u:p@registry.example.com"), null, handler, null, null));

            await Assert.ThrowsAsync<RegistryProtocolException>(() => client.YankAsync(RegistryProtocolConstants.ModuleKind, "com.example", "dep", "1.0.0", "  ", ct));
            await Assert.ThrowsAsync<RegistryProtocolException>(() => client.PushAsync(manifest, Path.Combine(tempDir, "nope.tazel.tar.xz"), sbomText, ct));
            await Assert.ThrowsAsync<RegistryProtocolException>(() => client.PushAsync(manifest, archivePath, null, ct));
            await Assert.ThrowsAsync<RegistryProtocolException>(() => client.PushAsync(manifest, archivePath, "wrong-sbom", ct));

            using var unauth = new RegistryPortalClient(LoopbackRepo, LoopbackApi, handler, null, null);
            await Assert.ThrowsAsync<RegistryProtocolException>(() => unauth.CheckNamespaceAsync("com.example", ct));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ClientHandlesTransportCorruptionAndSizeMismatchErrors()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Directory.CreateTempSubdirectory("tazel-regerr-").FullName;
        try
        {
            var payload = Encoding.UTF8.GetBytes("1234567890");
            var payloadSha = Convert.ToHexStringLower(SHA256.HashData(payload));
            var badJson = "{not-json";
            var badJsonSha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(badJson)));
            var nullSha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("null")));

            var archivePath = Path.Combine(tempDir, "com.example.dep-1.0.0.tazel.tar.xz");
            await File.WriteAllBytesAsync(archivePath, payload, ct);

            Func<HttpRequestMessage, HttpResponseMessage> responder = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError);
            using var handler = new StubHandler(req => responder(req));
            using var client = new RegistryPortalClient(LoopbackRepo, LoopbackApi, handler, "tazel_pat_test", null);

            // HTTP 500 + HttpRequestException.
            await Assert.ThrowsAsync<RegistryProtocolException>(() => client.GetIndexAsync("com.example", "dep", ct));
            responder = _ => throw new HttpRequestException("network down");
            await Assert.ThrowsAsync<RegistryProtocolException>(() => client.GetIndexAsync("com.example", "dep", ct));

            // Bad/empty index JSON.
            responder = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(badJson) };
            await Assert.ThrowsAsync<RegistryProtocolException>(() => client.GetIndexAsync("com.example", "dep", ct));
            responder = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("null") };
            await Assert.ThrowsAsync<RegistryProtocolException>(() => client.GetIndexAsync("com.example", "dep", ct));

            // Bad/empty manifest JSON & namespace JSON.
            responder = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(badJson) };
            await Assert.ThrowsAsync<RegistryProtocolException>(() => client.GetManifestAsync("com.example", "dep", "1.0.0", new RegistryManifestReference("versions/1.0.0/manifest.json", badJsonSha), ct));
            await Assert.ThrowsAsync<RegistryProtocolException>(() => client.CheckNamespaceAsync("com.example", ct));
            responder = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("null") };
            await Assert.ThrowsAsync<RegistryProtocolException>(() => client.GetManifestAsync("com.example", "dep", "1.0.0", new RegistryManifestReference("versions/1.0.0/manifest.json", nullSha), ct));
            await Assert.ThrowsAsync<RegistryProtocolException>(() => client.CheckNamespaceAsync("com.example", ct));

            // DownloadArchiveAsync: oversized, undersized, and SHA mismatch.
            var manifest = MakeModuleManifest("1.0.0", payloadSha, payload.Length);
            responder = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[payload.Length + 5]) };
            await Assert.ThrowsAsync<RegistryProtocolException>(() => client.DownloadArchiveAsync("manifest.json", manifest, tempDir, ct));
            responder = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[payload.Length - 2]) };
            await Assert.ThrowsAsync<RegistryProtocolException>(() => client.DownloadArchiveAsync("manifest.json", manifest, tempDir, ct));
            responder = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes("0987654321")) };
            await Assert.ThrowsAsync<RegistryProtocolException>(() => client.DownloadArchiveAsync("manifest.json", manifest, tempDir, ct));

            // DownloadSbomAsync: oversized, undersized, and SHA mismatch.
            var sbomManifest = manifest with
            {
                Files =
                [
                    manifest.Files[0],
                    new RegistryFileEntry("sbom", "a.cdx.json", payload.Length, payloadSha),
                ],
            };
            responder = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[payload.Length + 5]) };
            await Assert.ThrowsAsync<RegistryProtocolException>(() => client.DownloadSbomAsync("manifest.json", sbomManifest, ct));
            responder = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[2]) };
            await Assert.ThrowsAsync<RegistryProtocolException>(() => client.DownloadSbomAsync("manifest.json", sbomManifest, ct));
            responder = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes("0987654321")) };
            await Assert.ThrowsAsync<RegistryProtocolException>(() => client.DownloadSbomAsync("manifest.json", sbomManifest, ct));

            // Manifest SHA mismatch + PushAsync: local archive size mismatch & SHA mismatch.
            responder = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
            await Assert.ThrowsAsync<RegistryProtocolException>(() =>
                client.GetManifestAsync("com.example", "dep", "1.0.0", new RegistryManifestReference("versions/1.0.0/manifest.json", SampleSha), ct));
            await Assert.ThrowsAsync<RegistryProtocolException>(() => client.PushAsync(MakeModuleManifest("1.0.0", payloadSha, payload.Length + 1), archivePath, ct));
            await Assert.ThrowsAsync<RegistryProtocolException>(() => client.PushAsync(MakeModuleManifest("1.0.0", SampleSha, payload.Length), archivePath, ct));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static HttpResponseMessage WithETag(HttpResponseMessage response, string etag)
    {
        response.Headers.ETag = new EntityTagHeaderValue(etag);
        return response;
    }

    private static async Task<(string ArchivePath, byte[] ArchiveBytes, string ArchiveSha, string SbomText, byte[] SbomBytes, RegistryManifest Manifest, string ManifestJson, RegistryIndex Index, string IndexJson)> CreateSamplePackageFixtureAsync(
        string tempDir,
        CancellationToken ct)
    {
        var archiveBytes = Encoding.UTF8.GetBytes("fake-xz-archive-payload");
        var archivePath = Path.Combine(tempDir, "com.example.dep-1.0.0.tazel.tar.xz");
        await File.WriteAllBytesAsync(archivePath, archiveBytes, ct);
        var archiveSha = Sha256Sums.Sha256(archivePath);

        var sbomText = "{\"bomFormat\":\"CycloneDX\",\"specVersion\":\"1.6\"}";
        var sbomBytes = Encoding.UTF8.GetBytes(sbomText);
        var sbomSha = Convert.ToHexStringLower(SHA256.HashData(sbomBytes));

        var manifest = new RegistryManifest(
            RegistryProtocolConstants.ManifestSchema,
            1,
            RegistryProtocolConstants.ModuleKind,
            "com.example",
            "dep",
            "1.0.0",
            "Example module.",
            null,
            ["Jane Doe"],
            "https://example.com",
            "https://github.com/example/dep.git",
            "[0.9.0, )",
            [],
            [
                new RegistryFileEntry("archive", "com.example.dep-1.0.0.tazel.tar.xz", archiveBytes.Length, archiveSha),
                new RegistryFileEntry("sbom", "com.example.dep-1.0.0.cdx.json", sbomBytes.Length, sbomSha),
            ],
            LicenseFile: "LICENSES/EF-1.0.txt");
        var manifestJson = JsonSerializer.Serialize(manifest, RegistryProtocolJson.Options);
        var manifestSha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(manifestJson)));

        var index = new RegistryIndex(
            RegistryProtocolConstants.IndexSchema,
            1,
            RegistryProtocolConstants.ModuleKind,
            "com.example",
            "dep",
            [new RegistryIndexVersion("1.0.0", DateTimeOffset.UnixEpoch, false, null, null, [], new RegistryManifestReference("versions/1.0.0/manifest.json", manifestSha))]);
        var indexJson = JsonSerializer.Serialize(index, RegistryProtocolJson.Options);

        return (archivePath, archiveBytes, archiveSha, sbomText, sbomBytes, manifest, manifestJson, index, indexJson);
    }

    private static RegistryManifest MakeModuleManifest(string version, string sha, long size) =>
        new(
            RegistryProtocolConstants.ManifestSchema,
            1,
            RegistryProtocolConstants.ModuleKind,
            "com.example",
            "dep",
            version,
            "A module.",
            "MIT",
            ["Jane Doe"],
            null,
            null,
            null,
            [],
            [new RegistryFileEntry("archive", $"com.example.dep-{version}.tazel.tar.xz", size, sha)]);

    private static RegistryManifest MakePluginManifest(string version, string sha, long size, string pluginApi = "[0.9.0, 1.0.0)") =>
        new(
            RegistryProtocolConstants.ManifestSchema,
            1,
            RegistryProtocolConstants.PluginKind,
            "com.example",
            "dep",
            version,
            "A plugin.",
            "MIT",
            ["Jane Doe"],
            null,
            null,
            null,
            [],
            [new RegistryFileEntry("archive", $"com.example.dep-{version}.tazel.tar.xz", size, sha)],
            PluginApi: pluginApi,
            RunsPrograms: false);

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}

// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Portal;
using Canonique.Tazel.Project;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>What the client of Tazel Portal Modules sends, keeps and refuses, against a handler that answers for the portal.</summary>
public sealed class PortalModulesClientTests : IDisposable
{
    private const string Base = "https://modules.example";
    private const string Archive = "com.example.util-1.2.0.tazel.tar.xz";
    private const string Path12 = Base + "/com.example/util/1.2.0/" + Archive;
    private const string Manifest = Base + "/com.example/util/com.example.util-manifest.json";
    private const string Index = """{"group":"com.example","module":"util","versions":[]}""";

    private readonly string _root = Directory.CreateTempSubdirectory("tazel-portal-").FullName;
    private readonly Portal _portal = new();

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _portal.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private PortalModulesClient Client(bool offline = false, string? vendor = null, string? token = null) =>
        new(new Uri(Base), _portal, vendor, offline, token: token, cache: Path.Combine(_root, "cache"));

    private static string Sha(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    [Fact]
    public async Task ADownloadedArchiveMatchesItsSumsAndIsKeptWithThem()
    {
        _portal.Answers[Path12] = (HttpStatusCode.OK, "archive", null);
        _portal.Answers[Path12 + ".sha256sums"] = (HttpStatusCode.OK, $"{Sha("archive")}  {Archive}\n", null);
        using var client = Client(token: "secret");

        var (file, sum) = await client.DownloadAsync("com.example", "util", "1.2.0", Path.Combine(_root, "out"), Cancel);

        Assert.Equal(Sha("archive"), sum);
        Assert.Equal("archive", await File.ReadAllTextAsync(file, Cancel));
        Assert.Equal($"{sum}  {Archive}\n", await File.ReadAllTextAsync(file + ".sha256sums", Cancel));
        Assert.All(_portal.Authorizations, value => Assert.Equal("Bearer secret", value));
    }

    [Theory]
    [InlineData(null, null, Path12 + ".sha256sums is not there")]
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000  other\n", null, ".sha256sums does not name " + Archive)]
    [InlineData("right", HttpStatusCode.Forbidden, Path12 + " answered 403")]
    [InlineData("wrong", HttpStatusCode.OK, ", and its .sha256sums says 0000")]
    public async Task AnArchiveThatCannotBeCheckedIsNotKept(string? sums, HttpStatusCode? status, string said)
    {
        if (sums is not null)
        {
            var text = sums switch
            {
                "right" => $"{Sha("archive")}  {Archive}\n",
                "wrong" => $"{new string('0', 64)}  {Archive}\n",
                _ => sums,
            };
            _portal.Answers[Path12 + ".sha256sums"] = (HttpStatusCode.OK, text, null);
        }

        if (status is { } answer)
        {
            _portal.Answers[Path12] = (answer, "archive", null);
        }

        using var client = Client();
        var directory = Path.Combine(_root, "out");

        var error = await Assert.ThrowsAsync<ProjectException>(() => client.DownloadAsync("com.example", "util", "1.2.0", directory, Cancel));

        Assert.Contains(said, error.Message, StringComparison.Ordinal);
        Assert.True(!Directory.Exists(directory) || Directory.GetFiles(directory).Length == 0);
    }

    [Fact]
    public async Task TheSumOfAVersionComesFromVendorWhenItIsThereElseFromThePortal()
    {
        var vendor = Path.Combine(_root, "vendor");
        Directory.CreateDirectory(vendor);
        await File.WriteAllTextAsync(Path.Combine(vendor, Archive + ".sha256sums"), $"{Sha("vendored")}  {Archive}\n", Cancel);
        using var vendored = Client(vendor: vendor);
        using var plain = Client();

        Assert.Equal(Sha("vendored"), await vendored.ArchiveSha256Async("com.example", "util", "1.2.0", Cancel));
        Assert.Empty(_portal.Asked);
        var missing = await Assert.ThrowsAsync<ProjectException>(() => plain.ArchiveSha256Async("com.example", "util", "1.2.0", Cancel));
        Assert.Equal(Path12 + ".sha256sums is not there", missing.Message);

        _portal.Answers[Path12 + ".sha256sums"] = (HttpStatusCode.OK, $"{Sha("x")}  unrelated\n", null);
        var unnamed = await Assert.ThrowsAsync<ProjectException>(() => plain.ArchiveSha256Async("com.example", "util", "1.2.0", Cancel));
        Assert.EndsWith(".sha256sums does not name " + Archive, unnamed.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AManifestIsKeptAndAskedForAgainByItsETag()
    {
        _portal.Answers[Manifest] = (HttpStatusCode.OK, Index, "\"v1\"");
        using var client = Client();

        Assert.Equal(Index, await client.ManifestTextAsync("com.example", "util", Cancel));
        _portal.Answers[Manifest] = (HttpStatusCode.NotModified, "", null);
        Assert.Equal(Index, await client.ManifestTextAsync("com.example", "util", Cancel));
        Assert.Equal([null, "\"v1\""], _portal.Conditions);

        // A server that stops sending a tag is asked without one from then on.
        _portal.Answers[Manifest] = (HttpStatusCode.OK, Index + " ", null);
        Assert.Equal(Index + " ", await client.ManifestTextAsync("com.example", "util", Cancel));
        await client.ManifestTextAsync("com.example", "util", Cancel);
        Assert.Null(_portal.Conditions[^1]);

        // Offline, the kept one is read and the portal is not asked.
        var asked = _portal.Asked.Count;
        using var offline = Client(offline: true);
        Assert.Equal(Index + " ", await offline.ManifestTextAsync("com.example", "util", Cancel));
        Assert.Equal(asked, _portal.Asked.Count);
        var missing = await Assert.ThrowsAsync<ProjectException>(() => offline.ManifestTextAsync("com.example", "other", Cancel));
        Assert.EndsWith("it is in neither vendor/ nor the cache, and this command is offline", missing.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task APortalThatCannotBeReachedOrSendsNonsenseIsNamed()
    {
        using var client = new PortalModulesClient(new Uri(Base), _portal);
        _portal.Answers[Manifest] = (HttpStatusCode.OK, "<html>", null);

        var nonsense = await Assert.ThrowsAsync<ProjectException>(() => client.ManifestAsync("com.example", "util", Cancel));
        Assert.StartsWith($"{Manifest} is not what Tazel Portal Modules serves: ", nonsense.Message, StringComparison.Ordinal);

        _portal.Unreachable = true;
        var unreachable = await Assert.ThrowsAsync<ProjectException>(() => client.ManifestAsync("com.example", "util", Cancel));
        Assert.Contains("cannot be reached: no route", unreachable.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Com.Example", "util", "1.0.0", "is not a group")]
    [InlineData("com.example", "..", "1.0.0", "is not the name of a module")]
    [InlineData("com.example", "a/b", "1.0.0", "is not the name of a module")]
    [InlineData("com.example", "util", "1.0", "'1.0' is not a SemVer version")]
    public async Task ANameThatCannotBeAPathIsNeverAskedFor(string group, string module, string version, string said)
    {
        using var client = Client();

        var error = await Assert.ThrowsAsync<ProjectException>(() => client.DownloadAsync(group, module, version, _root, Cancel));

        Assert.Contains(said, error.Message, StringComparison.Ordinal);
        Assert.Empty(_portal.Asked);
    }

    [Fact]
    public void APortalOverPlainHttpIsRefusedUnlessItIsThisMachine()
    {
        var error = Assert.Throws<ProjectException>(() => new PortalModulesClient(new Uri("http://modules.example")));

        Assert.StartsWith("Tazel Portal Modules is reached over https only, not http://modules.example", error.Message, StringComparison.Ordinal);
    }

    private sealed class Portal : HttpMessageHandler
    {
        public Dictionary<string, (HttpStatusCode Status, string Body, string? ETag)> Answers { get; } = new(StringComparer.Ordinal);

        public List<string> Asked { get; } = [];

        public List<string?> Conditions { get; } = [];

        public List<string> Authorizations { get; } = [];

        public bool Unreachable { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Unreachable)
            {
                throw new HttpRequestException("no route");
            }

            var url = request.RequestUri!.AbsoluteUri;
            Asked.Add(url);
            Conditions.Add(request.Headers.TryGetValues("If-None-Match", out var tags) ? string.Join(',', tags) : null);
            if (request.Headers.Authorization is { } authorization)
            {
                Authorizations.Add(authorization.ToString());
            }

            if (!Answers.TryGetValue(url, out var answer))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            var response = new HttpResponseMessage(answer.Status) { Content = new StringContent(answer.Body) };
            if (answer.ETag is { } etag)
            {
                response.Headers.TryAddWithoutValidation("ETag", etag);
            }

            return Task.FromResult(response);
        }
    }
}

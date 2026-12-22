// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Portal;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>Which registry a module comes from (Resolution.md §2) and the manifest cache (§6).</summary>
[Collection(nameof(RegistryTimingCollection))]
public sealed class RegistryResolutionTests : IDisposable
{
    private const string Manifest = """{"group":"com.example","module":"base","versions":[{"version":"1.0.0","pushed":"2026-11-20T10:00:00Z","yanked":false,"dependencies":[]}]}""";
    private static readonly string ManifestPath = PortalModulesClient.ManifestPath("com.example", "base");

    private readonly IReadOnlyList<TimeSpan> _backoff = PortalModulesClient.Backoff;
    private readonly string _cache = Path.Combine(Path.GetTempPath(), "tazel-registry-cache-" + Guid.NewGuid().ToString("N"));

    public RegistryResolutionTests() => PortalModulesClient.Backoff = [TimeSpan.Zero, TimeSpan.Zero];

    public void Dispose()
    {
        PortalModulesClient.Backoff = _backoff;
        if (Directory.Exists(_cache))
        {
            Directory.Delete(_cache, recursive: true);
        }
    }

    /// <summary>Answers each path with the next of its responses, and records what it was asked.</summary>
    private sealed class Stub : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, Queue<Func<HttpRequestMessage, HttpResponseMessage>>> _answers = new();

        public ConcurrentQueue<HttpRequestMessage> Asked { get; } = new();

        public Stub Answer(string path, params Func<HttpRequestMessage, HttpResponseMessage>[] answers)
        {
            _answers[path] = new Queue<Func<HttpRequestMessage, HttpResponseMessage>>(answers);
            return this;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.Enqueue(request);
            var path = request.RequestUri!.AbsolutePath.TrimStart('/');
            return Task.FromResult(_answers.TryGetValue(path, out var queue) && queue.Count > 0
                ? queue.Count == 1 ? queue.Peek()(request) : queue.Dequeue()(request)
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private static Func<HttpRequestMessage, HttpResponseMessage> Status(HttpStatusCode code) => _ => new HttpResponseMessage(code);

    private static Func<HttpRequestMessage, HttpResponseMessage> Ok(string text, string? etag = null) => _ =>
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text) };
        if (etag is not null)
        {
            response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue(etag);
        }

        return response;
    };

    private PortalModulesClient Client(string name, Stub stub, bool offline = false, bool cached = false) =>
        new(new Uri($"https://{name}.example"), stub, name: name, offline: offline, cache: cached ? Path.Combine(_cache, name) : null);

    [Fact]
    public async Task AModuleComesFromTheFirstRegistryThatHasItsManifest()
    {
        var first = new Stub();
        var second = new Stub().Answer(ManifestPath, Ok(Manifest));
        using var registries = Registries.Of(Client("first", first), Client("second", second));

        var found = await registries.ManifestAsync("com.example", "base", null, TestContext.Current.CancellationToken);
        Assert.Equal("second", found!.Value.From.Name);
        Assert.Single(first.Asked);

        first.Answer(ManifestPath, Ok(Manifest));
        found = await registries.ManifestAsync("com.example", "base", null, TestContext.Current.CancellationToken);
        Assert.Equal("first", found!.Value.From.Name);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "answered 500, 3 times")]
    [InlineData(HttpStatusCode.Forbidden, "tazel login --registry first")]
    [InlineData(HttpStatusCode.Unauthorized, "check its credentials")]
    [InlineData(HttpStatusCode.Gone, "answered 410")]
    public async Task OnlyA404SendsTazelToTheNextRegistry(HttpStatusCode code, string message)
    {
        var first = new Stub().Answer(ManifestPath, Status(code));
        var second = new Stub().Answer(ManifestPath, Ok(Manifest));
        using var registries = Registries.Of(Client("first", first), Client("second", second));

        var error = await Assert.ThrowsAsync<Project.ProjectException>(
            () => registries.ManifestAsync("com.example", "base", null, TestContext.Current.CancellationToken));
        Assert.Contains("first", error.Message, StringComparison.Ordinal);
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
        Assert.Empty(second.Asked);
    }

    [Fact]
    public async Task APinnedRegistryIsAskedAlone()
    {
        var first = new Stub().Answer(ManifestPath, Ok(Manifest));
        var second = new Stub();
        using var registries = Registries.Of(Client("first", first), Client("second", second));

        Assert.Null(await registries.ManifestAsync("com.example", "base", "second", TestContext.Current.CancellationToken));
        Assert.Empty(first.Asked);
        var error = await Assert.ThrowsAsync<Project.ProjectException>(
            () => registries.ManifestAsync("com.example", "base", "third", TestContext.Current.CancellationToken));
        Assert.Contains("does not name; it names first, second", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RegistriesComeFromTheFileInPriorityOrderAndTazelHttpsIsHttps()
    {
        using var module = new TemporaryModule().Write("MODULE.csx", TemporaryModule.ModuleFile).Write("tazel_registries.txt", """
            1. mirror
              "tazel+https://mirror.example.com:8443/modules"
            2. portal-modules
            """);
        using var registries = Registries.For(module.Root, vendor: null, offline: false);
        Assert.Equal(["mirror", "portal-modules"], registries.Clients.Select(client => client.Name));
        Assert.Equal("https://mirror.example.com:8443/modules", registries.Clients[0].Address.AbsoluteUri);
        Assert.Same(registries.Clients[1], registries.Find("PORTAL-MODULES"));
        Assert.Null(registries.Find(null));
    }

    [Theory]
    [InlineData("tazel+ssh://reg.example.com/modules")]
    [InlineData("tazel://reg.example.com/modules")]
    public void RegistriesThisTazelCannotReachAreNamed(string address)
    {
        using var module = new TemporaryModule().Write("MODULE.csx", TemporaryModule.ModuleFile)
            .Write("tazel_registries.txt", $"1. later\n  \"{address}\"\n");
        var error = Assert.Throws<Project.ProjectException>(() => Registries.For(module.Root, vendor: null, offline: false));
        Assert.Contains("come with the Tazel protocol", error.Message, StringComparison.Ordinal);
        Assert.Contains("later", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ATimeoutIsRetriedLikeA5xx()
    {
        var was = PortalModulesClient.RequestTimeout;
        PortalModulesClient.RequestTimeout = TimeSpan.FromMilliseconds(50);
        try
        {
            using var client = new PortalModulesClient(new Uri("https://slow.example"), new SlowHandler(), name: "slow");
            var error = await Assert.ThrowsAsync<Project.ProjectException>(
                () => client.ManifestAsync("com.example", "base", TestContext.Current.CancellationToken));
            Assert.Contains("did not answer within", error.Message, StringComparison.Ordinal);
            Assert.Contains("3 times", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            PortalModulesClient.RequestTimeout = was;
        }
    }

    /// <summary>Never answers before the request is canceled.</summary>
    private sealed class SlowHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task ATimeoutOrA5xxIsRetriedTwice()
    {
        var stub = new Stub().Answer(ManifestPath,
            Status(HttpStatusCode.ServiceUnavailable), Status(HttpStatusCode.BadGateway), Ok(Manifest));
        using var client = Client("first", stub);
        Assert.NotNull(await client.ManifestAsync("com.example", "base", TestContext.Current.CancellationToken));
        Assert.Equal(3, stub.Asked.Count);
    }

    [Fact]
    public async Task TheCacheRevalidatesWithItsETagAndServesOfflineCommands()
    {
        var stub = new Stub().Answer(ManifestPath, Ok(Manifest, "\"v1\""), request =>
            request.Headers.IfNoneMatch.Any(tag => tag.Tag == "\"v1\"")
                ? new HttpResponseMessage(HttpStatusCode.NotModified)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
        using (var client = Client("first", stub, cached: true))
        {
            Assert.Equal(Manifest, await client.ManifestTextAsync("com.example", "base", TestContext.Current.CancellationToken));
            // Revalidated: 304, and the cached text is what comes back.
            Assert.Equal(Manifest, await client.ManifestTextAsync("com.example", "base", TestContext.Current.CancellationToken));
        }

        Assert.Equal(2, stub.Asked.Count);
        using var offline = Client("first", stub, offline: true, cached: true);
        Assert.Equal(Manifest, await offline.ManifestTextAsync("com.example", "base", TestContext.Current.CancellationToken));
        Assert.Equal(2, stub.Asked.Count);

        using var empty = Client("other", new Stub(), offline: true, cached: true);
        var error = await Assert.ThrowsAsync<Project.ProjectException>(
            () => empty.ManifestTextAsync("com.example", "base", TestContext.Current.CancellationToken));
        Assert.Contains("neither vendor/ nor the cache", error.Message, StringComparison.Ordinal);
    }
}

/// <summary>The tests that change the client's retry timing, which every client of the process would see: one at a time.</summary>
[CollectionDefinition(nameof(RegistryTimingCollection), DisableParallelization = true)]
public sealed class RegistryTimingCollection
{
}

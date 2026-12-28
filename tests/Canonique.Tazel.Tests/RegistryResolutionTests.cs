// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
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
    public void RegistriesComeFromTheFileInTheOrderOfTheirPriority()
    {
        using var module = new TemporaryModule().Write("MODULE.csx", TemporaryModule.ModuleFile).Write("tazel_registries.txt", """
            [off]
            URI=https://off.example.com
            Priority=90
            Enabled=false
            [mirror]
            URI=https://mirror.example.com:8443/modules
            Priority=10
            """);
        using var registries = Registries.For(module.Root, vendor: null, offline: false);
        Assert.Equal(["mirror", "portal-modules"], registries.Clients.Select(client => client.Name));
        Assert.Equal("https://mirror.example.com:8443/modules", registries.Clients[0].Address.AbsoluteUri);
        Assert.Same(registries.Clients[1], registries.Find("PORTAL-MODULES"));
        Assert.Null(registries.Find(null));
        Assert.Null(registries.Find("off"));
        Assert.Same(registries.Clients[1], registries.ClientOf("com.example", "base", "portal-modules"));
        Assert.Same(registries.Clients[0], registries.ClientOf("com.example", "base", null));
    }

    private RegistrySource Source(string name, Stub stub, int priority, bool enabled = true, params string[] groups) => new(
        new Dsl.Registries.RegistryEntry(priority, name, new Uri($"https://{name}.example"), IsBuiltIn: false, Line: 1) { Enabled = enabled, Groups = groups },
        Client(name, stub));

    [Fact]
    public async Task AModuleOfAGroupComesFromItsRegistryOrFromNowhere()
    {
        var (ours, other) = (new Stub(), new Stub().Answer(ManifestPath, Status(HttpStatusCode.InternalServerError)));
        using var registries = Registries.Of(Source("other", other, 100), Source("ours", ours, 5, groups: "com.example.*"));

        Assert.Null(await registries.ManifestAsync("com.example", "base", null, TestContext.Current.CancellationToken));
        Assert.Empty(other.Asked);
        Assert.Single(ours.Asked);
        Assert.Equal("ours", registries.AskedFor("com.example.deep"));
        Assert.Equal("other, ours", registries.AskedFor("com.examples"));

        var error = await Assert.ThrowsAsync<Project.ProjectException>(
            () => registries.ManifestAsync("com.example", "base", "other", TestContext.Current.CancellationToken));
        Assert.Contains("comes from ours alone", error.Message, StringComparison.Ordinal);
        error = Assert.Throws<Project.ProjectException>(() => registries.ClientOf("com.example", "base", "other"));
        Assert.Contains("comes from ours alone; run tazel update", error.Message, StringComparison.Ordinal);
        Assert.Null(await registries.ManifestAsync("com.example", "base", "ours", TestContext.Current.CancellationToken));
        Assert.Empty(other.Asked);
    }

    [Theory]
    [InlineData("com.example", "exact")]
    [InlineData("com.example.a", "deep")]
    [InlineData("com.example.b", "wide")]
    [InlineData("com.other", "all")]
    [InlineData("org.example", "all, exact, wide, deep")]
    public void TheClosestEntryForAGroupCounts(string group, string asked)
    {
        using var registries = Registries.Of(
            Source("all", new Stub(), 9, groups: "com.*"), Source("exact", new Stub(), 8, groups: "com.example"),
            Source("wide", new Stub(), 7, groups: "com.example.*"), Source("deep", new Stub(), 6, groups: "com.example.a.*"));
        Assert.Equal(asked, registries.AskedFor(group));
    }

    [Fact]
    public async Task ARegistryThatIsOffKeepsItsGroups()
    {
        var other = new Stub();
        using var registries = Registries.Of(Source("other", other, 100), Source("ours", new Stub(), 5, enabled: false, "com.example"));
        var error = await Assert.ThrowsAsync<Project.ProjectException>(
            () => registries.ManifestAsync("com.example", "base", null, TestContext.Current.CancellationToken));
        Assert.Contains("ours alone, which has Enabled=false", error.Message, StringComparison.Ordinal);
        error = await Assert.ThrowsAsync<Project.ProjectException>(
            () => registries.ManifestAsync("org.example", "base", "ours", TestContext.Current.CancellationToken));
        Assert.Contains("the registry ours, which has Enabled=false", error.Message, StringComparison.Ordinal);

        // Nor does a lock that is there already lead elsewhere.
        foreach (var (registry, group, message) in new[]
        {
            ("ours", "org.example", "is locked to the registry ours, which has Enabled=false"), ("gone", "org.example", "does not name; it names other"),
            ("other", "com.example", "ours alone, which has Enabled=false"),
        })
        {
            var refused = Assert.Throws<Project.ProjectException>(() => registries.ClientOf(group, "base", registry));
            Assert.Contains(message, refused.Message, StringComparison.Ordinal);
        }
        Assert.Empty(other.Asked);
    }

    [Fact]
    public async Task ARegistryWithThePriorityZeroIsAskedOnlyByName()
    {
        var trial = new Stub().Answer(ManifestPath, Ok("""{"group":"com.example","module":"base","versions":[]}"""));
        using var registries = Registries.Of(Source("trial", trial, 0));
        Assert.Null(await registries.ManifestAsync("com.example", "base", null, TestContext.Current.CancellationToken));
        Assert.Empty(trial.Asked);
        Assert.StartsWith("none, since", registries.AskedFor("com.example"), StringComparison.Ordinal);
        Assert.Contains("comes from no registry", Assert.Throws<Project.ProjectException>(() => registries.ClientOf("com.example", "base", null)).Message, StringComparison.Ordinal);

        Assert.NotNull(await registries.ManifestAsync("com.example", "base", "Trial", TestContext.Current.CancellationToken));
        Assert.Equal("trial", registries.ClientOf("com.example", "base", "trial").Name);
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

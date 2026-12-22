// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Lock;
using Canonique.Tazel.Portal;
using Canonique.Tazel.Project;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class PortalAndModuleResolutionBranchCoverageTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _ = cancellationToken;
            return Task.FromResult(respond(request));
        }
    }

    [Fact]
    public async Task PortalModulesCoversValidationNonHttpsTokenAndCatalogBranches()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.Throws<ProjectException>(() => PortalNames.Check("BAD", "mod", "test"));
        Assert.Throws<ProjectException>(() => PortalNames.Check("com.ok", "..", "test"));
        Assert.Throws<ProjectException>(() => PortalNames.Check("com.ok", ".", "test"));
        Assert.Throws<ProjectException>(() => PortalNames.CheckVersion("not-semver", "test"));
        PortalNames.Check("com.ok", "good_mod", "test");
        PortalNames.CheckVersion("1.2.3-alpha.1+build", "test");

        Assert.Throws<ProjectException>(() => new PortalModulesClient(new Uri("http://example.com")));

        string? seenAuth = null;
        using var okHandler = new StubHandler(req =>
        {
            seenAuth = req.Headers.Authorization?.ToString();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"modules\":[]}", Encoding.UTF8, "application/json"),
            };
        });
        using var client = new PortalModulesClient(new Uri("https://modules.example"), okHandler, token: "secret-tok");
        var catalog = await client.CatalogAsync(ct);
        Assert.Empty(catalog.Modules);
        Assert.Equal("Bearer secret-tok", seenAuth);

        using var emptyHandler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        using var emptyClient = new PortalModulesClient(new Uri("https://modules.example"), emptyHandler);
        await Assert.ThrowsAsync<ProjectException>(() => emptyClient.CatalogAsync(ct));
    }

    [Fact]
    public void ModuleResolutionResolvedFromLockCoversAliasClash()
    {
        var doc = new LockDocument(
            "0.7.0", "demo", "app", "1.0.0",
            [],
            [
                new LockModule("com.a", "lib", "1.0.0", null, "registry", "r", "111", "222", null),
                new LockModule("com.b", "lib", "1.0.0", null, "registry", "r", "333", "444", null),
            ],
            []);
        Assert.Contains("give one of them an Alias", Assert.Throws<ProjectException>(() => ModuleResolution.Portal(doc)).Message, StringComparison.Ordinal);

        var okDoc = new LockDocument(
            "0.7.0", "demo", "app", "1.0.0",
            [],
            [
                new LockModule("com.a", "lib", "1.0.0", "lib_a", "registry", "r", "111", "222", null),
                new LockModule("com.b", "lib", "1.0.0", null, "registry", "r", "333", "444", null),
            ],
            []);
        Assert.Equal(2, ModuleResolution.Portal(okDoc).Count);
    }
}

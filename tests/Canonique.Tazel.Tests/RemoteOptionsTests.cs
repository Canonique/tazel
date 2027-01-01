// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Cache;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Dsl.Module.Prelude;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>The <c>--remote-*</c> options over MODULE.csx's remotes.</summary>
public sealed class RemoteOptionsTests
{
    private static RemoteOptions Of(params string[] arguments) =>
        Assert.IsType<BuildCommand>(CommandLine.Parse(["build", "//...", .. arguments])).Flags.Remote;

    [Fact]
    public void TheOptionsAreRead()
    {
        Assert.Same(RemoteOptions.None, Of());
        var options = Of("--remote-instance-name", "main", "--remote-header", "X-Team=build", "--remote-cache-header=X-Cache=1",
            "--remote-exec-header", "X-Pool=large", "--remote-timeout", "30s", "--noremote-accept-cached",
            "--noremote-upload-local-results", "--remote-upload-local-results");
        Assert.Equal("main", options.Instance);
        Assert.Equal([("x-team", "build"), ("x-cache", "1")], options.CacheHeaders);
        Assert.Equal([("x-team", "build"), ("x-pool", "large")], options.ExecHeaders);
        Assert.Equal(TimeSpan.FromSeconds(30), options.Timeout);
        Assert.False(options.AcceptCached);
        Assert.True(options.UploadLocalResults);
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["query", "//...", "--remote-timeout=5"]));
    }

    [Theory]
    [InlineData("--remote-header=Authorization=Bearer x", "cannot set Authorization")]
    [InlineData("--remote-header=grpc-encoding=gzip", "cannot set grpc-encoding")]
    [InlineData("--remote-exec-header=trace-bin=AAA", "cannot set trace-bin")]
    [InlineData("--remote-header=X Team=1", "takes Name=Value")]
    [InlineData("--remote-header=NoValue", "takes Name=Value")]
    [InlineData("--remote-cache-header=X-A=café", "printable ASCII only")]
    [InlineData("--remote-timeout=0", "from 1 to 86400")]
    [InlineData("--remote-timeout=1m", "not '1m'")]
    public void BadValuesAreRefused(string argument, string message) =>
        Assert.Contains(message, Assert.Throws<CommandLineException>(() => Of(argument)).Message, StringComparison.Ordinal);

    [Fact]
    public void TheSecondSliceIsRead()
    {
        var options = Of("--remote-retries", "5", "--noremote-local-fallback", "--remote-default-exec-properties", "container-image=docker://b:1",
            "--remote-default-exec-properties=Pool=large", "--remote-max-connections=8", "--remote-proxy", "unix:/run/proxy.sock",
            "--remote-print-execution-messages", "all");
        Assert.Equal(5, options.Retries);
        Assert.False(options.LocalFallback);
        Assert.Equal([("container-image", "docker://b:1"), ("Pool", "large")], options.DefaultExecProperties);
        Assert.Equal(8, options.MaxConnections);
        Assert.Equal("unix", options.Proxy!.Scheme);
        Assert.Equal("/run/proxy.sock", options.Proxy.AbsolutePath);
        Assert.Equal(ExecutionMessages.All, options.PrintExecutionMessages);
        Assert.True(Of("--noremote-local-fallback", "--remote-local-fallback").LocalFallback);
        Assert.Equal("http://proxy.local:3128/", Of("--remote-proxy=http://proxy.local:3128").Proxy!.ToString());
        Assert.Equal(ExecutionMessages.Failure, Of("--remote-retries=0").PrintExecutionMessages);
    }

    [Theory]
    [InlineData("--remote-retries=11", "from 0 to 10")]
    [InlineData("--remote-max-connections=0", "from 1 to 1024")]
    [InlineData("--remote-default-exec-properties=novalue", "takes name=value")]
    [InlineData("--remote-proxy=socks5://p:1080", "takes http://host:port")]
    [InlineData("--remote-proxy=unix:relative", "takes http://host:port")]
    [InlineData("--remote-print-execution-messages=some", "")]
    public void BadValuesOfTheSecondSliceAreRefused(string argument, string message) =>
        Assert.Contains(message, Assert.Throws<CommandLineException>(() => Of(argument)).Message, StringComparison.Ordinal);

    [Fact]
    public void TheBackoffGrowsAndStopsAtTenSeconds()
    {
        Assert.Equal([TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(2)], RemoteOptions.None.Backoff());
        Assert.Equal([0.5, 2, 8, 10, 10], new RemoteOptions { Retries = 5 }.Backoff().Select(wait => wait.TotalSeconds));
        Assert.Empty(new RemoteOptions { Retries = 0 }.Backoff());
    }

    [Fact]
    public void TheHandlerTakesTheConnectionsAndTheProxy()
    {
        using var plain = Reapi.GrpcChannel.MakeHandler(null, null);
        Assert.Null(plain.ConnectCallback);
        using var limited = Reapi.GrpcChannel.MakeHandler(null, null, 8, new Uri("http://proxy.local:3128"));
        Assert.Equal(8, limited.MaxConnectionsPerServer);
        Assert.True(limited.UseProxy);
        Assert.Equal(new Uri("http://proxy.local:3128/"), limited.Proxy!.GetProxy(new Uri("https://cache.example.com")));
        using var socket = Reapi.GrpcChannel.MakeHandler(null, null, proxy: RemoteOptions.ParseProxy("unix:/run/proxy.sock"));
        Assert.NotNull(socket.ConnectCallback);
    }

    [Fact]
    public void TheOptionsNeverTurnOnWhatMODULEcsxLeavesOff()
    {
        var module = Remote.From("grpcs://cache.example.com", new RemoteSettings { Read = true, Write = false, Instance = "a", Token = "t" });
        Assert.Same(module, RemoteOptions.None.Apply(module));

        var applied = new RemoteOptions { Instance = "b", UploadLocalResults = true }.Apply(module);
        Assert.Equal("b", applied.Settings.Instance);
        Assert.True(applied.Settings.Read);
        Assert.False(applied.Settings.Write);
        Assert.Equal("t", applied.Settings.Token);

        var writing = Remote.From("grpcs://cache.example.com", new RemoteSettings { Read = true, Write = true });
        var neither = new RemoteOptions { AcceptCached = false, UploadLocalResults = false }.Apply(writing);
        Assert.False(neither.Settings.Read);
        Assert.False(neither.Settings.Write);
        Assert.Equal("", neither.Settings.Instance);
    }

    [Fact]
    public void AGrpcChannelSendsTheHeadersAndKeepsTheTimeout()
    {
        using var channel = Reapi.GrpcChannel.For(new Uri("grpcs://cache.example.com"), "secret", handler: new HttpClientHandler(),
            extraHeaders: [("x-team", "build")], callTimeout: TimeSpan.FromSeconds(7));
        var headers = channel.Options(null, CancellationToken.None).Headers!;
        Assert.Equal("Bearer secret", headers.GetValue("authorization"));
        Assert.Equal("build", headers.GetValue("x-team"));
        Assert.Equal(TimeSpan.FromSeconds(7), channel.CallTimeout);
    }

    private sealed class Recording : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    // With a limit of connections, a proxy or a client certificate the handler is another one.
    [Theory]
    [InlineData(null)]
    [InlineData(4)]
    public async Task AnHttpCacheIsNotFollowedToAnotherHost(int? connections)
    {
        using var other = new FakeRemoteCache();
        using var first = new FakeRemoteCache { RedirectTo = other.Address };
        var key = new string('a', 64);
        other.Actions[key] = [1];
        using var store = RemoteServices.OpenStore(Remote.From(first.Address, new RemoteSettings { Token = "t" }),
            new RemoteOptions { MaxConnections = connections, CacheHeaders = [("x-team", "secret")] });
        var cache = Assert.IsType<RemoteCache>(store);
        await Assert.ThrowsAsync<RemoteCacheException>(() => cache.GetActionAsync(key, TestContext.Current.CancellationToken));
        Assert.Single(first.Authorizations);
        Assert.Empty(other.Authorizations);
    }

    [Fact]
    public async Task AnHttpCacheSendsTheHeaders()
    {
        var handler = new Recording();
        using var cache = new RemoteCache(new Uri("https://cache.example.com"), token: null, handler, [("x-team", "build")],
            TimeSpan.FromSeconds(9));
        Assert.Null(await cache.GetActionAsync(new string('a', 64), TestContext.Current.CancellationToken));
        var request = Assert.Single(handler.Requests);
        Assert.Equal(["build"], request.Headers.GetValues("x-team"));
    }
}

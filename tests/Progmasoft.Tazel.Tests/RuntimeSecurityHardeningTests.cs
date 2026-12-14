// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

extern alias guest;

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Amazon.S3;
using Amazon.S3.Model;
using Progmasoft.Tazel.Cache;
using Progmasoft.Tazel.CadreCeleste;
using Progmasoft.Tazel.Cli;
using Progmasoft.Tazel.Dsl.Custom;
using Progmasoft.Tazel.MicroVM;
using Progmasoft.Tazel.PluginHost;
using Xunit;
using GuestVsockStream = guest::Progmasoft.Tazel.Guest.VsockStream;

namespace Progmasoft.Tazel.Tests;

/// <summary>Regression tests for runtime, cache, MicroVM, PluginHost, and Cadre Celeste security and concurrency hardening.</summary>
public sealed class RuntimeSecurityHardeningTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tazel-rt-sec-" + Guid.NewGuid().ToString("N"));

    public RuntimeSecurityHardeningTests() => Directory.CreateDirectory(_root);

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
            // Best effort cleanup for temp files.
        }
    }

    [Fact]
    public async Task RemoteCacheGetContentRejectsOversizedDeclaredAndStreamedBodies()
    {
        var cancel = TestContext.Current.CancellationToken;
        using var handler = new StubHttpHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[256]),
            };
            return response;
        });
        using var cache = new RemoteCache(new Uri("https://cache.example.test"), token: null, handler: handler);
        using var sink = new MemoryStream();

        await Assert.ThrowsAsync<RemoteCacheException>(() => cache.GetContentAsync("abc", sink, maxBytes: 128, cancel));

        using var streamingHandler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new UnknownLengthContent(new byte[256]),
        });
        using var streamingCache = new RemoteCache(new Uri("https://cache.example.test"), token: null, handler: streamingHandler);
        using var sink2 = new MemoryStream();

        await Assert.ThrowsAsync<RemoteCacheException>(() => streamingCache.GetContentAsync("abc", sink2, maxBytes: 128, cancel));
    }

    [Fact]
    public async Task RemoteCacheGetActionRejectsDeclaredOversizedBody()
    {
        var cancel = TestContext.Current.CancellationToken;
        using var handler = new StubHttpHandler(_ =>
        {
            var content = new StreamContent(new MemoryStream());
            content.Headers.ContentLength = RemoteCache.DefaultMaxActionBytes + 1;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });
        using var cache = new RemoteCache(new Uri("https://cache.example.test"), token: null, handler: handler);

        await Assert.ThrowsAsync<RemoteCacheException>(() => cache.GetActionAsync("key", cancel));
    }

    [Fact]
    public async Task S3BlobsGetAsyncRejectsOversizedObject()
    {
        var cancel = TestContext.Current.CancellationToken;
        using var headerS3 = new OversizedS3Client(headerLength: 256, bodyBytes: []);
        using var blobs = new S3Blobs(headerS3, "bucket", maxObjectBytes: 128);
        await Assert.ThrowsAsync<RemoteCacheException>(() => blobs.GetAsync("ac/big-header", cancel));

        using var streamS3 = new OversizedS3Client(headerLength: 0, bodyBytes: new byte[256]);
        using var streamBlobs = new S3Blobs(streamS3, "bucket", maxObjectBytes: 128);
        await Assert.ThrowsAsync<RemoteCacheException>(() => streamBlobs.GetAsync("ac/big-stream", cancel));
    }

    [Fact]
    public void MicroVMProtocolDecodeRunRejectsInflatedCounts()
    {
        var inflatedArgs = new byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(inflatedArgs.AsSpan(0, 4), 10);

        Assert.Throws<InvalidDataException>(() => MicroVMProtocol.DecodeRun(inflatedArgs));

        var inflatedEnv = new byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(inflatedEnv.AsSpan(0, 4), 0);
        BinaryPrimitives.WriteInt32LittleEndian(inflatedEnv.AsSpan(4, 4), 10);

        Assert.Throws<InvalidDataException>(() => MicroVMProtocol.DecodeRun(inflatedEnv));
    }

    [Fact]
    public void CustomStepQuoteArgumentsRejectsNulByteOnWindows()
    {
        var ex = Assert.Throws<CommandLineException>(() => CustomStep.Shell.QuoteArguments(["ok", "bad\0arg"], windows: true));
        Assert.Contains("NUL", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PluginHostStepObserverInsideRejectsSymlinkEscape()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var inside = Path.Combine(_root, "inside");
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(inside);
        Directory.CreateDirectory(outside);
        var outsideFile = Path.Combine(outside, "secret.txt");
        File.WriteAllText(outsideFile, "secret");

        var link = Path.Combine(inside, "escape");
        Directory.CreateSymbolicLink(link, outside);

        Assert.True(PluginHostSession.StepObserver.Inside(Path.Combine(inside, "normal.txt"), inside));
        Assert.False(PluginHostSession.StepObserver.Inside(Path.Combine(link, "secret.txt"), inside));
    }

    [Fact]
    public void VsockStreamValidatesBufferArgumentsAndZeroCount()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        AssertVsockStreamValidation();
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    private static void AssertVsockStreamValidation()
    {
        using var stream = new GuestVsockStream(-1);
        var buf = new byte[8];

        Assert.Throws<ArgumentNullException>(() => stream.Read(null!, 0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => stream.Read(buf, -1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => stream.Read(buf, 0, 9));
        Assert.Equal(0, stream.Read(buf, 0, 0));

        Assert.Throws<ArgumentNullException>(() => stream.Write(null!, 0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => stream.Write(buf, -1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => stream.Write(buf, 0, 9));
        stream.Write(buf, 0, 0);
    }

    [Fact]
    public async Task GraphEngineCancellationIsolationPreservesOtherWaiters()
    {
        var cancel = TestContext.Current.CancellationToken;
        var engine = new GraphEngine();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        engine.Register("slow", async (_, _, token) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(token).ConfigureAwait(false);
            return "computed";
        });

        var key = new NodeKey("slow", "shared");
        using var callerACts = CancellationTokenSource.CreateLinkedTokenSource(cancel);

        var callerA = engine.GetAsync<string>(key, callerACts.Token).AsTask();
        await started.Task.WaitAsync(cancel);
        var callerB = engine.GetAsync<string>(key, cancel).AsTask();

        await callerACts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => callerA);

        release.TrySetResult();
        var resultB = await callerB;
        Assert.Equal("computed", resultB);
    }

    [Fact]
    public async Task GraphEngineSoleWaiterCancellationAllowsFreshRetry()
    {
        var cancel = TestContext.Current.CancellationToken;
        var engine = new GraphEngine();
        var calls = 0;
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        engine.Register("retry", async (_, _, token) =>
        {
            var attempt = Interlocked.Increment(ref calls);
            if (attempt == 1)
            {
                firstStarted.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
            }

            return $"ok-{attempt}";
        });

        var key = new NodeKey("retry", "k");
        using var firstCts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var first = engine.GetAsync<string>(key, firstCts.Token).AsTask();
        await firstStarted.Task.WaitAsync(cancel);
        await firstCts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        var second = await engine.GetAsync<string>(key, cancel);
        Assert.Equal("ok-2", second);
    }

    [Fact]
    public async Task GraphEngineDetectsCrossTaskCycleWithoutDeadlock()
    {
        var cancel = TestContext.Current.CancellationToken;
        var engine = new GraphEngine();
        var aEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var keyA = new NodeKey("cyc", "A");
        var keyB = new NodeKey("cyc", "B");

        engine.Register("cyc", async (key, ctx, token) =>
        {
            if (key == keyA)
            {
                aEntered.TrySetResult();
                await bEntered.Task.WaitAsync(token).ConfigureAwait(false);
                return await ctx.GetAsync<string>(keyB, token).ConfigureAwait(false);
            }

            bEntered.TrySetResult();
            await aEntered.Task.WaitAsync(token).ConfigureAwait(false);
            return await ctx.GetAsync<string>(keyA, token).ConfigureAwait(false);
        });

        var taskA = engine.GetAsync<string>(keyA, cancel).AsTask();
        var taskB = engine.GetAsync<string>(keyB, cancel).AsTask();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var finished = await Task.WhenAny(Task.WhenAll(taskA, taskB), Task.Delay(Timeout.Infinite, timeout.Token));
        Assert.NotEqual(Timeout.Infinite, finished.Id);

        var cycleThrown = false;
        try
        {
            await taskA;
        }
        catch (CycleException)
        {
            cycleThrown = true;
        }

        try
        {
            await taskB;
        }
        catch (CycleException)
        {
            cycleThrown = true;
        }

        Assert.True(cycleThrown);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class UnknownLengthContent(byte[] data) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(data, 0, data.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }
    }

    private sealed class OversizedS3Client(long headerLength, byte[] bodyBytes) : AmazonS3Client(
        "test", "test", new AmazonS3Config { ServiceURL = "https://s3.example.test", ForcePathStyle = true })
    {
        public override Task<GetObjectResponse> GetObjectAsync(
            string bucketName, string key, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrEmpty(bucketName);
            ArgumentException.ThrowIfNullOrEmpty(key);
            cancellationToken.ThrowIfCancellationRequested();
            var response = new GetObjectResponse { ResponseStream = new MemoryStream(bodyBytes) };
            response.Headers.ContentLength = headerLength;
            return Task.FromResult(response);
        }
    }
}

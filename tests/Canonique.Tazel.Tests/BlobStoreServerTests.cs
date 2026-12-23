// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Amazon.S3;
using Canonique.Tazel.Cache;
using Canonique.Tazel.Dsl;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Module.Prelude;
using Canonique.Tazel.Reapi;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>
/// The S3 and Redis caches over their wire protocols, against servers on this machine that speak as much of them as
/// Tazel asks; <see cref="BlobStoreTests"/> has the same against real servers when they are given.
/// </summary>
[Collection(nameof(AwsCredentialsCollection))]
public sealed class BlobStoreServerTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static Digest Of(string text) => Digest.Of(Encoding.UTF8.GetBytes(text));

    [Fact]
    public async Task AnS3CacheKeepsBlobsBelowItsPrefixAndTakesAMissingOneAsNone()
    {
        using var credentials = new AwsCredentials();
        using var server = new FakeS3();
        using var store = RemoteServices.OpenStore(Remote.From("s3://bucket/team/x", new RemoteSettings { Endpoint = server.Address }),
            RemoteOptions.None);
        Assert.Equal("s3://bucket", store.Host);

        var content = Of("hello");
        Assert.False(await store.HasContentAsync(content, Cancel));
        Assert.Null(await store.GetContentAsync(content, Cancel));
        Assert.Null(await store.GetActionAsync(content, Cancel));

        await store.PutContentAsync(content, "hello"u8.ToArray(), Cancel);
        await store.PutActionAsync(content, [1, 2, 3], Cancel);

        Assert.Equal([$"/bucket/team/x/ac/{content.Hash}", $"/bucket/team/x/cas/{content.Hash}"], server.Objects.Keys.Order(StringComparer.Ordinal));
        Assert.True(await store.HasContentAsync(content, Cancel));
        Assert.Equal("hello"u8.ToArray(), await store.GetContentAsync(content, Cancel));
        Assert.Equal([1, 2, 3], await store.GetActionAsync(content, Cancel));
    }

    [Fact]
    public async Task AnS3ServerThatRefusesIsCacheTroubleThatNamesTheBucket()
    {
        using var credentials = new AwsCredentials();
        using var server = new FakeS3 { Deny = true };
        using var store = RemoteServices.OpenStore(Remote.From("s3://bucket", new RemoteSettings { Endpoint = server.Address }),
            new RemoteOptions { MaxConnections = 2, Timeout = TimeSpan.FromSeconds(30) });

        var error = await Assert.ThrowsAsync<RemoteCacheException>(() => store.PutActionAsync(Of("a"), [1], Cancel));

        Assert.StartsWith("s3://bucket: ", error.Message, StringComparison.Ordinal);
        Assert.Empty(server.Objects);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnS3ObjectOverTheLimitIsRefusedWhetherOrNotItsLengthIsSaid(bool saysLength)
    {
        using var credentials = new AwsCredentials();
        using var server = new FakeS3 { SaysLength = saysLength };
        server.Objects["/bucket/big"] = new byte[4096];
        server.Objects["/bucket/small"] = [7, 7];
        using var client = S3Blobs.Client(null, server.Address, null);
        using var blobs = new S3Blobs(client, "bucket", maxObjectBytes: 1024);

        Assert.Equal([7, 7], await blobs.GetAsync("small", Cancel));
        var error = await Assert.ThrowsAsync<RemoteCacheException>(() => blobs.GetAsync("big", Cancel));
        Assert.Equal("S3 object big exceeded 1024 bytes", error.Message);
    }

    [Fact]
    public async Task AnS3ServerThatNeverAnswersIsCacheTroubleAfterTheTimeLimit()
    {
        using var credentials = new AwsCredentials();
        using var deaf = new TcpListener(IPAddress.Loopback, 0);
        deaf.Start();
        var remote = Remote.From("s3://bucket", new RemoteSettings { Endpoint = $"http://127.0.0.1:{((IPEndPoint)deaf.LocalEndpoint).Port}" });
        using (var store = RemoteServices.OpenStore(remote, new RemoteOptions { Timeout = TimeSpan.FromSeconds(1) }))
        {
            var error = await Assert.ThrowsAsync<RemoteCacheException>(() => store.GetActionAsync(Of("a"), Cancel));
            Assert.StartsWith("s3://bucket: ", error.Message, StringComparison.Ordinal);
        }

        // There is a limit without the option too, and a build that is stopped is stopped, not without a cache.
        using var patient = Assert.IsType<BlobStore>(RemoteServices.OpenStore(remote, RemoteOptions.None));
        Assert.Equal(TimeSpan.FromMinutes(5), patient.Limit);
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => patient.GetActionAsync(Of("a"), stop.Token));
    }

    [Fact]
    public void AnS3CacheDoesNotGoThroughAUnixSocket()
    {
        var error = Assert.Throws<Project.ProjectException>(() => RemoteServices.OpenStore(
            Remote.From("s3://bucket", new RemoteSettings()), new RemoteOptions { Proxy = new Uri("unix:/run/proxy.sock") }));
        Assert.Equal("--remote-proxy unix:/path is for REAPI and HTTP caches; an s3:// cache takes an http:// proxy", error.Message);
    }

    [Fact]
    public void AnS3ClientGoesThroughTheProxyToTheRegionItIsGiven()
    {
        using var client = (AmazonS3Client)S3Blobs.Client("eu-central-1", null, TimeSpan.FromSeconds(5), 3, new Uri("http://127.0.0.1:3128"));
        var config = (AmazonS3Config)client.Config;
        Assert.Equal("eu-central-1", config.RegionEndpoint.SystemName);
        Assert.Equal(3, config.MaxConnectionsPerServer);
        Assert.Equal(TimeSpan.FromSeconds(5), config.Timeout);
        Assert.Equal("http://127.0.0.1:3128/", config.GetWebProxy() is WebProxy proxy ? proxy.Address!.ToString() : null);
    }

    [Fact]
    public async Task ARedisCacheKeepsResultsForTheirTimeAndSaysItIsNotEncrypted()
    {
        using var server = new FakeRedis();
        var said = new List<string>();
        using var store = RemoteServices.OpenStore(
            Remote.From($"redis://127.0.0.1:{server.Port}", new RemoteSettings { TimeToLive = TimeSpan.FromHours(1), MaxBlobSize = 8L.Bytes() }),
            new RemoteOptions { Timeout = TimeSpan.FromSeconds(10) }, said.Add);
        var content = Of("12345678");

        Assert.False(await store.HasContentAsync(content, Cancel));
        Assert.Null(await store.GetContentAsync(content, Cancel));
        await store.PutContentAsync(content, "12345678"u8.ToArray(), Cancel);
        await store.PutContentAsync(Of("too large"), "123456789"u8.ToArray(), Cancel);

        Assert.True(await store.HasContentAsync(content, Cancel));
        Assert.Equal("12345678"u8.ToArray(), await store.GetContentAsync(content, Cancel));
        Assert.Equal([$"cas:{content.Hash}"], server.Values.Keys);
        Assert.Equal(TimeSpan.FromHours(1), server.TimesToLive[$"cas:{content.Hash}"]);
        Assert.Contains(said, line => line.Contains("carries the cache without TLS", StringComparison.Ordinal));
        Assert.Contains(said, line => line.Contains("keeps blobs up to 8 bytes (MaxBlobSize)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARedisThatFailsACommandIsCacheTrouble()
    {
        using var server = new FakeRedis { Fail = true };
        using var store = RemoteServices.OpenStore(Remote.From($"redis://127.0.0.1:{server.Port}", new RemoteSettings()),
            new RemoteOptions { Timeout = TimeSpan.FromSeconds(10) });

        var error = await Assert.ThrowsAsync<RemoteCacheException>(() => store.GetActionAsync(Of("a"), Cancel));

        Assert.StartsWith("127.0.0.1: ", error.Message, StringComparison.Ordinal);
        Assert.Contains("out of order", error.Message, StringComparison.Ordinal);
    }

    /// <summary>The environment the AWS credential chain reads first, for one test.</summary>
    private sealed class AwsCredentials : IDisposable
    {
        private readonly (string Name, string? Was)[] _was;

        public AwsCredentials()
        {
            _was = [Set("AWS_ACCESS_KEY_ID", "test"), Set("AWS_SECRET_ACCESS_KEY", "test-secret")];
        }

        public void Dispose()
        {
            foreach (var (name, was) in _was)
            {
                Environment.SetEnvironmentVariable(name, was);
            }
        }

        private static (string, string?) Set(string name, string value)
        {
            var was = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, value);
            return (name, was);
        }
    }
}

/// <summary>Tests that set the AWS credential variables run one at a time.</summary>
[CollectionDefinition(nameof(AwsCredentialsCollection))]
public sealed class AwsCredentialsCollection;

/// <summary>Path-style S3 on loopback: GET, HEAD and PUT of objects, with the errors the SDK reads.</summary>
internal sealed class FakeS3 : IDisposable
{
    private readonly HttpListener _listener;

    public FakeS3()
    {
        // HttpListener cannot take port 0, so a free port is found first and tried again if another takes it.
        for (var attempt = 1; ; attempt++)
        {
            using (var socket = new TcpListener(IPAddress.Loopback, 0))
            {
                socket.Start();
                Address = $"http://127.0.0.1:{((IPEndPoint)socket.LocalEndpoint).Port}";
            }

            var listener = new HttpListener();
            listener.Prefixes.Add(Address + "/");
            try
            {
                listener.Start();
                _listener = listener;
                break;
            }
            catch (HttpListenerException) when (attempt < 10)
            {
                listener.Close();
            }
        }

        _ = Task.Run(ServeAsync);
    }

    public string Address { get; }

    public ConcurrentDictionary<string, byte[]> Objects { get; } = new(StringComparer.Ordinal);

    public bool Deny { get; set; }

    public bool SaysLength { get; set; } = true;

    public void Dispose() => _listener.Close();

    private async Task ServeAsync()
    {
        while (true)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception error) when (error is HttpListenerException or ObjectDisposedException)
            {
                return;
            }

            try
            {
                await AnswerAsync(context);
                context.Response.Close();
            }
            catch (Exception error) when (error is HttpListenerException or IOException or InvalidOperationException)
            {
                // The client sees a broken connection, and the server goes on. ProtocolViolationException is one of these.
                context.Response.Abort();
            }
        }
    }

    private async Task AnswerAsync(HttpListenerContext context)
    {
        var (request, response) = (context.Request, context.Response);
        var key = Uri.UnescapeDataString(request.Url!.AbsolutePath);
        if (Deny)
        {
            await ErrorAsync(request, response, 403, "AccessDenied");
        }
        else if (request.HttpMethod == "PUT")
        {
            using var body = new MemoryStream();
            await request.InputStream.CopyToAsync(body);
            Objects[key] = request.Headers["x-amz-content-sha256"]?.StartsWith("STREAMING-", StringComparison.Ordinal) == true
                ? Dechunk(body.ToArray())
                : body.ToArray();
            response.Headers["ETag"] = "\"0\"";
        }
        else if (!Objects.TryGetValue(key, out var bytes))
        {
            await ErrorAsync(request, response, 404, "NoSuchKey");
        }
        else if (request.HttpMethod == "HEAD")
        {
            response.ContentLength64 = bytes.Length;
        }
        else
        {
            if (SaysLength)
            {
                response.ContentLength64 = bytes.Length;
            }
            else
            {
                response.SendChunked = true;
            }

            await response.OutputStream.WriteAsync(bytes);
        }
    }

    private static async Task ErrorAsync(HttpListenerRequest request, HttpListenerResponse response, int status, string code)
    {
        response.StatusCode = status;
        var body = Encoding.UTF8.GetBytes($"<?xml version=\"1.0\"?><Error><Code>{code}</Code><Message>{code}</Message></Error>");
        response.ContentType = "application/xml";
        response.ContentLength64 = body.Length;

        // An answer to HEAD has no body, and HttpListener throws on Windows when it is given one.
        if (request.HttpMethod != "HEAD")
        {
            await response.OutputStream.WriteAsync(body);
        }
    }

    // aws-chunked: "size-in-hex[;signature]\r\n bytes \r\n" until a chunk of size 0; trailers follow it.
    private static byte[] Dechunk(byte[] body)
    {
        using var plain = new MemoryStream();
        var at = 0;
        while (true)
        {
            var end = body.AsSpan(at).IndexOf("\r\n"u8);
            var header = Encoding.ASCII.GetString(body, at, end);
            var size = int.Parse(header.Split(';')[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            if (size == 0)
            {
                return plain.ToArray();
            }

            plain.Write(body, at + end + 2, size);
            at += end + 2 + size + 2;
        }
    }
}

/// <summary>Redis on loopback: the strings Tazel keeps, and enough of the handshake of StackExchange.Redis.</summary>
internal sealed class FakeRedis : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

    public FakeRedis()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptAsync);
    }

    public int Port { get; }

    public bool Fail { get; set; }

    public ConcurrentDictionary<string, byte[]> Values { get; } = new(StringComparer.Ordinal);

    public ConcurrentDictionary<string, TimeSpan> TimesToLive { get; } = new(StringComparer.Ordinal);

    public void Dispose() => _listener.Dispose();

    private async Task AcceptAsync()
    {
        while (true)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync();
                _ = Task.Run(() => ServeAsync(client));
            }
            catch (Exception error) when (error is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var owned = client;
        var network = client.GetStream();
        using var commands = new BufferedStream(client.GetStream());
        try
        {
            while (ReadCommand(commands) is { } command)
            {
                await network.WriteAsync(Answer(command));
            }
        }
        catch (IOException)
        {
            // The client closed the connection.
        }
    }

    private static List<byte[]>? ReadCommand(Stream stream)
    {
        var first = ReadLine(stream);
        if (first is null)
        {
            return null;
        }

        var parts = new List<byte[]>();
        for (var i = int.Parse(first[1..], CultureInfo.InvariantCulture); i > 0; i--)
        {
            var length = int.Parse(ReadLine(stream)![1..], CultureInfo.InvariantCulture);
            var bytes = new byte[length + 2];
            stream.ReadExactly(bytes);
            parts.Add(bytes[..length]);
        }

        return parts;
    }

    private static string? ReadLine(Stream stream)
    {
        var line = new StringBuilder();
        while (true)
        {
            var next = stream.ReadByte();
            if (next < 0)
            {
                return null;
            }

            if (next == '\n')
            {
                return line.ToString().TrimEnd('\r');
            }

            line.Append((char)next);
        }
    }

    private byte[] Answer(List<byte[]> command)
    {
        string Text(int i) => Encoding.UTF8.GetString(command[i]);
        static byte[] Simple(string text) => Encoding.UTF8.GetBytes(text + "\r\n");
        static byte[] Bulk(byte[] value) => [.. Simple($"${value.Length}"), .. value, .. "\r\n"u8];

        var name = Text(0).ToUpperInvariant();
        return name switch
        {
            "PING" => Simple("+PONG"),
            "ECHO" => Bulk(command[1]),
            "INFO" => Bulk(Encoding.UTF8.GetBytes("# Server\r\nredis_version:7.4.0\r\nrole:master\r\n")),
            "GET" or "EXISTS" or "SET" when Fail => Simple("-ERR the server is out of order"),
            "GET" => Values.TryGetValue(Text(1), out var value) ? Bulk(value) : Simple("$-1"),
            "EXISTS" => Simple(Values.ContainsKey(Text(1)) ? ":1" : ":0"),
            "SET" => Set(command),
            "SETEX" or "PSETEX" => SetWithTime(Text(1), command[3], name == "SETEX"
                ? TimeSpan.FromSeconds(long.Parse(Text(2), CultureInfo.InvariantCulture))
                : TimeSpan.FromMilliseconds(long.Parse(Text(2), CultureInfo.InvariantCulture))),
            "SUBSCRIBE" or "UNSUBSCRIBE" => [.. Simple("*3"), .. Bulk("subscribe"u8.ToArray()), .. Bulk(command[1]), .. Simple(":1")],
            "AUTH" or "SELECT" or "CLIENT" => Simple("+OK"),
            _ => Simple($"-ERR unknown command '{name}'"),
        };
    }

    private byte[] Set(List<byte[]> command)
    {
        var key = Encoding.UTF8.GetString(command[1]);
        Values[key] = command[2];
        if (command.Count > 4)
        {
            var amount = long.Parse(Encoding.UTF8.GetString(command[4]), CultureInfo.InvariantCulture);
            TimesToLive[key] = Encoding.UTF8.GetString(command[3]).Equals("EX", StringComparison.OrdinalIgnoreCase)
                ? TimeSpan.FromSeconds(amount)
                : TimeSpan.FromMilliseconds(amount);
        }

        return "+OK\r\n"u8.ToArray();
    }

    private byte[] SetWithTime(string key, byte[] value, TimeSpan time)
    {
        Values[key] = value;
        TimesToLive[key] = time;
        return "+OK\r\n"u8.ToArray();
    }
}

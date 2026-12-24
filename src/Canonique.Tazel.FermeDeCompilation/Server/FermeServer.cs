// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Canonique.Tazel.FermeDeCompilation.Scheduling;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Canonique.Tazel.FermeDeCompilation.Server;

/// <summary>How a Ferme runs.</summary>
internal sealed record FermeSettings
{
    /// <summary>4 MiB, as most servers of the API.</summary>
    public const int DefaultMaxBatchBytes = 4 << 20;

    /// <summary>The directory of the store and of the tokens.</summary>
    public required string Directory { get; init; }

    /// <summary>What the store may hold.</summary>
    public required StoreLimits Limits { get; init; }

    /// <summary>The instance name of the API every request has to carry; usually none.</summary>
    public string Instance { get; init; } = "";

    /// <summary>What a client without a token may do.</summary>
    public Scopes Anonymous { get; init; }

    /// <summary>The most bytes of blobs in one batch.</summary>
    public int MaxBatchBytes { get; init; } = DefaultMaxBatchBytes;

    /// <summary>How long an upload may say nothing.</summary>
    public TimeSpan UploadIdle { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The fewest bytes a second of an upload, on average over the time the server waits for its client, after
    /// <see cref="UploadIdle"/>; a client cannot keep room and memory by sending a byte now and then.
    /// </summary>
    public int UploadMinRate { get; init; } = 16 * 1024;

    /// <summary>
    /// The most memory the windows of all compressed uploads take together, in MiB, at least 8. An upload with a larger
    /// window than that has all of it to itself.
    /// </summary>
    public int UploadWindowsMiB { get; init; } = 512;

    /// <summary>How long a compressed upload waits for memory, and a compressed read for its turn.</summary>
    public TimeSpan MemoryWait { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>The most compressed reads at once; each takes about 2 MiB.</summary>
    public int CompressedReads { get; init; } = 128;

    /// <summary>How long the client of a compressed read may take nothing.</summary>
    public TimeSpan ReadIdle { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>How it runs actions; null when it only keeps results.</summary>
    public SchedulerSettings? Execution { get; init; }

    /// <summary>The file of the tokens.</summary>
    public string TokensPath => Path.Combine(Directory, "tokens");
}

/// <summary>The server of a Ferme.</summary>
internal static class FermeServer
{
    // What the messages of a batch have beside the bytes of the blobs.
    private const int MessageOverhead = 1 << 20;

    /// <summary>
    /// The server over <paramref name="store"/>, not started; <paramref name="listen"/> says where it listens, and the
    /// scheduler takes its times from <paramref name="clock"/>.
    /// </summary>
    public static WebApplication Create(FermeSettings settings, FermeStore store, Action<IWebHostBuilder> listen, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(listen);
        var builder = WebApplication.CreateSlimBuilder();
        // Those of ASP.NET Core name clients by their addresses, which a Ferme does not keep.
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(static kestrel =>
        {
            kestrel.AddServerHeader = false;
            // The limits are those of the messages and of the store; a blob streams for as long as it is large.
            kestrel.Limits.MaxRequestBodySize = null;
            // A compressed upload that waits for memory leaves what its client sent ahead unread, which counts against the
            // window of the whole connection. That is as large as the windows of all its streams, so those that wait never
            // keep the data of the one they wait for from coming.
            var http2 = kestrel.Limits.Http2;
            http2.InitialConnectionWindowSize = http2.MaxStreamsPerConnection * http2.InitialStreamWindowSize;
        });
        // Between bind and listen nobody can connect yet, so nobody else ever reaches the socket.
        builder.WebHost.UseSockets(static sockets => sockets.CreateBoundListenSocket = static endpoint =>
        {
            var socket = SocketTransportOptions.CreateDefaultBoundListenSocket(endpoint);
            if (endpoint is UnixDomainSocketEndPoint && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(endpoint.ToString()!, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            return socket;
        });
        listen(builder.WebHost);
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(new TokenFile(settings.TokensPath));
        builder.Services.AddSingleton<AccessInterceptor>();
        builder.Services.AddSingleton(_ => new UploadWindows(settings.UploadWindowsMiB, settings.MemoryWait));
        builder.Services.AddSingleton(_ => new CompressedReads(settings.CompressedReads, settings.MemoryWait));
        if (settings.Execution is { } execution)
        {
            builder.Services.AddSingleton(clock ?? TimeProvider.System);
            builder.Services.AddSingleton(services => new Scheduler(execution, services.GetRequiredService<TimeProvider>()));
            builder.Services.AddHostedService<SchedulerClock>();
        }

        builder.Services.AddGrpc(grpc =>
        {
            grpc.MaxReceiveMessageSize = settings.MaxBatchBytes + MessageOverhead;
            grpc.MaxSendMessageSize = null;
            grpc.Interceptors.Add<AccessInterceptor>();
        });
        var app = builder.Build();
        app.MapGrpcService<CapabilitiesService>();
        app.MapGrpcService<StorageService>();
        app.MapGrpcService<ActionCacheService>();
        app.MapGrpcService<ByteStreamService>();
        if (settings.Execution is not null)
        {
            app.MapGrpcService<ExecutionService>();
            app.MapGrpcService<OperationsService>();
            app.MapGrpcService<WorkersService>();
        }

        return app;
    }

    /// <summary>
    /// Makes the server listen at <paramref name="address"/>: <c>grpcs://host:port</c> with
    /// <paramref name="tls"/>, <c>grpc://host:port</c> without TLS, or <c>grpc+unix:///path</c>.
    /// </summary>
    public static void Listen(KestrelServerOptions kestrel, Uri address, (X509Certificate2 Certificate, X509Certificate2Collection Chain)? tls)
    {
        ArgumentNullException.ThrowIfNull(kestrel);
        ArgumentNullException.ThrowIfNull(address);
        void Configure(ListenOptions options)
        {
            options.Protocols = HttpProtocols.Http2;
            if (tls is { } files)
            {
                options.UseHttps(https => (https.ServerCertificate, https.ServerCertificateChain) = files);
            }
        }

        if (address.Scheme == "grpc+unix")
        {
            kestrel.ListenUnixSocket(address.AbsolutePath, Configure);
        }
        else if (address.Host == "localhost")
        {
            kestrel.ListenLocalhost(address.Port, Configure);
        }
        else
        {
            kestrel.Listen(IPAddress.Parse(address.DnsSafeHost), address.Port, Configure);
        }
    }
}

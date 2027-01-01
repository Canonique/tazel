// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;

namespace Canonique.Tazel.Reapi;

/// <summary>The status codes of gRPC (<c>google.rpc.Code</c>).</summary>
public enum GrpcStatusCode
{
    /// <summary>The call succeeded.</summary>
    Ok = 0,
    /// <summary>The caller cancelled the call.</summary>
    Cancelled = 1,
    /// <summary>An error the server did not classify.</summary>
    Unknown = 2,
    /// <summary>The request was invalid.</summary>
    InvalidArgument = 3,
    /// <summary>The deadline passed before the call finished.</summary>
    DeadlineExceeded = 4,
    /// <summary>What the call asked for does not exist.</summary>
    NotFound = 5,
    /// <summary>What the call would create exists already.</summary>
    AlreadyExists = 6,
    /// <summary>The caller may not do this.</summary>
    PermissionDenied = 7,
    /// <summary>A quota or a size limit was reached.</summary>
    ResourceExhausted = 8,
    /// <summary>The server is not in a state to do this, such as having no matching worker.</summary>
    FailedPrecondition = 9,
    /// <summary>The call was aborted, usually by a conflict.</summary>
    Aborted = 10,
    /// <summary>A value was outside its range.</summary>
    OutOfRange = 11,
    /// <summary>The server does not have the method.</summary>
    Unimplemented = 12,
    /// <summary>The server, or a reply, broke an invariant.</summary>
    Internal = 13,
    /// <summary>The server cannot be reached for now.</summary>
    Unavailable = 14,
    /// <summary>Data was lost or is corrupt.</summary>
    DataLoss = 15,
    /// <summary>The caller's credentials were missing or refused.</summary>
    Unauthenticated = 16,
}

/// <summary>A gRPC call that ended with a status other than OK, or a server that cannot be reached or understood.</summary>
public sealed class GrpcException(GrpcStatusCode code, string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>The status of the call.</summary>
    public GrpcStatusCode Code { get; } = code;

    /// <summary>The blobs that the server names as missing, if it does: once they are uploaded, the same call can work.</summary>
    internal IReadOnlyList<Digest>? Missing { get; init; }
}

/// <summary>
/// A connection to a REAPI server, made with Grpc.Net.Client (Remote.md §1). The scheme of the address chooses the
/// transport: <c>grpcs://</c> is TLS, verified as any HTTPS connection is, with the certificates of the system;
/// <c>grpc://</c> is HTTP/2 without TLS, for a local network only, and takes neither a token nor a client certificate,
/// since they would travel in the clear; <c>grpc+unix://</c> is HTTP/2 over a Unix domain socket, whose file
/// permissions protect a token. Certificate validation is never turned off.
/// </summary>
/// <remarks>
/// Every call goes through <see cref="CallAsync{T}"/>, which turns the failures of Grpc.Net.Client into a
/// <see cref="GrpcException"/>, so callers handle one kind of error.
/// </remarks>
internal sealed class GrpcChannel : IDisposable
{
    /// <summary>The largest message read from a server: a batch or a chunk is far below it.</summary>
    public const int MaxReceiveMessage = 32 * 1024 * 1024;

    private readonly Grpc.Net.Client.GrpcChannel _channel;
    private readonly Metadata _headers;

    internal GrpcChannel(Uri address, Grpc.Net.Client.GrpcChannel channel, Metadata headers, TimeSpan? callTimeout = null)
    {
        Address = address;
        _channel = channel;
        _headers = headers;
        CallTimeout = callTimeout;
    }

    /// <summary><c>--remote-timeout</c>: the time limit of one call in place of the client's own; null for none given.</summary>
    public TimeSpan? CallTimeout { get; }

    /// <summary>The address as MODULE.csx wrote it.</summary>
    public Uri Address { get; }

    /// <summary>What names the server in messages: its host, or the path of its socket.</summary>
    public string Host => Address.Scheme == "grpc+unix" ? Address.AbsolutePath : Address.Host;

    /// <summary>The invoker the generated clients call through.</summary>
    public CallInvoker Invoker => _channel.CreateCallInvoker();

    /// <summary>Whether <paramref name="address"/> is one this channel speaks: grpcs, grpc or grpc+unix.</summary>
    public static bool IsGrpc(Uri address)
    {
        ArgumentNullException.ThrowIfNull(address);
        return address.Scheme is "grpcs" or "grpc" or "grpc+unix";
    }

    /// <summary>
    /// The channel to <paramref name="address"/>. <paramref name="handler"/> replaces the HTTP handler, for tests;
    /// otherwise one is made that pools HTTP/2 connections and presents <paramref name="clientCertificate"/>.
    /// </summary>
    public static GrpcChannel For(Uri address, string? token, X509Certificate2? clientCertificate = null,
        HttpMessageHandler? handler = null, IReadOnlyList<(string Name, string Value)>? extraHeaders = null, TimeSpan? callTimeout = null,
        int? maxConnections = null, Uri? proxy = null)
    {
        ArgumentNullException.ThrowIfNull(address);
        Uri target;
        string? socket = null;
        switch (address.Scheme)
        {
            case "grpcs":
                target = new UriBuilder(Uri.UriSchemeHttps, address.Host, address.Port is > 0 ? address.Port : 443).Uri;
                break;
            case "grpc":
                if (token is { Length: > 0 } || clientCertificate is not null)
                {
                    throw new ArgumentException(
                        $"{address} has no TLS, so it takes no Token and no client certificate; use grpcs://", nameof(address));
                }

                target = new UriBuilder(Uri.UriSchemeHttp, address.Host, address.Port is > 0 ? address.Port : 80).Uri;
                break;
            case "grpc+unix":
                socket = address.AbsolutePath;
                target = new Uri("http://localhost/");
                break;
            default:
                throw new ArgumentException($"{address} is not a grpcs://, grpc:// or grpc+unix:// address", nameof(address));
        }

        if (address.Scheme != "grpc+unix" && address.AbsolutePath is not ("/" or ""))
        {
            throw new ArgumentException($"{address} has a path; the REAPI instance name goes in Instance", nameof(address));
        }

        var headers = new Metadata();
        if (token is { Length: > 0 })
        {
            headers.Add("authorization", token.StartsWith("Bearer ", StringComparison.Ordinal) ? token : $"Bearer {token}");
        }

        foreach (var (name, value) in extraHeaders ?? [])
        {
            headers.Add(name, value);
        }

        var channel = Grpc.Net.Client.GrpcChannel.ForAddress(target, new Grpc.Net.Client.GrpcChannelOptions
        {
            HttpHandler = handler ?? MakeHandler(socket, clientCertificate, maxConnections, proxy),
            DisposeHttpClient = true,
            MaxReceiveMessageSize = MaxReceiveMessage,
            MaxSendMessageSize = MaxReceiveMessage,
            // Tazel retries what it decides to retry (RemoteExecution); the channel does not repeat calls on its own.
            MaxRetryAttempts = 0,
        });
        return new GrpcChannel(address, channel, headers, callTimeout);
    }

    /// <summary>The options of one call: the token, the deadline, and <paramref name="cancel"/>.</summary>
    public CallOptions Options(TimeSpan? deadline, CancellationToken cancel) =>
        new(_headers, deadline is { } limit ? DateTime.UtcNow + limit : null, cancel);

    /// <summary>
    /// Runs <paramref name="call"/>, turning a failed call into a <see cref="GrpcException"/> with its status; a
    /// cancellation that <paramref name="cancel"/> asked for stays an <see cref="OperationCanceledException"/>.
    /// </summary>
    public static async Task<T> CallAsync<T>(string method, Func<Task<T>> call, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(call);
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (RpcException error) when (error.StatusCode == StatusCode.Cancelled && cancel.IsCancellationRequested)
        {
            // gRPC gives the caller's own cancellation as a failed call.
            throw new OperationCanceledException($"{method}: cancelled", error, cancel);
        }
        catch (RpcException error)
        {
            throw Translate(method, error);
        }
    }

    /// <summary>The <see cref="GrpcException"/> of a failed call.</summary>
    public static GrpcException Translate(string method, RpcException error)
    {
        ArgumentNullException.ThrowIfNull(error);
        var code = (GrpcStatusCode)(int)error.StatusCode;
        var detail = error.Status.Detail;
        return code == GrpcStatusCode.DeadlineExceeded
            ? new GrpcException(code, $"{method}: no answer before the deadline", error)
            : new GrpcException(code, $"{method}: {code}{(detail.Length > 0 ? $": {detail}" : "")}", error)
            {
                Missing = Digest.ListOf(MissingBlobs.NamedIn(error.Trailers.GetValueBytes(MissingBlobs.Trailer))),
            };
    }

    public void Dispose() => _channel.Dispose();

    /// <summary>
    /// The HTTP handler of a remote: pooled HTTP/2 connections, the client certificate, at most
    /// <paramref name="maxConnections"/> to one server, and the proxy of <c>--remote-proxy</c>: an HTTP proxy, or a
    /// <c>unix://</c> socket every connection goes through.
    /// </summary>
    internal static SocketsHttpHandler MakeHandler(string? socket, X509Certificate2? clientCertificate, int? maxConnections = null,
        Uri? proxy = null)
    {
        // A proxy on a Unix socket takes every connection, as grpc+unix:// does.
        var path = proxy is { Scheme: "unix" } ? proxy.AbsolutePath : socket;

        var handler = new SocketsHttpHandler
        {
            EnableMultipleHttp2Connections = true,
            KeepAlivePingDelay = TimeSpan.FromSeconds(60),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(30),
            ConnectTimeout = TimeSpan.FromSeconds(10),
            // A redirect would take the headers of the user and the client certificate to another host.
            AllowAutoRedirect = false,
        };
        if (clientCertificate is not null)
        {
            handler.SslOptions.ClientCertificates = [clientCertificate];
        }

        if (maxConnections is { } most)
        {
            handler.MaxConnectionsPerServer = most;
        }

        if (proxy is { Scheme: "http" or "https" })
        {
            handler.Proxy = new WebProxy(proxy);
            handler.UseProxy = true;
        }

        if (path is not null)
        {
            handler.ConnectCallback = async (_, cancel) =>
            {
                var connection = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await connection.ConnectAsync(new UnixDomainSocketEndPoint(path), cancel).ConfigureAwait(false);
                    return new NetworkStream(connection, ownsSocket: true);
                }
                catch
                {
                    connection.Dispose();
                    throw;
                }
            };
        }

        return handler;
    }
}

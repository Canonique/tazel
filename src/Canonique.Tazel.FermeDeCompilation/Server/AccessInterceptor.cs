// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading.Tasks;
using Grpc.Core;
using Grpc.Core.Interceptors;

namespace Canonique.Tazel.FermeDeCompilation.Server;

/// <summary>
/// Lets a call through when its token has the scope the method needs. A method this class does not name is refused, so
/// a service added later is closed until somebody decides what it needs.
/// </summary>
internal sealed class AccessInterceptor(FermeSettings settings, TokenFile tokens) : Interceptor
{
    private const string Bearer = "Bearer ";

    // Who has actions run and who runs them both store blobs and read them.
    private const Scopes Running = Scopes.Execute | Scopes.Worker;
    private const Scopes Any = Scopes.CacheRead | Scopes.CacheWrite | Running;
    private static readonly object ScopesKey = new();
    private static readonly object AgainKey = new();

    /// <summary>What the client of <paramref name="context"/> may do.</summary>
    public static Scopes ScopesOf(ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.UserState.TryGetValue(ScopesKey, out var scopes) ? (Scopes)scopes : Scopes.None;
    }

    /// <summary>
    /// Looks again whether the client of <paramref name="context"/> may make its call, for one that stays open: its token
    /// may have been revoked since.
    /// </summary>
    /// <exception cref="RpcException">It may not any more.</exception>
    public static void CheckAgain(ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        ((Action)context.UserState[AgainKey])();
    }

    /// <inheritdoc/>
    public override Task<TResponse> UnaryServerHandler<TRequest, TResponse>(
        TRequest request, ServerCallContext context, UnaryServerMethod<TRequest, TResponse> continuation)
    {
        Check(context);
        return continuation(request, context);
    }

    /// <inheritdoc/>
    public override Task<TResponse> ClientStreamingServerHandler<TRequest, TResponse>(
        IAsyncStreamReader<TRequest> requestStream, ServerCallContext context, ClientStreamingServerMethod<TRequest, TResponse> continuation)
    {
        Check(context);
        return continuation(requestStream, context);
    }

    /// <inheritdoc/>
    public override Task ServerStreamingServerHandler<TRequest, TResponse>(
        TRequest request, IServerStreamWriter<TResponse> responseStream, ServerCallContext context,
        ServerStreamingServerMethod<TRequest, TResponse> continuation)
    {
        Check(context);
        return continuation(request, responseStream, context);
    }

    /// <inheritdoc/>
    public override Task DuplexStreamingServerHandler<TRequest, TResponse>(
        IAsyncStreamReader<TRequest> requestStream, IServerStreamWriter<TResponse> responseStream, ServerCallContext context,
        DuplexStreamingServerMethod<TRequest, TResponse> continuation)
    {
        Check(context);
        return continuation(requestStream, responseStream, context);
    }

    // One of these scopes is needed. Who may only write still has to ask what there is to write to and what is missing.
    private static Scopes? Needed(string method) => method[(method.LastIndexOf('.') + 1)..] switch
    {
        "Capabilities/GetCapabilities" => Any,
        "ContentAddressableStorage/FindMissingBlobs" => Any,
        "ContentAddressableStorage/BatchReadBlobs" => Scopes.CacheRead | Running,
        "ContentAddressableStorage/BatchUpdateBlobs" => Scopes.CacheWrite | Running,
        "ActionCache/GetActionResult" => Scopes.CacheRead | Scopes.Execute,
        "ActionCache/UpdateActionResult" => Scopes.CacheWrite,
        "ByteStream/Read" => Scopes.CacheRead | Running,
        "ByteStream/Write" => Scopes.CacheWrite | Running,
        "ByteStream/QueryWriteStatus" => Scopes.CacheWrite | Running,
        "Execution/Execute" => Scopes.Execute,
        "Execution/WaitExecution" => Scopes.Execute,
        "Operations/GetOperation" => Scopes.Execute,
        "Operations/CancelOperation" => Scopes.Execute,
        "Workers/Work" => Scopes.Worker,
        _ => null,
    };

    private void Check(ServerCallContext context)
    {
        context.UserState[ScopesKey] = Allowed(context);
        context.UserState[AgainKey] = () => { _ = Allowed(context); };
    }

    private Scopes Allowed(ServerCallContext context)
    {
        if (Needed(context.Method) is not { } needed)
        {
            throw new RpcException(new Status(StatusCode.Unimplemented, $"{context.Method} is not offered here"));
        }

        var scopes = settings.Anonymous;
        if (context.RequestHeaders.GetValue("authorization") is { } header)
        {
            var known = header.StartsWith(Bearer, StringComparison.OrdinalIgnoreCase) ? FromFile(header[Bearer.Length..].Trim()) : Scopes.None;
            // A wrong token is an error even where nobody needs one: its owner believes it works.
            scopes = known != Scopes.None
                ? scopes | known
                : throw new RpcException(new Status(StatusCode.Unauthenticated, "the token is not one of this Ferme"));
        }

        if (scopes == Scopes.None)
        {
            throw new RpcException(new Status(StatusCode.Unauthenticated, "this Ferme needs a token"));
        }

        if ((scopes & needed) == Scopes.None)
        {
            throw new RpcException(new Status(StatusCode.PermissionDenied, $"this needs the scope {TokenFile.NamesOf(needed)}"));
        }

        return scopes;
    }

    private Scopes FromFile(string token)
    {
        try
        {
            return tokens.ScopesOf(token);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "this Ferme cannot read its tokens", error));
        }
    }
}

// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Canonique.Tazel.Dsl.Module.Prelude;

namespace Canonique.Tazel.Cache;

/// <summary><c>--remote-print-execution-messages</c>: the runs whose messages from the executor are printed.</summary>
internal enum ExecutionMessages
{
    /// <summary>Only those of runs that failed; the default, as in Bazel.</summary>
    Failure,

    /// <summary>Only those of runs that succeeded.</summary>
    Success,

    /// <summary>Every one.</summary>
    All,
}

/// <summary>
/// The <c>--remote-*</c> options of one command, over what MODULE.csx sets for its remote cache and its executor
/// (CLI.md): the instance name, extra headers, the time limit of a call, and whether results are read and written.
/// </summary>
internal sealed record RemoteOptions
{
    /// <summary>No option given.</summary>
    public static RemoteOptions None { get; } = new();

    /// <summary><c>--remote-instance-name</c>: the REAPI instance name in place of MODULE.csx's <c>Instance</c>.</summary>
    public string? Instance { get; init; }

    /// <summary><c>--remote-header</c> and <c>--remote-cache-header</c>: sent to the remote cache.</summary>
    public IReadOnlyList<(string Name, string Value)> CacheHeaders { get; init; } = [];

    /// <summary><c>--remote-header</c> and <c>--remote-exec-header</c>: sent to the executor.</summary>
    public IReadOnlyList<(string Name, string Value)> ExecHeaders { get; init; } = [];

    /// <summary><c>--remote-timeout</c>: the time limit of one call; null for Tazel's own.</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary><c>--noremote-accept-cached</c>: false when results are not read, whatever MODULE.csx says.</summary>
    public bool AcceptCached { get; init; } = true;

    /// <summary><c>--noremote-upload-local-results</c>: false when results are not written, whatever MODULE.csx says.</summary>
    public bool UploadLocalResults { get; init; } = true;

    /// <summary><c>--remote-retries</c>: how many more times a remote run that failed for the server's sake is tried; default 2.</summary>
    public int Retries { get; init; } = 2;

    /// <summary>
    /// <c>--noremote-local-fallback</c>: false when an action whose remote runs all failed fails too, instead of running
    /// on this machine.
    /// </summary>
    public bool LocalFallback { get; init; } = true;

    /// <summary><c>--remote-default-exec-properties</c>: platform properties under those the platform sets itself.</summary>
    public IReadOnlyList<(string Name, string Value)> DefaultExecProperties { get; init; } = [];

    /// <summary><c>--remote-max-connections</c>: connections to one server at most; null for the handler's own.</summary>
    public int? MaxConnections { get; init; }

    /// <summary><c>--remote-proxy</c>: an <c>http://</c> proxy, or <c>unix:/path</c>, the socket of a local proxy.</summary>
    public Uri? Proxy { get; init; }

    /// <summary>
    /// <c>--noremote-cache-compression</c>: false when blobs travel uncompressed even to a REAPI server that offers zstd.
    /// By default they are sent and fetched zstd-compressed whenever the server offers it.
    /// </summary>
    public bool CacheCompression { get; init; } = true;

    /// <summary><c>--remote-print-execution-messages</c>: which runs' messages from the executor are printed.</summary>
    public ExecutionMessages PrintExecutionMessages { get; init; } = ExecutionMessages.Failure;

    /// <summary>The waits between tries: half a second, then four times longer each time, at most ten seconds.</summary>
    public IReadOnlyList<TimeSpan> Backoff() =>
        [.. Enumerable.Range(0, Retries).Select(i => TimeSpan.FromMilliseconds(Math.Min(500 * Math.Pow(4, i), 10_000)))];

    /// <summary>Reads <c>--remote-proxy</c>: <c>http://host:port</c>, or <c>unix:/path</c>.</summary>
    public static Uri ParseProxy(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.StartsWith("unix:", StringComparison.Ordinal) && text.Length > 6 && text[5] == '/')
        {
            return new Uri($"unix://{text[5..]}");
        }

        return Uri.TryCreate(text, UriKind.Absolute, out var proxy) && proxy.Scheme is "http" or "https" && proxy.AbsolutePath is "/" or ""
            ? proxy
            : throw new FormatException($"--remote-proxy takes http://host:port, https://host:port or unix:/path, not '{text}'");
    }

    /// <summary>Headers Tazel sets itself, which an option may not change.</summary>
    private static readonly string[] Reserved = ["authorization", "content-type", "te", "user-agent", "grpc-timeout", "host"];

    /// <summary>
    /// <paramref name="remote"/> with these options: the instance name in place of its own, and reading and writing only
    /// where both it and the options allow them. The options never turn on what MODULE.csx leaves off.
    /// </summary>
    public Remote Apply(Remote remote)
    {
        ArgumentNullException.ThrowIfNull(remote);
        if (Instance is null && AcceptCached && UploadLocalResults)
        {
            return remote;
        }

        var settings = remote.Settings;
        return Remote.From(remote.Url.OriginalString, new RemoteSettings
        {
            Read = settings.Read && AcceptCached,
            Write = settings.Write && UploadLocalResults,
            Token = settings.Token,
            PublicKey = settings.PublicKey,
            SigningKey = settings.SigningKey,
            EncryptionKey = settings.EncryptionKey,
            DecryptionKey = settings.DecryptionKey,
            Instance = Instance ?? settings.Instance,
            ClientCertificate = settings.ClientCertificate,
            ClientKey = settings.ClientKey,
            Region = settings.Region,
            Endpoint = settings.Endpoint,
            TimeToLive = settings.TimeToLive,
            MaxBlobSize = settings.MaxBlobSize,
        });
    }

    /// <summary>Reads one header option, <c>Name=Value</c>; <see cref="FormatException"/> when it is not one Tazel sends.</summary>
    public static (string Name, string Value) ParseHeader(string text, string option)
    {
        ArgumentNullException.ThrowIfNull(text);
        var equals = text.IndexOf('=', StringComparison.Ordinal);
        var name = equals < 0 ? text : text[..equals];
        if (equals <= 0 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') || !char.IsAsciiLetterOrDigit(name[0]))
        {
            throw new FormatException($"{option} takes Name=Value, with a name of letters, digits, '-', '_' and '.', not '{text}'");
        }

        var value = text[(equals + 1)..];
        var lower = name.ToLowerInvariant();
        if (Reserved.Contains(lower, StringComparer.Ordinal) || lower.StartsWith("grpc-", StringComparison.Ordinal) ||
            lower.EndsWith("-bin", StringComparison.Ordinal))
        {
            throw new FormatException($"{option} cannot set {name}, which Tazel sets itself or which is not text; a token goes in Token of MODULE.csx");
        }

        return value.All(c => c is >= ' ' and <= '~')
            ? (lower, value)
            : throw new FormatException($"{option}: the value of {name} is printable ASCII only");
    }

    /// <summary>Reads <c>--remote-timeout</c>: whole seconds from 1 to 86400, with <c>s</c> after them if you like.</summary>
    public static TimeSpan ParseTimeout(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var digits = text.EndsWith('s') ? text[..^1] : text;
        return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds is >= 1 and <= 86400
            ? TimeSpan.FromSeconds(seconds)
            : throw new FormatException($"--remote-timeout takes whole seconds from 1 to 86400, not '{text}'");
    }
}

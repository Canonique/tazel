// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Canonique.Tazel.Daemon;

/// <summary>Versioned, bounded JSON-line framing for daemon control requests and replies.</summary>
internal static class DaemonProtocol
{
    public const int ProtocolVersion = 2;

    /// <summary>The most bytes of one message. A request to run a command holds the whole environment.</summary>
    public const int MaxLineBytes = 4 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task WriteAsync<T>(Stream stream, T payload, CancellationToken cancel)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        if (bytes.Length > MaxLineBytes)
        {
            throw new InvalidDataException($"daemon message exceeds {MaxLineBytes} bytes");
        }

        await stream.WriteAsync(bytes, cancel).ConfigureAwait(false);
        await stream.WriteAsync("\n"u8.ToArray(), cancel).ConfigureAwait(false);
        await stream.FlushAsync(cancel).ConfigureAwait(false);
    }

    public static async Task<T?> ReadAsync<T>(Stream stream, CancellationToken cancel) =>
        (await ReadWithRestAsync<T>(stream, cancel).ConfigureAwait(false)).Message;

    /// <summary>Reads one message, and what arrived together with it but comes after it.</summary>
    public static async Task<(T? Message, byte[] Trailing)> ReadWithRestAsync<T>(Stream stream, CancellationToken cancel)
    {
        var buffer = new byte[16 * 1024];
        using var line = new MemoryStream();
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancel).ConfigureAwait(false);
            var end = Array.IndexOf(buffer, (byte)'\n', 0, read);
            var taken = end < 0 ? read : end;
            if (line.Length + taken > MaxLineBytes)
            {
                throw new InvalidDataException($"daemon message exceeds {MaxLineBytes} bytes");
            }

            await line.WriteAsync(buffer.AsMemory(0, taken), cancel).ConfigureAwait(false);
            if (read > 0 && end < 0)
            {
                continue;
            }

            var rest = end < 0 ? [] : buffer[(end + 1)..read];
            return (line.Length == 0
                ? default
                : JsonSerializer.Deserialize<T>(line.GetBuffer().AsSpan(0, (int)line.Length), JsonOptions), rest);
        }
    }

    public static async Task<DaemonReply?> SendAsync(string socketPath, DaemonRequest request, TimeSpan timeout, CancellationToken cancel)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        linked.CancelAfter(timeout);
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), linked.Token).ConfigureAwait(false);
        var stream = new NetworkStream(socket, ownsSocket: false);
        await using (stream.ConfigureAwait(false))
        {
            await WriteAsync(stream, request, linked.Token).ConfigureAwait(false);
            return await ReadAsync<DaemonReply>(stream, linked.Token).ConfigureAwait(false);
        }
    }
}

/// <summary>What a client asks for: <c>status</c>, <c>shutdown</c> or <see cref="Run"/>.</summary>
internal sealed record DaemonRequest(int Version, string Kind, bool Graceful = true)
{
    /// <summary>The kind that runs a command line; the other properties belong to it.</summary>
    public const string Run = "run";

    /// <summary>The build of the client's Tazel; a daemon of another build declines.</summary>
    public string? AssemblyMvid { get; init; }

    /// <summary>The command line, without the name of the program.</summary>
    public string[]? Arguments { get; init; }

    /// <summary>The working directory of the client.</summary>
    public string? Directory { get; init; }

    /// <summary>The environment of the client, which the command and the tools it starts see.</summary>
    public Dictionary<string, string>? Environment { get; init; }

    /// <summary>The standard output of the client.</summary>
    public DaemonTerminal? Terminal { get; init; }
}

internal sealed record DaemonReply(
    int Version,
    bool Ok,
    int Pid,
    string AssemblyMvid,
    string TazelVersion,
    string DotnetVersion,
    long HeapBytes,
    long MaxHeapBytes,
    long UptimeSeconds,
    string? ActiveCommand,
    string? Message);

internal sealed record DaemonMetadata(
    int Pid,
    string AssemblyMvid,
    string TazelVersion,
    string SocketPath,
    DateTimeOffset StartedUtc,
    long MaxHeapBytes);

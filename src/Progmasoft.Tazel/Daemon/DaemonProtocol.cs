// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Progmasoft.Tazel.Daemon;

/// <summary>Versioned, bounded JSON-line framing for daemon control requests and replies.</summary>
internal static class DaemonProtocol
{
    public const int ProtocolVersion = 1;
    public const int MaxLineBytes = 64 * 1024;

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

    public static async Task<T?> ReadAsync<T>(Stream stream, CancellationToken cancel)
    {
        var buffer = new byte[1];
        using var line = new MemoryStream();
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancel).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (buffer[0] == (byte)'\n')
            {
                break;
            }

            if (line.Length >= MaxLineBytes)
            {
                throw new InvalidDataException($"daemon message exceeds {MaxLineBytes} bytes");
            }

            line.WriteByte(buffer[0]);
        }

        if (line.Length == 0)
        {
            return default;
        }

        return JsonSerializer.Deserialize<T>(Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length), JsonOptions);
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

internal sealed record DaemonRequest(int Version, string Kind, bool Graceful = true);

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

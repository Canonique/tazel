// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Canonique.Tazel.Daemon;

/// <summary>What a frame from the daemon holds while it runs a command.</summary>
internal enum DaemonFrameKind : byte
{
    /// <summary>Bytes for the client's standard output.</summary>
    Output = 1,

    /// <summary>Bytes for the client's standard error.</summary>
    Error = 2,

    /// <summary>The command ended; four bytes hold its exit status.</summary>
    Exit = 3,

    /// <summary>Another command runs, and this one waits for it.</summary>
    Waiting = 4,

    /// <summary>The daemon does not run this command and has done nothing; the client runs it.</summary>
    Declined = 5,

    /// <summary>The daemon begins with the command. From here on the client must not run it a second time.</summary>
    Accepted = 6,
}

/// <summary>One frame: a kind and its bytes.</summary>
internal readonly record struct DaemonFrame(DaemonFrameKind Kind, ReadOnlyMemory<byte> Payload);

/// <summary>Reads and writes frames: one byte for the kind, four for the length, then the bytes.</summary>
internal static class DaemonFrames
{
    /// <summary>The most bytes in one frame; longer output takes several.</summary>
    public const int MaxPayloadBytes = 1024 * 1024;

    private const int HeaderBytes = 5;

    /// <summary>Writes one frame of at most <see cref="MaxPayloadBytes"/>.</summary>
    public static void Write(Stream stream, DaemonFrameKind kind, ReadOnlySpan<byte> payload)
    {
        Span<byte> header = stackalloc byte[HeaderBytes];
        header[0] = (byte)kind;
        BinaryPrimitives.WriteInt32LittleEndian(header[1..], payload.Length);
        stream.Write(header);
        stream.Write(payload);
    }

    /// <summary>The next frame, or null when the daemon closed the connection between two frames.</summary>
    /// <exception cref="InvalidDataException">The frame is of no known kind or too long.</exception>
    /// <exception cref="EndOfStreamException">The connection ended within a frame.</exception>
    public static async Task<DaemonFrame?> ReadAsync(Stream stream, CancellationToken cancel)
    {
        var header = new byte[HeaderBytes];
        var first = await stream.ReadAtLeastAsync(header, 1, throwOnEndOfStream: false, cancel).ConfigureAwait(false);
        if (first == 0)
        {
            return null;
        }

        await stream.ReadExactlyAsync(header.AsMemory(first), cancel).ConfigureAwait(false);
        var kind = (DaemonFrameKind)header[0];
        var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(1));
        if (!Enum.IsDefined(kind) || length is < 0 or > MaxPayloadBytes)
        {
            throw new InvalidDataException("the daemon sent a frame that Tazel does not know");
        }

        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancel).ConfigureAwait(false);
        return new DaemonFrame(kind, payload);
    }
}

/// <summary>A stream whose bytes go to the client as frames of one kind.</summary>
internal sealed class DaemonFrameStream(Stream client, DaemonFrameKind kind, System.Threading.Lock gate, Action? beforeFirstWrite = null) : Stream
{
    /// <inheritdoc/>
    public override bool CanRead => false;

    /// <inheritdoc/>
    public override bool CanSeek => false;

    /// <inheritdoc/>
    public override bool CanWrite => true;

    /// <inheritdoc/>
    public override long Length => throw new NotSupportedException();

    /// <inheritdoc/>
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <inheritdoc/>
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (!buffer.IsEmpty)
        {
            beforeFirstWrite?.Invoke();
        }

        while (!buffer.IsEmpty)
        {
            var part = buffer[..Math.Min(buffer.Length, DaemonFrames.MaxPayloadBytes)];
            buffer = buffer[part.Length..];
            try
            {
                lock (gate)
                {
                    DaemonFrames.Write(client, kind, part);
                }
            }
            catch (IOException)
            {
                // The client is gone, and the command is being cancelled for it.
                return;
            }
        }
    }

    /// <inheritdoc/>
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    /// <inheritdoc/>
    public override void Flush()
    {
        // Each write is a frame of its own already.
    }

    /// <inheritdoc/>
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <inheritdoc/>
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc/>
    public override void SetLength(long value) => throw new NotSupportedException();
}

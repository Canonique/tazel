// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Canonique.Tazel.Daemon;

/// <summary>
/// Asks the daemon to run a command line. Unlike the other requests it is not JSON: a client is a process of its own for
/// each command, and setting up a serializer took it longer than everything else before the command began. It is a line,
/// <c>run VERSION BYTES</c>, and then that many bytes: strings in UTF-8 that each end with a NUL, which no argument and no
/// variable can hold. <c>src/Canonique.Tazel.Client</c> sends it as well. A daemon that does not know it finds no JSON in the line and closes the connection.
/// </summary>
/// <param name="Build">The build of the client's Tazel (<see cref="DaemonConfig.Build"/>); a daemon of another build declines.</param>
/// <param name="Arguments">The command line, without the name of the program.</param>
/// <param name="Directory">The working directory of the client.</param>
/// <param name="Environment">The environment of the client, which the command and the tools it starts see.</param>
/// <param name="Terminal">The standard output of the client.</param>
internal sealed record DaemonRunRequest(
    string Build, string[] Arguments, string Directory, Dictionary<string, string> Environment, DaemonTerminal Terminal)
{
    /// <summary>The version of this request and of the frames that answer it.</summary>
    public const int Version = 1;

    private const string Prefix = "run ";

    /// <summary>The request as it is sent.</summary>
    /// <exception cref="InvalidDataException">It is longer than <see cref="DaemonProtocol.MaxLineBytes"/>.</exception>
    public byte[] ToBytes()
    {
        var text = new StringBuilder();
        Add(Build);
        Add(Directory);
        Add(Terminal.IsTerminal ? "1" : "0");
        Add(Terminal.Width.ToString(CultureInfo.InvariantCulture));
        Add(Terminal.Height.ToString(CultureInfo.InvariantCulture));
        Add(Arguments.Length.ToString(CultureInfo.InvariantCulture));
        foreach (var argument in Arguments)
        {
            Add(argument);
        }

        foreach (var (name, value) in Environment)
        {
            Add(name);
            Add(value);
        }

        var strings = text.ToString();
        var length = Encoding.UTF8.GetByteCount(strings);
        if (length > DaemonProtocol.MaxLineBytes)
        {
            throw new InvalidDataException($"daemon message exceeds {DaemonProtocol.MaxLineBytes} bytes");
        }

        return Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{Prefix}{Version} {length}\n{strings}"));

        void Add(string value) => text.Append(value).Append('\0');
    }

    /// <summary>Whether <paramref name="line"/>, the first of a connection, begins such a request.</summary>
    public static bool IsBegunBy(ReadOnlySpan<byte> line) => line.StartsWith("run "u8);

    /// <summary>
    /// Reads the request that <paramref name="line"/> begins, of which <paramref name="rest"/> has arrived already, and
    /// what came after it.
    /// </summary>
    /// <returns>The request, or null when it is of another <see cref="Version"/>.</returns>
    /// <exception cref="InvalidDataException">It is not such a request, or too long.</exception>
    /// <exception cref="EndOfStreamException">The connection ended within it.</exception>
    public static async Task<(DaemonRunRequest? Request, byte[] Trailing)> ReadAsync(
        Stream stream, byte[] line, byte[] rest, CancellationToken cancel)
    {
        var header = Encoding.UTF8.GetString(line)[Prefix.Length..].Split(' ');
        if (header[0] != Version.ToString(CultureInfo.InvariantCulture))
        {
            return (null, []);
        }

        if (header.Length != 2 || !int.TryParse(header[1], NumberStyles.None, CultureInfo.InvariantCulture, out var length) ||
            length > DaemonProtocol.MaxLineBytes)
        {
            throw Malformed();
        }

        var bytes = new byte[length];
        var arrived = Math.Min(length, rest.Length);
        rest.AsSpan(0, arrived).CopyTo(bytes);
        await stream.ReadExactlyAsync(bytes.AsMemory(arrived), cancel).ConfigureAwait(false);
        return (Parse(bytes), rest[arrived..]);
    }

    private static DaemonRunRequest Parse(byte[] bytes)
    {
        var strings = Encoding.UTF8.GetString(bytes).Split('\0');
        // The last string ends with a NUL as well, so the last part is empty.
        const int Fixed = 6;
        if (strings.Length <= Fixed || strings[^1].Length > 0 || Number(strings[5]) is var count && count > strings.Length - 1 - Fixed ||
            (strings.Length - 1 - Fixed - count) % 2 != 0)
        {
            throw Malformed();
        }

        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var at = Fixed + count; at < strings.Length - 1; at += 2)
        {
            environment[strings[at]] = strings[at + 1];
        }

        return new DaemonRunRequest(
            strings[0], strings[Fixed..(Fixed + count)], strings[1], environment,
            new DaemonTerminal(strings[2] == "1", Number(strings[3]), Number(strings[4])));
    }

    private static int Number(string text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : throw Malformed();

    private static InvalidDataException Malformed() => new("the request to run a command is malformed");
}

// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Canonique.Tazel.Daemon;

/// <summary>Runs a command line of this process in the daemon.</summary>
internal static class DaemonRunner
{
    /// <summary>The byte that asks the daemon to cancel the command.</summary>
    public const byte CancelByte = (byte)'C';

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The exit status of the command, or null when the daemon did nothing and the caller has to run it: there is no
    /// daemon, it is of another build, or the command is not for it.
    /// </summary>
    public static async Task<int?> TryRunAsync(
        string[] arguments, string directory, DaemonConfig config, Stream output, Stream errors, CancellationToken cancel)
    {
        if (config.Mode == DaemonMode.Off || !IsForDaemon(arguments) || !IsUtf8())
        {
            return null;
        }

        if (config.Mode == DaemonMode.Start)
        {
            var started = await DaemonClient.StartAsync(config, cancel).ConfigureAwait(false);
            if (!started.Ok)
            {
                Say(errors, $"the daemon did not start, so this command runs without it: {started.Message}");
                return null;
            }
        }
        else if (!File.Exists(config.SocketPath))
        {
            return null;
        }

        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        if (!await ConnectAsync(socket, config.SocketPath, cancel).ConfigureAwait(false))
        {
            return null;
        }

        var stream = new NetworkStream(socket, ownsSocket: false);
        await using (stream.ConfigureAwait(false))
        {
            var request = new DaemonRequest(DaemonProtocol.ProtocolVersion, DaemonRequest.Run)
            {
                AssemblyMvid = config.AssemblyMvid,
                Arguments = arguments,
                Directory = directory,
                Environment = OwnEnvironment(),
                Terminal = DaemonTerminal.Current(),
            };
            return await RunAsync(stream, request, output, errors, cancel).ConfigureAwait(false);
        }
    }

    /// <summary>Whether the first word is a command that the daemon runs. Everything else is decided there.</summary>
    /// <remarks>It reads as little as it can: this runs before every command, daemon or not.</remarks>
    internal static bool IsForDaemon(string[] arguments)
    {
        if (arguments.Length == 0 || arguments[0] is not ("build" or "test" or "query"))
        {
            return false;
        }

        foreach (var argument in arguments)
        {
            // Settings of the runtime hold for one process and one command.
            if (argument.StartsWith("--dotnet-settings", StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static async Task<int?> RunAsync(
        NetworkStream stream, DaemonRequest request, Stream output, Stream errors, CancellationToken cancel)
    {
        var begun = false;
        try
        {
            await DaemonProtocol.WriteAsync(stream, request, cancel).ConfigureAwait(false);
            // The daemon answers a cancellation with the exit status, so reading goes on after it.
            await using var registration = cancel.Register(() => RequestCancel(stream)).ConfigureAwait(false);
            while (await DaemonFrames.ReadAsync(stream, CancellationToken.None).ConfigureAwait(false) is { } frame)
            {
                switch (frame.Kind)
                {
                    case DaemonFrameKind.Declined:
                        return null;
                    case DaemonFrameKind.Exit when frame.Payload.Length == sizeof(int):
                        return BinaryPrimitives.ReadInt32LittleEndian(frame.Payload.Span);
                    case DaemonFrameKind.Waiting:
                        Say(errors, "waiting for another command in the daemon");
                        break;
                    case DaemonFrameKind.Output:
                        begun = true;
                        await output.WriteAsync(frame.Payload, CancellationToken.None).ConfigureAwait(false);
                        await output.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                        break;
                    default:
                        begun = true;
                        await errors.WriteAsync(frame.Payload, CancellationToken.None).ConfigureAwait(false);
                        break;
                }
            }
        }
        catch (Exception error) when (error is IOException or SocketException or InvalidDataException or OperationCanceledException)
        {
            if (cancel.IsCancellationRequested)
            {
                return 130;
            }
        }

        if (!begun)
        {
            // It ended before it said anything. Running a build again does no harm, unlike guessing its result.
            return null;
        }

        Say(errors, "the daemon ended while it ran this command; run it again");
        return 1;
    }

    private static async Task<bool> ConnectAsync(Socket socket, string path, CancellationToken cancel)
    {
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limited.CancelAfter(ConnectTimeout);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), limited.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception error) when (error is SocketException or OperationCanceledException)
        {
            return false;
        }
    }

    private static void RequestCancel(NetworkStream stream)
    {
        try
        {
            stream.WriteByte(CancelByte);
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException)
        {
            // The command ended in the meantime.
        }
    }

    private static Dictionary<string, string> OwnEnvironment()
    {
        var variables = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            variables[(string)entry.Key] = (string?)entry.Value ?? "";
        }

        return variables;
    }

    private static bool IsUtf8() => Console.OutputEncoding.CodePage == Encoding.UTF8.CodePage;

    private static void Say(Stream errors, string message)
    {
        errors.Write(Encoding.UTF8.GetBytes($"tazel: {message}\n"));
        errors.Flush();
    }
}

// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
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

    /// <summary>How long output may stay blocked after a cancellation, as by a pager that reads no more.</summary>
    internal static TimeSpan BlockedOutputLimit { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// The exit status of the command, or null when the daemon did nothing and the caller has to run it: there is no
    /// daemon, it is of another build, or the command is not for it.
    /// </summary>
    public static async Task<int?> TryRunAsync(
        string[] arguments, string directory, DaemonConfig config, Stream output, Stream errors, CancellationToken cancel,
        Func<DaemonWish>? wish = null)
    {
        if (config.Mode == DaemonMode.Off || !IsForDaemon(arguments) || !IsUtf8() || DaemonStart.IsOnItsOwn())
        {
            return null;
        }

        if (config.Mode == DaemonMode.Start)
        {
            if (await StartProblemAsync(config, cancel).ConfigureAwait(false) is { } problem)
            {
                Say(errors, $"the daemon did not start, so this command runs without it: {problem}");
                return null;
            }

            return await AskAsync(arguments, directory, config, output, errors, cancel).ConfigureAwait(false);
        }

        if (await AskAsync(arguments, directory, config, output, errors, cancel).ConfigureAwait(false) is { } status)
        {
            return status;
        }

        // Asked only now: most commands find a daemon, and what the wish depends on takes time to read.
        return wish is not null && !cancel.IsCancellationRequested &&
            await DaemonStart.TryAsync(config, wish(), message => Say(errors, message), cancel).ConfigureAwait(false)
            ? await AskAsync(arguments, directory, config, output, errors, cancel).ConfigureAwait(false)
            : null;
    }

    /// <summary>Asks the daemon that runs to run the command; null when there is none, or it did nothing.</summary>
    private static async Task<int?> AskAsync(
        string[] arguments, string directory, DaemonConfig config, Stream output, Stream errors, CancellationToken cancel)
    {
        if (!File.Exists(config.SocketPath))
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
            var request = new DaemonRunRequest(config.Build, arguments, directory, OwnEnvironment(), DaemonTerminal.Current());
            return await RunAsync(stream, request, output, errors, cancel).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Whether the daemon may take a command line. Only the daemon parses it, and declines what it does not run, so this
    /// need not know which options take a value: <c>--color never build</c> has an option before the command.
    /// </summary>
    internal static bool IsForDaemon(string[] arguments)
    {
        var words = arguments.TakeWhile(argument => argument != "--").ToList();
        return words.Count > 0 && (IsCommand(words[0]) || (words[0].StartsWith('-') && words.Any(IsCommand))) &&
            !words.Any(word => word.StartsWith("--dotnet-settings", StringComparison.Ordinal));
    }

    private static bool IsCommand(string word) => word is "build" or "test" or "query";

    private static async Task<int?> RunAsync(
        NetworkStream stream, DaemonRunRequest request, Stream output, Stream errors, CancellationToken cancel)
    {
        var accepted = false;
        try
        {
            await stream.WriteAsync(request.ToBytes(), cancel).ConfigureAwait(false);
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
                    case DaemonFrameKind.Accepted:
                        accepted = true;
                        break;
                    default:
                        await ForwardAsync(frame.Kind == DaemonFrameKind.Output ? output : errors, frame.Payload, cancel).ConfigureAwait(false);
                        break;
                }
            }
        }
        catch (TimeoutException)
        {
            // Nobody reads the output any more. Closing the connection cancels the command as well.
            return 130;
        }
        catch (Exception error) when (error is IOException or SocketException or InvalidDataException or OperationCanceledException)
        {
            if (cancel.IsCancellationRequested)
            {
                return 130;
            }
        }

        if (!accepted)
        {
            return null;
        }

        Say(errors, "the daemon ended while it ran this command; run it again");
        return 1;
    }

    /// <summary>Writes what the daemon sent. A cancellation does not wait for good for a reader that has stopped.</summary>
    private static async Task ForwardAsync(Stream target, ReadOnlyMemory<byte> bytes, CancellationToken cancel)
    {
        // Standard streams block whatever token they get, so the write has a thread of its own.
        var write = Task.Run(
            () =>
            {
                target.Write(bytes.Span);
                target.Flush();
            },
            CancellationToken.None);
        try
        {
            await write.WaitAsync(cancel).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await write.WaitAsync(BlockedOutputLimit, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>Starts the daemon if none runs, and returns why there is none afterwards.</summary>
    private static async Task<string?> StartProblemAsync(DaemonConfig config, CancellationToken cancel)
    {
        try
        {
            var started = await DaemonClient.StartAsync(config, cancel).ConfigureAwait(false);
            return started.Ok ? null : started.Message;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SocketException or Win32Exception
            or ArgumentException or OperationCanceledException)
        {
            // A cancelled command says so itself: it runs here, with the same token.
            return error.Message;
        }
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

    internal static void RequestCancel(NetworkStream stream)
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

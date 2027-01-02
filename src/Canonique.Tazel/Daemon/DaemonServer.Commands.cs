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
using Canonique.Tazel.Driver;
using Canonique.Tazel.Runtime;

/// <summary>Runs one command line in this process and returns its exit status.</summary>
/// <exception cref="DaemonDeclinedException">The command has to run in the client, and nothing was done.</exception>
internal delegate Task<int> DaemonCommandRunner(
    string[] arguments, string directory, TextWriter output, DaemonTerminal terminal, CancellationToken cancel);

/// <summary>The daemon does not run a command; the client does.</summary>
internal sealed class DaemonDeclinedException : Exception
{
    /// <summary>Creates it without a reason.</summary>
    public DaemonDeclinedException()
    {
    }

    /// <summary>Creates it with the reason, for the log.</summary>
    public DaemonDeclinedException(string message)
        : base(message)
    {
    }

    /// <summary>Creates it with the reason and its cause.</summary>
    public DaemonDeclinedException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <content>Commands: one at a time, each with the environment and the directory of its client.</content>
internal sealed partial class DaemonServer
{
    private readonly SemaphoreSlim _turn = new(1, 1);
    private volatile string? _activeModule;

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2025:Do not pass 'IDisposable' instances into unawaited tasks",
        Justification = "The watch is awaited in finally, before what it uses is disposed.")]
    private async Task RunCommandAsync(NetworkStream client, DaemonRunRequest? request, byte[] rest, CancellationToken ending)
    {
        var gate = new System.Threading.Lock();
        if (command is null || request is null ||
            !string.Equals(request.Build, config.Build, StringComparison.Ordinal))
        {
            Send(client, gate, DaemonFrameKind.Declined, []);
            return;
        }

        // Not the token of the daemon: a graceful end waits for the command that runs, and only for that one.
        using var cancel = new CancellationTokenSource();
        if (Array.IndexOf(rest, DaemonRunner.CancelByte) >= 0)
        {
            await cancel.CancelAsync().ConfigureAwait(false);
        }

        using var ended = new CancellationTokenSource();
        var watch = WatchClientAsync(client, cancel, ended.Token);
        try
        {
            var module = Project.ModuleFiles.RootOf(request.Directory) ?? request.Directory;
            if (!await TakeTurnAsync().ConfigureAwait(false))
            {
                // Without a daemon only commands that write the same .tazel/ wait for each other. The others go on in their
                // own process, so that nobody waits for the tests of another project.
                if (module != _activeModule || IsQueryCommand(request.Arguments))
                {
                    Send(client, gate, DaemonFrameKind.Declined, []);
                    return;
                }

                Send(client, gate, DaemonFrameKind.Waiting, []);
                using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token, ending);
                try
                {
                    await _turn.WaitAsync(waiting.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
                {
                    Send(client, gate, DaemonFrameKind.Declined, []);
                    return;
                }
            }

            try
            {
                if (ending.IsCancellationRequested)
                {
                    Send(client, gate, DaemonFrameKind.Declined, []);
                    return;
                }

                _activeModule = module;
                ActiveCommand = "tazel " + string.Join(' ', request.Arguments);
                await ExecuteAsync(client, gate, request, cancel.Token).ConfigureAwait(false);
            }
            finally
            {
                ActiveCommand = null;
                _lastActivityUtc = DateTimeOffset.UtcNow;
                _turn.Release();
            }
        }
        catch (OperationCanceledException)
        {
            SendExit(client, gate, 130);
        }
        finally
        {
            await ended.CancelAsync().ConfigureAwait(false);
            await watch.ConfigureAwait(false);
        }
    }

    private static readonly AsyncLocal<Action?> AcceptedCallback = new();

    /// <summary>
    /// Marks the currently executing daemon command as accepted (safe to emit after <c>DeclineForDaemon</c> passes).
    /// Idempotent when called more than once or outside a daemon command.
    /// </summary>
    internal static void NotifyAccepted() => AcceptedCallback.Value?.Invoke();

    private static readonly HashSet<string> ValueFlagNames = new(StringComparer.Ordinal)
    {
        "--color", "--progress", "--message-format", "--message-language", "--dotnet-settings", "-o", "--output",
    };

    /// <summary>
    /// Returns true when the command verb (first non-option argument before <c>--</c>) is <c>query</c>,
    /// rather than a target label such as <c>tazel build //pkg:query</c>.
    /// </summary>
    internal static bool IsQueryCommand(IReadOnlyList<string> arguments)
    {
        var skipNext = false;
        foreach (var arg in arguments)
        {
            if (skipNext)
            {
                skipNext = false;
                continue;
            }

            if (arg == "--")
            {
                break;
            }

            if (arg.StartsWith('-'))
            {
                if (ValueFlagNames.Contains(arg))
                {
                    skipNext = true;
                }

                continue;
            }

            return string.Equals(arg, "query", StringComparison.Ordinal);
        }

        return false;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A fault in one command ends that command, as it would end its process, and not the daemon.")]
    private async Task ExecuteAsync(
        NetworkStream client, System.Threading.Lock gate, DaemonRunRequest request, CancellationToken cancel)
    {
        var accepted = false;
        void EmitAcceptedOnce()
        {
            if (!accepted)
            {
                accepted = true;
                Send(client, gate, DaemonFrameKind.Accepted, []);
            }
        }

        var prevCallback = AcceptedCallback.Value;
        AcceptedCallback.Value = EmitAcceptedOnce;
        var head = new HeadStart(_begun, CancellationToken.None);
        HeadStart.Current = head;
        try
        {
            // It is about the output of the client, and not about what the command starts.
            request.Environment.Remove(DaemonTerminal.Variable);
            Become(request.Directory, request.Environment);
            var frames = new DaemonFrameStream(client, DaemonFrameKind.Output, gate, EmitAcceptedOnce);
            var output = new StreamWriter(frames, new UTF8Encoding(false)) { AutoFlush = true, NewLine = Environment.NewLine };
            int status;
            await using (output.ConfigureAwait(false))
            {
                status = await command!(request.Arguments, request.Directory, output, request.Terminal, cancel).ConfigureAwait(false);
            }

            EmitAcceptedOnce();
            SendExit(client, gate, status);
        }
        catch (DaemonDeclinedException)
        {
            // The client does it in its own process, which cannot take over what was begun here.
            await _begun.ClearAsync().ConfigureAwait(false);
            if (!accepted)
            {
                Send(client, gate, DaemonFrameKind.Declined, []);
            }
            else
            {
                SendExit(client, gate, 1);
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            EmitAcceptedOnce();
            Send(client, gate, DaemonFrameKind.Error, Encoding.UTF8.GetBytes($"Unhandled exception. {error}\n"));
            SendExit(client, gate, 1);
        }
        finally
        {
            AcceptedCallback.Value = prevCallback;
            HeadStart.Current = null;
            LeaveCommand();
            await AfterCommandAsync(request, head.Watched).ConfigureAwait(false);
        }
    }

    private void LeaveCommand()
    {
        Dsl.Options.TazelOptionsFile.Skipped = Dsl.Options.SkippedOptions.None;
        // So that the daemon does not keep a directory from being removed.
        Directory.SetCurrentDirectory(config.DirectoryPath);
    }

    /// <summary>
    /// Takes the client's directory and environment as this process's own: project files, tools and Tazel itself then
    /// see what they would see in the client.
    /// </summary>
    private static void Become(string directory, Dictionary<string, string> environment)
    {
        try
        {
            Directory.SetCurrentDirectory(directory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new DaemonDeclinedException("the daemon cannot enter the directory", error);
        }

        var kept = new HashSet<string>(environment.Keys, EnvironmentNames.Comparer);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            var name = (string)entry.Key;
            if (!kept.Contains(name))
            {
                Environment.SetEnvironmentVariable(name, null);
            }
        }

        foreach (var (name, value) in environment)
        {
            Environment.SetEnvironmentVariable(name, value);
        }
    }

    /// <summary>Cancels the command when the client asks for it or goes away.</summary>
    private static async Task WatchClientAsync(NetworkStream client, CancellationTokenSource cancel, CancellationToken ended)
    {
        var buffer = new byte[1];
        try
        {
            while (await client.ReadAsync(buffer, ended).ConfigureAwait(false) > 0)
            {
                if (buffer[0] == DaemonRunner.CancelByte)
                {
                    await cancel.CancelAsync().ConfigureAwait(false);
                }
            }

            await cancel.CancelAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The command ended first.
        }
        catch (Exception error) when (error is IOException or SocketException)
        {
            await cancel.CancelAsync().ConfigureAwait(false);
        }
    }

    private static void SendExit(NetworkStream client, System.Threading.Lock gate, int status)
    {
        var bytes = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, status);
        Send(client, gate, DaemonFrameKind.Exit, bytes);
    }

    private static void Send(NetworkStream client, System.Threading.Lock gate, DaemonFrameKind kind, ReadOnlySpan<byte> payload)
    {
        try
        {
            lock (gate)
            {
                DaemonFrames.Write(client, kind, payload);
            }
        }
        catch (IOException)
        {
            // The client is gone.
        }
    }
}

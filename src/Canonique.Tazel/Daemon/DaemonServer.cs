// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Runtime;

namespace Canonique.Tazel.Daemon;

/// <summary>Persistent .NET background daemon listening on a user-private Unix domain socket.</summary>
internal sealed partial class DaemonServer(DaemonConfig config, Version tazelVersion, DaemonCommandRunner? command = null) : IDisposable
{
    private readonly DateTimeOffset _startedUtc = DateTimeOffset.UtcNow;
    private DateTimeOffset _lastActivityUtc = DateTimeOffset.UtcNow;

    internal string? ActiveCommand { get; set; }

    internal Func<Socket, bool> PeerCheck { get; set; } = DaemonPeerCredentials.IsSameUser;

    /// <summary>Waits for the next client; tests put errors of the system in its place.</summary>
    internal Func<Socket, CancellationToken, ValueTask<Socket>> Accept { get; set; } = (listener, cancel) => listener.AcceptAsync(cancel);

    /// <inheritdoc/>
    public void Dispose()
    {
        _watcher?.Dispose();
        _noneAhead.Dispose();
        _turn.Dispose();
    }

    /// <summary>Runs the daemon listener until shutdown, idle timeout, cancellation, or executable removal.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2025:Do not pass 'IDisposable' instances into unawaited tasks", Justification = "monitor is awaited in finally before stop is disposed.")]
    public async Task<int> RunAsync(CancellationToken cancel)
    {
        OwnPaths.RejectLinks(config.DirectoryPath);
        config.EnsureDirectory();
        OwnPaths.RejectLinks(config.SocketPath);

        DeleteIfExists(config.SocketPath);

        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(config.SocketPath));
        DaemonPeerCredentials.RestrictToCurrentUser(config.SocketPath);

        listener.Listen(16);
        WriteMetadata();

        var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        Task? monitor = null;
        var clients = new List<Task>();
        try
        {
            monitor = MonitorLifetimeAsync(stop);
            while (!stop.IsCancellationRequested)
            {
                Socket client;
                try
                {
                    client = await Accept(listener, stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (SocketException error) when (IsOfOneClient(error.SocketErrorCode))
                {
                    continue;
                }

                // Each client on its own: status and shutdown have to work while a command runs.
                clients.RemoveAll(task => task.IsCompleted);
                clients.Add(HandleClientAsync(client, stop));
            }
        }
        finally
        {
            // A graceful end lets the running command finish; the client's limit for that is a minute.
            await Task.WhenAll(clients).ConfigureAwait(false);
            await EndAheadAsync().ConfigureAwait(false);
            await stop.CancelAsync().ConfigureAwait(false);
            if (monitor is not null)
            {
                try
                {
                    await monitor.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Expected when the daemon shuts down.
                }
            }

            stop.Dispose();
            RemoveOwnFiles();
        }

        return 0;
    }

    /// <summary>
    /// Whether an error of waiting for a client says nothing about the next one: the client went away before it was taken, or
    /// Windows gave up the wait because the thread that began it ended. Any other error ends the daemon.
    /// </summary>
    internal static bool IsOfOneClient(SocketError error) =>
        error is SocketError.ConnectionAborted or SocketError.ConnectionReset or SocketError.OperationAborted or SocketError.Interrupted;

    /// <summary>
    /// Removes the socket and the record, unless a command has started or is starting the next daemon, whose files they are then.
    /// Who starts one holds the gate, and removes what is left by itself.
    /// </summary>
    private void RemoveOwnFiles()
    {
        try
        {
            using var gate = DaemonClient.TryGate(config);
            if (gate is not null && (DaemonClient.ReadMetadataPid(config) is not { } pid || pid == Environment.ProcessId))
            {
                DeleteIfExists(config.SocketPath);
                DeleteIfExists(config.MetadataPath);
            }
        }
        catch (UnauthorizedAccessException)
        {
            // The directory was taken away; the next start cleans up.
        }
    }

    internal static TimeSpan ClientTimeout { get; set; } = TimeSpan.FromSeconds(5);

    private async Task HandleClientAsync(Socket client, CancellationTokenSource stop)
    {
        using (client)
        {
            try
            {
                if (!PeerCheck(client))
                {
                    return;
                }

                using var clientTimeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                clientTimeout.CancelAfter(ClientTimeout);
                var cancel = clientTimeout.Token;
                var stream = new NetworkStream(client, ownsSocket: false);
                await using (stream.ConfigureAwait(false))
                {
                    var (line, rest) = await DaemonProtocol.ReadLineAsync(stream, cancel).ConfigureAwait(false);
                    _lastActivityUtc = DateTimeOffset.UtcNow;
                    if (DaemonRunRequest.IsBegunBy(line))
                    {
                        var (run, trailing) = await DaemonRunRequest.ReadAsync(stream, line, rest, cancel).ConfigureAwait(false);
                        await RunCommandAsync(stream, run, trailing, stop.Token).ConfigureAwait(false);
                        return;
                    }

                    var request = DaemonProtocol.Parse<DaemonRequest>(line);
                    if (request is null || request.Version != DaemonProtocol.ProtocolVersion)
                    {
                        await DaemonProtocol.WriteAsync(stream, BuildReply(ok: false, "unsupported daemon protocol version"), cancel)
                            .ConfigureAwait(false);
                        return;
                    }

                    if (string.Equals(request.Kind, "shutdown", StringComparison.Ordinal))
                    {
                        await DaemonProtocol.WriteAsync(stream, BuildReply(ok: true, "shutting down"), cancel).ConfigureAwait(false);
                        await stop.CancelAsync().ConfigureAwait(false);
                        return;
                    }

                    await DaemonProtocol.WriteAsync(stream, BuildReply(ok: true, null), cancel).ConfigureAwait(false);
                }
            }
            catch (Exception error) when (error is IOException or SocketException or InvalidDataException or JsonException or OperationCanceledException)
            {
                // Ignore malformed or disconnected clients without crashing the daemon.
            }
        }
    }

    private DaemonReply BuildReply(bool ok, string? message)
    {
        var uptime = Math.Max(0L, (long)(DateTimeOffset.UtcNow - _startedUtc).TotalSeconds);
        return new DaemonReply(
            DaemonProtocol.ProtocolVersion,
            ok,
            Environment.ProcessId,
            config.AssemblyMvid,
            tazelVersion.ToString(3),
            $".NET {Environment.Version}",
            GC.GetTotalMemory(forceFullCollection: false),
            config.MaxHeapBytes,
            uptime,
            ActiveCommand,
            message,
            config.Build,
            OnSave);
    }

    private async Task MonitorLifetimeAsync(CancellationTokenSource stop)
    {
        while (!stop.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(5), stop.Token).ConfigureAwait(false);
            if (!File.Exists(config.ExecutablePath))
            {
                await stop.CancelAsync().ConfigureAwait(false);
                return;
            }

            if (ActiveCommand is null && config.IdleMinutes > 0 && DateTimeOffset.UtcNow - _lastActivityUtc >= TimeSpan.FromMinutes(config.IdleMinutes))
            {
                await stop.CancelAsync().ConfigureAwait(false);
                return;
            }
        }
    }

    private static readonly JsonSerializerOptions MetadataJsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private void WriteMetadata()
    {
        var meta = new DaemonMetadata(
            Environment.ProcessId,
            config.AssemblyMvid,
            tazelVersion.ToString(3),
            config.SocketPath,
            _startedUtc,
            config.MaxHeapBytes);
        var json = JsonSerializer.Serialize(meta, MetadataJsonOptions);
        File.WriteAllText(config.MetadataPath, json);
        DaemonPeerCredentials.RestrictToCurrentUser(config.MetadataPath);
    }

    private static void DeleteIfExists(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup of stale socket or metadata file.
        }
    }
}

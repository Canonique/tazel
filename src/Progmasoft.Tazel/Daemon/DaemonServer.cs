// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Progmasoft.Tazel.Daemon;

/// <summary>Persistent .NET background daemon listening on a user-private Unix domain socket.</summary>
internal sealed class DaemonServer(DaemonConfig config, Version tazelVersion)
{
    private readonly DateTimeOffset _startedUtc = DateTimeOffset.UtcNow;
    private DateTimeOffset _lastActivityUtc = DateTimeOffset.UtcNow;

    internal string? ActiveCommand { get; set; }

    /// <summary>Runs the daemon listener until shutdown, idle timeout, cancellation, or executable removal.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2025:Do not pass 'IDisposable' instances into unawaited tasks", Justification = "monitor is awaited in finally before stop is disposed.")]
    public async Task<int> RunAsync(CancellationToken cancel)
    {
        config.EnsureDirectory();
        DeleteIfExists(config.SocketPath);

        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(config.SocketPath));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(config.SocketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        listener.Listen(16);
        WriteMetadata();

        var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        Task? monitor = null;
        try
        {
            monitor = MonitorLifetimeAsync(stop);
            while (!stop.IsCancellationRequested)
            {
                Socket client;
                try
                {
                    client = await listener.AcceptAsync(stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                await HandleClientAsync(client, stop).ConfigureAwait(false);
            }
        }
        finally
        {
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
            DeleteIfExists(config.SocketPath);
            DeleteIfExists(config.MetadataPath);
        }

        return 0;
    }

    internal static TimeSpan ClientTimeout { get; set; } = TimeSpan.FromSeconds(5);

    private async Task HandleClientAsync(Socket client, CancellationTokenSource stop)
    {
        using (client)
        {
            try
            {
                using var clientTimeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                clientTimeout.CancelAfter(ClientTimeout);
                var cancel = clientTimeout.Token;
                var stream = new NetworkStream(client, ownsSocket: false);
                await using (stream.ConfigureAwait(false))
                {
                    var request = await DaemonProtocol.ReadAsync<DaemonRequest>(stream, cancel).ConfigureAwait(false);
                    _lastActivityUtc = DateTimeOffset.UtcNow;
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
            message);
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

            if (config.IdleMinutes > 0 && DateTimeOffset.UtcNow - _lastActivityUtc >= TimeSpan.FromMinutes(config.IdleMinutes))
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
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(config.MetadataPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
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

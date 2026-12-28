// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Canonique.Tazel.Daemon;

/// <summary>Result of a daemon lifecycle action (<c>start</c>, <c>restart</c>, <c>terminate</c>, or <c>kill</c>).</summary>
internal sealed record DaemonActionResult(bool Ok, string Message, int? Pid = null);

/// <summary>Client for managing and inspecting the persistent .NET daemon over its Unix domain socket.</summary>
internal static class DaemonClient
{
    private static readonly TimeSpan PingTimeout = TimeSpan.FromSeconds(2);

    /// <summary>How long starting a daemon may wait for the gate or for the socket to answer.</summary>
    internal static TimeSpan StartTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How long a daemon that was asked to end may take for the command it runs.</summary>
    internal static TimeSpan TerminateTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Returns the live daemon's status if reachable, or <c>null</c> without starting one.</summary>
    public static async Task<DaemonReply?> TryStatusAsync(DaemonConfig config, CancellationToken cancel)
    {
        if (!File.Exists(config.SocketPath))
        {
            return null;
        }

        try
        {
            var reply = await DaemonProtocol.SendAsync(
                config.SocketPath,
                new DaemonRequest(DaemonProtocol.ProtocolVersion, "status"),
                PingTimeout,
                cancel).ConfigureAwait(false);
            return reply is { Ok: true } ? reply : null;
        }
        catch (Exception error) when (error is SocketException or IOException or OperationCanceledException or InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether a daemon was started from the files that are installed now. The same version installed again is another build
    /// to it, and it declines every command. Daemons before 0.9.0 do not say their build, and are of another one.
    /// </summary>
    public static bool IsOfThisBuild(DaemonReply reply, DaemonConfig config) =>
        string.Equals(reply.AssemblyMvid, config.AssemblyMvid, StringComparison.Ordinal) &&
        string.Equals(reply.Build, config.Build, StringComparison.Ordinal);

    /// <summary>Starts the daemon if not already running; replaces a daemon from a different Tazel build.</summary>
    public static async Task<DaemonActionResult> StartAsync(DaemonConfig config, CancellationToken cancel) =>
        await StartAsync(config, waits: true, cancel).ConfigureAwait(false) ??
        new DaemonActionResult(false, "another command has been starting the daemon for ten seconds");

    /// <summary>
    /// <see cref="StartAsync(DaemonConfig, CancellationToken)"/>. Only one process starts a daemon at a time, since each would
    /// remove the socket of the other's. When another one does, this waits for it, or returns nothing at once.
    /// </summary>
    public static async Task<DaemonActionResult?> StartAsync(DaemonConfig config, bool waits, CancellationToken cancel)
    {
        config.EnsureDirectory();
        var deadline = DateTimeOffset.UtcNow + StartTimeout;
        while (true)
        {
            using (var gate = TryGate(config))
            {
                if (gate is not null)
                {
                    return await StartAloneAsync(config, cancel).ConfigureAwait(false);
                }
            }

            if (!waits || DateTimeOffset.UtcNow >= deadline)
            {
                return null;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), cancel).ConfigureAwait(false);
        }
    }

    // An open file that nobody else may open; the system lets go of it when this process ends, however it ends.
    internal static FileStream? TryGate(DaemonConfig config)
    {
        try
        {
            return new FileStream(Path.ChangeExtension(config.SocketPath, ".start"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static async Task<DaemonActionResult> StartAloneAsync(DaemonConfig config, CancellationToken cancel)
    {
        var existing = await TryStatusAsync(config, cancel).ConfigureAwait(false);
        if (existing is not null)
        {
            if (IsOfThisBuild(existing, config))
            {
                return new DaemonActionResult(true, $"daemon already running (pid {existing.Pid})", existing.Pid);
            }

            var stopped = await TerminateAsync(config, cancel).ConfigureAwait(false);
            if (!stopped.Ok)
            {
                return stopped;
            }
        }

        CleanupStale(config);

        using var process = SpawnDaemon(config);
        var isUp = false;
        try
        {
            var result = await UntilUpAsync(config, process, cancel).ConfigureAwait(false);
            isUp = result.Ok;
            return result;
        }
        finally
        {
            // One that comes up after all would take the socket from the next that is started.
            if (!isUp)
            {
                KillQuietly(process);
            }
        }
    }

    private static void KillQuietly(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception)
        {
            // It has ended by itself.
        }
    }

    private static async Task<DaemonActionResult> UntilUpAsync(DaemonConfig config, Process process, CancellationToken cancel)
    {
        var deadline = DateTimeOffset.UtcNow + StartTimeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancel.ThrowIfCancellationRequested();
            if (process.HasExited)
            {
                return new DaemonActionResult(false, $"daemon exited immediately with status {process.ExitCode}");
            }

            var status = await TryStatusAsync(config, cancel).ConfigureAwait(false);
            if (status is not null)
            {
                DaemonStart.ForgetFailure(config);
                return new DaemonActionResult(true, $"daemon started (pid {status.Pid})", status.Pid);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), cancel).ConfigureAwait(false);
        }

        return new DaemonActionResult(false, "timed out waiting for the daemon to accept connections");
    }

    /// <summary>Stops any running daemon gracefully and starts a fresh one.</summary>
    public static async Task<DaemonActionResult> RestartAsync(DaemonConfig config, CancellationToken cancel)
    {
        var existing = await TryStatusAsync(config, cancel).ConfigureAwait(false);
        if (existing is not null)
        {
            var stopped = await TerminateAsync(config, cancel).ConfigureAwait(false);
            if (!stopped.Ok)
            {
                return stopped;
            }
        }

        return await StartAsync(config, cancel).ConfigureAwait(false);
    }

    /// <summary>Asks the daemon to finish running commands and exit gracefully (waiting up to 1 minute).</summary>
    public static async Task<DaemonActionResult> TerminateAsync(DaemonConfig config, CancellationToken cancel)
    {
        var existing = await TryStatusAsync(config, cancel).ConfigureAwait(false);
        if (existing is null)
        {
            CleanupStale(config);
            return new DaemonActionResult(true, "daemon is not running");
        }

        try
        {
            await DaemonProtocol.SendAsync(
                config.SocketPath,
                new DaemonRequest(DaemonProtocol.ProtocolVersion, "shutdown", Graceful: true),
                PingTimeout,
                cancel).ConfigureAwait(false);
        }
        catch (Exception error) when (error is SocketException or IOException)
        {
            // Socket may close immediately as the daemon shuts down.
        }

        if (await WaitForExitAsync(existing.Pid, TerminateTimeout, cancel).ConfigureAwait(false))
        {
            CleanupStale(config);
            return new DaemonActionResult(true, $"daemon terminated (pid {existing.Pid})", existing.Pid);
        }

        // Its record stays: that is how kill finds it.
        return new DaemonActionResult(false, $"daemon (pid {existing.Pid}) did not exit within 60 seconds; use 'tazel dotnet daemon kill'");
    }

    /// <summary>Stops the daemon process immediately.</summary>
    public static async Task<DaemonActionResult> KillAsync(DaemonConfig config, CancellationToken cancel)
    {
        var pid = (await TryStatusAsync(config, cancel).ConfigureAwait(false))?.Pid ?? ReadMetadataPid(config);
        if (pid is null)
        {
            CleanupStale(config);
            return new DaemonActionResult(true, "daemon is not running");
        }

        try
        {
            using var process = Process.GetProcessById(pid.Value);
            process.Kill(entireProcessTree: true);
            await WaitForExitAsync(pid.Value, TimeSpan.FromSeconds(5), cancel).ConfigureAwait(false);
        }
        catch (ArgumentException)
        {
            // Already exited.
        }

        CleanupStale(config);
        return new DaemonActionResult(true, $"daemon killed (pid {pid.Value})", pid.Value);
    }

    private static Process SpawnDaemon(DaemonConfig config)
    {
        var start = BuildStartInfo(config);
        start.UseShellExecute = false;
        // Not the directory of this command, which the daemon would keep from being removed on Windows.
        start.WorkingDirectory = config.DirectoryPath;
        start.CreateNoWindow = true;
        // Pipes that end with this process, not its own streams: the .NET runtime keeps copies of what it was started
        // with before any code of the daemon runs, and a reader of this command's output would wait for the daemon.
        start.RedirectStandardInput = true;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.Environment["DOTNET_GCHeapHardLimit"] = config.MaxHeapBytes.ToString("X", CultureInfo.InvariantCulture);
        DaemonDetach.KeepOwnStreams();
        return Process.Start(start) ?? throw new InvalidOperationException("failed to start Tazel daemon process");
    }

    private static ProcessStartInfo BuildStartInfo(DaemonConfig config)
    {
        var exeName = Path.GetFileNameWithoutExtension(config.ExecutablePath);
        if (string.Equals(exeName, "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var dll = typeof(DaemonClient).Assembly.Location;
            var info = new ProcessStartInfo(config.ExecutablePath);
            info.ArgumentList.Add(dll);
            info.ArgumentList.Add("--internal-daemon-serve");
            info.ArgumentList.Add(config.SocketPath);
            return info;
        }

        var direct = new ProcessStartInfo(config.ExecutablePath);
        direct.ArgumentList.Add("--internal-daemon-serve");
        direct.ArgumentList.Add(config.SocketPath);
        return direct;
    }

    private static readonly JsonSerializerOptions MetadataJsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>The process that the daemon's record names, if there is a record.</summary>
    internal static int? ReadMetadataPid(DaemonConfig config)
    {
        if (!File.Exists(config.MetadataPath))
        {
            return null;
        }

        try
        {
            var meta = JsonSerializer.Deserialize<DaemonMetadata>(File.ReadAllText(config.MetadataPath), MetadataJsonOptions);
            return meta?.Pid;
        }
        catch (Exception error) when (error is IOException or JsonException)
        {
            return null;
        }
    }

    private static async Task<bool> WaitForExitAsync(int pid, TimeSpan timeout, CancellationToken cancel)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (!IsProcessAlive(pid))
            {
                return true;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), cancel).ConfigureAwait(false);
        }

        return !IsProcessAlive(pid);
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static void CleanupStale(DaemonConfig config)
    {
        DeleteIfExists(config.SocketPath);
        DeleteIfExists(config.MetadataPath);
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

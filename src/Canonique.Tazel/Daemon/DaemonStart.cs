// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Canonique.Tazel.Daemon;

/// <summary>Whether a command wants a daemon to be started for it.</summary>
internal enum DaemonWish
{
    /// <summary>It does not.</summary>
    No,

    /// <summary>It does, and its output has no place for a message about that.</summary>
    Quietly,

    /// <summary>It does.</summary>
    Aloud,
}

/// <summary>Starts the daemon for a command that found none. Whatever happens here, the command runs.</summary>
internal static partial class DaemonStart
{
    /// <summary>How long no other command tries after a daemon did not start: each try may take ten seconds.</summary>
    internal static readonly TimeSpan PauseAfterFailure = TimeSpan.FromDays(1);

    private const int OfProcess = 0;

    /// <summary>
    /// Whether this process may not leave its command to a daemon. The daemon runs as the user who started it and with the
    /// priority it was started with, so a command under <c>sudo</c> or <c>nice</c> would get neither.
    /// <c>Tazel_Platform_IsOnItsOwn</c> of the client in C says the same.
    /// </summary>
    public static bool IsOnItsOwn() => !OperatingSystem.IsWindows() &&
        ((Environment.IsPrivilegedProcess && Environment.GetEnvironmentVariable("SUDO_UID") is { Length: > 0 }) ||
            GetPriority(OfProcess, 0) != 0);

    /// <summary>Whether this runs in a CI job: it has few commands, and nobody is there for the next one.</summary>
    public static bool IsInCI() =>
        Environment.GetEnvironmentVariable("CI") is { Length: > 0 } set && set is not "0" &&
        !set.Equals("false", StringComparison.OrdinalIgnoreCase);

    /// <summary>Starts a daemon when there is none of this build, and returns whether one was started.</summary>
    public static async Task<bool> TryAsync(DaemonConfig config, DaemonWish wish, Action<string> say, CancellationToken cancel)
    {
        if (wish == DaemonWish.No || FailedAt(config) is not null)
        {
            return false;
        }

        try
        {
            var there = await DaemonClient.TryStatusAsync(config, cancel).ConfigureAwait(false);
            if (there is not null && (DaemonClient.IsOfThisBuild(there, config) || there.ActiveCommand is not null))
            {
                // It has declined, or it is an older one that is still at work.
                return false;
            }

            config.EnsureDirectory();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A home that cannot be written, as in some containers, has no place for a daemon, nor for a note of it.
            return false;
        }

        if (await ProblemAsync(config, cancel).ConfigureAwait(false) is { } problem)
        {
            if (problem.Length > 0)
            {
                Note(FailurePath(config), $"{config.Build} {DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture)}");
                if (wish == DaemonWish.Aloud)
                {
                    say($"the daemon did not start, so commands run without it until tomorrow: {problem}");
                }
            }

            return false;
        }

        var told = Path.Combine(config.DirectoryPath, "told");
        if (wish == DaemonWish.Aloud && !File.Exists(told))
        {
            Note(told, "");
            var end = config.IdleMinutes > 0 ? $"ends after {config.IdleMinutes} idle minutes" : "goes on until it is ended";
            say($"a daemon now runs in the background, makes the next commands faster and {end}; " +
                "'tazel settings edit Daemon --properties=AutoStart=False --user' keeps it from starting");
        }

        return true;
    }

    /// <summary>When a daemon of this build did not start, if that is not long ago.</summary>
    public static DateTimeOffset? FailedAt(DaemonConfig config)
    {
        try
        {
            var path = FailurePath(config);
            return File.Exists(path) && File.ReadAllText(path).Split(' ') is [var build, var time] && build == config.Build &&
                DateTimeOffset.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) &&
                DateTimeOffset.UtcNow - at < PauseAfterFailure
                ? at
                : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Forgets that a daemon did not start.</summary>
    public static void ForgetFailure(DaemonConfig config)
    {
        try
        {
            File.Delete(FailurePath(config));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // It is only a note, and too old in a day.
        }
    }

    // Why there is no daemon now; empty when that says nothing about the next try, and null when there is one.
    private static async Task<string?> ProblemAsync(DaemonConfig config, CancellationToken cancel)
    {
        try
        {
            var started = await DaemonClient.StartAsync(config, waits: false, cancel).ConfigureAwait(false);
            return started is null ? "" : started.Ok ? null : started.Message;
        }
        catch (OperationCanceledException)
        {
            return "";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SocketException or Win32Exception
            or ArgumentException or InvalidOperationException)
        {
            return error.Message;
        }
    }

    private static string FailurePath(DaemonConfig config) => Path.ChangeExtension(config.SocketPath, ".failed");

    private static void Note(string path, string text)
    {
        try
        {
            File.WriteAllText(path, text);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Without the note the next command only tries, or tells, once more.
        }
    }

    [LibraryImport("libc", EntryPoint = "getpriority")]
    private static partial int GetPriority(int which, uint who);
}

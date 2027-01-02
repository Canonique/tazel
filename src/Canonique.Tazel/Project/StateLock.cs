// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Canonique.Tazel.Dsl.Configuration;

namespace Canonique.Tazel.Project;

/// <summary>
/// The OS lock a command holds while it writes a module's <c>.tazel/</c>: builds, tests, runs (until the program
/// starts), <c>clean</c>, <c>fetch</c>, <c>vendor</c>, <c>package</c> and <c>cache repair</c>. A second such command on
/// the same module waits for the first, as Bazel's "Another command is running" does, instead of writing beside it.
/// </summary>
/// <remarks>
/// The lock is <c>$TAZEL_HOME/Locks/state-&lt;key&gt;.lock</c>, opened with no sharing: an OS lock (<c>flock</c> on
/// Unix, a share mode on Windows) that the system releases when the process ends, however it ends, so a crashed Tazel
/// never leaves a stale lock. It lives outside <c>.tazel/</c> so that <c>clean --expunge</c> can move <c>.tazel/</c>
/// while holding it. Beside it, <c>.info</c> says which process holds it, for the one that waits.
/// </remarks>
public sealed class StateLock : IDisposable
{
    private readonly FileStream _held;
    private readonly string _info;
    private readonly string _wanted;

    private StateLock(FileStream held, string info, string wanted)
    {
        _held = held;
        _info = info;
        _wanted = wanted;
    }

    /// <summary>What the daemon calls the builds that it runs ahead of a command; they make way for whoever wants the lock.</summary>
    internal const string Ahead = "compile-on-save";

    /// <summary>Whether another process waits for the lock.</summary>
    internal bool IsWanted => File.Exists(_wanted);

    /// <summary>How long a waiting command sleeps between tries.</summary>
    public static TimeSpan Poll { get; } = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Takes the lock of the module rooted at <paramref name="moduleRoot"/> for <paramref name="command"/>; while another
    /// process holds it, says once through <paramref name="status"/> who holds it, and waits until it is free or
    /// <paramref name="cancel"/> asks to stop.
    /// </summary>
    public static StateLock Acquire(string moduleRoot, string command, Action<string> status, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(moduleRoot);
        ArgumentNullException.ThrowIfNull(status);
        var locks = Path.Combine(TazelHome.Directory(), "Locks");
        Directory.CreateDirectory(locks);
        var canonical = ConfigurationResolver.Canonical(moduleRoot);
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))[..16];
        var path = Path.Combine(locks, $"state-{key}.lock");
        var info = Path.Combine(locks, $"state-{key}.info");
        var wanted = Path.Combine(locks, $"state-{key}.wanted");
        var told = false;
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            try
            {
                var held = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                File.WriteAllText(info, string.Create(CultureInfo.InvariantCulture,
                    $"pid {Environment.ProcessId}, tazel {command}, since {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss} UTC\n"));
                // One that still waits says so again.
                File.Delete(wanted);
                return new StateLock(held, info, wanted);
            }
            // Held elsewhere. A cancellation that came meanwhile is thrown at the top of the next turn, never as this
            // IOException.
            catch (IOException)
            {
                File.WriteAllText(wanted, "");
                if (!told && !Holder(info).Contains($"tazel {Ahead},", StringComparison.Ordinal))
                {
                    told = true;
                    status($"another tazel ({Holder(info)}) is writing {Path.Combine(canonical, ModuleFiles.StateDirectory)}; " +
                        "waiting for it to finish");
                }

                cancel.WaitHandle.WaitOne(Poll);
            }
        }
    }

    /// <summary>Releases the lock.</summary>
    public void Dispose()
    {
        try
        {
            File.Delete(_info);
        }
        catch (IOException)
        {
            // Only the note of who held it; the lock itself is released below.
        }

        _held.Dispose();
    }

    private static string Holder(string info)
    {
        try
        {
            return File.Exists(info) ? File.ReadAllText(info).Trim() : "it did not say which";
        }
        catch (IOException)
        {
            return "it did not say which";
        }
    }
}

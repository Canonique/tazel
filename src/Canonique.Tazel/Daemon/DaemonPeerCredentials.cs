// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Canonique.Tazel.Daemon;

/// <summary>
/// Verifies that a Unix domain socket peer belongs to the same effective user ID as this daemon process
/// (<c>SO_PEERCRED</c> on Linux, <c>getpeereid</c> on macOS/BSD).
/// </summary>
internal static partial class DaemonPeerCredentials
{
    private const int LinuxSolSocket = 1;
    private const int LinuxSoPeerCred = 17;

    /// <summary>Returns true when <paramref name="socket"/> is connected from a process with the same effective UID.</summary>
    public static bool IsSameUser(Socket socket)
    {
        ArgumentNullException.ThrowIfNull(socket);
        if (OperatingSystem.IsWindows())
        {
            return true;
        }

        var fd = socket.Handle.ToInt32();
        var myUid = GetEuid();
        if (OperatingSystem.IsLinux())
        {
            var cred = default(LinuxUCred);
            var len = (uint)Marshal.SizeOf<LinuxUCred>();
            if (GetSockOptLinux(fd, LinuxSolSocket, LinuxSoPeerCred, ref cred, ref len) != 0)
            {
                return false;
            }

            return cred.Uid == myUid;
        }

        if (OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD())
        {
            if (GetPeerEid(fd, out var peerUid, out _) != 0)
            {
                return false;
            }

            return peerUid == myUid;
        }

        return true;
    }

    /// <summary>Returns a per-user tag (effective UID on Unix, sanitized username on Windows) for temp fallback paths.</summary>
    public static string CurrentUserTag()
    {
        if (!OperatingSystem.IsWindows())
        {
            return GetEuid().ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        var raw = Environment.UserName;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "user";
        }

        return string.Concat(System.Linq.Enumerable.Select(raw, c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LinuxUCred
    {
        public int Pid;
        public uint Uid;
        public uint Gid;
    }

    [LibraryImport("libc", EntryPoint = "geteuid")]
    private static partial uint GetEuid();

    [LibraryImport("libc", EntryPoint = "getsockopt", SetLastError = true)]
    private static partial int GetSockOptLinux(int sockfd, int level, int optname, ref LinuxUCred optval, ref uint optlen);

    [LibraryImport("libc", EntryPoint = "getpeereid", SetLastError = true)]
    private static partial int GetPeerEid(int fd, out uint euid, out uint egid);
}

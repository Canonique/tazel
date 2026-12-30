// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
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
        return OperatingSystem.IsLinux()
            ? CheckLinuxPeerUid(fd, myUid)
            : CheckOtherUnixPeerUid(fd, myUid);
    }

    /// <summary>Returns a per-user tag (effective UID on Unix, sanitized username on Windows) for temp fallback paths.</summary>
    public static string CurrentUserTag() =>
        OperatingSystem.IsWindows()
            ? SanitizeUserTag(Environment.UserName)
            : GetEuid().ToString(CultureInfo.InvariantCulture);

    /// <summary>Sanitizes a username into an ASCII filesystem-safe tag for temporary daemon directories.</summary>
    internal static string SanitizeUserTag(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "user";
        }

        return string.Concat(System.Linq.Enumerable.Select(raw, c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
    }

    private static bool CheckLinuxPeerUid(int fd, uint myUid)
    {
        var cred = default(LinuxUCred);
        var len = (uint)Marshal.SizeOf<LinuxUCred>();
        return IsUidMatch(GetSockOptLinux(fd, LinuxSolSocket, LinuxSoPeerCred, ref cred, ref len), cred.Uid, myUid);
    }

    internal static bool IsUidMatch(int rc, uint peerUid, uint myUid) => rc == 0 && peerUid == myUid;

    [ExcludeFromCodeCoverage(Justification = "macOS/FreeBSD getpeereid P/Invoke; verified by nightly macOS CI.")]
    private static bool CheckOtherUnixPeerUid(int fd, uint myUid) =>
        !(OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD()) ||
        (GetPeerEid(fd, out var peerUid, out _) == 0 && peerUid == myUid);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct LinuxUCred(int Pid, uint Uid, uint Gid);

    [LibraryImport("libc", EntryPoint = "geteuid")]
    private static partial uint GetEuid();

    [LibraryImport("libc", EntryPoint = "getsockopt", SetLastError = true)]
    private static partial int GetSockOptLinux(int sockfd, int level, int optname, ref LinuxUCred optval, ref uint optlen);

    [LibraryImport("libc", EntryPoint = "getpeereid", SetLastError = true)]
    private static partial int GetPeerEid(int fd, out uint euid, out uint egid);
}

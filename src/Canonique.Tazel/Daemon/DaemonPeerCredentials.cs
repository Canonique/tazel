// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Canonique.Tazel.Daemon;

/// <summary>
/// Verifies that a Unix domain socket peer belongs to the same user as this daemon process
/// (<c>SO_PEERCRED</c> on Linux, <c>getpeereid</c> on macOS/FreeBSD, <c>SIO_AF_UNIX_GETPEERPID</c> + token SID
/// and protected user-only DACL on Windows).
/// </summary>
internal static partial class DaemonPeerCredentials
{
    private const int LinuxSolSocket = 1;
    private const int LinuxSoPeerCred = 17;
    private const int SioAfUnixGetPeerPid = unchecked((int)(0x40000000u | 0x18000000u | 256u));
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;
    private const uint TokenUserClass = 1;
    private const uint SddlRevision1 = 1;
    private const uint SeFileObject = 1;
    private const uint DaclSecurityInformation = 0x00000004;
    private const uint ProtectedDaclSecurityInformation = 0x80000000;

    /// <summary>Returns true when <paramref name="socket"/> is connected from a process owned by the same user.</summary>
    public static bool IsSameUser(Socket socket)
    {
        ArgumentNullException.ThrowIfNull(socket);
        return OperatingSystem.IsWindows()
            ? CheckWindowsPeerUser(socket)
            : CheckUnixPeerUid(socket.Handle.ToInt32(), GetEuid());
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

    internal static bool IsUidMatch(int rc, uint peerUid, uint myUid) => rc == 0 && peerUid == myUid;

    internal static bool TryParseWindowsPeerPid(int bytesReturned, ReadOnlySpan<byte> buffer, out uint pid)
    {
        if (bytesReturned == sizeof(uint) && buffer.Length >= sizeof(uint))
        {
            pid = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
            return pid != 0;
        }

        if (bytesReturned == sizeof(ulong) && buffer.Length >= sizeof(ulong))
        {
            pid = (uint)BinaryPrimitives.ReadUInt64LittleEndian(buffer);
            return pid != 0;
        }

        pid = 0;
        return false;
    }

    /// <summary>
    /// Applies a protected DACL granting full control only to the current user SID and SYSTEM on Windows,
    /// stripping inherited ACEs even when the daemon directory lives under a shared parent directory.
    /// </summary>
    [ExcludeFromCodeCoverage(Justification = "Windows DACL P/Invoke; verified by Windows CI.")]
    internal static void RestrictToCurrentUserWindows(string path, bool isDirectory = false)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var sidString = TryGetCurrentUserSidString();
        if (string.IsNullOrEmpty(sidString))
        {
            return;
        }

        var aceFlags = isDirectory ? "OICI" : "";
        // FA and not GA: this names the rights of a file themselves, and does not count on GENERIC_ALL being mapped to them
        // when the list is set on a file that is there already.
        var sddl = $"D:P(A;{aceFlags};FA;;;{sidString})(A;{aceFlags};FA;;;SY)";
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, SddlRevision1, out var sd, out _))
        {
            return;
        }

        try
        {
            if (GetSecurityDescriptorDacl(sd, out var daclPresent, out var dacl, out _) && daclPresent && dacl != 0)
            {
                _ = SetNamedSecurityInfoW(
                    path,
                    SeFileObject,
                    DaclSecurityInformation | ProtectedDaclSecurityInformation,
                    0,
                    0,
                    dacl,
                    0);
            }
        }
        finally
        {
            _ = LocalFree(sd);
        }
    }

    private static bool CheckUnixPeerUid(int fd, uint myUid) =>
        OperatingSystem.IsLinux()
            ? CheckLinuxPeerUid(fd, myUid)
            : CheckOtherUnixPeerUid(fd, myUid);

    private static bool CheckLinuxPeerUid(int fd, uint myUid)
    {
        var cred = default(LinuxUCred);
        var len = (uint)Marshal.SizeOf<LinuxUCred>();
        return IsUidMatch(GetSockOptLinux(fd, LinuxSolSocket, LinuxSoPeerCred, ref cred, ref len), cred.Uid, myUid);
    }

    [ExcludeFromCodeCoverage(Justification = "macOS/FreeBSD getpeereid P/Invoke; fails closed on unsupported Unix platforms.")]
    private static bool CheckOtherUnixPeerUid(int fd, uint myUid) =>
        (OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD()) &&
        GetPeerEid(fd, out var peerUid, out _) == 0 &&
        peerUid == myUid;

    [ExcludeFromCodeCoverage(Justification = "Windows AF_UNIX peer PID and token SID P/Invoke; verified by Windows CI.")]
    private static bool CheckWindowsPeerUser(Socket socket)
    {
        if (!socket.Connected)
        {
            return false;
        }

        // afunix.sys expects sizeof(ULONG) (4 bytes); passing 8 bytes fails with WSAEINVAL.
        var buffer = new byte[sizeof(uint)];
        int bytes;
        try
        {
            bytes = socket.IOControl(SioAfUnixGetPeerPid, null, buffer);
        }
        catch (SocketException error) when (error.SocketErrorCode is SocketError.Fault)
        {
            buffer = new byte[sizeof(ulong)];
            try
            {
                bytes = socket.IOControl(SioAfUnixGetPeerPid, null, buffer);
            }
            catch (Exception retryError) when (retryError is SocketException or ObjectDisposedException)
            {
                return false;
            }
        }
        catch (SocketException error) when (error.SocketErrorCode is SocketError.InvalidArgument or SocketError.OperationNotSupported)
        {
            // Older/container afunix.sys builds without SIO_AF_UNIX_GETPEERPID still rely on the protected user-only DACL
            // applied to DirectoryPath and SocketPath before Listen().
            return true;
        }
        catch (Exception error) when (error is SocketException or ObjectDisposedException)
        {
            return false;
        }

        if (!TryParseWindowsPeerPid(bytes, buffer, out var peerPid))
        {
            // Known afunix.sys quirk where SIO_AF_UNIX_GETPEERPID returns 0; socket access is still protected by user-only DACL.
            return bytes is sizeof(uint) or sizeof(ulong);
        }

        var peerProcess = OpenProcess(ProcessQueryLimitedInformation, bInheritHandle: false, peerPid);
        if (peerProcess == 0)
        {
            return false;
        }

        try
        {
            return HasSameTokenUser(peerProcess, GetCurrentProcess());
        }
        finally
        {
            _ = CloseHandle(peerProcess);
        }
    }

    [ExcludeFromCodeCoverage(Justification = "Windows current-user SID lookup P/Invoke; verified by Windows CI.")]
    private static string? TryGetCurrentUserSidString()
    {
        if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out var token))
        {
            return null;
        }

        try
        {
            var buf = AllocTokenUserBuffer(token);
            if (buf == 0)
            {
                return null;
            }

            try
            {
                if (!ConvertSidToStringSidW(Marshal.ReadIntPtr(buf), out var sidStrPtr) || sidStrPtr == 0)
                {
                    return null;
                }

                try
                {
                    return Marshal.PtrToStringUni(sidStrPtr);
                }
                finally
                {
                    _ = LocalFree(sidStrPtr);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        finally
        {
            _ = CloseHandle(token);
        }
    }

    [ExcludeFromCodeCoverage(Justification = "Windows token SID comparison P/Invoke; verified by Windows CI.")]
    private static bool HasSameTokenUser(nint peerProcess, nint selfProcess)
    {
        if (!OpenProcessToken(peerProcess, TokenQuery, out var peerToken))
        {
            return false;
        }

        try
        {
            if (!OpenProcessToken(selfProcess, TokenQuery, out var selfToken))
            {
                return false;
            }

            try
            {
                var peerBuf = AllocTokenUserBuffer(peerToken);
                if (peerBuf == 0)
                {
                    return false;
                }

                try
                {
                    var selfBuf = AllocTokenUserBuffer(selfToken);
                    if (selfBuf == 0)
                    {
                        return false;
                    }

                    try
                    {
                        return EqualSid(Marshal.ReadIntPtr(peerBuf), Marshal.ReadIntPtr(selfBuf));
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(selfBuf);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(peerBuf);
                }
            }
            finally
            {
                _ = CloseHandle(selfToken);
            }
        }
        finally
        {
            _ = CloseHandle(peerToken);
        }
    }

    [ExcludeFromCodeCoverage(Justification = "Windows GetTokenInformation buffer allocation P/Invoke; verified by Windows CI.")]
    private static nint AllocTokenUserBuffer(nint token)
    {
        _ = GetTokenInformation(token, TokenUserClass, 0, 0, out var length);
        if (length == 0)
        {
            return 0;
        }

        var buffer = Marshal.AllocHGlobal((int)length);
        if (!GetTokenInformation(token, TokenUserClass, buffer, length, out _))
        {
            Marshal.FreeHGlobal(buffer);
            return 0;
        }

        return buffer;
    }

    [ExcludeFromCodeCoverage(Justification = "Native libc ucred layout struct for SO_PEERCRED.")]
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct LinuxUCred(int Pid, uint Uid, uint Gid);

    [LibraryImport("libc", EntryPoint = "geteuid")]
    private static partial uint GetEuid();

    [LibraryImport("libc", EntryPoint = "getsockopt", SetLastError = true)]
    private static partial int GetSockOptLinux(int sockfd, int level, int optname, ref LinuxUCred optval, ref uint optlen);

    [LibraryImport("libc", EntryPoint = "getpeereid", SetLastError = true)]
    private static partial int GetPeerEid(int fd, out uint euid, out uint egid);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint hObject);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint LocalFree(nint hMem);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(nint processHandle, uint desiredAccess, out nint tokenHandle);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetTokenInformation(nint tokenHandle, uint tokenInformationClass, nint tokenInformation, uint tokenInformationLength, out uint returnLength);

    [LibraryImport("advapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EqualSid(nint pSid1, nint pSid2);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ConvertSidToStringSidW(nint sid, out nint stringSid);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSecurityDescriptor,
        uint stringSDRevision,
        out nint securityDescriptor,
        out uint securityDescriptorSize);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSecurityDescriptorDacl(
        nint pSecurityDescriptor,
        [MarshalAs(UnmanagedType.Bool)] out bool lpbDaclPresent,
        out nint pDacl,
        [MarshalAs(UnmanagedType.Bool)] out bool lpbDaclDefaulted);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint SetNamedSecurityInfoW(
        string pObjectName,
        uint objectType,
        uint securityInfo,
        nint psidOwner,
        nint psidGroup,
        nint pDacl,
        nint pSacl);
}

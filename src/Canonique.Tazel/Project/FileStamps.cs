// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Canonique.Tazel.Project;

/// <summary>
/// The stamp of a file: metadata that changes whenever its content may have, read without reading the content. Size and
/// modification time everywhere; on Linux (statx) also the change time, device and inode, and on Windows the change time,
/// volume and file index, so a change that keeps size and modification time (<c>cp -p</c>, <c>touch -r</c>, a file
/// replaced by another) changes the stamp too. On macOS and the BSDs, whose <c>stat</c> layouts differ by system and
/// architecture, it is size and modification time.
/// </summary>
internal static class FileStamps
{
    /// <summary>The stamp of <paramref name="path"/> and the latest of its modification and change times; null when there is no file.</summary>
    public static (string Stamp, DateTime Touched)? Of(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        try
        {
            if (OperatingSystem.IsLinux() && Linux(path) is { } linux)
            {
                return linux;
            }

            if (OperatingSystem.IsWindows() && Windows(path) is { } windows)
            {
                return windows;
            }
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException)
        {
            // Below: the portable stamp, or no file.
        }

        var info = new FileInfo(path);
        if (!info.Exists)
        {
            return null;
        }

        var modified = info.LastWriteTimeUtc;
        return (string.Create(CultureInfo.InvariantCulture, $"{info.Length}:{modified.Ticks}"), modified);
    }

    private static bool _noStatx;

    // struct statx of <linux/stat.h>: the same layout on every architecture.
    private const int StatxSize = 256;
    private const int AtFdCwd = -100;
    private const uint StatxBasicStats = 0x7ff;

    private static (string, DateTime)? Linux(string path)
    {
        if (_noStatx)
        {
            return null;
        }

        var buffer = new byte[StatxSize];
        int result;
        try
        {
            result = Statx(AtFdCwd, path, 0, StatxBasicStats, buffer);
        }
        catch (Exception problem) when (problem is EntryPointNotFoundException or DllNotFoundException)
        {
            _noStatx = true;
            return null;
        }

        if (result != 0)
        {
            var error = Marshal.GetLastPInvokeError();
            const int noEntry = 2, notDirectory = 20, noSystemCall = 38;
            if (error is noEntry or notDirectory)
            {
                throw new FileNotFoundException(path);
            }

            if (error == noSystemCall)
            {
                _noStatx = true;
            }

            return null;
        }

        var span = buffer.AsSpan();
        var mode = BinaryPrimitives.ReadUInt16LittleEndian(span[28..]);
        if ((mode & 0xF000) == 0x4000)
        {
            // A directory is not a file input.
            throw new FileNotFoundException(path);
        }

        var inode = BinaryPrimitives.ReadUInt64LittleEndian(span[32..]);
        var size = BinaryPrimitives.ReadUInt64LittleEndian(span[40..]);
        var (ctimeSeconds, ctimeNanos) = (BinaryPrimitives.ReadInt64LittleEndian(span[96..]), BinaryPrimitives.ReadUInt32LittleEndian(span[104..]));
        var (mtimeSeconds, mtimeNanos) = (BinaryPrimitives.ReadInt64LittleEndian(span[112..]), BinaryPrimitives.ReadUInt32LittleEndian(span[120..]));
        var device = ((ulong)BinaryPrimitives.ReadUInt32LittleEndian(span[136..]) << 32) | BinaryPrimitives.ReadUInt32LittleEndian(span[140..]);
        var (seconds, nanos) = (mtimeSeconds, mtimeNanos).CompareTo((ctimeSeconds, ctimeNanos)) > 0 ? (mtimeSeconds, mtimeNanos) : (ctimeSeconds, ctimeNanos);
        var touched = DateTime.UnixEpoch.AddSeconds(seconds).AddTicks(nanos / TimeSpan.NanosecondsPerTick);
        return (string.Create(CultureInfo.InvariantCulture,
            $"{size}:{mtimeSeconds}.{mtimeNanos:D9}:{ctimeSeconds}.{ctimeNanos:D9}:{device}:{inode}"), touched);
    }

    private static (string, DateTime)? Windows(string path)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException(path);
        }

        // No access is asked for: reading metadata needs none, and the file stays open to everyone else.
        using var handle = CreateFile(path, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            return null;
        }

        var identity = new byte[52];
        var basic = new byte[40];
        if (!GetFileInformationByHandle(handle, identity) || !GetFileInformationByHandleEx(handle, 0, basic, basic.Length))
        {
            return null;
        }

        var volume = BitConverter.ToUInt32(identity, 28);
        var size = ((ulong)BitConverter.ToUInt32(identity, 32) << 32) | BitConverter.ToUInt32(identity, 36);
        var index = ((ulong)BitConverter.ToUInt32(identity, 44) << 32) | BitConverter.ToUInt32(identity, 48);
        var lastWrite = BitConverter.ToInt64(basic, 16);
        var change = BitConverter.ToInt64(basic, 24);
        var touched = DateTime.FromFileTimeUtc(Math.Max(lastWrite, change));
        return (string.Create(CultureInfo.InvariantCulture, $"{size}:{lastWrite}:{change}:{volume}:{index}"), touched);
    }

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Statx(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, byte[] buffer);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(
        string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, byte[] information);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass, byte[] information, int size);
}

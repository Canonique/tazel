// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Progmasoft.Tazel.Project;

/// <summary>
/// Copies a file by cloning it where the file system can (a reflink: the copy shares the original's blocks until one
/// of them is written), and by an ordinary copy everywhere else. A clone is safe for build outputs: writing to the copy
/// never changes the original, which is why hard links are never used instead.
/// </summary>
/// <remarks>
/// Linux uses <c>ioctl(FICLONE)</c> (Btrfs, XFS with reflink, bcachefs), macOS <c>clonefile</c> (APFS) and Windows
/// <c>FSCTL_DUPLICATE_EXTENTS_TO_FILE</c> (ReFS, Dev Drive). A clone keeps the source's permissions (Unix mode, Windows
/// attributes) as <see cref="File.Copy(string, string)"/> does. A directory that refused a clone once is not asked again
/// during this process.
/// </remarks>
public static partial class FileClone
{
    /// <summary>Files smaller than this are copied: for them a copy costs less than the clone attempt.</summary>
    public static long Threshold { get; } = 64 * 1024;

    private const nuint FiClone = 0x40049409;
    private const int OCreat = 0x40;
    private const int OWronly = 0x01;
    private const int OExcl = 0x80;
    private const int ORdonly = 0x00;
    private const uint FsctlDuplicateExtentsToFile = 0x00098344;

    // At most this many bytes per FSCTL_DUPLICATE_EXTENTS_TO_FILE call, which takes less than 4 GiB.
    private const long WindowsChunk = 1L << 30;

    private static readonly ConcurrentDictionary<string, bool> Refused = new(StringComparer.Ordinal);

    /// <summary>How a file was copied.</summary>
    public enum Result
    {
        /// <summary>Cloned: the copy shares the original's blocks.</summary>
        Cloned,

        /// <summary>Copied byte by byte.</summary>
        Copied,
    }

    /// <summary>
    /// Copies <paramref name="source"/> to <paramref name="destination"/>, which must not exist; clones it when it is
    /// at least <see cref="Threshold"/> bytes and the file system allows.
    /// </summary>
    public static Result Copy(string source, string destination)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        var length = new FileInfo(source).Length;
        if (length >= Threshold && TryClone(source, destination, length))
        {
            KeepPermissions(source, destination);
            return Result.Cloned;
        }

        File.Copy(source, destination);
        return Result.Copied;
    }

    private static bool TryClone(string source, string destination, long length)
    {
        var key = Path.GetDirectoryName(Path.GetFullPath(destination)) ?? "";
        if (Refused.ContainsKey(key))
        {
            return false;
        }

        var created = false;
        bool cloned;
        try
        {
            cloned = OperatingSystem.IsLinux() ? CloneLinux(source, destination, out created)
                : OperatingSystem.IsMacOS() ? CloneMacOS(source, destination)
                : OperatingSystem.IsWindows() && CloneWindows(source, destination, length, out created);
        }
        catch (Exception problem) when (problem is DllNotFoundException or EntryPointNotFoundException or IOException or
            UnauthorizedAccessException)
        {
            cloned = false;
        }

        if (!cloned)
        {
            Refused[key] = true;
            if (created)
            {
                // Only what the attempt itself created goes, so the ordinary copy finds the path free; a file that was
                // there before is left for File.Copy to refuse.
                File.Delete(destination);
            }
        }

        return cloned;
    }

    private static void KeepPermissions(string source, string destination)
    {
        if (OperatingSystem.IsWindows())
        {
            File.SetAttributes(destination, File.GetAttributes(source) & ~(FileAttributes.SparseFile | FileAttributes.Compressed));
        }
        else if (!OperatingSystem.IsMacOS())
        {
            // clonefile keeps the mode itself; FICLONE shares blocks only, and the file was opened 0644.
            File.SetUnixFileMode(destination, File.GetUnixFileMode(source));
        }
    }

    private static bool CloneLinux(string source, string destination, out bool created)
    {
        created = false;
        var from = Open(source, ORdonly, 0);
        if (from < 0)
        {
            return false;
        }

        try
        {
            var to = Open(destination, OWronly | OCreat | OExcl, Convert.ToInt32("644", 8));
            if (to < 0)
            {
                return false;
            }

            created = true;
            try
            {
                return Ioctl(to, FiClone, from) == 0;
            }
            finally
            {
                _ = Close(to);
            }
        }
        finally
        {
            _ = Close(from);
        }
    }

    private static bool CloneMacOS(string source, string destination) => CloneFile(source, destination, 0) == 0;

    private static bool CloneWindows(string source, string destination, long length, out bool created)
    {
        created = false;
        if ((File.GetAttributes(source) & FileAttributes.SparseFile) != FileAttributes.None)
        {
            // A sparse source needs a sparse destination; an ordinary copy is simpler and as correct.
            return false;
        }

        var root = Path.GetPathRoot(Path.GetFullPath(destination));
        if (root is null || !GetDiskFreeSpace(root, out var sectorsPerCluster, out var bytesPerSector, out _, out _))
        {
            return false;
        }

        var cluster = (long)sectorsPerCluster * bytesPerSector;
        using var from = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var to = new FileStream(destination, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        created = true;
        to.SetLength(length);
        var added = false;
        from.SafeFileHandle.DangerousAddRef(ref added);
        try
        {
            for (long offset = 0; offset < length; offset += WindowsChunk)
            {
                // Each range starts on a cluster boundary; the last one is rounded up to a whole cluster, which the
                // file system allows at the end of the file.
                var count = Math.Min(WindowsChunk, length - offset);
                count = (count + cluster - 1) / cluster * cluster;
                var data = new DuplicateExtentsData
                {
                    FileHandle = from.SafeFileHandle.DangerousGetHandle(),
                    SourceFileOffset = offset,
                    TargetFileOffset = offset,
                    ByteCount = count,
                };
                if (!DeviceIoControl(to.SafeFileHandle, FsctlDuplicateExtentsToFile, ref data, Marshal.SizeOf<DuplicateExtentsData>(),
                        IntPtr.Zero, 0, out _, IntPtr.Zero))
                {
                    return false;
                }
            }

            return true;
        }
        finally
        {
            if (added)
            {
                from.SafeFileHandle.DangerousRelease();
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DuplicateExtentsData
    {
        public IntPtr FileHandle;
        public long SourceFileOffset;
        public long TargetFileOffset;
        public long ByteCount;
    }

    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Open(string path, int flags, int mode);

    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static partial int Ioctl(int fd, nuint request, int argument);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial int Close(int fd);

    [LibraryImport("libc", EntryPoint = "clonefile", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int CloneFile(string source, string destination, uint flags);

    [LibraryImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetDiskFreeSpace(
        string root, out uint sectorsPerCluster, out uint bytesPerSector, out uint freeClusters, out uint totalClusters);

    [LibraryImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(
        SafeFileHandle device, uint code, ref DuplicateExtentsData input, int inputSize, IntPtr output, int outputSize,
        out int returned, IntPtr overlapped);
}

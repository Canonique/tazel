// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Canonique.Tazel.Driver;

/// <summary>
/// The <c>current</c> link of a platform and mode, <see cref="OutputLayout.Alias"/>: after a successful build it points
/// to that build's configuration directory (Next.md §14.1.1). A symbolic link on Unix, made beside the old one and
/// renamed over it, so a reader sees the old link or the new one and never none. A directory junction on Windows, which
/// needs no privilege but cannot be renamed over another, so there the old one is removed first.
/// </summary>
internal static class ConfigurationAlias
{
    /// <summary>
    /// Points the alias of <paramref name="layout"/> to its configuration directory. Returns null when it does, else
    /// why not: the file system makes no links, or something that is not a link is in the way, which is left alone.
    /// </summary>
    public static string? Point(OutputLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var alias = layout.Full(layout.Alias);
        var target = layout.Full(layout.OutRoot);
        if (!Directory.Exists(target))
        {
            // The build wrote nothing, so there is nothing to point to.
            return null;
        }

        FileSystemInfo existing = Directory.Exists(alias) ? new DirectoryInfo(alias) : new FileInfo(alias);
        if ((File.Exists(alias) || Directory.Exists(alias)) && existing.LinkTarget is null)
        {
            return $"{alias} is not a link that Tazel made";
        }

        try
        {
            return OperatingSystem.IsWindows() ? PointJunction(alias, target) : PointSymbolicLink(alias, layout.Fingerprint);
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return problem.Message;
        }
    }

    // The link names its target relative to itself, so the module can move.
    private static string? PointSymbolicLink(string alias, string fingerprint)
    {
        var temporary = $"{alias}.{Environment.ProcessId}.partial";
        File.Delete(temporary);
        File.CreateSymbolicLink(temporary, fingerprint);
        if (Rename(temporary, alias) != 0)
        {
            var error = Marshal.GetLastPInvokeErrorMessage();
            File.Delete(temporary);
            return error;
        }

        return null;
    }

    private static string? PointJunction(string alias, string target)
    {
        if (Directory.Exists(alias))
        {
            // Not recursive: this removes the junction, never what it points to.
            Directory.Delete(alias);
        }

        Directory.CreateDirectory(alias);
        try
        {
            using var handle = CreateFile(alias, GenericWrite, 0, IntPtr.Zero, OpenExisting,
                FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                throw new IOException(Marshal.GetLastPInvokeErrorMessage());
            }

            var buffer = MountPointBuffer(target);
            if (!DeviceIoControl(handle, FsctlSetReparsePoint, buffer, buffer.Length, IntPtr.Zero, 0, out _, IntPtr.Zero))
            {
                throw new IOException(Marshal.GetLastPInvokeErrorMessage());
            }
        }
        catch
        {
            Directory.Delete(alias);
            throw;
        }

        return null;
    }

    /// <summary>The REPARSE_DATA_BUFFER of a junction to <paramref name="target"/>, a full path.</summary>
    internal static byte[] MountPointBuffer(string target)
    {
        var substitute = Encoding.Unicode.GetBytes(@"\??\" + target);
        var print = Encoding.Unicode.GetBytes(target);
        // Offsets and lengths in bytes; each name is followed by a NUL that its length leaves out.
        var pathBytes = substitute.Length + 2 + print.Length + 2;
        var dataLength = 8 + pathBytes;
        var buffer = new byte[8 + dataLength];
        using var stream = new MemoryStream(buffer);
        using var writer = new BinaryWriter(stream);
        writer.Write(IoReparseTagMountPoint);
        writer.Write((ushort)dataLength);
        writer.Write((ushort)0);
        writer.Write((ushort)0);
        writer.Write((ushort)substitute.Length);
        writer.Write((ushort)(substitute.Length + 2));
        writer.Write((ushort)print.Length);
        writer.Write(substitute);
        writer.Write((ushort)0);
        writer.Write(print);
        writer.Write((ushort)0);
        return buffer;
    }

    private const uint IoReparseTagMountPoint = 0xA0000003;
    private const uint FsctlSetReparsePoint = 0x000900A4;
    private const uint GenericWrite = 0x40000000;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;

    [DllImport("libc", EntryPoint = "rename", SetLastError = true)]
    private static extern int Rename([MarshalAs(UnmanagedType.LPUTF8Str)] string from, [MarshalAs(UnmanagedType.LPUTF8Str)] string to);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(
        string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle device, uint code, byte[] input, int inputSize, IntPtr output, int outputSize, out int returned,
        IntPtr overlapped);
}

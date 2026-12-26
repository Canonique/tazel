// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Runtime.InteropServices;

namespace Canonique.Tazel.Daemon;

/// <summary>Separates the daemon from the terminal and the streams of the command that started it.</summary>
internal static partial class DaemonDetach
{
    private const int ReadWrite = 2;
    private const uint HandleFlagInherit = 1;
    private static readonly int[] StandardHandles = [-10, -11, -12];

    /// <summary>
    /// Gives this process a session of its own, so that Ctrl+C in the terminal does not reach it, and null streams in
    /// place of the pipes to the command that started it, which end with that command. Windows needs neither: the
    /// daemon has no console there, and .NET ignores writes to a pipe without a reader.
    /// </summary>
    public static void FromStarter()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // It fails for the leader of a process group, which then has no terminal in common with others.
        _ = SetSession();
        var none = Open("/dev/null", ReadWrite);
        if (none < 0)
        {
            return;
        }

        for (var stream = 0; stream <= 2; stream++)
        {
            _ = Duplicate(none, stream);
        }

        if (none > 2)
        {
            _ = Close(none);
        }
    }

    /// <summary>
    /// Keeps this process's own streams from the processes it starts from now on. On Windows a process that gets streams
    /// of its own inherits every other inheritable handle as well, and a pipe on this command would wait for the daemon.
    /// Elsewhere .NET hands on nothing but the three streams.
    /// </summary>
    public static void KeepOwnStreams()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        foreach (var name in StandardHandles)
        {
            var handle = GetStandardHandle(name);
            if (handle != 0 && handle != -1)
            {
                _ = SetHandleInformation(handle, HandleFlagInherit, 0);
            }
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetStdHandle", SetLastError = true)]
    private static partial nint GetStandardHandle(int name);

    [LibraryImport("kernel32.dll", EntryPoint = "SetHandleInformation", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetHandleInformation(nint handle, uint mask, uint flags);

    [LibraryImport("libc", EntryPoint = "setsid", SetLastError = true)]
    private static partial int SetSession();

    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Open(string path, int flags);

    [LibraryImport("libc", EntryPoint = "dup2", SetLastError = true)]
    private static partial int Duplicate(int from, int to);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial int Close(int descriptor);
}

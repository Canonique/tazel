// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Canonique.Tazel.Daemon;

/// <summary>
/// Starts the daemon with nothing of this process but its environment. Whoever reads a pipe waits until nobody holds its other
/// end, and a shell can hand on more than the three streams: Git Bash does on Windows, and <c>3&gt;&amp;1</c> everywhere.
/// </summary>
internal static partial class DaemonSpawn
{
    private const int FirstAfterTheStreams = 3;
    private const uint CreateNoWindow = 0x08000000;
    private const uint CreateUnicodeEnvironment = 0x00000400;

    public static Process Start(ProcessStartInfo start)
    {
        start.UseShellExecute = false;
        if (OperatingSystem.IsWindows())
        {
            return StartOnWindows(start);
        }

        // Pipes that end with this process, not its own streams: the .NET runtime keeps copies of what it was started
        // with before any code of the daemon runs, and a reader of this command's output would wait for the daemon.
        start.RedirectStandardInput = true;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        KeepOtherFiles();
        // It gives null only for a document that the desktop opens.
        return Process.Start(start)!;
    }

    // FIOCLEX, which marks a file to be closed in processes that are started, as Linux and as macOS and the BSDs have it.
    [ExcludeFromCodeCoverage(Justification = "Coverage is measured on Linux and Windows.")]
    private static nuint CloseInOthers() => OperatingSystem.IsLinux() ? 0x5451u : 0x20006601u;

    // Every file but the three streams ends here when this process starts another one.
    private static void KeepOtherFiles()
    {
        foreach (var name in Directory.EnumerateFileSystemEntries("/dev/fd").Select(Path.GetFileName).ToList())
        {
            if (int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var file) && file >= FirstAfterTheStreams)
            {
                // It may be closed by now, as the one that read the directory is.
                _ = ControlFile(file, CloseInOthers());
            }
        }
    }

    // Process.Start hands on every handle that may be inherited as soon as it is given streams, and has no way to say no.
    [SupportedOSPlatform("windows")]
    private static Process StartOnWindows(ProcessStartInfo start)
    {
        // Paths and an option, in which no quotation mark can be.
        var line = new StringBuilder().AppendJoin(' ', start.ArgumentList.Prepend(start.FileName).Select(word => $"\"{word}\"")).Append('\0');
        var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
        if (!CreateProcess(start.FileName, line.ToString().ToCharArray(), 0, 0, inherits: false, CreateNoWindow | CreateUnicodeEnvironment,
                EnvironmentBlock(start.Environment), start.WorkingDirectory, startup, out var started))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        try
        {
            // As long as its handle is open here, no other process gets its number.
            return Process.GetProcessById(started.Id);
        }
        finally
        {
            _ = CloseHandle(started.Thread);
            _ = CloseHandle(started.Process);
        }
    }

    /// <summary>The variables as Windows takes them: sorted, each with a NUL after it, and one more at the end.</summary>
    internal static char[] EnvironmentBlock(IDictionary<string, string?> variables)
    {
        var block = new StringBuilder();
        foreach (var (name, value) in variables.OrderBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase))
        {
            block.Append(name).Append('=').Append(value).Append('\0');
        }

        return block.Append('\0').ToString().ToCharArray();
    }

    // Not fcntl: its last argument is a variadic one, which macOS on ARM reads from the stack while .NET puts it into a register.
    // ioctl takes none for this request.
    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static partial int ControlFile(int file, nuint request);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateProcessW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateProcess(string program, [In, Out] char[] line, nint ofProcess, nint ofThread,
        [MarshalAs(UnmanagedType.Bool)] bool inherits, uint flags, char[] environment, string directory, in StartupInfo startup, out Started started);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    // STARTUPINFOW. Only its size is set.
    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        private readonly nint _reserved, _desktop, _title;
        private readonly int _x, _y, _width, _height, _columns, _rows, _fill, _flags;
        private readonly short _show, _reservedSize;
        private readonly nint _reservedData, _input, _output, _error;
    }

    // PROCESS_INFORMATION.
    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Started
    {
        public readonly nint Process;
        public readonly nint Thread;
        public readonly int Id;
        public readonly int ThreadId;
    }
}

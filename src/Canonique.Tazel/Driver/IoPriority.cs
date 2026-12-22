// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace Canonique.Tazel.Driver;

/// <summary><c>--io-priority</c>: how the disk work of Tazel and of what it starts competes with the rest of the machine.</summary>
internal enum IoPriorityLevel
{
    /// <summary>As the system gives it; the default.</summary>
    Normal,

    /// <summary>Behind ordinary work: Linux best-effort 7, macOS utility, Windows below-normal priority.</summary>
    Low,

    /// <summary>Only when the disk is otherwise idle: Linux idle class, macOS throttled, Windows idle priority.</summary>
    Idle,
}

/// <summary>
/// Sets the I/O priority of Tazel itself, which the compilers, linkers and tests it starts inherit (CLI.md): Linux
/// <c>ioprio_set</c> on every thread, so whichever thread starts a program hands it on; macOS <c>setiopolicy_np</c> for
/// the process; Windows the priority class, which a child takes from a below-normal or idle parent. Elsewhere it says
/// it cannot.
/// </summary>
internal static class IoPriority
{
    private const int IoprioWhoProcess = 1;
    private const int IoprioClassShift = 13;

    /// <summary>Applies <paramref name="level"/>; the reason it could not, or null.</summary>
    public static string? Apply(IoPriorityLevel level)
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                return Linux(level);
            }

            if (OperatingSystem.IsMacOS())
            {
                // IOPOL_TYPE_DISK, IOPOL_SCOPE_PROCESS; IOPOL_DEFAULT, IOPOL_UTILITY, IOPOL_THROTTLE.
                var policy = level switch { IoPriorityLevel.Low => 4, IoPriorityLevel.Idle => 3, _ => 0 };
                return SetIoPolicy(0, 0, policy) == 0 ? null : $"setiopolicy_np failed ({Marshal.GetLastPInvokeError()})";
            }

            if (OperatingSystem.IsWindows())
            {
                using var self = Process.GetCurrentProcess();
                self.PriorityClass = level switch
                {
                    IoPriorityLevel.Low => ProcessPriorityClass.BelowNormal,
                    IoPriorityLevel.Idle => ProcessPriorityClass.Idle,
                    _ => ProcessPriorityClass.Normal,
                };
                return null;
            }

            return $"{RuntimeInformation.OSDescription} has no I/O priority Tazel sets";
        }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException or System.ComponentModel.Win32Exception or IOException)
        {
            return error.Message;
        }
    }

    /// <summary>The value of <c>ioprio_set</c> for <paramref name="level"/>: class in the high bits, data in the low ones.</summary>
    internal static int LinuxValue(IoPriorityLevel level) => level switch
    {
        // IOPRIO_CLASS_BE, the lowest of its eight levels.
        IoPriorityLevel.Low => (2 << IoprioClassShift) | 7,
        // IOPRIO_CLASS_IDLE.
        IoPriorityLevel.Idle => 3 << IoprioClassShift,
        // IOPRIO_CLASS_NONE: back to what the scheduler derives from the CPU priority.
        _ => 0,
    };

    private static string? Linux(IoPriorityLevel level)
    {
        var number = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => 251,
            Architecture.Arm64 => 30,
            _ => -1,
        };
        if (number < 0)
        {
            return $"ioprio_set is not known on {RuntimeInformation.ProcessArchitecture}";
        }

        var value = LinuxValue(level);
        // Every thread: a program inherits the priority of the thread that starts it, which may be any of them.
        var failed = Directory.EnumerateDirectories("/proc/self/task")
            .Select(task => int.Parse(Path.GetFileName(task), System.Globalization.CultureInfo.InvariantCulture))
            .Count(thread => IoprioSet(number, IoprioWhoProcess, thread, value) != 0);
        return failed == 0 ? null : $"ioprio_set failed for {failed} thread{(failed == 1 ? "" : "s")} ({Marshal.GetLastPInvokeError()})";
    }

    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern long IoprioSet(long number, int which, int who, int ioprio);

    [DllImport("libc", EntryPoint = "setiopolicy_np", SetLastError = true)]
    private static extern int SetIoPolicy(int type, int scope, int policy);
}

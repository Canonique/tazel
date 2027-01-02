// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Canonique.Tazel.Daemon;

/// <summary>Whether the machine runs on its battery, where nothing is built that nobody has asked for.</summary>
internal static partial class PowerSource
{
    private const string LinuxSupplies = "/sys/class/power_supply";

    public static bool IsBattery() => Or(false, () => OperatingSystem.IsWindows() ? IsWindowsOnBattery()
        : OperatingSystem.IsMacOS() ? SaysBattery(AskMac())
        : IsLinuxOnBattery(LinuxSupplies));

    /// <summary>What <paramref name="ask"/> says, or <paramref name="silent"/> when the system does not answer.</summary>
    internal static bool Or(bool silent, Func<bool> ask)
    {
        try
        {
            return ask();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return silent;
        }
    }

    /// <summary>
    /// Whether a battery of the system is being used up. One that is full or charges has a cable; so has a machine whose only
    /// battery is that of a mouse, which has the scope of a device.
    /// </summary>
    internal static bool IsLinuxOnBattery(string supplies) => Directory.Exists(supplies) && Directory.EnumerateDirectories(supplies).Any(supply =>
        Read(supply, "type") == "Battery" && Read(supply, "scope") != "Device" && Read(supply, "status") == "Discharging");

    /// <summary>Whether <c>pmset -g batt</c> names the battery as the source.</summary>
    internal static bool SaysBattery(string answer) => answer.Contains("'Battery Power'", StringComparison.Ordinal);

    private static string? Read(string supply, string name)
    {
        var file = Path.Combine(supply, name);
        return File.Exists(file) ? File.ReadAllText(file).Trim() : null;
    }

    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage(Justification = "Coverage is measured on Linux and Windows.")]
    private static string AskMac()
    {
        using var process = Process.Start(new ProcessStartInfo("/usr/bin/pmset", ["-g", "batt"]) { RedirectStandardOutput = true, UseShellExecute = false });
        return process?.StandardOutput.ReadToEnd() ?? "";
    }

    [SupportedOSPlatform("windows")]
    private static bool IsWindowsOnBattery()
    {
        // SYSTEM_POWER_STATUS: twelve bytes, of which the first says whether there is a cable: 0 for no.
        var status = new byte[12];
        return GetSystemPowerStatus(status) && status[0] == 0;
    }

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemPowerStatus([Out] byte[] status);
}

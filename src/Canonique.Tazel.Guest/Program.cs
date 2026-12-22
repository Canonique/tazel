// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;

namespace Canonique.Tazel.Guest;

/// <summary>The entry of the agent; as the first process of the guest, it never returns.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
internal static class Program
{
    public static int Main() => Run(LinuxGuestHost.Instance);

    internal static int Run(IGuestHost host)
    {
        host.Resolve();
        try
        {
            // The shares are on the kernel command line, so /proc comes first.
            host.CreateDirectory("/proc");
            if (host.Mount("proc", "/proc", "proc", Libc.MsNosuid | Libc.MsNodev | Libc.MsNoexec, null) != 0)
            {
                throw new IOException($"mounting /proc: {host.LastError()}");
            }

            var shares = Share.Parse(host.ReadCmdline());
            var agent = new Agent(shares, host);
            agent.Boot();
            Console.Error.WriteLine($"tazel-guest {Agent.Version}: ready on vsock port {MicroVM.MicroVMProtocol.Port}");
            agent.Serve();
        }
        catch (Exception error) when (error is IOException or FormatException or UnauthorizedAccessException)
        {
            // The console is the monitor's log; Tazel shows its end when the machine does not answer.
            Console.Error.WriteLine($"tazel-guest: {error.Message}");
        }

        host.PowerOff();
        return 0;
    }
}

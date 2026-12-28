// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Daemon;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Output;

namespace Canonique.Tazel.Cli;

/// <summary>Implements <c>tazel doctor</c>: read-only environment diagnostics with actionable hints.</summary>
internal sealed class DoctorCommands(Reporter reporter, Version tazelVersion)
{
    /// <summary>Runs environment checks and prints a structured summary table.</summary>
    public async Task<int> RunAsync(CancellationToken cancel)
    {
        var rows = new List<IReadOnlyList<string>>
        {
            CheckRuntime(),
            CheckCCompiler(),
            CheckTool("Zig", "zig", "optional; install zig to build Zig targets"),
            CheckTool("Git", "git", "install git for 'tazel new', 'tazel init', and 'tazel git add'"),
            CheckMicroVm(),
            await CheckDaemonAsync(cancel).ConfigureAwait(false),
        };

        reporter.Table(["Check", "Status", "Details"], rows);
        reporter.Status($"tazel {tazelVersion.ToString(3)} environment check complete");
        return 0;
    }

    private static IReadOnlyList<string> CheckRuntime() =>
        [".NET Runtime", "ok", $".NET {Environment.Version} ({RuntimeInformation.OSDescription.Trim()})"];

    private static IReadOnlyList<string> CheckCCompiler()
    {
        foreach (var name in new[] { "clang", "gcc", "cl" })
        {
            var found = Host.Which(name);
            if (found is not null)
            {
                return ["C/C++ Compiler", "ok", $"{name} ({found})"];
            }
        }

        return ["C/C++ Compiler", "missing", "install clang or gcc (or declare a toolchain in toolchains/BUILD.csx)"];
    }

    private static IReadOnlyList<string> CheckTool(string label, string executable, string missingHint)
    {
        var found = Host.Which(executable);
        return found is not null
            ? [label, "ok", found]
            : [label, "missing", missingHint];
    }

    private static IReadOnlyList<string> CheckMicroVm()
    {
        if (!OperatingSystem.IsLinux())
        {
            return ["MicroVM / KVM", "info", "Linux KVM sandbox is only active on Linux hosts"];
        }

        if (!File.Exists("/dev/kvm"))
        {
            return ["MicroVM / KVM", "warn", "/dev/kvm not found; enable KVM for Linux MicroVM sandboxing"];
        }

        return ["MicroVM / KVM", "ok", "/dev/kvm available"];
    }

    private static async Task<IReadOnlyList<string>> CheckDaemonAsync(CancellationToken cancel)
    {
        var config = DaemonConfig.FromEnvironment();
        var status = await DaemonClient.TryStatusAsync(config, cancel).ConfigureAwait(false);
        return status is not null
            ? [".NET Daemon", "running", $"pid {status.Pid}, uptime {status.UptimeSeconds}s, socket {config.SocketPath}"]
            : [".NET Daemon", "stopped", DaemonStart.FailedAt(config) is { } failed
                ? $"it did not start at {failed.ToLocalTime():yyyy-MM-dd HH:mm}; 'tazel dotnet daemon start' tries again and says why"
                : "the next build, test or query starts it"];
    }
}

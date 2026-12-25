// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.MicroVM;

namespace Canonique.Tazel.Worker;

/// <summary>
/// Runs each command in a MicroVM of its own, started for it and gone after it. The command has no network, sees of the
/// machine only <c>/usr</c>, which it cannot write to, and finds its directory at the same place on every worker.
/// </summary>
/// <param name="files">What a MicroVM is started from.</param>
/// <param name="size">How big each is.</param>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
internal sealed class MicroVMRunner(MicroVMFiles files, MicroVMSize size) : IActionRunner
{
    /// <summary>Where the command finds its directory: a path of this machine in an output would differ between workers.</summary>
    public const string GuestDirectory = "/tazel-action";

    /// <inheritdoc/>
    public async Task<int> RunAsync(ActionCommand command, Stream output, Stream errors, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(command);
        var sandbox = await Sandbox.StartAsync(files, [new(command.Directory, ReadOnly: false) { GuestPath = GuestDirectory }], size, cancel)
            .ConfigureAwait(false);
        await using (sandbox.ConfigureAwait(false))
        {
            var working = command.Working.Length == 0 ? GuestDirectory : $"{GuestDirectory}/{command.Working}";
            return await sandbox.RunAsync(command.Arguments, command.Environment, working, output, errors, cancel).ConfigureAwait(false);
        }
    }
}

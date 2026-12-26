// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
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
        var working = command.Working.Length == 0 ? GuestDirectory : $"{GuestDirectory}/{command.Working}";
        // The guest mounts them in this order, so what is kept comes to lie in the directory of the action.
        SharedDirectory[] shares =
        [
            new(command.Directory, ReadOnly: false) { GuestPath = GuestDirectory },
            .. command.Kept.Select(kept => new SharedDirectory(kept.Tree.Path, ReadOnly: true) { GuestPath = $"{GuestDirectory}/{kept.At}" }),
        ];
        var sandbox = await Sandbox.StartAsync(files, shares, size, cancel).ConfigureAwait(false);
        await using (sandbox.ConfigureAwait(false))
        {
            return await sandbox.RunAsync([ProgramOf(command.Arguments[0], working), .. command.Arguments.Skip(1)], command.Environment, working, output, errors, cancel).ConfigureAwait(false);
        }
    }

    // The API takes a relative path from the working directory; the guest, from the directory its agent runs in.
    private static string ProgramOf(string program, string working) =>
        program.Contains('/', StringComparison.Ordinal) && !program.StartsWith('/') ? $"{working}/{program}" : program;
}

// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Progmasoft.Tazel.Output;
using Progmasoft.Tazel.Project;

namespace Progmasoft.Tazel.Cli;

/// <summary><c>tazel trash</c>: the caches that <c>tazel clean --expunge</c> moved to the Trash.</summary>
internal sealed class TrashCommands(Reporter reporter)
{
    public int Run(TrashCommand command) => command.Action switch
    {
        TrashAction.List => List(),
        TrashAction.Size => Size(),
        TrashAction.Restore => Restore(command.Fingerprint!),
        _ => Empty(command),
    };

    private int List()
    {
        var entries = Trash.List();
        if (entries.Count == 0)
        {
            reporter.Status("the Trash is empty");
            return 0;
        }

        reporter.Table(
            ["fingerprint", "moved", "bytes", "module"],
            [.. entries.Select(entry => (IReadOnlyList<string>)[
                entry.Fingerprint[..12],
                entry.MovedAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC",
                entry.Bytes.ToString(CultureInfo.InvariantCulture),
                entry.ModuleRoot,
            ])]);
        return 0;
    }

    private int Size()
    {
        var entries = Trash.List();
        var total = entries.Sum(entry => entry.Bytes);
        reporter.Plain($"{total.ToString(CultureInfo.InvariantCulture)} bytes in {entries.Count} entries");
        return 0;
    }

    private int Restore(string fingerprint)
    {
        var entry = Trash.Find(fingerprint);
        var state = Trash.Restore(entry);
        reporter.Success($"restored {entry.Fingerprint[..12]} to {state}");
        return 0;
    }

    private int Empty(TrashCommand command)
    {
        var removed = Trash.Empty(command.OlderThan, command.DryRun);
        var bytes = removed.Sum(entry => entry.Bytes).ToString(CultureInfo.InvariantCulture);
        foreach (var entry in removed)
        {
            reporter.Plain($"{entry.Fingerprint[..12]}  {entry.ModuleRoot}");
        }

        reporter.Status(command.DryRun
            ? $"would remove {removed.Count} entries ({bytes} bytes) (dry run)"
            : $"removed {removed.Count} entries ({bytes} bytes)");
        return 0;
    }
}

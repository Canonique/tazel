// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;

namespace Canonique.Tazel.Project;

/// <summary>What Git says of the files of a module.</summary>
/// <param name="Revision">The commit that is checked out, or null when there is none yet.</param>
/// <param name="Uncommitted">Those of the files that are not in that commit as they are, by their path in the module.</param>
internal sealed record GitState(string? Revision, IReadOnlyList<string> Uncommitted)
{
    /// <summary>The state of <paramref name="files"/> below <paramref name="root"/>, or null when it is in no Git repository.</summary>
    /// <exception cref="ProjectException">Git is not there, or cannot say.</exception>
    public static async Task<GitState?> OfAsync(string root, IReadOnlyCollection<string> files, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(files);
        var (code, prefix, errors) = await GitAsync(root, cancel, "rev-parse", "--show-prefix").ConfigureAwait(false);
        if (code != 0)
        {
            return errors.Contains("not a git repository", StringComparison.OrdinalIgnoreCase)
                ? null
                : throw new ProjectException($"git cannot say whether the files of {root} are committed: {errors.Trim()}");
        }

        // Ignored files too: one that goes into the archive is in no commit either. With all untracked files Git names every
        // file in an ignored directory, and not the directory.
        (code, var status, errors) = await GitAsync(root, cancel,
            "status", "--porcelain=v1", "-z", "--untracked-files=all", "--ignored=traditional", "--", ".").ConfigureAwait(false);
        if (code != 0)
        {
            throw new ProjectException($"git cannot say whether the files of {root} are committed: {errors.Trim()}");
        }

        var changed = Changed(status, prefix.TrimEnd('\r', '\n'));
        (code, var revision, _) = await GitAsync(root, cancel, "rev-parse", "--verify", "--quiet", "HEAD").ConfigureAwait(false);
        return new GitState(code == 0 ? revision.Trim() : null, [.. files.Where(changed.Contains).Order(StringComparer.Ordinal)]);
    }

    // The paths of a status, which count from the top of the repository, as paths from the module.
    private static HashSet<string> Changed(string status, string prefix)
    {
        var changed = new HashSet<string>(StringComparer.Ordinal);
        var entries = new Queue<string>(status.Split('\0', StringSplitOptions.RemoveEmptyEntries));
        while (entries.TryDequeue(out var entry))
        {
            if (entry[3..].StartsWith(prefix, StringComparison.Ordinal))
            {
                changed.Add(entry[(3 + prefix.Length)..]);
            }

            if (entry[0] is 'R' or 'C' || entry[1] is 'R' or 'C')
            {
                // The name that a renamed or copied file had.
                _ = entries.Dequeue();
            }
        }

        return changed;
    }

    private static Task<(int Code, string Output, string Errors)> GitAsync(string root, CancellationToken cancel, params string[] arguments)
    {
        var git = Host.Which("git") ?? throw new ProjectException("git is not on PATH, so Tazel cannot say whether the files are committed");
        var environment = Processes.Inherited();
        // Messages that can be told apart, and no lock that a git of the user's waits for.
        environment["LC_ALL"] = "C";
        environment["GIT_OPTIONAL_LOCKS"] = "0";
        return Processes.CaptureAsync([git, .. arguments], root, environment, cancel);
    }
}

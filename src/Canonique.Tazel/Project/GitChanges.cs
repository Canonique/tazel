// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;

namespace Canonique.Tazel.Project;

/// <summary>What changed in a Git repository since a commit, for <c>--since</c>.</summary>
/// <param name="Top">The directory at the top of the repository.</param>
/// <param name="Changed">The full paths of the files that changed, those that are new or gone included.</param>
/// <param name="NewOrGone">Those of them that are not there now or were not there then.</param>
/// <param name="Files">The full paths of all files below the top, whether Git follows, ignores or does not know them.</param>
internal sealed record GitChanges(
    string Top, IReadOnlySet<string> Changed, IReadOnlySet<string> NewOrGone, IReadOnlyList<string> Files)
{
    /// <summary>
    /// The changes between the commit that <paramref name="reference"/> and <c>HEAD</c> have in common and the files as they
    /// are now, committed or not.
    /// </summary>
    /// <exception cref="ProjectException">There is no such commit, no repository or no Git.</exception>
    public static async Task<GitChanges> SinceAsync(string root, string reference, CancellationToken cancel)
    {
        var (code, prefix, errors) = await GitAsync(root, cancel, "rev-parse", "--show-prefix").ConfigureAwait(false);
        if (code != 0)
        {
            throw new ProjectException(errors.Contains("not a git repository", StringComparison.OrdinalIgnoreCase)
                ? $"--since needs a Git repository, and {root} is in none"
                : $"git cannot say what changed below {root}: {errors.Trim()}");
        }

        // Up from the module and not as Git names it, which has no symbolic links: the paths have to be those Tazel uses.
        var top = Path.GetFullPath(root);
        foreach (var _ in prefix.TrimEnd('\r', '\n').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            top = Path.GetDirectoryName(top)!;
        }

        (code, var commit, _) = await GitAsync(top, cancel,
            "rev-parse", "--verify", "--quiet", "--end-of-options", $"{reference}^{{commit}}").ConfigureAwait(false);
        if (code != 0)
        {
            throw new ProjectException($"--since names '{reference}', which is no commit of this repository");
        }

        (code, var common, _) = await GitAsync(top, cancel, "merge-base", commit.Trim(), "HEAD").ConfigureAwait(false);
        if (code != 0)
        {
            throw new ProjectException(
                $"--since: '{reference}' and HEAD have no commit in common here; a shallow clone has to fetch more of the history");
        }

        var changed = new HashSet<string>(StringComparer.Ordinal);
        var newOrGone = new HashSet<string>(StringComparer.Ordinal);
        var fields = (await OutputAsync(top, cancel, "diff", "--name-status", "-z", "--no-renames", "--no-ext-diff",
            "--ignore-submodules=none", common.Trim(), "--").ConfigureAwait(false)).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i + 1 < fields.Length; i += 2)
        {
            var path = Full(top, fields[i + 1]);
            changed.Add(path);
            if (fields[i] is not ("M" or "T"))
            {
                newOrGone.Add(path);
            }
        }

        foreach (var name in Names(await OutputAsync(top, cancel, "ls-files", "--others", "--exclude-standard", "-z").ConfigureAwait(false)))
        {
            var path = Full(top, name);
            changed.Add(path);
            newOrGone.Add(path);
        }

        // A file that Git ignores can still be read, and lead to one that changed.
        var files = Names(await OutputAsync(top, cancel,
            "ls-files", "--cached", "--others", "-z", $"--exclude={ModuleFiles.StateDirectory}/").ConfigureAwait(false));
        return new GitChanges(top, changed, newOrGone, [.. files.Select(name => Full(top, name)).Union(changed, StringComparer.Ordinal)]);
    }

    private static string Full(string top, string name) => Path.GetFullPath(Path.Combine(top, name));

    private static string[] Names(string output) => output.Split('\0', StringSplitOptions.RemoveEmptyEntries);

    private static async Task<string> OutputAsync(string top, CancellationToken cancel, params string[] arguments)
    {
        var (code, output, errors) = await GitAsync(top, cancel, arguments).ConfigureAwait(false);
        return code == 0 ? output : throw new ProjectException($"git {arguments[0]} failed, so --since cannot say what changed: {errors.Trim()}");
    }

    private static Task<(int Code, string Output, string Errors)> GitAsync(string root, CancellationToken cancel, params string[] arguments)
    {
        var git = Host.Which("git") ?? throw new ProjectException("--since asks git what changed, and git is not on PATH");
        var environment = Processes.Inherited();
        // Messages that can be told apart, and no lock that a git of the user's waits for.
        environment["LC_ALL"] = "C";
        environment["GIT_OPTIONAL_LOCKS"] = "0";
        return Processes.CaptureAsync([git, .. arguments], root, environment, cancel);
    }
}

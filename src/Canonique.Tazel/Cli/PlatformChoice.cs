// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Cli;

/// <summary>The platform(s) and build mode(s) a command builds for.</summary>
internal static class PlatformChoice
{
    /// <summary>
    /// The platform of a command: what <c>--platform</c> names (a built-in platform, or one the module declares, which
    /// is loaded from its BUILD.csx), else <c>platform:</c> of tazel_options.txt, else this machine's.
    /// </summary>
    public static async Task<Platform> ResolveAsync(
        BuildFlags flags, Platform? fromOptions, string workingDirectory, BuildMode mode, Version tazelVersion)
    {
        ArgumentNullException.ThrowIfNull(flags);
        if (flags.Platform is { } builtIn)
        {
            return builtIn;
        }

        return flags.PlatformName is { } name
            ? await Workspace.LoadPlatformAsync(workingDirectory, name, mode, tazelVersion).ConfigureAwait(false)
            : fromOptions ?? Host.Platform;
    }

    /// <summary>
    /// Resolves the Cartesian product of <c>--platform</c> and <c>--mode</c> lists, deduplicated by platform constraint
    /// identity and mode, preserving command-line order.
    /// </summary>
    public static async Task<IReadOnlyList<(Platform Platform, BuildMode Mode)>> ResolveMatrixAsync(
        BuildFlags flags, Platform? fromOptions, string workingDirectory, Version tazelVersion)
    {
        ArgumentNullException.ThrowIfNull(flags);
        var modes = flags.Modes.Count > 0
            ? flags.Modes
            : [flags.Mode ?? BuildMode.Debug];

        var platforms = new List<Platform>();
        if (flags.Platforms.Count > 0)
        {
            foreach (var (builtIn, name) in flags.Platforms)
            {
                var resolved = builtIn ?? await Workspace.LoadPlatformAsync(workingDirectory, name!, modes[0], tazelVersion)
                    .ConfigureAwait(false);
                if (!platforms.Contains(resolved))
                {
                    platforms.Add(resolved);
                }
            }
        }
        else
        {
            platforms.Add(await ResolveAsync(flags, fromOptions, workingDirectory, modes[0], tazelVersion)
                .ConfigureAwait(false));
        }

        var matrix = new List<(Platform Platform, BuildMode Mode)>(platforms.Count * modes.Count);
        foreach (var platform in platforms)
        {
            foreach (var mode in modes)
            {
                matrix.Add((platform, mode));
            }
        }

        return matrix;
    }
}

// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace Canonique.Tazel.Worker;

/// <summary>
/// Removes what an action left. A command may leave directories nobody may enter, or ones so deep that their path is
/// longer than the system takes. So every directory is made accessible and moved up before it is emptied; no path gets
/// longer than two names below the first.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
internal static class DirectoryRemoval
{
    private const UnixFileMode Mine = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>
    /// Removes <paramref name="directory"/>, in which nothing runs any more, and follows no link. False when something
    /// stays; the worker removes that when it starts the next time.
    /// </summary>
    public static bool Remove(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return true;
        }

        try
        {
            var graves = directory + ".gone";
            Directory.CreateDirectory(graves);
            var left = new Stack<string>();
            var number = 0;

            void Take(string from)
            {
                // Moving a directory changes its entry "..", so it has to be writable itself.
                File.SetUnixFileMode(from, Mine);
                var to = Path.Combine(graves, number++.ToString(CultureInfo.InvariantCulture));
                Directory.Move(from, to);
                left.Push(to);
            }

            Take(directory);
            while (left.TryPop(out var next))
            {
                foreach (var entry in new DirectoryInfo(next).GetFileSystemInfos())
                {
                    if (entry is DirectoryInfo && entry.LinkTarget is null)
                    {
                        Take(entry.FullName);
                    }
                    else
                    {
                        File.Delete(entry.FullName);
                    }
                }

                Directory.Delete(next);
            }

            Directory.Delete(graves);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

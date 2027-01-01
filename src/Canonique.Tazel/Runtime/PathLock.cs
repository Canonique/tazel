// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Canonique.Tazel.Runtime;

/// <summary>Keeps two commands from writing the same directory at once, whoever runs them.</summary>
internal static class PathLock
{
    /// <summary>
    /// Waits until nobody else holds the lock that <paramref name="file"/> is, and holds it until the result is disposed. The
    /// file stays: one that is removed could be held by somebody who had opened it before.
    /// </summary>
    /// <param name="file">The file, in a directory that is there.</param>
    /// <param name="patience">How long to wait.</param>
    /// <param name="cancel">Ends the wait.</param>
    /// <exception cref="IOException">Somebody else held it for all of <paramref name="patience"/>.</exception>
    public static async Task<FileStream> TakeAsync(string file, TimeSpan patience, CancellationToken cancel)
    {
        var until = DateTime.UtcNow + patience;
        while (true)
        {
            try
            {
                return new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException error) when (error is not DirectoryNotFoundException && DateTime.UtcNow < until)
            {
                await Task.Delay(50, cancel).ConfigureAwait(false);
            }
        }
    }
}

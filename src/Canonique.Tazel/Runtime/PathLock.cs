// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Dsl.Configuration;

namespace Canonique.Tazel.Runtime;

/// <summary>Keeps two commands of one user from writing the same file or directory at once.</summary>
internal static class PathLock
{
    /// <summary>
    /// Waits until nobody else holds the lock of <paramref name="path"/>, and holds it until the result is disposed. The lock
    /// is a file in <c>$TAZEL_HOME/Locks</c>, so that nothing is left beside <paramref name="path"/>.
    /// </summary>
    /// <param name="kind">What the lock is for, the first part of its name.</param>
    /// <param name="path">What is written.</param>
    /// <param name="patience">How long to wait.</param>
    /// <param name="cancel">Ends the wait.</param>
    /// <exception cref="IOException">Somebody else held it for all of <paramref name="patience"/>.</exception>
    public static async Task<FileStream> TakeAsync(string kind, string path, TimeSpan patience, CancellationToken cancel)
    {
        var locks = Path.Combine(TazelHome.Directory(), "Locks");
        Directory.CreateDirectory(locks);
        var name = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path))))[..16];
        var file = Path.Combine(locks, $"{kind}-{name}.lock");
        var until = DateTime.UtcNow + patience;
        while (true)
        {
            try
            {
                return new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTime.UtcNow < until)
            {
                await Task.Delay(50, cancel).ConfigureAwait(false);
            }
        }
    }
}

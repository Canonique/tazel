// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Daemon;

/// <summary>
/// Says when somebody has saved files of a module and then paused. It only begins a build: what has changed the build finds out
/// by itself, so an event that is lost or that means nothing does no harm.
/// </summary>
internal sealed class SaveWatcher : IDisposable
{
    private readonly FileSystemWatcher _files;
    private readonly Timer _pause;
    private readonly TimeSpan _quiet;

    /// <summary>Watches the module at <paramref name="root"/> and calls <paramref name="saved"/> after each pause.</summary>
    /// <exception cref="IOException">The system watches no more directories for this user.</exception>
    public SaveWatcher(string root, TimeSpan quiet, Action saved)
    {
        Root = root;
        _quiet = quiet;
        _pause = new Timer(_ => saved(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _files = new FileSystemWatcher(root)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            InternalBufferSize = 64 * 1024,
        };
        _files.Changed += (_, change) => Notice(change.FullPath);
        _files.Created += (_, change) => Notice(change.FullPath);
        _files.Deleted += (_, change) => Notice(change.FullPath);
        _files.Renamed += (_, change) => Notice(change.FullPath);
        // Too many at once: some of them were surely files of the module.
        _files.Error += (_, _) => Restart();
        try
        {
            _files.EnableRaisingEvents = true;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public string Root { get; }

    /// <summary>Begins the pause again, as if a file had been saved now.</summary>
    public void Restart()
    {
        try
        {
            _pause.Change(_quiet, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // An event that came while it ended.
        }
    }

    public void Dispose()
    {
        _files.Dispose();
        _pause.Dispose();
    }

    private void Notice(string path)
    {
        if (IsOfTheUser(Path.GetRelativePath(Root, path)))
        {
            Restart();
        }
    }

    /// <summary>Whether <paramref name="path"/>, relative to the root, is not one that Tazel or Git writes.</summary>
    internal static bool IsOfTheUser(string path)
    {
        var first = path.Split(['/', '\\'])[0];
        return first is not (ModuleFiles.StateDirectory or ".git" or ".");
    }
}

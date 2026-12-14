// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;

namespace Progmasoft.Tazel.Project;

/// <summary>
/// Walks of a directory tree that never go through a link (a symbolic link, or a junction on Windows). Below
/// <c>.tazel/out</c> the <c>current</c> link of each platform and mode points to a sibling directory, so a walk that
/// followed links would see every output twice.
/// </summary>
internal static class FileTree
{
    /// <summary>
    /// The full paths of the regular files below <paramref name="directory"/> whose names match
    /// <paramref name="pattern"/> (<c>*</c> and <c>?</c>); links are neither listed nor followed.
    /// </summary>
    public static IEnumerable<string> Files(string directory, string pattern = "*")
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(pattern);
        return new FileSystemEnumerable<string>(directory, (ref FileSystemEntry entry) => entry.ToFullPath(), Options)
        {
            ShouldIncludePredicate = (ref FileSystemEntry entry) => !entry.IsDirectory && !IsLink(ref entry)
                && FileSystemName.MatchesSimpleExpression(pattern, entry.FileName, ignoreCase: false),
            ShouldRecursePredicate = (ref FileSystemEntry entry) => !IsLink(ref entry),
        };
    }

    /// <summary>
    /// Every file, directory and link below <paramref name="directory"/>; links are listed but not followed.
    /// </summary>
    public static IEnumerable<FileSystemInfo> Entries(string directory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        return new FileSystemEnumerable<FileSystemInfo>(directory, (ref FileSystemEntry entry) => entry.ToFileSystemInfo(), Options)
        {
            ShouldRecursePredicate = (ref FileSystemEntry entry) => !IsLink(ref entry),
        };
    }

    private static EnumerationOptions Options => new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.None,
        IgnoreInaccessible = false,
    };

    /// <summary>
    /// Deletes <paramref name="directory"/> and everything below it. The links below are removed first, one by one and
    /// without following them: .NET's recursive delete fails on some Windows junctions ("The parameter is incorrect"),
    /// and what a link points to is never touched.
    /// </summary>
    public static void DeleteDirectory(string directory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        var links = Entries(directory).Where(entry => entry.LinkTarget is not null).ToList();
        foreach (var link in links)
        {
            if (link is DirectoryInfo)
            {
                // Not recursive: this removes the link itself.
                Directory.Delete(link.FullName);
            }
            else
            {
                File.Delete(link.FullName);
            }
        }

        Directory.Delete(directory, recursive: true);
    }

    private static bool IsLink(ref FileSystemEntry entry) => (entry.Attributes & FileAttributes.ReparsePoint) != FileAttributes.None;
}

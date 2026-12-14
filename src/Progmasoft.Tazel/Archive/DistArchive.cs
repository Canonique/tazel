// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using LzmaNet;

namespace Progmasoft.Tazel.Archive;

/// <summary>One file placed inside a <c>tazel dist</c> archive, either copied from disk or generated in memory.</summary>
internal sealed record DistEntry(string ArchivePath, string? SourceFile, byte[]? Bytes, bool IsExecutable)
{
    public static DistEntry FromFile(string archivePath, string sourceFile, bool isExecutable) =>
        new(archivePath, sourceFile, null, isExecutable);

    public static DistEntry FromBytes(string archivePath, byte[] bytes, bool isExecutable = false) =>
        new(archivePath, null, bytes, isExecutable);
}

/// <summary>
/// Writes reproducible release archives for <c>tazel dist</c>: <c>.tar.xz</c> on POSIX platforms and <c>.zip</c> on
/// Windows, with sorted entries, normalized timestamps (<c>SOURCE_DATE_EPOCH</c> or Unix epoch), and fixed permissions.
/// </summary>
internal static class DistArchive
{
    private const UnixFileMode FileMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    private const UnixFileMode ExecutableMode = FileMode |
        UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

    private const UnixFileMode DirectoryMode = ExecutableMode | UnixFileMode.UserWrite;

    /// <summary>The minimum DOS timestamp representable in a ZIP header (1980-01-01T00:00:00Z).</summary>
    private static readonly DateTimeOffset ZipMinimumTimestamp = new(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Reads <c>SOURCE_DATE_EPOCH</c> if set to a non-negative integer Unix timestamp; otherwise returns
    /// <see cref="DateTimeOffset.UnixEpoch"/>.
    /// </summary>
    public static DateTimeOffset ResolveTimestamp(string? sourceDateEpoch = null)
    {
        var raw = sourceDateEpoch ?? Environment.GetEnvironmentVariable("SOURCE_DATE_EPOCH");
        return !string.IsNullOrWhiteSpace(raw) &&
               long.TryParse(raw.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : DateTimeOffset.UnixEpoch;
    }

    /// <summary>Writes a reproducible <c>.tar.xz</c> archive below <paramref name="baseName"/> atomically.</summary>
    public static void WriteTarXz(
        string archive, string baseName, IReadOnlyList<DistEntry> entries, DateTimeOffset timestamp)
    {
        ArgumentNullException.ThrowIfNull(archive);
        ArgumentNullException.ThrowIfNull(baseName);
        ArgumentNullException.ThrowIfNull(entries);

        var sorted = SortAndCheckUnique(entries);
        var directory = Path.GetDirectoryName(Path.GetFullPath(archive))!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".{Path.GetFileName(archive)}.{Guid.NewGuid():N}.partial");
        try
        {
            using (var output = File.Create(temporary))
            using (var xz = new XzCompressStream(output, new XzCompressOptions { Threads = 1 }, leaveOpen: false))
            using (var tar = new TarWriter(xz, TarEntryFormat.Ustar, leaveOpen: false))
            {
                var directories = DirectoriesOf(sorted);
                var items = directories
                    .Select(dir => (Path: dir, Entry: (DistEntry?)null))
                    .Concat(sorted.Select(entry => (Path: entry.ArchivePath, Entry: (DistEntry?)entry)))
                    .OrderBy(item => item.Path, StringComparer.Ordinal);

                foreach (var (path, file) in items)
                {
                    var isDirectory = file is null;
                    var fullName = path.Length == 0
                        ? $"{baseName}/"
                        : isDirectory
                            ? $"{baseName}/{path}/"
                            : $"{baseName}/{path}";
                    var tarEntry = new UstarTarEntry(
                        isDirectory ? TarEntryType.Directory : TarEntryType.RegularFile, fullName)
                    {
                        ModificationTime = timestamp,
                        Uid = 0,
                        Gid = 0,
                        UserName = "",
                        GroupName = "",
                        Mode = isDirectory ? DirectoryMode : file!.IsExecutable ? ExecutableMode : FileMode,
                    };

                    if (isDirectory)
                    {
                        tar.WriteEntry(tarEntry);
                    }
                    else if (file!.Bytes is { } bytes)
                    {
                        using var memory = new MemoryStream(bytes, writable: false);
                        tarEntry.DataStream = memory;
                        tar.WriteEntry(tarEntry);
                    }
                    else
                    {
                        using var data = File.OpenRead(file.SourceFile!);
                        tarEntry.DataStream = data;
                        tar.WriteEntry(tarEntry);
                    }
                }
            }

            File.Move(temporary, archive, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    /// <summary>Writes a reproducible <c>.zip</c> archive below <paramref name="baseName"/> atomically.</summary>
    public static void WriteZip(
        string archive, string baseName, IReadOnlyList<DistEntry> entries, DateTimeOffset timestamp)
    {
        ArgumentNullException.ThrowIfNull(archive);
        ArgumentNullException.ThrowIfNull(baseName);
        ArgumentNullException.ThrowIfNull(entries);

        var sorted = SortAndCheckUnique(entries);
        var zipTime = timestamp < ZipMinimumTimestamp ? ZipMinimumTimestamp : timestamp;
        var directory = Path.GetDirectoryName(Path.GetFullPath(archive))!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".{Path.GetFileName(archive)}.{Guid.NewGuid():N}.partial");
        try
        {
            using (var output = File.Create(temporary))
            using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: false))
            {
                foreach (var file in sorted)
                {
                    var entry = zip.CreateEntry($"{baseName}/{file.ArchivePath}", CompressionLevel.Optimal);
                    entry.LastWriteTime = zipTime;
                    entry.ExternalAttributes = (int)(file.IsExecutable ? ExecutableMode : FileMode) << 16;
                    using var target = entry.Open();
                    if (file.Bytes is { } bytes)
                    {
                        target.Write(bytes, 0, bytes.Length);
                    }
                    else
                    {
                        using var source = File.OpenRead(file.SourceFile!);
                        source.CopyTo(target);
                    }
                }
            }

            File.Move(temporary, archive, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    private static List<DistEntry> SortAndCheckUnique(IReadOnlyList<DistEntry> entries)
    {
        var sorted = entries.OrderBy(e => e.ArchivePath, StringComparer.Ordinal).ToList();
        for (var i = 1; i < sorted.Count; i++)
        {
            if (string.Equals(sorted[i - 1].ArchivePath, sorted[i].ArchivePath, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"duplicate path '{sorted[i].ArchivePath}' in distribution archive");
            }
        }

        return sorted;
    }

    private static SortedSet<string> DirectoriesOf(IReadOnlyList<DistEntry> entries)
    {
        var directories = new SortedSet<string>(StringComparer.Ordinal) { "" };
        foreach (var entry in entries)
        {
            var parts = entry.ArchivePath.Split('/');
            for (var depth = 1; depth < parts.Length; depth++)
            {
                directories.Add(string.Join('/', parts.Take(depth)));
            }
        }

        return directories;
    }
}

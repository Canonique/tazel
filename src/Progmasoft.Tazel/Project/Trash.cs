// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Progmasoft.Tazel.Dsl.Configuration;

namespace Progmasoft.Tazel.Project;

/// <summary>
/// The Trash of <c>.tazel/</c> directories: <c>tazel clean --expunge</c> moves a module's <c>.tazel/</c> to
/// <c>$TAZEL_HOME/Projects/&lt;key&gt;/Trash/.tazel-&lt;fingerprint&gt;</c> instead of deleting it, and
/// <c>tazel trash</c> lists, measures, restores and empties what is there.
/// </summary>
/// <remarks>
/// The fingerprint is the SHA-256 of a canonical description of the directory's contents (relative paths in ordinal
/// order, each file's length and SHA-256, each symbolic link's target), so the same contents always get the same name.
/// An entry is never overwritten. A move across file systems copies, checks the copy's fingerprint, renames it into
/// place, and only then deletes the source.
/// </remarks>
public static class Trash
{
    /// <summary>The prefix of an entry's directory name.</summary>
    public static string EntryPrefix { get; } = ".tazel-";

    /// <summary>The suffix of the file beside an entry that records when and from where it came.</summary>
    public static string InfoSuffix { get; } = ".info.json";

    /// <summary>The shortest prefix of a fingerprint that <see cref="Find"/> accepts.</summary>
    public static int MinimumPrefix { get; } = 8;

    /// <summary>One entry of a Trash.</summary>
    /// <param name="Fingerprint">The 64 hexadecimal digits of the contents' SHA-256.</param>
    /// <param name="Location">The entry's directory.</param>
    /// <param name="ModuleRoot">The canonical root of the module it came from.</param>
    /// <param name="MovedAt">When it was moved in, in UTC.</param>
    /// <param name="Bytes">The total size of its files.</param>
    public sealed record Entry(string Fingerprint, string Location, string ModuleRoot, DateTimeOffset MovedAt, long Bytes);

    /// <summary>
    /// Moves <paramref name="state"/>, the <c>.tazel/</c> of the module rooted at <paramref name="moduleRoot"/>, into the
    /// module's Trash and returns the new entry. Refuses, leaving the source as it is, when an entry with the same
    /// fingerprint exists.
    /// </summary>
    public static Entry MoveIn(string moduleRoot, string state)
    {
        ArgumentNullException.ThrowIfNull(moduleRoot);
        ArgumentNullException.ThrowIfNull(state);
        var trash = Path.Combine(ProjectKey.Directory(moduleRoot, create: true), "Trash");
        Directory.CreateDirectory(trash);
        var fingerprint = FingerprintOf(state);
        var destination = Path.Combine(trash, EntryPrefix + fingerprint);
        if (Directory.Exists(destination) || File.Exists(destination))
        {
            throw new TrashException(
                $"{destination} already holds the same contents; nothing was moved, and {state} is unchanged. " +
                $"Empty it first with tazel trash empty, or remove {state} yourself");
        }

        var bytes = Size(state);
        Move(state, destination, fingerprint);
        var info = new TrashInfo(ConfigurationResolver.Canonical(moduleRoot), DateTimeOffset.UtcNow, bytes);
        WriteInfo(destination, info);
        return new Entry(fingerprint, destination, info.ModuleRoot, info.MovedAt, bytes);
    }

    /// <summary>Every entry of every project under <c>$TAZEL_HOME/Projects/</c>, newest first.</summary>
    public static IReadOnlyList<Entry> List()
    {
        var projects = Path.Combine(TazelHome.Directory(), "Projects");
        if (!Directory.Exists(projects))
        {
            return [];
        }

        var entries = new List<Entry>();
        foreach (var trash in Directory.EnumerateDirectories(projects).Select(project => Path.Combine(project, "Trash")))
        {
            if (!Directory.Exists(trash))
            {
                continue;
            }

            foreach (var directory in Directory.EnumerateDirectories(trash, EntryPrefix + "*"))
            {
                var name = Path.GetFileName(directory);
                if (name.EndsWith(".partial", StringComparison.Ordinal))
                {
                    continue;
                }

                entries.Add(ReadEntry(directory, name[EntryPrefix.Length..]));
            }
        }

        return [.. entries.OrderByDescending(entry => entry.MovedAt).ThenBy(entry => entry.Fingerprint, StringComparer.Ordinal)];
    }

    /// <summary>The entry whose fingerprint is or starts with <paramref name="prefix"/> (at least 8 digits).</summary>
    public static Entry Find(string prefix)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        if (prefix.Length < MinimumPrefix || !prefix.All(Uri.IsHexDigit))
        {
            throw new TrashException(
                $"'{prefix}' is not a fingerprint: give at least {MinimumPrefix} hexadecimal digits, as tazel trash list shows them");
        }

        var matches = List().Where(entry => entry.Fingerprint.StartsWith(prefix.ToLowerInvariant(), StringComparison.Ordinal)).ToList();
        return matches.Count switch
        {
            1 => matches[0],
            0 => throw new TrashException($"no Trash entry starts with {prefix}; tazel trash list shows them"),
            _ => throw new TrashException(
                $"{matches.Count} Trash entries start with {prefix}; give more digits: " +
                string.Join(", ", matches.Select(entry => entry.Fingerprint[..12]))),
        };
    }

    /// <summary>
    /// Moves <paramref name="entry"/> back to the <c>.tazel/</c> of the module it came from. Refused while that
    /// <c>.tazel/</c> exists or the module is gone.
    /// </summary>
    public static string Restore(Entry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!Directory.Exists(entry.ModuleRoot))
        {
            throw new TrashException($"{entry.ModuleRoot}, where this entry came from, no longer exists; nothing was restored");
        }

        var state = Path.Combine(entry.ModuleRoot, ModuleFiles.StateDirectory);
        if (Directory.Exists(state) || File.Exists(state))
        {
            throw new TrashException(
                $"{state} exists; nothing was restored. Move it to Trash first with tazel clean --expunge");
        }

        Move(entry.Location, state, entry.Fingerprint);
        File.Delete(InfoPath(entry.Location));
        return state;
    }

    /// <summary>
    /// Removes the entries moved in at least <paramref name="olderThan"/> ago (every entry when it is null) and returns
    /// them; with <paramref name="dryRun"/>, only returns them.
    /// </summary>
    public static IReadOnlyList<Entry> Empty(TimeSpan? olderThan, bool dryRun)
    {
        var now = DateTimeOffset.UtcNow;
        var chosen = List().Where(entry => olderThan is null || now - entry.MovedAt >= olderThan).ToList();
        if (!dryRun)
        {
            foreach (var entry in chosen)
            {
                FileTree.DeleteDirectory(entry.Location);
                File.Delete(InfoPath(entry.Location));
            }
        }

        return chosen;
    }

    /// <summary>The file in <c>$TAZEL_HOME</c> whose time records the last automatic GC; it is also its lock.</summary>
    public static string CollectStamp { get; } = "trash-gc.stamp";

    /// <summary>
    /// The automatic GC: unless it ran less than <paramref name="interval"/> ago, or another Tazel holds its lock,
    /// removes the entries older than <paramref name="maxAge"/>, then the oldest while the Trash holds more than
    /// <paramref name="maxBytes"/>. Returns what it removed.
    /// </summary>
    public static IReadOnlyList<Entry> Collect(TimeSpan maxAge, long maxBytes, TimeSpan interval)
    {
        var home = TazelHome.Directory();
        if (!Directory.Exists(Path.Combine(home, "Projects")))
        {
            return [];
        }

        var stamp = Path.Combine(home, CollectStamp);
        if (File.Exists(stamp) && DateTime.UtcNow - File.GetLastWriteTimeUtc(stamp) < interval)
        {
            return [];
        }

        using var gate = TryOpenCollectGate(stamp);
        if (gate is null)
        {
            return [];
        }

        {
            var now = DateTimeOffset.UtcNow;
            var entries = List();
            var removed = entries.Where(entry => now - entry.MovedAt > maxAge).ToList();
            var left = entries.Except(removed).OrderBy(entry => entry.MovedAt).ToList();
            var total = left.Sum(entry => entry.Bytes);
            foreach (var entry in left)
            {
                if (total <= maxBytes)
                {
                    break;
                }

                removed.Add(entry);
                total -= entry.Bytes;
            }

            foreach (var entry in removed)
            {
                FileTree.DeleteDirectory(entry.Location);
                File.Delete(InfoPath(entry.Location));
            }

            // Written through the locked handle itself, which also moves the file's time to now: no second handle,
            // which Windows would refuse while this one holds the file.
            var when = Encoding.UTF8.GetBytes(DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture) + "\n");
            gate.SetLength(0);
            gate.Write(when);
            gate.Flush(flushToDisk: true);
            return removed;
        }
    }

    private static FileStream? TryOpenCollectGate(string stamp)
    {
        try
        {
            return new FileStream(stamp, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>The fingerprint of a directory's contents: 64 lowercase hexadecimal digits.</summary>
    public static string FingerprintOf(string directory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var root = new DirectoryInfo(directory);
        foreach (var item in FileTree.Entries(directory).OrderBy(item => Relative(root, item), StringComparer.Ordinal))
        {
            var relative = Relative(root, item);
            if (item.LinkTarget is { } target)
            {
                Append(hash, $"L\0{relative}\0{target}\n");
            }
            else if (item is DirectoryInfo)
            {
                Append(hash, $"D\0{relative}\n");
            }
            else
            {
                var file = (FileInfo)item;
                using var stream = file.OpenRead();
                var content = Convert.ToHexStringLower(SHA256.HashData(stream));
                Append(hash, $"F\0{relative}\0{file.Length.ToString(CultureInfo.InvariantCulture)}\0{content}\n");
            }
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>The total size of the files below <paramref name="directory"/>, symbolic links not followed.</summary>
    public static long Size(string directory) => FileTree.Files(directory).Sum(file => new FileInfo(file).Length);

    /// <summary>
    /// Moves <paramref name="source"/> to <paramref name="destination"/>: a rename on one file system; across file
    /// systems a copy to <c>&lt;destination&gt;.partial</c>, a check of its fingerprint, a rename, then the deletion of
    /// the source.
    /// </summary>
    internal static void Move(string source, string destination, string fingerprint, bool forceCopy = false)
    {
        if (!forceCopy)
        {
            try
            {
                Directory.Move(source, destination);
                return;
            }
            catch (IOException) when (Directory.Exists(source) && !Directory.Exists(destination))
            {
                // Another file system: copy and check below.
            }
        }

        var partial = destination + ".partial";
        if (Directory.Exists(partial))
        {
            FileTree.DeleteDirectory(partial);
        }

        CopyTree(source, partial);
        var copied = FingerprintOf(partial);
        if (copied != fingerprint)
        {
            FileTree.DeleteDirectory(partial);
            throw new TrashException(
                $"the copy of {source} differs from it ({copied[..12]} against {fingerprint[..12]}); nothing was moved");
        }

        Directory.Move(partial, destination);
        FileTree.DeleteDirectory(source);
    }

    private static void CopyTree(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var item in new DirectoryInfo(source).EnumerateFileSystemInfos())
        {
            var target = Path.Combine(destination, item.Name);
            if (item.LinkTarget is { } link)
            {
                if (item is DirectoryInfo)
                {
                    Directory.CreateSymbolicLink(target, link);
                }
                else
                {
                    File.CreateSymbolicLink(target, link);
                }
            }
            else if (item is DirectoryInfo)
            {
                CopyTree(item.FullName, target);
            }
            else
            {
                FileClone.Copy(item.FullName, target);
            }
        }
    }

    private static Entry ReadEntry(string directory, string fingerprint)
    {
        var path = InfoPath(directory);
        TrashInfo? info = null;
        if (File.Exists(path))
        {
            try
            {
                info = JsonSerializer.Deserialize(File.ReadAllText(path), TrashJsonContext.Default.TrashInfo);
            }
            catch (JsonException)
            {
                info = null;
            }
        }

        // Without its record the entry is still listed, dated by its directory and measured on the spot.
        info ??= new TrashInfo("(unknown)", new DateTimeOffset(Directory.GetLastWriteTimeUtc(directory), TimeSpan.Zero), Size(directory));
        return new Entry(fingerprint, directory, info.ModuleRoot, info.MovedAt, info.Bytes);
    }

    private static void WriteInfo(string entryDirectory, TrashInfo info)
    {
        var path = InfoPath(entryDirectory);
        var partial = path + ".partial";
        File.WriteAllText(partial, JsonSerializer.Serialize(info, TrashJsonContext.Default.TrashInfo));
        File.Move(partial, path, overwrite: true);
    }

    private static string InfoPath(string entryDirectory) => entryDirectory + InfoSuffix;

    private static string Relative(DirectoryInfo root, FileSystemInfo item) =>
        Path.GetRelativePath(root.FullName, item.FullName).Replace('\\', '/');

    private static void Append(IncrementalHash hash, string text) => hash.AppendData(Encoding.UTF8.GetBytes(text));

}

/// <summary>The record beside a Trash entry: where it came from, when, and how large it is.</summary>
internal sealed record TrashInfo(string ModuleRoot, DateTimeOffset MovedAt, long Bytes);

[System.Text.Json.Serialization.JsonSerializable(typeof(TrashInfo))]
internal sealed partial class TrashJsonContext : System.Text.Json.Serialization.JsonSerializerContext
{
}

/// <summary>A Trash operation that was refused; nothing was changed.</summary>
public sealed class TrashException(string message) : Exception(message);

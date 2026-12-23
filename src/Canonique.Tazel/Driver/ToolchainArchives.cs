// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using LzmaNet;
using Canonique.Tazel.Dsl.Build.Toolchain.Prelude;
using Canonique.Tazel.Dsl.Configuration;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Driver;

/// <summary>
/// The global store of toolchain archives, <c>$TAZEL_HOME/Toolchains/&lt;sha256&gt;/</c>: each archive downloaded
/// once, checked against its SHA-256 before anything of it is unpacked, unpacked safely (no path leaves the archive's
/// top directory, symbolic links only to targets inside it), and published whole with a marker, so a half-written
/// toolchain is never used.
/// </summary>
internal static class ToolchainArchives
{
    /// <summary>The most an archive may hold, unpacked.</summary>
    public const long MaxUnpackedBytes = 8L << 30;

    private const int MaxEntries = 200_000;
    private const string Marker = ".tazel-complete";

    /// <summary>How long a download may take.</summary>
    public static TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>Whether <paramref name="text"/> names a file or directory of a toolchain archive.</summary>
    public static bool IsReference(string? text) => ToolchainArchiveReference.Parse(text) is not null;

    /// <summary>
    /// The full path of what <paramref name="reference"/> names, fetching its archive into the store when it is not
    /// there yet; <paramref name="place"/> names the toolchain in messages.
    /// </summary>
    /// <exception cref="ProjectException">The archive cannot be fetched, is not its SHA-256, or lacks the path.</exception>
    public static string Resolve(string reference, string place)
    {
        var (sha256, path, url) = ToolchainArchiveReference.Parse(reference)
            ?? throw new ProjectException($"{place}: '{reference}' does not name a toolchain archive");
        var top = Ensure(sha256, url, place);
        var full = path.Length == 0 ? top : Path.GetFullPath(Path.Combine(top, path));
        if (!File.Exists(full) && !Directory.Exists(full))
        {
            throw new ProjectException($"{place}: the toolchain archive {url} has no {path}");
        }

        return full;
    }

    /// <summary>The top directory of the archive <paramref name="sha256"/>, fetched from <paramref name="url"/> if needed.</summary>
    public static string Ensure(string sha256, string url, string place)
    {
        // Resolve has checked it; it names a directory of the store, so it is checked here too, whoever asks.
        if (!ToolchainArchiveReference.IsSha256(sha256))
        {
            throw new ProjectException($"{place}: '{sha256}' is not the SHA-256 of a toolchain archive");
        }

        var store = Path.Combine(TazelHome.Directory(), "Toolchains");
        var destination = Path.Combine(store, Path.GetFileName(sha256));
        if (TopOf(destination) is { } done)
        {
            return done;
        }

        Directory.CreateDirectory(store);
        // One process fetches an archive at a time; the others wait, then find it done.
        using var gate = Acquire(Path.Combine(store, sha256 + ".lock"));
        if (TopOf(destination) is { } meanwhile)
        {
            return meanwhile;
        }

        var download = Path.Combine(store, $".{sha256}.{Guid.NewGuid():N}.download");
        try
        {
            var actual = Download(url, download, place);
            if (actual != sha256)
            {
                throw new ProjectException(
                    $"{place}: the toolchain archive {url} has the SHA-256 {actual}, not {sha256}; nothing of it was unpacked");
            }

            if (Directory.Exists(destination))
            {
                Directory.Delete(destination, recursive: true);
            }

            var top = Unpack(download, destination, url, place);
            File.WriteAllText(Path.Combine(destination, Marker), Path.GetFileName(top));
            return top;
        }
        finally
        {
            File.Delete(download);
        }
    }

    // The top directory the marker names, or null when there is no whole toolchain: a marker that names anything but a
    // directory of destination is not Tazel's, and the archive is fetched and checked again.
    private static string? TopOf(string destination)
    {
        var marker = Path.Combine(destination, Marker);
        if (!File.Exists(marker))
        {
            return null;
        }

        var name = File.ReadAllText(marker).Trim();
        if (name.Length == 0 || name == "." || name == ".." || name != Path.GetFileName(name))
        {
            return null;
        }

        // Unpacking makes a directory of the store; a link in its place leads to files nobody checked.
        var top = new DirectoryInfo(Path.Combine(destination, name));
        return top.Exists && top.LinkTarget is null ? top.FullName : null;
    }

    private static FileStream Acquire(string file)
    {
        for (var attempt = 0; attempt < 600; attempt++)
        {
            try
            {
                return new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (IOException)
            {
                Thread.Sleep(500);
            }
        }

        throw new ProjectException($"another Tazel has been fetching {Path.GetFileNameWithoutExtension(file)} for five minutes");
    }

    private static string Download(string url, string file, string place)
    {
        using var client = new HttpClient { Timeout = Timeout };
        try
        {
            using var response = client.GetAsync(new Uri(url), HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
            if (!response.IsSuccessStatusCode)
            {
                throw new ProjectException($"{place}: fetching the toolchain archive {url} answered {(int)response.StatusCode}");
            }

            using var source = response.Content.ReadAsStream();
            using var output = File.Create(file);
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            CopyBounded(source, output, MaxUnpackedBytes, $"{place}: {url} exceeds {MaxUnpackedBytes} bytes", hasher);
            return Convert.ToHexStringLower(hasher.GetHashAndReset());
        }
        catch (HttpRequestException error)
        {
            throw new ProjectException($"{place}: the toolchain archive {url} could not be fetched: {error.Message}", error);
        }
        catch (TaskCanceledException error)
        {
            throw new ProjectException($"{place}: fetching the toolchain archive {url} took longer than {Timeout}", error);
        }
    }

    private static string Unpack(string archive, string destination, string url, string place)
    {
        var work = destination + $".{Guid.NewGuid():N}.unpack";
        Directory.CreateDirectory(work);
        try
        {
            var top = url.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                ? UnpackZip(archive, work, url, place)
                : UnpackTar(archive, work, url, place);
            Directory.Move(work, destination);
            return Path.Combine(destination, top);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or FormatException)
        {
            throw new ProjectException($"{place}: the toolchain archive {url} could not be unpacked: {error.Message}", error);
        }
        finally
        {
            if (Directory.Exists(work))
            {
                Directory.Delete(work, recursive: true);
            }
        }
    }

    private static string UnpackTar(string archive, string work, string url, string place)
    {
        using var input = File.OpenRead(archive);
        using Stream decompressed = url.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) || url.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase)
            ? new GZipStream(input, CompressionMode.Decompress)
            : new XzDecompressStream(input, new XzDecompressOptions(), leaveOpen: false);
        using var tar = new TarReader(decompressed);
        string? top = null;
        long total = 0;
        var entries = 0;
        var pendingLinks = new List<(string LinkName, string Target, string EntryName)>();
        while (tar.GetNextEntry() is { } entry)
        {
            var parts = PartsOf(entry.Name, url, place);
            top ??= parts[0];
            if (parts[0] != top)
            {
                throw new ProjectException($"{place}: {url}: '{entry.Name}' is not below {top}/");
            }

            if (++entries > MaxEntries || entry.Length < 0 || entry.Length > MaxUnpackedBytes - total)
            {
                throw new ProjectException($"{place}: {url} holds more than {MaxEntries} entries or {MaxUnpackedBytes} bytes");
            }

            var target = SafeTarget(work, parts, entry.Name, url, place);
            switch (entry.EntryType)
            {
                case TarEntryType.Directory:
                    Directory.CreateDirectory(target);
                    break;
                case TarEntryType.RegularFile or TarEntryType.V7RegularFile:
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    total += ExtractTarFileBounded(entry, target, MaxUnpackedBytes - total, $"{place}: {url} holds more than {MaxEntries} entries or {MaxUnpackedBytes} bytes");
                    break;
                case TarEntryType.SymbolicLink:
                    pendingLinks.Add((entry.LinkName, target, entry.Name));
                    break;
                default:
                    throw new ProjectException($"{place}: {url}: '{entry.Name}' is a {entry.EntryType}, which a toolchain archive may not hold");
            }
        }

        if (top is null)
        {
            throw new ProjectException($"{place}: the toolchain archive {url} is empty");
        }

        foreach (var (linkName, target, entryName) in pendingLinks)
        {
            Link(linkName, target, entryName, work, top, url, place);
        }

        return top;
    }

    private static string UnpackZip(string archive, string work, string url, string place)
    {
        using var zip = ZipFile.OpenRead(archive);
        string? top = null;
        long total = 0;
        if (zip.Entries.Count > MaxEntries)
        {
            throw new ProjectException($"{place}: {url} holds more than {MaxEntries} entries");
        }

        foreach (var entry in zip.Entries)
        {
            var parts = PartsOf(entry.FullName, url, place);
            top ??= parts[0];
            if (parts[0] != top)
            {
                throw new ProjectException($"{place}: {url}: '{entry.FullName}' is not below {top}/");
            }

            if (entry.Length < 0 || entry.Length > MaxUnpackedBytes - total)
            {
                throw new ProjectException($"{place}: {url} unpacks to more than {MaxUnpackedBytes} bytes");
            }

            var target = SafeTarget(work, parts, entry.FullName, url, place);
            if (entry.FullName.EndsWith('/'))
            {
                Directory.CreateDirectory(target);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var source = entry.Open();
            using var destination = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            total += CopyBounded(source, destination, MaxUnpackedBytes - total, $"{place}: {url} unpacks to more than {MaxUnpackedBytes} bytes", null);
        }

        return top ?? throw new ProjectException($"{place}: the toolchain archive {url} is empty");
    }

    internal static long CopyBounded(Stream source, Stream destination, long maxBytes, string limitMessage, IncrementalHash? hasher)
    {
        var buffer = new byte[81920];
        long written = 0;
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (read > maxBytes - written)
            {
                throw new ProjectException(limitMessage);
            }

            hasher?.AppendData(buffer, 0, read);
            destination.Write(buffer, 0, read);
            written += read;
        }

        return written;
    }

    private static long ExtractTarFileBounded(TarEntry entry, string target, long maxBytes, string limitMessage)
    {
        long written;
        using (var destination = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            written = entry.DataStream is null
                ? 0
                : CopyBounded(entry.DataStream, destination, maxBytes, limitMessage, null);
        }

        if (!OperatingSystem.IsWindows() && entry.Mode != UnixFileMode.None)
        {
            File.SetUnixFileMode(target, entry.Mode);
        }

        return written;
    }

    private static string SafeTarget(string work, string[] parts, string entryName, string url, string place)
    {
        var workFull = Path.GetFullPath(work);
        var workPrefix = workFull.EndsWith(Path.DirectorySeparatorChar) ? workFull : workFull + Path.DirectorySeparatorChar;
        var target = Path.GetFullPath(Path.Combine(workFull, Path.Combine(parts)));
        if (!target.StartsWith(workPrefix, StringComparison.Ordinal))
        {
            throw new ProjectException($"{place}: {url}: '{entryName}' escapes the archive root");
        }

        return target;
    }

    // A symbolic link is kept only when neither its parent chain nor its resolved target escapes the archive's top directory.
    private static void Link(string linkName, string target, string entryName, string work, string top, string url, string place)
    {
        var topFull = Path.GetFullPath(Path.Combine(work, top));
        var root = topFull.EndsWith(Path.DirectorySeparatorChar) ? topFull : topFull + Path.DirectorySeparatorChar;
        var parent = Path.GetDirectoryName(target)!;
        EnsureNoSymlinkAncestor(parent, topFull, entryName, url, place);

        var resolved = Path.GetFullPath(Path.Combine(parent, linkName));
        if (Path.IsPathRooted(linkName) || linkName.Contains(':', StringComparison.Ordinal) ||
            !resolved.StartsWith(root, StringComparison.Ordinal))
        {
            throw new ProjectException($"{place}: {url}: a symbolic link points to '{linkName}', outside the archive");
        }

        Directory.CreateDirectory(parent);
        // Windows has two kinds of links, and one to a directory leads nowhere when it is made as one to a file.
        var link = Directory.Exists(resolved)
            ? Directory.CreateSymbolicLink(target, linkName)
            : File.CreateSymbolicLink(target, linkName);
        if (link.ResolveLinkTarget(returnFinalTarget: true) is { } finalTarget)
        {
            var finalFull = Path.GetFullPath(finalTarget.FullName);
            if (!finalFull.Equals(topFull, StringComparison.Ordinal) && !finalFull.StartsWith(root, StringComparison.Ordinal))
            {
                link.Delete();
                throw new ProjectException($"{place}: {url}: a symbolic link resolves to '{linkName}', outside the archive");
            }
        }
    }

    private static void EnsureNoSymlinkAncestor(string directory, string stopAt, string entryName, string url, string place)
    {
        var current = Path.GetFullPath(directory);
        var stopFull = Path.GetFullPath(stopAt);
        while (current.Length > stopFull.Length)
        {
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (info.LinkTarget is not null)
            {
                throw new ProjectException($"{place}: {url}: '{entryName}' traverses a symbolic link");
            }

            current = Path.GetDirectoryName(current) ?? string.Empty;
        }
    }

    private static string[] PartsOf(string name, string url, string place)
    {
        var trimmed = name.TrimEnd('/');
        var parts = trimmed.Split('/');
        return trimmed.Length == 0 || trimmed.StartsWith('/') || trimmed.Contains('\\', StringComparison.Ordinal) ||
            trimmed.Contains(':', StringComparison.Ordinal) || parts.Any(part => part is "" or "." or "..")
            ? throw new ProjectException($"{place}: {url}: '{name}' is not a path inside the archive")
            : parts;
    }
}

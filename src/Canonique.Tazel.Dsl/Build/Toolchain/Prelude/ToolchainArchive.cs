// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Linq;

namespace Canonique.Tazel.Dsl.Build.Toolchain.Prelude;

/// <summary>
/// Binary toolchains Tazel fetches itself (Platforms.md §3, Resolution.md §9): an archive pinned by its SHA-256, never
/// a module. <c>Toolchain.Archive(url, sha256).File("bin/zig")</c> names a program inside it wherever a toolchain takes
/// a program, and <c>.Directory("sysroot")</c> a directory wherever it takes one.
/// </summary>
public static class Toolchain
{
    /// <summary>
    /// The archive at <paramref name="url"/> (<c>https://</c>; a <c>.tar.xz</c>, <c>.tar.gz</c> or <c>.zip</c>), whose
    /// SHA-256 is <paramref name="sha256"/>. Tazel downloads it once into its global store and checks it there.
    /// </summary>
    public static ToolchainArchive Archive(string url, string sha256)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(sha256);
        if (ToolchainArchiveReference.AddressOf(url) is not { } address)
        {
            throw new DslException($"Toolchain.Archive takes an https:// address, not '{url}'");
        }

        if (!ToolchainArchiveReference.IsSha256(sha256))
        {
            throw new DslException($"Toolchain.Archive takes the SHA-256 of the archive as 64 lower-case hexadecimal digits, not '{sha256}'");
        }

        return new ToolchainArchive(address.AbsoluteUri, sha256);
    }
}

/// <summary>An archive of a binary toolchain, pinned by its SHA-256.</summary>
public sealed class ToolchainArchive
{
    internal ToolchainArchive(string url, string sha256)
    {
        Url = url;
        Sha256 = sha256;
    }

    /// <summary>Where the archive is downloaded from.</summary>
    public string Url { get; }

    /// <summary>The SHA-256 of the archive.</summary>
    public string Sha256 { get; }

    /// <summary>
    /// The file <paramref name="path"/> below the top directory of the archive, such as <c>bin/clang</c>, as a value a
    /// toolchain's <c>Tools</c> take.
    /// </summary>
    public string File(string path) => ToolchainArchiveReference.Format(this, Checked(path, allowEmpty: false));

    /// <summary>The directory <paramref name="path"/> below the top directory of the archive, for <c>Sysroot</c>; empty for the top.</summary>
    public string Directory(string path = "") => ToolchainArchiveReference.Format(this, Checked(path, allowEmpty: true));

    private static string Checked(string path, bool allowEmpty)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (ToolchainArchiveReference.IsArchivePath(path, allowEmpty))
        {
            return path;
        }

        throw new DslException($"'{path}' is not a path inside a toolchain archive: relative, with /, without . or ..");
    }
}

/// <summary>
/// How a file of a toolchain archive travels as a string through the settings of a toolchain:
/// <c>tazel-toolchain:&lt;sha256&gt;:&lt;path&gt;:&lt;url&gt;</c>. A path never holds a colon; the URL comes last.
/// </summary>
internal static class ToolchainArchiveReference
{
    public const string Scheme = "tazel-toolchain:";

    public static string Format(ToolchainArchive archive, string path) => $"{Scheme}{archive.Sha256}:{path}:{archive.Url}";

    /// <summary>The parts of <paramref name="text"/>, or null when it is not a reference.</summary>
    public static (string Sha256, string Path, string Url)? Parse(string? text)
    {
        if (text is null || !text.StartsWith(Scheme, StringComparison.Ordinal))
        {
            return null;
        }

        // A reference may be written by hand in a project file, not only by Toolchain.Archive, so every part is checked
        // again here: the SHA-256 and the path become file names in the store.
        var rest = text[Scheme.Length..];
        var first = rest.IndexOf(':', StringComparison.Ordinal);
        var second = first < 0 ? -1 : rest.IndexOf(':', first + 1);
        if (first != 64 || second <= first)
        {
            return null;
        }

        var (sha256, path, url) = (rest[..first], rest[(first + 1)..second], rest[(second + 1)..]);
        return IsSha256(sha256) && IsArchivePath(path, allowEmpty: true) && AddressOf(url) is not null ? (sha256, path, url) : null;
    }

    /// <summary>Whether <paramref name="text"/> is a SHA-256 as 64 lower-case hexadecimal digits.</summary>
    public static bool IsSha256(string text) => text.Length == 64 && text.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>Whether <paramref name="path"/> is relative, with /, without empty parts, ., .., backslashes or colons.</summary>
    public static bool IsArchivePath(string path, bool allowEmpty) =>
        path.Length == 0
            ? allowEmpty
            : !path.StartsWith('/') && !path.Contains('\\', StringComparison.Ordinal) && !path.Contains(':', StringComparison.Ordinal) &&
              path.Split('/').All(part => part is { Length: > 0 } and not "." and not "..");

    /// <summary>The address of <paramref name="url"/> when it is https://, or http:// on loopback; else null.</summary>
    public static Uri? AddressOf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var address) &&
        (address.Scheme == Uri.UriSchemeHttps || (address.Scheme == Uri.UriSchemeHttp && address.IsLoopback))
            ? address
            : null;
}

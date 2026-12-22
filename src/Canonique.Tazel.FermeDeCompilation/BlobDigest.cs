// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Linq;

namespace Canonique.Tazel.FermeDeCompilation;

/// <summary>
/// The name of a blob: the SHA-256 of its bytes, as 64 lower-case hexadecimal digits, and how many they are. Only
/// <see cref="TryCreate"/> makes one, so a digest is safe to name a file with.
/// </summary>
internal readonly record struct BlobDigest
{
    private BlobDigest(string hash, long size)
    {
        Hash = hash;
        Size = size;
    }

    /// <summary>The SHA-256.</summary>
    public string Hash { get; }

    /// <summary>The number of bytes.</summary>
    public long Size { get; }

    /// <summary>
    /// The blob of no bytes. Every store has it without anybody uploading it: clients of the Remote Execution API need not
    /// send it.
    /// </summary>
    public static BlobDigest Empty { get; } = new("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", 0);

    /// <summary>The digest of <paramref name="hash"/> and <paramref name="size"/>, or false when they cannot be one.</summary>
    public static bool TryCreate(string? hash, long size, out BlobDigest digest)
    {
        var valid = IsHash(hash) && size >= 0;
        digest = valid ? new BlobDigest(hash!, size) : default;
        return valid;
    }

    /// <summary>Whether <paramref name="text"/> is a SHA-256 as this type writes it.</summary>
    public static bool IsHash(string? text) => text is { Length: 64 } && text.All(char.IsAsciiHexDigitLower);

    /// <inheritdoc/>
    public override string ToString() => $"{Hash}/{Size}";
}

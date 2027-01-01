// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.IO;

namespace Canonique.Tazel.INI;

/// <summary>Typed value parsers shared by Tazel's INI-syntax configuration files.</summary>
internal static class IniValues
{
    private const long KiB = 1024L;
    private const long MiB = 1024L * KiB;
    private const long GiB = 1024L * MiB;
    private const long TiB = 1024L * GiB;

    /// <summary>
    /// Parses a case-sensitive boolean (<c>True</c> or <c>False</c> only).
    /// </summary>
    public static bool ParseBoolean(IniValue value, string file, string keyName)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(keyName);

        return value.Text switch
        {
            "True" => true,
            "False" => false,
            _ => throw new IniException(
                file,
                value.Line,
                value.Column,
                value.RawLength,
                $"{keyName} must be True or False, not '{value.Text}'",
                $"write {keyName}=True or {keyName}=False (case-sensitive)"),
        };
    }

    /// <summary>Parses a base-10 integer within [<paramref name="min"/>, <paramref name="max"/>].</summary>
    public static int ParseInt(IniValue value, string file, string keyName, int min, int max)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(keyName);

        if (!int.TryParse(value.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ||
            parsed < min || parsed > max)
        {
            throw new IniException(
                file,
                value.Line,
                value.Column,
                value.RawLength,
                $"{keyName} must be an integer from {min} to {max}, not '{value.Text}'",
                $"write an integer between {min} and {max}");
        }

        return parsed;
    }

    /// <summary>
    /// Parses a non-negative binary size in bytes. An unsuffixed number is in bytes; suffixes are
    /// <c>B</c> (bytes), <c>K</c> (KiB), <c>M</c> (MiB), <c>G</c> (GiB), and <c>T</c> (TiB), case-insensitive.
    /// </summary>
    public static long ParseSizeBytes(
        IniValue value,
        string file,
        string keyName,
        long minBytes = 0,
        long maxBytes = long.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(keyName);

        var text = value.Text;
        if (text.Length == 0)
        {
            throw InvalidSize(value, file, keyName);
        }

        var last = text[^1];
        var (digits, multiplier) = char.ToUpperInvariant(last) switch
        {
            'B' => (text[..^1], 1L),
            'K' => (text[..^1], KiB),
            'M' => (text[..^1], MiB),
            'G' => (text[..^1], GiB),
            'T' => (text[..^1], TiB),
            >= '0' and <= '9' => (text, 1L),
            _ => throw InvalidSize(value, file, keyName),
        };

        if (digits.Length == 0 || !long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
        {
            throw InvalidSize(value, file, keyName);
        }

        long bytes;
        try
        {
            bytes = checked(number * multiplier);
        }
        catch (OverflowException)
        {
            throw new IniException(
                file,
                value.Line,
                value.Column,
                value.RawLength,
                $"{keyName} size '{text}' overflows 64-bit byte range",
                "use a smaller size value");
        }

        if (bytes < minBytes || bytes > maxBytes)
        {
            throw new IniException(
                file,
                value.Line,
                value.Column,
                value.RawLength,
                $"{keyName} size '{text}' is out of range",
                $"use a size between {FormatSize(minBytes)} and {FormatSize(maxBytes)}");
        }

        return bytes;
    }

    /// <summary>Formats a byte count using the largest exact binary suffix (<c>T</c>, <c>G</c>, <c>M</c>, <c>K</c>, or <c>B</c>).</summary>
    public static string FormatSize(long bytes)
    {
        if (bytes <= 0)
        {
            return "0B";
        }

        if (bytes % TiB == 0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / TiB}T");
        }

        if (bytes % GiB == 0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / GiB}G");
        }

        if (bytes % MiB == 0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / MiB}M");
        }

        if (bytes % KiB == 0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / KiB}K");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{bytes}B");
    }

    /// <summary>
    /// Returns whether <paramref name="rawPath"/> is a relative filesystem path (no URI scheme and not rooted).
    /// Treats <c>registries/ours.list</c>, <c>./registries/ours.list</c>, and <c>../reg</c> identically.
    /// </summary>
    public static bool IsRelativePath(string rawPath)
    {
        ArgumentNullException.ThrowIfNull(rawPath);
        if (rawPath.Length == 0 || Path.IsPathRooted(rawPath))
        {
            return false;
        }

        // Reject URI schemes such as https:// or file:/// (and Windows drive letters like C:).
        return !rawPath.Contains(':', StringComparison.Ordinal);
    }

    /// <summary>Resolves a validated relative path against <paramref name="baseDirectory"/>.</summary>
    public static string ResolveRelativePath(string rawPath, string baseDirectory)
    {
        ArgumentNullException.ThrowIfNull(rawPath);
        ArgumentNullException.ThrowIfNull(baseDirectory);
        if (!IsRelativePath(rawPath))
        {
            throw new ArgumentException($"'{rawPath}' is not a relative filesystem path", nameof(rawPath));
        }

        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawPath, baseDirectory));
    }

    private static IniException InvalidSize(IniValue value, string file, string keyName) =>
        new(
            file,
            value.Line,
            value.Column,
            value.RawLength,
            $"{keyName} is not a valid size: '{value.Text}'",
            "write a non-negative integer with optional suffix B, K, M, G, or T (unsuffixed means bytes)");
}

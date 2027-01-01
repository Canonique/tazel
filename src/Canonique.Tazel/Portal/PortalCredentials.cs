// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;
using System.Threading;
using Canonique.Tazel.Dsl.Configuration;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Portal;

/// <summary>
/// Format validation, generation, and safe redaction for Tazel Portal Personal Access Tokens (PATs):
/// <c>tazel_pat_</c> followed by 43 base62 characters (256 random bits) and a 6-character base62 CRC-32 checksum.
/// </summary>
internal static class PortalToken
{
    public const string Prefix = "tazel_pat_";
    public const int PayloadLength = 43;
    public const int ChecksumLength = 6;
    public const int TotalLength = 59; // Prefix (10) + Payload (43) + Checksum (6)

    private const string Alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

    /// <summary>Encodes 32 random bytes into a valid <c>tazel_pat_</c> token with its 6-character CRC-32 checksum.</summary>
    public static string Create(ReadOnlySpan<byte> random32Bytes)
    {
        if (random32Bytes.Length != 32)
        {
            throw new ArgumentException("A Tazel PAT requires exactly 32 random bytes (256 bits).", nameof(random32Bytes));
        }

        var value = new BigInteger(random32Bytes, isUnsigned: true, isBigEndian: true);
        var payload = EncodeBase62(value, PayloadLength);
        var checksum = ComputeChecksum(payload);
        return string.Concat(Prefix, payload, checksum);
    }

    /// <summary>Validates prefix, length, base62 alphabet, and CRC-32 checksum of a candidate PAT.</summary>
    public static bool TryValidate(string? token, out string reason)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            reason = "token is empty";
            return false;
        }

        var trimmed = token.Trim();
        if (!trimmed.StartsWith(Prefix, StringComparison.Ordinal))
        {
            reason = $"token must start with '{Prefix}'";
            return false;
        }

        if (trimmed.Length != TotalLength)
        {
            reason = $"token must be {TotalLength} characters long (got {trimmed.Length})";
            return false;
        }

        var body = trimmed.AsSpan(Prefix.Length);
        foreach (var ch in body)
        {
            if (Alphabet.IndexOf(ch) < 0)
            {
                reason = "token contains invalid non-base62 characters";
                return false;
            }
        }

        var payload = trimmed.Substring(Prefix.Length, PayloadLength);
        var providedChecksum = trimmed.Substring(Prefix.Length + PayloadLength, ChecksumLength);
        var expectedChecksum = ComputeChecksum(payload);
        if (!string.Equals(providedChecksum, expectedChecksum, StringComparison.Ordinal))
        {
            reason = "token checksum mismatch (check for a truncated or mistyped paste)";
            return false;
        }

        reason = "";
        return true;
    }

    /// <summary>Returns a redacted display prefix of a token so the secret is never printed to terminal output or logs.</summary>
    public static string Redact(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return "<empty>";
        }

        var trimmed = token.Trim();
        return trimmed.Length > Prefix.Length + 4
            ? $"{trimmed[..(Prefix.Length + 4)]}..."
            : "<redacted>";
    }

    private static string ComputeChecksum(string payload)
    {
        var hash = ComputeCrc32(Encoding.ASCII.GetBytes(payload));
        return EncodeBase62(new BigInteger(hash), ChecksumLength);
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        return ~crc;
    }

    private static string EncodeBase62(BigInteger value, int width)
    {
        var chars = new char[width];
        var remaining = value;
        for (var i = width - 1; i >= 0; i--)
        {
            remaining = BigInteger.DivRem(remaining, 62, out var rem);
            chars[i] = Alphabet[(int)rem];
        }

        return new string(chars);
    }
}

/// <summary>
/// Resolves, stores, and removes Portal Personal Access Tokens. Checks <c>TAZEL_PAT_KEY</c> first (for CI),
/// then falls back to <c>$TAZEL_HOME/User/credentials</c> written with mode <c>0600</c> on Unix.
/// </summary>
internal static class PortalCredentials
{
    public const string EnvironmentVariable = "TAZEL_PAT_KEY";
    public const string FileName = "credentials";

    private static readonly AsyncLocal<string?> StoreFileOverride = new();
    private static readonly AsyncLocal<Func<string, string?>?> EnvOverride = new();

    /// <summary>The active credentials file path: <c>$TAZEL_HOME/User/credentials</c>.</summary>
    public static string StoreFile =>
        StoreFileOverride.Value ?? Path.Combine(TazelHome.Directory(), "User", FileName);

    /// <summary>Scopes a temporary credentials file path and environment reader for tests.</summary>
    public static IDisposable OverrideForTests(string storeFile, Func<string, string?>? getEnv = null)
    {
        var prevStore = StoreFileOverride.Value;
        var prevEnv = EnvOverride.Value;
        StoreFileOverride.Value = storeFile;
        EnvOverride.Value = getEnv;
        return new Scope(() =>
        {
            StoreFileOverride.Value = prevStore;
            EnvOverride.Value = prevEnv;
        });
    }

    /// <summary>Resolves a PAT for <paramref name="apiAddress"/>, preferring <c>TAZEL_PAT_KEY</c> over stored credentials.</summary>
    public static string? Resolve(Uri apiAddress)
    {
        ArgumentNullException.ThrowIfNull(apiAddress);
        var envToken = ReadEnv(EnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(envToken))
        {
            var trimmed = envToken.Trim();
            if (!PortalToken.TryValidate(trimmed, out var reason))
            {
                throw new InvalidOperationException(
                    $"{EnvironmentVariable} ({PortalToken.Redact(trimmed)}) is not a valid Tazel PAT: {reason}");
            }

            return trimmed;
        }

        var entries = ReadEntries();
        return entries.TryGetValue(NormalizeKey(apiAddress), out var token) ? token : null;
    }

    /// <summary>Saves a validated PAT for <paramref name="apiAddress"/> with atomic <c>0600</c> write semantics.</summary>
    public static void Save(Uri apiAddress, string token)
    {
        ArgumentNullException.ThrowIfNull(apiAddress);
        if (!PortalToken.TryValidate(token, out var reason))
        {
            throw new InvalidOperationException($"invalid Tazel PAT ({PortalToken.Redact(token)}): {reason}");
        }

        var entries = ReadEntries();
        entries[NormalizeKey(apiAddress)] = token.Trim();
        WriteEntries(entries);
    }

    /// <summary>Removes any stored PAT for <paramref name="apiAddress"/>, returning whether an entry existed.</summary>
    public static bool Remove(Uri apiAddress)
    {
        ArgumentNullException.ThrowIfNull(apiAddress);
        var entries = ReadEntries();
        var key = NormalizeKey(apiAddress);
        if (!entries.Remove(key))
        {
            return false;
        }

        if (entries.Count == 0 && File.Exists(StoreFile))
        {
            File.Delete(StoreFile);
        }
        else
        {
            WriteEntries(entries);
        }

        return true;
    }

    private static string? ReadEnv(string name) =>
        EnvOverride.Value is { } getter ? getter(name) : Environment.GetEnvironmentVariable(name);

    private static string NormalizeKey(Uri apiAddress) =>
        apiAddress.GetLeftPart(UriPartial.Path).TrimEnd('/');

    private static Dictionary<string, string> ReadEntries()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var path = StoreFile;
        if (!File.Exists(path))
        {
            return result;
        }

        foreach (var rawLine in File.ReadAllLines(path, Encoding.UTF8))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var tab = line.IndexOf('\t');
            if (tab <= 0 || tab == line.Length - 1)
            {
                continue;
            }

            var host = line[..tab].Trim();
            var token = line[(tab + 1)..].Trim();
            if (host.Length > 0 && token.Length > 0)
            {
                result[host] = token;
            }
        }

        return result;
    }

    private static void WriteEntries(Dictionary<string, string> entries)
    {
        var path = StoreFile;
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        var sb = new StringBuilder();
        sb.AppendLine("# Tazel Portal credentials (mode 0600). Managed by `tazel login --api` and `tazel logout --api`.");
        foreach (var pair in entries)
        {
            sb.Append(pair.Key).Append('\t').AppendLine(pair.Value);
        }

        try
        {
            WriteOwnerOnlyFile(temp, sb.ToString());
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }

            throw;
        }
    }

    private static void WriteOwnerOnlyFile(string path, string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        if (!OperatingSystem.IsWindows())
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            };
            using var stream = new FileStream(path, options);
            stream.Write(bytes);
            return;
        }

        File.WriteAllBytes(path, bytes);
    }

    private sealed class Scope(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }
}

// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Canonique.Tazel.FermeDeCompilation.Server;

/// <summary>What a client may do.</summary>
[Flags]
internal enum Scopes
{
    /// <summary>Nothing.</summary>
    None = 0,

    /// <summary><c>cache-read</c>: ask for blobs and results.</summary>
    CacheRead = 1,

    /// <summary><c>cache-write</c>: store them.</summary>
    CacheWrite = 2,

    /// <summary>
    /// <c>execute</c>: have actions run, which takes storing their inputs and reading their outputs, but not storing a
    /// result: with this alone, the cache holds only what the Ferme's own workers made.
    /// </summary>
    Execute = 4,

    /// <summary><c>worker</c>: run them.</summary>
    Worker = 8,
}

/// <summary>A token as the server keeps it: never the token itself, only its SHA-256.</summary>
internal sealed record TokenEntry(string Hash, Scopes Scopes, DateTimeOffset Created, string Name);

/// <summary>
/// The tokens of a Ferme, one a line in a text file: the SHA-256 of the token, its scopes, when it was made and its name.
/// The server reads the file at every call, so a token that is revoked stops working at once. A file it cannot read
/// lets nobody in.
/// </summary>
internal sealed class TokenFile(string path)
{
    /// <summary>What every token begins with, so that people and secret scanners know one when they see it.</summary>
    public const string Prefix = "tzferme_";

    private const int MaxNameLength = 64;

    private readonly Lock _gate = new();
    private byte[] _read = [];
    private Dictionary<string, TokenEntry> _entries = new(StringComparer.Ordinal);

    /// <summary>What the holder of <paramref name="token"/> may do; nothing for a token that is not one of these.</summary>
    /// <exception cref="InvalidDataException">The file holds something else than tokens.</exception>
    public Scopes ScopesOf(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        lock (_gate)
        {
            // Its bytes and not its time and size, which a token made in place of another may leave as they were. The file
            // is small, and only parsed when it changed.
            var bytes = File.Exists(path) ? File.ReadAllBytes(path) : [];
            if (!bytes.AsSpan().SequenceEqual(_read))
            {
                _entries = Parse(Encoding.UTF8.GetString(bytes)).ToDictionary(entry => entry.Hash, StringComparer.Ordinal);
                _read = bytes;
            }

            // Looked up by its hash, so how long it takes tells nothing about the tokens there are.
            return _entries.TryGetValue(HashOf(token), out var found) ? found.Scopes : Scopes.None;
        }
    }

    /// <summary>The tokens, in the order they were made.</summary>
    /// <exception cref="InvalidDataException">The file holds something else than tokens.</exception>
    public IReadOnlyList<TokenEntry> Read() => File.Exists(path) ? Parse(File.ReadAllText(path)) : [];

    /// <summary>Makes a token and returns it; it is kept nowhere, so this is the only time anybody sees it.</summary>
    /// <exception cref="SettingException">The name is not one, or is taken, or there is no scope.</exception>
    public string Create(string name, Scopes scopes, DateTimeOffset now)
    {
        if (!IsName(name))
        {
            throw new SettingException($"'{name}' is not a name of a token: 1 to {MaxNameLength} letters, digits, '.', '_' and '-'");
        }

        if (scopes == Scopes.None)
        {
            throw new SettingException("a token needs a scope");
        }

        using var changing = Lock();
        var entries = Read();
        if (entries.Any(entry => entry.Name == name))
        {
            throw new SettingException($"there is a token named '{name}' already; revoke it first");
        }

        var token = Prefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        Write([.. entries, new TokenEntry(HashOf(token), scopes, now.ToUniversalTime(), name)]);
        return token;
    }

    /// <summary>Removes the token named <paramref name="name"/>; false when there is none.</summary>
    public bool Revoke(string name)
    {
        using var changing = Lock();
        var entries = Read();
        var kept = entries.Where(entry => entry.Name != name).ToList();
        if (kept.Count == entries.Count)
        {
            return false;
        }

        Write(kept);
        return true;
    }

    /// <summary>The scopes <paramref name="text"/> names, separated by commas; null when one is unknown.</summary>
    public static Scopes? ParseScopes(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var scopes = Scopes.None;
        foreach (var name in text.Split(','))
        {
            switch (name)
            {
                case "cache-read":
                    scopes |= Scopes.CacheRead;
                    break;
                case "cache-write":
                    scopes |= Scopes.CacheWrite;
                    break;
                case "execute":
                    scopes |= Scopes.Execute;
                    break;
                case "worker":
                    scopes |= Scopes.Worker;
                    break;
                default:
                    return null;
            }
        }

        return scopes;
    }

    /// <summary>As <see cref="ParseScopes"/>, and null too when one is about more than the cache.</summary>
    public static Scopes? ParseCacheScopes(string text) =>
        ParseScopes(text) is { } scopes && (scopes & ~(Scopes.CacheRead | Scopes.CacheWrite)) == Scopes.None ? scopes : null;

    /// <summary>The names of <paramref name="scopes"/>, separated by commas.</summary>
    public static string NamesOf(Scopes scopes) => string.Join(',', new[]
    {
        scopes.HasFlag(Scopes.CacheRead) ? "cache-read" : null,
        scopes.HasFlag(Scopes.CacheWrite) ? "cache-write" : null,
        scopes.HasFlag(Scopes.Execute) ? "execute" : null,
        scopes.HasFlag(Scopes.Worker) ? "worker" : null,
    }.OfType<string>());

    private static string HashOf(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static bool IsName(string? name) =>
        name is { Length: > 0 and <= MaxNameLength } && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    private List<TokenEntry> Parse(string text) =>
        text.Split('\n').Select(line => line.TrimEnd('\r')).Where(line => line.Length > 0).Select(ParseLine).ToList();

    private TokenEntry ParseLine(string line, int index)
    {
        var parts = line.Split(' ');
        return parts.Length == 4 && BlobDigest.IsHash(parts[0]) && ParseScopes(parts[1]) is { } scopes && IsName(parts[3]) &&
            DateTimeOffset.TryParseExact(parts[2], "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var created)
                ? new TokenEntry(parts[0], scopes, created, parts[3])
                : throw new InvalidDataException($"line {index + 1} of {path} is not a token");
    }

    // Two changes at once would lose one of them, and a token somebody revoked would live on.
    private FileStream Lock()
    {
        try
        {
            return new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException error)
        {
            throw new IOException($"the tokens cannot be changed now: {error.Message}", error);
        }
    }

    private void Write(IEnumerable<TokenEntry> entries)
    {
        // In one step: the server never reads half a file.
        var temporary = $"{path}.{Guid.NewGuid():N}";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        try
        {
            using (var writer = new StreamWriter(temporary, options))
            {
                foreach (var entry in entries)
                {
                    writer.Write(string.Create(CultureInfo.InvariantCulture, $"{entry.Hash} {NamesOf(entry.Scopes)} {entry.Created:O} {entry.Name}\n"));
                }
            }

            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}

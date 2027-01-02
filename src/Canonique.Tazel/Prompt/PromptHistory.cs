// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Canonique.Tazel.Dsl.Configuration;

namespace Canonique.Tazel.Prompt;

/// <summary>
/// The entries that were sent, in <c>$TAZEL_HOME/User/prompt_history</c>, one in a line: a new line in an entry is written
/// <c>\n</c> there, and a backslash twice. Nothing depends on it, so a file that cannot be read or written is left alone.
/// </summary>
internal sealed partial class PromptHistory
{
    /// <summary>How many entries the file keeps.</summary>
    public const int Limit = 1000;

    private readonly string _file;
    private readonly List<string> _entries = [];

    // Where the editor is in it; at the end is what is being written, which is kept while it looks at older ones.
    private int _at;
    private string _draft = "";

    public PromptHistory(string file)
    {
        _file = file;
        try
        {
            if (!File.Exists(file))
            {
                return;
            }

            var lines = File.ReadAllLines(file);
            _entries.AddRange(lines.TakeLast(Limit).Select(Read));
            if (lines.Length > Limit)
            {
                File.WriteAllLines(file, lines.TakeLast(Limit));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The prompt works without it.
        }
    }

    public static string UserFilePath() => Path.Combine(TazelHome.Directory(), "User", "prompt_history");

    /// <summary>Goes back to what is being written.</summary>
    public void Begin()
    {
        _at = _entries.Count;
        _draft = "";
    }

    /// <summary>The entry before, or null at the first; <paramref name="draft"/> is what the editor has now.</summary>
    public string? Older(string draft)
    {
        if (_at == 0)
        {
            return null;
        }

        if (_at == _entries.Count)
        {
            _draft = draft;
        }

        return _entries[--_at];
    }

    /// <summary>The entry after, at last what was being written, or null behind that.</summary>
    public string? Newer() => _at == _entries.Count ? null : ++_at == _entries.Count ? _draft : _entries[_at];

    /// <summary>Adds an entry that was sent. One that names a secret is kept for this prompt alone, and not in the file.</summary>
    public void Add(string entry)
    {
        entry = entry.TrimEnd();
        if (entry.Length == 0 || (_entries.Count > 0 && _entries[^1] == entry))
        {
            return;
        }

        _entries.Add(entry);
        if (Secret().IsMatch(entry))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            var options = new FileStreamOptions { Mode = FileMode.Append, Access = FileAccess.Write, Share = FileShare.ReadWrite };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using var writer = new StreamWriter(_file, options);
            writer.Write(Written(entry) + "\n");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // It stays in the history of this prompt.
        }
    }

    private static string Written(string entry) => entry.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);

    private static string Read(string line) => Escaped().Replace(line, match => match.ValueSpan is "\\n" ? "\n" : "\\");

    [GeneratedRegex(@"\\[\\n]", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Escaped();

    // The headers of remote caches and executors, and values that are called a token, a key or a password.
    [GeneratedRegex(@"--remote-(cache-|exec-)?header|authorization|(token|password|secret|signing-?key|decryption-?key)[""'`]?\s*[=:]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Secret();
}

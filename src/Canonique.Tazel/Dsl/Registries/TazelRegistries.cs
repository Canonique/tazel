// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Canonique.Tazel.Dsl.Configuration;
using Canonique.Tazel.Dsl.Custom;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Dsl.Registries;

/// <summary>One module registry entry from <c>tazel_registries.txt</c>, ordered by <see cref="Priority"/>.</summary>
/// <param name="Priority">The positive integer priority (1 first).</param>
/// <param name="Name">The NFC-normalized registry name, or <c>portal-modules</c> for the built-in Tazel Portal Modules registry.</param>
/// <param name="Address">The base repository URI without a trailing slash.</param>
/// <param name="IsBuiltIn">Whether this entry refers to the built-in <c>portal-modules</c> registry.</param>
/// <param name="Line">The 1-based line number in the source file, or 0 for the implicit built-in default.</param>
public sealed record RegistryEntry(int Priority, string Name, Uri Address, bool IsBuiltIn, int Line)
{
    /// <summary>The index document URI (<c>&lt;address&gt;/index.json</c>).</summary>
    public Uri IndexUri => new($"{Address.AbsoluteUri.TrimEnd('/')}/index.json");

    /// <summary>The normalized environment variable name (<c>TAZEL_REGISTRY_&lt;NORM&gt;_TOKEN</c>), or <see langword="null"/> if the name has no ASCII alphanumerics.</summary>
    public string? TokenEnvironmentVariable => TazelRegistriesFile.TokenEnvironmentVariableFor(Name);

    /// <summary>Filesystem-safe SHA-256 hex cache key derived from normalized name and address (never uses raw name as a path).</summary>
    public string CacheKey => TazelRegistriesFile.CacheKeyFor(Name, Address);
}

/// <summary>The effective registry list and where it came from.</summary>
/// <param name="Source">The file path that was read, or <see langword="null"/> when the built-in default applies.</param>
/// <param name="Entries">The registries ordered by ascending <see cref="RegistryEntry.Priority"/>.</param>
public sealed record ResolvedRegistries(string? Source, IReadOnlyList<RegistryEntry> Entries)
{
    /// <summary>Finds a registry by name (NFC, case-insensitive), or <see langword="null"/> when no entry matches.</summary>
    /// <param name="name">The registry name.</param>
    public RegistryEntry? FindByName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var normalized = name.Normalize(NormalizationForm.FormC);
        return Entries.FirstOrDefault(entry => string.Equals(entry.Name, normalized, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>
/// Reads and parses <c>tazel_registries.txt</c> with its own indentation-based lexer and parser.
/// </summary>
public static class TazelRegistriesFile
{
    /// <summary>The file name read from the module root or <c>$TAZEL_HOME/User/</c>.</summary>
    public static string FileName { get; } = "tazel_registries.txt";

    /// <summary>The built-in hard keyword for Tazel Portal Modules.</summary>
    public static string PortalModulesKeyword { get; } = "portal-modules";

    /// <summary>The default base URI of Tazel Portal Modules.</summary>
    public static Uri PortalModulesUri { get; } = new("https://modules.tazel.net");

    /// <summary>The maximum length of a registry name in Unicode scalar values (Runes).</summary>
    public static int MaxNameLength { get; } = 128;

    /// <summary>The default registry list used when no <c>tazel_registries.txt</c> exists.</summary>
    public static IReadOnlyList<RegistryEntry> BuiltInDefault { get; } =
        [new RegistryEntry(1, PortalModulesKeyword, PortalModulesUri, IsBuiltIn: true, Line: 0)];

    /// <summary>
    /// Computes the token environment variable name (<c>TAZEL_REGISTRY_&lt;NORM&gt;_TOKEN</c>) for <paramref name="name"/>,
    /// or <see langword="null"/> when <paramref name="name"/> contains no ASCII alphanumeric characters.
    /// </summary>
    /// <param name="name">The registry name.</param>
    public static string? TokenEnvironmentVariableFor(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var normalized = name.Normalize(NormalizationForm.FormC);
        var sb = new StringBuilder();
        var prevUnderscore = true;
        foreach (var ch in normalized)
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                sb.Append(char.ToUpperInvariant(ch));
                prevUnderscore = false;
            }
            else if (!prevUnderscore)
            {
                sb.Append('_');
                prevUnderscore = true;
            }
        }

        var token = sb.ToString().TrimEnd('_');
        return token.Length == 0 ? null : $"TAZEL_REGISTRY_{token}_TOKEN";
    }

    /// <summary>Computes a filesystem-safe lowercase SHA-256 hex cache key from normalized registry name and address.</summary>
    /// <param name="name">The registry name.</param>
    /// <param name="address">The normalized repository base URI.</param>
    public static string CacheKeyFor(string name, Uri address)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(address);
        var key = $"{name.Normalize(NormalizationForm.FormC).ToLowerInvariant()}\0{address.AbsoluteUri.TrimEnd('/')}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
    }

    /// <summary>Parses <paramref name="text"/> as <c>tazel_registries.txt</c>, sorted by ascending priority.</summary>
    /// <param name="text">The file contents.</param>
    public static IReadOnlyList<RegistryEntry> Parse(string text) => Parse(text, FileName);

    /// <summary>Parses <paramref name="text"/> as <c>tazel_registries.txt</c>, naming <paramref name="file"/> in diagnostics.</summary>
    /// <param name="text">The file contents.</param>
    /// <param name="file">The file name shown in error messages.</param>
    public static IReadOnlyList<RegistryEntry> Parse(string text, string file)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(file);
        var lines = RegistryLexer.TokenizeLines(text, file);
        return RegistryParser.ParseLines(lines, text, file);
    }

    /// <summary>
    /// Loads the effective registries for <paramref name="workingDirectory"/>: module root first, then
    /// <c>$TAZEL_HOME/User/tazel_registries.txt</c>, then the built-in <c>portal-modules</c> default.
    /// </summary>
    /// <param name="workingDirectory">The directory from which to locate the module root.</param>
    public static ResolvedRegistries Load(string workingDirectory)
    {
        ArgumentNullException.ThrowIfNull(workingDirectory);
        var source = FindFile(workingDirectory);
        if (source is null)
        {
            return new ResolvedRegistries(null, BuiltInDefault);
        }

        var text = File.ReadAllText(source);
        var entries = Parse(text, source);
        return entries.Count == 0
            ? new ResolvedRegistries(source, BuiltInDefault)
            : new ResolvedRegistries(source, entries);
    }

    /// <summary>Finds the active <c>tazel_registries.txt</c> path, or <see langword="null"/> when none exists.</summary>
    /// <param name="workingDirectory">The directory from which to locate the module root.</param>
    public static string? FindFile(string workingDirectory)
    {
        ArgumentNullException.ThrowIfNull(workingDirectory);
        var moduleFile = TryModuleFile(workingDirectory);
        if (moduleFile is not null)
        {
            return moduleFile;
        }

        var userFile = Path.Combine(TazelHome.Directory(), "User", FileName);
        return File.Exists(userFile) ? userFile : null;
    }

    private static string? TryModuleFile(string workingDirectory)
    {
        try
        {
            var path = Path.Combine(ModuleFiles.FindRoot(workingDirectory), FileName);
            return File.Exists(path) ? path : null;
        }
        catch (ProjectException)
        {
            return null;
        }
    }
}

internal enum RegistryTokenKind
{
    Number,
    Dot,
    Name,
    String,
}

internal readonly record struct RegistryToken(RegistryTokenKind Kind, string Text, int Line, int Column);

internal sealed record RegistryLogicalLine(int Line, bool IsIndented, IReadOnlyList<RegistryToken> Tokens);

internal static class RegistryLexer
{
    public static List<RegistryLogicalLine> TokenizeLines(string text, string file)
    {
        var result = new List<RegistryLogicalLine>();
        var i = 0;
        var line = 1;

        while (i < text.Length)
        {
            var (indented, nextIndex, nextLine) = ReadIndentation(text, i, line, file);
            i = nextIndex;
            line = nextLine;

            if (i >= text.Length)
            {
                break;
            }

            if (IsLineBreak(text[i]))
            {
                i = ConsumeLineBreak(text, i);
                line++;
                continue;
            }

            var startLine = line;
            var tokens = new List<RegistryToken>();
            (i, line) = ReadLineTokens(text, i, line, file, tokens);
            if (tokens.Count > 0)
            {
                result.Add(new RegistryLogicalLine(startLine, indented, tokens));
            }
        }

        return result;
    }

    private static (bool Indented, int NextIndex, int NextLine) ReadIndentation(string text, int index, int line, string file)
    {
        var (spaces, tabs, nextIndex) = CountIndentation(text, index);
        if (IsBlankOrComment(text, nextIndex))
        {
            return (false, nextIndex, line);
        }

        ValidateIndentation(spaces, tabs, text, file, line);
        return (spaces > 0 || tabs > 0, nextIndex, line);
    }

    private static (int Spaces, int Tabs, int NextIndex) CountIndentation(string text, int index)
    {
        var spaces = 0;
        var tabs = 0;
        var i = index;
        while (i < text.Length && (text[i] == ' ' || text[i] == '\t'))
        {
            if (text[i] == ' ')
            {
                spaces++;
            }
            else
            {
                tabs++;
            }

            i++;
        }

        return (spaces, tabs, i);
    }

    private static bool IsBlankOrComment(string text, int index) =>
        index >= text.Length || IsLineBreak(text[index]) || text[index] == '#';

    private static void ValidateIndentation(int spaces, int tabs, string text, string file, int line)
    {
        if (spaces > 0 && tabs > 0)
        {
            throw Fail(text, file, line, 1, "mixed tabs and spaces in indentation",
                "use either tabs or spaces in multiples of 2");
        }

        if (spaces > 0 && spaces % 2 != 0)
        {
            throw Fail(text, file, line, 1, $"indentation of {spaces} space(s) is not a multiple of 2",
                "indent with tabs or spaces in multiples of 2");
        }
    }

    private static (int NextIndex, int NextLine) ReadLineTokens(
        string text, int index, int line, string file, List<RegistryToken> tokens)
    {
        var i = index;
        var lineStart = FindLineStart(text, i);

        while (i < text.Length)
        {
            var ch = text[i];
            if (IsLineBreak(ch))
            {
                return (ConsumeLineBreak(text, i), line + 1);
            }

            if (ch == ' ' || ch == '\t')
            {
                i++;
                continue;
            }

            if (ch == '#')
            {
                i = SkipToLineEnd(text, i);
                continue;
            }

            if (ch == '<' && i + 1 < text.Length && text[i + 1] == '#')
            {
                (i, line) = SkipBlockComment(text, i, line, file);
                lineStart = FindLineStart(text, i);
                continue;
            }

            var column = i - lineStart + 1;
            var (token, nextIndex) = ReadToken(text, i, line, column, file);
            tokens.Add(token);
            i = nextIndex;
        }

        return (i, line);
    }

    private static (RegistryToken Token, int NextIndex) ReadToken(string text, int i, int line, int column, string file)
    {
        var ch = text[i];
        if (ch == '.')
        {
            return (new RegistryToken(RegistryTokenKind.Dot, ".", line, column), i + 1);
        }

        if (ch is '"' or '\'' or '`')
        {
            return ReadString(text, i, line, column, file);
        }

        if (char.IsAsciiDigit(ch))
        {
            return ReadNumber(text, i, line, column);
        }

        if (IsNameStart(ch))
        {
            return ReadName(text, i, line, column);
        }

        throw Fail(text, file, line, column, $"unexpected character '{ch}'",
            "expected a priority number, registry name, or quoted address");
    }

    private static (RegistryToken Token, int NextIndex) ReadString(string text, int i, int line, int column, string file)
    {
        var quote = text[i];
        var start = i + 1;
        var end = start;
        while (end < text.Length && text[end] != quote && !IsLineBreak(text[end]))
        {
            end++;
        }

        if (end >= text.Length || text[end] != quote)
        {
            throw Fail(text, file, line, column, $"unterminated string literal starting with {quote}",
                $"close the string with {quote} on the same line");
        }

        return (new RegistryToken(RegistryTokenKind.String, text[start..end], line, column), end + 1);
    }

    private static (RegistryToken Token, int NextIndex) ReadNumber(string text, int i, int line, int column)
    {
        var end = i;
        while (end < text.Length && char.IsAsciiDigit(text[end]))
        {
            end++;
        }

        return (new RegistryToken(RegistryTokenKind.Number, text[i..end], line, column), end);
    }

    private static (RegistryToken Token, int NextIndex) ReadName(string text, int i, int line, int column)
    {
        var end = i;
        while (end < text.Length && IsNamePart(text[end]))
        {
            end++;
        }

        return (new RegistryToken(RegistryTokenKind.Name, text[i..end], line, column), end);
    }

    private static (int NextIndex, int NextLine) SkipBlockComment(string text, int i, int line, string file)
    {
        var startLine = line;
        var col = i - FindLineStart(text, i) + 1;
        i += 2;
        while (i + 1 < text.Length)
        {
            if (text[i] == '#' && text[i + 1] == '>')
            {
                return (i + 2, line);
            }

            if (IsLineBreak(text[i]))
            {
                i = ConsumeLineBreak(text, i);
                line++;
                continue;
            }

            i++;
        }

        throw Fail(text, file, startLine, col, "unterminated block comment '<#'", "close the comment with '#>'");
    }

    private static bool IsLineBreak(char ch) => ch is '\n' or '\r';

    private static int ConsumeLineBreak(string text, int i) =>
        text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n' ? i + 2 : i + 1;

    private static int SkipToLineEnd(string text, int i)
    {
        while (i < text.Length && !IsLineBreak(text[i]))
        {
            i++;
        }

        return i;
    }

    private static int FindLineStart(string text, int i)
    {
        var pos = Math.Min(i, text.Length);
        while (pos > 0 && !IsLineBreak(text[pos - 1]))
        {
            pos--;
        }

        return pos;
    }

    private static bool IsNameStart(char ch) => char.IsAsciiLetter(ch) || ch == '_';

    private static bool IsNamePart(char ch) => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_';

    internal static CustomCommandsException Fail(string text, string file, int line, int column, string headline, string help) =>
        new(Diagnostic.At(Output.ErrorCodes.RegistriesInvalid, text, file, new Place(line, column, 1), headline, "here", help,
            "tazel_registries.txt is static data: numbered entries with indented URLs."));
}

internal static class RegistryParser
{
    public static IReadOnlyList<RegistryEntry> ParseLines(IReadOnlyList<RegistryLogicalLine> lines, string text, string file)
    {
        var entries = new List<RegistryEntry>();
        var seenPriorities = new Dictionary<int, int>();
        var seenNames = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var seenEnvVars = new Dictionary<string, (string Name, int Line)>(StringComparer.Ordinal);
        var index = 0;

        while (index < lines.Count)
        {
            var header = lines[index];
            if (header.IsIndented)
            {
                var tok = header.Tokens[0];
                throw RegistryLexer.Fail(text, file, tok.Line, tok.Column,
                    "unexpected indented line without a registry entry above it",
                    "start each registry entry at column 0 as '<number>. <name>'");
            }

            var (priority, name) = ParseHeader(header, text, file);
            CheckDuplicates(priority, name, header.Line, seenPriorities, seenNames, seenEnvVars, text, file);

            index++;
            var entry = ParseEntryBody(priority, name, header.Line, lines, ref index, text, file);
            entries.Add(entry);
        }

        entries.Sort((a, b) => a.Priority.CompareTo(b.Priority));
        return entries;
    }

    private static (int Priority, string Name) ParseHeader(RegistryLogicalLine line, string text, string file)
    {
        var tokens = line.Tokens;
        var validNameToken = tokens.Count == 3 && (tokens[2].Kind == RegistryTokenKind.Name || tokens[2].Kind == RegistryTokenKind.String);
        if (!validNameToken || tokens[0].Kind != RegistryTokenKind.Number || tokens[1].Kind != RegistryTokenKind.Dot)
        {
            var tok = tokens[0];
            throw RegistryLexer.Fail(text, file, tok.Line, tok.Column,
                "invalid registry entry header",
                "write each entry as '<priority>. <name>', for example '1. portal-modules' or '2. \"Title Case\"'");
        }

        if (!int.TryParse(tokens[0].Text, NumberStyles.None, CultureInfo.InvariantCulture, out var priority) || priority < 1)
        {
            throw RegistryLexer.Fail(text, file, tokens[0].Line, tokens[0].Column,
                $"registry priority '{tokens[0].Text}' must be a positive integer starting at 1",
                "use 1, 2, 3, ...");
        }

        var normalizedName = ValidateRegistryName(tokens[2], text, file);
        return (priority, normalizedName);
    }

    private static string ValidateRegistryName(RegistryToken token, string text, string file)
    {
        var normalized = token.Text.Normalize(NormalizationForm.FormC);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            throw RegistryLexer.Fail(text, file, token.Line, token.Column,
                "registry name cannot be empty or whitespace",
                "provide a non-empty registry name");
        }

        if (char.IsWhiteSpace(normalized[0]) || char.IsWhiteSpace(normalized[^1]))
        {
            throw RegistryLexer.Fail(text, file, token.Line, token.Column,
                $"registry name '{normalized}' cannot have leading or trailing whitespace",
                "trim leading and trailing spaces from the registry name");
        }

        if (normalized.EnumerateRunes().Count() > TazelRegistriesFile.MaxNameLength)
        {
            throw RegistryLexer.Fail(text, file, token.Line, token.Column,
                $"registry name exceeds maximum length of {TazelRegistriesFile.MaxNameLength} Unicode scalar values",
                "use a shorter registry name");
        }

        if (HasControlCharacter(normalized))
        {
            throw RegistryLexer.Fail(text, file, token.Line, token.Column,
                "registry name cannot contain control characters",
                "use printable characters only");
        }

        ValidateReservedKeyword(token, normalized, text, file);
        return normalized;
    }

    private static void ValidateReservedKeyword(RegistryToken token, string normalized, string text, string file)
    {
        if (!string.Equals(normalized, TazelRegistriesFile.PortalModulesKeyword, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (token.Kind == RegistryTokenKind.String)
        {
            throw RegistryLexer.Fail(text, file, token.Line, token.Column,
                $"'{normalized}' is reserved for the built-in '{TazelRegistriesFile.PortalModulesKeyword}' keyword",
                "use unquoted 'portal-modules' for the built-in registry or choose a different name");
        }

        if (!string.Equals(normalized, TazelRegistriesFile.PortalModulesKeyword, StringComparison.Ordinal))
        {
            throw RegistryLexer.Fail(text, file, token.Line, token.Column,
                $"'{normalized}' conflicts with reserved keyword '{TazelRegistriesFile.PortalModulesKeyword}'",
                "write 'portal-modules' in lower-case for the built-in registry or choose a different name");
        }
    }

    private static bool HasControlCharacter(string value)
    {
        foreach (var ch in value)
        {
            if (ch < 0x20 || ch == 0x7F)
            {
                return true;
            }
        }

        return false;
    }

    private static void CheckDuplicates(
        int priority, string name, int line,
        Dictionary<int, int> seenPriorities,
        Dictionary<string, int> seenNames,
        Dictionary<string, (string Name, int Line)> seenEnvVars,
        string text, string file)
    {
        if (seenPriorities.TryGetValue(priority, out var prevPriorityLine))
        {
            throw RegistryLexer.Fail(text, file, line, 1,
                $"duplicate registry priority '{priority}' (already used on line {prevPriorityLine})",
                "give each registry entry a distinct priority number");
        }

        if (seenNames.TryGetValue(name, out var prevNameLine))
        {
            throw RegistryLexer.Fail(text, file, line, 1,
                $"duplicate registry name '{name}' (conflicts case-insensitively with line {prevNameLine})",
                "give each registry entry a unique name");
        }

        var envVar = TazelRegistriesFile.TokenEnvironmentVariableFor(name);
        if (envVar is not null && seenEnvVars.TryGetValue(envVar, out var prevEnv))
        {
            throw RegistryLexer.Fail(text, file, line, 1,
                $"registry name '{name}' collides with '{prevEnv.Name}' (line {prevEnv.Line}) on token variable '{envVar}'",
                "rename one registry so they map to distinct TAZEL_REGISTRY_*_TOKEN environment variables");
        }

        seenPriorities[priority] = line;
        seenNames[name] = line;
        if (envVar is not null)
        {
            seenEnvVars[envVar] = (name, line);
        }
    }

    private static RegistryEntry ParseEntryBody(
        int priority, string name, int headerLine,
        IReadOnlyList<RegistryLogicalLine> lines, ref int index,
        string text, string file)
    {
        var isBuiltIn = string.Equals(name, TazelRegistriesFile.PortalModulesKeyword, StringComparison.Ordinal);
        var hasIndented = index < lines.Count && lines[index].IsIndented;

        if (isBuiltIn)
        {
            if (hasIndented)
            {
                var tok = lines[index].Tokens[0];
                throw RegistryLexer.Fail(text, file, tok.Line, tok.Column,
                    $"built-in registry '{TazelRegistriesFile.PortalModulesKeyword}' cannot declare a custom address",
                    "remove the indented address line or rename the custom registry");
            }

            return new RegistryEntry(priority, name, TazelRegistriesFile.PortalModulesUri, IsBuiltIn: true, headerLine);
        }

        if (!hasIndented)
        {
            throw RegistryLexer.Fail(text, file, headerLine, 1,
                $"registry '{name}' is missing its indented address line",
                "add an indented quoted URL below it, for example '  \"https://tazel.example.com\"'");
        }

        var addressLine = lines[index];
        index++;
        if (index < lines.Count && lines[index].IsIndented)
        {
            var tok = lines[index].Tokens[0];
            throw RegistryLexer.Fail(text, file, tok.Line, tok.Column,
                $"registry '{name}' has more than one indented line",
                "each custom registry takes exactly one address string");
        }

        var address = ParseAddress(addressLine, name, text, file);
        return new RegistryEntry(priority, name, address, IsBuiltIn: false, headerLine);
    }

    private static readonly HashSet<string> AllowedSchemes = new(StringComparer.OrdinalIgnoreCase)
    {
        "https",
        "tazel+https",
        "tazel+ssh",
        "tazel",
    };

    private static Uri ParseAddress(RegistryLogicalLine line, string name, string text, string file)
    {
        if (line.Tokens.Count != 1 || line.Tokens[0].Kind != RegistryTokenKind.String)
        {
            var tok = line.Tokens[0];
            throw RegistryLexer.Fail(text, file, tok.Line, tok.Column,
                $"registry '{name}' address must be a single quoted string literal",
                "quote the URL with \"...\", '...', or `...`");
        }

        var raw = line.Tokens[0].Text.Trim();
        var uri = ParseAndValidateUri(raw, line.Tokens[0], text, file);
        return new Uri(uri.AbsoluteUri.TrimEnd('/'));
    }

    private static Uri ParseAndValidateUri(string raw, RegistryToken token, string text, string file)
    {
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || !AllowedSchemes.Contains(uri.Scheme))
        {
            throw RegistryLexer.Fail(text, file, token.Line, token.Column,
                $"invalid or unsupported registry address '{raw}'",
                "use https://, tazel+https://, tazel+ssh://, or tazel:// (http:// is refused)");
        }

        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw RegistryLexer.Fail(text, file, token.Line, token.Column,
                $"registry address '{raw}' must not contain a query or fragment",
                "provide only the base repository URI without '?' or '#'");
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            throw RegistryLexer.Fail(text, file, token.Line, token.Column,
                "registry address must not contain embedded credentials",
                "supply credentials via TAZEL_REGISTRY_<NAME>_TOKEN or tazel login instead");
        }

        return uri;
    }
}

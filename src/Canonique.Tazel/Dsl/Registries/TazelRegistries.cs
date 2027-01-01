// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Canonique.Tazel.Dsl.Configuration;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Dsl.Registries;

/// <summary>One registry of <c>tazel_registries.txt</c>.</summary>
/// <param name="Priority">From 1 to 100, with the highest asked first; 0 for one that is asked only when a module names it.</param>
/// <param name="Name">The NFC-normalized registry name, or <c>portal-registry</c> for the built-in Tazel Portal Registry.</param>
/// <param name="Mirrors">One or more ordered mirror addresses (FIFO: first is highest priority, last is lowest).</param>
/// <param name="IsBuiltIn">Whether this entry refers to the built-in <c>portal-registry</c>.</param>
/// <param name="Line">The 1-based line number in the source file, or 0 for the implicit built-in default.</param>
public sealed record RegistryEntry(int Priority, string Name, IReadOnlyList<Uri> Mirrors, bool IsBuiltIn, int Line)
{
    /// <summary>Creates a single-mirror registry entry.</summary>
    public RegistryEntry(int priority, string name, Uri address, bool isBuiltIn, int line)
        : this(priority, name, [address], isBuiltIn, line)
    {
    }

    /// <summary>The primary (first) mirror address.</summary>
    public Uri Address => Mirrors[0];

    /// <summary>Whether packages come from this registry at all.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Optional single-line human-readable description from <c>Doc=</c>.</summary>
    public string? Doc { get; init; }

    /// <summary>Resolved path of the <c>MirrorList=</c> file, or <see langword="null"/> when configured with <c>Mirror=</c> or built in.</summary>
    public string? MirrorListPath { get; init; }

    /// <summary>Whether its mirror or mirror list path is written relative to the containing file.</summary>
    public bool IsRelative { get; init; }

    /// <summary>Whether any mirror uses a non-relative <c>file://</c> path on this computer only.</summary>
    public bool HasAbsoluteLocalMirror { get; init; }

    /// <summary>
    /// The groups that come from this registry and from no other: <c>com.example</c>, or <c>com.example.*</c> for it and all
    /// below it.
    /// </summary>
    public IReadOnlyList<string> Groups { get; init; } = [];

    /// <summary>The normalized environment variable name (<c>TAZEL_REGISTRY_&lt;NORM&gt;_TOKEN</c>), or <see langword="null"/> if the name has no ASCII alphanumerics.</summary>
    public string? TokenEnvironmentVariable => TazelRegistriesFile.TokenEnvironmentVariableFor(Name);

    /// <summary>Filesystem-safe SHA-256 hex cache and keyring key derived from normalized name and canonical sorted mirror set.</summary>
    public string CacheKey => TazelRegistriesFile.CacheKeyFor(Name, Mirrors);

    /// <summary>Whether every mirror of this registry is a local filesystem directory (needs no authentication token).</summary>
    public bool IsDirectoryOnly => Mirrors.All(u => u.IsFile);
}

/// <summary>The effective registry list and where it came from.</summary>
/// <param name="Source">The file path that was read, or <see langword="null"/> when the built-in default applies.</param>
/// <param name="Entries">The registries, the one asked first at the front and those that are off at the end.</param>
public sealed record ResolvedRegistries(string? Source, IReadOnlyList<RegistryEntry> Entries)
{
    /// <summary>Finds a registry by name (NFC, case-insensitive, normalizing legacy Portal aliases), or <see langword="null"/> when no entry matches.</summary>
    /// <param name="name">The registry name.</param>
    public RegistryEntry? FindByName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var normalized = name.Normalize(NormalizationForm.FormC);
        // A registry of that very name comes before the old names of the Portal's.
        return Named(normalized) ??
            (normalized.Equals("tazel-portal", StringComparison.OrdinalIgnoreCase) || normalized.Equals("portal", StringComparison.OrdinalIgnoreCase)
                ? Named(TazelRegistriesFile.PortalRegistryKeyword)
                : null);

        RegistryEntry? Named(string wanted) =>
            Entries.FirstOrDefault(entry => string.Equals(entry.Name, wanted, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Returns the default registry for authentication (<c>login</c>/<c>logout</c>): the enabled entry with the highest
    /// <c>Priority &gt; 0</c>, or <see langword="null"/> when every entry has <c>Priority=0</c> or <c>Enabled=False</c>.
    /// </summary>
    public RegistryEntry? DefaultByPriority() =>
        Entries
            .Where(entry => entry is { Enabled: true, Priority: > 0 })
            .OrderByDescending(entry => entry.Priority)
            .FirstOrDefault();

    /// <summary>
    /// Returns the owning registry for <paramref name="group"/> (closest matching <c>Groups</c> rule), or <see langword="null"/>
    /// when no registry claims <paramref name="group"/>. Throws <see cref="ProjectException"/> if the owning registry is disabled.
    /// </summary>
    /// <param name="group">The module group name (e.g. <c>com.example</c>).</param>
    public RegistryEntry? OwnerOfGroup(string group)
    {
        ArgumentNullException.ThrowIfNull(group);
        var owner = Entries
            .SelectMany(entry => entry.Groups.Select(pattern => (Entry: entry, Pattern: pattern)))
            .Where(item => GroupPatternMatches(item.Pattern, group))
            .OrderByDescending(item => item.Pattern.Length - (item.Pattern.EndsWith(".*", StringComparison.Ordinal) ? 2 : 0))
            .ThenBy(item => item.Pattern.Length)
            .Select(item => item.Entry)
            .FirstOrDefault();
        if (owner is { Enabled: false })
        {
            throw new ProjectException(
                $"{group} belongs to the registry {owner.Name}, which has Enabled=False in {TazelRegistriesFile.FileName}");
        }

        return owner;
    }

    /// <summary>
    /// Resolves the target registry for <c>login</c>, <c>logout</c>, <c>push</c>, or <c>yank</c>:
    /// explicit <paramref name="explicitName"/> first; otherwise <c>Groups</c> ownership for <paramref name="moduleGroup"/>
    /// (when supplied); otherwise the enabled registry with the highest <c>Priority &gt; 0</c>.
    /// </summary>
    /// <param name="explicitName">Optional <c>--registry</c> value.</param>
    /// <param name="moduleGroup">Optional module group (used by <c>push</c> and <c>yank</c>).</param>
    public RegistryEntry ResolveTarget(string? explicitName, string? moduleGroup = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitName))
        {
            var found = FindByName(explicitName);
            if (found is null)
            {
                var names = Entries.Where(e => e.Enabled).Select(e => e.Name).ToList();
                var list = names.Count > 0 ? $"; configured registries are {string.Join(", ", names)}" : "";
                throw new ProjectException($"unknown registry '{explicitName}'{list}");
            }

            if (!found.Enabled)
            {
                throw new ProjectException($"registry '{found.Name}' has Enabled=False in {TazelRegistriesFile.FileName}");
            }

            return found;
        }

        if (!string.IsNullOrWhiteSpace(moduleGroup) && OwnerOfGroup(moduleGroup) is { } groupOwner)
        {
            return groupOwner;
        }

        return DefaultByPriority()
            ?? throw new ProjectException(
                $"no default registry: every registry in {TazelRegistriesFile.FileName} has Priority=0 or Enabled=False; pass --registry <name>");
    }

    private static bool GroupPatternMatches(string pattern, string group) =>
        pattern.EndsWith(".*", StringComparison.Ordinal)
            ? group.StartsWith(pattern[..^2], StringComparison.Ordinal) &&
              (group.Length == pattern.Length - 2 || group[pattern.Length - 2] == '.')
            : group == pattern;
}

/// <summary>
/// Finds and reads <c>tazel_registries.txt</c>, which has a section for each registry in Tazel's settings syntax.
/// </summary>
public static class TazelRegistriesFile
{
    /// <summary>The file name read from the module root or <c>$TAZEL_HOME/User/</c>.</summary>
    public static string FileName { get; } = "tazel_registries.txt";

    /// <summary>The built-in hard keyword for Tazel Portal Registry.</summary>
    public static string PortalRegistryKeyword { get; } = "portal-registry";

    /// <summary>The default base URI of Tazel Portal Registry.</summary>
    public static Uri PortalRegistryUri { get; } = new("https://registry.tazel.net");

    /// <summary>The built-in <c>Doc</c> description for <c>portal-registry</c>.</summary>
    public static string PortalRegistryDoc { get; } = "Official Tazel Portal Registry for modules and plugins.";

    /// <summary>The maximum length of a registry name in Unicode scalar values (Runes).</summary>
    public static int MaxNameLength { get; } = 128;

    /// <summary>The default registry list used when no <c>tazel_registries.txt</c> exists.</summary>
    public static IReadOnlyList<RegistryEntry> BuiltInDefault { get; } =
    [
        new RegistryEntry(1, PortalRegistryKeyword, [PortalRegistryUri], IsBuiltIn: true, Line: 0)
        {
            Doc = PortalRegistryDoc,
        },
    ];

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

    /// <summary>Computes a filesystem-safe lowercase SHA-256 hex cache and keyring key for a single mirror address.</summary>
    /// <param name="name">The registry name.</param>
    /// <param name="address">The normalized repository base URI.</param>
    public static string CacheKeyFor(string name, Uri address) => CacheKeyFor(name, [address]);

    /// <summary>
    /// Computes a filesystem-safe lowercase SHA-256 hex cache and keyring key from the NFC-lowercased registry name
    /// and the SHA-256 of its canonical sorted mirror set:
    /// <c>&lt;nfc_lower_name&gt;\0&lt;canonical_sorted_mirror_set_sha256&gt;</c>.
    /// </summary>
    /// <param name="name">The registry name.</param>
    /// <param name="mirrors">The registry's normalized mirror URIs.</param>
    public static string CacheKeyFor(string name, IReadOnlyList<Uri> mirrors)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(mirrors);
        var canonicalMirrors = string.Join(
            '\n',
            mirrors.Select(u => u.AbsoluteUri.TrimEnd('/'))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(s => s, StringComparer.Ordinal));
        var mirrorSetSha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalMirrors)));
        var key = $"{name.Normalize(NormalizationForm.FormC).ToLowerInvariant()}\0{mirrorSetSha}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    }

    /// <summary>Parses <paramref name="text"/> as <c>tazel_registries.txt</c>, the registry asked first at the front.</summary>
    /// <param name="text">The file contents.</param>
    public static IReadOnlyList<RegistryEntry> Parse(string text) => Parse(text, FileName);

    /// <summary>Parses <paramref name="text"/> as <c>tazel_registries.txt</c>, naming <paramref name="file"/> in diagnostics.</summary>
    /// <param name="text">The file contents.</param>
    /// <param name="file">The file name shown in error messages.</param>
    /// <param name="readMirrorListFile">Optional reader for <c>MirrorList=</c> paths (defaults to reading from disk; tests/fuzzers may inject one).</param>
    public static IReadOnlyList<RegistryEntry> Parse(
        string text,
        string file,
        Func<string, string?>? readMirrorListFile = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(file);
        return RegistriesParser.Parse(text, file, readMirrorListFile);
    }

    /// <summary>
    /// Writes <paramref name="entries"/> as a <c>tazel_registries.txt</c> that means the same wherever it lies: every address is
    /// absolute. A registry of several mirrors gets its list in <paramref name="listDirectory"/>.
    /// </summary>
    internal static string Render(IReadOnlyList<RegistryEntry> entries, string listDirectory)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var text = new StringBuilder();
        foreach (var entry in entries)
        {
            text.Append('[').Append(entry.Name).Append("]\n");
            if (entry is { IsBuiltIn: false, Mirrors: [var only] })
            {
                text.Append("Mirror=").Append(only.AbsoluteUri).Append('\n');
            }
            else if (!entry.IsBuiltIn)
            {
                var list = Path.Combine(listDirectory, $"{entry.CacheKey}.list");
                File.WriteAllLines(list, entry.Mirrors.Select(mirror => mirror.AbsoluteUri));
                text.Append("MirrorList=\"").Append(list.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)).Append("\"\n");
            }

            text.Append("Priority=").Append(entry.Priority).Append("\nEnabled=").Append(entry.Enabled ? "True\n" : "False\n");
            foreach (var group in entry.Groups)
            {
                text.Append("Groups=").Append(group).Append('\n');
            }
        }

        return text.ToString();
    }

    /// <summary>
    /// Loads the effective registries for <paramref name="workingDirectory"/>: module root first, then
    /// <c>$TAZEL_HOME/User/tazel_registries.txt</c>, then the built-in <c>portal-registry</c> default.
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

        return new ResolvedRegistries(source, Parse(File.ReadAllText(source), source));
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

        var userFile = UserFilePath();
        return File.Exists(userFile) ? userFile : null;
    }

    /// <summary>Returns the user-layer <c>tazel_registries.txt</c> path under <c>$TAZEL_HOME/User/</c>.</summary>
    public static string UserFilePath() => Path.Combine(TazelHome.Directory(), "User", FileName);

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

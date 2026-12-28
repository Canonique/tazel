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

/// <summary>One module registry of <c>tazel_registries.txt</c>.</summary>
/// <param name="Priority">From 1 to 100, with the highest asked first; 0 for one that is asked only when a module names it.</param>
/// <param name="Name">The NFC-normalized registry name, or <c>portal-modules</c> for the built-in Tazel Portal Modules registry.</param>
/// <param name="Address">Where it is, without a slash at the end: https, or file for a directory of this machine.</param>
/// <param name="IsBuiltIn">Whether this entry refers to the built-in <c>portal-modules</c> registry.</param>
/// <param name="Line">The 1-based line number in the source file, or 0 for the implicit built-in default.</param>
public sealed record RegistryEntry(int Priority, string Name, Uri Address, bool IsBuiltIn, int Line)
{
    /// <summary>Whether modules come from it at all.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Whether its address is a path from the directory of the file, which is right on every computer that has the module.</summary>
    public bool IsRelative { get; init; }

    /// <summary>
    /// The groups that come from this registry and from no other: <c>com.example</c>, or <c>com.example.*</c> for it and all
    /// below it.
    /// </summary>
    public IReadOnlyList<string> Groups { get; init; } = [];

    /// <summary>The normalized environment variable name (<c>TAZEL_REGISTRY_&lt;NORM&gt;_TOKEN</c>), or <see langword="null"/> if the name has no ASCII alphanumerics.</summary>
    public string? TokenEnvironmentVariable => TazelRegistriesFile.TokenEnvironmentVariableFor(Name);

    /// <summary>Filesystem-safe SHA-256 hex cache key derived from normalized name and address (never uses raw name as a path).</summary>
    public string CacheKey => TazelRegistriesFile.CacheKeyFor(Name, Address);
}

/// <summary>The effective registry list and where it came from.</summary>
/// <param name="Source">The file path that was read, or <see langword="null"/> when the built-in default applies.</param>
/// <param name="Entries">The registries, the one asked first at the front and those that are off at the end.</param>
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
/// Finds and reads <c>tazel_registries.txt</c>, which has a section for each registry.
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

    /// <summary>Parses <paramref name="text"/> as <c>tazel_registries.txt</c>, the registry asked first at the front.</summary>
    /// <param name="text">The file contents.</param>
    public static IReadOnlyList<RegistryEntry> Parse(string text) => Parse(text, FileName);

    /// <summary>Parses <paramref name="text"/> as <c>tazel_registries.txt</c>, naming <paramref name="file"/> in diagnostics.</summary>
    /// <param name="text">The file contents.</param>
    /// <param name="file">The file name shown in error messages.</param>
    public static IReadOnlyList<RegistryEntry> Parse(string text, string file)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(file);
        return RegistriesParser.Parse(text, file);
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

// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Canonique.Tazel.Dsl.Custom;
using Canonique.Tazel.INI;

namespace Canonique.Tazel.Dsl.Registries;

/// <summary>Reads the sections of <c>tazel_registries.txt</c> using <see cref="IniParser"/>.</summary>
internal sealed partial class RegistriesParser
{
    private const int HighestPriority = 100;

    private const int PortalPriority = 1;

    private static readonly string[] KnownKeys = ["Mirror", "MirrorList", "Doc", "Priority", "Enabled", "Groups"];

    internal static readonly IniParseOptions ParseOptions = new(
        AllowDuplicateSections: false,
        SectionNameComparer: StringComparer.OrdinalIgnoreCase,
        AllowEmptyQuotedValues: false);

    private readonly string _text;

    private readonly string _file;

    private readonly string _baseDirectory;

    private readonly Func<string, string?> _readMirrorListFile;

    private readonly List<RegistryEntry> _entries = [];

    private readonly Dictionary<string, (string Name, int Line)> _names = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, (string Name, int Line)> _tokens = new(StringComparer.Ordinal);

    private readonly Dictionary<string, (string Name, int Line)> _groups = new(StringComparer.Ordinal);

    private readonly Dictionary<int, string> _priorities = [];

    private RegistriesParser(string text, string file, Func<string, string?>? readMirrorListFile)
    {
        _text = text;
        _file = file;
        _baseDirectory = Path.GetDirectoryName(Path.GetFullPath(file)) ?? ".";
        _readMirrorListFile = readMirrorListFile ?? (path => File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : null);
    }

    /// <summary>
    /// The registries of <paramref name="text"/>, the one asked first at the front and those that are off at the end. The
    /// built-in <c>portal-registry</c> is included also when the text does not name it.
    /// </summary>
    public static IReadOnlyList<RegistryEntry> Parse(string text, string file, Func<string, string?>? readMirrorListFile = null) =>
        new RegistriesParser(text, file, readMirrorListFile).ParseDocument();

    private List<RegistryEntry> ParseDocument()
    {
        var lines = _text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        RefuseTheOldSyntax(lines);

        IniDocument doc;
        try
        {
            doc = IniParser.Parse(_text, _file, ParseOptions);
        }
        catch (IniException error)
        {
            throw Fail(error.Line, error.Column, error.Reason, error.Help ?? "write [name] and Key=Value");
        }

        foreach (var section in doc.Sections)
        {
            ReadSection(section);
        }

        if (!_names.ContainsKey(TazelRegistriesFile.PortalRegistryKeyword))
        {
            var portal = TazelRegistriesFile.BuiltInDefault[0];
            if (_priorities.TryGetValue(portal.Priority, out var other))
            {
                var place = _names[other].Line;
                throw Fail(place, 1, $"the registry {other} has the priority {portal.Priority}, which {portal.Name} has already",
                    $"give {other} a priority from 2 to {HighestPriority}, or turn {portal.Name} off with [{portal.Name}] and Enabled=False");
            }

            if (portal.TokenEnvironmentVariable is { } variable && _tokens.TryGetValue(variable, out var same))
            {
                throw Fail(same.Line, 1, $"{same.Name} and the built-in {portal.Name} would take their token from the same variable, {variable}",
                    "choose another name");
            }

            _entries.Add(portal);
        }

        return [.. _entries.OrderByDescending(entry => entry.Enabled).ThenByDescending(entry => entry.Priority)];
    }

    private void ReadSection(IniSection section)
    {
        var name = section.Name;
        CheckName(name, section.Line, 1);
        _names[name] = (name, section.Line);

        if (TazelRegistriesFile.TokenEnvironmentVariableFor(name) is { } variable && !_tokens.TryAdd(variable, (name, section.Line)))
        {
            throw Fail(section.Line, 1, $"{name} and {_tokens[variable].Name} on line {_tokens[variable].Line} would take their token from the same variable, {variable}",
                "rename one of them");
        }

        ValidateKeys(section);

        var isPortal = name == TazelRegistriesFile.PortalRegistryKeyword;
        var enabled = ReadEnabled(section);
        var doc = ReadDoc(section, isPortal);
        var (mirrors, mirrorListPath, isRelative, hasAbsoluteLocal) = ReadMirrors(section, isPortal, name);
        var priority = ReadPriority(section, isPortal, enabled);
        var groups = ReadGroups(section, priority);

        _entries.Add(new RegistryEntry(priority, name, mirrors, isPortal, section.Line)
        {
            Enabled = enabled,
            Doc = doc,
            MirrorListPath = mirrorListPath,
            IsRelative = isRelative,
            HasAbsoluteLocalMirror = hasAbsoluteLocal,
            Groups = groups,
        });
    }

    private void CheckName(string name, int line, int column)
    {
        if (name.EnumerateRunes().Count() > TazelRegistriesFile.MaxNameLength)
        {
            throw Fail(line, column, $"the name of a registry has at most {TazelRegistriesFile.MaxNameLength} characters", "use a shorter one");
        }

        var portal = TazelRegistriesFile.PortalRegistryKeyword;
        if (name.Equals(portal, StringComparison.OrdinalIgnoreCase) && !name.Equals(portal, StringComparison.Ordinal))
        {
            throw Fail(line, column, $"'{name}' is reserved for the built-in registry {portal}", $"write [{portal}], or choose another name");
        }

        if (name.Equals("portal-modules", StringComparison.OrdinalIgnoreCase))
        {
            throw Fail(line, column, "'portal-modules' was renamed to 'portal-registry'", $"write [{portal}] instead");
        }
    }

    private void ValidateKeys(IniSection section)
    {
        foreach (var entry in section.Entries)
        {
            if (Array.IndexOf(KnownKeys, entry.Key) >= 0)
            {
                continue;
            }

            if (entry.Key.Equals("URI", StringComparison.OrdinalIgnoreCase))
            {
                throw Fail(entry.Line, entry.KeyColumn, $"key '{entry.Key}' was replaced by Mirror= or MirrorList=",
                    "write Mirror=https://... for one address, or MirrorList=registries/<name>.list for several");
            }

            if (entry.Key.Equals("Token", StringComparison.OrdinalIgnoreCase) ||
                entry.Key.Equals("Password", StringComparison.OrdinalIgnoreCase) ||
                entry.Key.Equals("Secret", StringComparison.OrdinalIgnoreCase) ||
                entry.Key.Equals("ApiKey", StringComparison.OrdinalIgnoreCase) ||
                entry.Key.Equals("Auth", StringComparison.OrdinalIgnoreCase))
            {
                var envHint = TazelRegistriesFile.TokenEnvironmentVariableFor(section.Name) ?? "TAZEL_REGISTRY_<NAME>_TOKEN";
                throw Fail(entry.Line, entry.KeyColumn,
                    $"credentials ('{entry.Key}') cannot be placed in {TazelRegistriesFile.FileName} because it is committed to Git",
                    $"run 'tazel login --registry {section.Name}' to store a token in the system keyring, or set {envHint} in CI");
            }

            var meant = Array.Find(KnownKeys, known => known.Equals(entry.Key, StringComparison.OrdinalIgnoreCase));
            throw Fail(entry.Line, entry.KeyColumn, $"a registry has no key '{entry.Key}'",
                meant is null ? "the keys are Mirror, MirrorList, Doc, Priority, Enabled, and Groups" : $"write {meant}");
        }
    }

    private IniEntry? SingleOf(IniSection section, string key)
    {
        try
        {
            return section.GetSingle(key, _file);
        }
        catch (IniException error)
        {
            throw Fail(error.Line, error.Column, error.Reason, error.Help ?? "keep one of them");
        }
    }

    private bool ReadEnabled(IniSection section)
    {
        if (SingleOf(section, "Enabled") is not { } entry)
        {
            return true;
        }

        try
        {
            return IniValues.ParseBoolean(entry.Value, _file, "Enabled");
        }
        catch (IniException error)
        {
            throw Fail(error.Line, error.Column, error.Reason, error.Help ?? "write Enabled=True or Enabled=False");
        }
    }

    private string? ReadDoc(IniSection section, bool isPortal)
    {
        if (SingleOf(section, "Doc") is not { } entry)
        {
            return isPortal ? TazelRegistriesFile.PortalRegistryDoc : null;
        }

        if (entry.Value.Text.Any(char.IsControl))
        {
            throw Fail(entry.Value.Line, entry.Value.Column, "Doc cannot contain control characters",
                "use printable characters on a single line");
        }

        return entry.Value.Text;
    }

    private (IReadOnlyList<Uri> Mirrors, string? MirrorListPath, bool IsRelative, bool HasAbsoluteLocal) ReadMirrors(
        IniSection section,
        bool isPortal,
        string name)
    {
        var mirror = SingleOf(section, "Mirror");
        var mirrorList = SingleOf(section, "MirrorList");

        if (isPortal)
        {
            if (mirror is not null || mirrorList is not null)
            {
                var bad = mirror ?? mirrorList!;
                throw Fail(bad.Line, bad.KeyColumn, $"{name} is built in and has no {bad.Key}",
                    "leave the line out, or choose another name");
            }

            return ([TazelRegistriesFile.PortalRegistryUri], null, false, false);
        }

        if (mirror is not null && mirrorList is not null)
        {
            throw Fail(mirrorList.Line, mirrorList.KeyColumn, $"the registry {name} specifies both Mirror and MirrorList",
                "keep Mirror= for one address or MirrorList= for a file of mirrors, not both");
        }

        if (mirror is null && mirrorList is null)
        {
            throw Fail(section.Line, 1, $"the registry {name} has neither Mirror nor MirrorList",
                "add Mirror=https://... or MirrorList=registries/<name>.list");
        }

        var tokenHint = TazelRegistriesFile.TokenEnvironmentVariableFor(name);
        if (mirror is not null)
        {
            var parsed = MirrorListParser.ParseAddress(
                mirror.Value.Text, _baseDirectory, _text, _file, mirror.Value.Line, mirror.Value.Column, tokenHint);
            return ([parsed.Address], null, parsed.IsRelative, parsed.Address.IsFile && !parsed.IsRelative);
        }

        var rawListPath = mirrorList!.Value.Text;
        if (rawListPath.Contains("://", StringComparison.Ordinal))
        {
            throw Fail(mirrorList.Value.Line, mirrorList.Value.Column, "MirrorList must be a local file path, not a URL",
                "write a local path such as MirrorList=registries/ours.list");
        }

        if (rawListPath.StartsWith(@"\\", StringComparison.Ordinal) || rawListPath.StartsWith("//", StringComparison.Ordinal))
        {
            throw Fail(mirrorList.Value.Line, mirrorList.Value.Column, "MirrorList must be a local file path, not a UNC or network share path",
                "copy the mirror list locally and reference it by local path");
        }

        var isRelativeList = IniValues.IsRelativePath(rawListPath);
        string resolvedListPath;
        if (isRelativeList)
        {
            resolvedListPath = IniValues.ResolveRelativePath(rawListPath, _baseDirectory);
        }
        else if (Path.IsPathFullyQualified(rawListPath))
        {
            resolvedListPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawListPath));
        }
        else
        {
            throw Fail(mirrorList.Value.Line, mirrorList.Value.Column, $"'{rawListPath}' is not a valid local mirror list path",
                "write a relative path such as MirrorList=registries/ours.list or an absolute file path");
        }

        var listContents = _readMirrorListFile(resolvedListPath);
        if (listContents is null)
        {
            throw Fail(mirrorList.Value.Line, mirrorList.Value.Column, $"mirror list file '{rawListPath}' was not found ({resolvedListPath})",
                "create the mirror list file with `tazel registries mirrorlist new` or check the path");
        }

        var parsedMirrors = MirrorListParser.Parse(listContents, resolvedListPath, tokenHint);
        var uris = parsedMirrors.Select(m => m.Address).ToList();
        var hasAbsoluteLocal = parsedMirrors.Any(m => m.Address.IsFile && !m.IsRelative);
        return (uris, resolvedListPath, isRelativeList, hasAbsoluteLocal);
    }

    private int ReadPriority(IniSection section, bool isPortal, bool enabled)
    {
        var entry = SingleOf(section, "Priority");
        int priority;
        if (entry is null)
        {
            if (!isPortal)
            {
                throw Fail(section.Line, 1, $"the registry {section.Name} has no Priority",
                    $"add Priority=, from 1 to {HighestPriority} with the highest asked first, or 0 to ask it only by name");
            }

            priority = PortalPriority;
        }
        else
        {
            try
            {
                priority = IniValues.ParseInt(entry.Value, _file, "Priority", 0, HighestPriority);
            }
            catch (IniException)
            {
                throw Fail(entry.Value.Line, entry.Value.Column, $"Priority is a number from 0 to {HighestPriority}, not '{entry.Value.Text}'",
                    "the registry with the highest number is asked first, and one with 0 only by name");
            }
        }

        var line = entry?.Value.Line ?? section.Line;
        var col = entry?.Value.Column ?? 1;
        return !enabled || priority == 0 || _priorities.TryAdd(priority, section.Name)
            ? priority
            : throw Fail(line, col, $"{_priorities[priority]} has the priority {priority} already",
                "give each registry its own, so that it is clear which one is asked first");
    }

    private List<string> ReadGroups(IniSection section, int priority)
    {
        var groupEntries = section.GetAll("Groups");
        foreach (var group in groupEntries)
        {
            if (!GroupPattern().IsMatch(group.Value.Text))
            {
                throw Fail(group.Value.Line, group.Value.Column, $"'{group.Value.Text}' is no group of modules",
                    "write a group such as com.example, or com.example.* for it and all below it; repeat Groups= for another one");
            }

            if (priority == 0)
            {
                throw Fail(group.Value.Line, group.Value.Column, $"{section.Name} has groups and the priority 0",
                    "0 keeps a registry from being chosen by itself, and Groups chooses it for these modules; keep one of the two");
            }

            if (!_groups.TryAdd(group.Value.Text, (section.Name, group.Value.Line)))
            {
                var (ownerName, ownerLine) = _groups[group.Value.Text];
                throw Fail(group.Value.Line, group.Value.Column, $"{group.Value.Text} belongs to {ownerName} already, on line {ownerLine}",
                    "a group comes from one registry");
            }
        }

        return [.. groupEntries.Select(g => g.Value.Text)];
    }

    // Until 0.8 a registry was a number with a name and, indented below it, an address in quotes.
    private void RefuseTheOldSyntax(string[] all)
    {
        var lines = OldComment().Replace(string.Join('\n', all), comment => new string('\n', comment.Value.Count(ch => ch == '\n'))).Split('\n');
        var first = Array.FindIndex(lines, line => line.TrimStart() is not ("" or ['#', ..]));
        if (first < 0 || !OldName().IsMatch(lines[first]))
        {
            return;
        }

        var old = new List<(int Number, string Name, string? Address)>();
        foreach (var line in lines)
        {
            if (OldName().Match(line) is { Success: true } name)
            {
                var number = int.TryParse(name.Groups["number"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : int.MaxValue;
                var mappedName = name.Groups["name"].Value.Equals("portal-modules", StringComparison.OrdinalIgnoreCase)
                    ? TazelRegistriesFile.PortalRegistryKeyword
                    : name.Groups["name"].Value;
                old.Add((number, mappedName, null));
            }
            else if (old.Count > 0 && OldAddress().Match(line) is { Success: true } address)
            {
                old[^1] = old[^1] with { Address = address.Groups["address"].Value };
            }
        }

        old = [.. old.OrderBy(entry => entry.Number)];
        var portal = old.FindIndex(entry => entry.Name == TazelRegistriesFile.PortalRegistryKeyword);
        var step = Math.Max(1, Math.Min(10, HighestPriority / old.Count));
        var written = new StringBuilder("write it as sections, the highest priority first:");
        for (var at = 0; at < old.Count; at++)
        {
            if (at != portal || at != old.Count - 1)
            {
                written.Append(CultureInfo.InvariantCulture, $"\n\n[{old[at].Name}]");
                written.Append(old[at].Address is { } address ? "\nMirror=" + address.Replace("tazel+https:", "https:", StringComparison.Ordinal) : "");
                written.Append(CultureInfo.InvariantCulture, $"\nPriority={Math.Max(PortalPriority + 1, HighestPriority - (at * step))}");
            }
        }

        written.Append(portal < 0 ? $"\n\n[{TazelRegistriesFile.PortalRegistryKeyword}]\nEnabled=False" : "");
        throw Fail(first + 1, 1, "this file has the syntax of Tazel 0.8 and older", written.ToString());
    }

    private CustomCommandsException Fail(int line, int column, string message, string help) =>
        new(Diagnostic.At(Output.ErrorCodes.RegistriesInvalid, _text, _file, new Place(line, column, 1), message, "here", help,
            "tazel_registries.txt has a section for each registry, with its Mirror or MirrorList and its Priority."));

    [GeneratedRegex(@"^[a-z][a-z0-9_]*(?:\.[a-z][a-z0-9_]*)*(?:\.\*)?$", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex GroupPattern();

    [GeneratedRegex(@"<#.*?(#>|\z)", RegexOptions.ExplicitCapture | RegexOptions.Singleline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex OldComment();

    // A name begins and ends with something to see, so a long run of spaces can be split in one way only.
    [GeneratedRegex(@"^(?<number>\d+)\s*\.\s*(?<quote>[""'`]?)(?<name>[^\s""'`#]([^""'`#]*[^\s""'`#])?)\k<quote>\s*(#.*)?$", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex OldName();

    [GeneratedRegex(@"^\s+(?<quote>[""'`])(?<address>.+?)\k<quote>", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex OldAddress();
}

// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Canonique.Tazel.Dsl.Configuration;
using Canonique.Tazel.Dsl.Custom;

namespace Canonique.Tazel.Dsl.Registries;

/// <summary>Reads the sections of a <c>tazel_registries.txt</c>.</summary>
internal sealed partial class RegistriesParser
{
    private const int HighestPriority = 100;

    private const int PortalPriority = 1;

    private static readonly string[] KnownKeys = ["URI", "Priority", "Enabled", "Groups"];

    private readonly string _text;

    private readonly string _file;

    private readonly List<RegistryEntry> _entries = [];

    private readonly Dictionary<string, (string Name, int Line)> _names = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, (string Name, int Line)> _tokens = new(StringComparer.Ordinal);

    private readonly Dictionary<string, (string Name, int Line)> _groups = new(StringComparer.Ordinal);

    private readonly Dictionary<int, string> _priorities = [];

    private Section? _section;

    private RegistriesParser(string text, string file) => (_text, _file) = (text, file);

    /// <summary>A value with the place where it stands.</summary>
    private sealed record Value(string Text, int Line, int Column);

    /// <summary>What a section has said so far.</summary>
    private sealed class Section(string name, int line)
    {
        public string Name { get; } = name;

        public int Line { get; } = line;

        public bool IsPortal { get; } = name == TazelRegistriesFile.PortalModulesKeyword;

        public Dictionary<string, Value> Keys { get; } = new(StringComparer.Ordinal);

        public List<Value> Groups { get; } = [];
    }

    /// <summary>
    /// The registries of <paramref name="text"/>, the one asked first at the front and those that are off at the end. The
    /// built-in one is there also when the text does not name it.
    /// </summary>
    public static IReadOnlyList<RegistryEntry> Parse(string text, string file) => new RegistriesParser(text, file).Parse();

    private List<RegistryEntry> Parse()
    {
        var lines = _text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        RefuseTheOldSyntax(lines);
        for (var at = 0; at < lines.Length; at++)
        {
            Read(lines[at], at + 1);
        }

        Close();
        if (!_names.ContainsKey(TazelRegistriesFile.PortalModulesKeyword))
        {
            var portal = TazelRegistriesFile.BuiltInDefault[0];
            if (_priorities.TryGetValue(portal.Priority, out var other))
            {
                var place = _names[other].Line;
                throw Fail(place, 1, $"the registry {other} has the priority {portal.Priority}, which {portal.Name} has already",
                    $"give {other} a priority from 2 to {HighestPriority}, or turn the other off with [{portal.Name}] and Enabled=false");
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

    private void Read(string line, int number)
    {
        var start = line.Length - line.TrimStart().Length;
        if (start == line.Length || line[start] == '#')
        {
            return;
        }

        if (line[start] == '[')
        {
            Open(line, start, number);
            return;
        }

        var equals = line.IndexOf('=', StringComparison.Ordinal);
        if (equals < 0)
        {
            throw Fail(number, start + 1, "this is neither a section nor a key with a value", "write [name] or Name=value");
        }

        if (_section is null)
        {
            throw Fail(number, start + 1, "a key stands before the first section", "start with the name of a registry, as [name]");
        }

        var key = line[start..equals].TrimEnd();
        var value = ValueAfter(line, equals + 1, number, key);
        switch (key)
        {
            case "Groups":
                _section.Groups.Add(value);
                break;
            case "URI" or "Priority" or "Enabled":
                if (!_section.Keys.TryAdd(key, value))
                {
                    throw Fail(number, start + 1, $"{key} is given twice, first on line {_section.Keys[key].Line}", "keep one of them");
                }

                break;
            default:
                var meant = Array.Find(KnownKeys, known => known.Equals(key, StringComparison.OrdinalIgnoreCase));
                throw Fail(number, start + 1, $"a registry has no key '{key}'",
                    meant is null ? "the keys are URI, Priority, Enabled and Groups" : $"write {meant}");
        }
    }

    private void Open(string line, int start, int number)
    {
        Close();
        var end = line.IndexOf(']', start);
        if (end < 0)
        {
            throw Fail(number, start + 1, "this section has no ]", "write [name]");
        }

        if (!IsRest(line[(end + 1)..]))
        {
            throw Fail(number, end + 2, "something stands after the name of the section", "put it on a line of its own");
        }

        var name = line[(start + 1)..end].Trim().Normalize(NormalizationForm.FormC);
        CheckName(name, number, start + 1);
        if (!_names.TryAdd(name, (name, number)))
        {
            throw Fail(number, start + 1, $"the registry {name} is there twice, first on line {_names[name].Line}",
                "put its keys into one section, or give one of the two another name");
        }

        if (TazelRegistriesFile.TokenEnvironmentVariableFor(name) is { } variable && !_tokens.TryAdd(variable, (name, number)))
        {
            throw Fail(number, start + 1, $"{name} and {_tokens[variable].Name} on line {_tokens[variable].Line} would take their token from the same variable, {variable}",
                "rename one of them");
        }

        _section = new Section(name, number);
    }

    private void CheckName(string name, int line, int column)
    {
        if (name.Length == 0)
        {
            throw Fail(line, column, "this section has no name", "write [name]");
        }

        if (name.Any(char.IsControl) || name.Contains('[', StringComparison.Ordinal))
        {
            throw Fail(line, column, "the name of a registry has no control characters and no [", "use printable characters");
        }

        if (name.EnumerateRunes().Count() > TazelRegistriesFile.MaxNameLength)
        {
            throw Fail(line, column, $"the name of a registry has at most {TazelRegistriesFile.MaxNameLength} characters", "use a shorter one");
        }

        const StringComparison Ordinal = StringComparison.Ordinal;
        var portal = TazelRegistriesFile.PortalModulesKeyword;
        if (name.Equals(portal, StringComparison.OrdinalIgnoreCase) && !name.Equals(portal, Ordinal))
        {
            throw Fail(line, column, $"'{name}' is reserved for the built-in registry {portal}", $"write [{portal}], or choose another name");
        }
    }

    // What stands after = without the spaces around it, its quotes and a comment.
    private Value ValueAfter(string line, int start, int number, string key)
    {
        while (start < line.Length && char.IsWhiteSpace(line[start]))
        {
            start++;
        }

        string text;
        if (start < line.Length && line[start] is '"' or '\'')
        {
            var end = line.IndexOf(line[start], start + 1);
            if (end < 0)
            {
                throw Fail(number, start + 1, $"the value of {key} has no closing {line[start]}", "close it on the same line");
            }

            if (!IsRest(line[(end + 1)..]))
            {
                throw Fail(number, end + 2, $"something stands after the value of {key}", "put it on a line of its own");
            }

            text = line[(start + 1)..end];
        }
        else
        {
            var end = start;
            while (end < line.Length && !(line[end] == '#' && char.IsWhiteSpace(line[end - 1])) && !(line[end] == '#' && end == start))
            {
                end++;
            }

            text = line[start..end].TrimEnd();
        }

        return text.Length > 0
            ? new Value(text, number, start + 1)
            : throw Fail(number, Math.Min(start, line.Length) + 1, $"{key} has no value", $"write {key}=..., or leave the line out");
    }

    // Nothing, or a comment.
    private static bool IsRest(string text) => text.TrimStart() is "" or ['#', ..];

    // Makes the registry of the section that ends here.
    private void Close()
    {
        if (_section is not { } section)
        {
            return;
        }

        _section = null;
        var enabled = section.Keys.GetValueOrDefault("Enabled") is not { } on || on.Text switch
        {
            "true" => true,
            "false" => false,
            _ => throw Fail(on.Line, on.Column, $"Enabled is true or false, not '{on.Text}'", $"write Enabled=true or Enabled=false"),
        };
        var address = AddressOf(section);
        var priority = PriorityOf(section, enabled);
        _entries.Add(new RegistryEntry(priority, section.Name, address, section.IsPortal, section.Line)
        {
            Enabled = enabled,
            IsRelative = section.Keys.TryGetValue("URI", out var uri) && IsRelative(uri.Text),
            Groups = GroupsOf(section, priority),
        });
    }

    private int PriorityOf(Section section, bool enabled)
    {
        if (!section.Keys.TryGetValue("Priority", out var value))
        {
            if (!section.IsPortal)
            {
                throw Fail(section.Line, 1, $"the registry {section.Name} has no Priority",
                    $"add Priority=, from 1 to {HighestPriority} with the highest asked first, or 0 to ask it only by name");
            }

            value = new Value(PortalPriority.ToString(CultureInfo.InvariantCulture), section.Line, 1);
        }

        if (!int.TryParse(value.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var priority) || priority > HighestPriority)
        {
            throw Fail(value.Line, value.Column, $"Priority is a number from 0 to {HighestPriority}, not '{value.Text}'",
                "the registry with the highest number is asked first, and one with 0 only by name");
        }

        // The order among those that are off, or are asked by name only, does not matter.
        return !enabled || priority == 0 || _priorities.TryAdd(priority, section.Name)
            ? priority
            : throw Fail(value.Line, value.Column, $"{_priorities[priority]} has the priority {priority} already",
                "give each registry its own, so that it is clear which one is asked first");
    }

    private List<string> GroupsOf(Section section, int priority)
    {
        foreach (var group in section.Groups)
        {
            if (!GroupPattern().IsMatch(group.Text))
            {
                throw Fail(group.Line, group.Column, $"'{group.Text}' is no group of modules",
                    "write a group such as com.example, or com.example.* for it and all below it; repeat Groups= for another one");
            }

            if (priority == 0)
            {
                throw Fail(group.Line, group.Column, $"{section.Name} has groups and the priority 0",
                    "0 keeps a registry from being chosen by itself, and Groups chooses it for these modules; keep one of the two");
            }

            if (!_groups.TryAdd(group.Text, (section.Name, group.Line)))
            {
                var (name, line) = _groups[group.Text];
                throw Fail(group.Line, group.Column, $"{group.Text} belongs to {name} already, on line {line}",
                    "a group comes from one registry");
            }
        }

        return [.. section.Groups.Select(group => group.Text)];
    }

    private Uri AddressOf(Section section)
    {
        var given = section.Keys.GetValueOrDefault("URI");
        if (section.IsPortal)
        {
            return given is null
                ? TazelRegistriesFile.PortalModulesUri
                : throw Fail(given.Line, given.Column, $"{section.Name} is built in and has no URI", "leave the line out, or choose another name");
        }

        if (given is null)
        {
            throw Fail(section.Line, 1, $"the registry {section.Name} has no URI", "add URI=https://...");
        }

        if (IsRelative(given.Text))
        {
            return new Uri(Path.TrimEndingDirectorySeparator(Path.GetFullPath(given.Text, Path.GetDirectoryName(Path.GetFullPath(_file))!)));
        }

        if (!Uri.TryCreate(given.Text, UriKind.Absolute, out var uri) || !given.Text.Contains(':', StringComparison.Ordinal))
        {
            throw Fail(given.Line, given.Column, $"'{given.Text}' is no address",
                "write one such as https://modules.example.com, file:///home/user/registry or ../registry");
        }

        if (uri.IsFile)
        {
            return DirectoryOf(given, uri);
        }

        if (uri.Scheme != Uri.UriSchemeHttps)
        {
            throw Fail(given.Line, given.Column, $"a registry cannot be at {uri.Scheme}://", uri.Scheme switch
            {
                "http" or "tazel" => "that is not encrypted; use https://",
                "tazels" => "this Tazel does not speak the TazelS Protocol yet; use https://",
                _ => "use https://, or file:// for a directory",
            });
        }

        if (uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            throw Fail(given.Line, given.Column, "the address of a registry has no query and no fragment", "leave out what follows ? or #");
        }

        return uri.UserInfo.Length == 0
            ? new Uri(uri.AbsoluteUri.TrimEnd('/'))
            : throw Fail(given.Line, given.Column, "the address of a registry has no user and no password",
                $"this file is in Git; put the token into {TazelRegistriesFile.TokenEnvironmentVariableFor(section.Name) ?? "a variable"}");
    }

    private static bool IsRelative(string address) =>
        address.StartsWith("./", StringComparison.Ordinal) || address.StartsWith("../", StringComparison.Ordinal);

    // Opening \\server\share can send the user's credentials to that server, so an address with a host is no directory.
    private Uri DirectoryOf(Value given, Uri uri)
    {
        if (uri.IsUnc || uri.Host.Length > 0)
        {
            throw Fail(given.Line, given.Column, $"'{given.Text}' names a host, and a directory of this machine has none",
                "write three slashes before the path, as in file:///home/user/registry");
        }

        return uri.Query.Length == 0 && uri.Fragment.Length == 0 && Path.IsPathFullyQualified(uri.LocalPath)
            ? new Uri(Path.TrimEndingDirectorySeparator(Path.GetFullPath(uri.LocalPath)))
            : throw Fail(given.Line, given.Column, $"'{given.Text}' is no directory of this machine", "write its whole path, with %23 for # and %3F for ?");
    }

    // Until 0.8 a registry was a number with a name and, indented below it, an address in quotes.
    private void RefuseTheOldSyntax(string[] all)
    {
        // It had comments from <# to #>, which may hold lines that look like entries.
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
                old.Add((number, name.Groups["name"].Value, null));
            }
            else if (old.Count > 0 && OldAddress().Match(line) is { Success: true } address)
            {
                old[^1] = old[^1] with { Address = address.Groups["address"].Value };
            }
        }

        old = [.. old.OrderBy(entry => entry.Number)];
        var portal = old.FindIndex(entry => entry.Name == TazelRegistriesFile.PortalModulesKeyword);
        var step = Math.Max(1, Math.Min(10, HighestPriority / old.Count));
        var written = new StringBuilder("write it as sections, the highest priority first:");
        for (var at = 0; at < old.Count; at++)
        {
            // The built-in one is the last by itself.
            if (at != portal || at != old.Count - 1)
            {
                written.Append(CultureInfo.InvariantCulture, $"\n\n[{old[at].Name}]");
                written.Append(old[at].Address is { } address ? "\nURI=" + address.Replace("tazel+https:", "https:", StringComparison.Ordinal) : "");
                written.Append(CultureInfo.InvariantCulture, $"\nPriority={Math.Max(PortalPriority + 1, HighestPriority - (at * step))}");
            }
        }

        written.Append(portal < 0 ? $"\n\n[{TazelRegistriesFile.PortalModulesKeyword}]\nEnabled=false" : "");
        throw Fail(first + 1, 1, "this file has the syntax of Tazel 0.8 and older", written.ToString());
    }

    private CustomCommandsException Fail(int line, int column, string message, string help) =>
        new(Diagnostic.At(Output.ErrorCodes.RegistriesInvalid, _text, _file, new Place(line, column, 1), message, "here", help,
            "tazel_registries.txt has a section for each registry, with its URI and its Priority."));

    [GeneratedRegex(@"^[a-z][a-z0-9_]*(?:\.[a-z][a-z0-9_]*)*(?:\.\*)?$", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex GroupPattern();

    [GeneratedRegex(@"<#.*?(#>|\z)", RegexOptions.ExplicitCapture | RegexOptions.Singleline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex OldComment();

    [GeneratedRegex(@"^(?<number>\d+)\s*\.\s*(?<quote>[""'`]?)(?<name>[^""'`#]+?)\k<quote>\s*(#.*)?$", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex OldName();

    [GeneratedRegex(@"^\s+(?<quote>[""'`])(?<address>.+?)\k<quote>", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex OldAddress();
}

// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Canonique.Tazel.Cli;

namespace Canonique.Tazel.Prompt;

/// <summary>What Tab makes of an entry: its text and cursor, and what there is to choose from when it cannot decide.</summary>
internal sealed record PromptCompletion(string Text, int At, IReadOnlyList<string> Choices)
{
    private static readonly string[] Own = [":cd", ":help", ":pwd", ":quit"];

    /// <summary>
    /// Completes the word before <paramref name="at"/>: a command, an option or its value from the model of the command line,
    /// or else a path in <paramref name="directory"/>.
    /// </summary>
    public static PromptCompletion Of(string text, int at, string directory)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (PromptLanguage.PlaceAtEnd(text[..at]) is not { } place)
        {
            return new PromptCompletion(text, at, []);
        }

        var (choices, fixedPart) = ChoicesFor(place, directory);
        var fitting = choices.Where(choice => choice.StartsWith(place.Word[fixedPart..], Comparison)).Distinct(StringComparer.Ordinal).ToList();
        if (fitting.Count == 0)
        {
            return new PromptCompletion(text, at, []);
        }

        var common = fitting.Aggregate(CommonStart);
        var isDone = fitting.Count == 1 && !common.EndsWith('/') && !common.EndsWith('=');
        var word = Quoted(place.Word[..fixedPart] + common, place.Quote, isDone);
        // Nothing stands twice: a space that is there already ends the word.
        var end = isDone && (at == text.Length || !char.IsWhiteSpace(text[at])) ? " " : "";
        return new PromptCompletion(text[..place.Start] + word + end + text[at..], place.Start + word.Length + end.Length,
            fitting.Count == 1 ? [] : [.. fitting.Order(StringComparer.Ordinal)]);
    }

    private static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static string CommonStart(string one, string other)
    {
        var length = 0;
        while (length < one.Length && length < other.Length && one[length] == other[length])
        {
            length++;
        }

        return one[..length];
    }

    // The choices for a word, and how many letters of it stand before them, such as --color= and the directories of a path.
    private static (IEnumerable<string> Choices, int FixedPart) ChoicesFor(PromptPlace place, string directory)
    {
        var (words, word) = (place.Words, place.Word);
        if (place.IsFile)
        {
            return Paths(word, 0, directory, onlyDirectories: false);
        }

        if (words.Count == 0)
        {
            return (word.StartsWith(':') ? Own : Commands(), 0);
        }

        if (words[0].StartsWith(':'))
        {
            return words is [":cd"] ? Paths(word, 0, directory, onlyDirectories: true) : ([], 0);
        }

        var at = words.TakeWhile(one => !CommandLine.Commands.Contains(one, StringComparer.Ordinal)).Count();
        var command = at < words.Count ? words[at] : null;
        var options = CommandLine.OptionSpecs
            .Where(option => option.Scope.Length == 0 || (command is not null && option.Scope.Contains(command, StringComparer.Ordinal))).ToList();
        if (word.StartsWith("--", StringComparison.Ordinal) && word.IndexOfAny(['=', ':']) is > 0 and var sign)
        {
            return ValueOf(word[2..sign]) is { } values ? (values, sign + 1) : Paths(word, sign + 1, directory, onlyDirectories: false);
        }

        if (word.StartsWith('-'))
        {
            return (options.Select(option => "--" + option.Long), 0);
        }

        if (words[^1].StartsWith("--", StringComparison.Ordinal) && ValueOf(words[^1][2..]) is { } following)
        {
            return (following, 0);
        }

        if (command is null)
        {
            return (Commands(), 0);
        }

        var isFirst = words.Skip(at + 1).All(one => one.StartsWith('-'));
        var subcommands = !isFirst ? null : command switch
        {
            "help" => CommandLine.Commands,
            "doc" => [Documentation.CliSubject, .. Documentation.Subjects],
            "shell-completion" => ShellCompletion.Names,
            _ => ShellCompletion.Subcommands.GetValueOrDefault(command),
        };
        return subcommands is null ? Paths(word, 0, directory, onlyDirectories: false) : (subcommands, 0);

        IReadOnlyList<string>? ValueOf(string name) => options.Find(option => option.Long == name)?.Values;
    }

    private static IEnumerable<string> Commands() => CommandLine.Commands.Where(command => command != "prompt");

    private static (IEnumerable<string> Choices, int FixedPart) Paths(string word, int from, string directory, bool onlyDirectories)
    {
        var separators = OperatingSystem.IsWindows() ? new[] { '/', '\\' } : ['/'];
        var begin = Math.Max(word.LastIndexOfAny(separators) + 1, from);
        var parent = word[from..begin];
        if (parent.StartsWith("~/", StringComparison.Ordinal) && onlyDirectories)
        {
            parent = Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), parent[1..]);
        }

        try
        {
            var isHiddenWanted = begin < word.Length && word[begin] == '.';
            var entries = new DirectoryInfo(Path.GetFullPath(parent.Length == 0 ? "." : parent, directory)).EnumerateFileSystemInfos()
                .Where(entry => isHiddenWanted || !entry.Name.StartsWith('.'))
                .Select(entry => (entry.Name, IsDirectory: entry is DirectoryInfo))
                .Where(entry => entry.IsDirectory || !onlyDirectories)
                .Select(entry => entry.Name + (entry.IsDirectory ? "/" : "")).ToList();
            return (entries, begin);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return ([], begin);
        }
    }

    // In the quotes that are open, or in some that the word does not have when it needs them.
    private static string Quoted(string word, char? open, bool isDone)
    {
        if (word.Length == 0 && open is null && !isDone)
        {
            return "";
        }

        var quote = open ?? (word.Length > 0 && !word.Any(letter => char.IsWhiteSpace(letter) || ";&|<>\"'`".Contains(letter, StringComparison.Ordinal)) && word[0] != '#'
            ? null
            : "\"'`".FirstOrDefault(one => !word.Contains(one, StringComparison.Ordinal)));
        return quote is null or '\0' ? word : $"{quote}{word}{(isDone ? quote : "")}";
    }
}

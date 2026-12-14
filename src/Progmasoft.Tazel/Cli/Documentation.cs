// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace Progmasoft.Tazel.Cli;

/// <summary>
/// <c>tazel doc</c>: the documentation of Tazel as Markdown, offline (CLI.md). Conceptual subjects are the files of
/// <c>docs/</c>, embedded into Tazel when it is built; <c>cli</c> renders the help of the commands from the same text
/// as <c>tazel help</c>. What it returns is pure Markdown, with no ANSI escapes and no relative <c>.md</c> link.
/// </summary>
internal static partial class Documentation
{
    /// <summary>The subject that renders the commands' help.</summary>
    public const string CliSubject = "cli";

    /// <summary>Ends the part of a document that <c>--short</c> prints.</summary>
    public const string ShortEnd = "<!-- tazel-doc: short-end -->";

    /// <summary>Ends the part of a document that the medium length prints; <c>--long</c> prints the rest too.</summary>
    public const string MediumEnd = "<!-- tazel-doc: medium-end -->";

    private const string ResourcePrefix = "docs/";

    private static readonly Lazy<IReadOnlyDictionary<string, string>> Embedded = new(Load);

    /// <summary>The conceptual subjects, in order of their names.</summary>
    public static IReadOnlyList<string> Subjects => Embedded.Value.Keys.Order(StringComparer.Ordinal).ToList();

    /// <summary>
    /// The Markdown of <paramref name="subject"/> and <paramref name="path"/> in <paramref name="length"/>; with no
    /// subject, the index of all subjects.
    /// </summary>
    /// <exception cref="CommandLineException">The subject or a subtopic is unknown.</exception>
    public static string Render(string? subject, IReadOnlyList<string> path, HelpLength length)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (subject is null)
        {
            return Index();
        }

        if (subject == CliSubject)
        {
            return Cli(path, length);
        }

        if (!Embedded.Value.TryGetValue(subject, out var text))
        {
            throw Unknown($"'{subject}' is not a subject of tazel doc", subject, [CliSubject, .. Subjects]);
        }

        if (path.Count > 0)
        {
            throw new CommandLineException($"tazel doc {subject} has no subtopic '{string.Join(' ', path)}'; run tazel doc to list the subjects");
        }

        return Slice(text, length);
    }

    /// <summary>The part of <paramref name="text"/> that <paramref name="length"/> prints, without the markers.</summary>
    internal static string Slice(string text, HelpLength length)
    {
        ArgumentNullException.ThrowIfNull(text);
        string part;
        if (length == HelpLength.Short)
        {
            var end = text.IndexOf(ShortEnd, StringComparison.Ordinal);
            part = end >= 0 ? text[..end] : TitleAndFirstParagraph(text);
        }
        else if (length == HelpLength.Medium)
        {
            var end = text.IndexOf(MediumEnd, StringComparison.Ordinal);
            part = end >= 0 ? text[..end] : text;
        }
        else
        {
            part = text;
        }

        return Finish(part.Replace(ShortEnd, "", StringComparison.Ordinal).Replace(MediumEnd, "", StringComparison.Ordinal));
    }

    /// <summary>
    /// <paramref name="markdown"/> with every relative link to a <c>.md</c> file rewritten as the <c>tazel doc</c>
    /// command that prints it, so nothing points to a file that is not there offline.
    /// </summary>
    internal static string RewriteLinks(string markdown) =>
        RelativeMarkdownLink().Replace(markdown, match =>
        {
            var label = match.Groups["label"].Value;
            var subject = Path.GetFileNameWithoutExtension(match.Groups["file"].Value).ToLowerInvariant();
            return subject == "readme" ? $"{label} (`tazel doc`)" : $"{label} (`tazel doc {subject}`)";
        });

    private static string Index()
    {
        var text = new StringBuilder("# Tazel documentation\n\nEvery subject prints with `tazel doc <subject>`, ")
            .Append("shorter with `--short` and complete with `--long`.\n\n")
            .Append("- `tazel doc cli [<command>...]`: the commands, as `tazel help` describes them\n");
        foreach (var subject in Subjects)
        {
            text.Append("- `tazel doc ").Append(subject).Append("`: ").Append(TitleOf(Embedded.Value[subject])).Append('\n');
        }

        return text.ToString();
    }

    private static string Cli(IReadOnlyList<string> path, HelpLength length)
    {
        if (path.Count == 0)
        {
            var text = new StringBuilder("# Tazel commands\n\n");
            foreach (var command in CommandLine.Commands)
            {
                text.Append("- `tazel doc cli ").Append(command).Append("`: ")
                    .Append(Help.Text(command, HelpLength.Short).Split('\n')[0].Trim()).Append('\n');
            }

            return text.ToString();
        }

        var name = path[0];
        if (!CommandLine.Commands.Contains(name, StringComparer.Ordinal))
        {
            throw Unknown($"'{name}' is not a command of tazel", name, CommandLine.Commands);
        }

        // A subcommand is part of its command's help: `tazel doc cli dotnet daemon` prints the help of dotnet, under
        // the title of the subcommand.
        var title = string.Join(' ', path);
        return $"# tazel {title}\n\n```text\n{Help.Text(name, length).TrimEnd()}\n```\n";
    }

    private static CommandLineException Unknown(string what, string given, IEnumerable<string> known) =>
        new($"{what}{(Suggestions.Nearest(given, known) is { } near ? $"; did you mean {near}?" : "")}; run tazel doc to list the subjects");

    private static IReadOnlyDictionary<string, string> Load()
    {
        var assembly = typeof(Documentation).Assembly;
        var subjects = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var resource in assembly.GetManifestResourceNames().Where(name => name.StartsWith(ResourcePrefix, StringComparison.Ordinal)))
        {
            var subject = Path.GetFileNameWithoutExtension(resource[ResourcePrefix.Length..]).ToLowerInvariant();
            if (subject == "readme")
            {
                continue;
            }

            using var stream = assembly.GetManifestResourceStream(resource)!;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            subjects[subject] = RewriteLinks(WithoutLicenseHeader(reader.ReadToEnd()));
        }

        return subjects;
    }

    private static string WithoutLicenseHeader(string text) =>
        string.Join('\n', text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')
            .SkipWhile(line => line.StartsWith("<!-- SPDX-", StringComparison.Ordinal) || line.Length == 0));

    private static string TitleOf(string text) =>
        text.Split('\n').FirstOrDefault(line => line.StartsWith("# ", StringComparison.Ordinal))?[2..].Trim() ?? "";

    private static string TitleAndFirstParagraph(string text)
    {
        var paragraphs = text.Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        return string.Join("\n\n", paragraphs.Take(2));
    }

    private static string Finish(string part) => part.TrimEnd() + "\n";

    // [label](relative.md) or [label](relative.md#anchor), not http(s):// or another scheme.
    [GeneratedRegex(@"\[(?<label>[^\]]+)\]\((?![a-zA-Z][a-zA-Z0-9+.-]*:)(?<file>[^)#\s]*\.md)(?:#[^)\s]*)?\)", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex RelativeMarkdownLink();
}

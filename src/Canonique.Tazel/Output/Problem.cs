// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Canonique.Tazel.Output;

/// <summary>A problem with its place, read from what a tool printed or from an error of a project file.</summary>
/// <param name="Severity"><c>error</c>, <c>warning</c> or <c>note</c>.</param>
/// <param name="Message">What is wrong, without the place and the code.</param>
/// <param name="File">The file; null when the tool named none.</param>
/// <param name="Line">The line, from 1; null when the tool named none.</param>
/// <param name="Column">The column, from 1, as the tool counts it; null when it named none.</param>
/// <param name="Code">The tool's own code or the flag of the warning, such as <c>C2065</c> or <c>-Wunused-variable</c>.</param>
internal sealed partial record Problem(
    string Severity, string Message, string? File = null, int? Line = null, int? Column = null, string? Code = null)
{
    /// <summary>
    /// The problems in <paramref name="output"/> of a compiler, assembler or linker, in its order: of GCC, Clang, Zig and
    /// GNU as, of MSVC and its linker, and of GNU ld, LLD and mold. Lines of another form are left to the text.
    /// </summary>
    /// <remarks>
    /// The text is read and not the SARIF that some of them write: that would take another option and another output, which
    /// change the key of every compilation, and the linkers write none. Actions run with <c>LC_ALL=C</c>, so the words
    /// are English.
    /// </remarks>
    public static List<Problem> OfTool(string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        var problems = new List<Problem>();
        foreach (var raw in Escapes().Replace(output, "").Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith(">>> ", StringComparison.Ordinal))
            {
                AddPlace(problems, line);
            }
            else if (line.Length > 0 && !char.IsWhiteSpace(line[0]) && OfLine(line) is { } problem)
            {
                problems.Add(problem);
            }
        }

        return problems;
    }

    /// <summary>
    /// The places in <paramref name="message"/> of a <c>ProjectException</c>, one for each line that begins with a project
    /// file: <c>BUILD.csx:3:9: CS1002: ; expected</c>, <c>lib/BUILD.csx:2: ...</c> or <c>BUILD.csx: 2: ...</c>. Lines without a
    /// place belong to the problem before them.
    /// </summary>
    public static List<Problem> OfProject(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var problems = new List<Problem>();
        foreach (var line in message.Split('\n'))
        {
            if (ProjectPlace().Match(line) is { Success: true } match)
            {
                problems.Add(new Problem("error", match.Groups["text"].Value, match.Groups["file"].Value, Number(match, "line"),
                    Number(match, "column"), Value(match, "code")));
            }
            else if (problems.Count > 0 && line.Length > 0)
            {
                problems[^1] = problems[^1] with { Message = problems[^1].Message + "\n" + line };
            }
        }

        return problems;
    }

    private static Problem? OfLine(string line)
    {
        foreach (var form in new[] { Gnu(), Msvc(), MsvcLinker(), Driver() })
        {
            if (form.Match(line) is { Success: true } match)
            {
                // The linker has said what is wrong; that the compiler's driver repeats that it failed is no other problem.
                return Repeats(match) ? null : new Problem(SeverityOf(match.Groups["severity"].Value), match.Groups["text"].Value,
                    FileOf(match), Number(match, "line"), Number(match, "column"), Value(match, "code"));
            }
        }

        // GNU ld writes no severity; of its lines, these two tell of a place in a source, and the third of a library.
        var linked = GnuLinker().Match(line);
        return linked.Success
            ? new Problem("error", linked.Groups["text"].Value, FileOf(linked), Number(linked, "line"))
            : null;
    }

    private static bool Repeats(Match match) =>
        match.Groups["tool"].Value.EndsWith("collect2", StringComparison.Ordinal) ||
        match.Groups["text"].Value.StartsWith("linker command failed", StringComparison.Ordinal);

    // LLD and mold name the places of a problem in the lines after it; the first one is taken, in its longer form.
    private static void AddPlace(List<Problem> problems, string line)
    {
        var match = LinkerPlace().Match(line);
        if (match.Success && problems.Count > 0 && problems[^1].File is null)
        {
            problems[^1] = problems[^1] with { File = FileOf(match), Line = Number(match, "line") };
        }
    }

    private static string SeverityOf(string word) => word.ToUpperInvariant() switch
    {
        "WARNING" => "warning",
        "NOTE" or "REMARK" => "note",
        _ => "error",
    };

    private static string? FileOf(Match match) =>
        Value(match, "file") is { } file && file.StartsWith("./", StringComparison.Ordinal) ? file[2..] : Value(match, "file");

    private static string? Value(Match match, string group) => match.Groups[group].Success ? match.Groups[group].Value : null;

    private static int? Number(Match match, string group) =>
        int.TryParse(match.Groups[group].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;

    // Colours, and the links of OSC 8 that GCC puts around the flag of a warning.
    [GeneratedRegex(@"\x1b\[[0-9;]*[A-Za-z]|\x1b\]8;[^\x07\x1b]*(?:\x07|\x1b\\)", RegexOptions.ExplicitCapture, 1000)]
    private static partial Regex Escapes();

    // a.c:3:9: error: text [-Wflag], and a.s:3: Error: text
    [GeneratedRegex(
        @"^(?<file>([A-Za-z]:)?[^:]+):(?<line>\d+):((?<column>\d+):)? (?<severity>fatal error|error|warning|note|remark|sorry, unimplemented|internal compiler error): (?<text>.*?)( \[(?<code>-W[^\]]+|-f[^\]]+)\])?$",
        RegexOptions.ExplicitCapture | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Gnu();

    // a.c(3): error C2065: text, a.c(3,9): warning: text [-Wflag]
    [GeneratedRegex(
        @"^(?<file>([A-Za-z]:)?[^:(]+)\((?<line>\d+)(,(?<column>\d+))?\) ?: (?<severity>fatal error|error|warning|note|remark)( (?<code>[A-Z]+\d+))?: (?<text>.*?)( \[(?<code>-W[^\]]+)\])?$",
        RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Msvc();

    // a.obj : error LNK2019: text, and LINK : fatal error LNK1104: text. An object is no place that somebody can open.
    [GeneratedRegex(
        @"^[^:]+ : (?<severity>fatal error|error|warning) (?<code>[A-Z]+\d+): (?<text>.*)$",
        RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex MsvcLinker();

    // ld.lld: error: text, and g++: error: text
    [GeneratedRegex(
        @"^(?<tool>([A-Za-z]:)?[^\s:]+): (?<severity>fatal error|error|warning): (?<text>.*?)( \[(?<code>-W[^\]]+)\])?$",
        RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Driver();

    // /usr/bin/ld: b.o:b.cpp:3:(.text+0x10): undefined reference to `h()', where all but the place and the text may be missing,
    // and /usr/bin/ld: cannot find -lx: No such file or directory
    [GeneratedRegex(
        @"^((\S*[/\\-])?ld(\.\w+)*: )?(([^\s:]+\.(o|a|obj)(\([^)]*\))?:)?(?<file>([A-Za-z]:)?[^:]+?):((?<line>\d+):)?(\([^)]*\+0x[0-9a-f]+\):)? (?<text>(undefined reference to|multiple definition of) .*)|(?<text>cannot find .*))$",
        RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex GnuLinker();

    // >>> referenced by a.cpp:3 (src/a.cpp:3), >>> defined at a.cpp
    [GeneratedRegex(
        @"^>>> (referenced by|defined at) ([^(]+ \()?(?<file>([A-Za-z]:)?[^:()]+?)(:(?<line>\d+))?\)?$",
        RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex LinkerPlace();

    // A name with a space is not taken: "see MODULE.csx: there" is a sentence.
    [GeneratedRegex(
        @"^(?<file>[^\s:]+(\.csx|\.txt|\.list|\.tazelignore)|\.tazelignore)(:(?<line>\d+)(:(?<column>\d+))?|: (?<line>\d+))?: ((?<code>CS\d+): )?(?<text>.+)$",
        RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex ProjectPlace();
}

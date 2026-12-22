// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Canonique.Tazel.Dsl.Configuration;
using Canonique.Tazel.Dsl.Custom;
using Canonique.Tazel.Dsl.Custom.Lexer;
using Canonique.Tazel.Output;

namespace Canonique.Tazel.Dsl.Options;

/// <summary>
/// Reads <c>ferme_options.txt</c>, the settings of <c>tazel ferme</c>: <c>name: value;</c>, with the comments, strings,
/// conditions and includes of <c>tazel_options.txt</c>. It knows the names; what the values mean is for
/// <c>tazel-ferme</c>, which checks those of the command line the same way.
/// </summary>
internal static class FermeOptionsFile
{
    /// <summary>The name of the file.</summary>
    public const string FileName = "ferme_options.txt";

    /// <summary>The settings, each of them also an option of the command line.</summary>
    public static IReadOnlyList<string> Names { get; } =
        ["directory", "listen", "certificate", "certificate-key", "anonymous", "instance", "max-size", "max-blob-size"];

    /// <summary>Those that name a file or a directory: in a file relative to it, an included one too, on the command line to the current directory.</summary>
    public static IReadOnlyList<string> Paths { get; } = ["directory", "certificate", "certificate-key"];

    /// <summary>The settings <paramref name="file"/> gives, with full paths.</summary>
    /// <exception cref="TazelOptionsException">The file cannot be read, or says something else.</exception>
    public static IReadOnlyDictionary<string, string> Read(string file)
    {
        var full = Path.GetFullPath(file);
        string text;
        IReadOnlyList<Token> tokens;
        try
        {
            text = File.ReadAllText(full);
            tokens = ConfigurationResolver.Resolve(full, full, text, ConfigurationFamily.Ferme, ConfigurationContext.ForThisMachine().ForItself());
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException)
        {
            throw new TazelOptionsException($"{full} could not be read: {problem.Message}", problem);
        }
        catch (CustomCommandsException error)
        {
            throw error.Diagnostic is { } diagnostic ? new TazelOptionsException(diagnostic) : new TazelOptionsException(error.Message, error);
        }

        TazelOptionsException Fail(string code, int at, string message, string help) =>
            at < tokens.Count
                ? new(Diagnostic.AtToken(code, text, full, tokens[at], message, "here", help, "A farm runs on fences and semicolons."))
                : new(Diagnostic.After(code, text, full, tokens[^1], message, "after this", help, "A farm runs on fences and semicolons."));

        var settings = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < tokens.Count; i += 4)
        {
            var name = tokens[i].Text;
            if (tokens[i].Kind != TokenKind.Name || !Names.Contains(name, StringComparer.Ordinal))
            {
                throw Fail(ErrorCodes.OptionsUnknown, i, $"'{name}' is not a setting of a Ferme",
                    Cli.Suggestions.Nearest(name, Names) is { } near ? $"did you mean {near}?" : $"the settings are {string.Join(", ", Names)}");
            }

            if (i + 1 >= tokens.Count || tokens[i + 1].Kind != TokenKind.Colon)
            {
                throw Fail(ErrorCodes.OptionsNoColon, i + 1, $"expected ':' after {name}", "a setting is: name: value;");
            }

            if (i + 2 >= tokens.Count || tokens[i + 2].Kind is not (TokenKind.Name or TokenKind.String))
            {
                throw Fail(ErrorCodes.OptionsNoValue, i + 2, $"expected a value for {name}", $"for example {name}: \"...\";");
            }

            // The last setting may end the file without a ';'.
            if (i + 3 < tokens.Count && tokens[i + 3].Kind != TokenKind.Semicolon)
            {
                throw Fail(ErrorCodes.OptionsNoSemicolon, i + 3, $"expected ';' after the value of {name}", "a value with other signs than letters, digits, '-' and '_' goes in quotes");
            }

            var value = tokens[i + 2].Text;
            if (!settings.TryAdd(name, Paths.Contains(name, StringComparer.Ordinal) ? Path.GetFullPath(value, Path.GetDirectoryName(Path.GetFullPath(tokens[i + 2].Origin?.File ?? full))!) : value))
            {
                throw Fail(ErrorCodes.OptionsTwice, i, $"{name} is set twice", "keep one of them");
            }
        }

        return settings;
    }
}

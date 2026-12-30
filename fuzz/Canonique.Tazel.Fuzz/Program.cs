// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Text;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Custom;
using Canonique.Tazel.Dsl.Custom.Parser;
using Canonique.Tazel.Dsl.Options;
using Canonique.Tazel.INI;
using Canonique.Tazel.Label;
using Canonique.Tazel.Project;
using SharpFuzz;

namespace Canonique.Tazel.Fuzz;

/// <summary>
/// The readers of what a user writes, under libFuzzer: <c>Canonique.Tazel.Fuzz &lt;target&gt;</c> with the libFuzzer
/// options after it, from libfuzzer-dotnet. Each target may refuse its input with the exception of its kind, and must
/// do nothing else: no other exception, no hang, no crash.
/// </summary>
public static class Program
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>The fuzz targets by name.</summary>
    public static readonly IReadOnlyList<string> Targets = ["custom", "options", "envs", "label", "depfile", "command-line", "license", "registries", "ini"];

    /// <summary>Runs one target on the inputs libFuzzer gives.</summary>
    public static void Main(string[] arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        Action<string> target = (arguments.Length > 0 ? arguments[0] : "") switch
        {
            "custom" => text => Refused<CustomCommandsException>(() => CustomParser.Parse(text)),
            "options" => text => Refused<TazelOptionsException>(() => TazelOptionsFile.Parse(text)),
            "envs" => text => Refused<CustomCommandsException>(() => Dsl.Envs.TazelEnvsFile.Parse(text)),
            "label" => text => Refused<LabelException>(() => Labels.Selection(text, PackageId.Root)),
            "depfile" => text => Depfiles.Inputs(text),
            "command-line" => text => Refused<CommandLineException>(() => CommandLine.Parse(text.Split('\n'))),
            "license" => text => Refused<Project.LicenseException>(() => Project.SpdxLicenses.Check(text, "MODULE.csx")),
            "registries" => text => Refused<CustomCommandsException>(() => Dsl.Registries.TazelRegistriesFile.Parse(text, "fuzz.txt", _ => null)),
            "ini" => text => Refused<IniException>(() => IniParser.Parse(text, "fuzz.txt")),
            _ => throw new ArgumentException($"the targets are {string.Join(", ", Targets)}", nameof(arguments)),
        };
        Fuzzer.LibFuzzer.Run(span =>
        {
            string text;
            try
            {
                text = StrictUtf8.GetString(span);
            }
            catch (DecoderFallbackException)
            {
                return;
            }

            target(text);
        });
    }

    private static void Refused<TException>(Action read)
        where TException : Exception
    {
        try
        {
            read();
        }
        catch (TException)
        {
            // A refusal with a message is what a reader does with what it cannot take.
        }
    }
}

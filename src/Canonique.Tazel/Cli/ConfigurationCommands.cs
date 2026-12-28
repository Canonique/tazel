// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Configuration;
using Canonique.Tazel.Dsl.Custom;
using Canonique.Tazel.Dsl.Custom.Lexer;
using Canonique.Tazel.Dsl.Custom.Parser;
using Canonique.Tazel.Dsl.Envs;
using Canonique.Tazel.Dsl.Options;
using Canonique.Tazel.Output;

namespace Canonique.Tazel.Cli;

/// <summary>The kinds of text files the configuration commands work on.</summary>
internal enum ConfigurationKind
{
    Options,
    Custom,
    Envs,
}

/// <summary><c>tazel options</c>: validate, get, what-is or update.</summary>
internal sealed record OptionsCommand(OutputOptions Output, string Action, string? Name, string? Value, LayerKind? Scope, bool Create)
    : Command(Output);

/// <summary><c>tazel custom-cmds validate</c> and <c>tazel envs validate</c>.</summary>
internal sealed record ValidateCommand(OutputOptions Output, ConfigurationKind Kind, LayerKind? Scope) : Command(Output);

/// <summary>What <c>tazel options what-is</c> says of an option.</summary>
internal sealed record OptionSchema(string Name, string Type, string Default, string Meaning);

/// <summary>The commands that read and write the text files: what each layer holds, and checking them.</summary>
internal sealed class ConfigurationCommands(Reporter reporter, string workingDirectory)
{
    /// <summary>A file as messages show it: from <paramref name="directory"/> when it is below it.</summary>
    internal static string ShownFrom(string directory, string file)
    {
        var relative = Path.GetRelativePath(directory, file);
        return relative.StartsWith("..", StringComparison.Ordinal) ? file : relative.Replace('\\', '/');
    }

    private string Shown(string file) => ShownFrom(workingDirectory, file);

    /// <summary>The options of tazel_options.txt, as tazel options what-is explains them.</summary>
    internal static IReadOnlyList<OptionSchema> Schema { get; } =
    [
        new("sandboxing-with-microvm", "true or false", "false",
            "Whether what a project brings to run, the build and custom commands among it, runs inside a MicroVM. true in any " +
            "layer stays true: no layer above and no command line turns it off."),
        new("microvm-network", "true or false", "false", "Whether the MicroVM reaches the network."),
        new("microvm-memory", "auto, or a whole number of MiB from 256 to 1048576", "auto", "The memory of the MicroVM."),
        new("microvm-cpus", "auto, or a whole number from 1 to 256", "auto", "The processors of the MicroVM."),
        new("platform", "a platform name, as --platform takes it", "this machine's",
            "The platform commands build for unless --platform names one. It is chosen before what depends on target_system " +
            "is read, so it may not be set inside a condition on target_system."),
        new("trash-max-age", "a whole number of days from 0 to 36500", "30",
            "The automatic Trash GC removes entries older than this. Only the user's own tazel_options.txt may set it."),
        new("trash-max-size", "a whole number of MiB from 0 to 16777216", "10240",
            "The automatic Trash GC removes the oldest entries while the Trash holds more. Only the user's own " +
            "tazel_options.txt may set it."),
        new("dotnet-settings", "a list of strings, Name=Value each: [ \"GCHeapHardLimit=512M\" ]", "none",
            "Settings of the .NET runtime of the Tazel process, merged name by name across the layers, before those of " +
            "--dotnet-settings. tazel help dotnet --long lists the thirteen."),
        new("local-resources", "a list of strings, Name=Value each: [ \"CPU=host-cpus-1\" \"Memory=48G\" ]",
            "CPU=host-cpus, Memory=host-ram*0.67",
            "What local actions may use at once: CPU, Memory, or a resource a target declares. A value is a number (a size " +
            "for Memory), or host-cpus, host-cores or host-ram, with -<number> or *<number> after it if you like. Merged " +
            "name by name across the layers, before those of --local-resources."),
        new("working-set", "a list of module-relative paths or \"auto\": [ \"src/app\" \"libs/core\" ]", "none",
            "Focus Celeste working-set paths (or \"auto\" to derive from requested target packages), applied before --working-set."),
        new("working-set-strict", "true or false", "false",
            "Fail the build immediately when an external edit intersects the Focus Celeste verification set. Valid only with a non-empty working-set."),
        new("source-digests", "true or false", "false",
            "Whether Clang writes a digest of each source into debug information. A debugger sees by it that a source is not " +
            "the one of the program. With it, an edited comment compiles every file that reads it again. GCC writes none."),
        new("start-daemon", "true or false", "true",
            "Whether build, test and query start the daemon when none runs. One that runs is used all the same; TAZEL_DAEMON=off " +
            "keeps a command from that. Only the user's own tazel_options.txt may set it."),
    ];

    public int Options(OptionsCommand command) => command.Action switch
    {
        "validate" => Validate(ConfigurationKind.Options, command.Scope),
        "get" => OptionGet(command.Name!, command.Scope),
        "what-is" => OptionWhatIs(command.Name!),
        _ => OptionUpdate(command.Name!, command.Value!, command.Scope, command.Create),
    };

    private static string FileName(ConfigurationKind kind) => kind switch
    {
        ConfigurationKind.Options => TazelOptions.FileName,
        ConfigurationKind.Custom => CustomCommandFiles.FileName,
        _ => TazelEnvsFile.FileName,
    };

    // The layers of one kind here, or only the one a scope flag names.
    private IReadOnlyList<Layer> Layers(ConfigurationKind kind, LayerKind? scope)
    {
        try
        {
            var all = ConfigurationLayers.For(FileName(kind), workingDirectory);
            if (scope is not { } only)
            {
                return all;
            }

            var file = ConfigurationLayers.FileOf(only, FileName(kind), workingDirectory);
            return File.Exists(file) ? [new Layer(only, file)] : [];
        }
        catch (ConfigurationHomeException error)
        {
            throw new CommandLineException(error.Message, error);
        }
    }

    /// <summary>
    /// Reads every layer of a kind as the command that uses it would, includes and conditions resolved, and says
    /// which it checked. Nothing runs: no shell line of tazel_envs.txt, no program, no project file.
    /// </summary>
    public int Validate(ConfigurationKind kind, LayerKind? scope)
    {
        var layers = Layers(kind, scope);
        if (layers.Count == 0)
        {
            reporter.Plain($"no {FileName(kind)} holds here{(scope is null ? "" : " in that layer")}; there is nothing to check");
            return 0;
        }

        var (options, _) = kind == ConfigurationKind.Options ? (new TazelOptions(), (string?)null) : TazelOptionsFile.Effective(workingDirectory);
        var context = ConfigurationContext.ForThisMachine() with
        {
            Target = SystemFacts.Of(options.Platform ?? Driver.Host.Platform),
        };
        foreach (var layer in layers)
        {
            var text = File.ReadAllText(layer.File);
            switch (kind)
            {
                case ConfigurationKind.Options:
                    TazelOptionsFile.Parse(text, Shown(layer.File), layer.File);
                    break;
                case ConfigurationKind.Custom:
                    CustomParser.Parse(text, Shown(layer.File), layer.File, context);
                    break;
                default:
                    TazelEnvsFile.Parse(text, Shown(layer.File), layer.File, context);
                    break;
            }

            reporter.Plain($"valid: {Shown(layer.File)} ({layer.Description})");
        }

        reporter.Status("every branch of .if was checked; the files of branches not taken on this machine were not opened");
        return 0;
    }

    private int OptionGet(string name, LayerKind? scope)
    {
        CheckName(name);
        if (scope is { } only)
        {
            var layers = Layers(ConfigurationKind.Options, only);
            var layer = layers.Count > 0 ? layers[0] : null;
            if (layer is null)
            {
                reporter.Plain($"{name}: not set (no {TazelOptions.FileName} in that layer)");
                return 0;
            }

            var machine = ConfigurationContext.ForThisMachine();
            var (one, keys) = TazelOptionsFile.Read(File.ReadAllText(layer.File), Shown(layer.File), layer.File, machine.ForItself());
            reporter.Plain(keys.Contains(name) ? $"{name}: {Shown(one, name)}" : $"{name}: not set in {Shown(layer.File)}");
            return 0;
        }

        var layered = TazelOptionsFile.Layered(workingDirectory);
        var origin = layered.Origins.TryGetValue(name, out var from) ? $"{Shown(from.File)}, {from.Description}" : "default";
        reporter.Plain($"{name}: {Shown(layered.Options, name)} ({origin})");
        return 0;
    }

    private static string Shown(TazelOptions options, string name) => name switch
    {
        "sandboxing-with-microvm" => options.SandboxingWithMicroVM ? "true" : "false",
        "microvm-network" => options.MicroVMNetwork ? "true" : "false",
        "microvm-memory" => options.MicroVMMemory.Amount?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "auto",
        "microvm-cpus" => options.MicroVMCpus.Amount?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "auto",
        "platform" => options.Platform?.Name() ?? $"this machine's, {Driver.Host.Platform.Name()}",
        "local-resources" => options.LocalResources.Count == 0 ? "none"
            : "[ " + string.Join(' ', options.LocalResources.Select(r => $"\"{r.Name}={r.Value}\"")) + " ]",
        "working-set" => options.WorkingSet.Count == 0 ? "none"
            : "[ " + string.Join(' ', options.WorkingSet.Select(entry => $"\"{entry}\"")) + " ]",
        "working-set-strict" => options.WorkingSetStrict ? "true" : "false",
        "source-digests" => options.SourceDigests ? "true" : "false",
        _ => options.DotnetSettings.Count == 0 ? "none"
            : "[ " + string.Join(' ', Runtime.DotnetSettings.Effective(options.DotnetSettings, []).Values.Select(s => $"\"{s.Name}={Value(s)}\"")) + " ]",
    };

    private static string Value(Runtime.DotnetSetting setting) => Convert.ToString(setting.Value, System.Globalization.CultureInfo.InvariantCulture)!;

    private int OptionWhatIs(string name)
    {
        var schema = CheckName(name);
        reporter.Strong(schema.Name);
        reporter.Plain($"type: {schema.Type}");
        reporter.Plain($"default: {schema.Default}");
        reporter.Plain(schema.Meaning);
        return 0;
    }

    private static OptionSchema CheckName(string name) => Schema.FirstOrDefault(option => option.Name == name)
        ?? throw new CommandLineException($"'{name}' is not an option of {TazelOptions.FileName}" +
            (Suggestions.Nearest(name, Schema.Select(option => option.Name)) is { } near ? $"; did you mean {near}?" : ""));

    /// <summary>
    /// Sets one option in one file, ./tazel_options.txt or the user's or the project's: the value of its entry is
    /// replaced where it stands, or the entry is added at the end, and the rest of the file is kept as it was. An
    /// option set inside .if or in an included file is left for a person to edit. The file is written beside itself
    /// and moved into place, under a lock other Tazel processes wait for.
    /// </summary>
    private int OptionUpdate(string name, string value, LayerKind? scope, bool create)
    {
        CheckName(name);
        var written = name is "dotnet-settings" or "local-resources" or "working-set"
            ? "[ " + string.Join(' ', SplitList(value).Select(entry => $"\"{entry}\"")) + " ]"
            : value;
        string file;
        try
        {
            file = ConfigurationLayers.FileOf(scope ?? LayerKind.Local, TazelOptions.FileName, workingDirectory, create);
        }
        catch (ConfigurationHomeException error)
        {
            throw new CommandLineException(error.Message, error);
        }

        if (!File.Exists(file) && !create)
        {
            throw new CommandLineException($"there is no {file}; add --create to make it");
        }

        // The value must be one the option takes.
        TazelOptionsFile.Parse($"{name}: {written};", "the new value", Path.Combine(Path.GetTempPath(), TazelOptions.FileName));
        using var held = Lock(file);
        var text = File.Exists(file) ? File.ReadAllText(file) : "";
        var updated = Edited(text, file, name, written);
        TazelOptionsFile.Parse(updated, Shown(file), file);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var partial = $"{file}.{Guid.NewGuid():N}.partial";
        File.WriteAllText(partial, updated, new UTF8Encoding(false));
        File.Move(partial, file, overwrite: true);
        reporter.Success($"{name}: {written} in {Shown(file)}");
        return 0;
    }

    // The text with the entry of name set to written: replaced where it stands, or added at the end.
    // The text with the entry of name set to written: replaced where it stands, or added at the end.
    private string Edited(string text, string file, string name, string written)
    {
        var tokens = new CustomLexer(text, Shown(file)).Tokens();
        var found = Entries(tokens, name);
        if (found.Exists(entry => entry.Depth > 0))
        {
            throw new CommandLineException($"{Shown(file)} sets {name} inside .if; edit it there by hand");
        }

        return found.Count switch
        {
            0 => Appended(text, file, tokens, name, written),
            1 => Replaced(text, file, tokens, found[0].Index, name, written),
            _ => throw new CommandLineException($"{Shown(file)} sets {name} {found.Count} times; keep one by hand first"),
        };
    }

    // Where entries named name start, with how deep in .if each stands.
    private static List<(int Index, int Depth)> Entries(IReadOnlyList<Token> tokens, string name)
    {
        var depth = 0;
        var found = new List<(int Index, int Depth)>();
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Kind == TokenKind.Directive)
            {
                depth += token.Text switch { "if" => 1, "end" => -1, _ => 0 };
            }
            else if (StartsEntry(tokens, i) && token.Kind == TokenKind.Name && token.Text == name &&
                     i + 1 < tokens.Count && tokens[i + 1].Kind == TokenKind.Colon)
            {
                found.Add((i, depth));
            }
        }

        return found;
    }

    private static bool StartsEntry(IReadOnlyList<Token> tokens, int i) =>
        i == 0 || tokens[i - 1].Kind is TokenKind.Semicolon or TokenKind.Directive;

    // The entry added at the end, after a ';' the last entry may have left out.
    private string Appended(string text, string file, IReadOnlyList<Token> tokens, string name, string written)
    {
        var (_, keys) = TazelOptionsFile.Read(text, Shown(file), file, ConfigurationContext.ForThisMachine().ForItself());
        if (keys.Contains(name))
        {
            throw new CommandLineException($"{name} is set in a file that {Shown(file)} includes; edit that file");
        }

        var last = tokens.LastOrDefault(token => token.Kind != TokenKind.Directive);
        var trimmed = text.TrimEnd();
        var needsSemicolon = last is { Kind: not TokenKind.Semicolon } && !trimmed.EndsWith(';');
        var join = trimmed.Length == 0 ? "" : needsSemicolon ? ";\n" : "\n";
        return trimmed + join + $"{name}: {written};\n";
    }

    // The value of the entry at index replaced: from after the ':' to the ';', or the end of the file for the last.
    private string Replaced(string text, string file, IReadOnlyList<Token> tokens, int index, string name, string written)
    {
        var first = index + 2;
        if (first >= tokens.Count || tokens[first].Kind == TokenKind.Semicolon)
        {
            throw new CommandLineException($"{Shown(file)} sets {name} with no value; give it one by hand first");
        }

        var count = tokens.Skip(first).TakeWhile(token => token.Kind != TokenKind.Semicolon).Count();
        var start = Offset(text, tokens[first]);
        var endToken = tokens[first + count - 1];
        var end = Offset(text, endToken) + endToken.Text.Length + (endToken.Kind == TokenKind.String ? 2 : 0);
        return text[..start] + written + text[end..];
    }

    // The offset in text of where a token starts.
    private static int Offset(string text, Token token)
    {
        var offset = 0;
        for (var line = 1; line < token.Line; line++)
        {
            offset = text.IndexOf('\n', offset) + 1;
        }

        return offset + token.Column - 1;
    }

    private static List<string> SplitList(string value) => [.. CommandLine.SplitList(value)];

    // An OS lock on the file's lock in TAZEL_HOME/Locks, released when this process ends, however it ends.
    private static FileStream Lock(string file)
    {
        var locks = Path.Combine(TazelHome.Directory(), "Locks");
        Directory.CreateDirectory(locks);
        var name = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(file))))[..16];
        var path = Path.Combine(locks, $"options-{name}.lock");
        // Another Tazel holds it: wait for it, five seconds at most, then say so.
        const int Attempts = 100;
        for (var attempt = 1; attempt < Attempts; attempt++)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                System.Threading.Thread.Sleep(50);
            }
        }

        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }
}

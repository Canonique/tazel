// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Label;
using Canonique.Tazel.Dsl.Options;
using Canonique.Tazel.Output;

namespace Canonique.Tazel.Cli;

/// <summary>
/// Reads command lines by hand, into typed values. Long options take their value after whitespace, <c>=</c> or
/// <c>:</c>; short options also joined (<c>-hbuild</c> is not an option, as <c>-h</c> takes none). A list is
/// accepted only after <c>=</c> or <c>:</c>, separated by commas with no spaces; <c>\,</c> is a comma of a value.
/// Options may stand anywhere before <c>--</c>.
/// </summary>
internal static class CommandLine
{
    /// <summary>The commands, as <c>tazel help</c> lists them.</summary>
    public static IReadOnlyList<string> Commands { get; } =
        ["build", "run", "test", "coverage", "dist", "query", "cquery", "aquery", "new", "init", "git", "log", "doctor", "dump", "ide", "mod", "update", "fetch", "vendor", "clean", "trash", "trace", "package", "push", "yank", "custom", "exec", "prompt",
            "cache", "explain", "version", "help", "license", "shell-completion", "dotnet", "limited-time", "settings", "options", "custom-cmds", "envs", "tool", "ignore", "registries", "toolchain", "ferme", "plugin", "login", "logout", "doc", "machine-readable"];

    private static readonly string[] Building = ["build", "run", "test", "coverage", "dist", "cquery", "aquery", "ide"];
    private static readonly string[] BuildSettingsScoped = [.. Building, "toolchain"];
    private static readonly string[] LockScoped = ["build", "run", "test", "coverage", "dist", "fetch", "mod", "update"];

    private static readonly OptionSpec[] Options =
    [
        new("color", OptionKind.Value, ["always", "auto", "never"]),
        new("progress", OptionKind.Value, ["always", "auto", "never"]),
        new("quiet", OptionKind.Flag, null),
        new("dotnet-settings", OptionKind.ListAlways, null),
        new("nouser-options", OptionKind.Flag, null),
        new("noproject-options", OptionKind.Flag, null),
        new("nooptions", OptionKind.Flag, null),
        new("user", OptionKind.Flag, null, "settings", "options", "custom-cmds", "envs", "registries"),
        new("project", OptionKind.Flag, null, "settings", "options", "custom-cmds", "envs"),
        new("local", OptionKind.Flag, null, "settings", "options", "custom-cmds", "envs"),
        new("create", OptionKind.Flag, null, "options"),
        new("properties", OptionKind.ListAlways, null, "ferme", "registries", "settings"),
        new("mirrors", OptionKind.ListAlways, null, "registries"),
        new("output-dir", OptionKind.Value, null, "tool", "package", "dist"),
        new("bundle", OptionKind.Value, null, "dist"),
        new("allow-partial", OptionKind.Flag, null, "dist"),
        new("allow-missing-license-text", OptionKind.Flag, null, "dist"),
        new("keep-symbols", OptionKind.Flag, null, "dist"),
        new("check-reproducible", OptionKind.Flag, null, "dist"),
        new("sign", OptionKind.Value, null, "dist"),
        new("remote", OptionKind.Flag, null, "cache"),
        new("dry-run", OptionKind.Flag, null, "clean", "trash", "push"),
        new("nopath", OptionKind.Flag, null, "prompt"),
        new("allow-programs", OptionKind.Flag, null, "plugin"),
        new("api", OptionKind.Value, null, "login", "logout", "plugin"),
        new("registry", OptionKind.Value, null, "login", "logout", "push", "yank"),
        new("reason", OptionKind.Value, null, "plugin", "yank"),
        new("undo", OptionKind.Flag, null, "yank"),
        new("manifest", OptionKind.Value, null, "plugin"),
        new("sbom", OptionKind.Value, null, "plugin"),
        new("from", OptionKind.Value, null, "ignore"),
        new("older-than", OptionKind.Value, null, "trash"),
        new("options-file", OptionKind.Value, null, "ferme"),
        .. FermeOptionsFile.Server.Names.Union(FermeOptionsFile.Worker.Names, StringComparer.Ordinal)
            .Where(name => name != "properties")
            .Select(name => new OptionSpec(name, OptionKind.Value, null, "ferme")),
        new("scopes", OptionKind.Value, null, "ferme"),
        new("force", OptionKind.Flag, null, "new", "init"),
        new("list", OptionKind.Flag, null, "package"),
        new("allow-dirty", OptionKind.Flag, null, "package", "push"),
        new("noverify", OptionKind.Flag, null, "push"),
        new("verbose", OptionKind.Flag, null, "version"),
        new("message-format", OptionKind.Value, ["rich-stdio", "script-friendly-stdio", "jsonl", "xml"]),
        new("message-language", OptionKind.Value, ["auto", "en-us", "fr-fr", "pt-br", "de-de", "ko-kr", "zu-za", "en-au", "ru-ru"]),
        new("help", OptionKind.Flag, null),
        // Built-in name(s), or platform(s) of the module: label(s) or short name(s) of MODULE.csx; CommandMakers checks them.
        new("platform", OptionKind.List, null, [.. Building, "toolchain"]),
        new("mode", OptionKind.List, ["debug", "release"], Building),
        new("jobs", OptionKind.Value, null, Building),
        new("local-resources", OptionKind.ListAlways, null, [.. Building, "dump"]),
        new("working-set", OptionKind.ListAlways, null, Building),
        new("working-set-strict", OptionKind.Flag, null, Building),
        new("source-digests", OptionKind.Flag, null, Building),
        new("nosource-digests", OptionKind.Flag, null, Building),
        new("io-priority", OptionKind.Value, ["normal", "low", "idle"], Building),
        new("cpu-load-scheduling", OptionKind.Flag, null, Building),
        new("memory-load-scheduling", OptionKind.Flag, null, Building),
        new("keep-going", OptionKind.Flag, null, Building),
        new("recompile", OptionKind.Flag, null, "build", "run", "test", "coverage", "dist"),
        new("nocache", OptionKind.Flag, null, "build", "run", "test", "coverage", "dist"),
        new("remote-cache", OptionKind.Value, null, "build", "run", "test", "coverage", "dist"),
        new("remote-executor", OptionKind.Value, null, "build", "run", "test", "coverage", "dist"),
        new("noremote", OptionKind.Flag, null, "build", "run", "test", "coverage", "dist"),
        new("remote-download-outputs", OptionKind.Value, ["all", "toplevel", "minimal"], "build", "run", "test", "coverage", "dist"),
        new("remote-jobs", OptionKind.Value, null, "build", "run", "test", "coverage", "dist"),
        new("remote-required", OptionKind.Flag, null, "build", "run", "test", "coverage", "dist"),
        new("remote-instance-name", OptionKind.Value, null, "build", "run", "test", "coverage", "dist"),
        new("remote-header", OptionKind.Value, null, "build", "run", "test", "coverage", "dist"),
        new("remote-cache-header", OptionKind.Value, null, "build", "run", "test", "coverage", "dist"),
        new("remote-exec-header", OptionKind.Value, null, "build", "run", "test", "coverage", "dist"),
        new("remote-timeout", OptionKind.Value, null, "build", "run", "test", "coverage", "dist"),
        new("remote-accept-cached", OptionKind.Flag, null, "build", "run", "test", "coverage", "dist"),
        new("noremote-accept-cached", OptionKind.Flag, null, "build", "run", "test", "coverage", "dist"),
        new("remote-upload-local-results", OptionKind.Flag, null, "build", "run", "test", "coverage", "dist"),
        new("noremote-upload-local-results", OptionKind.Flag, null, "build", "run", "test", "coverage", "dist"),
        new("remote-retries", OptionKind.Value, null, "build", "run", "test", "coverage", "dist"),
        new("remote-local-fallback", OptionKind.Flag, null, "build", "run", "test", "coverage", "dist"),
        new("noremote-local-fallback", OptionKind.Flag, null, "build", "run", "test", "coverage", "dist"),
        new("remote-cache-compression", OptionKind.Flag, null, "build", "run", "test", "coverage", "dist"),
        new("noremote-cache-compression", OptionKind.Flag, null, "build", "run", "test", "coverage", "dist"),
        new("remote-default-exec-properties", OptionKind.Value, null, "build", "run", "test", "coverage", "dist"),
        new("remote-max-connections", OptionKind.Value, null, "build", "run", "test", "coverage", "dist"),
        new("remote-proxy", OptionKind.Value, null, "build", "run", "test", "coverage", "dist"),
        new("remote-print-execution-messages", OptionKind.Value, ["failure", "success", "all"], "build", "run", "test", "coverage", "dist"),
        new("test-arg", OptionKind.Value, null, "test", "coverage"),
        new("test-env", OptionKind.Value, null, "test", "coverage"),
        new("test-filter", OptionKind.Value, null, "test", "coverage"),
        new("test-timeout", OptionKind.Value, null, "test", "coverage"),
        new("local-test-jobs", OptionKind.Value, null, "test", "coverage"),
        new("runs-per-test", OptionKind.Value, null, "test", "coverage"),
        new("since", OptionKind.Value, null, "build", "test", "coverage", "query"),
        new("print-command", OptionKind.Flag, null, "run"),
        new("flaky-test-attempts", OptionKind.Value, null, "test", "coverage"),
        new("test-output", OptionKind.Value, ["summary", "errors", "all", "streamed"], "test", "coverage"),
        new("test-summary", OptionKind.Value, ["short", "terse", "detailed", "none"], "test", "coverage"),
        new("test-keep-going", OptionKind.Flag, null, "test", "coverage"),
        new("notest-keep-going", OptionKind.Flag, null, "test", "coverage"),
        new("cache-test-results", OptionKind.Value, ["auto", "yes", "no"], "test", "coverage"),
        new("nocache-test-results", OptionKind.Flag, null, "test", "coverage"),
        new("test-failed-first", OptionKind.Flag, null, "test", "coverage"),
        new("test-only-failed", OptionKind.Flag, null, "test", "coverage"),
        new("test-tag-filters", OptionKind.Value, null, "test", "coverage"),
        new("test-size-filters", OptionKind.Value, null, "test", "coverage"),
        new("locked", OptionKind.Flag, null, LockScoped),
        new("frozen", OptionKind.Flag, null, LockScoped),
        new("offline", OptionKind.Flag, null, LockScoped),
        new("all-features", OptionKind.Flag, null, "mod"),
        new("duplicates", OptionKind.Flag, null, "mod"),
        new("invert", OptionKind.Value, null, "mod"),
        new("depth", OptionKind.Value, null, "mod"),
        new("path", OptionKind.Value, null, "mod"),
        new("format", OptionKind.Value, ["text", "markdown", "proto", "json"], "mod", "machine-readable"),
        new("feature", OptionKind.List, null, Building),
        new("nofeature", OptionKind.List, null, Building),
        new("compiler-options", OptionKind.List, null, Building),
        new("c-compiler-options", OptionKind.List, null, Building),
        new("cpp-compiler-options", OptionKind.List, null, Building),
        new("linker-options", OptionKind.List, null, Building),
        new("zig-compiler-options", OptionKind.List, null, Building),
        new("expunge", OptionKind.Flag, null, "clean"),
        new("short", OptionKind.Flag, null, "help", "explain", "doc"),
        new("long", OptionKind.Flag, null, "help", "explain", "doc"),
        new("algorithm", OptionKind.Value, ["ed25519+ml-dsa-65", "ml-dsa", "ml-dsa-65", "ml-dsa-87", "ed25519", "ecdsa-p384", "ml-kem-768"], "cache"),
        new("cadre-celeste", OptionKind.Value, DumpCommands.CadreCelesteViews, "dump"),
        new("daemon", OptionKind.Value, ["true", "false"], "dump"),
        new("watcher", OptionKind.Value, ["true", "false"], "dump"),
        new("scripts", OptionKind.Value, ["true", "false"], "dump"),
        new("executor", OptionKind.Value, ["true", "false"], "dump"),
        new("memory", OptionKind.Value, ["true", "false"], "dump"),
        new("filter", OptionKind.Value, null, "dump"),
        new("label", OptionKind.Value, null, "dump"),
        new("output", OptionKind.Value, null, "query", "cquery", "aquery", "license", "version", "dump", "ide", "trace", "machine-readable"),
    ];

    /// <summary>
    /// Names an option had before 0.8.0, and the option each now stands for. They keep working through 0.8.x and 0.9.x
    /// with a warning, and are removed in 1.0.0.
    /// </summary>
    /// <summary>Every option of the command line, for <c>tazel machine-readable cli</c>.</summary>
    internal static IReadOnlyList<OptionSpec> OptionSpecs => Options;

    /// <summary>The former names of options that still work with a warning, each with its new name.</summary>
    internal static IReadOnlyDictionary<string, string> RenamedOptions => Renamed;

    /// <summary>The former names of commands that still work with a warning until 1.0.0, each with its new name.</summary>
    internal static IReadOnlyDictionary<string, string> RenamedCommandNames => RenamedCommands;

    private static readonly Dictionary<string, string> Renamed = new(StringComparer.Ordinal)
    {
        ["no-cache"] = "nocache",
        ["no-remote"] = "noremote",
        ["no-feature"] = "nofeature",
        ["remote-download"] = "remote-download-outputs",
    };

    private static readonly Dictionary<string, string> RenamedCommands = new(StringComparer.Ordinal)
    {
        ["modules"] = "mod",
        ["plugins"] = "plugin",
    };

    /// <summary>Reads <paramref name="arguments"/>.</summary>
    public static Command Parse(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var scanned = Scan(arguments);
        // Every --dotnet-settings, in order, each entry checked here; on a name given twice the last wins later.
        var settings = scanned.Seen.Where(entry => entry.Option.Long == "dotnet-settings")
            .SelectMany(entry => entry.Values)
            .Select(entry =>
            {
                try
                {
                    return Runtime.DotnetSettings.Parse(entry, "--dotnet-settings");
                }
                catch (Runtime.DotnetSettingsException error)
                {
                    throw new CommandLineException(error.Message, error);
                }
            })
            .ToList();
        var warnings = new List<string>();
        if (scanned.WrittenCommand is { } oldCommand)
        {
            warnings.Add($"tazel {oldCommand} is deprecated and is removed in Tazel 1.0.0; use tazel {scanned.Command}");
        }

        warnings.AddRange(scanned.Seen.Select(entry => entry.Written)
            .Where(written => written.StartsWith("--", StringComparison.Ordinal) && Renamed.ContainsKey(written[2..]))
            .Distinct(StringComparer.Ordinal)
            .Select(written => $"{written} is deprecated and is removed in Tazel 1.0.0; use --{Renamed[written[2..]]}"));
        if (scanned.Has("options-file"))
        {
            warnings.Add("--options-file does nothing and is removed in Tazel 1.0.0; the settings belong in $TAZEL_HOME/User/ferme_settings.txt");
        }

        var skipped = (scanned.Has("nouser-options") ? Dsl.Options.SkippedOptions.User : Dsl.Options.SkippedOptions.None) |
                      (scanned.Has("noproject-options") ? Dsl.Options.SkippedOptions.Project : Dsl.Options.SkippedOptions.None) |
                      (scanned.Has("nooptions") ? Dsl.Options.SkippedOptions.All : Dsl.Options.SkippedOptions.None);
        var built = Make(scanned);
        if (built.Warnings.Count > 0)
        {
            warnings.AddRange(built.Warnings);
        }

        return warnings.Count == 0
            ? built with { DotnetSettings = settings, SkippedOptions = skipped }
            : built with { DotnetSettings = settings, SkippedOptions = skipped, Warnings = warnings };
    }

    private static Command Make(ScannedCommand scanned)
    {
        var command = scanned.Command;
        RemapShortOutput(scanned, command);
        var unscoped = scanned.Seen.FirstOrDefault(entry =>
            entry.Option.Scope.Length > 0 && !entry.Option.Scope.Contains(command, StringComparer.Ordinal));
        if (unscoped.Option is not null)
        {
            throw new CommandLineException($"{unscoped.Written} is not an option of tazel {command}");
        }

        if (scanned.Settings.Count > 0 && !BuildSettingsScoped.Contains(command, StringComparer.Ordinal))
        {
            throw new CommandLineException($"{scanned.Settings[0].Written} is not an option of tazel {command}");
        }

        var output = OutputOf(scanned);
        if (scanned.Has("help") && command != "help")
        {
            return new HelpCommand(output, command);
        }

        var allowsDashFile = command == "plugin" && scanned.Positional is ["push"];
        if (scanned.AfterDashes.Count > 0 && command is not ("run" or "exec") && !allowsDashFile)
        {
            throw new CommandLineException($"tazel {command} takes nothing after --; only tazel run, tazel exec, and tazel plugin push accept arguments after --");
        }

        return CommandMakers.Build(scanned, output);
    }

    // -o means --output for tazel license/version/dump/ide and --output-dir for tazel tool/package.
    private static void RemapShortOutput(ScannedCommand scanned, string command)
    {
        if (command is not ("license" or "version" or "dump" or "ide"))
        {
            return;
        }

        var outputOption = Options.First(o => o.Long == "output");
        for (var i = 0; i < scanned.Seen.Count; i++)
        {
            if (scanned.Seen[i].Written.StartsWith("-o", StringComparison.Ordinal))
            {
                scanned.Seen[i] = (outputOption, scanned.Seen[i].Values, scanned.Seen[i].Written);
            }
        }
    }

    private static OutputOptions OutputOf(ScannedCommand scanned) => new(
        ParseWhen(scanned.Last("color")),
        ParseWhen(scanned.Last("progress")),
        scanned.Has("quiet"),
        ParseFormat(scanned.Last("message-format")) ?? MessageFormat.RichStdio,
        ParseLanguage(scanned.Last("message-language")));

    private static void ReadOption(
        string argument,
        IReadOnlyList<string> arguments,
        ref int index,
        List<(OptionSpec, List<string>, string)> seen,
        List<BuildSettingOverride> buildSettings)
    {
        if (IsBuildSettingArgument(argument))
        {
            ReadBuildSetting(argument, buildSettings);
        }
        else if (argument.StartsWith("--", StringComparison.Ordinal))
        {
            ReadLong(argument, arguments, ref index, seen);
        }
        else
        {
            ReadShort(argument, arguments, ref index, seen);
        }
    }

    private static bool IsBuildSettingArgument(string argument) =>
        argument.StartsWith("--//", StringComparison.Ordinal) ||
        argument.StartsWith("--@", StringComparison.Ordinal) ||
        argument.StartsWith("--no//", StringComparison.Ordinal) ||
        argument.StartsWith("--no@", StringComparison.Ordinal);

    private static void ReadBuildSetting(string argument, List<BuildSettingOverride> buildSettings)
    {
        var isNegated = argument.StartsWith("--no//", StringComparison.Ordinal) ||
            argument.StartsWith("--no@", StringComparison.Ordinal);
        var rest = isNegated ? argument[4..] : argument[2..];
        var slashSlash = rest.StartsWith("//", StringComparison.Ordinal)
            ? 0
            : rest.IndexOf("//", StringComparison.Ordinal);
        if (slashSlash < 0 || (rest[0] == '@' && slashSlash <= 1))
        {
            throw new CommandLineException($"'{argument}' is not a valid build setting label");
        }

        var afterSlashes = rest[(slashSlash + 2)..];
        var firstColon = afterSlashes.IndexOf(':');
        if (firstColon < 0)
        {
            throw new CommandLineException($"'{argument}' is missing ':name'");
        }

        var afterFirstColon = afterSlashes[(firstColon + 1)..];
        var valueSep = afterFirstColon.IndexOfAny(['=', ':']);
        var name = valueSep < 0 ? afterFirstColon : afterFirstColon[..valueSep];
        if (!BuildSettingsRegistry.IsValidSettingName(name))
        {
            throw new CommandLineException(
                $"'{argument}' has an invalid build setting name '{name}'; names must match [A-Za-z0-9_.-]+");
        }

        if (isNegated && valueSep >= 0)
        {
            throw new CommandLineException($"'{argument}' takes no value; --no sets a Bool setting to false");
        }

        var label = rest[..(slashSlash + 2 + firstColon + 1 + name.Length)];
        try
        {
            _ = Labels.Target(label, PackageId.Root);
        }
        catch (LabelException error)
        {
            throw new CommandLineException($"'{argument}': {error.Message}", error);
        }

        var rawValue = valueSep < 0 ? null : afterFirstColon[(valueSep + 1)..];
        buildSettings.Add(new BuildSettingOverride(label, rawValue, isNegated, argument));
    }

    private static bool IsPassthrough(string? command, List<string> positional) =>
        command == "custom" || (command == "tool" && positional is ["launch", _, ..]);

    private static ScannedCommand Scan(IReadOnlyList<string> arguments)
    {
        string? command = null;
        string? writtenCommand = null;
        var positional = new List<string>();
        var afterDashes = new List<string>();
        var seen = new List<(OptionSpec Option, List<string> Values, string Written)>();
        var buildSettings = new List<BuildSettingOverride>();
        var index = 0;
        while (index < arguments.Count)
        {
            var argument = arguments[index++];
            if (IsPassthrough(command, positional))
            {
                // Everything after `tazel custom`, and after the name of `tazel tool launch`, belongs to what runs,
                // its options and -- too.
                positional.Add(argument);
            }
            else if (argument == "--")
            {
                afterDashes.AddRange(arguments.Skip(index));
                break;
            }
            else if (argument.StartsWith('-') && argument.Length > 1)
            {
                ReadOption(argument, arguments, ref index, seen, buildSettings);
            }
            else if (command is null)
            {
                if (Commands.Contains(argument, StringComparer.Ordinal))
                {
                    command = argument;
                }
                else if (RenamedCommands.TryGetValue(argument, out var renamed))
                {
                    command = renamed;
                    writtenCommand = argument;
                }
                else
                {
                    throw UnknownCommand(argument);
                }
            }
            else
            {
                positional.Add(argument);
            }
        }

        return new ScannedCommand(command ?? "help", positional, afterDashes, seen, buildSettings, writtenCommand);
    }

    /// <summary>Splits a list at commas; <c>\,</c> is a comma of a value.</summary>
    public static IReadOnlyList<string> SplitList(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var items = new List<string>();
        var current = new StringBuilder();
        var i = 0;
        while (i < text.Length)
        {
            if (text.AsSpan(i).StartsWith("\\,"))
            {
                current.Append(',');
                i += 2;
                continue;
            }

            if (text[i] == ',')
            {
                items.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(text[i]);
            }

            i++;
        }

        items.Add(current.ToString());
        return items;
    }

    /// <summary>
    /// The message format a command line asks for, read on its own for a command line that cannot be taken: the last
    /// <c>--message-format</c> before <c>--</c> with a value Tazel knows, else rich-stdio.
    /// </summary>
    public static MessageFormat FormatOf(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var format = MessageFormat.RichStdio;
        for (var i = 0; i < arguments.Count && arguments[i] != "--"; i++)
        {
            const string Name = "--message-format";
            var argument = arguments[i];
            string? value = argument == Name && i + 1 < arguments.Count ? arguments[i + 1]
                : argument.StartsWith(Name, StringComparison.Ordinal) && argument.Length > Name.Length &&
                    argument[Name.Length] is '=' or ':' ? argument[(Name.Length + 1)..]
                : null;
            format = ParseFormat(value) ?? format;
        }

        return format;
    }

    /// <summary>
    /// <c>--message-language</c> before <c>--</c> with a value Tazel knows, else null (for early CLI errors).
    /// </summary>
    public static MessageLanguage? LanguageOf(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        MessageLanguage? language = null;
        for (var i = 0; i < arguments.Count && arguments[i] != "--"; i++)
        {
            language = ParseLanguage(OptionValueAt(arguments, i, "--message-language")) ?? language;
        }

        return language;
    }

    private static string? OptionValueAt(IReadOnlyList<string> arguments, int index, string name)
    {
        var argument = arguments[index];
        if (argument == name)
        {
            return index + 1 < arguments.Count ? arguments[index + 1] : null;
        }

        return argument.StartsWith(name, StringComparison.Ordinal) &&
               argument.Length > name.Length &&
               argument[name.Length] is '=' or ':'
            ? argument[(name.Length + 1)..]
            : null;
    }

    private static CommandLineException UnknownOption(string name, string rest)
    {
        var near = Suggestions.Nearest(name, Options.Select(o => o.Long));
        return new CommandLineException($"--{name} is not an option{(near is null ? "" : $"; did you mean --{near}{rest}?")}");
    }

    private static void ReadLong(
        string argument, IReadOnlyList<string> arguments, ref int index, List<(OptionSpec, List<string>, string)> seen)
    {
        var body = argument[2..];
        var separator = body.IndexOfAny(['=', ':']);
        var name = separator < 0 ? body : body[..separator];
        var current = Renamed.TryGetValue(name, out var renamed) ? renamed : name;
        var option = Options.FirstOrDefault(o => o.Long == current) ?? throw UnknownOption(name, separator < 0 ? "" : body[separator..]);
        List<string> values;
        if (option.Kind == OptionKind.Flag)
        {
            values = separator < 0 ? [] : throw new CommandLineException($"--{name} takes no value");
        }
        else if (separator >= 0)
        {
            var text = body[(separator + 1)..];
            values = option.Kind is OptionKind.List or OptionKind.ListAlways ? new List<string>(SplitList(text)) : new List<string> { text };
            Check(option, values, $"--{name}{body[separator]}");
        }
        else
        {
            // Whitespace gives one value, whatever it holds.
            values = index >= arguments.Count ? throw new CommandLineException($"--{name} needs a value")
                : option.Kind == OptionKind.ListAlways ? [.. SplitList(arguments[index++])] : [arguments[index++]];
            Check(option, values, $"--{name} ");
        }

        if (values.Any(value => value.Length == 0) && !(name == "working-set" && values is [""]))
        {
            throw new CommandLineException($"--{name} has an empty value");
        }

        seen.Add((option, values, $"--{name}"));
    }

    private static void ReadShort(
        string argument, IReadOnlyList<string> arguments, ref int index, List<(OptionSpec, List<string>, string)> seen)
    {
        if (argument == "-o" || argument.StartsWith("-o", StringComparison.Ordinal))
        {
            string value;
            if (argument == "-o")
            {
                value = index < arguments.Count ? arguments[index++] : throw new CommandLineException("-o needs a value");
            }
            else if (argument[2] is '=' or ':')
            {
                value = argument[3..];
            }
            else
            {
                value = argument[2..];
            }

            if (value.Length == 0)
            {
                throw new CommandLineException("-o has an empty value");
            }

            seen.Add((Options.First(o => o.Long == "output-dir"), [value], "-o"));
            return;
        }

        if (argument == "-h")
        {
            seen.Add((Options.First(o => o.Long == "help"), [], "-h"));
            return;
        }

        if (argument == "-V")
        {
            seen.Add((Options.First(o => o.Long == "verbose"), [], "-V"));
            return;
        }

        if (argument == "-d")
        {
            seen.Add((Options.First(o => o.Long == "duplicates"), [], "-d"));
            return;
        }

        if (argument == "-i" || argument.StartsWith("-i", StringComparison.Ordinal))
        {
            ReadShortValue(argument, "-i", "invert", arguments, ref index, seen);
            return;
        }

        throw new CommandLineException($"{argument} is not an option; tazel help lists them");
    }

    private static void ReadShortValue(
        string argument,
        string shortFlag,
        string longName,
        IReadOnlyList<string> arguments,
        ref int index,
        List<(OptionSpec, List<string>, string)> seen)
    {
        var value = argument == shortFlag
            ? (index < arguments.Count ? arguments[index++] : throw new CommandLineException($"{shortFlag} needs a value"))
            : argument[2] is '=' or ':' ? argument[3..] : argument[2..];

        if (value.Length == 0)
        {
            throw new CommandLineException($"{shortFlag} has an empty value");
        }

        seen.Add((Options.First(o => o.Long == longName), [value], shortFlag));
    }

    private static void Check(OptionSpec option, List<string> values, string written)
    {
        if (option.Values is null)
        {
            return;
        }

        foreach (var value in values)
        {
            var valid = option.Long == "message-language"
                ? MessageLanguages.TryParse(value, out _)
                : option.Values.Contains(value, StringComparer.Ordinal);
            if (!valid)
            {
                var near = Suggestions.Nearest(value.ToLowerInvariant(), option.Values);
                throw new CommandLineException(
                    $"--{option.Long} takes {string.Join(", ", option.Values)}, not '{value}'" +
                    (near is null ? "" : $"; did you mean {written}{near}?"));
            }
        }
    }

    private static MessageLanguage? ParseLanguage(string? text) =>
        MessageLanguages.TryParse(text, out var language) ? language : null;

    private static MessageFormat? ParseFormat(string? text) => text switch
    {
        "rich-stdio" => MessageFormat.RichStdio,
        "script-friendly-stdio" => MessageFormat.ScriptFriendlyStdio,
        "jsonl" => MessageFormat.Jsonl,
        "xml" => MessageFormat.Xml,
        _ => null,
    };

    private static When? ParseWhen(string? text) => text switch
    {
        "always" => When.Always,
        "never" => When.Never,
        "auto" => When.Auto,
        _ => null,
    };

    private static CommandLineException UnknownCommand(string word)
    {
        var near = Suggestions.Nearest(word, Commands);
        return new CommandLineException(
            near is null ? $"'{word}' is not a command of tazel; tazel help lists them" : $"'{word}' is not a command of tazel; did you mean tazel {near}?");
    }
}

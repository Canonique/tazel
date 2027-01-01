// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Options;
using Canonique.Tazel.Output;
using Canonique.Tazel.Portal.RegistryProtocol;
using NuGet.Versioning;

namespace Canonique.Tazel.Cli;

/// <summary>Constructs strongly typed <see cref="Command"/> instances from a <see cref="ScannedCommand"/>.</summary>
internal static class CommandMakers
{
    private static readonly Dictionary<string, Func<ScannedCommand, OutputOptions, Command>> Makers = new(StringComparer.Ordinal)
    {
        ["build"] = (scanned, output) => new BuildCommand(output, scanned.Positional, Flags(scanned)),
        ["test"] = (scanned, output) => new TestCommand(output, scanned.Positional, Flags(scanned)),
        ["coverage"] = (scanned, output) => new CoverageCommand(output, scanned.Positional, Flags(scanned)),
        ["dist"] = (scanned, output) => new DistCommand(
            output,
            scanned.Positional,
            Flags(scanned),
            scanned.Last("output-dir"),
            scanned.Last("bundle"),
            scanned.Has("allow-partial"),
            scanned.Has("allow-missing-license-text"),
            scanned.Has("keep-symbols"),
            scanned.Has("check-reproducible"),
            scanned.Last("sign")),
        ["run"] = MakeRun,
        ["query"] = (scanned, output) => MakeQuery(scanned, output, QueryKind.Query),
        ["cquery"] = (scanned, output) => MakeQuery(scanned, output, QueryKind.CQuery),
        ["aquery"] = (scanned, output) => MakeQuery(scanned, output, QueryKind.AQuery),
        ["new"] = MakeNew,
        ["init"] = (scanned, output) => Bare(scanned, new InitCommand(output, scanned.Has("force"))),
        ["git"] = MakeGit,
        ["log"] = MakeLog,
        ["doctor"] = (scanned, output) => Bare(scanned, new DoctorCommand(output)),
        ["dump"] = MakeDump,
        ["ide"] = MakeIde,
        ["mod"] = MakeModules,
        ["update"] = MakeUpdate,
        ["explain"] = (scanned, output) => Explain(output, scanned.Positional, scanned.Has("short"), scanned.Has("long")),
        ["fetch"] = (scanned, output) => new FetchCommand(
            output,
            scanned.Has("locked") || scanned.Has("frozen"),
            scanned.Has("frozen"),
            scanned.Has("offline") || scanned.Has("frozen"))
        { Patterns = scanned.Positional },
        ["vendor"] = (scanned, output) => Bare(scanned, new VendorCommand(output)),
        ["clean"] = (scanned, output) => Bare(scanned, new CleanCommand(output, scanned.Has("expunge"), scanned.Has("dry-run"))),
        ["trash"] = MakeTrash,
        ["ferme"] = MakeFerme,
        ["trace"] = (scanned, output) => Bare(scanned, new TraceCommand(output, scanned.Last("output"))),
        ["package"] = (scanned, output) => Bare(scanned, new PackageCommand(output, scanned.Has("list"), scanned.Has("allow-dirty"), scanned.Last("output-dir"))),
        ["push"] = (scanned, output) => Bare(scanned, new PushCommand(output, scanned.Last("registry"), scanned.Has("allow-dirty"), scanned.Has("noverify"), scanned.Has("dry-run"))),
        ["yank"] = MakeYank,
        ["custom"] = (scanned, output) => scanned.Positional.Count == 0
            ? throw new CommandLineException("tazel custom needs the name of a command of tazel_custom.txt")
            : new CustomCommandLine(output, scanned.Positional),
        ["exec"] = MakeExec,
        ["version"] = MakeVersion,
        ["license"] = MakeLicense,
        ["shell-completion"] = MakeShellCompletion,
        // The one word after it is case-sensitive: C#, as the language is written.
        ["limited-time"] = (scanned, output) => scanned.Positional is ["C#"]
            ? new MigrateCommand(output)
            : throw new CommandLineException("tazel limited-time takes one word, C#: tazel limited-time C#"),
        ["dotnet"] = MakeDaemon,
        ["settings"] = MakeSettings,
        ["options"] = MakeOptions,
        ["tool"] = MakeTool,
        ["ignore"] = MakeIgnore,
        ["registries"] = MakeRegistries,
        ["custom-cmds"] = (scanned, output) => MakeValidate(scanned, output, ConfigurationKind.Custom),
        ["envs"] = (scanned, output) => MakeValidate(scanned, output, ConfigurationKind.Envs),
        ["cache"] = MakeCache,
        ["toolchain"] = MakeToolchain,
        ["plugin"] = MakePlugins,
        ["login"] = MakeLogin,
        ["logout"] = MakeLogout,
        ["doc"] = MakeDoc,
        ["machine-readable"] = MakeMachineReadable,
    };

    /// <summary>Dispatches a scanned command to its typed maker, defaulting to <c>tazel help</c>.</summary>
    public static Command Build(ScannedCommand scanned, OutputOptions output) =>
        Makers.TryGetValue(scanned.Command, out var make) ? make(scanned, output) : MakeHelp(scanned, output);

    private static ExecCommand MakeExec(ScannedCommand scanned, OutputOptions output)
    {
        if (scanned.Positional.Count > 0 && scanned.AfterDashes.Count > 0)
        {
            throw new CommandLineException(
                "tazel exec takes either one command line or arguments after --, not both");
        }

        if (scanned.AfterDashes.Count > 0)
        {
            return new ExecCommand(output, null, scanned.AfterDashes);
        }

        if (scanned.Positional.Count == 0)
        {
            throw new CommandLineException(
                "tazel exec needs a command line (for example: tazel exec 'tazel build') or arguments after --");
        }

        if (scanned.Positional.Count > 1)
        {
            throw new CommandLineException(
                "tazel exec takes one command line; quote the whole command (for example: tazel exec 'tazel build') or pass arguments after --");
        }

        return new ExecCommand(output, scanned.Positional[0], []);
    }

    private static Command Bare(ScannedCommand scanned, Command command)
    {
        NoPositional(scanned.Command, scanned.Positional);
        return command;
    }

    private static Command MakeNew(ScannedCommand scanned, OutputOptions output) => scanned.Positional is [var name]
        ? new NewCommand(output, name, scanned.Has("force"))
        : throw new CommandLineException("tazel new takes one directory name, such as tazel new my-project");

    private static Command MakeGit(ScannedCommand scanned, OutputOptions output) => scanned.Positional is ["add"]
        ? new GitAddCommand(output)
        : throw new CommandLineException("tazel git takes add: tazel git add" +
            (scanned.Positional.Count > 0 && Suggestions.Nearest(scanned.Positional[0], ["add"]) is { } near ? $"; did you mean {near}?" : ""));

    private static readonly Dictionary<string, TrashAction> TrashActionMap = new(StringComparer.Ordinal)
    {
        ["list"] = Canonique.Tazel.Cli.TrashAction.List,
        ["size"] = Canonique.Tazel.Cli.TrashAction.Size,
        ["restore"] = Canonique.Tazel.Cli.TrashAction.Restore,
        ["empty"] = Canonique.Tazel.Cli.TrashAction.Empty,
    };

    private static readonly string[] TrashActions = ["list", "size", "restore", "empty"];

    private static readonly string[] FermeActions = ["serve", "worker", "token create", "token list", "token revoke"];

    private static Command MakeFerme(ScannedCommand scanned, OutputOptions output)
    {
        if (scanned.Positional is ["settings", ..])
        {
            return MakeFermeSettings(scanned, output);
        }

        var named = scanned.Positional is ["token", "create" or "revoke", _];
        var written = string.Join(' ', named ? scanned.Positional.Take(2) : scanned.Positional);
        if (!FermeActions.Contains(written, StringComparer.Ordinal))
        {
            var near = written.Length > 0 ? Suggestions.Nearest(written, [.. FermeActions, "settings"]) : null;
            throw new CommandLineException(
                $"tazel ferme takes serve, worker, token create <name>, token list, token revoke <name>, or settings validate|what-is|get|edit|delete{(near is null ? "" : $"; did you mean {near}?")}");
        }

        if (written.StartsWith("token ", StringComparison.Ordinal) && !named && written != "token list")
        {
            throw new CommandLineException($"tazel ferme {written} takes the name of one token, such as tazel ferme {written} ci");
        }

        var settings = FermeOptionsFile.Server.Names.Union(FermeOptionsFile.Worker.Names, StringComparer.Ordinal).Append("scopes").Where(name => scanned.Has(name))
            .ToDictionary(name => name, name => name == "properties" ? string.Join(',', scanned.All(name)) : scanned.Last(name)!, StringComparer.Ordinal);
        // The commands for tokens take only the directory, and scopes for a new one.
        string[] OwnersOf(string name) => name switch
        {
            "directory" => FermeActions,
            "scopes" => ["token create"],
            _ => [.. new[] { ("serve", FermeOptionsFile.Server), ("worker", FermeOptionsFile.Worker) }
                .Where(one => one.Item2.Names.Contains(name, StringComparer.Ordinal)).Select(one => one.Item1)],
        };
        if (settings.Keys.FirstOrDefault(name => !OwnersOf(name).Contains(written, StringComparer.Ordinal)) is { } foreign)
        {
            throw new CommandLineException($"--{foreign} belongs to tazel ferme {string.Join(" and tazel ferme ", OwnersOf(foreign))}");
        }

        if (named)
        {
            settings["name"] = scanned.Positional[2];
        }

        return new FermeCommand(output, written.Replace(' ', '-'), settings);
    }

    private static FermeSettingsCommand MakeFermeSettings(ScannedCommand scanned, OutputOptions output)
    {
        var rest = scanned.Positional.Skip(1).ToList();
        var properties = scanned.All("properties").ToList();

        foreach (var opt in FermeOptionsFile.Server.Names.Union(FermeOptionsFile.Worker.Names, StringComparer.Ordinal).Append("scopes").Append("options-file"))
        {
            if (opt != "properties" && scanned.Has(opt))
            {
                throw new CommandLineException($"--{opt} is not an option of tazel ferme settings");
            }
        }

        if (properties.Count > 0 && rest is not ["edit", ..])
        {
            throw new CommandLineException("--properties is an option of tazel ferme settings edit");
        }

        return rest switch
        {
            ["validate"] => new FermeSettingsCommand(output, "validate", null, []),
            ["validate", var file] => new FermeSettingsCommand(output, "validate", file, []),
            ["what-is", var target] => new FermeSettingsCommand(output, "what-is", target, []),
            ["get"] => new FermeSettingsCommand(output, "get", null, []),
            ["get", var target] => new FermeSettingsCommand(output, "get", target, []),
            ["edit", var section] when properties.Count > 0 => new FermeSettingsCommand(output, "edit", section, properties),
            ["edit", _] => throw new CommandLineException("tazel ferme settings edit requires --properties=Key=Value,..."),
            ["delete", var target] => new FermeSettingsCommand(output, "delete", target, []),
            _ => throw new CommandLineException(
                "tazel ferme settings takes validate [<file>], what-is <section|key>, get [<section|key>], edit <section> --properties=..., or delete <section|key>" +
                (rest.Count > 0 && Suggestions.Nearest(rest[0], ["validate", "what-is", "get", "edit", "delete"]) is { } near
                    ? $"; did you mean {near}?" : "")),
        };
    }

    private static TrashCommand MakeTrash(ScannedCommand scanned, OutputOptions output)
    {
        var (action, raw) = ParseTrashAction(scanned.Positional);
        TrashArity(action, raw, scanned.Positional.Count);
        if (action != Canonique.Tazel.Cli.TrashAction.Empty && (scanned.Has("older-than") || scanned.Has("dry-run")))
        {
            throw new CommandLineException("--older-than and --dry-run belong to tazel trash empty");
        }

        var fingerprint = action == Canonique.Tazel.Cli.TrashAction.Restore ? scanned.Positional[1] : null;
        return new TrashCommand(output, action, fingerprint, OlderThan(scanned.Last("older-than")), scanned.Has("dry-run"));
    }

    private static (TrashAction Action, string Raw) ParseTrashAction(IReadOnlyList<string> positional)
    {
        var raw = positional.Count > 0 ? positional[0] : null;
        if (raw is not null && TrashActionMap.TryGetValue(raw, out var action))
        {
            return (action, raw);
        }

        var near = raw is null ? null : Suggestions.Nearest(raw, TrashActions);
        throw new CommandLineException(
            $"tazel trash takes {string.Join(", ", TrashActions)}{(near is null ? "" : $"; did you mean {near}?")}");
    }

    private static void TrashArity(TrashAction action, string raw, int count)
    {
        var expected = action == Canonique.Tazel.Cli.TrashAction.Restore ? 2 : 1;
        if (count != expected)
        {
            throw new CommandLineException(action == Canonique.Tazel.Cli.TrashAction.Restore
                ? "tazel trash restore takes one fingerprint, as tazel trash list shows it"
                : $"tazel trash {raw} takes no other word");
        }
    }

    private static TimeSpan? OlderThan(string? days)
    {
        if (days is null)
        {
            return null;
        }

        return int.TryParse(days, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var count)
            ? TimeSpan.FromDays(count)
            : throw new CommandLineException($"--older-than takes a whole number of days, not '{days}'");
    }

    private static readonly Dictionary<string, LogAction> LogActionMap = new(StringComparer.Ordinal)
    {
        ["cache"] = LogAction.Cache,
        ["workspace"] = LogAction.Workspace,
        ["what-ran"] = LogAction.WhatRan,
        ["what-failed"] = LogAction.WhatFailed,
        ["what-up"] = LogAction.WhatUp,
        ["snoop"] = LogAction.Snoop,
        ["daemon"] = LogAction.Daemon,
        ["registries"] = LogAction.Registries,
        ["why"] = LogAction.Why,
    };

    private static Command MakeLog(ScannedCommand scanned, OutputOptions output)
    {
        var actions = new[] { "cache", "workspace", "what-ran", "what-failed", "what-up", "snoop", "daemon", "registries", "why" };
        if (scanned.Positional is ["why", var label])
        {
            return new LogCommand(output, LogAction.Why, label);
        }

        if (scanned.Positional is ["why", ..])
        {
            throw new CommandLineException("tazel log why takes one target label: tazel log why //app:greeter");
        }

        if (scanned.Positional.Count == 1 && LogActionMap.TryGetValue(scanned.Positional[0], out var action))
        {
            return new LogCommand(output, action);
        }

        var near = scanned.Positional.Count > 0 ? Suggestions.Nearest(scanned.Positional[0], actions) : null;
        throw new CommandLineException(
            $"tazel log takes {string.Join(", ", actions)}{(near is null ? "" : $"; did you mean {near}?")}");
    }

    private static DumpCommand MakeDump(ScannedCommand scanned, OutputOptions output)
    {
        if (scanned.Positional.Count > 0)
        {
            throw new CommandLineException($"tazel dump takes no '{scanned.Positional[0]}'");
        }

        var rawFormat = (scanned.Last("output") ?? "text").ToLowerInvariant();
        var format = rawFormat switch
        {
            "text" => DumpFormat.Text,
            "json" => DumpFormat.Json,
            _ => throw new CommandLineException(
                $"tazel dump --output takes text or json{(Suggestions.Nearest(rawFormat, ["text", "json"]) is { } near ? $"; did you mean {near}?" : "")}"),
        };

        var filter = scanned.Last("filter");
        DumpCommands.ValidateFilter(filter);
        return new DumpCommand(
            output,
            DumpCommands.ParseView(scanned.Last("cadre-celeste") ?? "summary"),
            ParseDumpBool(scanned, "daemon"),
            ParseDumpBool(scanned, "watcher"),
            ParseDumpBool(scanned, "scripts"),
            ParseDumpBool(scanned, "executor"),
            ParseDumpBool(scanned, "memory"),
            filter,
            scanned.Last("label"),
            format)
        {
            LocalResources = LocalResourcesOf(scanned),
        };
    }

    private static Cache.RemoteOptions RemoteOptionsOf(ScannedCommand scanned)
    {
        // Without any, the options are the one shared value, so commands without them stay equal.
        if (!scanned.Seen.Any(entry => entry.Option.Long is "remote-instance-name" or "remote-header" or "remote-cache-header" or
                "remote-exec-header" or "remote-timeout" or "remote-accept-cached" or "noremote-accept-cached" or
                "remote-upload-local-results" or "noremote-upload-local-results" or "remote-retries" or "remote-local-fallback" or
                "noremote-local-fallback" or "remote-default-exec-properties" or "remote-max-connections" or "remote-proxy" or
                "remote-print-execution-messages" or "remote-cache-compression" or "noremote-cache-compression"))
        {
            return Cache.RemoteOptions.None;
        }

        try
        {
            var both = scanned.All("remote-header").Select(text => Cache.RemoteOptions.ParseHeader(text, "--remote-header")).ToList();
            var options = new Cache.RemoteOptions
            {
                Instance = scanned.Last("remote-instance-name"),
                CacheHeaders = [.. both, .. scanned.All("remote-cache-header").Select(text => Cache.RemoteOptions.ParseHeader(text, "--remote-cache-header"))],
                ExecHeaders = [.. both, .. scanned.All("remote-exec-header").Select(text => Cache.RemoteOptions.ParseHeader(text, "--remote-exec-header"))],
                Timeout = scanned.Last("remote-timeout") is { } timeout ? Cache.RemoteOptions.ParseTimeout(timeout) : null,
                // The last of a pair wins, as in Bazel.
                AcceptCached = LastOf(scanned, "remote-accept-cached", "noremote-accept-cached") != "noremote-accept-cached",
                UploadLocalResults = LastOf(scanned, "remote-upload-local-results", "noremote-upload-local-results") != "noremote-upload-local-results",
                Retries = scanned.Last("remote-retries") is { } retries
                    ? int.TryParse(retries, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 0 and <= 10
                        ? n
                        : throw new FormatException($"--remote-retries takes a number from 0 to 10, not '{retries}'")
                    : 2,
                LocalFallback = LastOf(scanned, "remote-local-fallback", "noremote-local-fallback") != "noremote-local-fallback",
                CacheCompression = LastOf(scanned, "remote-cache-compression", "noremote-cache-compression") != "noremote-cache-compression",
                DefaultExecProperties = [.. scanned.All("remote-default-exec-properties").Select(ExecProperty)],
                MaxConnections = scanned.Last("remote-max-connections") is { } connections
                    ? int.TryParse(connections, NumberStyles.None, CultureInfo.InvariantCulture, out var c) && c is >= 1 and <= 1024
                        ? c
                        : throw new FormatException($"--remote-max-connections takes a number from 1 to 1024, not '{connections}'")
                    : null,
                Proxy = scanned.Last("remote-proxy") is { } proxy ? Cache.RemoteOptions.ParseProxy(proxy) : null,
                PrintExecutionMessages = scanned.Last("remote-print-execution-messages") switch
                {
                    "success" => Cache.ExecutionMessages.Success,
                    "all" => Cache.ExecutionMessages.All,
                    _ => Cache.ExecutionMessages.Failure,
                },
            };
            return options;
        }
        catch (FormatException error)
        {
            throw new CommandLineException(error.Message, error);
        }
    }

    private static (string Name, string Value) ExecProperty(string text)
    {
        var equals = text.IndexOf('=', StringComparison.Ordinal);
        return equals > 0
            ? (text[..equals], text[(equals + 1)..])
            : throw new FormatException($"--remote-default-exec-properties takes name=value, not '{text}'");
    }

    private static List<Driver.LocalResource> LocalResourcesOf(ScannedCommand scanned)
    {
        try
        {
            return [.. scanned.All("local-resources").Select(entry => Driver.LocalResources.Parse(entry, "--local-resources"))];
        }
        catch (FormatException error)
        {
            throw new CommandLineException(error.Message, error);
        }
    }

    private static (List<string> Entries, bool Disabled) WorkingSetOf(ScannedCommand scanned)
    {
        // An empty value takes back everything before it, tazel_options.txt included; what follows it counts again.
        var raw = scanned.All("working-set").ToList();
        var emptied = raw.LastIndexOf("");
        var entries = raw.Skip(emptied + 1).ToList();
        try
        {
            _ = CadreCeleste.FocusCeleste.WorkingSet.Parse(entries);
        }
        catch (ArgumentException error)
        {
            throw new CommandLineException(error.Message, error);
        }

        return (entries, emptied >= 0);
    }

    private static bool ParseDumpBool(ScannedCommand scanned, string option) =>
        !string.Equals(scanned.Last(option), "false", StringComparison.OrdinalIgnoreCase);

    private static readonly Dictionary<string, ModulesAction> ModulesActions = new(StringComparer.Ordinal)
    {
        ["graph"] = ModulesAction.Graph,
        ["deps"] = ModulesAction.Deps,
        ["explain"] = ModulesAction.Explain,
        ["tidy"] = ModulesAction.Tidy,
        ["resolve"] = ModulesAction.Resolve,
        ["diff"] = ModulesAction.Diff,
        ["merge"] = ModulesAction.Merge,
        ["export"] = ModulesAction.Export,
        ["verify"] = ModulesAction.Verify,
    };

    private static ModulesCommand MakeModules(ScannedCommand scanned, OutputOptions output)
    {
        if (scanned.Positional.Count == 0 || !ModulesActions.TryGetValue(scanned.Positional[0], out var action))
        {
            var names = ModulesActions.Keys.ToArray();
            var near = scanned.Positional.Count > 0 ? Suggestions.Nearest(scanned.Positional[0], names) : null;
            throw new CommandLineException(
                $"tazel modules takes {string.Join(", ", names)}{(near is null ? "" : $"; did you mean {near}?")}");
        }

        var args = scanned.Positional.Skip(1).ToList();
        ValidateModulesArgs(action, args);
        var depth = ParseNonNegativeInt(scanned.Last("depth"), "--depth");
        var frozen = scanned.Has("frozen");
        return new ModulesCommand(
            output,
            action,
            args,
            scanned.Has("locked") || frozen,
            frozen,
            scanned.Has("offline") || frozen,
            scanned.Has("all-features"),
            scanned.Has("duplicates"),
            scanned.Last("invert"),
            depth,
            scanned.Last("path"),
            scanned.Last("format") switch
            {
                null or "text" => ModulesFormat.Text,
                "markdown" => ModulesFormat.Markdown,
                var bad => throw new CommandLineException($"tazel modules takes --format text or markdown, not '{bad}'"),
            });
    }

    private static void ValidateModulesArgs(ModulesAction action, List<string> args)
    {
        var error = action switch
        {
            ModulesAction.Deps when args.Count < 1 => "tazel modules deps takes at least one module coordinate (group:module or group:module:version)",
            ModulesAction.Explain when args.Count != 1 => "tazel modules explain takes one module coordinate (group:module or group:module:version)",
            ModulesAction.Diff when args.Count is < 1 or > 2 => "tazel modules diff takes one or two lockfile paths",
            ModulesAction.Merge when args.Count != 3 => "tazel modules merge takes three lockfile paths: <base> <ours> <theirs>",
            ModulesAction.Graph or ModulesAction.Tidy or ModulesAction.Resolve or ModulesAction.Export or ModulesAction.Verify when args.Count > 0 =>
                $"tazel modules {action.ToString().ToLowerInvariant()} takes no '{args[0]}'",
            _ => null,
        };
        if (error is not null)
        {
            throw new CommandLineException(error);
        }
    }

    private static int? ParseNonNegativeInt(string? text, string optionName)
    {
        if (text is null)
        {
            return null;
        }

        if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value >= 0)
        {
            return value;
        }

        throw new CommandLineException($"{optionName} takes a non-negative integer, not '{text}'");
    }

    private static UpdateCommand MakeUpdate(ScannedCommand scanned, OutputOptions output)
    {
        NoPositional("update", scanned.Positional);
        var frozen = scanned.Has("frozen");
        return new UpdateCommand(output, scanned.Has("locked") || frozen, frozen, scanned.Has("offline") || frozen);
    }

    private static IdeCompdbCommand MakeIde(ScannedCommand scanned, OutputOptions output)
    {
        if (scanned.Positional.Count == 0 || !string.Equals(scanned.Positional[0], "compdb", StringComparison.Ordinal))
        {
            var near = scanned.Positional.Count > 0 ? Suggestions.Nearest(scanned.Positional[0], ["compdb"]) : null;
            throw new CommandLineException(
                $"tazel ide takes compdb{(near is null ? "" : $"; did you mean {near}?")}");
        }

        return new IdeCompdbCommand(output, scanned.Positional.Skip(1).ToList(), Flags(scanned), scanned.Last("output"));
    }

    private static Command MakeRun(ScannedCommand scanned, OutputOptions output)
    {
        var positional = scanned.Positional;
        if (positional.Count > 1)
        {
            throw new CommandLineException(
                $"tazel run takes one target; the program's own arguments go after --: tazel run {positional[0]} -- {string.Join(' ', positional.Skip(1))}");
        }

        var flags = Flags(scanned);
        if (flags.Platforms.Count > 1 || flags.Modes.Count > 1)
        {
            throw new CommandLineException("tazel run takes one platform and one mode");
        }

        return new RunCommand(output, positional.FirstOrDefault(), flags, scanned.AfterDashes);
    }

    private static Command MakeQuery(ScannedCommand scanned, OutputOptions output, QueryKind kind)
    {
        if (scanned.Positional.Count == 0)
        {
            throw new CommandLineException($"tazel {scanned.Command} needs an expression, such as deps(//app:greeter)");
        }

        var rawFormat = scanned.Last("output") ?? "label";
        if (!QueryOutput.TryParseFormat(rawFormat, out var format))
        {
            var allowed = QueryOutput.AllowedFormats;
            var near = rawFormat == "label_kind" ? "labelkind"
                : rawFormat == "streamed_proto" ? "streamedproto"
                : rawFormat == "streamed_jsonproto" ? "streamed-jsonproto"
                : rawFormat == "starlark" ? "csx"
                : Suggestions.Nearest(rawFormat, allowed);
            throw new CommandLineException(
                $"--output takes {string.Join(", ", allowed)}, not '{rawFormat}'" +
                (near is null ? "" : $"; did you mean --output {near}?"));
        }

        return new QueryCommand(output, kind, string.Join(' ', scanned.Positional), Flags(scanned), format);
    }

    private static Command MakeVersion(ScannedCommand scanned, OutputOptions output)
    {
        NoPositional(scanned.Command, scanned.Positional);
        var raw = scanned.Last("output");
        if (raw is null || raw == "text")
        {
            return new VersionCommand(output, scanned.Has("verbose"), false);
        }

        if (raw == "json")
        {
            return new VersionCommand(output, scanned.Has("verbose"), true);
        }

        var allowed = new[] { "text", "json" };
        var near = Suggestions.Nearest(raw, allowed);
        throw new CommandLineException(
            $"--output takes {string.Join(", ", allowed)}, not '{raw}'" +
            (near is null ? "" : $"; did you mean --output {near}?"));
    }

    private static Command MakeLicense(ScannedCommand scanned, OutputOptions output)
    {
        NoPositional(scanned.Command, scanned.Positional);
        var raw = scanned.Last("output");
        if (raw is null)
        {
            return new LicenseCommand(output, LicenseFormat.Text);
        }

        var allowed = new[] { "text", "md", "markdown", "rst" };
        return raw switch
        {
            "text" => new LicenseCommand(output, LicenseFormat.Text),
            "md" or "markdown" => new LicenseCommand(output, LicenseFormat.Markdown),
            "rst" => new LicenseCommand(output, LicenseFormat.RestructuredText),
            _ => throw new CommandLineException(
                $"--output takes {string.Join(", ", allowed)}, not '{raw}'" +
                (Suggestions.Nearest(raw, allowed) is { } near ? $"; did you mean --output {near}?" : "")),
        };
    }

    // --user, --project or --local: one at most; null for none.
    private static Dsl.Configuration.LayerKind? Scope(ScannedCommand scanned)
    {
        var given = new[] { ("user", Dsl.Configuration.LayerKind.User), ("project", Dsl.Configuration.LayerKind.Project), ("local", Dsl.Configuration.LayerKind.Local) }
            .Where(flag => scanned.Has(flag.Item1)).ToList();
        return given.Count switch
        {
            0 => null,
            1 => given[0].Item2,
            _ => throw new CommandLineException($"--{given[0].Item1} and --{given[1].Item1} name two layers; give one"),
        };
    }

    private static Command MakeSettings(ScannedCommand scanned, OutputOptions output)
    {
        var positional = scanned.Positional;
        var scope = Scope(scanned);
        var properties = scanned.All("properties").ToList();
        if (properties.Count > 0 && positional is not ["edit", ..])
        {
            throw new CommandLineException("--properties is an option of tazel settings edit");
        }

        return positional switch
        {
            ["validate"] => new SettingsCommand(output, "validate", null, [], scope),
            ["validate", var file] when scope is null => new SettingsCommand(output, "validate", file, [], null),
            ["validate", _] => throw new CommandLineException("tazel settings validate takes either a file path or a layer flag (--user/--project/--local), not both"),
            ["what-is", var target] when scope is null => new SettingsCommand(output, "what-is", target, [], null),
            ["what-is", _] => throw new CommandLineException("tazel settings what-is reads no file, so it takes no layer"),
            ["get"] => new SettingsCommand(output, "get", null, [], scope),
            ["get", var target] => new SettingsCommand(output, "get", target, [], scope),
            ["edit", var section] when properties.Count > 0 => scope == Dsl.Configuration.LayerKind.Local
                ? throw new CommandLineException("tazel settings edit writes ./tazel_settings.txt without a flag; --local is for reading")
                : new SettingsCommand(output, "edit", section, properties, scope),
            ["edit", _] => throw new CommandLineException("tazel settings edit requires --properties=Key=Value,..."),
            ["delete", var target] => scope == Dsl.Configuration.LayerKind.Local
                ? throw new CommandLineException("tazel settings delete writes ./tazel_settings.txt without a flag; --local is for reading")
                : new SettingsCommand(output, "delete", target, [], scope),
            _ => throw new CommandLineException(
                "tazel settings takes validate [<file>], what-is <section|key>, get [<section|key>], edit <section> --properties=..., or delete <section|key>" +
                (positional.Count > 0 && Suggestions.Nearest(positional[0], ["validate", "what-is", "get", "edit", "delete"]) is { } near
                    ? $"; did you mean {near}?" : "")),
        };
    }

    private static Command MakeOptions(ScannedCommand scanned, OutputOptions output)
    {
        var positional = scanned.Positional;
        var scope = Scope(scanned);
        if (scanned.Has("create") && positional is not ["update", ..])
        {
            throw new CommandLineException("--create is an option of tazel options update");
        }

        return positional switch
        {
            ["validate"] => new OptionsCommand(output, "validate", null, null, scope, false),
            ["get", var name] => new OptionsCommand(output, "get", name, null, scope, false),
            ["what-is", var name] => scope is null ? new OptionsCommand(output, "what-is", name, null, null, false)
                : throw new CommandLineException("tazel options what-is reads no file, so it takes no layer"),
            ["update", var name, var value] => scope == Dsl.Configuration.LayerKind.Local
                ? throw new CommandLineException("tazel options update writes ./tazel_options.txt without a flag; --local is for reading")
                : new OptionsCommand(output, "update", name, value, scope, scanned.Has("create")),
            _ => throw new CommandLineException(
                "tazel options takes validate, get <setting>, what-is <setting> or update <setting> <value>" +
                (positional.Count > 0 && Suggestions.Nearest(positional[0], ["validate", "get", "what-is", "update"]) is { } near ? $"; did you mean {near}?" : "")),
        };
    }

    private static Command MakeIgnore(ScannedCommand scanned, OutputOptions output)
    {
        var from = scanned.Last("from");
        if (from is not null && scanned.Positional is not ["new"])
        {
            throw new CommandLineException("--from is an option of tazel ignore new");
        }

        return scanned.Positional switch
        {
            ["validate"] => new IgnoreCommand(output, "validate", null),
            ["validate", var file] => new IgnoreCommand(output, "validate", file),
            ["why", var path] => new IgnoreCommand(output, "why", path),
            ["new"] when from is not null => new IgnoreCommand(output, "new", from),
            ["new"] => throw new CommandLineException("tazel ignore new requires --from=<path>"),
            ["create-from", var path] => new IgnoreCommand(output, "new", path) with
            {
                Warnings = ["tazel ignore create-from is deprecated and is removed in Tazel 1.0.0; use tazel ignore new --from=<path>"],
            },
            ["add", var pattern] => new IgnoreCommand(output, "add", pattern),
            ["delete", var pattern] => new IgnoreCommand(output, "delete", pattern),
            ["del", var pattern] => new IgnoreCommand(output, "delete", pattern) with
            {
                Warnings = ["tazel ignore del is deprecated and is removed in Tazel 1.0.0; use tazel ignore delete"],
            },
            [var action, ..] when action is "why" or "create-from" or "add" or "delete" or "del" =>
                throw new CommandLineException($"tazel ignore {action} takes one {(action is "why" or "create-from" ? "path" : "pattern")}; quote a pattern with spaces"),
            _ => throw new CommandLineException("tazel ignore takes validate [<file>], why <path>, new --from=<path>, add <pattern>, or delete <pattern>" +
                (scanned.Positional.Count > 0 && Suggestions.Nearest(scanned.Positional[0], ["validate", "why", "new", "add", "delete"]) is { } near
                    ? $"; did you mean {near}?" : "")),
        };
    }

    private static Command MakeRegistries(ScannedCommand scanned, OutputOptions output)
    {
        var positional = scanned.Positional;
        var user = scanned.Has("user");
        var properties = scanned.All("properties").ToList();
        var mirrors = scanned.All("mirrors").ToList();

        if (positional is ["mirrorlist", ..])
        {
            if (user || properties.Count > 0)
            {
                throw new CommandLineException("tazel registries mirrorlist does not take --user or --properties");
            }

            return positional switch
            {
                ["mirrorlist", "validate", var file] when mirrors.Count == 0 =>
                    new RegistriesCommand(output, "mirrorlist-validate", file, null, [], [], false),
                ["mirrorlist", "new", var file] when mirrors.Count > 0 =>
                    new RegistriesCommand(output, "mirrorlist-new", file, null, [], mirrors, false),
                ["mirrorlist", "new", _] =>
                    throw new CommandLineException("tazel registries mirrorlist new requires --mirrors=<url1>,<url2>"),
                _ => throw new CommandLineException("tazel registries mirrorlist takes validate <file> or new <file> --mirrors=<urls>"),
            };
        }

        if (mirrors.Count > 0)
        {
            throw new CommandLineException("--mirrors is an option of tazel registries mirrorlist new");
        }

        if (properties.Count > 0 && positional is not (["new", ..] or ["edit", ..]))
        {
            throw new CommandLineException("--properties is an option of tazel registries new and tazel registries edit");
        }

        return positional switch
        {
            ["validate"] => new RegistriesCommand(output, "validate", null, null, [], [], user),
            ["validate", var file] when !user => new RegistriesCommand(output, "validate", file, null, [], [], false),
            ["validate", _] => throw new CommandLineException("tazel registries validate takes either a file path or --user, not both"),
            ["what-is", var target] => new RegistriesCommand(output, "what-is", target, null, [], [], user),
            ["new", var name] when properties.Count > 0 => new RegistriesCommand(output, "new", name, null, properties, [], user),
            ["new", _] => throw new CommandLineException("tazel registries new requires --properties=..."),
            ["edit", var name] when properties.Count > 0 => new RegistriesCommand(output, "edit", name, null, properties, [], user),
            ["edit", _] => throw new CommandLineException("tazel registries edit requires --properties=..."),
            ["rename", var oldName, var newName] => new RegistriesCommand(output, "rename", oldName, newName, [], [], user),
            ["delete", var name] => new RegistriesCommand(output, "delete", name, null, [], [], user),
            _ => throw new CommandLineException(
                "tazel registries takes validate [<file>], what-is <property|table>, new <name> --properties=..., edit <name> --properties=..., rename <old> <new>, delete <name>, or mirrorlist validate|new" +
                (positional.Count > 0 && Suggestions.Nearest(positional[0], ["validate", "what-is", "new", "edit", "rename", "delete", "mirrorlist"]) is { } near
                    ? $"; did you mean {near}?" : "")),
        };
    }

    private static Command MakeTool(ScannedCommand scanned, OutputOptions output)
    {
        var positional = scanned.Positional;
        var directory = scanned.Last("output-dir");
        if (directory is not null && positional is not ["create-wrapper", ..])
        {
            throw new CommandLineException("-o and --output-dir are options of tazel tool create-wrapper");
        }

        return positional switch
        {
            ["launch", var name, .. var rest] => new ToolLaunchCommand(output, name, rest),
            ["create-wrapper", var name] => new ToolWrapperCommand(output, name, directory),
            ["launch"] or ["create-wrapper"] => throw new CommandLineException($"tazel tool {positional[0]} needs the name of a tool"),
            ["create-wrapper", ..] => throw new CommandLineException("tazel tool create-wrapper takes one name"),
            _ => throw new CommandLineException("tazel tool takes launch <name> [arguments] or create-wrapper <name> [-o dir]" +
                (positional.Count > 0 && Suggestions.Nearest(positional[0], ["launch", "create-wrapper"]) is { } near ? $"; did you mean {near}?" : "")),
        };
    }

    private static Command MakeValidate(ScannedCommand scanned, OutputOptions output, ConfigurationKind kind) => scanned.Positional is ["validate"]
        ? new ValidateCommand(output, kind, Scope(scanned))
        : throw new CommandLineException($"tazel {scanned.Command} takes validate");

    private static Command MakeDaemon(ScannedCommand scanned, OutputOptions output)
    {
        var positional = scanned.Positional;
        if (positional is ["get", var setting])
        {
            return new DotnetGetCommand(output, setting);
        }

        if (positional is ["what-is", var term])
        {
            return new DotnetWhatIsCommand(output, term);
        }

        if (positional is ["get" or "what-is", ..])
        {
            throw new CommandLineException($"tazel dotnet {positional[0]} takes one {(positional[0] == "get" ? "setting" : "term")}");
        }

        if (positional is ["daemon", ..])
        {
            return MakeDaemonAction(positional, output);
        }

        var legacy = positional.Count == 1 ? LegacyDaemonHint(positional[0]) : null;
        if (legacy is not null)
        {
            throw new CommandLineException($"tazel dotnet {positional[0]} was replaced; use 'tazel dotnet daemon {legacy}'");
        }

        var topActions = new[] { "get", "what-is", "daemon" };
        var near = positional.Count >= 1 ? Suggestions.Nearest(positional[0], topActions) : null;
        throw new CommandLineException(
            $"tazel dotnet takes get, what-is or daemon{(near is null ? "" : $"; did you mean {near}?")}");
    }

    private static DaemonCommand MakeDaemonAction(List<string> positional, OutputOptions output)
    {
        if (positional.Count != 2)
        {
            throw new CommandLineException("tazel dotnet daemon takes one action: start, restart, terminate or kill");
        }

        return positional[1] switch
        {
            "start" => new DaemonCommand(output, DaemonAction.Start),
            "restart" => new DaemonCommand(output, DaemonAction.Restart),
            "terminate" => new DaemonCommand(output, DaemonAction.Terminate),
            "kill" => new DaemonCommand(output, DaemonAction.Kill),
            "stop" => throw new CommandLineException("tazel dotnet daemon has no 'stop'; did you mean terminate?"),
            var other => throw new CommandLineException(
                $"tazel dotnet daemon takes start, restart, terminate or kill" +
                (Suggestions.Nearest(other, ["start", "restart", "terminate", "kill"]) is { } near ? $"; did you mean {near}?" : "")),
        };
    }

    private static string? LegacyDaemonHint(string action) => action switch
    {
        "start-daemon" or "start-deamon" => "start",
        "restart-daemon" or "restart-deamon" => "restart",
        "stop-daemon" or "stop-deamon" => "terminate",
        _ => null,
    };

    private static Command MakeCache(ScannedCommand scanned, OutputOptions output)
    {
        if (scanned.Positional is ["validate" or "repair"])
        {
            return scanned.Last("algorithm") is not null
                ? throw new CommandLineException("--algorithm is an option of tazel cache keygen")
                : new CacheCheckCommand(output, scanned.Positional[0] == "repair", scanned.Has("remote"));
        }

        if (scanned.Positional is not ["keygen"])
        {
            throw new CommandLineException("tazel cache takes keygen [--algorithm ed25519+ml-dsa-65|ml-dsa|ml-dsa-65|ml-dsa-87|ed25519|ecdsa-p384|ml-kem-768], validate [--remote] or repair [--remote]");
        }

        if (scanned.Has("remote"))
        {
            throw new CommandLineException("--remote is an option of tazel cache validate and repair");
        }

        if (scanned.Last("algorithm") == "ml-kem-768")
        {
            return new CacheKeygenCommand(output, Cache.SigningAlgorithm.Ed25519MlDsa65, Encryption: true);
        }

        var algorithm = scanned.Last("algorithm") switch
        {
            "ed25519" => Cache.SigningAlgorithm.Ed25519,
            "ml-dsa" or "ml-dsa-65" => Cache.SigningAlgorithm.MlDsa65,
            "ml-dsa-87" => Cache.SigningAlgorithm.MlDsa87,
            "ecdsa-p384" => Cache.SigningAlgorithm.EcdsaP384,
            _ => Cache.SigningAlgorithm.Ed25519MlDsa65,
        };
        return new CacheKeygenCommand(output, algorithm);
    }

    private static Command MakeHelp(ScannedCommand scanned, OutputOptions output)
    {
        if (scanned.Positional.Count > 1)
        {
            throw new CommandLineException("tazel help takes one command");
        }

        if (scanned.Has("short") && scanned.Has("long"))
        {
            throw new CommandLineException("--short and --long cannot be used together");
        }

        var length = scanned.Has("short") ? HelpLength.Short : scanned.Has("long") ? HelpLength.Long : HelpLength.Medium;
        return new HelpCommand(output, scanned.Positional.FirstOrDefault(), length);
    }

    /// <summary>Which of <paramref name="names"/> was written last, or null when none was.</summary>
    private static string? LastOf(ScannedCommand scanned, params string[] names) =>
        scanned.Seen.LastOrDefault(entry => names.Contains(entry.Option.Long, StringComparer.Ordinal)).Option?.Long;

    private static Driver.TestOptions TestOptionsOf(ScannedCommand scanned)
    {
        int? localJobs = null;
        if (scanned.Last("local-test-jobs") is { } localJobsText)
        {
            localJobs = int.TryParse(localJobsText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed is > 0 and <= 4096
                ? parsed
                : throw new CommandLineException($"--local-test-jobs takes a number from 1 to 4096, not '{localJobsText}'");
        }

        try
        {
            return new Driver.TestOptions
            {
                Arguments = [.. scanned.All("test-arg")],
                Environment = [.. scanned.All("test-env").Select(Driver.TestOptions.ParseEnvironment)],
                Filter = scanned.Last("test-filter"),
                Timeouts = scanned.Last("test-timeout") is { } timeouts ? Driver.TestOptions.ParseTimeouts(timeouts) : [],
                LocalJobs = localJobs,
                RunsPerTest = scanned.Last("runs-per-test") is { } runs ? Driver.TestOptions.ParseRunsPerTest(runs) : 1,
                FlakyAttempts = scanned.Last("flaky-test-attempts") is { } attempts ? Driver.TestOptions.ParseFlakyAttempts(attempts) : null,
                Output = scanned.Last("test-output") switch
                {
                    "summary" => Driver.TestOutputMode.Summary,
                    "all" => Driver.TestOutputMode.All,
                    "streamed" => Driver.TestOutputMode.Streamed,
                    _ => Driver.TestOutputMode.Errors,
                },
                Summary = scanned.Last("test-summary") switch
                {
                    "terse" => Driver.TestSummaryMode.Terse,
                    "detailed" => Driver.TestSummaryMode.Detailed,
                    "none" => Driver.TestSummaryMode.None,
                    _ => Driver.TestSummaryMode.Short,
                },
                // The last of a pair wins, as in Bazel.
                KeepGoing = LastOf(scanned, "test-keep-going", "notest-keep-going") != "notest-keep-going",
                CacheResults = LastOf(scanned, "cache-test-results", "nocache-test-results") switch
                {
                    "nocache-test-results" => Driver.TestCacheResults.No,
                    "cache-test-results" => scanned.Last("cache-test-results") switch
                    {
                        "yes" => Driver.TestCacheResults.Yes,
                        "no" => Driver.TestCacheResults.No,
                        _ => Driver.TestCacheResults.Auto,
                    },
                    _ => Driver.TestCacheResults.Auto,
                },
                FailedFirst = scanned.Has("test-failed-first"),
                OnlyFailed = scanned.Has("test-only-failed"),
                Tags = scanned.Last("test-tag-filters") is { } tags ? Driver.TestOptions.ParseTagFilters(tags) : ([], []),
                Sizes = scanned.Last("test-size-filters") is { } sizes ? Driver.TestOptions.ParseSizeFilters(sizes) : ([], []),
            };
        }
        catch (FormatException error)
        {
            throw new CommandLineException(error.Message, error);
        }
    }

    /// <summary>Whether the command keeps off every network; a remote that is asked for beside that is a mistake.</summary>
    private static bool IsOffline(ScannedCommand scanned)
    {
        if (!scanned.Has("offline") && !scanned.Has("frozen"))
        {
            return false;
        }

        return Array.Find(["remote-cache", "remote-executor", "remote-required"], scanned.Has) is { } remote
            ? throw new CommandLineException($"--{(scanned.Has("offline") ? "offline" : "frozen")} cannot be used with --{remote}, which needs a network")
            : true;
    }

    private static BuildFlags Flags(ScannedCommand scanned)
    {
        int? jobs = null;
        if (scanned.Last("jobs") is { } jobsText)
        {
            jobs = int.TryParse(jobsText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed is > 0 and <= 4096
                ? parsed
                : throw new CommandLineException($"--jobs takes a number from 1 to 4096, not '{jobsText}'");
        }

        int? remoteJobs = null;
        if (scanned.Last("remote-jobs") is { } remoteJobsText)
        {
            remoteJobs = int.TryParse(remoteJobsText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed is > 0 and <= 4096
                ? parsed
                : throw new CommandLineException($"--remote-jobs takes a number from 1 to 4096, not '{remoteJobsText}'");
        }

        if (scanned.Has("noremote") && (scanned.Last("remote-cache") is not null || scanned.Last("remote-executor") is not null))
        {
            throw new CommandLineException("--noremote cannot be used with --remote-cache or --remote-executor");
        }

        if (scanned.Has("noremote") && scanned.Has("remote-required"))
        {
            throw new CommandLineException("--noremote cannot be used with --remote-required, which needs a remote executor");
        }

        var offline = IsOffline(scanned);

        var test = TestOptionsOf(scanned);
        var resources = LocalResourcesOf(scanned);
        var (workingSet, workingSetDisabled) = WorkingSetOf(scanned);
        var workingSetStrict = scanned.Has("working-set-strict");

        var platforms = PlatformsOf(scanned.All("platform"));
        var modes = ModesOf(scanned.All("mode"));
        var firstPlatform = platforms.Count > 0 ? platforms[0] : (BuiltIn: (Platform?)null, Name: (string?)null);
        var flags = new BuildFlags
        {
            LocalResources = resources,
            WorkingSet = workingSet,
            WorkingSetDisabled = workingSetDisabled,
            WorkingSetStrict = workingSetStrict,
            Since = scanned.Last("since") is not { } since ? null
                : since.Trim().Length > 0 ? since.Trim()
                : throw new CommandLineException("--since needs a commit, such as --since main"),
            SourceDigests = SourceDigestsOf(scanned),
            CpuLoadScheduling = scanned.Has("cpu-load-scheduling"),
            MemoryLoadScheduling = scanned.Has("memory-load-scheduling"),
            IoPriority = scanned.Last("io-priority") switch
            {
                "low" => Driver.IoPriorityLevel.Low,
                "idle" => Driver.IoPriorityLevel.Idle,
                _ => Driver.IoPriorityLevel.Normal,
            },
            Remote = RemoteOptionsOf(scanned),
            RemoteCache = RemoteAddress(scanned.Last("remote-cache"), "--remote-cache"),
            RemoteExecutor = RemoteAddress(scanned.Last("remote-executor"), "--remote-executor"),
            NoRemote = scanned.Has("noremote") || offline,
            RemoteDownload = scanned.Last("remote-download-outputs") switch
            {
                "all" => RemoteDownload.All,
                "minimal" => throw new CommandLineException(
                    "--remote-download-outputs=minimal arrives with on-demand downloads in a later Tazel; use all or toplevel"),
                _ => RemoteDownload.TopLevel,
            },
            RemoteJobs = remoteJobs,
            RemoteRequired = scanned.Has("remote-required"),
            Test = test,
            Mode = modes.Count > 0 ? modes[0] : null,
            Modes = modes,
            Platform = firstPlatform.BuiltIn,
            PlatformName = firstPlatform.Name,
            Platforms = platforms,
            Jobs = jobs,
            KeepGoing = scanned.Has("keep-going"),
            Recompile = scanned.Has("recompile"),
            NoCache = scanned.Has("nocache"),
            Locked = scanned.Has("locked") || scanned.Has("frozen"),
            Frozen = scanned.Has("frozen"),
            Offline = offline,
        };
        flags.FeaturesOn.AddRange(scanned.All("feature"));
        flags.FeaturesOff.AddRange(scanned.All("nofeature"));
        flags.CompilerOptions.AddRange(scanned.All("compiler-options"));
        flags.CCompilerOptions.AddRange(scanned.All("c-compiler-options"));
        flags.CppCompilerOptions.AddRange(scanned.All("cpp-compiler-options"));
        flags.LinkerOptions.AddRange(scanned.All("linker-options"));
        flags.ZigCompilerOptions.AddRange(scanned.All("zig-compiler-options"));
        flags.BuildSettings.AddRange(scanned.Settings);
        return flags;
    }

    // The last of the two wins; without either, tazel_options.txt decides.
    private static bool? SourceDigestsOf(ScannedCommand scanned) => LastOf(scanned, "source-digests", "nosource-digests") switch
    {
        "source-digests" => true,
        "nosource-digests" => false,
        _ => null,
    };

    private static List<BuildMode> ModesOf(IEnumerable<string> raw)
    {
        var list = new List<BuildMode>();
        foreach (var item in raw)
        {
            var mode = item switch
            {
                "debug" => BuildMode.Debug,
                "release" => BuildMode.Release,
                _ => throw new CommandLineException($"--mode takes debug, release, not '{item}'"),
            };
            if (!list.Contains(mode))
            {
                list.Add(mode);
            }
        }

        return list;
    }

    private static List<(Platform? BuiltIn, string? Name)> PlatformsOf(IEnumerable<string> raw)
    {
        var list = new List<(Platform? BuiltIn, string? Name)>();
        foreach (var item in raw)
        {
            if (string.IsNullOrWhiteSpace(item))
            {
                throw new CommandLineException("--platform has an empty entry");
            }

            var parsed = PlatformOf(item);
            if (!list.Contains(parsed))
            {
                list.Add(parsed);
            }
        }

        return list;
    }

    /// <summary>
    /// What <c>--platform</c> names: a built-in platform, or the label or short name of one the module declares, which
    /// is found once the module is loaded. Anything else is refused here, with the nearest built-in name.
    /// </summary>
    private static (Platform? Platform, string? Name) PlatformOf(string? text)
    {
        if (text is null)
        {
            return (null, null);
        }

        if (Platforms.TryParse(text, out var builtIn))
        {
            return (builtIn, null);
        }

        if (text.Contains("//", StringComparison.Ordinal) || Label.Labels.IsName(text))
        {
            return (null, text);
        }

        var near = Suggestions.Nearest(text, Platforms.Names);
        throw new CommandLineException(
            $"--platform takes a built-in platform ({string.Join(", ", Platforms.Names)}), the label of a platform of the " +
            $"module or a name MODULE.csx gives one, not '{text}'{(near is null ? "" : $"; did you mean {near}?")}");
    }

    private static MachineReadableCliCommand MakeMachineReadable(ScannedCommand scanned, OutputOptions output)
    {
        if (scanned.Positional is not ["cli"])
        {
            throw new CommandLineException("tazel machine-readable takes one subcommand, cli: tazel machine-readable cli [--format proto|json] [--output <file>]");
        }

        var format = scanned.Last("format") ?? "proto";
        return format is "proto" or "json"
            ? new MachineReadableCliCommand(output, format == "json", scanned.Last("output"))
            : throw new CommandLineException($"tazel machine-readable cli takes --format proto or json, not '{format}'");
    }

    private static DocCommand MakeDoc(ScannedCommand scanned, OutputOptions output)
    {
        if (scanned.Has("short") && scanned.Has("long"))
        {
            throw new CommandLineException("--short and --long cannot be used together");
        }

        var length = scanned.Has("short") ? HelpLength.Short : scanned.Has("long") ? HelpLength.Long : HelpLength.Medium;
        var subject = scanned.Positional.Count > 0 ? scanned.Positional[0] : null;
        var path = scanned.Positional.Skip(1).ToList();
        // Unknown subjects fail here, before anything is written to standard output.
        _ = Documentation.Render(subject, path, length);
        return new DocCommand(output, subject, path, length);
    }

    private static readonly string[] PluginsActions = ["trust", "untrust", "trusted", "push", "yank", "unyank"];

    private static LoginCommand MakeLogin(ScannedCommand scanned, OutputOptions output)
    {
        if (scanned.Positional.Count > 0)
        {
            throw new CommandLineException(
                "tazel login never accepts a token on the command line (it would stay in shell history); " +
                "run `tazel login` interactively or pipe the token on standard input");
        }

        var api = ParseOptionalApiUri(scanned.Last("api"));
        var registry = scanned.Last("registry");
        if (api is not null && registry is not null)
        {
            throw new CommandLineException("tazel login cannot combine --registry with --api");
        }

        return new LoginCommand(output, api, registry);
    }

    private static LogoutCommand MakeLogout(ScannedCommand scanned, OutputOptions output)
    {
        if (scanned.Positional.Count > 0)
        {
            throw new CommandLineException("tazel logout takes no positional arguments");
        }

        var api = ParseOptionalApiUri(scanned.Last("api"));
        var registry = scanned.Last("registry");
        if (api is not null && registry is not null)
        {
            throw new CommandLineException("tazel logout cannot combine --registry with --api");
        }

        return new LogoutCommand(output, api, registry);
    }

    private static Uri? ParseOptionalApiUri(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            throw new CommandLineException($"--api '{raw}' is not a valid absolute URL");
        }

        return uri;
    }

    private static PluginsCommand MakePlugins(ScannedCommand scanned, OutputOptions output)
    {
        var word = scanned.Positional.Count > 0 ? scanned.Positional[0] : null;
        if (word is null || !PluginsActions.Contains(word, StringComparer.Ordinal))
        {
            throw new CommandLineException(
                $"tazel plugins takes {string.Join(", ", PluginsActions)}" +
                (word is not null && Suggestions.Nearest(word, PluginsActions) is { } near ? $"; did you mean {near}?" : ""));
        }

        return word switch
        {
            "push" => MakePluginsPush(scanned, output),
            "yank" => MakePluginsYank(scanned, output, isYank: true),
            "unyank" => MakePluginsYank(scanned, output, isYank: false),
            _ => MakePluginsTrustAction(scanned, output, word),
        };
    }

    private static PluginsCommand MakePluginsTrustAction(ScannedCommand scanned, OutputOptions output, string word)
    {
        var wanted = word == "trusted" ? 1 : 2;
        if (scanned.Positional.Count != wanted)
        {
            throw new CommandLineException(word switch
            {
                "trust" => "tazel plugins trust takes the path of one plugin archive",
                "untrust" => "tazel plugins untrust takes the id (group.name) or the SHA-256 of one trusted plugin",
                _ => "tazel plugins trusted takes nothing",
            });
        }

        if (word != "trust" && scanned.Has("allow-programs"))
        {
            throw new CommandLineException("--allow-programs belongs to tazel plugins trust");
        }

        RejectPublishOptions(scanned, word);
        var action = word switch
        {
            "trust" => PluginsAction.Trust,
            "untrust" => PluginsAction.Untrust,
            _ => PluginsAction.Trusted,
        };
        return new PluginsCommand(output, action, wanted == 2 ? scanned.Positional[1] : null, scanned.Has("allow-programs"));
    }

    private static PluginsCommand MakePluginsPush(ScannedCommand scanned, OutputOptions output)
    {
        var archive = (scanned.Positional.Count, scanned.AfterDashes.Count) switch
        {
            (2, 0) => scanned.Positional[1],
            (1, 1) => scanned.AfterDashes[0],
            _ => throw new CommandLineException("tazel plugins push takes the path of one plugin archive (.tazel.tar.xz)"),
        };

        if (scanned.Has("allow-programs") || scanned.Has("reason"))
        {
            throw new CommandLineException("--allow-programs and --reason do not apply to tazel plugins push");
        }

        return new PluginsCommand(
            output,
            PluginsAction.Push,
            archive,
            AllowPrograms: false,
            ApiAddress: ParseOptionalApiUri(scanned.Last("api")),
            ManifestPath: scanned.Last("manifest"),
            SbomPath: scanned.Last("sbom"));
    }

    private static YankCommand MakeYank(ScannedCommand scanned, OutputOptions output)
    {
        var undo = scanned.Has("undo");
        var reason = scanned.Last("reason");
        if (scanned.Positional is not [var spec] || spec.Split('@') is not [var module, var version] || module.Split(':') is not [var group, var name])
        {
            throw new CommandLineException("tazel yank takes one version of a module: <group>:<name>@<version>, such as com.example:json@1.4.2");
        }

        if (!NuGetVersion.TryParseStrict(version, out var parsed))
        {
            throw new CommandLineException($"'{version}' is no version such as 1.4.2");
        }

        try
        {
            // They become directories of the registry.
            RegistryProtocolValidation.ValidateGroup(group);
            RegistryProtocolValidation.ValidateName(name);
        }
        catch (RegistryProtocolException error)
        {
            throw new CommandLineException(error.Message, error);
        }

        return undo == string.IsNullOrWhiteSpace(reason)
            ? new YankCommand(output, scanned.Last("registry"), group, name, parsed, undo ? null : reason!.Trim())
            : throw new CommandLineException(undo ? "--undo takes no --reason" : "tazel yank needs --reason <text>, which everybody can read who has the version");
    }

    private static PluginsCommand MakePluginsYank(ScannedCommand scanned, OutputOptions output, bool isYank)
    {
        var actionWord = isYank ? "yank" : "unyank";
        if (scanned.Positional.Count != 2)
        {
            throw new CommandLineException($"tazel plugins {actionWord} takes <group>.<name>@<version>");
        }

        if (scanned.Has("allow-programs") || scanned.Has("manifest") || scanned.Has("sbom"))
        {
            throw new CommandLineException($"--allow-programs, --manifest, and --sbom do not apply to tazel plugins {actionWord}");
        }

        var reason = ValidateYankReason(scanned, isYank);
        return new PluginsCommand(
            output,
            isYank ? PluginsAction.Yank : PluginsAction.Unyank,
            scanned.Positional[1],
            AllowPrograms: false,
            Reason: reason,
            ApiAddress: ParseOptionalApiUri(scanned.Last("api")));
    }

    private static string? ValidateYankReason(ScannedCommand scanned, bool isYank)
    {
        var reason = scanned.Last("reason");
        if (isYank && string.IsNullOrWhiteSpace(reason))
        {
            throw new CommandLineException("tazel plugins yank requires --reason <text>");
        }

        if (!isYank && scanned.Has("reason"))
        {
            throw new CommandLineException("--reason belongs to tazel plugins yank");
        }

        return reason;
    }

    private static void RejectPublishOptions(ScannedCommand scanned, string word)
    {
        if (scanned.Has("api") || scanned.Has("reason") || scanned.Has("manifest") || scanned.Has("sbom"))
        {
            throw new CommandLineException($"--api, --reason, --manifest, and --sbom do not apply to tazel plugins {word}");
        }
    }

    private static readonly string[] ToolchainActions = ["list", "which", "doctor", "fetch"];

    private static ToolchainCommand MakeToolchain(ScannedCommand scanned, OutputOptions output)
    {
        var word = scanned.Positional.Count > 0 ? scanned.Positional[0] : null;
        var action = word switch
        {
            "list" => ToolchainAction.List,
            "which" => ToolchainAction.Which,
            "doctor" => ToolchainAction.Doctor,
            "fetch" => ToolchainAction.Fetch,
            null => throw new CommandLineException($"tazel toolchain takes {string.Join(", ", ToolchainActions)}"),
            _ => throw new CommandLineException(
                $"tazel toolchain takes {string.Join(", ", ToolchainActions)}" +
                (Suggestions.Nearest(word, ToolchainActions) is { } near ? $"; did you mean {near}?" : "")),
        };
        if (scanned.Positional.Count > 1)
        {
            throw new CommandLineException($"tazel toolchain {word} takes no '{scanned.Positional[1]}'");
        }

        if (action != ToolchainAction.Which && (scanned.Has("platform") || scanned.Settings.Count > 0))
        {
            throw new CommandLineException(
                scanned.Settings.Count > 0
                    ? $"{scanned.Settings[0].Written} belongs to tazel toolchain which"
                    : "--platform belongs to tazel toolchain which");
        }

        var flags = Flags(scanned);
        if (flags.Platforms.Count > 1)
        {
            throw new CommandLineException("tazel toolchain which takes one platform");
        }

        return new ToolchainCommand(output, action, flags);
    }

    /// <summary>The address of <paramref name="option"/>: an absolute URL; what its scheme allows is checked with its settings.</summary>
    // A cache may also be an S3 bucket or a Redis server; an executor speaks REAPI only.
    private static Uri? RemoteAddress(string? text, string option) =>
        text is null ? null
        : Uri.TryCreate(text, UriKind.Absolute, out var address) && (address.Scheme is "https" or "http" or "grpcs" or "grpc" or "grpc+unix" ||
            (option == "--remote-cache" && address.Scheme is "s3" or "redis" or "rediss"))
            ? address
            : throw new CommandLineException(option == "--remote-cache"
                ? $"{option} takes an https://, grpcs://, grpc://, grpc+unix://, s3://, redis:// or rediss:// URL, not '{text}'"
                : $"{option} takes a grpcs://, grpc:// or grpc+unix:// URL, not '{text}'");

    private static Command MakeShellCompletion(ScannedCommand scanned, OutputOptions output)
    {
        if (scanned.Positional.Count != 1)
        {
            throw new CommandLineException("tazel shell-completion takes one shell: bash, zsh, fish or powershell");
        }

        var raw = scanned.Positional[0];
        if (ShellCompletion.TryParse(raw, out var shell))
        {
            return new ShellCompletionCommand(output, shell);
        }

        var near = raw.Equals("pwsh", StringComparison.OrdinalIgnoreCase) || raw.Equals("ps", StringComparison.OrdinalIgnoreCase)
            ? "powershell"
            : Suggestions.Nearest(raw, ShellCompletion.Names);
        throw new CommandLineException(
            $"tazel shell-completion takes bash, zsh, fish or powershell, not '{raw}'" +
            (near is null ? "" : $"; did you mean {near}?"));
    }

    private static ExplainCommand Explain(OutputOptions output, List<string> positional, bool @short, bool @long)
    {
        if (@short && @long)
        {
            throw new CommandLineException("--short and --long cannot be used together");
        }

        if (positional.Count != 1)
        {
            throw new CommandLineException("tazel explain takes one error code, such as tazel explain E0406");
        }

        var code = positional[0].ToUpperInvariant();
        if (!ErrorCodes.IsCode(code))
        {
            throw new CommandLineException($"'{positional[0]}' is not an error code: E and four digits, such as E0406");
        }

        if (ErrorCodes.Find(code) is null)
        {
            var near = Suggestions.Nearest(code, ErrorCodes.Codes.Select(entry => entry.Code).ToList());
            throw new CommandLineException($"Tazel has no error {code}{(near is null ? "" : $"; did you mean {near}?")}");
        }

        var length = @short ? HelpLength.Short : @long ? HelpLength.Long : HelpLength.Medium;
        return new ExplainCommand(output, code, length);
    }

    private static void NoPositional(string command, List<string> positional)
    {
        if (positional.Count > 0)
        {
            throw new CommandLineException($"tazel {command} takes no '{positional[0]}'");
        }
    }
}

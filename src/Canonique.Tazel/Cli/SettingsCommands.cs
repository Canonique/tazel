// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Configuration;
using Canonique.Tazel.Dsl.Settings;
using Canonique.Tazel.INI;
using Canonique.Tazel.Output;

namespace Canonique.Tazel.Cli;

/// <summary><c>tazel settings validate|what-is|get|edit|delete</c>.</summary>
internal sealed record SettingsCommand(
    OutputOptions Output,
    string Action,
    string? Target,
    IReadOnlyList<string> Properties,
    LayerKind? Scope) : Command(Output);

/// <summary><c>tazel ferme settings validate|what-is|get|edit|delete</c>.</summary>
internal sealed record FermeSettingsCommand(
    OutputOptions Output,
    string Action,
    string? Target,
    IReadOnlyList<string> Properties,
    string? ExplicitFile) : Command(Output);

/// <summary>Schema metadata for one setting key used by <c>what-is</c>.</summary>
internal sealed record SettingKeySchema(string Section, string Key, string Type, string Default, string Meaning, bool Repeatable = false)
{
    public string FullName => $"{Section}.{Key}";
}

/// <summary>Implements <c>tazel settings</c> and <c>tazel ferme settings</c>.</summary>
internal sealed class SettingsCommands(Reporter reporter, string workingDirectory)
{
    internal static IReadOnlyList<SettingKeySchema> TazelSchema { get; } =
    [
        new("Sandbox", "Enabled", "True or False", "False", "Run local builds, tests, and plugins inside the OS sandbox. True in any layer cannot be turned off by a higher layer."),
        new("Sandbox", "Network", "True or False", "False", "Allow network access inside the local sandbox."),
        new("Compilation", "Platform", "platform name (e.g. linux-amd64)", "host platform", "Default target platform unless --platform overrides it."),
        new("Compilation", "SourceDigests", "True or False", "False", "Write Clang source digests into debug info."),
        new("Compilation", "WorkingSet", "module-relative path or auto (repeatable)", "none", "Focus Celeste working-set paths. A higher layer setting WorkingSet replaces the whole list.", Repeatable: true),
        new("Compilation", "WorkingSetStrict", "True or False", "False", "Fail immediately when an out-of-working-set edit intersects the verification set. Requires WorkingSet."),
        new("Compilation.LocalResources", "CPU", "number or expression (e.g. host-cpus-1)", "host-cpus", "Local CPU resource budget for parallel actions."),
        new("Compilation.LocalResources", "Memory", "size or expression (e.g. host-ram*0.67)", "host-ram*0.67", "Local memory resource budget for parallel actions."),
        new("Customize", "MessageLanguage", "Auto or language code (e.g. en-us, fr-fr)", "Auto", "Language of user-facing diagnostics."),
        new("Customize", "Color", "Auto, Always, or Never", "Auto", "Terminal color output mode."),
        new("Customize", "Progress", "Auto, Always, or Never", "Auto", "Interactive progress bar mode."),
        new("Customize", "Verbose", "True or False", "False", "Enable verbose diagnostic output. Cannot be True together with Customize.Quiet."),
        new("Customize", "Quiet", "True or False", "False", "Suppress non-error output. Cannot be True together with Customize.Verbose."),
        new("DotNET", "GCHeapHardLimit", "size (unsuffixed = MiB; B, K, M, G, T)", ".NET default", "GC heap hard limit applied before CLR startup. User-only ($TAZEL_HOME/User/tazel_settings.txt)."),
        new("DotNET", "GCHeapHardLimitPercent", "integer 1..100", ".NET default", "GC heap hard limit percentage. User-only."),
        new("DotNET", "GCSettings.LatencyMode", "Batch, Interactive, LowLatency, or SustainedLowLatency", ".NET default", ".NET GC latency mode. User-only."),
        new("DotNET", "ThreadPool.MinWorkerThreads", "integer >= 1", ".NET default", "Minimum .NET ThreadPool worker threads. User-only."),
        new("DotNET", "ThreadPool.MaxWorkerThreads", "integer >= 1", ".NET default", "Maximum .NET ThreadPool worker threads. User-only."),
        new("Daemon", "AutoStart", "True or False", "True", "Automatically start the background daemon for build, test, and query. User-only."),
        new("Daemon", "IdleMinutes", "integer >= 0 (0 disables)", "180", "Idle timeout in minutes before the daemon exits. User-only."),
        new("Daemon", "MaxHeap", "size (unsuffixed = MiB; B, K, M, G, T)", "2G (or DotNET.GCHeapHardLimit)", "Daemon heap hard limit. Precedence: TAZEL_DAEMON_MAX_HEAP > Daemon.MaxHeap > DotNET.GCHeapHardLimit. User-only."),
        new("Daemon", "Directory", "directory path", "$TAZEL_HOME/Daemon", "Directory holding daemon sockets and metadata. User-only."),
        new("Trash", "MaxAge", "integer days 0..36500", "30", "Automatic Trash GC age limit in days. User-only."),
        new("Trash", "MaxSize", "size (unsuffixed = MiB; B, K, M, G, T)", "10240M", "Automatic Trash GC total size limit. User-only."),
        new("SetShellOutputs", "<Name>", "shell command string", "none", "Named shell command available to [SetEnvironment] via <Var>.GetShellOutput=<Name>. User-only; OS-specific sections: .OnlyUnix, .OnlyLinux, .OnlyMacOS, .OnlyWindows."),
        new("SetEnvironment", "<Name>", "string or <Name>.GetShellOutput=<ShellKey>", "none", "Named values read exclusively by GetEnvironment.From(...) in MODULE.csx / BUILD.csx. NOT OS/shell environment variables: never passed to shells, compilers, tests, child processes, or Environment.GetEnvironmentVariable."),
    ];

    internal static IReadOnlyList<SettingKeySchema> FermeSchema { get; } =
    [
        new("Ferme", "Listen", "grpcs://, grpc://, or grpc+unix:// URI (repeatable)", "none", "Addresses the Ferme listens on. May be repeated.", Repeatable: true),
        new("Ferme", "Instance", "instance path (e.g. team-a)", "empty", "REAPI instance name served by the Ferme."),
        new("Ferme", "Execution", "True or False", "False", "Enable remote action execution scheduling."),
        new("Ferme.TLS", "Certificate", "PEM file path", "none", "TLS certificate chain PEM file for grpcs:// listeners."),
        new("Ferme.TLS", "CertificateKey", "PEM file path", "none", "TLS private key PEM file for grpcs:// listeners."),
        new("Ferme.Anonymous", "CacheRead", "True or False", "False", "Allow unauthenticated clients to read the remote cache."),
        new("Ferme.Anonymous", "CacheWrite", "True or False", "False", "Allow unauthenticated clients to write the remote cache (requires CacheRead=True)."),
        new("Ferme.Storage", "Directory", "directory path", "$TAZEL_HOME/Ferme", "Directory storing blobs, action results, and tokens."),
        new("Ferme.Storage", "MaxSize", "size (unsuffixed = MiB; B, K, M, G, T)", "10G", "Maximum total storage size of the Ferme cache."),
        new("Ferme.Storage", "MaxBlobSize", "size (unsuffixed = MiB; B, K, M, G, T)", "min(MaxSize, 1G)", "Maximum size of a single cached blob."),
        new("Worker", "Ferme", "grpcs:// or grpc+unix:// URI", "internal when [Ferme] is present", "Address of the Ferme server the worker connects to."),
        new("Worker", "TokenFile", "file path", "internal when [Ferme] is present", "File containing a worker-scoped bearer token."),
        new("Worker", "Name", "worker identifier", "machine hostname", "Worker name advertised to the Ferme scheduler."),
        new("Worker", "Slots", "Auto or integer 1..1024", "Auto", "Maximum concurrent actions executed by the worker."),
        new("Worker.MicroVM", "Memory", "size (unsuffixed = MiB; 256M..1048576M)", "2048M", "RAM allocated to each action MicroVM."),
        new("Worker.MicroVM", "CPUs", "integer 1..256", "1", "vCPUs allocated to each action MicroVM."),
        new("Worker.Storage", "Directory", "directory path", "$TAZEL_HOME/FermeWorker", "Directory for worker input cache and scratch action trees."),
        new("Worker.Storage", "MaxSize", "size (unsuffixed = MiB; B, K, M, G, T)", "10G", "Maximum size of the worker input cache."),
        new("Worker.Storage", "MinFree", "size (unsuffixed = MiB; B, K, M, G, T)", "1G", "Minimum free disk space required to keep running actions."),
        new("Worker.Properties", "<Key>", "string (no commas)", "OSFamily=linux, ISA=x86-64", "Custom REAPI platform properties advertised by the worker."),
    ];

    public int Run(SettingsCommand command) => command.Action switch
    {
        "validate" => ValidateTazel(command.Target, command.Scope),
        "what-is" => WhatIs(command.Target!, TazelSchema, TazelSettingsFile.KnownSections, TazelSettings.FileName),
        "get" => GetTazel(command.Target, command.Scope),
        "edit" => EditTazel(command.Target!, command.Properties, command.Scope),
        _ => DeleteTazel(command.Target!, command.Scope),
    };

    public int RunFerme(FermeSettingsCommand command) => command.Action switch
    {
        "validate" => ValidateFerme(command.Target ?? command.ExplicitFile),
        "what-is" => WhatIs(command.Target!, FermeSchema, FermeSettingsFile.KnownSections, FermeSettingsFile.FileName),
        "get" => GetFerme(command.Target, command.ExplicitFile),
        "edit" => EditFerme(command.Target!, command.Properties, command.ExplicitFile),
        _ => DeleteFerme(command.Target!, command.ExplicitFile),
    };

    private string Shown(string file) => ConfigurationCommands.ShownFrom(workingDirectory, file);

    private int ValidateTazel(string? explicitFile, LayerKind? scope)
    {
        if (explicitFile is not null)
        {
            var full = Path.GetFullPath(explicitFile, workingDirectory);
            if (!File.Exists(full))
            {
                throw new TazelSettingsException($"{explicitFile} does not exist");
            }

            var userPath = TryUserSettingsPath();
            var isUser = userPath is not null && string.Equals(full, Path.GetFullPath(userPath), StringComparison.OrdinalIgnoreCase);
            IReadOnlySet<string>? userShellKeys = null;
            if (!isUser && userPath is not null && File.Exists(userPath))
            {
                var userParsed = TazelSettingsFile.Parse(File.ReadAllText(userPath), userPath, isUserLayer: true, validateCrossConstraints: false);
                userShellKeys = new HashSet<string>(userParsed.Settings.ShellOutputs.Select(s => s.Name), StringComparer.Ordinal);
            }

            TazelSettingsFile.Parse(File.ReadAllText(full), full, isUserLayer: isUser, knownShellOutputNames: userShellKeys);
            reporter.Plain($"valid: {Shown(full)}");
            return 0;
        }

        IReadOnlyList<Layer> layers;
        try
        {
            layers = scope is { } only
                ? (File.Exists(ConfigurationLayers.FileOf(only, TazelSettings.FileName, workingDirectory))
                    ? [new Layer(only, ConfigurationLayers.FileOf(only, TazelSettings.FileName, workingDirectory))]
                    : [])
                : ConfigurationLayers.For(TazelSettings.FileName, workingDirectory);
        }
        catch (ConfigurationHomeException error)
        {
            throw new CommandLineException(error.Message, error);
        }

        if (layers.Count == 0)
        {
            reporter.Plain($"no {TazelSettings.FileName} holds here{(scope is null ? "" : " in that layer")}; there is nothing to check");
            return 0;
        }

        if (scope is null)
        {
            var merged = TazelSettingsFile.MergeLayers(layers);
            foreach (var layer in merged.Layers)
            {
                reporter.Plain($"valid: {Shown(layer.File)} ({layer.Description})");
            }
        }
        else
        {
            var layer = layers[0];
            var isUser = layer.Kind == LayerKind.User;
            IReadOnlySet<string>? userShellKeys = null;
            if (!isUser && TryUserSettingsPath() is { } up && File.Exists(up))
            {
                var userParsed = TazelSettingsFile.Parse(File.ReadAllText(up), up, isUserLayer: true, validateCrossConstraints: false);
                userShellKeys = new HashSet<string>(userParsed.Settings.ShellOutputs.Select(s => s.Name), StringComparer.Ordinal);
            }

            TazelSettingsFile.Parse(File.ReadAllText(layer.File), layer.File, isUserLayer: isUser, knownShellOutputNames: userShellKeys);
            reporter.Plain($"valid: {Shown(layer.File)} ({layer.Description})");
        }

        return 0;
    }

    private int WhatIs(string target, IReadOnlyList<SettingKeySchema> schema, IReadOnlyList<string> sections, string fileName)
    {
        var exactKey = schema.FirstOrDefault(item => string.Equals(item.FullName, target, StringComparison.Ordinal));
        if (exactKey is not null)
        {
            reporter.Strong(exactKey.FullName);
            reporter.Plain($"type: {exactKey.Type}");
            reporter.Plain($"default: {exactKey.Default}");
            reporter.Plain(exactKey.Meaning);
            return 0;
        }

        if (sections.Contains(target, StringComparer.Ordinal))
        {
            reporter.Strong($"[{target}]");
            var sectionItems = schema.Where(item =>
                string.Equals(item.Section, target, StringComparison.Ordinal) ||
                (target.StartsWith("SetShellOutputs.", StringComparison.Ordinal) && item.Section == "SetShellOutputs")).ToList();
            foreach (var item in sectionItems)
            {
                reporter.Plain($"  {item.Key} ({item.Type}; default: {item.Default}): {item.Meaning}");
            }

            return 0;
        }

        var allNames = sections.Concat(schema.Select(item => item.FullName)).Distinct(StringComparer.Ordinal).ToList();
        var near = Suggestions.Nearest(target, allNames);
        throw new CommandLineException(
            $"'{target}' is not a section or setting of {fileName}" +
            (near is null ? "" : $"; did you mean {near}?"));
    }

    private int GetTazel(string? target, LayerKind? scope)
    {
        LayeredSettings layered;
        if (scope is { } only)
        {
            string file;
            try
            {
                file = ConfigurationLayers.FileOf(only, TazelSettings.FileName, workingDirectory);
            }
            catch (ConfigurationHomeException error)
            {
                throw new CommandLineException(error.Message, error);
            }

            if (!File.Exists(file))
            {
                reporter.Plain($"no {TazelSettings.FileName} in that layer");
                return 0;
            }

            layered = TazelSettingsFile.MergeLayers([new Layer(only, file)]);
        }
        else
        {
            layered = TazelSettingsFile.Layered(workingDirectory);
        }

        var entries = FlattenTazelValues(layered.Settings);
        if (target is null)
        {
            foreach (var (key, value) in entries)
            {
                var origin = layered.Origins.TryGetValue(key, out var layer) ? $"{Shown(layer.File)}, {layer.Description}" : "default";
                reporter.Plain($"{key}: {value} ({origin})");
            }

            return 0;
        }

        if (entries.TryGetValue(target, out var exact))
        {
            var origin = layered.Origins.TryGetValue(target, out var layer) ? $"{Shown(layer.File)}, {layer.Description}" : "default";
            reporter.Plain($"{target}: {exact} ({origin})");
            return 0;
        }

        if (TazelSettingsFile.KnownSections.Contains(target, StringComparer.Ordinal))
        {
            var prefix = target + ".";
            var matched = entries.Where(kv => kv.Key.StartsWith(prefix, StringComparison.Ordinal)).ToList();
            if (matched.Count == 0)
            {
                reporter.Plain($"[{target}]: (empty)");
                return 0;
            }

            foreach (var (key, value) in matched)
            {
                var origin = layered.Origins.TryGetValue(key, out var layer) ? $"{Shown(layer.File)}, {layer.Description}" : "default";
                reporter.Plain($"{key}: {value} ({origin})");
            }

            return 0;
        }

        var near = Suggestions.Nearest(target, TazelSettingsFile.KnownSections.Concat(entries.Keys));
        throw new CommandLineException(
            $"'{target}' is not a section or setting of {TazelSettings.FileName}" +
            (near is null ? "" : $"; did you mean {near}?"));
    }

    private static Dictionary<string, string> FlattenTazelValues(TazelSettings s)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Sandbox.Enabled"] = s.SandboxEnabled ? "True" : "False",
            ["Sandbox.Network"] = s.SandboxNetwork ? "True" : "False",
            ["Compilation.Platform"] = s.Platform?.Name() ?? $"host ({Driver.Host.Platform.Name()})",
            ["Compilation.SourceDigests"] = s.SourceDigests ? "True" : "False",
            ["Compilation.WorkingSet"] = s.WorkingSet.Count == 0 ? "none" : string.Join(", ", s.WorkingSet),
            ["Compilation.WorkingSetStrict"] = s.WorkingSetStrict ? "True" : "False",
            ["Customize.MessageLanguage"] = s.Customize.MessageLanguage is { } lang ? MessageLanguages.Tag(lang) : "Auto",
            ["Customize.Color"] = FormatWhen(s.Customize.Color),
            ["Customize.Progress"] = FormatWhen(s.Customize.Progress),
            ["Customize.Verbose"] = s.Customize.Verbose ? "True" : "False",
            ["Customize.Quiet"] = s.Customize.Quiet ? "True" : "False",
            ["Daemon.AutoStart"] = s.Daemon.AutoStart ? "True" : "False",
            ["Daemon.IdleMinutes"] = s.Daemon.IdleMinutes.ToString(CultureInfo.InvariantCulture),
            ["Daemon.MaxHeap"] = s.Daemon.MaxHeapBytes is { } heap ? IniValues.FormatSize(heap) : "2G",
            ["Daemon.Directory"] = s.Daemon.Directory ?? "default",
            ["Trash.MaxAge"] = s.TrashMaxAgeDays.ToString(CultureInfo.InvariantCulture),
            ["Trash.MaxSize"] = IniValues.FormatSize(s.TrashMaxSizeBytes),
        };

        foreach (var (name, res) in s.LocalResources.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            map[$"Compilation.LocalResources.{name}"] = res.Value;
        }

        foreach (var (name, setting) in s.DotnetSettings.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            map[$"DotNET.{name}"] = Convert.ToString(setting.Value, CultureInfo.InvariantCulture)!;
        }

        foreach (var def in s.ShellOutputs)
        {
            map[$"{TazelSettingsFile.SectionNameOf(def.Scope)}.{def.Name}"] = def.Command;
        }

        foreach (var (name, env) in s.Environment.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            map[$"SetEnvironment.{name}"] = env.ShellOutputKey is { } sk ? $"GetShellOutput({sk})" : env.Literal!;
        }

        return map;
    }

    private static string FormatWhen(When when) => when switch
    {
        When.Always => "Always",
        When.Never => "Never",
        _ => "Auto",
    };

    private int EditTazel(string section, IReadOnlyList<string> properties, LayerKind? scope)
    {
        if (!TazelSettingsFile.KnownSections.Contains(section, StringComparer.Ordinal))
        {
            var near = Suggestions.Nearest(section, TazelSettingsFile.KnownSections);
            throw new CommandLineException(
                $"unknown section [{section}] in {TazelSettings.FileName}" +
                (near is null ? "" : $"; did you mean {near}?"));
        }

        var file = ResolveWritableTazelFile(scope);
        var isUser = scope == LayerKind.User;
        if (!isUser && TazelSettingsFile.UserOnlySections.Contains(section))
        {
            throw new TazelSettingsException(
                $"section [{section}] is allowed only in the user's {TazelSettings.FileName}; pass --user");
        }

        var repeatable = new HashSet<string>(StringComparer.Ordinal) { "WorkingSet" };
        EditIniFile(
            file,
            section,
            properties,
            repeatable,
            updatedText =>
            {
                IReadOnlySet<string>? userShellKeys = null;
                if (!isUser && TryUserSettingsPath() is { } up && File.Exists(up))
                {
                    var userParsed = TazelSettingsFile.Parse(File.ReadAllText(up), up, isUserLayer: true, validateCrossConstraints: false);
                    userShellKeys = new HashSet<string>(userParsed.Settings.ShellOutputs.Select(s => s.Name), StringComparer.Ordinal);
                }

                TazelSettingsFile.Parse(updatedText, file, isUserLayer: isUser, knownShellOutputNames: userShellKeys);
            });
        reporter.Success($"updated [{section}] in {Shown(file)}");
        return 0;
    }

    private int DeleteTazel(string target, LayerKind? scope)
    {
        var file = ResolveWritableTazelFile(scope);
        if (!File.Exists(file))
        {
            throw new CommandLineException($"there is no {Shown(file)} to edit");
        }

        var isUser = scope == LayerKind.User;
        DeleteFromIniFile(
            file,
            target,
            TazelSettingsFile.KnownSections,
            updatedText =>
            {
                IReadOnlySet<string>? userShellKeys = null;
                if (!isUser && TryUserSettingsPath() is { } up && File.Exists(up))
                {
                    var userParsed = TazelSettingsFile.Parse(File.ReadAllText(up), up, isUserLayer: true, validateCrossConstraints: false);
                    userShellKeys = new HashSet<string>(userParsed.Settings.ShellOutputs.Select(s => s.Name), StringComparer.Ordinal);
                }

                TazelSettingsFile.Parse(updatedText, file, isUserLayer: isUser, knownShellOutputNames: userShellKeys);
            });
        reporter.Success($"deleted {target} from {Shown(file)}");
        return 0;
    }

    private int ValidateFerme(string? explicitFile)
    {
        var file = ResolveFermeFile(explicitFile);
        if (!File.Exists(file))
        {
            if (explicitFile is not null)
            {
                throw new TazelSettingsException($"{explicitFile} does not exist");
            }

            reporter.Plain($"no {FermeSettingsFile.FileName} at {Shown(file)}; there is nothing to check");
            return 0;
        }

        FermeSettingsFile.Read(file);
        reporter.Plain($"valid: {Shown(file)}");
        return 0;
    }

    private int GetFerme(string? target, string? explicitFile)
    {
        var file = ResolveFermeFile(explicitFile);
        FermeSettingsDocument doc = File.Exists(file)
            ? FermeSettingsFile.Read(file)
            : FermeSettingsFile.Parse("", file);

        var entries = FlattenFermeValues(doc);
        var originLabel = File.Exists(file) ? Shown(file) : "default";
        if (target is null)
        {
            foreach (var (key, value) in entries)
            {
                var source = doc.PresentKeys.Contains(key) ? originLabel : "default";
                reporter.Plain($"{key}: {value} ({source})");
            }

            return 0;
        }

        if (entries.TryGetValue(target, out var exact))
        {
            var source = doc.PresentKeys.Contains(target) ? originLabel : "default";
            reporter.Plain($"{target}: {exact} ({source})");
            return 0;
        }

        if (FermeSettingsFile.KnownSections.Contains(target, StringComparer.Ordinal))
        {
            var prefix = target + ".";
            var matched = entries.Where(kv => kv.Key.StartsWith(prefix, StringComparison.Ordinal)).ToList();
            if (matched.Count == 0)
            {
                reporter.Plain($"[{target}]: (empty)");
                return 0;
            }

            foreach (var (key, value) in matched)
            {
                var source = doc.PresentKeys.Contains(key) ? originLabel : "default";
                reporter.Plain($"{key}: {value} ({source})");
            }

            return 0;
        }

        var near = Suggestions.Nearest(target, FermeSettingsFile.KnownSections.Concat(entries.Keys));
        throw new CommandLineException(
            $"'{target}' is not a section or setting of {FermeSettingsFile.FileName}" +
            (near is null ? "" : $"; did you mean {near}?"));
    }

    private static Dictionary<string, string> FlattenFermeValues(FermeSettingsDocument doc)
    {
        var s = doc.Server;
        var w = doc.Worker;
        var map = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Ferme.Listen"] = s.Listen.Count == 0 ? "none" : string.Join(", ", s.Listen),
            ["Ferme.Instance"] = string.IsNullOrEmpty(s.Instance) ? "(empty)" : s.Instance,
            ["Ferme.Execution"] = (s.Execution ?? false) ? "True" : "False",
            ["Ferme.TLS.Certificate"] = s.Certificate ?? "none",
            ["Ferme.TLS.CertificateKey"] = s.CertificateKey ?? "none",
            ["Ferme.Anonymous.CacheRead"] = (s.AnonymousCacheRead ?? false) ? "True" : "False",
            ["Ferme.Anonymous.CacheWrite"] = (s.AnonymousCacheWrite ?? false) ? "True" : "False",
            ["Ferme.Storage.Directory"] = s.StorageDirectory ?? "default",
            ["Ferme.Storage.MaxSize"] = s.StorageMaxSizeBytes is { } ms ? IniValues.FormatSize(ms) : "10G",
            ["Ferme.Storage.MaxBlobSize"] = s.StorageMaxBlobSizeBytes is { } mb ? IniValues.FormatSize(mb) : "default",
            ["Worker.Ferme"] = w.Ferme ?? (doc.StartsInternalWorker ? "(internal)" : "none"),
            ["Worker.TokenFile"] = w.TokenFile ?? (doc.StartsInternalWorker ? "(internal)" : "none"),
            ["Worker.Name"] = w.Name ?? "hostname",
            ["Worker.Slots"] = w.Slots is { } slots ? slots.ToString(CultureInfo.InvariantCulture) : "Auto",
            ["Worker.MicroVM.Memory"] = w.MicroVMMemoryBytes is { } mem ? IniValues.FormatSize(mem) : "2048M",
            ["Worker.MicroVM.CPUs"] = (w.MicroVMCpus ?? 1).ToString(CultureInfo.InvariantCulture),
            ["Worker.Storage.Directory"] = w.StorageDirectory ?? "default",
            ["Worker.Storage.MaxSize"] = w.StorageMaxSizeBytes is { } wms ? IniValues.FormatSize(wms) : "10G",
            ["Worker.Storage.MinFree"] = w.StorageMinFreeBytes is { } wmf ? IniValues.FormatSize(wmf) : "1G",
        };

        foreach (var (key, value) in w.Properties.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            map[$"Worker.Properties.{key}"] = value;
        }

        return map;
    }

    private int EditFerme(string section, IReadOnlyList<string> properties, string? explicitFile)
    {
        if (!FermeSettingsFile.KnownSections.Contains(section, StringComparer.Ordinal))
        {
            var near = Suggestions.Nearest(section, FermeSettingsFile.KnownSections);
            throw new CommandLineException(
                $"unknown section [{section}] in {FermeSettingsFile.FileName}" +
                (near is null ? "" : $"; did you mean {near}?"));
        }

        var file = ResolveFermeFile(explicitFile);
        var repeatable = new HashSet<string>(StringComparer.Ordinal) { "Listen" };
        EditIniFile(
            file,
            section,
            properties,
            repeatable,
            updatedText => FermeSettingsFile.Parse(updatedText, file));
        reporter.Success($"updated [{section}] in {Shown(file)}");
        return 0;
    }

    private int DeleteFerme(string target, string? explicitFile)
    {
        var file = ResolveFermeFile(explicitFile);
        if (!File.Exists(file))
        {
            throw new CommandLineException($"there is no {Shown(file)} to edit");
        }

        DeleteFromIniFile(
            file,
            target,
            FermeSettingsFile.KnownSections,
            updatedText => FermeSettingsFile.Parse(updatedText, file));
        reporter.Success($"deleted {target} from {Shown(file)}");
        return 0;
    }

    private string ResolveWritableTazelFile(LayerKind? scope)
    {
        try
        {
            return ConfigurationLayers.FileOf(scope ?? LayerKind.Local, TazelSettings.FileName, workingDirectory, create: true);
        }
        catch (ConfigurationHomeException error)
        {
            throw new CommandLineException(error.Message, error);
        }
    }

    private string ResolveFermeFile(string? explicitFile)
    {
        if (explicitFile is not null)
        {
            return Path.GetFullPath(explicitFile, workingDirectory);
        }

        try
        {
            return FermeSettingsFile.UserFilePath();
        }
        catch (ConfigurationHomeException error)
        {
            throw new CommandLineException(error.Message, error);
        }
    }

    private static string? TryUserSettingsPath()
    {
        try
        {
            return TazelSettingsFile.UserFilePath();
        }
        catch (ConfigurationHomeException)
        {
            return null;
        }
    }

    private static void EditIniFile(
        string file,
        string section,
        IReadOnlyList<string> operations,
        IReadOnlySet<string> repeatableKeys,
        Action<string> validate)
    {
        if (operations.Count == 0)
        {
            throw new CommandLineException("edit requires at least one --properties=Key=Value operation");
        }

        using var held = Lock(file);
        var parseOptions = new IniParseOptions(AllowDuplicateSections: false);
        var editor = File.Exists(file)
            ? IniEditor.From(IniParser.Parse(File.ReadAllText(file), file, parseOptions), parseOptions)
            : IniEditor.Empty(file, parseOptions);

        foreach (var op in operations)
        {
            if (string.IsNullOrWhiteSpace(op))
            {
                throw new CommandLineException("--properties contains an empty entry");
            }

            if (op.StartsWith('-'))
            {
                var rest = op[1..];
                var eq = rest.IndexOf('=');
                if (eq > 0)
                {
                    editor.Remove(section, rest[..eq], rest[(eq + 1)..]);
                }
                else
                {
                    editor.Remove(section, rest);
                }

                continue;
            }

            var isAdd = op.StartsWith('+');
            var body = isAdd ? op[1..] : op;
            var equals = body.IndexOf('=');
            if (equals <= 0)
            {
                throw new CommandLineException($"property '{op}' must be Key=Value, +Key=Value, -Key, or -Key=Value");
            }

            var key = body[..equals];
            var value = body[(equals + 1)..];
            if (isAdd)
            {
                if (!repeatableKeys.Contains(key))
                {
                    throw new CommandLineException($"'+{key}=...' is only allowed for repeatable settings");
                }

                editor.Add(section, key, value);
            }
            else
            {
                editor.Set(section, key, value);
            }
        }

        var updated = editor.Render();
        validate(updated);
        AtomicWrite(file, updated);
    }

    private static void DeleteFromIniFile(
        string file,
        string target,
        IReadOnlyList<string> knownSections,
        Action<string> validate)
    {
        using var held = Lock(file);
        var parseOptions = new IniParseOptions(AllowDuplicateSections: false);
        var editor = IniEditor.From(IniParser.Parse(File.ReadAllText(file), file, parseOptions), parseOptions);

        bool changed;
        if (knownSections.Contains(target, StringComparer.Ordinal))
        {
            changed = editor.DeleteSection(target);
        }
        else
        {
            var matchedSection = knownSections
                .Where(sec => target.StartsWith(sec + ".", StringComparison.Ordinal))
                .OrderByDescending(sec => sec.Length)
                .FirstOrDefault();
            if (matchedSection is null)
            {
                throw new CommandLineException($"'{target}' is not a known section or Section.Key");
            }

            var key = target[(matchedSection.Length + 1)..];
            changed = editor.Remove(matchedSection, key);
        }

        if (!changed)
        {
            throw new CommandLineException($"'{target}' is not set in {file}");
        }

        var updated = editor.Render();
        validate(updated);
        AtomicWrite(file, updated);
    }

    private static void AtomicWrite(string file, string content)
    {
        var canonical = Path.GetFullPath(file);
        RejectReparsePoints(canonical);
        Directory.CreateDirectory(Path.GetDirectoryName(canonical)!);
        RejectReparsePoints(canonical);
        var partial = $"{canonical}.{Guid.NewGuid():N}.partial";
        File.WriteAllText(partial, content, new UTF8Encoding(false));
        File.Move(partial, canonical, overwrite: true);
    }

    private static void RejectReparsePoints(string canonicalPath)
    {
        if (File.Exists(canonicalPath) && File.GetAttributes(canonicalPath).HasFlag(FileAttributes.ReparsePoint))
        {
            throw new IOException($"refusing to write through symbolic link or reparse point '{canonicalPath}'");
        }

        var current = Path.GetDirectoryName(canonicalPath);
        while (!string.IsNullOrEmpty(current))
        {
            var parent = Path.GetDirectoryName(current);
            if (parent is null)
            {
                break;
            }

            if (!IsMacSystemRootLink(current) &&
                Directory.Exists(current) &&
                File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
            {
                throw new IOException($"refusing to write under symbolic link or reparse point directory '{current}'");
            }

            current = parent;
        }
    }

    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage(Justification = "macOS system root firmlinks (/tmp, /var, /etc -> /private/*).")]
    private static bool IsMacSystemRootLink(string path) =>
        OperatingSystem.IsMacOS() &&
        (string.Equals(path, "/tmp", StringComparison.Ordinal) ||
         string.Equals(path, "/var", StringComparison.Ordinal) ||
         string.Equals(path, "/etc", StringComparison.Ordinal));

    private static FileStream Lock(string file)
    {
        var locks = Path.Combine(TazelHome.Directory(), "Locks");
        Directory.CreateDirectory(locks);
        var name = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(file))))[..16];
        var path = Path.Combine(locks, $"settings-{name}.lock");
        for (var attempt = 1; attempt < 100; attempt++)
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

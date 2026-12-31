// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Configuration;
using Canonique.Tazel.Dsl.Options;
using Canonique.Tazel.INI;
using Canonique.Tazel.Output;
using Canonique.Tazel.Runtime;

namespace Canonique.Tazel.Dsl.Settings;

/// <summary>Operating-system filter of a <c>[SetShellOutputs*]</c> section in <c>tazel_settings.txt</c>.</summary>
internal enum ShellOutputScope
{
    /// <summary><c>[SetShellOutputs]</c>: applies on every operating system.</summary>
    All,

    /// <summary><c>[SetShellOutputs.OnlyUnix]</c>: applies on Linux and macOS.</summary>
    OnlyUnix,

    /// <summary><c>[SetShellOutputs.OnlyLinux]</c>: applies on Linux only.</summary>
    OnlyLinux,

    /// <summary><c>[SetShellOutputs.OnlyMacOS]</c>: applies on macOS only.</summary>
    OnlyMacOS,

    /// <summary><c>[SetShellOutputs.OnlyWindows]</c>: applies on Windows only.</summary>
    OnlyWindows,
}

/// <summary>One shell command defined in <c>[SetShellOutputs*]</c> of the user's <c>tazel_settings.txt</c>.</summary>
/// <param name="Name">The shell-output name referenced by <c>&lt;Env&gt;.GetShellOutput=&lt;Name&gt;</c>.</param>
/// <param name="Command">The shell command line to execute.</param>
/// <param name="Scope">The OS filter of the section it came from.</param>
/// <param name="Source">File and line where it was written.</param>
internal sealed record ShellOutputDefinition(string Name, string Command, ShellOutputScope Scope, string Source);

/// <summary>One entry in <c>[SetEnvironment]</c>: either a literal string or a reference to a user shell output.</summary>
/// <param name="Name">The variable name read by <c>GetEnvironment.From</c>.</param>
/// <param name="Literal">The literal string value, or null when <paramref name="ShellOutputKey"/> is set.</param>
/// <param name="ShellOutputKey">The <c>[SetShellOutputs*]</c> key name, or null when <paramref name="Literal"/> is set.</param>
/// <param name="Source">File and line where it was written.</param>
internal sealed record EnvironmentSetting(string Name, string? Literal, string? ShellOutputKey, string Source);

/// <summary>The <c>[Daemon]</c> settings of the user's <c>tazel_settings.txt</c>.</summary>
internal sealed record DaemonSettings
{
    /// <summary>Whether <c>build</c>, <c>test</c>, and <c>query</c> start the daemon automatically; default <c>True</c>.</summary>
    public bool AutoStart { get; init; } = true;

    /// <summary>Minutes of inactivity before the daemon exits (0 disables idle exit); default 180.</summary>
    public int IdleMinutes { get; init; } = Daemon.DaemonConfig.DefaultIdleMinutes;

    /// <summary>Optional heap limit override for the daemon process in bytes; null falls back to <c>[DotNET] GCHeapHardLimit</c> then 2 GiB.</summary>
    public long? MaxHeapBytes { get; init; }

    /// <summary>Optional resolved directory for daemon socket and metadata files.</summary>
    public string? Directory { get; init; }
}

/// <summary>The <c>[Customize]</c> settings of <c>tazel_settings.txt</c>.</summary>
internal sealed record CustomizeSettings
{
    /// <summary>Preferred message language, or null for <c>Auto</c>.</summary>
    public MessageLanguage? MessageLanguage { get; init; }

    /// <summary>Color output preference; default <see cref="When.Auto"/>.</summary>
    public When Color { get; init; } = When.Auto;

    /// <summary>Progress output preference; default <see cref="When.Auto"/>.</summary>
    public When Progress { get; init; } = When.Auto;

    /// <summary>Verbose output flag; default <c>False</c>. Cannot be <c>True</c> together with <see cref="Quiet"/>.</summary>
    public bool Verbose { get; init; }

    /// <summary>Quiet output flag; default <c>False</c>. Cannot be <c>True</c> together with <see cref="Verbose"/>.</summary>
    public bool Quiet { get; init; }
}

/// <summary>
/// Parsed settings from one or more <c>tazel_settings.txt</c> files (Tazel's INI settings syntax).
/// </summary>
internal sealed record TazelSettings
{
    /// <summary>The settings filename.</summary>
    public const string FileName = "tazel_settings.txt";

    /// <summary>Default trash max age in days.</summary>
    public const int DefaultTrashMaxAgeDays = 30;

    /// <summary>Default trash max size in bytes (10 GiB = 10240 MiB).</summary>
    public const long DefaultTrashMaxSizeBytes = 10240L * 1024L * 1024L;

    /// <summary>Whether local builds/tests/plugins run in a sandbox; once <c>True</c> in any layer it stays <c>True</c>.</summary>
    public bool SandboxEnabled { get; init; }

    /// <summary>Whether the sandbox allows network access; default <c>False</c>.</summary>
    public bool SandboxNetwork { get; init; }

    /// <summary>Target platform override, or null for host platform.</summary>
    public Platform? Platform { get; init; }

    /// <summary>Whether Clang writes source digests into debug info; default <c>False</c>.</summary>
    public bool SourceDigests { get; init; }

    /// <summary>Focus Celeste working-set paths (or <c>auto</c>).</summary>
    public IReadOnlyList<string> WorkingSet { get; init; } = [];

    /// <summary>Whether Focus Celeste fails on out-of-working-set edits; valid only when <see cref="WorkingSet"/> is non-empty.</summary>
    public bool WorkingSetStrict { get; init; }

    /// <summary>Local resource limits from <c>[Compilation.LocalResources]</c>, keyed by resource name.</summary>
    public IReadOnlyDictionary<string, LocalResource> LocalResources { get; init; } =
        ReadOnlyDictionary<string, LocalResource>.Empty;

    /// <summary>Output and language customization from <c>[Customize]</c>.</summary>
    public CustomizeSettings Customize { get; init; } = new();

    /// <summary>.NET runtime settings from user-only <c>[DotNET]</c>.</summary>
    public IReadOnlyDictionary<string, DotnetSetting> DotnetSettings { get; init; } =
        ReadOnlyDictionary<string, DotnetSetting>.Empty;

    /// <summary>Daemon settings from user-only <c>[Daemon]</c>.</summary>
    public DaemonSettings Daemon { get; init; } = new();

    /// <summary>Trash GC max age in days from user-only <c>[Trash] MaxAge</c>; default 30.</summary>
    public int TrashMaxAgeDays { get; init; } = DefaultTrashMaxAgeDays;

    /// <summary>Trash GC max size in bytes from user-only <c>[Trash] MaxSize</c>; default 10240 MiB.</summary>
    public long TrashMaxSizeBytes { get; init; } = DefaultTrashMaxSizeBytes;

    /// <summary>All shell output definitions across all <c>[SetShellOutputs*]</c> scopes (user-only).</summary>
    public IReadOnlyList<ShellOutputDefinition> ShellOutputs { get; init; } = [];

    /// <summary>Environment values from <c>[SetEnvironment]</c>, keyed by name.</summary>
    public IReadOnlyDictionary<string, EnvironmentSetting> Environment { get; init; } =
        ReadOnlyDictionary<string, EnvironmentSetting>.Empty;

    /// <summary>Projects these settings into the legacy <see cref="TazelOptions"/> record used by existing callers.</summary>
    public TazelOptions ToTazelOptions() => new()
    {
        SandboxingWithMicroVM = SandboxEnabled,
        MicroVMNetwork = SandboxNetwork,
        Platform = Platform,
        MessageLanguage = Customize.MessageLanguage,
        DotnetSettings = DotnetSettings.Values.ToList(),
        LocalResources = LocalResources.Values.ToList(),
        TrashMaxAgeDays = TrashMaxAgeDays,
        TrashMaxSizeMiB = (int)Math.Clamp((TrashMaxSizeBytes + (1024L * 1024L - 1)) / (1024L * 1024L), 0, 1_048_576 * 16),
        WorkingSet = WorkingSet,
        WorkingSetStrict = WorkingSetStrict,
        SourceDigests = SourceDigests,
        StartDaemon = Daemon.AutoStart,
    };
}

/// <summary>Effective layered <see cref="TazelSettings"/> together with per-key origin layers.</summary>
/// <param name="Settings">The merged effective settings.</param>
/// <param name="SandboxFile">The layer file that enabled <c>Sandbox.Enabled=True</c>, or null.</param>
/// <param name="Origins">For each <c>Section.Key</c> set in any layer, the deciding layer.</param>
/// <param name="Layers">All layers read, lowest first.</param>
internal sealed record LayeredSettings(
    TazelSettings Settings,
    string? SandboxFile,
    IReadOnlyDictionary<string, Layer> Origins,
    IReadOnlyList<Layer> Layers);

/// <summary>What is wrong with a <c>tazel_settings.txt</c> file or its layers.</summary>
internal sealed class TazelSettingsException : Exception
{
    /// <summary>Creates an exception with a message.</summary>
    public TazelSettingsException(string message)
        : base(message)
    {
    }

    /// <summary>Creates an exception with a message and cause.</summary>
    public TazelSettingsException(string message, Exception inner)
        : base(message, inner)
    {
    }

    /// <summary>Creates an empty exception.</summary>
    public TazelSettingsException()
    {
    }
}

/// <summary>
/// Parses, validates, and layers <c>tazel_settings.txt</c> using <c>Canonique.Tazel.INI</c>.
/// </summary>
internal static class TazelSettingsFile
{
    internal const int MaxTrashAgeDays = 36_500;
    internal const long MaxTrashSizeBytes = 16L << 40; // 16 TiB
    internal const int MaxIdleMinutes = 525_600;
    internal const long MinDaemonHeapBytes = 1L << 20; // 1 MiB
    internal const long MaxDaemonHeapBytes = 16L << 40;
    internal const string ShellOutputSuffix = ".GetShellOutput";

    internal static readonly IReadOnlyList<string> KnownSections =
    [
        "Sandbox",
        "Compilation",
        "Compilation.LocalResources",
        "Customize",
        "DotNET",
        "Daemon",
        "Trash",
        "SetShellOutputs",
        "SetShellOutputs.OnlyUnix",
        "SetShellOutputs.OnlyLinux",
        "SetShellOutputs.OnlyMacOS",
        "SetShellOutputs.OnlyWindows",
        "SetEnvironment",
    ];

    internal static readonly IReadOnlySet<string> UserOnlySections = new HashSet<string>(StringComparer.Ordinal)
    {
        "DotNET",
        "Daemon",
        "Trash",
        "SetShellOutputs",
        "SetShellOutputs.OnlyUnix",
        "SetShellOutputs.OnlyLinux",
        "SetShellOutputs.OnlyMacOS",
        "SetShellOutputs.OnlyWindows",
    };

    private static readonly Dictionary<string, ShellOutputScope> ShellOutputSections = new(StringComparer.Ordinal)
    {
        ["SetShellOutputs"] = ShellOutputScope.All,
        ["SetShellOutputs.OnlyUnix"] = ShellOutputScope.OnlyUnix,
        ["SetShellOutputs.OnlyLinux"] = ShellOutputScope.OnlyLinux,
        ["SetShellOutputs.OnlyMacOS"] = ShellOutputScope.OnlyMacOS,
        ["SetShellOutputs.OnlyWindows"] = ShellOutputScope.OnlyWindows,
    };

    private static readonly IniParseOptions ParseOptions = new(AllowDuplicateSections: false);

    /// <summary>Returns the canonical user settings path (<c>$TAZEL_HOME/User/tazel_settings.txt</c>).</summary>
    public static string UserFilePath() => Path.Combine(TazelHome.Directory(), "User", TazelSettings.FileName);

    /// <summary>Parses a single <c>tazel_settings.txt</c> document.</summary>
    /// <param name="text">The file text.</param>
    /// <param name="fileName">Display name or full path for diagnostics and relative path resolution.</param>
    /// <param name="isUserLayer">Whether user-only sections (<c>[DotNET]</c>, <c>[Daemon]</c>, <c>[Trash]</c>, <c>[SetShellOutputs*]</c>) are allowed.</param>
    /// <param name="knownShellOutputNames">Optional set of shell-output names defined in the user layer for validating <c>.GetShellOutput</c> references.</param>
    /// <param name="validateCrossConstraints">Whether to validate cross-field constraints (<c>WorkingSetStrict</c>, <c>Verbose+Quiet</c>, unresolved <c>.GetShellOutput</c>).</param>
    public static ParsedSettingsFile Parse(
        string text,
        string fileName = TazelSettings.FileName,
        bool isUserLayer = true,
        IReadOnlySet<string>? knownShellOutputNames = null,
        bool validateCrossConstraints = true)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(fileName);

        IniDocument doc;
        try
        {
            doc = IniParser.Parse(text, fileName, ParseOptions);
        }
        catch (IniException error)
        {
            throw new TazelSettingsException(error.Message, error);
        }

        var baseDir = Path.IsPathRooted(fileName) ? Path.GetDirectoryName(fileName)! : Directory.GetCurrentDirectory();
        var presentKeys = new HashSet<string>(StringComparer.Ordinal);
        var state = new MutableState();

        foreach (var section in doc.Sections)
        {
            ValidateSectionAllowed(section, fileName, isUserLayer);
            if (ShellOutputSections.TryGetValue(section.Name, out var shellScope))
            {
                ParseShellOutputs(section, fileName, shellScope, state, presentKeys);
                continue;
            }

            switch (section.Name)
            {
                case "Sandbox":
                    ParseSandbox(section, fileName, state, presentKeys);
                    break;
                case "Compilation":
                    ParseCompilation(section, fileName, state, presentKeys);
                    break;
                case "Compilation.LocalResources":
                    ParseLocalResources(section, fileName, state, presentKeys);
                    break;
                case "Customize":
                    ParseCustomize(section, fileName, state, presentKeys);
                    break;
                case "DotNET":
                    ParseDotNet(section, fileName, state, presentKeys);
                    break;
                case "Daemon":
                    ParseDaemon(section, fileName, baseDir, state, presentKeys);
                    break;
                case "Trash":
                    ParseTrash(section, fileName, state, presentKeys);
                    break;
                case "SetEnvironment":
                    ParseSetEnvironment(section, fileName, state, presentKeys);
                    break;
            }
        }

        var settings = state.Build();
        if (validateCrossConstraints)
        {
            var allShellKeys = new HashSet<string>(settings.ShellOutputs.Select(s => s.Name), StringComparer.Ordinal);
            if (knownShellOutputNames is not null)
            {
                allShellKeys.UnionWith(knownShellOutputNames);
            }

            ValidateCrossConstraints(settings, allShellKeys, fileName);
        }

        return new ParsedSettingsFile(settings, presentKeys, doc);
    }

    /// <summary>Reads the user's <c>$TAZEL_HOME/User/tazel_settings.txt</c>, or returns defaults if absent.</summary>
    public static TazelSettings ReadUserOnly()
    {
        if (TazelOptionsFile.Skipped.HasFlag(SkippedOptions.User))
        {
            return new TazelSettings();
        }

        string file;
        try
        {
            file = UserFilePath();
        }
        catch (ConfigurationHomeException)
        {
            return new TazelSettings();
        }

        if (!File.Exists(file))
        {
            return new TazelSettings();
        }

        return Parse(ReadText(file), file, isUserLayer: true).Settings;
    }

    /// <summary>Loads and merges all <c>tazel_settings.txt</c> layers applicable to <paramref name="workingDirectory"/>.</summary>
    public static LayeredSettings Layered(string workingDirectory)
    {
        ArgumentNullException.ThrowIfNull(workingDirectory);
        IReadOnlyList<Layer> layers;
        try
        {
            layers = ConfigurationLayers.For(TazelSettings.FileName, workingDirectory);
        }
        catch (ConfigurationHomeException error)
        {
            throw new TazelSettingsException(error.Message, error);
        }

        var skipped = TazelOptionsFile.Skipped;
        var active = layers.Where(layer =>
            !(skipped.HasFlag(SkippedOptions.User) && layer.Kind == LayerKind.User) &&
            !(skipped.HasFlag(SkippedOptions.Project) && layer.Kind != LayerKind.User)).ToList();

        return MergeLayers(active);
    }

    /// <summary>Merges an ordered list of layers (lowest first) into effective <see cref="LayeredSettings"/>.</summary>
    public static LayeredSettings MergeLayers(IReadOnlyList<Layer> layers, IReadOnlySet<string>? knownShellOutputNames = null)
    {
        ArgumentNullException.ThrowIfNull(layers);
        var state = new MutableState();
        var origins = new Dictionary<string, Layer>(StringComparer.Ordinal);
        string? sandboxFile = null;

        foreach (var layer in layers)
        {
            var isUser = layer.Kind == LayerKind.User;
            var parsed = Parse(ReadText(layer.File), layer.File, isUserLayer: isUser, validateCrossConstraints: false);
            var s = parsed.Settings;

            if (parsed.PresentKeys.Contains("Sandbox.Enabled"))
            {
                if (s.SandboxEnabled)
                {
                    state.SandboxEnabled = true;
                    sandboxFile ??= layer.File;
                    origins["Sandbox.Enabled"] = layer;
                }
                else if (!state.SandboxEnabled)
                {
                    origins["Sandbox.Enabled"] = layer;
                }
            }

            if (parsed.PresentKeys.Contains("Sandbox.Network"))
            {
                state.SandboxNetwork = s.SandboxNetwork;
                origins["Sandbox.Network"] = layer;
            }

            if (parsed.PresentKeys.Contains("Compilation.Platform"))
            {
                state.Platform = s.Platform;
                origins["Compilation.Platform"] = layer;
            }

            if (parsed.PresentKeys.Contains("Compilation.SourceDigests"))
            {
                state.SourceDigests = s.SourceDigests;
                origins["Compilation.SourceDigests"] = layer;
            }

            if (parsed.PresentKeys.Contains("Compilation.WorkingSet"))
            {
                state.WorkingSet = [.. s.WorkingSet];
                origins["Compilation.WorkingSet"] = layer;
            }

            if (parsed.PresentKeys.Contains("Compilation.WorkingSetStrict"))
            {
                state.WorkingSetStrict = s.WorkingSetStrict;
                origins["Compilation.WorkingSetStrict"] = layer;
            }

            foreach (var (name, resource) in s.LocalResources)
            {
                state.LocalResources[name] = resource;
                origins[$"Compilation.LocalResources.{name}"] = layer;
            }

            if (parsed.PresentKeys.Contains("Customize.MessageLanguage"))
            {
                state.MessageLanguage = s.Customize.MessageLanguage;
                origins["Customize.MessageLanguage"] = layer;
            }

            if (parsed.PresentKeys.Contains("Customize.Color"))
            {
                state.Color = s.Customize.Color;
                origins["Customize.Color"] = layer;
            }

            if (parsed.PresentKeys.Contains("Customize.Progress"))
            {
                state.Progress = s.Customize.Progress;
                origins["Customize.Progress"] = layer;
            }

            if (parsed.PresentKeys.Contains("Customize.Verbose"))
            {
                state.Verbose = s.Customize.Verbose;
                origins["Customize.Verbose"] = layer;
            }

            if (parsed.PresentKeys.Contains("Customize.Quiet"))
            {
                state.Quiet = s.Customize.Quiet;
                origins["Customize.Quiet"] = layer;
            }

            foreach (var (name, setting) in s.DotnetSettings)
            {
                state.DotnetSettings[name] = setting;
                origins[$"DotNET.{name}"] = layer;
            }

            if (parsed.PresentKeys.Contains("Daemon.AutoStart"))
            {
                state.DaemonAutoStart = s.Daemon.AutoStart;
                origins["Daemon.AutoStart"] = layer;
            }

            if (parsed.PresentKeys.Contains("Daemon.IdleMinutes"))
            {
                state.DaemonIdleMinutes = s.Daemon.IdleMinutes;
                origins["Daemon.IdleMinutes"] = layer;
            }

            if (parsed.PresentKeys.Contains("Daemon.MaxHeap"))
            {
                state.DaemonMaxHeapBytes = s.Daemon.MaxHeapBytes;
                origins["Daemon.MaxHeap"] = layer;
            }

            if (parsed.PresentKeys.Contains("Daemon.Directory"))
            {
                state.DaemonDirectory = s.Daemon.Directory;
                origins["Daemon.Directory"] = layer;
            }

            if (parsed.PresentKeys.Contains("Trash.MaxAge"))
            {
                state.TrashMaxAgeDays = s.TrashMaxAgeDays;
                origins["Trash.MaxAge"] = layer;
            }

            if (parsed.PresentKeys.Contains("Trash.MaxSize"))
            {
                state.TrashMaxSizeBytes = s.TrashMaxSizeBytes;
                origins["Trash.MaxSize"] = layer;
            }

            foreach (var def in s.ShellOutputs)
            {
                state.ShellOutputs.Add(def);
                origins[$"{SectionNameOf(def.Scope)}.{def.Name}"] = layer;
            }

            foreach (var (name, env) in s.Environment)
            {
                state.Environment[name] = env;
                origins[$"SetEnvironment.{name}"] = layer;
            }
        }

        var merged = state.Build();
        var allShellKeys = new HashSet<string>(merged.ShellOutputs.Select(s => s.Name), StringComparer.Ordinal);
        if (knownShellOutputNames is not null)
        {
            allShellKeys.UnionWith(knownShellOutputNames);
        }

        ValidateCrossConstraints(merged, allShellKeys, layers.Count > 0 ? layers[^1].File : TazelSettings.FileName);
        return new LayeredSettings(merged, sandboxFile, origins, layers);
    }

    /// <summary>
    /// Resolves which <see cref="ShellOutputDefinition"/> applies for <paramref name="key"/> on the given OS
    /// (most specific OS section wins: <c>OnlyLinux</c>/<c>OnlyMacOS</c>/<c>OnlyWindows</c> &gt; <c>OnlyUnix</c> &gt; <c>All</c>).
    /// Returns null if <paramref name="key"/> is defined only for other operating systems.
    /// </summary>
    public static ShellOutputDefinition? ResolveShellOutputForOs(
        IReadOnlyList<ShellOutputDefinition> definitions,
        string key,
        bool isLinux,
        bool isMacOS,
        bool isWindows)
    {
        ArgumentNullException.ThrowIfNull(definitions);
        ArgumentNullException.ThrowIfNull(key);

        ShellOutputDefinition? best = null;
        var bestRank = -1;
        foreach (var def in definitions)
        {
            if (!string.Equals(def.Name, key, StringComparison.Ordinal))
            {
                continue;
            }

            var rank = def.Scope switch
            {
                ShellOutputScope.OnlyLinux when isLinux => 3,
                ShellOutputScope.OnlyMacOS when isMacOS => 3,
                ShellOutputScope.OnlyWindows when isWindows => 3,
                ShellOutputScope.OnlyUnix when isLinux || isMacOS => 2,
                ShellOutputScope.All => 1,
                _ => -1,
            };
            if (rank > bestRank)
            {
                bestRank = rank;
                best = def;
            }
        }

        return best;
    }

    internal static string SectionNameOf(ShellOutputScope scope) => scope switch
    {
        ShellOutputScope.OnlyUnix => "SetShellOutputs.OnlyUnix",
        ShellOutputScope.OnlyLinux => "SetShellOutputs.OnlyLinux",
        ShellOutputScope.OnlyMacOS => "SetShellOutputs.OnlyMacOS",
        ShellOutputScope.OnlyWindows => "SetShellOutputs.OnlyWindows",
        _ => "SetShellOutputs",
    };

    private static string ReadText(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new TazelSettingsException($"{path} could not be read: {error.Message}", error);
        }
    }

    private static void ValidateSectionAllowed(IniSection section, string fileName, bool isUserLayer)
    {
        if (!KnownSections.Contains(section.Name, StringComparer.Ordinal))
        {
            var near = Suggestions.Nearest(section.Name, KnownSections);
            throw new TazelSettingsException(
                $"{fileName}:{section.Line}: unknown section [{section.Name}]" +
                (near is null ? $"; known sections are {string.Join(", ", KnownSections)}" : $"; did you mean [{near}]?"));
        }

        if (!isUserLayer && UserOnlySections.Contains(section.Name))
        {
            throw new TazelSettingsException(
                $"{fileName}:{section.Line}: section [{section.Name}] is allowed only in the user's {TazelSettings.FileName} ($TAZEL_HOME/User/{TazelSettings.FileName})");
        }
    }

    private static void RejectDuplicate(IniSection section, string fileName, HashSet<string> seen, IniEntry entry)
    {
        if (!seen.Add(entry.Key))
        {
            throw new TazelSettingsException(
                $"{fileName}:{entry.Line}: [{section.Name}] sets '{entry.Key}' more than once");
        }
    }

    private static TazelSettingsException UnknownKey(IniSection section, string fileName, IniEntry entry, IReadOnlyList<string> allowed)
    {
        var near = Suggestions.Nearest(entry.Key, allowed);
        return new TazelSettingsException(
            $"{fileName}:{entry.Line}: [{section.Name}] has no setting '{entry.Key}'" +
            (near is null ? $"; valid settings are {string.Join(", ", allowed)}" : $"; did you mean {near}?"));
    }

    private static bool ParseBool(IniEntry entry, string fileName, string fullKey)
    {
        try
        {
            return IniValues.ParseBoolean(entry.Value, fileName, fullKey);
        }
        catch (IniException error)
        {
            throw new TazelSettingsException(error.Message, error);
        }
    }

    private static int ParseInt(IniEntry entry, string fileName, string fullKey, int min, int max)
    {
        try
        {
            return IniValues.ParseInt(entry.Value, fileName, fullKey, min, max);
        }
        catch (IniException error)
        {
            throw new TazelSettingsException(error.Message, error);
        }
    }

    private static long ParseSize(IniEntry entry, string fileName, string fullKey, long minBytes, long maxBytes)
    {
        try
        {
            return IniValues.ParseSizeBytes(entry.Value, fileName, fullKey, minBytes, maxBytes);
        }
        catch (IniException error)
        {
            throw new TazelSettingsException(error.Message, error);
        }
    }

    private static void ParseSandbox(IniSection section, string fileName, MutableState state, HashSet<string> presentKeys)
    {
        string[] allowed = ["Enabled", "Network"];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in section.Entries)
        {
            RejectDuplicate(section, fileName, seen, entry);
            switch (entry.Key)
            {
                case "Enabled":
                    state.SandboxEnabled = ParseBool(entry, fileName, "Sandbox.Enabled");
                    presentKeys.Add("Sandbox.Enabled");
                    break;
                case "Network":
                    state.SandboxNetwork = ParseBool(entry, fileName, "Sandbox.Network");
                    presentKeys.Add("Sandbox.Network");
                    break;
                default:
                    throw UnknownKey(section, fileName, entry, allowed);
            }
        }
    }

    private static void ParseCompilation(IniSection section, string fileName, MutableState state, HashSet<string> presentKeys)
    {
        string[] allowed = ["Platform", "SourceDigests", "WorkingSet", "WorkingSetStrict"];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var workingSet = new List<string>();
        foreach (var entry in section.Entries)
        {
            if (entry.Key != "WorkingSet")
            {
                RejectDuplicate(section, fileName, seen, entry);
            }

            switch (entry.Key)
            {
                case "Platform":
                    if (!Platforms.TryParse(entry.Value.Text, out var platform))
                    {
                        var near = Suggestions.Nearest(entry.Value.Text, Platforms.Names);
                        throw new TazelSettingsException(
                            $"{fileName}:{entry.Line}: Compilation.Platform '{entry.Value.Text}' is not a valid platform" +
                            (near is null ? $"; valid platforms are {string.Join(", ", Platforms.Names)}" : $"; did you mean {near}?"));
                    }

                    state.Platform = platform;
                    presentKeys.Add("Compilation.Platform");
                    break;
                case "SourceDigests":
                    state.SourceDigests = ParseBool(entry, fileName, "Compilation.SourceDigests");
                    presentKeys.Add("Compilation.SourceDigests");
                    break;
                case "WorkingSet":
                    try
                    {
                        _ = CadreCeleste.FocusCeleste.WorkingSet.Parse([entry.Value.Text]);
                    }
                    catch (ArgumentException error)
                    {
                        throw new TazelSettingsException($"{fileName}:{entry.Line}: Compilation.WorkingSet: {error.Message}", error);
                    }

                    workingSet.Add(entry.Value.Text);
                    presentKeys.Add("Compilation.WorkingSet");
                    break;
                case "WorkingSetStrict":
                    state.WorkingSetStrict = ParseBool(entry, fileName, "Compilation.WorkingSetStrict");
                    presentKeys.Add("Compilation.WorkingSetStrict");
                    break;
                default:
                    throw UnknownKey(section, fileName, entry, allowed);
            }
        }

        if (workingSet.Count > 0)
        {
            state.WorkingSet = workingSet;
        }
    }

    private static void ParseLocalResources(IniSection section, string fileName, MutableState state, HashSet<string> presentKeys)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in section.Entries)
        {
            RejectDuplicate(section, fileName, seen, entry);
            try
            {
                var resource = Driver.LocalResources.Parse($"{entry.Key}={entry.Value.Text}", $"{fileName}:{entry.Line}");
                state.LocalResources[resource.Name] = resource;
                presentKeys.Add($"Compilation.LocalResources.{resource.Name}");
            }
            catch (FormatException error)
            {
                throw new TazelSettingsException($"{fileName}:{entry.Line}: {error.Message}", error);
            }
        }
    }

    private static void ParseCustomize(IniSection section, string fileName, MutableState state, HashSet<string> presentKeys)
    {
        string[] allowed = ["MessageLanguage", "Color", "Progress", "Verbose", "Quiet"];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in section.Entries)
        {
            RejectDuplicate(section, fileName, seen, entry);
            switch (entry.Key)
            {
                case "MessageLanguage":
                    if (entry.Value.Text.Equals("Auto", StringComparison.OrdinalIgnoreCase))
                    {
                        state.MessageLanguage = null;
                    }
                    else if (MessageLanguages.TryParse(entry.Value.Text, out var language))
                    {
                        state.MessageLanguage = language;
                    }
                    else
                    {
                        var near = Suggestions.Nearest(entry.Value.Text.ToLowerInvariant(), MessageLanguages.CliValues);
                        throw new TazelSettingsException(
                            $"{fileName}:{entry.Line}: Customize.MessageLanguage '{entry.Value.Text}' is not supported" +
                            (near is null ? $"; supported values are {string.Join(", ", MessageLanguages.CliValues)}" : $"; did you mean {near}?"));
                    }

                    presentKeys.Add("Customize.MessageLanguage");
                    break;
                case "Color":
                    state.Color = ParseWhen(entry, fileName, "Customize.Color");
                    presentKeys.Add("Customize.Color");
                    break;
                case "Progress":
                    state.Progress = ParseWhen(entry, fileName, "Customize.Progress");
                    presentKeys.Add("Customize.Progress");
                    break;
                case "Verbose":
                    state.Verbose = ParseBool(entry, fileName, "Customize.Verbose");
                    presentKeys.Add("Customize.Verbose");
                    break;
                case "Quiet":
                    state.Quiet = ParseBool(entry, fileName, "Customize.Quiet");
                    presentKeys.Add("Customize.Quiet");
                    break;
                default:
                    throw UnknownKey(section, fileName, entry, allowed);
            }
        }
    }

    private static When ParseWhen(IniEntry entry, string fileName, string fullKey) =>
        entry.Value.Text.ToLowerInvariant() switch
        {
            "auto" => When.Auto,
            "always" => When.Always,
            "never" => When.Never,
            _ => throw new TazelSettingsException(
                $"{fileName}:{entry.Line}: {fullKey} must be Auto, Always, or Never, not '{entry.Value.Text}'"),
        };

    private static void ParseDotNet(IniSection section, string fileName, MutableState state, HashSet<string> presentKeys)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in section.Entries)
        {
            RejectDuplicate(section, fileName, seen, entry);
            try
            {
                var parsed = Runtime.DotnetSettings.Parse($"{entry.Key}={entry.Value.Text}", $"{fileName}:{entry.Line}");
                state.DotnetSettings[parsed.Name] = parsed;
                presentKeys.Add($"DotNET.{parsed.Name}");
            }
            catch (DotnetSettingsException error)
            {
                throw new TazelSettingsException(error.Message, error);
            }
        }
    }

    private static void ParseDaemon(IniSection section, string fileName, string baseDir, MutableState state, HashSet<string> presentKeys)
    {
        string[] allowed = ["AutoStart", "IdleMinutes", "MaxHeap", "Directory"];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in section.Entries)
        {
            RejectDuplicate(section, fileName, seen, entry);
            switch (entry.Key)
            {
                case "AutoStart":
                    state.DaemonAutoStart = ParseBool(entry, fileName, "Daemon.AutoStart");
                    presentKeys.Add("Daemon.AutoStart");
                    break;
                case "IdleMinutes":
                    state.DaemonIdleMinutes = ParseInt(entry, fileName, "Daemon.IdleMinutes", 0, MaxIdleMinutes);
                    presentKeys.Add("Daemon.IdleMinutes");
                    break;
                case "MaxHeap":
                    state.DaemonMaxHeapBytes = ParseSize(entry, fileName, "Daemon.MaxHeap", MinDaemonHeapBytes, MaxDaemonHeapBytes);
                    presentKeys.Add("Daemon.MaxHeap");
                    break;
                case "Directory":
                    if (string.IsNullOrWhiteSpace(entry.Value.Text))
                    {
                        throw new TazelSettingsException($"{fileName}:{entry.Line}: Daemon.Directory cannot be empty");
                    }

                    state.DaemonDirectory = IniValues.IsRelativePath(entry.Value.Text)
                        ? IniValues.ResolveRelativePath(entry.Value.Text, baseDir)
                        : Path.GetFullPath(entry.Value.Text);
                    presentKeys.Add("Daemon.Directory");
                    break;
                default:
                    throw UnknownKey(section, fileName, entry, allowed);
            }
        }
    }

    private static void ParseTrash(IniSection section, string fileName, MutableState state, HashSet<string> presentKeys)
    {
        string[] allowed = ["MaxAge", "MaxSize"];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in section.Entries)
        {
            RejectDuplicate(section, fileName, seen, entry);
            switch (entry.Key)
            {
                case "MaxAge":
                    state.TrashMaxAgeDays = ParseInt(entry, fileName, "Trash.MaxAge", 0, MaxTrashAgeDays);
                    presentKeys.Add("Trash.MaxAge");
                    break;
                case "MaxSize":
                    state.TrashMaxSizeBytes = ParseSize(entry, fileName, "Trash.MaxSize", 0, MaxTrashSizeBytes);
                    // trash-max-size was in MiB, so a number taken over as it is would empty the Trash.
                    if (state.TrashMaxSizeBytes is > 0 and < 1L << 20)
                    {
                        throw new TazelSettingsException(
                            $"{fileName}:{entry.Line}: Trash.MaxSize is 0 or at least 1M, not '{entry.Value.Text}'; a number without a suffix is in bytes");
                    }

                    presentKeys.Add("Trash.MaxSize");
                    break;
                default:
                    throw UnknownKey(section, fileName, entry, allowed);
            }
        }
    }

    private static void ParseShellOutputs(
        IniSection section,
        string fileName,
        ShellOutputScope scope,
        MutableState state,
        HashSet<string> presentKeys)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in section.Entries)
        {
            RejectDuplicate(section, fileName, seen, entry);
            if (string.IsNullOrWhiteSpace(entry.Value.Text))
            {
                throw new TazelSettingsException($"{fileName}:{entry.Line}: [{section.Name}] '{entry.Key}' command cannot be empty");
            }

            state.ShellOutputs.Add(new ShellOutputDefinition(entry.Key, entry.Value.Text, scope, $"{fileName}:{entry.Line}"));
            presentKeys.Add($"{section.Name}.{entry.Key}");
        }
    }

    private static void ParseSetEnvironment(IniSection section, string fileName, MutableState state, HashSet<string> presentKeys)
    {
        var seenEnvNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in section.Entries)
        {
            string envName;
            string? literal = null;
            string? shellKey = null;

            if (entry.Key.EndsWith(ShellOutputSuffix, StringComparison.Ordinal))
            {
                envName = entry.Key[..^ShellOutputSuffix.Length];
                if (envName.Length == 0)
                {
                    throw new TazelSettingsException($"{fileName}:{entry.Line}: [SetEnvironment] key '{entry.Key}' needs a variable name before {ShellOutputSuffix}");
                }

                if (string.IsNullOrWhiteSpace(entry.Value.Text))
                {
                    throw new TazelSettingsException($"{fileName}:{entry.Line}: [SetEnvironment] '{entry.Key}' must name a [SetShellOutputs] key");
                }

                shellKey = entry.Value.Text;
            }
            else
            {
                envName = entry.Key;
                literal = entry.Value.Text;
            }

            if (!seenEnvNames.Add(envName))
            {
                throw new TazelSettingsException(
                    $"{fileName}:{entry.Line}: [SetEnvironment] defines '{envName}' more than once (cannot define both {envName} and {envName}{ShellOutputSuffix})");
            }

            state.Environment[envName] = new EnvironmentSetting(envName, literal, shellKey, $"{fileName}:{entry.Line}");
            presentKeys.Add($"SetEnvironment.{envName}");
        }
    }

    private static void ValidateCrossConstraints(TazelSettings settings, IReadOnlySet<string> allShellKeys, string fileName)
    {
        if (settings.Customize.Verbose && settings.Customize.Quiet)
        {
            throw new TazelSettingsException($"{fileName}: Customize.Verbose and Customize.Quiet cannot both be True");
        }

        if (settings.WorkingSetStrict && settings.WorkingSet.Count == 0)
        {
            throw new TazelSettingsException($"{fileName}: Compilation.WorkingSetStrict=True requires at least one Compilation.WorkingSet entry");
        }

        if (settings.DotnetSettings.Count > 0)
        {
            try
            {
                _ = Runtime.DotnetSettings.Effective(settings.DotnetSettings.Values, []);
            }
            catch (DotnetSettingsException error)
            {
                throw new TazelSettingsException(error.Message, error);
            }
        }

        foreach (var env in settings.Environment.Values)
        {
            if (env.ShellOutputKey is { } key && !allShellKeys.Contains(key))
            {
                var near = Suggestions.Nearest(key, allShellKeys);
                throw new TazelSettingsException(
                    $"{env.Source}: [SetEnvironment] '{env.Name}{ShellOutputSuffix}={key}' references unknown shell output '{key}' (not defined in any user [SetShellOutputs] section)" +
                    (near is null ? "" : $"; did you mean {near}?"));
            }
        }
    }

    private sealed class MutableState
    {
        public bool SandboxEnabled;
        public bool SandboxNetwork;
        public Platform? Platform;
        public bool SourceDigests;
        public List<string> WorkingSet = [];
        public bool WorkingSetStrict;
        public Dictionary<string, LocalResource> LocalResources { get; } = new(StringComparer.Ordinal);
        public MessageLanguage? MessageLanguage;
        public When Color = When.Auto;
        public When Progress = When.Auto;
        public bool Verbose;
        public bool Quiet;
        public Dictionary<string, DotnetSetting> DotnetSettings { get; } = new(StringComparer.Ordinal);
        public bool DaemonAutoStart = true;
        public int DaemonIdleMinutes = Daemon.DaemonConfig.DefaultIdleMinutes;
        public long? DaemonMaxHeapBytes;
        public string? DaemonDirectory;
        public int TrashMaxAgeDays = TazelSettings.DefaultTrashMaxAgeDays;
        public long TrashMaxSizeBytes = TazelSettings.DefaultTrashMaxSizeBytes;
        public List<ShellOutputDefinition> ShellOutputs { get; } = [];
        public Dictionary<string, EnvironmentSetting> Environment { get; } = new(StringComparer.Ordinal);

        public TazelSettings Build() => new()
        {
            SandboxEnabled = SandboxEnabled,
            SandboxNetwork = SandboxNetwork,
            Platform = Platform,
            SourceDigests = SourceDigests,
            WorkingSet = [.. WorkingSet],
            WorkingSetStrict = WorkingSetStrict,
            LocalResources = new Dictionary<string, LocalResource>(LocalResources, StringComparer.Ordinal),
            Customize = new CustomizeSettings
            {
                MessageLanguage = MessageLanguage,
                Color = Color,
                Progress = Progress,
                Verbose = Verbose,
                Quiet = Quiet,
            },
            DotnetSettings = new Dictionary<string, DotnetSetting>(DotnetSettings, StringComparer.Ordinal),
            Daemon = new DaemonSettings
            {
                AutoStart = DaemonAutoStart,
                IdleMinutes = DaemonIdleMinutes,
                MaxHeapBytes = DaemonMaxHeapBytes,
                Directory = DaemonDirectory,
            },
            TrashMaxAgeDays = TrashMaxAgeDays,
            TrashMaxSizeBytes = TrashMaxSizeBytes,
            ShellOutputs = [.. ShellOutputs],
            Environment = new Dictionary<string, EnvironmentSetting>(Environment, StringComparer.Ordinal),
        };
    }
}

/// <summary>Result of parsing a single <c>tazel_settings.txt</c> file.</summary>
/// <param name="Settings">The parsed settings values.</param>
/// <param name="PresentKeys">The set of <c>Section.Key</c> names explicitly written in the file.</param>
/// <param name="Document">The underlying INI document (for comment-preserving edits).</param>
internal sealed record ParsedSettingsFile(
    TazelSettings Settings,
    IReadOnlySet<string> PresentKeys,
    IniDocument Document);

// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Custom;
using Canonique.Tazel.Dsl.Custom.Lexer;

namespace Canonique.Tazel.Dsl.Options;

/// <summary>How much of something a MicroVM gets: as much as Tazel chooses, or exactly an amount.</summary>
/// <param name="Amount">The amount, or null for automatic.</param>
public sealed record Allocation(int? Amount)
{
    /// <summary>As much as Tazel chooses for this machine.</summary>
    public static Allocation Auto { get; } = new((int?)null);
}

/// <summary>The options of <c>tazel_options.txt</c>; each one not written keeps its default.</summary>
public sealed record TazelOptions
{
    /// <summary>The file of the options of Tazel, in a directory a command runs in or above it.</summary>
    public static string FileName { get; } = "tazel_options.txt";

    /// <summary>
    /// Whether what a project brings to run, custom commands and the build among it, runs inside a MicroVM.
    /// </summary>
    public bool SandboxingWithMicroVM { get; init; }

    /// <summary>Whether the MicroVM reaches the network.</summary>
    public bool MicroVMNetwork { get; init; }

    /// <summary>The memory of the MicroVM, in MiB.</summary>
    public Allocation MicroVMMemory { get; init; } = Allocation.Auto;

    /// <summary>The processors of the MicroVM.</summary>
    public Allocation MicroVMCpus { get; init; } = Allocation.Auto;

    /// <summary>The platform commands build for unless <c>--platform</c> names one; default: the host's.</summary>
    public Platform? Platform { get; init; }

    /// <summary>
    /// The language of user-facing messages unless <c>--message-language</c> overrides it; default: <c>auto</c>
    /// (system locale, falling back to <c>en-us</c>).
    /// </summary>
    public Output.MessageLanguage? MessageLanguage { get; init; }

    /// <summary>
    /// <c>dotnet-settings: [ "Name=Value" ... ];</c>: settings of the .NET runtime of the Tazel process, applied before
    /// those of <c>--dotnet-settings</c>; none by default.
    /// </summary>
    public IReadOnlyList<Runtime.DotnetSetting> DotnetSettings { get; init; } = [];

    /// <summary>
    /// <c>local-resources: [ "CPU=host-cpus-1" "Memory=48G" ];</c>: what local actions may use at once, before
    /// <c>--local-resources</c>; on a name given twice the last wins.
    /// </summary>
    public IReadOnlyList<Driver.LocalResource> LocalResources { get; init; } = [];

    /// <summary>
    /// <c>trash-max-age</c>: the automatic Trash GC removes entries older than this many days; default 30. Read only
    /// from the user's own <c>tazel_options.txt</c>.
    /// </summary>
    public int TrashMaxAgeDays { get; init; } = 30;

    /// <summary>
    /// <c>trash-max-size</c>: the automatic Trash GC removes the oldest entries while the Trash holds more than this
    /// many MiB; default 10240 (10 GiB). Read only from the user's own <c>tazel_options.txt</c>.
    /// </summary>
    public int TrashMaxSizeMiB { get; init; } = 10240;

    /// <summary>
    /// <c>working-set: [ "src/app" "auto" ];</c>: Focus Celeste working-set paths (or <c>auto</c>), applied before
    /// <c>--working-set</c>; empty by default.
    /// </summary>
    public IReadOnlyList<string> WorkingSet { get; init; } = [];

    /// <summary>
    /// <c>working-set-strict</c>: fail immediately when an out-of-working-set edit intersects the verification set;
    /// default false. Valid only when merged options specify a non-empty <c>working-set</c>.
    /// </summary>
    public bool WorkingSetStrict { get; init; }

    /// <summary>
    /// <c>source-digests</c>: whether Clang writes a digest of each source into debug information, before
    /// <c>--source-digests</c> and <c>--nosource-digests</c>; default false, so that an edited comment compiles nothing.
    /// </summary>
    public bool SourceDigests { get; init; }

    /// <summary>
    /// <c>start-daemon</c>: whether <c>build</c>, <c>test</c> and <c>query</c> start the daemon when none runs; default true.
    /// Read only from the user's own <c>tazel_options.txt</c>.
    /// </summary>
    public bool StartDaemon { get; init; } = true;

    /// <summary><c>[Customize]</c> of <c>tazel_settings.txt</c>: how Tazel prints when the command line does not say.</summary>
    internal Settings.CustomizeSettings Customize { get; init; } = new();
}

/// <summary>The options that hold in a directory, with the layer each came from and the layers read.</summary>
/// <param name="Options">The options.</param>
/// <param name="SandboxFile">The file of the layer that asked for the sandbox, or null.</param>
/// <param name="Origins">For each option set somewhere, the layer that decided it.</param>
/// <param name="Layers">The layers read, lowest first.</param>
public sealed record LayeredOptions(
    TazelOptions Options, string? SandboxFile, IReadOnlyDictionary<string, Configuration.Layer> Origins,
    IReadOnlyList<Configuration.Layer> Layers);

/// <summary>What is wrong with a <c>tazel_options.txt</c>, with where it is.</summary>
public sealed class TazelOptionsException : Exception
{
    /// <summary>A problem of the file.</summary>
    public TazelOptionsException(string message)
        : base(message)
    {
    }

    /// <summary>A problem of the file, with all it takes to show it well.</summary>
    public TazelOptionsException(Diagnostic diagnostic)
        : base((diagnostic ?? throw new ArgumentNullException(nameof(diagnostic))).Plain)
    {
        Diagnostic = diagnostic;
    }

    /// <summary>The place, the line, the help and the joke, when the problem has a place.</summary>
    public Diagnostic? Diagnostic { get; }

    /// <summary>Nothing to say.</summary>
    public TazelOptionsException()
    {
    }

    /// <summary>A problem and its cause.</summary>
    public TazelOptionsException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>Which layers of <c>tazel_options.txt</c> a command does not read.</summary>
[Flags]
public enum SkippedOptions
{
    /// <summary>Every layer is read.</summary>
    None = 0,

    /// <summary><c>--nouser-options</c>: not the user's, in <c>$TAZEL_HOME/User/</c>.</summary>
    User = 1,

    /// <summary>
    /// <c>--noproject-options</c>: none of the others: the directories above, this machine's for the project in
    /// <c>$TAZEL_HOME/Projects/</c>, and the current directory's.
    /// </summary>
    Project = 2,

    /// <summary><c>--nooptions</c>: none.</summary>
    All = User | Project,
}

/// <summary>Reads and finds <c>tazel_options.txt</c>.</summary>
public static class TazelOptionsFile
{
    private static readonly System.Threading.AsyncLocal<SkippedOptions> SkippedLayers = new();

    /// <summary>
    /// The layers of <c>tazel_options.txt</c> the running command does not read, from <c>--nouser-options</c>,
    /// <c>--noproject-options</c> and <c>--nooptions</c>; it holds for the asynchronous flow that sets it.
    /// </summary>
    public static SkippedOptions Skipped
    {
        get => SkippedLayers.Value;
        set => SkippedLayers.Value = value;
    }

    private const int MinMemory = 256;
    private const int MaxMemory = 1_048_576;
    private const int MaxCpus = 256;

    private static readonly string[] Keys =
        ["sandboxing-with-microvm", "microvm-network", "microvm-memory", "microvm-cpus", "platform", "message-language",
            "dotnet-settings", "local-resources", "trash-max-age", "trash-max-size", "working-set", "working-set-strict", "source-digests",
            "start-daemon"];

    /// <summary>The options only the user's own <c>tazel_options.txt</c> may set: a project cannot change them.</summary>
    public static IReadOnlyList<string> UserOnly { get; } = ["trash-max-age", "trash-max-size", "start-daemon"];

    private const int MaxTrashAgeDays = 36_500;
    private const int MaxTrashSizeMiB = 1_048_576 * 16;

    /// <summary>
    /// Reads the text of a <c>tazel_options.txt</c>, with the comments and strings of <c>tazel_custom.txt</c>.
    /// </summary>
    public static TazelOptions Parse(string text) => Parse(text, TazelOptions.FileName);

    /// <summary>
    /// The options of <paramref name="text"/>; <paramref name="file"/> names it in messages and a quoted include is
    /// found beside <c>path</c>. It is read twice: first without what depends on <c>target_system</c>, which
    /// chooses the platform (<c>requested</c>, else the file's, else this machine's), then for that
    /// platform. A platform chosen inside a condition on <c>target_system</c> is an error.
    /// </summary>
    public static TazelOptions Parse(string text, string file) => Parse(text, file, null, null);

    /// <summary><see cref="Parse(string, string)"/>, with includes found beside <paramref name="path"/>.</summary>
    public static TazelOptions Parse(string text, string file, string? path) => Parse(text, file, path, null);

    /// <summary><see cref="Parse(string, string, string)"/>, for the platform <paramref name="requested"/> when it is not null.</summary>
    public static TazelOptions Parse(string text, string file, string? path, Platform? requested)
    {
        var machine = Configuration.ConfigurationContext.ForThisMachine();
        var chosen = Read(text, file, path, machine).Options;
        var platform = requested ?? chosen.Platform ?? Driver.Host.Platform;
        return Read(text, file, path, machine with { Target = Configuration.SystemFacts.Of(platform) }).Options;
    }

    /// <summary>The options of one file and the names it sets, read for <paramref name="context"/>.</summary>
    internal static (TazelOptions Options, IReadOnlySet<string> Keys) Read(
        string text, string file, string? path, Configuration.ConfigurationContext context)
    {
        IReadOnlyList<Token> tokens;
        try
        {
            tokens = Configuration.ConfigurationResolver.Resolve(path ?? file, file, text, Configuration.ConfigurationFamily.Options, context);
        }
        catch (CustomCommandsException error)
        {
            throw error.Diagnostic is { } diagnostic ? new TazelOptionsException(diagnostic) : new TazelOptionsException(error.Message, error);
        }

        var reader = new Reader(tokens, file, text);
        return (reader.Options(), reader.SetNames);
    }

    /// <summary>Every <c>tazel_options.txt</c> at or above <paramref name="directory"/>, the nearest first.</summary>
    public static IReadOnlyList<string> Find(string directory)
    {
        var found = new List<string>();
        for (var current = new DirectoryInfo(Path.GetFullPath(directory)); current is not null; current = current.Parent)
        {
            var file = Path.Combine(current.FullName, TazelOptions.FileName);
            // A file that cannot be inspected is an error, never a file that is not there, so a sandbox is not skipped.
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(file);
            }
            catch (FileNotFoundException)
            {
                continue;
            }
            catch (DirectoryNotFoundException)
            {
                continue;
            }
            catch (IOException problem)
            {
                throw new TazelOptionsException($"{file} could not be inspected: {problem.Message}", problem);
            }
            catch (UnauthorizedAccessException problem)
            {
                throw new TazelOptionsException($"{file} could not be inspected: {problem.Message}", problem);
            }

            if ((attributes & FileAttributes.Directory) == FileAttributes.None)
            {
                found.Add(file);
            }
        }

        return found;
    }

    /// <summary>
    /// The options that hold in <paramref name="directory"/>, from the layers of
    /// <see cref="Configuration.ConfigurationLayers"/>: each option from the highest layer that sets it, an explicit
    /// <c>false</c> or <c>auto</c> as much as any value; <c>dotnet-settings</c> name by name. A sandbox asked for in any
    /// layer stays asked for, so no layer above can turn off what one below requires. The platform is chosen first, from
    /// the platform asked for or the highest layer that sets it outside conditions on <c>target_system</c>, and
    /// every layer is then read for it.
    /// </summary>
    public static (TazelOptions Options, string? SandboxFile) Effective(string directory) => Effective(directory, null);

    /// <summary><see cref="Effective(string)"/>, for the platform <paramref name="requested"/> when it is not null.</summary>
    public static (TazelOptions Options, string? SandboxFile) Effective(string directory, Platform? requested)
    {
        var layered = Layered(directory, requested);
        return (layered.Options, layered.SandboxFile);
    }

    /// <summary><see cref="Effective(string)"/>, with the file each option came from.</summary>
    public static LayeredOptions Layered(string directory) => Layered(directory, null);

    /// <summary><see cref="Effective(string, Platform?)"/>, with the file each option came from.</summary>
    public static LayeredOptions Layered(string directory, Platform? requested)
    {
        IReadOnlyList<Configuration.Layer> layers;
        try
        {
            var skipped = Skipped;
            layers = Configuration.ConfigurationLayers.For(TazelOptions.FileName, directory)
                .Where(layer => !skipped.HasFlag(layer.Kind == Configuration.LayerKind.User ? SkippedOptions.User : SkippedOptions.Project))
                .ToList();
        }
        catch (Configuration.ConfigurationHomeException error)
        {
            throw new TazelOptionsException(error.Message, error);
        }

        var texts = layers.Select(layer => (Layer: layer, Text: ReadText(layer.File))).ToList();
        var machine = Configuration.ConfigurationContext.ForThisMachine();
        var platform = requested;
        if (platform is null)
        {
            foreach (var (layer, text) in texts)
            {
                var (options, keys) = Read(text, layer.File, layer.File, machine);
                platform = keys.Contains("platform") ? options.Platform : platform;
            }
        }

        var context = machine with { Target = Configuration.SystemFacts.Of(platform ?? Driver.Host.Platform) };
        var merged = new TazelOptions();
        var origins = new Dictionary<string, Configuration.Layer>(StringComparer.Ordinal);
        var settings = new List<Runtime.DotnetSetting>();
        var resources = new List<Driver.LocalResource>();
        Configuration.Layer? sandbox = null;
        foreach (var (layer, text) in texts)
        {
            var (options, keys) = Read(text, layer.File, layer.File, context);
            foreach (var key in keys)
            {
                if (layer.Kind != Configuration.LayerKind.User && UserOnly.Contains(key, StringComparer.Ordinal))
                {
                    throw new TazelOptionsException(
                        $"{layer.File} sets {key}, which only the user's own {TazelOptions.FileName} in " +
                        $"$TAZEL_HOME/User/ may set: a project does not decide {(key == "start-daemon" ? "what runs in the background" : "how a user's Trash is collected")}");
                }

                origins[key] = layer;
                merged = key switch
                {
                    "sandboxing-with-microvm" => merged with { SandboxingWithMicroVM = merged.SandboxingWithMicroVM || options.SandboxingWithMicroVM },
                    "microvm-network" => merged with { MicroVMNetwork = options.MicroVMNetwork },
                    "microvm-memory" => merged with { MicroVMMemory = options.MicroVMMemory },
                    "microvm-cpus" => merged with { MicroVMCpus = options.MicroVMCpus },
                    "platform" => merged with { Platform = options.Platform },
                    "message-language" => merged with { MessageLanguage = options.MessageLanguage },
                    "trash-max-age" => merged with { TrashMaxAgeDays = options.TrashMaxAgeDays },
                    "trash-max-size" => merged with { TrashMaxSizeMiB = options.TrashMaxSizeMiB },
                    "working-set" => merged with { WorkingSet = options.WorkingSet },
                    "working-set-strict" => merged with { WorkingSetStrict = options.WorkingSetStrict },
                    "source-digests" => merged with { SourceDigests = options.SourceDigests },
                    "start-daemon" => merged with { StartDaemon = options.StartDaemon },
                    _ => merged,
                };
            }

            settings.AddRange(options.DotnetSettings);
            resources.AddRange(options.LocalResources);
            sandbox = options.SandboxingWithMicroVM ? layer : sandbox;
        }

        if (sandbox is not null)
        {
            // The layer that asked keeps the say, whatever a layer above wrote.
            origins["sandboxing-with-microvm"] = sandbox;
        }

        var result = new LayeredOptions(merged with { DotnetSettings = settings, LocalResources = resources }, sandbox?.File, origins, layers);
        return OverlaySettings(directory, result);
    }

    private static LayeredOptions OverlaySettings(string directory, LayeredOptions legacy)
    {
        Settings.LayeredSettings ini;
        try
        {
            ini = Settings.TazelSettingsFile.Layered(directory);
        }
        catch (Settings.TazelSettingsException error)
        {
            throw new TazelOptionsException(error.Message, error);
        }

        if (ini.Layers.Count == 0)
        {
            return legacy;
        }

        var s = ini.Settings;
        var merged = legacy.Options with { Customize = s.Customize };
        var origins = new Dictionary<string, Configuration.Layer>(legacy.Origins, StringComparer.Ordinal);
        foreach (var (setting, option, copy) in Overlaid)
        {
            if (ini.Origins.TryGetValue(setting, out var layer) && !Outranks(legacy.Origins, option, layer))
            {
                merged = copy(merged, s);
                origins[option] = layer;
            }
        }

        // Whoever asks for the sandbox gets it, whatever the other files say.
        var sandboxFile = legacy.SandboxFile;
        if (s.SandboxEnabled)
        {
            merged = merged with { SandboxingWithMicroVM = true };
            sandboxFile ??= ini.SandboxFile;
            origins["sandboxing-with-microvm"] = ini.Origins["Sandbox.Enabled"];
        }

        // On a name given twice the last wins.
        var resources = s.LocalResources.ToLookup(
            one => Outranks(legacy.Origins, "local-resources", ini.Origins[$"Compilation.LocalResources.{one.Key}"]), one => one.Value);
        return new LayeredOptions(
            merged with
            {
                DotnetSettings = [.. merged.DotnetSettings, .. s.DotnetSettings.Values],
                LocalResources = [.. resources[true], .. merged.LocalResources, .. resources[false]],
            },
            sandboxFile,
            origins,
            [.. legacy.Layers.Concat(ini.Layers).OrderBy(layer => layer.Kind).ThenBy(DepthOf)]);
    }

    // The settings of tazel_settings.txt, the options of tazel_options.txt they replace, and how to take one over.
    private static readonly (string Setting, string Option, Func<TazelOptions, Settings.TazelSettings, TazelOptions> Copy)[] Overlaid =
    [
        ("Sandbox.Network", "microvm-network", (o, s) => o with { MicroVMNetwork = s.SandboxNetwork }),
        ("Compilation.Platform", "platform", (o, s) => o with { Platform = s.Platform }),
        ("Compilation.SourceDigests", "source-digests", (o, s) => o with { SourceDigests = s.SourceDigests }),
        ("Compilation.WorkingSet", "working-set", (o, s) => o with { WorkingSet = s.WorkingSet }),
        ("Compilation.WorkingSetStrict", "working-set-strict", (o, s) => o with { WorkingSetStrict = s.WorkingSetStrict }),
        ("Customize.MessageLanguage", "message-language", (o, s) => o with { MessageLanguage = s.Customize.MessageLanguage }),
        ("Trash.MaxAge", "trash-max-age", (o, s) => o with { TrashMaxAgeDays = s.TrashMaxAgeDays }),
        ("Trash.MaxSize", "trash-max-size", (o, s) => o with
        {
            TrashMaxSizeMiB = (int)Math.Clamp((s.TrashMaxSizeBytes + (1L << 20) - 1) >> 20, 0, MaxTrashSizeMiB),
        }),
        ("Daemon.AutoStart", "start-daemon", (o, s) => o with { StartDaemon = s.Daemon.AutoStart }),
    ];

    // Whether the file that decided an option is of a higher layer: a project's old file still wins over the user's new one.
    // In one place the new file wins.
    private static bool Outranks(IReadOnlyDictionary<string, Configuration.Layer> origins, string option, Configuration.Layer other) =>
        origins.TryGetValue(option, out var layer) && (layer.Kind, DepthOf(layer)).CompareTo((other.Kind, DepthOf(other))) > 0;

    // Of the directories above, the nearer one is higher, and its path the longer one.
    private static int DepthOf(Configuration.Layer layer) => layer.Kind == Configuration.LayerKind.Parent ? Path.GetDirectoryName(layer.File)?.Length ?? 0 : 0;

    private static string ReadText(string file)
    {
        try
        {
            return File.ReadAllText(file);
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException)
        {
            throw new TazelOptionsException($"{file} could not be read: {problem.Message}", problem);
        }
    }

    private sealed class Reader(IReadOnlyList<Token> tokens, string file, string text)
    {
        private int _position;

        /// <summary>The names the file set, once <see cref="Options"/> has read it.</summary>
        public HashSet<string> SetNames { get; } = new(StringComparer.Ordinal);

        public TazelOptions Options()
        {
            var options = new TazelOptions();
            var seen = SetNames;
            while (_position < tokens.Count)
            {
                var key = Take(TokenKind.Name, "the name of an option");
                if (!Keys.Contains(key.Text, StringComparer.Ordinal))
                {
                    var near = Cli.Suggestions.Nearest(key.Text, Keys);
                    throw Fail(Output.ErrorCodes.OptionsUnknown, key, $"'{key.Text}' is not an option", "this one",
                        near is null ? $"the options are {string.Join(", ", Keys)}" : $"did you mean {near}?",
                        $"Tazel read its own manual twice; '{key.Text}' is not in it.");
                }

                if (!seen.Add(key.Text))
                {
                    throw Fail(Output.ErrorCodes.OptionsTwice, key, $"'{key.Text}' is set twice", "the second one", "keep one of them",
                        "Saying it twice does not make it twice as true.");
                }

                Take(TokenKind.Colon, $"':' after {key.Text}");
                if (key.Text == "local-resources")
                {
                    options = options with { LocalResources = ResourceList() };
                    if (_position < tokens.Count)
                    {
                        Take(TokenKind.Semicolon, "';' after the list of local-resources");
                    }

                    continue;
                }

                if (key.Text == "working-set")
                {
                    options = options with { WorkingSet = WorkingSetList() };
                    if (_position < tokens.Count)
                    {
                        Take(TokenKind.Semicolon, "';' after the list of working-set");
                    }

                    continue;
                }

                if (key.Text == "dotnet-settings")
                {
                    options = options with { DotnetSettings = SettingsList() };
                    if (_position < tokens.Count)
                    {
                        Take(TokenKind.Semicolon, "';' after the list of dotnet-settings");
                    }

                    continue;
                }

                if (_position >= tokens.Count || tokens[_position].Kind is not (TokenKind.Name or TokenKind.String))
                {
                    throw new TazelOptionsException(Diagnostic.After(Output.ErrorCodes.OptionsNoValue, text, file, tokens[_position - 1],
                        $"expected a value for {key.Text}", "the value goes here", $"for example {key.Text}: {Example(key.Text)};",
                        "A name, a colon, and then... silence."));
                }

                var value = tokens[_position++];
                options = key.Text switch
                {
                    "sandboxing-with-microvm" => options with { SandboxingWithMicroVM = Boolean(value) },
                    "microvm-network" => options with { MicroVMNetwork = Boolean(value) },
                    "microvm-memory" => options with { MicroVMMemory = Amount(value, MinMemory, MaxMemory, "MiB") },
                    "microvm-cpus" => options with { MicroVMCpus = Amount(value, 1, MaxCpus, "processors") },
                    "trash-max-age" => options with { TrashMaxAgeDays = Whole(value, 0, MaxTrashAgeDays, "days") },
                    "trash-max-size" => options with { TrashMaxSizeMiB = Whole(value, 0, MaxTrashSizeMiB, "MiB") },
                    "working-set-strict" => options with { WorkingSetStrict = Boolean(value) },
                    "source-digests" => options with { SourceDigests = Boolean(value) },
                    "start-daemon" => options with { StartDaemon = Boolean(value) },
                    "message-language" => options with { MessageLanguage = MessageLanguageOf(value) },
                    _ => options with { Platform = PlatformOf(value) },
                };

                // The last option may end the file without a ';'.
                if (_position < tokens.Count)
                {
                    Take(TokenKind.Semicolon, $"';' after the value of {key.Text}");
                }
            }

            return options;
        }

        // [ "Name=Value" 'Name=Value' `Name=Value` ]: strings in any of the quotes, no commas between them.
        private IReadOnlyList<Runtime.DotnetSetting> SettingsList()
        {
            var open = Take(TokenKind.BracketOpen, "'[' to open the list of dotnet-settings");
            var settings = new List<Runtime.DotnetSetting>();
            while (_position < tokens.Count && tokens[_position].Kind == TokenKind.String)
            {
                var entry = tokens[_position++];
                try
                {
                    settings.Add(Runtime.DotnetSettings.Parse(entry.Text, $"{file}:{entry.Line}"));
                }
                catch (Runtime.DotnetSettingsException error)
                {
                    throw Fail(Output.ErrorCodes.OptionsDotnetSetting, entry, error.Message, "this setting",
                        "write \"Name=Value\" with one of the names of tazel help dotnet --long",
                        "Tazel knows thirteen .NET settings by heart; this was not one of them.");
                }
            }

            if (_position >= tokens.Count || tokens[_position].Kind != TokenKind.BracketClose)
            {
                var at = _position < tokens.Count ? tokens[_position] : tokens[_position - 1];
                throw Fail(Output.ErrorCodes.OptionsDotnetSetting, at,
                    $"the list of dotnet-settings, opened at line {open.Line}, holds strings and ends with ]", "here",
                    "put each setting in quotes, with no commas, and close the list with ]",
                    "A list without its ] is a sentence without its full stop.");
            }

            _position++;
            return settings;
        }

        // [ "CPU=host-cpus-1" "Memory=48G" ]: strings in any of the quotes, no commas between them.
        private IReadOnlyList<Driver.LocalResource> ResourceList()
        {
            var open = Take(TokenKind.BracketOpen, "'[' to open the list of local-resources");
            var resources = new List<Driver.LocalResource>();
            while (_position < tokens.Count && tokens[_position].Kind == TokenKind.String)
            {
                var entry = tokens[_position++];
                try
                {
                    resources.Add(Driver.LocalResources.Parse(entry.Text, $"{file}:{entry.Line}"));
                }
                catch (FormatException error)
                {
                    throw Fail(Output.ErrorCodes.OptionsDotnetSetting, entry, error.Message, "this resource",
                        "write \"Name=Value\": CPU=host-cpus-1, Memory=48G or GPU=2",
                        "Tazel counted the resources twice and still could not find this one.");
                }
            }

            if (_position >= tokens.Count || tokens[_position].Kind != TokenKind.BracketClose)
            {
                var at = _position < tokens.Count ? tokens[_position] : tokens[_position - 1];
                throw Fail(Output.ErrorCodes.OptionsDotnetSetting, at,
                    $"the list of local-resources, opened at line {open.Line}, holds strings and ends with ]", "here",
                    "put each resource in quotes, with no commas, and close the list with ]",
                    "A list without its ] is a sentence without its full stop.");
            }

            _position++;
            return resources;
        }

        // [ "src/app" "auto" ]: strings in any of the quotes, no commas between them.
        private IReadOnlyList<string> WorkingSetList()
        {
            var open = Take(TokenKind.BracketOpen, "'[' to open the list of working-set");
            var entries = new List<string>();
            while (_position < tokens.Count && tokens[_position].Kind == TokenKind.String)
            {
                var entry = tokens[_position++];
                try
                {
                    _ = CadreCeleste.FocusCeleste.WorkingSet.Parse([entry.Text]);
                    entries.Add(entry.Text);
                }
                catch (ArgumentException error)
                {
                    throw Fail(Output.ErrorCodes.OptionsDotnetSetting, entry, error.Message, "this working-set entry",
                        "write module-relative paths or \"auto\", such as [ \"src/app\" \"libs/core\" ]",
                        "Focus Celeste only tracks paths inside the module root.");
                }
            }

            if (_position >= tokens.Count || tokens[_position].Kind != TokenKind.BracketClose)
            {
                var at = _position < tokens.Count ? tokens[_position] : tokens[_position - 1];
                throw Fail(Output.ErrorCodes.OptionsDotnetSetting, at,
                    $"the list of working-set, opened at line {open.Line}, holds strings and ends with ]", "here",
                    "put each working-set entry in quotes, with no commas, and close the list with ]",
                    "A list without its ] is a sentence without its full stop.");
            }

            _position++;
            return entries;
        }

        private TazelOptionsException Fail(string code, Token token, string message, string label, string help, string joke) =>
            new(Diagnostic.AtToken(code, text, file, token, message, label, help, joke));

        private static string Example(string key) => key switch
        {
            "platform" => "linux-amd64",
            "message-language" => "en-us",
            "microvm-memory" => "2048",
            "microvm-cpus" => "2",
            _ => "true",
        };

        private Token Take(TokenKind kind, string wanted)
        {
            if (_position < tokens.Count && tokens[_position].Kind == kind)
            {
                return tokens[_position++];
            }

            var code = kind switch
            {
                TokenKind.Semicolon => Output.ErrorCodes.OptionsNoSemicolon,
                TokenKind.Colon => Output.ErrorCodes.OptionsNoColon,
                _ => Output.ErrorCodes.OptionsUnexpected,
            };
            var help = kind switch
            {
                TokenKind.Semicolon => "end the value with ';': platform: linux-amd64;",
                TokenKind.Colon => "an option and its value are joined by ':': platform: linux-amd64;",
                _ => "an option is: name: value;",
            };
            if (_position > 0 && (_position >= tokens.Count || kind is TokenKind.Semicolon or TokenKind.Colon))
            {
                throw new TazelOptionsException(Diagnostic.After(code, text, file, tokens[_position - 1], $"expected {wanted}",
                    kind == TokenKind.Semicolon ? "a ';' goes here" : kind == TokenKind.Colon ? "a ':' goes here" : "something goes here",
                    help, Jokes.Missing(kind)));
            }

            throw Fail(code, tokens[_position], $"expected {wanted}", "not this", help, Jokes.Missing(kind));
        }

        private bool Boolean(Token value) => value is { Kind: TokenKind.Name, Text: "true" } ? true
            : value is { Kind: TokenKind.Name, Text: "false" } ? false
            : throw Fail(Output.ErrorCodes.OptionsNotBoolean, value, "expected true or false", "this one", "write true or false, bare: sandboxing-with-microvm: true;",
                "It is a yes-or-no question. Tazel accepts no 'maybe'.");

        // "auto" is a string, in any of the three quotes; a number stands bare.
        private int Whole(Token value, int min, int max, string unit)
        {
            if (int.TryParse(value.Text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
                    out var number) && number >= min && number <= max)
            {
                return number;
            }

            throw Fail(Output.ErrorCodes.OptionsOutOfRange, value, $"'{value.Text}' is not a whole number of {unit} from {min} to {max}",
                "this value", $"write a whole number of {unit}, such as {min + 1}", "Tazel counts in whole numbers here.");
        }

        private Allocation Amount(Token value, int min, int max, string unit)
        {
            if (value.Kind == TokenKind.String)
            {
                return value.Text == "auto" ? Allocation.Auto : throw Fail(Output.ErrorCodes.OptionsStringNotAuto, value, "the only string here is \"auto\"", "this string",
                    $"write a number of {unit}, bare, or \"auto\"", "Tazel speaks only one word in quotes here, and it is \"auto\".");
            }

            if (value.Text.Length == 0 || value.Text[0] == '0' || value.Text.Length > 9 ||
                !value.Text.All(char.IsAsciiDigit))
            {
                throw Fail(Output.ErrorCodes.OptionsNotANumber, value, $"expected a number of {unit} or \"auto\"", "this one", $"for example {min * 2} or \"auto\"",
                    "Digits only, and no zero up front: this is a number, not a phone number.");
            }

            var amount = int.Parse(value.Text, CultureInfo.InvariantCulture);
            return amount < min || amount > max
                ? throw Fail(Output.ErrorCodes.OptionsOutOfRange, value, $"{amount} is outside {min} to {max} {unit}", "this number",
                    $"pick a number from {min} to {max}", amount > max ? "Ambitious! A little too ambitious." : "Tazel needs a bit more than that to work with.")
                : new Allocation(amount);
        }

        private Platform PlatformOf(Token value) =>
            value.Kind == TokenKind.Name && Platforms.TryParse(value.Text, out var platform)
                ? platform
                : throw Fail(Output.ErrorCodes.OptionsNotAPlatform, value, $"'{value.Text}' is not a platform", "this one",
                    Cli.Suggestions.Nearest(value.Text, Platforms.Names) is { } near
                        ? $"did you mean {near}?"
                        : $"the platforms are {string.Join(", ", Platforms.Names)}",
                    "Tazel looked on every map; there is no such place.");

        private Output.MessageLanguage MessageLanguageOf(Token value) =>
            value.Kind is TokenKind.Name or TokenKind.String && Output.MessageLanguages.TryParse(value.Text, out var language)
                ? language
                : throw Fail(Output.ErrorCodes.OptionsUnexpected, value, $"'{value.Text}' is not a supported message language", "this one",
                    Cli.Suggestions.Nearest(value.Text.ToLowerInvariant(), Output.MessageLanguages.CliValues) is { } near
                        ? $"did you mean {near}?"
                        : $"supported values are {string.Join(", ", Output.MessageLanguages.CliValues)}",
                    "Tazel speaks eight languages, and this is not one of them.");
    }
}

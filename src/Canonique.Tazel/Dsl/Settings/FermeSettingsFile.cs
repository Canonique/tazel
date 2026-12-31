// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Dsl.Configuration;
using Canonique.Tazel.INI;

namespace Canonique.Tazel.Dsl.Settings;

/// <summary>Parsed <c>[Ferme]</c>, <c>[Ferme.TLS]</c>, <c>[Ferme.Anonymous]</c>, and <c>[Ferme.Storage]</c> settings.</summary>
internal sealed record FermeServerSettings
{
    public IReadOnlyList<string> Listen { get; init; } = [];
    public string? Instance { get; init; }
    public bool? Execution { get; init; }
    public string? Certificate { get; init; }
    public string? CertificateKey { get; init; }
    public bool? AnonymousCacheRead { get; init; }
    public bool? AnonymousCacheWrite { get; init; }
    public string? StorageDirectory { get; init; }
    public long? StorageMaxSizeBytes { get; init; }
    public long? StorageMaxBlobSizeBytes { get; init; }

    /// <summary>Projects parsed INI server settings into the legacy key/value dictionary consumed by <c>tazel-ferme</c>.</summary>
    public Dictionary<string, string> ToCommandSettings()
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Listen.Count > 0)
        {
            values["listen"] = string.Join('\n', Listen);
        }

        if (Instance is not null)
        {
            values["instance"] = Instance;
        }

        if (Execution is { } exec)
        {
            values["execution"] = exec ? "true" : "false";
        }

        if (Certificate is not null)
        {
            values["certificate"] = Certificate;
        }

        if (CertificateKey is not null)
        {
            values["certificate-key"] = CertificateKey;
        }

        if (AnonymousCacheRead is not null || AnonymousCacheWrite is not null)
        {
            var read = AnonymousCacheRead ?? false;
            var write = AnonymousCacheWrite ?? false;
            values["anonymous"] = (read, write) switch
            {
                (true, true) => "cache-read,cache-write",
                (true, false) => "cache-read",
                _ => "none",
            };
        }

        if (StorageDirectory is not null)
        {
            values["directory"] = StorageDirectory;
        }

        if (StorageMaxSizeBytes is { } maxSize)
        {
            values["max-size"] = IniValues.FormatSize(maxSize);
        }

        if (StorageMaxBlobSizeBytes is { } maxBlob)
        {
            values["max-blob-size"] = IniValues.FormatSize(maxBlob);
        }

        return values;
    }
}

/// <summary>Parsed <c>[Worker]</c>, <c>[Worker.MicroVM]</c>, <c>[Worker.Storage]</c>, and <c>[Worker.Properties]</c> settings.</summary>
internal sealed record FermeWorkerSettings
{
    public string? Ferme { get; init; }
    public string? TokenFile { get; init; }
    public string? Name { get; init; }
    public int? Slots { get; init; }
    public bool SlotsAuto { get; init; }
    public long? MicroVMMemoryBytes { get; init; }
    public int? MicroVMCpus { get; init; }
    public string? StorageDirectory { get; init; }
    public long? StorageMaxSizeBytes { get; init; }
    public long? StorageMinFreeBytes { get; init; }
    public IReadOnlyDictionary<string, string> Properties { get; init; } = ReadOnlyDictionary<string, string>.Empty;

    /// <summary>Projects parsed INI worker settings into the legacy key/value dictionary consumed by <c>WorkerSettings</c>.</summary>
    public Dictionary<string, string> ToCommandSettings(string? instanceFromFerme = null)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Ferme is not null)
        {
            values["server"] = Ferme;
        }

        if (TokenFile is not null)
        {
            values["token-file"] = TokenFile;
        }

        if (instanceFromFerme is not null)
        {
            values["instance"] = instanceFromFerme;
        }

        if (Name is not null)
        {
            values["name"] = Name;
        }

        if (Slots is { } slots)
        {
            values["slots"] = slots.ToString(CultureInfo.InvariantCulture);
        }

        if (MicroVMMemoryBytes is { } memoryBytes)
        {
            values["microvm-memory"] = (memoryBytes >> 20).ToString(CultureInfo.InvariantCulture);
        }

        if (MicroVMCpus is { } cpus)
        {
            values["microvm-cpus"] = cpus.ToString(CultureInfo.InvariantCulture);
        }

        if (StorageDirectory is not null)
        {
            values["directory"] = StorageDirectory;
        }

        if (StorageMaxSizeBytes is { } maxSize)
        {
            values["max-size"] = IniValues.FormatSize(maxSize);
        }

        if (StorageMinFreeBytes is { } minFree)
        {
            values["min-free"] = IniValues.FormatSize(minFree);
        }

        if (Properties.Count > 0)
        {
            values["properties"] = string.Join(',', Properties.Select(p => $"{p.Key}={p.Value}"));
        }

        return values;
    }
}

/// <summary>Unified <c>ferme_settings.txt</c> document holding optional server and/or worker configuration.</summary>
internal sealed record FermeSettingsDocument(
    bool HasFerme,
    bool HasWorker,
    FermeServerSettings Server,
    FermeWorkerSettings Worker,
    IReadOnlySet<string> PresentKeys,
    IniDocument Document)
{
    /// <summary>
    /// True when both <c>[Ferme]</c> and <c>[Worker]</c> are present and <c>[Worker]</c> specifies neither
    /// <c>Ferme</c> nor <c>TokenFile</c>: <c>tazel ferme serve</c> starts an internal worker connected to itself.
    /// </summary>
    public bool StartsInternalWorker =>
        HasFerme && HasWorker && Worker.Ferme is null && Worker.TokenFile is null;
}

/// <summary>Parses and validates <c>ferme_settings.txt</c> using <c>Canonique.Tazel.INI</c>.</summary>
internal static class FermeSettingsFile
{
    public const string FileName = "ferme_settings.txt";

    internal const long MinMicroVMMemoryBytes = 256L << 20;
    internal const long MaxMicroVMMemoryBytes = 1048576L << 20;
    internal const long MaxStorageBytes = 64L << 40;

    internal static readonly IReadOnlyList<string> KnownSections =
    [
        "Ferme",
        "Ferme.TLS",
        "Ferme.Anonymous",
        "Ferme.Storage",
        "Worker",
        "Worker.MicroVM",
        "Worker.Storage",
        "Worker.Properties",
    ];

    private static readonly IniParseOptions ParseOptions = new(AllowDuplicateSections: false);

    /// <summary>Returns the default user file path (<c>$TAZEL_HOME/User/ferme_settings.txt</c>).</summary>
    public static string UserFilePath() => Path.Combine(TazelHome.Directory(), "User", FileName);

    /// <summary>Parses <paramref name="text"/> as <c>ferme_settings.txt</c>.</summary>
    public static FermeSettingsDocument Parse(string text, string fileName = FileName)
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
        var reading = new Reading(fileName, baseDir);
        foreach (var section in doc.Sections)
        {
            ReadSection(section, reading);
        }

        CheckTogether(reading);
        return new FermeSettingsDocument(
            doc.Sections.Any(section => !IsOfWorker(section)),
            doc.Sections.Any(IsOfWorker),
            reading.Server with { Listen = reading.Listen },
            reading.Worker with { Properties = reading.Properties },
            reading.PresentKeys,
            doc);
    }

    private static bool IsOfWorker(IniSection section) =>
        section.Name == "Worker" || section.Name.StartsWith("Worker.", StringComparison.Ordinal);

    private static void ReadSection(IniSection section, Reading reading)
    {
        if (!KnownSections.Contains(section.Name, StringComparer.Ordinal))
        {
            var near = Suggestions.Nearest(section.Name, KnownSections);
            throw new TazelSettingsException(
                $"{reading.FileName}:{section.Line}: unknown section [{section.Name}] in {FileName}" +
                (near is null ? $"; known sections are {string.Join(", ", KnownSections)}" : $"; did you mean [{near}]?"));
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in section.Entries)
        {
            var fullKey = $"{section.Name}.{entry.Key}";
            if (fullKey != "Ferme.Listen")
            {
                RejectDuplicate(section, reading.FileName, seen, entry);
            }

            // The names of the properties are the user's own.
            if (section.Name == "Worker.Properties")
            {
                ReadProperty(reading, entry, fullKey);
            }
            else if (Keys[section.Name].FirstOrDefault(key => key.Name == entry.Key) is { } known)
            {
                known.Read(reading, entry, fullKey);
            }
            else
            {
                throw UnknownKey(section, reading.FileName, entry, [.. Keys[section.Name].Select(key => key.Name)]);
            }

            reading.PresentKeys.Add(fullKey);
        }
    }

    private static void ReadProperty(Reading reading, IniEntry entry, string fullKey)
    {
        if (entry.Value.Text.Contains(',', StringComparison.Ordinal))
        {
            throw new TazelSettingsException($"{reading.FileName}:{entry.Line}: {fullKey} cannot contain ','");
        }

        reading.Properties[entry.Key] = entry.Value.Text;
    }

    private static void CheckTogether(Reading reading)
    {
        var server = reading.Server;
        if (server.StorageMaxBlobSizeBytes > server.StorageMaxSizeBytes)
        {
            throw new TazelSettingsException($"{reading.FileName}: Ferme.Storage.MaxBlobSize cannot exceed Ferme.Storage.MaxSize");
        }

        if (server.AnonymousCacheWrite == true && server.AnonymousCacheRead != true)
        {
            throw new TazelSettingsException($"{reading.FileName}: Ferme.Anonymous.CacheWrite=True requires Ferme.Anonymous.CacheRead=True");
        }
    }

    // What was read so far.
    private sealed class Reading(string fileName, string baseDirectory)
    {
        public string FileName { get; } = fileName;

        public string BaseDirectory { get; } = baseDirectory;

        public FermeServerSettings Server { get; set; } = new();

        public FermeWorkerSettings Worker { get; set; } = new();

        public List<string> Listen { get; } = [];

        public Dictionary<string, string> Properties { get; } = new(StringComparer.Ordinal);

        public HashSet<string> PresentKeys { get; } = new(StringComparer.Ordinal);
    }

    // A key of a section, and what reads it.
    private sealed record Key(string Name, Action<Reading, IniEntry, string> Read)
    {
        public static Key OfServer(string name, Func<FermeServerSettings, Reading, IniEntry, string, FermeServerSettings> read) =>
            new(name, (reading, entry, key) => reading.Server = read(reading.Server, reading, entry, key));

        public static Key OfWorker(string name, Func<FermeWorkerSettings, Reading, IniEntry, string, FermeWorkerSettings> read) =>
            new(name, (reading, entry, key) => reading.Worker = read(reading.Worker, reading, entry, key));
    }

    private static readonly Dictionary<string, Key[]> Keys = new(StringComparer.Ordinal)
    {
        ["Ferme"] =
        [
            new("Listen", (r, entry, key) => r.Listen.Add(Filled(r, entry, key))),
            Key.OfServer("Instance", (s, _, entry, _) => s with { Instance = entry.Value.Text }),
            Key.OfServer("Execution", (s, r, entry, key) => s with { Execution = ParseBool(entry, r.FileName, key) }),
        ],
        ["Ferme.TLS"] =
        [
            Key.OfServer("Certificate", (s, r, entry, key) => s with { Certificate = ResolvePath(r, entry, key) }),
            Key.OfServer("CertificateKey", (s, r, entry, key) => s with { CertificateKey = ResolvePath(r, entry, key) }),
        ],
        ["Ferme.Anonymous"] =
        [
            Key.OfServer("CacheRead", (s, r, entry, key) => s with { AnonymousCacheRead = ParseBool(entry, r.FileName, key) }),
            Key.OfServer("CacheWrite", (s, r, entry, key) => s with { AnonymousCacheWrite = ParseBool(entry, r.FileName, key) }),
        ],
        ["Ferme.Storage"] =
        [
            Key.OfServer("Directory", (s, r, entry, key) => s with { StorageDirectory = ResolvePath(r, entry, key) }),
            Key.OfServer("MaxSize", (s, r, entry, key) => s with { StorageMaxSizeBytes = ParseSize(entry, r.FileName, key, 1, MaxStorageBytes) }),
            Key.OfServer("MaxBlobSize", (s, r, entry, key) => s with { StorageMaxBlobSizeBytes = ParseSize(entry, r.FileName, key, 1, MaxStorageBytes) }),
        ],
        ["Worker"] =
        [
            Key.OfWorker("Ferme", (w, r, entry, key) => w with { Ferme = Filled(r, entry, key) }),
            Key.OfWorker("TokenFile", (w, r, entry, key) => w with { TokenFile = ResolvePath(r, entry, key) }),
            Key.OfWorker("Name", (w, r, entry, key) => w with { Name = Filled(r, entry, key) }),
            Key.OfWorker("Slots", (w, r, entry, key) => entry.Value.Text.Equals("Auto", StringComparison.OrdinalIgnoreCase)
                ? w with { Slots = null, SlotsAuto = true }
                : w with { Slots = ParseInt(entry, r.FileName, key, 1, 1024), SlotsAuto = false }),
        ],
        ["Worker.MicroVM"] =
        [
            Key.OfWorker("Memory", (w, r, entry, key) => w with
            {
                MicroVMMemoryBytes = ParseSize(entry, r.FileName, key, MinMicroVMMemoryBytes, MaxMicroVMMemoryBytes),
            }),
            Key.OfWorker("CPUs", (w, r, entry, key) => w with { MicroVMCpus = ParseInt(entry, r.FileName, key, 1, 256) }),
        ],
        ["Worker.Storage"] =
        [
            Key.OfWorker("Directory", (w, r, entry, key) => w with { StorageDirectory = ResolvePath(r, entry, key) }),
            Key.OfWorker("MaxSize", (w, r, entry, key) => w with { StorageMaxSizeBytes = ParseSize(entry, r.FileName, key, 0, MaxStorageBytes) }),
            Key.OfWorker("MinFree", (w, r, entry, key) => w with { StorageMinFreeBytes = ParseSize(entry, r.FileName, key, 0, MaxStorageBytes) }),
        ],
    };

    /// <summary>Reads <paramref name="file"/> as <c>ferme_settings.txt</c>.</summary>
    public static FermeSettingsDocument Read(string file)
    {
        var full = Path.GetFullPath(file);
        string text;
        try
        {
            text = File.ReadAllText(full);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new TazelSettingsException($"{full} could not be read: {error.Message}", error);
        }

        return Parse(text, full);
    }

    private static string Filled(Reading reading, IniEntry entry, string fullKey) => !string.IsNullOrWhiteSpace(entry.Value.Text) ? entry.Value.Text
        : throw new TazelSettingsException($"{reading.FileName}:{entry.Line}: {fullKey} cannot be empty");

    private static string ResolvePath(Reading reading, IniEntry entry, string fullKey)
    {
        var path = Filled(reading, entry, fullKey);
        return IniValues.IsRelativePath(path) ? IniValues.ResolveRelativePath(path, reading.BaseDirectory) : Path.GetFullPath(path);
    }

    private static void RejectDuplicate(IniSection section, string fileName, HashSet<string> seen, IniEntry entry)
    {
        if (!seen.Add(entry.Key))
        {
            throw new TazelSettingsException($"{fileName}:{entry.Line}: [{section.Name}] sets '{entry.Key}' more than once");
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
}

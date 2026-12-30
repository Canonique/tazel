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
                (false, true) => "cache-write",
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
        var presentKeys = new HashSet<string>(StringComparer.Ordinal);
        var hasFerme = false;
        var hasWorker = false;

        var listen = new List<string>();
        string? instance = null;
        bool? execution = null;
        string? certificate = null;
        string? certificateKey = null;
        bool? anonRead = null;
        bool? anonWrite = null;
        string? fermeDir = null;
        long? fermeMaxSize = null;
        long? fermeMaxBlob = null;

        string? workerFerme = null;
        string? workerTokenFile = null;
        string? workerName = null;
        int? workerSlots = null;
        var workerSlotsAuto = false;
        long? workerMemory = null;
        int? workerCpus = null;
        string? workerDir = null;
        long? workerMaxSize = null;
        long? workerMinFree = null;
        var workerProps = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var section in doc.Sections)
        {
            if (!KnownSections.Contains(section.Name, StringComparer.Ordinal))
            {
                var near = Suggestions.Nearest(section.Name, KnownSections);
                throw new TazelSettingsException(
                    $"{fileName}:{section.Line}: unknown section [{section.Name}] in {FileName}" +
                    (near is null ? $"; known sections are {string.Join(", ", KnownSections)}" : $"; did you mean [{near}]?"));
            }

            if (section.Name == "Ferme" || section.Name.StartsWith("Ferme.", StringComparison.Ordinal))
            {
                hasFerme = true;
            }
            else
            {
                hasWorker = true;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            switch (section.Name)
            {
                case "Ferme":
                    string[] fermeAllowed = ["Listen", "Instance", "Execution"];
                    foreach (var entry in section.Entries)
                    {
                        if (entry.Key != "Listen")
                        {
                            RejectDuplicate(section, fileName, seen, entry);
                        }

                        switch (entry.Key)
                        {
                            case "Listen":
                                if (string.IsNullOrWhiteSpace(entry.Value.Text))
                                {
                                    throw new TazelSettingsException($"{fileName}:{entry.Line}: Ferme.Listen cannot be empty");
                                }

                                listen.Add(entry.Value.Text);
                                presentKeys.Add("Ferme.Listen");
                                break;
                            case "Instance":
                                instance = entry.Value.Text;
                                presentKeys.Add("Ferme.Instance");
                                break;
                            case "Execution":
                                execution = ParseBool(entry, fileName, "Ferme.Execution");
                                presentKeys.Add("Ferme.Execution");
                                break;
                            default:
                                throw UnknownKey(section, fileName, entry, fermeAllowed);
                        }
                    }

                    break;

                case "Ferme.TLS":
                    string[] tlsAllowed = ["Certificate", "CertificateKey"];
                    foreach (var entry in section.Entries)
                    {
                        RejectDuplicate(section, fileName, seen, entry);
                        switch (entry.Key)
                        {
                            case "Certificate":
                                certificate = ResolvePath(entry, fileName, baseDir, "Ferme.TLS.Certificate");
                                presentKeys.Add("Ferme.TLS.Certificate");
                                break;
                            case "CertificateKey":
                                certificateKey = ResolvePath(entry, fileName, baseDir, "Ferme.TLS.CertificateKey");
                                presentKeys.Add("Ferme.TLS.CertificateKey");
                                break;
                            default:
                                throw UnknownKey(section, fileName, entry, tlsAllowed);
                        }
                    }

                    break;

                case "Ferme.Anonymous":
                    string[] anonAllowed = ["CacheRead", "CacheWrite"];
                    foreach (var entry in section.Entries)
                    {
                        RejectDuplicate(section, fileName, seen, entry);
                        switch (entry.Key)
                        {
                            case "CacheRead":
                                anonRead = ParseBool(entry, fileName, "Ferme.Anonymous.CacheRead");
                                presentKeys.Add("Ferme.Anonymous.CacheRead");
                                break;
                            case "CacheWrite":
                                anonWrite = ParseBool(entry, fileName, "Ferme.Anonymous.CacheWrite");
                                presentKeys.Add("Ferme.Anonymous.CacheWrite");
                                break;
                            default:
                                throw UnknownKey(section, fileName, entry, anonAllowed);
                        }
                    }

                    break;

                case "Ferme.Storage":
                    string[] storageAllowed = ["Directory", "MaxSize", "MaxBlobSize"];
                    foreach (var entry in section.Entries)
                    {
                        RejectDuplicate(section, fileName, seen, entry);
                        switch (entry.Key)
                        {
                            case "Directory":
                                fermeDir = ResolvePath(entry, fileName, baseDir, "Ferme.Storage.Directory");
                                presentKeys.Add("Ferme.Storage.Directory");
                                break;
                            case "MaxSize":
                                fermeMaxSize = ParseSize(entry, fileName, "Ferme.Storage.MaxSize", 1, MaxStorageBytes);
                                presentKeys.Add("Ferme.Storage.MaxSize");
                                break;
                            case "MaxBlobSize":
                                fermeMaxBlob = ParseSize(entry, fileName, "Ferme.Storage.MaxBlobSize", 1, MaxStorageBytes);
                                presentKeys.Add("Ferme.Storage.MaxBlobSize");
                                break;
                            default:
                                throw UnknownKey(section, fileName, entry, storageAllowed);
                        }
                    }

                    break;

                case "Worker":
                    string[] workerAllowed = ["Ferme", "TokenFile", "Name", "Slots"];
                    foreach (var entry in section.Entries)
                    {
                        RejectDuplicate(section, fileName, seen, entry);
                        switch (entry.Key)
                        {
                            case "Ferme":
                                if (string.IsNullOrWhiteSpace(entry.Value.Text))
                                {
                                    throw new TazelSettingsException($"{fileName}:{entry.Line}: Worker.Ferme cannot be empty");
                                }

                                workerFerme = entry.Value.Text;
                                presentKeys.Add("Worker.Ferme");
                                break;
                            case "TokenFile":
                                workerTokenFile = ResolvePath(entry, fileName, baseDir, "Worker.TokenFile");
                                presentKeys.Add("Worker.TokenFile");
                                break;
                            case "Name":
                                if (string.IsNullOrWhiteSpace(entry.Value.Text))
                                {
                                    throw new TazelSettingsException($"{fileName}:{entry.Line}: Worker.Name cannot be empty");
                                }

                                workerName = entry.Value.Text;
                                presentKeys.Add("Worker.Name");
                                break;
                            case "Slots":
                                if (entry.Value.Text.Equals("Auto", StringComparison.OrdinalIgnoreCase))
                                {
                                    workerSlots = null;
                                    workerSlotsAuto = true;
                                }
                                else
                                {
                                    workerSlots = ParseInt(entry, fileName, "Worker.Slots", 1, 1024);
                                    workerSlotsAuto = false;
                                }

                                presentKeys.Add("Worker.Slots");
                                break;
                            default:
                                throw UnknownKey(section, fileName, entry, workerAllowed);
                        }
                    }

                    break;

                case "Worker.MicroVM":
                    string[] vmAllowed = ["Memory", "CPUs"];
                    foreach (var entry in section.Entries)
                    {
                        RejectDuplicate(section, fileName, seen, entry);
                        switch (entry.Key)
                        {
                            case "Memory":
                                workerMemory = ParseSize(entry, fileName, "Worker.MicroVM.Memory", MinMicroVMMemoryBytes, MaxMicroVMMemoryBytes);
                                presentKeys.Add("Worker.MicroVM.Memory");
                                break;
                            case "CPUs":
                                workerCpus = ParseInt(entry, fileName, "Worker.MicroVM.CPUs", 1, 256);
                                presentKeys.Add("Worker.MicroVM.CPUs");
                                break;
                            default:
                                throw UnknownKey(section, fileName, entry, vmAllowed);
                        }
                    }

                    break;

                case "Worker.Storage":
                    string[] wStorageAllowed = ["Directory", "MaxSize", "MinFree"];
                    foreach (var entry in section.Entries)
                    {
                        RejectDuplicate(section, fileName, seen, entry);
                        switch (entry.Key)
                        {
                            case "Directory":
                                workerDir = ResolvePath(entry, fileName, baseDir, "Worker.Storage.Directory");
                                presentKeys.Add("Worker.Storage.Directory");
                                break;
                            case "MaxSize":
                                workerMaxSize = ParseSize(entry, fileName, "Worker.Storage.MaxSize", 0, MaxStorageBytes);
                                presentKeys.Add("Worker.Storage.MaxSize");
                                break;
                            case "MinFree":
                                workerMinFree = ParseSize(entry, fileName, "Worker.Storage.MinFree", 0, MaxStorageBytes);
                                presentKeys.Add("Worker.Storage.MinFree");
                                break;
                            default:
                                throw UnknownKey(section, fileName, entry, wStorageAllowed);
                        }
                    }

                    break;

                case "Worker.Properties":
                    foreach (var entry in section.Entries)
                    {
                        RejectDuplicate(section, fileName, seen, entry);
                        if (entry.Value.Text.Contains(',', StringComparison.Ordinal))
                        {
                            throw new TazelSettingsException($"{fileName}:{entry.Line}: Worker.Properties.{entry.Key} cannot contain ','");
                        }

                        workerProps[entry.Key] = entry.Value.Text;
                        presentKeys.Add($"Worker.Properties.{entry.Key}");
                    }

                    break;
            }
        }

        if (fermeMaxSize is { } maxS && fermeMaxBlob is { } maxB && maxB > maxS)
        {
            throw new TazelSettingsException($"{fileName}: Ferme.Storage.MaxBlobSize cannot exceed Ferme.Storage.MaxSize");
        }

        if (anonWrite == true && anonRead == false)
        {
            throw new TazelSettingsException($"{fileName}: Ferme.Anonymous.CacheWrite=True requires Ferme.Anonymous.CacheRead=True");
        }

        return new FermeSettingsDocument(
            hasFerme,
            hasWorker,
            new FermeServerSettings
            {
                Listen = listen,
                Instance = instance,
                Execution = execution,
                Certificate = certificate,
                CertificateKey = certificateKey,
                AnonymousCacheRead = anonRead,
                AnonymousCacheWrite = anonWrite,
                StorageDirectory = fermeDir,
                StorageMaxSizeBytes = fermeMaxSize,
                StorageMaxBlobSizeBytes = fermeMaxBlob,
            },
            new FermeWorkerSettings
            {
                Ferme = workerFerme,
                TokenFile = workerTokenFile,
                Name = workerName,
                Slots = workerSlots,
                SlotsAuto = workerSlotsAuto,
                MicroVMMemoryBytes = workerMemory,
                MicroVMCpus = workerCpus,
                StorageDirectory = workerDir,
                StorageMaxSizeBytes = workerMaxSize,
                StorageMinFreeBytes = workerMinFree,
                Properties = workerProps,
            },
            presentKeys,
            doc);
    }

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

    private static string ResolvePath(IniEntry entry, string fileName, string baseDir, string fullKey)
    {
        if (string.IsNullOrWhiteSpace(entry.Value.Text))
        {
            throw new TazelSettingsException($"{fileName}:{entry.Line}: {fullKey} cannot be empty");
        }

        return IniValues.IsRelativePath(entry.Value.Text)
            ? IniValues.ResolveRelativePath(entry.Value.Text, baseDir)
            : Path.GetFullPath(entry.Value.Text);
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

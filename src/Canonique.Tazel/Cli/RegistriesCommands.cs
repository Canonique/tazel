// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Canonique.Tazel.Dsl.Configuration;
using Canonique.Tazel.Dsl.Custom;
using Canonique.Tazel.Dsl.Registries;
using Canonique.Tazel.INI;
using Canonique.Tazel.Output;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Cli;

/// <summary>A parsed <c>tazel registries ...</c> command.</summary>
internal sealed record RegistriesCommand(
    OutputOptions Output,
    string Action,
    string? Target,
    string? NewName,
    IReadOnlyList<string> Properties,
    IReadOnlyList<string> Mirrors,
    bool User) : Command(Output);

/// <summary>
/// Implements <c>tazel registries validate|what-is|new|edit|rename|delete</c> and
/// <c>tazel registries mirrorlist validate|new</c>.
/// </summary>
internal sealed class RegistriesCommands(Reporter reporter, string workingDirectory)
{
    private static readonly Dictionary<string, string> PropertyDocs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Mirror"] = "Mirror=<address> (single, mutually exclusive with MirrorList): one https://, file:///, or relative directory address for this registry. Cannot be repeated.",
        ["MirrorList"] = "MirrorList=<path> (single, mutually exclusive with Mirror): local file path (recommended: registries/<name>.list) listing one mirror address per line in FIFO priority order.",
        ["Doc"] = "Doc=<text> (optional, single-line): human-readable explanation of what this registry is for; shown by `tazel registries what-is <table>`.",
        ["Priority"] = "Priority=<0..100> (required for custom registries; default 1 for portal-registry): highest priority is asked first; 0 means asked only when named explicitly by Registry =.",
        ["Enabled"] = "Enabled=True|False (optional, case-sensitive, default True): turns a registry on or off without removing its section or group ownership.",
        ["Groups"] = "Groups=<pattern> (optional, repeatable): reverse-DNS group or wildcard (such as com.example or com.example.*) owned exclusively by this registry. Forbidden with Priority=0.",
    };

    /// <summary>Runs <paramref name="command"/>; returns the process exit status.</summary>
    public int Run(RegistriesCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        try
        {
            return command.Action switch
            {
                "validate" => Validate(command.Target, command.User),
                "what-is" => WhatIs(command.Target!, command.User),
                "new" => Create(command.Target!, command.Properties, command.User),
                "edit" => Edit(command.Target!, command.Properties, command.User),
                "rename" => Rename(command.Target!, command.NewName!, command.User),
                "delete" => Delete(command.Target!, command.User),
                "mirrorlist-validate" => ValidateMirrorList(command.Target!),
                "mirrorlist-new" => CreateMirrorList(command.Target!, command.Mirrors),
                _ => throw new InvalidOperationException($"unknown registries action '{command.Action}'"),
            };
        }
        catch (CustomCommandsException error)
        {
            if (error.Diagnostic is { } diagnostic)
            {
                reporter.Diagnostic(diagnostic);
            }
            else
            {
                reporter.Error(ErrorCodes.RegistriesInvalid, error.Message);
            }

            return 1;
        }
        catch (Exception error) when (error is IniException or ConfigurationHomeException or ProjectException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            reporter.Error(ErrorCodes.RegistriesInvalid, error.Message);
            return 1;
        }
    }

    private int Validate(string? explicitFile, bool user)
    {
        var path = explicitFile is not null
            ? Path.GetFullPath(Path.Combine(workingDirectory, explicitFile))
            : TargetFilePath(user);
        if (!File.Exists(path))
        {
            reporter.Error(ErrorCodes.RegistriesInvalid, $"{path} does not exist");
            return 1;
        }

        var entries = TazelRegistriesFile.Parse(File.ReadAllText(path, Encoding.UTF8), path);
        var mirrorCount = entries.Sum(e => e.Mirrors.Count);
        reporter.Success(string.Create(CultureInfo.InvariantCulture,
            $"{path} is valid ({entries.Count} {(entries.Count == 1 ? "registry" : "registries")}, {mirrorCount} {(mirrorCount == 1 ? "mirror" : "mirrors")})"));
        return 0;
    }

    private int WhatIs(string target, bool user)
    {
        var matched = false;
        if (PropertyDocs.TryGetValue(target, out var propertyDoc))
        {
            reporter.Plain(propertyDoc);
            matched = true;
        }

        var resolved = LoadForInspection(user);
        if (resolved.FindByName(target) is { } entry)
        {
            if (matched)
            {
                reporter.Plain("");
            }

            PrintRegistryDetails(entry, resolved.Source);
            matched = true;
        }

        if (!matched)
        {
            reporter.Error(ErrorCodes.RegistriesInvalid,
                $"'{target}' is neither a registry property (Mirror, MirrorList, Doc, Priority, Enabled, Groups) nor a configured registry");
            return 1;
        }

        return 0;
    }

    private int Create(string name, IReadOnlyList<string> properties, bool user)
    {
        var path = TargetFilePath(user);
        var editor = LoadEditor(path, mustExist: false);
        var existingDoc = IniParser.Parse(editor.Render(), path, RegistriesParser.ParseOptions);
        if (existingDoc.FindSection(name) is not null)
        {
            reporter.Error(ErrorCodes.RegistriesInvalid, $"registry [{name}] already exists in {path}; use `tazel registries edit` to modify it");
            return 1;
        }

        ApplyProperties(editor, name, properties, allowCreate: true);
        var rendered = editor.Render();
        _ = TazelRegistriesFile.Parse(rendered, path);
        WriteAtomic(path, rendered);
        reporter.Success($"added registry [{name}] to {path}");
        return 0;
    }

    private int Edit(string name, IReadOnlyList<string> properties, bool user)
    {
        var path = TargetFilePath(user);
        var editor = LoadEditor(path, mustExist: false);
        var existingDoc = IniParser.Parse(editor.Render(), path, RegistriesParser.ParseOptions);
        var isBuiltIn = name.Equals(TazelRegistriesFile.PortalRegistryKeyword, StringComparison.OrdinalIgnoreCase);
        if (existingDoc.FindSection(name) is null && !isBuiltIn)
        {
            reporter.Error(ErrorCodes.RegistriesInvalid, $"registry [{name}] does not exist in {path}; use `tazel registries new` to create it");
            return 1;
        }

        ApplyProperties(editor, isBuiltIn ? TazelRegistriesFile.PortalRegistryKeyword : name, properties, allowCreate: isBuiltIn);
        var rendered = editor.Render();
        _ = TazelRegistriesFile.Parse(rendered, path);
        WriteAtomic(path, rendered);
        reporter.Success($"updated registry [{name}] in {path}");
        return 0;
    }

    private int Rename(string oldName, string newName, bool user)
    {
        var path = TargetFilePath(user);
        var editor = LoadEditor(path, mustExist: true);
        if (!editor.RenameSection(oldName, newName))
        {
            reporter.Error(ErrorCodes.RegistriesInvalid, $"registry [{oldName}] does not exist in {path}");
            return 1;
        }

        var rendered = editor.Render();
        _ = TazelRegistriesFile.Parse(rendered, path);
        WriteAtomic(path, rendered);
        reporter.Success($"renamed registry [{oldName}] to [{newName}] in {path}");
        var oldVar = TazelRegistriesFile.TokenEnvironmentVariableFor(oldName);
        var newVar = TazelRegistriesFile.TokenEnvironmentVariableFor(newName);
        reporter.Status(
            $"note: Registry = \"{oldName}\" in MODULE.csx and token variable {oldVar ?? "(none)"} -> {newVar ?? "(none)"} were not updated automatically");
        return 0;
    }

    private int Delete(string name, bool user)
    {
        var path = TargetFilePath(user);
        var editor = LoadEditor(path, mustExist: true);
        if (!editor.DeleteSection(name))
        {
            reporter.Error(ErrorCodes.RegistriesInvalid, $"registry [{name}] does not exist in {path}");
            return 1;
        }

        var rendered = editor.Render();
        _ = TazelRegistriesFile.Parse(rendered, path);
        WriteAtomic(path, rendered);
        reporter.Success($"deleted registry [{name}] from {path}");
        return 0;
    }

    private int ValidateMirrorList(string file)
    {
        var fullPath = Path.GetFullPath(Path.Combine(workingDirectory, file));
        if (!File.Exists(fullPath))
        {
            reporter.Error(ErrorCodes.RegistriesInvalid, $"{fullPath} does not exist");
            return 1;
        }

        var mirrors = MirrorListParser.Parse(File.ReadAllText(fullPath, Encoding.UTF8), fullPath);
        reporter.Success(string.Create(CultureInfo.InvariantCulture,
            $"{fullPath} is valid ({mirrors.Count} {(mirrors.Count == 1 ? "mirror" : "mirrors")})"));
        return 0;
    }

    private int CreateMirrorList(string file, IReadOnlyList<string> mirrors)
    {
        var fullPath = Path.GetFullPath(Path.Combine(workingDirectory, file));
        if (File.Exists(fullPath))
        {
            reporter.Error(ErrorCodes.RegistriesInvalid, $"{fullPath} already exists");
            return 1;
        }

        var content = string.Join('\n', mirrors) + "\n";
        var parsed = MirrorListParser.Parse(content, fullPath);
        WriteAtomic(fullPath, content, overwrite: false);
        reporter.Success(string.Create(CultureInfo.InvariantCulture,
            $"created mirror list {fullPath} with {parsed.Count} {(parsed.Count == 1 ? "mirror" : "mirrors")}"));
        return 0;
    }

    private void PrintRegistryDetails(RegistryEntry entry, string? source)
    {
        var builtInTag = entry.IsBuiltIn ? " (built-in)" : "";
        reporter.Plain($"[{entry.Name}]{builtInTag}");
        if (!string.IsNullOrWhiteSpace(entry.Doc))
        {
            reporter.Plain($"  Doc: {entry.Doc}");
        }

        reporter.Plain($"  Source: {source ?? "built-in"}");
        reporter.Plain(string.Create(CultureInfo.InvariantCulture, $"  Enabled: {(entry.Enabled ? "True" : "False")}"));
        reporter.Plain(string.Create(CultureInfo.InvariantCulture, $"  Priority: {entry.Priority}"));
        if (entry.MirrorListPath is not null)
        {
            reporter.Plain($"  MirrorList: {entry.MirrorListPath}");
        }

        foreach (var mirror in entry.Mirrors)
        {
            var shown = mirror.IsFile ? mirror.LocalPath : mirror.AbsoluteUri.TrimEnd('/');
            reporter.Plain($"  Mirror: {shown}");
        }

        if (entry.Groups.Count > 0)
        {
            reporter.Plain($"  Groups: {string.Join(", ", entry.Groups)}");
        }

        if (entry.TokenEnvironmentVariable is { } tokenVar)
        {
            reporter.Plain($"  Token variable: {tokenVar}");
        }
    }

    private ResolvedRegistries LoadForInspection(bool user)
    {
        if (!user)
        {
            var projectFile = TargetFilePath(user: false);
            if (File.Exists(projectFile))
            {
                return new ResolvedRegistries(projectFile, TazelRegistriesFile.Parse(File.ReadAllText(projectFile, Encoding.UTF8), projectFile));
            }

            return TazelRegistriesFile.Load(workingDirectory);
        }

        var userFile = TazelRegistriesFile.UserFilePath();
        return File.Exists(userFile)
            ? new ResolvedRegistries(userFile, TazelRegistriesFile.Parse(File.ReadAllText(userFile, Encoding.UTF8), userFile))
            : new ResolvedRegistries(null, TazelRegistriesFile.BuiltInDefault);
    }

    private string TargetFilePath(bool user)
    {
        if (user)
        {
            return TazelRegistriesFile.UserFilePath();
        }

        try
        {
            return Path.Combine(ModuleFiles.FindRoot(workingDirectory), TazelRegistriesFile.FileName);
        }
        catch (ProjectException)
        {
            return Path.Combine(Path.GetFullPath(workingDirectory), TazelRegistriesFile.FileName);
        }
    }

    private static IniEditor LoadEditor(string path, bool mustExist)
    {
        if (!File.Exists(path))
        {
            if (mustExist)
            {
                throw new FileNotFoundException($"{path} does not exist", path);
            }

            return IniEditor.Empty(path, RegistriesParser.ParseOptions);
        }

        var doc = IniParser.Parse(File.ReadAllText(path, Encoding.UTF8), path, RegistriesParser.ParseOptions);
        return IniEditor.From(doc, RegistriesParser.ParseOptions);
    }

    private static void ApplyProperties(IniEditor editor, string sectionName, IReadOnlyList<string> properties, bool allowCreate)
    {
        foreach (var raw in properties)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                throw new ArgumentException("empty entry in --properties", nameof(properties));
            }

            if (raw[0] == '-')
            {
                var spec = raw[1..];
                var eq = spec.IndexOf('=');
                if (eq < 0)
                {
                    _ = editor.Remove(sectionName, spec);
                }
                else
                {
                    var key = spec[..eq];
                    var val = spec[(eq + 1)..];
                    _ = editor.Remove(sectionName, key, val);
                }
            }
            else if (raw[0] == '+')
            {
                var (key, val) = SplitKeyValue(raw[1..]);
                if (key == "Groups")
                {
                    editor.Add(sectionName, key, val);
                }
                else
                {
                    editor.Set(sectionName, key, val);
                }
            }
            else
            {
                var (key, val) = SplitKeyValue(raw);
                if (allowCreate && key == "Groups")
                {
                    editor.Add(sectionName, key, val);
                }
                else
                {
                    editor.Set(sectionName, key, val);
                }
            }
        }
    }

    private static (string Key, string Value) SplitKeyValue(string item)
    {
        var eq = item.IndexOf('=');
        if (eq <= 0)
        {
            throw new ArgumentException($"property '{item}' must have the form Key=Value, +Key=Value, -Key, or -Key=Value", nameof(item));
        }

        return (item[..eq], item[(eq + 1)..]);
    }

    private static void WriteAtomic(string path, string content, bool overwrite = true)
    {
        var canonical = Path.GetFullPath(path);
        RejectReparsePoints(canonical);

        var dir = Path.GetDirectoryName(canonical)
            ?? throw new IOException($"cannot determine parent directory for '{canonical}'");
        Directory.CreateDirectory(dir);
        RejectReparsePoints(canonical);

        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content);
        if (!overwrite)
        {
            using var create = new FileStream(canonical, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            create.Write(bytes);
            return;
        }

        var temp = Path.Combine(dir, $".{Path.GetFileName(canonical)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
            }

            File.Move(temp, canonical, overwrite: true);
        }
        catch
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }

            throw;
        }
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
            if (Directory.Exists(current) && File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
            {
                throw new IOException($"refusing to write under symbolic link or reparse point directory '{current}'");
            }

            var parent = Path.GetDirectoryName(current);
            if (string.Equals(parent, current, StringComparison.Ordinal))
            {
                break;
            }

            current = parent;
        }
    }
}

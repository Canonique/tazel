// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Registries;
using Canonique.Tazel.Dsl.Settings;
using Canonique.Tazel.Label;
using Canonique.Tazel.Lock;

namespace Canonique.Tazel.Project;

/// <summary>
/// The targets that changed files can affect, for <c>--since</c>. A build finds out which headers a file includes by
/// compiling it; here nothing is compiled, so whatever is in doubt counts as affected.
/// </summary>
internal sealed partial class AffectedTargets
{
    // Each can change the settings, the dependencies or the packages of a whole module.
    private static readonly HashSet<string> OfModule = new(StringComparer.Ordinal)
    {
        ModuleFiles.ModuleFile, Lockfile.FileName, TazelSettings.FileName, TazelRegistriesFile.FileName, "tazel_options.txt",
        "tazel_envs.txt", Ignore.IgnoreFile.FileName,
    };

    private readonly Workspace _workspace;
    private readonly GitChanges _changes;
    private readonly IncludeScan _includes;
    private readonly HashSet<string> _packages = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _reading = new(StringComparer.Ordinal);
    private readonly Dictionary<ProjectTarget, bool> _affected = [];

    public AffectedTargets(Workspace workspace, GitChanges changes)
    {
        _workspace = workspace;
        _changes = changes;
        _includes = new IncludeScan(changes.Files, changes.Changed);
        Everything = WhyEverything();
        foreach (var path in changes.Changed.Where(path => Path.GetFileName(path) == ModuleFiles.BuildFile))
        {
            var directory = Path.GetDirectoryName(path)!;
            _packages.Add(directory);
            // The package above it has lost files to this one, or got them back.
            if (changes.NewOrGone.Contains(path) && Path.GetDirectoryName(directory) is { } parent)
            {
                _packages.UnionWith(PackageOf(parent));
            }
        }

        // What had a file that is gone is not known any more; the package it was in could have.
        _packages.UnionWith(changes.NewOrGone.Where(path => !File.Exists(path)).SelectMany(path => PackageOf(Path.GetDirectoryName(path)!)));
    }

    /// <summary>Why every target counts as affected; null when only some do.</summary>
    public string? Everything { get; }

    /// <summary>Whether <paramref name="target"/> or something it depends on can have changed.</summary>
    public bool Contains(ProjectTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (Everything is not null)
        {
            return true;
        }

        if (!_affected.TryGetValue(target, out var affected))
        {
            _affected[target] = affected = IsChanged(target) ||
                target.DependencyEdges.Select(edge => edge.Target).Concat(target.ZigImports.Values).Any(Contains);
        }

        return affected;
    }

    [GeneratedRegex("""@?"(?<text>[^"\r\n]*)"|'''""", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Literal();

    [GeneratedRegex("""\b(?:File|Directory|FileInfo|DirectoryInfo|FileStream|StreamReader)\b""", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ReadsFiles();

    private string? WhyEverything()
    {
        var modules = _workspace.External.Values.Prepend(_workspace.Main).DistinctBy(module => module.Root, StringComparer.Ordinal).ToList();
        foreach (var path in _changes.Changed)
        {
            var shown = FileSets.ToRoot(path, _changes.Top);
            if (Directory.Exists(path))
            {
                return $"{shown} is a repository of its own, which changed";
            }

            if (modules.FirstOrDefault(module => IsBelow(path, module.Root)) is not { } module)
            {
                continue;
            }

            var name = Path.GetFileName(path);
            if (OfModule.Contains(name) || IsBelow(path, Path.Combine(module.Root, PortalDependencies.VendorDirectory)) ||
                (name.EndsWith(".csx", StringComparison.Ordinal) && name is not (ModuleFiles.BuildFile or "TASKS.csx")))
            {
                return $"{shown} changed";
            }
        }

        foreach (var file in modules.Select(module => Path.Combine(module.Root, ModuleFiles.ModuleFile)))
        {
            if (NamedIn(file, Path.GetDirectoryName(file)!) is { } path)
            {
                return $"{FileSets.ToRoot(path, _changes.Top)} changed, which {ModuleFiles.ModuleFile} names";
            }
        }

        // A toolchain, a platform or a build setting can be read from everywhere.
        var packages = _workspace.Toolchains.Keys.Concat(_workspace.Definitions.Keys).Select(label => label.Package)
            .Concat(_workspace.SettingsRegistry.Declared.Keys.Select(BuildSettingsRegistry.PackageOf).Select(of => new PackageId(of.Repository, of.Package)));
        foreach (var package in packages.Distinct())
        {
            var root = package.Repository is { } repository ? _workspace.External.GetValueOrDefault(repository)?.Root : _workspace.Main.Root;
            if (root is null)
            {
                continue;
            }

            var directory = Path.GetFullPath(Path.Combine(root, package.Path));
            var file = Path.Combine(directory, ModuleFiles.BuildFile);
            if ((_changes.Changed.Contains(file) ? file : NamedIn(file, directory) ?? NamedIn(file, root)) is { } path)
            {
                return $"{FileSets.ToRoot(path, _changes.Top)} changed, and {package} has what other packages read";
            }
        }

        return null;
    }

    // The first changed file that a string of a project file names, itself or a directory above it.
    private string? NamedIn(string file, string directory)
    {
        var named = new HashSet<string>(StringComparer.Ordinal);
        if (File.Exists(file))
        {
            foreach (Match match in Literal().Matches(File.ReadAllText(file)))
            {
                var text = match.Groups["text"].Value;
                if (text.Length > 0 && !text.Contains('*', StringComparison.Ordinal) && !text.Contains('\0', StringComparison.Ordinal))
                {
                    named.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(directory, text))));
                }
            }
        }

        named.Remove(Path.TrimEndingDirectorySeparator(directory));
        return _changes.Changed.FirstOrDefault(path =>
        {
            for (var at = path; at is not null && at.Length > _changes.Top.Length; at = Path.GetDirectoryName(at))
            {
                if (at.Length > directory.Length && named.Contains(at))
                {
                    return true;
                }
            }

            return false;
        });
    }

    // The directory of the package that a file in the directory is in, if there is one.
    private IEnumerable<string> PackageOf(string directory)
    {
        for (var at = directory; at is not null && at.Length >= _changes.Top.Length; at = Path.GetDirectoryName(at))
        {
            if (File.Exists(Path.Combine(at, ModuleFiles.BuildFile)))
            {
                return [at];
            }
        }

        return [];
    }

    private bool IsChanged(ProjectTarget target)
    {
        var package = Path.GetFullPath(target.PackageDirectory);
        if (_changes.Changed.Count == 0 || !IsBelow(package, _changes.Top))
        {
            // A module from elsewhere: LOCK.sqlite3 says which one it is.
            return false;
        }

        if (_packages.Contains(package) || ReadsByItself(package))
        {
            return true;
        }

        var (files, data, words) = Parts(target);
        return data.Any(_changes.Changed.Contains) || files.Any(_includes.Leads) || words.Any(word => Names(word, package));
    }

    // A BUILD.csx is a program. What one reads by itself, nothing says.
    private bool ReadsByItself(string package)
    {
        if (!_reading.TryGetValue(package, out var reads))
        {
            _reading[package] = reads = ReadsFiles().IsMatch(File.ReadAllText(Path.Combine(package, ModuleFiles.BuildFile)));
        }

        return reads;
    }

    // An option can name a file, such as -include config.h or -Wl,--version-script=exports.map, and so can a path of its own.
    private bool Names(string word, string package)
    {
        var path = Path.GetFullPath(Path.Combine(package, word.Replace('\0', '_')));
        return File.Exists(path)
            ? _includes.Leads(path)
            : _changes.Changed.Any(changed => word.Contains(Path.GetFileName(changed), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The files that are compiled, those that are only read, and every other word of the settings.</summary>
    private (List<string> Files, List<string> Data, List<string> Words) Parts(ProjectTarget target)
    {
        var (files, data, words) = (new List<string>(), new List<string>(), new List<string>());
        foreach (var property in PlanInputs.PropertiesOf(target.Settings.GetType()))
        {
            if (property.Name == nameof(TargetSettings.Depends))
            {
                continue;
            }

            if (property.GetValue(target.Settings) is not Files set)
            {
                AddWords(property.GetValue(target.Settings), words, new HashSet<object>(ReferenceEqualityComparer.Instance));
                continue;
            }

            var resolved = FileSets.Resolve(set, target.PackageDirectory, _workspace.Main.Root, target.Place)
                .Select(path => Path.GetFullPath(Path.Combine(_workspace.Main.Root, path)));
            (property.Name is nameof(IRunSettings.RuntimeData) or "Resources" ? data : files).AddRange(resolved);
        }

        if (target.Settings is ZigModuleSettings { Sources.Items.Count: 0 } zig)
        {
            files.AddRange(FileSets.Resolve(Planner.DefaultZigSources(zig), target.PackageDirectory, _workspace.Main.Root, target.Place)
                .Select(path => Path.GetFullPath(Path.Combine(_workspace.Main.Root, path))));
        }

        return (files, data, words);
    }

    private static void AddWords(object? value, List<string> words, HashSet<object> above)
    {
        if (value is string word)
        {
            words.Add(word);
        }
        else if (value is not null and not Files && !value.GetType().IsValueType && above.Add(value))
        {
            var inner = value is IDictionary map ? map.Keys.Cast<object?>().Concat(map.Values.Cast<object?>())
                : value is IEnumerable list ? list.Cast<object?>()
                : PlanInputs.IsKnown(value) ? PlanInputs.PropertiesOf(value.GetType()).Select(property => property.GetValue(value))
                : [];
            foreach (var item in inner)
            {
                AddWords(item, words, above);
            }
        }
    }

    private static bool IsBelow(string path, string directory)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        return path == root || (path.Length > root.Length && path.StartsWith(root, StringComparison.Ordinal) &&
            path[root.Length] == Path.DirectorySeparatorChar);
    }
}

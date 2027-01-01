// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using Canonique.Tazel.Dsl;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Label;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Cli;

/// <summary>Which targets a command line names.</summary>
internal sealed class Selector(Workspace workspace, Platform platform)
{
    private readonly Dictionary<(ProjectTarget Target, Platform On), string?> _incompatible = [];

    /// <summary>
    /// Whether targets are only looked at, and not built: patterns take the manual ones and those of other platforms too, and
    /// such a target can be named.
    /// </summary>
    public bool LooksOnly { get; init; }

    /// <summary>How many targets the patterns left out because they do not build for the platform.</summary>
    public int Skipped { get; private set; }

    /// <summary>
    /// The targets of <paramref name="labels"/>, from the package of <paramref name="directory"/>; those that
    /// <paramref name="wanted"/> refuses are left out of patterns and are an error when named.
    /// </summary>
    public List<ProjectTarget> Select(
        IReadOnlyList<string> labels, string directory, Func<ProjectTarget, bool> wanted, string kind)
    {
        ArgumentNullException.ThrowIfNull(labels);
        ArgumentNullException.ThrowIfNull(wanted);
        var current = CurrentPackage(directory);
        var selected = new List<ProjectTarget>();
        if (labels.Count == 0)
        {
            if (current is null)
            {
                throw new ProjectException("the current directory is in no package; name targets with labels such as //...");
            }

            AddPattern(selected, target => target.Label.Package == current, wanted);
            return selected;
        }

        foreach (var text in labels)
        {
            Selection selection;
            try
            {
                selection = Labels.Selection(text, current ?? PackageId.Root);
            }
            catch (LabelException error)
            {
                throw new ProjectException(error.Message, error);
            }

            if (selection is TargetLabel label)
            {
                var target = Named(label, wanted, kind);
                if (!selected.Contains(target))
                {
                    selected.Add(target);
                }
            }
            else if (selection is PackagePattern pattern)
            {
                bool Covers(PackageId package) => pattern.Covers(package) && !workspace.IgnoredPackages.Contains(package);
                if (!workspace.Packages.Any(Covers))
                {
                    throw new ProjectException($"{pattern} names no package");
                }

                AddPattern(selected, target => Covers(target.Label.Package), wanted);
            }
        }

        return selected;
    }

    /// <summary>The target <paramref name="label"/> names, which must be there, wanted and buildable for the platform.</summary>
    private ProjectTarget Named(TargetLabel label, Func<ProjectTarget, bool> wanted, string kind)
    {
        if (!workspace.Targets.TryGetValue(label, out var target))
        {
            var package = workspace.Packages.Contains(label.Package)
                ? $"its package has no target '{label.Name}'"
                : $"there is no package {label.Package}";
            throw new ProjectException($"{label} is not a target: {package}");
        }

        if (!wanted(target))
        {
            throw new ProjectException($"{label} is not {kind}");
        }

        return !LooksOnly && Incompatibility(target) is { } reason
            ? throw new ProjectException($"{label} does not build for {platform.Name()}: {reason}")
            : target;
    }

    /// <summary>Why <paramref name="target"/> does not build for the platform, or null when it does.</summary>
    public string? Incompatibility(ProjectTarget target) => Incompatibility(target, platform);

    /// <summary>
    /// Why <paramref name="target"/> does not build for <paramref name="on"/>, or null when it does. What it depends on
    /// is looked at for the platform the dependency's transition puts it on.
    /// </summary>
    public string? Incompatibility(ProjectTarget target, Platform on)
    {
        if (_incompatible.TryGetValue((target, on), out var known))
        {
            return known;
        }

        string? reason = null;
        if (!target.BuildsFor(on))
        {
            reason = $"its TargetConstraints are {string.Join(", ", target.Constraints.Select(TargetConstraints.Describe))}" +
                (target.Family == Family.ObjectiveC && target.Settings.TargetConstraints.Count == 0
                    ? " (the default of Objective-C targets)"
                    : "");
        }
        else
        {
            var dependencies = target.DependencyEdges
                .Select(edge => (edge.Target, On: workspace.ResolveTransition(edge.Transition, on, default, target.Place).Platform))
                .Concat(target.ZigImports.Values.Select(imported => (Target: imported, On: on)));
            foreach (var (dependency, its) in dependencies)
            {
                if (Incompatibility(dependency, its) is not null)
                {
                    reason = $"it depends on {dependency.Label}, which does not" + (its == on ? "" : $" build for {its.Name()}");
                    break;
                }
            }
        }

        _incompatible[(target, on)] = reason;
        return reason;
    }

    private void AddPattern(List<ProjectTarget> selected, Func<ProjectTarget, bool> covered, Func<ProjectTarget, bool> wanted)
    {
        foreach (var target in workspace.Targets.Values.Where(covered).OrderBy(t => t.Label.ToString(), StringComparer.Ordinal))
        {
            if ((target.IsManual && !LooksOnly) || !wanted(target) || selected.Contains(target))
            {
                continue;
            }

            if (!LooksOnly && Incompatibility(target) is not null)
            {
                Skipped++;
                continue;
            }

            selected.Add(target);
        }
    }

    private PackageId? CurrentPackage(string directory)
    {
        var relative = FileSets.ToRoot(System.IO.Path.GetFullPath(directory), workspace.Main.Root);
        var path = relative == "." ? "" : relative;
        while (true)
        {
            var id = new PackageId(null, path);
            if (workspace.Packages.Contains(id))
            {
                return id;
            }

            if (path.Length == 0)
            {
                return null;
            }

            var slash = path.LastIndexOf('/');
            path = slash < 0 ? "" : path[..slash];
        }
    }
}

// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Canonique.Tazel.CadreCeleste;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.PluginApi.Steps;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Driver;

/// <summary>
/// Hashes what a plan is made from, for its <c>planinput</c> node in Cadre Celeste. The settings a target has after its
/// project file ran are hashed, not only the file: the same BUILD.csx gives other settings to another mode, platform or
/// build setting, and the slices of a matrix build share one graph.
/// </summary>
internal static class PlanInputs
{
    // The values project files make. Only these are read property by property; see Append for everything else.
    private static readonly HashSet<Assembly> KnownAssemblies = [typeof(TargetSettings).Assembly, typeof(StepSettings).Assembly];

    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> PropertiesByType = new();

    private static readonly ConditionalWeakTable<object, string> Identities = [];

    /// <summary>Whether project files make values of the type of <paramref name="value"/>, which <see cref="PropertiesOf"/> can take apart.</summary>
    internal static bool IsKnown(object value) => KnownAssemblies.Contains(value.GetType().Assembly) && value is not Delegate;

    /// <summary>The public properties of <paramref name="type"/>, in the order of their names.</summary>
    internal static IReadOnlyList<PropertyInfo> PropertiesOf(Type type) => PropertiesByType.GetOrAdd(type, static known => known
        .GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(property => property.CanRead && property.GetIndexParameters().Length == 0)
        .OrderBy(property => property.Name, StringComparer.Ordinal)
        .ToArray());

    /// <summary>What every plan of <paramref name="planner"/> depends on: its options, environment and toolchains.</summary>
    public static string OfPlanner(Planner planner)
    {
        ArgumentNullException.ThrowIfNull(planner);
        var text = new StringBuilder();
        var options = planner.Options;
        Field(text, planner.Layout.ConfigurationName);
        Field(text, planner.Layout.Fingerprint);
        // The fingerprint takes the features as sets; their order is part of the plan.
        Append(text, options.FeaturesOn);
        Append(text, options.FeaturesOff);
        // Its fingerprint names the platform; what its CPU says to a compiler is part of the plan too.
        Append(text, options.Platform);
        Append(text, planner.ActionEnvironment);
        foreach (var toolchain in planner.Workspace.Registered)
        {
            Field(text, toolchain.Label.ToString());
            Append(text, toolchain.Family);
            Append(text, toolchain.Settings);
        }

        // The tools these names stand for now: one that is installed, removed or found earlier on PATH changes the plan.
        Append(text, planner.Toolchains.ToolsFound());

        // Its hash, not the text: every target of the planner takes it in.
        return ContentHash.FromString(text.ToString()).ToString();
    }

    /// <summary>
    /// The hash of what <paramref name="planner"/> plans <paramref name="target"/> from: <paramref name="ofPlanner"/>
    /// (<see cref="OfPlanner"/>), its settings, the files its patterns match now, and its dependencies by label.
    /// </summary>
    public static ContentHash Of(string ofPlanner, Planner planner, ProjectTarget target)
    {
        ArgumentNullException.ThrowIfNull(planner);
        ArgumentNullException.ThrowIfNull(target);
        var text = new StringBuilder();
        Field(text, ofPlanner);
        Field(text, target.Label.ToString());
        Append(text, target.Family);
        Append(text, target.Kind);
        Field(text, target.Place);
        Field(text, target.PackageDirectory);
        Field(text, target.Module.Root);
        Field(text, target.Module.Info.Version.ToString());
        AppendAccessedEnvironment(text, target.Module.Environment);
        Append(text, target.Constraints);
        Append(text, target.Settings);
        foreach (var files in planner.PlannedFiles(target))
        {
            Append(text, files);
        }

        foreach (var path in Planner.PlannedPaths(target))
        {
            var full = Path.Combine(target.PackageDirectory, path);
            Append(text, File.Exists(full) || Directory.Exists(full));
        }

        foreach (var edge in target.DependencyEdges)
        {
            Field(text, edge.Target.Label.ToString());
            Append(text, edge.Transition);
            if (edge.Transition.Kind != DependencyTransitionKind.None)
            {
                // The label of a platform can stand for another platform than before.
                var layout = planner.ResolveDependency(edge, target).Owner.Layout;
                Field(text, layout.ConfigurationName);
                Field(text, layout.Fingerprint);
            }
        }

        foreach (var (alias, module) in target.ZigImports.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            Field(text, alias);
            Field(text, module.Label.ToString());
        }

        return ContentHash.FromString(text.ToString());
    }

    private static void AppendAccessedEnvironment(StringBuilder text, Dsl.Environment.IEnvironmentValues? environment)
    {
        var settingsEnv = environment switch
        {
            Dsl.Settings.SettingsEnvironment direct => direct,
            Workspace.LayeredEnvironmentValues layered => layered.Settings,
            _ => null,
        };
        if (settingsEnv is not null && settingsEnv.AccessedValues.Count > 0)
        {
            foreach (var (key, value) in settingsEnv.AccessedValues.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                Field(text, $"env:{key}");
                Field(text, value ?? "<null>");
            }
        }
    }

    /// <summary>
    /// A name for <paramref name="value"/> itself, no two objects alike: for what cannot be compared by its content, such
    /// as the code of a step. It differs in every process, so it never makes anything look unchanged by mistake.
    /// </summary>
    public static string IdentityOf(object value) => Identities.GetValue(value, _ => Guid.NewGuid().ToString("N"));

    /// <summary>
    /// Writes <paramref name="value"/> to <paramref name="text"/> by its content: plain values, lists in order, maps by key,
    /// and the values project files make by their public properties. Anything else is written by <see cref="IdentityOf"/>:
    /// planning again is always right, and taking a plan of something unknown is not.
    /// </summary>
    internal static void Append(StringBuilder text, object? value) =>
        Append(text, value, new HashSet<object>(ReferenceEqualityComparer.Instance));

    private static void Append(StringBuilder text, object? value, HashSet<object> above)
    {
        switch (value)
        {
            case null:
                text.Append('~');
                break;
            case string word:
                Field(text, word);
                break;
            case bool or Enum:
                Field(text, value.ToString()!);
                break;
            case IFormattable plain when !KnownAssemblies.Contains(value.GetType().Assembly):
                Field(text, plain.ToString(null, CultureInfo.InvariantCulture));
                break;
            default:
                AppendObject(text, value, above);
                break;
        }
    }

    private static void AppendObject(StringBuilder text, object value, HashSet<object> above)
    {
        // A constraint setting names its default value, which names the setting.
        if (!value.GetType().IsValueType && !above.Add(value))
        {
            text.Append('^');
            return;
        }

        switch (value)
        {
            case IDictionary map:
                AppendMap(text, map, above);
                break;
            case IEnumerable list:
                AppendList(text, list, above);
                break;
            case var known when IsKnown(known):
                AppendProperties(text, known, above);
                break;
            default:
                Field(text, IdentityOf(value));
                break;
        }

        above.Remove(value);
    }

    private static void AppendMap(StringBuilder text, IDictionary map, HashSet<object> above)
    {
        var entries = new List<(string Key, object? Value)>(map.Count);
        foreach (DictionaryEntry entry in map)
        {
            var key = new StringBuilder();
            Append(key, entry.Key, above);
            entries.Add((key.ToString(), entry.Value));
        }

        text.Append('{').Append(entries.Count).Append('}');
        foreach (var (key, entryValue) in entries.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            text.Append(key);
            Append(text, entryValue, above);
        }
    }

    private static void AppendList(StringBuilder text, IEnumerable list, HashSet<object> above)
    {
        var items = list.Cast<object?>().ToList();
        text.Append('[').Append(items.Count).Append(']');
        foreach (var item in items)
        {
            Append(text, item, above);
        }
    }

    private static void AppendProperties(StringBuilder text, object value, HashSet<object> above)
    {
        var type = value.GetType();
        var properties = PropertiesOf(type);
        Field(text, type.FullName!);
        text.Append('(').Append(properties.Count).Append(')');
        foreach (var property in properties)
        {
            Append(text, property.GetValue(value), above);
        }
    }

    // Length-prefixed, so no two different values are written alike.
    private static void Field(StringBuilder text, string value) => text.Append(value.Length).Append(':').Append(value);
}

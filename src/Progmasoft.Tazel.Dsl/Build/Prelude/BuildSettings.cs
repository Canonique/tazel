// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Progmasoft.Tazel.Dsl.Build.Prelude;

/// <summary>An invalid command-line value or unknown label for a build setting; maps to CLI error E0100 (exit 2).</summary>
public sealed class BuildSettingCliException : Exception
{
    /// <summary>A CLI build-setting error.</summary>
    public BuildSettingCliException(string message)
        : base(message)
    {
    }

    /// <summary>Nothing to say.</summary>
    public BuildSettingCliException()
    {
    }

    /// <summary>A CLI build-setting error with cause.</summary>
    public BuildSettingCliException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>A handle to a declared build setting; keeping it is optional.</summary>
/// <typeparam name="T">The typed value of the setting.</typeparam>
public sealed class SettingHandle<T>
{
    internal SettingHandle(string label) => Label = label;

    /// <summary>The canonical label of the setting.</summary>
    public string Label { get; }
}

/// <summary>The value kinds a build setting may have in 0.8.0.</summary>
internal enum BuildSettingKind
{
    Bool,
    String,
    Int,
    StringList,
    IntList,
}

/// <summary>One command-line build-setting argument before validation against declared settings.</summary>
internal sealed record BuildSettingOverride(string Label, string? RawValue, bool IsNegated, string Written);

/// <summary>A build setting declared by a <c>BUILD.csx</c>, together with its effective value for the current build.</summary>
internal sealed record DeclaredBuildSetting(
    string Label,
    BuildSettingKind Kind,
    object DefaultValue,
    object EffectiveValue,
    bool IsNonDefault,
    string Place,
    IReadOnlyList<string>? Allowed = null,
    int? Min = null,
    int? Max = null);

/// <summary>Declares typed build settings in a <c>BUILD.csx</c>.</summary>
public static class Setting
{
    /// <summary>Declares a boolean build setting.</summary>
    public static SettingHandle<bool> Bool(
        string name, bool defaultValue, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        Register<bool>(name, BuildSettingKind.Bool, defaultValue, null, null, null, line);

    /// <summary>Declares a string build setting with an optional list of allowed values.</summary>
    public static SettingHandle<string> String(
        string name, string defaultValue, IReadOnlyList<string>? allowed = null,
        [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        ArgumentNullException.ThrowIfNull(defaultValue);
        return Register<string>(name, BuildSettingKind.String, defaultValue, allowed, null, null, line);
    }

    /// <summary>Declares an integer build setting with optional inclusive bounds.</summary>
    public static SettingHandle<int> Int(
        string name, int defaultValue, int? min = null, int? max = null,
        [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        Register<int>(name, BuildSettingKind.Int, defaultValue, null, min, max, line);

    /// <summary>Declares a list build setting; <typeparamref name="T"/> must be <c>string</c> or <c>int</c>.</summary>
    public static SettingHandle<List<T>> List<T>(
        string name, IReadOnlyList<T> defaultValue, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        ArgumentNullException.ThrowIfNull(defaultValue);
        var scope = Declarations.Current;
        BuildSettingKind kind;
        object storedDefault;
        if (typeof(T) == typeof(string))
        {
            kind = BuildSettingKind.StringList;
            var items = new List<string>(defaultValue.Count);
            foreach (var item in defaultValue)
            {
                items.Add(item as string ?? throw new DslException($"{scope.Place(line)}: setting '{name}' list default contains null"));
            }

            storedDefault = items;
        }
        else if (typeof(T) == typeof(int))
        {
            kind = BuildSettingKind.IntList;
            var items = new List<int>(defaultValue.Count);
            foreach (var item in defaultValue)
            {
                items.Add((int)(object)item!);
            }

            storedDefault = items;
        }
        else
        {
            throw new DslException(
                $"{scope.Place(line)}: Setting.List<{typeof(T).Name}> is not supported; use Setting.List<string> or Setting.List<int>");
        }

        return Register<List<T>>(name, kind, storedDefault, null, null, null, line);
    }

    private static SettingHandle<T> Register<T>(
        string name, BuildSettingKind kind, object defaultValue, IReadOnlyList<string>? allowed, int? min, int? max, int line)
    {
        var scope = Declarations.Current;
        var place = scope.Place(line);
        BuildSettingsRegistry.CheckSettingName(name, place);
        var canonical = scope.CanonicalLabelOf(name);
        scope.ClaimSetting(name, line);
        BuildSettingsRegistry.ValidateDefault(canonical, kind, defaultValue, allowed, min, max, place);
        var registry = BuildSettingsRegistry.Current;
        registry.Declare(canonical, kind, defaultValue, allowed, min, max, place);
        return new SettingHandle<T>(canonical);
    }
}

/// <summary>
/// Thread-safe per-build registry of declared build settings and CLI overrides.
/// </summary>
internal sealed partial class BuildSettingsRegistry
{
    private static readonly System.Threading.AsyncLocal<BuildSettingsRegistry?> CurrentRegistry = new();

    private readonly ConcurrentDictionary<string, DeclaredBuildSetting> _declared = new(StringComparer.Ordinal);
    private readonly IReadOnlyList<BuildSettingOverride> _overrides;
    private readonly Func<string, bool>? _ensurePackageLoaded;
    private readonly IReadOnlyDictionary<string, string>? _preResolvedWire;

    public BuildSettingsRegistry(
        IReadOnlyList<BuildSettingOverride>? overrides = null,
        Func<string, bool>? ensurePackageLoaded = null,
        IReadOnlyDictionary<string, string>? preResolvedWire = null)
    {
        _overrides = overrides ?? [];
        _ensurePackageLoaded = ensurePackageLoaded;
        _preResolvedWire = preResolvedWire;
    }

    /// <summary>An empty registry with no CLI overrides.</summary>
    public static BuildSettingsRegistry Empty { get; } = new();

    /// <summary>The registry active for the current async evaluation flow.</summary>
    public static BuildSettingsRegistry Current =>
        CurrentRegistry.Value ?? throw new DslException("build settings are declared and read in a BUILD.csx");

    /// <summary>Activates this registry for the current async evaluation flow.</summary>
    public IDisposable Enter()
    {
        var previous = CurrentRegistry.Value;
        CurrentRegistry.Value = this;
        return new Restore(() => CurrentRegistry.Value = previous);
    }

    /// <summary>The CLI overrides passed on the command line.</summary>
    public IReadOnlyList<BuildSettingOverride> Overrides => _overrides;

    /// <summary>All declared settings, keyed by canonical label.</summary>
    public IReadOnlyDictionary<string, DeclaredBuildSetting> Declared => _declared;

    /// <summary>Validates a setting name against <c>[A-Za-z0-9_.-]+</c>.</summary>
    public static void CheckSettingName(string name, string place)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (!SettingNamePattern().IsMatch(name))
        {
            throw new DslException($"{place}: the build setting name '{name}' must match [A-Za-z0-9_.-]+");
        }
    }

    /// <summary>Validates a setting name without throwing, for CLI syntax checks.</summary>
    public static bool IsValidSettingName(string name) => !string.IsNullOrEmpty(name) && SettingNamePattern().IsMatch(name);

    /// <summary>Validates that a declaration's default value satisfies its own constraints.</summary>
    public static void ValidateDefault(
        string label, BuildSettingKind kind, object defaultValue, IReadOnlyList<string>? allowed, int? min, int? max, string place)
    {
        switch (kind)
        {
            case BuildSettingKind.String when allowed is not null:
                if (allowed.Count == 0)
                {
                    throw new DslException($"{place}: setting '{label}' has an empty allowed list");
                }

                if (!allowed.Contains((string)defaultValue, StringComparer.Ordinal))
                {
                    throw new DslException(
                        $"{place}: setting '{label}' default '{defaultValue}' is not in allowed values ({string.Join(", ", allowed)})");
                }

                break;

            case BuildSettingKind.Int:
                if (min.HasValue && max.HasValue && min.Value > max.Value)
                {
                    throw new DslException($"{place}: setting '{label}' has min ({min.Value}) greater than max ({max.Value})");
                }

                var value = (int)defaultValue;
                if (min.HasValue && value < min.Value)
                {
                    throw new DslException($"{place}: setting '{label}' default {value} is below min {min.Value}");
                }

                if (max.HasValue && value > max.Value)
                {
                    throw new DslException($"{place}: setting '{label}' default {value} is above max {max.Value}");
                }

                break;
        }
    }

    /// <summary>Registers a setting declaration and applies any matching CLI overrides immediately.</summary>
    public DeclaredBuildSetting Declare(
        string canonicalLabel, BuildSettingKind kind, object defaultValue,
        IReadOnlyList<string>? allowed, int? min, int? max, string place)
    {
        var matching = _overrides.Where(o => string.Equals(o.Label, canonicalLabel, StringComparison.Ordinal)).ToList();
        if (matching.Count == 0 && _preResolvedWire is not null && _preResolvedWire.TryGetValue(canonicalLabel, out var wireValue))
        {
            matching.Add(new BuildSettingOverride(canonicalLabel, wireValue, false, $"--{canonicalLabel}={wireValue}"));
        }

        var (effective, nonDefault) = EvaluateEffective(canonicalLabel, kind, defaultValue, allowed, min, max, place, matching);
        var entry = new DeclaredBuildSetting(canonicalLabel, kind, defaultValue, effective, nonDefault, place, allowed, min, max);
        if (!_declared.TryAdd(canonicalLabel, entry))
        {
            var first = _declared[canonicalLabel];
            throw new DslException($"{place}: build setting '{canonicalLabel}' is declared twice (first at {first.Place})");
        }

        return entry;
    }

    /// <summary>Merges a setting declared inside a worker process into this registry.</summary>
    public void MergeFromWorker(DeclaredBuildSetting setting)
    {
        if (!_declared.TryAdd(setting.Label, setting))
        {
            var first = _declared[setting.Label];
            if (first.Place != setting.Place)
            {
                throw new DslException($"{setting.Place}: build setting '{setting.Label}' is declared twice (first at {first.Place})");
            }
        }
    }

    /// <summary>Reads a typed build setting by relative or absolute label.</summary>
    public T Get<T>(string label)
    {
        ArgumentNullException.ThrowIfNull(label);
        var scope = Declarations.Current;
        var canonical = ResolveLabel(label, scope.PackagePath, scope.Repository, scope.File);
        if (!_declared.TryGetValue(canonical, out var setting))
        {
            if (_preResolvedWire is not null && _preResolvedWire.TryGetValue(canonical, out var wireValue))
            {
                return DecodeWire<T>(canonical, wireValue);
            }

            if (_ensurePackageLoaded is not null && _ensurePackageLoaded(canonical))
            {
                _declared.TryGetValue(canonical, out setting);
            }
        }

        if (setting is null)
        {
            var near = Nearest(canonical, _declared.Keys);
            throw new DslException(
                $"{scope.File}: '{label}' ({canonical}) is not a declared build setting{(near is null ? "" : $"; did you mean '{near}'?")}");
        }

        return CastValue<T>(setting, scope.File);
    }

    /// <summary>Checks after all packages load that every CLI override targeted a declared setting.</summary>
    public void ValidateAllOverrides()
    {
        foreach (var entry in _overrides)
        {
            if (!_declared.ContainsKey(entry.Label))
            {
                var near = Nearest(entry.Label, _declared.Keys);
                throw new BuildSettingCliException(
                    $"'{entry.Written}' does not name a build setting of any loaded module{(near is null ? "" : $"; did you mean --{near}?")}");
            }
        }
    }

    /// <summary>
    /// Non-default effective values sorted by canonical label as <c>label=value</c>, for configuration fingerprints,
    /// script cache keys, <c>cquery</c>, <c>log what-ran</c>, and <c>trace</c>.
    /// </summary>
    public IReadOnlyList<string> NonDefaultWireEntries() =>
        _declared.Values
            .Where(s => s.IsNonDefault)
            .OrderBy(s => s.Label, StringComparer.Ordinal)
            .Select(s => $"{s.Label}={FormatValue(s.Kind, s.EffectiveValue)}")
            .ToList();

    /// <summary>All effective values sorted by canonical label as <c>label=value</c>, for <c>tazel-plugin-host</c>.</summary>
    public IReadOnlyList<string> AllWireEntries()
    {
        var map = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in _overrides)
        {
            var val = item.IsNegated ? "false" : item.RawValue ?? "true";
            map[item.Label] = val;
        }

        foreach (var setting in _declared.Values)
        {
            map[setting.Label] = FormatValue(setting.Kind, setting.EffectiveValue);
        }

        return map.Select(pair => $"{pair.Key}={pair.Value}").ToList();
    }

    /// <summary>Parses <c>label=value</c> wire entries into a lookup dictionary for <c>tazel-plugin-host</c>.</summary>
    public static IReadOnlyDictionary<string, string> ParseWireEntries(IReadOnlyList<string>? entries)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (entries is null)
        {
            return map;
        }

        foreach (var entry in entries)
        {
            var eq = entry.IndexOf('=');
            if (eq > 0)
            {
                map[entry[..eq]] = entry[(eq + 1)..];
            }
        }

        return map;
    }

    /// <summary>Canonicalizes a relative or absolute setting label against the current package and repository.</summary>
    public static string ResolveLabel(string label, string currentPackage, string? currentRepository, string shownFile)
    {
        if (label.StartsWith(':'))
        {
            var name = label[1..];
            CheckSettingName(name, shownFile);
            var local = currentPackage.Length == 0 ? $"//:{name}" : $"//{currentPackage}:{name}";
            return currentRepository is null ? local : $"@{currentRepository}{local}";
        }

        if (label.StartsWith("//", StringComparison.Ordinal))
        {
            ValidateAbsoluteBody(label[2..], label, shownFile);
            return currentRepository is null ? label : $"@{currentRepository}{label}";
        }

        if (label.StartsWith('@'))
        {
            var slash = label.IndexOf("//", StringComparison.Ordinal);
            if (slash <= 1)
            {
                throw new DslException($"{shownFile}: '{label}' is not a valid setting label");
            }

            ValidateAbsoluteBody(label[(slash + 2)..], label, shownFile);
            return label;
        }

        throw new DslException($"{shownFile}: '{label}' is not a valid setting label; use :name, //pkg:name, or @dep//pkg:name");
    }

    private static void ValidateAbsoluteBody(string body, string full, string place)
    {
        var colon = body.IndexOf(':');
        if (colon < 0)
        {
            throw new DslException($"{place}: '{full}' is missing ':name'");
        }

        var name = body[(colon + 1)..];
        CheckSettingName(name, place);
    }

    private static (object Value, bool NonDefault) EvaluateEffective(
        string label, BuildSettingKind kind, object defaultValue, IReadOnlyList<string>? allowed,
        int? min, int? max, string place, List<BuildSettingOverride> matching)
    {
        if (matching.Count == 0)
        {
            return (CloneValue(kind, defaultValue), false);
        }

        switch (kind)
        {
            case BuildSettingKind.Bool:
            {
                var value = (bool)defaultValue;
                foreach (var item in matching)
                {
                    if (item.IsNegated)
                    {
                        value = false;
                    }
                    else if (item.RawValue is null)
                    {
                        value = true;
                    }
                    else
                    {
                        value = ParseBool(item.RawValue, label, place, item.Written);
                    }
                }

                return (value, value != (bool)defaultValue);
            }

            case BuildSettingKind.String:
            {
                var value = (string)defaultValue;
                foreach (var item in matching)
                {
                    RejectBoolOnlyForms(item, label, kind, place);
                    var candidate = item.RawValue!;
                    if (allowed is not null && !allowed.Contains(candidate, StringComparer.Ordinal))
                    {
                        throw new BuildSettingCliException(
                            $"'{item.Written}' for setting {label} ({place}): '{candidate}' is not allowed; expected one of {string.Join(", ", allowed)}");
                    }

                    value = candidate;
                }

                return (value, !string.Equals(value, (string)defaultValue, StringComparison.Ordinal));
            }

            case BuildSettingKind.Int:
            {
                var value = (int)defaultValue;
                foreach (var item in matching)
                {
                    RejectBoolOnlyForms(item, label, kind, place);
                    if (!int.TryParse(item.RawValue, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed))
                    {
                        throw new BuildSettingCliException(
                            $"'{item.Written}' for setting {label} ({place}): '{item.RawValue}' is not an integer");
                    }

                    if (min.HasValue && parsed < min.Value)
                    {
                        throw new BuildSettingCliException(
                            $"'{item.Written}' for setting {label} ({place}): {parsed} is below min {min.Value}");
                    }

                    if (max.HasValue && parsed > max.Value)
                    {
                        throw new BuildSettingCliException(
                            $"'{item.Written}' for setting {label} ({place}): {parsed} is above max {max.Value}");
                    }

                    value = parsed;
                }

                return (value, value != (int)defaultValue);
            }

            case BuildSettingKind.StringList:
            {
                var value = new List<string>();
                foreach (var item in matching)
                {
                    RejectBoolOnlyForms(item, label, kind, place);
                    value.AddRange(SplitEscapedList(item.RawValue!));
                }

                var def = (List<string>)defaultValue;
                return (value, !value.SequenceEqual(def, StringComparer.Ordinal));
            }

            default:
            {
                var value = new List<int>();
                foreach (var item in matching)
                {
                    RejectBoolOnlyForms(item, label, kind, place);
                    foreach (var part in SplitEscapedList(item.RawValue!))
                    {
                        if (!int.TryParse(part, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed))
                        {
                            throw new BuildSettingCliException(
                                $"'{item.Written}' for setting {label} ({place}): '{part}' is not an integer");
                        }

                        value.Add(parsed);
                    }
                }

                var def = (List<int>)defaultValue;
                return (value, !value.SequenceEqual(def));
            }
        }
    }

    private static void RejectBoolOnlyForms(BuildSettingOverride item, string label, BuildSettingKind kind, string place)
    {
        if (item.IsNegated)
        {
            throw new BuildSettingCliException(
                $"'{item.Written}' for setting {label} ({place}): --no is valid only for Bool settings, not {KindName(kind)}");
        }

        if (item.RawValue is null)
        {
            throw new BuildSettingCliException(
                $"'{item.Written}' for setting {label} ({place}): missing value for {KindName(kind)} setting; pass ={KindName(kind)} or :{KindName(kind)}");
        }
    }

    private static bool ParseBool(string raw, string label, string place, string written) => raw switch
    {
        "true" or "1" => true,
        "false" or "0" => false,
        _ => throw new BuildSettingCliException(
            $"'{written}' for setting {label} ({place}): expected true, false, 1, or 0, not '{raw}'"),
    };

    private static T CastValue<T>(DeclaredBuildSetting setting, string shownFile)
    {
        var ok = setting.Kind switch
        {
            BuildSettingKind.Bool => typeof(T) == typeof(bool),
            BuildSettingKind.String => typeof(T) == typeof(string),
            BuildSettingKind.Int => typeof(T) == typeof(int),
            BuildSettingKind.StringList => typeof(T) == typeof(List<string>),
            BuildSettingKind.IntList => typeof(T) == typeof(List<int>),
            _ => false,
        };
        if (!ok)
        {
            throw new DslException(
                $"{shownFile}: Build.Get<{typeof(T).Name}>(\"{setting.Label}\") does not match setting kind {KindName(setting.Kind)} (declared at {setting.Place})");
        }

        return (T)CloneValue(setting.Kind, setting.EffectiveValue);
    }

    private static T DecodeWire<T>(string label, string wire)
    {
        if (typeof(T) == typeof(bool) && wire is "true" or "false")
        {
            return (T)(object)(wire == "true");
        }

        if (typeof(T) == typeof(string))
        {
            return (T)(object)wire;
        }

        if (typeof(T) == typeof(int) && int.TryParse(wire, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed))
        {
            return (T)(object)parsed;
        }

        if (typeof(T) == typeof(List<string>))
        {
            return (T)(object)(wire.Length == 0 ? new List<string>() : SplitEscapedList(wire).ToList());
        }

        if (typeof(T) == typeof(List<int>))
        {
            var list = new List<int>();
            if (wire.Length > 0)
            {
                foreach (var item in SplitEscapedList(wire))
                {
                    if (!int.TryParse(item, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n))
                    {
                        throw new DslException($"build setting '{label}' wire value '{wire}' is not List<int>");
                    }

                    list.Add(n);
                }
            }

            return (T)(object)list;
        }

        throw new DslException($"build setting '{label}' cannot be read as {typeof(T).Name}");
    }

    private static object CloneValue(BuildSettingKind kind, object value) => kind switch
    {
        BuildSettingKind.StringList => new List<string>((List<string>)value),
        BuildSettingKind.IntList => new List<int>((List<int>)value),
        _ => value,
    };

    private static string KindName(BuildSettingKind kind) => kind switch
    {
        BuildSettingKind.Bool => "Bool",
        BuildSettingKind.String => "String",
        BuildSettingKind.Int => "Int",
        BuildSettingKind.StringList => "List<string>",
        BuildSettingKind.IntList => "List<int>",
        _ => kind.ToString(),
    };

    /// <summary>Formats a setting value deterministically for fingerprints and wire messages.</summary>
    public static string FormatValue(BuildSettingKind kind, object value) => kind switch
    {
        BuildSettingKind.Bool => (bool)value ? "true" : "false",
        BuildSettingKind.String => (string)value,
        BuildSettingKind.Int => ((int)value).ToString(CultureInfo.InvariantCulture),
        BuildSettingKind.StringList => string.Join(',', ((List<string>)value).Select(EscapeListItem)),
        BuildSettingKind.IntList => string.Join(',', ((List<int>)value).Select(n => n.ToString(CultureInfo.InvariantCulture))),
        _ => $"{value}",
    };

    private static string EscapeListItem(string item) => item.Replace("\\", "\\\\", StringComparison.Ordinal).Replace(",", "\\,", StringComparison.Ordinal);

    /// <summary>Splits a comma-separated list where <c>\,</c> is a literal comma.</summary>
    public static IReadOnlyList<string> SplitEscapedList(string text)
    {
        if (text.Length == 0)
        {
            return [];
        }

        var items = new List<string>();
        var current = new StringBuilder();
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] == '\\' && i + 1 < text.Length && text[i + 1] is ',' or '\\')
            {
                current.Append(text[i + 1]);
                i += 2;
                continue;
            }

            if (text[i] == ',')
            {
                items.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(text[i]);
            }

            i++;
        }

        items.Add(current.ToString());
        return items;
    }

    private static string? Nearest(string given, IEnumerable<string> candidates)
    {
        string? best = null;
        var bestDistance = int.MaxValue;
        foreach (var candidate in candidates)
        {
            var distance = Levenshtein(given, candidate);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = candidate;
            }
        }

        return best is not null && bestDistance <= Math.Max(3, given.Length / 2) ? best : null;
    }

    private static int Levenshtein(string a, string b)
    {
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
        {
            previous[j] = j;
        }

        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return previous[b.Length];
    }

    [GeneratedRegex("^[A-Za-z0-9_.-]+$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex SettingNamePattern();

    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }
}

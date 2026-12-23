// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;

namespace Canonique.Tazel.Dsl;

/// <summary>What a project file wrote wrong, with the line it wrote it on.</summary>
public sealed class DslException : Exception
{
    /// <summary>A problem without a place.</summary>
    public DslException(string message)
        : base(message)
    {
    }

    /// <summary>A problem and its cause.</summary>
    public DslException(string message, Exception inner)
        : base(message, inner)
    {
    }

    /// <summary>Nothing to say.</summary>
    public DslException()
    {
    }
}

/// <summary>The languages a target is written in.</summary>
internal enum Family
{
    CC,
    ObjectiveC,
    Zig,

    /// <summary>A build step a plugin adds.</summary>
    Plugin,
}

/// <summary>What a target makes.</summary>
internal enum TargetKind
{
    StaticLibrary,
    SharedLibrary,
    Executable,
    Test,
    Module,

    /// <summary>A build step of a plugin.</summary>
    Step,
}

/// <summary>A target as a project file declared it, before anything is checked against other files.</summary>
internal sealed record TargetDeclaration(
    Family Family, TargetKind Kind, string Name, string Label, object Settings, string File, int Line);

/// <summary>A toolchain as a project file declared it.</summary>
internal sealed record ToolchainDeclaration(
    Family Family, string Name, string Label, object Settings, string File, int Line);

/// <summary>
/// A platform, CPU, constraint setting or constraint value as a project file declared it; <paramref name="Value"/> is
/// the object its declaration returned.
/// </summary>
internal sealed record DefinitionDeclaration(string Name, object Value, string File, int Line);

/// <summary>A build setting as a project file declared it: what it wrote, not its value in this build.</summary>
internal sealed record SettingDeclaration(
    string Name, BuildSettingKind Kind, object Default, IReadOnlyList<string>? Allowed, int? Min, int? Max, int Line);

/// <summary>What one project file declares while it runs.</summary>
/// <param name="packagePath">The path of its package below the module root.</param>
/// <param name="file">How messages name the file.</param>
/// <param name="repository">The repository of its module; null for the main module.</param>
internal sealed class DeclarationScope(string packagePath, string file, string? repository = null)
{
    private readonly HashSet<string> _names = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _places = new(StringComparer.Ordinal);

    public string PackagePath { get; } = packagePath;

    public string File { get; } = file;

    public string? Repository { get; } = repository;

    public List<TargetDeclaration> Targets { get; } = [];

    public List<ToolchainDeclaration> Toolchains { get; } = [];

    /// <summary>The platforms, CPUs and constraints the file declares, in order.</summary>
    public List<DefinitionDeclaration> Definitions { get; } = [];

    /// <summary>The build settings the file declares, in order.</summary>
    public List<SettingDeclaration> Settings { get; } = [];

    public string LabelOf(string name) => PackagePath.Length == 0 ? $"//:{name}" : $"//{PackagePath}:{name}";

    /// <summary>The label of <paramref name="name"/> with the repository of its module, the same in every module.</summary>
    public string CanonicalLabelOf(string name) => Repository is null ? LabelOf(name) : $"@{Repository}{LabelOf(name)}";

    public string Claim(string name, int line)
    {
        Names.Check(name, "target name", Place(line));
        var place = Place(line);
        if (!_names.Add(name))
        {
            throw new DslException($"{place}: '{name}' is declared twice in this file (first at {_places[name]})");
        }

        _places[name] = place;
        return LabelOf(name);
    }

    public string ClaimSetting(string name, int line)
    {
        var place = Place(line);
        if (!_names.Add(name))
        {
            throw new DslException($"{place}: '{name}' is declared twice in this file (first at {_places[name]})");
        }

        _places[name] = place;
        return LabelOf(name);
    }

    public string Place(int line) => $"{File}:{line}";
}

/// <summary>Checks the names a project file gives.</summary>
internal static partial class Names
{
    public static void Check(string name, string what, string place)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (!Pattern().IsMatch(name))
        {
            throw new DslException(
                $"{place}: the {what} '{name}' must be letters, digits and _ + . -");
        }
    }

    [GeneratedRegex("^[A-Za-z0-9_+.-]+$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Pattern();
}

/// <summary>The project file that is running, for the declarations it makes.</summary>
internal static class Declarations
{
    private static readonly AsyncLocal<DeclarationScope?> CurrentScope = new();

    public static DeclarationScope Current =>
        CurrentScope.Value ?? throw new DslException("targets, toolchains, platforms and constraints are declared in a BUILD.csx");

    /// <summary>Makes <paramref name="scope"/> the file that is running until the result is disposed.</summary>
    public static IDisposable Enter(DeclarationScope scope)
    {
        var previous = CurrentScope.Value;
        CurrentScope.Value = scope;
        return new Restore(() => CurrentScope.Value = previous);
    }

    public static Target Declare(Family family, TargetKind kind, string name, object settings, string file, int line)
    {
        var scope = Current;
        if (settings is null)
        {
            throw new DslException($"{scope.Place(line)}: '{name}' needs its settings: new() {{ ... }}");
        }

        var label = scope.Claim(name, line);
        scope.Targets.Add(new TargetDeclaration(family, kind, name, label, settings, scope.File, line));
        return new Target(label);
    }

    public static void DeclareToolchain(Family family, string name, object settings, string file, int line)
    {
        var scope = Current;
        if (settings is null)
        {
            throw new DslException($"{scope.Place(line)}: the toolchain '{name}' needs its settings");
        }

        var label = scope.Claim(name, line);
        scope.Toolchains.Add(new ToolchainDeclaration(family, name, label, settings, scope.File, line));
    }

    /// <summary>
    /// Declares a platform, CPU or constraint named <paramref name="name"/> in the file that is running: claims the
    /// name and makes the value from its canonical label.
    /// </summary>
    public static T Define<T>(string name, int line, Func<string, T> make)
        where T : class
    {
        var scope = Current;
        scope.Claim(name, line);
        var value = make(scope.CanonicalLabelOf(name));
        scope.Definitions.Add(new DefinitionDeclaration(name, value, scope.File, line));
        return value;
    }

    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }
}

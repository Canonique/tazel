// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace Progmasoft.Tazel.Dsl.Common;

/// <summary>
/// What a target's <c>TargetConstraints</c> takes: a <see cref="Common.Platform"/>, a <see cref="ConstraintValue"/>
/// (such as <see cref="Os.Linux"/>), or the label of either, such as <c>"//platforms:cuda"</c>.
/// </summary>
public abstract class TargetConstraint
{
    private protected TargetConstraint()
    {
    }

    /// <summary>The label of a platform or of a constraint value, declared in a BUILD.csx.</summary>
    public static implicit operator TargetConstraint(string label) => FromLabel(label);

    /// <summary>The label of a platform or of a constraint value, declared in a BUILD.csx.</summary>
    public static TargetConstraint FromLabel(string label)
    {
        ArgumentNullException.ThrowIfNull(label);
        return new LabeledConstraint(label);
    }
}

/// <summary>A constraint named by its label, which the workspace finds once every BUILD.csx has run.</summary>
internal sealed class LabeledConstraint : TargetConstraint
{
    internal LabeledConstraint(string label) => Label = label;

    /// <summary>The label as written, such as <c>//platforms:cuda</c> or <c>:board</c>.</summary>
    public string Label { get; }

    /// <inheritdoc/>
    public override string ToString() => Label;
}

/// <summary>
/// A property platforms differ in, such as the operating system, and the values it takes. <c>os</c>, <c>cpu</c> and
/// <c>abi</c> are built in; <see cref="Constraint.Setting"/> declares others.
/// </summary>
public sealed class ConstraintSetting
{
    internal ConstraintSetting(string name, string? label, string? defaultValue)
    {
        Name = name;
        Label = label;
        Id = label ?? name;
        DefaultValue = defaultValue is null ? null : new ConstraintValue(this, defaultValue, null);
    }

    /// <summary>The name of the setting, such as <c>os</c> or <c>gpu</c>.</summary>
    public string Name { get; }

    /// <summary>The label of a declared setting, such as <c>//platforms:gpu</c>; null for a built-in one.</summary>
    public string? Label { get; }

    /// <summary>The value a platform has when it names none of this setting; null when there is none.</summary>
    public ConstraintValue? DefaultValue { get; }

    /// <summary>Whether the setting is one of Tazel's own: <c>os</c>, <c>cpu</c> or <c>abi</c>.</summary>
    public bool IsBuiltIn => Label is null;

    /// <summary>What identifies the setting: its name when it is built in, else its label with its repository.</summary>
    internal string Id { get; }

    /// <inheritdoc/>
    public override string ToString() => Label ?? Name;
}

/// <summary>
/// One value of a <see cref="ConstraintSetting"/>, such as <c>linux</c> of <c>os</c>. Two values are the same when
/// their settings and names are, whatever object holds them, so a platform keeps its identity across files.
/// </summary>
public class ConstraintValue : TargetConstraint, IEquatable<ConstraintValue>
{
    internal ConstraintValue(ConstraintSetting setting, string name, string? label)
    {
        Setting = setting;
        Name = name;
        Label = label;
    }

    /// <summary>The setting this is a value of.</summary>
    public ConstraintSetting Setting { get; }

    /// <summary>The name of the value, such as <c>linux</c> or <c>cuda</c>.</summary>
    public string Name { get; }

    /// <summary>The label of a declared value, such as <c>//platforms:cuda</c>; null for a built-in one.</summary>
    public string? Label { get; }

    /// <summary>What identifies the value within its setting: its name, or the label of a declared CPU.</summary>
    internal virtual string Id => Name;

    /// <summary>The value in the canonical form of a platform's identity: <c>setting=value</c>.</summary>
    internal string Canonical => $"{Setting.Id}={Id}";

    /// <summary>Whether the two are the same value.</summary>
    public static bool operator ==(ConstraintValue? left, ConstraintValue? right) =>
        left is null ? right is null : left.Equals(right);

    /// <summary>Whether the two are different values.</summary>
    public static bool operator !=(ConstraintValue? left, ConstraintValue? right) => !(left == right);

    /// <inheritdoc/>
    public bool Equals(ConstraintValue? other) =>
        other is not null && string.Equals(Canonical, other.Canonical, StringComparison.Ordinal);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => Equals(obj as ConstraintValue);

    /// <inheritdoc/>
    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Canonical);

    /// <inheritdoc/>
    public override string ToString() => $"{Setting.Name}={Name}";
}

/// <summary>Declares platform properties of a module's own and their values (BUILD.csx).</summary>
public static class Constraint
{
    /// <summary>The built-in setting of the operating system.</summary>
    internal static ConstraintSetting OsSetting { get; } = new("os", null, null);

    /// <summary>The built-in setting of the processor architecture.</summary>
    internal static ConstraintSetting CpuSetting { get; } = new("cpu", null, null);

    /// <summary>The built-in setting of the C library or C runtime.</summary>
    internal static ConstraintSetting AbiSetting { get; } = new("abi", null, null);

    /// <summary>
    /// Declares a platform property, such as <c>gpu</c>; its label is <c>//package:name</c>. A platform that names no
    /// value of it has <paramref name="defaultValue"/>, or none when that is null.
    /// </summary>
    public static ConstraintSetting Setting(
        string name, string? defaultValue = null, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        var scope = Declarations.Current;
        if (defaultValue is not null)
        {
            Names.Check(defaultValue, "constraint value name", scope.Place(line));
        }

        return Declarations.Define(name, line, label => new ConstraintSetting(name, label, defaultValue));
    }

    /// <summary>Declares a value of <paramref name="setting"/>; its label is <c>//package:name</c>.</summary>
    public static ConstraintValue Value(
        ConstraintSetting setting, string name, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        var scope = Declarations.Current;
        if (setting is null)
        {
            throw new DslException($"{scope.Place(line)}: the constraint value '{name}' needs its setting");
        }

        if (setting.IsBuiltIn)
        {
            throw new DslException(
                $"{scope.Place(line)}: the values of {setting.Name} are built in (Os.Linux, Abi.Musl and the like); " +
                "a CPU of its own is declared with Cpu.Define");
        }

        return Declarations.Define(name, line, label => new ConstraintValue(setting, name, label));
    }
}

/// <summary>The operating system of a platform, the built-in setting <c>os</c>.</summary>
public sealed class Os : ConstraintValue
{
    private Os(string name, OS kind)
        : base(Constraint.OsSetting, name, null) => Kind = kind;

    /// <summary>Linux.</summary>
    public static Os Linux { get; } = new("linux", OS.Linux);

    /// <summary>Windows.</summary>
    public static Os Windows { get; } = new("windows", OS.Windows);

    /// <summary>macOS.</summary>
    public static Os MacOS { get; } = new("macos", OS.MacOS);

    /// <summary>FreeBSD.</summary>
    public static Os FreeBSD { get; } = new("freebsd", OS.FreeBSD);

    /// <summary>OpenBSD.</summary>
    public static Os OpenBSD { get; } = new("openbsd", OS.OpenBSD);

    /// <summary>DragonFly BSD.</summary>
    public static Os DragonFlyBSD { get; } = new("dragonfly", OS.DragonFlyBSD);

    /// <summary>The operating system as conditions of a project file see it.</summary>
    public OS Kind { get; }
}

/// <summary>
/// The C library or C runtime of a platform, the built-in setting <c>abi</c>: glibc, musl, the Microsoft C runtime,
/// MinGW, or none in particular (the system's own, as on macOS and the BSDs).
/// </summary>
public sealed class Abi : ConstraintValue
{
    private Abi(string name)
        : base(Constraint.AbiSetting, name, null)
    {
    }

    /// <summary>The GNU C library, glibc.</summary>
    public static Abi Gnu { get; } = new("gnu");

    /// <summary>musl.</summary>
    public static Abi Musl { get; } = new("musl");

    /// <summary>The Microsoft C runtime.</summary>
    public static Abi Msvc { get; } = new("msvc");

    /// <summary>MinGW, the GNU toolchain for Windows.</summary>
    public static Abi Mingw { get; } = new("mingw");

    /// <summary>None in particular: the system's own C library.</summary>
    public static Abi None { get; } = new("none");

    /// <summary>The ABI a platform of <paramref name="os"/> has when it names none.</summary>
    internal static Abi DefaultFor(Os os) => os.Kind switch
    {
        OS.Linux => Gnu,
        OS.Windows => Msvc,
        _ => None,
    };
}

/// <summary>The byte order of a CPU.</summary>
public enum Endian
{
    /// <summary>The least significant byte first.</summary>
    Little,

    /// <summary>The most significant byte first.</summary>
    Big,
}

/// <summary>What a CPU architecture is, for <see cref="Cpu.Define"/>.</summary>
public sealed class CpuSettings
{
    /// <summary>The width of a pointer, in bits: 16, 32 or 64.</summary>
    public int PointerBits { get; init; } = 64;

    /// <summary>The byte order.</summary>
    public Endian Endian { get; init; } = Endian.Little;

    /// <summary>The architecture part of the target triples of clang and gcc, such as <c>riscv64</c>.</summary>
    public string? ClangTriple { get; init; }

    /// <summary>The architecture part of zig's <c>-target</c>, such as <c>riscv64</c>.</summary>
    public string? ZigTarget { get; init; }

    /// <summary>Flags every C-family compilation and link for this CPU takes, such as <c>-march=rv64gc</c>.</summary>
    public IReadOnlyList<string> CompilerOptions { get; init; } = [];
}

/// <summary>The processor architecture of a platform, the built-in setting <c>cpu</c>.</summary>
public sealed partial class Cpu : ConstraintValue
{
    private Cpu(string name, string? label, CpuSettings settings, Arch? arch)
        : base(Constraint.CpuSetting, name, label)
    {
        Settings = settings;
        Arch = arch;
    }

    /// <summary>x86-64.</summary>
    public static Cpu Amd64 { get; } =
        new("amd64", null, new() { PointerBits = 64, ClangTriple = "x86_64", ZigTarget = "x86_64" }, Common.Arch.X64);

    /// <summary>64-bit ARM.</summary>
    public static Cpu Aarch64 { get; } =
        new("aarch64", null, new() { PointerBits = 64, ClangTriple = "aarch64", ZigTarget = "aarch64" }, Common.Arch.Arm64);

    /// <summary>A declared CPU as another process wrote it (<see cref="PlatformWire"/>).</summary>
    internal static Cpu Rebuilt(string name, string label, CpuSettings settings) => new(name, label, settings, null);

    /// <summary>What the architecture is.</summary>
    public CpuSettings Settings { get; }

    /// <summary>The architecture as conditions of a project file see it; null for a CPU a module declares.</summary>
    public Arch? Arch { get; }

    /// <summary>Whether the CPU is one of Tazel's own.</summary>
    public bool IsBuiltIn => Label is null;

    /// <inheritdoc/>
    internal override string Id => Label ?? Name;

    /// <summary>Declares a CPU architecture of a module's own; its label is <c>//package:name</c>.</summary>
    public static Cpu Define(
        string name, CpuSettings settings, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        var scope = Declarations.Current;
        if (settings is null)
        {
            throw new DslException($"{scope.Place(line)}: the CPU '{name}' needs its settings: new() {{ ... }}");
        }

        if (name == Amd64.Name || name == Aarch64.Name)
        {
            throw new DslException($"{scope.Place(line)}: '{name}' is a built-in CPU: Cpu.{(name == Amd64.Name ? "Amd64" : "Aarch64")}");
        }

        if (settings.PointerBits is not (16 or 32 or 64))
        {
            throw new DslException($"{scope.Place(line)}: the CPU '{name}' has pointers of 16, 32 or 64 bits, not {settings.PointerBits}");
        }

        CheckTriple(settings.ClangTriple, "ClangTriple", name, scope.Place(line));
        CheckTriple(settings.ZigTarget, "ZigTarget", name, scope.Place(line));
        return Declarations.Define(name, line, label => new Cpu(name, label, settings, null));
    }

    private static void CheckTriple(string? text, string what, string name, string place)
    {
        if (text is not null && !TriplePart().IsMatch(text))
        {
            throw new DslException(
                $"{place}: the {what} of the CPU '{name}' is the architecture part of a triple, such as riscv64, not '{text}'");
        }
    }

    [GeneratedRegex("^[A-Za-z0-9_.]+$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex TriplePart();
}

/// <summary>Which platforms a target's <c>TargetConstraints</c> let it build for.</summary>
internal static class TargetConstraints
{
    /// <summary>
    /// Whether <paramref name="constraints"/>, with every label found, admit <paramref name="platform"/>: no constraint
    /// admits every platform; the platforms named are alternatives; values of one setting are alternatives, and values
    /// of different settings must all hold.
    /// </summary>
    public static bool Admit(IReadOnlyList<TargetConstraint> constraints, Platform platform)
    {
        ArgumentNullException.ThrowIfNull(constraints);
        ArgumentNullException.ThrowIfNull(platform);
        if (constraints.OfType<LabeledConstraint>().FirstOrDefault() is { } labeled)
        {
            throw new InvalidOperationException($"the label {labeled.Label} is not resolved");
        }

        var platforms = constraints.OfType<Platform>().ToList();
        if (platforms.Count > 0 && !platforms.Contains(platform))
        {
            return false;
        }

        return constraints.OfType<ConstraintValue>()
            .GroupBy(value => value.Setting.Id, StringComparer.Ordinal)
            .All(group => group.Any(platform.Has));
    }

    /// <summary>How messages name a constraint: a platform's name, a declared value's label, else <c>setting=value</c>.</summary>
    public static string Describe(TargetConstraint constraint) => constraint switch
    {
        Platform platform => platform.Name(),
        ConstraintValue { Label: { } label } => label,
        _ => constraint.ToString()!,
    };
}

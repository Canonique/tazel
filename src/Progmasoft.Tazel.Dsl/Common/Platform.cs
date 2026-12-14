// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

namespace Progmasoft.Tazel.Dsl.Common;

/// <summary>What a platform is, for <see cref="Platform.Define"/>.</summary>
public sealed class PlatformSettings
{
    /// <summary>The operating system; required.</summary>
    public Os? Os { get; init; }

    /// <summary>The CPU architecture, built in or declared with <see cref="Common.Cpu.Define"/>; required.</summary>
    public Cpu? Cpu { get; init; }

    /// <summary>The C library; default: that of the operating system's built-in platforms (gnu on Linux, msvc on Windows, else none).</summary>
    public Abi? Abi { get; init; }

    /// <summary>Values of settings declared with <see cref="Constraint.Setting"/>, at most one per setting.</summary>
    public IReadOnlyList<ConstraintValue> Constraints { get; init; } = [];

    /// <summary>Properties a remote executor reads to place the actions of this platform, such as a container image.</summary>
    public Dictionary<string, string> ExecProperties { get; init; } = new(StringComparer.Ordinal);
}

/// <summary>
/// A platform Tazel builds for: one value of each constraint setting, as in Bazel. Its identity is those values,
/// never its name, so two names for the same values are the same platform, in the cache too. The built-in platforms
/// follow their names on the command line (<c>--platform linux-amd64</c> is <see cref="LinuxAmd64"/>);
/// <see cref="Define"/> declares others in a BUILD.csx.
/// </summary>
public sealed class Platform : TargetConstraint, IEquatable<Platform>
{
    private Platform(string name, Os os, Cpu cpu, Abi abi, IReadOnlyList<ConstraintValue> constraints,
        IReadOnlyDictionary<string, string> execProperties, string? label)
    {
        DisplayName = name;
        Os = os;
        Cpu = cpu;
        Abi = abi;
        Constraints = constraints;
        ExecProperties = execProperties;
        Label = label;
        Identity = string.Join('\n', Values.Select(value => value.Canonical).Order(StringComparer.Ordinal));
    }

    private Platform(string name, Os os, Cpu cpu, Abi abi)
        : this(name, os, cpu, abi, [], new Dictionary<string, string>(StringComparer.Ordinal), null)
    {
    }

    /// <summary>A declared platform as another process wrote it (<see cref="PlatformWire"/>).</summary>
    internal static Platform Rebuilt(string name, Os os, Cpu cpu, Abi abi, IReadOnlyList<ConstraintValue> constraints,
        IReadOnlyDictionary<string, string> execProperties, string? label) =>
        new(name, os, cpu, abi, constraints.OrderBy(value => value.Canonical, StringComparer.Ordinal).ToList(), execProperties, label);

    /// <summary><c>linux-amd64</c>: Linux on x86-64 with glibc.</summary>
    public static Platform LinuxAmd64 { get; } = new("linux-amd64", Os.Linux, Cpu.Amd64, Abi.Gnu);

    /// <summary><c>linux-aarch64</c>: Linux on 64-bit ARM with glibc.</summary>
    public static Platform LinuxAarch64 { get; } = new("linux-aarch64", Os.Linux, Cpu.Aarch64, Abi.Gnu);

    /// <summary><c>windows-x64</c>: Windows on x86-64 with the Microsoft C runtime.</summary>
    public static Platform WindowsX64 { get; } = new("windows-x64", Os.Windows, Cpu.Amd64, Abi.Msvc);

    /// <summary><c>windows-arm64</c>: Windows on 64-bit ARM with the Microsoft C runtime.</summary>
    public static Platform WindowsArm64 { get; } = new("windows-arm64", Os.Windows, Cpu.Aarch64, Abi.Msvc);

    /// <summary><c>macos-x86_64</c>.</summary>
    public static Platform MacOSX86_64 { get; } = new("macos-x86_64", Os.MacOS, Cpu.Amd64, Abi.None);

    /// <summary><c>macos-arm64</c>.</summary>
    public static Platform MacOSArm64 { get; } = new("macos-arm64", Os.MacOS, Cpu.Aarch64, Abi.None);

    /// <summary><c>freebsd-amd64</c>.</summary>
    public static Platform FreeBSDAmd64 { get; } = new("freebsd-amd64", Os.FreeBSD, Cpu.Amd64, Abi.None);

    /// <summary><c>freebsd-aarch64</c>.</summary>
    public static Platform FreeBSDAarch64 { get; } = new("freebsd-aarch64", Os.FreeBSD, Cpu.Aarch64, Abi.None);

    /// <summary><c>openbsd-amd64</c>.</summary>
    public static Platform OpenBSDAmd64 { get; } = new("openbsd-amd64", Os.OpenBSD, Cpu.Amd64, Abi.None);

    /// <summary><c>openbsd-aarch64</c>.</summary>
    public static Platform OpenBSDAarch64 { get; } = new("openbsd-aarch64", Os.OpenBSD, Cpu.Aarch64, Abi.None);

    /// <summary><c>dragonfly-bsd-amd64</c>; DragonFly BSD runs on x86-64 only.</summary>
    public static Platform DragonFlyBSDAmd64 { get; } = new("dragonfly-bsd-amd64", Os.DragonFlyBSD, Cpu.Amd64, Abi.None);

    /// <summary><c>linux-musl-amd64</c>: Linux on x86-64 with musl.</summary>
    public static Platform LinuxMuslAmd64 { get; } = new("linux-musl-amd64", Os.Linux, Cpu.Amd64, Abi.Musl);

    /// <summary><c>linux-musl-aarch64</c>: Linux on 64-bit ARM with musl.</summary>
    public static Platform LinuxMuslAarch64 { get; } = new("linux-musl-aarch64", Os.Linux, Cpu.Aarch64, Abi.Musl);

    /// <summary><c>windows-gnu-x64</c>: Windows on x86-64 with MinGW.</summary>
    public static Platform WindowsGnuX64 { get; } = new("windows-gnu-x64", Os.Windows, Cpu.Amd64, Abi.Mingw);

    /// <summary><c>windows-gnu-arm64</c>: Windows on 64-bit ARM with MinGW.</summary>
    public static Platform WindowsGnuArm64 { get; } = new("windows-gnu-arm64", Os.Windows, Cpu.Aarch64, Abi.Mingw);

    /// <summary>The operating system.</summary>
    public Os Os { get; }

    /// <summary>The CPU architecture.</summary>
    public Cpu Cpu { get; }

    /// <summary>The C library.</summary>
    public Abi Abi { get; }

    /// <summary>The values of declared settings, without those equal to their setting's default, in a fixed order.</summary>
    public IReadOnlyList<ConstraintValue> Constraints { get; }

    /// <summary>Every constraint value of the platform: <see cref="Os"/>, <see cref="Cpu"/>, <see cref="Abi"/> and <see cref="Constraints"/>.</summary>
    public IReadOnlyList<ConstraintValue> Values => [Os, Cpu, Abi, .. Constraints];

    /// <summary>Properties a remote executor reads to place the actions of this platform; not part of its identity.</summary>
    public IReadOnlyDictionary<string, string> ExecProperties { get; }

    /// <summary>The label of a platform a BUILD.csx declared, such as <c>//platforms:board</c>; null for a built-in one.</summary>
    public string? Label { get; }

    /// <summary>Whether this is one of the built-in platforms, by its values.</summary>
    public bool IsBuiltIn => Platforms.BuiltIn.Contains(this);

    /// <summary>
    /// What identifies the platform: its constraint values as <c>setting=value</c>, sorted, one per line. A built-in
    /// setting is named by its name, a declared one by its label with its repository.
    /// </summary>
    public string Identity { get; }

    /// <summary>
    /// The name of the platform's output directories: a built-in platform's name for its values, else the operating
    /// system, CPU and ABI with the first eight hexadecimal digits of the SHA-256 of <see cref="Identity"/>.
    /// </summary>
    public string DirectoryName =>
        Platforms.BuiltIn.FirstOrDefault(Equals) is { } builtIn
            ? builtIn.DisplayName
            : $"{Os.Name}-{Cpu.Name}-{Abi.Name}-{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Identity)))[..8]}";

    /// <summary>The name messages give: the built-in name, or the label.</summary>
    internal string DisplayName { get; }

    /// <summary>
    /// Declares a platform of a module's own; its label is <c>//package:name</c>, which <c>--platform</c> takes, and
    /// MODULE.csx may give it a short name with <see cref="Platforms.Define"/>.
    /// </summary>
    public static Platform Define(
        string name, PlatformSettings settings, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        var scope = Declarations.Current;
        var place = scope.Place(line);
        if (settings is null)
        {
            throw new DslException($"{place}: the platform '{name}' needs its settings: new() {{ ... }}");
        }

        if (settings.Os is null || settings.Cpu is null)
        {
            throw new DslException($"{place}: the platform '{name}' needs its Os and its Cpu");
        }

        var constraints = Checked(name, settings, place);
        var execProperties = settings.ExecProperties is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(settings.ExecProperties, StringComparer.Ordinal);
        return Declarations.Define(name, line, label => new Platform(label, settings.Os, settings.Cpu,
            settings.Abi ?? Abi.DefaultFor(settings.Os), constraints, execProperties, label));
    }

    // The declared values of a platform, sorted and without defaults, once no setting has two.
    private static List<ConstraintValue> Checked(string name, PlatformSettings settings, string place)
    {
        var seen = new Dictionary<string, ConstraintValue>(StringComparer.Ordinal);
        foreach (var value in settings.Constraints ?? [])
        {
            if (value is null)
            {
                throw new DslException($"{place}: the Constraints of the platform '{name}' hold a null");
            }

            if (value.Setting.IsBuiltIn)
            {
                throw new DslException(
                    $"{place}: the platform '{name}' names {value} in Constraints; set Os, Cpu and Abi by their properties");
            }

            if (seen.TryGetValue(value.Setting.Id, out var other))
            {
                throw new DslException(
                    $"{place}: the platform '{name}' has two values of {value.Setting}: {other.Name} and {value.Name}");
            }

            seen[value.Setting.Id] = value;
        }

        return seen.Values.Where(value => value != value.Setting.DefaultValue)
            .OrderBy(value => value.Canonical, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Whether the platform has <paramref name="value"/>: its own value of the setting, or the setting's default when
    /// it names none.
    /// </summary>
    public bool Has(ConstraintValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var own = Values.FirstOrDefault(mine => string.Equals(mine.Setting.Id, value.Setting.Id, StringComparison.Ordinal));
        return own is null ? value == value.Setting.DefaultValue : own == value;
    }

    /// <summary>
    /// The first value of this platform that <paramref name="other"/> does not have, or null when every value holds
    /// for it, as a toolchain's platform must hold for the host or the target.
    /// </summary>
    public ConstraintValue? FirstMissingFrom(Platform other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Values.FirstOrDefault(value => !other.Has(value));
    }

    /// <summary>Whether the two platforms have the same values.</summary>
    public static bool operator ==(Platform? left, Platform? right) => left is null ? right is null : left.Equals(right);

    /// <summary>Whether the two platforms have different values.</summary>
    public static bool operator !=(Platform? left, Platform? right) => !(left == right);

    /// <inheritdoc/>
    public bool Equals(Platform? other) =>
        other is not null && string.Equals(Identity, other.Identity, StringComparison.Ordinal);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => Equals(obj as Platform);

    /// <inheritdoc/>
    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Identity);

    /// <inheritdoc/>
    public override string ToString() => DisplayName;
}

/// <summary>An operating system, as conditions in a project file see it.</summary>
public enum OS
{
    /// <summary>Linux.</summary>
    Linux,

    /// <summary>Windows.</summary>
    Windows,

    /// <summary>macOS.</summary>
    MacOS,

    /// <summary>FreeBSD.</summary>
    FreeBSD,

    /// <summary>OpenBSD.</summary>
    OpenBSD,

    /// <summary>DragonFly BSD.</summary>
    DragonFlyBSD,
}

/// <summary>A built-in processor architecture.</summary>
public enum Arch
{
    /// <summary>x86-64.</summary>
    X64,

    /// <summary>64-bit ARM.</summary>
    Arm64,
}

/// <summary>How a build compiles: for debugging, or optimized.</summary>
public enum BuildMode
{
    /// <summary>Not optimized, with debug information.</summary>
    Debug,

    /// <summary>Optimized, without assertions.</summary>
    Release,
}

/// <summary>The short names a module gives its platforms, for <c>--platform</c>: <c>platforms = Platforms.Define(...)</c>.</summary>
public sealed class PlatformNames
{
    internal PlatformNames(IReadOnlyList<(string Name, string Label)> entries) => Entries = entries;

    /// <summary>Each short name and the label of the platform it stands for, in order.</summary>
    public IReadOnlyList<(string Name, string Label)> Entries { get; }

    /// <summary>The label <paramref name="name"/> stands for, or null.</summary>
    public string? LabelOf(string name) =>
        Entries.FirstOrDefault(entry => string.Equals(entry.Name, name, StringComparison.Ordinal)).Label;
}

/// <summary>The built-in platforms: their names, systems and architectures.</summary>
public static class Platforms
{
    /// <summary>The built-in platforms, in the order of their names.</summary>
    public static IReadOnlyList<Platform> BuiltIn { get; } =
    [
        Platform.LinuxAmd64, Platform.LinuxAarch64, Platform.WindowsX64, Platform.WindowsArm64, Platform.MacOSX86_64,
        Platform.MacOSArm64, Platform.FreeBSDAmd64, Platform.FreeBSDAarch64, Platform.OpenBSDAmd64,
        Platform.OpenBSDAarch64, Platform.DragonFlyBSDAmd64, Platform.LinuxMuslAmd64, Platform.LinuxMuslAarch64,
        Platform.WindowsGnuX64, Platform.WindowsGnuArm64,
    ];

    /// <summary>Every built-in platform name, as <c>--platform</c> takes it.</summary>
    public static IReadOnlyList<string> Names { get; } = BuiltIn.Select(platform => platform.DisplayName).ToList();

    /// <summary>
    /// The name of <paramref name="platform"/> in messages: a built-in platform's name on the command line, or the
    /// label of a declared one.
    /// </summary>
    public static string Name(this Platform platform)
    {
        ArgumentNullException.ThrowIfNull(platform);
        return platform.DisplayName;
    }

    /// <summary>The operating system of <paramref name="platform"/>.</summary>
    public static OS GetOS(this Platform platform)
    {
        ArgumentNullException.ThrowIfNull(platform);
        return platform.Os.Kind;
    }

    /// <summary>The architecture of <paramref name="platform"/>; a CPU a module declares has none.</summary>
    /// <exception cref="InvalidOperationException">The CPU is one a module declares.</exception>
    public static Arch GetArch(this Platform platform)
    {
        ArgumentNullException.ThrowIfNull(platform);
        return platform.Cpu.Arch ?? throw new InvalidOperationException(
            $"{platform.DisplayName} has the CPU {platform.Cpu.Label}, which is not a built-in Arch; use Platform.Cpu");
    }

    /// <summary>The C library of <paramref name="platform"/>.</summary>
    public static Abi GetAbi(this Platform platform)
    {
        ArgumentNullException.ThrowIfNull(platform);
        return platform.Abi;
    }

    /// <summary>Whether <paramref name="name"/> is a built-in platform name, and which.</summary>
    public static bool TryParse(string name, out Platform platform)
    {
        platform = BuiltIn.FirstOrDefault(entry => string.Equals(entry.DisplayName, name, StringComparison.Ordinal))!;
        return platform is not null;
    }

    /// <summary>
    /// Short names for platforms BUILD.csx files declare, for MODULE.csx: <c>("board", "//platforms:board")</c>
    /// lets <c>--platform=board</c> stand for <c>--platform=//platforms:board</c>.
    /// </summary>
    public static PlatformNames Define(params (string Name, string Label)[] names)
    {
        ArgumentNullException.ThrowIfNull(names);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, label) in names)
        {
            Dsl.Names.Check(name, "platform name", "MODULE.csx");
            if (TryParse(name, out _))
            {
                throw new DslException($"MODULE.csx: '{name}' is the name of a built-in platform; give the platform another");
            }

            if (!seen.Add(name))
            {
                throw new DslException($"MODULE.csx: the platform name '{name}' is given twice");
            }

            if (label is null || !label.Contains("//", StringComparison.Ordinal) || !label.Contains(':', StringComparison.Ordinal))
            {
                throw new DslException($"MODULE.csx: the platform name '{name}' stands for a label, such as //platforms:{name}, not '{label}'");
            }
        }

        return new PlatformNames(names);
    }
}

// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Canonique.Tazel.Dsl.Common;

/// <summary>
/// A platform written so that another process, <c>tazel-plugin-host</c>, rebuilds the same platform: same values, same
/// identity, same name. A built-in platform travels by its name; a declared one with its CPU, settings and values.
/// What else a project file declares of platforms, and has no constructor to be rebuilt by, travels here too: CPUs,
/// constraint settings and values, their labels and the short names of MODULE.csx.
/// </summary>
internal static class PlatformWire
{
    /// <summary>The text of <paramref name="platform"/>.</summary>
    public static string Encode(Platform platform)
    {
        ArgumentNullException.ThrowIfNull(platform);
        if (platform.Label is null)
        {
            return JsonSerializer.Serialize(new WirePlatform { BuiltIn = platform.DisplayName }, Options);
        }

        return JsonSerializer.Serialize(new WirePlatform
        {
            Name = platform.DisplayName,
            Label = platform.Label,
            Os = platform.Os.Name,
            Cpu = WireOf(platform.Cpu),
            Abi = platform.Abi.Name,
            Constraints = platform.Constraints.Select(WireOf).ToList(),
            ExecProperties = platform.ExecProperties.ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal),
        }, Options);
    }

    /// <summary>The platform <paramref name="text"/> describes; text that does not describe one is refused.</summary>
    /// <exception cref="FormatException">The text is not a platform.</exception>
    public static Platform Decode(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        WirePlatform wire;
        try
        {
            wire = JsonSerializer.Deserialize<WirePlatform>(text, Options) ?? throw new FormatException("a platform is null");
        }
        catch (JsonException error)
        {
            throw new FormatException($"a platform does not parse: {error.Message}", error);
        }

        if (wire.BuiltIn is { } builtIn)
        {
            return Platforms.TryParse(builtIn, out var found) ? found : throw new FormatException($"no built-in platform is named {builtIn}");
        }

        var os = OsNamed(wire.Os);
        var abi = AbiNamed(wire.Abi);
        var cpu = CpuOf(wire.Cpu ?? throw new FormatException("a declared platform has no CPU"));
        var settings = new Dictionary<string, ConstraintSetting>(StringComparer.Ordinal);
        var values = (wire.Constraints ?? []).Select(value => ValueOf(value, settings)).ToList();
        var execProperties = wire.ExecProperties is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(wire.ExecProperties, StringComparer.Ordinal);
        return Platform.Rebuilt(wire.Name ?? "", os, cpu, abi, values, execProperties, wire.Label);
    }

    /// <summary>
    /// The text of a CPU, a constraint setting, a constraint value or a platform (any <see cref="TargetConstraint"/>
    /// or <see cref="ConstraintSetting"/>), or of the <see cref="PlatformNames"/> of a MODULE.csx.
    /// </summary>
    public static string EncodeDeclared(object declared)
    {
        ArgumentNullException.ThrowIfNull(declared);
        var wire = declared switch
        {
            Platform platform => new WireDeclared { Platform = Encode(platform) },
            LabeledConstraint labeled => new WireDeclared { Label = labeled.Label },
            Cpu cpu => new WireDeclared { Cpu = WireOf(cpu) },
            ConstraintValue value => new WireDeclared { Value = WireOf(value) },
            ConstraintSetting setting => new WireDeclared
            {
                Setting = new WireValue { Setting = setting.Name, SettingLabel = setting.Label, Default = setting.DefaultValue?.Name },
            },
            PlatformNames names => new WireDeclared
            {
                Names = names.Entries.Select(entry => new WireValue { Name = entry.Name, Label = entry.Label }).ToList(),
            },
            _ => throw new ArgumentException($"a {declared.GetType().Name} does not travel here", nameof(declared)),
        };
        return JsonSerializer.Serialize(wire, Options);
    }

    /// <summary>What <paramref name="text"/> of <see cref="EncodeDeclared"/> describes; anything else is refused.</summary>
    /// <exception cref="FormatException">The text does not describe one.</exception>
    public static object DecodeDeclared(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        WireDeclared wire;
        try
        {
            wire = JsonSerializer.Deserialize<WireDeclared>(text, Options) ?? throw new FormatException("a declared value is null");
        }
        catch (JsonException error)
        {
            throw new FormatException($"a declared value does not parse: {error.Message}", error);
        }

        var settings = new Dictionary<string, ConstraintSetting>(StringComparer.Ordinal);
        try
        {
            return wire switch
            {
                { Platform: { } platform } => Decode(platform),
                { Label: { } label } => TargetConstraint.FromLabel(label),
                { Cpu: { } cpu } => CpuOf(cpu),
                { Value: { } value } => ValueOf(Known(value), settings),
                { Setting: { } setting } => SettingOf(Known(setting), settings),
                { Names: { } names } => Platforms.Define([.. names.Select(name => (name.Name ?? "", name.Label ?? ""))]),
                _ => throw new FormatException("a declared value is empty"),
            };
        }
        catch (DslException error)
        {
            throw new FormatException(error.Message, error);
        }
    }

    private static WireCpu WireOf(Cpu cpu) => cpu.IsBuiltIn
        ? new WireCpu { Name = cpu.Name }
        : new WireCpu
        {
            Name = cpu.Name,
            Label = cpu.Label,
            PointerBits = cpu.Settings.PointerBits,
            BigEndian = cpu.Settings.Endian == Endian.Big,
            ClangTriple = cpu.Settings.ClangTriple,
            ZigTarget = cpu.Settings.ZigTarget,
            CompilerOptions = [.. cpu.Settings.CompilerOptions],
        };

    private static WireValue WireOf(ConstraintValue value) => new()
    {
        Setting = value.Setting.Name,
        SettingLabel = value.Setting.Label,
        Default = value.Setting.DefaultValue?.Name,
        Name = value.Name,
        Label = value.Label,
    };

    private static Os OsNamed(string? name) => typeof(Os).GetProperties().Where(property => property.PropertyType == typeof(Os))
        .Select(property => (Os)property.GetValue(null)!).FirstOrDefault(value => value.Name == name)
        ?? throw new FormatException($"no operating system is named {name}");

    private static Abi AbiNamed(string? name) => typeof(Abi).GetProperties().Where(property => property.PropertyType == typeof(Abi))
        .Select(property => (Abi)property.GetValue(null)!).FirstOrDefault(value => value.Name == name)
        ?? throw new FormatException($"no ABI is named {name}");

    private static Cpu CpuOf(WireCpu wire)
    {
        if (wire.Label is null)
        {
            return wire.Name == Cpu.Amd64.Name ? Cpu.Amd64 : wire.Name == Cpu.Aarch64.Name ? Cpu.Aarch64
                : throw new FormatException($"no built-in CPU is named {wire.Name}");
        }

        return Cpu.Rebuilt(wire.Name ?? "", wire.Label, new CpuSettings
        {
            PointerBits = wire.PointerBits,
            Endian = wire.BigEndian ? Endian.Big : Endian.Little,
            ClangTriple = wire.ClangTriple,
            ZigTarget = wire.ZigTarget,
            CompilerOptions = wire.CompilerOptions ?? [],
        });
    }

    // A setting without a label is a built-in one; a value or setting that is declared on its own must be either.
    private static WireValue Known(WireValue wire) => wire.SettingLabel is not null || BuiltInSetting(wire.Setting) is not null
        ? wire
        : throw new FormatException($"no built-in constraint setting is named {wire.Setting}");

    private static ConstraintSetting? BuiltInSetting(string? name) =>
        new[] { Constraint.OsSetting, Constraint.CpuSetting, Constraint.AbiSetting }.FirstOrDefault(builtIn => builtIn.Name == name);

    // One object per setting among the values of one platform.
    private static ConstraintSetting SettingOf(WireValue wire, Dictionary<string, ConstraintSetting> settings)
    {
        if (wire.SettingLabel is null && BuiltInSetting(wire.Setting) is { } builtIn)
        {
            return builtIn;
        }

        var key = wire.SettingLabel ?? wire.Setting ?? "";
        if (!settings.TryGetValue(key, out var setting))
        {
            setting = new ConstraintSetting(wire.Setting ?? "", wire.SettingLabel, wire.Default);
            settings[key] = setting;
        }

        return setting;
    }

    private static ConstraintValue ValueOf(WireValue wire, Dictionary<string, ConstraintSetting> settings)
    {
        var setting = SettingOf(wire, settings);
        return setting == Constraint.OsSetting ? OsNamed(wire.Name)
            : setting == Constraint.AbiSetting ? AbiNamed(wire.Name)
            : new ConstraintValue(setting, wire.Name ?? "", wire.Label);
    }

    private static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private sealed class WirePlatform
    {
        public string? BuiltIn { get; set; }

        public string? Name { get; set; }

        public string? Label { get; set; }

        public string? Os { get; set; }

        public WireCpu? Cpu { get; set; }

        public string? Abi { get; set; }

        public List<WireValue>? Constraints { get; set; }

        public Dictionary<string, string>? ExecProperties { get; set; }
    }

    private sealed class WireDeclared
    {
        public string? Platform { get; set; }

        public string? Label { get; set; }

        public WireCpu? Cpu { get; set; }

        public WireValue? Value { get; set; }

        public WireValue? Setting { get; set; }

        public List<WireValue>? Names { get; set; }
    }

    private sealed class WireCpu
    {
        public string? Name { get; set; }

        public string? Label { get; set; }

        public int PointerBits { get; set; } = 64;

        public bool BigEndian { get; set; }

        public string? ClangTriple { get; set; }

        public string? ZigTarget { get; set; }

        public List<string>? CompilerOptions { get; set; }
    }

    private sealed class WireValue
    {
        public string? Setting { get; set; }

        public string? SettingLabel { get; set; }

        public string? Default { get; set; }

        public string? Name { get; set; }

        public string? Label { get; set; }
    }
}

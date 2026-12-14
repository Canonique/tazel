// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Progmasoft.Tazel.Dsl.Common;

/// <summary>
/// A platform written so that another process, <c>tazel-plugin-host</c>, rebuilds the same platform: same values, same
/// identity, same name. A built-in platform travels by its name; a declared one with its CPU, settings and values.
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
            Cpu = platform.Cpu.IsBuiltIn
                ? new WireCpu { Name = platform.Cpu.Name }
                : new WireCpu
                {
                    Name = platform.Cpu.Name,
                    Label = platform.Cpu.Label,
                    PointerBits = platform.Cpu.Settings.PointerBits,
                    BigEndian = platform.Cpu.Settings.Endian == Endian.Big,
                    ClangTriple = platform.Cpu.Settings.ClangTriple,
                    ZigTarget = platform.Cpu.Settings.ZigTarget,
                    CompilerOptions = [.. platform.Cpu.Settings.CompilerOptions],
                },
            Abi = platform.Abi.Name,
            Constraints = platform.Constraints.Select(value => new WireValue
            {
                Setting = value.Setting.Name,
                SettingLabel = value.Setting.Label,
                Default = value.Setting.DefaultValue?.Name,
                Name = value.Name,
                Label = value.Label,
            }).ToList(),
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

        var os = typeof(Os).GetProperties().Where(property => property.PropertyType == typeof(Os))
            .Select(property => (Os)property.GetValue(null)!).FirstOrDefault(value => value.Name == wire.Os)
            ?? throw new FormatException($"no operating system is named {wire.Os}");
        var abi = typeof(Abi).GetProperties().Where(property => property.PropertyType == typeof(Abi))
            .Select(property => (Abi)property.GetValue(null)!).FirstOrDefault(value => value.Name == wire.Abi)
            ?? throw new FormatException($"no ABI is named {wire.Abi}");
        var cpuWire = wire.Cpu ?? throw new FormatException("a declared platform has no CPU");
        var cpu = cpuWire.Label is null
            ? (cpuWire.Name == Cpu.Amd64.Name ? Cpu.Amd64 : cpuWire.Name == Cpu.Aarch64.Name ? Cpu.Aarch64
                : throw new FormatException($"no built-in CPU is named {cpuWire.Name}"))
            : Cpu.Rebuilt(cpuWire.Name ?? "", cpuWire.Label, new CpuSettings
            {
                PointerBits = cpuWire.PointerBits,
                Endian = cpuWire.BigEndian ? Endian.Big : Endian.Little,
                ClangTriple = cpuWire.ClangTriple,
                ZigTarget = cpuWire.ZigTarget,
                CompilerOptions = cpuWire.CompilerOptions ?? [],
            });
        var settings = new Dictionary<string, ConstraintSetting>(StringComparer.Ordinal);
        var values = (wire.Constraints ?? []).Select(value =>
        {
            var key = value.SettingLabel ?? value.Setting ?? "";
            if (!settings.TryGetValue(key, out var setting))
            {
                setting = new ConstraintSetting(value.Setting ?? "", value.SettingLabel, value.Default);
                settings[key] = setting;
            }

            return new ConstraintValue(setting, value.Name ?? "", value.Label);
        }).ToList();
        var execProperties = wire.ExecProperties is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(wire.ExecProperties, StringComparer.Ordinal);
        return Platform.Rebuilt(wire.Name ?? "", os, cpu, abi, values, execProperties, wire.Label);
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

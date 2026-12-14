// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace Progmasoft.Tazel.Driver;

/// <summary>
/// One entry of <c>--local-resources</c> or of <c>local-resources</c> in <c>tazel_options.txt</c>: a name and the
/// expression of its amount, as written, with where it was written.
/// </summary>
/// <param name="Name">
/// <c>CPU</c>, <c>Memory</c> or a resource a target declares (<c>GPU</c>, <c>License.IntelCompiler</c>); case-sensitive.
/// </param>
/// <param name="Value">The expression: a number, or <c>host-cpus</c>, <c>host-cores</c> or <c>host-ram</c>, optionally
/// followed by <c>-&lt;number&gt;</c> or <c>*&lt;number&gt;</c>.</param>
/// <param name="Source">Where it was written: <c>--local-resources</c>, or the file and line.</param>
public sealed record LocalResource(string Name, string Value, string Source);

/// <summary>An amount of a resource as it holds for the build, with where it came from.</summary>
/// <param name="Name">The resource.</param>
/// <param name="Amount">Processors for <c>CPU</c>, bytes for <c>Memory</c>, units for the others.</param>
/// <param name="Origin">The entry that set it, or <c>default</c>, with what a host keyword read.</param>
internal sealed record ResourceLimit(string Name, long Amount, string Origin);

/// <summary>What this machine gives Tazel: the cgroup quota on Linux, the Job Object limit on Windows, the machine elsewhere.</summary>
/// <param name="Cpus">Logical processors (<c>host-cpus</c>).</param>
/// <param name="Cores">Physical cores, no more than <paramref name="Cpus"/> (<c>host-cores</c>).</param>
/// <param name="Ram">Bytes of memory (<c>host-ram</c>).</param>
internal sealed record HostResources(int Cpus, int Cores, long Ram)
{
    /// <summary>This machine, as Tazel finds it now.</summary>
    public static HostResources Current { get; } = Read();

    private static HostResources Read()
    {
        // .NET follows the cgroup quota and the Job Object limit for both.
        var cpus = Environment.ProcessorCount;
        var ram = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        var cores = PhysicalCores() is { } found and > 0 ? Math.Min(found, cpus) : cpus;
        return new HostResources(cpus, cores, ram);
    }

    private static int? PhysicalCores()
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                return LinuxCores();
            }

            if (OperatingSystem.IsMacOS())
            {
                var value = 0;
                var size = (nint)sizeof(int);
                return SysctlByName("hw.physicalcpu", ref value, ref size, 0, 0) == 0 ? value : null;
            }

            return OperatingSystem.IsWindows() ? WindowsCores() : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    // Each core lists its sibling threads the same way, so the distinct lists count the cores.
    private static int? LinuxCores()
    {
        const string root = "/sys/devices/system/cpu";
        if (!Directory.Exists(root))
        {
            return null;
        }

        var siblings = Directory.EnumerateDirectories(root, "cpu*")
            .Select(directory => Path.Combine(directory, "topology", "core_cpus_list"))
            .Select(file => File.Exists(file) ? file : Path.Combine(Path.GetDirectoryName(file)!, "thread_siblings_list"))
            .Where(File.Exists)
            .Select(file => File.ReadAllText(file).Trim())
            .Distinct(StringComparer.Ordinal)
            .Count();
        return siblings > 0 ? siblings : null;
    }

    private static int? WindowsCores()
    {
        const int relationProcessorCore = 0;
        uint length = 0;
        _ = GetLogicalProcessorInformationEx(relationProcessorCore, 0, ref length);
        if (length == 0)
        {
            return null;
        }

        var buffer = Marshal.AllocHGlobal((int)length);
        try
        {
            if (!GetLogicalProcessorInformationEx(relationProcessorCore, buffer, ref length))
            {
                return null;
            }

            // Each record starts with its relationship and its size; one record of RelationProcessorCore is one core.
            var (cores, offset) = (0, 0);
            while (offset < length)
            {
                cores++;
                offset += Marshal.ReadInt32(buffer, offset + 4);
            }

            return cores;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [DllImport("libc", EntryPoint = "sysctlbyname")]
    private static extern int SysctlByName(string name, ref int value, ref nint size, nint newValue, nint newSize);

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLogicalProcessorInformationEx(int relationship, nint buffer, ref uint length);
}

/// <summary>
/// <c>--local-resources</c> (CLI.md): what local actions may use at once. Entries are read as <c>--dotnet-settings</c>
/// are, and on a name given twice the last wins, the command line after <c>tazel_options.txt</c>.
/// </summary>
internal static class LocalResources
{
    /// <summary>The names Tazel itself knows; any other is a resource a target declares.</summary>
    public static IReadOnlyList<string> BuiltIn { get; } = ["CPU", "Memory"];

    private static readonly LocalResource[] Defaults =
    [
        new("CPU", "host-cpus", "default"),
        new("Memory", "host-ram*0.67", "default"),
    ];

    /// <summary><c>Name=Value</c>, split at its first <c>=</c>, its name and value checked; <see cref="FormatException"/> otherwise.</summary>
    public static LocalResource Parse(string entry, string source)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var equals = entry.IndexOf('=', StringComparison.Ordinal);
        if (equals <= 0)
        {
            throw new FormatException($"{source}: '{entry}' is not Name=Value");
        }

        var resource = new LocalResource(entry[..equals], entry[(equals + 1)..], source);
        if (!IsName(resource.Name))
        {
            throw new FormatException(
                $"{source}: '{resource.Name}' is not a resource name: CPU, Memory, or a name of letters, digits, '.' and '_' " +
                "that starts with a letter, as a target's Resources declares it");
        }

        // The syntax is checked here, on a host large enough that no keyword comes to less than 1; amounts are checked
        // when they are resolved on this machine.
        _ = Evaluate(resource, new HostResources(1 << 20, 1 << 20, 1L << 50));
        return resource;
    }

    private static bool IsName(string name) =>
        name.Length > 0 && char.IsAsciiLetter(name[0]) && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_');

    /// <summary>
    /// The limits that hold: the defaults, then <paramref name="fromOptions"/>, then <paramref name="fromCommandLine"/>,
    /// the last of a name winning, each evaluated on <paramref name="host"/>.
    /// </summary>
    public static IReadOnlyList<ResourceLimit> Resolve(
        IEnumerable<LocalResource> fromOptions, IEnumerable<LocalResource> fromCommandLine, HostResources host)
    {
        ArgumentNullException.ThrowIfNull(host);
        var last = new Dictionary<string, LocalResource>(StringComparer.Ordinal);
        foreach (var resource in Defaults.Concat(fromOptions).Concat(fromCommandLine))
        {
            last[resource.Name] = resource;
        }

        return last.Values
            .OrderBy(resource => BuiltIn.Contains(resource.Name, StringComparer.Ordinal) ? 0 : 1).ThenBy(resource => resource.Name, StringComparer.Ordinal)
            .Select(resource => new ResourceLimit(resource.Name, Evaluate(resource, host), Origin(resource, host)))
            .ToList();
    }

    private static string Origin(LocalResource resource, HostResources host)
    {
        var where = resource.Source == "default" ? "default" : resource.Source;
        var keyword = resource.Value.StartsWith("host-cpus", StringComparison.Ordinal) ? $"host-cpus = {host.Cpus}"
            : resource.Value.StartsWith("host-cores", StringComparison.Ordinal) ? $"host-cores = {host.Cores}"
            : resource.Value.StartsWith("host-ram", StringComparison.Ordinal) ? $"host-ram = {host.Ram} bytes"
            : null;
        return keyword is null ? $"{resource.Value}, {where}" : $"{resource.Value}, {where}; {keyword}";
    }

    /// <summary>The amount of <paramref name="resource"/> on <paramref name="host"/>, rounded down; at least 1.</summary>
    public static long Evaluate(LocalResource resource, HostResources host)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(host);
        var text = resource.Value;
        var (head, operation, operand) = Split(text);
        double amount = (resource.Name, head) switch
        {
            ("CPU", "host-cpus") => host.Cpus,
            ("CPU", "host-cores") => host.Cores,
            ("Memory", "host-ram") => host.Ram,
            ("Memory", _) when Runtime.DotnetSettings.Bytes(head) is { } bytes => bytes,
            (_, _) when !head.StartsWith("host-", StringComparison.Ordinal) && Number(head) is { } number => number,
            _ => throw Bad(resource, What(resource.Name)),
        };
        if (operation is not null and not ('-' or '*'))
        {
            throw Bad(resource, What(resource.Name));
        }

        if (operation is not null)
        {
            var by = Number(operand!) ?? throw Bad(resource, $"a number after {operation}");
            amount = operation == '-' ? amount - by : amount * by;
        }

        var result = Math.Floor(amount);
        return result >= 1 && result <= long.MaxValue
            ? (long)result
            : throw new FormatException($"{resource.Source}: {resource.Name}={text} comes to {result.ToString(CultureInfo.InvariantCulture)}, and a resource needs at least 1");
    }

    private static string What(string name) => name switch
    {
        "CPU" => "a number of processors, host-cpus or host-cores, with -<number> or *<number> after it if you like",
        "Memory" => "a size (with B, K, M, G or T after it if you like) or host-ram, with -<number> or *<number> after it if you like",
        _ => "a number, with -<number> or *<number> after it if you like",
    };

    private static FormatException Bad(LocalResource resource, string what) =>
        new($"{resource.Source}: {resource.Name} takes {what}, not '{resource.Value}'");

    // "host-cpus-1" is host-cpus minus 1; "host-ram*0.5" is half of it; "48G" and "8" have no operation.
    private static (string Head, char? Operation, string? Operand) Split(string text)
    {
        foreach (var keyword in new[] { "host-cpus", "host-cores", "host-ram" })
        {
            if (text.StartsWith(keyword, StringComparison.Ordinal))
            {
                var rest = text[keyword.Length..];
                return rest.Length == 0 ? (keyword, null, null) : (keyword, rest[0], rest[1..]);
            }
        }

        var at = text.IndexOfAny(['*', '-'], 1);
        return at < 0 ? (text, null, null) : (text[..at], text[at], text[(at + 1)..]);
    }

    private static double? Number(string text) =>
        text.Length > 0 && double.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) &&
        double.IsFinite(number)
            ? number
            : null;
}

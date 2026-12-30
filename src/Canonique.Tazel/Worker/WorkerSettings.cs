// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Canonique.Tazel.Cli;
using Canonique.Tazel.MicroVM;

namespace Canonique.Tazel.Worker;

/// <summary>Everything <c>tazel ferme worker</c> needs, from the settings as they are written.</summary>
/// <param name="Server">The Ferme.</param>
/// <param name="TokenFile">The file with the token, which has the scope <c>worker</c>.</param>
/// <param name="Instance">The instance name the Ferme has, or nothing.</param>
/// <param name="Offer">What the Ferme is told.</param>
/// <param name="Size">How big the MicroVM of each action is.</param>
/// <param name="Directory">Where inputs are kept and actions run; one worker uses it at a time.</param>
/// <param name="MaxCacheBytes">How much of the inputs is kept between actions.</param>
/// <param name="MinFreeBytes">Actions are stopped when the disk has less than this left.</param>
internal sealed record WorkerSettings(
    Uri Server, string TokenFile, string Instance, WorkerOffer Offer, MicroVMSize Size, string Directory, long MaxCacheBytes, long MinFreeBytes)
{
    private const int DefaultMemoryMiB = 2048;
    private const int MinMemoryMiB = 256;
    private const int MaxNameLength = 64;
    private const long DefaultMaxCacheBytes = 10L << 30;
    private const long DefaultMinFreeBytes = 1L << 30;

    /// <summary>What every worker offers: the names and values other clients of the API use for this kind of machine.</summary>
    private static readonly KeyValuePair<string, string>[] Machine = [new("OSFamily", "linux"), new("ISA", "x86-64")];

    /// <summary>Reads the settings; those not given have their defaults.</summary>
    /// <param name="values">The settings by name.</param>
    /// <param name="home">Tazel's directory of this user.</param>
    /// <param name="machineName">What this machine is called.</param>
    /// <param name="processors">How many processors it has.</param>
    /// <param name="memoryMiB">How much memory it has.</param>
    /// <exception cref="CommandLineException">One is missing or wrong.</exception>
    public static WorkerSettings From(IReadOnlyDictionary<string, string> values, string home, string machineName, int processors, long memoryMiB)
    {
        ArgumentNullException.ThrowIfNull(values);
        var memory = Number("microvm-memory", DefaultMemoryMiB, MinMemoryMiB, 1 << 20);
        var perAction = Number("microvm-cpus", 1, 1, 256);
        if (memory > memoryMiB || perAction > processors)
        {
            throw new CommandLineException(
                $"an action with {memory} MiB and {perAction} processors is more than this machine has: {memoryMiB} MiB and {processors} processors");
        }

        // As many as fit, with a quarter of the memory left for the machine and what serves the MicroVMs.
        var fitting = (int)Math.Clamp(Math.Min(processors / perAction, memoryMiB * 3 / 4 / memory), 1, 1024);
        var name = values.GetValueOrDefault("name") ?? NameOf(machineName);
        if (name.Length is 0 or > MaxNameLength || name != NameOf(name))
        {
            throw new CommandLineException($"name: '{name}' is not 1 to {MaxNameLength} letters, digits, '.', '_' and '-'");
        }

        return new WorkerSettings(
            ServerOf(values.GetValueOrDefault("server")),
            values.GetValueOrDefault("token-file") ?? throw new CommandLineException(
                "a worker needs a token: make one at the Ferme with tazel ferme token create <name> --scopes worker, put it in a file, and name that file with token-file"),
            values.GetValueOrDefault("instance", ""),
            new WorkerOffer(name, Number("slots", fitting, 1, 1024), [.. Machine, .. PropertiesOf(values.GetValueOrDefault("properties", ""))]),
            new MicroVMSize(memory, perAction),
            values.GetValueOrDefault("directory") ?? Path.Combine(home, "FermeWorker"),
            Size("max-size", DefaultMaxCacheBytes),
            Size("min-free", DefaultMinFreeBytes));

        int Number(string setting, int otherwise, int least, int most) =>
            !values.TryGetValue(setting, out var text) ? otherwise
            : int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= least && number <= most ? number
            : throw new CommandLineException($"{setting}: '{text}' is not a whole number from {least} to {most}");

        long Size(string setting, long otherwise)
        {
            if (!values.TryGetValue(setting, out var text))
            {
                return otherwise;
            }

            if (text.Length == 0)
            {
                throw new CommandLineException($"{setting}: '{text}' is not a size, such as 500M, 20G or 1T");
            }

            var (digits, factor) = char.ToUpperInvariant(text[^1]) switch
            {
                'B' => (text[..^1], 1L),
                'K' => (text[..^1], 1L << 10),
                'M' => (text[..^1], 1L << 20),
                'G' => (text[..^1], 1L << 30),
                'T' => (text[..^1], 1L << 40),
                >= '0' and <= '9' => (text, 1L << 20),
                _ => ("", 0L),
            };
            return factor > 0 && long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
                number <= long.MaxValue / 2 / factor
                    ? number * factor
                    : throw new CommandLineException($"{setting}: '{text}' is not a size, such as 500M, 20G or 1T");
        }
    }

    /// <summary>Reads the token.</summary>
    /// <exception cref="CommandLineException">There is none, or others may read it.</exception>
    public string ReadToken()
    {
        try
        {
            if (!OperatingSystem.IsWindows() && File.GetUnixFileMode(TokenFile).HasFlag(UnixFileMode.OtherRead))
            {
                throw new CommandLineException($"everybody on this machine may read the token in {TokenFile}; run chmod 600 on it");
            }

            var token = File.ReadAllText(TokenFile).Trim();
            return token.Length > 0 && token.All(c => c is > ' ' and < '\x7f')
                ? token
                : throw new CommandLineException($"{TokenFile} holds no token");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new CommandLineException($"the token cannot be read: {error.Message}", error);
        }
    }

    private static Uri ServerOf(string? text)
    {
        if (text is not null && Uri.TryCreate(text, UriKind.Absolute, out var address) &&
            address.UserInfo.Length == 0 && address.Query.Length == 0 && address.Fragment.Length == 0 &&
            (address.Scheme == "grpc+unix"
                ? address.Host.Length == 0 && address.AbsolutePath.Length > 1
                : address.Scheme == "grpcs" && address.Host.Length > 0 && address.AbsolutePath is "/" or ""))
        {
            return address;
        }

        throw new CommandLineException(text is null
            ? "a worker needs the address of its Ferme: server, such as grpcs://ferme.example.com:8980"
            : $"server: '{text}' is not grpcs://<host>:<port> or grpc+unix:///<path>; a worker sends a token, so there is no grpc://");
    }

    private static string NameOf(string machine) =>
        string.Concat(machine.Take(MaxNameLength).Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '-'));

    private static IEnumerable<KeyValuePair<string, string>> PropertiesOf(string text) =>
        text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(one => one.IndexOf('=', StringComparison.Ordinal) is > 0 and var at
            ? new KeyValuePair<string, string>(one[..at], one[(at + 1)..])
            : throw new CommandLineException($"properties: '{one}' is not name=value; several have commas between them"));
}

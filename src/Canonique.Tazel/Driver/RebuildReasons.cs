// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Canonique.Tazel.Driver;

/// <summary>Why an action ran instead of being taken as current.</summary>
public enum RebuildCause
{
    /// <summary>No record of an earlier run: the first build, or one after <c>tazel clean</c>.</summary>
    NoRecord,

    /// <summary>The command, directory or environment changed.</summary>
    CommandChanged,

    /// <summary>A file it read has other contents, or is gone.</summary>
    InputChanged,

    /// <summary>It reads a file its record does not list: a new source or header.</summary>
    InputAdded,

    /// <summary>A file it wrote was changed or removed since.</summary>
    OutputChanged,

    /// <summary><c>--nocache</c> or <c>--recompile</c>, or a local cache turned off, ran it whatever the record said.</summary>
    Forced,
}

/// <summary>Why one action of a build ran.</summary>
/// <param name="Target">The label of the target the action belongs to.</param>
/// <param name="Description">What the action does, as the build printed it.</param>
/// <param name="Cause">The first reason found.</param>
/// <param name="File">The file the cause is about, when it is about one.</param>
/// <param name="Was">The digest the record held for <paramref name="File"/>; null when it held none.</param>
/// <param name="Now">The digest <paramref name="File"/> has now; null when it is gone.</param>
/// <param name="Outputs">What the action writes, as full paths.</param>
public sealed record RebuildReason(
    string? Target, string Description, RebuildCause Cause, string? File, string? Was, string? Now, IReadOnlyList<string> Outputs);

/// <summary>
/// The reasons of the actions that ran in the last build, kept in <c>.tazel/logs/why.json</c> for <c>tazel log why</c>.
/// </summary>
public static class RebuildReasons
{
    /// <summary>The file, below the module's <c>.tazel/</c>.</summary>
    public static string RelativePath { get; } = "logs/why.json";

    /// <summary>Writes <paramref name="reasons"/> as the last build's, replacing what an earlier build wrote.</summary>
    public static void Write(string stateDirectory, IEnumerable<RebuildReason> reasons)
    {
        ArgumentNullException.ThrowIfNull(stateDirectory);
        var file = Path.Combine(stateDirectory, RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var ordered = reasons.OrderBy(reason => reason.Target, StringComparer.Ordinal)
            .ThenBy(reason => reason.Description, StringComparer.Ordinal).ToList();
        var partial = file + ".partial";
        File.WriteAllText(partial, JsonSerializer.Serialize(ordered, RebuildReasonsJson.Default.ListRebuildReason));
        File.Move(partial, file, overwrite: true);
    }

    /// <summary>The last build's reasons, or null when no build wrote any.</summary>
    public static IReadOnlyList<RebuildReason>? Read(string stateDirectory)
    {
        var file = Path.Combine(stateDirectory, RelativePath);
        if (!File.Exists(file))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(File.ReadAllText(file), RebuildReasonsJson.Default.ListRebuildReason);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The chain that made <paramref name="reason"/> run, from the first cause to it: while an action ran because a file
    /// it reads changed and another action of the same build wrote that file, that action comes before it. The chain
    /// stops at a file no action wrote (a source), at any other cause, or at an action already in it.
    /// </summary>
    public static IReadOnlyList<RebuildReason> Chain(RebuildReason reason, IReadOnlyList<RebuildReason> all)
    {
        ArgumentNullException.ThrowIfNull(reason);
        ArgumentNullException.ThrowIfNull(all);
        var writers = new Dictionary<string, RebuildReason>(StringComparer.Ordinal);
        foreach (var other in all)
        {
            foreach (var output in other.Outputs)
            {
                writers.TryAdd(output, other);
            }
        }

        var chain = new List<RebuildReason> { reason };
        var current = reason;
        while (current.Cause is RebuildCause.InputChanged && current.File is { } file &&
               writers.TryGetValue(file, out var writer) && !chain.Contains(writer))
        {
            chain.Add(writer);
            current = writer;
        }

        chain.Reverse();
        return chain;
    }
}

/// <summary>Collects the reasons of a build as its actions run, from any thread.</summary>
internal sealed class RebuildReasonLog
{
    private readonly ConcurrentQueue<RebuildReason> _reasons = new();

    public void Add(RebuildReason reason) => _reasons.Enqueue(reason);

    public IReadOnlyList<RebuildReason> All => [.. _reasons];
}

[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(List<RebuildReason>))]
internal sealed partial class RebuildReasonsJson : JsonSerializerContext
{
}

// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Canonique.Tazel.Driver;

/// <summary>One action that ran in a build, as the trace keeps it.</summary>
/// <param name="Id">Its number in the trace, from 1.</param>
/// <param name="Description">What it did.</param>
/// <param name="Target">The label of its target, or null.</param>
/// <param name="Start">When it started, in microseconds from the start of the build.</param>
/// <param name="End">When it ended, in the same unit.</param>
/// <param name="Ok">Whether it succeeded.</param>
/// <param name="Lane">The row it is drawn on: lanes are given so that no two spans of a lane overlap.</param>
/// <param name="After">The ids of the actions of the trace it waited for, through any that were current.</param>
public sealed record TraceSpan(int Id, string Description, string? Target, long Start, long End, bool Ok, int Lane, IReadOnlyList<int> After)
{
    /// <summary>How long it ran, in microseconds.</summary>
    public long Duration => End - Start;

    /// <summary>
    /// How long it could have started and waited for a job slot, before <see cref="Start"/>, in microseconds.
    /// </summary>
    public long Waited { get; init; }

    /// <summary>
    /// How much of <see cref="Duration"/> it waited: for a local slot after a remote executor gave it back, and for the
    /// machine's load under load scheduling.
    /// </summary>
    public long Held { get; init; }

    /// <summary>Whether it failed itself; one that is neither this nor <see cref="Ok"/> was stopped by another's failure.</summary>
    public bool Failed { get; init; }

    /// <summary>Whether its outputs came from the remote cache, so that it did not run.</summary>
    public bool Cached { get; init; }
}

/// <summary>
/// The times of the actions that ran in a build, for <c>tazel trace</c>. Each build writes them to
/// <c>.tazel/logs/trace.json</c> in the Chrome Trace Event format, which Perfetto and <c>chrome://tracing</c> open.
/// </summary>
internal sealed class BuildTimeline
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly ConcurrentQueue<(BuildAction Action, long Start, long End, bool Ok)> _ran = new();
    private readonly ConcurrentQueue<(BuildAction Action, long From, long To)> _waits = new();
    private readonly ConcurrentDictionary<BuildAction, bool> _failed = new(ReferenceEqualityComparer.Instance);
    private readonly ConcurrentDictionary<BuildAction, bool> _cached = new(ReferenceEqualityComparer.Instance);

    /// <summary>When the build started.</summary>
    public DateTimeOffset Started { get; } = DateTimeOffset.UtcNow;

    /// <summary>Microseconds since the build started.</summary>
    public long Now => _clock.ElapsedTicks * 1_000_000 / Stopwatch.Frequency;

    /// <summary>Records that <paramref name="action"/> ran from <paramref name="start"/> until now.</summary>
    public void Add(BuildAction action, long start, bool ok) => _ran.Enqueue((action, start, Now, ok));

    /// <summary>Records that <paramref name="action"/>, ready to go on, waited from <paramref name="start"/> until now.</summary>
    public void AddWait(BuildAction action, long start) => _waits.Enqueue((action, start, Now));

    /// <summary>Records that <paramref name="action"/> failed itself.</summary>
    public void AddFailure(BuildAction action) => _failed[action] = true;

    /// <summary>Records that the outputs of <paramref name="action"/> came from the remote cache.</summary>
    public void AddCached(BuildAction action) => _cached[action] = true;

    /// <summary>The spans, ordered by start, with their lanes and what each waited for.</summary>
    public IReadOnlyList<TraceSpan> Spans()
    {
        var ran = _ran.OrderBy(entry => entry.Start).ThenBy(entry => entry.Action.Description, StringComparer.Ordinal).ToList();
        var ids = new Dictionary<BuildAction, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < ran.Count; i++)
        {
            ids[ran[i].Action] = i + 1;
        }

        var waits = _waits.ToLookup(wait => wait.Action, wait => (wait.From, wait.To), ReferenceEqualityComparer.Instance);
        var laneEnds = new List<long>();
        var spans = new List<TraceSpan>(ran.Count);
        foreach (var (action, start, end, ok) in ran)
        {
            var lane = laneEnds.FindIndex(laneEnd => laneEnd <= start);
            if (lane < 0)
            {
                lane = laneEnds.Count;
                laneEnds.Add(end);
            }
            else
            {
                laneEnds[lane] = end;
            }

            spans.Add(new TraceSpan(ids[action], action.Description, action.Target, start, end, ok, lane, After(action, ids))
            {
                Waited = waits[action].Where(wait => wait.From < start).Sum(wait => wait.To - wait.From),
                Held = waits[action].Where(wait => wait.From >= start).Sum(wait => wait.To - wait.From),
                Failed = _failed.ContainsKey(action),
                Cached = _cached.ContainsKey(action),
            });
        }

        return spans;
    }

    // The traced actions this one waited for: its prerequisites, and through a prerequisite that was current, that one's.
    private static List<int> After(BuildAction action, Dictionary<BuildAction, int> ids)
    {
        var found = new SortedSet<int>();
        var seen = new HashSet<BuildAction>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<BuildAction>(action.Prerequisites);
        while (pending.TryPop(out var prerequisite))
        {
            if (!seen.Add(prerequisite))
            {
                continue;
            }

            if (ids.TryGetValue(prerequisite, out var id))
            {
                found.Add(id);
                continue;
            }

            foreach (var next in prerequisite.Prerequisites)
            {
                pending.Push(next);
            }
        }

        return [.. found];
    }
}

/// <summary>Reads and writes <c>.tazel/logs/trace.json</c>, and finds the critical path in it.</summary>
public static class BuildTrace
{
    /// <summary>The file, below the module's <c>.tazel/</c>.</summary>
    public static string RelativePath { get; } = "logs/trace.json";

    /// <summary>Writes <paramref name="spans"/> as the trace of the last build, which started at <paramref name="started"/>.</summary>
    public static void Write(string stateDirectory, IReadOnlyList<TraceSpan> spans, DateTimeOffset? started = null)
    {
        ArgumentNullException.ThrowIfNull(stateDirectory);
        ArgumentNullException.ThrowIfNull(spans);
        var file = Path.Combine(stateDirectory, RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var document = new TraceDocument(
            [.. spans.Select(span => new TraceEvent(
                span.Description, span.Target ?? "action", "X", span.Start, span.Duration, 1, span.Lane + 1,
                new TraceArgs(span.Id, span.Target, span.Ok, span.After, span.Waited, span.Held, span.Ok ? null : span.Failed,
                    span.Cached)))],
            "ms",
            started is { } time ? new TraceBuild(time) : null);
        var partial = file + ".partial";
        File.WriteAllText(partial, JsonSerializer.Serialize(document, BuildTraceJson.Default.TraceDocument));
        File.Move(partial, file, overwrite: true);
    }

    /// <summary>The spans of the last build's trace, or null when there is none or it cannot be read.</summary>
    public static IReadOnlyList<TraceSpan>? Read(string stateDirectory) => ReadBuild(stateDirectory)?.Spans;

    /// <summary>
    /// <see cref="Read"/> with when that build started; a trace that does not say so counts back from when it was written.
    /// </summary>
    public static (DateTimeOffset Started, IReadOnlyList<TraceSpan> Spans)? ReadBuild(string stateDirectory)
    {
        var file = Path.Combine(stateDirectory, RelativePath);
        if (!File.Exists(file))
        {
            return null;
        }

        try
        {
            var document = JsonSerializer.Deserialize(File.ReadAllText(file), BuildTraceJson.Default.TraceDocument);
            if (document is null)
            {
                return null;
            }

            var spans = document.TraceEvents
                .Where(item => item.Ph == "X" && item.Args is not null)
                .Select(item => new TraceSpan(item.Args!.Id, item.Name, item.Args.Target, item.Ts, item.Ts + item.Dur,
                    item.Args.Ok, item.Tid - 1, item.Args.After ?? [])
                {
                    Waited = item.Args.Waited,
                    Held = item.Args.Held,
                    // Before 0.8.0 a trace did not say which failure stopped the others.
                    Failed = item.Args.Failed ?? !item.Args.Ok,
                    Cached = item.Args.Cached,
                })
                .ToList();
            var started = document.OtherData?.Started ??
                new DateTimeOffset(File.GetLastWriteTimeUtc(file)) - TimeSpan.FromMicroseconds(spans.Select(span => span.End).DefaultIfEmpty().Max());
            return (started, spans);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The critical path: from the span that ended last, back through the span it waited for that ended last, to one that
    /// waited for none; returned first to last.
    /// </summary>
    public static IReadOnlyList<TraceSpan> CriticalPath(IReadOnlyList<TraceSpan> spans)
    {
        ArgumentNullException.ThrowIfNull(spans);
        if (spans.Count == 0)
        {
            return [];
        }

        var byId = spans.ToDictionary(span => span.Id);
        var path = new List<TraceSpan>();
        var current = spans.MaxBy(span => span.End)!;
        var seen = new HashSet<int>();
        while (seen.Add(current.Id))
        {
            path.Add(current);
            var before = current.After.Where(byId.ContainsKey).Select(id => byId[id]).MaxBy(span => span.End);
            if (before is null)
            {
                break;
            }

            current = before;
        }

        path.Reverse();
        return path;
    }
}

internal sealed record TraceArgs(
    int Id, string? Target, bool Ok, IReadOnlyList<int>? After,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long Waited = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long Held = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Failed = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Cached = false);

internal sealed record TraceEvent(string Name, string Cat, string Ph, long Ts, long Dur, int Pid, int Tid, TraceArgs? Args);

/// <summary>What the format keeps for its writer, under <c>otherData</c>.</summary>
internal sealed record TraceBuild(DateTimeOffset Started);

internal sealed record TraceDocument(
    IReadOnlyList<TraceEvent> TraceEvents, string DisplayTimeUnit,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TraceBuild? OtherData = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(TraceDocument))]
internal sealed partial class BuildTraceJson : JsonSerializerContext
{
}

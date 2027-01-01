// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Canonique.Tazel.CadreCeleste;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Driver;

/// <summary>
/// The actions of a build as a Cadre Celeste graph (CadreCeleste.md, "Wiring into builds"), kept in
/// <c>.tazel/graph/graph.sqlite3</c> between commands. Each action is a node <c>action:&lt;ActionId&gt;</c> that depends,
/// in this order, on its key (command, directory and environment, an input), the actions it reads, and the files it read
/// and wrote (inputs). A file is checked by its stamp first (FileStamps: size, modification and change time, and identity where the system gives them), and read only when they moved, so a
/// build in which nothing changed reads no file. The executor asks <see cref="IsCurrentAsync"/> before the action cache;
/// a green action is skipped without hashing anything. The action cache stays the authority when the graph does not know.
/// </summary>
internal sealed class ActionGraph
{
    /// <summary>The graph's file below the state directory.</summary>
    public const string RelativePath = "graph/graph.sqlite3";

    private const string FileKind = "file";

    /// <summary>The kind of a source or header of which only the code counts, not the comments; its name is that of the file.</summary>
    private const string CodeKind = "code";

    /// <summary>The kind of a program that makes the outputs of an action, see <see cref="Tools"/>; its name is its path.</summary>
    private const string ToolKind = "tool";

    private const string KeyKind = "actionkey";
    private const string ActionKind = "action";

    // A file modified this recently may still change within the same tick of its clock, so its stamp is not trusted
    // the next time and its content is read (git's "racy" files).
    private static readonly TimeSpan RacyWindow = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long the graph keeps an action that no command asked for: other configurations and removed targets go after
    /// this, so the graph does not grow without end.
    /// </summary>
    public static readonly TimeSpan UnusedFor = TimeSpan.FromDays(30);

    // The meta entry with the revision and the time at which each recent command started: "revision:unix seconds;...".
    private const string CommandsEntry = "commands";

    private readonly GraphEngine _engine = new();
    private readonly PlanGraph _planner;
    private Digests _digests;
    private readonly string _path;
    private readonly List<(long Revision, long Seconds)> _commands = [];

    // The meta entry with the time at which the graph was last written whole, in unix seconds.
    private const string WrittenEntry = "written";

    /// <summary>
    /// How long the graph is not written whole. Until then the file does not learn which nodes were verified again and when
    /// idle commands ran, both of which <see cref="UnusedFor"/> needs, and it keeps files that no action reads any more.
    /// </summary>
    private static readonly TimeSpan PartlyFor = TimeSpan.FromDays(1);

    // The file as this graph was read from it or written to it, or null when there is none; Written is WrittenEntry.
    private (long Generation, long Written)? _stored;

    // The engine's Changes when it held just what the file says.
    private long _asStored = -1;

    private ActionGraph(string path, Digests digests)
    {
        _path = path;
        _digests = digests;
        _planner = new PlanGraph(_engine);
        // Reading a file's state is cheap enough that cancellation is not checked.
        _engine.RegisterInputResolver(FileKind, (key, previousStamp, previousHash, _) =>
            ValueTask.FromResult(Resolve(key.Name, previousStamp, previousHash, path => _digests.Of(path) ?? "unreadable")));
        _engine.RegisterInputResolver(CodeKind, (key, previousStamp, previousHash, _) =>
            ValueTask.FromResult(Resolve(key.Name, previousStamp, previousHash, CodeOrBytes)));
        _engine.RegisterInputResolver(ToolKind, (key, previousStamp, previousHash, _) =>
            ValueTask.FromResult(Resolve(key.Name, previousStamp, previousHash, path => _digests.ToolOf(path))));
    }

    /// <summary>
    /// Opens the graph of the state directory <paramref name="state"/>. A graph of another schema, or one that does not
    /// open, is a cache: it is replaced by an empty one, and <paramref name="said"/> says so.
    /// </summary>
    public static ActionGraph Open(string state, Digests digests, Action<string>? said = null, DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(digests);
        var path = Path.GetFullPath(Path.Combine(state, RelativePath));
        var graph = WarmGraphs.Take(path) is { } kept && kept.IsAsStored() ? kept : new ActionGraph(path, digests);
        graph._digests = digests;
        if (graph._stored is null && File.Exists(path))
        {
            try
            {
                graph.Restore(CadreCelesteStore.Load(graph._path));
            }
            catch (Exception problem) when (problem is InvalidDataException or SqliteException or IOException or FormatException)
            {
                said?.Invoke($"the Cadre Celeste graph {graph._path} is from another Tazel or does not open ({problem.Message}); " +
                    "this build starts a new one");
            }
        }

        // Nothing watches the files between commands, so every file is unknown until it is checked by its stamp.
        graph._engine.MarkAllInputsUnknown();
        graph._commands.Add((graph._engine.Revision, (now ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds()));
        return graph;
    }

    /// <summary>The engine, for <c>tazel dump</c> and the tests.</summary>
    public GraphEngine Engine => _engine;

    /// <summary>The node of <paramref name="action"/>.</summary>
    public static NodeKey NodeOf(BuildAction action) => new(ActionKind, ActionStore.IdOf(action));

    /// <summary>The planning node of <paramref name="label"/> under <paramref name="layout"/>.</summary>
    public static NodeKey PlanNodeOf(OutputLayout layout, Label.TargetLabel label) => PlanGraph.PlanNodeOf(layout, label);

    /// <summary>
    /// Plans <paramref name="targets"/> incrementally inside Cadre Celeste, reusing cached results for green planning
    /// nodes and pruning downstream re-planning when a re-evaluated dependency yields the same content hash.
    /// </summary>
    public Task<List<(ProjectTarget Target, TargetProducts Products)>> PlanAsync(
        Planner planner, IReadOnlyList<ProjectTarget> targets, CancellationToken cancel) =>
        _planner.PlanAsync(planner, targets, cancel);

    /// <summary>
    /// <see cref="OutputChecks.Problems"/> of <paramref name="goals"/>. Goals that were found in order stay so: a planned
    /// action does not change, so the same ones are not looked at again.
    /// </summary>
    public IReadOnlyList<string> OutputProblems(IReadOnlyList<BuildAction> goals, OutputLayout layout)
    {
        ArgumentNullException.ThrowIfNull(goals);
        ArgumentNullException.ThrowIfNull(layout);
        if (_inOrder.TryGetValue(layout.OutRoot, out var known) && known.SequenceEqual(goals, ReferenceEqualityComparer.Instance))
        {
            return [];
        }

        var problems = OutputChecks.Problems(goals, layout);
        // Those of a few configurations, so that the goals of one nobody builds any more do not stay.
        if (!_inOrder.Remove(layout.OutRoot) && _inOrder.Count >= PlanGraph.CommandsKept)
        {
            _inOrder.Clear();
        }

        if (problems.Count == 0 && !goals.Any(goal => goal.HoldsCode))
        {
            _inOrder[layout.OutRoot] = goals;
        }

        return problems;
    }

    // The goals last found in order, by their configuration.
    private readonly Dictionary<string, IReadOnlyList<BuildAction>> _inOrder = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether <paramref name="action"/> is current by the graph: its key, the actions it reads and every file it read or
    /// wrote are as when it was last recorded. The actions it reads must have been handled in this build first.
    /// </summary>
    public async Task<bool> IsCurrentAsync(BuildAction action, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(action);
        SetKey(action);
        return await _engine.IsGreenAsync(NodeOf(action), cancel).ConfigureAwait(false);
    }

    /// <summary>
    /// Records <paramref name="action"/> after it was made or found current: its dependencies, and the digests of its
    /// outputs as its value, so an action whose outputs come out the same changes nothing above it.
    /// </summary>
    public async Task RecordAsync(BuildAction action, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(action);
        SetKey(action);
        var discovered = action.Depfile is { } depfile && File.Exists(action.Full(depfile))
            ? Depfiles.Inputs(await File.ReadAllTextAsync(action.Full(depfile), cancel).ConfigureAwait(false))
            : [];
        var files = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in action.Inputs.Concat(discovered).Concat(action.Outputs).Select(action.Full))
        {
            if (seen.Add(path))
            {
                files.Add(path);
            }
        }

        // The action just wrote its outputs; what this build knew of them is from before.
        foreach (var output in action.Outputs.Select(action.Full))
        {
            await _engine.RefreshInputAsync(new NodeKey(FileKind, output), cancel).ConfigureAwait(false);
        }

        var dependencies = new List<NodeKey> { KeyOf(action) };
        dependencies.AddRange(action.Prerequisites.Select(NodeOf));
        var code = CodeFilesOf(action, files);
        dependencies.AddRange(_digests.ProgramsOf(action).Where(tool => !seen.Contains(tool)).Select(tool => new NodeKey(ToolKind, tool)));
        dependencies.AddRange(files.Select(file => new NodeKey(code.Contains(file) ? CodeKind : FileKind, file)));
        var outputs = new StringBuilder();
        foreach (var output in action.Outputs.Select(action.Full))
        {
            outputs.Append(output).Append('\0').Append(_digests.Of(output) ?? "missing").Append('\n');
        }

        await _engine.RecordAsync(NodeOf(action), dependencies, ContentHash.FromString(outputs.ToString()), cancel).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes what changed in the graph back, in one transaction; once a day all of it, without the actions no command
    /// asked for in <see cref="UnusedFor"/> and the files and keys only they depended on.
    /// </summary>
    public void Save(DateTimeOffset? now = null)
    {
        var seconds = (now ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
        var changes = _engine.Changes;
        if (_stored is { } stored && seconds - stored.Written < (long)PartlyFor.TotalSeconds &&
            !_commands.Exists(command => IsForgotten(command.Seconds, seconds)) && File.Exists(_path))
        {
            if (changes == _asStored)
            {
                KeepForNext(this);
                return;
            }

            if (_engine.SnapshotOfUnsaved() is { } unsaved &&
                CadreCelesteStore.Update(_path, unsaved with { Extra = Entries(stored.Written) }, stored.Generation) is { } generation)
            {
                IsStoredAs(generation, stored.Written, changes);
                KeepForNext(this);
                return;
            }
        }

        SaveWhole(seconds, changes);
    }

    private void SaveWhole(long now, long changes)
    {
        var whole = _engine.Snapshot();
        var pruned = Pruned(whole, now);
        // Only what the file does not say is written, so it is read again: this happens once a day, and memory holds it once.
        var baseline = _stored is { } stored ? Baseline(stored.Generation) : null;
        var generation = CadreCelesteStore.Save(_path, pruned, baseline);
        if (pruned.Focus is not null)
        {
            // Memory holds a part of the graph and the file all of it, so neither stands for the other.
            _stored = null;
            return;
        }

        IsStoredAs(generation, now, changes);
        KeepForNext(whole.Nodes.Count == pruned.Nodes.Count ? this : WithoutUnused(pruned with { Generation = generation }));
    }

    // changes is the engine's Changes from before the snapshot that was written.
    private void IsStoredAs(long generation, long written, long changes)
    {
        _stored = (generation, written);
        _asStored = changes;
        _engine.MarkSaved(changes);
    }

    private GraphSnapshot? Baseline(long generation)
    {
        try
        {
            return File.Exists(_path) && CadreCelesteStore.Load(_path) is { } stored && stored.Generation == generation ? stored : null;
        }
        catch (Exception problem) when (problem is InvalidDataException or SqliteException or IOException or FormatException)
        {
            return null;
        }
    }

    private void KeepForNext(ActionGraph graph)
    {
        graph._planner.Forget();
        WarmGraphs.Give(_path, graph);
    }

    // What the file no longer has must not stay in the memory of a daemon that runs for weeks either.
    private ActionGraph WithoutUnused(GraphSnapshot pruned)
    {
        var graph = new ActionGraph(_path, _digests);
        graph.Restore(pruned);
        return graph;
    }

    // The graph as a file of this generation has it.
    private void Restore(GraphSnapshot snapshot)
    {
        _engine.RestoreMetadata(snapshot);
        // A file of Tazel 0.8.3 or older does not say when it was written whole, so it soon is.
        _ = long.TryParse(snapshot.Extra.GetValueOrDefault(WrittenEntry), System.Globalization.CultureInfo.InvariantCulture, out var written);
        IsStoredAs(snapshot.Generation, written, _engine.Changes);
        _commands.AddRange(ParseCommands(snapshot.Extra.GetValueOrDefault(CommandsEntry)));
    }

    private Dictionary<string, string> Entries(long written) => new(StringComparer.Ordinal)
    {
        [CommandsEntry] = string.Join(';', _commands.Select(command => $"{command.Revision}:{command.Seconds}")),
        [WrittenEntry] = written.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    // Whether the file is still what this graph was loaded from or saved to: another Tazel may have written it, or
    // tazel clean removed it.
    private bool IsAsStored() => _stored is { Generation: not 0 } stored && CadreCelesteStore.GenerationOf(_path) == stored.Generation;

    // Whether a command ran so long ago that what only it asked for goes.
    private static bool IsForgotten(long command, long now) => now - command >= (long)UnusedFor.TotalSeconds;

    private GraphSnapshot Pruned(GraphSnapshot snapshot, long now)
    {
        _commands.RemoveAll(command => IsForgotten(command.Seconds, now));
        var recent = _commands;
        // An action or plan node last verified before the first recent command was not asked for by any of them.
        var cutoff = recent.Count == 0 ? long.MaxValue : recent.Min(command => command.Revision);
        var kept = snapshot.Nodes
            .Where(node => node.Key.Kind is ActionKind or PlanGraph.PlanKind && node.VerifiedAt >= cutoff)
            .ToList();
        var keptActionIds = kept
            .Where(node => node.Key.Kind == ActionKind)
            .Select(node => node.Key.Name)
            .ToHashSet(StringComparer.Ordinal);
        var referenced = kept.SelectMany(node => node.Dependencies).ToHashSet();
        var others = snapshot.Nodes.Where(node => node.Key.Kind switch
        {
            ActionKind or PlanGraph.PlanKind => false,
            KeyKind => keptActionIds.Contains(node.Key.Name),
            _ => referenced.Contains(node.Key),
        });
        return snapshot with
        {
            Nodes = [.. kept, .. others],
            Extra = Entries(now),
        };
    }

    private static IEnumerable<(long Revision, long Seconds)> ParseCommands(string? text)
    {
        foreach (var entry in (text ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = entry.Split(':');
            if (parts.Length == 2 && long.TryParse(parts[0], System.Globalization.CultureInfo.InvariantCulture, out var revision) &&
                long.TryParse(parts[1], System.Globalization.CultureInfo.InvariantCulture, out var seconds))
            {
                yield return (revision, seconds);
            }
        }
    }

    // The sources and headers of the module itself among files, when the action reads nothing but their code. What a build
    // writes is watched by its bytes, as is a file from elsewhere, which nobody edits between builds.
    private HashSet<string> CodeFilesOf(BuildAction action, List<string> files)
    {
        if (!action.ReadsCode)
        {
            return [];
        }

        var outputs = action.Outputs.Select(action.Full).ToHashSet(StringComparer.Ordinal);
        var code = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files.Where(file => !outputs.Contains(file)))
        {
            var relative = Path.GetRelativePath(action.Directory, file).Replace('\\', '/');
            if (Path.IsPathRooted(relative) || relative.StartsWith("../", StringComparison.Ordinal))
            {
                continue;
            }

            if (_digests.CodeOf(file) is not { ReadsBytes: false })
            {
                // It takes other files in as bytes, or may do so, and which ones is not known here.
                return [];
            }

            if (Planner.LanguageOf(file) is not (null or SourceLanguage.Assembly) && !relative.StartsWith(".tazel/", StringComparison.Ordinal))
            {
                code.Add(file);
            }
        }

        return code;
    }

    // The two never meet: a digest of the bytes says so.
    private string CodeOrBytes(string path) => _digests.CodeOf(path)?.Digest ?? "bytes:" + _digests.Of(path);

    private static NodeKey KeyOf(BuildAction action) => new(KeyKind, ActionStore.IdOf(action));

    // The action's key is an input set by the build itself; the same key as before is no change.
    private void SetKey(BuildAction action) => _engine.SetInput(KeyOf(action), null, 
        ContentHash.FromString($"{KeyVersion}{action.Key}\n{string.Join('\n', _digests.ProgramsOf(action))}"));

    // The paths of the programs are part of it, since another one may come first on PATH now. Another version than the last makes every action ask the action cache once: graphs of Tazel 0.8 do not know the programs.
    private const string KeyVersion = "2\n";

    // The file's state by its stamp: the old hash when the stamp did not move, else its digest.
    private (object? Value, ContentHash Hash, string? Stamp) Resolve(
        string path, string? previousStamp, ContentHash previousHash, Func<string, string> digestOf)
    {
        if (FileStamps.Of(path) is not var (stamp, touched))
        {
            return (null, ContentHash.FromString("missing"), "missing");
        }

        if (previousStamp == stamp)
        {
            return (null, previousHash, stamp);
        }

        _digests.Forget(path);
        var digest = digestOf(path);
        var racy = DateTime.UtcNow - touched < RacyWindow;
        return (digest, ContentHash.FromString(digest), racy ? null : stamp);
    }
}

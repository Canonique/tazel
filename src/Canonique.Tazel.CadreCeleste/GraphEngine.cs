// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.CadreCeleste.FocusCeleste;

namespace Canonique.Tazel.CadreCeleste;

/// <summary>Evaluation context passed to node evaluators for dynamic dependency reads.</summary>
public interface IEvaluationContext
{
    /// <summary>Evaluates and records <paramref name="key"/> as an ordered dependency of the current node.</summary>
    ValueTask<TValue> GetAsync<TValue>(NodeKey key);

    /// <summary>Evaluates and records <paramref name="key"/> as an ordered dependency of the current node.</summary>
    ValueTask<TValue> GetAsync<TValue>(NodeKey key, CancellationToken cancel);

    /// <summary>Evaluates and records <paramref name="key"/> as an ordered dependency, returning the untyped value.</summary>
    ValueTask<object?> GetAsync(NodeKey key);

    /// <summary>Evaluates and records <paramref name="key"/> as an ordered dependency, returning the untyped value.</summary>
    ValueTask<object?> GetAsync(NodeKey key, CancellationToken cancel);
}

/// <summary>
/// Demand-driven, revision-based incremental evaluation engine with ordered dynamic dependencies,
/// content-hash change pruning, async evaluation without restarts, and no eager reverse-edge fanout.
/// </summary>
public sealed class GraphEngine
{
    /// <summary>Async evaluator function registered for a node kind.</summary>
    public delegate ValueTask<object?> NodeEvaluator(NodeKey key, IEvaluationContext context, CancellationToken cancel);

    /// <summary>
    /// Lazy resolver for unknown inputs of a node kind. It gets the stamp and hash the input had when last checked (null
    /// and zero for one never seen) and returns the value, its hash, and a new stamp: cheap metadata, such as a file's size
    /// and modification time, from which the next check may conclude without reading content that nothing changed.
    /// </summary>
    public delegate ValueTask<(object? Value, ContentHash Hash, string? Stamp)> InputResolver(
        NodeKey key, string? previousStamp, ContentHash previousHash, CancellationToken cancel);

    private readonly KeyInterner _interner = new();
    private readonly ConcurrentDictionary<string, NodeEvaluator> _evaluators = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, InputResolver> _inputResolvers = new(StringComparer.Ordinal);
    private readonly Lock _stateGate = new();
    private readonly Dictionary<int, NodeRecord> _nodes = [];
    private readonly Lock _flightGate = new();
    private readonly Dictionary<(int Id, long Revision), InFlightNode> _inFlight = [];
    private readonly Dictionary<int, Dictionary<int, int>> _waitingOn = [];

    private long _revision = 1;
    private long _changes;

    // What a file of the graph does not say yet: these nodes, or everything. Under _stateGate.
    private readonly HashSet<int> _unsaved = [];
    private bool _allUnsaved = true;

    private long _greenHits;
    private long _redEvaluations;
    private long _prunedEvaluations;
    private FocusPlan? _focusPlan;

    // While focused: the files whose nodes were dropped or lie at the boundary, and the hash of every dropped node by the
    // hash of its key. A sealed node stands for them; when one comes back different, the boundary is opened.
    private VerificationSet _verificationSet = VerificationSet.Empty;
    private readonly Dictionary<ContentHash, ContentHash> _sealed = [];

    // Calls and evaluations that hold node IDs outside _stateGate, counted under it: pruning renumbers IDs.
    private int _operations;

    /// <summary>When false (<c>--notrack-inc-state</c>), dependency lists are not retained and every evaluation runs fresh.</summary>
    public bool TrackIncrementalState { get; set; } = true;

    /// <summary>Current global revision counter.</summary>
    public long Revision => Volatile.Read(ref _revision);

    /// <summary>
    /// Grows whenever something changes that a stored graph says: a node comes or goes, or its hash, stamp, error,
    /// dependencies or <c>changedAt</c> become others, or it is made again from something that changed. While it stays the
    /// same, the graph says what it said before; that more was verified does not count.
    /// </summary>
    public long Changes => Volatile.Read(ref _changes);

    /// <summary>Active Focus Celeste plan, or null when unfocused.</summary>
    public FocusPlan? ActiveFocusPlan
    {
        get
        {
            lock (_stateGate)
            {
                return _focusPlan;
            }
        }
    }

    /// <summary>
    /// Applies Focus Celeste pruning to the in-memory graph for <paramref name="workingSet"/>, sealing frontier nodes,
    /// evicting pruned nodes behind the frontier, and returning the summary plan plus compact verification set. The set
    /// keeps the files of earlier passes: their nodes are not in the graph any more to be found again.
    /// </summary>
    /// <exception cref="InvalidOperationException">An evaluation is running; see <see cref="TryApplyFocus"/>.</exception>
    public (FocusPlan Plan, VerificationSet VerificationSet) ApplyFocus(WorkingSet workingSet, string? moduleRoot = null) =>
        TryApplyFocus(workingSet, moduleRoot, out var plan, out var verificationSet)
            ? (plan, verificationSet)
            : throw new InvalidOperationException("Focus Celeste prunes between builds, and an evaluation is still running");

    /// <summary>
    /// <see cref="ApplyFocus"/>, or false with the graph as it was while an evaluation is running, one whose caller was
    /// canceled included. Focusing only saves memory, so leaving it for the next build is always right.
    /// </summary>
    public bool TryApplyFocus(
        WorkingSet workingSet,
        string? moduleRoot,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out FocusPlan? plan,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out VerificationSet? verificationSet)
    {
        ArgumentNullException.ThrowIfNull(workingSet);
        lock (_stateGate)
        {
            if (_operations > 0)
            {
                plan = null;
                verificationSet = null;
                return false;
            }

            if (!workingSet.IsActive)
            {
                ClearFocusLocked();
            }

            (plan, verificationSet) = FocusPruner.Prune(_nodes, _interner, workingSet, moduleRoot, _verificationSet, _sealed);
            ChangedAllLocked();
            _focusPlan = workingSet.IsActive ? plan : null;
            _verificationSet = verificationSet;
            return true;
        }
    }

    /// <summary>
    /// <paramref name="tracked"/> with every file the graph holds now that <paramref name="workingSet"/> does not cover: for
    /// a focused build that ends without pruning, whose evaluations may have read files for the first time.
    /// </summary>
    public VerificationSet TrackFiles(WorkingSet workingSet, string? moduleRoot, VerificationSet tracked)
    {
        ArgumentNullException.ThrowIfNull(workingSet);
        ArgumentNullException.ThrowIfNull(tracked);
        lock (_stateGate)
        {
            _verificationSet = FocusPruner.Track(_nodes, _interner, workingSet, new FocusPaths(moduleRoot), tracked);
            return _verificationSet;
        }
    }

    /// <summary>
    /// Clears Focus Celeste state and evicts sealed frontier nodes (whose dependency lists were cleared during pruning)
    /// so they re-evaluate cleanly or restore from SQLite on the next build.
    /// </summary>
    public void ClearFocus()
    {
        lock (_stateGate)
        {
            ClearFocusLocked();
        }
    }

    private void ClearFocusLocked()
    {
        foreach (var id in _nodes.Where(entry => entry.Value.IsFrontier).Select(entry => entry.Key).ToList())
        {
            _nodes.Remove(id);
        }

        ChangedAllLocked();
        _focusPlan = null;
        _verificationSet = VerificationSet.Empty;
        _sealed.Clear();
    }

    // A node pruning dropped is in the graph again with hash. Sealed nodes were made from what it was then, and do not
    // say from which nodes: when it is another now, all of them go.
    private void CheckSealedLocked(NodeKey key, ContentHash hash)
    {
        if (_sealed.Count > 0 && _sealed.TryGetValue(FocusPruner.SealedKeyOf(key), out var before) && before != hash)
        {
            ClearFocusLocked();
        }
    }

    private Operation Enter()
    {
        lock (_stateGate)
        {
            _operations++;
        }

        return new Operation(this);
    }

    private readonly record struct Operation(GraphEngine Engine) : IDisposable
    {
        public void Dispose()
        {
            lock (Engine._stateGate)
            {
                Engine._operations--;
            }
        }
    }

    /// <summary>Registers an async evaluator for all nodes of <paramref name="kind"/>.</summary>
    public void Register(string kind, NodeEvaluator evaluator)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentNullException.ThrowIfNull(evaluator);
        _evaluators[kind] = evaluator;
    }

    /// <summary>Registers a lazy resolver for unknown inputs of <paramref name="kind"/>.</summary>
    public void RegisterInputResolver(string kind, InputResolver resolver)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentNullException.ThrowIfNull(resolver);
        _inputResolvers[kind] = resolver;
    }

    /// <summary>
    /// Sets an input node's value. Advances the global revision only if the content hash changed,
    /// so saving an unchanged file invalidates nothing.
    /// </summary>
    public bool SetInput(NodeKey key, object? value) => SetInput(key, value, ContentHash.FromValue(value));

    /// <summary>
    /// Sets an input node's value with an explicit content hash. Advances the global revision only if the hash changed.
    /// </summary>
    public bool SetInput(NodeKey key, object? value, ContentHash contentHash)
    {
        lock (_stateGate)
        {
            var id = _interner.Intern(key);
            CheckSealedLocked(key, contentHash);
            // The same content as before is no change, also for an input that was unknown (after a restore): it becomes
            // known again without a new revision.
            if (_nodes.TryGetValue(id, out var existing) && existing.IsInput && existing.Hash == contentHash &&
                (existing.ValuePresent || existing.Unknown))
            {
                existing.Value = value;
                existing.ValuePresent = true;
                existing.Unknown = false;
                existing.VerifiedAt = _revision;
                return false;
            }

            var nextRev = ++_revision;
            ChangedLocked(id);
            _nodes[id] = new NodeRecord
            {
                Id = id,
                IsInput = true,
                Unknown = false,
                Value = value,
                ValuePresent = true,
                Hash = contentHash,
                ChangedAt = nextRev,
                VerifiedAt = nextRev,
                Dependencies = [],
            };
            return true;
        }
    }

    /// <summary>Marks one input node as unknown so it is lazily checked when next read.</summary>
    public void MarkInputUnknown(NodeKey key)
    {
        lock (_stateGate)
        {
            if (_interner.TryGetId(key, out var id) && _nodes.TryGetValue(id, out var node) && node.IsInput)
            {
                node.Unknown = true;
                _revision++;
            }
        }
    }

    /// <summary>Marks every input node as unknown (e.g. after a restart or watcher overflow).</summary>
    public void MarkAllInputsUnknown()
    {
        lock (_stateGate)
        {
            var touched = false;
            foreach (var node in _nodes.Values)
            {
                if (node.IsInput)
                {
                    node.Unknown = true;
                    touched = true;
                }
            }

            if (touched)
            {
                _revision++;
            }
        }
    }

    /// <summary>Drops cached non-input values while retaining their hashes and dependencies for pruning.</summary>
    public void DiscardAnalysisCache() => DiscardValues((_, _) => true);

    /// <summary>
    /// Drops the values <paramref name="discard"/> names, of nodes that are no inputs, and retains their hashes and
    /// dependencies. A node keeps its value only as long as what it depends on does not change.
    /// </summary>
    public void DiscardValues(Func<NodeKey, object?, bool> discard)
    {
        ArgumentNullException.ThrowIfNull(discard);
        lock (_stateGate)
        {
            foreach (var node in _nodes.Values)
            {
                if (!node.IsInput && node.ValuePresent && discard(_interner.GetKey(node.Id), node.Value))
                {
                    node.Value = null;
                    node.ValuePresent = false;
                }
            }
        }
    }

    /// <summary>Evaluates <paramref name="key"/> at the current revision.</summary>
    public ValueTask<TValue> GetAsync<TValue>(NodeKey key) => GetAsync<TValue>(key, CancellationToken.None);

    /// <summary>Evaluates <paramref name="key"/> at the current revision.</summary>
    public async ValueTask<TValue> GetAsync<TValue>(NodeKey key, CancellationToken cancel)
    {
        var value = await GetAsync(key, cancel).ConfigureAwait(false);
        return value is null ? default! : (TValue)value;
    }

    /// <summary>Evaluates <paramref name="key"/> at the current revision, returning the untyped value.</summary>
    public ValueTask<object?> GetAsync(NodeKey key) => GetAsync(key, CancellationToken.None);

    /// <summary>Evaluates <paramref name="key"/> at the current revision, returning the untyped value.</summary>
    public async ValueTask<object?> GetAsync(NodeKey key, CancellationToken cancel)
    {
        using var operation = Enter();
        var record = await EvaluateInternalAsync(key, Revision, ImmutableList<int>.Empty, cancel).ConfigureAwait(false);
        if (record.Error is not null)
        {
            throw record.Error;
        }

        return record.Value;
    }

    /// <summary>
    /// Whether the node <paramref name="key"/>, recorded by <see cref="RecordAsync(NodeKey, IReadOnlyList{NodeKey}, ContentHash)"/> or an evaluation, is green at the
    /// current revision: every dependency it recorded is unchanged since it was last verified. Inputs are checked (through
    /// their resolver when unknown); a dependency that is not an input must already be verified at this revision, or the
    /// answer is no. Nothing is evaluated. A green node is verified at this revision; a node never recorded is not green.
    /// </summary>
    public ValueTask<bool> IsGreenAsync(NodeKey key) => IsGreenAsync(key, CancellationToken.None);

    /// <inheritdoc cref="IsGreenAsync(NodeKey)"/>
    public async ValueTask<bool> IsGreenAsync(NodeKey key, CancellationToken cancel)
    {
        using var operation = Enter();
        var revision = Revision;
        if (RecordedNode(key) is not { } node)
        {
            return false;
        }

        if (node.VerifiedAt == revision)
        {
            return true;
        }

        // Most of what an action reads was looked at for another one before it, such as the headers of the system: those are
        // passed under one lock, and only the others are asked for one by one.
        for (var at = 0; at < node.Dependencies.Length; at++)
        {
            bool? unchanged;
            lock (_stateGate)
            {
                unchanged = SkipUnchangedLocked(node, ref at, revision);
            }

            unchanged ??= await IsUnchangedForAsync(node.Dependencies[at], node.VerifiedAt, revision, cancel).ConfigureAwait(false);
            if (!unchanged.Value)
            {
                return false;
            }
        }

        lock (_stateGate)
        {
            if (!TryVerifyLocked(node, revision))
            {
                return false;
            }
        }

        Interlocked.Increment(ref _greenHits);
        return true;
    }

    // The node of key as recorded by an evaluation or RecordAsync, without an error; null for anything else.
    private NodeRecord? RecordedNode(NodeKey key)
    {
        if (!TrackIncrementalState || !_interner.TryGetId(key, out var id))
        {
            return null;
        }

        lock (_stateGate)
        {
            return _nodes.TryGetValue(id, out var node) && !node.IsInput && node.Error is null && node.Evaluated
                ? node
                : null;
        }
    }

    // Moves at past the dependencies of node that are known in this revision and did not change since node was verified: true
    // at the end of them, false at one that did change, and null at one that IsUnchangedForAsync has to look at.
    private bool? SkipUnchangedLocked(NodeRecord node, ref int at, long revision)
    {
        for (; at < node.Dependencies.Length; at++)
        {
            if (!_nodes.TryGetValue(node.Dependencies[at], out var dependency) || dependency.IsFrontier || dependency.Unknown ||
                (dependency.VerifiedAt != revision && !dependency.IsInput))
            {
                return null;
            }

            // An input that is known needs no resolver, whichever revision it was looked at in.
            dependency.VerifiedAt = revision;
            if (dependency.ChangedAt > node.VerifiedAt)
            {
                return false;
            }
        }

        return true;
    }

    // Whether the dependency depId has not changed since verifiedAt: an input is checked now; anything else must already
    // be verified at this revision.
    private async ValueTask<bool> IsUnchangedForAsync(int depId, long verifiedAt, long revision, CancellationToken cancel)
    {
        NodeRecord? dependency;
        lock (_stateGate)
        {
            _nodes.TryGetValue(depId, out dependency);
        }

        if (dependency is { IsFrontier: true })
        {
            lock (_stateGate)
            {
                dependency.VerifiedAt = revision;
            }

            return dependency.ChangedAt <= verifiedAt;
        }

        var depKey = _interner.GetKey(depId);
        var isInput = dependency is null ? _inputResolvers.ContainsKey(depKey.Kind) : dependency.IsInput;
        if (isInput)
        {
            dependency = await EvaluateInternalAsync(depKey, revision, ImmutableList<int>.Empty, cancel).ConfigureAwait(false);
        }

        return dependency is not null && (isInput || dependency.VerifiedAt == revision) && dependency.ChangedAt <= verifiedAt;
    }

    /// <summary>
    /// Checks the input <paramref name="key"/> again through its resolver within the current revision, for a file that
    /// was just written by an action of this build: when its content changed, its <c>changedAt</c> becomes the current
    /// revision. Unlike <see cref="MarkInputUnknown"/>, the revision does not move, so what was verified in it stays so,
    /// except what was verified against the content the file had before: that, and what is above it, is not green until
    /// it is made or checked again.
    /// </summary>
    public ValueTask RefreshInputAsync(NodeKey key) => RefreshInputAsync(key, CancellationToken.None);

    /// <inheritdoc cref="RefreshInputAsync(NodeKey)"/>
    public async ValueTask RefreshInputAsync(NodeKey key, CancellationToken cancel)
    {
        using var operation = Enter();
        var id = _interner.Intern(key);
        NodeRecord? input;
        ContentHash before = default;
        lock (_stateGate)
        {
            if (!_nodes.TryGetValue(id, out input) || !input.IsInput)
            {
                input = null;
            }
            else
            {
                input.Unknown = true;
                before = input.Hash;
            }
        }

        var revision = Revision;
        if (input is null)
        {
            await EvaluateInternalAsync(key, revision, ImmutableList<int>.Empty, cancel).ConfigureAwait(false);
            return;
        }

        await VerifyInputAsync(key, input, revision, cancel).ConfigureAwait(false);
        lock (_stateGate)
        {
            if (input.Hash != before && input.ReadAt >= revision)
            {
                UnverifyReadersLocked(id, revision);
            }
        }
    }

    // Ends a green walk: marks node verified at revision, and what it depends on as read in it, unless what it depends on
    // is no longer as the walk found it, because an input it had passed was written while it went on to the next ones.
    // Under _stateGate.
    private bool TryVerifyLocked(NodeRecord node, long revision)
    {
        foreach (var depId in node.Dependencies)
        {
            if (!_nodes.TryGetValue(depId, out var dependency) || dependency.ChangedAt > node.VerifiedAt ||
                (!dependency.IsInput && dependency.VerifiedAt < revision))
            {
                return false;
            }

            // Also when a later one ends the walk: at worst UnverifyReadersLocked then looks for readers that are not there.
            dependency.ReadAt = Math.Max(dependency.ReadAt, revision);
        }

        node.VerifiedAt = revision;
        return true;
    }

    private void MarkReadLocked(IEnumerable<int> dependencies, long revision)
    {
        foreach (var depId in dependencies)
        {
            if (_nodes.TryGetValue(depId, out var dependency) && dependency.ReadAt < revision)
            {
                dependency.ReadAt = revision;
            }
        }
    }

    // The input changed was rewritten after a node was verified against what it held before, which the revision cannot
    // tell apart: its changedAt is not above such a node's verifiedAt. Those nodes, and the ones above them, are put back
    // before this revision. It takes a walk of the graph, which only this case pays for: an action reading a file that
    // an action it does not depend on writes. Under _stateGate.
    private void UnverifyReadersLocked(int changed, long revision)
    {
        var stale = new HashSet<int> { changed };
        bool found;
        do
        {
            found = false;
            foreach (var node in _nodes.Values)
            {
                if (!node.IsInput && node.VerifiedAt >= revision && Array.Exists(node.Dependencies, stale.Contains))
                {
                    node.VerifiedAt = revision - 1;
                    stale.Add(node.Id);
                    found = true;
                }
            }
        }
        while (found);
    }

    /// <summary>
    /// Records the node <paramref name="key"/> as computed outside the engine at the current revision, such as an action
    /// that just ran: <paramref name="dependencies"/> in order, and the hash of its result. Input dependencies are checked
    /// now, so their state is the one the result was made from. When the hash equals the one recorded before, the node's
    /// <c>changedAt</c> stays, and the nodes above it see no change (early cutoff).
    /// </summary>
    public ValueTask RecordAsync(NodeKey key, IReadOnlyList<NodeKey> dependencies, ContentHash hash) =>
        RecordAsync(key, dependencies, hash, CancellationToken.None);

    /// <inheritdoc cref="RecordAsync(NodeKey, IReadOnlyList{NodeKey}, ContentHash)"/>
    public async ValueTask RecordAsync(NodeKey key, IReadOnlyList<NodeKey> dependencies, ContentHash hash, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(dependencies);
        using var operation = Enter();
        var revision = Revision;
        var read = new List<(int Id, ContentHash? Hash)>(dependencies.Count);
        foreach (var dependency in dependencies)
        {
            ContentHash? found = null;
            if (_inputResolvers.ContainsKey(dependency.Kind))
            {
                var input = await EvaluateInternalAsync(dependency, revision, ImmutableList<int>.Empty, cancel).ConfigureAwait(false);
                lock (_stateGate)
                {
                    found = input.Hash;
                }
            }

            read.Add((_interner.Intern(dependency), found));
        }

        var id = _interner.Intern(key);
        NodeRecord? previous;
        lock (_stateGate)
        {
            _nodes.TryGetValue(id, out previous);
        }

        // Recomputed outside the engine: red, and pruned when its hash comes out the same.
        Interlocked.Increment(ref _redEvaluations);
        StoreEvaluatedRecord(id, previous is { IsInput: false } ? previous : null, revision, hash, null, hash, read);
    }

    /// <summary>Captures a point-in-time introspection snapshot for <c>tazel dump</c>.</summary>
    public GraphSnapshot Snapshot()
    {
        lock (_stateGate)
        {
            return SnapshotLocked(_nodes.Values);
        }
    }

    /// <summary>
    /// The nodes that became others since <see cref="MarkSaved"/>, for a file that holds the graph as it was then; null when
    /// only the whole graph will do, as after a restore or while a focus is on. The file learns nothing of nodes that were
    /// only verified again.
    /// </summary>
    public GraphSnapshot? SnapshotOfUnsaved()
    {
        lock (_stateGate)
        {
            return _allUnsaved || _focusPlan is not null ? null : SnapshotLocked(_unsaved.Select(id => _nodes[id]));
        }
    }

    /// <summary>
    /// Says that a file holds the graph as it was when <see cref="Changes"/> was <paramref name="changes"/>, read before the
    /// snapshot was taken. When more changed since, as by an evaluation that outlived a cancelled command, everything stays
    /// unsaved: written twice is better than not at all.
    /// </summary>
    public void MarkSaved(long changes)
    {
        lock (_stateGate)
        {
            if (changes == _changes)
            {
                _unsaved.Clear();
                _allUnsaved = false;
            }
        }
    }

    private GraphSnapshot SnapshotLocked(IEnumerable<NodeRecord> nodes)
    {
        var entries = nodes.Select(node => new GraphNodeSnapshot(
            _interner.GetKey(node.Id),
            node.IsInput,
            node.ChangedAt,
            node.VerifiedAt,
            node.Hash,
            node.ValuePresent,
            node.Error?.Message,
            Array.ConvertAll(node.Dependencies, _interner.GetKey),
            node.Stamp)
        {
            IsFrontier = node.IsFrontier,
        }).ToList();
        return new GraphSnapshot(
            _revision,
            Volatile.Read(ref _greenHits),
            Volatile.Read(ref _redEvaluations),
            Volatile.Read(ref _prunedEvaluations),
            entries)
        {
            Focus = _focusPlan,
        };
    }

    /// <summary>
    /// Restores persisted node metadata (revisions, content hashes, and ordered dependency edges) from a
    /// <see cref="GraphSnapshot"/> on cold daemon startup. Values remain evicted until re-evaluated or re-supplied. A node
    /// Focus Celeste sealed is left out: without its dependencies nothing could tell whether it is current.
    /// </summary>
    public void RestoreMetadata(GraphSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_stateGate)
        {
            if (snapshot.Revision > _revision)
            {
                _revision = snapshot.Revision;
            }

            ChangedAllLocked();
            foreach (var node in snapshot.Nodes.Where(node => !node.IsFrontier))
            {
                var id = _interner.Intern(node.Key);
                var depIds = new int[node.Dependencies.Count];
                for (var i = 0; i < node.Dependencies.Count; i++)
                {
                    depIds[i] = _interner.Intern(node.Dependencies[i]);
                }

                _nodes[id] = new NodeRecord
                {
                    Id = id,
                    IsInput = node.IsInput,
                    Unknown = false,
                    Value = null,
                    ValuePresent = false,
                    Error = node.ErrorMessage is null ? null : new InvalidOperationException(node.ErrorMessage),
                    Hash = node.Hash,
                    ChangedAt = node.ChangedAt,
                    VerifiedAt = node.VerifiedAt,
                    Dependencies = depIds,
                    Stamp = node.Stamp,
                    Evaluated = !node.IsInput,
                };
            }

            foreach (var node in _nodes.Values)
            {
                MarkReadLocked(node.Dependencies, node.VerifiedAt);
            }
        }
    }

    private async Task<NodeRecord> EvaluateInternalAsync(
        NodeKey key, long targetRevision, ImmutableList<int> stack, CancellationToken cancel)
    {
        var id = _interner.Intern(key);
        var cycleIndex = stack.IndexOf(id);
        if (cycleIndex >= 0)
        {
            var chain = stack.Skip(cycleIndex).Append(id).Select(nodeId => _interner.GetKey(nodeId)).ToList();
            throw new CycleException(chain);
        }

        if (TryGetVerified(id, targetRevision, out var cached))
        {
            return cached;
        }

        var flightKey = (id, targetRevision);
        int? waiterId = stack.Count > 0 ? stack[^1] : null;
        var (flight, started) = AcquireFlight(flightKey, id, stack, waiterId);
        if (started)
        {
            _ = CompleteFlightAsync(flightKey, flight, id, key, targetRevision, stack.Add(id));
        }

        try
        {
            return await flight.Completion.Task.WaitAsync(cancel).ConfigureAwait(false);
        }
        finally
        {
            ReleaseFlight(flightKey, id, waiterId, flight);
        }
    }

    private (InFlightNode Flight, bool Started) AcquireFlight(
        (int Id, long Revision) flightKey, int id, ImmutableList<int> stack, int? waiterId)
    {
        lock (_flightGate)
        {
            if (waiterId is not null && TryFindCrossTaskCycle(id, stack) is { } crossCycle)
            {
                throw new CycleException(crossCycle);
            }

            if (waiterId is { } parentId)
            {
                AddWaitEdge(parentId, id);
            }

            var started = false;
            if (!_inFlight.TryGetValue(flightKey, out var flight) || flight.CancelRequested)
            {
                flight = new InFlightNode();
                _inFlight[flightKey] = flight;
                started = true;
            }

            flight.Waiters++;
            return (flight, started);
        }
    }

    private void ReleaseFlight((int Id, long Revision) flightKey, int id, int? waiterId, InFlightNode flight)
    {
        CancellationTokenSource? toCancel = null;
        lock (_flightGate)
        {
            if (waiterId is { } parentId)
            {
                RemoveWaitEdge(parentId, id);
            }

            flight.Waiters--;
            if (flight.Waiters == 0 && !flight.Completion.Task.IsCompleted)
            {
                flight.CancelRequested = true;
                if (_inFlight.TryGetValue(flightKey, out var active) && ReferenceEquals(active, flight))
                {
                    _inFlight.Remove(flightKey);
                }

                toCancel = flight.Cts;
            }
        }

        if (toCancel is not null)
        {
            try
            {
                toCancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The flight finished and disposed its token source before the cancellation ran.
            }
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Captures any evaluator failure to propagate it to all awaiting callers via TaskCompletionSource.")]
    private async Task CompleteFlightAsync(
        (int Id, long Revision) flightKey, InFlightNode flight, int id, NodeKey key, long targetRevision, ImmutableList<int> stack)
    {
        // The evaluation holds IDs of its own, also after everybody who waited for it was canceled.
        var operation = Enter();
        Action complete;
        try
        {
            var result = await ComputeNodeAsync(id, key, targetRevision, stack, flight.Cts.Token).ConfigureAwait(false);
            complete = () => flight.Completion.TrySetResult(result);
        }
        catch (OperationCanceledException)
        {
            complete = () => flight.Completion.TrySetCanceled(flight.Cts.Token);
        }
        catch (Exception error)
        {
            complete = () => flight.Completion.TrySetException(error);
        }

        lock (_flightGate)
        {
            if (_inFlight.TryGetValue(flightKey, out var active) && ReferenceEquals(active, flight))
            {
                _inFlight.Remove(flightKey);
            }
        }

        // Done with every ID before anybody hears of the result: whoever does may prune at once.
        operation.Dispose();
        complete();
        flight.Cts.Dispose();
    }

    private void AddWaitEdge(int fromId, int toId)
    {
        if (!_waitingOn.TryGetValue(fromId, out var targets))
        {
            targets = [];
            _waitingOn[fromId] = targets;
        }

        targets[toId] = targets.TryGetValue(toId, out var count) ? count + 1 : 1;
    }

    private void RemoveWaitEdge(int fromId, int toId)
    {
        if (!_waitingOn.TryGetValue(fromId, out var targets) || !targets.TryGetValue(toId, out var count))
        {
            return;
        }

        if (count <= 1)
        {
            targets.Remove(toId);
            if (targets.Count == 0)
            {
                _waitingOn.Remove(fromId);
            }
        }
        else
        {
            targets[toId] = count - 1;
        }
    }

    private List<NodeKey>? TryFindCrossTaskCycle(int startId, ImmutableList<int> stack)
    {
        var targets = new HashSet<int>(stack);
        var visited = new HashSet<int> { startId };
        var path = new List<int> { startId };
        if (!SearchWaitCycle(startId, targets, visited, path))
        {
            return null;
        }

        // The path ends at a node of the asking chain; what that chain asked for from there leads back to startId.
        path.InsertRange(0, stack.Skip(stack.IndexOf(path[^1])));
        return path.Select(nodeId => _interner.GetKey(nodeId)).ToList();
    }

    private bool SearchWaitCycle(int current, HashSet<int> targets, HashSet<int> visited, List<int> path)
    {
        if (!_waitingOn.TryGetValue(current, out var nextNodes))
        {
            return false;
        }

        foreach (var next in nextNodes.Keys)
        {
            if (targets.Contains(next))
            {
                path.Add(next);
                return true;
            }

            if (visited.Add(next))
            {
                path.Add(next);
                if (SearchWaitCycle(next, targets, visited, path))
                {
                    return true;
                }

                path.RemoveAt(path.Count - 1);
            }
        }

        return false;
    }

    private sealed class InFlightNode
    {
        public CancellationTokenSource Cts { get; } = new();

        public TaskCompletionSource<NodeRecord> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Waiters { get; set; }

        public bool CancelRequested { get; set; }
    }

    private bool TryGetVerified(int id, long targetRevision, out NodeRecord record)
    {
        lock (_stateGate)
        {
            if (_nodes.TryGetValue(id, out var existing) &&
                existing.VerifiedAt == targetRevision &&
                !existing.Unknown &&
                (existing.ValuePresent || existing.Error is not null))
            {
                record = existing;
                return true;
            }
        }

        record = null!;
        return false;
    }

    private async Task<NodeRecord> ComputeNodeAsync(
        int id, NodeKey key, long targetRevision, ImmutableList<int> stack, CancellationToken cancel)
    {
        NodeRecord? previous;
        lock (_stateGate)
        {
            _nodes.TryGetValue(id, out previous);
        }

        if (previous is { IsFrontier: true } && (previous.ValuePresent || previous.Error is not null))
        {
            Interlocked.Increment(ref _greenHits);
            lock (_stateGate)
            {
                previous.VerifiedAt = targetRevision;
            }

            return previous;
        }

        if (previous is { IsInput: true })
        {
            return await VerifyInputAsync(key, previous, targetRevision, cancel).ConfigureAwait(false);
        }

        // An input never seen before, such as a file read for the first time: it exists from this revision on.
        if (previous is null && !_evaluators.ContainsKey(key.Kind) && _inputResolvers.ContainsKey(key.Kind))
        {
            var fresh = new NodeRecord
            {
                Id = id,
                IsInput = true,
                Unknown = true,
                Hash = default,
                ChangedAt = targetRevision,
                VerifiedAt = 0,
                Dependencies = [],
            };
            lock (_stateGate)
            {
                if (!_nodes.TryGetValue(id, out var raced))
                {
                    _nodes[id] = fresh;
                    ChangedLocked(id);
                    raced = fresh;
                }

                fresh = raced;
            }

            // One that another evaluation put there first keeps the revision it came with.
            return await VerifyInputAsync(key, fresh, targetRevision, cancel).ConfigureAwait(false);
        }

        // A node known only by its hash (restored from the store, or its value discarded) still takes part in the green
        // walk, so pruning survives a restart and --discard-analysis-cache.
        if (TrackIncrementalState && previous is not null && (previous.ValuePresent || previous.Error is not null || previous.Evaluated))
        {
            if (await AreDependenciesGreenAsync(previous, targetRevision, stack, cancel).ConfigureAwait(false))
            {
                Interlocked.Increment(ref _greenHits);
                if (!previous.ValuePresent && previous.Error is null)
                {
                    // Green, but the value is gone: recompute it. Its dependencies are unchanged, so its hash comes out
                    // the same and the nodes above stay green.
                    return await RunEvaluatorAsync(id, key, previous, targetRevision, stack, cancel).ConfigureAwait(false);
                }

                lock (_stateGate)
                {
                    if (TryVerifyLocked(previous, targetRevision))
                    {
                        return previous;
                    }
                }
            }
        }

        return await RunEvaluatorAsync(id, key, previous, targetRevision, stack, cancel).ConfigureAwait(false);
    }

    private async Task<NodeRecord> VerifyInputAsync(
        NodeKey key, NodeRecord input, long targetRevision, CancellationToken cancel)
    {
        bool unknown;
        string? previousStamp;
        ContentHash previousHash;
        lock (_stateGate)
        {
            unknown = input.Unknown;
            previousStamp = input.Stamp;
            previousHash = input.Hash;
        }

        if (unknown)
        {
            if (!_inputResolvers.TryGetValue(key.Kind, out var resolver))
            {
                throw new InvalidOperationException($"no input resolver registered for unknown input '{key}'");
            }

            var (newValue, newHash, newStamp) = await resolver(key, previousStamp, previousHash, cancel).ConfigureAwait(false);
            lock (_stateGate)
            {
                CheckSealedLocked(key, newHash);
                var changed = newHash != input.Hash;
                if (changed || newStamp != input.Stamp)
                {
                    ChangedLocked(input.Id);
                }

                input.Value = newValue;
                input.ValuePresent = true;
                input.Hash = newHash;
                input.Stamp = newStamp;
                input.Unknown = false;
                input.VerifiedAt = targetRevision;
                if (changed)
                {
                    input.ChangedAt = targetRevision;
                }

                return input;
            }
        }

        lock (_stateGate)
        {
            input.VerifiedAt = targetRevision;
            return input;
        }
    }

    private async Task<bool> AreDependenciesGreenAsync(
        NodeRecord node, long targetRevision, ImmutableList<int> stack, CancellationToken cancel)
    {
        foreach (var depId in node.Dependencies)
        {
            var depKey = _interner.GetKey(depId);
            var depRecord = await EvaluateInternalAsync(depKey, targetRevision, stack, cancel).ConfigureAwait(false);
            if (depRecord.ChangedAt > node.VerifiedAt)
            {
                return false;
            }
        }

        return true;
    }

    private async Task<NodeRecord> RunEvaluatorAsync(
        int id, NodeKey key, NodeRecord? previous, long targetRevision, ImmutableList<int> stack, CancellationToken cancel)
    {
        if (!_evaluators.TryGetValue(key.Kind, out var evaluator))
        {
            throw new InvalidOperationException($"no evaluator or input registered for node '{key}'");
        }

        Interlocked.Increment(ref _redEvaluations);
        var recordedDeps = new List<(int Id, ContentHash? Hash)>();
        var context = new RecordingContext(this, targetRevision, stack, recordedDeps);

        object? value = null;
        Exception? error = null;
        ContentHash hash;
        try
        {
            value = await evaluator(key, context, cancel).ConfigureAwait(false);
            hash = ContentHash.FromValue(value);
        }
        catch (Exception ex) when (ex is not CycleException and not OperationCanceledException)
        {
            error = ex;
            hash = ContentHash.FromString($"ERROR:{ex.GetType().FullName}:{ex.Message}");
        }

        return StoreEvaluatedRecord(id, previous, targetRevision, value, error, hash, recordedDeps);
    }

    private NodeRecord StoreEvaluatedRecord(
        int id, NodeRecord? previous, long targetRevision, object? value, Exception? error, ContentHash hash,
        List<(int Id, ContentHash? Hash)> recordedDeps)
    {
        lock (_stateGate)
        {
            CheckSealedLocked(_interner.GetKey(id), hash);
            // Made from a file that was rewritten since: the caller gets the value, and the next one asks again.
            var current = !TrackIncrementalState || recordedDeps.TrueForAll(read => IsAsReadLocked(read.Id, read.Hash, targetRevision));
            var pruned = previous is not null && previous.Hash == hash && (previous.Error is null) == (error is null);
            if (pruned)
            {
                Interlocked.Increment(ref _prunedEvaluations);
            }

            var updated = new NodeRecord
            {
                Id = id,
                IsInput = false,
                Unknown = false,
                // The nodes above a pruned node stay green and hold its previous value: everybody keeps the same object.
                Value = pruned && previous!.ValuePresent ? previous.Value : value,
                ValuePresent = error is null,
                Error = error,
                Hash = hash,
                ChangedAt = pruned ? previous!.ChangedAt : targetRevision,
                VerifiedAt = current ? targetRevision : targetRevision - 1,
                Dependencies = TrackIncrementalState ? recordedDeps.ConvertAll(read => read.Id).ToArray() : [],
                Evaluated = true,
            };
            // Compared with what the graph holds now, which another evaluation may have put there since.
            // One that came out the same from something new counts as well: a file that knows only of the verification before
            // that would have it made once more.
            if (!_nodes.TryGetValue(id, out var before) || !SaysTheSame(before, updated) ||
                Array.Exists(updated.Dependencies, read => _nodes.TryGetValue(read, out var dependency) && dependency.ChangedAt > before.VerifiedAt))
            {
                ChangedLocked(id);
            }

            _nodes[id] = updated;
            MarkReadLocked(updated.Dependencies, targetRevision);
            return updated;
        }
    }

    private void ChangedLocked(int id)
    {
        _changes++;
        _unsaved.Add(id);
    }

    private void ChangedAllLocked()
    {
        _changes++;
        _allUnsaved = true;
    }

    // Whether two states of a node are one to a stored graph, which does not count what was verified last.
    private static bool SaysTheSame(NodeRecord a, NodeRecord b) =>
        a.IsInput == b.IsInput && a.ChangedAt == b.ChangedAt && a.Hash == b.Hash && a.Stamp == b.Stamp &&
        a.Error?.Message == b.Error?.Message && a.IsFrontier == b.IsFrontier && a.Dependencies.AsSpan().SequenceEqual(b.Dependencies);

    // Whether a dependency still is what a node was made from in this revision; null for one that nobody looked at, which
    // the next walk judges. Under _stateGate.
    private bool IsAsReadLocked(int id, ContentHash? read, long revision) =>
        read is null || (_nodes.TryGetValue(id, out var dependency) && dependency.Hash == read &&
            (dependency.IsInput || dependency.VerifiedAt >= revision));

    private sealed class RecordingContext(
        GraphEngine engine, long targetRevision, ImmutableList<int> stack, List<(int Id, ContentHash? Hash)> recordedDeps) : IEvaluationContext
    {
        public ValueTask<TValue> GetAsync<TValue>(NodeKey key) => GetAsync<TValue>(key, CancellationToken.None);

        public async ValueTask<TValue> GetAsync<TValue>(NodeKey key, CancellationToken cancel)
        {
            var value = await GetAsync(key, cancel).ConfigureAwait(false);
            return value is null ? default! : (TValue)value;
        }

        public ValueTask<object?> GetAsync(NodeKey key) => GetAsync(key, CancellationToken.None);

        public async ValueTask<object?> GetAsync(NodeKey key, CancellationToken cancel)
        {
            var record = await engine.EvaluateInternalAsync(key, targetRevision, stack, cancel).ConfigureAwait(false);
            object? value;
            ContentHash hash;
            lock (engine._stateGate)
            {
                // Of one moment: the record of an input is changed in place when its file is rewritten.
                (value, hash) = (record.Value, record.Hash);
            }

            // An evaluator may await several dependencies at once; they are recorded in the order they complete.
            lock (recordedDeps)
            {
                recordedDeps.Add((record.Id, hash));
            }

            if (record.Error is not null)
            {
                throw record.Error;
            }

            return value;
        }
    }

    internal sealed class NodeRecord
    {
        public required int Id { get; init; }
        public required bool IsInput { get; init; }
        public bool Unknown { get; set; }
        public object? Value { get; set; }
        public bool ValuePresent { get; set; }
        public Exception? Error { get; set; }
        public ContentHash Hash { get; set; }
        public long ChangedAt { get; set; }
        public long VerifiedAt { get; set; }

        /// <summary>The last revision in which a node was verified against this one.</summary>
        public long ReadAt { get; set; }

        public required int[] Dependencies { get; set; }

        /// <summary>The stamp of an input when it was last checked, from its resolver.</summary>
        public string? Stamp { get; set; }

        /// <summary>Whether the node's hash is known from an evaluation, now or restored, even without its value.</summary>
        public bool Evaluated { get; set; }

        /// <summary>Whether Focus Celeste sealed this node as an immutable frontier boundary.</summary>
        public bool IsFrontier { get; set; }
    }
}

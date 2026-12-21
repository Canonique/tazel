// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Progmasoft.Tazel.CadreCeleste.FocusCeleste;

/// <summary>Action a build must take at build start based on <see cref="FocusState"/>.</summary>
public enum FocusBuildActionKind
{
    /// <summary>Proceed normally with the current in-memory graph.</summary>
    Proceed,

    /// <summary>Clear focus and lazily restore or re-evaluate the pruned subgraph before building.</summary>
    Refocus,

    /// <summary>Fail the build immediately because <c>--working-set-strict</c> detected an external change.</summary>
    StrictError,
}

/// <summary>Outcome of <see cref="FocusState.PrepareBuild"/>.</summary>
public sealed record FocusBuildDecision(
    FocusBuildActionKind Kind,
    string? Message = null,
    bool FromExpansion = false);

/// <summary>
/// Per-module Focus Celeste runtime state held by the Tazel daemon: tracks the active <see cref="WorkingSet"/>,
/// compact <see cref="VerificationSet"/>, last <see cref="FocusPlan"/>, and pending out-of-working-set events.
/// </summary>
public sealed class FocusState
{
    private readonly SortedSet<string> _pendingViolations = new(StringComparer.Ordinal);
    private bool _pendingOverflow;

    /// <summary>Creates focus state scoped to <paramref name="moduleRoot"/>.</summary>
    public FocusState(string moduleRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(moduleRoot);
        ModuleRoot = Path.GetFullPath(moduleRoot);
    }

    /// <summary>Canonical root directory of the module owning this state.</summary>
    public string ModuleRoot { get; }

    /// <summary>Currently active working set (or <see cref="WorkingSet.Empty"/> when unfocused).</summary>
    public WorkingSet ActiveWorkingSet { get; private set; } = WorkingSet.Empty;

    /// <summary>Verification set of pruned file paths from the last pruning pass.</summary>
    public VerificationSet VerificationSet { get; private set; } = VerificationSet.Empty;

    /// <summary>Summary of the most recent Focus Celeste pruning pass, or null when unfocused.</summary>
    public FocusPlan? LastPlan { get; private set; }

    /// <summary>Whether the graph is currently focused.</summary>
    public bool IsFocused => LastPlan is not null && ActiveWorkingSet.IsActive;

    /// <summary>Pending out-of-working-set paths that intersected <see cref="VerificationSet"/>.</summary>
    public IReadOnlyCollection<string> PendingViolations => _pendingViolations;

    /// <summary>
    /// Processes file-watcher events between builds. Returns canonical module-relative paths that fall inside
    /// <see cref="ActiveWorkingSet"/>; ignores paths outside both <see cref="ActiveWorkingSet"/> and
    /// <see cref="VerificationSet"/>; and records external violations for paths intersecting
    /// <see cref="VerificationSet"/>.
    /// </summary>
    public IReadOnlyList<string> RecordExternalEvents(
        IEnumerable<string> changedPaths,
        bool watcherOverflow = false,
        IEnumerable<string>? renamedDirectories = null)
    {
        ArgumentNullException.ThrowIfNull(changedPaths);
        var inWorkingSet = new List<string>();

        if (watcherOverflow && IsFocused && VerificationSet.Count > 0)
        {
            _pendingOverflow = true;
        }

        if (renamedDirectories is not null && IsFocused)
        {
            foreach (var directory in renamedDirectories)
            {
                var canonicalDir = CanonicalizePath(directory);
                if (canonicalDir is not null && VerificationSet.IntersectsDirectory(canonicalDir))
                {
                    _pendingViolations.Add(canonicalDir.Length == 0 ? "." : canonicalDir);
                }
            }
        }

        foreach (var rawPath in changedPaths)
        {
            var canonical = CanonicalizePath(rawPath);
            if (canonical is null)
            {
                continue;
            }

            if (!IsFocused || ActiveWorkingSet.ContainsPath(canonical))
            {
                inWorkingSet.Add(canonical);
            }
            else if (VerificationSet.IntersectsPath(canonical))
            {
                _pendingViolations.Add(canonical);
            }
        }

        return inWorkingSet;
    }

    /// <summary>
    /// Evaluates pending external violations and working-set transitions at build start, clearing focus on
    /// <paramref name="engine"/> when refocusing or disabling Focus Celeste.
    /// </summary>
    public FocusBuildDecision PrepareBuild(WorkingSet requested, GraphEngine engine)
    {
        ArgumentNullException.ThrowIfNull(requested);
        ArgumentNullException.ThrowIfNull(engine);

        if (!IsFocused)
        {
            ClearPending();
            return new FocusBuildDecision(FocusBuildActionKind.Proceed);
        }

        if (!requested.IsActive)
        {
            Reset(engine);
            return new FocusBuildDecision(FocusBuildActionKind.Proceed);
        }

        if (_pendingOverflow || _pendingViolations.Count > 0)
        {
            var summary = _pendingViolations.Count > 0
                ? string.Join(", ", _pendingViolations)
                : "watcher overflow";
            if (requested.Strict)
            {
                return new FocusBuildDecision(
                    FocusBuildActionKind.StrictError,
                    $"error: change outside working set ({summary}); add it to --working-set or rerun without --working-set-strict");
            }

            Reset(engine);
            return new FocusBuildDecision(
                FocusBuildActionKind.Refocus,
                $"focus celeste: change outside working set ({summary}); rebuilding pruned graph");
        }

        if (!requested.IsSubsetOf(ActiveWorkingSet))
        {
            Reset(engine);
            return new FocusBuildDecision(
                FocusBuildActionKind.Refocus,
                "focus celeste: working set expanded; rebuilding pruned graph",
                FromExpansion: true);
        }

        return new FocusBuildDecision(FocusBuildActionKind.Proceed);
    }

    /// <summary>
    /// Applies Focus Celeste pruning at the end of a succeeded build. Failed builds never prune and keep the existing
    /// focus state intact.
    /// </summary>
    public FocusPlan? OnBuildFinished(bool succeeded, WorkingSet requested, GraphEngine engine)
    {
        ArgumentNullException.ThrowIfNull(requested);
        ArgumentNullException.ThrowIfNull(engine);

        if (!succeeded)
        {
            return LastPlan;
        }

        if (!requested.IsActive)
        {
            Reset(engine);
            return null;
        }

        var (plan, verificationSet) = engine.ApplyFocus(requested, ModuleRoot);
        ActiveWorkingSet = requested;
        VerificationSet = verificationSet;
        LastPlan = plan;
        ClearPending();
        return plan;
    }

    /// <summary>Clears all focus state and removes frontier markers from <paramref name="engine"/>.</summary>
    public void Reset(GraphEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        engine.ClearFocus();
        ActiveWorkingSet = WorkingSet.Empty;
        VerificationSet = VerificationSet.Empty;
        LastPlan = null;
        ClearPending();
    }

    private void ClearPending()
    {
        _pendingViolations.Clear();
        _pendingOverflow = false;
    }

    private string? CanonicalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var candidate = path.Trim();
        var full = Path.IsPathRooted(candidate) ? Path.GetFullPath(candidate) : Path.GetFullPath(Path.Combine(ModuleRoot, candidate));
        if (File.Exists(full))
        {
            var resolved = File.ResolveLinkTarget(full, returnFinalTarget: true);
            if (resolved is not null)
            {
                full = resolved.FullName;
            }
        }
        else if (Directory.Exists(full))
        {
            var resolved = Directory.ResolveLinkTarget(full, returnFinalTarget: true);
            if (resolved is not null)
            {
                full = resolved.FullName;
            }
        }

        return WorkingSet.TryNormalizeRelative(full, ModuleRoot);
    }
}

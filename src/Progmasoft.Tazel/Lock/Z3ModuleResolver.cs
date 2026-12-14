// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using NuGet.Versioning;

namespace Progmasoft.Tazel.Lock;

/// <summary>One candidate version of a module available to the Z3 dependency resolver.</summary>
/// <param name="Group">The module group.</param>
/// <param name="Module">The module name.</param>
/// <param name="Version">The parsed SemVer version.</param>
/// <param name="Yanked">Whether this version has been yanked in its registry.</param>
/// <param name="Dependencies">Direct dependencies required when this version is chosen.</param>
/// <param name="SourceKind">One of <c>registry</c>, <c>local</c>, or <c>directory</c>.</param>
/// <param name="Registry">The registry name when <paramref name="SourceKind"/> is <c>registry</c>.</param>
/// <param name="ArchiveSha256">SHA-256 hex digest of the archive.</param>
/// <param name="ManifestSha256">SHA-256 hex digest of the manifest.</param>
/// <param name="LocalPath">Relative path for local/directory modules.</param>
public sealed record CandidateModuleVersion(
    string Group,
    string Module,
    NuGetVersion Version,
    bool Yanked,
    IReadOnlyList<LockEdge> Dependencies,
    string SourceKind,
    string? Registry,
    string ArchiveSha256,
    string ManifestSha256,
    string? LocalPath)
{
    /// <summary>Canonical <c>group:module</c> key.</summary>
    public string Key => $"{Group}:{Module}";
}

/// <summary>Exception thrown when Z3 module resolution fails (unsatisfiable, cycle, or resource limit).</summary>
public sealed class ResolutionException : Exception
{
    /// <summary>Subset-minimal conflicting request descriptions when the problem is unsatisfiable.</summary>
    public IReadOnlyList<string> Conflicts { get; }

    /// <summary>Creates a resolution failure without a conflict core.</summary>
    /// <param name="message">The diagnostic message.</param>
    public ResolutionException(string message) : base(message) => Conflicts = [];

    /// <summary>Creates a resolution failure carrying a subset-minimal conflict core.</summary>
    /// <param name="message">The diagnostic message.</param>
    /// <param name="conflicts">The minimal conflicting requests.</param>
    public ResolutionException(string message, IReadOnlyList<string> conflicts) : base(message) =>
        Conflicts = conflicts ?? [];
}

/// <summary>
/// Order-independent Z3 dependency resolver: minimizes the number of selected modules (eliminating unreachable modules)
/// and then lexicographically maximizes versions in canonical <c>group:module</c> order.
/// </summary>
public static class Z3ModuleResolver
{
    /// <summary>Default deterministic Z3 resource limit.</summary>
    public static uint DefaultResourceLimit { get; } = 2_000_000;

    /// <summary>Default wall-clock backstop timeout in milliseconds (60 seconds).</summary>
    public static uint DefaultTimeoutMilliseconds { get; } = 60_000;

    /// <summary>Resolves root requests against <paramref name="catalog"/> using default Z3 limits.</summary>
    /// <param name="tazelVersion">Tazel version recorded in the resulting lockfile.</param>
    /// <param name="rootGroup">Root module group.</param>
    /// <param name="rootModule">Root module name.</param>
    /// <param name="rootVersion">Root module version.</param>
    /// <param name="requests">Root dependency requests.</param>
    /// <param name="catalog">Available module versions keyed by <c>group:module</c>.</param>
    public static LockDocument Resolve(
        string tazelVersion,
        string rootGroup,
        string rootModule,
        string rootVersion,
        IReadOnlyList<LockRequest> requests,
        IReadOnlyDictionary<string, IReadOnlyList<CandidateModuleVersion>> catalog) =>
        Resolve(tazelVersion, rootGroup, rootModule, rootVersion, requests, catalog,
            new HashSet<string>(StringComparer.Ordinal), DefaultResourceLimit, DefaultTimeoutMilliseconds);

    /// <summary>Resolves root requests against <paramref name="catalog"/> with locked-yanked allowlist and Z3 limits.</summary>
    /// <param name="tazelVersion">Tazel version recorded in the resulting lockfile.</param>
    /// <param name="rootGroup">Root module group.</param>
    /// <param name="rootModule">Root module name.</param>
    /// <param name="rootVersion">Root module version.</param>
    /// <param name="requests">Root dependency requests.</param>
    /// <param name="catalog">Available module versions keyed by <c>group:module</c>.</param>
    /// <param name="alreadyLockedKeys">Set of <c>group:module@version</c> strings already locked (keeps yanked versions eligible).</param>
    /// <param name="rlimit">Deterministic Z3 resource limit.</param>
    /// <param name="timeoutMs">Wall-clock backstop timeout in milliseconds.</param>
    public static LockDocument Resolve(
        string tazelVersion,
        string rootGroup,
        string rootModule,
        string rootVersion,
        IReadOnlyList<LockRequest> requests,
        IReadOnlyDictionary<string, IReadOnlyList<CandidateModuleVersion>> catalog,
        IReadOnlySet<string> alreadyLockedKeys,
        uint rlimit,
        uint timeoutMs)
    {
        ArgumentNullException.ThrowIfNull(requests);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(alreadyLockedKeys);

        Z3Native.EnsureInitialized();

        var orderedKeys = CollectCanonicalKeys(requests, catalog);
        var eligible = FilterAndSortCandidates(orderedKeys, catalog, alreadyLockedKeys);

        var cfg = Z3Native.Z3_mk_config();
        Z3Native.Z3_set_param_value(cfg, "rlimit", rlimit.ToString(CultureInfo.InvariantCulture));
        Z3Native.Z3_set_param_value(cfg, "timeout", timeoutMs.ToString(CultureInfo.InvariantCulture));
        var ctx = Z3Native.Z3_mk_context(cfg);
        Z3Native.Z3_del_config(cfg);

        try
        {
            var intSort = Z3Native.Z3_mk_int_sort(ctx);
            var (selectedIndices, _) = SolveOptimal(ctx, intSort, orderedKeys, eligible, requests, rootGroup, rootModule);
            var (modules, edges) = ExtractSelection(selectedIndices, orderedKeys, eligible, requests, rootGroup, rootModule);
            CheckForCycles(rootGroup, rootModule, edges);
            return new LockDocument(tazelVersion, rootGroup, rootModule, rootVersion, requests, modules, edges);
        }
        finally
        {
            Z3Native.Z3_del_context(ctx);
        }
    }

    private static List<string> CollectCanonicalKeys(
        IReadOnlyList<LockRequest> requests,
        IReadOnlyDictionary<string, IReadOnlyList<CandidateModuleVersion>> catalog)
    {
        var keys = new HashSet<string>(catalog.Keys, StringComparer.Ordinal);
        foreach (var req in requests)
        {
            keys.Add(req.Key);
        }

        foreach (var list in catalog.Values)
        {
            foreach (var cand in list)
            {
                foreach (var edge in cand.Dependencies)
                {
                    keys.Add($"{edge.ToGroup}:{edge.ToModule}");
                }
            }
        }

        return [.. keys.OrderBy(k => k, StringComparer.Ordinal)];
    }

    private static Dictionary<string, List<CandidateModuleVersion>> FilterAndSortCandidates(
        List<string> orderedKeys,
        IReadOnlyDictionary<string, IReadOnlyList<CandidateModuleVersion>> catalog,
        IReadOnlySet<string> alreadyLockedKeys)
    {
        var result = new Dictionary<string, List<CandidateModuleVersion>>(StringComparer.Ordinal);
        foreach (var key in orderedKeys)
        {
            if (!catalog.TryGetValue(key, out var raw))
            {
                result[key] = [];
                continue;
            }

            var usable = raw
                .Where(c => !c.Yanked || alreadyLockedKeys.Contains($"{c.Key}@{c.Version.ToNormalizedString()}"))
                .OrderBy(c => c.Version)
                .ToList();
            result[key] = usable;
        }

        return result;
    }

    private sealed record TrackedConstraint(string Label, IntPtr Formula);

    private static (Dictionary<string, int> Selection, Dictionary<string, IntPtr> Vars) SolveOptimal(
        IntPtr ctx,
        IntPtr intSort,
        List<string> orderedKeys,
        Dictionary<string, List<CandidateModuleVersion>> eligible,
        IReadOnlyList<LockRequest> requests,
        string rootGroup,
        string rootModule)
    {
        var vars = CreateVariables(ctx, intSort, orderedKeys);
        var opt = Z3Native.Z3_mk_optimize(ctx);
        Z3Native.Z3_optimize_inc_ref(ctx, opt);
        try
        {
            var constraints = BuildConstraints(ctx, intSort, orderedKeys, eligible, vars, requests, rootGroup, rootModule);
            AddDomainBounds(ctx, intSort, opt, orderedKeys, eligible, vars);
            foreach (var c in constraints)
            {
                Z3Native.Z3_optimize_assert(ctx, opt, c.Formula);
            }

            AddObjectives(ctx, intSort, opt, orderedKeys, vars);
            var status = Z3Native.Z3_optimize_check(ctx, opt, 0, null);
            if (status == Z3Native.LTrue)
            {
                return (EvaluateSelection(ctx, opt, orderedKeys, vars), vars);
            }

            if (status == Z3Native.LUndef)
            {
                throw new ResolutionException(
                    "Z3 dependency resolution reached its resource or time limit; try narrowing dependency version ranges.");
            }

            var conflicts = ComputeMinimalConflictCore(ctx, intSort, orderedKeys, eligible, vars, constraints);
            var detail = string.Join("; ", conflicts);
            throw new ResolutionException($"dependency resolution failed (a minimal set of conflicting requests): {detail}", conflicts);
        }
        finally
        {
            Z3Native.Z3_optimize_dec_ref(ctx, opt);
        }
    }

    private static Dictionary<string, int> EvaluateSelection(
        IntPtr ctx, IntPtr opt, List<string> orderedKeys, Dictionary<string, IntPtr> vars)
    {
        var model = Z3Native.Z3_optimize_get_model(ctx, opt);
        Z3Native.Z3_model_inc_ref(ctx, model);
        try
        {
            var selection = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var key in orderedKeys)
            {
                var value = 0;
                var ok = Z3Native.Z3_model_eval(ctx, model, vars[key], modelCompletion: true, out var evaluated)
                    && Z3Native.Z3_get_numeral_int(ctx, evaluated, out value);
                selection[key] = ok ? value : 0;
            }

            return selection;
        }
        finally
        {
            Z3Native.Z3_model_dec_ref(ctx, model);
        }
    }

    private static Dictionary<string, IntPtr> CreateVariables(IntPtr ctx, IntPtr intSort, List<string> orderedKeys)
    {
        var vars = new Dictionary<string, IntPtr>(StringComparer.Ordinal);
        for (var i = 0; i < orderedKeys.Count; i++)
        {
            var sym = Z3Native.Z3_mk_string_symbol(ctx, $"m_{i}");
            vars[orderedKeys[i]] = Z3Native.Z3_mk_const(ctx, sym, intSort);
        }

        return vars;
    }

    private static void AddDomainBounds(
        IntPtr ctx, IntPtr intSort, IntPtr opt, List<string> orderedKeys,
        Dictionary<string, List<CandidateModuleVersion>> eligible, Dictionary<string, IntPtr> vars)
    {
        var zero = Z3Native.Z3_mk_int(ctx, 0, intSort);
        foreach (var key in orderedKeys)
        {
            var max = Z3Native.Z3_mk_int(ctx, eligible[key].Count, intSort);
            Z3Native.Z3_optimize_assert(ctx, opt, Z3Native.Z3_mk_ge(ctx, vars[key], zero));
            Z3Native.Z3_optimize_assert(ctx, opt, Z3Native.Z3_mk_le(ctx, vars[key], max));
        }
    }

    private static void AddObjectives(IntPtr ctx, IntPtr intSort, IntPtr opt, List<string> orderedKeys, Dictionary<string, IntPtr> vars)
    {
        if (orderedKeys.Count == 0)
        {
            return;
        }

        var zero = Z3Native.Z3_mk_int(ctx, 0, intSort);
        var one = Z3Native.Z3_mk_int(ctx, 1, intSort);
        var indicators = orderedKeys
            .Select(k => Z3Native.Z3_mk_ite(ctx, Z3Native.Z3_mk_gt(ctx, vars[k], zero), one, zero))
            .ToArray();
        var sum = indicators.Length == 1
            ? indicators[0]
            : Z3Native.Z3_mk_add(ctx, (uint)indicators.Length, indicators);
        _ = Z3Native.Z3_optimize_minimize(ctx, opt, sum);

        foreach (var key in orderedKeys)
        {
            _ = Z3Native.Z3_optimize_maximize(ctx, opt, vars[key]);
        }
    }

    private static List<TrackedConstraint> BuildConstraints(
        IntPtr ctx,
        IntPtr intSort,
        List<string> orderedKeys,
        Dictionary<string, List<CandidateModuleVersion>> eligible,
        Dictionary<string, IntPtr> vars,
        IReadOnlyList<LockRequest> requests,
        string rootGroup,
        string rootModule)
    {
        var list = new List<TrackedConstraint>();
        var rootLabel = $"{rootGroup}:{rootModule}";

        foreach (var req in requests.OrderBy(r => r.Key, StringComparer.Ordinal))
        {
            var match = BuildRangeMatch(ctx, intSort, vars[req.Key], eligible[req.Key], req.VersionRange);
            list.Add(new TrackedConstraint($"{rootLabel} -> {req.Key} {req.VersionRange}", match));
        }

        foreach (var key in orderedKeys)
        {
            var candidates = eligible[key];
            for (var idx = 0; idx < candidates.Count; idx++)
            {
                var cand = candidates[idx];
                var isSelected = Z3Native.Z3_mk_eq(ctx, vars[key], Z3Native.Z3_mk_int(ctx, idx + 1, intSort));
                foreach (var edge in cand.Dependencies.OrderBy(e => $"{e.ToGroup}:{e.ToModule}", StringComparer.Ordinal))
                {
                    var targetKey = $"{edge.ToGroup}:{edge.ToModule}";
                    var match = BuildRangeMatch(ctx, intSort, vars[targetKey], eligible[targetKey], edge.VersionRange);
                    var label = $"{key}@{cand.Version.ToNormalizedString()} -> {targetKey} {edge.VersionRange}";
                    list.Add(new TrackedConstraint(label, Z3Native.Z3_mk_implies(ctx, isSelected, match)));
                }
            }
        }

        return list;
    }

    private static IntPtr BuildRangeMatch(
        IntPtr ctx, IntPtr intSort, IntPtr targetVar, List<CandidateModuleVersion> candidates, string rangeText)
    {
        var range = ParseRange(rangeText);
        var options = new List<IntPtr>();
        for (var idx = 0; idx < candidates.Count; idx++)
        {
            if (Accepts(range, candidates[idx].Version))
            {
                options.Add(Z3Native.Z3_mk_eq(ctx, targetVar, Z3Native.Z3_mk_int(ctx, idx + 1, intSort)));
            }
        }

        return options.Count switch
        {
            0 => Z3Native.Z3_mk_false(ctx),
            1 => options[0],
            _ => Z3Native.Z3_mk_or(ctx, (uint)options.Count, [.. options]),
        };
    }

    /// <summary>
    /// A version or range as NuGet reads it (Modules.md, USER 2026-11-29): a bare <c>1.2.0</c> means <c>&gt;= 1.2.0</c>,
    /// <c>[1.2.0]</c> exactly 1.2.0, <c>[1.2.0, 2.0.0)</c> an interval, and <c>1.*</c> a floating version.
    /// </summary>
    internal static VersionRange ParseRange(string rangeText) =>
        VersionRange.TryParse(rangeText, out var parsed)
            ? parsed
            : throw new ResolutionException($"invalid NuGet version or range '{rangeText}'");

    /// <summary>
    /// Whether <paramref name="version"/> is one <paramref name="range"/> allows. Beyond the range's bounds, a floating
    /// range keeps the parts it fixes: <c>1.*</c> takes 1.x only and <c>1.2.*</c> 1.2.x only, where NuGet's own bounds
    /// would let 2.0.0 through, since NuGet picks the highest match itself and leaves no upper bound; <c>1.2.0-*</c>
    /// takes 1.2.0 and its pre-releases. A solver has to be told which versions match.
    /// </summary>
    internal static bool Accepts(VersionRange range, NuGetVersion version)
    {
        ArgumentNullException.ThrowIfNull(range);
        ArgumentNullException.ThrowIfNull(version);
        if (!range.Satisfies(version))
        {
            return false;
        }

        if (!range.IsFloating)
        {
            return true;
        }

        var floor = range.Float.MinVersion;
        return range.Float.FloatBehavior switch
        {
            NuGetVersionFloatBehavior.Major or NuGetVersionFloatBehavior.AbsoluteLatest or
                NuGetVersionFloatBehavior.PrereleaseMajor => true,
            NuGetVersionFloatBehavior.Minor or NuGetVersionFloatBehavior.PrereleaseMinor => version.Major == floor.Major,
            NuGetVersionFloatBehavior.Patch or NuGetVersionFloatBehavior.PrereleasePatch =>
                version.Major == floor.Major && version.Minor == floor.Minor,
            NuGetVersionFloatBehavior.Revision or NuGetVersionFloatBehavior.PrereleaseRevision =>
                version.Major == floor.Major && version.Minor == floor.Minor && version.Patch == floor.Patch,
            NuGetVersionFloatBehavior.Prerelease => version.Version == floor.Version,
            _ => true,
        };
    }

    private static List<string> ComputeMinimalConflictCore(
        IntPtr ctx,
        IntPtr intSort,
        List<string> orderedKeys,
        Dictionary<string, List<CandidateModuleVersion>> eligible,
        Dictionary<string, IntPtr> vars,
        List<TrackedConstraint> constraints)
    {
        var solver = Z3Native.Z3_mk_solver(ctx);
        Z3Native.Z3_solver_inc_ref(ctx, solver);
        try
        {
            ConfigureCoreMinimize(ctx, solver);
            AssertSolverDomainBounds(ctx, intSort, solver, orderedKeys, eligible, vars);
            var assumptions = AssertGuardedConstraints(ctx, solver, constraints);

            var allGuards = assumptions.Select(a => a.Guard).ToArray();
            if (Z3Native.Z3_solver_check_assumptions(ctx, solver, (uint)allGuards.Length, allGuards) != Z3Native.LFalse)
            {
                return constraints.Select(c => c.Label).ToList();
            }

            var coreSet = ReadUnsatCoreHandles(ctx, solver);
            var active = assumptions.Where(a => coreSet.Contains(a.Guard)).ToList();
            MinimizeByDeletion(ctx, solver, active);
            return active.Select(a => a.Constraint.Label).ToList();
        }
        finally
        {
            Z3Native.Z3_solver_dec_ref(ctx, solver);
        }
    }

    private static void ConfigureCoreMinimize(IntPtr ctx, IntPtr solver)
    {
        var p = Z3Native.Z3_mk_params(ctx);
        Z3Native.Z3_params_inc_ref(ctx, p);
        try
        {
            Z3Native.Z3_params_set_bool(ctx, p, Z3Native.Z3_mk_string_symbol(ctx, "core.minimize"), true);
            Z3Native.Z3_solver_set_params(ctx, solver, p);
        }
        finally
        {
            Z3Native.Z3_params_dec_ref(ctx, p);
        }
    }

    private static void AssertSolverDomainBounds(
        IntPtr ctx, IntPtr intSort, IntPtr solver, List<string> orderedKeys,
        Dictionary<string, List<CandidateModuleVersion>> eligible, Dictionary<string, IntPtr> vars)
    {
        var zero = Z3Native.Z3_mk_int(ctx, 0, intSort);
        foreach (var key in orderedKeys)
        {
            Z3Native.Z3_solver_assert(ctx, solver, Z3Native.Z3_mk_ge(ctx, vars[key], zero));
            Z3Native.Z3_solver_assert(ctx, solver, Z3Native.Z3_mk_le(ctx, vars[key], Z3Native.Z3_mk_int(ctx, eligible[key].Count, intSort)));
        }
    }

    private static List<(IntPtr Guard, TrackedConstraint Constraint)> AssertGuardedConstraints(
        IntPtr ctx, IntPtr solver, List<TrackedConstraint> constraints)
    {
        var boolSort = Z3Native.Z3_mk_bool_sort(ctx);
        var assumptions = new List<(IntPtr Guard, TrackedConstraint Constraint)>(constraints.Count);
        for (var i = 0; i < constraints.Count; i++)
        {
            var guard = Z3Native.Z3_mk_const(ctx, Z3Native.Z3_mk_string_symbol(ctx, $"req_{i}"), boolSort);
            Z3Native.Z3_solver_assert(ctx, solver, Z3Native.Z3_mk_implies(ctx, guard, constraints[i].Formula));
            assumptions.Add((guard, constraints[i]));
        }

        return assumptions;
    }

    private static HashSet<IntPtr> ReadUnsatCoreHandles(IntPtr ctx, IntPtr solver)
    {
        var coreVec = Z3Native.Z3_solver_get_unsat_core(ctx, solver);
        Z3Native.Z3_ast_vector_inc_ref(ctx, coreVec);
        try
        {
            var count = Z3Native.Z3_ast_vector_size(ctx, coreVec);
            var coreSet = new HashSet<IntPtr>();
            for (uint i = 0; i < count; i++)
            {
                coreSet.Add(Z3Native.Z3_ast_vector_get(ctx, coreVec, i));
            }

            return coreSet;
        }
        finally
        {
            Z3Native.Z3_ast_vector_dec_ref(ctx, coreVec);
        }
    }

    private static void MinimizeByDeletion(IntPtr ctx, IntPtr solver, List<(IntPtr Guard, TrackedConstraint Constraint)> active)
    {
        for (var i = active.Count - 1; i >= 0; i--)
        {
            var trial = active.Where((_, idx) => idx != i).Select(a => a.Guard).ToArray();
            if (Z3Native.Z3_solver_check_assumptions(ctx, solver, (uint)trial.Length, trial) == Z3Native.LFalse)
            {
                active.RemoveAt(i);
            }
        }
    }

    private static (List<LockModule> Modules, List<LockEdge> Edges) ExtractSelection(
        Dictionary<string, int> selection,
        List<string> orderedKeys,
        Dictionary<string, List<CandidateModuleVersion>> eligible,
        IReadOnlyList<LockRequest> requests,
        string rootGroup,
        string rootModule)
    {
        // Two requests of one module (as a merge may pass) name it once; the first alias given wins.
        var aliasByKey = requests.GroupBy(r => r.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(r => r.Alias).FirstOrDefault(a => a is not null), StringComparer.Ordinal);
        var modules = new List<LockModule>();
        var edges = new List<LockEdge>();

        foreach (var req in requests)
        {
            edges.Add(new LockEdge(rootGroup, rootModule, req.Group, req.Module, req.VersionRange));
        }

        foreach (var key in orderedKeys)
        {
            var val = selection[key];
            if (val <= 0)
            {
                continue;
            }

            var chosen = eligible[key][val - 1];
            aliasByKey.TryGetValue(key, out var alias);
            modules.Add(new LockModule(
                chosen.Group, chosen.Module, chosen.Version.ToNormalizedString(), alias,
                chosen.SourceKind, chosen.Registry, chosen.ArchiveSha256, chosen.ManifestSha256, chosen.LocalPath));
            edges.AddRange(chosen.Dependencies);
        }

        return (modules, edges);
    }

    private static void CheckForCycles(string rootGroup, string rootModule, List<LockEdge> edges)
    {
        var adj = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var e in edges)
        {
            var from = $"{e.FromGroup}:{e.FromModule}";
            var to = $"{e.ToGroup}:{e.ToModule}";
            if (!adj.TryGetValue(from, out var list))
            {
                list = [];
                adj[from] = list;
            }

            list.Add(to);
        }

        var state = new Dictionary<string, int>(StringComparer.Ordinal);
        var stack = new List<string>();
        var root = $"{rootGroup}:{rootModule}";
        DfsCycle(root, adj, state, stack);
    }

    private static void DfsCycle(
        string node, Dictionary<string, List<string>> adj, Dictionary<string, int> state, List<string> stack)
    {
        state[node] = 1;
        stack.Add(node);
        if (adj.TryGetValue(node, out var neighbors))
        {
            foreach (var next in neighbors)
            {
                var nextState = state.GetValueOrDefault(next, 0);
                if (nextState == 1)
                {
                    var startIdx = stack.IndexOf(next);
                    var chain = string.Join(" -> ", stack.Skip(startIdx).Append(next));
                    throw new ResolutionException($"module dependency cycle detected: {chain}");
                }

                if (nextState == 0)
                {
                    DfsCycle(next, adj, state, stack);
                }
            }
        }

        stack.RemoveAt(stack.Count - 1);
        state[node] = 2;
    }
}

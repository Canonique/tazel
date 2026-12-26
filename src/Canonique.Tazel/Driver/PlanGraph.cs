// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.CadreCeleste;
using Canonique.Tazel.Label;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Driver;

/// <summary>
/// Evaluates build plans incrementally inside Cadre Celeste (<see cref="GraphEngine"/>). Each configured target is a
/// <c>plan:&lt;config&gt;:&lt;label&gt;</c> node depending on its <c>planinput</c> (options, environment, toolchains, the
/// target's settings and the files its patterns match; see <see cref="PlanInputs"/>), its module's <c>MODULE.csx</c> /
/// <c>tazel_envs.txt</c>, its package's <c>BUILD.csx</c>, and the <c>plan</c> nodes of its dependencies. Unchanged targets are green hits; edits that yield identical
/// <see cref="TargetProducts"/> prune downstream re-planning via <see cref="TargetProducts.ContentHash"/>. Products hold
/// the actions themselves, code included, so they live as long as the process that planned them: after a restart only
/// their hashes are known, and each plan is made once again.
/// </summary>
internal sealed class PlanGraph
{
    public const string PlanKind = "plan";
    public const string PlanInputKind = "planinput";

    private const string FileKind = "file";
    private const string EnvsFileName = "tazel_envs.txt";

    private readonly GraphEngine _engine;
    private readonly ConcurrentDictionary<NodeKey, (Planner Owner, ProjectTarget Target)> _activeTargets = new();
    private readonly ConcurrentDictionary<NodeKey, bool> _failed = new();

    public PlanGraph(GraphEngine engine)
    {
        _engine = engine;
        _engine.Register(PlanKind, EvaluatePlanAsync);
    }

    /// <summary>Lets go of the targets and planners of the command that ends.</summary>
    public void Forget() => _activeTargets.Clear();

    /// <summary>The Cadre Celeste planning node for <paramref name="label"/> under <paramref name="layout"/>.</summary>
    public static NodeKey PlanNodeOf(OutputLayout layout, TargetLabel label) =>
        new(PlanKind, $"{layout.ConfigurationName}/{layout.Fingerprint}:{label}");

    /// <summary>The Cadre Celeste planning-input node for <paramref name="label"/> under <paramref name="layout"/>.</summary>
    public static NodeKey PlanInputNodeOf(OutputLayout layout, TargetLabel label) =>
        new(PlanInputKind, $"{layout.ConfigurationName}/{layout.Fingerprint}:{label}");

    /// <summary>
    /// Plans <paramref name="targets"/> through Cadre Celeste, reusing cached <see cref="TargetProducts"/> for green
    /// nodes and pruning downstream re-planning when a re-evaluated dependency produces the same content hash.
    /// </summary>
    public async Task<List<(ProjectTarget Target, TargetProducts Products)>> PlanAsync(
        Planner planner, IReadOnlyList<ProjectTarget> targets, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(planner);
        ArgumentNullException.ThrowIfNull(targets);

        // Dependencies first, and each result given to its planner at once: a planner asks for the products of its whole
        // closure, and one it did not get, because the node was green, it would plan again as a second action for the
        // same outputs.
        foreach (var (key, owner, target) in PrepareSession(planner, targets))
        {
            _failed[key] = true;
            owner.SeedPlanned(target, await _engine.GetAsync<TargetProducts>(key, cancel).ConfigureAwait(false));
            _failed.TryRemove(key, out _);
        }

        return targets.Select(target => (target, planner.Plan(target))).ToList();
    }

    // Sets the inputs of every plan targets need, and returns these plans with each after what it depends on.
    private List<(NodeKey Key, Planner Owner, ProjectTarget Target)> PrepareSession(
        Planner rootPlanner, IReadOnlyList<ProjectTarget> roots)
    {
        var ordered = new List<(NodeKey Key, Planner Owner, ProjectTarget Target)>();
        var visited = new HashSet<NodeKey>();
        var ofPlanners = new Dictionary<Planner, string>();
        var stack = new Stack<(Planner Owner, ProjectTarget Target, bool Below)>();
        foreach (var root in roots.Reverse())
        {
            stack.Push((rootPlanner, root, false));
        }

        while (stack.TryPop(out var entry))
        {
            var (owner, target, below) = entry;
            var planKey = PlanNodeOf(owner.Layout, target.Label);
            if (below)
            {
                ordered.Add((planKey, owner, target));
                continue;
            }

            if (!visited.Add(planKey))
            {
                continue;
            }

            if (!ofPlanners.TryGetValue(owner, out var ofPlanner))
            {
                ofPlanner = PlanInputs.OfPlanner(owner);
                ofPlanners[owner] = ofPlanner;
            }

            _activeTargets[planKey] = (owner, target);
            // The graph keeps errors as it keeps values, and what a plan failed for, such as a tool not on PATH, need not
            // be among its inputs: a plan that failed is always made again.
            var input = _failed.ContainsKey(planKey)
                ? ContentHash.FromString(Guid.NewGuid().ToString("N"))
                : PlanInputs.Of(ofPlanner, owner, target);
            _engine.SetInput(PlanInputNodeOf(owner.Layout, target.Label), null, input);
            stack.Push((owner, target, true));
            foreach (var (depOwner, depTarget) in DependenciesOf(owner, target).Reverse())
            {
                stack.Push((depOwner, depTarget, false));
            }
        }

        return ordered;
    }

    private static IEnumerable<(Planner Owner, ProjectTarget Target)> DependenciesOf(Planner owner, ProjectTarget target) =>
        target.DependencyEdges.Select(edge => owner.ResolveDependency(edge, target))
            .Concat(target.ZigImports.OrderBy(entry => entry.Key, StringComparer.Ordinal).Select(entry => (owner, entry.Value)));

    private async ValueTask<object?> EvaluatePlanAsync(NodeKey key, IEvaluationContext context, CancellationToken cancel)
    {
        if (!_activeTargets.TryGetValue(key, out var entry))
        {
            throw new InvalidOperationException($"no active planning target registered for '{key}'");
        }

        var (owner, target) = entry;
        await context.GetAsync(PlanInputNodeOf(owner.Layout, target.Label), cancel).ConfigureAwait(false);

        foreach (var file in ProjectFilesOf(target))
        {
            await context.GetAsync(new NodeKey(FileKind, file), cancel).ConfigureAwait(false);
        }

        foreach (var depKey in DependenciesOf(owner, target).Select(dep => PlanNodeOf(dep.Owner.Layout, dep.Target.Label)).Distinct())
        {
            await context.GetAsync(depKey, cancel).ConfigureAwait(false);
        }

        return owner.Plan(target);
    }

    private static List<string> ProjectFilesOf(ProjectTarget target)
    {
        var files = new List<string>(3);
        var moduleFile = Path.GetFullPath(Path.Combine(target.Module.Root, ModuleFiles.ModuleFile));
        if (File.Exists(moduleFile))
        {
            files.Add(moduleFile);
        }

        var envsFile = Path.GetFullPath(Path.Combine(target.Module.Root, EnvsFileName));
        if (File.Exists(envsFile))
        {
            files.Add(envsFile);
        }

        var buildFile = Path.GetFullPath(Path.Combine(target.PackageDirectory, ModuleFiles.BuildFile));
        if (File.Exists(buildFile))
        {
            files.Add(buildFile);
        }

        return files;
    }
}

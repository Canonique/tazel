// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Progmasoft.Tazel.CadreCeleste;
using Progmasoft.Tazel.Label;
using Progmasoft.Tazel.Project;

namespace Progmasoft.Tazel.Driver;

/// <summary>
/// Evaluates build plans incrementally inside Cadre Celeste (<see cref="GraphEngine"/>). Each configured target is a
/// <c>plan:&lt;config&gt;:&lt;label&gt;</c> node depending on its <c>planinput</c> (options, environment, toolchains and
/// target metadata), its module's <c>MODULE.csx</c> / <c>tazel_envs.txt</c>, its package's <c>BUILD.csx</c>, and the
/// <c>plan</c> nodes of its dependencies. Unchanged targets are green hits; edits that yield identical
/// <see cref="TargetProducts"/> prune downstream re-planning via <see cref="TargetProducts.ContentHash"/>.
/// </summary>
internal sealed class PlanGraph
{
    public const string PlanKind = "plan";
    public const string PlanInputKind = "planinput";

    private const string FileKind = "file";
    private const string EnvsFileName = "tazel_envs.txt";

    private readonly GraphEngine _engine;
    private readonly ConcurrentDictionary<NodeKey, (Planner Owner, ProjectTarget Target)> _activeTargets = new();

    public PlanGraph(GraphEngine engine)
    {
        _engine = engine;
        _engine.Register(PlanKind, EvaluatePlanAsync);
    }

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

        PrepareSession(planner, targets);

        var results = new List<(ProjectTarget Target, TargetProducts Products)>(targets.Count);
        foreach (var target in targets)
        {
            var key = PlanNodeOf(planner.Layout, target.Label);
            var products = await _engine.GetAsync<TargetProducts>(key, cancel).ConfigureAwait(false);
            planner.SeedPlanned(target, products);
            results.Add((target, products));
        }

        return results;
    }

    private void PrepareSession(Planner rootPlanner, IReadOnlyList<ProjectTarget> roots)
    {
        var visited = new HashSet<NodeKey>();
        var stack = new Stack<(Planner Owner, ProjectTarget Target)>();
        foreach (var root in roots)
        {
            stack.Push((rootPlanner, root));
        }

        while (stack.Count > 0)
        {
            var (owner, target) = stack.Pop();
            var planKey = PlanNodeOf(owner.Layout, target.Label);
            if (!visited.Add(planKey))
            {
                continue;
            }

            _activeTargets[planKey] = (owner, target);
            _engine.SetInput(PlanInputNodeOf(owner.Layout, target.Label), null, ComputePlanInputHash(owner, target));

            foreach (var edge in target.DependencyEdges)
            {
                stack.Push(owner.ResolveDependency(edge, target));
            }

            foreach (var zigDep in target.ZigImports.OrderBy(entry => entry.Key, StringComparer.Ordinal).Select(entry => entry.Value))
            {
                stack.Push((owner, zigDep));
            }
        }
    }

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

        var evaluatedDeps = new HashSet<NodeKey>();
        foreach (var edge in target.DependencyEdges)
        {
            var (depOwner, depTarget) = owner.ResolveDependency(edge, target);
            var depKey = PlanNodeOf(depOwner.Layout, depTarget.Label);
            if (evaluatedDeps.Add(depKey))
            {
                var depProducts = await context.GetAsync<TargetProducts>(depKey, cancel).ConfigureAwait(false);
                depOwner.SeedPlanned(depTarget, depProducts);
            }
        }

        foreach (var zigDep in target.ZigImports.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Value))
        {
            var depKey = PlanNodeOf(owner.Layout, zigDep.Label);
            if (evaluatedDeps.Add(depKey))
            {
                var depProducts = await context.GetAsync<TargetProducts>(depKey, cancel).ConfigureAwait(false);
                owner.SeedPlanned(zigDep, depProducts);
            }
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

    private static ContentHash ComputePlanInputHash(Planner owner, ProjectTarget target)
    {
        var sb = new StringBuilder();
        var options = owner.Options;
        sb.Append("cfg=").Append(owner.Layout.ConfigurationName).Append('/').Append(owner.Layout.Fingerprint).Append('\0');
        sb.Append("mode=").Append((int)options.Mode).Append('\0');
        sb.Append("plat=").Append(options.Platform.DirectoryName).Append('\0');
        sb.Append("cov=").Append(options.Coverage ? '1' : '0').Append('\0');
        AppendList(sb, "fon", options.FeaturesOn);
        AppendList(sb, "foff", options.FeaturesOff);
        AppendList(sb, "cc", options.CompilerOptions);
        AppendList(sb, "c", options.CCompilerOptions);
        AppendList(sb, "cpp", options.CppCompilerOptions);
        AppendList(sb, "ld", options.LinkerOptions);
        AppendList(sb, "zig", options.ZigCompilerOptions);
        AppendList(sb, "bs", options.BuildSettings);

        sb.Append("env=");
        foreach (var (name, value) in owner.ActionEnvironment.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            sb.Append(name).Append('=').Append(value).Append('\u001f');
        }

        sb.Append('\0');

        sb.Append("tc=");
        foreach (var toolchain in owner.Workspace.Registered)
        {
            sb.Append(toolchain.Label).Append('\u001f');
        }

        sb.Append('\0');

        sb.Append("tgt=").Append(target.Label).Append('\u001f')
            .Append((int)target.Family).Append('\u001f')
            .Append((int)target.Kind).Append('\u001f')
            .Append(target.Place).Append('\u001f')
            .Append(target.PackageDirectory).Append('\u001f')
            .Append(target.Module.Root).Append('\u001f')
            .Append(target.Module.Repository ?? "").Append('\0');

        sb.Append("deps=");
        foreach (var edge in target.DependencyEdges)
        {
            sb.Append(edge.Target.Label).Append('@')
                .Append(((int)edge.Transition.Kind).ToString(CultureInfo.InvariantCulture))
                .Append('\u001f');
        }

        sb.Append('\0');

        sb.Append("zigimp=");
        foreach (var (alias, dep) in target.ZigImports.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            sb.Append(alias).Append('=').Append(dep.Label).Append('\u001f');
        }

        sb.Append('\0');
        return ContentHash.FromString(sb.ToString());
    }

    private static void AppendList(StringBuilder sb, string tag, IReadOnlyList<string> items)
    {
        sb.Append(tag).Append('=');
        foreach (var item in items)
        {
            sb.Append(item).Append('\u001f');
        }

        sb.Append('\0');
    }
}

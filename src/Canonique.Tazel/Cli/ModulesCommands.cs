// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NuGet.Versioning;
using Canonique.Tazel.Lock;
using Canonique.Tazel.Output;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Cli;

/// <summary>Implements <c>tazel modules &lt;action&gt;</c> and <c>tazel update</c>.</summary>
internal sealed class ModulesCommands(Reporter reporter, string workingDirectory, Version tazelVersion)
{
    public Task<int> RunAsync(ModulesCommand command, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        return command.Action switch
        {
            ModulesAction.Graph => GraphAsync(command),
            ModulesAction.Deps => DepsAsync(command),
            ModulesAction.Explain => ExplainAsync(command),
            ModulesAction.Tidy => ModulesMergeTidy.TidyAsync(reporter, workingDirectory, tazelVersion),
            ModulesAction.Resolve => ResolveAsync(command.Locked, command.Frozen, command.Offline),
            ModulesAction.Diff => Task.FromResult(Diff(command)),
            ModulesAction.Merge => Task.FromResult(ModulesMergeTidy.Merge(reporter, workingDirectory, tazelVersion, command)),
            ModulesAction.Export => Task.FromResult(Export(command)),
            ModulesAction.Verify => VerifyAsync(),
            _ => Task.FromResult(1),
        };
    }

    public async Task<int> UpdateAsync(UpdateCommand command, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (command.Locked || command.Frozen)
        {
            reporter.Error(
                ErrorCodes.Project,
                "tazel update cannot modify LOCK.sqlite3 under --locked or --frozen",
                "omit --locked/--frozen to refresh dependencies, or run tazel modules verify");
            return 1;
        }

        var code = await ResolveAsync(locked: false, frozen: false, offline: command.Offline, refresh: true).ConfigureAwait(false);
        if (code == 0)
        {
            reporter.Success("project dependencies updated and LOCK.sqlite3 refreshed");
        }

        return code;
    }

    /// <summary>
    /// Verifies that <c>LOCK.sqlite3</c> exists and matches <c>MODULE.csx</c> when <c>--locked</c> or <c>--frozen</c>
    /// is passed to a build or fetch command.
    /// </summary>
    public static async Task<IReadOnlyList<string>> CheckLockedAsync(string workingDirectory, Version tazelVersion)
    {
        var main = await Workspace.LoadMainModuleAsync(workingDirectory, tazelVersion).ConfigureAwait(false);
        var lockPath = Path.Combine(main.Root, Lockfile.FileName);
        if (!File.Exists(lockPath))
        {
            return [$"LOCK.sqlite3 is missing at '{lockPath}'; run 'tazel modules resolve' first"];
        }

        var doc = Lockfile.Read(lockPath);
        var requests = ModuleResolution.Requests(main);
        return Lockfile.Verify(doc, requests);
    }

    private async Task<int> ResolveAsync(bool locked, bool frozen, bool offline, bool refresh = false)
    {
        if (locked || frozen)
        {
            return await VerifyAsync().ConfigureAwait(false);
        }

        var root = ModuleFiles.FindRoot(workingDirectory);
        using var registries = Portal.Registries.For(root, Path.Combine(root, PortalDependencies.VendorDirectory), offline);
        try
        {
            var resolved = await Workspace.ResolveLockAsync(workingDirectory, tazelVersion, registries, refresh, CancellationToken.None)
                .ConfigureAwait(false);
            foreach (var yanked in registries.Yanked)
            {
                reporter.Warning(yanked);
            }

            reporter.Success($"wrote {Lockfile.FileName} ({resolved.Modules.Count} module{(resolved.Modules.Count == 1 ? "" : "s")})");
            return 0;
        }
        catch (ProjectException error)
        {
            reporter.Error(ErrorCodes.Project, error.Message);
            return 1;
        }
    }

    private async Task<int> VerifyAsync()
    {
        var main = await Workspace.LoadMainModuleAsync(workingDirectory, tazelVersion).ConfigureAwait(false);
        var lockPath = Path.Combine(main.Root, Lockfile.FileName);
        if (!File.Exists(lockPath))
        {
            reporter.Error(ErrorCodes.Project, $"LOCK.sqlite3 not found at '{lockPath}'", "run 'tazel modules resolve' to generate it");
            return 1;
        }

        var doc = Lockfile.Read(lockPath);
        var requests = ModuleResolution.Requests(main);
        var errors = Lockfile.Verify(doc, requests);
        if (errors.Count == 0)
        {
            reporter.Success($"LOCK.sqlite3 verified ({doc.Modules.Count} module{(doc.Modules.Count == 1 ? "" : "s")})");
            return 0;
        }

        foreach (var problem in errors)
        {
            reporter.Error(ErrorCodes.Project, problem);
        }

        return 1;
    }

    private int Export(ModulesCommand command)
    {
        var lockPath = FindLockfilePath();
        if (!File.Exists(lockPath))
        {
            reporter.Error(ErrorCodes.Project, $"LOCK.sqlite3 not found at '{lockPath}'");
            return 1;
        }

        var json = Lockfile.ExportJson(Lockfile.Read(lockPath));
        if (command.Path == "-")
        {
            reporter.Plain(json);
            return 0;
        }

        var targetPath = Path.GetFullPath(command.Path ?? "LOCK.dump.json", workingDirectory);
        var parent = Path.GetDirectoryName(targetPath);
        if (parent is not null && !Directory.Exists(parent))
        {
            reporter.Error(ErrorCodes.Project, $"directory '{parent}' does not exist");
            return 1;
        }

        File.WriteAllText(targetPath, json + Environment.NewLine, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        reporter.Success($"exported lockfile to {targetPath}");
        return 0;
    }

    private int Diff(ModulesCommand command)
    {
        var firstPath = Path.GetFullPath(command.Arguments[0], workingDirectory);
        var secondPath = command.Arguments.Count == 2
            ? Path.GetFullPath(command.Arguments[1], workingDirectory)
            : FindLockfilePath();

        if (!File.Exists(firstPath) || !File.Exists(secondPath))
        {
            reporter.Error(ErrorCodes.Project, $"lockfile not found: '{(!File.Exists(firstPath) ? firstPath : secondPath)}'");
            return 1;
        }

        var first = Lockfile.Read(firstPath);
        var second = Lockfile.Read(secondPath);
        var diff = Lockfile.Diff(first, second);
        if (command.Format == ModulesFormat.Markdown)
        {
            reporter.Plain(Lockfile.FormatDiffMarkdown(diff).TrimEnd());
        }
        else
        {
            PrintTextDiff(diff);
        }

        return diff.Count == 0 ? 0 : 1;
    }

    private void PrintTextDiff(IReadOnlyList<LockDiffEntry> diff)
    {
        if (diff.Count == 0)
        {
            reporter.Plain("No module changes.");
            return;
        }

        foreach (var entry in diff)
        {
            var line = entry.Kind switch
            {
                "added" => $"+ {entry.Key} {entry.NewVersion}",
                "removed" => $"- {entry.Key} {entry.OldVersion}",
                _ when entry.OldVersion == entry.NewVersion =>
                    $"! {entry.Key} {entry.OldVersion} (SHA-256 or metadata changed for the same version)",
                _ => $"~ {entry.Key} {entry.OldVersion} -> {entry.NewVersion}",
            };
            reporter.Plain(line);
        }
    }

    private async Task<int> GraphAsync(ModulesCommand command)
    {
        var doc = await LoadOrResolveForInspectionAsync(command.Locked || command.Frozen).ConfigureAwait(false);
        if (doc is null)
        {
            return 1;
        }

        var rootKey = $"{doc.RootGroup}:{doc.RootModule}";
        var versions = doc.Modules.ToDictionary(m => m.Key, m => m.Version, StringComparer.Ordinal);
        versions[rootKey] = doc.RootVersion;
        var adj = BuildAdjacency(doc.Edges, invert: command.Invert is not null);
        var start = command.Invert is not null ? ResolveNodeKey(command.Invert, versions.Keys) : rootKey;
        if (start is null)
        {
            reporter.Error(ErrorCodes.Project, $"module '{command.Invert}' is not in the dependency graph");
            return 1;
        }

        var visited = new HashSet<string>(StringComparer.Ordinal);
        PrintGraphNode(start, versions, adj, command.Depth ?? int.MaxValue, 0, "", visited, command.Duplicates);
        return 0;
    }

    private void PrintGraphNode(
        string key,
        Dictionary<string, string> versions,
        Dictionary<string, List<string>> adj,
        int maxDepth,
        int depth,
        string indent,
        HashSet<string> visited,
        bool showDuplicates)
    {
        var version = versions.TryGetValue(key, out var v) ? v : "?";
        var already = !visited.Add(key);
        reporter.Plain($"{indent}{key}@{version}{(already ? " (*)" : "")}");
        if ((already && !showDuplicates) || depth >= maxDepth || !adj.TryGetValue(key, out var children))
        {
            return;
        }

        foreach (var child in children.OrderBy(c => c, StringComparer.Ordinal))
        {
            PrintGraphNode(child, versions, adj, maxDepth, depth + 1, indent + "  ", visited, showDuplicates);
        }
    }

    private async Task<int> DepsAsync(ModulesCommand command)
    {
        var doc = await LoadOrResolveForInspectionAsync(locked: true).ConfigureAwait(false);
        if (doc is null)
        {
            return 1;
        }

        var keys = doc.Modules.Select(m => m.Key).Append($"{doc.RootGroup}:{doc.RootModule}").ToList();
        foreach (var query in command.Arguments)
        {
            var matched = ResolveNodeKey(query, keys);
            if (matched is null)
            {
                reporter.Error(ErrorCodes.Project, $"module '{query}' is not in LOCK.sqlite3");
                return 1;
            }

            var deps = doc.Edges
                .Where(e => $"{e.FromGroup}:{e.FromModule}" == matched)
                .OrderBy(e => $"{e.ToGroup}:{e.ToModule}", StringComparer.Ordinal)
                .ToList();
            reporter.Plain($"{matched}: {(deps.Count == 0 ? "(none)" : string.Join(", ", deps.Select(d => $"{d.ToGroup}:{d.ToModule} {d.VersionRange}")))}");
        }

        return 0;
    }

    private async Task<int> ExplainAsync(ModulesCommand command)
    {
        var doc = await LoadOrResolveForInspectionAsync(locked: true).ConfigureAwait(false);
        if (doc is null)
        {
            return 1;
        }

        var rootKey = $"{doc.RootGroup}:{doc.RootModule}";
        var target = ResolveNodeKey(command.Arguments[0], doc.Modules.Select(m => m.Key));
        if (target is null)
        {
            reporter.Error(ErrorCodes.Project, $"module '{command.Arguments[0]}' is not in LOCK.sqlite3");
            return 1;
        }

        var path = FindShortestPath(rootKey, target, BuildAdjacency(doc.Edges, invert: false));
        if (path is null)
        {
            reporter.Plain($"{target} is present in LOCK.sqlite3 but not reachable from {rootKey}.");
            return 1;
        }

        reporter.Plain(string.Join(" -> ", path));
        return 0;
    }

    private async Task<LockDocument?> LoadOrResolveForInspectionAsync(bool locked)
    {
        var lockPath = FindLockfilePath();
        if (File.Exists(lockPath))
        {
            return Lockfile.Read(lockPath);
        }

        if (locked)
        {
            reporter.Error(ErrorCodes.Project, $"LOCK.sqlite3 not found at '{lockPath}'", "run 'tazel modules resolve' first");
            return null;
        }

        var code = await ResolveAsync(locked: false, frozen: false, offline: true).ConfigureAwait(false);
        return code == 0 && File.Exists(lockPath) ? Lockfile.Read(lockPath) : null;
    }

    private string FindLockfilePath()
    {
        try
        {
            return Path.Combine(ModuleFiles.FindRoot(workingDirectory), Lockfile.FileName);
        }
        catch (ProjectException)
        {
            return Path.Combine(workingDirectory, Lockfile.FileName);
        }
    }

    internal static void AddExistingLockedCandidates(LockDocument existing, Dictionary<string, List<CandidateModuleVersion>> map)
    {
        var edgesByFrom = existing.Edges
            .GroupBy(e => $"{e.FromGroup}:{e.FromModule}", StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<LockEdge>)g.ToList(), StringComparer.Ordinal);

        foreach (var mod in existing.Modules)
        {
            if (!NuGetVersion.TryParse(mod.Version, out var parsed))
            {
                continue;
            }

            var deps = edgesByFrom.TryGetValue(mod.Key, out var list) ? list : [];
            AddCandidate(map, new CandidateModuleVersion(
                mod.Group, mod.Module, parsed, false, deps, mod.SourceKind, mod.Registry,
                mod.ArchiveSha256, mod.ManifestSha256, mod.LocalPath));
        }
    }

    private static void AddCandidate(Dictionary<string, List<CandidateModuleVersion>> map, CandidateModuleVersion cand)
    {
        if (!map.TryGetValue(cand.Key, out var list))
        {
            list = [];
            map[cand.Key] = list;
        }

        if (!list.Any(c => c.Version == cand.Version))
        {
            list.Add(cand);
        }
    }

    private static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static Dictionary<string, List<string>> BuildAdjacency(IReadOnlyList<LockEdge> edges, bool invert)
    {
        var adj = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var e in edges)
        {
            var from = invert ? $"{e.ToGroup}:{e.ToModule}" : $"{e.FromGroup}:{e.FromModule}";
            var to = invert ? $"{e.FromGroup}:{e.FromModule}" : $"{e.ToGroup}:{e.ToModule}";
            if (!adj.TryGetValue(from, out var list))
            {
                list = [];
                adj[from] = list;
            }

            if (!list.Contains(to, StringComparer.Ordinal))
            {
                list.Add(to);
            }
        }

        return adj;
    }

    private static string? ResolveNodeKey(string query, IEnumerable<string> keys)
    {
        var all = keys as IReadOnlyCollection<string> ?? keys.ToList();
        var normalized = query;
        var parts = query.Split(':');
        if (parts.Length >= 2)
        {
            normalized = $"{parts[0]}:{parts[1]}";
        }

        return all.FirstOrDefault(k => k.Equals(normalized, StringComparison.Ordinal))
            ?? all.FirstOrDefault(k => k.EndsWith($":{query}", StringComparison.Ordinal));
    }

    private static List<string>? FindShortestPath(string start, string goal, Dictionary<string, List<string>> adj)
    {
        var queue = new Queue<List<string>>();
        var visited = new HashSet<string>(StringComparer.Ordinal) { start };
        queue.Enqueue([start]);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            var last = current[^1];
            if (last == goal)
            {
                return current;
            }

            if (!adj.TryGetValue(last, out var nexts))
            {
                continue;
            }

            foreach (var next in nexts.OrderBy(n => n, StringComparer.Ordinal))
            {
                if (visited.Add(next))
                {
                    queue.Enqueue([.. current, next]);
                }
            }
        }

        return null;
    }
}

// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NuGet.Versioning;
using Progmasoft.Tazel.Lock;
using Progmasoft.Tazel.Output;
using Progmasoft.Tazel.Project;

namespace Progmasoft.Tazel.Cli;

/// <summary>Implements <c>tazel modules merge</c> and <c>tazel modules tidy</c>.</summary>
internal static class ModulesMergeTidy
{
    internal static int Merge(Reporter reporter, string workingDirectory, Version tazelVersion, ModulesCommand command)
    {
        var basePath = Path.GetFullPath(command.Arguments[0], workingDirectory);
        var oursPath = Path.GetFullPath(command.Arguments[1], workingDirectory);
        var theirsPath = Path.GetFullPath(command.Arguments[2], workingDirectory);
        if (!File.Exists(basePath) || !File.Exists(oursPath) || !File.Exists(theirsPath))
        {
            reporter.Error(ErrorCodes.Project, "tazel modules merge requires existing <base>, <ours>, and <theirs> lockfiles");
            return 1;
        }

        var baseDoc = Lockfile.Read(basePath);
        var oursDoc = Lockfile.Read(oursPath);
        var theirsDoc = Lockfile.Read(theirsPath);
        var catalog = BuildMergeCatalog(baseDoc, oursDoc, theirsDoc);
        var lockedKeys = oursDoc.Modules.Concat(theirsDoc.Modules)
            .Select(m => $"{m.Key}@{m.Version}")
            .ToHashSet(StringComparer.Ordinal);

        try
        {
            var mergedRequests = MergeRequests(baseDoc.Requests, oursDoc.Requests, theirsDoc.Requests);
            var merged = Z3ModuleResolver.Resolve(
                tazelVersion.ToString(3),
                oursDoc.RootGroup,
                oursDoc.RootModule,
                oursDoc.RootVersion,
                mergedRequests,
                catalog,
                lockedKeys,
                Z3ModuleResolver.DefaultResourceLimit,
                Z3ModuleResolver.DefaultTimeoutMilliseconds);
            Lockfile.Write(oursPath, merged);
            reporter.Success($"merged lockfiles into {oursPath} ({merged.Modules.Count} module{(merged.Modules.Count == 1 ? "" : "s")})");
            return 0;
        }
        catch (ResolutionException error)
        {
            reporter.Error(ErrorCodes.Project, $"lockfile merge conflict: {error.Message}");
            return 1;
        }
    }

    private static List<LockRequest> MergeRequests(
        IReadOnlyList<LockRequest> baseReqs,
        IReadOnlyList<LockRequest> oursReqs,
        IReadOnlyList<LockRequest> theirsReqs)
    {
        var baseMap = baseReqs.ToDictionary(r => r.Key, StringComparer.Ordinal);
        var oursMap = oursReqs.ToDictionary(r => r.Key, StringComparer.Ordinal);
        var theirsMap = theirsReqs.ToDictionary(r => r.Key, StringComparer.Ordinal);
        var result = new List<LockRequest>();
        var allKeys = baseMap.Keys.Union(oursMap.Keys, StringComparer.Ordinal)
            .Union(theirsMap.Keys, StringComparer.Ordinal)
            .OrderBy(k => k, StringComparer.Ordinal);

        foreach (var key in allKeys)
        {
            var hasBase = baseMap.TryGetValue(key, out var b);
            var hasOurs = oursMap.TryGetValue(key, out var o);
            var hasTheirs = theirsMap.TryGetValue(key, out var t);
            AddMergedKey(result, hasBase ? b : null, hasOurs ? o : null, hasTheirs ? t : null);
        }

        return result;
    }

    private static void AddMergedKey(List<LockRequest> result, LockRequest? b, LockRequest? o, LockRequest? t)
    {
        if (o is not null && t is not null)
        {
            result.Add(Both(o, t));
        }
        else if (o is not null && (b is null || !o.Equals(b)))
        {
            result.Add(o);
        }
        else if (t is not null && (b is null || !t.Equals(b)))
        {
            result.Add(t);
        }
    }

    /// <summary>
    /// One request that holds both sides' constraints on a module: the intersection of their NuGet ranges, since a lock
    /// keeps one request per module. Sides that cannot both hold (disjoint ranges, other aliases or registries) are a
    /// merge conflict.
    /// </summary>
    private static LockRequest Both(LockRequest ours, LockRequest theirs)
    {
        if (ours.VersionRange.Equals(theirs.VersionRange, StringComparison.Ordinal) && ours == theirs)
        {
            return ours;
        }

        if (ours.Alias != theirs.Alias || ours.Registry != theirs.Registry)
        {
            throw new ResolutionException(
                $"ours and theirs request {ours.Key} differently (alias {ours.Alias ?? "none"} or {theirs.Alias ?? "none"}, " +
                $"registry {ours.Registry ?? "none"} or {theirs.Registry ?? "none"})");
        }

        var both = VersionRange.CommonSubSet([Z3ModuleResolver.ParseRange(ours.VersionRange), Z3ModuleResolver.ParseRange(theirs.VersionRange)]);
        if (both.Equals(VersionRange.None))
        {
            throw new ResolutionException(
                $"ours requests {ours.Key} {ours.VersionRange} and theirs {theirs.VersionRange}; no version is in both");
        }

        return ours with { VersionRange = both.ToNormalizedString() };
    }

    private static Dictionary<string, IReadOnlyList<CandidateModuleVersion>> BuildMergeCatalog(
        LockDocument baseDoc, LockDocument oursDoc, LockDocument theirsDoc)
    {
        var map = new Dictionary<string, List<CandidateModuleVersion>>(StringComparer.Ordinal);
        ModulesCommands.AddExistingLockedCandidates(baseDoc, map);
        ModulesCommands.AddExistingLockedCandidates(oursDoc, map);
        ModulesCommands.AddExistingLockedCandidates(theirsDoc, map);
        return map.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<CandidateModuleVersion>)kv.Value, StringComparer.Ordinal);
    }

    internal static async Task<int> TidyAsync(Reporter reporter, string workingDirectory, Version tazelVersion)
    {
        var main = await Workspace.LoadMainModuleAsync(workingDirectory, tazelVersion).ConfigureAwait(false);
        var modulePath = Path.Combine(main.Root, ModuleFiles.ModuleFile);
        var text = await File.ReadAllTextAsync(modulePath).ConfigureAwait(false);
        var referencedAliases = CollectReferencedAliases(main.Root);
        var tree = CSharpSyntaxTree.ParseText(text);
        var root = await tree.GetRootAsync().ConfigureAwait(false);

        var defineCall = root.DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .FirstOrDefault(IsDependenciesDefine);
        if (defineCall is null || defineCall.ArgumentList.Arguments.Count == 0)
        {
            reporter.Success("MODULE.csx dependencies are already tidy.");
            return 0;
        }

        var kept = new List<(string SortKey, ArgumentSyntax Arg)>();
        var removed = 0;
        foreach (var arg in defineCall.ArgumentList.Arguments)
        {
            var alias = ExtractAliasFromDependencySyntax(arg.Expression);
            if (alias is not null && !referencedAliases.Contains(alias))
            {
                removed++;
                continue;
            }

            kept.Add((alias ?? arg.ToString(), arg));
        }

        var sorted = kept.OrderBy(k => k.SortKey, StringComparer.Ordinal).Select(k => k.Arg).ToList();
        var updatedCall = defineCall.WithArgumentList(defineCall.ArgumentList.WithArguments(SyntaxFactory.SeparatedList(sorted)));
        var updatedRoot = root.ReplaceNode(defineCall, updatedCall);
        var updatedText = updatedRoot.ToFullString();
        if (!string.Equals(text, updatedText, StringComparison.Ordinal))
        {
            await File.WriteAllTextAsync(modulePath, updatedText, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
                .ConfigureAwait(false);
        }

        reporter.Success($"tidied MODULE.csx ({removed} unused dependenc{(removed == 1 ? "y" : "ies")} removed)");
        return 0;
    }

    private static bool IsDependenciesDefine(InvocationExpressionSyntax call) =>
        call.Expression is MemberAccessExpressionSyntax ma &&
        ma.Name.Identifier.ValueText == "Define" &&
        ma.Expression is IdentifierNameSyntax id &&
        id.Identifier.ValueText == "Dependencies";

    private static string? ExtractAliasFromDependencySyntax(ExpressionSyntax expression)
    {
        var assignments = expression.DescendantNodes().OfType<AssignmentExpressionSyntax>().ToList();
        var alias = FindStringLiteralAssignment(assignments, "Alias")
            ?? FindStringLiteralAssignment(assignments, "Name");
        return alias;
    }

    private static string? FindStringLiteralAssignment(List<AssignmentExpressionSyntax> assignments, string propertyName)
    {
        foreach (var assign in assignments)
        {
            if (assign.Left is IdentifierNameSyntax id &&
                id.Identifier.ValueText == propertyName &&
                assign.Right is LiteralExpressionSyntax lit &&
                lit.IsKind(SyntaxKind.StringLiteralExpression))
            {
                return lit.Token.ValueText;
            }
        }

        return null;
    }

    private static HashSet<string> CollectReferencedAliases(string root)
    {
        var aliases = new HashSet<string>(StringComparer.Ordinal);
        foreach (var buildFile in Directory.EnumerateFiles(root, ModuleFiles.BuildFile, SearchOption.AllDirectories))
        {
            if (buildFile.Contains($"{Path.DirectorySeparatorChar}.tazel{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            {
                continue;
            }

            var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(buildFile));
            foreach (var lit in tree.GetRoot().DescendantNodes().OfType<LiteralExpressionSyntax>())
            {
                if (!lit.IsKind(SyntaxKind.StringLiteralExpression))
                {
                    continue;
                }

                var value = lit.Token.ValueText;
                if (value.StartsWith('@') && value.IndexOf("//", StringComparison.Ordinal) is > 1 and var slash)
                {
                    aliases.Add(value[1..slash]);
                }
            }
        }

        return aliases;
    }
}

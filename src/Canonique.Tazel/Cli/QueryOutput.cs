// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Output;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Cli;

/// <summary>Formats the results of <c>tazel query</c>, <c>cquery</c>, and <c>aquery</c>.</summary>
internal static class QueryOutput
{
    /// <summary>A target of an answer; <c>cquery</c> gives it once for each configuration it has, <c>query</c> none.</summary>
    internal readonly record struct Result(ProjectTarget Target, string? Configuration);

    /// <summary>Allowed <c>--output</c> format names (no underscores; kebab-case or lowercase, plus <c>C#</c>).</summary>
    public static IReadOnlyList<string> AllowedFormats { get; } =
    [
        "label",
        "labelkind",
        "build",
        "package",
        "location",
        "graph",
        "xml",
        "proto",
        "streamedproto",
        "streamed-jsonproto",
        "csx",
        "C#",
        "minrank",
        "maxrank",
    ];

    private static readonly Dictionary<QueryFormat, Action<Reporter, IReadOnlyList<Result>>> Formatters =
        new()
        {
            [QueryFormat.Label] = (r, t) => WriteEach(r, t, x => FormatLabel(x)),
            [QueryFormat.LabelKind] = (r, t) => WriteEach(r, t, x => $"{Query.KindOf(x.Target)} {FormatLabel(x)}"),
            [QueryFormat.Package] = (r, t) => WritePackages(r, Targets(t)),
            [QueryFormat.Location] = (r, t) => WriteEach(r, t, x => $"{x.Target.Place}: {Query.KindOf(x.Target)} {FormatLabel(x)}"),
            [QueryFormat.Graph] = (r, t) => WriteGraph(r, Targets(t)),
            [QueryFormat.Xml] = WriteXml,
            [QueryFormat.MinRank] = (r, t) => WriteRanks(r, Targets(t), max: false),
            [QueryFormat.MaxRank] = (r, t) => WriteRanks(r, Targets(t), max: true),
            [QueryFormat.Proto] = WriteJsonTargets,
            [QueryFormat.StreamedProto] = WriteJsonTargets,
            [QueryFormat.StreamedJsonProto] = WriteJsonTargets,
            [QueryFormat.Csx] = (r, t) => WriteCsxTargets(r, Targets(t)),
            [QueryFormat.CSharp] = (r, t) => WriteCsxTargets(r, Targets(t)),
            [QueryFormat.Build] = (r, t) => WriteCsxTargets(r, Targets(t)),
        };

    private static readonly Dictionary<string, QueryFormat> FormatsByName = new(StringComparer.Ordinal)
    {
        ["label"] = QueryFormat.Label,
        ["labelkind"] = QueryFormat.LabelKind,
        ["build"] = QueryFormat.Build,
        ["package"] = QueryFormat.Package,
        ["location"] = QueryFormat.Location,
        ["graph"] = QueryFormat.Graph,
        ["xml"] = QueryFormat.Xml,
        ["proto"] = QueryFormat.Proto,
        ["streamedproto"] = QueryFormat.StreamedProto,
        ["streamed-jsonproto"] = QueryFormat.StreamedJsonProto,
        ["csx"] = QueryFormat.Csx,
        ["C#"] = QueryFormat.CSharp,
        ["minrank"] = QueryFormat.MinRank,
        ["maxrank"] = QueryFormat.MaxRank,
    };

    /// <summary>Parses a <c>--output</c> format name into a strongly typed <see cref="QueryFormat"/>.</summary>
    public static bool TryParseFormat(string text, out QueryFormat format) =>
        FormatsByName.TryGetValue(text, out format);

    /// <summary>Writes formatted target results for <c>query</c> or <c>cquery</c>.</summary>
    public static void WriteTargets(Reporter reporter, IReadOnlyList<Result> results, QueryFormat format)
    {
        if (!Formatters.TryGetValue(format, out var write))
        {
            throw new CommandLineException($"unsupported query output format '{format}'");
        }

        write(reporter, results);
    }

    // For the formats that say nothing of configurations.
    private static List<ProjectTarget> Targets(IReadOnlyList<Result> results) =>
        results.Select(result => result.Target).Distinct().ToList();

    private static void WriteEach(Reporter reporter, IReadOnlyList<Result> results, Func<Result, string> render)
    {
        foreach (var result in results)
        {
            reporter.Plain(render(result));
        }
    }

    private static void WritePackages(Reporter reporter, IReadOnlyList<ProjectTarget> targets)
    {
        foreach (var pkg in targets.Select(t => t.Label.Package.ToString()).Distinct(StringComparer.Ordinal))
        {
            reporter.Plain(pkg);
        }
    }

    /// <summary>Writes one <c>aquery</c> action in the requested format.</summary>
    public static void WriteAction(
        Reporter reporter, BuildAction action, ProjectTarget target, string configuration, QueryFormat format)
    {
        var command = action.Work is null
            ? Reporter.Quote(action.Command)
            : "(in Tazel) " + string.Join(' ', action.Command);
        if (format is QueryFormat.StreamedJsonProto or QueryFormat.Proto or QueryFormat.StreamedProto)
        {
            var payload = new
            {
                description = action.Description,
                target = target.Label.ToString(),
                configuration,
                command,
                inputs = action.Inputs,
                outputs = action.Outputs,
            };
            reporter.Plain(JsonSerializer.Serialize(payload));
            return;
        }

        reporter.Plain($"action '{action.Description}'\n  Target: {target.Label} ({configuration})\n" +
            $"  Command: {command}\n" +
            $"  Inputs: [{string.Join(", ", action.Inputs)}]\n  Outputs: [{string.Join(", ", action.Outputs)}]\n");
    }

    private static string FormatLabel(Result result) =>
        result.Configuration is null ? result.Target.Label.ToString() : $"{result.Target.Label} ({result.Configuration})";

    private static void WriteGraph(Reporter reporter, IReadOnlyList<ProjectTarget> targets)
    {
        var sb = new StringBuilder();
        sb.AppendLine("digraph mygraph {");
        sb.AppendLine("  node [shape=box];");
        var set = new HashSet<ProjectTarget>(targets);
        foreach (var target in targets)
        {
            sb.Append("  \"").Append(target.Label).AppendLine("\";");
            foreach (var dep in target.Dependencies.Where(set.Contains))
            {
                sb.Append("  \"").Append(target.Label).Append("\" -> \"").Append(dep.Label).AppendLine("\";");
            }
        }

        sb.Append('}');
        reporter.Plain(sb.ToString());
    }

    private static void WriteXml(Reporter reporter, IReadOnlyList<Result> results)
    {
        var root = new XElement("query", new XAttribute("version", "2"));
        foreach (var (target, configuration) in results)
        {
            var rule = new XElement("rule",
                new XAttribute("class", Query.KindOf(target)),
                new XAttribute("location", target.Place),
                new XAttribute("name", target.Label.ToString()));
            if (configuration is not null)
            {
                rule.Add(new XAttribute("configuration", configuration));
            }

            root.Add(rule);
        }

        reporter.Plain(new XDocument(root).ToString());
    }

    private static void WriteRanks(Reporter reporter, IReadOnlyList<ProjectTarget> targets, bool max)
    {
        var set = new HashSet<ProjectTarget>(targets);
        var memo = new Dictionary<ProjectTarget, int>();
        foreach (var target in targets)
        {
            reporter.Plain($"{RankOf(target, set, memo, max)} {target.Label}");
        }
    }

    private static int RankOf(ProjectTarget target, HashSet<ProjectTarget> set, Dictionary<ProjectTarget, int> memo, bool max)
    {
        if (memo.TryGetValue(target, out var cached))
        {
            return cached;
        }

        memo[target] = 0;
        var deps = target.Dependencies.Where(set.Contains).Select(dep => RankOf(dep, set, memo, max) + 1).ToList();
        var rank = deps.Count == 0 ? 0 : (max ? deps.Max() : deps.Min());
        memo[target] = rank;
        return rank;
    }

    private static void WriteJsonTargets(Reporter reporter, IReadOnlyList<Result> results)
    {
        foreach (var (target, configuration) in results)
        {
            var payload = new
            {
                kind = Query.KindOf(target),
                label = target.Label.ToString(),
                location = target.Place,
                configuration,
                dependencies = target.Dependencies.Select(d => d.Label.ToString()).ToArray(),
            };
            reporter.Plain(JsonSerializer.Serialize(payload));
        }
    }

    private static void WriteCsxTargets(Reporter reporter, IReadOnlyList<ProjectTarget> targets)
    {
        foreach (var target in targets)
        {
            var deps = string.Join(", ", target.Dependencies.Select(d => $"\"{d.Label}\""));
            reporter.Plain($"// {target.Place}");
            reporter.Plain($"{Query.KindOf(target)}(\"{target.Label.Name}\", new() {{ Depends = [{deps}] }});");
        }
    }
}

// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Progmasoft.Tazel.Driver;
using Progmasoft.Tazel.Output;
using Progmasoft.Tazel.Project;

namespace Progmasoft.Tazel.Cli;

/// <summary>Formats the results of <c>tazel query</c>, <c>cquery</c>, and <c>aquery</c>.</summary>
internal static class QueryOutput
{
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

    private static readonly Dictionary<QueryFormat, Action<Reporter, IReadOnlyList<ProjectTarget>, string?>> Formatters =
        new()
        {
            [QueryFormat.Label] = (r, t, c) => WriteEach(r, t, x => FormatLabel(x, c)),
            [QueryFormat.LabelKind] = (r, t, c) => WriteEach(r, t, x => $"{Query.KindOf(x)} {FormatLabel(x, c)}"),
            [QueryFormat.Package] = (r, t, _) => WritePackages(r, t),
            [QueryFormat.Location] = (r, t, c) => WriteEach(r, t, x => $"{x.Place}: {Query.KindOf(x)} {FormatLabel(x, c)}"),
            [QueryFormat.Graph] = (r, t, _) => WriteGraph(r, t),
            [QueryFormat.Xml] = WriteXml,
            [QueryFormat.MinRank] = (r, t, _) => WriteRanks(r, t, max: false),
            [QueryFormat.MaxRank] = (r, t, _) => WriteRanks(r, t, max: true),
            [QueryFormat.Proto] = WriteJsonTargets,
            [QueryFormat.StreamedProto] = WriteJsonTargets,
            [QueryFormat.StreamedJsonProto] = WriteJsonTargets,
            [QueryFormat.Csx] = (r, t, _) => WriteCsxTargets(r, t),
            [QueryFormat.CSharp] = (r, t, _) => WriteCsxTargets(r, t),
            [QueryFormat.Build] = (r, t, _) => WriteCsxTargets(r, t),
        };

    /// <summary>Parses a <c>--output</c> format name into a strongly typed <see cref="QueryFormat"/>.</summary>
    public static bool TryParseFormat(string text, out QueryFormat format)
    {
        switch (text)
        {
            case "label": format = QueryFormat.Label; return true;
            case "labelkind": format = QueryFormat.LabelKind; return true;
            case "build": format = QueryFormat.Build; return true;
            case "package": format = QueryFormat.Package; return true;
            case "location": format = QueryFormat.Location; return true;
            case "graph": format = QueryFormat.Graph; return true;
            case "xml": format = QueryFormat.Xml; return true;
            case "proto": format = QueryFormat.Proto; return true;
            case "streamedproto": format = QueryFormat.StreamedProto; return true;
            case "streamed-jsonproto": format = QueryFormat.StreamedJsonProto; return true;
            case "csx": format = QueryFormat.Csx; return true;
            case "C#": format = QueryFormat.CSharp; return true;
            case "minrank": format = QueryFormat.MinRank; return true;
            case "maxrank": format = QueryFormat.MaxRank; return true;
            default: format = default; return false;
        }
    }

    /// <summary>Writes formatted target results for <c>query</c> or <c>cquery</c>.</summary>
    public static void WriteTargets(
        Reporter reporter, IReadOnlyList<ProjectTarget> targets, QueryFormat format, string? configuration)
    {
        if (!Formatters.TryGetValue(format, out var write))
        {
            throw new CommandLineException($"unsupported query output format '{format}'");
        }

        write(reporter, targets, configuration);
    }

    private static void WriteEach(Reporter reporter, IReadOnlyList<ProjectTarget> targets, Func<ProjectTarget, string> render)
    {
        foreach (var target in targets)
        {
            reporter.Plain(render(target));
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

    private static string FormatLabel(ProjectTarget target, string? configuration) =>
        configuration is null ? target.Label.ToString() : $"{target.Label} ({configuration})";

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

    private static void WriteXml(Reporter reporter, IReadOnlyList<ProjectTarget> targets, string? configuration)
    {
        var root = new XElement("query", new XAttribute("version", "2"));
        foreach (var target in targets)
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

    private static void WriteJsonTargets(Reporter reporter, IReadOnlyList<ProjectTarget> targets, string? configuration)
    {
        foreach (var target in targets)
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

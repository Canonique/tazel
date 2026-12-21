// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Progmasoft.Tazel.CadreCeleste;
using Progmasoft.Tazel.Daemon;
using Progmasoft.Tazel.Driver;
using Progmasoft.Tazel.Output;
using Progmasoft.Tazel.Project;

namespace Progmasoft.Tazel.Cli;

/// <summary>Implements <c>tazel dump</c>: inspects the running daemon and Cadre Celeste state without starting one.</summary>
internal sealed class DumpCommands(Reporter reporter, string workingDirectory)
{
    // The limits a build here would run under: the defaults, tazel_options.txt, then --local-resources.
    private IReadOnlyList<ResourceLimit> Limits(DumpCommand command)
    {
        try
        {
            return LocalResources.Resolve(Dsl.Options.TazelOptionsFile.Effective(workingDirectory).Options.LocalResources,
                command.LocalResources, HostResources.Current);
        }
        catch (FormatException error)
        {
            throw new CommandLineException(error.Message, error);
        }
    }

    // Views of nodes the graph of builds does not have yet: functions and directories come with the daemon slice.
    private static readonly HashSet<CadreCelesteDumpView> NotKept =
        [CadreCelesteDumpView.FuncGraph, CadreCelesteDumpView.ActiveDirs, CadreCelesteDumpView.ActiveDirsFrontierDeps];

    public const int MaxFilterLength = 16 * 1024;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static readonly IReadOnlyList<string> CadreCelesteViews =
        ["false", "summary", "count", "value", "deps", "rdeps", "funcgraph", "active-dirs", "active-dirs-frontier-deps"];

    /// <summary>Parses a <c>--cadre-celeste</c> view name into a strongly typed <see cref="CadreCelesteDumpView"/>.</summary>
    public static CadreCelesteDumpView ParseView(string text) => text switch
    {
        "false" => CadreCelesteDumpView.False,
        "summary" => CadreCelesteDumpView.Summary,
        "count" => CadreCelesteDumpView.Count,
        "value" => CadreCelesteDumpView.Value,
        "deps" => CadreCelesteDumpView.Deps,
        "rdeps" => CadreCelesteDumpView.RDeps,
        "funcgraph" => CadreCelesteDumpView.FuncGraph,
        "active-dirs" => CadreCelesteDumpView.ActiveDirs,
        "active-dirs-frontier-deps" => CadreCelesteDumpView.ActiveDirsFrontierDeps,
        _ => throw new CommandLineException($"unsupported --cadre-celeste view '{text}'"),
    };

    /// <summary>Returns the canonical CLI / JSON view name for <paramref name="view"/>.</summary>
    public static string ViewName(CadreCelesteDumpView view) => view switch
    {
        CadreCelesteDumpView.False => "false",
        CadreCelesteDumpView.Summary => "summary",
        CadreCelesteDumpView.Count => "count",
        CadreCelesteDumpView.Value => "value",
        CadreCelesteDumpView.Deps => "deps",
        CadreCelesteDumpView.RDeps => "rdeps",
        CadreCelesteDumpView.FuncGraph => "funcgraph",
        CadreCelesteDumpView.ActiveDirs => "active-dirs",
        CadreCelesteDumpView.ActiveDirsFrontierDeps => "active-dirs-frontier-deps",
        _ => throw new ArgumentOutOfRangeException(nameof(view), view, "Unknown Cadre Celeste dump view."),
    };

    /// <summary>Validates an optional <c>--filter</c> regex under the 16 KiB / 250 ms limits.</summary>
    public static void ValidateFilter(string? filter)
    {
        if (filter is null)
        {
            return;
        }

        if (filter.Length > MaxFilterLength)
        {
            throw new CommandLineException($"--filter exceeds the {MaxFilterLength}-byte limit");
        }

        try
        {
            _ = new Regex(filter, RegexOptions.None, RegexTimeout);
        }
        catch (ArgumentException error)
        {
            throw new CommandLineException($"--filter is not a valid regular expression: {error.Message}", error);
        }
    }

    /// <summary>Queries the running daemon and prints the requested sections in text or JSON.</summary>
    public async Task<int> RunAsync(DumpCommand command, CancellationToken cancel)
    {
        ValidateFilter(command.Filter);
        var config = DaemonConfig.FromEnvironment();
        var status = await DaemonClient.TryStatusAsync(config, cancel).ConfigureAwait(false);
        if (status is null)
        {
            reporter.Error(
                ErrorCodes.Project,
                "no daemon is running; start one with 'tazel dotnet daemon start'",
                "tazel dump never starts a daemon on its own",
                null);
            return 1;
        }

        if (command.Format == DumpFormat.Json)
        {
            WriteJson(command, config, status);
            return 0;
        }

        WriteText(command, config, status);
        return 0;
    }

    private void WriteJson(DumpCommand command, DaemonConfig config, DaemonReply status)
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (command.IncludeDaemon)
        {
            payload["daemon"] = new
            {
                pid = status.Pid,
                uptimeSeconds = status.UptimeSeconds,
                tazelVersion = status.TazelVersion,
                dotnetVersion = status.DotnetVersion,
                maxHeapBytes = status.MaxHeapBytes,
                heapBytes = status.HeapBytes,
                socketPath = config.SocketPath,
            };
        }

        if (command.IncludeWatcher)
        {
            payload["watcher"] = new { watchedRoots = Array.Empty<string>(), events = 0, overflows = 0 };
        }

        if (command.IncludeScripts)
        {
            payload["scripts"] = new { compiledCount = 0 };
        }

        if (command.IncludeExecutor)
        {
            payload["executor"] = new
            {
                activeCommand = status.ActiveCommand,
                running = status.ActiveCommand is null ? 0 : 1,
                queued = 0,
                localResources = Limits(command).Select(limit => new { name = limit.Name, amount = limit.Amount, origin = limit.Origin }),
            };
        }

        if (command.CadreCelesteView != CadreCelesteDumpView.False)
        {
            var (graph, where) = Graph(command.Filter);
            payload["cadreCeleste"] = new
            {
                view = ViewName(command.CadreCelesteView),
                filter = command.Filter,
                label = command.Label,
                graph = graph is null ? null : where,
                note = graph is null ? where : null,
                revision = graph?.Revision,
                nodes = graph?.Nodes.Count ?? 0,
                lastCommand = graph is null ? null : new { green = graph.GreenHits, red = graph.RedEvaluations, pruned = graph.PrunedEvaluations },
                kinds = graph?.Nodes.GroupBy(node => node.Key.Kind, StringComparer.Ordinal)
                    .OrderBy(group => group.Key, StringComparer.Ordinal)
                    .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal),
                dependencies = graph is not null && command.CadreCelesteView == CadreCelesteDumpView.Deps
                    ? graph.Nodes.OrderBy(node => node.Key.ToString(), StringComparer.Ordinal)
                        .Select(node => new { key = node.Key.ToString(), on = node.Dependencies.Select(dep => dep.ToString()).ToList() })
                        .ToList()
                    : null,
            };
        }

        if (command.IncludeMemory)
        {
            payload["memory"] = new { heapBytes = status.HeapBytes, maxHeapBytes = status.MaxHeapBytes };
        }

        reporter.Plain(JsonSerializer.Serialize(payload, JsonOptions));
    }

    /// <summary>The text lines of the Cadre Celeste section for <paramref name="view"/>.</summary>
    internal static IReadOnlyList<string> GraphLines(string workingDirectory, CadreCelesteDumpView view, string? filter)
    {
        var (graph, where) = Graph(workingDirectory, filter);
        if (graph is null)
        {
            return [where];
        }

        var name = ViewName(view);
        if (NotKept.Contains(view))
        {
            return [$"{name}: not kept; the graph of builds ({where}) holds actions, their keys and files, and function and " +
                "directory nodes come with the daemon"];
        }

        return [$"graph: {where}", .. graph.Format(name).ReplaceLineEndings("\n").Split('\n')];
    }

    private (GraphSnapshot? Graph, string Where) Graph(string? filter) => Graph(workingDirectory, filter);

    /// <summary>
    /// The Cadre Celeste graph of the module around <paramref name="workingDirectory"/> as the last build saved it, its
    /// nodes narrowed to the keys <paramref name="filter"/> matches; with null, why there is none.
    /// </summary>
    private static (GraphSnapshot? Graph, string Where) Graph(string workingDirectory, string? filter)
    {
        if (ModuleFiles.RootOf(workingDirectory) is not { } root)
        {
            return (null, "not in a module, so there is no graph to show");
        }

        var path = Path.Combine(root, ModuleFiles.StateDirectory, ActionGraph.RelativePath);
        if (!File.Exists(path))
        {
            return (null, $"no graph in {path} yet; a build writes it");
        }

        GraphSnapshot graph;
        try
        {
            graph = CadreCelesteStore.Load(path);
        }
        catch (Exception problem) when (problem is InvalidDataException or SqliteException or IOException or FormatException)
        {
            return (null, $"the graph {path} does not open: {problem.Message}");
        }

        if (filter is null)
        {
            return (graph, path);
        }

        var pattern = new Regex(filter, RegexOptions.None, RegexTimeout);
        return (graph with { Nodes = [.. graph.Nodes.Where(node => pattern.IsMatch(node.Key.ToString()))] }, path);
    }

    private void WriteText(DumpCommand command, DaemonConfig config, DaemonReply status)
    {
        if (command.IncludeDaemon)
        {
            reporter.Strong("daemon");
            reporter.Plain($"  pid:      {status.Pid}");
            reporter.Plain($"  uptime:   {status.UptimeSeconds}s");
            reporter.Plain($"  tazel:    {status.TazelVersion}");
            reporter.Plain($"  dotnet:   {status.DotnetVersion}");
            reporter.Plain($"  heap:     {status.HeapBytes} / {status.MaxHeapBytes} bytes");
            reporter.Plain($"  socket:   {config.SocketPath}");
        }

        if (command.IncludeWatcher)
        {
            reporter.Strong("watcher");
            reporter.Plain("  watched roots: 0 (events: 0, overflows: 0)");
        }

        if (command.IncludeScripts)
        {
            reporter.Strong("scripts");
            reporter.Plain("  compiled assemblies: 0");
        }

        if (command.IncludeExecutor)
        {
            reporter.Strong("executor");
            reporter.Plain($"  active: {status.ActiveCommand ?? "(idle)"}, queued: 0");
            reporter.Plain("  local resources:");
            foreach (var limit in Limits(command))
            {
                reporter.Plain($"    {limit.Name} = {limit.Amount} ({limit.Origin})");
            }

            reporter.Plain("    any other resource a target declares: unlimited");
        }

        if (command.CadreCelesteView != CadreCelesteDumpView.False)
        {
            reporter.Strong($"cadre-celeste ({ViewName(command.CadreCelesteView)})");
            foreach (var line in GraphLines(workingDirectory, command.CadreCelesteView, command.Filter))
            {
                reporter.Plain($"  {line}");
            }
        }

        if (command.IncludeMemory)
        {
            reporter.Strong("memory");
            reporter.Plain($"  gc heap: {status.HeapBytes} bytes (limit {status.MaxHeapBytes} bytes)");
        }
    }
}

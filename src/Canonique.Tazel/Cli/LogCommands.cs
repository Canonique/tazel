// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Output;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Cli;

/// <summary>Implements the read-only <c>tazel log</c> inspection commands.</summary>
internal sealed class LogCommands(Reporter reporter, string workingDirectory, Version tazelVersion)
{
    private static readonly string[] CacheBuckets =
        ["out", "build", "testlogs", "coverage", "zig-cache", "package", "downloads", Project.ScriptCache.Directory];

    /// <summary>Dispatches one <c>tazel log &lt;action&gt;</c> subcommand.</summary>
    public int Run(LogAction action, string? argument = null) => action switch
    {
        LogAction.Why => Why(argument ?? throw new CommandLineException("tazel log why takes one target label")),
        LogAction.Workspace => Workspace(),
        LogAction.Cache => Cache(),
        LogAction.Daemon => Daemon(),
        LogAction.Registries => Registries(),
        LogAction.WhatRan => WhatRan(failedOnly: false),
        LogAction.WhatFailed => WhatRan(failedOnly: true),
        LogAction.WhatUp => WhatUp(),
        LogAction.Snoop => Snoop(),
        _ => throw new CommandLineException($"tazel log has no '{action}'"),
    };

    /// <summary>
    /// tazel log why: for each action of the target that ran in the last build, the chain from the first cause, a changed
    /// source or command, through the actions that rebuilt what it reads. Reads one file; loads no BUILD.csx.
    /// </summary>
    private int Why(string text)
    {
        var root = ModuleFiles.FindRoot(workingDirectory);
        var label = Label.Labels.Target(text, CurrentPackage(root)).ToString();
        var reasons = Driver.RebuildReasons.Read(Path.Combine(root, ModuleFiles.StateDirectory));
        if (reasons is null)
        {
            reporter.Status("no build has been recorded here yet; build first, then ask why");
            return 0;
        }

        var own = reasons.Where(reason => reason.Target == label).ToList();
        if (own.Count == 0)
        {
            reporter.Status($"{label} was not rebuilt in the last build: all it needed was current");
            return 0;
        }

        foreach (var reason in own)
        {
            var chain = Driver.RebuildReasons.Chain(reason, reasons);
            reporter.Plain($"{reason.Description}:");
            reporter.Plain($"  {Cause(chain[0], root)}");
            foreach (var step in chain)
            {
                reporter.Plain($"  -> {step.Description}");
            }
        }

        return 0;
    }

    private static string Cause(Driver.RebuildReason reason, string root)
    {
        var file = reason.File is null ? null : FileSets.ToRoot(reason.File, root);
        return reason.Cause switch
        {
            Driver.RebuildCause.NoRecord => "no earlier run was recorded (first build, or after tazel clean)",
            Driver.RebuildCause.CommandChanged => "its command, directory or environment changed",
            Driver.RebuildCause.InputChanged when reason.Now is null => $"{file} was removed",
            Driver.RebuildCause.InputChanged => $"{file} changed ({Short(reason.Was)} -> {Short(reason.Now)})",
            Driver.RebuildCause.InputAdded => $"{file} is read for the first time",
            Driver.RebuildCause.OutputChanged => $"{file}, which it writes, was changed or removed since",
            _ => "--nocache, --recompile or a disabled local cache ran it regardless",
        };
    }

    private static string Short(string? digest) => digest is null ? "none" : digest[..12];

    // The package of the working directory: the nearest directory up to the module root with a BUILD.csx.
    private Label.PackageId CurrentPackage(string root)
    {
        var directory = Path.GetFullPath(workingDirectory);
        while (directory.Length > root.Length && !File.Exists(Path.Combine(directory, ModuleFiles.BuildFile)))
        {
            directory = Path.GetDirectoryName(directory)!;
        }

        var relative = FileSets.ToRoot(directory, root);
        return new Label.PackageId(null, relative == "." ? "" : relative);
    }

    private int Workspace()
    {
        var root = ModuleFiles.FindRoot(workingDirectory);
        reporter.Plain(root);
        return 0;
    }

    private int Cache()
    {
        var root = ModuleFiles.FindRoot(workingDirectory);
        var state = Path.Combine(root, ModuleFiles.StateDirectory);
        if (!Directory.Exists(state))
        {
            reporter.Plain($"cache: empty ({state} does not exist)");
            return 0;
        }

        long totalBytes = 0;
        int totalFiles = 0;
        foreach (var bucket in CacheBuckets)
        {
            var path = Path.Combine(state, bucket);
            if (!Directory.Exists(path))
            {
                continue;
            }

            var files = FileTree.Files(path).ToList();
            var bytes = files.Sum(file => new FileInfo(file).Length);
            totalFiles += files.Count;
            totalBytes += bytes;
            reporter.Plain($"{bucket,-16} {files.Count,6} files  {bytes} bytes");
        }

        reporter.Status($"total: {totalFiles} files ({totalBytes} bytes) in {state}");
        return 0;
    }

    private int Daemon()
    {
        // Always answers, even when no daemon is running, and never starts one.
        var config = Tazel.Daemon.DaemonConfig.FromEnvironment();
        var status = Tazel.Daemon.DaemonClient.TryStatusAsync(config, System.Threading.CancellationToken.None)
            .GetAwaiter().GetResult();
        if (status is not null)
        {
            reporter.Plain("running: true");
            reporter.Plain($"pid:     {status.Pid}");
            reporter.Plain($"uptime:  {status.UptimeSeconds}s");
            reporter.Plain($"tazel:   {status.TazelVersion}");
            reporter.Plain($"dotnet:  {status.DotnetVersion}");
            reporter.Plain($"memory:  {status.HeapBytes} bytes (limit {status.MaxHeapBytes} bytes)");
            reporter.Plain($"socket:  {config.SocketPath}");
            if (status.OnSave is { } onSave)
            {
                reporter.Plain($"on save: {onSave}");
            }

            return 0;
        }

        var heap = GC.GetTotalMemory(forceFullCollection: false);
        reporter.Plain("running: false");
        reporter.Plain($"tazel:   {tazelVersion.ToString(3)}");
        reporter.Plain($"dotnet:  .NET {Environment.Version}");
        reporter.Plain($"memory:  {heap} bytes (current process GC heap)");
        return 0;
    }

    private int Registries()
    {
        var resolved = Dsl.Registries.TazelRegistriesFile.Load(workingDirectory);
        reporter.Plain($"source: {resolved.Source ?? "built-in"}");
        foreach (var entry in resolved.Entries)
        {
            var sanitized = entry.Address.IsFile ? entry.Address.LocalPath : SanitizeUri(entry.Address);
            var mirrorNote = entry.Mirrors.Count > 1 ? $" (+{entry.Mirrors.Count - 1} mirrors)" : string.Empty;
            var tag = entry.IsBuiltIn ? " (built-in)" : string.Empty;
            var when = !entry.Enabled ? "off" : entry.Priority == 0 ? "only by name" : $"priority {entry.Priority}";
            reporter.Plain($"{entry.Name}{tag}  {sanitized}{mirrorNote}  {when}");
            if (!string.IsNullOrWhiteSpace(entry.Doc) && !entry.IsBuiltIn)
            {
                reporter.Plain($"  {entry.Doc}");
            }

            if (entry.HasAbsoluteLocalMirror && resolved.Source is { } source && File.Exists(Path.Combine(Path.GetDirectoryName(source)!, ModuleFiles.ModuleFile)))
            {
                reporter.Plain("  this path is on this computer only; a path from the module, such as ../registry, is right on others too");
            }

            foreach (var group in entry.Groups)
            {
                reporter.Plain($"  {group} from here alone");
            }
        }

        reporter.Plain("global-credential-providers: (none)");
        return 0;
    }

    private static string SanitizeUri(Uri uri)
    {
        var builder = new UriBuilder(uri) { UserName = string.Empty, Password = string.Empty };
        return builder.Uri.AbsoluteUri.TrimEnd('/');
    }

    private int WhatRan(bool failedOnly)
    {
        var root = ModuleFiles.FindRoot(workingDirectory);
        var state = Path.Combine(root, ModuleFiles.StateDirectory);
        // Each configuration keeps its test logs: testlogs/<key>/test.log, a label file beside it; state.sqlite3 records
        // which of them failed.
        var failures = FailedTests(state);
        var entries = OutputLayout.Configurations(state)
            .SelectMany(configuration =>
            {
                var logs = Path.Combine(configuration, OutputLayout.TestLogsDirectory);
                return Directory.Exists(logs)
                    ? Directory.EnumerateDirectories(logs)
                        .Where(directory => Path.GetFileName(directory) != TestRunner.PassedDirectory)
                        .Select(directory => (Configuration: configuration, Log: new FileInfo(Path.Combine(directory, "test.log"))))
                        .Where(entry => entry.Log.Exists)
                    : [];
            });

        var shown = LastBuild(state, failedOnly);
        foreach (var (configuration, log) in entries)
        {
            var key = log.Directory!.Name;
            var labelFile = Path.Combine(log.DirectoryName!, TestRunner.LabelFile);
            var label = File.Exists(labelFile) ? File.ReadAllText(labelFile).Trim() : key;
            var where = Path.GetRelativePath(Path.Combine(state, "out"), configuration).Replace('\\', '/');
            var passed = !failures.Contains((where, label));
            if (failedOnly && passed)
            {
                continue;
            }

            var status = passed ? "PASSED" : "FAILED";
            var waitFile = Path.Combine(log.DirectoryName!, TestRunner.WaitFile);
            var waited = File.Exists(waitFile) &&
                long.TryParse(File.ReadAllText(waitFile).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var milliseconds)
                    ? milliseconds * 1000 : 0;
            shown.Add((new DateTimeOffset(log.LastWriteTimeUtc), $"{status,-6}  {label}  ({where}){Waited(waited)}"));
        }

        if (shown.Count == 0)
        {
            reporter.Plain(failedOnly ? "no failed runs recorded" : "no runs recorded");
            return 0;
        }

        foreach (var (time, line) in shown.OrderByDescending(entry => entry.Time))
        {
            reporter.Plain($"{time.UtcDateTime:O}  {line}");
        }

        return 0;
    }

    // The actions the last build ran, from its trace: when each ended, how long it ran, and how long it was ready and waited
    // for a job slot or the machine's load.
    private static List<(DateTimeOffset Time, string Line)> LastBuild(string state, bool failedOnly)
    {
        if (BuildTrace.ReadBuild(state) is not { } build)
        {
            return [];
        }

        return build.Spans.Where(span => span.Failed || !failedOnly).Select(span =>
        {
            var status = span.Cached ? "CACHED" : span.Ok ? "RAN" : span.Failed ? "FAILED" : "HALTED";
            return (build.Started + TimeSpan.FromMicroseconds(span.End),
                $"{status,-6}  {span.Description}  ({Milliseconds(span.Duration - span.Held)}){Waited(span.Waited + span.Held)}");
        }).ToList();
    }

    // Less than a millisecond is the cost of starting anything, not a wait for something.
    private static string Waited(long microseconds) => microseconds < 1000 ? "" : $"  waited {Milliseconds(microseconds)}";

    private static string Milliseconds(long microseconds) =>
        (microseconds / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + " ms";

    /// <summary>The configurations and labels of the tests whose last run failed, from state.sqlite3.</summary>
    private static HashSet<(string Configuration, string Label)> FailedTests(string state)
    {
        var path = Path.Combine(state, ActionStore.FileName);
        if (!File.Exists(path) || ActionStore.Problem(path) is not null)
        {
            return [];
        }

        using var store = ActionStore.Open(state);
        return store.AllTests().Where(test => test.Failed).Select(test => (test.Configuration, test.Label)).ToHashSet();
    }

    private int WhatUp()
    {
        reporter.Plain("no daemon running; 0 operations in progress");
        return 0;
    }

    private int Snoop()
    {
        reporter.Plain("no daemon running; nothing to snoop");
        return 0;
    }
}

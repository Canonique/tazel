// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Output;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Cli;

/// <summary>Implements <c>tazel git add</c>: stages module files with system <c>git</c>, respecting <c>.gitignore</c>.</summary>
internal sealed class GitCommands(Reporter reporter, string workingDirectory)
{
    private static readonly string[] RootMetadataFiles =
    [
        ModuleFiles.ModuleFile,
        Dsl.Settings.TazelSettings.FileName,
        "tazel_options.txt",
        "tazel_custom.txt",
        "tazel_envs.txt",
        "tazel_registries.txt",
        "LOCK.sqlite3",
        ".tazelignore",
        ".gitignore",
    ];

    /// <summary>Collects the module's files inside the module root and stages them via <c>git add --</c>.</summary>
    public async Task<int> AddAsync(Version tazelVersion)
    {
        var workspace = await Workspace.LoadAsync(
            workingDirectory, new BuildContext(BuildMode.Debug, Host.Platform), tazelVersion, reporter.Status).ConfigureAwait(false);
        var root = Path.GetFullPath(workspace.Main.Root);
        var files = CollectModuleFiles(workspace, root);
        if (files.Count == 0)
        {
            reporter.Status("nothing to stage");
            return 0;
        }

        return StageFiles(root, files);
    }

    /// <summary>Returns the sorted relative paths of all files belonging to the main module inside <paramref name="root"/>.</summary>
    internal static List<string> CollectModuleFiles(Workspace workspace, string root)
    {
        var collected = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var file in RootMetadataFiles)
        {
            AddIfInside(collected, root, Path.Combine(root, file));
        }

        foreach (var package in workspace.Packages.Where(p => p.Repository is null))
        {
            var pkgDir = string.IsNullOrEmpty(package.Path) ? root : Path.Combine(root, package.Path);
            AddIfInside(collected, root, Path.Combine(pkgDir, ModuleFiles.BuildFile));
        }

        foreach (var target in workspace.Targets.Values.Where(t => t.Label.Package.Repository is null))
        {
            CollectTargetFiles(collected, root, target);
        }

        return [.. collected];
    }

    private static void CollectTargetFiles(SortedSet<string> collected, string root, ProjectTarget target)
    {
        if (target.Settings is CCSettings cc)
        {
            AddResolved(collected, root, FileSets.Resolve(cc.Sources, target.PackageDirectory, root, target.Place));
            AddResolved(collected, root, FileSets.Resolve(cc.Headers, target.PackageDirectory, root, target.Place));
            AddResolved(collected, root, FileSets.Resolve(cc.TextualHeaders, target.PackageDirectory, root, target.Place));
        }

        if (target.Settings is ZigModuleSettings zig)
        {
            if (zig.Sources.Items.Count > 0)
            {
                AddResolved(collected, root, FileSets.Resolve(zig.Sources, target.PackageDirectory, root, target.Place));
            }

            if (!string.IsNullOrWhiteSpace(zig.RootSourceFile))
            {
                AddIfInside(collected, root, Path.Combine(target.PackageDirectory, zig.RootSourceFile));
            }
        }

        if (target.Settings is ZigCompiledSettings zigCompiled)
        {
            AddResolved(collected, root, FileSets.Resolve(zigCompiled.CSources, target.PackageDirectory, root, target.Place));
        }

        if (target.Settings is IRunSettings run)
        {
            AddResolved(collected, root, FileSets.Resolve(run.RuntimeData, target.PackageDirectory, root, target.Place));
        }
    }

    private static void AddResolved(SortedSet<string> collected, string root, IEnumerable<string> relativePaths)
    {
        foreach (var relative in relativePaths)
        {
            AddIfInside(collected, root, Path.Combine(root, relative));
        }
    }

    private static void AddIfInside(SortedSet<string> collected, string root, string fullPath)
    {
        var resolved = Path.GetFullPath(fullPath);
        if (!File.Exists(resolved))
        {
            return;
        }

        var relative = Path.GetRelativePath(root, resolved).Replace('\\', '/');
        if (relative == ".." || relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative))
        {
            return;
        }

        collected.Add(relative);
    }

    private int StageFiles(string root, List<string> files)
    {
        var startInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add("add");
        startInfo.ArgumentList.Add("--");
        foreach (var file in files)
        {
            startInfo.ArgumentList.Add(file);
        }

        try
        {
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                reporter.Error(ErrorCodes.Project, "failed to start git add");
                return 1;
            }

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEnd();
            process.WaitForExit();
            _ = stdoutTask.GetAwaiter().GetResult();
            if (process.ExitCode != 0 && !stderr.Contains("ignored by one of your .gitignore", StringComparison.OrdinalIgnoreCase))
            {
                reporter.Error(ErrorCodes.Project, $"git add failed (exit {process.ExitCode}): {stderr.Trim()}");
                return 1;
            }

            reporter.Success($"staged {files.Count} module file(s) with git add");
            return 0;
        }
        catch (Win32Exception)
        {
            reporter.Error(ErrorCodes.Project, "git was not found on PATH; install git to run tazel git add");
            return 1;
        }
    }
}

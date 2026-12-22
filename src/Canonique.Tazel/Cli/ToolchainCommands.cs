// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Build.Toolchain.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Options;
using Canonique.Tazel.Output;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Cli;

/// <summary>
/// Implements <c>tazel toolchain list</c>, <c>which</c> and <c>doctor</c>: the toolchains a module registers, the one
/// a build would take for a platform and why, and what this machine has. None of them builds or writes anything.
/// </summary>
internal sealed class ToolchainCommands(Reporter reporter, string workingDirectory, Version tazelVersion)
{
    private static readonly Family[] Families = [Family.CC, Family.ObjectiveC, Family.Zig];

    /// <summary>
    /// The programs a build for this machine looks for without a registered toolchain, in the order it looks, and the
    /// argument that makes each print its version.
    /// </summary>
    internal static readonly (string Program, string VersionArgument)[] HostPrograms =
    [
        ("clang", "--version"), ("clang++", "--version"), ("llvm-ar", "--version"), ("gcc", "--version"),
        ("g++", "--version"), ("gcc-ar", "--version"), ("ar", "--version"), ("zig", "version"),
    ];

    /// <summary>Runs <paramref name="command"/>; the result is the exit status of tazel.</summary>
    public Task<int> RunAsync(ToolchainCommand command, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(command);
        return command.Action switch
        {
            ToolchainAction.List => ListAsync(),
            ToolchainAction.Which => WhichAsync(command.Flags),
            ToolchainAction.Fetch => FetchAsync(cancel),
            _ => DoctorAsync(cancel),
        };
    }

    /// <summary>The archive references of a toolchain's settings: its programs and its Sysroot.</summary>
    internal static IEnumerable<string> ArchiveReferencesOf(ProjectToolchain toolchain)
    {
        ArgumentNullException.ThrowIfNull(toolchain);
        IEnumerable<string?> values = toolchain.Settings switch
        {
            CCToolchainSettings cc => [cc.Tools.CCompiler, cc.Tools.CppCompiler, cc.Tools.Linker, cc.Tools.Archiver, cc.Sysroot],
            ZigToolchainSettings zig => [zig.Tools.Zig, zig.Sysroot],
            _ => [],
        };
        return values.Where(ToolchainArchives.IsReference).Select(value => value!).Distinct(StringComparer.Ordinal);
    }

    private async Task<int> FetchAsync(CancellationToken cancel)
    {
        var workspace = await Workspace.LoadAsync(workingDirectory, new BuildContext(BuildMode.Debug, Host.Platform),
            tazelVersion, reporter.Status, []).ConfigureAwait(false);
        var fetched = 0;
        foreach (var toolchain in workspace.Registered)
        {
            foreach (var reference in ArchiveReferencesOf(toolchain))
            {
                var path = ToolchainArchives.Resolve(reference, $"{toolchain.Place}: {toolchain.Label}");
                reporter.Status($"{toolchain.Label}: {path}");
                fetched++;
            }
        }

        var declaredFetches = workspace.Main.Globals.toolchains?.Fetched ?? [];
        foreach (var request in declaredFetches)
        {
            var result = await ToolchainFetcher.FetchAsync(request, workspace, Host.Platform, tazelVersion, cancel)
                .ConfigureAwait(false);
            reporter.Status(
                $"Toolchain.Fetch({request.Kind}, {request.Version}): {result.BinaryPath} " +
                $"({(result.FromLockfile ? "LOCK.sqlite3" : "pinned in LOCK.sqlite3")})");
            fetched++;
        }

        reporter.Success(fetched == 0
            ? "no registered toolchain comes from an archive; nothing to fetch"
            : $"{fetched} file{(fetched == 1 ? "" : "s")} of toolchain archives are in the store; builds need no network for them");
        return 0;
    }

    /// <summary>How messages describe a platform: its name and its constraint values.</summary>
    internal static string Describe(Platform platform) =>
        $"{platform.Name()} ({string.Join(", ", platform.Values.Select(value => value.ToString()))})";

    private async Task<int> ListAsync()
    {
        var workspace = await Workspace.LoadAsync(workingDirectory, new BuildContext(BuildMode.Debug, Host.Platform),
            tazelVersion, reporter.Status, []).ConfigureAwait(false);
        var declaredFetches = workspace.Main.Globals.toolchains?.Fetched ?? [];
        if (workspace.Registered.Count == 0 && declaredFetches.Count == 0)
        {
            reporter.Plain($"MODULE.csx registers no toolchain: a build for this machine, {Host.Platform.Name()}, takes its own " +
                "tools (tazel toolchain doctor lists them), and a build for any other platform needs a registered one");
            return 0;
        }

        var rows = new List<IReadOnlyList<string>>();
        foreach (var toolchain in workspace.Registered)
        {
            var (execution, target) = ToolchainChooser.PlatformsOf(toolchain);
            var here = execution.FirstMissingFrom(Host.Platform) is { } missing
                ? $"no: it runs where {missing} holds"
                : "yes";
            rows.Add([toolchain.Label.ToString(), ToolchainChooser.FamilyName(toolchain.Family), Describe(execution),
                Describe(target), SysrootOf(toolchain) ?? "the compiler's own", here]);
        }

        var lockPath = Path.Combine(workspace.Main.Root, Lock.Lockfile.FileName);
        var lockDoc = File.Exists(lockPath) ? Lock.Lockfile.Read(lockPath) : null;
        var hostKey = ToolchainFetcher.ZigHostKey(Host.Platform);
        foreach (var fetch in declaredFetches)
        {
            var kind = fetch.Kind.ToString().ToLowerInvariant();
            var pinned = hostKey is not null && (lockDoc?.PinnedToolchains.Any(t =>
                string.Equals(t.Kind, kind, StringComparison.Ordinal) &&
                string.Equals(t.Version, fetch.Version, StringComparison.Ordinal) &&
                string.Equals(t.Host, hostKey, StringComparison.Ordinal)) ?? false);
            var status = fetch.Kind == Dsl.Module.Prelude.ToolchainKind.Llvm
                ? "not published yet"
                : pinned ? "pinned in LOCK.sqlite3" : "not fetched yet (run tazel toolchain fetch)";
            rows.Add([$"Toolchain.Fetch({fetch.Kind}, {fetch.Version})", fetch.Kind.ToString(), Describe(Host.Platform),
                "all built-in targets", "bundled", status]);
        }

        reporter.Table(["Toolchain", "Family", "Runs on", "Builds for", "Sysroot", "Runs here"], rows);
        reporter.Status($"{rows.Count} toolchain{(rows.Count == 1 ? "" : "s")}, tried in this order; " +
            "a toolchain matches a platform that has every constraint value of its Builds for");
        return 0;
    }

    private static string? SysrootOf(ProjectToolchain toolchain) =>
        toolchain.Settings is CCToolchainSettings cc ? cc.Sysroot : ((ZigToolchainSettings)toolchain.Settings).Sysroot;

    private async Task<int> WhichAsync(BuildFlags flags)
    {
        var (options, _) = TazelOptionsFile.Effective(workingDirectory);
        var mode = flags.Mode ?? BuildMode.Debug;
        var platform = await PlatformChoice.ResolveAsync(flags, options.Platform, workingDirectory, mode, tazelVersion)
            .ConfigureAwait(false);
        var settingsRegistry = new Dsl.Build.Prelude.BuildSettingsRegistry(flags.BuildSettings);
        var workspace = await Workspace.LoadAsync(workingDirectory, new BuildContext(mode, platform, settingsRegistry), tazelVersion,
            reporter.Status, []).ConfigureAwait(false);
        var chooser = new ToolchainChooser(workspace, platform);
        reporter.Plain($"platform:     {Describe(platform)}");
        reporter.Plain($"this machine: {Describe(Host.Platform)}");
        foreach (var family in Families)
        {
            reporter.Strong(ToolchainChooser.FamilyName(family));
            var matched = false;
            foreach (var candidate in chooser.Candidates(family))
            {
                if (candidate.Mismatch is not { } why)
                {
                    matched = true;
                    break;
                }

                reporter.Plain($"  {candidate.Toolchain.Label}: skipped, {why}");
            }

            reporter.Plain("  " + Pick(chooser, family, matched));
        }

        return 0;
    }

    // What the chooser picks for a family, and why, or why it picks none.
    private static string Pick(ToolchainChooser chooser, Family family, bool matched)
    {
        try
        {
            var (name, sysroot) = family == Family.Zig
                ? (chooser.Zig().Name, chooser.Zig().Sysroot)
                : (chooser.CC(family).Name, chooser.CC(family).Sysroot);
            var why = matched
                ? "the first registered toolchain that matches"
                : "no registered toolchain matches, and the platform is this machine's, so its own tools";
            return $"picks {name}: {why}{(sysroot is null ? "" : $"; --sysroot={sysroot}")}";
        }
        catch (ProjectException error)
        {
            return $"picks none: {error.Message}";
        }
    }

    private async Task<int> DoctorAsync(CancellationToken cancel)
    {
        var rows = new List<IReadOnlyList<string>>();
        foreach (var (program, argument) in HostPrograms)
        {
            var found = Host.Which(program);
            rows.Add(found is null
                ? [program, "missing", "", ""]
                : [program, "found", found, await VersionAsync(found, argument, cancel).ConfigureAwait(false)]);
        }

        reporter.Table(["Program", "Status", "Path", "Version"], rows);
        foreach (var family in Families)
        {
            reporter.Plain($"{ToolchainChooser.FamilyName(family)} for {Host.Platform.Name()} without a registered toolchain: " +
                (ToolchainChooser.HostToolsOf(family) ?? "none on PATH"));
        }

        reporter.Plain("Tazel fetches no GCC, MSVC or Xcode: it finds them on this machine, or a registered toolchain names them");
        var problems = ModuleFiles.RootOf(workingDirectory) is null ? 0 : await CheckRegisteredAsync(cancel).ConfigureAwait(false);
        if (problems > 0)
        {
            reporter.Error(ErrorCodes.Project, $"{problems} problem{(problems == 1 ? "" : "s")} with the registered toolchains",
                "fix the tools or the Sysroot that the table names");
            return 1;
        }

        reporter.Status($"tazel {tazelVersion.ToString(3)} toolchain check complete");
        return 0;
    }

    // Checks the tools and system roots of the toolchains the module registers; the result is the number of problems.
    private async Task<int> CheckRegisteredAsync(CancellationToken cancel)
    {
        Workspace workspace;
        try
        {
            workspace = await Workspace.LoadAsync(workingDirectory, new BuildContext(BuildMode.Debug, Host.Platform),
                tazelVersion, reporter.Status, []).ConfigureAwait(false);
        }
        catch (ProjectException error)
        {
            reporter.Error(ErrorCodes.Project, $"the module does not load, so its toolchains are not checked: {error.Message}");
            return 1;
        }

        if (workspace.Registered.Count == 0)
        {
            return 0;
        }

        var problems = 0;
        var rows = new List<IReadOnlyList<string>>();
        foreach (var toolchain in workspace.Registered)
        {
            foreach (var (what, program) in ProgramsOf(toolchain))
            {
                var found = Host.Which(program);
                problems += found is null ? 1 : 0;
                rows.Add(found is null
                    ? [toolchain.Label.ToString(), what, "missing", $"'{program}' is not found"]
                    : [toolchain.Label.ToString(), what, "found", $"{found} {await VersionAsync(found, "--version", cancel).ConfigureAwait(false)}".TrimEnd()]);
            }

            if (SysrootOf(toolchain) is { } sysroot)
            {
                var full = Path.GetFullPath(Path.Combine(workspace.Main.Root, sysroot));
                var exists = sysroot.Trim().Length > 0 && Directory.Exists(full);
                problems += exists ? 0 : 1;
                rows.Add([toolchain.Label.ToString(), "Sysroot", exists ? "found" : "missing", exists ? full : $"'{sysroot}' is not a directory"]);
            }
        }

        reporter.Table(["Toolchain", "Piece", "Status", "Details"], rows);
        return problems;
    }

    // The programs of a registered toolchain, with what each is, as a build would look them up.
    private static IEnumerable<(string What, string Program)> ProgramsOf(ProjectToolchain toolchain)
    {
        if (toolchain.Settings is ZigToolchainSettings zig)
        {
            return [("Zig", zig.Tools.Zig ?? "zig")];
        }

        var tools = ((CCToolchainSettings)toolchain.Settings).Tools;
        var c = tools.CCompiler ?? "";
        var cpp = tools.CppCompiler ?? c;
        return [("CCompiler", c), ("CppCompiler", cpp), ("Linker", tools.Linker ?? cpp), ("Archiver", tools.Archiver ?? "ar")];
    }

    /// <summary>
    /// The first line <paramref name="program"/> prints for <paramref name="argument"/>, within ten seconds; empty when
    /// it prints none, fails or takes longer.
    /// </summary>
    internal static async Task<string> VersionAsync(string program, string argument, CancellationToken cancel)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var (status, output, errors) = await Processes.CaptureAsync([program, argument], Path.GetTempPath(),
                Processes.Inherited(), timeout.Token).ConfigureAwait(false);
            var first = (output + "\n" + errors).Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0);
            return status == 0 && first is not null ? first : "";
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            return "";
        }
    }
}

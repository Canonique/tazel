// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Output;

namespace Canonique.Tazel.Cli;

/// <summary>A command line that cannot be taken, with a hint when there is one.</summary>
public sealed class CommandLineException : Exception
{
    /// <summary>What cannot be taken, and how to put it right.</summary>
    public CommandLineException(string message)
        : base(message)
    {
    }

    /// <summary>Nothing to say.</summary>
    public CommandLineException()
    {
    }

    /// <summary>What cannot be taken, and why.</summary>
    public CommandLineException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>How Tazel prints, for every command; null is what the command line does not say.</summary>
internal sealed record OutputOptions(
    When? Color,
    When? Progress,
    bool Quiet,
    MessageFormat Format = MessageFormat.RichStdio,
    MessageLanguage? Language = null);

/// <summary>What <c>build</c>, <c>run</c> and <c>test</c> take beyond their labels.</summary>
internal sealed record BuildFlags
{
    public BuildMode? Mode { get; init; }

    /// <summary>The build modes requested by <c>--mode</c> (comma-separated list), in order.</summary>
    public IReadOnlyList<BuildMode> Modes { get; init; } = [];

    /// <summary>The built-in platform <c>--platform</c> names, or null.</summary>
    public Platform? Platform { get; init; }

    /// <summary>
    /// What <c>--platform</c> names when it is not a built-in platform: the label of a platform a BUILD.csx declares, or
    /// a short name MODULE.csx gives one; the module finds it.
    /// </summary>
    public string? PlatformName { get; init; }

    /// <summary>The platforms requested by <c>--platform</c> (comma-separated list), in order.</summary>
    public IReadOnlyList<(Platform? BuiltIn, string? Name)> Platforms { get; init; } = [];

    public int? Jobs { get; init; }

    /// <summary><c>--cpu-load-scheduling</c>: local actions start by the machine's measured processor load.</summary>
    public bool CpuLoadScheduling { get; init; }

    /// <summary><c>--memory-load-scheduling</c>: local actions start by the machine's measured memory in use.</summary>
    public bool MemoryLoadScheduling { get; init; }

    /// <summary><c>--io-priority</c>: the I/O priority of Tazel and of what it starts.</summary>
    public Driver.IoPriorityLevel IoPriority { get; init; }

    /// <summary>The <c>--remote-*</c> options over MODULE.csx's remotes.</summary>
    public Cache.RemoteOptions Remote { get; init; } = Cache.RemoteOptions.None;

    /// <summary><c>--local-resources</c>: entries in order, after those of <c>tazel_options.txt</c>.</summary>
    public IReadOnlyList<Driver.LocalResource> LocalResources { get; init; } = [];

    /// <summary><c>--working-set</c>: Focus Celeste working-set entries in order, after those of <c>tazel_options.txt</c>.</summary>
    public IReadOnlyList<string> WorkingSet { get; init; } = [];

    /// <summary>
    /// <c>--working-set=</c>: leaves out the entries of <c>tazel_options.txt</c>, so Focus Celeste is off unless
    /// <see cref="WorkingSet"/> has entries given after it.
    /// </summary>
    public bool WorkingSetDisabled { get; init; }

    /// <summary><c>--since</c>: only the targets that a change since this commit can affect; null for all.</summary>
    public string? Since { get; init; }

    /// <summary><c>--working-set-strict</c>: fail immediately when an external edit intersects the verification set.</summary>
    public bool WorkingSetStrict { get; init; }

    /// <summary><c>--source-digests</c> or <c>--nosource-digests</c>; null for what <c>tazel_options.txt</c> says.</summary>
    public bool? SourceDigests { get; init; }

    public bool KeepGoing { get; init; }

    /// <summary><c>--recompile</c>: every compilation runs.</summary>
    public bool Recompile { get; init; }

    /// <summary><c>--nocache</c>: every action and test runs, and no cache is read or written.</summary>
    public bool NoCache { get; init; }

    /// <summary><c>--remote-cache=&lt;url&gt;</c>: the remote cache of this command, in place of MODULE.csx's.</summary>
    public Uri? RemoteCache { get; init; }

    /// <summary><c>--remote-executor=&lt;url&gt;</c>: the remote executor of this command, in place of MODULE.csx's.</summary>
    public Uri? RemoteExecutor { get; init; }

    /// <summary><c>--noremote</c>: neither a remote cache nor a remote executor, for this command.</summary>
    public bool NoRemote { get; init; }

    /// <summary><c>--remote-download-outputs</c>: which outputs of remote actions come to this machine.</summary>
    public RemoteDownload RemoteDownload { get; init; } = RemoteDownload.TopLevel;

    /// <summary><c>--remote-jobs</c>: how many actions run remotely at once; default 64.</summary>
    public int? RemoteJobs { get; init; }

    /// <summary><c>--remote-required</c>: nothing executes on this machine (Remote.md §14).</summary>
    public bool RemoteRequired { get; init; }

    /// <summary><c>--locked</c>: require <c>LOCK.sqlite3</c> to exist and match <c>MODULE.csx</c>.</summary>
    public bool Locked { get; init; }

    /// <summary><c>--frozen</c>: implies <c>--locked</c> and <c>--offline</c>.</summary>
    public bool Frozen { get; init; }

    /// <summary><c>--offline</c>: nothing goes over a network, and the remote cache and the executor are left out.</summary>
    public bool Offline { get; init; }

    /// <summary><c>--test-arg</c>, <c>--test-env</c>, <c>--test-filter</c>, <c>--test-timeout</c>, <c>--local-test-jobs</c>.</summary>
    public Driver.TestOptions Test { get; init; } = Driver.TestOptions.None;

    public List<string> FeaturesOn { get; } = [];

    public List<string> FeaturesOff { get; } = [];

    public List<string> CompilerOptions { get; } = [];

    public List<string> CCompilerOptions { get; } = [];

    public List<string> CppCompilerOptions { get; } = [];

    public List<string> LinkerOptions { get; } = [];

    public List<string> ZigCompilerOptions { get; } = [];

    /// <summary>Build settings passed on the command line (<c>--//pkg:name=value</c>, <c>--@dep//pkg:name=value</c>, etc.).</summary>
    public List<BuildSettingOverride> BuildSettings { get; } = [];
}

/// <summary>Which outputs of remote actions a build downloads (Remote.md §5).</summary>
internal enum RemoteDownload
{
    /// <summary>Every output.</summary>
    All,

    /// <summary>The outputs of the requested targets, and what a local action needs.</summary>
    TopLevel,
}

/// <summary>A command line, read into what it asks for; later stages do not look at its text again.</summary>
internal abstract record Command(OutputOptions Output)
{
    /// <summary>The settings of --dotnet-settings, Name=Value each, checked; for this Tazel process alone.</summary>
    public IReadOnlyList<Runtime.DotnetSetting> DotnetSettings { get; init; } = [];

    /// <summary>What the command line itself warns of, such as an option written by its deprecated name.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>The layers of <c>tazel_options.txt</c> the command does not read.</summary>
    public Dsl.Options.SkippedOptions SkippedOptions { get; init; }
}

internal sealed record BuildCommand(OutputOptions Output, IReadOnlyList<string> Labels, BuildFlags Flags) : Command(Output);

internal sealed record TestCommand(OutputOptions Output, IReadOnlyList<string> Labels, BuildFlags Flags) : Command(Output);

internal sealed record RunCommand(OutputOptions Output, string? Label, BuildFlags Flags, IReadOnlyList<string> Arguments)
    : Command(Output)
{
    /// <summary><c>--print-command</c>: say how to start the program, and do not start it.</summary>
    public bool PrintCommand { get; init; }
}

internal sealed record CleanCommand(OutputOptions Output, bool Expunge, bool DryRun) : Command(Output);

internal sealed record PackageCommand(OutputOptions Output, bool List, bool AllowDirty, string? OutputDir) : Command(Output);

/// <summary><c>tazel push</c>: puts the module into a registry.</summary>
/// <param name="Output">How Tazel prints.</param>
/// <param name="Registry">The name of the registry, or null for the one that owns the group, else the one with the highest priority.</param>
/// <param name="AllowDirty">Whether files that are in no commit may go into the archive.</param>
/// <param name="NoVerify">Whether the archive is pushed without being built and tested.</param>
/// <param name="DryRun">Whether everything is done but the push itself.</param>
internal sealed record PushCommand(OutputOptions Output, string? Registry, bool AllowDirty, bool NoVerify, bool DryRun) : Command(Output);

/// <summary><c>tazel yank</c>: marks a version in a registry, so that nobody chooses it any more, or takes the mark away.</summary>
/// <param name="Output">How Tazel prints.</param>
/// <param name="Registry">The name of the registry, or null for the one <c>tazel push</c> would choose.</param>
/// <param name="Group">The group of the module.</param>
/// <param name="Name">Its name.</param>
/// <param name="Version">The version.</param>
/// <param name="Reason">Why, or null with <c>--undo</c>.</param>
internal sealed record YankCommand(
    OutputOptions Output, string? Registry, string Group, string Name, NuGet.Versioning.NuGetVersion Version, string? Reason) : Command(Output);

internal sealed record DistCommand(
    OutputOptions Output,
    IReadOnlyList<string> Labels,
    BuildFlags Flags,
    string? OutputDir,
    string? Bundle,
    bool AllowPartial,
    bool AllowMissingLicenseText,
    bool KeepSymbols,
    bool CheckReproducible,
    string? SignKey) : Command(Output);

internal sealed record CustomCommandLine(OutputOptions Output, IReadOnlyList<string> Words) : Command(Output);

internal sealed record ExecCommand(OutputOptions Output, string? Line, IReadOnlyList<string> Arguments) : Command(Output);

internal sealed record VersionCommand(OutputOptions Output, bool Verbose, bool Json) : Command(Output);

/// <summary>How much <c>tazel help</c> or <c>tazel explain</c> prints: <c>--short</c>, medium (default), or <c>--long</c>.</summary>
internal enum HelpLength
{
    Short,
    Medium,
    Long,
}

/// <summary>Output format of <c>tazel license</c>.</summary>
internal enum LicenseFormat
{
    Text,
    Markdown,
    RestructuredText,
}

internal sealed record LicenseCommand(OutputOptions Output, LicenseFormat Format) : Command(Output);

internal sealed record HelpCommand(OutputOptions Output, string? Topic, HelpLength Length = HelpLength.Medium) : Command(Output)
{
    public bool Long => Length == HelpLength.Long;
}

internal sealed record CoverageCommand(OutputOptions Output, IReadOnlyList<string> Labels, BuildFlags Flags) : Command(Output);

/// <summary>Which query: of the target graph, of the configured targets, or of the actions.</summary>
internal enum QueryKind
{
    Query,
    CQuery,
    AQuery,
}

/// <summary>Output format of <c>tazel query</c>, <c>cquery</c>, and <c>aquery</c>.</summary>
internal enum QueryFormat
{
    Label,
    LabelKind,
    Build,
    Package,
    Location,
    Graph,
    Xml,
    Proto,
    StreamedProto,
    StreamedJsonProto,
    Csx,
    CSharp,
    MinRank,
    MaxRank,
}

internal sealed record QueryCommand(OutputOptions Output, QueryKind Kind, string Expression, BuildFlags Flags, QueryFormat Format)
    : Command(Output);

internal sealed record FetchCommand(OutputOptions Output, bool Locked = false, bool Frozen = false, bool Offline = false) : Command(Output)
{
    /// <summary>The target patterns; none fetches everything the module depends on.</summary>
    public IReadOnlyList<string> Patterns { get; init; } = [];
}

/// <summary>Subcommand of <c>tazel modules</c>.</summary>
internal enum ModulesAction
{
    Graph,
    Deps,
    Explain,
    Tidy,
    Resolve,
    Diff,
    Merge,
    Export,
    Verify,
}

/// <summary>Output format of <c>tazel modules</c>.</summary>
internal enum ModulesFormat
{
    Text,
    Markdown,
}

/// <summary><c>tazel modules &lt;action&gt;</c>: dependency resolution, lockfile inspection, export, diff, merge, and verification.</summary>
internal sealed record ModulesCommand(
    OutputOptions Output,
    ModulesAction Action,
    IReadOnlyList<string> Arguments,
    bool Locked,
    bool Frozen,
    bool Offline,
    bool AllFeatures,
    bool Duplicates,
    string? Invert,
    int? Depth,
    string? Path,
    ModulesFormat Format) : Command(Output);

/// <summary><c>tazel update</c>: updates project and system dependencies.</summary>
internal sealed record UpdateCommand(OutputOptions Output, bool Locked, bool Frozen, bool Offline) : Command(Output);

internal sealed record ExplainCommand(OutputOptions Output, string Code, HelpLength Length = HelpLength.Medium) : Command(Output)
{
    public bool Long => Length == HelpLength.Long;
}

/// <summary><c>tazel shell-completion bash|zsh|fish|powershell</c>: emits a shell completion script to stdout.</summary>
internal sealed record ShellCompletionCommand(OutputOptions Output, ShellKind Shell) : Command(Output);

/// <summary><c>tazel dotnet get &lt;setting&gt;</c>: what this process has for a .NET setting.</summary>
internal sealed record DotnetGetCommand(OutputOptions Output, string Setting) : Command(Output);

/// <summary><c>tazel dotnet what-is &lt;term&gt;</c>: what a term of .NET means.</summary>
internal sealed record DotnetWhatIsCommand(OutputOptions Output, string Term) : Command(Output);

/// <summary><c>tazel limited-time C#</c>: the migration to BUILD.csx and labels in Depends, until Tazel 1.0.0.</summary>
internal sealed record MigrateCommand(OutputOptions Output) : Command(Output);

internal sealed record VendorCommand(OutputOptions Output) : Command(Output);

/// <summary>Lifecycle action of <c>tazel dotnet daemon</c>.</summary>
internal enum DaemonAction
{
    Start,
    Restart,
    Terminate,
    Kill,
}

internal sealed record DaemonCommand(OutputOptions Output, DaemonAction Action) : Command(Output);

/// <summary><c>tazel new &lt;name&gt; [--force]</c>: creates a new module in a new directory.</summary>
internal sealed record NewCommand(OutputOptions Output, string Name, bool Force) : Command(Output);

/// <summary><c>tazel init [--force]</c>: initializes a module in the current working directory.</summary>
internal sealed record InitCommand(OutputOptions Output, bool Force) : Command(Output);

/// <summary><c>tazel git add</c>: stages the module's files with system <c>git</c>.</summary>
internal sealed record GitAddCommand(OutputOptions Output) : Command(Output);

/// <summary>
/// <c>tazel ferme serve|worker|token create|token list|token revoke</c>: the action as <c>tazel-ferme</c> names it, and the settings
/// the command line gives.
/// </summary>
internal sealed record FermeCommand(OutputOptions Output, string Action, IReadOnlyDictionary<string, string> Settings)
    : Command(Output);

/// <summary>Subcommand of <c>tazel trash</c>.</summary>
internal enum TrashAction
{
    List,
    Size,
    Restore,
    Empty,
}

/// <summary><c>tazel trash list|size|restore &lt;fingerprint&gt;|empty [--older-than &lt;days&gt;] [--dry-run]</c>.</summary>
internal sealed record TrashCommand(OutputOptions Output, TrashAction Action, string? Fingerprint, TimeSpan? OlderThan, bool DryRun)
    : Command(Output);

/// <summary><c>tazel trace [--output &lt;file&gt;]</c>: the critical path of the last build, and its timeline.</summary>
internal sealed record TraceCommand(OutputOptions Output, string? OutputFile) : Command(Output);

/// <summary>Subcommand of <c>tazel log</c>.</summary>
internal enum LogAction
{
    Cache,
    Workspace,
    WhatRan,
    WhatFailed,
    WhatUp,
    Snoop,
    Daemon,
    Registries,
    Why,
}

/// <summary><c>tazel log &lt;action&gt;</c>: read-only inspection of workspace, cache, runs, daemon, and registries.</summary>
internal sealed record LogCommand(OutputOptions Output, LogAction Action, string? Argument = null) : Command(Output);

/// <summary><c>tazel prompt</c>: takes the commands of Tazel one after another, without the word <c>tazel</c>.</summary>
internal sealed record PromptCommand(OutputOptions Output, bool HidesPath) : Command(Output);

/// <summary><c>tazel doctor</c>: read-only environment diagnostics with actionable hints.</summary>
internal sealed record DoctorCommand(OutputOptions Output) : Command(Output);

/// <summary>View requested by <c>tazel dump --cadre-celeste</c>.</summary>
internal enum CadreCelesteDumpView
{
    False,
    Summary,
    Count,
    Value,
    Deps,
    RDeps,
    FuncGraph,
    ActiveDirs,
    ActiveDirsFrontierDeps,
}

/// <summary>Output format of <c>tazel dump</c>.</summary>
internal enum DumpFormat
{
    Text,
    Json,
}

/// <summary><c>tazel dump</c>: inspects the running daemon and Cadre Celeste state.</summary>
internal sealed record DumpCommand(
    OutputOptions Output,
    CadreCelesteDumpView CadreCelesteView,
    bool IncludeDaemon,
    bool IncludeWatcher,
    bool IncludeScripts,
    bool IncludeExecutor,
    bool IncludeMemory,
    string? Filter,
    string? Label,
    DumpFormat Format) : Command(Output)
{
    /// <summary><c>--local-resources</c>, for the limits <c>--executor</c> shows.</summary>
    public IReadOnlyList<Driver.LocalResource> LocalResources { get; init; } = [];
}

/// <summary><c>tazel ide compdb</c>: writes <c>compile_commands.json</c> for C/C++/ObjC tools.</summary>
internal sealed record IdeCompdbCommand(
    OutputOptions Output, IReadOnlyList<string> Labels, BuildFlags Flags, string? OutputPath) : Command(Output);

/// <summary><c>tazel ide workspace</c>: prints the model of the module for an IDE.</summary>
internal sealed record IdeWorkspaceCommand(
    OutputOptions Output, IReadOnlyList<string> Labels, BuildFlags Flags, string? OutputPath) : Command(Output);

/// <summary><c>tazel ide script-options</c>: prints what a project file is compiled with.</summary>
internal sealed record IdeScriptOptionsCommand(OutputOptions Output, string File, string? OutputPath) : Command(Output);

/// <summary>Subcommand of <c>tazel toolchain</c>.</summary>
internal enum ToolchainAction
{
    /// <summary>The registered toolchains and what each matches.</summary>
    List,

    /// <summary>The toolchain of each family a command would pick for a platform, and why.</summary>
    Which,

    /// <summary>The toolchains of this machine: versions, system roots, missing pieces.</summary>
    Doctor,

    /// <summary>Downloads the toolchain archives of the registered toolchains ahead of time, for offline builds.</summary>
    Fetch,
}

/// <summary><c>tazel toolchain list|which|doctor|fetch</c>: what toolchains there are and which a build takes.</summary>
internal sealed record ToolchainCommand(OutputOptions Output, ToolchainAction Action, BuildFlags Flags) : Command(Output);

/// <summary><c>tazel login [--registry &lt;name&gt; | --api &lt;url&gt;]</c>: saves a registry token or Tazel Portal PAT.</summary>
internal sealed record LoginCommand(OutputOptions Output, Uri? ApiAddress, string? RegistryName = null) : Command(Output);

/// <summary><c>tazel logout [--registry &lt;name&gt; | --api &lt;url&gt;]</c>: removes a stored registry token or Tazel Portal PAT.</summary>
internal sealed record LogoutCommand(OutputOptions Output, Uri? ApiAddress, string? RegistryName = null) : Command(Output);

/// <summary>Subcommand of <c>tazel plugins</c>.</summary>
internal enum PluginsAction
{
    Trust,
    Untrust,
    Trusted,
    Push,
    Yank,
    Unyank,
}

/// <summary>
/// <c>tazel plugins trust|untrust|trusted|push|yank|unyank</c>: manages local plugin trust policy and
/// authenticated publishing to Tazel Portal Plugins.
/// </summary>
internal sealed record PluginsCommand(
    OutputOptions Output,
    PluginsAction Action,
    string? Argument,
    bool AllowPrograms,
    string? Reason = null,
    Uri? ApiAddress = null,
    string? ManifestPath = null,
    string? SbomPath = null) : Command(Output);

/// <summary><c>tazel doc [&lt;subject&gt; [&lt;subtopic&gt;...]] [--short|--long]</c>.</summary>
/// <summary><c>tazel machine-readable cli</c>: the command line described, as JSON or protobuf, to a file or standard output.</summary>
internal sealed record MachineReadableCliCommand(OutputOptions Output, bool Json, string? File) : Command(Output);

internal sealed record DocCommand(OutputOptions Output, string? Subject, IReadOnlyList<string> Path, HelpLength Length) : Command(Output);

/// <summary><c>tazel cache keygen</c>: a key pair for signing the results of a remote cache.</summary>
internal sealed record CacheKeygenCommand(OutputOptions Output, Cache.SigningAlgorithm Algorithm, bool Encryption = false) : Command(Output);

internal enum OptionKind
{
    Flag,
    Value,
    List,

    // A list after whitespace too: --dotnet-settings A=1,B=2.
    ListAlways,
}

internal sealed record OptionSpec(string Long, OptionKind Kind, IReadOnlyList<string>? Values, params string[] Scope);

/// <summary>The words of a command line, scanned into command name, positionals, after-dashes, and options.</summary>
internal sealed record ScannedCommand(
    string Command,
    List<string> Positional,
    List<string> AfterDashes,
    List<(OptionSpec Option, List<string> Values, string Written)> Seen,
    List<BuildSettingOverride>? BuildSettings = null,
    string? WrittenCommand = null)
{
    public IReadOnlyList<BuildSettingOverride> Settings => BuildSettings ?? [];

    public bool Has(string option) => Seen.Any(entry => entry.Option.Long == option);

    public string? Last(string name) =>
        Seen.LastOrDefault(entry => entry.Option.Long == name).Values?.LastOrDefault();

    public IEnumerable<string> All(string name) =>
        Seen.Where(entry => entry.Option.Long == name).SelectMany(entry => entry.Values);
}

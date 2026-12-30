// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using Canonique.Tazel.Cache;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Configuration;
using Canonique.Tazel.Output;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class CliCommandMakersBranchCoverageTests
{
    [Theory]
    [InlineData(new[] { "new", "demo" }, typeof(NewCommand))]
    [InlineData(new[] { "new", "--force", "demo" }, typeof(NewCommand))]
    [InlineData(new[] { "init" }, typeof(InitCommand))]
    [InlineData(new[] { "init", "--force" }, typeof(InitCommand))]
    [InlineData(new[] { "git", "add" }, typeof(GitAddCommand))]
    [InlineData(new[] { "doctor" }, typeof(DoctorCommand))]
    [InlineData(new[] { "vendor" }, typeof(VendorCommand))]
    [InlineData(new[] { "clean", "--expunge", "--dry-run" }, typeof(CleanCommand))]
    [InlineData(new[] { "trace", "--output", "trace.json" }, typeof(TraceCommand))]
    [InlineData(new[] { "package", "--list", "--allow-dirty", "-o", "out" }, typeof(PackageCommand))]
    [InlineData(new[] { "fetch", "--frozen", "//..." }, typeof(FetchCommand))]
    [InlineData(new[] { "fetch", "--locked", "--offline" }, typeof(FetchCommand))]
    [InlineData(new[] { "update", "--frozen" }, typeof(UpdateCommand))]
    [InlineData(new[] { "update", "--locked", "--offline" }, typeof(UpdateCommand))]
    [InlineData(new[] { "limited-time", "C#" }, typeof(MigrateCommand))]
    [InlineData(new[] { "custom-cmds", "validate", "--user" }, typeof(ValidateCommand))]
    [InlineData(new[] { "envs", "validate", "--project" }, typeof(ValidateCommand))]
    [InlineData(new[] { "coverage", "//..." }, typeof(CoverageCommand))]
    [InlineData(new[] { "cquery", "deps(//:a)" }, typeof(QueryCommand))]
    [InlineData(new[] { "aquery", "deps(//:a)" }, typeof(QueryCommand))]
    public void ValidSimpleAndBareCommandsParse(string[] args, Type expectedType)
    {
        var command = CommandLine.Parse(args);
        Assert.IsType(expectedType, command);
    }

    [Theory]
    [InlineData(new[] { "new" }, "tazel new takes one directory name")]
    [InlineData(new[] { "new", "a", "b" }, "tazel new takes one directory name")]
    [InlineData(new[] { "init", "extra" }, "tazel init takes no 'extra'")]
    [InlineData(new[] { "git" }, "tazel git takes add")]
    [InlineData(new[] { "git", "ad" }, "did you mean add?")]
    [InlineData(new[] { "git", "zzzz" }, "tazel git takes add")]
    [InlineData(new[] { "custom" }, "tazel custom needs the name")]
    [InlineData(new[] { "limited-time", "c#" }, "tazel limited-time takes one word")]
    [InlineData(new[] { "custom-cmds", "bad" }, "tazel custom-cmds takes validate")]
    [InlineData(new[] { "envs" }, "tazel envs takes validate")]
    [InlineData(new[] { "update", "extra" }, "tazel update takes no 'extra'")]
    public void InvalidSimpleCommandsThrowWithExpectedMessage(string[] args, string expected)
    {
        var error = Assert.Throws<CommandLineException>(() => CommandLine.Parse(args));
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TrashCommandsCoverActionsArityAndFlags()
    {
        var list = Assert.IsType<TrashCommand>(CommandLine.Parse(["trash", "list"]));
        Assert.Equal(TrashAction.List, list.Action);
        Assert.Null(list.Fingerprint);
        Assert.Null(list.OlderThan);

        var size = Assert.IsType<TrashCommand>(CommandLine.Parse(["trash", "size"]));
        Assert.Equal(TrashAction.Size, size.Action);

        var restore = Assert.IsType<TrashCommand>(CommandLine.Parse(["trash", "restore", "abc123"]));
        Assert.Equal("abc123", restore.Fingerprint);

        var empty = Assert.IsType<TrashCommand>(CommandLine.Parse(["trash", "empty", "--older-than", "7", "--dry-run"]));
        Assert.Equal(TimeSpan.FromDays(7), empty.OlderThan);
        Assert.True(empty.DryRun);

        Assert.Contains("did you mean list?", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["trash", "lsit"])).Message, StringComparison.Ordinal);
        Assert.Contains("tazel trash takes", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["trash"])).Message, StringComparison.Ordinal);
        Assert.Contains("tazel trash takes", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["trash", "zzzz"])).Message, StringComparison.Ordinal);
        Assert.Contains("takes one fingerprint", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["trash", "restore"])).Message, StringComparison.Ordinal);
        Assert.Contains("takes no other word", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["trash", "list", "extra"])).Message, StringComparison.Ordinal);
        Assert.Contains("belong to tazel trash empty", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["trash", "list", "--older-than", "1"])).Message, StringComparison.Ordinal);
        Assert.Contains("belong to tazel trash empty", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["trash", "list", "--dry-run"])).Message, StringComparison.Ordinal);
        Assert.Contains("whole number of days", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["trash", "empty", "--older-than", "abc"])).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LogDumpIdeAndQueryCommandsCoverBranches()
    {
        var why = Assert.IsType<LogCommand>(CommandLine.Parse(["log", "why", "//:a"]));
        Assert.Equal(LogAction.Why, why.Action);
        Assert.Equal("//:a", why.Argument);
        Assert.Equal(LogAction.Cache, Assert.IsType<LogCommand>(CommandLine.Parse(["log", "cache"])).Action);
        Assert.Contains("takes one target label", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["log", "why"])).Message, StringComparison.Ordinal);
        Assert.Contains("did you mean cache?", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["log", "cach"])).Message, StringComparison.Ordinal);
        Assert.Contains("tazel log takes", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["log"])).Message, StringComparison.Ordinal);
        Assert.Contains("tazel log takes", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["log", "zzzz"])).Message, StringComparison.Ordinal);

        var dump = Assert.IsType<DumpCommand>(CommandLine.Parse(["dump", "--output", "json", "--daemon", "false", "--watcher", "true", "--scripts", "false", "--executor", "false", "--memory", "false", "--cadre-celeste", "summary"]));
        Assert.Equal(DumpFormat.Json, dump.Format);
        Assert.False(dump.IncludeDaemon);
        Assert.True(dump.IncludeWatcher);
        Assert.Contains("takes no 'extra'", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["dump", "extra"])).Message, StringComparison.Ordinal);
        Assert.Contains("did you mean json?", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["dump", "--output", "jsn"])).Message, StringComparison.Ordinal);
        Assert.Contains("takes text or json", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["dump", "--output", "zzzz"])).Message, StringComparison.Ordinal);

        var ide = Assert.IsType<IdeCompdbCommand>(CommandLine.Parse(["ide", "compdb", "//...", "-o", "compile_commands.json"]));
        Assert.Equal("compile_commands.json", ide.OutputPath);
        Assert.Contains("did you mean compdb?", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["ide", "compd"])).Message, StringComparison.Ordinal);
        Assert.Contains("tazel ide takes compdb", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["ide"])).Message, StringComparison.Ordinal);
        Assert.Contains("tazel ide takes compdb", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["ide", "zzzz"])).Message, StringComparison.Ordinal);

        Assert.Contains("needs an expression", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["query"])).Message, StringComparison.Ordinal);
        Assert.Contains("--output labelkind?", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["query", "//...", "--output", "label_kind"])).Message, StringComparison.Ordinal);
        Assert.Contains("--output streamedproto?", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["query", "//...", "--output", "streamed_proto"])).Message, StringComparison.Ordinal);
        Assert.Contains("--output streamed-jsonproto?", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["query", "//...", "--output", "streamed_jsonproto"])).Message, StringComparison.Ordinal);
        Assert.Contains("--output csx?", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["query", "//...", "--output", "starlark"])).Message, StringComparison.Ordinal);
        Assert.Contains("--output label?", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["query", "//...", "--output", "labl"])).Message, StringComparison.Ordinal);
        Assert.Contains("--output takes", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["query", "//...", "--output", "zzzz"])).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ModulesVersionAndLicenseCommandsCoverBranches()
    {
        var graph = Assert.IsType<ModulesCommand>(CommandLine.Parse(["modules", "graph", "--frozen", "--all-features", "--duplicates", "--depth", "2", "--format", "markdown", "--invert", "g:m", "--path", "g:m"]));
        Assert.Equal(ModulesAction.Graph, graph.Action);
        Assert.True(graph.Locked && graph.Frozen && graph.Offline);
        Assert.Equal(2, graph.Depth);
        Assert.Equal(ModulesFormat.Markdown, graph.Format);

        Assert.Equal(ModulesAction.Deps, Assert.IsType<ModulesCommand>(CommandLine.Parse(["modules", "deps", "g:m"])).Action);
        Assert.Equal(ModulesAction.Explain, Assert.IsType<ModulesCommand>(CommandLine.Parse(["modules", "explain", "g:m"])).Action);
        Assert.Equal(ModulesAction.Diff, Assert.IsType<ModulesCommand>(CommandLine.Parse(["modules", "diff", "a.lock"])).Action);
        Assert.Equal(ModulesAction.Merge, Assert.IsType<ModulesCommand>(CommandLine.Parse(["modules", "merge", "b.lock", "o.lock", "t.lock"])).Action);
        Assert.Equal(ModulesAction.Tidy, Assert.IsType<ModulesCommand>(CommandLine.Parse(["modules", "tidy"])).Action);
        Assert.Equal(ModulesAction.Resolve, Assert.IsType<ModulesCommand>(CommandLine.Parse(["modules", "resolve"])).Action);
        Assert.Equal(ModulesAction.Export, Assert.IsType<ModulesCommand>(CommandLine.Parse(["modules", "export"])).Action);
        Assert.Equal(ModulesAction.Verify, Assert.IsType<ModulesCommand>(CommandLine.Parse(["modules", "verify"])).Action);

        Assert.Contains("did you mean graph?", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["modules", "grap"])).Message, StringComparison.Ordinal);
        Assert.Contains("tazel modules takes", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["modules"])).Message, StringComparison.Ordinal);
        Assert.Contains("tazel modules takes", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["modules", "zzzz"])).Message, StringComparison.Ordinal);
        Assert.Contains("at least one module", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["modules", "deps"])).Message, StringComparison.Ordinal);
        Assert.Contains("takes one module", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["modules", "explain"])).Message, StringComparison.Ordinal);
        Assert.Contains("one or two lockfile", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["modules", "diff"])).Message, StringComparison.Ordinal);
        Assert.Contains("one or two lockfile", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["modules", "diff", "a", "b", "c"])).Message, StringComparison.Ordinal);
        Assert.Contains("three lockfile paths", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["modules", "merge", "a", "b"])).Message, StringComparison.Ordinal);
        Assert.Contains("takes no 'extra'", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["modules", "tidy", "extra"])).Message, StringComparison.Ordinal);
        Assert.Contains("non-negative integer", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["modules", "graph", "--depth", "abc"])).Message, StringComparison.Ordinal);

        Assert.False(Assert.IsType<VersionCommand>(CommandLine.Parse(["version"])).Json);
        Assert.False(Assert.IsType<VersionCommand>(CommandLine.Parse(["version", "--output", "text", "-V"])).Json);
        Assert.True(Assert.IsType<VersionCommand>(CommandLine.Parse(["version", "-o", "json"])).Json);
        Assert.Contains("did you mean --output json?", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["version", "--output", "jsn"])).Message, StringComparison.Ordinal);
        Assert.Contains("--output takes", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["version", "--output", "zzzz"])).Message, StringComparison.Ordinal);

        Assert.Equal(LicenseFormat.Text, Assert.IsType<LicenseCommand>(CommandLine.Parse(["license"])).Format);
        Assert.Equal(LicenseFormat.Text, Assert.IsType<LicenseCommand>(CommandLine.Parse(["license", "--output", "text"])).Format);
        Assert.Equal(LicenseFormat.Markdown, Assert.IsType<LicenseCommand>(CommandLine.Parse(["license", "--output", "md"])).Format);
        Assert.Equal(LicenseFormat.Markdown, Assert.IsType<LicenseCommand>(CommandLine.Parse(["license", "-o", "markdown"])).Format);
        Assert.Equal(LicenseFormat.RestructuredText, Assert.IsType<LicenseCommand>(CommandLine.Parse(["license", "--output", "rst"])).Format);
        Assert.Contains("did you mean --output rst?", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["license", "--output", "rs"])).Message, StringComparison.Ordinal);
        Assert.Contains("--output takes", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["license", "--output", "zzzz"])).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OptionsIgnoreToolAndDotnetDaemonCoverBranches()
    {
        Assert.Equal(LayerKind.User, Assert.IsType<OptionsCommand>(CommandLine.Parse(["options", "validate", "--user"])).Scope);
        Assert.Equal("jobs", Assert.IsType<OptionsCommand>(CommandLine.Parse(["options", "get", "jobs", "--local"])).Name);
        Assert.Equal("jobs", Assert.IsType<OptionsCommand>(CommandLine.Parse(["options", "what-is", "jobs"])).Name);
        var upd = Assert.IsType<OptionsCommand>(CommandLine.Parse(["options", "update", "jobs", "4", "--project", "--create"]));
        Assert.True(upd.Create);

        Assert.Contains("name two layers", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["options", "validate", "--user", "--project"])).Message, StringComparison.Ordinal);
        Assert.Contains("--create is an option", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["options", "validate", "--create"])).Message, StringComparison.Ordinal);
        Assert.Contains("takes no layer", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["options", "what-is", "jobs", "--user"])).Message, StringComparison.Ordinal);
        Assert.Contains("--local is for reading", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["options", "update", "jobs", "4", "--local"])).Message, StringComparison.Ordinal);
        Assert.Contains("did you mean validate?", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["options", "validat"])).Message, StringComparison.Ordinal);
        Assert.Contains("tazel options takes", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["options"])).Message, StringComparison.Ordinal);
        Assert.Contains("tazel options takes", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["options", "zzzz"])).Message, StringComparison.Ordinal);

        Assert.Equal("validate", Assert.IsType<IgnoreCommand>(CommandLine.Parse(["ignore", "validate"])).Action);
        Assert.Equal(".tazelignore", Assert.IsType<IgnoreCommand>(CommandLine.Parse(["ignore", "validate", ".tazelignore"])).Argument);
        Assert.Equal("why", Assert.IsType<IgnoreCommand>(CommandLine.Parse(["ignore", "why", "build/app.o"])).Action);
        Assert.Equal("new", Assert.IsType<IgnoreCommand>(CommandLine.Parse(["ignore", "new", "--from=.gitignore"])).Action);
        Assert.Equal("new", Assert.IsType<IgnoreCommand>(CommandLine.Parse(["ignore", "create-from", ".gitignore"])).Action);
        Assert.Equal("add", Assert.IsType<IgnoreCommand>(CommandLine.Parse(["ignore", "add", "*.o"])).Action);
        Assert.Equal("delete", Assert.IsType<IgnoreCommand>(CommandLine.Parse(["ignore", "delete", "*.o"])).Action);
        Assert.Equal("delete", Assert.IsType<IgnoreCommand>(CommandLine.Parse(["ignore", "del", "*.o"])).Action);
        Assert.Contains("requires --from", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["ignore", "new"])).Message, StringComparison.Ordinal);
        Assert.Contains("--from is an option of tazel ignore new", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["ignore", "new", "--from=.gitignore", "extra"])).Message, StringComparison.Ordinal);
        Assert.Contains("--from is an option of tazel ignore new", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["ignore", "validate", "--from=.gitignore"])).Message, StringComparison.Ordinal);
        Assert.Contains("tazel ignore takes", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["ignore", "validate", "a", "b"])).Message, StringComparison.Ordinal);
        Assert.Contains("takes one path", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["ignore", "why"])).Message, StringComparison.Ordinal);
        Assert.Contains("takes one path", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["ignore", "create-from"])).Message, StringComparison.Ordinal);
        Assert.Contains("takes one pattern", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["ignore", "add"])).Message, StringComparison.Ordinal);
        Assert.Contains("did you mean validate?", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["ignore", "validat"])).Message, StringComparison.Ordinal);
        Assert.Contains("tazel ignore takes", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["ignore"])).Message, StringComparison.Ordinal);
        Assert.Contains("tazel ignore takes", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["ignore", "zzzz"])).Message, StringComparison.Ordinal);

        var launch = Assert.IsType<ToolLaunchCommand>(CommandLine.Parse(["tool", "launch", "clang", "--version"]));
        Assert.Equal("clang", launch.Name);
        Assert.Equal(["--version"], launch.Arguments);
        var wrap = Assert.IsType<ToolWrapperCommand>(CommandLine.Parse(["tool", "create-wrapper", "clang", "-o", "bin"]));
        Assert.Equal("bin", wrap.OutputDirectory);
        Assert.Contains("options of tazel tool create-wrapper", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["tool", "-o", "bin", "launch", "clang"])).Message, StringComparison.Ordinal);
        Assert.Contains("needs the name of a tool", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["tool", "launch"])).Message, StringComparison.Ordinal);
        Assert.Contains("needs the name of a tool", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["tool", "create-wrapper"])).Message, StringComparison.Ordinal);
        Assert.Contains("takes one name", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["tool", "create-wrapper", "a", "b"])).Message, StringComparison.Ordinal);
        Assert.Contains("did you mean launch?", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["tool", "launc"])).Message, StringComparison.Ordinal);
        Assert.Contains("tazel tool takes", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["tool"])).Message, StringComparison.Ordinal);
        Assert.Contains("tazel tool takes", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["tool", "zzzz"])).Message, StringComparison.Ordinal);

        Assert.Equal("gc", Assert.IsType<DotnetGetCommand>(CommandLine.Parse(["dotnet", "get", "gc"])).Setting);
        Assert.Equal("gc", Assert.IsType<DotnetWhatIsCommand>(CommandLine.Parse(["dotnet", "what-is", "gc"])).Term);
        Assert.Equal(DaemonAction.Start, Assert.IsType<DaemonCommand>(CommandLine.Parse(["dotnet", "daemon", "start"])).Action);
        Assert.Equal(DaemonAction.Restart, Assert.IsType<DaemonCommand>(CommandLine.Parse(["dotnet", "daemon", "restart"])).Action);
        Assert.Equal(DaemonAction.Terminate, Assert.IsType<DaemonCommand>(CommandLine.Parse(["dotnet", "daemon", "terminate"])).Action);
        Assert.Equal(DaemonAction.Kill, Assert.IsType<DaemonCommand>(CommandLine.Parse(["dotnet", "daemon", "kill"])).Action);
        Assert.Contains("takes one setting", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["dotnet", "get"])).Message, StringComparison.Ordinal);
        Assert.Contains("takes one term", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["dotnet", "what-is"])).Message, StringComparison.Ordinal);
        Assert.Contains("takes one action", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["dotnet", "daemon"])).Message, StringComparison.Ordinal);
        Assert.Contains("did you mean terminate?", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["dotnet", "daemon", "stop"])).Message, StringComparison.Ordinal);
        Assert.Contains("did you mean start?", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["dotnet", "daemon", "stat"])).Message, StringComparison.Ordinal);
        Assert.Contains("takes start, restart", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["dotnet", "daemon", "zzzz"])).Message, StringComparison.Ordinal);
        Assert.Contains("tazel dotnet daemon start", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["dotnet", "start-daemon"])).Message, StringComparison.Ordinal);
        Assert.Contains("tazel dotnet daemon restart", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["dotnet", "restart-deamon"])).Message, StringComparison.Ordinal);
        Assert.Contains("tazel dotnet daemon terminate", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["dotnet", "stop-daemon"])).Message, StringComparison.Ordinal);
        Assert.Contains("did you mean daemon?", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["dotnet", "daemo"])).Message, StringComparison.Ordinal);
        Assert.Contains("tazel dotnet takes", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["dotnet"])).Message, StringComparison.Ordinal);
        Assert.Contains("tazel dotnet takes", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["dotnet", "zzzz"])).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CacheHelpFlagsDocPluginsToolchainShellAndExplainCoverBranches()
    {
        Assert.True(Assert.IsType<CacheCheckCommand>(CommandLine.Parse(["cache", "repair", "--remote"])).Repair);
        Assert.False(Assert.IsType<CacheCheckCommand>(CommandLine.Parse(["cache", "validate"])).Repair);
        Assert.True(Assert.IsType<CacheKeygenCommand>(CommandLine.Parse(["cache", "keygen", "--algorithm", "ml-kem-768"])).Encryption);
        Assert.Equal(SigningAlgorithm.Ed25519, Assert.IsType<CacheKeygenCommand>(CommandLine.Parse(["cache", "keygen", "--algorithm", "ed25519"])).Algorithm);
        Assert.Equal(SigningAlgorithm.MlDsa65, Assert.IsType<CacheKeygenCommand>(CommandLine.Parse(["cache", "keygen", "--algorithm", "ml-dsa"])).Algorithm);
        Assert.Equal(SigningAlgorithm.MlDsa87, Assert.IsType<CacheKeygenCommand>(CommandLine.Parse(["cache", "keygen", "--algorithm", "ml-dsa-87"])).Algorithm);
        Assert.Equal(SigningAlgorithm.EcdsaP384, Assert.IsType<CacheKeygenCommand>(CommandLine.Parse(["cache", "keygen", "--algorithm", "ecdsa-p384"])).Algorithm);
        Assert.Equal(SigningAlgorithm.Ed25519MlDsa65, Assert.IsType<CacheKeygenCommand>(CommandLine.Parse(["cache", "keygen"])).Algorithm);
        Assert.Contains("--algorithm is an option", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["cache", "validate", "--algorithm", "ed25519"])).Message, StringComparison.Ordinal);
        Assert.Contains("--remote is an option", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["cache", "keygen", "--remote"])).Message, StringComparison.Ordinal);
        Assert.Contains("tazel cache takes", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["cache", "bad"])).Message, StringComparison.Ordinal);

        Assert.Equal(HelpLength.Short, Assert.IsType<HelpCommand>(CommandLine.Parse(["help", "--short"])).Length);
        Assert.Equal(HelpLength.Long, Assert.IsType<HelpCommand>(CommandLine.Parse(["help", "--long", "build"])).Length);
        Assert.Contains("takes one command", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["help", "a", "b"])).Message, StringComparison.Ordinal);
        Assert.Contains("cannot be used together", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["help", "--short", "--long"])).Message, StringComparison.Ordinal);

        var build = Assert.IsType<BuildCommand>(CommandLine.Parse([
            "build", "--jobs", "4", "--remote-jobs", "2", "--remote-cache", "https://cache.example",
            "--remote-executor", "grpcs://exec.example", "--remote-download-outputs", "all",
            "--mode", "debug", "--mode", "debug", "--mode", "release",
            "--platform", "linux-x64", "--platform", "linux-x64", "--platform", "//plat:custom", "--platform", "myplat",
        ]));
        Assert.Equal(4, build.Flags.Jobs);
        Assert.Equal(2, build.Flags.RemoteJobs);
        Assert.Equal(RemoteDownload.All, build.Flags.RemoteDownload);
        Assert.Equal(2, build.Flags.Modes.Count);
        Assert.Equal(3, build.Flags.Platforms.Count);

        Assert.Contains("--remote-jobs takes", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", "--remote-jobs", "0"])).Message, StringComparison.Ordinal);
        Assert.Contains("--noremote cannot be used with --remote-cache", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", "--noremote", "--remote-cache", "https://x"])).Message, StringComparison.Ordinal);
        Assert.Contains("--noremote cannot be used with --remote-cache", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", "--noremote", "--remote-executor", "grpc://x"])).Message, StringComparison.Ordinal);
        Assert.Contains("--noremote cannot be used with --remote-required", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", "--noremote", "--remote-required"])).Message, StringComparison.Ordinal);
        Assert.Contains("arrives with on-demand", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", "--remote-download-outputs", "minimal"])).Message, StringComparison.Ordinal);
        Assert.Contains("takes one platform and one mode", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["run", "--platform=linux-x64,linux-arm64"])).Message, StringComparison.Ordinal);
        Assert.Contains("takes one platform and one mode", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["run", "--mode=debug,release"])).Message, StringComparison.Ordinal);
        Assert.Contains("empty entry", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", "--platform", "   "])).Message, StringComparison.Ordinal);
        Assert.Contains("did you mean linux-amd64?", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", "--platform", "linux-amd64!"])).Message, StringComparison.Ordinal);
        Assert.Contains("--platform takes", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", "--platform", "bad!plat!"])).Message, StringComparison.Ordinal);
        Assert.Contains("takes an https://", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", "--remote-cache", "ftp://bad"])).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DocPluginsToolchainShellAndExplainCoverBranches()
    {
        Assert.Equal(HelpLength.Short, Assert.IsType<DocCommand>(CommandLine.Parse(["doc", "--short"])).Length);
        Assert.Equal(HelpLength.Long, Assert.IsType<DocCommand>(CommandLine.Parse(["doc", "--long"])).Length);
        Assert.Contains("cannot be used together", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["doc", "--short", "--long"])).Message, StringComparison.Ordinal);

        Assert.True(Assert.IsType<PluginsCommand>(CommandLine.Parse(["plugins", "trust", "a.tar.xz", "--allow-programs"])).AllowPrograms);
        Assert.Equal(PluginsAction.Untrust, Assert.IsType<PluginsCommand>(CommandLine.Parse(["plugins", "untrust", "g.p"])).Action);
        Assert.Null(Assert.IsType<PluginsCommand>(CommandLine.Parse(["plugins", "trusted"])).Argument);
        Assert.Contains("did you mean trust?", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["plugins", "trst"])).Message, StringComparison.Ordinal);
        Assert.Contains("tazel plugins takes", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["plugins"])).Message, StringComparison.Ordinal);
        Assert.Contains("tazel plugins takes", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["plugins", "zzzz"])).Message, StringComparison.Ordinal);
        Assert.Contains("path of one plugin", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["plugins", "trust"])).Message, StringComparison.Ordinal);
        Assert.Contains("id (group.name)", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["plugins", "untrust"])).Message, StringComparison.Ordinal);
        Assert.Contains("takes nothing", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["plugins", "trusted", "extra"])).Message, StringComparison.Ordinal);
        Assert.Contains("--allow-programs belongs", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["plugins", "trusted", "--allow-programs"])).Message, StringComparison.Ordinal);

        Assert.Equal(ToolchainAction.List, Assert.IsType<ToolchainCommand>(CommandLine.Parse(["toolchain", "list"])).Action);
        Assert.Equal(ToolchainAction.Which, Assert.IsType<ToolchainCommand>(CommandLine.Parse(["toolchain", "which", "--platform", "linux-x64"])).Action);
        Assert.Equal(ToolchainAction.Doctor, Assert.IsType<ToolchainCommand>(CommandLine.Parse(["toolchain", "doctor"])).Action);
        Assert.Equal(ToolchainAction.Fetch, Assert.IsType<ToolchainCommand>(CommandLine.Parse(["toolchain", "fetch"])).Action);
        Assert.Contains("did you mean list?", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["toolchain", "lsit"])).Message, StringComparison.Ordinal);
        Assert.Contains("tazel toolchain takes", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["toolchain"])).Message, StringComparison.Ordinal);
        Assert.Contains("takes no 'extra'", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["toolchain", "list", "extra"])).Message, StringComparison.Ordinal);
        Assert.Contains("--platform belongs", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["toolchain", "list", "--platform", "linux-x64"])).Message, StringComparison.Ordinal);
        Assert.Contains("belongs to tazel toolchain which", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["toolchain", "list", "--//:s=1"])).Message, StringComparison.Ordinal);
        Assert.Contains("takes one platform", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["toolchain", "which", "--platform=linux-x64,linux-arm64"])).Message, StringComparison.Ordinal);

        Assert.Equal(ShellKind.Bash, Assert.IsType<ShellCompletionCommand>(CommandLine.Parse(["shell-completion", "bash"])).Shell);
        Assert.Contains("takes one shell", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["shell-completion"])).Message, StringComparison.Ordinal);
        Assert.Contains("did you mean powershell?", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["shell-completion", "pwsh"])).Message, StringComparison.Ordinal);
        Assert.Contains("did you mean powershell?", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["shell-completion", "ps"])).Message, StringComparison.Ordinal);
        Assert.Contains("did you mean bash?", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["shell-completion", "bsh"])).Message, StringComparison.Ordinal);
        Assert.Contains("takes bash, zsh", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["shell-completion", "zzzz"])).Message, StringComparison.Ordinal);

        var firstCode = ErrorCodes.Codes[0].Code;
        Assert.Equal(HelpLength.Short, Assert.IsType<ExplainCommand>(CommandLine.Parse(["explain", "--short", firstCode])).Length);
        Assert.Equal(HelpLength.Long, Assert.IsType<ExplainCommand>(CommandLine.Parse(["explain", "--long", firstCode])).Length);
        Assert.Equal(HelpLength.Medium, Assert.IsType<ExplainCommand>(CommandLine.Parse(["explain", firstCode.ToLowerInvariant()])).Length);
        Assert.Contains("cannot be used together", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["explain", "--short", "--long", firstCode])).Message, StringComparison.Ordinal);
        Assert.Contains("takes one error code", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["explain"])).Message, StringComparison.Ordinal);
        Assert.Contains("is not an error code", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["explain", "BAD"])).Message, StringComparison.Ordinal);
        Assert.Contains("Tazel has no error", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["explain", "E9999"])).Message, StringComparison.Ordinal);
    }
}

// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Output;
using Canonique.Tazel.PluginHost;
using Canonique.Tazel.Project;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class BuildSettingsTests : IDisposable
{
    private static readonly Version TazelVersion = new(0, 8, 0);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tazel-bs-{Guid.NewGuid():N}");

    public BuildSettingsTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // Ignore transient temp cleanup locks.
        }
    }

    [Fact]
    public void CommandLineParsesAllBuildSettingFormsWithoutConsumingNextArgument()
    {
        var cmd = Assert.IsType<BuildCommand>(CommandLine.Parse([
            "build",
            "--//:self=false",
            "--//pkg:variant:full",
            "--//:bare",
            "//app:main",
            "--no//pkg:debug",
            "--@dep//sub:flag=1",
            "--@dep//:other:val",
            "--@dep//:bare_dep",
            "--no@dep//sub:off",
        ]));

        Assert.Equal(["//app:main"], cmd.Labels);
        Assert.Equal(8, cmd.Flags.BuildSettings.Count);
        Assert.Equal(new BuildSettingOverride("//:self", "false", false, "--//:self=false"), cmd.Flags.BuildSettings[0]);
        Assert.Equal(new BuildSettingOverride("//pkg:variant", "full", false, "--//pkg:variant:full"), cmd.Flags.BuildSettings[1]);
        Assert.Equal(new BuildSettingOverride("//:bare", null, false, "--//:bare"), cmd.Flags.BuildSettings[2]);
        Assert.Equal(new BuildSettingOverride("//pkg:debug", null, true, "--no//pkg:debug"), cmd.Flags.BuildSettings[3]);
        Assert.Equal(new BuildSettingOverride("@dep//sub:flag", "1", false, "--@dep//sub:flag=1"), cmd.Flags.BuildSettings[4]);
        Assert.Equal(new BuildSettingOverride("@dep//:other", "val", false, "--@dep//:other:val"), cmd.Flags.BuildSettings[5]);
        Assert.Equal(new BuildSettingOverride("@dep//:bare_dep", null, false, "--@dep//:bare_dep"), cmd.Flags.BuildSettings[6]);
        Assert.Equal(new BuildSettingOverride("@dep//sub:off", null, true, "--no@dep//sub:off"), cmd.Flags.BuildSettings[7]);
    }

    [Theory]
    [InlineData("build")]
    [InlineData("run")]
    [InlineData("test")]
    [InlineData("coverage")]
    [InlineData("cquery")]
    [InlineData("aquery")]
    [InlineData("ide")]
    public void CommandLineAcceptsBuildSettingsOnBuildingCommands(string command)
    {
        string[] args = command switch
        {
            "cquery" or "aquery" => [command, "--//:self=true", "//..."],
            "ide" => [command, "compdb", "--//:self=true"],
            _ => [command, "--//:self=true"],
        };
        var parsed = CommandLine.Parse(args);
        Assert.NotNull(parsed);
    }

    [Fact]
    public void CommandLineAcceptsBuildSettingsOnToolchainWhichAndRejectsListOrDoctor()
    {
        var which = Assert.IsType<ToolchainCommand>(CommandLine.Parse(["toolchain", "which", "--//:self=false"]));
        Assert.Single(which.Flags.BuildSettings);

        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["toolchain", "list", "--//:self=false"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["toolchain", "doctor", "--//:self=false"]));
    }

    [Theory]
    [InlineData("clean", "--//:self=true", "is not an option of tazel clean")]
    [InlineData("version", "--//:self=true", "is not an option of tazel version")]
    [InlineData("query", "--//:self=true", "is not an option of tazel query")]
    [InlineData("build", "--//pkg", "missing ':name'")]
    [InlineData("build", "--@//pkg:x=1", "not a valid build setting label")]
    [InlineData("build", "--//:bad+name=1", "invalid build setting name")]
    [InlineData("build", "--no//:self=false", "takes no value")]
    [InlineData("build", "--no@dep//:self:true", "takes no value")]
    [InlineData("build", "--//../escape:x=1", "--//../escape:x=1")]
    public void CommandLineRejectsInvalidBuildSettingForms(string command, string flag, string expected)
    {
        string[] args = command == "query" ? [command, flag, "//..."] : [command, flag];
        var error = Assert.Throws<CommandLineException>(() => CommandLine.Parse(args));
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WorkspaceEvaluatesAllSettingKindsHandlesAndOverrides()
    {
        WriteModule(_root, "app", """
            using System.Collections.Generic;
            using System.Linq;
            using Canonique.Tazel.Dsl.Build.Prelude;

            Setting.Bool("self", defaultValue: true);
            Setting.String("variant", defaultValue: "lite", allowed: ["lite", "full"]);
            Setting.Int("level", defaultValue: 2, min: 0, max: 3);
            Setting.List<string>("defines", defaultValue: []);
            var ports = Setting.List<int>("ports", defaultValue: [8080]);

            var defs = Build.Get<List<string>>(":defines").Select(d => $"APP_{d}").ToList();
            defs.Add($"VARIANT={Build.Get<string>("//:variant")}");
            defs.Add($"LEVEL={Build.Get<int>(":level")}");
            defs.Add($"PORTS={string.Join("-", Build.Get(ports))}");
            if (Build.Get<bool>(":self"))
            {
                CC.StaticLibrary("self_commands", new() { PreprocessorDefinitions = defs });
            }

            CC.StaticLibrary("core", new() { PreprocessorDefinitions = defs });
            """);

        // Defaults: self_commands exists, NonDefaultBuildSettings is empty.
        var defaultWs = await LoadAsync(_root, []);
        Assert.Contains(defaultWs.Targets.Keys, k => k.ToString() == "//:self_commands");
        Assert.Empty(defaultWs.NonDefaultBuildSettings);

        // Explicitly passing defaults still leaves NonDefaultBuildSettings empty.
        var explicitDefaultWs = await LoadAsync(_root, [
            new BuildSettingOverride("//:self", "true", false, "--//:self=true"),
            new BuildSettingOverride("//:variant", "lite", false, "--//:variant=lite"),
            new BuildSettingOverride("//:level", "2", false, "--//:level=2"),
        ]);
        Assert.Empty(explicitDefaultWs.NonDefaultBuildSettings);

        // Non-default overrides: --no, :, List<string> with \, and append, List<int> append, last-wins scalar.
        var overriddenWs = await LoadAsync(_root, [
            new BuildSettingOverride("//:self", "1", false, "--//:self=1"),
            new BuildSettingOverride("//:self", null, true, "--no//:self"),
            new BuildSettingOverride("//:variant", "full", false, "--//:variant:full"),
            new BuildSettingOverride("//:level", "0", false, "--//:level=0"),
            new BuildSettingOverride("//:level", "3", false, "--//:level=3"),
            new BuildSettingOverride("//:defines", "A\\,B,C", false, "--//:defines=A\\,B,C"),
            new BuildSettingOverride("//:defines", "D", false, "--//:defines=D"),
            new BuildSettingOverride("//:ports", "80,443", false, "--//:ports=80,443"),
            new BuildSettingOverride("//:ports", "9000", false, "--//:ports=9000"),
        ]);
        Assert.DoesNotContain(overriddenWs.Targets.Keys, k => k.ToString() == "//:self_commands");
        var core = Assert.Single(overriddenWs.Targets.Values, t => t.Label.ToString() == "//:core");
        var cc = Assert.IsType<CCStaticLibrarySettings>(core.Settings);
        Assert.Contains("APP_A,B", cc.PreprocessorDefinitions);
        Assert.Contains("APP_C", cc.PreprocessorDefinitions);
        Assert.Contains("APP_D", cc.PreprocessorDefinitions);
        Assert.Contains("VARIANT=full", cc.PreprocessorDefinitions);
        Assert.Contains("LEVEL=3", cc.PreprocessorDefinitions);
        Assert.Contains("PORTS=80-443-9000", cc.PreprocessorDefinitions);

        Assert.Equal([
            "//:defines=A\\,B,C,D",
            "//:level=3",
            "//:ports=80,443,9000",
            "//:self=false",
            "//:variant=full",
        ], overriddenWs.NonDefaultBuildSettings);
    }

    [Fact]
    public async Task WorkspaceSupportsDependencyModuleSettings()
    {
        var depDir = Path.Combine(_root, "dep");
        var mainDir = Path.Combine(_root, "main");
        Directory.CreateDirectory(depDir);
        Directory.CreateDirectory(mainDir);

        WriteModule(depDir, "dep", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            Setting.Bool("feature", defaultValue: false);
            CC.StaticLibrary("lib", new());
            """);

        var depArchive = Path.Combine(mainDir, "deps", "dep.tazel.tar.xz");
        Directory.CreateDirectory(Path.GetDirectoryName(depArchive)!);
        Canonique.Tazel.Archive.ModuleArchive.Write(depDir, "Example.dep-1.0.0", depArchive, ["MODULE.csx", "BUILD.csx"]);
        var sha = Canonique.Tazel.Packaging.Sha256Sums.Sha256(depArchive);

        File.WriteAllText(Path.Combine(mainDir, "MODULE.csx"), $$"""
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new()
            {
                Group = "Example",
                Name = "main",
                Version = "1.0.0",
            });
            dependencies = Dependencies.Define(
                LocalModule.From(new() { Name = "dep", Include = "deps/dep.tazel.tar.xz", Sha256 = "{{sha}}" }));
            """);
        File.WriteAllText(Path.Combine(mainDir, "BUILD.csx"), """
            using Canonique.Tazel.Dsl.Build.Prelude;
            if (Build.Get<bool>("@dep//:feature"))
            {
                CC.StaticLibrary("enabled", new());
            }
            """);

        var offWs = await LoadAsync(mainDir, []);
        Assert.DoesNotContain(offWs.Targets.Keys, k => k.ToString() == "//:enabled");

        var onWs = await LoadAsync(mainDir, [new BuildSettingOverride("@dep//:feature", null, false, "--@dep//:feature")]);
        Assert.Contains(onWs.Targets.Keys, k => k.ToString() == "//:enabled");
        Assert.Equal(["@dep//:feature=true"], onWs.NonDefaultBuildSettings);
    }

    [Fact]
    public async Task WorkspaceRejectsInvalidCliOverridesWithE0100CommandLineException()
    {
        WriteModule(_root, "app", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            Setting.Bool("self", defaultValue: true);
            Setting.String("variant", defaultValue: "lite", allowed: ["lite", "full"]);
            Setting.Int("level", defaultValue: 2, min: 0, max: 3);
            Setting.List<int>("ports", defaultValue: [80]);
            """);

        // Unknown setting with nearest suggestion
        var unknown = await Assert.ThrowsAsync<CommandLineException>(() =>
            LoadAsync(_root, [new BuildSettingOverride("//:slef", "false", false, "--//:slef=false")]));
        Assert.Contains("did you mean --//:self?", unknown.Message, StringComparison.Ordinal);

        // Wrong bool value
        var badBool = await Assert.ThrowsAsync<CommandLineException>(() =>
            LoadAsync(_root, [new BuildSettingOverride("//:self", "maybe", false, "--//:self=maybe")]));
        Assert.Contains("BUILD.csx:", badBool.Message, StringComparison.Ordinal);

        // String not in allowed
        var badStr = await Assert.ThrowsAsync<CommandLineException>(() =>
            LoadAsync(_root, [new BuildSettingOverride("//:variant", "ultra", false, "--//:variant=ultra")]));
        Assert.Contains("not allowed", badStr.Message, StringComparison.Ordinal);

        // Int parse / range errors
        await Assert.ThrowsAsync<CommandLineException>(() =>
            LoadAsync(_root, [new BuildSettingOverride("//:level", "abc", false, "--//:level=abc")]));
        await Assert.ThrowsAsync<CommandLineException>(() =>
            LoadAsync(_root, [new BuildSettingOverride("//:level", "-1", false, "--//:level=-1")]));
        await Assert.ThrowsAsync<CommandLineException>(() =>
            LoadAsync(_root, [new BuildSettingOverride("//:level", "4", false, "--//:level=4")]));

        // --no on non-Bool and bare non-Bool (missing value)
        var noStr = await Assert.ThrowsAsync<CommandLineException>(() =>
            LoadAsync(_root, [new BuildSettingOverride("//:variant", null, true, "--no//:variant")]));
        Assert.Contains("valid only for Bool", noStr.Message, StringComparison.Ordinal);

        var bareInt = await Assert.ThrowsAsync<CommandLineException>(() =>
            LoadAsync(_root, [new BuildSettingOverride("//:level", null, false, "--//:level")]));
        Assert.Contains("missing value", bareInt.Message, StringComparison.Ordinal);

        // Bad int in List<int>
        await Assert.ThrowsAsync<CommandLineException>(() =>
            LoadAsync(_root, [new BuildSettingOverride("//:ports", "80,nope", false, "--//:ports=80,nope")]));
    }

    [Fact]
    public async Task WorkspaceRejectsDslDeclarationAndReadErrors()
    {
        // Duplicate setting in same file names both places.
        var dupDir = Path.Combine(_root, "dup");
        WriteModule(dupDir, "dup", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            Setting.Bool("x", defaultValue: true);
            Setting.Bool("x", defaultValue: false);
            """);
        var dupErr = await Assert.ThrowsAsync<ProjectException>(() => LoadAsync(dupDir, []));
        Assert.Contains("first at BUILD.csx:2", dupErr.Message, StringComparison.Ordinal);

        // Build.Get<T> with wrong T
        var typeDir = Path.Combine(_root, "wrongtype");
        WriteModule(typeDir, "wrongtype", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            Setting.Bool("self", defaultValue: true);
            _ = Build.Get<int>(":self");
            """);
        var typeErr = await Assert.ThrowsAsync<ProjectException>(() => LoadAsync(typeDir, []));
        Assert.Contains("does not match setting kind Bool", typeErr.Message, StringComparison.Ordinal);

        // Build.Get<T> with unknown label gets nearest hint
        var missingDir = Path.Combine(_root, "missing");
        WriteModule(missingDir, "missing", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            Setting.Bool("self", defaultValue: true);
            _ = Build.Get<bool>(":slef");
            """);
        var missingErr = await Assert.ThrowsAsync<ProjectException>(() => LoadAsync(missingDir, []));
        Assert.Contains("did you mean '//:self'?", missingErr.Message, StringComparison.Ordinal);

        // Unsupported Setting.List<double>
        var listDir = Path.Combine(_root, "badlist");
        WriteModule(listDir, "badlist", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            Setting.List<double>("ratios", defaultValue: [1.5]);
            """);
        await Assert.ThrowsAsync<ProjectException>(() => LoadAsync(listDir, []));

        // Default violating allowed / min / max
        var defDir = Path.Combine(_root, "baddef");
        WriteModule(defDir, "baddef", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            Setting.String("v", defaultValue: "bad", allowed: ["a", "b"]);
            """);
        await Assert.ThrowsAsync<ProjectException>(() => LoadAsync(defDir, []));
    }

    [Fact]
    public void ConfigurationFingerprintAndScriptCacheKeyTrackNonDefaultSettings()
    {
        var baseOptions = new BuildOptions { Platform = Platform.LinuxAmd64, Mode = BuildMode.Debug };
        var sameOptions = baseOptions with { BuildSettings = [] };
        var changedOptions = baseOptions with { BuildSettings = ["//:self=false"] };

        Assert.Equal(OutputLayout.ConfigurationFingerprint(baseOptions), OutputLayout.ConfigurationFingerprint(sameOptions));
        Assert.NotEqual(OutputLayout.ConfigurationFingerprint(baseOptions), OutputLayout.ConfigurationFingerprint(changedOptions));

        var k1 = ScriptCache.Key("code", "BUILD.csx", typeof(BuildGlobals), ScriptEnvironment.Default, "");
        var k2 = ScriptCache.Key("code", "BUILD.csx", typeof(BuildGlobals), ScriptEnvironment.Default, "//:self=false");
        Assert.NotEqual(k1, k2);
    }

    [Fact]
    public void PluginHostProtocolRoundTripsBuildSettings()
    {
        BuildSettingOverride[] overrides =
        [
            new("//:self", null, true, "--no//:self"), new("//:variant", "full", false, "--//:variant:full"),
        ];
        KnownSetting[] known = [new("//:ports", BuildSettingKind.IntList, ["80", "443"], "BUILD.csx:2")];
        var evalReq = new EvaluateRequest(
            ScriptKind.Build, "BUILD.csx", "", [1, 2, 3], PlatformWire.Encode(Platform.LinuxAmd64), (int)BuildMode.Debug,
            ["Example.Plugin"], overrides, known, "dep");
        var decodedEval = PluginHostProtocol.DecodeEvaluate(PluginHostProtocol.Encode(evalReq));
        Assert.Equal(overrides, decodedEval.Overrides);
        var one = Assert.Single(decodedEval.Known!);
        Assert.Equal(("//:ports", BuildSettingKind.IntList, "BUILD.csx:2"), (one.Label, one.Kind, one.Place));
        Assert.Equal(["80", "443"], one.Value);
        Assert.Equal("dep", decodedEval.Repository);

        DeclaredSetting[] declared =
        [
            new("variant", 3, BuildSettingKind.String, ["lite"], ["lite", "full"], null, null),
            new("level", 4, BuildSettingKind.Int, ["2"], null, 0, 3),
        ];
        var reply = PluginHostProtocol.DecodeEvaluated(PluginHostProtocol.Encode(new EvaluatedReply([], [], [], Settings: declared)));
        Assert.Equal(
            declared.Select(setting => (setting.Name, setting.Line, setting.Kind, setting.Min, setting.Max)),
            reply.Settings!.Select(setting => (setting.Name, setting.Line, setting.Kind, setting.Min, setting.Max)));
        Assert.Equal(["lite"], reply.Settings![0].Default);
        Assert.Equal(["lite", "full"], reply.Settings![0].Allowed!);
        Assert.Null(reply.Settings![1].Allowed);

        var stepReq = new RunStepRequest(
            7, "//:step", "/root", "/root", "/root/out", ["a.txt"], new Dictionary<string, string>(),
            PlatformWire.Encode(Platform.LinuxAmd64), (int)BuildMode.Release, ["//:self=false"]);
        var decodedStep = PluginHostProtocol.DecodeRunStep(PluginHostProtocol.Encode(stepReq));
        Assert.Equal(["//:self=false"], decodedStep.Settings);
    }

    [Fact]
    public async Task CQueryPrintsNonDefaultSettingsInConfigurationAndCompletionIncludesPrefixes()
    {
        WriteModule(_root, "app", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            Setting.Bool("self", defaultValue: true);
            CC.StaticLibrary("core", new());
            """);

        using var stdout = new StringWriter();
        using var reporter = new Reporter(MessageFormat.ScriptFriendlyStdio, stdout, When.Never, quiet: false, When.Never);
        var commands = new Commands(reporter, _root);
        var query = Assert.IsType<QueryCommand>(CommandLine.Parse(["cquery", "--//:self=false", "//..."]));
        var exit = await commands.RunAsync(query, CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.Contains("//:self=false", stdout.ToString(), StringComparison.Ordinal);

        Assert.Contains("--//", ShellCompletion.BuildFlags);
        Assert.Contains("--@", ShellCompletion.BuildFlags);
    }

    private static Task<Workspace> LoadAsync(string directory, IReadOnlyList<BuildSettingOverride> overrides)
    {
        var registry = new BuildSettingsRegistry(overrides);
        return Workspace.LoadAsync(directory, new BuildContext(BuildMode.Debug, Platform.LinuxAmd64, registry), TazelVersion);
    }

    private static void WriteModule(string directory, string name, string buildCsx)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "MODULE.csx"), $$"""
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new()
            {
                Group = "Example",
                Name = "{{name}}",
                Version = "1.0.0",
            });
            """);
        File.WriteAllText(Path.Combine(directory, "BUILD.csx"), buildCsx);
    }
}

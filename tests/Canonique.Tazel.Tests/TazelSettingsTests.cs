// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Daemon;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Configuration;
using Canonique.Tazel.Dsl.Settings;
using Canonique.Tazel.FermeDeCompilation.Server;
using Canonique.Tazel.Output;
using Canonique.Tazel.Runtime;
using Xunit;

namespace Canonique.Tazel.Tests;

[Collection("environment")]
public sealed class TazelSettingsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tazel-settings-{Guid.NewGuid():N}");

    public TazelSettingsTests()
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
            // Ignore transient cleanup lock on Windows.
        }
    }

    [Fact]
    public void ParsesFullTazelSettingsDocument()
    {
        var text = """
            [Sandbox]
            Enabled=True
            Network=False

            [Compilation]
            Platform=linux-amd64
            SourceDigests=True
            WorkingSet=src/app
            WorkingSet=libs/core
            WorkingSetStrict=True

            [Compilation.LocalResources]
            CPU=host-cpus
            Memory=host-ram*0.67
            GPU=2

            [Customize]
            MessageLanguage=fr-fr
            Color=Always
            Progress=Never
            Verbose=True
            Quiet=False

            [DotNET]
            GCHeapHardLimit=512
            GCSettings.LatencyMode=Interactive

            [Daemon]
            AutoStart=False
            IdleMinutes=90
            MaxHeap=3G
            Directory=custom-daemon

            [Trash]
            MaxAge=14
            MaxSize=2048

            [SetShellOutputs]
            RustcHelp="rustc --help"

            [SetShellOutputs.OnlyUnix]
            HomeDir="echo $HOME"

            [SetShellOutputs.OnlyWindows]
            WinVer="ver"

            [SetEnvironment]
            ExampleVersion="0.1.0"
            ExampleOutput.GetShellOutput=RustcHelp
            ExampleHome.GetShellOutput=HomeDir
            """;

        var file = Path.Combine(_root, "User", TazelSettings.FileName);
        var parsed = TazelSettingsFile.Parse(text, file, isUserLayer: true);
        var s = parsed.Settings;

        Assert.True(s.SandboxEnabled);
        Assert.False(s.SandboxNetwork);
        Assert.Equal(Platform.LinuxAmd64, s.Platform);
        Assert.True(s.SourceDigests);
        Assert.Equal(["src/app", "libs/core"], s.WorkingSet);
        Assert.True(s.WorkingSetStrict);
        Assert.Equal(3, s.LocalResources.Count);
        Assert.Equal("2", s.LocalResources["GPU"].Value);
        Assert.Equal(MessageLanguage.FrenchFrance, s.Customize.MessageLanguage);
        Assert.Equal(When.Always, s.Customize.Color);
        Assert.Equal(When.Never, s.Customize.Progress);
        Assert.True(s.Customize.Verbose);
        Assert.False(s.Customize.Quiet);
        // Unsuffixed 512 = 512 MiB!
        Assert.Equal(512UL << 20, s.DotnetSettings["GCHeapHardLimit"].Value);
        Assert.Equal(GCLatencyMode.Interactive, s.DotnetSettings["GCSettings.LatencyMode"].Value);
        Assert.False(s.Daemon.AutoStart);
        Assert.Equal(90, s.Daemon.IdleMinutes);
        Assert.Equal(3L << 30, s.Daemon.MaxHeapBytes);
        Assert.Equal(Path.Combine(_root, "User", "custom-daemon"), s.Daemon.Directory);
        Assert.Equal(14, s.TrashMaxAgeDays);
        Assert.Equal(2048L << 20, s.TrashMaxSizeBytes);
        Assert.Equal(3, s.ShellOutputs.Count);
        Assert.Equal("0.1.0", s.Environment["ExampleVersion"].Literal);
        Assert.Equal("RustcHelp", s.Environment["ExampleOutput"].ShellOutputKey);
    }

    [Fact]
    public void EnforcesUserOnlySectionsCaseSensitiveBooleansAndCrossConstraints()
    {
        // User-only sections rejected in non-user layer.
        foreach (var section in new[] { "DotNET", "Daemon", "Trash", "SetShellOutputs", "SetShellOutputs.OnlyUnix", "SetShellOutputs.OnlyLinux" })
        {
            var err = Assert.Throws<TazelSettingsException>(() =>
                TazelSettingsFile.Parse($"[{section}]\n", "tazel_settings.txt", isUserLayer: false));
            Assert.Contains("only in the user's", err.Message, StringComparison.Ordinal);
        }

        // Case-sensitive True/False.
        Assert.Throws<TazelSettingsException>(() => TazelSettingsFile.Parse("[Sandbox]\nEnabled=true\n"));
        Assert.Throws<TazelSettingsException>(() => TazelSettingsFile.Parse("[Sandbox]\nEnabled=false\n"));

        // Verbose + Quiet both True is an error.
        Assert.Contains("cannot both be True", Assert.Throws<TazelSettingsException>(() =>
            TazelSettingsFile.Parse("[Customize]\nVerbose=True\nQuiet=True\n")).Message, StringComparison.Ordinal);

        // WorkingSetStrict without WorkingSet is an error.
        Assert.Contains("WorkingSetStrict", Assert.Throws<TazelSettingsException>(() =>
            TazelSettingsFile.Parse("[Compilation]\nWorkingSetStrict=True\n")).Message, StringComparison.Ordinal);

        // Defining both Foo and Foo.GetShellOutput is an error.
        Assert.Contains("more than once", Assert.Throws<TazelSettingsException>(() =>
            TazelSettingsFile.Parse("[SetShellOutputs]\nS=echo 1\n[SetEnvironment]\nFoo=bar\nFoo.GetShellOutput=S\n")).Message, StringComparison.Ordinal);

        // Unknown shell output key is an error.
        Assert.Contains("unknown shell output", Assert.Throws<TazelSettingsException>(() =>
            TazelSettingsFile.Parse("[SetEnvironment]\nFoo.GetShellOutput=Missing\n")).Message, StringComparison.Ordinal);

        // Unknown section / key gives suggestion.
        Assert.Contains("Sandbox", Assert.Throws<TazelSettingsException>(() =>
            TazelSettingsFile.Parse("[Sandbx]\n")).Message, StringComparison.Ordinal);
        Assert.Contains("Enabled", Assert.Throws<TazelSettingsException>(() =>
            TazelSettingsFile.Parse("[Sandbox]\nEnabld=True\n")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LayeringPreservesStickySandboxReplacesWorkingSetAndMergesLocalResources()
    {
        var userFile = Path.Combine(_root, "user.txt");
        var projectFile = Path.Combine(_root, "project.txt");
        File.WriteAllText(userFile, """
            [Sandbox]
            Enabled=True
            [Compilation]
            WorkingSet=a
            WorkingSet=b
            [Compilation.LocalResources]
            CPU=4
            GPU=1
            [SetShellOutputs]
            Tag="echo v1"
            """);
        File.WriteAllText(projectFile, """
            [Sandbox]
            Enabled=False
            Network=True
            [Compilation]
            WorkingSet=c
            [Compilation.LocalResources]
            CPU=8
            [SetEnvironment]
            ReleaseTag.GetShellOutput=Tag
            """);

        var merged = TazelSettingsFile.MergeLayers([
            new Layer(LayerKind.User, userFile),
            new Layer(LayerKind.Local, projectFile),
        ]);

        // Sandbox.Enabled=True in user layer cannot be turned off by project layer.
        Assert.True(merged.Settings.SandboxEnabled);
        Assert.Equal(userFile, merged.SandboxFile);
        Assert.True(merged.Settings.SandboxNetwork);
        // WorkingSet replaced as a whole.
        Assert.Equal(["c"], merged.Settings.WorkingSet);
        // LocalResources merged key-by-key.
        Assert.Equal("8", merged.Settings.LocalResources["CPU"].Value);
        Assert.Equal("1", merged.Settings.LocalResources["GPU"].Value);
        // Project SetEnvironment references user SetShellOutputs cleanly.
        Assert.Equal("Tag", merged.Settings.Environment["ReleaseTag"].ShellOutputKey);
    }

    [Fact]
    public void SettingsEnvironmentEvaluatesShellOutputsTrimsTrailingNewlinesAndHandlesOtherOs()
    {
        var parsed = TazelSettingsFile.Parse("""
            [SetShellOutputs]
            Multi="printf 'line1\nline2\r\n'"
            Failing="exit 7"
            [SetShellOutputs.OnlyWindows]
            WinOnly="ver"
            [SetEnvironment]
            Lit="hello"
            Out.GetShellOutput=Multi
            Bad.GetShellOutput=Failing
            Win.GetShellOutput=WinOnly
            """);

        var calls = 0;
        var env = new SettingsEnvironment(
            _root,
            parsed.Settings.Environment,
            parsed.Settings.ShellOutputs,
            runner: (cmd, _, _) =>
            {
                calls++;
                return cmd.Contains("exit 7", StringComparison.Ordinal)
                    ? (7, "", "boom")
                    : (0, "line1\nline2\r\n", "");
            },
            osOverride: (IsLinux: true, IsMacOS: false, IsWindows: false));

        Assert.Equal("hello", env.Get("Lit"));
        // Trailing \r\n trimmed, internal \n preserved.
        Assert.Equal("line1\nline2", env.Get("Out"));
        Assert.Equal("line1\nline2", env.Get("Out"));
        Assert.Equal(1, calls);
        // Another OS's shell output is absent (null), not an error.
        Assert.Null(env.Get("Win"));
        Assert.Null(env.Get("DoesNotExist"));
        // Accessed values tracked for Cadre Celeste.
        Assert.Equal("hello", env.AccessedValues["Lit"]);
        Assert.Equal("line1\nline2", env.AccessedValues["Out"]);
        Assert.True(env.AccessedValues.ContainsKey("Win"));
        Assert.Null(env.AccessedValues["Win"]);

        // Non-zero exit code is an error.
        Assert.Throws<DslException>(() => env.Get("Bad"));
    }

    [Fact]
    public void ParsesFermeSettingsWithRepeatedListenAndCombinedInternalWorkerMode()
    {
        var text = """
            [Ferme]
            Listen=grpcs://0.0.0.0:8980
            Listen=grpc+unix:///run/ferme.sock
            Instance=team-a
            Execution=True

            [Ferme.TLS]
            Certificate=ferme.pem
            CertificateKey=ferme.key

            [Ferme.Anonymous]
            CacheRead=True
            CacheWrite=False

            [Ferme.Storage]
            Directory=srv-ferme
            MaxSize=200G
            MaxBlobSize=4G

            [Worker]
            Name=builder1
            Slots=Auto

            [Worker.MicroVM]
            Memory=2048
            CPUs=2

            [Worker.Storage]
            Directory=srv-worker
            MaxSize=10G
            MinFree=1G

            [Worker.Properties]
            gcc=16
            pool=large
            """;

        var file = Path.Combine(_root, FermeSettingsFile.FileName);
        var doc = FermeSettingsFile.Parse(text, file);

        Assert.True(doc.HasFerme);
        Assert.True(doc.HasWorker);
        Assert.True(doc.StartsInternalWorker);
        Assert.Equal(["grpcs://0.0.0.0:8980", "grpc+unix:///run/ferme.sock"], doc.Server.Listen);
        Assert.Equal("team-a", doc.Server.Instance);
        Assert.True(doc.Server.Execution);
        Assert.Equal(Path.Combine(_root, "ferme.pem"), doc.Server.Certificate);
        Assert.Equal(Path.Combine(_root, "ferme.key"), doc.Server.CertificateKey);
        Assert.Equal(200L << 30, doc.Server.StorageMaxSizeBytes);
        Assert.Equal(4L << 30, doc.Server.StorageMaxBlobSizeBytes);
        Assert.True(doc.Worker.SlotsAuto);
        Assert.Equal(2048L << 20, doc.Worker.MicroVMMemoryBytes);
        Assert.Equal(2, doc.Worker.MicroVMCpus);
        Assert.Equal("16", doc.Worker.Properties["gcc"]);
        Assert.Equal("large", doc.Worker.Properties["pool"]);

        // ServeSettings handles repeated Listen entries cleanly.
        var serve = ServeSettings.From(doc.Server.ToCommandSettings());
        Assert.Equal(2, serve.Listeners.Count);
        Assert.Equal("grpcs", serve.Listeners[0].Scheme);
        Assert.Equal("grpc+unix", serve.Listeners[1].Scheme);
    }

    [Fact]
    public void UnifiedUnsuffixedMiBSizeRuleAppliesToDotnetDaemonAndFerme()
    {
        Assert.Equal(512UL << 20, DotnetSettings.Parse("GCHeapHardLimit=512", "test").Value);
        Assert.Equal(512UL, DotnetSettings.Parse("GCHeapHardLimit=512B", "test").Value);
        Assert.Equal(512L << 20, DaemonConfig.ParseHeapSize("512"));
        Assert.Equal(512L, DaemonConfig.ParseHeapSize("512B"));
    }

    [Fact]
    public void SettingsAndFermeSettingsCommandsValidateWhatIsGetEditAndDelete()
    {
        var home = Path.Combine(_root, "tazel-home");
        Directory.CreateDirectory(home);
        var proj = Path.Combine(_root, "proj");
        Directory.CreateDirectory(proj);
        File.WriteAllText(Path.Combine(proj, "MODULE.csx"), TemporaryModule.ModuleFile);

        using var envHome = new EnvironmentVariable("TAZEL_HOME", home);
        using var writer = new StringWriter();
        var plainOutput = new OutputOptions(When.Never, When.Never, Quiet: false, MessageFormat.ScriptFriendlyStdio);
        using var reporter = new Reporter(MessageFormat.ScriptFriendlyStdio, writer, When.Never, quiet: false, When.Never);
        var cmds = new SettingsCommands(reporter, proj);

        // validate with no files
        Assert.Equal(0, cmds.Run(new SettingsCommand(plainOutput, "validate", null, [], null)));

        // what-is on section and Section.Key
        Assert.Equal(0, cmds.Run(new SettingsCommand(plainOutput, "what-is", "Sandbox", [], null)));
        Assert.Equal(0, cmds.Run(new SettingsCommand(plainOutput, "what-is", "Sandbox.Enabled", [], null)));
        Assert.Throws<CommandLineException>(() => cmds.Run(new SettingsCommand(plainOutput, "what-is", "DoesNotExist", [], null)));

        // edit creates project tazel_settings.txt, preserves comments, supports + and -
        Assert.Equal(0, cmds.Run(new SettingsCommand(plainOutput, "edit", "Compilation", ["Platform=linux-amd64", "+WorkingSet=src/app", "+WorkingSet=libs/core"], null)));
        var projFile = Path.Combine(proj, TazelSettings.FileName);
        Assert.True(File.Exists(projFile));
        File.WriteAllText(projFile, "# keep this comment\n" + File.ReadAllText(projFile));
        Assert.Equal(0, cmds.Run(new SettingsCommand(plainOutput, "edit", "Compilation", ["-WorkingSet=libs/core", "SourceDigests=True"], null)));
        var editedText = File.ReadAllText(projFile);
        Assert.Contains("# keep this comment", editedText, StringComparison.Ordinal);
        Assert.Contains("SourceDigests=True", editedText, StringComparison.Ordinal);
        Assert.DoesNotContain("libs/core", editedText, StringComparison.Ordinal);

        // Invalid edit writes nothing
        var beforeInvalid = File.ReadAllText(projFile);
        Assert.Throws<TazelSettingsException>(() => cmds.Run(new SettingsCommand(plainOutput, "edit", "Sandbox", ["Enabled=true"], null)));
        Assert.Equal(beforeInvalid, File.ReadAllText(projFile));

        // User-only section rejected without --user, accepted with --user
        Assert.Throws<TazelSettingsException>(() => cmds.Run(new SettingsCommand(plainOutput, "edit", "Daemon", ["IdleMinutes=60"], null)));
        Assert.Equal(0, cmds.Run(new SettingsCommand(plainOutput, "edit", "Daemon", ["IdleMinutes=60", "MaxHeap=1G"], LayerKind.User)));

        // validate & get across layers and explicit file
        Assert.Equal(0, cmds.Run(new SettingsCommand(plainOutput, "validate", null, [], null)));
        Assert.Equal(0, cmds.Run(new SettingsCommand(plainOutput, "validate", projFile, [], null)));
        Assert.Equal(0, cmds.Run(new SettingsCommand(plainOutput, "get", null, [], null)));
        Assert.Equal(0, cmds.Run(new SettingsCommand(plainOutput, "get", "Compilation", [], null)));
        Assert.Equal(0, cmds.Run(new SettingsCommand(plainOutput, "get", "Daemon.IdleMinutes", [], null)));

        // delete key and delete section
        Assert.Equal(0, cmds.Run(new SettingsCommand(plainOutput, "delete", "Compilation.SourceDigests", [], null)));
        Assert.Equal(0, cmds.Run(new SettingsCommand(plainOutput, "delete", "Compilation", [], null)));

        // ferme settings: validate, what-is, edit (+Listen), get, delete
        Assert.Equal(0, cmds.RunFerme(new FermeSettingsCommand(plainOutput, "validate", null, [], null)));
        Assert.Equal(0, cmds.RunFerme(new FermeSettingsCommand(plainOutput, "what-is", "Ferme", [], null)));
        Assert.Equal(0, cmds.RunFerme(new FermeSettingsCommand(plainOutput, "what-is", "Ferme.Listen", [], null)));
        Assert.Equal(0, cmds.RunFerme(new FermeSettingsCommand(plainOutput, "edit", "Ferme", ["+Listen=grpc+unix:///run/f1.sock", "+Listen=grpc+unix:///run/f2.sock", "Instance=team-a"], null)));
        Assert.Equal(0, cmds.RunFerme(new FermeSettingsCommand(plainOutput, "validate", null, [], null)));
        Assert.Equal(0, cmds.RunFerme(new FermeSettingsCommand(plainOutput, "get", null, [], null)));
        Assert.Equal(0, cmds.RunFerme(new FermeSettingsCommand(plainOutput, "get", "Ferme.Listen", [], null)));
        Assert.Equal(0, cmds.RunFerme(new FermeSettingsCommand(plainOutput, "delete", "Ferme.Instance", [], null)));
        Assert.Equal(0, cmds.RunFerme(new FermeSettingsCommand(plainOutput, "delete", "Ferme", [], null)));
    }

    [Fact]
    public async System.Threading.Tasks.Task SettingsAndFermeSettingsCliParsingAndEndToEndWork()
    {
        var ct = TestContext.Current.CancellationToken;
        var home = Path.Combine(_root, "cli-home");
        var proj = Path.Combine(_root, "cli-proj");
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(proj);
        File.WriteAllText(Path.Combine(proj, "MODULE.csx"), "module = Module.Define(new() { Group = \"com.example\", Name = \"demo\", Version = \"0.1.0\" });\n");

        // CommandLine parsing for tazel settings and tazel ferme settings
        Assert.IsType<SettingsCommand>(CommandLine.Parse(["settings", "validate"]));
        Assert.IsType<SettingsCommand>(CommandLine.Parse(["settings", "validate", "tazel_settings.txt"]));
        Assert.IsType<SettingsCommand>(CommandLine.Parse(["settings", "what-is", "Sandbox.Enabled"]));
        Assert.IsType<SettingsCommand>(CommandLine.Parse(["settings", "get"]));
        Assert.IsType<SettingsCommand>(CommandLine.Parse(["settings", "get", "Sandbox"]));
        Assert.IsType<SettingsCommand>(CommandLine.Parse(["settings", "edit", "Sandbox", "--properties=Enabled=True"]));
        Assert.IsType<SettingsCommand>(CommandLine.Parse(["settings", "delete", "Sandbox.Enabled"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["settings", "validate", "f.txt", "--user"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["settings", "what-is", "Sandbox", "--user"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["settings", "get", "--properties=A=B"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["settings", "edit", "Sandbox"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["settings", "edit", "Sandbox", "--properties=Enabled=True", "--local"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["settings", "delete", "Sandbox", "--local"]));
        Assert.Contains("did you mean validate?", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["settings", "validat"])).Message, StringComparison.Ordinal);

        Assert.IsType<FermeSettingsCommand>(CommandLine.Parse(["ferme", "settings", "validate"]));
        Assert.IsType<FermeSettingsCommand>(CommandLine.Parse(["ferme", "settings", "validate", "f.txt"]));
        Assert.IsType<FermeSettingsCommand>(CommandLine.Parse(["ferme", "settings", "what-is", "Ferme.Listen"]));
        Assert.IsType<FermeSettingsCommand>(CommandLine.Parse(["ferme", "settings", "get"]));
        Assert.IsType<FermeSettingsCommand>(CommandLine.Parse(["ferme", "settings", "get", "Ferme"]));
        Assert.IsType<FermeSettingsCommand>(CommandLine.Parse(["ferme", "settings", "edit", "Ferme", "--properties=Instance=team-a", "--settings-file", "f.txt"]));
        Assert.IsType<FermeSettingsCommand>(CommandLine.Parse(["ferme", "settings", "delete", "Ferme.Instance"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["ferme", "settings", "edit", "Ferme"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["ferme", "settings", "get", "--properties=A=B"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["ferme", "settings", "get", "--listen", "grpc://127.0.0.1:1"]));
        Assert.Contains("did you mean validate?", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["ferme", "settings", "validat"])).Message, StringComparison.Ordinal);

        // End-to-end Program.RunAsync dispatch + help + shell completions
        using var envHome = new EnvironmentVariable("TAZEL_HOME", home);
        using var sw = new StringWriter();
        Assert.Equal(0, await Program.RunAsync(["--color", "never", "settings", "edit", "Compilation", "--properties=SourceDigests=True"], proj, sw, ct));
        Assert.Equal(0, await Program.RunAsync(["--color", "never", "settings", "get", "Compilation.SourceDigests"], proj, sw, ct));
        Assert.Contains("Compilation.SourceDigests: True", sw.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, await Program.RunAsync(["--color", "never", "ferme", "settings", "what-is", "Ferme.Listen"], proj, sw, ct));
        Assert.Contains("Ferme.Listen", sw.ToString(), StringComparison.Ordinal);
        Assert.Contains("settings", ShellCompletion.Generate(ShellKind.Bash), StringComparison.Ordinal);
        Assert.Contains("settings", ShellCompletion.Generate(ShellKind.Zsh), StringComparison.Ordinal);
        Assert.Contains("settings", ShellCompletion.Generate(ShellKind.Fish), StringComparison.Ordinal);
        Assert.Contains("settings", ShellCompletion.Generate(ShellKind.PowerShell), StringComparison.Ordinal);
    }
}

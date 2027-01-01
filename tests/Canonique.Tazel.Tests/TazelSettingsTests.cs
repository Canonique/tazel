// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Daemon;
using Canonique.Tazel.Dsl;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Configuration;
using Canonique.Tazel.Dsl.Options;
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
            GCHeapHardLimit=536870912
            GCSettings.LatencyMode=Interactive

            [Daemon]
            AutoStart=False
            IdleMinutes=90
            MaxHeap=3G
            Directory=custom-daemon

            [Trash]
            MaxAge=14
            MaxSize=2048M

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
        Assert.Equal(MessageLanguage.FrFr, s.Customize.MessageLanguage);
        Assert.Equal(When.Always, s.Customize.Color);
        Assert.Equal(When.Never, s.Customize.Progress);
        Assert.True(s.Customize.Verbose);
        Assert.False(s.Customize.Quiet);
        // Unsuffixed 536870912 = 536870912 bytes (512 MiB).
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
            Multi="echo line1"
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
            Memory=2048M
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
    public void UnifiedUnsuffixedBytesSizeRuleAppliesToDotnetDaemonAndFerme()
    {
        Assert.Equal(512UL, DotnetSettings.Parse("GCHeapHardLimit=512", "test").Value);
        Assert.Equal(512UL, DotnetSettings.Parse("GCHeapHardLimit=512B", "test").Value);
        Assert.Equal(512UL << 20, DotnetSettings.Parse("GCHeapHardLimit=512M", "test").Value);
        Assert.Equal(512L, DaemonConfig.ParseHeapSize("512"));
        Assert.Equal(512L, DaemonConfig.ParseHeapSize("512B"));
        Assert.Equal(512L << 20, DaemonConfig.ParseHeapSize("512M"));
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
        Assert.Equal(0, cmds.RunFerme(new FermeSettingsCommand(plainOutput, "validate", null, [])));
        Assert.Equal(0, cmds.RunFerme(new FermeSettingsCommand(plainOutput, "what-is", "Ferme", [])));
        Assert.Equal(0, cmds.RunFerme(new FermeSettingsCommand(plainOutput, "what-is", "Ferme.Listen", [])));
        Assert.Equal(0, cmds.RunFerme(new FermeSettingsCommand(plainOutput, "edit", "Ferme", ["+Listen=grpc+unix:///run/f1.sock", "+Listen=grpc+unix:///run/f2.sock", "Instance=team-a"])));
        Assert.Equal(0, cmds.RunFerme(new FermeSettingsCommand(plainOutput, "validate", null, [])));
        Assert.Equal(0, cmds.RunFerme(new FermeSettingsCommand(plainOutput, "get", null, [])));
        Assert.Equal(0, cmds.RunFerme(new FermeSettingsCommand(plainOutput, "get", "Ferme.Listen", [])));
        Assert.Equal(0, cmds.RunFerme(new FermeSettingsCommand(plainOutput, "delete", "Ferme.Instance", [])));
        Assert.Equal(0, cmds.RunFerme(new FermeSettingsCommand(plainOutput, "delete", "Ferme", [])));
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
        Assert.IsType<FermeSettingsCommand>(CommandLine.Parse(["ferme", "settings", "edit", "Ferme", "--properties=Instance=team-a"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["ferme", "serve", "--settings-file", "f.txt"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["ferme", "settings", "get", "--options-file", "f.txt"]));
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

    [Fact]
    public void CoversAllSettingsParserEdgeCasesLayerMergingAndErrors()
    {
        Assert.NotNull(new TazelSettingsException().Message);

        // Full layer merge exercising every key across user + local layers + ToTazelOptions.
        var userPath = Path.Combine(_root, "full-user.txt");
        var localPath = Path.Combine(_root, "full-local.txt");
        File.WriteAllText(userPath, """
            [Sandbox]
            Enabled=False
            [Compilation]
            Platform=linux-amd64
            SourceDigests=True
            WorkingSet=a
            WorkingSetStrict=True
            [Customize]
            MessageLanguage=Auto
            Color=Auto
            Progress=Always
            Verbose=False
            Quiet=True
            [DotNET]
            GCHeapHardLimit=256M
            [Daemon]
            AutoStart=False
            IdleMinutes=45
            MaxHeap=1G
            Directory=my-daemon
            [Trash]
            MaxAge=7
            MaxSize=512M
            [SetShellOutputs]
            S="echo all"
            [SetShellOutputs.OnlyUnix]
            S="echo unix"
            [SetShellOutputs.OnlyLinux]
            S="echo linux"
            [SetShellOutputs.OnlyMacOS]
            S="echo macos"
            [SetShellOutputs.OnlyWindows]
            S="echo win"
            """);
        File.WriteAllText(localPath, """
            [Sandbox]
            Enabled=False
            [Customize]
            MessageLanguage=en-us
            Color=Never
            Progress=Auto
            Quiet=False
            Verbose=True
            [SetEnvironment]
            E.GetShellOutput=S
            """);

        var merged = TazelSettingsFile.MergeLayers([
            new Layer(LayerKind.User, userPath),
            new Layer(LayerKind.Local, localPath),
        ]);
        var legacyOpts = merged.Settings.ToTazelOptions();
        Assert.False(legacyOpts.SandboxingWithMicroVM);
        Assert.Equal(Platform.LinuxAmd64, legacyOpts.Platform);
        Assert.True(legacyOpts.SourceDigests);
        Assert.True(legacyOpts.WorkingSetStrict);
        Assert.Equal(MessageLanguage.EnUs, legacyOpts.MessageLanguage);
        Assert.False(legacyOpts.StartDaemon);
        Assert.Equal(7, legacyOpts.TrashMaxAgeDays);

        // OS-specific shell output resolution priority.
        Assert.Equal("echo linux", TazelSettingsFile.ResolveShellOutputForOs(merged.Settings.ShellOutputs, "S", true, false, false)?.Command);
        Assert.Equal("echo macos", TazelSettingsFile.ResolveShellOutputForOs(merged.Settings.ShellOutputs, "S", false, true, false)?.Command);
        Assert.Equal("echo win", TazelSettingsFile.ResolveShellOutputForOs(merged.Settings.ShellOutputs, "S", false, false, true)?.Command);
        Assert.Equal("echo all", TazelSettingsFile.ResolveShellOutputForOs(merged.Settings.ShellOutputs, "S", false, false, false)?.Command);
        Assert.Null(TazelSettingsFile.ResolveShellOutputForOs(merged.Settings.ShellOutputs, "NoSuch", true, false, false));

        // Validation error paths.
        Assert.Throws<TazelSettingsException>(() => TazelSettingsFile.Parse("[Sandbox\n"));
        Assert.Throws<TazelSettingsException>(() => TazelSettingsFile.Parse("[Sandbox]\nEnabled=True\nEnabled=False\n"));
        Assert.Throws<TazelSettingsException>(() => TazelSettingsFile.Parse("[Compilation]\nPlatform=mars-64\n"));
        Assert.Throws<TazelSettingsException>(() => TazelSettingsFile.Parse("[Compilation]\nWorkingSet=../escape\n"));
        Assert.Throws<TazelSettingsException>(() => TazelSettingsFile.Parse("[Compilation]\nBogus=1\n"));
        Assert.Throws<TazelSettingsException>(() => TazelSettingsFile.Parse("[Compilation.LocalResources]\nCPU=not-valid!!!\n"));
        Assert.Throws<TazelSettingsException>(() => TazelSettingsFile.Parse("[Customize]\nMessageLanguage=xx-yy\n"));
        Assert.Throws<TazelSettingsException>(() => TazelSettingsFile.Parse("[Customize]\nColor=Sometimes\n"));
        Assert.Throws<TazelSettingsException>(() => TazelSettingsFile.Parse("[Customize]\nBogus=1\n"));
        Assert.Throws<TazelSettingsException>(() => TazelSettingsFile.Parse("[DotNET]\nBogusKey=1\n"));
        Assert.Throws<TazelSettingsException>(() => TazelSettingsFile.Parse("[DotNET]\nGCHeapHardLimit=256M\nGCHeapHardLimitPercent=50\n"));
        Assert.Throws<TazelSettingsException>(() => TazelSettingsFile.Parse("[Daemon]\nIdleMinutes=-1\n"));
        Assert.Throws<TazelSettingsException>(() => TazelSettingsFile.Parse("[Daemon]\nMaxHeap=not-a-size\n"));
        Assert.Throws<TazelSettingsException>(() => TazelSettingsFile.Parse("[Daemon]\nDirectory=\"   \"\n"));
        Assert.Throws<TazelSettingsException>(() => TazelSettingsFile.Parse("[Daemon]\nBogus=1\n"));
        Assert.Throws<TazelSettingsException>(() => TazelSettingsFile.Parse("[Trash]\nBogus=1\n"));
        Assert.Throws<TazelSettingsException>(() => TazelSettingsFile.Parse("[SetShellOutputs]\nEmpty=\"   \"\n"));
        Assert.Throws<TazelSettingsException>(() => TazelSettingsFile.Parse("[SetEnvironment]\n.GetShellOutput=S\n"));
        Assert.Throws<TazelSettingsException>(() => TazelSettingsFile.Parse("[SetEnvironment]\nFoo.GetShellOutput=\"  \"\n"));
        Assert.Throws<TazelSettingsException>(() => TazelSettingsFile.MergeLayers([new Layer(LayerKind.User, Path.Combine(_root, "missing.txt"))]));

        // ReadUserOnly with SkippedOptions.User, DaemonConfig reading user settings & ParseHeapSize("1T").
        var home = Path.Combine(_root, "daemon-home");
        Directory.CreateDirectory(Path.Combine(home, "User"));
        using var envHome = new EnvironmentVariable("TAZEL_HOME", home);
        using var envHeap = new EnvironmentVariable("TAZEL_DAEMON_MAX_HEAP", "");
        using var envDir = new EnvironmentVariable("TAZEL_DAEMON_DIR", "");
        using var envIdle = new EnvironmentVariable("TAZEL_DAEMON_IDLE_MINUTES", "");
        File.WriteAllText(Path.Combine(home, "User", TazelSettings.FileName), "[Daemon]\nMaxHeap=2G\nDirectory=d-dir\nIdleMinutes=33\n");
        var cfg1 = DaemonConfig.FromEnvironment();
        Assert.Equal(2L << 30, cfg1.MaxHeapBytes);
        Assert.Equal(33, cfg1.IdleMinutes);
        Assert.EndsWith("d-dir", cfg1.DirectoryPath, StringComparison.Ordinal);

        File.WriteAllText(Path.Combine(home, "User", TazelSettings.FileName), "[DotNET]\nGCHeapHardLimit=768M\n");
        var cfg2 = DaemonConfig.FromEnvironment();
        Assert.Equal(768L << 20, cfg2.MaxHeapBytes);

        File.WriteAllText(Path.Combine(home, "User", TazelSettings.FileName), "[BrokenSection]\n");
        var cfg3 = DaemonConfig.FromEnvironment();
        Assert.Equal(DaemonConfig.DefaultMaxHeapBytes, cfg3.MaxHeapBytes);

        Assert.Equal(1L << 40, DaemonConfig.ParseHeapSize("1T"));

        var prevSkip = Dsl.Options.TazelOptionsFile.Skipped;
        try
        {
            Dsl.Options.TazelOptionsFile.Skipped = Dsl.Options.SkippedOptions.User;
            Assert.True(TazelSettingsFile.ReadUserOnly().Daemon.AutoStart);
        }
        finally
        {
            Dsl.Options.TazelOptionsFile.Skipped = prevSkip;
        }
    }

    [Fact]
    public void CoversSettingsEnvironmentLoadRealShellExecutionAndFermeSettingsErrors()
    {
        var home = Path.Combine(_root, "env-home");
        var mod = Path.Combine(_root, "env-mod");
        var dep = Path.Combine(_root, "env-dep");
        Directory.CreateDirectory(Path.Combine(home, "User"));
        Directory.CreateDirectory(mod);
        Directory.CreateDirectory(dep);
        File.WriteAllText(Path.Combine(mod, "MODULE.csx"), TemporaryModule.ModuleFile);
        using var envHome = new EnvironmentVariable("TAZEL_HOME", home);

        Assert.Null(SettingsEnvironment.Load(mod, inherit: true));
        Assert.Null(SettingsEnvironment.Load(dep, inherit: false));

        File.WriteAllText(Path.Combine(home, "User", TazelSettings.FileName), "[SetShellOutputs]\nGreet=\"echo hello-world\"\n");
        File.WriteAllText(Path.Combine(mod, TazelSettings.FileName), "[SetEnvironment]\nMsg.GetShellOutput=Greet\n");
        File.WriteAllText(Path.Combine(dep, TazelSettings.FileName), "[SetEnvironment]\nDepMsg.GetShellOutput=Greet\n");

        var loadedMain = SettingsEnvironment.Load(mod, inherit: true);
        Assert.NotNull(loadedMain);
        Assert.Equal("hello-world", loadedMain.Get("Msg"));

        var loadedDep = SettingsEnvironment.Load(dep, inherit: false);
        Assert.NotNull(loadedDep);
        Assert.Equal("hello-world", loadedDep.Get("DepMsg"));

        // Dependency with tazel_settings.txt but no [SetEnvironment] returns null.
        File.WriteAllText(Path.Combine(dep, TazelSettings.FileName), "[Sandbox]\nEnabled=False\n");
        Assert.Null(SettingsEnvironment.Load(dep, inherit: false));

        // FermeSettingsFile Worker.ToCommandSettings, CacheRead/CacheWrite variants, and all error paths.
        var fullFerme = FermeSettingsFile.Parse("""
            [Ferme]
            Listen=grpc://127.0.0.1:8980
            [Ferme.Anonymous]
            CacheRead=True
            CacheWrite=True
            [Worker]
            Ferme=grpcs://ferme.example:8980
            TokenFile=worker.tok
            Name=w1
            Slots=4
            [Worker.MicroVM]
            Memory=1024M
            CPUs=2
            [Worker.Storage]
            Directory=w-store
            MaxSize=8G
            MinFree=512M
            [Worker.Properties]
            pool=ci
            """, Path.Combine(_root, FermeSettingsFile.FileName));
        Assert.False(fullFerme.StartsInternalWorker);
        Assert.Equal("cache-read,cache-write", fullFerme.Server.ToCommandSettings()["anonymous"]);
        var workerDict = fullFerme.Worker.ToCommandSettings("inst-1");
        Assert.Equal("grpcs://ferme.example:8980", workerDict["server"]);
        Assert.Equal("inst-1", workerDict["instance"]);
        Assert.Equal("4", workerDict["slots"]);
        Assert.Equal("1024", workerDict["microvm-memory"]);
        Assert.Equal("2", workerDict["microvm-cpus"]);
        Assert.Equal("pool=ci", workerDict["properties"]);

        var noneAnon = FermeSettingsFile.Parse("[Ferme.Anonymous]\nCacheRead=False\nCacheWrite=False\n");
        Assert.Equal("none", noneAnon.Server.ToCommandSettings()["anonymous"]);

        Assert.Throws<TazelSettingsException>(() => FermeSettingsFile.Read(Path.Combine(_root, "no-such-ferme.txt")));
        Assert.Throws<TazelSettingsException>(() => FermeSettingsFile.Parse("[Ferme\n"));
        Assert.Throws<TazelSettingsException>(() => FermeSettingsFile.Parse("[UnknownSec]\n"));
        Assert.Throws<TazelSettingsException>(() => FermeSettingsFile.Parse("[Ferme]\nListen=\"   \"\n"));
        Assert.Throws<TazelSettingsException>(() => FermeSettingsFile.Parse("[Ferme]\nInstance=a\nInstance=b\n"));
        Assert.Throws<TazelSettingsException>(() => FermeSettingsFile.Parse("[Ferme]\nBad=1\n"));
        Assert.Throws<TazelSettingsException>(() => FermeSettingsFile.Parse("[Ferme.TLS]\nCertificate=\"  \"\n"));
        Assert.Throws<TazelSettingsException>(() => FermeSettingsFile.Parse("[Ferme.TLS]\nBad=1\n"));
        Assert.Throws<TazelSettingsException>(() => FermeSettingsFile.Parse("[Ferme.Anonymous]\nCacheWrite=True\n"));
        Assert.Throws<TazelSettingsException>(() => FermeSettingsFile.Parse("[Ferme.Anonymous]\nCacheRead=true\n"));
        Assert.Throws<TazelSettingsException>(() => FermeSettingsFile.Parse("[Ferme.Anonymous]\nBad=1\n"));
        Assert.Throws<TazelSettingsException>(() => FermeSettingsFile.Parse("[Ferme.Storage]\nMaxSize=1G\nMaxBlobSize=2G\n"));
        Assert.Throws<TazelSettingsException>(() => FermeSettingsFile.Parse("[Ferme.Storage]\nMaxSize=oops\n"));
    }

    // Whoever moves their own file to the new format does not overrule a project that still has the old one.
    [Fact]
    public void AnOldFileOfAProjectWinsOverTheNewFileOfTheUser()
    {
        var home = Path.Combine(_root, "order-home");
        var project = Path.Combine(_root, "order-project");
        Directory.CreateDirectory(Path.Combine(home, "User"));
        Directory.CreateDirectory(project);
        using var variable = new EnvironmentVariable("TAZEL_HOME", home);
        File.WriteAllText(Path.Combine(home, "User", TazelSettings.FileName),
            "[Compilation]\nPlatform=linux-aarch64\nSourceDigests=True\n[Compilation.LocalResources]\nCPU=2\nMemory=1G\n");
        File.WriteAllText(Path.Combine(project, "tazel_options.txt"), "platform: linux-amd64;\nlocal-resources: [ \"CPU=4\" ];\n");

        var old = TazelOptionsFile.Layered(project);

        Assert.Equal("linux-amd64", old.Options.Platform?.ToString());
        Assert.True(old.Options.SourceDigests);
        Assert.Equal(["CPU=4", "Memory=1G"], old.Options.LocalResources.GroupBy(one => one.Name).Select(same => $"{same.Key}={same.Last().Value}").Order(StringComparer.Ordinal));
        Assert.Equal([LayerKind.User, LayerKind.Local], old.Layers.Select(layer => layer.Kind));

        // In one directory the new file wins.
        File.WriteAllText(Path.Combine(project, TazelSettings.FileName), "[Compilation]\nPlatform=linux-aarch64\n[Compilation.LocalResources]\nCPU=8\n");
        var both = TazelOptionsFile.Layered(project).Options;
        Assert.Equal("linux-aarch64", both.Platform?.ToString());
        Assert.Equal("8", both.LocalResources.Last(one => one.Name == "CPU").Value);
    }

    [Fact]
    public async Task CustomizeSaysHowTazelPrintsUnlessTheCommandLineDoes()
    {
        var home = Path.Combine(_root, "print-home");
        Directory.CreateDirectory(Path.Combine(home, "User"));
        using var variable = new EnvironmentVariable("TAZEL_HOME", home);
        async Task<string> PrintsAsync(string settings, params string[] arguments)
        {
            await File.WriteAllTextAsync(Path.Combine(home, "User", TazelSettings.FileName), $"[Customize]\n{settings}\n", TestContext.Current.CancellationToken);
            using var output = new StringWriter();
            await Program.RunAsync(arguments, _root, output, TestContext.Current.CancellationToken);
            return output.ToString();
        }

        Assert.DoesNotContain("release-kind", await PrintsAsync("Verbose=False", "version"), StringComparison.Ordinal);
        Assert.Contains("release-kind", await PrintsAsync("Verbose=True", "version"), StringComparison.Ordinal);
        string[] edit = ["settings", "edit", "Customize", "--properties=Progress=Never", "--user"];
        Assert.Contains("\u001b[", await PrintsAsync("Color=Always", edit), StringComparison.Ordinal);
        Assert.DoesNotContain("\u001b[", await PrintsAsync("Color=Never", edit), StringComparison.Ordinal);
        Assert.DoesNotContain("\u001b[", await PrintsAsync("Color=Always", [.. edit, "--color", "never"]), StringComparison.Ordinal);
        Assert.NotEqual("", await PrintsAsync("Quiet=False", edit));
        Assert.Equal("", await PrintsAsync("Quiet=True", edit));
    }

    [Theory]
    [InlineData("0", 0L)]
    [InlineData("1M", 1L << 20)]
    [InlineData("1048576", 1L << 20)]
    public void TheTrashTakesNoLimitOrAtLeastOneMebibyte(string size, long bytes) =>
        Assert.Equal(bytes, TazelSettingsFile.Parse($"[Trash]\nMaxSize={size}\n", "s.txt", isUserLayer: true).Settings.TrashMaxSizeBytes);

    [Theory]
    [InlineData("10240")]
    [InlineData("1023K")]
    public void ALimitOfTheTrashTakenOverFromMebibytesIsRefused(string size)
    {
        var error = Assert.Throws<TazelSettingsException>(() =>
            TazelSettingsFile.Parse($"[Trash]\nMaxSize={size}\n", "s.txt", isUserLayer: true));

        Assert.Equal($"s.txt:2: Trash.MaxSize is 0 or at least 1M, not '{size}'; a number without a suffix is in bytes", error.Message);
        Assert.Throws<TazelSettingsException>(() => FermeSettingsFile.Parse("[Ferme.Storage]\nBad=1\n"));
        Assert.Throws<TazelSettingsException>(() => FermeSettingsFile.Parse("[Worker]\nFerme=\"  \"\n"));
        Assert.Throws<TazelSettingsException>(() => FermeSettingsFile.Parse("[Worker]\nName=\"  \"\n"));
        Assert.Throws<TazelSettingsException>(() => FermeSettingsFile.Parse("[Worker]\nSlots=0\n"));
        Assert.Throws<TazelSettingsException>(() => FermeSettingsFile.Parse("[Worker]\nBad=1\n"));
        Assert.Throws<TazelSettingsException>(() => FermeSettingsFile.Parse("[Worker.MicroVM]\nBad=1\n"));
        Assert.Throws<TazelSettingsException>(() => FermeSettingsFile.Parse("[Worker.Storage]\nBad=1\n"));
        Assert.Throws<TazelSettingsException>(() => FermeSettingsFile.Parse("[Worker.Properties]\nKey=a,b\n"));
    }

    [Fact]
    public void CoversSettingsCommandsEdgeCasesSymlinkGuardAndFermeCommandsHelpers()
    {
        var home = Path.Combine(_root, "cmd-home");
        var proj = Path.Combine(_root, "cmd-proj");
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(proj);
        File.WriteAllText(Path.Combine(proj, "MODULE.csx"), TemporaryModule.ModuleFile);
        using var envHome = new EnvironmentVariable("TAZEL_HOME", home);
        using var writer = new StringWriter();
        var plainOutput = new OutputOptions(When.Never, When.Never, Quiet: false, MessageFormat.ScriptFriendlyStdio);
        using var reporter = new Reporter(MessageFormat.ScriptFriendlyStdio, writer, When.Never, quiet: false, When.Never);
        var cmds = new SettingsCommands(reporter, proj);

        // Missing explicit validate file, scoped validate & get when absent.
        Assert.Throws<TazelSettingsException>(() => cmds.Run(new SettingsCommand(plainOutput, "validate", "missing.txt", [], null)));
        Assert.Equal(0, cmds.Run(new SettingsCommand(plainOutput, "validate", null, [], LayerKind.User)));
        Assert.Equal(0, cmds.Run(new SettingsCommand(plainOutput, "get", null, [], LayerKind.User)));

        // Populate user & project with LocalResources, DotNET, SetShellOutputs, SetEnvironment, Color/Progress.
        Assert.Equal(0, cmds.Run(new SettingsCommand(plainOutput, "edit", "DotNET", ["GCHeapHardLimit=512M"], LayerKind.User)));
        Assert.Equal(0, cmds.Run(new SettingsCommand(plainOutput, "edit", "SetShellOutputs", ["Echo=echo hi"], LayerKind.User)));
        Assert.Equal(0, cmds.Run(new SettingsCommand(plainOutput, "edit", "Compilation.LocalResources", ["CPU=4"], null)));
        Assert.Equal(0, cmds.Run(new SettingsCommand(plainOutput, "edit", "Customize", ["Color=Always", "Progress=Never"], null)));
        Assert.Equal(0, cmds.Run(new SettingsCommand(plainOutput, "edit", "SetEnvironment", ["V=1", "E.GetShellOutput=Echo"], null)));
        Assert.Equal(0, cmds.Run(new SettingsCommand(plainOutput, "validate", null, [], LayerKind.Local)));
        Assert.Equal(0, cmds.Run(new SettingsCommand(plainOutput, "validate", Path.Combine(proj, TazelSettings.FileName), [], null)));
        Assert.Equal(0, cmds.Run(new SettingsCommand(plainOutput, "get", null, [], LayerKind.User)));
        Assert.Equal(0, cmds.Run(new SettingsCommand(plainOutput, "get", null, [], null)));
        Assert.Equal(0, cmds.Run(new SettingsCommand(plainOutput, "get", "SetShellOutputs", [], LayerKind.Local)));
        Assert.Equal(0, cmds.Run(new SettingsCommand(plainOutput, "edit", "SetEnvironment", ["-V"], null)));

        // Error branches in SettingsCommands.
        Assert.Throws<CommandLineException>(() => cmds.Run(new SettingsCommand(plainOutput, "get", "NoSuchSection", [], null)));
        Assert.Throws<CommandLineException>(() => cmds.Run(new SettingsCommand(plainOutput, "edit", "NoSuchSection", ["A=B"], null)));
        Assert.Throws<CommandLineException>(() => cmds.Run(new SettingsCommand(plainOutput, "edit", "Sandbox", [], null)));
        Assert.Throws<CommandLineException>(() => cmds.Run(new SettingsCommand(plainOutput, "edit", "Sandbox", ["   "], null)));
        Assert.Throws<CommandLineException>(() => cmds.Run(new SettingsCommand(plainOutput, "edit", "Sandbox", ["NoEquals"], null)));
        Assert.Throws<CommandLineException>(() => cmds.Run(new SettingsCommand(plainOutput, "edit", "Sandbox", ["+Enabled=True"], null)));
        Assert.Throws<CommandLineException>(() => cmds.Run(new SettingsCommand(plainOutput, "delete", "Bogus.Key", [], null)));
        Assert.Throws<CommandLineException>(() => cmds.Run(new SettingsCommand(plainOutput, "delete", "Sandbox.Enabled", [], null)));
        Assert.Throws<CommandLineException>(() => cmds.Run(new SettingsCommand(plainOutput, "delete", "Sandbox.Enabled", [], LayerKind.Project)));

        // Ferme settings edge cases.
        var customFerme = Path.Combine(_root, "custom_ferme.txt");
        Assert.Throws<TazelSettingsException>(() => cmds.RunFerme(new FermeSettingsCommand(plainOutput, "validate", customFerme, [])));
        Assert.Throws<CommandLineException>(() => cmds.RunFerme(new FermeSettingsCommand(plainOutput, "delete", "Ferme.Instance", [])));
        Assert.Throws<CommandLineException>(() => cmds.RunFerme(new FermeSettingsCommand(plainOutput, "edit", "BadSec", ["A=1"])));
        Assert.Equal(0, cmds.RunFerme(new FermeSettingsCommand(plainOutput, "edit", "Worker.Properties", ["arch=x64"])));
        Assert.Equal(0, cmds.RunFerme(new FermeSettingsCommand(plainOutput, "get", "Worker.Properties", [])));
        Assert.Equal(0, cmds.RunFerme(new FermeSettingsCommand(plainOutput, "get", "Ferme", [])));
        Assert.Throws<CommandLineException>(() => cmds.RunFerme(new FermeSettingsCommand(plainOutput, "get", "BadSec", [])));

        // FermeCommands INI helpers.
        var fermeCmds = new FermeCommands(reporter, proj, new Version(0, 9, 0));
        var iniPath = FermeSettingsFile.UserFilePath();
        File.WriteAllText(iniPath, "[Ferme]\nListen=grpc://127.0.0.1:8980\nInstance=t1\n[Worker]\nName=w1\nSlots=2\n");
        var serveCmd = new FermeCommand(plainOutput, "serve", new Dictionary<string, string>(StringComparer.Ordinal) { ["directory"] = "override-dir" });
        var args = fermeCmds.Arguments(serveCmd, FermeSettingsFile.Read(iniPath), new Dictionary<string, string>(StringComparer.Ordinal) { ["execution"] = "true" });
        Assert.Contains("execution=true", args);
        Assert.Contains("instance=t1", args);

        var workerCmd = new FermeCommand(plainOutput, "worker", new Dictionary<string, string>(StringComparer.Ordinal) { ["directory"] = "w-override" });
        var effWorker = fermeCmds.EffectiveWorkerSettings(workerCmd);
        Assert.Equal("t1", effWorker["instance"]);
        Assert.EndsWith("w-override", effWorker["directory"], StringComparison.Ordinal);

        File.Delete(iniPath);
        Assert.Null(FermeCommands.TryLoadFermeSettings());

        // Symlink refusal in SettingsCommands.AtomicWrite.
        var realTarget = Path.Combine(_root, "real-settings.txt");
        File.WriteAllText(realTarget, "[Ferme]\n");
        var symTarget = iniPath;
        try
        {
            File.CreateSymbolicLink(symTarget, realTarget);
            Assert.Throws<TazelSettingsException>(() => cmds.RunFerme(new FermeSettingsCommand(plainOutput, "edit", "Ferme", ["Instance=x"])));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Symlink creation disabled on unprivileged Windows runner.
        }
    }
}

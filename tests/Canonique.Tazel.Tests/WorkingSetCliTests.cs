// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading.Tasks;
using Canonique.Tazel.CadreCeleste.FocusCeleste;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Dsl.Options;
using Canonique.Tazel.Output;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>CLI and tazel_options.txt tests for --working-set and --working-set-strict (FocusCeleste.md).</summary>
public sealed class WorkingSetCliTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tazel-ws-cli-{Guid.NewGuid():N}");

    public WorkingSetCliTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void CliParsesWorkingSetSyntaxAccumulationDisableAndRejectsInvalidPaths()
    {
        var build = Assert.IsType<BuildCommand>(
            CommandLine.Parse(["build", "--working-set=src/app,libs/core", "--working-set:auto", "--working-set-strict", "//apps/cli:tazel"]));
        Assert.Equal(["src/app", "libs/core", "auto"], build.Flags.WorkingSet);
        Assert.False(build.Flags.WorkingSetDisabled);
        Assert.True(build.Flags.WorkingSetStrict);

        var disabled = Assert.IsType<BuildCommand>(CommandLine.Parse(["build", "--working-set=", "//app:bin"]));
        Assert.Empty(disabled.Flags.WorkingSet);
        Assert.True(disabled.Flags.WorkingSetDisabled);

        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", "--working-set=/etc/passwd", "//app:bin"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", "--working-set=../outside", "//app:bin"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", "--working-set=src/app,", "//app:bin"]));
    }

    [Theory]
    [InlineData("--working-set=src --working-set=", "", true)]
    [InlineData("--working-set= --working-set=src", "src", true)]
    [InlineData("--working-set=a --working-set= --working-set=b,c", "b,c", true)]
    [InlineData("--working-set=src", "src", false)]
    [InlineData("--jobs=2", "", false)]
    public void AnEmptyWorkingSetTakesBackWhatCameBeforeIt(string options, string entries, bool emptied)
    {
        var build = Assert.IsType<BuildCommand>(CommandLine.Parse(["build", .. options.Split(' '), "//app:bin"]));

        Assert.Equal(entries, string.Join(',', build.Flags.WorkingSet));
        Assert.Equal(emptied, build.Flags.WorkingSetDisabled);
    }

    [Fact]
    public void TakingBackTheWorkingSetTakesBackTheStrictnessOfTheOptionsFile()
    {
        var options = new TazelOptions { WorkingSet = ["libs/shared"], WorkingSetStrict = true };

        var off = Commands.ResolveWorkingSet(options, new BuildFlags { WorkingSetDisabled = true }, ["//app:bin"]);
        Assert.False(off.IsActive);
        Assert.False(off.Strict);

        // Another working set in its place is as strict as the file asks for.
        var other = Commands.ResolveWorkingSet(options, new BuildFlags { WorkingSetDisabled = true, WorkingSet = ["src"] }, ["//app:bin"]);
        Assert.Equal(["src"], other.Entries);
        Assert.True(other.Strict);
    }

    [Theory]
    [InlineData("--mode=debug")]
    [InlineData("--mode=debug,release")]
    public async Task ABuildChecksItsWorkingSetAndSaysThatItHasNoEffectYet(string mode)
    {
        using var module = new TemporaryModule();
        module.Write("MODULE.csx", TemporaryModule.ModuleFile);
        module.Write("app/BUILD.csx", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.StaticLibrary("lib", new() { Sources = ["lib.c"] });
            """);
        module.Write("app/lib.c", "int lib(void) { return 0; }\n");
        const string noEffect = "--working-set changes nothing yet";

        var (status, output) = await module.TazelAsync(".", "build", mode, "--working-set=auto", "//app:lib");
        Assert.True(status == 0, output);
        Assert.Contains(noEffect, output, StringComparison.Ordinal);

        (status, output) = await module.TazelAsync(".", "build", mode, "//app:lib");
        Assert.True(status == 0, output);
        Assert.DoesNotContain(noEffect, output, StringComparison.Ordinal);

        (status, output) = await module.TazelAsync(".", "build", mode, "--working-set-strict", "//app:lib");
        Assert.NotEqual(0, status);
        Assert.Contains("--working-set-strict requires a non-empty --working-set", output, StringComparison.Ordinal);
    }

    [Fact]
    public void TazelOptionsParsesWorkingSetAndStrictKeysAndRejectsInvalidEntries()
    {
        var parsed = TazelOptionsFile.Parse("""
            working-set: [ "src/app" "auto" ];
            working-set-strict: true;
            """);
        Assert.Equal(["src/app", "auto"], parsed.WorkingSet);
        Assert.True(parsed.WorkingSetStrict);

        var emptyList = TazelOptionsFile.Parse("working-set: []; working-set-strict: false;");
        Assert.Empty(emptyList.WorkingSet);
        Assert.False(emptyList.WorkingSetStrict);

        Assert.Throws<TazelOptionsException>(() => TazelOptionsFile.Parse("working-set: [ \"../escape\" ];"));
        Assert.Throws<TazelOptionsException>(() => TazelOptionsFile.Parse("working-set: [ \"src/app\" "));
        Assert.Throws<TazelOptionsException>(() => TazelOptionsFile.Parse("working-set: [ \"src/app\" ; ];"));
        Assert.Throws<TazelOptionsException>(() => TazelOptionsFile.Parse("working-set: [ \"src/app\" ] platform"));
        // The last ; of the file may be left out.
        Assert.Equal(["src/app"], TazelOptionsFile.Parse("working-set: [ \"src/app\" ]").WorkingSet);
    }

    [Fact]
    public void ResolveWorkingSetMergesOptionsAndCliAndEnforcesStrictGuard()
    {
        var fileOptions = new TazelOptions { WorkingSet = ["libs/shared"], WorkingSetStrict = false };
        var cliFlags = new BuildFlags { WorkingSet = ["auto"], WorkingSetStrict = true };

        var resolved = Commands.ResolveWorkingSet(fileOptions, cliFlags, ["//apps/cli:tazel"]);
        Assert.Equal(WorkingSetMode.Union, resolved.Mode);
        Assert.True(resolved.Strict);
        Assert.Equal(["apps/cli", "libs/shared"], resolved.Entries);

        // --working-set= overrides tazel_options.txt and disables Focus Celeste.
        var disabled = Commands.ResolveWorkingSet(fileOptions, new BuildFlags { WorkingSetDisabled = true }, ["//apps/cli:tazel"]);
        Assert.False(disabled.IsActive);

        // --working-set-strict without any working-set across merged options + CLI is rejected.
        Assert.Throws<CommandLineException>(() =>
            Commands.ResolveWorkingSet(new TazelOptions(), new BuildFlags { WorkingSetStrict = true }, ["//apps/cli:tazel"]));
        Assert.Throws<CommandLineException>(() =>
            Commands.ResolveWorkingSet(fileOptions, new BuildFlags { WorkingSetDisabled = true, WorkingSetStrict = true }, ["//apps/cli:tazel"]));
    }

    [Fact]
    public void ConfigurationCommandsExposeWorkingSetAndWorkingSetStrict()
    {
        var writer = new StringWriter();
        var reporter = new Reporter(MessageFormat.ScriptFriendlyStdio, writer, When.Never, quiet: false, When.Never);
        var commands = new ConfigurationCommands(reporter, _root);
        OptionsCommand Get(string name) => new(new OutputOptions(When.Never, When.Never, false), "get", name, null, null, false);

        Assert.Equal(0, commands.Options(Get("working-set")));
        Assert.Equal(0, commands.Options(Get("working-set-strict")));
        Assert.Contains("working-set: none", writer.ToString(), StringComparison.Ordinal);
        Assert.Contains("working-set-strict: false", writer.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, commands.Options(new OptionsCommand(new OutputOptions(When.Never, When.Never, false), "what-is", "working-set", null, null, false)));
        Assert.Equal(0, commands.Options(new OptionsCommand(new OutputOptions(When.Never, When.Never, false), "what-is", "working-set-strict", null, null, false)));
        Assert.Equal(0, commands.Options(new OptionsCommand(new OutputOptions(When.Never, When.Never, false), "update", "working-set", "src/app,libs/core", null, true)));
        Assert.Equal(0, commands.Options(new OptionsCommand(new OutputOptions(When.Never, When.Never, false), "update", "working-set-strict", "true", null, false)));
        Assert.Equal(0, commands.Options(new OptionsCommand(new OutputOptions(When.Never, When.Never, false), "get", "working-set", null, null, false)));
        Assert.Equal(0, commands.Options(new OptionsCommand(new OutputOptions(When.Never, When.Never, false), "get", "working-set-strict", null, null, false)));

        var text = writer.ToString();
        Assert.Contains("\"src/app\" \"libs/core\"", text, StringComparison.Ordinal);
        Assert.Contains("working-set-strict: true", text, StringComparison.Ordinal);
    }
}

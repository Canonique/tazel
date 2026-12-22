// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Project;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>Configuration directories, the <c>current</c> alias and the output checks (Next.md §14.1.1).</summary>
public sealed class ConfigurationLayoutTests
{
    private static readonly BuildOptions Base = new() { Platform = Platform.LinuxAmd64, Mode = BuildMode.Debug };

    [Fact]
    public void TheFingerprintFollowsWhatChangesOutputsAndNothingElse()
    {
        var fingerprint = OutputLayout.ConfigurationFingerprint(Base);
        Assert.Equal(16, fingerprint.Length);
        Assert.Matches("^[0-9a-f]{16}$", fingerprint);

        // Scheduling and cache switches leave the outputs alone.
        Assert.Equal(fingerprint, OutputLayout.ConfigurationFingerprint(Base with
        {
            Jobs = 1,
            KeepGoing = true,
            CachePolicy = CachePolicy.NoCache,
        }));

        // Features are sets; options are lists, where order matters.
        Assert.Equal(
            OutputLayout.ConfigurationFingerprint(Base with { FeaturesOn = ["lto", "asan"] }),
            OutputLayout.ConfigurationFingerprint(Base with { FeaturesOn = ["asan", "lto", "asan"] }));
        Assert.NotEqual(
            OutputLayout.ConfigurationFingerprint(Base with { CompilerOptions = ["-O1", "-g"] }),
            OutputLayout.ConfigurationFingerprint(Base with { CompilerOptions = ["-g", "-O1"] }));

        var others = new[]
        {
            Base with { Platform = Platform.LinuxAarch64 },
            Base with { Mode = BuildMode.Release },
            Base with { Coverage = true },
            Base with { FeaturesOn = ["lto"] },
            Base with { FeaturesOff = ["lto"] },
            Base with { CompilerOptions = ["-g"] },
            Base with { CCompilerOptions = ["-g"] },
            Base with { CppCompilerOptions = ["-g"] },
            Base with { LinkerOptions = ["-g"] },
            Base with { ZigCompilerOptions = ["-g"] },
            // Length prefixes keep a split list apart from a joined one.
            Base with { CompilerOptions = ["-a", "-b"] },
            Base with { CompilerOptions = ["-a-b"] },
        }.Select(OutputLayout.ConfigurationFingerprint).ToList();
        Assert.Equal(others.Count, others.Distinct(StringComparer.Ordinal).Count());
        Assert.DoesNotContain(fingerprint, others);
    }

    [Fact]
    public void OutputsGoBelowTheFingerprintOfTheirPlatformAndMode()
    {
        var layout = new OutputLayout("/m", Base with { Coverage = true });
        Assert.Equal(".tazel/out/linux-amd64-debug-coverage", layout.ConfigurationsRoot);
        Assert.Equal($".tazel/out/linux-amd64-debug-coverage/{layout.Fingerprint}", layout.OutRoot);
        Assert.Equal(".tazel/out/linux-amd64-debug-coverage/current", layout.Alias);
    }

    [Fact]
    public void ActionsAndTestsLiveInTheirConfiguration()
    {
        var layout = new OutputLayout("/m", Base with { Coverage = true });
        Assert.Equal(".tazel/build/linux-amd64-debug-coverage", layout.BuildRoot);
        Assert.Equal(".tazel/build/linux-amd64-debug-coverage/actions/abc", layout.ActionDirectory("abc"));
        Assert.Equal($"{layout.OutRoot}/testlogs", layout.TestLogs);
        Assert.Equal($"{layout.OutRoot}/coverage", layout.CoverageRoot);
    }

    [Fact]
    public void TestKeysNeverShareADirectoryWhereFileNamesWould()
    {
        // The pairs that a file name made of the label confuses.
        Assert.NotEqual(OutputLayout.TestKey("//a_b:c"), OutputLayout.TestKey("//a:b_c"));
        Assert.NotEqual(OutputLayout.TestKey("//a/b:c"), OutputLayout.TestKey("//a:b/c"));
        Assert.NotEqual(OutputLayout.TestKey("@x//a:b"), OutputLayout.TestKey("//a:b"));
        Assert.Matches("^math_test-[0-9a-f]{16}$", OutputLayout.TestKey("//:math_test"));
        Assert.Matches("^pkg_sub_t.x-[0-9a-f]{16}$", OutputLayout.TestKey("//pkg/sub:t.x"));
        Assert.Equal(OutputLayout.TestKey("//a:b"), OutputLayout.TestKey("//a:b"));
    }

    [Fact]
    public void TheConfigurationsLeaveTheAliasOut()
    {
        using var module = new TemporaryModule();
        var debug = new OutputLayout(module.Root, Base);
        var release = new OutputLayout(module.Root, Base with { Mode = BuildMode.Release });
        module.Write($"{debug.OutRoot}/app", "d").Write($"{release.OutRoot}/app", "r");
        Assert.Null(ConfigurationAlias.Point(debug));

        Assert.Equal(
            new[] { debug.Full(debug.OutRoot), release.Full(release.OutRoot) }.Order(StringComparer.Ordinal),
            OutputLayout.Configurations(Path.Combine(module.Root, ".tazel")));
        Assert.Empty(OutputLayout.Configurations(Path.Combine(module.Root, "missing")));
    }

    [Fact]
    public void AnActionWithAnIdentityIsNamedByItNotByWhereItsFilesAre()
    {
        var logical = ".tazel/out/linux-amd64-debug/0123456789abcdef/_objs/app/main.c.o";
        var id = ActionStore.IdOf("//:app", ActionKind.Compile, logical);
        var action = new BuildAction
        {
            Kind = ActionKind.Compile,
            Target = "//:app",
            Description = "Compiling //:app main.c",
            Command = ["cc"],
            Directory = "/m",
            Inputs = [],
            Outputs = [$".tazel/build/linux-amd64-debug/actions/{id}/out/main.c.o"],
            Identity = logical,
        };
        Assert.Equal(id, ActionStore.IdOf(action));
        Assert.NotEqual(id, ActionStore.IdOf(new BuildAction
        {
            Kind = action.Kind,
            Target = action.Target,
            Description = action.Description,
            Command = action.Command,
            Directory = action.Directory,
            Inputs = action.Inputs,
            Outputs = action.Outputs,
        }));
    }

    private static BuildAction Action(string root, string description, IReadOnlyList<string> outputs,
        IReadOnlyList<string>? inputs = null, params BuildAction[] prerequisites)
    {
        var action = new BuildAction
        {
            Description = description,
            Command = ["cc"],
            Directory = root,
            Inputs = inputs ?? [],
            Outputs = outputs,
        };
        action.Prerequisites.AddRange(prerequisites);
        return action;
    }

    [Fact]
    public void AGraphWithoutCollisionsPasses()
    {
        using var module = new TemporaryModule();
        var layout = new OutputLayout(module.Root, Base);
        var compile = Action(module.Root, "Compiling a", [$"{layout.OutRoot}/a.o"], ["a.c"]);
        var link = Action(module.Root, "Linking app", [$"{layout.OutRoot}/app"], [$"{layout.OutRoot}/a.o"], compile);
        // The same action reached twice is one action.
        Assert.Empty(OutputChecks.Problems([link, compile, link], layout));
    }

    [Fact]
    public void TwoActionsWritingOneFileAreBothNamed()
    {
        using var module = new TemporaryModule();
        var layout = new OutputLayout(module.Root, Base);
        var first = Action(module.Root, "Compiling a", [$"{layout.OutRoot}/a.o"]);
        var second = Action(module.Root, "Compiling b", [$"{layout.OutRoot}/a.o"]);
        var problem = Assert.Single(OutputChecks.Problems([first, second], layout));
        Assert.Contains("\"Compiling a\"", problem, StringComparison.Ordinal);
        Assert.Contains("\"Compiling b\"", problem, StringComparison.Ordinal);
        Assert.Contains($"both write {layout.OutRoot}/a.o", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void OutputsThatDifferOnlyInCaseCollideOnEveryHost()
    {
        using var module = new TemporaryModule();
        var layout = new OutputLayout(module.Root, Base);
        var lower = Action(module.Root, "Linking app", [$"{layout.OutRoot}/app"]);
        var upper = Action(module.Root, "Linking App", [$"{layout.OutRoot}/App"]);
        var problem = Assert.Single(OutputChecks.Problems([lower, upper], layout));
        Assert.Contains("differ only in case", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void AnOutputInsideAnotherOutputCollides()
    {
        using var module = new TemporaryModule();
        var layout = new OutputLayout(module.Root, Base);
        var outer = Action(module.Root, "Running gen", [$"{layout.OutRoot}/gen"]);
        var inner = Action(module.Root, "Compiling x", [$"{layout.OutRoot}/GEN/x.o"]);
        var problem = Assert.Single(OutputChecks.Problems([outer, inner], layout));
        Assert.Contains($"writes {layout.OutRoot}/GEN/x.o inside {layout.OutRoot}/gen, an output of \"Running gen\"", problem,
            StringComparison.Ordinal);
    }

    [Fact]
    public void NothingIsReadOrWrittenThroughTheAlias()
    {
        using var module = new TemporaryModule();
        var layout = new OutputLayout(module.Root, Base);
        var reads = Action(module.Root, "Linking app", [$"{layout.OutRoot}/app"], [$"{layout.Alias}/a.o"]);
        var writes = Action(module.Root, "Compiling b", [$"{layout.Alias}/b.o"]);
        var problems = OutputChecks.Problems([reads, writes], layout);
        Assert.Equal(2, problems.Count);
        Assert.Contains(problems, problem => problem.Contains($"reads {layout.Alias}/a.o through current", StringComparison.Ordinal));
        Assert.Contains(problems, problem => problem.Contains($"writes {layout.Alias}/b.o through current", StringComparison.Ordinal));
    }

    [Fact]
    public void TheAliasMovesToTheLastConfigurationAndKeepsTheOthers()
    {
        using var module = new TemporaryModule();
        var first = new OutputLayout(module.Root, Base);
        var second = new OutputLayout(module.Root, Base with { FeaturesOn = ["lto"] });
        module.Write($"{first.OutRoot}/app", "first").Write($"{second.OutRoot}/app", "second");

        Assert.Null(ConfigurationAlias.Point(first));
        Assert.Equal("first", File.ReadAllText(Path.Combine(first.Full(first.Alias), "app")));
        Assert.Null(ConfigurationAlias.Point(second));
        Assert.Equal("second", File.ReadAllText(Path.Combine(first.Full(first.Alias), "app")));
        Assert.Equal("first", File.ReadAllText(first.Full($"{first.OutRoot}/app")));
        Assert.Equal(["app"], FileTree.Files(first.Full(first.ConfigurationsRoot)).Select(Path.GetFileName).Distinct());
        Assert.Equal(2, FileTree.Files(first.Full(first.ConfigurationsRoot)).Count());
        // No temporary link is left beside it.
        Assert.Equal(3, Directory.GetFileSystemEntries(first.Full(first.ConfigurationsRoot)).Length);
    }

    [Fact]
    public void ADirectoryInTheWayOfTheAliasIsLeftAlone()
    {
        using var module = new TemporaryModule();
        var layout = new OutputLayout(module.Root, Base);
        module.Write($"{layout.OutRoot}/app", "built").Write($"{layout.Alias}/mine.txt", "kept");

        var reason = ConfigurationAlias.Point(layout);

        Assert.NotNull(reason);
        Assert.Contains("not a link", reason, StringComparison.Ordinal);
        Assert.Equal("kept", File.ReadAllText(layout.Full($"{layout.Alias}/mine.txt")));
    }

    [Fact]
    public void ABuildThatWroteNothingHasNoAliasToPoint()
    {
        using var module = new TemporaryModule();
        var layout = new OutputLayout(module.Root, Base);
        Assert.Null(ConfigurationAlias.Point(layout));
        Assert.False(Directory.Exists(layout.Full(layout.ConfigurationsRoot)));
    }

    [Fact]
    public void AJunctionBufferNamesItsTargetTwice()
    {
        var buffer = ConfigurationAlias.MountPointBuffer(@"C:\m\.tazel\out\x\0123");
        Assert.Equal(0xA0000003u, BitConverter.ToUInt32(buffer, 0));
        Assert.Equal(buffer.Length - 8, BitConverter.ToUInt16(buffer, 4));
        var substituteLength = BitConverter.ToUInt16(buffer, 10);
        var printOffset = BitConverter.ToUInt16(buffer, 12);
        var printLength = BitConverter.ToUInt16(buffer, 14);
        Assert.Equal(@"\??\C:\m\.tazel\out\x\0123", System.Text.Encoding.Unicode.GetString(buffer, 16, substituteLength));
        Assert.Equal(@"C:\m\.tazel\out\x\0123", System.Text.Encoding.Unicode.GetString(buffer, 16 + printOffset, printLength));
    }

    [Fact]
    public void DeletingATreeRemovesItsAliasButNotWhatTheAliasPointsTo()
    {
        using var module = new TemporaryModule();
        var layout = new OutputLayout(module.Root, Base);
        module.Write($"{layout.OutRoot}/app", "built").Write("elsewhere/kept.txt", "kept");
        Assert.Null(ConfigurationAlias.Point(layout));
        // A second link into a directory outside the tree being deleted.
        var outside = Path.Combine(module.Root, "elsewhere");
        var stray = layout.Full($"{layout.ConfigurationsRoot}/stray");
        try
        {
            Directory.CreateSymbolicLink(stray, outside);
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException)
        {
            // Windows without the privilege for symbolic links: the junction alone is still checked.
        }

        FileTree.DeleteDirectory(layout.Full(".tazel/out"));

        Assert.False(Directory.Exists(layout.Full(".tazel/out")));
        Assert.Equal("kept", File.ReadAllText(Path.Combine(outside, "kept.txt")));
    }

    [Fact]
    public void AWalkNeitherListsNorFollowsLinks()
    {
        using var module = new TemporaryModule();
        module.Write("tree/real/a.txt", "a").Write("tree/b.log", "b");
        var linked = Path.Combine(module.Root, "tree", "linked");
        try
        {
            Directory.CreateSymbolicLink(linked, Path.Combine(module.Root, "tree", "real"));
            File.CreateSymbolicLink(Path.Combine(module.Root, "tree", "c.txt"), Path.Combine(module.Root, "tree", "b.log"));
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException)
        {
            Assert.Skip($"this host makes no symbolic links: {problem.Message}");
        }

        var tree = Path.Combine(module.Root, "tree");
        Assert.Equal(
            [Path.Combine(tree, "b.log"), Path.Combine(tree, "real", "a.txt")],
            FileTree.Files(tree).Order(StringComparer.Ordinal));
        Assert.Equal([Path.Combine(tree, "b.log")], FileTree.Files(tree, "*.log"));
        var entries = FileTree.Entries(tree).Select(entry => Path.GetRelativePath(tree, entry.FullName)).ToHashSet();
        Assert.Contains("linked", entries);
        Assert.Contains("c.txt", entries);
        Assert.DoesNotContain(Path.Combine("linked", "a.txt"), entries);
    }
}

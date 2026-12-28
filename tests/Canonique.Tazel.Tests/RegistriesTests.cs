// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Canonique.Tazel.Dsl.Custom;
using Canonique.Tazel.Dsl.Registries;
using Canonique.Tazel.Output;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class RegistriesTests
{
    [Fact]
    public void TheRegistryWithTheHighestPriorityStandsAtTheFront()
    {
        var entries = TazelRegistriesFile.Parse("""
            # A comment
            [corp]
            URI=https://tazel.example.com/index/
            Priority=50

              [mirror]   # another
            Priority = 100
            URI	=  'https://mirror.example.org/repo'  # with a comment
            Groups=com.example.*
            Groups="org.example"

            [by name]
            URI="https://trial.example.org/a"
            Priority=0

            [old]
            Enabled=false
            Priority=50
            URI=https://old.example.org
            """);

        Assert.Equal(["mirror", "corp", "portal-modules", "by name", "old"], entries.Select(entry => entry.Name));
        Assert.Equal([100, 50, 1, 0, 50], entries.Select(entry => entry.Priority));
        Assert.Equal([true, true, true, true, false], entries.Select(entry => entry.Enabled));
        Assert.Equal(["com.example.*", "org.example"], entries[0].Groups);
        Assert.Empty(entries[1].Groups);
        Assert.Equal("https://mirror.example.org/repo", entries[0].Address.AbsoluteUri);
        Assert.Equal("https://tazel.example.com/index", entries[1].Address.AbsoluteUri);
        Assert.Equal(("https://modules.tazel.net/", true), (entries[2].Address.AbsoluteUri, entries[2].IsBuiltIn));
        Assert.Equal((2, 6), (entries[1].Line, entries[0].Line));
    }

    [Theory]
    [InlineData("")]
    [InlineData("# nothing yet\n\n")]
    [InlineData("[portal-modules]")]
    [InlineData("[portal-modules]\r\nEnabled=true\rPriority=1\r\n")]
    public void TheBuiltInRegistryIsThereWithoutASection(string text)
    {
        var entry = Assert.Single(TazelRegistriesFile.Parse(text));
        Assert.Equal(("portal-modules", 1, true, true), (entry.Name, entry.Priority, entry.Enabled, entry.IsBuiltIn));
    }

    [Fact]
    public void TheBuiltInRegistryCanBeTurnedOffAndMoved()
    {
        Assert.False(Assert.Single(TazelRegistriesFile.Parse("[portal-modules]\nEnabled=false\n")).Enabled);
        // The priority of one that is off is free.
        var entries = TazelRegistriesFile.Parse("[portal-modules]\nEnabled=false\n[a]\nURI=https://a.example\nPriority=1\n");
        Assert.Equal(["a", "portal-modules"], entries.Select(entry => entry.Name));
        entries = TazelRegistriesFile.Parse("[a]\nURI=https://a.example\nPriority=1\n[portal-modules]\nPriority=9\n");
        Assert.Equal(["portal-modules", "a"], entries.Select(entry => entry.Name));
    }

    [Theory]
    [InlineData("URI=https://a.example/x#y", "no fragment")]
    [InlineData("URI=https://a.example/x #y", null)]
    [InlineData("URI=\"https://a.example/x\"#y", null)]
    [InlineData("URI='https://a.example/x'\t# \"y", null)]
    public void ANumberSignInsideAnAddressStartsNoComment(string line, string? message)
    {
        var text = $"[a]\nPriority=5\n{line}\n";
        if (message is null)
        {
            Assert.Equal("https://a.example/x", TazelRegistriesFile.Parse(text)[0].Address.AbsoluteUri);
            return;
        }

        Assert.Contains(message, Assert.Throws<CustomCommandsException>(() => TazelRegistriesFile.Parse(text)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ANameMayHaveSpacesAndAnyLetters()
    {
        var entries = TazelRegistriesFile.Parse("""
            [Title Case]
            URI=https://title.example.com
            Priority=30
            [ 日本語 ]
            URI=https://jp.example.com
            Priority=20
            [../CON]
            URI=https://win.example.com
            Priority=10
            """);

        Assert.Equal(["Title Case", "日本語", "../CON", "portal-modules"], entries.Select(entry => entry.Name));
        Assert.Equal(["TAZEL_REGISTRY_TITLE_CASE_TOKEN", null, "TAZEL_REGISTRY_CON_TOKEN"], entries.Take(3).Select(entry => entry.TokenEnvironmentVariable));
        Assert.All(entries, entry => Assert.Matches("^[0-9a-f]{64}$", entry.CacheKey));
        Assert.Equal(4, entries.Select(entry => entry.CacheKey).Distinct().Count());
    }

    private const string Custom = "[a]\nURI=https://a.example\nPriority=5\n";

    [Theory]
    [InlineData("URI=https://a.example\n", "before the first section", 1)]
    [InlineData("[a]\nhttps://a.example\n", "neither a section nor a key", 2)]
    [InlineData("[a\n", "has no ]", 1)]
    [InlineData("[a] b\n", "after the name of the section", 1)]
    [InlineData("[]\n", "has no name", 1)]
    [InlineData("[ \t]\n", "has no name", 1)]
    [InlineData("[a[b]\n", "no control characters", 1)]
    [InlineData("[a\u0001b]\n", "no control characters", 1)]
    [InlineData("[Portal-Modules]\n", "reserved", 1)]
    [InlineData(Custom + "[A]\n", "there twice, first on line 1", 4)]
    [InlineData("[a b]\nURI=https://a.example\nPriority=5\n[a-b]\n", "TAZEL_REGISTRY_A_B_TOKEN", 4)]
    [InlineData("[a]\nPriority=5\n", "has no URI", 1)]
    [InlineData("[a]\nURI=https://a.example\n", "has no Priority", 1)]
    [InlineData("[a]\nuri=https://a.example\n", "no key 'uri'", 2)]
    [InlineData("[a]\nAddress=https://a.example\n", "no key 'Address'", 2)]
    [InlineData(Custom + "Priority=6\n", "given twice, first on line 3", 4)]
    [InlineData("[a]\nURI=\n", "URI has no value", 2)]
    [InlineData("[a]\nURI= # none\n", "URI has no value", 2)]
    [InlineData("[a]\nURI=\"\"\n", "URI has no value", 2)]
    [InlineData("[a]\nURI=#x\n", "URI has no value", 2)]
    [InlineData("[Portal Modules]\nURI=https://a.example\nPriority=5\n", "the built-in portal-modules would take their token", 1)]
    [InlineData("[a]\nURI=\"https://a.example\n", "no closing \"", 2)]
    [InlineData("[a]\nURI='https://a.example' x\n", "after the value of URI", 2)]
    [InlineData("[a]\nURI=https://a.example\nPriority=101\n", "from 0 to 100", 3)]
    [InlineData("[a]\nURI=https://a.example\nPriority=-1\n", "from 0 to 100", 3)]
    [InlineData("[a]\nURI=https://a.example\nPriority=first\n", "from 0 to 100", 3)]
    [InlineData(Custom + "[b]\nURI=https://b.example\nPriority=5\n", "a has the priority 5 already", 6)]
    [InlineData("[a]\nURI=https://a.example\nPriority=1\n", "which portal-modules has already", 1)]
    [InlineData(Custom + "Enabled=True\n", "true or false", 4)]
    [InlineData(Custom + "Groups=Com.Example\n", "is no group", 4)]
    [InlineData(Custom + "Groups=*\n", "is no group", 4)]
    [InlineData(Custom + "Groups=com.*.example\n", "is no group", 4)]
    [InlineData(Custom + "Groups=com.a\nGroups=com.a\n", "belongs to a already, on line 4", 5)]
    [InlineData("[a]\nURI=https://a.example\nPriority=0\nGroups=com.a\n", "groups and the priority 0", 4)]
    [InlineData("[portal-modules]\nURI=https://a.example\n", "is built in", 2)]
    [InlineData("[a]\nPriority=5\nURI=modules\n", "is no address", 3)]
    [InlineData("[a]\nPriority=5\nURI=http://a.example\n", "cannot be at http://", 3)]
    [InlineData("[a]\nPriority=5\nURI=tazel://a.example\n", "cannot be at tazel://", 3)]
    [InlineData("[a]\nPriority=5\nURI=tazels://a.example\n", "cannot be at tazels://", 3)]
    [InlineData("[a]\nPriority=5\nURI=tazel+https://a.example\n", "cannot be at tazel+https://", 3)]
    [InlineData("[a]\nPriority=5\nURI=https://a.example?x=1\n", "no query", 3)]
    [InlineData("[a]\nPriority=5\nURI=https://user:pass@a.example\n", "no user and no password", 3)]
    public void WhatIsWrongIsNamedWithItsLine(string text, string message, int line)
    {
        var problem = Assert.Throws<CustomCommandsException>(() => TazelRegistriesFile.Parse(text)).Diagnostic;
        Assert.NotNull(problem);
        Assert.Equal((ErrorCodes.RegistriesInvalid, line), (problem.Code, problem.Line));
        Assert.Contains(message, problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ADirectoryIsNamedByItsWholePathOrFromTheFile()
    {
        var root = OperatingSystem.IsWindows() ? "C:/" : "/";
        var file = Path.GetFullPath(root + "home/user/module/tazel_registries.txt");
        var entries = TazelRegistriesFile.Parse($"""
            [whole]
            URI=file:///{root.TrimStart('/')}srv/my%20registry%23/
            Priority=9
            [beside]
            URI=../registry
            Priority=8
            [below]
            URI="./a b/c#d/"
            Priority=7
            """, file);

        Assert.Equal([root + "srv/my registry#", root + "home/user/registry", root + "home/user/module/a b/c#d"],
            entries.Take(3).Select(entry => entry.Address.LocalPath.Replace('\\', '/')));
        Assert.All(entries.Take(3), entry => Assert.True(entry.Address.IsFile));
        Assert.Equal([false, true, true, false], entries.Select(entry => entry.IsRelative));
        Assert.Equal(4, entries.Select(entry => entry.CacheKey).Distinct().Count());
    }

    [Theory]
    [InlineData("file://server/share", "names a host")]
    [InlineData("file:////server/share", "names a host")]
    [InlineData("file://localhost/srv/registry", "names a host")]
    [InlineData("file:///srv/registry?x=1", "is no directory of this machine")]
    [InlineData("/srv/registry", "is no address")]
    [InlineData("registry", "is no address")]
    [InlineData("..\\registry", "is no address")]
    public void AnAddressThatIsNoDirectoryOfThisMachineIsRefused(string address, string message)
    {
        var error = Assert.Throws<CustomCommandsException>(() => TazelRegistriesFile.Parse($"[a]\nPriority=5\nURI={address}\n"));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ANameThatIsTooLongIsRefused()
    {
        var error = Assert.Throws<CustomCommandsException>(() => TazelRegistriesFile.Parse($"[{new string('a', TazelRegistriesFile.MaxNameLength + 1)}]"));
        Assert.Contains("at most 128", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AFileOfTheOldSyntaxIsShownInTheNewOne()
    {
        var problem = Assert.Throws<CustomCommandsException>(() => TazelRegistriesFile.Parse("""
            # Ours
            <# 4. nobody
              "https://nobody.example.com" #>
            3. portal-modules
            1. "Title Case"   # first
              "tazel+https://title.example.com"
            2. corp
              'https://corp.example.com'
            """)).Diagnostic;

        Assert.NotNull(problem);
        Assert.Equal(4, problem.Line);
        var written = problem.Help![problem.Help!.IndexOf('[', StringComparison.Ordinal)..];
        Assert.Equal("[Title Case]\nURI=https://title.example.com\nPriority=100\n\n[corp]\nURI=https://corp.example.com\nPriority=90", written);
        Assert.Equal(["Title Case", "corp", "portal-modules"], TazelRegistriesFile.Parse(written).Select(entry => entry.Name));
    }

    [Theory]
    [InlineData("1. portal-modules\n2. corp\n  \"https://c.example\"\n", "portal-modules", "corp")]
    [InlineData("1. corp\n  \"https://c.example\"\n", "corp", "portal-modules")]
    [InlineData("99999999999. late\n  \"https://l.example\"\n1. corp\n  \"https://c.example\"\n2. portal-modules\n", "corp", "portal-modules", "late")]
    public void WhatIsShownForAnOldFileMeansTheSame(string text, params string[] order)
    {
        var help = Assert.Throws<CustomCommandsException>(() => TazelRegistriesFile.Parse(text)).Diagnostic!.Help!;
        var entries = TazelRegistriesFile.Parse(help[help.IndexOf('[', StringComparison.Ordinal)..]);
        Assert.Equal(order, entries.Select(entry => entry.Name));
        Assert.Equal(text.Contains("portal", StringComparison.Ordinal), entries.Single(entry => entry.IsBuiltIn).Enabled);
    }

    [Fact]
    public void LoadFallsBackToBuiltInDefaultWhenNoFileExists()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"tazel-reg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var resolved = TazelRegistriesFile.Load(dir);
            Assert.Null(resolved.Source);
            Assert.Single(resolved.Entries);
            Assert.Equal("portal-modules", resolved.Entries[0].Name);
            Assert.NotNull(resolved.FindByName("portal-modules"));
            Assert.Null(resolved.FindByName("missing"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task LogRegistriesPrintsSortedSanitizedEntries()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"tazel-log-reg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "MODULE.csx"), """
                module = Module.Define(new() { Group = "com.example", Name = "demo", Version = "0.1.0" });
                """, TestContext.Current.CancellationToken);
            var drive = OperatingSystem.IsWindows() ? "C:/" : "";
            await File.WriteAllTextAsync(Path.Combine(dir, "tazel_registries.txt"), $"""
                [corp]
                URI=https://tazel.example.com/reg
                Priority=100
                Groups=com.example.*
                [trial]
                URI=https://trial.example.com
                Priority=0
                [beside]
                URI=../registry
                Priority=3
                [here]
                URI=file:///{drive}srv/registry
                Priority=2
                [portal-modules]
                Enabled=false
                """, TestContext.Current.CancellationToken);

            using var output = new StringWriter();
            var status = await Program.RunAsync(["--color", "never", "log", "registries"], dir, output, TestContext.Current.CancellationToken);

            Assert.Equal(0, status);
            var text = output.ToString();
            var beside = Path.Combine(Path.GetDirectoryName(dir)!, "registry");
            var here = Path.GetFullPath($"/{drive}srv/registry".Replace("/C:", "C:", StringComparison.Ordinal));
            Assert.Contains($"""
                corp  https://tazel.example.com/reg  priority 100
                  com.example.* from here alone
                beside  {beside}  priority 3
                here  {here}  priority 2
                  this path is on this computer only; a path from the module, such as ../registry, is right on others too
                trial  https://trial.example.com  only by name
                portal-modules (built-in)  https://modules.tazel.net  off
                """, text.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}

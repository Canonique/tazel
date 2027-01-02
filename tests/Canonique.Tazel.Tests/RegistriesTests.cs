// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Dsl.Custom;
using Canonique.Tazel.Dsl.Registries;
using Canonique.Tazel.Output;
using Canonique.Tazel.Portal;
using Canonique.Tazel.Project;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class RegistriesTests
{
    private const string Custom = "[a]\nMirror=https://a.example\nPriority=5\n";

    [Fact]
    public void TheRegistryWithTheHighestPriorityStandsAtTheFront()
    {
        var entries = TazelRegistriesFile.Parse("""
            # A comment
            [corp]
            Mirror=https://tazel.example.com/index/
            Doc="Internal company registry"
            Priority=50

              [mirror]   # another
            Priority = 100
            Mirror	=  'https://mirror.example.org/repo'  # with a comment
            Groups=com.example.*
            Groups="org.example"

            [by name]
            Mirror="https://trial.example.org/a"
            Priority=0

            [old]
            Enabled=False
            Priority=50
            Mirror=https://old.example.org
            """);

        Assert.Equal(["mirror", "corp", "portal-registry", "by name", "old"], entries.Select(entry => entry.Name));
        Assert.Equal([100, 50, 1, 0, 50], entries.Select(entry => entry.Priority));
        Assert.Equal([true, true, true, true, false], entries.Select(entry => entry.Enabled));
        Assert.Equal(["com.example.*", "org.example"], entries[0].Groups);
        Assert.Empty(entries[1].Groups);
        Assert.Equal("Internal company registry", entries[1].Doc);
        Assert.Equal(TazelRegistriesFile.PortalRegistryDoc, entries[2].Doc);
        Assert.Equal("https://mirror.example.org/repo", entries[0].Address.AbsoluteUri);
        Assert.Equal("https://tazel.example.com/index", entries[1].Address.AbsoluteUri);
        Assert.Equal(("https://registry.tazel.net/", true), (entries[2].Address.AbsoluteUri, entries[2].IsBuiltIn));
        Assert.Equal((2, 7), (entries[1].Line, entries[0].Line));
    }

    [Theory]
    [InlineData("")]
    [InlineData("# nothing yet\n\n")]
    [InlineData("[portal-registry]")]
    [InlineData("[portal-registry]\r\nEnabled=True\rPriority=1\r\n")]
    public void TheBuiltInRegistryIsThereWithoutASection(string text)
    {
        var entry = Assert.Single(TazelRegistriesFile.Parse(text));
        Assert.Equal(("portal-registry", 1, true, true), (entry.Name, entry.Priority, entry.Enabled, entry.IsBuiltIn));
        Assert.Equal(TazelRegistriesFile.PortalRegistryDoc, entry.Doc);
    }

    [Fact]
    public void TheBuiltInRegistryCanBeTurnedOffAndMoved()
    {
        Assert.False(Assert.Single(TazelRegistriesFile.Parse("[portal-registry]\nEnabled=False\n")).Enabled);
        var entries = TazelRegistriesFile.Parse("[portal-registry]\nEnabled=False\n[a]\nMirror=https://a.example\nPriority=1\n");
        Assert.Equal(["a", "portal-registry"], entries.Select(entry => entry.Name));
        entries = TazelRegistriesFile.Parse("[a]\nMirror=https://a.example\nPriority=1\n[portal-registry]\nPriority=9\n");
        Assert.Equal(["portal-registry", "a"], entries.Select(entry => entry.Name));
    }

    [Theory]
    [InlineData("Mirror=https://a.example/x#y", "no fragment")]
    [InlineData("Mirror=https://a.example/x #y", null)]
    [InlineData("Mirror=\"https://a.example/x\"#y", null)]
    [InlineData("Mirror='https://a.example/x'\t# \"y", null)]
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
            Mirror=https://title.example.com
            Priority=30
            [ 日本語 ]
            Mirror=https://jp.example.com
            Priority=20
            [../CON]
            Mirror=https://win.example.com
            Priority=10
            """);

        Assert.Equal(["Title Case", "日本語", "../CON", "portal-registry"], entries.Select(entry => entry.Name));
        Assert.Equal(["TAZEL_REGISTRY_TITLE_CASE_TOKEN", null, "TAZEL_REGISTRY_CON_TOKEN"], entries.Take(3).Select(entry => entry.TokenEnvironmentVariable));
        Assert.All(entries, entry => Assert.Matches("^[0-9a-f]{64}$", entry.CacheKey));
        Assert.Equal(4, entries.Select(entry => entry.CacheKey).Distinct().Count());
    }

    [Theory]
    [InlineData("Mirror=https://a.example\n", "before the first section", 1)]
    [InlineData("[a]\nhttps://a.example\n", "neither a section header nor Key=Value", 2)]
    [InlineData("[a\n", "no closing ]", 1)]
    [InlineData("[a] b\n", "after section header", 1)]
    [InlineData("[]\n", "has no name", 1)]
    [InlineData("[ \t]\n", "has no name", 1)]
    [InlineData("[a[b]\n", "control characters", 1)]
    [InlineData("[a=b]\n", "control characters", 1)]
    [InlineData("[a\u0001b]\n", "control characters", 1)]
    [InlineData("[Portal-Registry]\n", "reserved", 1)]
    [InlineData("[portal-modules]\n", "renamed to 'portal-registry'", 1)]
    [InlineData(Custom + "[A]\n", "appears more than once, first on line 1", 4)]
    [InlineData("[a b]\nMirror=https://a.example\nPriority=5\n[a-b]\nMirror=https://b.example\nPriority=6\n", "TAZEL_REGISTRY_A_B_TOKEN", 4)]
    [InlineData("[a]\nPriority=5\n", "neither Mirror nor MirrorList", 1)]
    [InlineData("[a]\nMirror=https://a.example\nMirrorList=registries/a.list\nPriority=5\n", "both Mirror and MirrorList", 3)]
    [InlineData("[a]\nMirror=https://a.example\nMirror=https://b.example\nPriority=5\n", "given twice, first on line 2", 3)]
    [InlineData("[a]\nMirror=https://a.example\n", "has no Priority", 1)]
    [InlineData("[a]\nURI=https://a.example\nPriority=5\n", "replaced by Mirror= or MirrorList=", 2)]
    [InlineData("[a]\nmirror=https://a.example\nPriority=5\n", "no key 'mirror'", 2)]
    [InlineData("[a]\nAddress=https://a.example\nPriority=5\n", "no key 'Address'", 2)]
    [InlineData(Custom + "Priority=6\n", "given twice, first on line 3", 4)]
    [InlineData("[a]\nMirror=\n", "Mirror has no value", 2)]
    [InlineData("[a]\nMirror= # none\n", "Mirror has no value", 2)]
    [InlineData("[a]\nMirror=\"\"\n", "empty value", 2)]
    [InlineData("[a]\nMirror=#x\n", "Mirror has no value", 2)]
    [InlineData("[Portal Registry]\nMirror=https://a.example\nPriority=5\n", "the built-in portal-registry would take their token", 1)]
    [InlineData("[a]\nMirror=\"https://a.example\n", "no closing \"", 2)]
    [InlineData("[a]\nMirror='https://a.example' x\n", "after the value of Mirror", 2)]
    [InlineData("[a]\nMirror=https://a.example\nPriority=101\n", "from 0 to 100", 3)]
    [InlineData("[a]\nMirror=https://a.example\nPriority=-1\n", "from 0 to 100", 3)]
    [InlineData("[a]\nMirror=https://a.example\nPriority=first\n", "from 0 to 100", 3)]
    [InlineData(Custom + "[b]\nMirror=https://b.example\nPriority=5\n", "a has the priority 5 already", 6)]
    [InlineData("[a]\nMirror=https://a.example\nPriority=1\n", "which portal-registry has already", 1)]
    [InlineData(Custom + "Enabled=true\n", "True or False", 4)]
    [InlineData(Custom + "Enabled=false\n", "True or False", 4)]
    [InlineData(Custom + "Doc=\"bad\u0007bell\"\n", "control characters", 4)]
    [InlineData(Custom + "Groups=Com.Example\n", "is no group", 4)]
    [InlineData(Custom + "Groups=*\n", "is no group", 4)]
    [InlineData(Custom + "Groups=com.*.example\n", "is no group", 4)]
    [InlineData(Custom + "Groups=com.a\nGroups=com.a\n", "belongs to a already, on line 4", 5)]
    [InlineData("[a]\nMirror=https://a.example\nPriority=0\nGroups=com.a\n", "groups and the priority 0", 4)]
    [InlineData("[portal-registry]\nMirror=https://a.example\n", "is built in", 2)]
    [InlineData("[portal-registry]\nMirrorList=registries/a.list\n", "is built in", 2)]
    [InlineData("[a]\nPriority=5\nMirrorList=https://a.example/list\n", "local file path, not a URL", 3)]
    [InlineData("[a]\nPriority=5\nMirror=modules\n", "is no address", 3)]
    [InlineData("[a]\nPriority=5\nMirror=http://a.example\n", "cannot be at http://", 3)]
    [InlineData("[a]\nPriority=5\nMirror=tazel://a.example\n", "cannot be at tazel://", 3)]
    [InlineData("[a]\nPriority=5\nMirror=tazels://a.example\n", "cannot be at tazels://", 3)]
    [InlineData("[a]\nPriority=5\nMirror=tazel+https://a.example\n", "cannot be at tazel+https://", 3)]
    [InlineData("[a]\nPriority=5\nMirror=https://a.example?x=1\n", "no query", 3)]
    [InlineData("[a]\nPriority=5\nMirror=https://user:pass@a.example\n", "no user and no password", 3)]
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
            Mirror=file:///{root.TrimStart('/')}srv/my%20registry%23/
            Priority=9
            [beside]
            Mirror=../registry
            Priority=8
            [below]
            Mirror="./a b/c#d/"
            Priority=7
            [bare-rel]
            Mirror=registries/local
            Priority=6
            """, file);

        Assert.Equal(
            [root + "srv/my registry#", root + "home/user/registry", root + "home/user/module/a b/c#d", root + "home/user/module/registries/local"],
            entries.Take(4).Select(entry => entry.Address.LocalPath.Replace('\\', '/')));
        Assert.All(entries.Take(4), entry => Assert.True(entry.Address.IsFile));
        Assert.Equal([false, true, true, true, false], entries.Select(entry => entry.IsRelative));
        Assert.Equal(5, entries.Select(entry => entry.CacheKey).Distinct().Count());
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
        var error = Assert.Throws<CustomCommandsException>(() => TazelRegistriesFile.Parse($"[a]\nPriority=5\nMirror={address}\n"));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MirrorListParsesFifoCommentsRejectsInlineCommentsAndComputesOrderIndependentCacheKey()
    {
        var dir = Directory.CreateTempSubdirectory("tazel-mlist-").FullName;
        try
        {
            var listDir = Directory.CreateDirectory(Path.Combine(dir, "registries")).FullName;
            var listPath = Path.Combine(listDir, "ours.list");
            File.WriteAllText(listPath, """
                # Primary EU mirror
                ; Semicolon comment also allowed at line start
                https://eu.registry.example.com/

                https://us.registry.example.com
                ../local-mirror
                """);

            var regFile = Path.Combine(dir, "tazel_registries.txt");
            var a = TazelRegistriesFile.Parse("[ours]\nPriority=50\nMirrorList=registries/ours.list\n", regFile);
            var b = TazelRegistriesFile.Parse("[ours]\nPriority=50\nMirrorList=./registries/ours.list\n", regFile);

            Assert.Equal(3, a[0].Mirrors.Count);
            Assert.Equal("https://eu.registry.example.com/", a[0].Mirrors[0].AbsoluteUri);
            Assert.Equal("https://us.registry.example.com/", a[0].Mirrors[1].AbsoluteUri);
            Assert.True(a[0].Mirrors[2].IsFile);
            Assert.Equal(a[0].CacheKey, b[0].CacheKey);

            // CacheKey hashes canonical sorted mirror set: same mirrors in different order produce identical key,
            // changing any mirror changes the key (so tokens never leak to a new server).
            var reversedKey = TazelRegistriesFile.CacheKeyFor("ours", [.. a[0].Mirrors.Reverse()]);
            var changedKey = TazelRegistriesFile.CacheKeyFor("ours", [new Uri("https://evil.example.com")]);
            Assert.Equal(a[0].CacheKey, reversedKey);
            Assert.NotEqual(a[0].CacheKey, changedKey);

            // Inline comment in mirror list is an error naming file and line.
            var inlineErr = Assert.Throws<CustomCommandsException>(() =>
                MirrorListParser.Parse("https://eu.registry.example.com # not a comment\n", listPath));
            Assert.Equal(1, inlineErr.Diagnostic!.Line);
            Assert.Contains("unexpected text after mirror address", inlineErr.Message, StringComparison.Ordinal);

            // Empty mirror list is an error.
            Assert.Throws<CustomCommandsException>(() => MirrorListParser.Parse("# comments only\n; none\n", listPath));

            // Missing mirror list file is an error.
            Assert.Throws<CustomCommandsException>(() =>
                TazelRegistriesFile.Parse("[ours]\nPriority=50\nMirrorList=registries/missing.list\n", regFile));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task MirrorListRegistryFilesFallsBackFifoButNeverOnAuthFailure()
    {
        var ct = TestContext.Current.CancellationToken;
        var savedBackoff = HttpRegistryFiles.Backoff;
        HttpRegistryFiles.Backoff = [TimeSpan.Zero, TimeSpan.Zero];
        try
        {
            var m1Calls = 0;
            var m2Calls = 0;
            using var h1 = new StubHandler(_ => { m1Calls++; return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable); });
            using var h2 = new StubHandler(_ => { m2Calls++; return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("payload") }; });
            using var files = new MirrorListRegistryFiles([
                new HttpRegistryFiles("ours", new Uri("https://m1.example"), h1),
                new HttpRegistryFiles("ours", new Uri("https://m2.example"), h2),
            ]);

            Assert.False(files.AreLocal);
            var answer = await files.ReadAsync("com.example/a/index.json", null, ct);
            Assert.Equal("payload", Encoding.UTF8.GetString(answer.Bytes!));
            Assert.True(m1Calls >= 1);
            Assert.Equal(1, m2Calls);

            // 404 on mirror 1 still asks mirror 2; absent only when ALL mirrors return 404.
            using var h404 = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
            using var hHit = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("hit") });
            using var fallbackOn404 = new MirrorListRegistryFiles([
                new HttpRegistryFiles("ours", new Uri("https://m1.example"), h404),
                new HttpRegistryFiles("ours", new Uri("https://m2.example"), hHit),
            ]);
            Assert.Equal("hit", Encoding.UTF8.GetString((await fallbackOn404.ReadAsync("p", null, ct)).Bytes!));

            using var all404 = new MirrorListRegistryFiles([
                new HttpRegistryFiles("ours", new Uri("https://m1.example"), h404),
                new HttpRegistryFiles("ours", new Uri("https://m2.example"), h404),
            ]);
            Assert.Null((await all404.ReadAsync("p", null, ct)).Bytes);

            // 401/403 on mirror 1 NEVER falls through to mirror 2.
            using var h401 = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
            var hit2 = false;
            using var hNever = new StubHandler(_ => { hit2 = true; return new HttpResponseMessage(HttpStatusCode.OK); });
            using var authFail = new MirrorListRegistryFiles([
                new HttpRegistryFiles("ours", new Uri("https://m1.example"), h401),
                new HttpRegistryFiles("ours", new Uri("https://m2.example"), hNever),
            ]);
            await Assert.ThrowsAsync<ProjectException>(() => authFail.ReadAsync("p", null, ct));
            Assert.False(hit2);
        }
        finally
        {
            HttpRegistryFiles.Backoff = savedBackoff;
        }
    }

    [Fact]
    public async Task RegistriesCliManagesRegistriesAndMirrorListsAtomically()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("tazel-regcli-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "MODULE.csx"), """
                module = Module.Define(new() { Group = "com.example", Name = "demo", Version = "0.1.0" });
                """, ct);

            // mirrorlist new & validate
            var (rc, _) = await RunCliAsync(dir, ["registries", "mirrorlist", "new", "registries/ours.list", "--mirrors=https://eu.example.com,https://us.example.com"], ct);
            Assert.Equal(0, rc);
            (rc, _) = await RunCliAsync(dir, ["registries", "mirrorlist", "validate", "registries/ours.list"], ct);
            Assert.Equal(0, rc);

            // new registry with comment preservation check
            (rc, _) = await RunCliAsync(dir, ["registries", "new", "ours", "--properties=Priority=50,Mirror=https://single.example.com,Doc=Team registry,Groups=com.example.*"], ct);
            Assert.Equal(0, rc);

            // atomic edit: -Mirror,+MirrorList=registries/ours.list,+Groups=org.example.*
            (rc, _) = await RunCliAsync(dir, ["registries", "edit", "ours", "--properties=Priority=80,-Mirror,+MirrorList=registries/ours.list,+Groups=org.example.*"], ct);
            Assert.Equal(0, rc);

            // validate default and explicit file
            (rc, var outValidate) = await RunCliAsync(dir, ["registries", "validate"], ct);
            Assert.Equal(0, rc);
            Assert.Contains("is valid", outValidate, StringComparison.Ordinal);
            (rc, _) = await RunCliAsync(dir, ["registries", "validate", "tazel_registries.txt"], ct);
            Assert.Equal(0, rc);

            // what-is property, table, and built-in portal-registry
            (rc, var outProp) = await RunCliAsync(dir, ["registries", "what-is", "MirrorList"], ct);
            Assert.Equal(0, rc);
            Assert.Contains("FIFO", outProp, StringComparison.Ordinal);
            (rc, var outTable) = await RunCliAsync(dir, ["registries", "what-is", "ours"], ct);
            Assert.Equal(0, rc);
            Assert.Contains("Team registry", outTable, StringComparison.Ordinal);
            Assert.Contains("https://eu.example.com", outTable, StringComparison.Ordinal);
            (rc, var outPortal) = await RunCliAsync(dir, ["registries", "what-is", "portal-registry"], ct);
            Assert.Equal(0, rc);
            Assert.Contains(TazelRegistriesFile.PortalRegistryDoc, outPortal, StringComparison.Ordinal);

            // invalid edit leaves file untouched
            var beforeBadEdit = await File.ReadAllTextAsync(Path.Combine(dir, "tazel_registries.txt"), ct);
            (rc, _) = await RunCliAsync(dir, ["registries", "edit", "ours", "--properties=Priority=999"], ct);
            Assert.Equal(1, rc);
            Assert.Equal(beforeBadEdit, await File.ReadAllTextAsync(Path.Combine(dir, "tazel_registries.txt"), ct));

            // rename & delete
            (rc, var outRename) = await RunCliAsync(dir, ["registries", "rename", "ours", "team"], ct);
            Assert.Equal(0, rc);
            Assert.Contains("MODULE.csx", outRename, StringComparison.Ordinal);
            (rc, _) = await RunCliAsync(dir, ["registries", "delete", "team"], ct);
            Assert.Equal(0, rc);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task RegistriesCliErrorAndEdgeBranchesWork()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("tazel-regerr-").FullName;
        try
        {
            // Missing files before any registries file exists.
            Assert.Equal(1, (await RunCliAsync(dir, ["registries", "validate"], ct)).Status);
            Assert.Equal(1, (await RunCliAsync(dir, ["registries", "rename", "a", "b"], ct)).Status);
            Assert.Equal(1, (await RunCliAsync(dir, ["registries", "delete", "a"], ct)).Status);
            Assert.Equal(1, (await RunCliAsync(dir, ["registries", "mirrorlist", "validate", "missing.list"], ct)).Status);
            Assert.Equal(1, (await RunCliAsync(dir, ["registries", "what-is", "nonexistent"], ct)).Status);

            // Create a registry whose name collides with a property ("Doc") -> what-is prints both.
            Assert.Equal(0, (await RunCliAsync(dir, ["registries", "new", "Doc", "--properties=Priority=40,Mirror=https://doc.example.com,Doc=Custom doc,Groups=com.a,Groups=com.b"], ct)).Status);
            var (rc, bothOut) = await RunCliAsync(dir, ["registries", "what-is", "Doc"], ct);
            Assert.Equal(0, rc);
            Assert.Contains("human-readable", bothOut, StringComparison.Ordinal);
            Assert.Contains("Custom doc", bothOut, StringComparison.Ordinal);

            // Duplicate new, missing edit/rename/delete, edit portal-registry, +Doc / -Doc / -Groups=val, invalid property syntax.
            Assert.Equal(1, (await RunCliAsync(dir, ["registries", "new", "Doc", "--properties=Priority=41,Mirror=https://dup.example.com"], ct)).Status);
            Assert.Equal(1, (await RunCliAsync(dir, ["registries", "edit", "missing", "--properties=Priority=42"], ct)).Status);
            Assert.Equal(1, (await RunCliAsync(dir, ["registries", "rename", "missing", "x"], ct)).Status);
            Assert.Equal(1, (await RunCliAsync(dir, ["registries", "delete", "missing"], ct)).Status);
            Assert.Equal(0, (await RunCliAsync(dir, ["registries", "edit", "portal-registry", "--properties=Enabled=False"], ct)).Status);
            Assert.Equal(0, (await RunCliAsync(dir, ["registries", "edit", "Doc", "--properties=+Doc=Revised,-Groups=com.b"], ct)).Status);
            Assert.Equal(0, (await RunCliAsync(dir, ["registries", "edit", "Doc", "--properties=-Doc"], ct)).Status);
            Assert.Equal(1, (await RunCliAsync(dir, ["registries", "edit", "Doc", "--properties=NoEquals"], ct)).Status);

            // mirrorlist new existing file & invalid URL.
            Assert.Equal(0, (await RunCliAsync(dir, ["registries", "mirrorlist", "new", "m.list", "--mirrors=https://m1.example.com"], ct)).Status);
            Assert.Equal(1, (await RunCliAsync(dir, ["registries", "mirrorlist", "new", "m.list", "--mirrors=https://m2.example.com"], ct)).Status);
            Assert.Equal(1, (await RunCliAsync(dir, ["registries", "mirrorlist", "new", "bad.list", "--mirrors=http://insecure.example.com"], ct)).Status);

            // CommandLine validation errors for tazel registries.
            Assert.Throws<CommandLineException>(() => CommandLine.Parse(["registries", "mirrorlist", "validate", "m.list", "--user"]));
            Assert.Throws<CommandLineException>(() => CommandLine.Parse(["registries", "mirrorlist", "new", "m.list"]));
            Assert.Throws<CommandLineException>(() => CommandLine.Parse(["registries", "mirrorlist", "unknown"]));
            Assert.Throws<CommandLineException>(() => CommandLine.Parse(["registries", "validate", "--mirrors=https://a.example"]));
            Assert.Throws<CommandLineException>(() => CommandLine.Parse(["registries", "validate", "--properties=Priority=5"]));
            Assert.Throws<CommandLineException>(() => CommandLine.Parse(["registries", "validate", "f.txt", "--user"]));
            Assert.Throws<CommandLineException>(() => CommandLine.Parse(["registries", "new", "a"]));
            Assert.Throws<CommandLineException>(() => CommandLine.Parse(["registries", "edit", "a"]));
            var near = Assert.Throws<CommandLineException>(() => CommandLine.Parse(["registries", "validat"]));
            Assert.Contains("did you mean validate?", near.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task MirrorListCopyAsyncAndLocalFallbackWork()
    {
        var ct = TestContext.Current.CancellationToken;
        var savedBackoff = HttpRegistryFiles.Backoff;
        HttpRegistryFiles.Backoff = [TimeSpan.Zero, TimeSpan.Zero];
        var dir = Directory.CreateTempSubdirectory("tazel-mlcopy-").FullName;
        try
        {
            // Local mirrors: AreLocal is true, missing dir on mirror 1 falls through to mirror 2.
            var dir2 = Directory.CreateDirectory(Path.Combine(dir, "reg2")).FullName;
            Directory.CreateDirectory(Path.Combine(dir2, "com.example", "a"));
            await File.WriteAllTextAsync(Path.Combine(dir2, "com.example", "a", "data.bin"), "local-ok", ct);
            using var localList = new MirrorListRegistryFiles([
                new DirectoryRegistryFiles("local", Path.Combine(dir, "missing-reg1")),
                new DirectoryRegistryFiles("local", dir2),
            ]);
            Assert.True(localList.AreLocal);
            Assert.Contains("missing-reg1", localList.Show("com.example/a/data.bin"), StringComparison.Ordinal);
            var localCopy = Path.Combine(dir, "out-local.bin");
            await localList.CopyAsync("com.example/a/data.bin", localCopy, 1024, ct);
            Assert.Equal("local-ok", await File.ReadAllTextAsync(localCopy, ct));

            // HTTP CopyAsync: 404/503 on mirror 1 falls back to mirror 2; 401 never falls back; all-fail throws.
            using var h503 = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            using var h404 = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
            using var h401 = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
            using var hOk = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("http-ok") });

            using var copyFallback = new MirrorListRegistryFiles([
                new HttpRegistryFiles("ours", new Uri("https://m1.example"), h503),
                new HttpRegistryFiles("ours", new Uri("https://m2.example"), hOk),
            ]);
            var httpCopy = Path.Combine(dir, "out-http.bin");
            await copyFallback.CopyAsync("a.tazel.tar.xz", httpCopy, 1024, ct);
            Assert.Equal("http-ok", await File.ReadAllTextAsync(httpCopy, ct));

            using var copyAuthFail = new MirrorListRegistryFiles([
                new HttpRegistryFiles("ours", new Uri("https://m1.example"), h401),
                new HttpRegistryFiles("ours", new Uri("https://m2.example"), hOk),
            ]);
            await Assert.ThrowsAsync<ProjectException>(() => copyAuthFail.CopyAsync("a.tazel.tar.xz", httpCopy, 1024, ct));

            using var read503Then404 = new MirrorListRegistryFiles([
                new HttpRegistryFiles("ours", new Uri("https://m1.example"), h503),
                new HttpRegistryFiles("ours", new Uri("https://m2.example"), h404),
            ]);
            await Assert.ThrowsAsync<ProjectException>(() => read503Then404.ReadAsync("p", null, ct));
            await Assert.ThrowsAsync<ProjectException>(() => read503Then404.CopyAsync("a.tazel.tar.xz", httpCopy, 1024, ct));
        }
        finally
        {
            HttpRegistryFiles.Backoff = savedBackoff;
            Directory.Delete(dir, recursive: true);
        }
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
        Assert.Equal("[Title Case]\nMirror=https://title.example.com\nPriority=100\n\n[corp]\nMirror=https://corp.example.com\nPriority=90", written);
        Assert.Equal(["Title Case", "corp", "portal-registry"], TazelRegistriesFile.Parse(written).Select(entry => entry.Name));
    }

    [Theory]
    [InlineData("7. ", ' ', "")]
    [InlineData("7. ", '\f', "x\"")]
    [InlineData("7. a", ' ', "'")]
    public void ALongRunOfSpacesIsReadInTime(string before, char space, string after)
    {
        // The fuzzer found 600 of them, which took more than a second.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Throws<CustomCommandsException>(() => TazelRegistriesFile.Parse($"{before}{new string(space, 5000)}{after}\n"));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), watch.Elapsed.ToString());
    }

    [Theory]
    [InlineData("1. portal-modules\n2. corp\n  \"https://c.example\"\n", "portal-registry", "corp")]
    [InlineData("1. corp\n  \"https://c.example\"\n", "corp", "portal-registry")]
    [InlineData("99999999999. late\n  \"https://l.example\"\n1. corp\n  \"https://c.example\"\n2. portal-modules\n", "corp", "portal-registry", "late")]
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
            Assert.Equal("portal-registry", resolved.Entries[0].Name);
            Assert.NotNull(resolved.FindByName("portal-registry"));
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
            var listDir = Directory.CreateDirectory(Path.Combine(dir, "registries")).FullName;
            await File.WriteAllTextAsync(Path.Combine(listDir, "corp.list"), "https://tazel.example.com/reg\nhttps://backup.example.com/reg\n", TestContext.Current.CancellationToken);
            var drive = OperatingSystem.IsWindows() ? "C:/" : "";
            await File.WriteAllTextAsync(Path.Combine(dir, "tazel_registries.txt"), $"""
                [corp]
                MirrorList=registries/corp.list
                Doc=Team registry
                Priority=100
                Groups=com.example.*
                [trial]
                Mirror=https://trial.example.com
                Priority=0
                [beside]
                Mirror=../registry
                Priority=3
                [here]
                Mirror=file:///{drive}srv/registry
                Priority=2
                [portal-registry]
                Enabled=False
                """, TestContext.Current.CancellationToken);

            using var output = new StringWriter();
            var status = await Program.RunAsync(["--color", "never", "log", "registries"], dir, output, TestContext.Current.CancellationToken);

            Assert.Equal(0, status);
            var text = output.ToString();
            var beside = Path.Combine(Path.GetDirectoryName(dir)!, "registry");
            var here = Path.GetFullPath($"/{drive}srv/registry".Replace("/C:", "C:", StringComparison.Ordinal));
            Assert.Contains($"""
                corp  https://tazel.example.com/reg (+1 mirrors)  priority 100
                  Team registry
                  com.example.* from here alone
                beside  {beside}  priority 3
                here  {here}  priority 2
                  this path is on this computer only; a path from the module, such as ../registry, is right on others too
                trial  https://trial.example.com  only by name
                portal-registry (built-in)  https://registry.tazel.net  off
                """, text.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task SecurityAndLegacyCompatibilityFixesWork()
    {
        var ct = TestContext.Current.CancellationToken;
        // 1. UNC and network-share MirrorList paths are rejected before opening.
        Assert.Contains("UNC or network share", Assert.Throws<CustomCommandsException>(() =>
            TazelRegistriesFile.Parse("[corp]\nMirrorList=\\\\server\\share\\m.list\nPriority=10\n", "tazel_registries.txt")).Message, StringComparison.Ordinal);
        Assert.Contains("UNC or network share", Assert.Throws<CustomCommandsException>(() =>
            TazelRegistriesFile.Parse("[corp]\nMirrorList=//server/share/m.list\nPriority=10\n", "tazel_registries.txt")).Message, StringComparison.Ordinal);

        // 2. Legacy lockfile built-in registry name "tazel-portal" resolves to "portal-registry".
        using var regs = Registries.Of(new RegistryClient("portal-registry", new Uri("https://registry.tazel.net"), new DirectoryRegistryFiles("portal-registry", Path.GetTempPath())));
        Assert.NotNull(regs.Find("tazel-portal"));
        Assert.Equal("portal-registry", regs.Find("tazel-portal")!.Name);
        Assert.Equal("portal-registry", regs.ClientOf("com.example", "m", "tazel-portal").Name);

        // 3. MirrorListRegistryFiles scopes ETags per mirror so another mirror never receives a foreign ETag.
        string? m0SawTag = "sentinel";
        string? m1SawTag = "sentinel";
        var failM0 = true;
        using var h0 = new StubHandler(req =>
        {
            m0SawTag = req.Headers.IfNoneMatch.FirstOrDefault()?.Tag;
            if (failM0)
            {
                return new HttpResponseMessage(HttpStatusCode.BadGateway);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent("from-m0"u8.ToArray()),
                Headers = { ETag = new EntityTagHeaderValue("\"tag-m0\"") },
            };
        });
        using var h1 = new StubHandler(req =>
        {
            m1SawTag = req.Headers.IfNoneMatch.FirstOrDefault()?.Tag;
            if (m1SawTag == "\"tag-m1\"")
            {
                return new HttpResponseMessage(HttpStatusCode.NotModified)
                {
                    Headers = { ETag = new EntityTagHeaderValue("\"tag-m1\"") },
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent("from-m1"u8.ToArray()),
                Headers = { ETag = new EntityTagHeaderValue("\"tag-m1\"") },
            };
        });
        using var f0 = new HttpRegistryFiles("corp", new Uri("https://m0.example.com"), h0);
        using var f1 = new HttpRegistryFiles("corp", new Uri("https://m1.example.com"), h1);
        using var list = new MirrorListRegistryFiles([f0, f1]);

        var first = await list.ReadAsync("idx.json", null, ct);
        Assert.Equal("m1|\"tag-m1\"", first.ETag);
        Assert.Null(m0SawTag);
        Assert.Null(m1SawTag);

        // Second request while m0 still fails: m0 receives NO ETag, m1 receives its own ETag and returns 304.
        var second = await list.ReadAsync("idx.json", first.ETag, ct);
        Assert.True(second.Unchanged);
        Assert.Equal("m1|\"tag-m1\"", second.ETag);
        Assert.Null(m0SawTag);
        Assert.Equal("\"tag-m1\"", m1SawTag);

        // Third request when m0 recovers: m0 receives NO ETag (does not get m1's tag) and serves fresh bytes.
        failM0 = false;
        var third = await list.ReadAsync("idx.json", second.ETag, ct);
        Assert.False(third.Unchanged);
        Assert.Equal("m0|\"tag-m0\"", third.ETag);
        Assert.Null(m0SawTag);

        // 4. WriteAtomic rejects symlink target paths (when symlinks can be created).
        var dir = Path.Combine(Path.GetTempPath(), $"tazel-reg-sym-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var real = Path.Combine(dir, "real.txt");
            await File.WriteAllTextAsync(real, "[corp]\nMirror=https://a.example.com\nPriority=10\n", ct);
            var link = Path.Combine(dir, "tazel_registries.txt");
            try
            {
                File.CreateSymbolicLink(link, real);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return;
            }

            var (status, errOut) = await RunCliAsync(dir, ["registries", "edit", "corp", "--properties=Priority=20"], ct);
            Assert.NotEqual(0, status);
            Assert.Contains("symbolic link", errOut, StringComparison.OrdinalIgnoreCase);

            // Parent directory symlink is also rejected by WriteAtomic.
            var realDir = Directory.CreateDirectory(Path.Combine(dir, "real-dir")).FullName;
            var linkDir = Path.Combine(dir, "link-dir");
            Directory.CreateSymbolicLink(linkDir, realDir);
            var (dirStatus, dirErrOut) = await RunCliAsync(dir, ["registries", "mirrorlist", "new", "link-dir/m.list", "--mirrors=https://a.example.com"], ct);
            Assert.NotEqual(0, dirStatus);
            Assert.Contains("symbolic link", dirErrOut, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task CoverageEdgeBranchesForParsersAndMirrorListFilesWork()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("tazel-regcov-").FullName;
        try
        {
            // Single-mirror RegistryEntry ctor & single-URI CacheKeyFor overload.
            var singleUri = new Uri("https://single.example.com");
            var singleEntry = new RegistryEntry(5, "single", singleUri, isBuiltIn: false, line: 1);
            Assert.Equal(singleUri, singleEntry.Address);
            Assert.Equal(singleEntry.CacheKey, TazelRegistriesFile.CacheKeyFor("single", singleUri));

            // MirrorListParser: leading indentation, null tokenVariableHint on userinfo error, fragment on file:/// URI.
            var indented = MirrorListParser.Parse("  \thttps://eu.example.com\n", Path.Combine(dir, "m.list"));
            Assert.Single(indented);
            var userInfoErr = Assert.Throws<CustomCommandsException>(() =>
                MirrorListParser.Parse("https://u:p@a.example.com\n", Path.Combine(dir, "m.list")));
            Assert.Contains("into a variable", userInfoErr.Diagnostic!.Help!, StringComparison.Ordinal);
            Assert.Throws<CustomCommandsException>(() =>
                MirrorListParser.Parse("file:///srv/registry#frag\n", Path.Combine(dir, "m.list")));

            // RegistriesParser: absolute MirrorList path & invalid non-relative non-fully-qualified MirrorList path.
            var absList = Path.Combine(dir, "abs.list");
            await File.WriteAllTextAsync(absList, "https://abs.example.com\n", ct);
            var absParsed = TazelRegistriesFile.Parse($"[abs]\nPriority=10\nMirrorList={absList}\n", Path.Combine(dir, "tazel_registries.txt"));
            Assert.Equal("https://abs.example.com/", absParsed[0].Address.AbsoluteUri);
            Assert.False(absParsed[0].IsRelative);
            var badListErr = Assert.Throws<CustomCommandsException>(() =>
                TazelRegistriesFile.Parse("[bad]\nPriority=10\nMirrorList=bad:path\n", Path.Combine(dir, "tazel_registries.txt")));
            Assert.Contains("not a valid local mirror list path", badListErr.Message, StringComparison.Ordinal);

            // RegistriesCommands: singular validate, singular mirrorlist validate, what-is built-in without file,
            // what-is disabled/local/non-ASCII, rename non-ASCII -> non-ASCII, empty property, and unknown action.
            Assert.Equal(0, (await RunCliAsync(dir, ["registries", "what-is", "portal-registry"], ct)).Status);
            await File.WriteAllTextAsync(Path.Combine(dir, "single.list"), "https://one.example.com\n", ct);
            var (rcOneMl, outOneMl) = await RunCliAsync(dir, ["registries", "mirrorlist", "validate", "single.list"], ct);
            Assert.Equal(0, rcOneMl);
            Assert.Contains("1 mirror)", outOneMl, StringComparison.Ordinal);

            await File.WriteAllTextAsync(Path.Combine(dir, "tazel_registries.txt"), "[portal-registry]\nEnabled=True\n", ct);
            var (rcOneReg, outOneReg) = await RunCliAsync(dir, ["registries", "validate"], ct);
            Assert.Equal(0, rcOneReg);
            Assert.Contains("1 registry, 1 mirror)", outOneReg, StringComparison.Ordinal);

            Assert.Equal(0, (await RunCliAsync(dir, ["registries", "new", "日本語", "--properties=Priority=25,Mirror=../local,Enabled=False"], ct)).Status);
            var (rcJp, outJp) = await RunCliAsync(dir, ["registries", "what-is", "日本語"], ct);
            Assert.Equal(0, rcJp);
            Assert.Contains("Enabled: False", outJp, StringComparison.Ordinal);
            Assert.DoesNotContain("Token variable:", outJp, StringComparison.Ordinal);
            var (rcRenJp, outRenJp) = await RunCliAsync(dir, ["registries", "rename", "日本語", "中文"], ct);
            Assert.Equal(0, rcRenJp);
            Assert.Contains("(none) -> (none)", outRenJp, StringComparison.Ordinal);

            using var sw = new StringWriter();
            using var reporter = new Reporter(MessageFormat.RichStdio, sw, When.Never, quiet: false, When.Never);
            var outputOpts = new OutputOptions(When.Never, When.Never, Quiet: false);
            var cmds = new RegistriesCommands(reporter, dir);
            Assert.Equal(1, cmds.Run(new RegistriesCommand(outputOpts, "edit", "中文", null, [" "], [], false)));
            Assert.Throws<InvalidOperationException>(() =>
                cmds.Run(new RegistriesCommand(outputOpts, "bogus", null, null, [], [], false)));

            // HttpRegistryFiles.CopyAsync timeout -> marked fallback; MirrorListRegistryFiles edge branches.
            using var timeoutHandler = new StubHandler(_ => throw new TaskCanceledException("simulated timeout"));
            using var timeoutHttp = new HttpRegistryFiles("t", new Uri("https://timeout.example.com"), timeoutHandler);
            var timeoutEx = await Assert.ThrowsAsync<ProjectException>(() => timeoutHttp.CopyAsync("a.tar.xz", Path.Combine(dir, "t.bin"), 1024, ct));
            Assert.True(MirrorListRegistryFiles.IsFallbackEligible(timeoutEx));

            var nonFallback = new ProjectException("nope");
            nonFallback.Data["Tazel.MirrorFallback"] = false;
            Assert.False(MirrorListRegistryFiles.IsFallbackEligible(nonFallback));

            using var emptyList = new MirrorListRegistryFiles([]);
            await Assert.ThrowsAsync<ProjectException>(() => emptyList.CopyAsync("a.tar.xz", Path.Combine(dir, "e.bin"), 1024, ct));

            // 304 NotModified without ETag header + malformed ETag prefixes.
            using var notModNoTag = new StubHandler(req =>
                req.Headers.IfNoneMatch.Count > 0
                    ? new HttpResponseMessage(HttpStatusCode.NotModified)
                    : new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent("ok"u8.ToArray()),
                        Headers = { ETag = new EntityTagHeaderValue("\"t0\"") },
                    });
            using var mlist = new MirrorListRegistryFiles([new HttpRegistryFiles("c", new Uri("https://c.example.com"), notModNoTag)]);
            var r0 = await mlist.ReadAsync("idx.json", "m123", ct);
            Assert.Equal("m0|\"t0\"", r0.ETag);
            var r1 = await mlist.ReadAsync("idx.json", "m|bad", ct);
            Assert.Equal("m0|\"t0\"", r1.ETag);
            var r2 = await mlist.ReadAsync("idx.json", "mabc|bad", ct);
            Assert.Equal("m0|\"t0\"", r2.ETag);
            var r3 = await mlist.ReadAsync("idx.json", r0.ETag, ct);
            Assert.True(r3.Unchanged);
            Assert.Equal("m0|\"t0\"", r3.ETag);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    internal static async Task<(int Status, string Output)> RunCliAsync(string dir, string[] args, CancellationToken ct)
    {
        using var output = new StringWriter();
        var status = await Program.RunAsync(["--color", "never", .. args], dir, output, ct);
        return (status, output.ToString());
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}

[Collection(nameof(TazelHomeCollection))]
public sealed class RegistriesUserScopeTests
{
    [Fact]
    public async Task UserScopeCliAndLoadReadAndWriteUnderTazelHome()
    {
        var ct = TestContext.Current.CancellationToken;
        var home = Directory.CreateTempSubdirectory("tazel-reghome-").FullName;
        var work = Directory.CreateTempSubdirectory("tazel-regwork-").FullName;
        var saved = Environment.GetEnvironmentVariable("TAZEL_HOME");
        Environment.SetEnvironmentVariable("TAZEL_HOME", home);
        try
        {
            // No user file yet: --user what-is falls back to built-in portal-registry.
            var (rcDefault, outDefault) = await RegistriesTests.RunCliAsync(work, ["registries", "what-is", "portal-registry", "--user"], ct);
            Assert.Equal(0, rcDefault);
            Assert.Contains("Source: built-in", outDefault, StringComparison.Ordinal);

            // Create a user-level registry and inspect it via --user and TazelRegistriesFile.Load.
            var (rcNew, _) = await RegistriesTests.RunCliAsync(work, ["registries", "new", "userreg", "--user", "--properties=Priority=15,Mirror=https://user.example.com"], ct);
            Assert.Equal(0, rcNew);

            var (rcWhat, outWhat) = await RegistriesTests.RunCliAsync(work, ["registries", "what-is", "userreg", "--user"], ct);
            Assert.Equal(0, rcWhat);
            Assert.Contains("https://user.example.com", outWhat, StringComparison.Ordinal);

            var loaded = TazelRegistriesFile.Load(work);
            Assert.Equal(TazelRegistriesFile.UserFilePath(), loaded.Source);
            Assert.NotNull(loaded.FindByName("userreg"));

            // TAZEL_PORTAL_REGISTRY_URL is ignored so untrusted environments cannot hijack portal-registry.
            var savedPortalUrl = Environment.GetEnvironmentVariable("TAZEL_PORTAL_REGISTRY_URL");
            Environment.SetEnvironmentVariable("TAZEL_PORTAL_REGISTRY_URL", "https://evil.example.com");
            try
            {
                using var regs = Registries.For(work, Path.Combine(work, "vendor"), offline: false);
                var portal = regs.Find(TazelRegistriesFile.PortalRegistryKeyword);
                Assert.NotNull(portal);
                Assert.Equal(TazelRegistriesFile.PortalRegistryUri, portal.Address);
            }
            finally
            {
                Environment.SetEnvironmentVariable("TAZEL_PORTAL_REGISTRY_URL", savedPortalUrl);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("TAZEL_HOME", saved);
            Directory.Delete(home, recursive: true);
            Directory.Delete(work, recursive: true);
        }
    }
}

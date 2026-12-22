// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading.Tasks;
using Canonique.Tazel.Dsl.Custom;
using Canonique.Tazel.Dsl.Registries;
using Canonique.Tazel.Output;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class RegistriesTests
{
    [Fact]
    public void ParsesBuiltInAndCustomInPriorityOrder()
    {
        var text = """
            # Line comment
            <# Multi-line
               block comment #>
            2. corp
              'https://tazel.example.com/index/'

            1. portal-modules

            3. mirror
            	`https://mirror.example.org/repo`
            """;

        var entries = TazelRegistriesFile.Parse(text);

        Assert.Equal(3, entries.Count);
        Assert.Equal((1, "portal-modules", true), (entries[0].Priority, entries[0].Name, entries[0].IsBuiltIn));
        Assert.Equal("https://modules.tazel.net/index.json", entries[0].IndexUri.AbsoluteUri);

        Assert.Equal((2, "corp", false), (entries[1].Priority, entries[1].Name, entries[1].IsBuiltIn));
        Assert.Equal("https://tazel.example.com/index/index.json", entries[1].IndexUri.AbsoluteUri);

        Assert.Equal((3, "mirror", false), (entries[2].Priority, entries[2].Name, entries[2].IsBuiltIn));
        Assert.Equal("https://mirror.example.org/repo/index.json", entries[2].IndexUri.AbsoluteUri);
    }

    [Fact]
    public void StringLiteralsHaveNoEscapes()
    {
        var text = """
            1. custom
              "https://tazel.example.com/a/b"
            """;

        var entries = TazelRegistriesFile.Parse(text);

        Assert.Single(entries);
        Assert.Equal("https://tazel.example.com/a/b", entries[0].Address.AbsoluteUri);
    }

    [Fact]
    public void AcceptsTazelProtocolSchemes()
    {
        var text = """
            1. proto-https
              "tazel+https://reg.example.com/modules"
            2. proto-ssh
              "tazel+ssh://reg.example.com/modules"
            3. proto-plain
              "tazel://reg.example.com/modules"
            """;

        var entries = TazelRegistriesFile.Parse(text);
        Assert.Equal(3, entries.Count);
        Assert.Equal("tazel+https", entries[0].Address.Scheme);
        Assert.Equal("tazel+ssh", entries[1].Address.Scheme);
        Assert.Equal("tazel", entries[2].Address.Scheme);
    }

    [Fact]
    public void AcceptsAnyCaseAndQuotedSpacedRegistryNames()
    {
        var text = """
            1. "Title Case"
              "https://title.example.com"
            2. Corp_Internal
              "https://corp.example.com"
            3. 'My Team Registry'
              "https://team.example.com"
            """;

        var entries = TazelRegistriesFile.Parse(text);
        Assert.Equal(3, entries.Count);
        Assert.Equal("Title Case", entries[0].Name);
        Assert.Equal("TAZEL_REGISTRY_TITLE_CASE_TOKEN", entries[0].TokenEnvironmentVariable);
        Assert.Equal(64, entries[0].CacheKey.Length);
        Assert.DoesNotContain('/', entries[0].CacheKey);
        Assert.Equal("Corp_Internal", entries[1].Name);
        Assert.Equal("TAZEL_REGISTRY_CORP_INTERNAL_TOKEN", entries[1].TokenEnvironmentVariable);
        Assert.Equal("My Team Registry", entries[2].Name);
        Assert.Equal("TAZEL_REGISTRY_MY_TEAM_REGISTRY_TOKEN", entries[2].TokenEnvironmentVariable);
    }

    [Fact]
    public void RejectsOversizedRegistryName()
    {
        var longName = new string('a', TazelRegistriesFile.MaxNameLength + 1);
        var ex = Assert.Throws<CustomCommandsException>(() =>
            TazelRegistriesFile.Parse($"1. {longName}\n  \"https://a.example\""));
        Assert.Contains("maximum length", ex.Diagnostic!.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void HandlesNonAsciiEmptyEnvVarAndFilesystemUnsafeNamesSafely()
    {
        var text = """
            1. "日本語"
              "https://jp.example.com"
            2. "../CON"
              "https://win.example.com"
            """;

        var entries = TazelRegistriesFile.Parse(text);
        Assert.Equal(2, entries.Count);
        Assert.Null(entries[0].TokenEnvironmentVariable);
        Assert.Matches("^[0-9a-f]{64}$", entries[0].CacheKey);
        Assert.Equal("TAZEL_REGISTRY_CON_TOKEN", entries[1].TokenEnvironmentVariable);
        Assert.Matches("^[0-9a-f]{64}$", entries[1].CacheKey);
        Assert.NotEqual(entries[0].CacheKey, entries[1].CacheKey);
    }

    [Theory]
    [InlineData("1. custom\n \"https://tazel.example.com\"", "multiple of 2")]
    [InlineData("1. custom\n   \"https://tazel.example.com\"", "multiple of 2")]
    [InlineData("1. custom\n \t\"https://tazel.example.com\"", "mixed tabs and spaces")]
    [InlineData("1. portal-modules\n  \"https://tazel.example.com\"", "cannot declare a custom address")]
    [InlineData("1. Portal-Modules\n  \"https://tazel.example.com\"", "reserved keyword")]
    [InlineData("1. \"portal-modules\"\n  \"https://tazel.example.com\"", "reserved")]
    [InlineData("1. \" Title \"\n  \"https://tazel.example.com\"", "leading or trailing whitespace")]
    [InlineData("1. Corp\n  \"https://a.example\"\n2. corp\n  \"https://b.example\"", "duplicate registry name")]
    [InlineData("1. \"Title Case\"\n  \"https://a.example\"\n2. \"Title-Case\"\n  \"https://b.example\"", "collides")]
    [InlineData("1. custom\n", "missing its indented address")]
    [InlineData("1. custom\n  \"https://a.example\"\n  \"https://b.example\"", "more than one indented line")]
    [InlineData("1. custom\n  https://a.example", "unexpected character")]
    [InlineData("1. custom\n  \"http://a.example\"", "invalid or unsupported registry address")]
    [InlineData("1. custom\n  \"ftp://a.example\"", "invalid or unsupported registry address")]
    [InlineData("1. custom\n  \"https://a.example?x=1\"", "must not contain a query or fragment")]
    [InlineData("1. custom\n  \"https://a.example#frag\"", "must not contain a query or fragment")]
    [InlineData("1. custom\n  \"https://user:pass@a.example\"", "must not contain embedded credentials")]
    [InlineData("1. \"\"\n  \"https://a.example\"", "cannot be empty or whitespace")]
    [InlineData("1. \"   \"\n  \"https://a.example\"", "cannot be empty or whitespace")]
    [InlineData("0. portal-modules", "positive integer")]
    [InlineData("1. portal-modules\n1. custom\n  \"https://a.example\"", "duplicate registry priority")]
    [InlineData("1. custom\n  \"https://a.example\"\n2. custom\n  \"https://b.example\"", "duplicate registry name")]
    [InlineData("  \"https://a.example\"", "unexpected indented line")]
    [InlineData("1. custom\n  \"https://a.example", "unterminated string")]
    [InlineData("<# open comment\n1. portal-modules", "unterminated block comment")]
    public void RejectsInvalidRegistriesFiles(string input, string expectedMessagePart)
    {
        var ex = Assert.Throws<CustomCommandsException>(() => TazelRegistriesFile.Parse(input));
        Assert.NotNull(ex.Diagnostic);
        Assert.Equal(ErrorCodes.RegistriesInvalid, ex.Diagnostic.Code);
        Assert.Contains(expectedMessagePart, ex.Diagnostic.Message, StringComparison.OrdinalIgnoreCase);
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
            await File.WriteAllTextAsync(Path.Combine(dir, "tazel_registries.txt"), """
                2. corp
                  "https://tazel.example.com/reg"
                1. portal-modules
                """, TestContext.Current.CancellationToken);

            using var output = new StringWriter();
            var status = await Program.RunAsync(["--color", "never", "log", "registries"], dir, output, TestContext.Current.CancellationToken);

            Assert.Equal(0, status);
            var text = output.ToString();
            Assert.Contains("1. portal-modules (built-in)  https://modules.tazel.net", text, StringComparison.Ordinal);
            Assert.Contains("2. corp  https://tazel.example.com/reg", text, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}

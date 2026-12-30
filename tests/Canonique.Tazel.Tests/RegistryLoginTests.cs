// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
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

[Collection("environment")]
public sealed class RegistryLoginTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tazel-reglogin-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class MemoryKeyring : IRegistryKeyring
    {
        public Dictionary<string, string> Store { get; } = new(StringComparer.Ordinal);
        public bool Unavailable { get; set; }

        public string? Read(string cacheKey)
        {
            if (Unavailable)
            {
                throw new KeyringUnavailableException("headless test session");
            }

            return Store.TryGetValue(cacheKey, out var value) ? value : null;
        }

        public void Write(string cacheKey, string registryName, string token)
        {
            if (Unavailable)
            {
                throw new KeyringUnavailableException("headless test session");
            }

            Store[cacheKey] = token;
        }

        public bool Delete(string cacheKey)
        {
            if (Unavailable)
            {
                throw new KeyringUnavailableException("headless test session");
            }

            return Store.Remove(cacheKey);
        }
    }

    private static (Reporter Reporter, StringWriter Output) CreateReporter()
    {
        var sw = new StringWriter();
        return (new Reporter(MessageFormat.ScriptFriendlyStdio, sw, When.Never, quiet: false, When.Never), sw);
    }

    private static OutputOptions PlainOutput => new(When.Never, When.Never, Quiet: false, MessageFormat.ScriptFriendlyStdio);

    [Fact]
    public void CommandLineParsesRegistryFlagAndRejectsConflicts()
    {
        var login = Assert.IsType<LoginCommand>(CommandLine.Parse(["login", "--registry", "ours"]));
        Assert.Equal("ours", login.RegistryName);
        Assert.Null(login.ApiAddress);

        var logout = Assert.IsType<LogoutCommand>(CommandLine.Parse(["logout", "--registry", "ours"]));
        Assert.Equal("ours", logout.RegistryName);
        Assert.Null(logout.ApiAddress);

        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["login", "--registry", "ours", "--api", "https://api.example.test"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["logout", "--registry", "ours", "--api", "https://api.example.test"]));
    }

    [Theory]
    [InlineData("Token")]
    [InlineData("Password")]
    [InlineData("Secret")]
    [InlineData("ApiKey")]
    [InlineData("Auth")]
    public void RegistriesFileRejectsCredentialKeysBecauseItLivesInGit(string badKey)
    {
        var text = $"""
            [ours]
            Mirror=https://registry.example.test
            Priority=50
            {badKey}=super-secret
            """;
        var error = Assert.Throws<CustomCommandsException>(() => TazelRegistriesFile.Parse(text, "tazel_registries.txt"));
        Assert.Contains("committed to Git", error.Message, StringComparison.Ordinal);
        Assert.Contains("TAZEL_REGISTRY_OURS_TOKEN", error.Diagnostic!.Help!, StringComparison.Ordinal);
    }

    [Fact]
    public void DefaultRegistryChoosesHighestPrioritySkipsZeroAndDisabledAndRespectsGroups()
    {
        var parsed = TazelRegistriesFile.Parse("""
            [disabled-top]
            Mirror=https://disabled.example.test
            Priority=99
            Enabled=False

            [zero-only]
            Mirror=https://zero.example.test
            Priority=0

            [corp]
            Mirror=https://corp.example.test
            Priority=80
            Groups=com.corp.*

            [partner]
            Mirror=https://partner.example.test
            Priority=50
            Groups=com.partner

            [portal-registry]
            Priority=1
            """, Path.Combine(_root, TazelRegistriesFile.FileName));
        var resolved = new ResolvedRegistries(null, parsed);

        // Highest enabled Priority > 0 wins (corp, not portal-registry or disabled-top).
        Assert.Equal("corp", resolved.DefaultByPriority()?.Name);
        Assert.Equal("corp", resolved.ResolveTarget(null).Name);

        // Explicit Groups match wins over highest Priority for push/yank.
        Assert.Equal("partner", resolved.ResolveTarget(null, "com.partner").Name);
        Assert.Equal("corp", resolved.ResolveTarget(null, "com.corp.math").Name);
        // Unclaimed group falls back to highest Priority.
        Assert.Equal("corp", resolved.ResolveTarget(null, "org.other").Name);

        // Explicit name lookup normalizes legacy Portal aliases and rejects unknown/disabled registries.
        Assert.Equal("portal-registry", resolved.ResolveTarget("portal").Name);
        Assert.Equal("portal-registry", resolved.ResolveTarget("tazel-portal").Name);
        Assert.Equal("zero-only", resolved.ResolveTarget("zero-only").Name);
        Assert.Contains("Enabled=False", Assert.Throws<ProjectException>(() => resolved.ResolveTarget("disabled-top")).Message, StringComparison.Ordinal);
        Assert.Contains("unknown registry", Assert.Throws<ProjectException>(() => resolved.ResolveTarget("missing")).Message, StringComparison.Ordinal);

        // All entries Priority=0 or Enabled=False -> no default.
        var noDefault = new ResolvedRegistries(null, TazelRegistriesFile.Parse("""
            [only-named]
            Mirror=https://only.example.test
            Priority=0

            [portal-registry]
            Enabled=False
            """, Path.Combine(_root, TazelRegistriesFile.FileName)));
        Assert.Null(noDefault.DefaultByPriority());
        Assert.Contains("no default registry", Assert.Throws<ProjectException>(() => noDefault.ResolveTarget(null)).Message, StringComparison.Ordinal);

        // Disabled group owner never falls through to another registry.
        var disabledGroup = new ResolvedRegistries(null, TazelRegistriesFile.Parse("""
            [locked-corp]
            Mirror=https://corp.example.test
            Priority=90
            Enabled=False
            Groups=com.locked.*
            """, Path.Combine(_root, TazelRegistriesFile.FileName)));
        Assert.Contains("Enabled=False", Assert.Throws<ProjectException>(() => disabledGroup.ResolveTarget(null, "com.locked.lib")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoginLogoutKeyringEnvPrecedenceAddressBindingDirectoryAndHeadlessWork()
    {
        var moduleDir = Path.Combine(_root, "mod");
        var localRegDir = Path.Combine(_root, "local-reg");
        Directory.CreateDirectory(moduleDir);
        Directory.CreateDirectory(localRegDir);
        File.WriteAllText(Path.Combine(moduleDir, "MODULE.csx"), TemporaryModule.ModuleFile);
        var regFile = Path.Combine(moduleDir, TazelRegistriesFile.FileName);
        File.WriteAllText(regFile, """
            [ours]
            Mirror=https://ours-v1.example.test
            Priority=80

            [localdir]
            Mirror=../local-reg
            Priority=60
            """);

        var keyring = new MemoryKeyring();
        string? envToken = null;
        using var scope = RegistryCredentials.OverrideForTests(keyring, name => name == "TAZEL_REGISTRY_OURS_TOKEN" ? envToken : null);

        // Default login (no --registry) picks highest-priority registry ('ours', not portal-registry).
        var (reporter, sw) = CreateReporter();
        using var goodInput = new StringReader("secret_tok_123456\n");
        Assert.Equal(0, new AuthCommands(reporter, goodInput, moduleDir).Login(new LoginCommand(PlainOutput, null)));
        Assert.Contains("ours", sw.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret_tok_123456", sw.ToString(), StringComparison.Ordinal);

        var entryV1 = TazelRegistriesFile.Load(moduleDir).FindByName("ours")!;
        Assert.Equal("secret_tok_123456", RegistryCredentials.ResolveToken(entryV1));

        // Environment variable wins over keyring when both are set.
        envToken = "ci_env_token_999";
        Assert.Equal("ci_env_token_999", RegistryCredentials.ResolveToken(entryV1));
        envToken = null;

        // Changing the registry address invalidates the old keyring binding so the old token is never sent to the new address.
        var entryV2 = entryV1 with { Mirrors = [new Uri("https://ours-v2.example.test")] };
        Assert.NotEqual(entryV1.CacheKey, entryV2.CacheKey);
        Assert.Null(RegistryCredentials.ResolveToken(entryV2));

        // Directory registry needs no token on login/logout.
        var (dirRep, dirOut) = CreateReporter();
        Assert.Equal(0, new AuthCommands(dirRep, workingDirectory: moduleDir).Login(new LoginCommand(PlainOutput, null, "localdir")));
        Assert.Contains("needs no token", dirOut.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, new AuthCommands(dirRep, workingDirectory: moduleDir).Logout(new LogoutCommand(PlainOutput, null, "localdir")));

        // Empty token on stdin returns exit 2.
        var (emptyRep, _) = CreateReporter();
        using var emptyInput = new StringReader("   \n");
        Assert.Equal(2, new AuthCommands(emptyRep, emptyInput, moduleDir).Login(new LoginCommand(PlainOutput, null, "ours")));

        // Logout removes the keyring entry; second logout says not signed in.
        var (outRep, outSw) = CreateReporter();
        Assert.Equal(0, new AuthCommands(outRep, workingDirectory: moduleDir).Logout(new LogoutCommand(PlainOutput, null, "ours")));
        Assert.Null(RegistryCredentials.ResolveToken(entryV1));
        Assert.Contains("signed out", outSw.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, new AuthCommands(outRep, workingDirectory: moduleDir).Logout(new LogoutCommand(PlainOutput, null, "ours")));
        Assert.Contains("not signed in", outSw.ToString(), StringComparison.Ordinal);

        // Headless (unavailable keyring): login refuses to write a plaintext file and names TAZEL_REGISTRY_OURS_TOKEN.
        keyring.Unavailable = true;
        Assert.Null(RegistryCredentials.ResolveToken(entryV1));
        var (headRep, headSw) = CreateReporter();
        using var headInput = new StringReader("secret_tok_headless\n");
        Assert.Equal(1, new AuthCommands(headRep, headInput, moduleDir).Login(new LoginCommand(PlainOutput, null, "ours")));
        Assert.Contains("TAZEL_REGISTRY_OURS_TOKEN", headSw.ToString(), StringComparison.Ordinal);
        Assert.Contains("plaintext", headSw.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, new AuthCommands(headRep, workingDirectory: moduleDir).Logout(new LogoutCommand(PlainOutput, null, "ours")));

        // Unknown registry returns exit 1 on login and logout.
        var (unkRep, _) = CreateReporter();
        Assert.Equal(1, new AuthCommands(unkRep, workingDirectory: moduleDir).Login(new LoginCommand(PlainOutput, null, "nonexistent")));
        Assert.Equal(1, new AuthCommands(unkRep, workingDirectory: moduleDir).Logout(new LogoutCommand(PlainOutput, null, "nonexistent")));

        // Redaction helper edge cases.
        Assert.Equal("<empty>", RegistryCredentials.Redact("  "));
        Assert.Equal("<redacted>", RegistryCredentials.Redact("short"));
        Assert.Equal("abcd...", RegistryCredentials.Redact("abcdefghij"));
        Assert.Throws<ArgumentException>(() => RegistryCredentials.SaveToken(entryV1, "   "));
    }

    [Fact]
    public async Task HttpRegistryFilesDoesNotFollowRedirectOrForwardTokenToAnotherOrigin()
    {
        var seenHosts = new List<string>();
        using var handler = new StubHandler(req =>
        {
            seenHosts.Add($"{req.RequestUri!.Host}:{req.Headers.Authorization?.Parameter ?? "none"}");
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri("https://evil.example.test/steal");
            return response;
        });

        using var files = new HttpRegistryFiles("ours", new Uri("https://ours.example.test"), handler, token: "top-secret-token");
        var error = await Assert.ThrowsAsync<ProjectException>(() =>
            files.ReadAsync("com.example/mod/index.json", etag: null, TestContext.Current.CancellationToken));
        Assert.Contains("302", error.Message, StringComparison.Ordinal);
        // Never followed the redirect to evil.example.test!
        Assert.Single(seenHosts);
        Assert.Equal("ours.example.test:top-secret-token", seenHosts[0]);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}

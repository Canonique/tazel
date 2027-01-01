// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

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

        public string? Read(string cacheKey, CancellationToken cancel = default)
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

        // A registry that is really called "portal" comes before the old name of the Portal's.
        var named = new ResolvedRegistries(null, TazelRegistriesFile.Parse(
            "[portal]\nMirror=https://portal.example.test\nPriority=70\n", Path.Combine(_root, TazelRegistriesFile.FileName)));
        Assert.Equal("portal", named.ResolveTarget("Portal").Name);
        Assert.Equal("portal-registry", named.ResolveTarget("tazel-portal").Name);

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
        Assert.Contains("; configured registries are only-named", Assert.Throws<ProjectException>(() => noDefault.ResolveTarget("x")).Message, StringComparison.Ordinal);
        var allOff = new ResolvedRegistries(null, [.. noDefault.Entries.Select(entry => entry with { Enabled = false })]);
        Assert.Equal("unknown registry 'x'", Assert.Throws<ProjectException>(() => allOff.ResolveTarget("x")).Message);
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
        Assert.DoesNotContain("secr", sw.ToString(), StringComparison.Ordinal);

        var entryV1 = TazelRegistriesFile.Load(moduleDir).FindByName("ours")!;
        Assert.Equal("secret_tok_123456", RegistryCredentials.ResolveToken(entryV1, Cancel).Token);

        // Environment variable wins over keyring when both are set, and signing in says so.
        envToken = "ci_env_token_999";
        using var sameInput = new StringReader("secret_tok_123456");
        Assert.Equal(0, new AuthCommands(reporter, sameInput, moduleDir).Login(new LoginCommand(PlainOutput, null)));
        Assert.Contains("TAZEL_REGISTRY_OURS_TOKEN is set and takes precedence", sw.ToString(), StringComparison.Ordinal);
        Assert.Equal("ci_env_token_999", RegistryCredentials.ResolveToken(entryV1, Cancel).Token);
        envToken = null;

        // Changing the registry address invalidates the old keyring binding so the old token is never sent to the new address.
        var entryV2 = entryV1 with { Mirrors = [new Uri("https://ours-v2.example.test")] };
        Assert.NotEqual(entryV1.CacheKey, entryV2.CacheKey);
        Assert.Null(RegistryCredentials.ResolveToken(entryV2, Cancel).Token);

        // Directory registry needs no token on login/logout.
        var (dirRep, dirOut) = CreateReporter();
        Assert.Equal(0, new AuthCommands(dirRep, workingDirectory: moduleDir).Login(new LoginCommand(PlainOutput, null, "localdir")));
        Assert.Contains("needs no token", dirOut.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, new AuthCommands(dirRep, workingDirectory: moduleDir).Logout(new LogoutCommand(PlainOutput, null, "localdir")));

        // The token of Tazel Portal is not kept for another registry, unless that one is named.
        var (patRep, patOut) = CreateReporter();
        var pat = PortalToken.Create(new byte[32]);
        using var patInput = new StringReader(pat + "\n" + pat + "\n");
        Assert.Equal(2, new AuthCommands(patRep, patInput, moduleDir).Login(new LoginCommand(PlainOutput, null)));
        Assert.Contains("tazel login --api https://tazel.canoniqueapis.com", patOut.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(pat, patOut.ToString(), StringComparison.Ordinal);
        Assert.Equal("secret_tok_123456", RegistryCredentials.ResolveToken(entryV1, Cancel).Token);

        // Empty token on stdin returns exit 2.
        var (emptyRep, _) = CreateReporter();
        using var emptyInput = new StringReader("   \n");
        Assert.Equal(2, new AuthCommands(emptyRep, emptyInput, moduleDir).Login(new LoginCommand(PlainOutput, null, "ours")));

        using var noInput = new StringReader("");
        Assert.Equal(2, new AuthCommands(emptyRep, noInput, moduleDir).Login(new LoginCommand(PlainOutput, null, "ours")));

        // Logout removes the keyring entry; second logout says not signed in.
        var (outRep, outSw) = CreateReporter();
        Assert.Equal(0, new AuthCommands(outRep, workingDirectory: moduleDir).Logout(new LogoutCommand(PlainOutput, null, "ours")));
        Assert.Null(RegistryCredentials.ResolveToken(entryV1, Cancel).Token);
        Assert.Contains("signed out", outSw.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, new AuthCommands(outRep, workingDirectory: moduleDir).Logout(new LogoutCommand(PlainOutput, null, "ours")));
        Assert.Contains("not signed in", outSw.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("TAZEL_REGISTRY_OURS_TOKEN", outSw.ToString(), StringComparison.Ordinal);
        envToken = "ci_env_token_999";
        Assert.Equal(0, new AuthCommands(outRep, workingDirectory: moduleDir).Logout(new LogoutCommand(PlainOutput, null, "ours")));
        Assert.Contains("TAZEL_REGISTRY_OURS_TOKEN is still set", outSw.ToString(), StringComparison.Ordinal);
        envToken = null;

        // Headless (unavailable keyring): login refuses to write a plaintext file and names TAZEL_REGISTRY_OURS_TOKEN.
        keyring.Unavailable = true;
        Assert.Null(RegistryCredentials.ResolveToken(entryV1, Cancel).Token);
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

        using var files = new HttpRegistryFiles("ours", new Uri("https://ours.example.test"), handler, token: _ => ("top-secret-token", null));
        var error = await Assert.ThrowsAsync<ProjectException>(() =>
            files.ReadAsync("com.example/mod/index.json", etag: null, Cancel));
        Assert.Contains("302", error.Message, StringComparison.Ordinal);
        // Never followed the redirect to evil.example.test!
        Assert.Single(seenHosts);
        Assert.Equal("ours.example.test:top-secret-token", seenHosts[0]);
    }

    // A registry may say "not found" to those who are not signed in, and the next one have a module of that name from
    // somebody else. Without any keyring there is no token to miss.
    [Theory]
    [InlineData(HttpStatusCode.NotFound, "the keyring is locked", true)]
    [InlineData(HttpStatusCode.Unauthorized, "the keyring is locked", true)]
    [InlineData(HttpStatusCode.OK, "the keyring is locked", false)]
    [InlineData(HttpStatusCode.NotFound, null, false)]
    public async Task ARegistryIsNotTakenAtItsWordWhenTheKeyringDoesNotAnswer(HttpStatusCode code, string? problem, bool stops)
    {
        var next = 0;
        using var first = new StubHandler(_ => new HttpResponseMessage(code) { Content = new StringContent("{}") });
        using var second = new StubHandler(_ =>
        {
            next++;
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var mirrors = new MirrorListRegistryFiles([
            new HttpRegistryFiles("ours", new Uri("https://m1.example.test"), first, _ => (null, problem)),
            new HttpRegistryFiles("ours", new Uri("https://m2.example.test"), second, _ => (null, problem))]);

        var reading = mirrors.ReadAsync("com.example/json/index.json", null, Cancel);
        if (!stops)
        {
            Assert.Equal(code == HttpStatusCode.OK, (await reading).Bytes is not null);
            return;
        }

        var error = await Assert.ThrowsAsync<ProjectException>(() => reading);
        Assert.Contains("the keyring is locked", error.Message, StringComparison.Ordinal);
        Assert.Contains("TAZEL_REGISTRY_OURS_TOKEN", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, next);
        var copying = await Assert.ThrowsAsync<ProjectException>(() =>
            mirrors.CopyAsync("com.example/json/a", Path.Combine(_root, "a"), 1, Cancel));
        Assert.Contains("the keyring is locked", copying.Message, StringComparison.Ordinal);
        Assert.Equal(0, next);
    }

    // No letter or digit of ASCII is in the name, so there is no name for its variable.
    [Fact]
    public async Task ARegistryWithoutAVariableIsSignedInToWithTheKeyringAlone()
    {
        var entry = TazelRegistriesFile.Parse("[公司]\nMirror=https://ours.example.test\nPriority=80\n", "tazel_registries.txt")[0];
        Assert.Null(entry.TokenEnvironmentVariable);
        Assert.Null(RegistryCredentials.FromEnvironment(entry));
        Assert.Contains("pass credentials through an environment variable", RegistryCredentials.BuildUnavailableMessage(entry, "none"), StringComparison.Ordinal);
        var error = Assert.Throws<CustomCommandsException>(() => TazelRegistriesFile.Parse("[公司]\nToken=x\n", "tazel_registries.txt"));
        Assert.Contains("TAZEL_REGISTRY_<NAME>_TOKEN", error.Diagnostic!.Help!, StringComparison.Ordinal);

        using var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        using var files = new HttpRegistryFiles(entry.Name, entry.Address, handler, _ => (null, "it broke"));
        var refused = await Assert.ThrowsAsync<ProjectException>(() => files.ReadAsync("a/b/index.json", null, Cancel));
        Assert.Contains("set the variable of its token", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OnlyAKeyringThatIsThereCanHaveAProblem()
    {
        var entry = TazelRegistriesFile.Parse("[ours]\nMirror=https://ours.example.test\nPriority=80\n", "tazel_registries.txt")[0];
        foreach (var none in new[] { true, false })
        {
            using var scope = RegistryCredentials.OverrideForTests(new BrokenKeyring(none), _ => null);
            Assert.Equal((null, none ? null : "it broke"), RegistryCredentials.ResolveToken(entry, Cancel));
        }
    }

    [Fact]
    public void ARegistryThatIsNotAskedDoesNotOpenTheKeyring()
    {
        File.WriteAllText(Path.Combine(_root, TazelRegistriesFile.FileName), "[ours]\nMirror=https://ours.example.test\nPriority=80\n");
        File.WriteAllText(Path.Combine(_root, "MODULE.csx"), TemporaryModule.ModuleFile);
        var asked = 0;
        using var scope = RegistryCredentials.OverrideForTests(new CountingKeyring(() => asked++), _ => null);

        using var registries = Registries.For(_root, vendor: null, offline: false);

        Assert.NotNull(registries.Find("ours"));
        Assert.Equal(0, asked);
    }

    [Fact]
    public void SecretToolGetsTheTokenOnItsInputAndFindsItAgain()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "a shell script stands in for secret-tool");
        using var bus = new EnvironmentVariable("DBUS_SESSION_BUS_ADDRESS", "unix:path=/nonexistent");
        var keyring = new SecretToolKeyring(Script($"""
            printf '%s\n' "$*" >> '{_root}/arguments'
            case $1 in
            store) cat > '{_root}/token' ;;
            lookup) [ -f '{_root}/token' ] || exit 1; cat '{_root}/token' ;;
            clear) rm '{_root}/token' ;;
            esac
            """), TimeSpan.FromSeconds(30));

        Assert.Null(keyring.Read("k", Cancel));
        Assert.False(keyring.Delete("k"));
        keyring.Write("k", "ours", "top-secret");
        Assert.Equal("top-secret", keyring.Read("k", Cancel));
        Assert.True(keyring.Delete("k"));
        Assert.Null(keyring.Read("k", Cancel));
        Assert.DoesNotContain("top-secret", File.ReadAllText(Path.Combine(_root, "arguments")), StringComparison.Ordinal);
    }

    [Fact]
    public void AKeyringThatDoesNotWorkIsSaidToBeUnavailable()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "a shell script stands in for secret-tool");
        string Said(SecretToolKeyring keyring, Action<SecretToolKeyring> act) => Assert.Throws<KeyringUnavailableException>(() => act(keyring)).Message;
        using (new EnvironmentVariable("DBUS_SESSION_BUS_ADDRESS", " "))
        {
            Assert.Contains("no D-Bus session bus", Said(new("secret-tool", TimeSpan.FromSeconds(30)), one => one.Read("k", Cancel)), StringComparison.Ordinal);
        }

        using var bus = new EnvironmentVariable("DBUS_SESSION_BUS_ADDRESS", "unix:path=/nonexistent");
        Assert.Contains("not installed", Said(new(Path.Combine(_root, "none"), TimeSpan.FromSeconds(30)), one => one.Read("k", Cancel)), StringComparison.Ordinal);
        var locked = new SecretToolKeyring(Script("echo 'the keyring is locked' >&2; exit 1"), TimeSpan.FromSeconds(30));
        Assert.Equal("the keyring is locked", Said(locked, one => one.Read("k", Cancel)));
        Assert.Equal("the keyring is locked", Said(locked, one => one.Write("k", "ours", "t")));
        Assert.Equal("secret-tool store exited with code 3", Said(new(Script("exit 3"), TimeSpan.FromSeconds(30)), one => one.Write("k", "ours", "t")));
        Assert.Equal("secret-tool clear exited with code 4", Said(new(Script("[ $1 = lookup ] || exit 4"), TimeSpan.FromSeconds(30)), one => one.Delete("k")));
        var absent = Script("echo 'The name org.freedesktop.secrets was not provided by any .service files' >&2; exit 1");
        Assert.True(Assert.Throws<KeyringUnavailableException>(() => new SecretToolKeyring(absent, TimeSpan.FromSeconds(30)).Read("k", Cancel)).NoneHere);
        Assert.False(Assert.Throws<KeyringUnavailableException>(() => locked.Read("k", Cancel)).NoneHere);
        using (var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(300)))
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            Assert.ThrowsAny<OperationCanceledException>(() => new SecretToolKeyring(Script("exec sleep 60"), TimeSpan.FromSeconds(50)).Read("k", stop.Token));
            Assert.InRange(clock.Elapsed.TotalSeconds, 0, 30);
        }

        Assert.Equal("the keyring did not answer within 1 s", Said(new(Script("exec sleep 60"), TimeSpan.FromSeconds(1)), one => one.Read("k", Cancel)));
    }

    private string Script(string text)
    {
        var file = Path.Combine(_root, "secret-tool-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(file, "#!/bin/sh\n" + text + "\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return file;
    }

    private sealed class BrokenKeyring(bool noneHere) : IRegistryKeyring
    {
        public string? Read(string cacheKey, CancellationToken cancel = default) => throw new KeyringUnavailableException("it broke") { NoneHere = noneHere };

        public void Write(string cacheKey, string registryName, string token) => throw new NotSupportedException();

        public bool Delete(string cacheKey) => throw new NotSupportedException();
    }

    private sealed class CountingKeyring(Action asked) : IRegistryKeyring
    {
        public string? Read(string cacheKey, CancellationToken cancel = default)
        {
            asked();
            return null;
        }

        public void Write(string cacheKey, string registryName, string token) => asked();

        public bool Delete(string cacheKey)
        {
            asked();
            return false;
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}

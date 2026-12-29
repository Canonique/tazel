// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Output;
using Canonique.Tazel.Packaging;
using Canonique.Tazel.Portal;
using Canonique.Tazel.Portal.RegistryProtocol;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class LoginAndPluginPublishTests
{
    private static readonly Uri LoopbackApi = new("http://127.0.0.1:18090/");
    private static readonly OutputOptions DefaultOutput = new(When.Never, When.Never, Quiet: false);

    [Fact]
    public void PortalToken_Creates_Validates_Rejects_Corrupt_And_Redacts()
    {
        var bytes = new byte[32];
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)(i * 7 + 3);
        }

        var token = PortalToken.Create(bytes);
        Assert.StartsWith("tazel_pat_", token, StringComparison.Ordinal);
        Assert.Equal(PortalToken.TotalLength, token.Length);
        Assert.True(PortalToken.TryValidate(token, out _));
        Assert.True(PortalToken.TryValidate($"  {token}\n", out _));
        Assert.Equal($"{token[..14]}...", PortalToken.Redact(token));
        Assert.Equal("<empty>", PortalToken.Redact("  "));
        Assert.Equal("<redacted>", PortalToken.Redact("tazel_pat_12"));

        Assert.Throws<ArgumentException>(() => PortalToken.Create(new byte[16]));
        Assert.False(PortalToken.TryValidate("", out _));
        Assert.False(PortalToken.TryValidate("wrong_prefix_123", out _));
        Assert.False(PortalToken.TryValidate("tazel_pat_short", out _));
        Assert.False(PortalToken.TryValidate(token[..^1] + "!", out _));

        var flipped = token[..^1] + (token[^1] == '0' ? '1' : '0');
        Assert.False(PortalToken.TryValidate(flipped, out var reason));
        Assert.Contains("checksum", reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PortalCredentials_Stores_Mode0600_And_Prefers_Environment()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"tazel-creds-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var storePath = Path.Combine(tempDir, "credentials");
            var storedToken = MakeToken(1);
            var envToken = MakeToken(2);

            using (PortalCredentials.OverrideForTests(storePath, _ => null))
            {
                Assert.Null(PortalCredentials.Resolve(LoopbackApi));
                Assert.False(PortalCredentials.Remove(LoopbackApi));
                Assert.Throws<InvalidOperationException>(() => PortalCredentials.Save(LoopbackApi, "bad"));

                PortalCredentials.Save(LoopbackApi, storedToken);
                Assert.Equal(storedToken, PortalCredentials.Resolve(LoopbackApi));

                if (!OperatingSystem.IsWindows())
                {
                    var mode = File.GetUnixFileMode(storePath);
                    Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
                }

                var otherApi = new Uri("https://other.tazel.net");
                PortalCredentials.Save(otherApi, envToken);
                Assert.True(PortalCredentials.Remove(LoopbackApi));
                Assert.Null(PortalCredentials.Resolve(LoopbackApi));
                Assert.Equal(envToken, PortalCredentials.Resolve(otherApi));
                Assert.True(PortalCredentials.Remove(otherApi));
                Assert.False(File.Exists(storePath));
            }

            Assert.Equal("TAZEL_PAT_KEY", PortalCredentials.EnvironmentVariable);

            using (PortalCredentials.OverrideForTests(storePath, name => name == "TAZEL_PAT_KEY" ? envToken : null))
            {
                Assert.Equal(envToken, PortalCredentials.Resolve(LoopbackApi));
            }

            using (PortalCredentials.OverrideForTests(storePath, name => name == PortalCredentials.EnvironmentVariable ? "tazel_pat_bad" : null))
            {
                Assert.Throws<InvalidOperationException>(() => PortalCredentials.Resolve(LoopbackApi));
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void CommandLine_Parses_Login_Logout_And_Plugins_Publish_Flags()
    {
        var login = Assert.IsType<LoginCommand>(CommandLine.Parse(["login", "--api", "https://api.example.test"]));
        Assert.Equal("https://api.example.test/", login.ApiAddress?.ToString());
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["login", "tazel_pat_secret"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["login", "--api", "not-a-uri"]));

        var logout = Assert.IsType<LogoutCommand>(CommandLine.Parse(["logout"]));
        Assert.Null(logout.ApiAddress);
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["logout", "extra"]));

        var push = Assert.IsType<PluginsCommand>(CommandLine.Parse(["plugins", "push", "--", "--weird.tazel.tar.xz"]));
        Assert.Equal(PluginsAction.Push, push.Action);
        Assert.Equal("--weird.tazel.tar.xz", push.Argument);
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["plugins", "push"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["plugins", "push", "a.tazel.tar.xz", "--reason", "no"]));

        var yank = Assert.IsType<PluginsCommand>(CommandLine.Parse(["plugins", "yank", "--reason", "broken", "com.example.plugins.sample@1.0.0"]));
        Assert.Equal(PluginsAction.Yank, yank.Action);
        Assert.Equal("broken", yank.Reason);
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["plugins", "yank", "com.example.plugins.sample@1.0.0"]));

        var unyank = Assert.IsType<PluginsCommand>(CommandLine.Parse(["plugins", "unyank", "com.example.plugins.sample@1.0.0"]));
        Assert.Equal(PluginsAction.Unyank, unyank.Action);
        Assert.Equal("com.example.plugins.sample@1.0.0", unyank.Argument);
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["plugins", "unyank", "com.example.plugins.sample", "1.0.0"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["plugins", "yank", "--reason", "broken", "com.example.plugins.sample", "1.0.0"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["plugins", "unyank", "--reason", "nope", "com.example.plugins.sample@1.0.0"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["plugins", "trusted", "--api", "https://api.example.test"]));
    }

    [Fact]
    public void AuthCommands_Login_And_Logout_Work_With_Piped_Stdin()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"tazel-authcmd-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var storePath = Path.Combine(tempDir, "credentials");
            var token = MakeToken(9);
            var reporter = CreateReporter();

            using (PortalCredentials.OverrideForTests(storePath, _ => null))
            {
                using var emptyReader = new StringReader("");
                Assert.Equal(2, new AuthCommands(reporter, emptyReader).Login(new LoginCommand(DefaultOutput, LoopbackApi)));

                using var badReader = new StringReader("not-a-token\n");
                Assert.Equal(2, new AuthCommands(reporter, badReader).Login(new LoginCommand(DefaultOutput, LoopbackApi)));

                using var goodReader = new StringReader($"{token}\n");
                Assert.Equal(0, new AuthCommands(reporter, goodReader).Login(new LoginCommand(DefaultOutput, LoopbackApi)));
                Assert.Equal(token, PortalCredentials.Resolve(LoopbackApi));

                Assert.Equal(0, new AuthCommands(reporter).Logout(new LogoutCommand(DefaultOutput, LoopbackApi)));
                Assert.Null(PortalCredentials.Resolve(LoopbackApi));
                Assert.Equal(0, new AuthCommands(reporter).Logout(new LogoutCommand(DefaultOutput, LoopbackApi)));
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("--sbom", "no.cdx.json", "no.cdx.json is not a file")]
    [InlineData("--manifest", "no.json", "no.json is not a file")]
    [InlineData("--manifest", "null.json", "null.json is not a valid plugin manifest")]
    public async Task APushWithAFileThatCannotBeUsedSendsNothing(string option, string file, string said)
    {
        var directory = Directory.CreateTempSubdirectory("tazel-push-").FullName;
        try
        {
            var archive = CreateSamplePluginArchive(directory);
            await File.WriteAllTextAsync(Path.Combine(directory, "null.json"), "null", TestContext.Current.CancellationToken);
            using var handler = new StubHandler(request => throw new InvalidOperationException("sent " + request.RequestUri));
            using var writer = new StringWriter();
            var reporter = new Reporter(MessageFormat.ScriptFriendlyStdio, writer, When.Never, quiet: false, When.Never);
            var commands = new PluginsCommands(reporter, directory, "0.8.0", handler);
            using var credentials = PortalCredentials.OverrideForTests(Path.Combine(directory, "credentials"), _ => MakeToken(7));
            var push = new PluginsCommand(DefaultOutput, PluginsAction.Push, archive, false, ApiAddress: LoopbackApi,
                SbomPath: option == "--sbom" ? file : null, ManifestPath: option == "--manifest" ? file : null);

            var status = await commands.RunAsync(push, TestContext.Current.CancellationToken);

            Assert.Equal(1, status);
            Assert.Contains(said, writer.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task PluginsCommands_Push_Yank_Unyank_EndToEnd_And_Validation()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), $"tazel-plugpub-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var archivePath = CreateSamplePluginArchive(tempDir);
            var sbomPath = Path.Combine(tempDir, "sample.cdx.json");
            var sbomText = "{\"bomFormat\":\"CycloneDX\",\"specVersion\":\"1.6\"}";
            await File.WriteAllTextAsync(sbomPath, sbomText, Encoding.UTF8, ct);

            var storePath = Path.Combine(tempDir, "credentials");
            var token = MakeToken(42);
            var seen = new List<string>();
            using var handler = new StubHandler(req =>
            {
                seen.Add($"{req.Method} {req.RequestUri!.AbsolutePath}");
                Assert.Equal($"Bearer {token}", req.Headers.Authorization?.ToString());
                return new HttpResponseMessage(HttpStatusCode.Created);
            });

            var reporter = CreateReporter();
            var cmds = new PluginsCommands(reporter, tempDir, "0.8.0", handler);

            using (PortalCredentials.OverrideForTests(storePath, _ => null))
            {
                Assert.Equal(1, await cmds.RunAsync(new PluginsCommand(DefaultOutput, PluginsAction.Push, archivePath, false, ApiAddress: LoopbackApi), ct));
                Assert.Equal(1, await cmds.RunAsync(new PluginsCommand(DefaultOutput, PluginsAction.Push, "missing.tazel.tar.xz", false, ApiAddress: LoopbackApi), ct));

                PortalCredentials.Save(LoopbackApi, token);
                Assert.Equal(0, await cmds.RunAsync(new PluginsCommand(DefaultOutput, PluginsAction.Push, archivePath, false, ApiAddress: LoopbackApi, SbomPath: sbomPath), ct));

                var manifestPath = WriteExplicitManifest(tempDir, archivePath);
                Assert.Equal(0, await cmds.RunAsync(new PluginsCommand(DefaultOutput, PluginsAction.Push, archivePath, false, ApiAddress: LoopbackApi, ManifestPath: manifestPath), ct));

                var moduleManifestPath = WriteExplicitManifest(tempDir, archivePath, RegistryProtocolConstants.ModuleKind, "module-manifest.json");
                Assert.Equal(1, await cmds.RunAsync(new PluginsCommand(DefaultOutput, PluginsAction.Push, archivePath, false, ApiAddress: LoopbackApi, ManifestPath: moduleManifestPath), ct));

                Assert.Equal(0, await cmds.RunAsync(new PluginsCommand(DefaultOutput, PluginsAction.Yank, "com.example.plugins.sample@1.0.0", false, Reason: "superseded", ApiAddress: LoopbackApi), ct));
                Assert.Equal(0, await cmds.RunAsync(new PluginsCommand(DefaultOutput, PluginsAction.Unyank, "com.example.plugins.sample@1.0.0", false, ApiAddress: LoopbackApi), ct));
                Assert.Equal(1, await cmds.RunAsync(new PluginsCommand(DefaultOutput, PluginsAction.Yank, "bad-id@1.0.0", false, Reason: "x", ApiAddress: LoopbackApi), ct));
            }

            Assert.Contains("POST /v1/portal/registry/push", seen);
            Assert.Contains("POST /v1/portal/registry/yank", seen);
            Assert.Contains("POST /v1/portal/registry/unyank", seen);

            Assert.Throws<RegistryProtocolException>(() => PluginsCommands.ParsePluginTarget("com.example.plugins.sample"));
            Assert.Throws<RegistryProtocolException>(() => PluginsCommands.ParsePluginTarget("com.example.plugins.sample@1.0.0@extra"));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static string CreateSamplePluginArchive(string tempDir)
    {
        var srcDir = Path.Combine(tempDir, "src");
        Directory.CreateDirectory(srcDir);
        // The plugin API of this Tazel: before 1.0.0 a plugin of another MINOR is refused.
        var api = typeof(Canonique.Tazel.PluginApi.ITazelPlugin).Assembly.GetName().Version!.ToString(3);
        var manifest = new TazelPluginManifest("com.example.plugins", "sample", "1.0.0", api, "Sample.dll");
        File.WriteAllText(Path.Combine(srcDir, TazelPluginManifest.FileName), manifest.ToJson(), Encoding.UTF8);
        File.WriteAllBytes(Path.Combine(srcDir, "Sample.dll"), [0x4D, 0x5A, 0x90, 0x00]);

        var archivePath = Path.Combine(tempDir, "com.example.plugins.sample-1.0.0.tazel.tar.xz");
        TazelPackageArchive.Write(srcDir, "com.example.plugins.sample-1.0.0", archivePath, [TazelPluginManifest.FileName, "Sample.dll"]);
        return archivePath;
    }

    private static string WriteExplicitManifest(
        string tempDir,
        string archivePath,
        string kind = "plugin",
        string fileName = "manifest.json")
    {
        var bytes = File.ReadAllBytes(archivePath);
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var isPlugin = kind == RegistryProtocolConstants.PluginKind;
        var manifest = new RegistryManifest(
            RegistryProtocolConstants.ManifestSchema,
            1,
            kind,
            "com.example.plugins",
            "sample",
            "1.0.0",
            "Sample plugin.",
            "MIT",
            ["Jane Doe"],
            null,
            null,
            "[0.7.0, )",
            [],
            [new RegistryFileEntry("archive", Path.GetFileName(archivePath), bytes.Length, sha)],
            PluginApi: isPlugin ? "[0.7.0, 1.0.0)" : null,
            RunsPrograms: isPlugin ? false : null);
        var path = Path.Combine(tempDir, fileName);
        File.WriteAllText(path, JsonSerializer.Serialize(manifest, RegistryProtocolJson.Options), Encoding.UTF8);
        return path;
    }

    private static string MakeToken(byte seed)
    {
        var data = new byte[32];
        for (var i = 0; i < data.Length; i++)
        {
            data[i] = (byte)(seed + i * 3);
        }

        return PortalToken.Create(data);
    }

    private static Reporter CreateReporter() =>
        new(MessageFormat.ScriptFriendlyStdio, new StringWriter(), When.Never, quiet: false, When.Never);

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}

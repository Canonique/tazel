// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Portal;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>
/// Commands whose answer or question goes through the process's own standard streams, so each runs as another tazel.
/// </summary>
public sealed class StandardStreamCommandTests
{
    private static async Task<(int Status, byte[] Output, string Error)> TazelAsync(
        string directory, IReadOnlyDictionary<string, string?> environment, string? input, params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet", ["exec", Path.Combine(AppContext.BaseDirectory, "tazel.dll"), "--color", "never", .. arguments])
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var (name, value) in environment)
        {
            if (value is null)
            {
                start.Environment.Remove(name);
            }
            else
            {
                start.Environment[name] = value;
            }
        }

        using var process = Process.Start(start)!;
        await process.StandardInput.WriteAsync(input);
        process.StandardInput.Close();
        using var output = new MemoryStream();
        var reading = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.StandardOutput.BaseStream.CopyToAsync(output, TestContext.Current.CancellationToken);
        var error = await reading;
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        return (process.ExitCode, output.ToArray(), error);
    }

    private static readonly Dictionary<string, string?> Unchanged = [];

    [Fact]
    public async Task MachineReadableCliWritesTheSameBytesToStandardOutputAsToAFile()
    {
        using var module = new TemporaryModule();
        foreach (var format in new[] { "json", "proto" })
        {
            var (status, output, error) = await TazelAsync(
                module.Root, Unchanged, null, "machine-readable", "cli", "--format", format);
            Assert.True(status == 0, error);
            (status, var said) = await module.TazelAsync(".", "machine-readable", "cli", "--format", format, "--output", "cli." + format);
            Assert.True(status == 0, said);
            Assert.Equal(await File.ReadAllBytesAsync(Path.Combine(module.Root, "cli." + format), TestContext.Current.CancellationToken), output);
        }
    }

    [Fact]
    public async Task DocumentationIsPureMarkdownOnStandardOutput()
    {
        using var module = new TemporaryModule();

        var (status, output, error) = await TazelAsync(module.Root, Unchanged, null, "doc", "cli", "build");

        Assert.True(status == 0, error);
        Assert.Equal(Documentation.Render("cli", ["build"], HelpLength.Medium), System.Text.Encoding.UTF8.GetString(output));
        Assert.Empty(error);
    }

    [Fact]
    public async Task ATokenPipedToLoginIsStoredAndLogoutRemovesIt()
    {
        using var module = new TemporaryModule();
        var environment = new Dictionary<string, string?>
        {
            ["TAZEL_HOME"] = Path.Combine(module.Root, "home"),
            [PortalCredentials.EnvironmentVariable] = null,
        };
        var token = PortalToken.Create(new byte[32]);
        var store = Path.Combine(module.Root, "home", "User", PortalCredentials.FileName);

        var (status, output, error) = await TazelAsync(module.Root, environment, "", "login", "--api", "https://portal.example.test");
        Assert.Equal(2, status);
        Assert.Contains("no token provided on standard input", System.Text.Encoding.UTF8.GetString(output) + error, StringComparison.Ordinal);

        (status, output, error) = await TazelAsync(module.Root, environment, token + "\n", "login", "--api", "https://portal.example.test");
        Assert.True(status == 0, error);
        var said = System.Text.Encoding.UTF8.GetString(output) + error;
        Assert.Contains("signed in to https://portal.example.test", said, StringComparison.Ordinal);
        Assert.DoesNotContain(token, said, StringComparison.Ordinal);
        Assert.Contains(token, await File.ReadAllTextAsync(store, TestContext.Current.CancellationToken), StringComparison.Ordinal);

        (status, output, error) = await TazelAsync(module.Root, environment, null, "logout", "--api", "https://portal.example.test");
        Assert.True(status == 0, error);
        Assert.Contains("signed out of https://portal.example.test", System.Text.Encoding.UTF8.GetString(output) + error, StringComparison.Ordinal);
        Assert.DoesNotContain(token, File.Exists(store) ? await File.ReadAllTextAsync(store, TestContext.Current.CancellationToken) : "", StringComparison.Ordinal);
    }
}

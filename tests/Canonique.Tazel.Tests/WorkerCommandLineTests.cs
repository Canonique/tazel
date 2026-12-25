// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Dsl.Configuration;
using Canonique.Tazel.MicroVM;
using Canonique.Tazel.Output;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary><c>tazel ferme worker</c> as the command line starts it, up to where it would call its Ferme.</summary>
[Collection(nameof(TazelHomeCollection))]
public sealed class WorkerCommandLineTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tazel-worker-command-").FullName;
    private readonly string? _home = Environment.GetEnvironmentVariable(TazelHome.Variable);

    public WorkerCommandLineTests() => Environment.SetEnvironmentVariable(TazelHome.Variable, _root);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(TazelHome.Variable, _home);
        Directory.Delete(_root, recursive: true);
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private async Task<string> RefusedAsync(params string[] options)
    {
        var reporter = new Reporter(MessageFormat.ScriptFriendlyStdio, TextWriter.Null, When.Never, false, When.Never);
        // Small enough for every machine that runs the tests.
        var command = CommandLine.Parse(["ferme", "worker", "--microvm-memory", "256", .. options]);
        Task<int> Run() => new Commands(reporter, _root).RunAsync(command, Cancel);
        if (OperatingSystem.IsLinux())
        {
            return (await Assert.ThrowsAsync<CommandLineException>(Run)).Message;
        }

        // Elsewhere the machine is what is wrong, whatever the settings say.
        return (await Assert.ThrowsAsync<MicroVMException>(Run)).Message;
    }

    private static void Says(string expected, string said) =>
        Assert.Contains(OperatingSystem.IsLinux() ? expected : "a worker runs on x86_64 Linux with KVM", said, StringComparison.Ordinal);

    [Fact]
    public async Task WithoutASettingsFileTheCommandLineHasToSayEverything()
    {
        Says("a worker needs the address of its Ferme", await RefusedAsync());
        Says("a worker needs a token", await RefusedAsync("--server", "grpcs://ferme.example.com:8980"));
    }

    [Fact]
    public async Task TheSettingsFileOfTheUserIsReadWhenNoneIsNamed()
    {
        var user = Directory.CreateDirectory(Path.Combine(_root, "User")).FullName;
        await File.WriteAllTextAsync(Path.Combine(user, "ferme_worker_options.txt"), "server: \"grpcs://ferme.example.com:8980\";\n", Cancel);
        Says("a worker needs a token", await RefusedAsync());

        // One that is named takes its place.
        var named = Path.Combine(_root, "other.txt");
        await File.WriteAllTextAsync(named, "token-file: \"t\";\n", Cancel);
        Says("a worker needs the address of its Ferme", await RefusedAsync("--options-file", named));
    }
}

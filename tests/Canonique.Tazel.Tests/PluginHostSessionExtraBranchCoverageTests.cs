// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Dsl;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Packaging;
using Canonique.Tazel.PluginApi;
using Canonique.Tazel.PluginApi.Steps;
using Canonique.Tazel.PluginHost;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class PluginHostSessionExtraBranchCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tazel-phs-cov-{Guid.NewGuid():N}");

    public PluginHostSessionExtraBranchCoverageTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // Ignore transient cleanup lock on Windows.
        }
    }

    private sealed class FakeStepContext(string root, string outDir, Func<string, StepRun> run) : IStepContext
    {
        public List<string> Logs { get; } = [];
        public string Label => "//:step";
        public string ModuleRoot => root;
        public string PackageDirectory => root;
        public string OutputDirectory => outDir;
        public IReadOnlyList<string> Inputs => [];
        public IReadOnlyDictionary<string, string> Dependencies => new Dictionary<string, string>();
        public Platform Platform => Platform.LinuxAmd64;
        public BuildMode Mode => BuildMode.Debug;
        public string? FindProgram(string name) => name == "ok" ? "/usr/bin/ok" : null;
        public Task<StepRun> RunAsync(string program, IReadOnlyList<string> arguments, string? workingDirectory, CancellationToken cancellationToken)
        {
            _ = arguments;
            _ = workingDirectory;
            _ = cancellationToken;
            return Task.FromResult(run(program));
        }

        public void Log(string message) => Logs.Add(message);
    }

    private static PreparedPlugin MakePlugin(string name, PluginCapabilities caps) =>
        new(
            new TazelPluginManifest("com.test", name, "1.0.0", "0.8.0", $"{name}.dll"),
            $"{name}.tar.xz",
            new string('a', 64),
            "/tmp/p",
            [new PluginFile($"{name}.dll", new string('b', 64)), new PluginFile("sub/x.dll", new string('c', 64))],
            caps);

    [Fact]
    public async Task StepObserverCoversTrustValidationWorkingDirectoryAndRunPaths()
    {
        var ct = TestContext.Current.CancellationToken;
        var modRoot = Path.Combine(_root, "mod");
        var outDir = Path.Combine(_root, "out");
        var outsideDir = Path.Combine(_root, "other");
        Directory.CreateDirectory(modRoot);
        Directory.CreateDirectory(outDir);
        Directory.CreateDirectory(outsideDir);

        var ctx = new FakeStepContext(modRoot, outDir, prog =>
            prog == "boom" ? throw new PluginException("step failed") : new StepRun(0, "ok-out"));

        // Untrusted: 1 plugin (singular) and 2 plugins (plural)
        var one = new PluginHostSession.StepObserver(ctx, mayRunPrograms: false, [MakePlugin("p1", PluginCapabilities.None)]);
        var r1 = await one.RunProgramAsync(new ProgramRequest(1, "sh", [], null), ct);
        Assert.Contains("is not trusted", r1.Refusal, StringComparison.Ordinal);
        Assert.Null((await one.FindProgramAsync(new FindProgramRequest(1, "ok"), ct)).Path);

        var two = new PluginHostSession.StepObserver(ctx, mayRunPrograms: false,
            [MakePlugin("p1", PluginCapabilities.None), MakePlugin("p2", PluginCapabilities.None)]);
        var r2 = await two.RunProgramAsync(new ProgramRequest(1, "sh", [], null), ct);
        Assert.Contains("are not trusted", r2.Refusal, StringComparison.Ordinal);

        // Trusted: Log, FindProgram, empty program, NUL byte, > MaxArguments
        var trusted = new PluginHostSession.StepObserver(ctx, mayRunPrograms: true, [MakePlugin("p1", PluginCapabilities.RunPrograms)]);
        trusted.Log("hello");
        Assert.Equal(["hello"], ctx.Logs);
        Assert.Equal("/usr/bin/ok", (await trusted.FindProgramAsync(new FindProgramRequest(1, "ok"), ct)).Path);

        Assert.NotNull((await trusted.RunProgramAsync(new ProgramRequest(1, "", [], null), ct)).Refusal);
        Assert.NotNull((await trusted.RunProgramAsync(new ProgramRequest(1, "sh", ["a\0b"], null), ct)).Refusal);
        var tooMany = Enumerable.Repeat("a", PluginHostSession.StepObserver.MaxArguments + 1).ToList();
        Assert.NotNull((await trusted.RunProgramAsync(new ProgramRequest(1, "sh", tooMany, null), ct)).Refusal);

        // WorkingDirectory: relative, outside, inside modRoot, inside outDir, PluginException
        Assert.Contains("outside", (await trusted.RunProgramAsync(new ProgramRequest(1, "sh", [], "rel/dir"), ct)).Refusal, StringComparison.Ordinal);
        Assert.Contains("outside", (await trusted.RunProgramAsync(new ProgramRequest(1, "sh", [], outsideDir), ct)).Refusal, StringComparison.Ordinal);

        var okMod = await trusted.RunProgramAsync(new ProgramRequest(1, "sh", [], modRoot), ct);
        Assert.Equal(0, okMod.ExitCode);
        Assert.Null(okMod.Refusal);

        var okOut = await trusted.RunProgramAsync(new ProgramRequest(1, "sh", [], outDir), ct);
        Assert.Equal(0, okOut.ExitCode);

        var err = await trusted.RunProgramAsync(new ProgramRequest(1, "boom", [], null), ct);
        Assert.Equal("step failed", err.Refusal);
    }

    [Fact]
    public async Task PluginHostSessionCoversNotStartedDisposedAndProperties()
    {
        var ct = TestContext.Current.CancellationToken;
        var plugin = MakePlugin("p1", PluginCapabilities.RunPrograms);
        Assert.Single(plugin.References);

        await using var session = new PluginHostSession(
            [plugin],
            _ => throw new InvalidOperationException("should not start"),
            _root,
            new BuildContext(BuildMode.Debug, Platform.LinuxAmd64));

        Assert.True(session.MayRunPrograms);
        Assert.Null(session.WorkerVersion);
        Assert.Single(session.References);
        Assert.Contains("com.test.p1@1.0.0", session.Identity, StringComparison.Ordinal);

        // Calling before StartAsync throws InvalidOperationException
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.RunModuleAsync("MODULE.csx", [], null, ct));

        // After DisposeAsync, calling throws PluginHostException
        await session.DisposeAsync();
        await Assert.ThrowsAsync<PluginHostException>(() => session.RunModuleAsync("MODULE.csx", [], null, ct));
    }
}

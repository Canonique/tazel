// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using Google.Protobuf;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Output;
using Canonique.Tazel.Project;
using Canonique.Tazel.Reapi;
using Xunit;
using Re = Build.Bazel.Remote.Execution.V2;
using Rpc = Google.Rpc;

namespace Canonique.Tazel.Tests;

public sealed class LogNewInitAndReapiPass8BranchCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tazel-lnr8-cov-{Guid.NewGuid():N}");
    private static readonly Version TestVersion = new(0, 7, 0);

    public LogNewInitAndReapiPass8BranchCoverageTests()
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore read-only .git objects or transient cleanup locks on Windows.
        }
    }

    [Fact]
    public void LogCommandsCoversAllDispatchArmsEmptyCacheAndWhyWalk()
    {
        var dir = Path.Combine(_root, "logmod");
        var sub = Path.Combine(dir, "pkg", "deep");
        Directory.CreateDirectory(sub);
        File.WriteAllText(Path.Combine(dir, "MODULE.csx"), """
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "demo", Name = "logm", Version = "1.0.0" });
            """);
        File.WriteAllText(Path.Combine(dir, "pkg", "BUILD.csx"), "// pkg\n");

        using var sw = new StringWriter();
        using var rep = new Reporter(MessageFormat.RichStdio, sw, When.Never, quiet: false, When.Never);
        var logs = new LogCommands(rep, sub, TestVersion);

        // Unknown action & missing why argument
        Assert.Throws<CommandLineException>(() => logs.Run((LogAction)999));
        Assert.Throws<CommandLineException>(() => logs.Run(LogAction.Why, null));

        // All read-only dispatch arms on a fresh module (empty .tazel state)
        Assert.Equal(0, logs.Run(LogAction.Workspace));
        Assert.Equal(0, logs.Run(LogAction.Cache));
        Assert.Equal(0, logs.Run(LogAction.Daemon));
        Assert.Equal(0, logs.Run(LogAction.Registries));
        Assert.Equal(0, logs.Run(LogAction.WhatRan));
        Assert.Equal(0, logs.Run(LogAction.WhatFailed));
        Assert.Equal(0, logs.Run(LogAction.WhatUp));
        Assert.Equal(0, logs.Run(LogAction.Snoop));
        Assert.Equal(0, logs.Run(LogAction.Why, ":app"));

        // Write RebuildReasons with null Was digest to hit Short(null)
        var state = Path.Combine(dir, ModuleFiles.StateDirectory);
        Directory.CreateDirectory(state);
        RebuildReasons.Write(state, [
            new RebuildReason("//pkg:app", "compile //pkg:app", RebuildCause.InputChanged, Path.Combine(dir, "a.c"), null, new string('a', 64), []),
        ]);
        Assert.Equal(0, logs.Run(LogAction.Why, ":app"));
        Assert.Contains("none -> aaaaaaaaaaaa", sw.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void NewInitCommandsCoversValidationErrorsForceGitIgnoreAndNonInteractive()
    {
        using var sw = new StringWriter();
        using var rep = new Reporter(MessageFormat.RichStdio, sw, When.Never, quiet: false, When.Never);

        var cmd = new NewInitCommands(rep, _root, prompter: (_, def) => def ?? "", interactiveOverride: true);
        // Invalid directory names for tazel new
        foreach (var bad in new[] { "", "   ", ".", "..", "a/b" })
        {
            Assert.Throws<CommandLineException>(() => cmd.New(bad, force: false));
        }

        // Non-interactive returns 1
        var nonInteractive = new NewInitCommands(rep, _root, interactiveOverride: false);
        Assert.Equal(1, nonInteractive.New("nonint", force: false));

        // Force init with existing .gitignore without trailing newline & without /.tazel, then again with /.tazel already present
        var initDir = Path.Combine(_root, "initmod");
        Directory.CreateDirectory(initDir);
        File.WriteAllText(Path.Combine(initDir, ".gitignore"), "bin/");
        var initCmd = new NewInitCommands(rep, initDir, prompter: (_, def) => def ?? "", interactiveOverride: true);
        Assert.Equal(0, initCmd.Init(force: true));
        Assert.Contains("/.tazel", File.ReadAllText(Path.Combine(initDir, ".gitignore")), StringComparison.Ordinal);

        // Second force init: /.tazel already present and .git already exists
        Assert.Equal(0, initCmd.Init(force: true));
    }

    [Fact]
    public void ReapiMessagesCoversRpcStatusCapabilitiesExecutedResultAndExecuteResponseBranches()
    {
        // RpcStatus: valid code, negative code, >16 code
        Assert.Equal(GrpcStatusCode.Ok, RpcStatus.From(new Rpc.Status { Code = 0, Message = "ok" }).Code);
        Assert.Equal(GrpcStatusCode.Unknown, RpcStatus.From(new Rpc.Status { Code = -1, Message = "neg" }).Code);
        Assert.Equal(GrpcStatusCode.Unknown, RpcStatus.From(new Rpc.Status { Code = 99, Message = "big" }).Code);

        // ServerCapabilities: empty (no low/high api, no cache, no exec) vs full (null ActionCacheUpdateCapabilities)
        var emptyCaps = ServerCapabilities.From(new Re.ServerCapabilities());
        Assert.False(emptyCaps.HasCache);
        Assert.False(emptyCaps.HasExecution);
        Assert.Equal("", emptyCaps.LowApi);
        Assert.Equal("", emptyCaps.HighApi);

        var partialCaps = ServerCapabilities.From(new Re.ServerCapabilities
        {
            LowApiVersion = new Build.Bazel.Semver.SemVer { Major = 2, Minor = 0 },
            HighApiVersion = new Build.Bazel.Semver.SemVer { Major = 2, Minor = 3 },
            CacheCapabilities = new Re.CacheCapabilities { MaxBatchTotalSizeBytes = 1024 },
            ExecutionCapabilities = new Re.ExecutionCapabilities { ExecEnabled = true, DigestFunction = Re.DigestFunction.Types.Value.Sha256 },
        });
        Assert.True(partialCaps.HasCache);
        Assert.False(partialCaps.UpdateEnabled);
        Assert.True(partialCaps.HasExecution);
        Assert.Equal("2.0", partialCaps.LowApi);
        Assert.Equal("2.3", partialCaps.HighApi);

        // ExecutedResult: raw + digest stdout/stderr, inline + non-inline output files, missing path/digest errors
        var digest = Digest.Of("hello"u8);
        var fullRes = ExecutedResult.From(new Re.ActionResult
        {
            ExitCode = 0,
            StdoutRaw = ByteString.CopyFromUtf8("out"),
            StdoutDigest = digest.ToMessage(),
            StderrRaw = ByteString.CopyFromUtf8("err"),
            StderrDigest = digest.ToMessage(),
            OutputFiles =
            {
                new Re.OutputFile { Path = "a.bin", Digest = digest.ToMessage(), IsExecutable = true, Contents = ByteString.CopyFromUtf8("hello") },
                new Re.OutputFile { Path = "b.bin", Digest = digest.ToMessage(), IsExecutable = false },
            },
        });
        Assert.Equal(2, fullRes.Files.Count);
        Assert.NotNull(fullRes.Files[0].Contents);
        Assert.Null(fullRes.Files[1].Contents);
        Assert.NotNull(fullRes.StdoutRaw);
        Assert.NotNull(fullRes.StderrDigest);

        Assert.Throws<GrpcException>(() => ExecutedResult.From(new Re.ActionResult { OutputFiles = { new Re.OutputFile { Path = "", Digest = digest.ToMessage() } } }));
        Assert.Throws<GrpcException>(() => ExecutedResult.From(new Re.ActionResult { OutputFiles = { new Re.OutputFile { Path = "a.bin" } } }));

        // ExecuteResponse: null Result & null Status vs populated Result & Status
        var emptyResp = ExecuteResponse.From(new Re.ExecuteResponse { CachedResult = false, Message = "empty" });
        Assert.Null(emptyResp.Result);
        Assert.Null(emptyResp.Status);
        var fullResp = ExecuteResponse.From(new Re.ExecuteResponse
        {
            CachedResult = true,
            Result = new Re.ActionResult { ExitCode = 0 },
            Status = new Rpc.Status { Code = 0, Message = "ok" },
        });
        Assert.NotNull(fullResp.Result);
        Assert.NotNull(fullResp.Status);
    }

    [Fact]
    public void IgnoreFileCoversCharacterClassesEscapesAndStarRuns()
    {
        var rules = Project.Ignore.IgnoreFile.Read(
            Path.Combine(_root, ".tazelignore"),
            "[^a].txt\n[!b].txt\n[\\-].txt\n[a-z].txt\n[a[].txt\n[a^].txt\n[]a].txt\n[unclosed.txt\na**b.txt\n");
        Assert.NotEmpty(rules);
    }

    [Fact]
    public async System.Threading.Tasks.Task ConfigurationCommandsCoversAllOptionsGetAndSetBranches()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Path.Combine(_root, "optmod");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "MODULE.csx"), """
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "demo", Name = "optm", Version = "1.0.0" });
            """);

        // 1. Default values for all 6 options
        var keys = new[] { "sandboxing-with-microvm", "microvm-network", "microvm-memory", "microvm-cpus", "platform", "dotnet-settings" };
        foreach (var key in keys)
        {
            using var sw = new StringWriter();
            using var rep = new Reporter(MessageFormat.RichStdio, sw, When.Never, quiet: false, When.Never);
            Assert.Equal(0, await new Commands(rep, dir).RunAsync(CommandLine.Parse(["options", "get", key]), ct));
        }

        // 2. Non-default values for all 6 options
        File.WriteAllText(Path.Combine(dir, "tazel_options.txt"), """
            sandboxing-with-microvm: true;
            microvm-network: true;
            microvm-memory: 2048;
            microvm-cpus: 2;
            platform: linux-amd64;
            dotnet-settings: ["GCSettings.LatencyMode=Batch"];
            """);
        foreach (var key in keys)
        {
            using var sw = new StringWriter();
            using var rep = new Reporter(MessageFormat.RichStdio, sw, When.Never, quiet: false, When.Never);
            Assert.Equal(0, await new Commands(rep, dir).RunAsync(CommandLine.Parse(["options", "get", key]), ct));
        }

        // 3. Replace string token value ("auto") and error on empty value ("platform:;")
        File.WriteAllText(Path.Combine(dir, "tazel_options.txt"), "microvm-memory: \"auto\";\n");
        using (var sw = new StringWriter())
        using (var rep = new Reporter(MessageFormat.RichStdio, sw, When.Never, quiet: false, When.Never))
        {
            Assert.Equal(0, await new Commands(rep, dir).RunAsync(CommandLine.Parse(["options", "update", "microvm-memory", "1024"]), ct));
        }

        File.WriteAllText(Path.Combine(dir, "tazel_options.txt"), "platform:;\n");
        using (var sw = new StringWriter())
        using (var rep = new Reporter(MessageFormat.RichStdio, sw, When.Never, quiet: false, When.Never))
        {
            await Assert.ThrowsAsync<CommandLineException>(() => new Commands(rep, dir).RunAsync(CommandLine.Parse(["options", "update", "platform", "linux-amd64"]), ct));
        }
    }
}

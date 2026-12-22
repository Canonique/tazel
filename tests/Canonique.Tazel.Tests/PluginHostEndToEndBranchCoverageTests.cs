// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

extern alias pluginhost;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using Canonique.Tazel.Dsl;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Environment;
using Canonique.Tazel.PluginApi;
using Canonique.Tazel.PluginApi.Steps;
using Xunit;
using TazelPlatform = Canonique.Tazel.Dsl.Common.Platform;
using PhApplyReq = pluginhost::Canonique.Tazel.PluginHost.ApplyPluginRequest;
using PhCodec = pluginhost::Canonique.Tazel.PluginHost.DslValueCodec;
using PhEnvReply = pluginhost::Canonique.Tazel.PluginHost.EnvironmentValueReply;
using PhEvalReq = pluginhost::Canonique.Tazel.PluginHost.EvaluateRequest;
using PhFailureKind = pluginhost::Canonique.Tazel.PluginHost.FailureKind;
using PhFile = pluginhost::Canonique.Tazel.PluginHost.PluginFile;
using PhFindReply = pluginhost::Canonique.Tazel.PluginHost.FindProgramReply;
using PhHello = pluginhost::Canonique.Tazel.PluginHost.HelloMessage;
using PhKind = pluginhost::Canonique.Tazel.PluginHost.PluginHostMessageKind;
using PhLoadReq = pluginhost::Canonique.Tazel.PluginHost.LoadPluginRequest;
using PhLoading = pluginhost::Canonique.Tazel.PluginHost.PluginLoading;
using PhProgReply = pluginhost::Canonique.Tazel.PluginHost.ProgramReply;
using PhProto = pluginhost::Canonique.Tazel.PluginHost.PluginHostProtocol;
using PhRefusedEx = pluginhost::Canonique.Tazel.PluginHost.PluginRefusedException;
using PhRunStep = pluginhost::Canonique.Tazel.PluginHost.RunStepRequest;
using PhScriptKind = pluginhost::Canonique.Tazel.PluginHost.ScriptKind;
using PhServer = pluginhost::Canonique.Tazel.PluginHost.PluginHostServer;
using PhStepOutcome = pluginhost::Canonique.Tazel.PluginHost.StepOutcome;

namespace Canonique.Tazel.Tests;

public sealed class PluginHostEndToEndBranchCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tazel-ph-e2e-" + Guid.NewGuid().ToString("N"));

    public PluginHostEndToEndBranchCoverageTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Collectible AssemblyLoadContext may still hold a file lock on Windows until GC completes.
            }
        }
    }

    [Fact]
    public async Task PluginHostServerLoadsAppliesEvaluatesAndRunsStepsInProcess()
    {
        var ct = TestContext.Current.CancellationToken;
        var builtInPlatform = PlatformWire.Encode(TazelPlatform.LinuxAmd64);

        // Compile a plugin without parameterless constructor -> PluginLoading.EntryType refuses it.
        var noCtorDir = Path.Combine(_root, "noctor");
        Directory.CreateDirectory(noCtorDir);
        var noCtorDll = Path.Combine(noCtorDir, "NoCtor.dll");
        CompileAssembly("NoCtor", """
            using Canonique.Tazel.PluginApi;
            public sealed class BadPlugin : ITazelPlugin
            {
                public BadPlugin(int x) { }
                public void Apply(IPluginContext context) { }
            }
            """, noCtorDll);
        Assert.Throws<PhRefusedEx>(() => PhLoading.Load(
            new PhLoadReq("bad", "g", "n", "1.0", noCtorDir, "NoCtor.dll", [new PhFile("NoCtor.dll", Sha256(noCtorDll))])));

        // Compile a valid plugin that exercises Import (valid, duplicate, invalid), Status, PluginException, and generic throw.
        var okDir = Path.Combine(_root, "okplugin");
        Directory.CreateDirectory(okDir);
        var okDll = Path.Combine(okDir, "OkPlugin.dll");
        CompileAssembly("OkPlugin", """
            using System;
            using Canonique.Tazel.PluginApi;
            public sealed class GoodPlugin : ITazelPlugin
            {
                public void Apply(IPluginContext context)
                {
                    if (context.ModuleRoot == "/bad-ns")
                    {
                        context.Import("bad..ns");
                    }
                    else if (context.ModuleRoot == "/throw-plugin")
                    {
                        throw new PluginException("reported failure");
                    }
                    else if (context.ModuleRoot == "/throw-generic")
                    {
                        throw new InvalidOperationException("boom");
                    }

                    context.Import("Good.Ns");
                    context.Import("Good.Ns");
                    context.Status($"applied {context.Group}.{context.Name}@{context.Version} on {context.Platform}");
                }
            }
            """, okDll);
        var okSha = Sha256(okDll);

        // Compile BUILD.csx scripts:
        // 1. Env lookup + Step declaration exercising Log, FindProgram, RunAsync (ok & refusal), PluginException, generic throw, cancel.
        var scriptStep = CompileBuildScript("""
            var envVal = GetEnvironment.From("MY_KEY");
            Step.Declare("s_ok", new()
            {
                Inputs = [],
                Outputs = [],
                Run = async (ctx, cancel) =>
                {
                    ctx.Log($"label={ctx.Label} root={ctx.ModuleRoot} pkg={ctx.PackageDirectory} out={ctx.OutputDirectory} mode={ctx.Mode} plat={ctx.Platform} env={envVal}");
                    _ = ctx.FindProgram("sh");
                    var res = await ctx.RunAsync("sh", ["-c", "echo hi"], null, cancel);
                    ctx.Log($"exit={res.ExitCode}");
                },
            });
            Step.Declare("s_refuse", new()
            {
                Inputs = [],
                Outputs = [],
                Run = async (ctx, cancel) => { await ctx.RunAsync("blocked", [], null, cancel); },
            });
            Step.Declare("s_throw", new()
            {
                Inputs = [],
                Outputs = [],
                Run = (_, _) => throw new InvalidOperationException("step boom"),
            });
            Step.Declare("s_cancel", new()
            {
                Inputs = [],
                Outputs = [],
                Run = async (_, cancel) => { await Task.Delay(TimeSpan.FromSeconds(30), cancel); },
            });
            """);

        var scriptDslErr = CompileBuildScript("""throw new DslException("dsl err");""");
        var scriptGenericErr = CompileBuildScript("""throw new InvalidOperationException("script boom");""");
        var scriptEnvErr = CompileBuildScript("""_ = GetEnvironment.From("ERR_KEY");""");

        await RunServerAsync(async (client, serverTask) =>
        {
            await PhProto.WriteAsync(client, PhKind.Hello, 0,
                PhProto.Encode(new PhHello(1, 1, PhServer.PluginApi, PhCodec.Schema)), ct);
            Assert.Equal(PhKind.Welcome, (await PhProto.ReadAsync(client, ct))!.Value.Kind);

            // Load valid plugin, then duplicate load -> Failed(Refused)
            var loadReq = new PhLoadReq("ok", "g", "n", "1.0", okDir, "OkPlugin.dll", [new PhFile("OkPlugin.dll", okSha)]);
            await PhProto.WriteAsync(client, PhKind.LoadPlugin, 1, PhProto.Encode(loadReq), ct);
            Assert.Equal(PhKind.Loaded, (await PhProto.ReadAsync(client, ct))!.Value.Kind);

            await PhProto.WriteAsync(client, PhKind.LoadPlugin, 2, PhProto.Encode(loadReq), ct);
            Assert.Equal(PhKind.Failed, (await PhProto.ReadAsync(client, ct))!.Value.Kind);

            // Apply: ok (emits Status then Applied), bad-ns, throw-plugin, throw-generic
            await PhProto.WriteAsync(client, PhKind.ApplyPlugin, 3, PhProto.Encode(new PhApplyReq("ok", builtInPlatform, 0, "/ok")), ct);
            Assert.Equal(PhKind.Status, (await PhProto.ReadAsync(client, ct))!.Value.Kind);
            var applied = await PhProto.ReadAsync(client, ct);
            Assert.Equal(PhKind.Applied, applied!.Value.Kind);
            Assert.Equal(["Good.Ns"], PhProto.DecodeApplied(applied.Value.Body).Imports);

            foreach (var (id, root, expected) in new[]
            {
                (4u, "/bad-ns", PhFailureKind.Reported),
                (5u, "/throw-plugin", PhFailureKind.Reported),
                (6u, "/throw-generic", PhFailureKind.Threw),
            })
            {
                await PhProto.WriteAsync(client, PhKind.ApplyPlugin, id, PhProto.Encode(new PhApplyReq("ok", builtInPlatform, 0, root)), ct);
                var rep = await PhProto.ReadAsync(client, ct);
                Assert.Equal(PhKind.Failed, rep!.Value.Kind);
                Assert.Equal(expected, PhProto.DecodeFailed(rep.Value.Body).Kind);
            }

            // Evaluate scriptStep -> handles GetEnvironmentValue callback -> returns 4 steps
            await PhProto.WriteAsync(client, PhKind.Evaluate, 10,
                PhProto.Encode(new PhEvalReq(PhScriptKind.Build, "BUILD.csx", "", scriptStep, builtInPlatform, 0, ["ok"], [])), ct);
            var envReqMsg = await PhProto.ReadAsync(client, ct);
            Assert.Equal(PhKind.GetEnvironmentValue, envReqMsg!.Value.Kind);
            await PhProto.WriteAsync(client, PhKind.EnvironmentValueResult, envReqMsg.Value.Id, PhProto.Encode(new PhEnvReply("val1", null)), ct);
            var evalRepMsg = await PhProto.ReadAsync(client, ct);
            Assert.Equal(PhKind.Evaluated, evalRepMsg!.Value.Kind);
            var evaluated = PhProto.DecodeEvaluated(evalRepMsg.Value.Body);
            Assert.Equal(4, evaluated.Targets.Count);

            // Evaluate error scripts: DslException, generic throw, RemoteEnvironment error
            await PhProto.WriteAsync(client, PhKind.Evaluate, 11,
                PhProto.Encode(new PhEvalReq(PhScriptKind.Build, "BUILD.csx", "", scriptDslErr, builtInPlatform, 0, [], [])), ct);
            Assert.Equal(PhFailureKind.Reported, PhProto.DecodeFailed((await PhProto.ReadAsync(client, ct))!.Value.Body).Kind);

            await PhProto.WriteAsync(client, PhKind.Evaluate, 12,
                PhProto.Encode(new PhEvalReq(PhScriptKind.Build, "BUILD.csx", "", scriptGenericErr, builtInPlatform, 0, [], [])), ct);
            Assert.Equal(PhFailureKind.Threw, PhProto.DecodeFailed((await PhProto.ReadAsync(client, ct))!.Value.Body).Kind);

            await PhProto.WriteAsync(client, PhKind.Evaluate, 13,
                PhProto.Encode(new PhEvalReq(PhScriptKind.Build, "BUILD.csx", "", scriptEnvErr, builtInPlatform, 0, [], [])), ct);
            var envErrReq = await PhProto.ReadAsync(client, ct);
            await PhProto.WriteAsync(client, PhKind.EnvironmentValueResult, envErrReq!.Value.Id, PhProto.Encode(new PhEnvReply(null, "env bad")), ct);
            Assert.Equal(PhFailureKind.Reported, PhProto.DecodeFailed((await PhProto.ReadAsync(client, ct))!.Value.Body).Kind);

            // RunStep 1: s_ok (Log -> FindProgram -> RunProgram ok -> Log -> StepDone Succeeded)
            var hOk = evaluated.Targets[0].StepHandle;
            await PhProto.WriteAsync(client, PhKind.RunStep, 20,
                PhProto.Encode(new PhRunStep(hOk, "//:s_ok", "/m", "/p", "/o", [], new Dictionary<string, string>(), builtInPlatform, 0, [])), ct);
            Assert.Equal(PhKind.Log, (await PhProto.ReadAsync(client, ct))!.Value.Kind);
            var findMsg = await PhProto.ReadAsync(client, ct);
            Assert.Equal(PhKind.FindProgram, findMsg!.Value.Kind);
            await PhProto.WriteAsync(client, PhKind.FindProgramResult, findMsg.Value.Id, PhProto.Encode(new PhFindReply("/bin/sh")), ct);
            var progMsg = await PhProto.ReadAsync(client, ct);
            Assert.Equal(PhKind.RunProgram, progMsg!.Value.Kind);
            await PhProto.WriteAsync(client, PhKind.ProgramResult, progMsg.Value.Id, PhProto.Encode(new PhProgReply(0, "hi", null)), ct);
            Assert.Equal(PhKind.Log, (await PhProto.ReadAsync(client, ct))!.Value.Kind);
            Assert.Equal(PhStepOutcome.Succeeded, PhProto.DecodeStepDone((await PhProto.ReadAsync(client, ct))!.Value.Body).Outcome);

            // RunStep 2: s_refuse (RunProgram returns refusal -> PluginException -> StepDone Reported)
            var hRef = evaluated.Targets[1].StepHandle;
            await PhProto.WriteAsync(client, PhKind.RunStep, 21,
                PhProto.Encode(new PhRunStep(hRef, "//:s_refuse", "/m", "/p", "/o", [], new Dictionary<string, string>(), builtInPlatform, 0, [])), ct);
            var progRef = await PhProto.ReadAsync(client, ct);
            await PhProto.WriteAsync(client, PhKind.ProgramResult, progRef!.Value.Id, PhProto.Encode(new PhProgReply(0, "", "denied")), ct);
            Assert.Equal(PhStepOutcome.Reported, PhProto.DecodeStepDone((await PhProto.ReadAsync(client, ct))!.Value.Body).Outcome);

            // RunStep 3: s_throw -> StepDone Threw
            var hThrow = evaluated.Targets[2].StepHandle;
            await PhProto.WriteAsync(client, PhKind.RunStep, 22,
                PhProto.Encode(new PhRunStep(hThrow, "//:s_throw", "/m", "/p", "/o", [], new Dictionary<string, string>(), builtInPlatform, 0, [])), ct);
            Assert.Equal(PhStepOutcome.Threw, PhProto.DecodeStepDone((await PhProto.ReadAsync(client, ct))!.Value.Body).Outcome);

            // RunStep 4: s_cancel + Cancel -> StepDone Canceled
            var hCancel = evaluated.Targets[3].StepHandle;
            await PhProto.WriteAsync(client, PhKind.RunStep, 23,
                PhProto.Encode(new PhRunStep(hCancel, "//:s_cancel", "/m", "/p", "/o", [], new Dictionary<string, string>(), builtInPlatform, 0, [])), ct);
            await Task.Delay(50, ct);
            await PhProto.WriteAsync(client, PhKind.Cancel, 23, ReadOnlyMemory<byte>.Empty, ct);
            Assert.Equal(PhStepOutcome.Canceled, PhProto.DecodeStepDone((await PhProto.ReadAsync(client, ct))!.Value.Body).Outcome);

            await PhProto.WriteAsync(client, PhKind.Shutdown, 0, ReadOnlyMemory<byte>.Empty, ct);
            Assert.Equal(0, await serverTask);
        }, ct);
    }

    private static void CompileAssembly(string name, string source, string outputPath)
    {
        var refs = new[]
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Console).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(ITazelPlugin).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(TazelPlatform).Assembly.Location),
            MetadataReference.CreateFromFile(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "System.Runtime.dll")),
        };
        var comp = CSharpCompilation.Create(
            name,
            [CSharpSyntaxTree.ParseText(source)],
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var res = comp.Emit(outputPath);
        Assert.True(res.Success, string.Join("\n", res.Diagnostics));
    }

    private static byte[] CompileBuildScript(string source)
    {
        var options = ScriptOptions.Default
            .AddReferences(
                typeof(object).Assembly,
                typeof(Enumerable).Assembly,
                typeof(DslException).Assembly,
                typeof(ITazelPlugin).Assembly)
            .AddImports(
                "System",
                "System.Collections.Generic",
                "System.Threading.Tasks",
                "Canonique.Tazel.Dsl",
                "Canonique.Tazel.Dsl.Build.Prelude",
                "Canonique.Tazel.Dsl.Common",
                "Canonique.Tazel.Dsl.Environment",
                "Canonique.Tazel.PluginApi",
                "Canonique.Tazel.PluginApi.Steps");
        var script = CSharpScript.Create(source, options, typeof(BuildGlobals));
        using var ms = new MemoryStream();
        var res = script.GetCompilation().Emit(ms);
        Assert.True(res.Success, string.Join("\n", res.Diagnostics));
        return ms.ToArray();
    }

    private static async Task RunServerAsync(Func<NetworkStream, Task<int>, Task> body, CancellationToken ct)
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        var port = ((IPEndPoint)listener.LocalEndPoint!).Port;
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var accept = listener.AcceptAsync(ct);
        await client.ConnectAsync(IPAddress.Loopback, port, ct);
        using var serverSock = await accept;
        using var clientStream = new NetworkStream(client, ownsSocket: false);
        using var serverStream = new NetworkStream(serverSock, ownsSocket: false);
        var server = new PhServer(serverStream, serverStream, TextWriter.Null);
        var serverTask = Task.Run(() => server.RunAsync(ct), ct);
        await body(clientStream, serverTask);
    }

    private static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }
}

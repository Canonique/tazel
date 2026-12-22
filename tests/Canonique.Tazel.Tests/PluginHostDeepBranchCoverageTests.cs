// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

extern alias pluginhost;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Scripting;
using Canonique.Tazel.Dsl;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.PluginApi;
using Xunit;
using PhApplyReq = pluginhost::Canonique.Tazel.PluginHost.ApplyPluginRequest;
using PhCodec = pluginhost::Canonique.Tazel.PluginHost.DslValueCodec;
using PhContext = pluginhost::Canonique.Tazel.PluginHost.PluginLoadContext;
using PhEnvReply = pluginhost::Canonique.Tazel.PluginHost.EnvironmentValueReply;
using PhEvalReq = pluginhost::Canonique.Tazel.PluginHost.EvaluateRequest;
using PhFailureKind = pluginhost::Canonique.Tazel.PluginHost.FailureKind;
using PhFile = pluginhost::Canonique.Tazel.PluginHost.PluginFile;
using PhHello = pluginhost::Canonique.Tazel.PluginHost.HelloMessage;
using PhKind = pluginhost::Canonique.Tazel.PluginHost.PluginHostMessageKind;
using PhLoadReq = pluginhost::Canonique.Tazel.PluginHost.LoadPluginRequest;
using PhLoading = pluginhost::Canonique.Tazel.PluginHost.PluginLoading;
using PhProto = pluginhost::Canonique.Tazel.PluginHost.PluginHostProtocol;
using PhRunStep = pluginhost::Canonique.Tazel.PluginHost.RunStepRequest;
using PhScriptKind = pluginhost::Canonique.Tazel.PluginHost.ScriptKind;
using PhServer = pluginhost::Canonique.Tazel.PluginHost.PluginHostServer;
using PhStepOutcome = pluginhost::Canonique.Tazel.PluginHost.StepOutcome;
using TazelPlatform = Canonique.Tazel.Dsl.Common.Platform;

namespace Canonique.Tazel.Tests;

public sealed class PluginHostDeepBranchCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tazel-ph-deep-" + Guid.NewGuid().ToString("N"));

    public PluginHostDeepBranchCoverageTests() => Directory.CreateDirectory(_root);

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
    public void ComputeRuntimeIdentifiersAndNestedSubdirAndNativeLookupCoverAllBranches()
    {
        Assert.Contains("win-x64", PhContext.ComputeRuntimeIdentifiers(Architecture.X64, "win10-x64", "Windows", true, false, false, false));
        Assert.Contains("osx-arm64", PhContext.ComputeRuntimeIdentifiers(Architecture.Arm64, "osx.15-arm64", "Darwin", false, true, false, false));
        Assert.Contains("freebsd-x86", PhContext.ComputeRuntimeIdentifiers(Architecture.X86, "freebsd-x86", "FreeBSD", false, false, true, false));
        Assert.Contains("linux-musl-arm", PhContext.ComputeRuntimeIdentifiers(Architecture.Arm, "alpine-musl-arm", "Linux", false, false, false, true));
        Assert.Contains("linux-wasm", PhContext.ComputeRuntimeIdentifiers(Architecture.Wasm, "linux-wasm", "Linux", false, false, false, true));
        Assert.Contains("openbsd-x64", PhContext.ComputeRuntimeIdentifiers(Architecture.X64, "openbsd-x64", "OpenBSD 7.6", false, false, false, false));

        // Nested regular subdirectory (exercises AnyLinkBetween non-symlink loop) + valid plugin + native lookup hit
        var dir = Path.Combine(_root, "nested");
        var sub = Path.Combine(dir, "assets", "sub");
        Directory.CreateDirectory(sub);
        var dataFile = Path.Combine(sub, "info.txt");
        File.WriteAllText(dataFile, "ok");

        var rid = PhContext.RuntimeIdentifiers[0];
        var nativeDir = Path.Combine(dir, "runtimes", rid, "native");
        Directory.CreateDirectory(nativeDir);
        var fakeSo = Path.Combine(nativeDir, "libfakelib.so");
        File.WriteAllText(fakeSo, "not-an-elf");

        var dllPath = Path.Combine(dir, "CtorThrow.dll");
        CompileAssembly("CtorThrow", """
            using System;
            using Canonique.Tazel.PluginApi;
            public sealed class ThrowingCtorPlugin : ITazelPlugin
            {
                public ThrowingCtorPlugin() => throw new InvalidOperationException("ctor failed");
                public void Apply(IPluginContext context) => _ = context;
            }
            """, dllPath);

        var loaded = PhLoading.Load(new PhLoadReq("ctor", "g", "n", "1.0", dir, "CtorThrow.dll",
        [
            new PhFile("CtorThrow.dll", Sha256(dllPath)),
            new PhFile("assets/sub/info.txt", Sha256(dataFile)),
            new PhFile($"runtimes/{rid}/native/libfakelib.so", Sha256(fakeSo)),
        ]));
        try
        {
            // Trigger LoadUnmanagedDll hit branch (LoadUnmanagedDllFromPath throws on fake .so)
            var nativeMethod = typeof(PhContext).GetMethod("LoadUnmanagedDll", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Assert.Throws<TargetInvocationException>(() => nativeMethod.Invoke(loaded.Context, ["fakelib"]));
        }
        finally
        {
            loaded.Context.Unload();
        }
    }

    [Fact]
    public async Task PluginHostServerCoversTargetInvocationWhereWrongAnswerAndStopAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var builtInPlatform = PlatformWire.Encode(TazelPlatform.LinuxAmd64);

        // Plugin 1: constructor throws -> TargetInvocationException unwrapped by FailAsync
        var dir1 = Path.Combine(_root, "p1");
        Directory.CreateDirectory(dir1);
        var dll1 = Path.Combine(dir1, "P1.dll");
        CompileAssembly("P1", """
            using System;
            using Canonique.Tazel.PluginApi;
            public sealed class P1Plugin : ITazelPlugin
            {
                public P1Plugin() => throw new InvalidOperationException("ctor boom");
                public void Apply(IPluginContext context) => _ = context;
            }
            """, dll1);

        // Plugin 2: Import("") whitespace branch
        var dir2 = Path.Combine(_root, "p2");
        Directory.CreateDirectory(dir2);
        var dll2 = Path.Combine(dir2, "P2.dll");
        CompileAssembly("P2", """
            using Canonique.Tazel.PluginApi;
            public sealed class P2Plugin : ITazelPlugin
            {
                public void Apply(IPluginContext context) => context.Import("   ");
            }
            """, dll2);

        // Script with embedded PDB + #line "BUILD.csx" so Where() finds matching shownPath frame
        var scriptWithLine = CompileBuildScriptWithPdb("""
            #line 1 "BUILD.csx"
            throw new InvalidOperationException("line boom");
            """);

        // Script declaring a step that calls FindProgram (for wrong-answer & StopAsync pending callback)
        var scriptStep = CompileBuildScriptWithPdb("""
            Step.Declare("s_find", new()
            {
                Inputs = [],
                Outputs = [],
                Run = (ctx, cancel) => { var found = ctx.FindProgram("sh"); return Task.FromResult(found); },
            });
            """);

        await RunServerAsync(async (client, serverTask) =>
        {
            await PhProto.WriteAsync(client, PhKind.Hello, 0,
                PhProto.Encode(new PhHello(1, 1, PhServer.PluginApi, PhCodec.Schema)), ct);
            Assert.Equal(PhKind.Welcome, (await PhProto.ReadAsync(client, ct))!.Value.Kind);

            await PhProto.WriteAsync(client, PhKind.LoadPlugin, 1,
                PhProto.Encode(new PhLoadReq("p1", "g", "n1", "1.0", dir1, "P1.dll", [new PhFile("P1.dll", Sha256(dll1))])), ct);
            Assert.Equal(PhKind.Loaded, (await PhProto.ReadAsync(client, ct))!.Value.Kind);

            await PhProto.WriteAsync(client, PhKind.LoadPlugin, 2,
                PhProto.Encode(new PhLoadReq("p2", "g", "n2", "1.0", dir2, "P2.dll", [new PhFile("P2.dll", Sha256(dll2))])), ct);
            Assert.Equal(PhKind.Loaded, (await PhProto.ReadAsync(client, ct))!.Value.Kind);

            // LoadPlugin on unreadable file (Linux chmod 000) -> UnauthorizedAccessException caught in LoadAsync
            if (OperatingSystem.IsLinux())
            {
                var dirNoRead = Path.Combine(_root, "noread");
                Directory.CreateDirectory(dirNoRead);
                var lockedFile = Path.Combine(dirNoRead, "Locked.dll");
                File.WriteAllText(lockedFile, "x");
                File.SetUnixFileMode(lockedFile, UnixFileMode.None);
                try
                {
                    await PhProto.WriteAsync(client, PhKind.LoadPlugin, 20,
                        PhProto.Encode(new PhLoadReq("locked", "g", "n", "1.0", dirNoRead, "Locked.dll", [new PhFile("Locked.dll", "00")])), ct);
                    Assert.Equal(PhFailureKind.Refused, PhProto.DecodeFailed((await PhProto.ReadAsync(client, ct))!.Value.Body).Kind);
                }
                finally
                {
                    File.SetUnixFileMode(lockedFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
            }

            // Apply p1 -> TargetInvocationException unwrapped to Failed(Threw)
            await PhProto.WriteAsync(client, PhKind.ApplyPlugin, 3, PhProto.Encode(new PhApplyReq("p1", builtInPlatform, 0, "/m")), ct);
            var r3 = PhProto.DecodeFailed((await PhProto.ReadAsync(client, ct))!.Value.Body);
            Assert.Equal(PhFailureKind.Threw, r3.Kind);
            Assert.Contains("ctor boom", r3.Message, StringComparison.Ordinal);

            // Apply p2 -> whitespace Import -> Failed(Reported)
            await PhProto.WriteAsync(client, PhKind.ApplyPlugin, 4, PhProto.Encode(new PhApplyReq("p2", builtInPlatform, 0, "/m")), ct);
            Assert.Equal(PhFailureKind.Reported, PhProto.DecodeFailed((await PhProto.ReadAsync(client, ct))!.Value.Body).Kind);

            // Evaluate scriptWithLine -> Where() finds BUILD.csx:1
            await PhProto.WriteAsync(client, PhKind.Evaluate, 5,
                PhProto.Encode(new PhEvalReq(PhScriptKind.Build, "BUILD.csx", "", scriptWithLine, builtInPlatform, 0, [], [])), ct);
            var r5 = PhProto.DecodeFailed((await PhProto.ReadAsync(client, ct))!.Value.Body);
            Assert.Contains("BUILD.csx: 1:", r5.Message, StringComparison.Ordinal);

            // Evaluate scriptStep -> RunStep with wrong callback answer kind -> StepDone(Threw)
            await PhProto.WriteAsync(client, PhKind.Evaluate, 6,
                PhProto.Encode(new PhEvalReq(PhScriptKind.Build, "BUILD.csx", "", scriptStep, builtInPlatform, 0, [], [])), ct);
            var stepHandle = PhProto.DecodeEvaluated((await PhProto.ReadAsync(client, ct))!.Value.Body).Targets[0].StepHandle;

            await PhProto.WriteAsync(client, PhKind.RunStep, 7,
                PhProto.Encode(new PhRunStep(stepHandle, "//:s_find", "/m", "/p", "/o", [], new Dictionary<string, string>(), builtInPlatform, 0, [])), ct);
            var findMsg = await PhProto.ReadAsync(client, ct);
            Assert.Equal(PhKind.FindProgram, findMsg!.Value.Kind);
            // Send wrong answer kind (EnvironmentValueResult instead of FindProgramResult)
            await PhProto.WriteAsync(client, PhKind.EnvironmentValueResult, findMsg.Value.Id, PhProto.Encode(new PhEnvReply("x", null)), ct);
            Assert.Equal(PhStepOutcome.Threw, PhProto.DecodeStepDone((await PhProto.ReadAsync(client, ct))!.Value.Body).Outcome);

            // Start another RunStep and disconnect while FindProgram callback is pending -> StopAsync cancels _running & faults _callbacks
            await PhProto.WriteAsync(client, PhKind.RunStep, 8,
                PhProto.Encode(new PhRunStep(stepHandle, "//:s_find", "/m", "/p", "/o", [], new Dictionary<string, string>(), builtInPlatform, 0, [])), ct);
            _ = await PhProto.ReadAsync(client, ct); // FindProgram pending
            client.Socket.Shutdown(SocketShutdown.Send);
            Assert.Equal(0, await serverTask);
        }, ct);
    }

    private static void CompileAssembly(string name, string source, string outputPath)
    {
        var refs = new[]
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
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

    private static byte[] CompileBuildScriptWithPdb(string source)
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
                "Canonique.Tazel.PluginApi.Steps");
        var script = CSharpScript.Create(source, options, typeof(BuildGlobals));
        using var ms = new MemoryStream();
        var res = script.GetCompilation().Emit(ms, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.Embedded));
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

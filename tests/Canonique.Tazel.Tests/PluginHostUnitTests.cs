// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.PluginHost;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>The pieces of the plugin host that need no worker: platforms on the wire, the trust policy, the protocol.</summary>
public sealed class PluginHostUnitTests
{
    private static readonly string Sha = new('a', 64);

    [Fact]
    public void ABuiltInPlatformTravelsByItsName()
    {
        foreach (var platform in Platforms.BuiltIn)
        {
            var back = PlatformWire.Decode(PlatformWire.Encode(platform));
            Assert.Same(platform, back);
        }
    }

    [Fact]
    public async Task ADeclaredPlatformComesBackWithTheSameIdentity()
    {
        using var module = new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile)
            .Write("platforms/BUILD.csx", """
                using Canonique.Tazel.Dsl.Build.Prelude;
                using Canonique.Tazel.Dsl.Common;
                var riscv64 = Cpu.Define("riscv64", new() { PointerBits = 64, Endian = Endian.Big, ClangTriple = "riscv64", ZigTarget = "riscv64", CompilerOptions = ["-march=rv64gc"] });
                var gpu = Constraint.Setting("gpu", defaultValue: "none");
                Platform.Define("board", new() { Os = Os.Linux, Cpu = riscv64, Abi = Abi.Musl, Constraints = [Constraint.Value(gpu, "cuda")],
                    ExecProperties = new() { ["container-image"] = "docker://example/board:1" } });
                """);
        var platform = await Project.Workspace.LoadPlatformAsync(module.Root, "//platforms:board", BuildMode.Debug, Cli.Commands.TazelVersion);
        var back = PlatformWire.Decode(PlatformWire.Encode(platform));
        Assert.Equal(platform, back);
        Assert.Equal(platform.Identity, back.Identity);
        Assert.Equal(platform.Name(), back.Name());
        Assert.Equal("riscv64", back.Cpu.Name);
        Assert.Equal(Endian.Big, back.Cpu.Settings.Endian);
        Assert.Equal(["-march=rv64gc"], back.Cpu.Settings.CompilerOptions);
        Assert.Equal("docker://example/board:1", back.ExecProperties["container-image"]);
        Assert.Equal(Abi.Musl, back.Abi);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("{\"BuiltIn\":\"nowhere\"}")]
    [InlineData("{\"Name\":\"p\",\"Os\":\"plan9\",\"Abi\":\"gnu\",\"Cpu\":{\"Name\":\"amd64\"}}")]
    [InlineData("{\"Name\":\"p\",\"Os\":\"linux\",\"Abi\":\"glibc\",\"Cpu\":{\"Name\":\"amd64\"}}")]
    [InlineData("{\"Name\":\"p\",\"Os\":\"linux\",\"Abi\":\"gnu\"}")]
    [InlineData("{\"Name\":\"p\",\"Os\":\"linux\",\"Abi\":\"gnu\",\"Cpu\":{\"Name\":\"sparc\"}}")]
    public void TextThatIsNoPlatformIsRefused(string text) =>
        Assert.Throws<FormatException>(() => PlatformWire.Decode(text));

    [Fact]
    public void TheTrustFileIsParsedStrictly()
    {
        var entries = PluginTrust.Parse($"# comment\n\n{Sha} com.example.tools.greeter 0.1.0\n{new string('b', 64)} com.example.x 1.0.0 run-programs # note\n", "trusted");
        Assert.Equal(2, entries.Count);
        Assert.Equal(PluginCapabilities.None, entries[0].Capabilities);
        Assert.Equal(PluginCapabilities.RunPrograms, entries[1].Capabilities);
        Assert.Equal("run-programs", PluginTrust.Describe(entries[1].Capabilities));
        Assert.Equal("none", PluginTrust.Describe(entries[0].Capabilities));

        foreach (var bad in new[]
        {
            "xyz com.example.x 1.0.0",
            $"{Sha} not-an-id 1.0.0",
            $"{Sha} com.example.x one",
            $"{Sha} com.example.x 1.0.0 everything",
            $"{Sha} com.example.x",
            $"{Sha} com.example.x 1.0.0\n{Sha} com.example.y 1.0.0",
        })
        {
            Assert.Throws<PluginTrustException>(() => PluginTrust.Parse(bad, "trusted"));
        }
    }

    [Fact]
    public void TrustingWritesTheFileAndUntrustingRemoves()
    {
        var file = Path.Combine(Path.GetTempPath(), $"tazel-trust-{Guid.NewGuid():N}.txt");
        try
        {
            using (PluginTrust.UseStore(file))
            {
                Assert.Empty(PluginTrust.List());
                PluginTrust.Trust(new TrustedPlugin(Sha, "com.example.x", "1.0.0", PluginCapabilities.None));
                PluginTrust.Trust(new TrustedPlugin(new string('c', 64), "com.example.x", "1.1.0", PluginCapabilities.RunPrograms));
                var only = Assert.Single(PluginTrust.List());
                Assert.Equal("1.1.0", only.Version);
                Assert.Empty(PluginTrust.Untrust("com.example.nothing"));
                Assert.Single(PluginTrust.Untrust("com.example.x"));
                Assert.Empty(PluginTrust.List());
            }
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void ProtocolMessagesRoundTrip()
    {
        var hello = PluginHostProtocol.DecodeHello(PluginHostProtocol.Encode(new HelloMessage(1, 2, "0.7.0", "schema")));
        Assert.Equal(new HelloMessage(1, 2, "0.7.0", "schema"), hello);

        var platform = PlatformWire.Encode(Platform.LinuxMuslAmd64);
        var apply = PluginHostProtocol.DecodeApplyPlugin(PluginHostProtocol.Encode(new ApplyPluginRequest("com.example.x", platform, 1, "/m")));
        Assert.Equal("com.example.x", apply.PluginId);
        Assert.Same(Platform.LinuxMuslAmd64, PlatformWire.Decode(apply.Platform));
        Assert.Equal("/m", apply.ModuleRoot);

        var evaluate = PluginHostProtocol.DecodeEvaluate(PluginHostProtocol.Encode(
            new EvaluateRequest(ScriptKind.Build, "BUILD.csx", "pkg", [1, 2, 3], platform, 0, ["com.example.x"])));
        Assert.Equal(ScriptKind.Build, evaluate.Kind);
        Assert.Equal([1, 2, 3], evaluate.Image);
        Assert.Equal(platform, evaluate.Platform);
        Assert.Equal(["com.example.x"], evaluate.PluginIds);

        var step = PluginHostProtocol.DecodeRunStep(PluginHostProtocol.Encode(new RunStepRequest(
            7, "com.example.x", "//:a", "/out", "/root", ["in.txt"], new Dictionary<string, string> { ["dep"] = "/d" }, platform, 1)));
        Assert.Equal(7u, step.StepHandle);
        Assert.Equal("/out", step.PackageDirectory);
        Assert.Equal(["in.txt"], step.Inputs);
        Assert.Equal("/d", step.Dependencies["dep"]);

        var program = PluginHostProtocol.DecodeProgramReply(PluginHostProtocol.Encode(new ProgramReply(3, "out", null)));
        Assert.Equal(new ProgramReply(3, "out", null), program);
    }

    [Fact]
    public void AMalformedBodyIsAProtocolError()
    {
        Assert.Throws<PluginHostProtocolException>(() => PluginHostProtocol.DecodeHello([1, 2]));
        var extra = new List<byte>(PluginHostProtocol.Encode(new HelloMessage(1, 1, "a", "b"))) { 0 };
        Assert.Throws<PluginHostProtocolException>(() => PluginHostProtocol.DecodeHello([.. extra]));
        var evaluate = PluginHostProtocol.Encode(new EvaluateRequest(ScriptKind.Build, "s", "p", [], "x", 0, []));
        evaluate[0] = 99;
        Assert.Throws<PluginHostProtocolException>(() => PluginHostProtocol.DecodeEvaluate(evaluate));
    }
}

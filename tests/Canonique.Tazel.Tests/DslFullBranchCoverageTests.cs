// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using Canonique.Tazel.Dsl;
using Canonique.Tazel.Dsl.Build.Toolchain.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Environment;
using Canonique.Tazel.Dsl.Module.Prelude;
using Xunit;
using BuildToolchain = Canonique.Tazel.Dsl.Build.Toolchain.Prelude.Toolchain;
using ModuleToolchain = Canonique.Tazel.Dsl.Module.Prelude.Toolchain;

namespace Canonique.Tazel.Tests;

public sealed class DslFullBranchCoverageTests
{
    private const string ValidSha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    [Fact]
    public void PlatformWireEncodeAndDecodeCoverAllBranches()
    {
        var builtInJson = PlatformWire.Encode(Platform.LinuxAmd64);
        Assert.Equal(Platform.LinuxAmd64, PlatformWire.Decode(builtInJson));

        Assert.Throws<FormatException>(() => PlatformWire.Decode("null"));
        Assert.Throws<FormatException>(() => PlatformWire.Decode("{not-json"));
        Assert.Throws<FormatException>(() => PlatformWire.Decode("""{"BuiltIn":"no-such"}"""));
        Assert.Throws<FormatException>(() => PlatformWire.Decode("""{"Os":"unknown"}"""));
        Assert.Throws<FormatException>(() => PlatformWire.Decode("""{"Os":"linux","Abi":"unknown"}"""));
        Assert.Throws<FormatException>(() => PlatformWire.Decode("""{"Os":"linux","Abi":"gnu"}"""));
        Assert.Throws<FormatException>(() => PlatformWire.Decode("""{"Os":"linux","Abi":"gnu","Cpu":{"Name":"mips"}}"""));

        var decAmd = PlatformWire.Decode("""{"Os":"linux","Abi":"gnu","Cpu":{"Name":"amd64"}}""");
        Assert.Equal(Cpu.Amd64, decAmd.Cpu);
        var decArm = PlatformWire.Decode("""{"Os":"linux","Abi":"gnu","Cpu":{"Name":"aarch64"}}""");
        Assert.Equal(Cpu.Aarch64, decArm.Cpu);

        var scope = new DeclarationScope("p", "p/BUILD.csx");
        using (Declarations.Enter(scope))
        {
            var gpu = Constraint.Setting("gpu", "none");
            var cuda = Constraint.Value(gpu, "cuda");
            var tier = Constraint.Setting("tier");
            var high = Constraint.Value(tier, "high");

            var customCpu = Cpu.Define("rv64be", new CpuSettings
            {
                PointerBits = 64,
                Endian = Endian.Big,
                ClangTriple = "riscv64",
                ZigTarget = "riscv64",
                CompilerOptions = ["-mbig-endian"],
            });

            var pBuiltInCpu = Platform.Define("p1", new PlatformSettings { Os = Os.Linux, Cpu = Cpu.Amd64 });
            var pCustomCpu = Platform.Define("p2", new PlatformSettings
            {
                Os = Os.Linux,
                Cpu = customCpu,
                Abi = Abi.Musl,
                Constraints = [cuda, high],
                ExecProperties = new Dictionary<string, string> { ["pool"] = "gpu" },
            });

            Assert.Equal(pBuiltInCpu, PlatformWire.Decode(PlatformWire.Encode(pBuiltInCpu)));
            var roundTrip = PlatformWire.Decode(PlatformWire.Encode(pCustomCpu));
            Assert.Equal(pCustomCpu, roundTrip);
            Assert.Equal(Endian.Big, roundTrip.Cpu.Settings.Endian);
        }

        // Exercise null/default fallbacks and repeated setting key in WireValue list.
        var sparseJson = """
            {
              "Os": "linux",
              "Abi": "gnu",
              "Cpu": { "Label": "//p:rv", "PointerBits": 32, "BigEndian": false },
              "Constraints": [
                { "SettingLabel": "//p:g", "Setting": "g", "Name": "a", "Label": "//p:a" },
                { "SettingLabel": "//p:g", "Setting": "g", "Name": "b", "Label": "//p:b" },
                { "Setting": null, "SettingLabel": null, "Name": null }
              ]
            }
            """;
        var sparse = PlatformWire.Decode(sparseJson);
        Assert.Equal(Endian.Little, sparse.Cpu.Settings.Endian);
    }

    [Fact]
    public void ReferencesAndGetEnvironmentAndDeclarationsCoverAllBranches()
    {
        Assert.Throws<DslException>(() => DependencyTransition.OnPlatform("   "));
        Assert.Equal("none", DependencyTransition.None.ToString());
        Assert.Equal("exec", DependencyTransition.Exec().ToString());
        Assert.Equal("exec:release", DependencyTransition.Exec(BuildMode.Release).ToString());
        Assert.Equal("platform:board", DependencyTransition.OnPlatform("board").ToString());
        Assert.Equal("platform:board:debug", DependencyTransition.OnPlatform("board", BuildMode.Debug).ToString());

        Assert.Equal("//a:b", TargetReference.FromLabel("//a:b").ToString());
        Assert.Equal("//a:b (exec)", TargetReference.Exec("//a:b").ToString());
        Assert.Equal("//a:b (exec:release)", TargetReference.Exec("//a:b", BuildMode.Release).ToString());
        Assert.Equal("//a:b (platform:board)", TargetReference.OnPlatform("//a:b", "board").ToString());
        Assert.Equal("//a:b (platform:board:debug)", TargetReference.OnPlatform("//a:b", "board", BuildMode.Debug).ToString());
        Assert.Equal("//a:b (platform:linux-amd64)", TargetReference.OnPlatform("//a:b", Platform.LinuxAmd64).ToString());
        Assert.Equal("//a:b (platform:linux-amd64:release)", TargetReference.OnPlatform("//a:b", Platform.LinuxAmd64, BuildMode.Release).ToString());

        Assert.Null(GetEnvironment.From("ANY"));
        using (EnvironmentValues.Enter(new DictEnv(new Dictionary<string, string> { ["K"] = "V" })))
        {
            Assert.Equal("V", GetEnvironment.From("K"));
            Assert.Null(GetEnvironment.From("MISSING"));
        }

        var scope = new DeclarationScope("", "BUILD.csx");
        scope.Claim("t1", 1);
        Assert.Throws<DslException>(() => scope.Claim("t1", 2));
        scope.ClaimSetting("s1", 3);
        Assert.Throws<DslException>(() => scope.ClaimSetting("s1", 4));
        Assert.Throws<DslException>(() => Names.Check("bad name!", "x", "BUILD.csx:1"));
    }

    [Fact]
    public void ToolchainArchiveAndModuleDslCoverAllBranches()
    {
        var loopback = BuildToolchain.Archive("http://127.0.0.1:8080/t.tar.xz", ValidSha);
        Assert.StartsWith("tazel-toolchain:", loopback.Directory(), StringComparison.Ordinal);
        Assert.StartsWith("tazel-toolchain:", loopback.File("bin/zig"), StringComparison.Ordinal);

        Assert.Throws<DslException>(() => BuildToolchain.Archive("not-a-uri", ValidSha));
        Assert.Throws<DslException>(() => BuildToolchain.Archive("http://example.com/t.tar.xz", ValidSha));
        Assert.Throws<DslException>(() => BuildToolchain.Archive("ftp://127.0.0.1/t.tar.xz", ValidSha));
        Assert.Throws<DslException>(() => loopback.File(""));
        Assert.Throws<DslException>(() => loopback.File("/abs"));
        Assert.Throws<DslException>(() => loopback.File(@"a\b"));
        Assert.Throws<DslException>(() => loopback.File("a:b"));
        Assert.Throws<DslException>(() => loopback.File("a/../b"));
        Assert.Throws<DslException>(() => loopback.File("a/./b"));
        Assert.Throws<DslException>(() => loopback.File("a//b"));

        Assert.Null(ToolchainArchiveReference.Parse(null));
        Assert.Null(ToolchainArchiveReference.Parse("other"));
        Assert.Null(ToolchainArchiveReference.Parse("tazel-toolchain:nocolon"));
        Assert.Null(ToolchainArchiveReference.Parse($"tazel-toolchain:{ValidSha}:nocolon2"));
        Assert.Null(ToolchainArchiveReference.Parse("tazel-toolchain:short:path:https://x"));
        Assert.NotNull(ToolchainArchiveReference.Parse(loopback.File("bin/zig")));

        // Remote.From branches
        Assert.NotNull(Remote.From("https://cache.example.com", new RemoteSettings()));
        Assert.NotNull(Remote.From("http://127.0.0.1:8080", new RemoteSettings()));
        Assert.NotNull(Remote.From("grpc://reapi.example.com", new RemoteSettings { Token = "" }));
        Assert.NotNull(Remote.From("grpcs://reapi.example.com/", new RemoteSettings { ClientCertificate = "c", ClientKey = "k" }));
        Assert.NotNull(Remote.From("grpc+unix:///tmp/reapi.sock", new RemoteSettings()));
        Assert.Throws<DslException>(() => Remote.From("http://example.com", new RemoteSettings()));
        Assert.Throws<DslException>(() => Remote.From("grpc+unix:///", new RemoteSettings()));
        Assert.Throws<DslException>(() => Remote.From("ftp://example.com", new RemoteSettings()));
        Assert.Throws<DslException>(() => Remote.From("grpc://reapi.example.com", new RemoteSettings { Token = "secret" }));
        Assert.Throws<DslException>(() => Remote.From("grpc://reapi.example.com", new RemoteSettings { ClientCertificate = "c", ClientKey = "k" }));
        Assert.Throws<DslException>(() => Remote.From("grpcs://reapi.example.com/inst", new RemoteSettings()));
        Assert.Throws<DslException>(() => Remote.From("grpc://reapi.example.com/inst", new RemoteSettings()));
        Assert.Throws<DslException>(() => Remote.From("https://cache.example.com", new RemoteSettings { ClientCertificate = "c" }));
        Assert.Throws<DslException>(() => Remote.From("https://cache.example.com", new RemoteSettings { ClientKey = "k" }));

        // Toolchains.Define & Release.Define
        var tc = Toolchains.Define("//tc:zig", ModuleToolchain.Fetch(ToolchainKind.Zig, "0.15.2"));
        Assert.Single(tc.Labels);
        Assert.Single(tc.Fetched);

        var rel = Release.Define(new ReleaseSettings { Platforms = ["linux-amd64"], Targets = ["//app"] });
        Assert.Single(rel.Settings.Platforms);
        Assert.Throws<DslException>(() => Release.Define(new ReleaseSettings { Platforms = [" "] }));
        Assert.Throws<DslException>(() => Release.Define(new ReleaseSettings { Targets = [""] }));
    }

    [Fact]
    public void ConstraintsAndPlatformCoverAllBranches()
    {
        Assert.Equal("os", Constraint.OsSetting.ToString());
        ConstraintValue? nullCv = null;
        Assert.True(nullCv == null);
        Assert.False(nullCv == Os.Linux);
        Assert.False(Os.Linux == nullCv);
        Assert.True(Os.Linux != Os.Windows);
        Assert.False(Os.Linux.Equals((object?)null));

        Assert.Equal(Abi.Gnu, Abi.DefaultFor(Os.Linux));
        Assert.Equal(Abi.Msvc, Abi.DefaultFor(Os.Windows));
        Assert.Equal(Abi.None, Abi.DefaultFor(Os.MacOS));

        Platform? nullP = null;
        Assert.True(nullP == null);
        Assert.False(nullP == Platform.LinuxAmd64);
        Assert.False(Platform.LinuxAmd64 == nullP);
        Assert.False(Platform.LinuxAmd64.Equals((object?)null));
        Assert.Equal(Arch.X64, Platform.LinuxAmd64.GetArch());

        var scope = new DeclarationScope("p", "p/BUILD.csx");
        using (Declarations.Enter(scope))
        {
            var gpu = Constraint.Setting("gpu", "none");
            Assert.Equal("//p:gpu", gpu.ToString());
            var cuda = Constraint.Value(gpu, "cuda");
            Assert.Throws<DslException>(() => Constraint.Value(null!, "x"));
            Assert.Throws<DslException>(() => Constraint.Value(Constraint.OsSetting, "x"));

            Assert.Throws<DslException>(() => Cpu.Define("c0", null!));
            Assert.Throws<DslException>(() => Cpu.Define("amd64", new CpuSettings()));
            Assert.Throws<DslException>(() => Cpu.Define("aarch64", new CpuSettings()));
            Assert.Throws<DslException>(() => Cpu.Define("c128", new CpuSettings { PointerBits = 128 }));
            Assert.Throws<DslException>(() => Cpu.Define("badt", new CpuSettings { ClangTriple = "bad-triple!" }));

            var c16 = Cpu.Define("c16", new CpuSettings { PointerBits = 16 });
            var c32 = Cpu.Define("c32", new CpuSettings { PointerBits = 32 });
            Assert.Equal(16, c16.Settings.PointerBits);
            Assert.Equal(32, c32.Settings.PointerBits);

            Assert.Throws<DslException>(() => Platform.Define("p0", null!));
            Assert.Throws<DslException>(() => Platform.Define("p1", new PlatformSettings { Os = null!, Cpu = Cpu.Amd64 }));
            Assert.Throws<DslException>(() => Platform.Define("p2", new PlatformSettings { Os = Os.Linux, Cpu = null! }));
            Assert.Throws<DslException>(() => Platform.Define("p3", new PlatformSettings { Os = Os.Linux, Cpu = Cpu.Amd64, Constraints = [null!] }));

            var customP = Platform.Define("board", new PlatformSettings
            {
                Os = Os.Linux,
                Cpu = c16,
                Constraints = null!,
                ExecProperties = null!,
            });
            Assert.Throws<InvalidOperationException>(() => customP.GetArch());
            Assert.True(customP.Has(gpu.DefaultValue!));
            Assert.False(customP.Has(cuda));

            // TargetConstraints.Admit & Describe
            Assert.Throws<InvalidOperationException>(() => TargetConstraints.Admit([TargetConstraint.FromLabel("//p:cuda")], customP));
            Assert.True(TargetConstraints.Admit([customP], customP));
            Assert.False(TargetConstraints.Admit([Platform.LinuxAmd64], customP));
            Assert.Equal("//p:board", TargetConstraints.Describe(customP));
            Assert.Equal("//p:cuda", TargetConstraints.Describe(cuda));
            Assert.Equal("os=linux", TargetConstraints.Describe(Os.Linux));
        }

        // Platforms.Define validation
        Assert.Throws<DslException>(() => Platforms.Define(("linux-amd64", "//p:x")));
        Assert.Throws<DslException>(() => Platforms.Define(("dup", "//p:a"), ("dup", "//p:b")));
        Assert.Throws<DslException>(() => Platforms.Define(("bad1", null!)));
        Assert.Throws<DslException>(() => Platforms.Define(("bad2", "no-slashes:x")));
        Assert.Throws<DslException>(() => Platforms.Define(("bad3", "//no-colon")));
    }

    private sealed class DictEnv(IReadOnlyDictionary<string, string> map) : IEnvironmentValues
    {
        public string? Get(string name) => map.GetValueOrDefault(name);
    }
}

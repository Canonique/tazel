// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

extern alias pluginhost;

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using Canonique.Tazel.Dsl;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Build.Toolchain.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Module.Prelude;
using Canonique.Tazel.PluginHost;
using Xunit;
using ModuleCache = Canonique.Tazel.Dsl.Module.Prelude.Cache;
using CC = Canonique.Tazel.Dsl.Build.Prelude.CC;
using Module = Canonique.Tazel.Dsl.Module.Prelude.Module;
using Toolchain = Canonique.Tazel.Dsl.Module.Prelude.Toolchain;
using ToolchainCC = Canonique.Tazel.Dsl.Build.Toolchain.Prelude.CC;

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

    // The public types of the DSL and of the plugin API that a project file never leaves in a declaration: what it asks
    // while it runs, and what a method hands it to name something with.
    private static readonly Type[] NeverDeclared =
    [
        typeof(BuildContext), typeof(BuildGlobals), typeof(SettingHandle<>), typeof(Target), typeof(ToolchainArchive),
        typeof(ToolchainEntry), typeof(PluginApi.Steps.StepRun),
    ];

    [Fact]
    public void EveryTypeAProjectFileCanDeclareCrossesTheBoundaryUnchanged()
    {
        var samples = new DeclaredSamples();
        var types = new[] { typeof(DslException).Assembly, typeof(PluginApi.ITazelPlugin).Assembly }
            .SelectMany(assembly => assembly.GetExportedTypes())
            .Where(type => !type.IsEnum && !type.IsInterface && !type.IsAbstract && !NeverDeclared.Contains(type) &&
                !type.IsAssignableTo(typeof(Exception)) && !type.IsAssignableTo(typeof(Attribute)) &&
                !type.IsAssignableTo(typeof(Delegate)))
            .ToList();
        Assert.True(types.Count > 50, $"only {types.Count} types");

        var lost = new List<string>();
        foreach (var type in types)
        {
            try
            {
                foreach (var sample in samples.Of(type))
                {
                    var back = DslValueCodec.Decode(DslValueCodec.Encode(sample, typeof(object)), sample.GetType());
                    if (Described(sample) != Described(back))
                    {
                        lost.Add($"{type.Name} came back as {Described(back)}, not {Described(sample)}");
                    }
                }
            }
            catch (Exception error) when (error is NotSupportedException or PluginHostProtocolException)
            {
                lost.Add($"{type.Name}: {error.Message}");
            }
        }

        Assert.True(lost.Count == 0, string.Join('\n', lost));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"Platform\":\"nowhere\"}")]
    [InlineData("{\"Value\":{\"Setting\":\"os\",\"Name\":\"plan9\"}}")]
    [InlineData("{\"Value\":{\"Setting\":\"libc\",\"Name\":\"gnu\"}}")]
    [InlineData("{\"Cpu\":{\"Name\":\"sparc\"}}")]
    [InlineData("{\"Names\":[{\"Name\":\"linux-amd64\",\"Label\":\"//p:q\"}]}")]
    [InlineData("{\"Names\":[{}]}")]
    public void TextThatIsNoDeclaredValueIsRefused(string text) =>
        Assert.Throws<FormatException>(() => PlatformWire.DecodeDeclared(text));

    [Fact]
    public void ADeclaredValueThatArrivesDamagedIsAProtocolError()
    {
        var bytes = DslValueCodec.Encode(Os.Linux, typeof(object));
        bytes[Array.IndexOf(bytes, (byte)'{')] = (byte)'#';

        var error = Assert.Throws<PluginHostProtocolException>(() => DslValueCodec.Decode(bytes, typeof(object)));

        Assert.Contains("the value could not be rebuilt", error.Message, StringComparison.Ordinal);
    }

    // A value as its public properties describe it, down to the last one.
    private static string Described(object? value)
    {
        var text = new StringBuilder();
        Describe(value, [], text);
        return text.ToString();
    }

    private static void Describe(object? value, List<object> above, StringBuilder text)
    {
        switch (value)
        {
            case null:
                text.Append("null");
                return;
            case string or Version or Uri or TimeSpan or Enum:
            case var simple when simple.GetType().IsPrimitive:
                text.Append(System.Globalization.CultureInfo.InvariantCulture, $"'{value}'");
                return;
            default:
                break; // Everything else has parts, which follow.
        }

        // A constraint setting's default is a value of that setting.
        if (above.Any(seen => seen.Equals(value)))
        {
            text.Append('^');
            return;
        }

        above.Add(value);
        if (value is IEnumerable items and not Files and not TargetReferences)
        {
            text.Append('[');
            foreach (var item in items)
            {
                Describe(item, above, text);
                text.Append(',');
            }

            text.Append(']');
        }
        else if (value is System.Runtime.CompilerServices.ITuple tuple)
        {
            for (var i = 0; i < tuple.Length; i++)
            {
                Describe(tuple[i], above, text);
            }
        }
        else
        {
            text.Append(value.GetType().Name).Append('{');
            foreach (var property in value.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public)
                         .Where(property => property.GetIndexParameters().Length == 0 && !property.PropertyType.IsAssignableTo(typeof(Delegate)))
                         .OrderBy(property => property.Name, StringComparer.Ordinal))
            {
                text.Append(property.Name).Append('=');
                Describe(property.GetValue(value), above, text);
                text.Append(';');
            }

            text.Append('}');
        }

        above.RemoveAt(above.Count - 1);
    }

    // A value of every type a project file can declare: a class with a constructor without parameters gets each of its
    // properties set, so a property added later is covered; any other class is listed here, and a new one must be.
    private sealed class DeclaredSamples
    {
        private readonly Dictionary<Type, object[]> _listed = [];

        public DeclaredSamples()
        {
            var scope = new DeclarationScope("platforms", "platforms/BUILD.csx");
            Cpu cpu;
            ConstraintSetting setting;
            ConstraintValue value;
            Platform platform;
            using (Declarations.Enter(scope))
            {
                cpu = Cpu.Define("riscv64", new()
                {
                    PointerBits = 32, Endian = Endian.Big, ClangTriple = "riscv32", ZigTarget = "riscv32", CompilerOptions = ["-O1"],
                });
                setting = Constraint.Setting("gpu", defaultValue: "none");
                value = Constraint.Value(setting, "cuda");
                platform = Platform.Define("board", new()
                {
                    Os = Os.Linux, Cpu = cpu, Abi = Abi.Musl, Constraints = [value], ExecProperties = new() { ["image"] = "board:1" },
                });
            }

            var glob = new Glob("src/**.c", ["src/skip.c"]);
            Files files = ["a.c", glob];
            TargetReferences references =
            [
                "//:a", TargetReference.Exec("//:b", BuildMode.Release), TargetReference.OnPlatform("//:c", platform),
                TargetReference.OnPlatform("//:d", "board", BuildMode.Debug),
            ];
            var feature = ToolchainCC.Feature("warnings", new()
            {
                Enabled = true, FlagSets = [new() { Actions = [CCAction.CCompile], Flags = ["-Wall"] }],
            });
            Remote[] remotes =
            [
                Remote.From("https://cache.example", new() { Write = true, Token = "t", ClientCertificate = "c.pem", ClientKey = "k.pem" }),
                Remote.From("grpcs://build.example", new() { Instance = "main" }),
                Remote.From("grpc+unix:///run/reapi.sock", new() { Read = false }),
                Remote.From("s3://bucket/prefix", new() { Region = "eu", Endpoint = "https://store.example" }),
                Remote.From("rediss://cache.example:6380", new() { TimeToLive = TimeSpan.FromHours(1), MaxBlobSize = 1L.Mebibytes() }),
            ];
            var coordinates = new ModuleCoordinates { Group = "com.example", Name = "x", Version = "1.0.0", Alias = "x2", Registry = "r" };
            var local = new LocalModuleSettings { Name = "y", Include = "y.tazel.tar.xz", Sha256 = new string('a', 64) };
            var definition = new ModuleDefinition
            {
                Group = "com.example", Name = "m", Version = "1.0.0", Compatibility = TazelVersion.Between(0, 1, 1, 0),
            };

            List(Platform.LinuxAmd64, platform);
            List(cpu, Cpu.Amd64, Cpu.Aarch64);
            List(value, setting.DefaultValue!);
            List(setting, Os.Linux.Setting);
            List(Os.Windows);
            List(Abi.Musl);
            List(glob);
            List<FilePattern>("a.c", glob);
            List(files, Files.None);
            List<Canonique.Tazel.Dsl.Module.Prelude.KeyList>(["a", "b"], []);
            List<TargetReference>("//:a", TargetReference.Exec("//:b"));
            List(references, TargetReferences.None);
            List(DependencyTransition.Exec(BuildMode.Release), DependencyTransition.OnPlatform("board"), DependencyTransition.None);
            List(feature);
            List(CC.Disable("warnings"));
            List(5L.Mebibytes());
            List(remotes);
            List(Module.Define(definition));
            List(TazelVersion.Exactly(1, 2, 3), TazelVersion.Between(0, 1, 1, 0));
            List(Module.From(coordinates), LocalModule.From(local));
            List(Dependencies.Define(Module.From(coordinates), LocalModule.From(local)));
            List(ModuleArchive.Define(new() { Push = true, Exclude = files }));
            List(ModuleCache.Define(new() { Local = false, Keep = 2, Remote = remotes[0] }));
            List(Execution.Define(new() { Jobs = 2, Memory = 1L.Gibibytes(), KeepGoing = true, Remote = remotes[1] }));
            List(Plugin.From("com.example", "p", "1.0.0"), LocalPlugin.From("p.tazel.tar.xz"));
            List(Plugins.Define(LocalPlugin.From("p.tazel.tar.xz")));
            List(Toolchain.Fetch(ToolchainKind.Zig, "0.15.2"));
            List(Toolchains.Define("//toolchains:clang", Toolchain.Fetch(ToolchainKind.Zig, "0.15.2")));
            List(Platforms.Define(("board", "//platforms:board"), ("gpu", "//platforms:gpu")));
            List(Release.Define(new() { Platforms = ["board"], Targets = ["//app"], Modes = [BuildMode.Release] }));
        }

        public object[] Of(Type type) => _listed.TryGetValue(type, out var listed) ? listed : [Filled(type)];

        private void List<T>(params T[] values)
            where T : notnull => _listed[typeof(T)] = [.. values.Cast<object>()];

        private object Filled(Type type)
        {
            Assert.True(type.GetConstructor(Type.EmptyTypes) is not null,
                $"{type.FullName} has no sample: list one here, so that the codec is seen to carry it");
            var instance = Activator.CreateInstance(type)!;
            foreach (var property in type.GetProperties(BindingFlags.Instance | BindingFlags.Public))
            {
                if (property.SetMethod is { IsPublic: true } && !property.PropertyType.IsAssignableTo(typeof(Delegate)))
                {
                    property.SetValue(instance, Value(property.PropertyType, property.Name));
                }
            }

            return instance;
        }

        private object Value(Type type, string name)
        {
            var underlying = Nullable.GetUnderlyingType(type) ?? type;
            if (underlying == typeof(string))
            {
                return $"a {name}";
            }

            if (underlying == typeof(bool))
            {
                return name != nameof(RemoteSettings.Read);
            }

            if (underlying == typeof(int) || underlying == typeof(long))
            {
                return Convert.ChangeType(16, underlying, System.Globalization.CultureInfo.InvariantCulture);
            }

            if (underlying.IsEnum)
            {
                return Enum.GetValues(underlying).Cast<object>().Last();
            }

            if (underlying == typeof(Version))
            {
                return new Version(1, 2, 3);
            }

            if (underlying == typeof(TimeSpan))
            {
                return TimeSpan.FromSeconds(90);
            }

            if (underlying.IsGenericType)
            {
                var arguments = underlying.GetGenericArguments();
                if (arguments.Length == 2)
                {
                    var map = (IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(arguments), StringComparer.Ordinal)!;
                    map.Add("key", Value(arguments[1], name));
                    return map;
                }

                // Every kind of constraint where a list takes any of them.
                var items = arguments[0] == typeof(TargetConstraint)
                    ? [Platform.LinuxAmd64, Of(typeof(Platform))[1], Os.Linux, Abi.Gnu, Cpu.Amd64, Of(typeof(Cpu))[0],
                        Of(typeof(ConstraintValue))[0], TargetConstraint.FromLabel("//platforms:cuda")]
                    : arguments[0].IsEnum || arguments[0] == typeof(string) || arguments[0] == typeof(int)
                        ? [Value(arguments[0], name)]
                        : Of(arguments[0]);
                var array = Array.CreateInstance(arguments[0], items.Length);
                Array.Copy(items, array, items.Length);
                return array;
            }

            return Of(underlying)[0];
        }
    }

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

    // Both programs compare the schema in the handshake, so a worker that lays a message out otherwise is refused there.
    [Fact]
    public void TheSchemaTheHandshakeComparesHoldsTheLayoutOfTheMessages()
    {
        var layout = PluginHostProtocol.Layout();
        Assert.Contains("EvaluateRequest(", layout, StringComparison.Ordinal);
        Assert.Contains("KnownSetting(System.String Label, ", layout, StringComparison.Ordinal);
        Assert.Contains("DeclaredSetting(System.String Name, System.Int32 Line, ", layout, StringComparison.Ordinal);
        Assert.Contains("RunStepRequest(System.UInt32 StepHandle, ", layout, StringComparison.Ordinal);
        Assert.Contains("BuildSettingOverride(System.String Label, ", layout, StringComparison.Ordinal);
        Assert.Contains("FailureKind(Reported=0, Threw=1, Refused=2, Canceled=3, CommandLine=4)", layout, StringComparison.Ordinal);
        Assert.Equal(pluginhost::Canonique.Tazel.PluginHost.DslValueCodec.Schema, DslValueCodec.Schema);
        Assert.Equal(pluginhost::Canonique.Tazel.PluginHost.PluginHostProtocol.Layout(), layout);
    }

    // Three bytes mark whether the setting has allowed values, a minimum and a maximum; the number of settings that were
    // missing, four bytes, follows them.
    [Theory]
    [InlineData(7, "a message marks an optional list with 2")]
    [InlineData(6, "a message marks an optional number with 2")]
    public void ABuildSettingWithABrokenMarkIsAProtocolError(int fromEnd, string said)
    {
        var reply = PluginHostProtocol.Encode(new EvaluatedReply([], [], [],
            Settings: [new DeclaredSetting("x", 1, Canonique.Tazel.Dsl.Build.Prelude.BuildSettingKind.Bool, ["true"], null, null, null)]));
        reply[^fromEnd] = 2;

        Assert.Equal(said, Assert.Throws<PluginHostProtocolException>(() => PluginHostProtocol.DecodeEvaluated(reply)).Message);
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

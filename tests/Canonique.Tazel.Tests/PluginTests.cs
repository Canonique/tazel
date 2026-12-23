// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Canonique.Tazel.Archive;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Project;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class StepTests
{
    private const string Build = """
        using System.IO;
        using Canonique.Tazel.Dsl.Build.Prelude;
        using Canonique.Tazel.PluginApi;
        using Canonique.Tazel.PluginApi.Steps;
        Step.Declare("copy", new()
        {
            Inputs = ["in.txt"],
            Outputs = ["out.txt"],
            Key = "1",
            Run = async (step, cancel) =>
            {
                step.Log("copying");
                File.WriteAllText(Path.Combine(step.OutputDirectory, "out.txt"), File.ReadAllText(step.Inputs[0]).ToUpperInvariant());
                await System.Threading.Tasks.Task.CompletedTask;
            },
        });
        Step.Declare("lies", new() { Outputs = ["never.txt"], Tags = ["manual"], Run = (step, cancel) => System.Threading.Tasks.Task.CompletedTask });
        Step.Declare("fails", new() { Tags = ["manual"], Run = (step, cancel) => throw new PluginException("the step cannot go on") });
        Step.Declare("throws", new() { Tags = ["manual"], Run = (step, cancel) => throw new System.InvalidOperationException("no such state") });
        Step.Declare("calls", new() { Tags = ["manual"], Run = async (step, cancel) => await step.RunAsync("tazel-no-such-program", []) });
        """;

    [Fact]
    public async Task AStepRunsOnceUntilItsInputChanges()
    {
        using var module = new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile).Write("BUILD.csx", Build).Write("in.txt", "hello");
        var (status, output) = await module.TazelAsync(".", "build", "//...");
        Assert.True(status == 0, output);
        Assert.Contains("Running //:copy\ncopying", output.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
        var made = FileTree.Files(Path.Combine(module.Root, ".tazel"), "out.txt").Single();
        Assert.Equal("HELLO", await File.ReadAllTextAsync(made, TestContext.Current.CancellationToken));

        (status, output) = await module.TazelAsync(".", "build", "//...");
        Assert.True(status == 0, output);
        Assert.DoesNotContain("Running", output, StringComparison.Ordinal);

        module.Write("in.txt", "again");
        (status, output) = await module.TazelAsync(".", "build", "//...");
        Assert.True(status == 0, output);
        Assert.Contains("Running //:copy", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("//:lies", "the step said it writes")]
    [InlineData("//:fails", "the step cannot go on")]
    [InlineData("//:throws", "the step threw InvalidOperationException: no such state")]
    [InlineData("//:calls", "//:calls: the program 'tazel-no-such-program' is not found")]
    public async Task AFailedStepSaysWhy(string label, string message)
    {
        using var module = new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile).Write("BUILD.csx", Build).Write("in.txt", "hello");
        var (status, output) = await module.TazelAsync(".", "build", label);
        Assert.Equal(1, status);
        Assert.Contains($"FAILED Running {label}", output, StringComparison.Ordinal);
        Assert.Contains(message, output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AStepIsGivenWhatTheTargetsItDependsOnMade()
    {
        Assert.SkipWhen(Host.Which("clang") is null && Host.Which("gcc") is null, "no C compiler on PATH");
        Assert.SkipWhen(OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("INCLUDE") is null, "no MSVC environment");
        using var module = new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile)
            .Write("BUILD.csx", """
                using System.IO;
                using Canonique.Tazel.Dsl.Build.Prelude;
                using Canonique.Tazel.PluginApi.Steps;
                CC.StaticLibrary("core", new() { Sources = ["core.c"] });
                Step.Declare("measure", new()
                {
                    Outputs = ["size.txt"],
                    Depends = ["//:core"],
                    Run = (step, cancel) =>
                    {
                        var library = step.Dependencies["//:core"];
                        File.WriteAllText(Path.Combine(step.OutputDirectory, "size.txt"), Path.GetFileName(library) + " " + (new FileInfo(library).Length > 0));
                        return System.Threading.Tasks.Task.CompletedTask;
                    },
                });
                """)
            .Write("core.c", "int core(void) { return 1; }\n");

        var (status, output) = await module.TazelAsync(".", "build", "//:measure");

        Assert.True(status == 0, output);
        var made = FileTree.Files(Path.Combine(module.Root, ".tazel"), "size.txt").Single();
        var expected = OperatingSystem.IsWindows() ? "core.lib True" : "libcore.a True";
        Assert.Equal(expected, await File.ReadAllTextAsync(made, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AStepNeedsItsWork()
    {
        using var module = new TemporaryModule().Write("MODULE.csx", TemporaryModule.ModuleFile).Write("BUILD.csx", """
            using Canonique.Tazel.PluginApi.Steps;
            Step.Declare("idle", new());
            """);
        var error = await Assert.ThrowsAsync<ProjectException>(() => module.LoadAsync());
        Assert.Contains("BUILD.csx:2: the step 'idle' needs its Run", error.Message, StringComparison.Ordinal);
    }
}

public sealed class PluginLoadingTests
{
    // What tazel-plugin-host declares for a module with plugins is what Tazel declares itself for one without: the
    // plugin here adds nothing, so whatever differs was lost or changed on the way.
    [Fact]
    public async Task AModuleWithPluginsDeclaresToolchainsAndPlatformsAsOneWithoutDoes()
    {
        using var module = new TemporaryModule();
        using var store = PluginHost.PluginTrust.UseStore(Path.Combine(module.Root, "trusted-plugins.txt"));
        var plugin = PackPlugin(module);

        const string Declarations = """
            using Canonique.Tazel.Dsl.Build.Toolchain.Prelude;
            var warnings = CC.Feature("warnings", new()
            {
                Enabled = true,
                FlagSets = [new() { Actions = [CCAction.CCompile, CCAction.CppCompile], Flags = ["-Wall"] }],
            });
            var riscv64 = Cpu.Define("riscv64", new() { PointerBits = 64, Endian = Endian.Little, ClangTriple = "riscv64", ZigTarget = "riscv64" });
            var gpu = Constraint.Setting("gpu", defaultValue: "none");
            var cuda = Constraint.Value(gpu, "cuda");
            var board = Platform.Define("board", new() { Os = Os.Linux, Cpu = riscv64, Abi = Abi.Musl, Constraints = [cuda] });
            var archive = Toolchain.Archive("https://example.invalid/zig.tar.xz", "0000000000000000000000000000000000000000000000000000000000000000");
            CC.Toolchain("cc", new()
            {
                ExecutionPlatform = Platform.HOST, TargetPlatform = board, Features = [warnings],
                Tools = new() { CCompiler = "clang", CppCompiler = "clang++", Linker = "clang++", Archiver = "llvm-ar" },
            });
            ObjectiveC.Toolchain("objc", new() { ExecutionPlatform = Platform.HOST, TargetPlatform = board, Tools = new() { CCompiler = "clang" } });
            Zig.Toolchain("zig-archive", new()
            {
                ExecutionPlatform = Platform.HOST, TargetPlatform = Platform.LinuxMuslAarch64,
                Tools = new() { Zig = archive.File("zig") }, Sysroot = archive.Directory("lib"),
            });
            Zig.Toolchain("zig", new() { ExecutionPlatform = Platform.HOST, TargetPlatform = board, Tools = new() { Zig = "zig" } });
            """;
        module.Write("toolchains/BUILD.csx", Declarations.Replace("HOST", TemporaryModule.HostPlatformMember, StringComparison.Ordinal))
            .Write("BUILD.csx", """
                using Canonique.Tazel.Dsl.Build.Prelude;
                CC.Executable("app", new() { Sources = ["main.c"], TargetConstraints = [Platform.LinuxAmd64, "//toolchains:board"] });
                CC.Executable("values", new()
                {
                    Sources = ["main.c"],
                    TargetConstraints = [Os.Linux, Abi.Gnu, Abi.Musl, Cpu.Amd64, "//toolchains:riscv64", "//toolchains:cuda"],
                });
                CC.Executable("mac", new() { Sources = ["main.c"], TargetConstraints = [Platform.MacOSArm64] });
                """)
            .Write("main.c", "int main(void) { return 0; }\n");
        const string MainModule = TemporaryModule.ModuleFile + """

            toolchains = Toolchains.Define("//toolchains:cc", "//toolchains:objc", "//toolchains:zig-archive", "//toolchains:zig");
            platforms = Platforms.Define(("board", "//toolchains:board"));
            """;

        async Task<string[]> DeclaredAsync()
        {
            var said = new System.Collections.Generic.List<string>();
            foreach (var command in new string[][] { ["toolchain", "which", "--platform=board"], ["cquery", "//...", "--platform=board"] })
            {
                var (status, output) = await module.TazelAsync(".", command);
                Assert.True(status == 0, output);
                said.Add(output);
            }

            return [.. said];
        }

        module.Write("MODULE.csx", MainModule);
        var own = await DeclaredAsync();
        module.Write("MODULE.csx", MainModule + $"\nplugins = Plugins.Define(LocalPlugin.From(\"{plugin}\"));");
        var (trusted, trust) = await module.TazelAsync(".", "plugins", "trust", plugin);
        Assert.True(trusted == 0, trust);
        var hosted = await DeclaredAsync();

        Assert.Equal(own, hosted);
        // Named as the choice, or as the one whose tool this machine lacks.
        Assert.Contains("//toolchains:cc", hosted[0], StringComparison.Ordinal);
        Assert.Contains("//toolchains:objc", hosted[0], StringComparison.Ordinal);
        Assert.Contains("//toolchains:zig", hosted[0], StringComparison.Ordinal);
        Assert.Contains("//:app (linux-riscv64-musl-", hosted[1], StringComparison.Ordinal);
        Assert.Contains("//:values (linux-riscv64-musl-", hosted[1], StringComparison.Ordinal);
        Assert.DoesNotContain("//:mac", hosted[1], StringComparison.Ordinal);
    }

    // The label of a constraint is part of what it is, and has the repository of its module: a dependency whose
    // BUILD.csx runs in tazel-plugin-host names it as one whose BUILD.csx runs in Tazel.
    [Fact]
    public async Task AConstraintOfADependencyWithPluginsHasTheLabelItHasWithout()
    {
        using var module = new TemporaryModule();
        using var store = PluginHost.PluginTrust.UseStore(Path.Combine(module.Root, "trusted-plugins.txt"));
        var plugin = PackPlugin(module);
        var (trusted, trust) = await module.TazelAsync(".", "plugins", "trust", plugin);
        Assert.True(trusted == 0, trust);
        module.Write("dep/BUILD.csx", """
                var gpu = Constraint.Setting("gpu", defaultValue: "none");
                Constraint.Value(gpu, "cuda");
                """)
            .Write("BUILD.csx", """
                using Canonique.Tazel.Dsl.Build.Prelude;
                CC.Executable("app", new() { Sources = ["main.c"], TargetConstraints = ["@dep//:cuda"] });
                """)
            .Write("main.c", "int main(void) { return 0; }\n");
        Directory.CreateDirectory(Path.Combine(module.Root, "dep", "plugins"));
        File.Copy(Path.Combine(module.Root, plugin), Path.Combine(module.Root, "dep", plugin));

        async Task<string> RefusalAsync(string plugins)
        {
            module.Write("dep/MODULE.csx", TemporaryModule.ModuleFile.Replace("\"sample\"", "\"dep\"", StringComparison.Ordinal) + plugins);
            var archive = Path.Combine(module.Root, "deps", "dep.tazel.tar.xz");
            ModuleArchive.Write(Path.Combine(module.Root, "dep"), "com.example.dep-0.1.0", archive, ["MODULE.csx", "BUILD.csx", plugin]);
            module.Write("MODULE.csx", TemporaryModule.ModuleFile +
                $"\ndependencies = Dependencies.Define(LocalModule.From(new() {{ Name = \"dep\", Include = \"deps/dep.tazel.tar.xz\", " +
                $"Sha256 = \"{Packaging.Sha256Sums.Sha256(archive)}\" }}));");
            var (status, output) = await module.TazelAsync(".", "build", "//:app");
            Assert.NotEqual(0, status);
            return output;
        }

        var own = await RefusalAsync("");
        var hosted = await RefusalAsync($"\nplugins = Plugins.Define(LocalPlugin.From(\"{plugin}\"));");

        Assert.Equal(own, hosted);
        Assert.Contains("its TargetConstraints are @dep//:cuda", hosted, StringComparison.Ordinal);
    }

    // A build setting is declared where the BUILD.csx runs, and its value, its refusals and what cquery says of it are
    // worked out from what Tazel knows: the plugin here adds nothing, so whatever differs was lost or changed on the way.
    [Fact]
    public async Task AModuleWithPluginsHasTheBuildSettingsOfOneWithout()
    {
        using var module = new TemporaryModule();
        using var store = PluginHost.PluginTrust.UseStore(Path.Combine(module.Root, "trusted-plugins.txt"));
        var plugin = PackPlugin(module);
        var (trusted, trust) = await module.TazelAsync(".", "plugins", "trust", plugin);
        Assert.True(trusted == 0, trust);

        const string Root = """
            using System.Collections.Generic;
            using Canonique.Tazel.Dsl.Build.Prelude;
            Setting.Bool("self", defaultValue: true);
            Setting.String("variant", defaultValue: "lite", allowed: ["lite", "full"]);
            Setting.String("free", defaultValue: "a");
            Setting.Int("level", defaultValue: 2, min: 0, max: 3);
            Setting.List<string>("defines", defaultValue: []);
            Setting.List<string>("blank", defaultValue: [""]);
            var ports = Setting.List<int>("ports", defaultValue: [8080]);
            CC.StaticLibrary($"self_{Build.Get<bool>(":self")}", new());
            CC.StaticLibrary($"variant_{Build.Get<string>("//:variant")}", new());
            CC.StaticLibrary($"free_{Build.Get<string>(":free")}", new());
            CC.StaticLibrary($"level_{Build.Get<int>(":level")}", new() { Visibility = Visibility.Module });
            CC.StaticLibrary($"defines_{Build.Get<List<string>>(":defines").Count}_{string.Join("_", Build.Get<List<string>>(":defines")).Replace(",", "+")}", new());
            CC.StaticLibrary($"blank_{Build.Get<List<string>>(":blank").Count}", new());
            CC.StaticLibrary($"ports_{string.Join("_", Build.Get(ports))}", new());
            CC.StaticLibrary($"dep_{Build.Get<bool>("@dep//:feature")}_{Build.Get<int>("@dep//:depth")}", new());
            """;
        const string Sub = """
            using Canonique.Tazel.Dsl.Build.Prelude;
            Setting.String("own", defaultValue: "x");
            CC.StaticLibrary($"sub_{Build.Get<string>(":own")}_{Build.Get<int>("//:level")}_{Build.Get<bool>("@dep//:feature")}", new());
            CC.StaticLibrary("app", new() { Depends = [Exec("//:level_" + Build.Get<int>("//:level"), BuildMode.Release)] });
            """;
        module.Write("dep/BUILD.csx", """
                using Canonique.Tazel.Dsl.Build.Prelude;
                Setting.Bool("feature", defaultValue: false);
                Setting.Int("depth", defaultValue: 1);
                CC.StaticLibrary($"lib_{Build.Get<bool>(":feature")}_{Build.Get<int>("//:depth")}", new());
                """)
            .Write("BUILD.csx", Root)
            .Write("sub/BUILD.csx", Sub);
        Directory.CreateDirectory(Path.Combine(module.Root, "dep", "plugins"));
        File.Copy(Path.Combine(module.Root, plugin), Path.Combine(module.Root, "dep", plugin));

        string[][] overrides =
        [
            [],
            [
                "--//:self=false", "--//:variant:full", "--//:free=", "--//:level=1", "--//:level=3", "--//:defines=A\\,B",
                "--//:defines=C", "--//:ports=80,443", "--//:ports=9000", "--//sub:own=y", "--@dep//:feature", "--@dep//:depth=4",
            ],
            ["--no//:self", "--//:self", "--no@dep//:feature", "--//:variant=lite"],
        ];
        // What the command line gets wrong (exit 2), and what a project file does (exit 1), appended to sub/BUILD.csx.
        string[] refusedOverrides =
        [
            "--//:self=maybe", "--//:variant=ultra", "--//:variant", "--no//:variant", "--//:level", "--//:level=abc",
            "--//:level=-1", "--//:level=4", "--//:ports=80,nope", "--//:slef=false", "--@dep//:nope=1", "--@dep//:depth=deep",
        ];
        (string File, string Line)[] refusedLines =
        [
            ("sub/BUILD.csx", "_ = Build.Get<int>(\"//:self\");"),
            ("sub/BUILD.csx", "_ = Build.Get<bool>(\"//:slef\");"),
            ("sub/BUILD.csx", "Setting.Bool(\"own\", defaultValue: true);"),
            ("sub/BUILD.csx", "CC.StaticLibrary(\"own\", new());"),
            ("sub/BUILD.csx", "Setting.String(\"v\", defaultValue: \"c\", allowed: [\"a\", \"b\"]);"),
            ("sub/BUILD.csx", "Setting.Int(\"n\", defaultValue: 5, max: 3);"),
            ("sub/BUILD.csx", "Setting.Bool(\"a:b\", defaultValue: true);"),
            // The root package is read before //sub is.
            ("BUILD.csx", "_ = Build.Get<string>(\"//sub:own\");"),
        ];

        async Task<string[]> AnswersAsync(string plugins)
        {
            module.Write("dep/MODULE.csx", TemporaryModule.ModuleFile.Replace("\"sample\"", "\"dep\"", StringComparison.Ordinal) + plugins);
            var archive = Path.Combine(module.Root, "deps", "dep.tazel.tar.xz");
            ModuleArchive.Write(Path.Combine(module.Root, "dep"), "com.example.dep-0.1.0", archive, ["MODULE.csx", "BUILD.csx", plugin]);
            module.Write("MODULE.csx", TemporaryModule.ModuleFile +
                $"\ndependencies = Dependencies.Define(LocalModule.From(new() {{ Name = \"dep\", Include = \"deps/dep.tazel.tar.xz\", " +
                $"Sha256 = \"{Packaging.Sha256Sums.Sha256(archive)}\" }}));{plugins}");

            var answers = new System.Collections.Generic.List<string>();
            async Task AskAsync(params string[] command)
            {
                var (status, output) = await module.TazelAsync(".", command);
                answers.Add($"$ tazel {string.Join(' ', command)}\n{status}\n{output}");
            }

            foreach (var given in overrides)
            {
                await AskAsync(["cquery", "//...", .. given]);
                await AskAsync(["cquery", "//...", "--output=labelkind", .. given]);
                await AskAsync(["toolchain", "which", .. given]);
            }

            await AskAsync("query", "//...");
            foreach (var refused in refusedOverrides)
            {
                await AskAsync("cquery", "//...", refused);
            }

            foreach (var (file, line) in refusedLines)
            {
                var text = file == "BUILD.csx" ? Root : Sub;
                module.Write(file, $"{text}\n{line}\n");
                await AskAsync("cquery", "//...");
                module.Write(file, text);
            }

            return [.. answers];
        }

        var own = await AnswersAsync("");
        var hosted = await AnswersAsync($"\nplugins = Plugins.Define(LocalPlugin.From(\"{plugin}\"));");

        for (var i = 0; i < own.Length; i++)
        {
            Assert.Equal(own[i], hosted[i]);
        }

        // What is compared is what it should be, not twice the same failure.
        Assert.All(own[..10], answer => Assert.Contains("\n0\n", answer, StringComparison.Ordinal));
        Assert.Contains("//:defines_0_ (", own[0], StringComparison.Ordinal);
        Assert.Contains("//:blank_1 (", own[0], StringComparison.Ordinal);
        foreach (var name in new[]
                 {
                     "self_False", "variant_full", "free_", "level_3", "defines_2_A+B_C", "ports_80_443_9000", "dep_True_4",
                     "sub_y_3_True",
                 })
        {
            Assert.Contains($"//{(name.StartsWith("sub_", StringComparison.Ordinal) ? "sub" : "")}:{name} (", own[3], StringComparison.Ordinal);
        }

        Assert.Contains("//:defines=A\\,B,C", own[3], StringComparison.Ordinal);
        Assert.Contains("@dep//:depth=4", own[3], StringComparison.Ordinal);
        Assert.All(own[10..(10 + refusedOverrides.Length)], answer =>
        {
            Assert.Contains("\n2\n", answer, StringComparison.Ordinal);
            Assert.Contains("error[E0100]", answer, StringComparison.Ordinal);
        });
        Assert.All(own[(10 + refusedOverrides.Length)..], answer => Assert.Contains("\n1\n", answer, StringComparison.Ordinal));
        Assert.Contains("(first at sub/BUILD.csx:2)", own[10 + refusedOverrides.Length + 2], StringComparison.Ordinal);
    }

    // An archive of a plugin that adds nothing, below the module; its path there.
    private static string PackPlugin(TemporaryModule module)
    {
        var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var compilation = CSharpCompilation.Create(
            "Nothing",
            [CSharpSyntaxTree.ParseText("""
                public sealed class NothingPlugin : Canonique.Tazel.PluginApi.ITazelPlugin
                {
                    public void Apply(Canonique.Tazel.PluginApi.IPluginContext context) { }
                }
                """, cancellationToken: TestContext.Current.CancellationToken)],
            new[] { typeof(object).Assembly.Location, Path.Combine(runtime, "System.Runtime.dll"), typeof(PluginApi.ITazelPlugin).Assembly.Location }
                .Select(path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        module.Write("plugin/tazel-plugin.json", $$"""
            {"group":"com.example","name":"nothing","version":"1.0.0","pluginApi":"{{PluginPackages.ApiVersion.ToString(3)}}","entryAssembly":"Nothing.dll"}
            """);
        var emitted = compilation.Emit(Path.Combine(module.Root, "plugin", "Nothing.dll"), cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(emitted.Success, string.Join('\n', emitted.Diagnostics));
        ModuleArchive.Write(Path.Combine(module.Root, "plugin"), "com.example.nothing-1.0.0",
            Path.Combine(module.Root, "plugins", "nothing.tazel.tar.xz"), ["tazel-plugin.json", "Nothing.dll"]);
        return "plugins/nothing.tazel.tar.xz";
    }

    [Fact]
    public async Task APluginOfTazelPortalIsRefused()
    {
        using var module = new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile + "\nplugins = Plugins.Define(Plugin.From(\"com.example\", \"x\", \"1.0.0\"));");
        var error = await Assert.ThrowsAsync<ProjectException>(() => module.LoadAsync());
        Assert.Contains("this Tazel fetches no plugins; use LocalPlugin.From", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"group":"com.example","name":"x","version":"1.0.0","pluginApi":"9.0.0","entryAssembly":"X.dll"}""", "was built against Canonique.Tazel.PluginApi 9.0.0")]
    [InlineData("""{"group":"com.example","name":"x","version":"1.0","pluginApi":"@API@","entryAssembly":"X.dll"}""", "'1.0' is not a SemVer version")]
    [InlineData("""{"group":"com..example","name":"x","version":"1.0.0","pluginApi":"@API@","entryAssembly":"X.dll"}""", "is not names joined by dots")]
    [InlineData("""{"group":"com.example","name":"x","version":"1.0.0","pluginApi":"@API@","entryAssembly":"X.dll"}""", "names the entry assembly X.dll, which it does not hold")]
    [InlineData("""not json""", "cannot be read")]
    public async Task APluginArchiveIsChecked(string manifest, string message)
    {
        using var module = new TemporaryModule();
        // @API@ is the plugin API of this Tazel, so only what the case is about is wrong.
        module.Write("plugin/tazel-plugin.json", manifest.Replace("@API@", Project.PluginPackages.ApiVersion.ToString(3), StringComparison.Ordinal));
        ModuleArchive.Write(Path.Combine(module.Root, "plugin"), "com.example.x-1.0.0",
            Path.Combine(module.Root, "plugins", "x.tazel.tar.xz"), ["tazel-plugin.json"]);
        module.Write("MODULE.csx", TemporaryModule.ModuleFile + "\nplugins = Plugins.Define(LocalPlugin.From(\"plugins/x.tazel.tar.xz\"));");
        var error = await Assert.ThrowsAsync<ProjectException>(() => module.LoadAsync());
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnArchiveWithoutAManifestIsNotAPlugin()
    {
        using var module = new TemporaryModule();
        module.Write("plugin/readme.txt", "x");
        ModuleArchive.Write(Path.Combine(module.Root, "plugin"), "x", Path.Combine(module.Root, "x.tazel.tar.xz"), ["readme.txt"]);
        module.Write("MODULE.csx", TemporaryModule.ModuleFile + "\nplugins = Plugins.Define(LocalPlugin.From(\"x.tazel.tar.xz\"));");
        var error = await Assert.ThrowsAsync<ProjectException>(() => module.LoadAsync());
        Assert.Contains("has no x/tazel-plugin.json", error.Message, StringComparison.Ordinal);
    }
}

/// <summary>
/// The packages of the plugin API, the SDK and the template, packed and used as a plugin author uses them: dotnet new
/// tazel-plugin, dotnet pack, and a module that loads the archive.
/// </summary>
public sealed class PluginSdkTests
{
    [Fact]
    public async Task APluginFromTheTemplateIsPackedAndLoaded()
    {
        var repository = Repository();
        Assert.SkipWhen(repository is null || Environment.GetEnvironmentVariable("TAZEL_SKIP_SDK_TESTS") == "1",
            "the sources of the packages are not beside the tests");
        using var work = new TemporaryModule();
        var feed = Path.Combine(work.Root, "feed");
        string[] isolated = [$"NUGET_PACKAGES={Path.Combine(work.Root, "packages")}"];
        foreach (var project in new[] { "Dsl", "PluginApi", "PluginSdk", "PluginTemplates" })
        {
            await Run(work.Root, isolated, "pack", Path.Combine(repository!, "src", $"Canonique.Tazel.{project}"),
                "-c", "Release", "-o", feed);
        }

        work.Write("nuget.config", $"""
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <clear />
                <add key="local" value="{feed}" />
                <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
              </packageSources>
            </configuration>
            """);
        var hive = Path.Combine(work.Root, "hive");
        await Run(work.Root, isolated, "new", "install", Path.Combine(feed, $"Canonique.Tazel.PluginTemplates.{Project.PluginPackages.ApiVersion.ToString(3)}.nupkg"),
            "--debug:custom-hive", hive);
        await Run(work.Root, isolated, "new", "tazel-plugin", "-n", "Greeter", "--group", "com.example.tools",
            "--pluginName", "greeter", "--debug:custom-hive", hive);
        await Run(Path.Combine(work.Root, "Greeter"), isolated, "pack", "-c", "Release", "-o", "out");

        var archive = Path.Combine(work.Root, "Greeter", "out", "com.example.tools.greeter-0.1.0.tazel.tar.xz");
        Assert.Equal(Packaging.Sha256Sums.Line(archive),
            await File.ReadAllTextAsync(archive + ".sha256sums", TestContext.Current.CancellationToken));
        Directory.CreateDirectory(Path.Combine(work.Root, "module", "plugins"));
        File.Copy(archive, Path.Combine(work.Root, "module", "plugins", "greeter.tazel.tar.xz"));
        work.Write("module/MODULE.csx", TemporaryModule.ModuleFile + "\nplugins = Plugins.Define(LocalPlugin.From(\"plugins/greeter.tazel.tar.xz\"));")
            .Write("module/BUILD.csx", "Greetings.File(\"hello\", \"Hello from a plugin\");");
        // The trust policy denies every plugin until the user trusts its exact archive.
        using var store = PluginHost.PluginTrust.UseStore(Path.Combine(work.Root, "trusted-plugins.txt"));
        var (denied, refusal) = await work.TazelAsync("module", "build", "//...");
        Assert.NotEqual(0, denied);
        Assert.Contains("is not trusted", refusal, StringComparison.Ordinal);
        var (trusted, said) = await work.TazelAsync("module", "plugins", "trust", "plugins/greeter.tazel.tar.xz");
        Assert.True(trusted == 0, said);
        var (listed, list) = await work.TazelAsync("module", "plugins", "trusted");
        Assert.Equal(0, listed);
        Assert.Contains("com.example.tools.greeter 0.1.0", list, StringComparison.Ordinal);

        var (status, output) = await work.TazelAsync("module", "build", "//...");
        Assert.True(status == 0, output);
        var greeting = FileTree.Files(Path.Combine(work.Root, "module", ".tazel"), "greeting.txt")
            .Single();
        Assert.Equal("Hello from a plugin\n", await File.ReadAllTextAsync(greeting, TestContext.Current.CancellationToken));
    }

    private static string? Repository()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Tazel.slnx")))
            {
                return directory.FullName;
            }
        }

        return null;
    }

    private static async Task Run(string directory, string[] environment, params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        foreach (var entry in environment)
        {
            var equals = entry.IndexOf('=', StringComparison.Ordinal);
            start.Environment[entry[..equals]] = entry[(equals + 1)..];
        }

        // The SDK of the test run would otherwise pass its own build to the dotnet it starts.
        start.Environment.Remove("MSBuildExtensionsPath");
        start.Environment.Remove("MSBuildSDKsPath");
        start.Environment.Remove("MSBUILD_EXE_PATH");
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var errors = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.True(process.ExitCode == 0, $"dotnet {string.Join(' ', arguments)} failed:\n{await output}{await errors}");
    }
}

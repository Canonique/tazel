// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

extern alias pluginhost;

using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Canonique.Tazel.Project;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;
using HostFile = pluginhost::Canonique.Tazel.PluginHost.PluginFile;
using HostLoading = pluginhost::Canonique.Tazel.PluginHost.PluginLoading;
using HostRefused = pluginhost::Canonique.Tazel.PluginHost.PluginRefusedException;
using HostRequest = pluginhost::Canonique.Tazel.PluginHost.LoadPluginRequest;

namespace Canonique.Tazel.Tests;

/// <summary>Project files and plugins of the time Tazel's namespaces were Progmasoft.Tazel.</summary>
public sealed class OldNamesTests
{
    private const string OldModule = """
        using Progmasoft.Tazel.Dsl.Module.Prelude;
        module = Module.Define(new() { Group = "com.example", Name = "sample", Version = "0.1.0" });
        """;

    private const string OldBuild = """
        using Progmasoft.Tazel.Dsl.Build.Prelude;
        CC.StaticLibrary("lib", new() { Sources = ["lib.c"] });
        """;

    [Fact]
    public void OnlyNamesAreRewritten()
    {
        Assert.Equal(
            """
            using static Canonique.Tazel.Dsl.Common.Os; // Progmasoft.Tazel in a comment
            var type = typeof(global::Canonique . Tazel.Dsl.DslException);
            var text = "Progmasoft.Tazel";
            var other = Progmasoft.LibZstd.Name + mine.Progmasoft.Tazel;
            """,
            OldNames.Rewrite(
                """
                using static Progmasoft.Tazel.Dsl.Common.Os; // Progmasoft.Tazel in a comment
                var type = typeof(global::Progmasoft . Tazel.Dsl.DslException);
                var text = "Progmasoft.Tazel";
                var other = Progmasoft.LibZstd.Name + mine.Progmasoft.Tazel;
                """));

        const string current = "using Canonique.Tazel.Dsl.Common;";
        Assert.Same(current, OldNames.Rewrite(current));
    }

    [Theory]
    [InlineData("--mode=debug")]
    [InlineData("--mode=debug,release")]
    public async Task OldProjectFilesBuildWithAWarningUntilTheyAreMigrated(string mode)
    {
        using var module = new TemporaryModule().Write("MODULE.csx", OldModule).Write("lib.c", "int lib(void) { return 0; }\n");
        foreach (var package in new[] { "", "a/", "b/", "c/" })
        {
            module.Write($"{package}BUILD.csx", OldBuild).Write($"{package}lib.c", "int lib(void) { return 0; }\n");
        }

        // The second build takes the compiled files kept by the first, and still warns.
        for (var run = 0; run < 2; run++)
        {
            var (status, output) = await module.TazelAsync(".", "build", mode, "//...");
            Assert.True(status == 0, output);
            Assert.Contains("BUILD.csx, MODULE.csx, a/BUILD.csx and 2 more: Progmasoft.Tazel is Canonique.Tazel", output, StringComparison.Ordinal);
        }

        var (migrated, said) = await module.TazelAsync(".", "limited-time", "C#");
        Assert.True(migrated == 0, said);
        Assert.Contains("rewrote MODULE.csx", said, StringComparison.Ordinal);
        Assert.StartsWith("using Canonique.Tazel.Dsl.Module.Prelude;", File.ReadAllText(Path.Combine(module.Root, "MODULE.csx")), StringComparison.Ordinal);
        Assert.StartsWith("using Canonique.Tazel.Dsl.Build.Prelude;", File.ReadAllText(Path.Combine(module.Root, "a", "BUILD.csx")), StringComparison.Ordinal);

        var (after, quiet) = await module.TazelAsync(".", "build", mode, "//...");
        Assert.True(after == 0, quiet);
        Assert.DoesNotContain("Progmasoft", quiet, StringComparison.Ordinal);
    }

    [Fact]
    public void APluginBuiltAgainstTheOldPackagesSaysWhatItNeeds()
    {
        using var directory = new TemporaryModule();
        var api = Path.Combine(directory.Root, "Progmasoft.Tazel.PluginApi.dll");
        Compile(api, "namespace Progmasoft.Tazel.PluginApi { public interface ITazelPlugin { } }");
        Directory.CreateDirectory(Path.Combine(directory.Root, "plugin"));
        var plugin = Path.Combine(directory.Root, "plugin", "Example.dll");
        Compile(plugin, "public sealed class Example : Progmasoft.Tazel.PluginApi.ITazelPlugin { }", MetadataReference.CreateFromFile(api));

        var error = Assert.Throws<HostRefused>(() => HostLoading.Load(new HostRequest(
            "com.example.plugin", "com.example", "plugin", "1.0.0", Path.GetDirectoryName(plugin)!, "Example.dll",
            [new HostFile("Example.dll", Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(plugin))))])));

        Assert.Contains("com.example.plugin is built for Tazel 0.7 or earlier", error.Message, StringComparison.Ordinal);
        Assert.Contains("Canonique.Tazel.PluginSdk", error.Message, StringComparison.Ordinal);
    }

    private static void Compile(string file, string code, params MetadataReference[] references)
    {
        var compilation = CSharpCompilation.Create(
            Path.GetFileNameWithoutExtension(file),
            [CSharpSyntaxTree.ParseText(code, cancellationToken: TestContext.Current.CancellationToken)],
            [.. references, .. ScriptHost.BaseOptions.MetadataReferences],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var result = compilation.Emit(file, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Success, string.Join('\n', result.Diagnostics));
    }
}

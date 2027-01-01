// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>A BUILD.csx reads the build settings of another package whichever of them runs first (#204).</summary>
public sealed class SettingOrderTests : IDisposable
{
    private const string Using = "using Canonique.Tazel.Dsl.Build.Prelude;\n";

    private readonly TemporaryModule _module = new TemporaryModule().Write("MODULE.csx", TemporaryModule.ModuleFile);
    private readonly IDisposable _trust;

    public SettingOrderTests() => _trust = PluginHost.PluginTrust.UseStore(Path.Combine(_module.Root, "trusted-plugins.txt"));

    public void Dispose()
    {
        _trust.Dispose();
        _module.Dispose();
    }

    // Once as Tazel runs the files itself, and once as tazel-plugin-host does for a module with a plugin.
    private async Task<string> QueryAsync(int expected, params string[] arguments)
    {
        var (status, output) = await _module.TazelAsync(".", ["query", "//...", .. arguments]);
        Assert.True(status == expected, output);
        var plugin = PluginLoadingTests.PackPlugin(_module);
        var (trusted, trust) = await _module.TazelAsync(".", "plugins", "trust", plugin);
        Assert.True(trusted == 0, trust);
        _module.Write("MODULE.csx", TemporaryModule.ModuleFile + $"\nplugins = Plugins.Define(LocalPlugin.From(\"{plugin}\"));");
        var (hostedStatus, hosted) = await _module.TazelAsync(".", ["query", "//...", .. arguments]);
        _module.Write("MODULE.csx", TemporaryModule.ModuleFile);
        Assert.Equal((status, output), (hostedStatus, hosted));
        return output;
    }

    [Fact]
    public async Task AFileReadsTheSettingsOfPackagesThatRunWithIt()
    {
        // Every one of them waits for the next, the first one for all of them.
        _module.Write("a/BUILD.csx", Using + "Setting.Int(\"own\", 1);\nCC.StaticLibrary($\"a_{Build.Get<int>(\"//b:x\")}_{Build.Get<int>(\"//c/d:x\")}\", new());\n")
            .Write("b/BUILD.csx", Using + "Setting.Int(\"x\", Build.Get<int>(\"//c/d:x\") + 1);\nCC.StaticLibrary(\"b\", new());\n")
            .Write("c/d/BUILD.csx", Using + "Setting.Int(\"x\", 5);\nCC.StaticLibrary(\"d\", new());\n");
        var output = await QueryAsync(0);
        Assert.Contains("//a:a_6_5", output, StringComparison.Ordinal);
        Assert.Contains("//b:b", output, StringComparison.Ordinal);
        Assert.Contains("//c/d:d", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ThePackageAtTheRootReadsThemToo()
    {
        _module.Write("BUILD.csx", Using + "CC.StaticLibrary($\"root_{Build.Get<bool>(\"//a:x\")}\", new());\n")
            .Write("a/BUILD.csx", Using + "Setting.Bool(\"x\", true);\n");
        Assert.Contains("//:root_True", await QueryAsync(0), StringComparison.Ordinal);
    }

    [Fact]
    public async Task APackageThatIsIgnoredRunsWhenItsSettingIsRead()
    {
        _module.Write(".tazelignore", "b\n")
            .Write("a/BUILD.csx", Using + "CC.StaticLibrary($\"a_{Build.Get<int>(\"//b:x\")}\", new());\n")
            .Write("b/BUILD.csx", Using + "Setting.Int(\"x\", 7);\n");
        Assert.Contains("//a:a_7", await QueryAsync(0), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFileThatCatchesTheErrorRunsAgainToo()
    {
        // //gone:x has no package, so that one stays missing, and the file keeps its own value for it.
        _module.Write("a/BUILD.csx", "using System;\n" + Using + """
            int Or(string label, int other) { try { return Build.Get<int>(label); } catch (Exception) { return other; } }
            CC.StaticLibrary($"a_{Or("//gone:x", 1)}_{Or("//b:x", 2)}_{Or("//c:x", 3)}", new());

            """)
            .Write("b/BUILD.csx", Using + "Setting.Int(\"x\", 20);\n")
            .Write("c/BUILD.csx", Using + "Setting.Int(\"x\", 30);\n");
        Assert.Contains("//a:a_1_20_30", await QueryAsync(0), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnErrorAfterAMissingSettingIsSaidAsItIs()
    {
        _module.Write("a/BUILD.csx", "using System;\n" + Using + """
            try { _ = Build.Get<int>("//b:x"); } catch (Exception) { }
            _ = Build.Get<int>("//b:y");

            """)
            .Write("b/BUILD.csx", Using + "Setting.Int(\"x\", 1);\n");
        var output = await QueryAsync(1);
        Assert.Contains("'//b:y' (//b:y) is not a declared build setting", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PackagesThatReadEachOtherAreAnErrorEachTime()
    {
        // The setting that b reads stands before the line that waits, and still is not seen: the order must not matter.
        _module.Write("a/BUILD.csx", Using + "Setting.Int(\"y\", 1);\n_ = Build.Get<int>(\"//b:x\");\n")
            .Write("b/BUILD.csx", Using + "Setting.Int(\"x\", 1);\n_ = Build.Get<int>(\"//a:y\");\n")
            .Write("c/BUILD.csx", Using + "_ = Build.Get<int>(\"//a:y\");\n");
        for (var time = 0; time < 2; time++)
        {
            var output = await QueryAsync(1);
            Assert.Contains("build settings wait for each other: a/BUILD.csx reads //b:x, b/BUILD.csx reads //a:y; declare them", output, StringComparison.Ordinal);
            Assert.DoesNotContain("c/BUILD.csx", output, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("//b:nope", "did you mean '//b:x'?")]
    [InlineData("//gone:x", "is not a declared build setting")]
    [InlineData(":x", "is not a declared build setting")]
    [InlineData("@other//:x", "is not a declared build setting")]
    public async Task ASettingThatNobodyDeclaresIsSaid(string setting, string said)
    {
        _module.Write("a/BUILD.csx", Using + $"_ = Build.Get<int>(\"{setting}\");\n").Write("b/BUILD.csx", Using + "Setting.Int(\"x\", 1);\n");
        var output = await QueryAsync(1);
        Assert.Contains(said, output, StringComparison.Ordinal);
        Assert.Single(output.Split('\n'), line => line.Contains("is not a declared build setting", StringComparison.Ordinal));
    }
}

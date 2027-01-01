// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading.Tasks;
using Canonique.Tazel.Archive;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary><c>tazel fetch</c> with targets, when a BUILD.csx reads a build setting of a dependency (#299).</summary>
[Collection("environment")]
public sealed class FetchSettingsTests : IDisposable
{
    private const string Using = "using Canonique.Tazel.Dsl.Build.Prelude;\n";

    private readonly TemporaryModule _module = new();
    private readonly EnvironmentVariable _home;

    public FetchSettingsTests() => _home = new EnvironmentVariable("TAZEL_HOME", Path.Combine(_module.Root, "home"));

    public void Dispose()
    {
        _home.Dispose();
        _module.Dispose();
    }

    private async Task<string> FetchAsync(int expected, params string[] patterns)
    {
        var (status, output) = await _module.TazelAsync("app", ["fetch", .. patterns]);
        Assert.True(status == expected, output);
        return output;
    }

    [Fact]
    public async Task ASettingOfALocalModuleIsRead()
    {
        _module.Write("dep/MODULE.csx", TemporaryModule.ModuleFile).Write("dep/BUILD.csx", Using + "Setting.Bool(\"x\", true);\n");
        var archive = Path.Combine(_module.Root, "app", "deps", "dep.tazel.tar.xz");
        Directory.CreateDirectory(Path.GetDirectoryName(archive)!);
        ModuleArchive.Write(Path.Combine(_module.Root, "dep"), "com.example.dep-0.1.0", archive, ["MODULE.csx", "BUILD.csx"]);
        _module.Write("app/MODULE.csx", TemporaryModule.ModuleFile +
                $"\ndependencies = Dependencies.Define(LocalModule.From(new() {{ Name = \"dep\", Include = \"deps/dep.tazel.tar.xz\", Sha256 = \"{Packaging.Sha256Sums.Sha256(archive)}\" }}));")
            .Write("app/BUILD.csx", Using + "if (Build.Get<bool>(\"@dep//:x\")) { CC.StaticLibrary(\"on\", new()); }\n");
        Assert.Contains("for 1 target", await FetchAsync(0, "//:on"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AModuleOfARegistryWhoseSettingIsReadIsFetchedAndNoOther()
    {
        var registry = Directory.CreateDirectory(Path.Combine(_module.Root, "registry")).FullName;
        // json reads a setting of text, so that one is needed too. nobody is not.
        RegistryLayout.Push(registry, "com.example", "text", "1.0.0", Using + "Setting.Int(\"x\", 4);\n");
        RegistryLayout.Push(registry, "com.example", "json", "1.0.0", Using + "Setting.Int(\"x\", Build.Get<int>(\"@text//:x\") + 1);\n");
        RegistryLayout.Push(registry, "com.example", "nobody", "1.0.0", Using);
        static string From(string name) => $$"""Module.From(new() { Group = "com.example", Name = "{{name}}", Version = "1.0.0" })""";
        _module.Write("app/MODULE.csx", TemporaryModule.ModuleFile + $"\ndependencies = Dependencies.Define({From("json")}, {From("text")}, {From("nobody")});\n")
            .Write("app/tazel_registries.txt", "[ours]\nMirror=../registry\nPriority=50\n")
            .Write("app/a/BUILD.csx", Using + "CC.StaticLibrary($\"a_{Build.Get<int>(\"@json//:x\")}\", new());\n")
            .Write("app/b/BUILD.csx", Using + "CC.StaticLibrary($\"b_{Build.Get<int>(\"@json//:x\")}_{Build.Get<int>(\"@text//:x\")}\", new());\n");

        var output = await FetchAsync(0, "//a:a_5", "//b:b_5_4");
        Assert.Contains("fetching com.example:json 1.0.0", output, StringComparison.Ordinal);
        Assert.Contains("fetching com.example:text 1.0.0", output, StringComparison.Ordinal);
        Assert.Contains("not needed by them (com.example:nobody)", output, StringComparison.Ordinal);

        _module.Write("app/b/BUILD.csx", Using + "_ = Build.Get<int>(\"@json//:gone\");\n");
        Assert.Contains("'@json//:gone' (@json//:gone) is not a declared build setting", await FetchAsync(1, "//..."), StringComparison.Ordinal);
    }
}

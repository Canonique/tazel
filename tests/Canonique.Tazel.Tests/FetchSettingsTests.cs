// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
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

    // Packs the module in the directory `name` into deps/ of `user`, which depends on it.
    private void Depend(string user, string name)
    {
        var archive = Path.Combine(_module.Root, user, "deps", name + ".tazel.tar.xz");
        Directory.CreateDirectory(Path.GetDirectoryName(archive)!);
        var root = Path.Combine(_module.Root, name);
        ModuleArchive.Write(root, $"com.example.{name}-0.1.0", archive,
            [.. Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Select(file => Path.GetRelativePath(root, file).Replace('\\', '/'))]);
        _module.Write(user + "/MODULE.csx", TemporaryModule.ModuleFile +
            $"\ndependencies = Dependencies.Define(LocalModule.From(new() {{ Name = \"{name}\", Include = \"deps/{name}.tazel.tar.xz\", Sha256 = \"{Packaging.Sha256Sums.Sha256(archive)}\" }}));");
    }

    [Fact]
    public async Task SettingsOfLocalModulesAreReadInABuildToo()
    {
        // low comes after mid, whose file reads a setting of it; and a package of it is left out of //....
        _module.Write("low/MODULE.csx", TemporaryModule.ModuleFile).Write("low/.tazelignore", "extra\n")
            .Write("low/BUILD.csx", Using + "Setting.Int(\"x\", 2);\n")
            .Write("low/extra/BUILD.csx", Using + "Setting.Int(\"y\", 40);\n")
            .Write("mid/BUILD.csx", Using + "Setting.Int(\"x\", Build.Get<int>(\"@low//:x\") + Build.Get<int>(\"@low//extra:y\"));\n");
        Depend("mid", "low");
        Depend("app", "mid");
        _module.Write("app/BUILD.csx", Using + "CC.StaticLibrary($\"app_{Build.Get<int>(\"@mid//:x\")}\", new());\n");

        var (status, output) = await _module.TazelAsync("app", "query", "//...");
        Assert.True(status == 0, output);
        Assert.Contains("//:app_42", output, StringComparison.Ordinal);
        Assert.Contains("for 1 target", await FetchAsync(0, "//:app_42"), StringComparison.Ordinal);

        _module.Write("app/BUILD.csx", Using + "_ = Build.Get<int>(\"@low//none:x\");\n");
        Assert.Contains("'@low//none:x' (@low//none:x) is not a declared build setting", await FetchAsync(1, "//..."), StringComparison.Ordinal);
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

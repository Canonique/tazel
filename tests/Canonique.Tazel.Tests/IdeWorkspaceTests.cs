// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Driver;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary><c>tazel ide workspace</c> and <c>tazel ide script-options</c>, which IDEs and language servers read.</summary>
public sealed class IdeWorkspaceTests
{
    private static TemporaryModule Sample() => new TemporaryModule()
        .Write("MODULE.csx", TemporaryModule.ModuleFile)
        .Write("lib/BUILD.csx", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.StaticLibrary("greet", new()
            {
                Sources = ["greet.c"], Headers = ["include/greet.h"], IncludeDirectories = ["include"],
                PreprocessorDefinitions = ["GREET=1"], LocalPreprocessorDefinitions = ["OWN=2"], Visibility = Visibility.Public,
            });
            """)
        .Write("lib/greet.c", "int greet(void) { return GREET; }\n")
        .Write("lib/include/greet.h", "int greet(void);\n")
        .Write("app/.tazelignore", "nothing\n")
        .Write("app/BUILD.csx", """
            using Canonique.Tazel.Dsl.Build.Prelude;
              CC.Executable("hello", new() { Sources = ["main.c"], Depends = ["//lib:greet"], Tags = ["demo"] });
            CC.Test("hello_" + "test", new() { Sources = ["main.c"], Depends = ["//lib:greet"] });
            CC.Executable("broken", new() { Sources = ["missing.c"] });
            """)
        .Write("docs/deep/BUILD.csx", "")
        .Write("app/main.c", "#include <greet.h>\nint main(void) { return greet() - 1; }\n");

    private static void SkipWithoutCompiler() =>
        Assert.SkipWhen(Host.Which("clang") is null && Host.Which("gcc") is null && Host.Which("cc") is null, "no C compiler on PATH");

    private static string[] Texts(JsonElement element, string name) => [.. element.GetProperty(name).EnumerateArray().Select(item => item.GetString()!)];

    [Fact]
    public async Task TellsAnIdeTheModelOfTheModule()
    {
        SkipWithoutCompiler();
        using var module = Sample();
        var (status, output) = await module.TazelAsync("app", "ide", "workspace");
        Assert.True(status == 0, output);
        var document = JsonDocument.Parse(output).RootElement;
        Assert.Equal("0.1", document.GetProperty("version").GetString());
        Assert.Equal(module.Root, document.GetProperty("root").GetString());
        Assert.Equal("debug", document.GetProperty("configuration").GetProperty("mode").GetString());
        var targets = document.GetProperty("targets").EnumerateArray().ToDictionary(target => target.GetProperty("label").GetString()!, StringComparer.Ordinal);
        Assert.Equal(4, targets.Count);

        var hello = targets["//app:hello"];
        Assert.Equal("CC.Executable", hello.GetProperty("kind").GetString());
        // The place is that of the name; the one of hello_test is put together, so its line is named from its start.
        Assert.Equal(("app/BUILD.csx", 2, 17), Place(hello));
        Assert.Equal(("app/BUILD.csx", 3, 1), Place(targets["//app:hello_test"]));
        Assert.Equal(["app/main.c"], Texts(hello, "sources"));
        Assert.Equal(["//lib:greet"], Texts(hello, "depends"));
        Assert.Equal(["demo"], Texts(hello, "tags"));
        // What it gets from the library it depends on, and not what the library keeps for itself.
        Assert.Contains("lib/include", Texts(hello, "includeDirectories"));
        Assert.Equal(["GREET=1"], Texts(hello, "defines"));
        Assert.Equal(["GREET=1", "OWN=2"], Texts(targets["//lib:greet"], "defines"));
        Assert.Equal(["lib/include/greet.h"], Texts(targets["//lib:greet"], "headers"));
        var compile = Assert.Single(hello.GetProperty("compile").EnumerateArray());
        Assert.Equal("app/main.c", compile.GetProperty("file").GetString());
        Assert.Contains("-c", Texts(compile, "arguments"));
        Assert.NotEmpty(hello.GetProperty("toolchain").GetProperty("c").GetString()!);
        Assert.True(hello.GetProperty("runnable").GetBoolean());
        Assert.False(hello.GetProperty("test").GetBoolean());
        Assert.True(targets["//app:hello_test"].GetProperty("test").GetBoolean());
        Assert.Contains(hello.GetProperty("executable").GetString()!, Texts(hello, "outputs"));
        Assert.False(targets["//lib:greet"].TryGetProperty("executable", out _));

        // One target that cannot be planned keeps its place, and the others their answer.
        Assert.Contains("missing.c", targets["//app:broken"].GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Empty(Texts(targets["//app:broken"], "sources"));

        var watch = Texts(document, "watch");
        foreach (var file in new[]
        {
            "MODULE.csx", "app/BUILD.csx", "lib/BUILD.csx", "docs/deep/BUILD.csx", "app/.tazelignore", "tazel_settings.txt",
            "app/tazel_settings.txt",
        })
        {
            Assert.Contains(Path.GetFullPath(Path.Combine(module.Root, file)), watch);
        }

        static (string, int, int) Place(JsonElement target) =>
            (target.GetProperty("file").GetString()!, target.GetProperty("line").GetInt32(), target.GetProperty("column").GetInt32());
    }

    [Fact]
    public async Task TheProgramItNamesIsTheOneABuildMakes()
    {
        SkipWithoutCompiler();
        using var module = Sample();
        var (status, output) = await module.TazelAsync(".", "ide", "workspace", "//app:hello", "-o", "made/for/ide.json");
        Assert.True(status == 0, output);
        var target = Assert.Single(JsonDocument.Parse(await File.ReadAllTextAsync(
            Path.Combine(module.Root, "made", "for", "ide.json"), TestContext.Current.CancellationToken)).RootElement.GetProperty("targets").EnumerateArray());
        var program = Path.Combine(module.Root, target.GetProperty("executable").GetString()!);
        Assert.False(File.Exists(program));
        (status, output) = await module.TazelAsync(".", "build", "//app:hello");
        Assert.True(status == 0, output);
        Assert.True(File.Exists(program));

        // compdb makes the directory of its file too.
        (status, output) = await module.TazelAsync(".", "ide", "compdb", "//app:hello", "-o", "other/compile_commands.json");
        Assert.True(status == 0, output);
        Assert.True(File.Exists(Path.Combine(module.Root, "other", "compile_commands.json")));
    }

    [Fact]
    public async Task ATargetOfAnotherPlatformSaysSo()
    {
        using var module = new TemporaryModule().Write("MODULE.csx", TemporaryModule.ModuleFile)
            .Write("BUILD.csx", $$"""
                using Canonique.Tazel.Dsl.Build.Prelude;
                CC.Executable("elsewhere", new() { Sources = ["a.c"], TargetConstraints = [Os.{{(OperatingSystem.IsWindows() ? "Linux" : "Windows")}}] });
                """)
            .Write("a.c", "int main(void) { return 0; }\n");
        var (status, output) = await module.TazelAsync(".", "ide", "workspace");
        Assert.True(status == 0, output);
        var target = Assert.Single(JsonDocument.Parse(output).RootElement.GetProperty("targets").EnumerateArray());
        Assert.NotEmpty(target.GetProperty("incompatible").GetString()!);
        Assert.Empty(Texts(target, "compile"));
        (status, output) = await module.TazelAsync(".", "ide", "workspace", "//:elsewhere");
        Assert.True(status == 0, output);

        // A build passes the manual ones over; an IDE shows them.
        module.Write("BUILD.csx", "using Canonique.Tazel.Dsl.Build.Prelude;\nCC.StaticLibrary(\"by_hand\", new() { Tags = [\"manual\"] });\n");
        (status, output) = await module.TazelAsync(".", "ide", "workspace");
        Assert.True(status == 0, output);
        Assert.Contains("//:by_hand", output, StringComparison.Ordinal);

        File.Delete(Path.Combine(module.Root, "BUILD.csx"));
        (status, output) = await module.TazelAsync(".", "ide", "workspace");
        Assert.True(status == 0, output);
        Assert.Empty(JsonDocument.Parse(output).RootElement.GetProperty("targets").EnumerateArray());
    }

    [Fact]
    public async Task TellsALanguageServerWhatAProjectFileIsCompiledWith()
    {
        using var module = Sample();
        var (status, output) = await module.TazelAsync("app", "ide", "script-options", "BUILD.csx");
        Assert.True(status == 0, output);
        var options = JsonDocument.Parse(output).RootElement;
        Assert.Equal("Canonique.Tazel.Dsl.Build.Prelude.BuildGlobals", options.GetProperty("globals").GetString());
        Assert.Equal(Path.Combine(module.Root, "app", "BUILD.csx"), options.GetProperty("file").GetString());
        Assert.Contains("Canonique.Tazel.Dsl.Common", Texts(options, "imports"));
        Assert.Contains(Texts(options, "references"), file => Path.GetFileName(file) == "Canonique.Tazel.Dsl.dll");
        Assert.All(Texts(options, "references"), file => Assert.True(File.Exists(file), file));

        (status, output) = await module.TazelAsync(".", "--message-format=jsonl", "ide", "script-options", "MODULE.csx");
        Assert.Equal(0, status);
        var message = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonDocument.Parse(line).RootElement)
            .Single(line => line.GetProperty("kind").GetString() == "output");
        Assert.Equal("json", message.GetProperty("format").GetString());
        Assert.EndsWith(".ModuleGlobals", JsonDocument.Parse(message.GetProperty("text").GetString()!).RootElement.GetProperty("globals").GetString(),
            StringComparison.Ordinal);

        (status, output) = await module.TazelAsync("app", "ide", "script-options", "main.c");
        Assert.NotEqual(0, status);
        Assert.Contains("takes a MODULE.csx or a BUILD.csx", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AProjectFileOfAModuleWithAPluginIsCompiledWithItToo()
    {
        using var module = new TemporaryModule();
        using var trust = PluginHost.PluginTrust.UseStore(Path.Combine(module.Root, "trusted-plugins.txt"));
        var plugin = PluginLoadingTests.PackPlugin(module);
        var (status, output) = await module.TazelAsync(".", "plugins", "trust", plugin);
        Assert.True(status == 0, output);
        module.Write("MODULE.csx", TemporaryModule.ModuleFile).Write("BUILD.csx", "");
        var without = await OptionsAsync();

        module.Write("MODULE.csx", TemporaryModule.ModuleFile + $"\nplugins = Plugins.Define(LocalPlugin.From(\"{plugin}\"));");
        var with = await OptionsAsync();
        Assert.Equal("Nothing.dll", Path.GetFileName(Assert.Single(Texts(with, "references").Except(Texts(without, "references"), StringComparer.Ordinal))));
        // This plugin asks for no namespace; what every project file sees stays.
        Assert.Equal(Texts(without, "imports"), Texts(with, "imports"));

        async Task<JsonElement> OptionsAsync()
        {
            var (exit, text) = await module.TazelAsync(".", "--message-format=jsonl", "ide", "script-options", "BUILD.csx");
            Assert.True(exit == 0, text);
            var message = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonDocument.Parse(line).RootElement)
                .Single(line => line.GetProperty("kind").GetString() == "output");
            return JsonDocument.Parse(message.GetProperty("text").GetString()!).RootElement;
        }
    }

    [Fact]
    public async Task StepsAndZigTargetsHaveTheirFilesToo()
    {
        using var module = new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile + "\ntoolchains = Toolchains.Define(\"//toolchains:zig\");\n").Write("fake-tools/zig", "");
        module.Write("toolchains/BUILD.csx", $$"""
                using Canonique.Tazel.Dsl.Build.Toolchain.Prelude;
                Zig.Toolchain("zig", new()
                {
                    ExecutionPlatform = Platform.{{TemporaryModule.HostPlatformMember}}, TargetPlatform = Platform.{{TemporaryModule.HostPlatformMember}},
                    Tools = new() { Zig = @"{{Path.Combine(module.Root, "fake-tools", "zig")}}" },
                });
                """)
            .Write("BUILD.csx", """
                using Canonique.Tazel.Dsl.Build.Prelude;
                using Canonique.Tazel.PluginApi.Steps;
                Zig.Executable("zapp", new() { RootSourceFile = "main.zig" });
                Step.Declare("copy", new() { Inputs = ["in.txt"], Outputs = ["out.txt"], Run = (step, cancel) => System.Threading.Tasks.Task.CompletedTask });
                """)
            .Write("main.zig", "pub fn main() void {}\n").Write("in.txt", "");
        var (status, output) = await module.TazelAsync(".", "ide", "workspace");
        Assert.True(status == 0, output);
        var targets = JsonDocument.Parse(output).RootElement.GetProperty("targets").EnumerateArray()
            .ToDictionary(target => target.GetProperty("label").GetString()!, StringComparer.Ordinal);
        Assert.Equal("Zig.Executable", targets["//:zapp"].GetProperty("kind").GetString());
        Assert.Contains("main.zig", Texts(targets["//:zapp"], "sources"));
        Assert.Empty(Texts(targets["//:zapp"], "compile"));
        Assert.False(targets["//:zapp"].TryGetProperty("toolchain", out _));
        Assert.Equal("Step", targets["//:copy"].GetProperty("kind").GetString());
        Assert.Equal(["in.txt"], Texts(targets["//:copy"], "sources"));
        Assert.Contains(Texts(targets["//:copy"], "outputs"), file => file.EndsWith("out.txt", StringComparison.Ordinal));
    }

    [Fact]
    public void ParsesTheSubcommands()
    {
        var ide = Assert.IsType<IdeWorkspaceCommand>(CommandLine.Parse(["ide", "workspace", "//app:hello", "-o", "x.json"]));
        Assert.Equal(["//app:hello"], ide.Labels);
        Assert.Equal("x.json", ide.OutputPath);
        Assert.Equal("BUILD.csx", Assert.IsType<IdeScriptOptionsCommand>(CommandLine.Parse(["ide", "script-options", "BUILD.csx"])).File);
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["ide", "script-options"]));
        Assert.Contains("did you mean workspace?", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["ide", "workspce"])).Message, StringComparison.Ordinal);
    }
}

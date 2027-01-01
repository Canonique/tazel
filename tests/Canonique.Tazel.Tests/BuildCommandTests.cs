// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Project;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>Whole commands on a real compiler; skipped where none is on PATH.</summary>
public sealed class BuildCommandTests
{
    private const string Build = """
        using Canonique.Tazel.Dsl.Build.Prelude;
        var math = CC.StaticLibrary("math", new()
        {
            Sources = ["math.cpp"],
            Headers = ["math.hpp"],
            Visibility = Visibility.Module,
        });
        CC.Executable("app", new()
        {
            Sources = ["main.cpp", "half.c"],
            Depends = ["//:math"],
            CCompilerOptions = ["-DONLY_C"],
            CppCompilerOptions = ["-DONLY_CXX"],
            RuntimeData = ["data.txt"],
        });
        CC.Test("math_test", new() { Sources = ["math_test.cpp"], Depends = ["//:math"], ShardCount = 2 });
        CC.Test("failing", new() { Sources = ["failing.cpp"], Tags = ["manual"] });
        """;

    private static TemporaryModule Sample() => new TemporaryModule()
        .Write("MODULE.csx", TemporaryModule.ModuleFile)
        .Write("BUILD.csx", Build)
        .Write("math.hpp", "int add(int a, int b);\n")
        .Write("math.cpp", "#include \"math.hpp\"\nint add(int a, int b) { return a + b; }\n")
        .Write("half.c", "#ifdef ONLY_CXX\n#error C++ options reached C\n#endif\nint half(int x) { return x / 2; }\n")
        .Write("main.cpp", """
            #include <cstdio>
            #include "math.hpp"
            #ifdef ONLY_C
            #error C options reached C++
            #endif
            extern "C" int half(int);
            int main() {
              std::FILE* f = std::fopen("data.txt", "r");
              return f != nullptr && add(half(40), 1) == 21 ? 0 : 1;
            }
            """)
        .Write("data.txt", "data\n")
        .Write("math_test.cpp", "#include \"math.hpp\"\nint main() { return add(2, 2) == 4 ? 0 : 1; }\n")
        .Write("failing.cpp", "int main() { return 3; }\n");

    /// <summary>Skips a test that needs a C++ compiler with its headers.</summary>
    private static void SkipWithoutCompiler()
    {
        Assert.SkipWhen(Host.Which("clang++") is null && Host.Which("g++") is null, "no C++ compiler on PATH");
        // clang on Windows takes the C and C++ headers of MSVC from the environment that vcvars sets.
        Assert.SkipWhen(OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("INCLUDE") is null,
            "no MSVC environment (INCLUDE) for the headers of clang on Windows");
    }

    [Fact]
    public async Task BuildsRunsAndTestsAModule()
    {
        SkipWithoutCompiler();
        using var module = Sample();
        var (status, output) = await module.TazelAsync(".", "build", "//...");
        Assert.True(status == 0, output);
        Assert.Contains("Compiling //:app half.c", output, StringComparison.Ordinal);

        // Nothing changed, so nothing runs again.
        (status, output) = await module.TazelAsync(".", "build", "//...");
        Assert.True(status == 0, output);
        Assert.DoesNotContain("Compiling", output, StringComparison.Ordinal);

        // current points to the configuration just built; another configuration builds beside it and takes current.
        var configurations = Path.Combine(module.Root, ".tazel", "out", $"{Host.Platform.Name()}-debug");
        var executable = OperatingSystem.IsWindows() ? "app.exe" : "app";
        var first = Path.Combine(configurations, "current", executable);
        Assert.True(File.Exists(first), output);
        var firstTarget = new DirectoryInfo(Path.Combine(configurations, "current")).LinkTarget;
        (status, output) = await module.TazelAsync(".", "build", "//:app", "--compiler-options=-DANOTHER");
        Assert.True(status == 0, output);
        Assert.NotEqual(firstTarget, new DirectoryInfo(Path.Combine(configurations, "current")).LinkTarget);
        Assert.Equal(2, Directory.GetDirectories(configurations).Count(directory => new DirectoryInfo(directory).LinkTarget is null));

        (status, output) = await module.TazelAsync(".", "run", "//:app");
        Assert.True(status == 0, output);

        (status, output) = await module.TazelAsync(".", "test", "//...");
        Assert.True(status == 0, output);
        Assert.Contains("//:math_test", output, StringComparison.Ordinal);
        Assert.DoesNotContain("//:failing", output, StringComparison.Ordinal);
        var testLogs = Path.Combine(configurations, "current", "testlogs");
        var mathLogs = Assert.Single(Directory.GetDirectories(testLogs, "math_test-*"));
        Assert.True(File.Exists(Path.Combine(mathLogs, "test.log")));
        Assert.Equal("//:math_test\n", File.ReadAllText(Path.Combine(mathLogs, "label")));
        using (var store = ActionStore.Open(Path.Combine(module.Root, ".tazel")))
        {
            var configuration = new DirectoryInfo(Path.Combine(configurations, "current")).ResolveLinkTarget(true)!.FullName;
            var name = $"{Path.GetFileName(configurations)}/{Path.GetFileName(configuration)}";
            Assert.Matches("^[0-9a-f]{64}$", store.ReadTest(name, "//:math_test")!.Passed);
            Assert.False(store.ReadTest(name, "//:math_test")!.Failed);
        }

        // Compilations write into their own action directories; the log of each run is kept there.
        var actions = Path.Combine(module.Root, ".tazel", "build", $"{Host.Platform.Name()}-debug", "actions");
        var objects = FileTree.Files(actions, "math.cpp.o").ToList();
        Assert.NotEmpty(objects);
        foreach (var made in objects)
        {
            var action = Path.GetDirectoryName(Path.GetDirectoryName(made))!;
            Assert.Matches("^[0-9a-f]{64}$", Path.GetFileName(action));
            Assert.True(File.Exists(Path.Combine(action, "deps", "math.cpp.o.d")));
            Assert.Contains("exit 0", File.ReadAllText(Path.Combine(action, "logs", "output.txt")), StringComparison.Ordinal);
        }

        (status, output) = await module.TazelAsync(".", "log", "what-ran");
        Assert.True(status == 0, output);
        Assert.Contains("//:math_test", output, StringComparison.Ordinal);

        (status, output) = await module.TazelAsync(".", "test", "//:failing");
        Assert.Equal(3, status);
        Assert.Contains("FAILED", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReportsTestsWhileTheyRunWithTheFilesOfTheirCases()
    {
        Assert.SkipWhen(Host.Which("clang") is null && Host.Which("gcc") is null && Host.Which("cc") is null, "no C compiler on PATH");
        Assert.SkipWhen(OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("INCLUDE") is null,
            "no MSVC environment (INCLUDE) for the headers of clang on Windows");
        using var module = new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile)
            .Write("BUILD.csx", """
                using Canonique.Tazel.Dsl.Build.Prelude;
                CC.Test("cases", new() { Sources = ["cases.c"], ShardCount = 2 });
                CC.Test("crash", new() { Sources = ["crash.c"], Arguments = ["write"] });
                """)
            .Write("cases.c", """
                #define _CRT_SECURE_NO_WARNINGS
                #include <stdio.h>
                #include <stdlib.h>
                int main(void) { FILE *f = fopen(getenv("XML_OUTPUT_FILE"), "w"); fputs("<testsuites/>", f); fclose(f); return getenv("BAZEL_TEST") == NULL; }
                """)
            .Write("crash.c", "int main(void) { return 4; }\n");

        var (status, output) = await module.TazelAsync(".", "--message-format=jsonl", "test", "//...");
        Assert.Equal(3, status);
        var tests = Tests(output);
        Assert.Equal(("test-plan", 2), (Kind(tests[0]), tests[0].GetProperty("total").GetInt32()));
        foreach (var label in new[] { "//:cases", "//:crash" })
        {
            var own = tests.Where(test => test.TryGetProperty("label", out var name) && name.GetString() == label).Select(Kind).ToList();
            Assert.Equal(["test-started", "test"], own.Take(2));
        }

        Assert.Equal("test-summary", Kind(tests[^1]));
        Assert.Equal(["test-1.xml", "test-2.xml"], ReportsOf(tests, "//:cases"));
        Assert.Empty(ReportsOf(tests, "//:crash"));

        // A pass that is looked up does not start, and still has its files.
        (_, output) = await module.TazelAsync(".", "--message-format=jsonl", "test", "//:cases");
        tests = Tests(output);
        Assert.DoesNotContain(tests, test => Kind(test) == "test-started");
        Assert.Equal(["test-1.xml", "test-2.xml"], ReportsOf(tests, "//:cases"));

        // What does not build is no failed test.
        module.Write("crash.c", "int main(void) { return nothing; }\n");
        (status, output) = await module.TazelAsync(".", "--message-format=jsonl", "test", "//...");
        Assert.Equal(1, status);
        Assert.Contains("\"status\":\"not-built\"", output, StringComparison.Ordinal);

        static string? Kind(System.Text.Json.JsonElement message) => message.GetProperty("kind").GetString();

        static System.Collections.Generic.List<System.Text.Json.JsonElement> Tests(string output) =>
            [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => System.Text.Json.JsonDocument.Parse(line).RootElement)
                .Where(message => Kind(message)!.StartsWith("test", StringComparison.Ordinal) && Kind(message) != "test-log")];

        static string[] ReportsOf(System.Collections.Generic.List<System.Text.Json.JsonElement> tests, string label) =>
            tests.Single(test => Kind(test) == "test" && test.GetProperty("label").GetString() == label).TryGetProperty("reports", out var reports)
                ? [.. reports.EnumerateArray().Select(report => File.Exists(report.GetString()) ? Path.GetFileName(report.GetString()!) : "missing")]
                : [];
    }

    [Fact]
    public async Task TheCadreCelesteGraphSkipsWhatDidNotChangeAndRebuildsWhatDid()
    {
        SkipWithoutCompiler();
        using var module = Sample();
        var (status, output) = await module.TazelAsync(".", "build", "//:app");
        Assert.True(status == 0, output);
        Assert.True(File.Exists(Path.Combine(module.Root, ".tazel", "graph", "graph.sqlite3")), output);

        // Nothing changed: every action is green in the graph, and nothing runs.
        (status, output) = await module.TazelAsync(".", "build", "//:app");
        Assert.True(status == 0, output);
        Assert.Contains("actions were current by the Cadre Celeste graph", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Compiling", output, StringComparison.Ordinal);

        // Saved again with the same bytes: a new stamp, the same content, so still nothing runs.
        module.Write("half.c", File.ReadAllText(Path.Combine(module.Root, "half.c")));
        (status, output) = await module.TazelAsync(".", "build", "//:app");
        Assert.True(status == 0, output);
        Assert.DoesNotContain("Compiling", output, StringComparison.Ordinal);

        // An edit compiles that file again, and only that one.
        module.Write("half.c", "int half(int x) { return x >> 1; }\n");
        (status, output) = await module.TazelAsync(".", "build", "//:app");
        Assert.True(status == 0, output);
        Assert.Contains("Compiling //:app half.c", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Compiling //:app main.cpp", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Compiling //:math", output, StringComparison.Ordinal);

        // A header that a compilation read, known from its depfile, is a dependency in the graph too.
        module.Write("math.hpp", "int add(int a, int b);\nint add3(int a, int b, int c);\n");
        (status, output) = await module.TazelAsync(".", "build", "//:app");
        Assert.True(status == 0, output);
        Assert.Contains("Compiling //:math math.cpp", output, StringComparison.Ordinal);
        Assert.Contains("Compiling //:app main.cpp", output, StringComparison.Ordinal);

        // Another command line is another key: the actions run again.
        (status, output) = await module.TazelAsync(".", "build", "//:app", "--compiler-options=-DGRAPH");
        Assert.True(status == 0, output);
        Assert.Contains("Compiling", output, StringComparison.Ordinal);

        // A deleted output is noticed by its stamp.
        var program = Path.Combine(module.Root, ".tazel", "out", $"{Host.Platform.Name()}-debug", "current",
            OperatingSystem.IsWindows() ? "app.exe" : "app");
        File.Delete(program);
        (status, output) = await module.TazelAsync(".", "build", "//:app", "--compiler-options=-DGRAPH");
        Assert.True(status == 0, output);
        Assert.Contains("Linking //:app", output, StringComparison.Ordinal);
        Assert.True(File.Exists(program));
    }

    [Fact]
    public async Task ACompilerErrorStopsTheBuildWithItsCommand()
    {
        SkipWithoutCompiler();
        using var module = Sample();
        module.Write("math.cpp", "this is not C++\n");
        var (status, output) = await module.TazelAsync(".", "build", "//:app");
        Assert.Equal(1, status);
        Assert.True(output.Contains("FAILED Compiling //:math math.cpp", StringComparison.Ordinal), output);
        Assert.True(output.Contains("-c math.cpp", StringComparison.Ordinal), output);
    }

    [Fact]
    public async Task ASandboxAskedForStopsTheBuild()
    {
        using var module = Sample();
        module.Write("tazel_options.txt", "sandboxing-with-microvm: true;");
        var (status, output) = await module.TazelAsync(".", "build", "//...");
        Assert.Equal(1, status);
        Assert.Contains("and not builds, tests, plugins or tools, so nothing ran", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADotIncludesThePackagesOwnDirectory()
    {
        Assert.SkipWhen(Host.Which("clang++") is null && Host.Which("g++") is null, "no C++ compiler on PATH");
        Assert.SkipWhen(OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("INCLUDE") is null,
            "no MSVC environment for clang on Windows");
        using var module = new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile)
            .Write("lib/BUILD.csx", """
                using Canonique.Tazel.Dsl.Build.Prelude;
                CC.StaticLibrary("greet", new()
                {
                    Sources = ["greet.cpp"], Headers = ["greet.hpp"], IncludeDirectories = ["."], Visibility = Visibility.Public,
                });
                """)
            .Write("lib/greet.hpp", "#pragma once\nint greet();\n")
            .Write("lib/greet.cpp", "#include \"greet.hpp\"\nint greet() { return 3; }\n")
            .Write("BUILD.csx", "using Canonique.Tazel.Dsl.Build.Prelude;\nCC.Executable(\"app\", new() { Sources = [\"main.cpp\"], Depends = [\"//lib:greet\"] });\n")
            .Write("main.cpp", "#include \"greet.hpp\"\nint main() { return greet() == 3 ? 0 : 1; }\n");
        var (status, output) = await module.TazelAsync(".", "run", "//:app");
        Assert.True(status == 0, output);

        // Only "." alone: a path with a "." part still is no path below the package.
        module.Write("lib/BUILD.csx", "using Canonique.Tazel.Dsl.Build.Prelude;\nCC.StaticLibrary(\"greet\", new() { IncludeDirectories = [\"./sub\"], Visibility = Visibility.Public });\n");
        (status, output) = await module.TazelAsync(".", "build", "//lib:greet");
        Assert.Equal(1, status);
        Assert.True(output.Contains("has no . or .. parts", StringComparison.Ordinal), output);
    }

    [Fact]
    public async Task PrintsHowToStartAProgramWithoutStartingIt()
    {
        Assert.SkipWhen(Host.Which("clang") is null && Host.Which("gcc") is null && Host.Which("cc") is null, "no C compiler on PATH");
        Assert.SkipWhen(OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("INCLUDE") is null,
            "no MSVC environment (INCLUDE) for the headers of clang on Windows");
        using var module = new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile)
            .Write("BUILD.csx", """
                using System.Collections.Generic;
                using Canonique.Tazel.Dsl.Build.Prelude;
                CC.Executable("app", new()
                {
                    Sources = ["main.c"],
                    Arguments = ["first"],
                    EnvironmentVariables = new Dictionary<string, string> { ["TAZEL_PRINTED"] = "yes" },
                });
                """)
            .Write("main.c", "#include <stdio.h>\nint main(void) { fclose(fopen(\"started\", \"w\")); return 7; }\n");

        var (status, output) = await module.TazelAsync(".", "--message-format=jsonl", "run", "//:app", "--print-command", "--", "a b", "--print-command");
        Assert.True(status == 0, output);
        var line = Assert.Single(output.Split('\n'), line => line.StartsWith("{\"kind\":\"program\"", StringComparison.Ordinal));
        using var document = System.Text.Json.JsonDocument.Parse(line);
        var program = document.RootElement;
        Assert.Equal("//:app", program.GetProperty("label").GetString());
        Assert.Equal(["first", "a b", "--print-command"], program.GetProperty("arguments").EnumerateArray().Select(argument => argument.GetString()));
        var variables = program.GetProperty("environment").EnumerateArray().Select(variable => variable.GetString()).ToList();
        Assert.Contains("TAZEL_PRINTED=yes", variables);
        Assert.DoesNotContain(variables, variable => variable!.StartsWith("HOME=", StringComparison.Ordinal));
        var directory = program.GetProperty("directory").GetString()!;
        Assert.True(Path.IsPathFullyQualified(directory) && Directory.Exists(directory), directory);
        Assert.False(File.Exists(Path.Combine(directory, "started")));

        // What is printed starts the program.
        using var started = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(program.GetProperty("program").GetString()!) { WorkingDirectory = directory })!;
        await started.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(7, started.ExitCode);
        Assert.True(File.Exists(Path.Combine(directory, "started")));

        (status, output) = await module.TazelAsync(".", "--color", "never", "run", "//:app", "--print-command");
        Assert.True(status == 0, output);
        Assert.Contains($"directory: {directory}", output, StringComparison.Ordinal);
        Assert.Contains("environment: TAZEL_PRINTED=yes", output, StringComparison.Ordinal);
        Assert.Matches("command: .*app.* first", output);
    }

    [Fact]
    public async Task BuildsAZigProgramThatImportsAModule()
    {
        Assert.SkipWhen(Host.Which("zig") is null, "no zig on PATH");
        using var module = new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile)
            .Write("BUILD.csx", """
                using System.Collections.Generic;
                using Canonique.Tazel.Dsl.Build.Prelude;
                Zig.Module("core", new() { RootSourceFile = "core.zig" });
                Zig.Executable("app", new()
                {
                    RootSourceFile = "main.zig",
                    ModuleImports = new Dictionary<string, string> { ["core"] = ":core" },
                });
                Zig.Test("core_test", new() { RootSourceFile = "core.zig" });
                """)
            .Write("core.zig", "const std = @import(\"std\");\npub fn add(a: i32, b: i32) i32 { return a + b; }\ntest \"add\" { try std.testing.expect(add(1, 2) == 3); }\n")
            .Write("main.zig", "const core = @import(\"core\");\npub fn main() !void { if (core.add(1, 2) != 3) return error.Wrong; }\n");
        var (status, output) = await module.TazelAsync(".", "test", "//...");
        Assert.True(status == 0, output);
        (status, output) = await module.TazelAsync(".", "run", "//:app");
        Assert.True(status == 0, output);
    }

    [Fact]
    public async Task PackagesTheModuleReproducibly()
    {
        using var module = Sample();
        var (status, output) = await module.TazelAsync(".", "package");
        Assert.True(status == 0, output);
        var archive = Path.Combine(module.Root, ".tazel", "package", "com.example.sample-0.1.0.tazel.tar.xz");
        var first = Archive.Sha256Sums.Sha256(archive);
        Assert.Equal($"{first}  com.example.sample-0.1.0.tazel.tar.xz\n", await File.ReadAllTextAsync(archive + ".sha256sums", TestContext.Current.CancellationToken));
        (status, _) = await module.TazelAsync(".", "package");
        Assert.Equal(0, status);
        Assert.Equal(first, Archive.Sha256Sums.Sha256(archive));
    }

    [Fact]
    public async Task ADependencyComesFromItsArchive()
    {
        using var library = new TemporaryModule()
            .Write("MODULE.csx", """
                using Canonique.Tazel.Dsl.Module.Prelude;
                module = Module.Define(new() { Group = "com.example", Name = "lib", Version = "1.0.0" });
                """)
            .Write("BUILD.csx", "using Canonique.Tazel.Dsl.Build.Prelude;\nCC.StaticLibrary(\"lib\", new() { Visibility = Visibility.Public });\nCC.StaticLibrary(\"hidden\", new() { Visibility = Visibility.Module });");
        var (status, output) = await library.TazelAsync(".", "package");
        Assert.True(status == 0, output);
        var archive = Path.Combine(library.Root, ".tazel", "package", "com.example.lib-1.0.0.tazel.tar.xz");
        var sha = Archive.Sha256Sums.Sha256(archive);

        using var app = new TemporaryModule();
        Directory.CreateDirectory(Path.Combine(app.Root, "deps"));
        File.Copy(archive, Path.Combine(app.Root, "deps", "lib.tazel.tar.xz"));
        app.Write("MODULE.csx", TemporaryModule.ModuleFile + $$"""

                dependencies = Dependencies.Define(LocalModule.From(new() { Name = "lib", Include = "deps/lib.tazel.tar.xz", Sha256 = "{{sha}}" }));
                """)
            .Write("BUILD.csx", "using Canonique.Tazel.Dsl.Build.Prelude;\nCC.StaticLibrary(\"app\", new() { Depends = [\"@lib//:lib\"] });");
        var workspace = await app.LoadAsync();
        Assert.Contains(workspace.Targets.Keys, label => label.ToString() == "@lib//:lib");

        app.Write("BUILD.csx", "using Canonique.Tazel.Dsl.Build.Prelude;\nCC.StaticLibrary(\"app\", new() { Depends = [\"@lib//:hidden\"] });");
        var error = await Assert.ThrowsAsync<Project.ProjectException>(() => app.LoadAsync());
        Assert.Contains("@lib//:hidden is module", error.Message, StringComparison.Ordinal);

        app.Write("MODULE.csx", TemporaryModule.ModuleFile + """

                dependencies = Dependencies.Define(LocalModule.From(new() { Name = "lib", Include = "deps/lib.tazel.tar.xz", Sha256 = "0000000000000000000000000000000000000000000000000000000000000000" }));
                """);
        error = await Assert.ThrowsAsync<Project.ProjectException>(() => app.LoadAsync());
        Assert.Contains("has the SHA-256", error.Message, StringComparison.Ordinal);
    }
}

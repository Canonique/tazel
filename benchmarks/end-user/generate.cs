// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

// Generates the workload of the end-user benchmarks: one C++ project, the same sources in the layout of Tazel, Bazel,
// Gradle (Kotlin DSL) and Cargo. Library k depends on libraries k-1 and k-2; the program on the last library. All four
// compile with GCC: Gradle's C++ plugins take it on Linux and offer the Kotlin DSL no way to choose clang, Tazel gets
// it from a registered toolchain, and the driver points Bazel and Cargo's cc crate at it through CC and CXX.
//
// Usage: dotnet run benchmarks/end-user/generate.cs -- <output directory> <libraries> <files per library>

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

const string RulesCc = "0.2.28";
const string CcCrate = "1.11.3";
string[] Flags = ["-std=c++17", "-O2"];

if (args.Length != 3 || !int.TryParse(args[1], CultureInfo.InvariantCulture, out var libraries) || libraries < 2 ||
    !int.TryParse(args[2], CultureInfo.InvariantCulture, out var files) || files < 1)
{
    Console.Error.WriteLine("usage: dotnet run benchmarks/end-user/generate.cs -- <output directory> <libraries ≥ 2> <files per library ≥ 1>");
    return 2;
}

var output = Path.GetFullPath(args[0]);
if (Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any())
{
    Console.Error.WriteLine($"{output} is not empty");
    return 2;
}

IEnumerable<int> DependenciesOf(int library) => new[] { library - 1, library - 2 }.Where(d => d >= 0);
string Lib(int k) => $"lib{k}";
string Quote(string text) => $"\"{text}\"";

foreach (var tool in new[] { "tazel", "bazel", "gradle", "cargo" })
{
    var root = Path.Combine(output, tool);
    WriteSources(root, tool == "cargo" ? "crates" : "libs");
    switch (tool)
    {
        case "tazel":
            WriteTazel(root);
            break;
        case "bazel":
            WriteBazel(root);
            break;
        case "gradle":
            WriteGradle(root);
            break;
        default:
            WriteCargo(root);
            break;
    }
}

Console.WriteLine($"{libraries} libraries × {files} files in {output}/{{tazel,bazel,gradle,cargo}}");
return 0;

void Write(string path, string text)
{
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, text.ReplaceLineEndings("\n"));
}

// Every library: a public header and its sources; each function does a little real work so that a compile is not
// empty, and calls into the libraries it depends on.
void WriteSources(string root, string libs)
{
    Write(Path.Combine(root, "common", "include", "common", "config.hpp"), """
        #pragma once
        // Included by every library: an edit here rebuilds the whole graph.
        #define BENCH_VERSION 1
        """);
    for (var k = 0; k < libraries; k++)
    {
        var header = new StringBuilder($"#pragma once\n#include <common/config.hpp>\nnamespace {Lib(k)} {{\n");
        for (var f = 0; f < files; f++)
        {
            header.Append(CultureInfo.InvariantCulture, $"int f{f}(int x);\n");
        }

        Write(Path.Combine(root, libs, Lib(k), "include", Lib(k), $"{Lib(k)}.hpp"), header.Append("}\n").ToString());
        for (var f = 0; f < files; f++)
        {
            var calls = string.Concat(DependenciesOf(k).Select(d => $" + {Lib(d)}::f{f % files}(x)"));
            var includes = string.Concat(DependenciesOf(k).Select(d => $"#include <{Lib(d)}/{Lib(d)}.hpp>\n"));
            Write(Path.Combine(root, libs, Lib(k), "src", $"f{f}.cpp"), $$"""
                #include <{{Lib(k)}}/{{Lib(k)}}.hpp>
                {{includes}}#include <algorithm>
                #include <numeric>
                #include <string>
                #include <vector>
                namespace {{Lib(k)}} {
                int f{{f}}(int x) {
                    std::vector<int> values(static_cast<std::size_t>(x % 17 + 8));
                    std::iota(values.begin(), values.end(), x);
                    std::sort(values.rbegin(), values.rend());
                    std::string text = std::to_string(values.front()) + "-{{k}}-{{f}}";
                    return static_cast<int>(text.size()) + BENCH_VERSION{{calls}};
                }
                }
                """);
        }
    }

    var sum = string.Join(" + ", Enumerable.Range(0, files).Select(f => $"{Lib(libraries - 1)}::f{f}(argc)"));
    Write(Path.Combine(root, "app", "src", "main.cpp"), $$"""
        #include <{{Lib(libraries - 1)}}/{{Lib(libraries - 1)}}.hpp>
        #include <cstdio>
        extern "C" int app_main(int argc) {
            std::printf("%d\n", {{sum}});
            return 0;
        }
        #ifndef BENCH_NO_MAIN
        int main(int argc, char**) { return app_main(argc); }
        #endif
        """);
}

void WriteTazel(string root)
{
    Write(Path.Combine(root, "MODULE.csx"), """
        using Progmasoft.Tazel.Dsl.Module.Prelude;
        module = Module.Define(new() { Group = "com.example", Name = "bench", Version = "1.0.0" });
        toolchains = Toolchains.Define("//toolchains:gcc");
        """);
    Write(Path.Combine(root, "toolchains", "BUILD.csx"), """
        using Progmasoft.Tazel.Dsl.Build.Toolchain.Prelude;
        using Progmasoft.Tazel.Dsl.Common;
        CC.Toolchain("gcc", new()
        {
            ExecutionPlatform = Platform.LinuxAmd64,
            TargetPlatform = Platform.LinuxAmd64,
            Tools = new() { CCompiler = "gcc", CppCompiler = "g++", Linker = "g++", Archiver = "ar" },
        });
        """);
    var flags = string.Join(", ", Flags.Select(Quote));
    Write(Path.Combine(root, "common", "BUILD.csx"), """
        using Progmasoft.Tazel.Dsl.Build.Prelude;
        CC.StaticLibrary("common", new() { Headers = new Glob("include/**/*.hpp"), IncludeDirectories = ["include"], Visibility = Visibility.Public });
        """);
    for (var k = 0; k < libraries; k++)
    {
        var depends = string.Join(", ", DependenciesOf(k).Select(d => Quote($"//libs/{Lib(d)}:{Lib(d)}")).Prepend(Quote("//common:common")));
        Write(Path.Combine(root, "libs", Lib(k), "BUILD.csx"), $$"""
            using Progmasoft.Tazel.Dsl.Build.Prelude;
            CC.StaticLibrary("{{Lib(k)}}", new()
            {
                Sources = new Glob("src/*.cpp"),
                Headers = new Glob("include/**/*.hpp"),
                IncludeDirectories = ["include"],
                CppCompilerOptions = [{{flags}}],
                Depends = [{{depends}}],
                Visibility = Visibility.Public,
            });
            """);
    }

    Write(Path.Combine(root, "app", "BUILD.csx"), $$"""
        using Progmasoft.Tazel.Dsl.Build.Prelude;
        CC.Executable("app", new() { Sources = ["src/main.cpp"], CppCompilerOptions = [{{flags}}], Depends = ["//libs/{{Lib(libraries - 1)}}:{{Lib(libraries - 1)}}"] });
        """);
}

void WriteBazel(string root)
{
    Write(Path.Combine(root, ".bazelversion"), "9.2.0\n");
    Write(Path.Combine(root, "MODULE.bazel"), $"""
        module(name = "bench", version = "1.0.0")
        bazel_dep(name = "rules_cc", version = "{RulesCc}")
        """);
    // No disk or remote cache: a clean build is clean.
    Write(Path.Combine(root, ".bazelrc"), "common --disk_cache= --remote_cache=\n");
    var copts = string.Join(", ", Flags.Select(Quote));
    Write(Path.Combine(root, "common", "BUILD.bazel"), """
        load("@rules_cc//cc:cc_library.bzl", "cc_library")
        cc_library(name = "common", hdrs = glob(["include/**/*.hpp"]), includes = ["include"], visibility = ["//visibility:public"])
        """);
    for (var k = 0; k < libraries; k++)
    {
        var deps = string.Join(", ", DependenciesOf(k).Select(d => Quote($"//libs/{Lib(d)}")).Prepend(Quote("//common")));
        Write(Path.Combine(root, "libs", Lib(k), "BUILD.bazel"), $$"""
            load("@rules_cc//cc:cc_library.bzl", "cc_library")
            cc_library(
                name = "{{Lib(k)}}",
                srcs = glob(["src/*.cpp"]),
                hdrs = glob(["include/**/*.hpp"]),
                includes = ["include"],
                copts = [{{copts}}],
                linkstatic = True,
                deps = [{{deps}}],
                visibility = ["//visibility:public"],
            )
            """);
    }

    Write(Path.Combine(root, "app", "BUILD.bazel"), $$"""
        load("@rules_cc//cc:cc_binary.bzl", "cc_binary")
        cc_binary(name = "app", srcs = ["src/main.cpp"], copts = [{{copts}}], deps = ["//libs/{{Lib(libraries - 1)}}"])
        """);
}

void WriteGradle(string root)
{
    var projects = Enumerable.Range(0, libraries).Select(k => Quote($":libs:{Lib(k)}")).Append(Quote(":app"));
    Write(Path.Combine(root, "settings.gradle.kts"), $"""
        rootProject.name = "bench"
        include({string.Join(", ", projects)})
        """);
    // The build cache is off, so a clean build is clean.
    Write(Path.Combine(root, "gradle.properties"), "org.gradle.caching=false\norg.gradle.parallel=true\n");
    var args = string.Join(", ", Flags.Select(Quote));
    Write(Path.Combine(root, "build.gradle.kts"), $$"""
        subprojects {
            plugins.withType<CppBasePlugin> {
                tasks.withType<CppCompile>().configureEach {
                    compilerArgs.addAll({{args}})
                    includes.from(rootProject.file("common/include"))
                }
            }
        }
        """);
    // A header-only library makes no archive in Gradle, yet its consumers would link one, and a library takes one
    // public header directory: the common headers are an include directory of every compile instead (above).
    for (var k = 0; k < libraries; k++)
    {
        var deps = string.Concat(DependenciesOf(k).Select(d => $"\n        api(project(\":libs:{Lib(d)}\"))"));
        Write(Path.Combine(root, "libs", Lib(k), "build.gradle.kts"), $$"""
            plugins { `cpp-library` }
            library {
                linkage = listOf(Linkage.STATIC)
                source.from(file("src"))
                publicHeaders.from(file("include"))
                dependencies {{{deps}}
                }
            }
            """);
    }

    Write(Path.Combine(root, "app", "build.gradle.kts"), $$"""
        plugins { `cpp-application` }
        application {
            source.from(file("src"))
            dependencies { implementation(project(":libs:{{Lib(libraries - 1)}}")) }
        }
        """);
}

void WriteCargo(string root)
{
    var members = Enumerable.Range(0, libraries).Select(k => Quote($"crates/{Lib(k)}")).Append(Quote("app"));
    Write(Path.Combine(root, "Cargo.toml"), $"""
        [workspace]
        resolver = "3"
        members = [{string.Join(", ", members)}]

        [workspace.dependencies]
        cc = "={CcCrate}"
        """);
    var flags = string.Concat(Flags.Select(flag => $".flag({Quote(flag)})"));
    for (var k = 0; k < libraries; k++)
    {
        var deps = string.Concat(DependenciesOf(k).Select(d => $"{Lib(d)} = {{ path = \"../{Lib(d)}\" }}\n"));
        var includes = string.Concat(DependenciesOf(k).Select(d => $".include(\"../{Lib(d)}/include\")"));
        Write(Path.Combine(root, "crates", Lib(k), "Cargo.toml"), $"""
            [package]
            name = "{Lib(k)}"
            version = "1.0.0"
            edition = "2024"
            links = "{Lib(k)}"

            [dependencies]
            {deps}
            [build-dependencies]
            cc.workspace = true
            """);
        // Rust links a dependency's archive only when the crate is used; naming it links the C++ under it.
        var uses = string.Concat(DependenciesOf(k).Select(d => $"extern crate {Lib(d)};\n"));
        Write(Path.Combine(root, "crates", Lib(k), "src", "lib.rs"), $"// The C++ of this library is built by build.rs.\n{uses}");
        Write(Path.Combine(root, "crates", Lib(k), "build.rs"), $$"""
            fn main() {
                let sources: Vec<_> = std::fs::read_dir("src").unwrap()
                    .map(|entry| entry.unwrap().path())
                    .filter(|path| path.extension().is_some_and(|extension| extension == "cpp"))
                    .collect();
                for source in &sources { println!("cargo::rerun-if-changed={}", source.display()); }
                println!("cargo::rerun-if-changed=include");
                println!("cargo::rerun-if-changed=../../common/include");
                cc::Build::new().cpp(true).files(&sources).include("include").include("../../common/include"){{includes}}{{flags}}.compile("{{Lib(k)}}");
            }
            """);
    }

    Write(Path.Combine(root, "app", "Cargo.toml"), $$"""
        [package]
        name = "app"
        version = "1.0.0"
        edition = "2024"

        [dependencies]
        {{Lib(libraries - 1)}} = { path = "../crates/{{Lib(libraries - 1)}}" }

        [build-dependencies]
        cc.workspace = true
        """);
    Write(Path.Combine(root, "app", "build.rs"), $$"""
        fn main() {
            println!("cargo::rerun-if-changed=src/main.cpp");
            cc::Build::new().cpp(true).file("src/main.cpp").include("../crates/{{Lib(libraries - 1)}}/include").include("../common/include").define("BENCH_NO_MAIN", None){{flags}}.compile("app_main");
        }
        """);
    Write(Path.Combine(root, "app", "src", "main.rs"), $$"""
        // The program is C++; Rust only calls into it.
        unsafe extern "C" { fn app_main(argc: i32) -> i32; }
        extern crate {{Lib(libraries - 1)}};
        fn main() { std::process::exit(unsafe { app_main(std::env::args().count() as i32) }); }
        """);
}

// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;
using LzmaNet;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary><c>tazel build</c>, <c>test</c> and <c>dist</c> over more than one configuration, and what stops them.</summary>
public sealed class MatrixAndDistCommandTests
{
    private const string Binary = """
        using Canonique.Tazel.Dsl.Build.Prelude;
        CC.Executable("app", new() { Sources = ["app.c"] });
        """;

    private const string FailsInRelease = """
        #ifdef NDEBUG
        #error this does not build in release
        #endif
        int main(void) { return 0; }
        """;

    private static void SkipWithoutCompiler()
    {
        Assert.SkipWhen(Host.Which("clang") is null && Host.Which("gcc") is null, "no C compiler on PATH");
        // clang on Windows takes the C headers of MSVC from the environment that vcvars sets.
        Assert.SkipWhen(OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("INCLUDE") is null,
            "no MSVC environment (INCLUDE) for the headers of clang on Windows");
    }

    [Fact]
    public async Task AMatrixBuildCountsTheFailedActionsOfEveryConfiguration()
    {
        SkipWithoutCompiler();
        using var module = new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile)
            .Write("BUILD.csx", Binary)
            .Write("app.c", "#error this never builds\n");

        var (status, output) = await module.TazelAsync(".", "build", "//...", "--mode=debug,release", "--keep-going");

        Assert.Equal(1, status);
        Assert.Contains("building 2 targets across 2 configurations", output, StringComparison.Ordinal);
        Assert.Contains("2 actions failed", output, StringComparison.Ordinal);
        Assert.Contains("this never builds", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMatrixBuildSaysWhatItBuilt()
    {
        SkipWithoutCompiler();
        using var module = new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile)
            .Write("BUILD.csx", """
                using Canonique.Tazel.Dsl.Build.Prelude;
                CC.Test("app_test", new() { Sources = ["app.c"] });
                """)
            .Write("app.c", "int main(void) { return 0; }\n");

        var (built, buildOutput) = await module.TazelAsync(".", "build", "//...", "--mode=debug,release");
        var (tested, testOutput) = await module.TazelAsync(".", "test", "//...", "--mode=debug,release",
            "--cpu-load-scheduling", "--memory-load-scheduling");

        Assert.True(built == 0, buildOutput);
        Assert.Contains("built 2 targets across 2 configurations", buildOutput, StringComparison.Ordinal);
        Assert.True(tested == 0, testOutput);
        Assert.Contains("2 tests passed", testOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheLinesOfAMatrixTestHaveTheLabelOfItsMessages()
    {
        Assert.SkipWhen(Host.Which("clang") is null && Host.Which("gcc") is null && Host.Which("cc") is null, "no C compiler on PATH");
        using var module = new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile)
            .Write("BUILD.csx", """
                using Canonique.Tazel.Dsl.Build.Prelude;
                CC.Test("says_test", new() { Sources = ["says.c"] });
                """)
            .Write("says.c", "int puts(const char *text);\nint main(void) { puts(\"hello\"); return 0; }\n");

        var (status, output) = await module.TazelAsync(
            ".", "test", "//...", "--mode=debug,release", "--test-output=streamed", "--message-format=jsonl");

        Assert.True(status == 0, output);
        Assert.Equal(2, Labels("test").Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(Labels("test"), Labels("test-started"));
        Assert.Equal(Labels("test"), Labels("test-output").Distinct(StringComparer.Ordinal));

        string[] Labels(string kind) =>
            [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => System.Text.Json.JsonDocument.Parse(line).RootElement)
                .Where(message => message.GetProperty("kind").GetString() == kind)
                .Select(message => message.GetProperty("label").GetString()!).Order(StringComparer.Ordinal)];
    }

    [Fact]
    public async Task AMatrixTestReportsTheConfigurationThatFailsAndCoverageIsWrittenForEach()
    {
        Assert.SkipWhen(Host.Which("clang") is null || Host.Which("llvm-profdata") is null || Host.Which("llvm-cov") is null,
            "no clang with llvm-profdata and llvm-cov");
        using var module = new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile)
            .Write("BUILD.csx", """
                using Canonique.Tazel.Dsl.Build.Prelude;
                CC.Test("app_test", new() { Sources = ["app.c"] });
                """)
            .Write("app.c", FailsInRelease);

        var (status, output) = await module.TazelAsync(".", "test", "//...", "--mode=debug,release");

        Assert.Equal(1, status);
        Assert.Contains("this does not build in release", output, StringComparison.Ordinal);
        Assert.Contains("NOT BUILT", output, StringComparison.Ordinal);
        Assert.Contains("1 of 2 tests failed", output, StringComparison.Ordinal);

        (status, output) = await module.TazelAsync(".", "build", "//...", "--mode=debug,release");
        Assert.Equal(1, status);
        Assert.Contains("1 action failed", output, StringComparison.Ordinal);

        module.Write("app.c", "int main(void) { return 0; }\n");
        (status, output) = await module.TazelAsync(".", "coverage", "//...", "--mode=debug,release");

        Assert.True(status == 0, output);
        var reports = Directory.GetFiles(Path.Combine(module.Root, ".tazel", "out"), "coverage.lcov", SearchOption.AllDirectories)
            .Where(report => !report.Contains("current", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, reports.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADistWithAConfigurationThatFailsWritesNothingUnlessPartialIsAllowed(bool allowPartial)
    {
        SkipWithoutCompiler();
        using var module = new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile)
            .Write("BUILD.csx", Binary)
            .Write("LICENSE", "MIT\n")
            .Write("app.c", FailsInRelease);
        string[] arguments = ["dist", "//:app", "--mode=debug,release", "--output-dir=packages", "--allow-missing-license-text"];
        // --keep-going lets the debug configuration finish whichever compile ends first; --allow-partial implies it.

        var (status, output) = await module.TazelAsync(".", [.. arguments, allowPartial ? "--allow-partial" : "--keep-going"]);

        Assert.Equal(1, status);
        var written = Archives(Path.Combine(module.Root, "packages"));
        var host = Canonique.Tazel.Dsl.Common.Platforms.Name(Host.Platform);
        if (allowPartial)
        {
            Assert.Contains($"wrote 1 archive with --allow-partial; missing configurations: {host}/release", output, StringComparison.Ordinal);
            Assert.StartsWith($"app-0.1.0-{host}", Path.GetFileName(Assert.Single(written)), StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains(
                $"tazel dist stopped because 1 configuration failed ({host}/release); no archives were written", output,
                StringComparison.Ordinal);
            Assert.Empty(written);
        }
    }

    [Fact]
    public async Task ADistCarriesTheSharedLibrariesItsProgramLoadsAndTheirSums()
    {
        SkipWithoutCompiler();
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the archive is a .zip with the library beside the program there");
        using var module = new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile)
            .Write("BUILD.csx", """
                using Canonique.Tazel.Dsl.Build.Prelude;
                CC.SharedLibrary("greet", new() { Sources = ["greet.c"] });
                CC.Executable("app", new() { Sources = ["app.c"], Depends = ["//:greet"] });
                """)
            .Write("greet.c", "int greet(void) { return 0; }\n")
            .Write("app.c", "int greet(void);\nint main(void) { return greet(); }\n");

        var (status, output) = await module.TazelAsync(".", "dist", "//:app", "--allow-missing-license-text");

        Assert.True(status == 0, output);
        var archive = Assert.Single(Archives(Path.Combine(module.Root, ".tazel", "dist")));
        var files = Entries(archive);
        var library = Assert.Single(files.Keys, name => name.Contains("/lib/", StringComparison.Ordinal) && !name.EndsWith('/'));
        Assert.Contains("greet", Path.GetFileName(library), StringComparison.Ordinal);
        Assert.Contains(files.Keys, name => name.EndsWith("/bin/app", StringComparison.Ordinal));
        var sbom = await File.ReadAllTextAsync(archive + ".cdx.json", TestContext.Current.CancellationToken);
        Assert.Contains(Path.GetFileName(library), sbom, StringComparison.Ordinal);
        Assert.Contains(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(files[library])), sbom, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheReleaseOfTheModuleNamesWhatADistPacksAndEachKindGoesToItsPlace()
    {
        SkipWithoutCompiler();
        Assert.SkipUnless(OperatingSystem.IsLinux() && RuntimeInformation.OSArchitecture == Architecture.X64,
            "the release names linux-amd64");
        using var module = new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile + """

                release = Release.Define(new() {
                    Targets = ["//:util", "//:plugin", "//:app"], Platforms = ["linux-amd64"], Modes = [BuildMode.Debug]
                });
                """)
            .Write("BUILD.csx", """
                using Canonique.Tazel.Dsl.Build.Prelude;
                CC.StaticLibrary("util", new() { Sources = ["util.c"] });
                CC.SharedLibrary("plugin", new() { Sources = ["plugin.c"] });
                CC.Executable("app", new() { Sources = ["app.c"], RuntimeData = ["words.txt"] });
                """)
            .Write("util.c", "int util(void) { return 1; }\n")
            .Write("plugin.c", "int plugin(void) { return 2; }\n")
            .Write("app.c", "int main(void) { return 0; }\n")
            .Write("words.txt", "word\n")
            .Write("LICENSE", "MIT\n");

        var (status, output) = await module.TazelAsync(".", "dist", "--output-dir=packages");

        Assert.True(status == 0, output);
        var configuration = Assert.Single(Directory.GetDirectories(Path.Combine(module.Root, ".tazel", "out")));
        Assert.EndsWith("debug", Path.GetFileName(configuration), StringComparison.Ordinal);
        var archives = Archives(Path.Combine(module.Root, "packages"));
        Assert.Equal(["app-0.1.0-linux-amd64.tar.xz", "plugin-0.1.0-linux-amd64.tar.xz", "util-0.1.0-linux-amd64.tar.xz"],
            archives.Select(Path.GetFileName).Order(StringComparer.Ordinal));
        string[] Inside(string target) => Entries(archives.Single(a => Path.GetFileName(a).StartsWith(target, StringComparison.Ordinal)))
            .Keys.Where(name => !name.EndsWith('/')).Select(name => name[(name.IndexOf('/', StringComparison.Ordinal) + 1)..])
            .Where(name => name.Contains('/', StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();
        const string License = "licenses/com.example.sample/LICENSE";
        Assert.Equal(["lib/libutil.a", License], Inside("util"));
        Assert.Equal(["lib/libplugin.so", License], Inside("plugin"));
        Assert.Equal(["bin/app", License, "share/app/words.txt"], Inside("app"));
    }

    [Fact]
    public async Task TwoTargetsThatWouldWriteOnePathOfAnArchiveStopTheDist()
    {
        SkipWithoutCompiler();
        using var module = new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile)
            .Write("one/BUILD.csx", Binary)
            .Write("one/app.c", "int main(void) { return 1; }\n")
            .Write("two/BUILD.csx", Binary)
            .Write("two/app.c", "int main(void) { return 2; }\n");

        var (status, output) = await module.TazelAsync(".", "dist", "//one:app", "//two:app", "--bundle=both",
            "--allow-missing-license-text");

        Assert.NotEqual(0, status);
        var program = OperatingSystem.IsWindows() ? "bin/app.exe" : "bin/app";
        Assert.Contains($"two targets write the same path '{program}' in the distribution archive", output, StringComparison.Ordinal);
        Assert.Empty(Archives(Path.Combine(module.Root, ".tazel", "dist")));
    }

    [Theory]
    [InlineData("--locked")]
    [InlineData("--frozen")]
    public async Task ADistThatMustMatchTheLockDoesNotStartWithoutOne(string option)
    {
        using var module = new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile)
            .Write("BUILD.csx", Binary)
            .Write("app.c", "#error never compiled\n");

        var (status, output) = await module.TazelAsync(".", "dist", "//:app", option);

        Assert.Equal(1, status);
        Assert.Contains("LOCK.sqlite3 is missing at", output, StringComparison.Ordinal);
        Assert.DoesNotContain("never compiled", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADistWithoutTargetsSaysWhereToNameThem()
    {
        using var module = new TemporaryModule().Write("MODULE.csx", TemporaryModule.ModuleFile);

        var (status, output) = await module.TazelAsync(".", "dist");

        Assert.NotEqual(0, status);
        Assert.Contains("tazel dist needs at least one target label on the command line or Release.Define", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MatrixBuildsAndDistsShareTheRemoteCache()
    {
        SkipWithoutCompiler();
        using var server = new FakeRemoteCache();
        TemporaryModule Module() => new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile + $$"""

                cache = Cache.Define(new() { Remote = Remote.From("{{server.Address}}", new() { Write = true }) });
                """)
            .Write("BUILD.csx", Binary)
            .Write("app.c", "int main(void) { return 0; }\n");

        using var first = Module();
        var (built, buildOutput) = await first.TazelAsync(".", "build", "//...", "--mode=debug,release");
        var stored = server.Actions.Count;
        using var second = Module();
        var (packed, packOutput) = await second.TazelAsync(".", "dist", "//:app", "--mode=debug,release",
            "--allow-missing-license-text");

        Assert.True(built == 0, buildOutput);
        Assert.True(stored >= 4, $"a compile and a link for each configuration, not {stored}");
        Assert.True(packed == 0, packOutput);
        Assert.Contains("wrote 2 distribution archives", packOutput, StringComparison.Ordinal);
        Assert.Contains("app.c (remote cache)", packOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OldNamesAndSettingsThisTazelDoesNotFollowAreWarnedAbout()
    {
        SkipWithoutCompiler();
        using var module = new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile + """

                execution = Execution.Define(new() { Memory = 512L.Bytes() });
                """)
            .Write("BUILD.csx", """
                using Progmasoft.Tazel.Dsl.Build.Prelude;
                CC.Executable("app", new() { Sources = ["app.c"] });
                """)
            .Write("app.c", "int main(void) { return 0; }\n");

        var (status, output) = await module.TazelAsync(".", "build", "//...");

        Assert.True(status == 0, output);
        Assert.Contains("BUILD.csx: Progmasoft.Tazel is Canonique.Tazel", output, StringComparison.Ordinal);
        Assert.Contains("MODULE.csx sets Execution.Memory; this Tazel limits the actions by Jobs only", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("build", "//...", "--mode=debug")]
    [InlineData("build", "//...", "--mode=debug,release")]
    [InlineData("dist", "//:app", "--allow-missing-license-text")]
    public async Task ActionsThatRunAToolOfThisHostNeverReachTheExecutor(string command, string label, string option)
    {
        SkipWithoutCompiler();
        using var executor = new TcpListener(IPAddress.Loopback, 0);
        executor.Start();
        var address = $"--remote-executor=grpc://127.0.0.1:{((IPEndPoint)executor.LocalEndpoint).Port}";
        using var module = new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile)
            .Write("BUILD.csx", Binary)
            .Write("app.c", "int main(void) { return 0; }\n");

        var (required, refusal) = await module.TazelAsync(".", command, label, option, address, "--remote-required");

        Assert.Equal(1, required);
        Assert.Contains("would run on this machine under --remote-required", refusal, StringComparison.Ordinal);
        Assert.Contains("Compiling //:app app.c: it runs ", refusal, StringComparison.Ordinal);
        Assert.Contains(", a tool of this host", refusal, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(module.Root, "app.c.o*", SearchOption.AllDirectories));
        Assert.False(executor.Pending(), "no connection is made for actions that cannot run there");
        if (command == "dist")
        {
            return; // Its archives are slow to compress, and the build before them is the one below.
        }

        var (status, output) = await module.TazelAsync(".", command, label, option, address);

        Assert.True(status == 0, output);
        Assert.Contains("Compiling //:app app.c", output, StringComparison.Ordinal);
        Assert.False(executor.Pending(), "no connection is made for actions that cannot run there");
    }

    private static string[] Archives(string directory) => Directory.Exists(directory)
        ? [.. Directory.GetFiles(directory).Where(file => file.EndsWith(".tar.xz", StringComparison.Ordinal) || file.EndsWith(".zip", StringComparison.Ordinal))]
        : [];

    private static Dictionary<string, byte[]> Entries(string archive)
    {
        var entries = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        using var file = File.OpenRead(archive);
        using var xz = new XzDecompressStream(file);
        using var tar = new TarReader(xz);
        while (tar.GetNextEntry() is { } entry)
        {
            using var content = new MemoryStream();
            entry.DataStream?.CopyTo(content);
            entries[entry.Name] = content.ToArray();
        }

        return entries;
    }
}

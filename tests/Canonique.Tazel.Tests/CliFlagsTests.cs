// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class CliFlagsTests
{
    [Fact]
    public void VersionFlagsParseVerboseAndOutputFormat()
    {
        var plain = Assert.IsType<VersionCommand>(CommandLine.Parse(["version"]));
        Assert.False(plain.Verbose);
        Assert.False(plain.Json);

        var verbose = Assert.IsType<VersionCommand>(CommandLine.Parse(["version", "-V"]));
        Assert.True(verbose.Verbose);
        Assert.False(verbose.Json);

        var json = Assert.IsType<VersionCommand>(CommandLine.Parse(["version", "--verbose", "-o", "json"]));
        Assert.True(json.Verbose);
        Assert.True(json.Json);

        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["version", "-o", "yaml"]));
    }

    [Fact]
    public async Task VersionOutputsVerboseAndJsonWithoutWorkspace()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tazel-version-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var verbose = await RunAsync(["--color", "never", "version", "--verbose"], dir);
            Assert.Contains("commit:", verbose, StringComparison.Ordinal);
            Assert.Contains("release-kind:", verbose, StringComparison.Ordinal);

            var json = await RunAsync(["--color", "never", "version", "-V", "-o", "json"], dir);
            using var doc = JsonDocument.Parse(json.Trim());
            Assert.True(doc.RootElement.TryGetProperty("version", out _));
            Assert.True(doc.RootElement.TryGetProperty("commit", out _));
            Assert.True(doc.RootElement.TryGetProperty("dotnet", out _));
            Assert.True(doc.RootElement.TryGetProperty("platform", out _));
            Assert.True(doc.RootElement.TryGetProperty("releaseKind", out _));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task CleanDryRunListsDirectoriesWithoutDeleting()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tazel-clean-dry-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "MODULE.csx"),
                "Module.Define(m => { m.Group = \"com.example\"; m.Name = \"demo\"; m.Version = \"0.1.0\"; });",
                TestContext.Current.CancellationToken);
            var outDir = Path.Combine(dir, ".tazel", "out");
            Directory.CreateDirectory(outDir);
            var artifact = Path.Combine(outDir, "sample.o");
            await File.WriteAllTextAsync(artifact, "0123456789", TestContext.Current.CancellationToken);

            var output = await RunAsync(["--color", "never", "clean", "--dry-run"], dir);
            Assert.True(File.Exists(artifact));
            Assert.Contains(".tazel/out", output, StringComparison.Ordinal);
            Assert.Contains("10 bytes", output, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task PackageListAndOutputDirWorkWithoutMutatingDefaultDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tazel-pkg-flags-" + Guid.NewGuid().ToString("N"));
        var customOut = Path.Combine(dir, "dist");
        Directory.CreateDirectory(dir);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "MODULE.csx"),
                "using Canonique.Tazel.Dsl.Module.Prelude;\nmodule = Module.Define(new() { Group = \"com.example\", Name = \"pkg\", Version = \"0.1.0\", License = \"MIT\" });\n",
                TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(dir, "hello.c"), "int main(void) { return 0; }\n",
                TestContext.Current.CancellationToken);

            var listOutput = await RunAsync(["--color", "never", "package", "--list"], dir);
            Assert.Contains("MODULE.csx", listOutput, StringComparison.Ordinal);
            Assert.Contains("hello.c", listOutput, StringComparison.Ordinal);
            Assert.False(Directory.Exists(Path.Combine(dir, ".tazel", "package")));

            var pkgOutput = await RunAsync(["--color", "never", "package", "--allow-dirty", "--output-dir", customOut], dir);
            Assert.Contains("wrote", pkgOutput, StringComparison.Ordinal);
            var archive = Path.Combine(customOut, "com.example.pkg-0.1.0.tazel.tar.xz");
            Assert.True(File.Exists(archive));
            Assert.True(File.Exists(archive + ".sha256sums"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static async Task<string> RunAsync(string[] args, string directory)
    {
        using var output = new StringWriter();
        var status = await Program.RunAsync(args, directory, output, TestContext.Current.CancellationToken);
        Assert.Equal(0, status);
        return output.ToString();
    }
}

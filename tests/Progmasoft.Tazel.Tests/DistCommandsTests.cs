// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LzmaNet;
using Progmasoft.Tazel.Archive;
using Progmasoft.Tazel.Cache;
using Progmasoft.Tazel.Cli;
using Progmasoft.Tazel.Driver;
using Progmasoft.Tazel.Dsl.Common;
using Progmasoft.Tazel.Output;
using Progmasoft.Tazel.Project;
using Xunit;

namespace Progmasoft.Tazel.Tests;

public sealed class DistCommandsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tazel-dist-{Guid.NewGuid():N}");

    public DistCommandsTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // Ignore transient cleanup lock on Windows.
        }
    }

    private static Reporter PlainReporter(StringWriter? output = null) =>
        new(MessageFormat.ScriptFriendlyStdio, output ?? TextWriter.Null, When.Never, quiet: false, When.Never);

    [Fact]
    public void CommandLineParsesDistOptionsAndHelp()
    {
        var parsed = CommandLine.Parse([
            "dist",
            "//app",
            "--output-dir=out",
            "--bundle=suite",
            "--allow-partial",
            "--allow-missing-license-text",
            "--keep-symbols",
            "--check-reproducible",
            "--sign=key.txt",
            "--platform=linux-amd64",
            "--mode=release",
        ]);

        var dist = Assert.IsType<DistCommand>(parsed);
        Assert.Equal(["//app"], dist.Labels);
        Assert.Equal("out", dist.OutputDir);
        Assert.Equal("suite", dist.Bundle);
        Assert.True(dist.AllowPartial);
        Assert.True(dist.AllowMissingLicenseText);
        Assert.True(dist.KeepSymbols);
        Assert.True(dist.CheckReproducible);
        Assert.Equal("key.txt", dist.SignKey);
        Assert.Equal(BuildMode.Release, dist.Flags.Mode);
        Assert.Contains("tazel dist", Help.Text("dist", HelpLength.Long), StringComparison.Ordinal);
    }

    [Fact]
    public void DistArchiveResolveTimestampHandlesValidAndInvalidValues()
    {
        Assert.Equal(DateTimeOffset.UnixEpoch, DistArchive.ResolveTimestamp(""));
        Assert.Equal(DateTimeOffset.UnixEpoch, DistArchive.ResolveTimestamp("not-a-number"));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1700000000), DistArchive.ResolveTimestamp("1700000000"));
    }

    [Fact]
    public void DistArchiveTarXzAndZipAreReproducibleAndRejectDuplicates()
    {
        var fileA = Path.Combine(_root, "a.txt");
        File.WriteAllText(fileA, "hello dist\n");
        var entries = new List<DistEntry>
        {
            DistEntry.FromBytes("share/app/data.txt", Encoding.UTF8.GetBytes("data")),
            DistEntry.FromFile("bin/app", fileA, isExecutable: true),
        };
        var ts = DateTimeOffset.FromUnixTimeSeconds(1700000000);

        var tar1 = Path.Combine(_root, "out1.tar.xz");
        var tar2 = Path.Combine(_root, "out2.tar.xz");
        DistArchive.WriteTarXz(tar1, "app-1.0.0-linux-amd64", entries, ts);
        DistArchive.WriteTarXz(tar2, "app-1.0.0-linux-amd64", entries, ts);
        Assert.Equal(File.ReadAllBytes(tar1), File.ReadAllBytes(tar2));

        var tarNames = ReadTarEntryNames(tar1);
        Assert.Contains("app-1.0.0-linux-amd64/bin/app", tarNames);
        Assert.Contains("app-1.0.0-linux-amd64/share/app/data.txt", tarNames);

        var zip1 = Path.Combine(_root, "out1.zip");
        var zip2 = Path.Combine(_root, "out2.zip");
        DistArchive.WriteZip(zip1, "app-1.0.0-windows-x64", entries, DateTimeOffset.UnixEpoch);
        DistArchive.WriteZip(zip2, "app-1.0.0-windows-x64", entries, DateTimeOffset.UnixEpoch);
        Assert.Equal(File.ReadAllBytes(zip1), File.ReadAllBytes(zip2));

        using (var zip = ZipFile.OpenRead(zip1))
        {
            var names = zip.Entries.Select(e => e.FullName).ToList();
            Assert.Equal(["app-1.0.0-windows-x64/bin/app", "app-1.0.0-windows-x64/share/app/data.txt"], names);
        }

        var duplicates = new List<DistEntry>
        {
            DistEntry.FromBytes("bin/app", [1]),
            DistEntry.FromBytes("bin/app", [2]),
        };
        Assert.Throws<InvalidOperationException>(() => DistArchive.WriteTarXz(tar1, "dup", duplicates, ts));
        Assert.Throws<InvalidOperationException>(() => DistArchive.WriteZip(zip1, "dup", duplicates, ts));
    }

    [Fact]
    public void DistSbomRendersCycloneDx16Json()
    {
        var json = DistSbom.Render(new DistSbomInput(
            "app",
            "com.example",
            "1.2.3",
            "app-1.2.3-linux-amd64.tar.xz",
            "abcd1234",
            "linux-amd64",
            "release",
            "MIT",
            "0.8.0",
            MissingLicenseTextAllowed: true,
            [new DistSbomComponent("library", "com.example", "app", "1.2.3", "MIT", "ef56", "pkg:generic/com.example/app@1.2.3")],
            [new DistSbomToolchain("Clang", "19.1", "/usr/bin/clang")]));

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("CycloneDX", root.GetProperty("bomFormat").GetString());
        Assert.Equal("1.6", root.GetProperty("specVersion").GetString());
        Assert.Equal("app", root.GetProperty("metadata").GetProperty("component").GetProperty("name").GetString());
        Assert.Contains("tazel:missing-license-text", json, StringComparison.Ordinal);
        Assert.Single(root.GetProperty("components").EnumerateArray());
        Assert.Single(root.GetProperty("formulation").EnumerateArray());
    }

    [Fact]
    public async Task DistPackagesExecutableDataLicensesSbomAndSignatureEndToEnd()
    {
        var project = CreateCProject(includeLicenseFile: true, includeNotice: true, includeReleaseDefine: true);
        var (publicKey, signingKey) = CacheKey.Generate(SigningAlgorithm.Ed25519);
        var keyFile = Path.Combine(_root, "signing.key");
        await File.WriteAllTextAsync(keyFile, signingKey, TestContext.Current.CancellationToken);

        var outDir = Path.Combine(_root, "dist-out");
        var cmd = (DistCommand)CommandLine.Parse([
            "dist",
            $"--output-dir={outDir}",
            "--check-reproducible",
            $"--sign={keyFile}",
        ]);

        var commands = new Commands(PlainReporter(), project);
        var status = await commands.RunAsync(cmd, TestContext.Current.CancellationToken);
        Assert.Equal(0, status);

        var ext = Host.Platform.Os == Os.Windows ? ".zip" : ".tar.xz";
        var baseName = $"app-1.0.0-{Host.Platform.Name()}";
        var archive = Path.Combine(outDir, baseName + ext);
        Assert.True(File.Exists(archive));
        Assert.True(File.Exists(archive + ".sha256sums"));
        Assert.True(File.Exists(archive + ".cdx.json"));
        Assert.True(File.Exists(archive + ".sig"));

        var sigText = (await File.ReadAllTextAsync(archive + ".sig", TestContext.Current.CancellationToken)).Trim();
        Assert.StartsWith("ed25519:", sigText, StringComparison.Ordinal);
        var sigBytes = Convert.FromBase64String(sigText["ed25519:".Length..]);
        var verifier = CacheKey.ParsePublic(publicKey, "test public key");
        Assert.True(verifier.Verify(await File.ReadAllBytesAsync(archive, TestContext.Current.CancellationToken), sigBytes));

        var sbomText = await File.ReadAllTextAsync(archive + ".cdx.json", TestContext.Current.CancellationToken);
        Assert.Contains("\"specVersion\": \"1.6\"", sbomText, StringComparison.Ordinal);
        Assert.Contains("\"tazel:mode\"", sbomText, StringComparison.Ordinal);

        if (Host.Platform.Os != Os.Windows)
        {
            var names = ReadTarEntryNames(archive);
            Assert.Contains($"{baseName}/bin/app", names);
            Assert.Contains($"{baseName}/share/app/hello.txt", names);
            Assert.Contains($"{baseName}/licenses/com.example.demo/LICENSE", names);
            Assert.Contains($"{baseName}/THIRD-PARTY-NOTICES", names);
        }
    }

    [Fact]
    public async Task DistRefusesMissingLicenseFileUnlessAllowedAndSupportsBundle()
    {
        var project = CreateCProject(includeLicenseFile: false, includeNotice: false, includeReleaseDefine: false);
        var outDir = Path.Combine(_root, "dist-bundle");
        var commands = new Commands(PlainReporter(), project);

        var strictCmd = (DistCommand)CommandLine.Parse(["dist", "//:app", $"--output-dir={outDir}"]);
        var error = await Assert.ThrowsAsync<ProjectException>(() =>
            commands.RunAsync(strictCmd, TestContext.Current.CancellationToken));
        Assert.Contains("--allow-missing-license-text", error.Message, StringComparison.Ordinal);

        var allowedCmd = (DistCommand)CommandLine.Parse([
            "dist",
            "//:app",
            $"--output-dir={outDir}",
            "--bundle=mybundle",
            "--allow-missing-license-text",
        ]);
        var status = await commands.RunAsync(allowedCmd, TestContext.Current.CancellationToken);
        Assert.Equal(0, status);

        var ext = Host.Platform.Os == Os.Windows ? ".zip" : ".tar.xz";
        var archive = Path.Combine(outDir, $"mybundle-1.0.0-{Host.Platform.Name()}{ext}");
        Assert.True(File.Exists(archive));
        var sbom = await File.ReadAllTextAsync(archive + ".cdx.json", TestContext.Current.CancellationToken);
        Assert.Contains("tazel:missing-license-text", sbom, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DistRequiresTargetsAndValidSignKey()
    {
        var project = CreateCProject(includeLicenseFile: true, includeNotice: false, includeReleaseDefine: false);
        var commands = new Commands(PlainReporter(), project);

        var noTargets = (DistCommand)CommandLine.Parse(["dist"]);
        await Assert.ThrowsAsync<ProjectException>(() =>
            commands.RunAsync(noTargets, TestContext.Current.CancellationToken));

        var missingKey = (DistCommand)CommandLine.Parse(["dist", "//:app", "--sign=/nonexistent-dist-key.txt"]);
        await Assert.ThrowsAsync<ProjectException>(() =>
            commands.RunAsync(missingKey, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void DistPackagerAndArchiveCoverZipFromFileAndFlagResolution()
    {
        var srcFile = Path.Combine(_root, "sample-bin.txt");
        File.WriteAllText(srcFile, "zip-from-file-payload");
        var zipPath = Path.Combine(_root, "from-file.zip");
        DistArchive.WriteZip(
            zipPath,
            "pkg-1.0.0-windows-x64",
            [DistEntry.FromFile("bin/sample-bin.txt", srcFile, isExecutable: true)],
            DateTimeOffset.UnixEpoch);
        Assert.True(File.Exists(zipPath));

        var release = new Dsl.Module.Prelude.ReleaseSettings
        {
            Targets = ["//:app"],
            Modes = [BuildMode.Debug],
            Platforms = ["linux-x64", "custom-plat"],
        };
        var baseFlags = ((DistCommand)CommandLine.Parse(["dist", "//:app"])).Flags;
        var resolved = DistPackager.ResolveFlags(baseFlags, release);
        Assert.Equal(BuildMode.Debug, resolved.Mode);
        Assert.Equal(2, resolved.Platforms.Count);
        Assert.Equal("custom-plat", resolved.Platforms[1].Name);

        var singleMode = DistPackager.ResolveFlags(baseFlags with { Mode = BuildMode.Release }, release);
        Assert.Equal(BuildMode.Release, singleMode.Mode);

        Assert.Equal("dist/out", DistPackager.DisplayPath(Path.Combine(_root, "dist", "out"), _root));
        Assert.Equal("/elsewhere/out", DistPackager.DisplayPath("/elsewhere/out", _root));
    }

    private string CreateCProject(bool includeLicenseFile, bool includeNotice, bool includeReleaseDefine)
    {
        var dir = Path.Combine(_root, $"proj-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var releaseLine = includeReleaseDefine
            ? $"release = Release.Define(new() {{ Targets = [\"//:app\"], Platforms = [\"{Host.Platform.Name()}\"] }});\n"
            : "";
        File.WriteAllText(Path.Combine(dir, "MODULE.csx"),
            $$"""
            using Progmasoft.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new()
            {
                Group = "com.example",
                Name = "demo",
                Version = "1.0.0",
                License = "MIT",
            });
            {{releaseLine}}
            """);
        File.WriteAllText(Path.Combine(dir, "BUILD.csx"),
            """
            using Progmasoft.Tazel.Dsl.Build.Prelude;
            CC.Executable("app", new()
            {
                Sources = ["main.c"],
                RuntimeData = ["hello.txt"],
            });
            """);
        File.WriteAllText(Path.Combine(dir, "main.c"), "int main(void) { return 0; }\n");
        File.WriteAllText(Path.Combine(dir, "hello.txt"), "hi\n");
        if (includeLicenseFile)
        {
            File.WriteAllText(Path.Combine(dir, "LICENSE"), "MIT License\n");
        }

        if (includeNotice)
        {
            File.WriteAllText(Path.Combine(dir, "NOTICE"), "Demo Notice\n");
        }

        return dir;
    }

    private static List<string> ReadTarEntryNames(string archivePath)
    {
        var names = new List<string>();
        using var input = File.OpenRead(archivePath);
        using var xz = new XzDecompressStream(input, new XzDecompressOptions(), leaveOpen: false);
        using var tar = new TarReader(xz);
        while (tar.GetNextEntry() is { } entry)
        {
            names.Add(entry.Name);
        }

        return names;
    }
}
